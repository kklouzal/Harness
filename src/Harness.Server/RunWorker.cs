using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class RunWorker(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters,
    WorkspaceSettings workspaceSettings,
    ExecutionRootResolver executionRoots,
    AssistantDeltaBroadcaster deltaBroadcaster,
    RunWorkerWakeSignal wakeSignal,
    ChannelVoiceOutboxWakeSignal voiceWakeSignal,
    CronJobWakeSignal cronJobWakeSignal,
    CronJobStore cronJobStore,
    IProviderRegistryReader providerRegistry,
    RunCancellationCoordinator cancellationCoordinator,
    RunExecutionSettlement settlement,
    RunProviderPlaces places,
    RunSteeringCoordinator steeringCoordinator,
    ConversationWakeStore conversationWakeStore,
    ConversationWakeSignal conversationWakeSignal,
    AssistantAttachmentService assistantAttachments,
    DatabaseInitializationReadiness readiness,
    ServerRecoveryReadiness serverRecoveryReadiness,
    MemoryStore memoryStore,
    MemoryWikiStore memoryWikiStore,
    MemoryEditQueue memoryEditQueue,
    ToolPairCompactionMaintenance toolPairCompactionMaintenance,
    ConversationCompactionMaintenance conversationCompactionMaintenance,
    ExecJobStore execJobStore,
    IOwnerRuntimes ownerRuntimes,
    IRuntimeSettingsAccessor runtimeSettingsAccessor,
    RuntimeContextStatusService runtimeContextStatusService,
    ContextStatusService contextStatusService,
    TimeProvider timeProvider,
    RunActivityTracker activityTracker,
    ILogger<RunWorker> logger,
    SkillStore? skills = null,
    SkillProviderActivity? skillActivity = null,
    SubagentStore? subagents = null,
    WebSearchService? webSearch = null,
    ICloakToolService? cloakTools = null,
    WebFetchService? webFetch = null,
    UserNotificationBroadcaster? notificationBroadcaster = null,
    ToolCallPolicyChain? toolPolicy = null,
    CodingRunHooks? coding = null,
    LanguageToolService? languageTools = null,
    McpToolExecutor? mcpTools = null,
    NodeToolService? nodeTools = null,
    SshService? ssh = null,
    RunProviderPauses? pauses = null,
    ActiveMemoryService? activeMemory = null,
    EbayService? ebay = null,
    PromptTokenBounds? promptBounds = null,
    ForegroundCommands? foregroundCommands = null) : BackgroundService
{
    internal const int MaxAssistantContentBytes = HarnessProviderLimits.MaxAssistantContentBytes;
    internal const int MaxReasoningContentBytes = HarnessProviderLimits.MaxReasoningContentBytes;
    internal const int MaxProviderResponseBytes = HarnessProviderLimits.MaxProviderResponseBytes;
    internal const int MaxProviderStreamBytes = HarnessProviderLimits.MaxProviderStreamBytes;
    internal const int ProviderStreamBytesPerCompletionToken = 512;
    private const int MaxErrorLength = 1_000;
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SteeringRereadAfter = TimeSpan.FromSeconds(1);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly int _maxConcurrency = ReadMaxConcurrency(configuration);
    private readonly RunExecutionSettlement _settlement = settlement;
    private readonly SemaphoreSlim _search = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            // Database only: every run lost its executor with the last process. A live generation's processes are
            // joined when it reconnects, before anything new is admitted to it (OwnerGenerationRecovery).
            await FailInterruptedRunsAsync(
                _connectionString, stoppingToken, deltaBroadcaster, voiceWakeSignal);
            if (subagents is not null) await subagents.RecoverAsync(stoppingToken);
            // Runs paused for a provider outage survive the restart: their outages are restored and they wait on.
            if (pauses is not null)
            {
                pauses.DetachedSettlement = SettleDetachedRunAsync;
                await pauses.RecoverAsync(stoppingToken);
            }
            serverRecoveryReadiness.MarkRunsRecovered();
            await serverRecoveryReadiness.WaitAsync(stoppingToken);
            conversationWakeSignal.Signal();
            using var workersLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var workers = Enumerable.Range(0, _maxConcurrency)
                .Select(_ => RunLoopAsync(workersLifetime.Token))
                .Concat(pauses is null ? [] : [pauses.RunReconcilerAsync(workersLifetime.Token)]).ToArray();
            Exception? workerFailure = null;
            try
            {
                var completed = await Task.WhenAny(workers.Append(_settlement.RetirementFailure));
                if (ReferenceEquals(completed, _settlement.RetirementFailure))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(await _settlement.RetirementFailure).Throw();
                if (!stoppingToken.IsCancellationRequested)
                {
                    await completed;
                    throw new InvalidOperationException(
                        "A run worker exited before Harness shutdown was requested.");
                }
            }
            catch (Exception exception) { workerFailure = exception; }
            finally
            {
                // Callback failures are observable, but cannot skip joining the
                // owned workers or dispose their lifetime while work is active.
                Exception? settlementFailure = null;
                try { await OwnedTaskSettlement.CancelAndJoinAsync(workersLifetime, workers, workerFailure); }
                catch (Exception exception) { settlementFailure = exception; }
                await places.SettleAsync();
                try { await _settlement.DrainRetirementsAsync(); }
                catch (Exception exception)
                {
                    if (settlementFailure is not null)
                        throw new AggregateException("Run workers and deferred cleanup settlement failed.", settlementFailure, exception);
                    throw;
                }
                if (settlementFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(settlementFailure).Throw();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown while waiting for work or accessing PostgreSQL.
        }
        catch (Exception exception)
        {
            serverRecoveryReadiness.MarkFailed(exception);
            throw;
        }
    }

    private async Task RunLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var (claimed, claimedPlace) = await NextRunAsync(stoppingToken);
            using var execution = claimed;
            using var place = claimedPlace;
            var claim = execution.Claim;
            pauses?.Claimed(claim.Id);
            // Lazy: acquired by the run's first tool that needs the runtime, kept until its resources close. The Pod itself may start ahead of it.
            var runtime = new RetainedExecRuntime(ownerRuntimes, claim.OwnerUserId, OwnerRuntimePurpose.Run, execution.Identity.ForegroundScopeId);
            var paused = false;

            deltaBroadcaster.NotifyDurableStateChanged(
                claim.OwnerUserId, claim.ConversationId);
            NotifySubagentParent(deltaBroadcaster, claim);

            var providerDisplayName = "Provider";
            try
            {
                using var cancellation = cancellationCoordinator.Register(claim.Id, stoppingToken);
                // Registration catches subsequent signals; durable state catches a
                // cancellation committed between claiming and registering this run.
                await EnsureClaimExecutionEligibleAsync(
                    _connectionString, claim.OwnerUserId, claim.Id, cancellation.Token);
                var providerPlugin = providerAdapters.ResolvePlugin(claim.ProviderType);
                var providerDescriptor = providerAdapters.GetDescriptor(claim.ProviderType);
                providerDisplayName = providerDescriptor.DisplayName;
                // Admission judged the snapshot; like disabling, a later Use for change affects new admissions only.
                if (!providerDescriptor.Supports(ProviderPurpose.Chat, ProviderUsage.Read(claim.ProviderConfigurationJson)))
                    throw new UnsupportedProviderCapabilityException(
                        claim.ProviderType, nameof(ProviderPurpose.Chat));
                var providerTurnExecutor = providerAdapters
                    .ResolveCapability<IProviderChatCapability>(claim.ProviderType)
                    .TurnExecutor;
                var providerPromptMetrics = providerPlugin as IProviderPromptMetricsCapability;
                var providerNativeContinuation =
                    providerPlugin as IProviderNativeContinuationCapability;
                var providerRuntimeSystemMessage =
                    providerPlugin as IProviderRuntimeSystemMessageCapability;
                using var steering = providerDescriptor.Supports(
                        ProviderCapabilities.RunSteering)
                    ? steeringCoordinator.Register(claim.Id)
                    : null;
                conversationWakeSignal.Signal();
                _ = StartRuntimeAheadAsync(claim, providerDescriptor.Supports(ProviderCapabilities.NativeContinuation));
                if (!deltaBroadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id))
                    throw new InvalidOperationException(
                        "Assistant delta stream could not start for the active run.");

                await ExecuteClaimedRunAsync(
                    _connectionString, workspaceSettings, claim, providerTurnExecutor,
                    providerPromptMetrics, providerDescriptor.Capabilities,
                    deltaBroadcaster, cancellation.Token,
                    memoryStore, memoryWikiStore, memoryEditQueue,
                    toolPairCompactionMaintenance, timeProvider.GetUtcNow().UtcDateTime,
                    execJobStore, logger, runtimeSettingsAccessor, providerDisplayName,
                    providerNativeContinuation, runtime,
                    conversationCompactionMaintenance,
                    runtimeContextStatusService,
                    providerRuntimeSystemMessage,
                    cronJobStore,
                    providerRegistry,
                    cronJobWakeSignal,
                    timeProvider,
                    activityTracker,
                    steering,
                    conversationWakeStore,
                    assistantAttachments,
                    contextStatusService, skills, skillActivity, subagents, webSearch, cloakTools,
                    voiceOutboxWakeSignal: voiceWakeSignal, webFetch: webFetch, executionRoots: executionRoots,
                    notificationBroadcaster: notificationBroadcaster, toolPolicy: toolPolicy, coding: coding,
                    languageTools: languageTools, mcpTools: mcpTools, nodeTools: nodeTools, ssh: ssh, pauses: pauses,
                    activeMemory: activeMemory, ownerRuntimes: ownerRuntimes, ebay: ebay, promptBounds: promptBounds, place: place,
                    foregroundCommands: foregroundCommands);
                deltaBroadcaster.NotifyDurableStateChanged(
                    claim.OwnerUserId, claim.ConversationId);
                deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
            }
            catch (RunPausedException)
            {
                // Durable and still 'running': no terminal transition. The live stream ends; the snapshot shows the
                // pause and its kept partial output until the provider answers.
                paused = true;
                deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
            }
            catch (OperationCanceledException exception) when (!stoppingToken.IsCancellationRequested)
            {
                await MarkFailedAsync(
                    _connectionString, claim.OwnerUserId, claim.Id, FailureText(exception),
                    stoppingToken, deltaBroadcaster, voiceOutboxWakeSignal: voiceWakeSignal);
                deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                await MarkInterruptedDuringShutdownAsync(
                    _connectionString, claim.OwnerUserId, claim.Id, deltaBroadcaster);
                return;
            }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Run {RunId} failed", claim.Id);
                // A lost execution environment (most often its memory limit ending the whole container) is not the turn's
                // own failure: it resumes once that environment is proved stopped, as an interrupted turn does after a restart.
                await MarkFailedAsync(
                    _connectionString, claim.OwnerUserId, claim.Id, FailureText(exception),
                    stoppingToken, deltaBroadcaster,
                    resume: exception is ForegroundSettlementException ? RunResume.AfterEnvironmentLoss : RunResume.None,
                    voiceOutboxWakeSignal: voiceWakeSignal);
                deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
            }
            finally
            {
                // Terminal status (success, failure, cancellation) is durable before this point.
                NotifySubagentParent(deltaBroadcaster, claim);
                steeringCoordinator.Complete(claim.Id);
                activityTracker.Complete(claim.Id);
                // Its provider is free for another run from here; the cleanup below does not use it.
                place.Dispose();
                // Pending steering may have become the conversation's next queued turn.
                wakeSignal.Signal();
                if (claim.CronConversation) cronJobWakeSignal.Signal();
                conversationWakeSignal.Signal();
                await _settlement.RetireAsync(execution,
                    token => CloseRunResourcesAsync(claim, runtime, coding, subagents, token, paused), TimeSpan.FromSeconds(7), stoppingToken,
                    pending: () =>
                    {
                        if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation(
                            "Foreground cleanup for run {RunId} exceeded its initial observation window; ownership remains held while actual scope settlement is verified",
                            claim.Id);
                    },
                    confirmed: () =>
                    {
                        if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation(
                            "Deferred foreground cleanup for run {RunId} is now positively confirmed",
                            claim.Id);
                        deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                    },
                    failed: exception => RecordRunCleanupFailureAsync(claim, exception, execution, runtime, stoppingToken.IsCancellationRequested));
                if (paused) deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
            }
        }
    }

    // One idle worker looks for the next run and the others wait here for their turn, so idle workers cost no queries. The
    // worker that finds a run lets the next one look at once: a single admission signal may represent several queued runs.
    private async Task<(RunExecutionSettlement.Execution Execution, RunProviderPlaces.Place Place)> NextRunAsync(CancellationToken stoppingToken)
    {
        await _search.WaitAsync(stoppingToken);
        try
        {
            while (true)
            {
                try
                {
                    if (await _settlement.ClaimAsync(_connectionString, wakeSignal.Signal, stoppingToken,
                            capacityBlocked: () => logger.LogWarning(
                                "Run admission is waiting because all {GuardCapacity} foreground cleanup guards are occupied; verified outstanding cleanup or controlled server/runtime recovery is required, and no guard was evicted",
                                RunExecutionSettlement.MaximumConversationGuards), places) is { } execution)
                        return (execution, places.Take(execution.Claim.Provider, execution.Claim.IsSubagent));
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested && exception is NpgsqlException or TimeoutException)
                {
                    // Nothing was claimed (ClaimCommit), so queued runs stay queued. Only this step outlives a database error: ending
                    // the worker would stop the server and every active run. A failure to record a claimed run's end still
                    // does that, because the run would stay running without an executor until the next start recovers it.
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Queued runs could not be claimed; trying again");
                    await Task.Delay(IdlePollInterval, stoppingToken);
                    continue;
                }
                await wakeSignal.WaitAsync(wakeSignal.Idle(IdlePollInterval), stoppingToken);
            }
        }
        finally { _search.Release(); }
    }

    // The tools whose work runs in the owner's execution environment, or for ssh goes out from it.
    private static readonly string[] RuntimeTools =
    [
        ExecTool.Name, ExecInteractiveTool.Name, PlaywrightPageTool.Name, PlaywrightPageTool.ActName, PlaywrightPageTool.InspectName,
        GitTools.InspectName, GitTools.CheckpointName, GitTools.SyncName, SshTool.Name, LanguageTools.DiagnosticsName, LanguageTools.NavigateName
    ];

    // A stopped environment takes seconds to start. A turn that will most likely need it has it started beside its own preparation:
    // one whose provider runs there, or whose conversation used it in its last turn. Nothing waits for this.
    private async Task StartRuntimeAheadAsync(RunClaim claim, bool providerRunsThere)
    {
        if (ownerRuntimes.TryRunning(claim.OwnerUserId) is not null) return;
        try
        {
            if (providerRunsThere || await LastTurnUsedRuntimeAsync(_connectionString, claim, CancellationToken.None))
                await ownerRuntimes.StartAheadAsync(claim.OwnerUserId);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(exception, "Run {RunId}: its last turn's tools could not be read", claim.Id);
        }
    }

    internal static async Task<bool> LastTurnUsedRuntimeAsync(string connectionString, RunClaim claim, CancellationToken cancellationToken)
    {
        // Its commands go to a device unless a call says otherwise.
        if (claim.CommandNodeId is not null) return false;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM tool_executions
                WHERE provider_tool_name = ANY(@tools) AND run_id = (
                    SELECT id FROM runs
                    WHERE owner_user_id = @owner AND conversation_id = @conversation AND id <> @run
                    ORDER BY created_at DESC, id DESC LIMIT 1));
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("tools", RuntimeTools);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("run", claim.Id);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // paused: the run waits for its provider. Its interactive sessions close and its owner-Pod lease is released (a pause
    // can last hours, and neither survives a restart), but it has not ended: no turn commit and no subagent settlement.
    // Server shutdown (stoppingToken cancelled) closes the run's scope too, within ShutdownScopeCloseBudget, and leaves the
    // rest to the next start: the turn commit and a subagent's settlement would only fail on the cancelled token (the resumed
    // turn commits the worktree, and startup recovery settles subagents), and a failure here would record a cleanup failure.
    internal static async Task CloseRunResourcesAsync(RunClaim claim, RetainedExecRuntime runtime, CodingRunHooks? coding,
        SubagentStore? subagents, CancellationToken stoppingToken, bool paused = false)
    {
        Exception? failure = null;
        var scopeClosed = false;
        try
        {
            await CloseRunScopeAsync(runtime, claim.AgentId, claim.Id, stoppingToken, ShutdownScopeCloseBudget);
            scopeClosed = true;
            if (!paused && !stoppingToken.IsCancellationRequested)
            {
                // D1.8: the turn commit; it records its own failures and never throws.
                if (coding is not null) await coding.CommitTurnAsync(claim, stoppingToken);
                if (claim.IsSubagent && subagents is not null)
                {
                    using var settlement = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    settlement.CancelAfter(TimeSpan.FromSeconds(7));
                    await subagents.SettleAsync(claim.OwnerUserId, claim.Id, settlement.Token);
                }
            }
        }
        catch (Exception cleanupFailure) { failure = cleanupFailure; }
        // Anything a failed close left running is still live work, which pins the Pod without this lease.
        try { await runtime.DisposeAsync(); }
        catch (Exception releaseFailure)
        {
            failure = failure is null ? releaseFailure : new AggregateException(failure, releaseFailure);
        }
        if (failure is null) return;
        if (scopeClosed) throw new PostSettlementCleanupException(failure);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class PostSettlementCleanupException(Exception failure) :
        InvalidOperationException("Foreground execution was settled before run cleanup failed.", failure);

    /// <summary>
    /// How long a run's scope close may still take once the server is stopping. A shutdown cancels the run itself, but a close
    /// sent with that cancelled token never leaves (ExecRuntime checks it first), so a run that merely held its owner's runtime
    /// would always record a cleanup failure at a release. Without live commands the close is one local round trip; with them it
    /// is the runtime's own join. Bounded well inside the host's 30 s shutdown and the Pod's 40 s grace, after the 5 s
    /// interruption mark: what does not settle by then is joined by the next start's generation recovery before that
    /// generation admits anything.
    /// </summary>
    internal static readonly TimeSpan ShutdownScopeCloseBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Closes a run's foreground commands and interactive sessions in its owner's runtime. The close follows the run's lifetime
    /// until the server stops; from then on it has <paramref name="shutdownBudget"/> left instead of being cancelled at once.
    /// </summary>
    internal static async Task CloseRunScopeAsync(IExecRuntime runtime, Guid agentId, Guid runId, CancellationToken stoppingToken,
        TimeSpan shutdownBudget)
    {
        using var close = new CancellationTokenSource();
        // Disposed before `close` (reverse declaration order), and its Dispose waits for a running callback, so CancelAfter
        // never reaches a disposed source. An already-cancelled token runs the callback here, synchronously.
        using var shutdown = stoppingToken.Register(() => close.CancelAfter(shutdownBudget));
        try { await runtime.CloseInteractiveSessionsAsync(agentId, runId, close.Token); }
        catch (Exception first) when (!stoppingToken.IsCancellationRequested
            && first is HttpRequestException or IOException or TimeoutException)
        {
            // A lost reply can hide a successful close. Re-observe the same irrevocably
            // fenced scope before treating its generation as blocked. No tool was dispatched.
            try { await runtime.CloseInteractiveSessionsAsync(agentId, runId, close.Token); }
            catch (Exception second) { throw new AggregateException("Foreground scope close could not be confirmed.", first, second); }
        }
    }

    // A run that ended while paused (cancelled, stopped, deleted): what its worker would have done at its end. Its
    // interactive sessions and Pod lease were already released when it paused.
    private async Task SettleDetachedRunAsync(RunProviderPauseStore.PausedRun run, CancellationToken stoppingToken)
    {
        var claim = new RunClaim(run.Id, run.OwnerUserId, run.ConversationId, run.ProviderId, run.ProviderName, run.ProviderType,
            null, run.ProviderModel, null, TimeSpan.FromSeconds(1), ParentConversationId: run.ParentConversationId,
            TeamConversationId: run.TeamConversationId);
        if (coding is not null) await coding.CommitTurnAsync(claim, stoppingToken);
        if (claim.IsSubagent && subagents is not null)
            await CleanupDiagnostic.TryPersistAsync(token => subagents.SettleAsync(claim.OwnerUserId, claim.Id, token), claim.Id,
                logger, stoppingToken);
        NotifySubagentParent(deltaBroadcaster, claim);
        deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
        deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
        wakeSignal.Signal();
        cronJobWakeSignal.Signal();
        conversationWakeSignal.Signal();
        voiceWakeSignal.RunCommitted();
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Run {RunId} ended while paused for provider {ProviderId}; its end was settled", run.Id, run.ProviderId);
    }

    private Task RecordRunCleanupFailureAsync(RunClaim claim, Exception exception, RunExecutionSettlement.Execution execution, RetainedExecRuntime runtime,
        bool serverStopping) =>
        SettleFailedCleanupAsync(_connectionString, _settlement, ownerRuntimes, subagents, deltaBroadcaster, logger,
            claim, execution, runtime.Generation, exception, serverStopping);

    /// <summary>
    /// A run's cleanup failed. Its conversation stays held only while something of the run can still be running, that is
    /// until the generation it used is proved stopped. A run that already proved its foreground scope closed or never
    /// reached an execution environment can release the conversation immediately and retry subagent bookkeeping.
    /// While the server stops (<paramref name="serverStopping"/>) the hold ends with this process, and what proves the run's
    /// commands stopped is the next start's generation recovery, which joins them before that generation admits anything
    /// (OwnerGenerationRecovery); the record says so instead of telling the person the conversation waits.
    /// </summary>
    internal static async Task SettleFailedCleanupAsync(string connectionString, RunExecutionSettlement settlement,
        IOwnerRuntimes ownerRuntimes, SubagentStore? subagents, AssistantDeltaBroadcaster broadcaster, ILogger logger,
        RunClaim claim, RunExecutionSettlement.Execution execution, Guid? generation, Exception exception, bool serverStopping = false)
    {
        using var diagnostic = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var unconfirmedGeneration = exception is PostSettlementCleanupException ? null : generation;
        bool stopped;
        var restartProves = unconfirmedGeneration is not null && serverStopping;
        if (restartProves)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception,
                "Could not confirm foreground command/interactive cleanup for run {RunId} while the server stops; the next start's execution recovery confirms it",
                claim.Id);
            stopped = false;
        }
        else if (unconfirmedGeneration is { } used)
        {
            if (logger.IsEnabled(LogLevel.Error)) logger.LogError(exception,
                "Could not confirm foreground command/interactive cleanup for run {RunId}; its conversation stays blocked until its execution environment is proved stopped",
                claim.Id);
            stopped = await ReleaseWithGenerationAsync(settlement, ownerRuntimes, subagents, broadcaster, logger, claim, execution, used);
        }
        else
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception,
                "Cleanup of run {RunId} failed after foreground execution was settled; its conversation is released",
                claim.Id);
            execution.ReleaseProvedStopped();
            stopped = true;
            if (claim.IsSubagent && subagents is not null && await CleanupDiagnostic.TryPersistAsync(
                    token => subagents.SettleAsync(claim.OwnerUserId, claim.Id, token), claim.Id, logger, diagnostic.Token))
                return;
        }
        if (await TryRecordCleanupFailureAsync(connectionString, claim.OwnerUserId, claim.Id, logger, diagnostic.Token, stopped,
                restartProves))
            broadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
        // A member's task is settled by the next start's recovery (SubagentStore.RecoverAsync); a quarantine note would outlive it.
        if (claim.IsSubagent && subagents is not null && !restartProves)
            await CleanupDiagnostic.TryPersistAsync(token => subagents.RecordCleanupFailureAsync(claim.OwnerUserId, claim.Id, token, stopped),
                claim.Id, logger, diagnostic.Token);
    }

    // Returns whether the generation was already proved stopped, which releases the conversation now. A row that left this
    // generation only ever does so through Stopped; otherwise the generation's own stop releases it later.
    private static async Task<bool> ReleaseWithGenerationAsync(RunExecutionSettlement settlement, IOwnerRuntimes ownerRuntimes,
        SubagentStore? subagents, AssistantDeltaBroadcaster broadcaster, ILogger logger, RunClaim claim,
        RunExecutionSettlement.Execution execution, Guid generation)
    {
        Func<Task>? settled = claim.IsSubagent && subagents is not null
            ? () => CleanupDiagnostic.TryPersistAsync(token => subagents.SettleAsync(claim.OwnerUserId, claim.Id, token), claim.Id, logger, CancellationToken.None)
            : null;
        settlement.QuarantineUntilGenerationEnds(execution, claim.OwnerUserId, generation, settled,
            () => broadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId));
        broadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        try
        {
            return (await ownerRuntimes.GetStatusAsync(claim.OwnerUserId, deadline.Token)).Generation != generation
                && await settlement.ReleaseAfterGenerationEndedAsync(claim.OwnerUserId, generation) > 0;
        }
        catch (Exception failure) when (failure is OperationCanceledException or NpgsqlException)
        {
            // The generation's own stop still releases it.
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "Could not read generation {Generation}'s state after a failed cleanup.", generation);
            return false;
        }
    }

    // A child's status, timing and latest provider rate are part of the snapshots of its parent conversation and of its
    // team's root (SubagentStore.ReadListAsync), so their changes notify both streams too.
    internal static void NotifySubagentParent(AssistantDeltaBroadcaster? broadcaster, RunClaim claim)
    {
        if (claim.ParentConversationId is not { } parent) return;
        broadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, parent);
        if (claim.TeamConversationId is { } team && team != parent) broadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, team);
    }

    internal const string ForegroundCleanupHistory = "Harness could not confirm foreground session cleanup at the time.";
    internal const string ForegroundCleanupWaiting = "Harness could not confirm foreground session cleanup." +
        " This conversation waits until its execution environment is proved stopped; queued work remains queued.";

    // stopped: nothing of the run can still be running (it used no execution environment, or that was proved stopped).
    // serverStopping: not proved, but the server is stopping, so the hold ends with it and the next start proves it.
    internal static Task<bool> TryRecordCleanupFailureAsync(
        string connectionString, Guid ownerUserId, Guid runId, ILogger logger, CancellationToken cancellationToken = default,
        bool stopped = false, bool serverStopping = false) =>
        CleanupDiagnostic.TryPersistAsync(async token =>
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
            var connection = ownerDb.Connection;
            await using var command = new NpgsqlCommand("""
                UPDATE runs
                SET error = CASE WHEN NULLIF(error, '') IS NULL THEN @error
                    WHEN char_length(error) + 1 + char_length(@error) <= 1000 THEN error || E'\n' || @error
                    ELSE error END
                WHERE id = @id AND owner_user_id = @owner;
                """, connection);
            command.Parameters.AddWithValue("id", runId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("error", stopped
                ? "Harness could not confirm this run's cleanup, but nothing of it is still running, so this conversation continues."
                : serverStopping
                    ? "Harness could not confirm this run's command cleanup before the server stopped. This does not hold the " +
                      "conversation: when the server starts again, it confirms those commands stopped before running anything in " +
                      "the execution environment."
                    : ForegroundCleanupHistory);
            await command.ExecuteNonQueryAsync(token);
        }, runId, logger, cancellationToken);

    /// <summary>The runs that may execute at once in the whole installation, whatever the providers offer (RunProviderPlaces).</summary>
    internal static int ReadMaxConcurrency(IConfiguration configuration) => ReadConcurrency(configuration, "RunWorker:MaxConcurrency", 64);

    internal static int ReadConcurrency(IConfiguration configuration, string key, int fallback)
    {
        if (configuration[key] is not { } value) return fallback;
        if (!int.TryParse(value, out var parsed) || parsed is < 1 or > 64)
            throw new InvalidOperationException($"Configuration '{key}' must be an integer from 1 to 64.");
        return parsed;
    }

    // Startup recovery spans every account in any state, one owner's transaction at a time: a failure
    // keeps the owners already recovered, and the next start retries the rest, since it is idempotent.
    internal static async Task FailInterruptedRunsAsync(
        string connectionString,
        CancellationToken cancellationToken = default,
        AssistantDeltaBroadcaster? deltaBroadcaster = null,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal = null)
    {
        foreach (var ownerUserId in await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken))
            await FailInterruptedRunsForOwnerAsync(
                connectionString, ownerUserId, cancellationToken, deltaBroadcaster, voiceOutboxWakeSignal);
    }

    private static async Task FailInterruptedRunsForOwnerAsync(
        string connectionString,
        Guid ownerUserId,
        CancellationToken cancellationToken,
        AssistantDeltaBroadcaster? deltaBroadcaster,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, requested_at)),
                error = CASE
                    WHEN status = 'pending' THEN 'Server restarted before this tool began.'
                    -- MCP names contain '__'; built-in names never do (McpToolNaming).
                    WHEN position('__' in COALESCE(provider_tool_name, '')) > 0 THEN @mcp_restart
                    ELSE 'Server restarted while this tool was executing.'
                END,
                provider_result_content = CASE
                    WHEN provider_turn_id IS NULL THEN provider_result_content
                    ELSE jsonb_build_object('error', CASE
                        WHEN status = 'pending' THEN 'Server restarted before this tool began.'
                        WHEN position('__' in COALESCE(provider_tool_name, '')) > 0 THEN @mcp_restart
                        ELSE 'Server restarted while this tool was executing.'
                    END)::text
                END
            WHERE owner_user_id = @owner AND status IN ('pending', 'running')
              AND EXISTS (
                  SELECT 1 FROM runs
                  WHERE runs.id = tool_executions.run_id AND runs.owner_user_id = @owner
                    AND runs.status = 'running' AND runs.provider_wait_since IS NULL);

            WITH interrupted_runs AS (
                UPDATE runs
                SET status = CASE WHEN EXISTS (
                        SELECT 1 FROM cron_job_runs cr
                        WHERE cr.run_id=runs.id AND cr.cancellation_requested_at IS NOT NULL
                    ) THEN 'cancelled' ELSE 'failed' END,
                    completed_at = GREATEST(clock_timestamp(), started_at),
                    error = CASE WHEN EXISTS (
                        SELECT 1 FROM cron_job_runs cr
                        WHERE cr.run_id=runs.id AND cr.cancellation_requested_at IS NOT NULL
                    ) THEN NULL ELSE 'Server restarted while this run was executing.' END
                -- A run paused for its provider had no executor to lose: it keeps waiting (ProviderOutage.cs).
                WHERE owner_user_id = @owner AND status = 'running' AND provider_wait_since IS NULL
                RETURNING id, owner_user_id, conversation_id, channel_origin_event_id, status
            ), recovery_wakes AS (
                INSERT INTO conversation_wakes (
                    id, owner_user_id, conversation_id, kind, source_id,
                    content, wake_at, channel_origin_event_id)
                SELECT gen_random_uuid(), owner_user_id, conversation_id, 'runtime', id,
                    @recovery_notice || id::text, clock_timestamp(), channel_origin_event_id
                FROM interrupted_runs
                WHERE status='failed'
                  -- The scheduler owns recovery of its directly admitted invocation.
                  AND NOT EXISTS (SELECT 1 FROM cron_job_runs cr WHERE cr.run_id=interrupted_runs.id)
                ON CONFLICT (kind, source_id) DO NOTHING
            ), cleared_continuations AS (
                UPDATE execution_scopes c
                SET provider_continuation_id = NULL,
                    provider_continuation_fingerprint = NULL
                FROM interrupted_runs interrupted
                WHERE c.id = (SELECT execution_scope_id FROM runs WHERE id=interrupted.id)
                  AND c.owner_user_id = interrupted.owner_user_id
                RETURNING c.owner_user_id, c.conversation_id
            ), interrupted_compactions AS (
                UPDATE conversation_compactions
                SET status = 'failed', completed_at = clock_timestamp(),
                    error = 'Server restarted while context summarization was running; verbatim context was retained.'
                WHERE owner_user_id = @owner AND status = 'pending'
                RETURNING owner_user_id, conversation_id
            )
            SELECT conversation_id FROM cleared_continuations
            UNION
            SELECT conversation_id FROM interrupted_compactions;
            """;

        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("recovery_notice", InterruptedRunRecoveryNotice);
        command.Parameters.AddWithValue("mcp_restart", "Server restarted while this MCP tool was executing. "
            + McpToolExecutor.UncertainOutcome(null));
        var changed = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (reader.FieldCount == 0 && await reader.NextResultAsync(cancellationToken))
            {
            }
            while (await reader.ReadAsync(cancellationToken))
                changed.Add(reader.GetGuid(0));
        }
        await transaction.CommitAsync(cancellationToken);
        // Failure, tool outcomes, continuation invalidation and recovery wake commit together.
        voiceOutboxWakeSignal?.RunCommitted();
        foreach (var conversationId in changed)
            deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
    }

    // One claim per call. The rotation hands the next free worker to the next owner with due work,
    // whatever another owner has queued, within the existing worker count. An owner's runs keep their
    // FIFO order among those whose provider has a place for them (places; null: every run has one). Only
    // active accounts start work (spec 8.3), and only those with a queued run are visited.
    internal static async Task<RunClaim?> ClaimAsync(
        string connectionString,
        CancellationToken cancellationToken = default,
        Guid[]? unsettledConversations = null,
        Guid[]? deletingAgents = null,
        Guid[]? deletingConversationRoots = null,
        OwnerRotation? rotation = null,
        RunProviderPlaces? places = null)
    {
        rotation ??= new();
        foreach (var ownerUserId in rotation.Order(await AccountDirectory.OwnersWithQueuedRunsAsync(connectionString, cancellationToken)))
        {
            RunClaim? claim;
            try
            {
                claim = await ClaimForOwnerAsync(connectionString, ownerUserId, cancellationToken,
                    unsettledConversations, deletingAgents, deletingConversationRoots, places);
            }
            catch
            {
                rotation.Served(ownerUserId); // The next pass starts after an owner whose claim fails, not with it.
                throw;
            }
            if (claim is null) continue;
            rotation.Served(ownerUserId);
            return claim;
        }
        return null;
    }

    internal static async Task<RunClaim?> ClaimForOwnerAsync(
        string connectionString,
        Guid ownerUserId,
        CancellationToken cancellationToken,
        Guid[]? unsettledConversations,
        Guid[]? deletingAgents,
        Guid[]? deletingConversationRoots,
        RunProviderPlaces? places = null)
    {
        // A provider first seen by the claim itself is not in this list and waits for the next look, which its admission signalled.
        const string waitingSql = """
            SELECT DISTINCT ON (provider_id, provider_base_url) provider_id, owner_user_id, provider_name, provider_type,
                   provider_base_url, provider_model, provider_request_timeout_seconds
            FROM runs
            WHERE owner_user_id=@owner
              AND (status='queued' OR status='running' AND provider_wait_since IS NOT NULL AND provider_wait_resume_at <= clock_timestamp());
            """ + ProviderRequestsAtOnce.StatedSql;
        // Whether the run's provider has a place for it: any run, or only one that is not a subagent's.
        const string roomSql = """
            (@all_providers OR EXISTS (
                SELECT 1 FROM unnest(@room_providers::uuid[], @room_urls::text[], @room_any::boolean[]) AS room(provider_id, base_url, any_run)
                WHERE room.provider_id=r.provider_id AND room.base_url IS NOT DISTINCT FROM r.provider_base_url
                  AND (room.any_run OR NOT EXISTS (SELECT 1 FROM team_members WHERE conversation_id=r.conversation_id))))
            """;
        var sql = $"""
            -- Holds the account row until this claim commits, so a disablement either waits for it and then finds the run
            -- to cancel, or committed first and this claims nothing (spec 16.3).
            WITH authority AS MATERIALIZED (
                SELECT 1 FROM users WHERE id=@owner AND state='active' FOR KEY SHARE
            ), resumed AS MATERIALIZED (
                -- A run paused for its provider is claimed again once the provider answers (ProviderOutage.cs), ahead of
                -- queued runs (it started first). It already started: the start gates of queued runs do not apply, and its
                -- execution authority is rechecked when it runs. Its own branch reads its own partial index.
                SELECT r.id, c.agent_id, scope.kind='isolated' AS isolated, r.provider_wait_state::text AS resume_state
                FROM runs r
                INNER JOIN conversations c
                    ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
                INNER JOIN execution_scopes scope ON scope.id=r.execution_scope_id
                    AND scope.kind<>'legacy_unknown'
                WHERE r.owner_user_id = @owner
                  AND EXISTS (SELECT 1 FROM authority)
                  AND NOT (r.conversation_id = ANY(@unsettled_conversations))
                  AND NOT (c.agent_id = ANY(@deleting_agents))
                  AND (cardinality(@deleting_roots)=0 OR NOT EXISTS (
                      WITH RECURSIVE ancestors(id) AS (
                          SELECT r.conversation_id
                          UNION
                          SELECT member.parent_conversation_id
                          FROM team_members member JOIN ancestors ancestor
                            ON member.conversation_id=ancestor.id
                          WHERE member.owner_user_id=r.owner_user_id
                      )
                      SELECT 1 FROM ancestors WHERE id=ANY(@deleting_roots)))
                  AND r.status = 'running' AND r.provider_wait_since IS NOT NULL
                  AND r.provider_wait_resume_at <= clock_timestamp()
                  AND {roomSql}
                  AND {EsphomeVoiceLineage.RunCurrentSql("r")}
                ORDER BY r.created_at, r.id
                FOR NO KEY UPDATE OF r SKIP LOCKED
                LIMIT 1
            ), queued AS MATERIALIZED (
                SELECT r.id, c.agent_id, scope.kind='isolated' AS isolated, NULL::text AS resume_state
                FROM runs r
                INNER JOIN conversations c
                    ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
                INNER JOIN execution_scopes scope ON scope.id=r.execution_scope_id
                    AND scope.kind<>'legacy_unknown'
                WHERE r.owner_user_id = @owner
                  AND EXISTS (SELECT 1 FROM authority)
                  AND NOT (r.conversation_id = ANY(@unsettled_conversations))
                  AND NOT (c.agent_id = ANY(@deleting_agents))
                  AND (cardinality(@deleting_roots)=0 OR NOT EXISTS (
                      WITH RECURSIVE ancestors(id) AS (
                          SELECT r.conversation_id
                          UNION
                          SELECT member.parent_conversation_id
                          FROM team_members member JOIN ancestors ancestor
                            ON member.conversation_id=ancestor.id
                          WHERE member.owner_user_id=r.owner_user_id
                      )
                      SELECT 1 FROM ancestors WHERE id=ANY(@deleting_roots)))
                  AND r.status = 'queued' AND NOT EXISTS (SELECT 1 FROM resumed)
                  AND {roomSql}
                  AND {EsphomeVoiceLineage.RunCurrentSql("r")}
                  -- Channel-originated work starts only while the route that admitted it is live (spec 10.3).
                  AND (r.channel_origin_event_id IS NULL OR EXISTS (
                      SELECT 1 FROM channel_inbound_events origin
                      WHERE origin.id=r.channel_origin_event_id AND origin.owner_user_id=r.owner_user_id
                        AND harness_channel_lineage_current(origin.binding_id, origin.route_generation, origin.connection_generation)))
                  -- An activation starts only while every run above it stands and its team's token budget lasts
                  -- (SubagentStore.ReportOwnerAsync cancels it, with the reason, otherwise).
                  AND NOT EXISTS(SELECT 1 FROM subagent_tasks child JOIN team_members child_member ON child_member.id=child.member_id
                      WHERE child.id=r.id AND
                        (NOT harness_activation_live(child.id)
                         OR {SubagentStore.OverBudgetSql("child_member.team_conversation_id")}))
                ORDER BY r.created_at, r.id
                -- The claim changes no key column, so NO KEY UPDATE: a foreign-key check holding the queued row
                -- (FOR KEY SHARE, for example a message inserted for it) does not make the claim skip it.
                FOR NO KEY UPDATE OF r SKIP LOCKED
                LIMIT 1
            ), candidate AS (
                SELECT * FROM resumed UNION ALL SELECT * FROM queued
            )
            UPDATE runs AS r
            SET status = 'running', started_at = COALESCE(r.started_at, clock_timestamp()),
                provider_wait_since = NULL, provider_wait_resume_at = NULL, provider_wait_state = NULL,
                -- The run's MCP catalogue (docs/mcp.md#run-snapshot); a recovered or resumed run keeps its own.
                mcp_tools = COALESCE(r.mcp_tools, harness_mcp_run_tools(r.owner_user_id, r.conversation_id)),
                mcp_instructions = COALESCE(r.mcp_instructions, harness_mcp_run_instructions(r.owner_user_id, r.conversation_id)),
                -- The selection's revision that snapshot has, of the same statement: a later save has a higher one.
                mcp_selection_revision = CASE WHEN r.mcp_tools IS NULL THEN harness_mcp_selection_revision(r.conversation_id)
                    ELSE COALESCE(r.mcp_selection_revision, 0) END,
                -- Its multi-user channel prompt block (MultiUserChannel), kept the same way.
                multi_user_channel = COALESCE(r.multi_user_channel, harness_multi_user_conversation(r.owner_user_id, r.conversation_id)),
                -- Its default node and scope (companion specification 17.2). A null scope means not yet
                -- snapshotted; a null node means Harness, so the scope decides, as a resumed run keeps its own.
                default_node_id = CASE WHEN r.node_scope IS NULL
                    THEN (SELECT node_id FROM harness_node_selection(r.owner_user_id, r.conversation_id))
                    ELSE r.default_node_id END,
                node_scope = COALESCE(r.node_scope, (SELECT scope FROM harness_node_selection(r.owner_user_id, r.conversation_id))),
                -- Its channel tool switches (ChannelToolSwitches) and, in a multi-user conversation, the memory retrieval
                -- tools (MultiUserMemoryLookups), kept the same way.
                disabled_tools = COALESCE(r.disabled_tools,
                    (SELECT voice.disabled_tools || 'ledger'::text FROM esphome_voice_devices voice
                     WHERE voice.owner_user_id=r.owner_user_id AND voice.conversation_id=r.conversation_id AND NOT voice.needs_private_conversation),
                    harness_run_tool_exclusions(r.owner_user_id, r.conversation_id))
            FROM candidate
            WHERE r.id = candidate.id
            RETURNING r.id, r.owner_user_id, r.conversation_id, r.provider_id, r.provider_name,
                      r.provider_type, r.provider_base_url, r.provider_model,
                      r.provider_reasoning_effort, r.provider_request_timeout_seconds,
                      r.provider_configuration::text, candidate.agent_id,
                      candidate.isolated, (SELECT parent_conversation_id FROM team_members WHERE conversation_id=r.conversation_id),
                      r.step_limit,
                      {CompactedHistoryPayload.OmitSql("r.execution_scope_id")},
                      r.default_node_id, r.node_scope, r.disabled_tools,
                      EXISTS (SELECT 1 FROM cron_jobs job WHERE job.conversation_id=r.conversation_id),
                      candidate.resume_state,
                      COALESCE((SELECT delegates FROM team_members WHERE conversation_id=r.conversation_id), FALSE),
                      -- A cron run's limit; the scheduler cancels it at started_at plus that (CronJobStore's timeout wake).
                      (SELECT job.max_run_duration_seconds FROM cron_job_runs cr
                          JOIN cron_jobs job ON job.id=cr.cron_job_id AND job.owner_user_id=cr.owner_user_id
                          WHERE cr.run_id=r.id AND cr.owner_user_id=r.owner_user_id),
                      r.started_at,
                      (SELECT team_conversation_id FROM team_members WHERE conversation_id=r.conversation_id),
                      {AgentHeartbeat.ConversationSql("r.conversation_id")},
                      (SELECT background_after_seconds FROM agents WHERE id=candidate.agent_id);
            """;

        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var room = new List<(Guid Provider, string? Url, bool Any)>();
        if (places is not null)
        {
            await using var waiting = new NpgsqlCommand(waitingSql, ownerDb.Connection, ownerDb.Transaction);
            waiting.Parameters.AddWithValue("owner", ownerUserId);
            await waiting.PrepareAsync(cancellationToken);
            var wanted = new List<ProviderConfig>();
            Dictionary<string, int> stated;
            await using (var providers = await waiting.ExecuteReaderAsync(cancellationToken))
            {
                while (await providers.ReadAsync(cancellationToken))
                {
                    var url = providers.IsDBNull(4) ? null : providers.GetString(4);
                    wanted.Add(new ProviderConfig(providers.GetGuid(0), providers.GetGuid(1), providers.GetString(2), providers.GetString(3),
                        url is null ? null : new Uri(url), providers.GetString(5), TimeSpan.FromSeconds(providers.GetInt32(6)),
                        Enabled: true, DisplayOrder: 0));
                }
                await providers.NextResultAsync(cancellationToken);
                stated = await ProviderRequestsAtOnce.ReadStatedAsync(providers, cancellationToken);
            }
            foreach (var provider in wanted)
                if (places.RoomFor(provider, cancellationToken, stated.TryGetValue(RunProviderPlaces.ServerKey(provider), out var requests) ? requests : null)
                    is var found and not RunRoom.None)
                    room.Add((provider.Id, provider.BaseUrl?.OriginalString, found == RunRoom.Any));
            if (room.Count == 0) return null;
        }
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("all_providers", places is null);
        command.Parameters.AddWithValue("room_providers", NpgsqlDbType.Array | NpgsqlDbType.Uuid, room.Select(item => item.Provider).ToArray());
        command.Parameters.AddWithValue("room_urls", NpgsqlDbType.Array | NpgsqlDbType.Text, room.Select(item => item.Url).ToArray());
        command.Parameters.AddWithValue("room_any", NpgsqlDbType.Array | NpgsqlDbType.Boolean, room.Select(item => item.Any).ToArray());
        command.Parameters.AddWithValue("unsettled_conversations",
            NpgsqlDbType.Array | NpgsqlDbType.Uuid, unsettledConversations ?? []);
        command.Parameters.AddWithValue("deleting_agents",
            NpgsqlDbType.Array | NpgsqlDbType.Uuid, deletingAgents ?? []);
        command.Parameters.AddWithValue("deleting_roots",
            NpgsqlDbType.Array | NpgsqlDbType.Uuid, deletingConversationRoots ?? []);
        // Prepared: PostgreSQL then keeps its generic plan instead of planning the claim (2 ms) at every attempt.
        await command.PrepareAsync(cancellationToken);
        RunClaim? claim;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            claim = await reader.ReadAsync(cancellationToken)
                ? new RunClaim(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    reader.GetGuid(3), reader.GetString(4), reader.GetString(5),
                    reader.IsDBNull(6) ? null : new Uri(reader.GetString(6)),
                    reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                    TimeSpan.FromSeconds(reader.GetInt32(9)), reader.GetString(10), reader.GetGuid(11),
                    reader.GetBoolean(12), reader.IsDBNull(13) ? null : reader.GetGuid(13),
                    reader.IsDBNull(14) ? null : reader.GetInt32(14), !reader.IsDBNull(15) && reader.GetBoolean(15),
                    reader.IsDBNull(16) ? null : reader.GetGuid(16), reader.IsDBNull(17) ? NodeScopes.AnyDevice : reader.GetString(17),
                    reader.IsDBNull(18) ? null : ChannelToolSwitches.Set(reader.GetFieldValue<string[]>(18)),
                    reader.GetBoolean(19), reader.IsDBNull(20) ? null : reader.GetString(20), reader.GetBoolean(21),
                    reader.IsDBNull(22) ? null : reader.GetDateTime(23).AddSeconds(reader.GetInt32(22)),
                    reader.IsDBNull(22) ? null : reader.GetInt32(22), reader.IsDBNull(24) ? null : reader.GetGuid(24),
                    reader.GetBoolean(25), reader.IsDBNull(26) ? null : reader.GetInt32(26))
                : null;
        if (claim is not null)
            await ClaimCommit.CommitAsync(connectionString, ownerDb,
                "SELECT started_at IS NOT NULL AND provider_wait_since IS NULL FROM runs WHERE id=@id FOR NO KEY UPDATE NOWAIT",
                claim.Id, cancellationToken);
        return claim;
    }

    // Shared by provider admission, runtime status frame recording and the
    // pending -> running tool transition. Parent success is allowed: a parent
    // may have yielded while children finish. Each check is an admission
    // boundary, not a claim to undo admitted effects.
    // The owner's account is read live at every boundary this guards (spec 16.2): a provider request, a tool start, a frame.
    // A subagent activation (subagent_tasks, keyed by its run) is bounded by the runs above it (harness_activation_live) and
    // the activation limit.
    internal static readonly string ExecutionAuthoritySql = $"""
        run.status='running'
        AND EXISTS(SELECT 1 FROM users account WHERE account.id=run.owner_user_id AND account.state='active')
        AND {EsphomeVoiceLineage.RunCurrentSql("run")}
        AND NOT EXISTS(SELECT 1 FROM subagent_tasks child WHERE child.id=run.id AND
                (NOT harness_activation_live(child.id) OR {SubagentSettings.ExpiredSql("run")}))
        AND NOT EXISTS(SELECT 1 FROM cron_job_runs scheduled
            WHERE scheduled.run_id=run.id AND scheduled.cancellation_requested_at IS NOT NULL)
        """;

    internal static async Task EnsureClaimExecutionEligibleAsync(
        string connectionString,
        Guid ownerUserId,
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT EXISTS(SELECT 1 FROM runs run
                WHERE run.id=@run_id AND run.owner_user_id=@owner_user_id
                    AND {ExecutionAuthoritySql});
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("run_id", runId);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new OperationCanceledException(
                "Run was cancelled or its execution authority expired before admitting new work.", cancellationToken);
    }

    internal static async Task ExecuteClaimedRunAsync(
        string connectionString,
        WorkspaceSettings workspaceSettings,
        RunClaim claim,
        IProviderTurnExecutor providerTurnExecutor,
        IProviderPromptMetricsCapability? providerPromptMetrics,
        ProviderCapabilities providerCapabilities,
        AssistantDeltaBroadcaster? deltaBroadcaster = null,
        CancellationToken cancellationToken = default,
        MemoryStore? memoryStore = null,
        MemoryWikiStore? memoryWikiStore = null,
        MemoryEditQueue? memoryEditQueue = null,
        ToolPairCompactionMaintenance? toolPairCompactionMaintenance = null,
        DateTime? maintenanceAsOf = null,
        ExecJobStore? execJobStore = null,
        ILogger<RunWorker>? logger = null,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor = null,
        string providerDisplayName = "Provider",
        IProviderNativeContinuationCapability? providerNativeContinuation = null,
        IExecRuntime? execRuntime = null,
        ConversationCompactionMaintenance? conversationCompactionMaintenance = null,
        RuntimeContextStatusService? runtimeContextStatusService = null,
        IProviderRuntimeSystemMessageCapability? providerRuntimeSystemMessage = null,
        CronJobStore? cronJobStore = null,
        IProviderRegistryReader? providerRegistry = null,
        CronJobWakeSignal? cronJobWakeSignal = null,
        TimeProvider? timeProvider = null,
        RunActivityTracker? activityTracker = null,
        IRunSteeringSource? steering = null,
        ConversationWakeStore? conversationWakeStore = null,
        AssistantAttachmentService? assistantAttachments = null,
        ContextStatusService? contextStatusService = null,
        SkillStore? skillStore = null,
        SkillProviderActivity? skillActivity = null,
        SubagentStore? subagents = null,
        WebSearchService? webSearch = null,
        ICloakToolService? cloakTools = null,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal = null,
        WebFetchService? webFetch = null,
        ExecutionRootResolver? executionRoots = null,
        UserNotificationBroadcaster? notificationBroadcaster = null,
        ToolCallPolicyChain? toolPolicy = null,
        CodingRunHooks? coding = null,
        LanguageToolService? languageTools = null,
        McpToolExecutor? mcpTools = null,
        NodeToolService? nodeTools = null,
        SshService? ssh = null,
        RunProviderPauses? pauses = null,
        ActiveMemoryService? activeMemory = null,
        IOwnerRuntimes? ownerRuntimes = null,
        EbayService? ebay = null,
        PromptTokenBounds? promptBounds = null,
        RunProviderPlaces.Place? place = null,
        ForegroundCommands? foregroundCommands = null)
    {
        // A paused run the tracker could not let continue (its provider was disabled, removed or changed model) ends
        // here, its interrupted output saved exactly as a failure saves partial output, before anything is sent.
        var resume = claim.Resume;
        if (resume?.Failure is { } resumeFailure)
        {
            if (resume.Partial is { } interrupted)
                await PersistPartialProviderTurnAsync(connectionString, claim, resume.RunSequence,
                    new HarnessPartialTurn(interrupted.Content, interrupted.Reasoning), cancellationToken);
            throw new InvalidOperationException(resumeFailure);
        }
        // A provider that is already down gets no request: the run waits for it with the others, and its conversation says so.
        if (pauses?.Tracker.Get(claim.ProviderId) is { } down)
            throw await PauseHeldRunAsync(pauses, connectionString, claim, claim.Provider, new(down), resume ?? new(), logger, cancellationToken);
        // Desktop ownership, interactive device sessions and the origin shown on the device: this run's alone.
        await using var nodeSession = nodeTools?.OpenRun(claim);
        // The run's MCP tools are its snapshot (runs.mcp_tools). The deferred loop below can take in a change of the selection
        // at a step (docs/mcp.md#changes-during-a-run). A native agent's tools are fixed for the run, and a subagent waits for its
        // next run, so that one change does not make every prompt of a team be read again.
        var mcpSelection = mcpTools is null || claim.IsSubagent || (providerCapabilities & ProviderCapabilities.InlineToolExecution) != 0
            ? null : new McpRunSelection(connectionString, claim);
        McpRunCatalog mcpCatalog;
        bool heard;
        await using (var scope = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken))
        {
            mcpCatalog = await McpRunCatalog.LoadAsync(scope.Connection, scope.Transaction, claim.OwnerUserId, claim.ConversationId, claim.Id,
                cancellationToken);
            heard = await VoiceChannel.LoadAsync(scope.Connection, scope.Transaction, claim.OwnerUserId, claim.ConversationId, claim.IsSubagent,
                cancellationToken);
        }
        var toolCatalog = new ConversationToolCatalog(claim.IsSubagent, cloakTools, claim.OwnerUserId, claim.ConversationId,
            languageTools is null ? null : (connection, transaction, token) =>
                LanguagePackStore.AnyInstalledAsync(connectionString, token, connection, transaction), mcpCatalog,
            nodeTools is null ? null : (connection, transaction, token) => NodeSelectionStore.HasNodeToolsAsync(
                connection, transaction, claim.OwnerUserId, claim.DefaultNodeId, claim.NodeScope, token),
            ssh is null ? null : (connection, transaction, token) =>
                SshStore.HasEnabledHostsAsync(connection, transaction, claim.OwnerUserId, token),
            claim.DisabledTools, connectionString,
            assistantAttachments?.GeneratesAudio == true ? AudioGenerationAvailability.ConfiguredAsync : null,
            claim.MemberDelegates, ebay is null ? null : EbaySettingsStore.ConfiguredAsync, mcpSelection);
        await toolCatalog.RefreshAsync(cancellationToken);
        var dynamicCatalog = claim.IsSubagent || cloakTools is not null || coding is not null || languageTools is not null
            || nodeTools is not null || ssh is not null || assistantAttachments?.GeneratesAudio == true || ebay is not null
            || claim.DisabledTools.Count > 0 || mcpCatalog.Tools.Count > 0 || mcpSelection is not null;
        if (providerPromptMetrics is not null && dynamicCatalog)
            providerPromptMetrics = new ConversationPromptMetrics(providerPromptMetrics, () => toolCatalog.Tools);
        if (providerRuntimeSystemMessage is not null && dynamicCatalog)
            providerRuntimeSystemMessage = new ConversationRuntimeSystemMessage(providerRuntimeSystemMessage, () => toolCatalog.Tools);
        var provider = claim.Provider;
        var usesNativeContinuation = (providerCapabilities & ProviderCapabilities.NativeContinuation) != 0;
        var usesInlineTools = (providerCapabilities & ProviderCapabilities.InlineToolExecution) != 0;
        async Task<string> ReadContinuationScopeAsync()
        {
            var capability = providerNativeContinuation
                ?? throw new UnsupportedProviderCapabilityException(
                    provider.Type, nameof(IProviderNativeContinuationCapability));
            return ProviderResultContract.ValidateContinuationScope(
                await capability.GetContinuationScopeAsync(provider, cancellationToken));
        }

        // Codex validates this account fence under its native turn lease. Capturing it before
        // model discovery keeps a concurrent sign-in from admitting stale model capabilities.
        string? continuationScope = provider.Type == ProviderTypes.Codex && usesNativeContinuation && usesInlineTools
            ? await ReadContinuationScopeAsync()
            : null;
        HarnessProviderModelSupport modelSupport;
        try
        {
            // A run waits up to a minute for a provider that is slow to say what its template does (ThinkingControlDiscovery).
            // Someone who listens would hear a minute of silence: there it asks as the pages do, for a few seconds.
            modelSupport = HarnessProviderModelSupport.Validate(heard && !usesNativeContinuation && providerPromptMetrics is not null
                ? await providerPromptMetrics.GetModelSupportAsync(provider, cancellationToken)
                : await providerTurnExecutor.GetModelSupportAsync(provider, cancellationToken));
        }
        catch (Exception exception) when (PreTurnOutage(pauses, provider, exception, cancellationToken) is { } outage)
        {
            if (outage.Kind == ProviderTransientRetry.FailureKind.RateLimited) place?.Refused(outage.RetryAfter);
            throw await PauseRunAsync(pauses!, connectionString, claim, provider, outage, resume ?? new() { InputOpen = true }, logger, cancellationToken);
        }
        if (provider.Type == ProviderTypes.Codex
            && claim.ProviderReasoningEffort is { } effort
            && modelSupport.ReasoningEfforts is { } supportedEfforts
            && !supportedEfforts.Contains(effort, StringComparer.Ordinal))
            throw new ProviderUnavailableException(
                "The saved reasoning effort is no longer offered by the selected Codex model. Choose a supported effort or Provider default.");
        var replayPolicy = (providerCapabilities & ProviderCapabilities.NativeContinuation) != 0
            ? ProviderReasoningReplayPolicy.Unknown : modelSupport.ReplayPolicy;
        // Passive restart notices must reach native as well as deferred providers
        // on the next natural turn, before context loading.
        // A resumed run repeats its interrupted call, which is not a new turn, unless it paused before its first call.
        // The long events it was queued for (LongWakes) join its input too: at once by an estimate when its provider keeps its
        // own context, otherwise below, once its prompt can be counted.
        IReadOnlyList<WithheldWake> longEvents = [];
        if (conversationWakeStore is not null && resume is null or { InputOpen: true })
        {
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var notice = usesInlineTools
                ? await conversationWakeStore.DeliverByEstimateAsync(claim, now, cancellationToken)
                : await conversationWakeStore.TryDeliverAtProviderBoundaryAsync(claim, now, cancellationToken, passiveOnly: true, room: WakeRoom.None);
            if (notice is { Count: > 0 })
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
            if (!usesInlineTools) longEvents = notice?.Withheld ?? [];
        }
        // A resumed run already did its start-of-run maintenance; boundary maintenance still applies.
        var maintains = resume is null && (toolPairCompactionMaintenance is not null || conversationCompactionMaintenance is not null);
        // What admission needs besides the prompt, begun beside the load: the settings, read once per step, and the provider's window.
        var stepSettings = runtimeSettingsAccessor is null ? null : new StepSettings(runtimeSettingsAccessor);
        stepSettings?.Begin(cancellationToken);
        var servedWindow = !maintains || conversationCompactionMaintenance is null || usesNativeContinuation || providerPromptMetrics is null ? null
            : ReadContextMaximumAsync(providerPromptMetrics, provider, cancellationToken);
        var compactedAtStart = false;
        // Without a size to judge by, only the passes can tell whether they have anything to do.
        if (maintains && (servedWindow is null || stepSettings is null)) await MaintainAtStartAsync();
        RunContext context;
        try
        {
            if (maintains && toolPairCompactionMaintenance is not null)
                await ToolPairCompactionMaintenance.RetireExpiredRawPayloadsAsync(connectionString, claim.OwnerUserId, claim.ConversationId,
                    maintenanceAsOf ?? DateTime.UtcNow, cancellationToken);
            context = await LoadAsync();
        }
        catch (Exception exception) when (maintains && exception is not OperationCanceledException)
        {
            // Larger than a request may be, which only maintenance can change; or its own failure, which it reports.
            await MaintainAtStartAsync();
            context = await LoadAsync();
        }
        Task<RunContext> LoadAsync() => LoadContextAsync(connectionString, claim, cancellationToken,
            omitCompactedPayloads: claim.OmitCompactedPayloads || compactedAtStart,
            replayPolicy: replayPolicy,
            maximumContentBytes: HarnessProviderLimits.ConversationContextContentBytes((providerCapabilities & ProviderCapabilities.NativeContinuation) != 0));
        // Each pass reads the whole conversation again.
        async Task MaintainAtStartAsync()
        {
            maintains = false;
            if (toolPairCompactionMaintenance is not null)
                await toolPairCompactionMaintenance.TryMaintainConversationAsync(claim.OwnerUserId, claim.ConversationId, provider,
                    maintenanceAsOf ?? DateTime.UtcNow, cancellationToken, claim.Id, claim.OmitCompactedPayloads);
            if (conversationCompactionMaintenance is not null)
                compactedAtStart = await conversationCompactionMaintenance.TryMaintainConversationAsync(claim.OwnerUserId,
                    claim.ConversationId, claim.Id, provider, cancellationToken, claim.OmitCompactedPayloads);
        }
        Task PrepareReasoningAsync(List<HarnessMessage> input, CancellationToken token) => HarnessReasoningReplay.MaterializeAsync(
            input, replayPolicy, connectionString, claim.OwnerUserId, claim.ConversationId, context.ScopeId, token);
        var contextTools = new ContextToolSession(contextStatusService, context,
            (providerCapabilities & ProviderCapabilities.NativeContinuation) != 0,
            timeProvider ?? TimeProvider.System, conversationCompactionMaintenance is not null);
        // The run's single root derivation. The hosted worker always supplies its
        // resolver; direct callers without coding projects resolve agent roots.
        executionRoots ??= new(workspaceSettings, NoCodingRootSource.Instance);
        var resolvedRoot = await executionRoots.ResolveAsync(claim.OwnerUserId, context.AgentId, claim.ConversationId, cancellationToken);
        // A coding run prepares its worktree before the provider call (creates it, writes the repository's exclude list), so it
        // waits for the owner's startup recovery first (IOwnerRuntimes.WaitStartupRecoveredAsync); every tool waits in
        // ExecuteAcceptedToolAsync. A run that only talks to its provider never waits.
        if (coding is not null && resolvedRoot.Kind == ExecutionRootKind.Worktree && ownerRuntimes is not null)
            await ownerRuntimes.WaitStartupRecoveredAsync(claim.OwnerUserId, cancellationToken);
        if (coding is not null) await coding.EnsureWorktreeAsync(claim.OwnerUserId, resolvedRoot, cancellationToken);
        var executionRoot = executionRoots.Prepare(resolvedRoot);
        var workspace = executionRoot.ServerPath;
        // Coding overlay: the git tools join the catalogue before any request is prepared.
        var codingSession = coding is null ? null : await coding.OpenAsync(claim, executionRoot, cancellationToken);
        if (codingSession is not null)
        {
            toolCatalog.Coding = true;
            toolCatalog.OwnWorktree = codingSession.Worktree.ConversationId == claim.ConversationId;
            await toolCatalog.RefreshAsync(cancellationToken, recent: true);
            contextTools.Coding = codingSession;
        }
        var bounds = new RunPromptBounds(promptBounds ?? new(),
            PromptTokenBounds.Identity.From(context.ScopeId, provider, claim.ProviderReasoningEffort, replayPolicy),
            () => toolCatalog.Tools, conversationCompactionMaintenance is null ? null : conversationCompactionMaintenance.IsUnderPressure, claim.Id);
        // At most starts the loaded context is known to have room, and neither pass has anything to do.
        if (maintains && !await HasRoomAtStartAsync())
        {
            await MaintainAtStartAsync();
            context = await LoadAsync();
        }
        // By the last exact count and what came since, else by a count of its own. A provider that cannot be asked, or that has
        // no counts, is left to maintenance and to the request's admission.
        async Task<bool> HasRoomAtStartAsync()
        {
            if (context.MaintenanceFailed) return false;
            try
            {
                var maximum = await servedWindow!;
                var reserved = (await stepSettings!.GetAsync(cancellationToken)).ReservedCompletionTokens;
                if (bounds.HasRoom(context.Messages, maximum, reserved) || bounds.HasRoomAsLoaded(context.Messages, maximum, reserved)) return true;
                // With the guidance that is put back into it, as the passes count it.
                var counted = SkillContextSession.Project(context.Messages, await SkillContextSession.LoadRetainedAsync(connectionString,
                    claim.OwnerUserId, context.AgentId, context.ScopeId,
                    SkillContextSession.WindowKey(context.Compaction?.Id, provider, claim.ProviderReasoningEffort), cancellationToken));
                await PrepareReasoningAsync(counted, cancellationToken);
                var tokens = ProviderResultContract.ValidatePromptTokenCount(await providerPromptMetrics!.CountPromptTokensAsync(provider, counted,
                    HarnessToolChoice.Auto, toolCatalog.Tools, new HarnessPromptMeasurementOptions(claim.ProviderReasoningEffort), cancellationToken));
                bounds.Record(counted, tokens);
                return !conversationCompactionMaintenance!.IsUnderPressure(tokens, maximum, reserved);
            }
            catch (Exception error) when (IsProviderReadFailure(error, cancellationToken)) { return false; }
        }
        // Skills are selected last, from what is read beside the rest of the preparation. Events that wait for room can still compact
        // the history, and with it the window that holds the skills.
        SkillContextSession? skillSession = null;
        if (skillStore is not null && !usesInlineTools && longEvents.Count == 0) skillSession = StartSkills();
        SkillContextSession StartSkills() => SkillContextSession.Start(connectionString, skillStore, claim, provider, context.AgentId, context.ScopeId,
            context.Compaction?.Id, context.CurrentRunMessages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.Content ?? "",
            cancellationToken);
        // Active memory first: its note is the innermost frame of the run's input, so the other frames wrap it.
        if (activeMemory is not null && resume is null)
            context = await DeliverActiveMemoryAsync(activeMemory, claim, context, cancellationToken);
        // Every frame of a context window, at admission and again after this run adopts a compaction.
        Task<RunContext> DeliverFramesAsync(RunContext loaded, CancellationToken token) => DeliverRunFramesAsync(
            connectionString, claim, loaded, workspace, codingSession, nodeSession, modelSupport,
            ssh is not null && toolCatalog.Tools.Any(tool => tool.Name == SshTool.Name) ? ssh : null, token);
        context = await DeliverFramesAsync(context, cancellationToken);
        LongEventAdmission? longEventAdmission = null;
        LongEventAdmission EventAdmission() => longEventAdmission ??= new(provider,
            providerPromptMetrics ?? throw new UnsupportedProviderCapabilityException(provider.Type, nameof(IProviderPromptMetricsCapability)),
            runtimeSettingsAccessor ?? throw new InvalidOperationException("Runtime settings are unavailable."),
            claim.ProviderReasoningEffort, PrepareReasoningAsync);
        if (longEvents.Count > 0)
        {
            try { context = await DeliverLongEventsAsync(); }
            catch (Exception exception) when (PreTurnOutage(pauses, provider, exception, cancellationToken) is { } outage)
            {
                throw await PauseRunAsync(pauses!, connectionString, claim, provider, outage, resume ?? new() { InputOpen = true }, logger, cancellationToken);
            }
        }
        // As many as the counted prompt has room for, whole and in order. When not even the oldest fits, the history is
        // compacted once; when it still does not fit, its next part goes instead (docs/execution.md, Reports).
        async Task<RunContext> DeliverLongEventsAsync()
        {
            var admission = EventAdmission();
            var current = context;
            for (var compacted = false; ; compacted = true)
            {
                var count = await admission.CountAsync(current.Messages, longEvents, cancellationToken);
                if (count.Fitting.Count > 0 && await TakeAsync(WakeRoom.None with { Counted = count.Fitting })) return await ReloadAsync();
                if (!compacted && count.Compact && conversationCompactionMaintenance is not null
                    && (await conversationCompactionMaintenance.MaintainAtBoundaryAsync(claim.OwnerUserId, claim.ConversationId, claim.Id,
                        provider, count.WithOldest, cancellationToken, current.OmitCompactedPayloads, count.RoomNeeded)).Status == "compacted")
                {
                    compactedAtStart = true;
                    current = await ReloadAsync();
                    continue;
                }
                return await admission.PartCharactersAsync(current.Messages, longEvents[0], count, cancellationToken) is > 0 and var characters
                    && await TakeAsync(WakeRoom.None with { PartOf = longEvents[0].Id, PartCharacters = characters }) ? await ReloadAsync() : current;
            }

            async Task<bool> TakeAsync(WakeRoom room)
            {
                if (await conversationWakeStore!.TryDeliverAtProviderBoundaryAsync(claim, (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime,
                        cancellationToken, passiveOnly: true, room: room) is not { Count: > 0 }) return false;
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                return true;
            }

            async Task<RunContext> ReloadAsync() => await DeliverFramesAsync(await LoadContextAsync(connectionString, claim, cancellationToken,
                omitCompactedPayloads: claim.OmitCompactedPayloads || compactedAtStart, replayPolicy: replayPolicy), cancellationToken);
        }
        contextTools.Context = context;
        if (skillStore is not null && !usesInlineTools) skillSession ??= StartSkills();
        var messages = context.Messages;
        using var mediaLeases = new MediaMemoryLeases();
        if (usesInlineTools)
        {
            if (usesNativeContinuation) continuationScope ??= await ReadContinuationScopeAsync();
            await ExecuteInlineToolRunAsync(
                connectionString, claim, provider, providerTurnExecutor, modelSupport, context,
                executionRoot, deltaBroadcaster, cancellationToken, logger,
                execJobStore, runtimeSettingsAccessor, memoryStore, memoryWikiStore,
                memoryEditQueue,
                usesNativeContinuation,
                continuationScope,
                providerPromptMetrics,
                providerDisplayName,
                execRuntime,
                runtimeContextStatusService,
                providerRuntimeSystemMessage,
                cronJobStore,
                providerRegistry,
                cronJobWakeSignal,
                timeProvider,
                activityTracker,
                steering,
                conversationWakeStore,
                assistantAttachments,
                contextTools,
                conversationCompactionMaintenance, skillStore, skillSession, skillActivity, subagents, webSearch, cloakTools, toolCatalog,
                voiceOutboxWakeSignal, webFetch, toolPolicy, languageTools, mcpTools, nodeSession, nodeTools?.Media, ssh, DeliverFramesAsync,
                ownerRuntimes, ebay, place, foregroundCommands);
            return;
        }
        if ((providerCapabilities & ProviderCapabilities.DeferredToolExecution) == 0)
            throw new UnsupportedProviderCapabilityException(
                provider.Type, nameof(ProviderCapabilities.DeferredToolExecution));
        var providerLabel = providerDisplayName;
        // A resumed run continues its paused execution's counters (RunResumeState); its accepted calls are durable.
        var seenProviderCallIds = resume is null ? new HashSet<string>(StringComparer.Ordinal)
            : await ReadRunProviderCallIdsAsync(connectionString, claim, cancellationToken);
        var toolSequence = resume?.ToolSequence ?? 0;
        var runSequence = resume?.RunSequence ?? 1;
        var badCalls = new BadToolCallStreak(resume?.BadToolCalls ?? 0);
        // Accepted provider responses, for the optional per-run step limit.
        var providerSteps = resume?.ProviderSteps ?? 0;
        var contextInjections = new ContextInjectionRecorder(connectionString, claim.OwnerUserId, claim.ConversationId, claim.Id, logger);
        await using var statistics = new CallStatistics();
        // Retries of the current provider call after transient failures without output.
        var transientRetries = 0;
        var transientTimeoutRetries = 0;
        var outputLimitRecoveries = resume?.OutputLimitRecoveries ?? 0;
        var stepLimitNoticeSent = resume?.StepLimitNoticeSent ?? false;
        var usageAccumulator = RunUsageAccumulator.Restore(resume?.Usage);
        // Set only for the retry of a reasoning-only stop (below); any other turn clears it.
        int? retrySeed = resume?.RetrySeed;
        // Output a provider outage interrupted, until the call that replaces or continues it ends.
        var pendingPartial = resume?.Partial;
        // vLLM refused or broke the continuation contract once: the interrupted turn is regenerated instead.
        var continuationRefused = false;
        RunResumeState ResumeState(RunResumePartial? partial) => new()
        {
            RunSequence = runSequence,
            ToolSequence = toolSequence,
            ProviderSteps = providerSteps,
            BadToolCalls = badCalls.Count,
            OutputLimitRecoveries = outputLimitRecoveries,
            StepLimitNoticeSent = stepLimitNoticeSent,
            RetrySeed = retrySeed,
            Usage = usageAccumulator.Capture(),
            Partial = partial
        };
        var promptMetrics = providerPromptMetrics
            ?? throw new UnsupportedProviderCapabilityException(
                provider.Type, nameof(IProviderPromptMetricsCapability));
        var guidanceSystemRole = await GuidanceSystemRoleAsync(provider, runtimeContextStatusService, providerRuntimeSystemMessage, cancellationToken);
        // A run that resumes in the middle has sent its input message already: a skill chosen now comes after its latest work.
        if (skillSession is not null)
            messages = await PrepareSkillsAsync(skillSession, messages, logger, claim.Id, cancellationToken,
                atBoundary: runSequence > 1, systemRole: guidanceSystemRole);
        // Exact counting and completion admission of a request, at the start of the run and at every later boundary: a
        // provider that is down pauses the run here as its generation call does.
        async Task<T> OrPauseAsync<T>(Task<T> admission)
        {
            try { return await bounds.AnsweredAsync(admission, cancellationToken); }
            catch (Exception exception) when (PreTurnOutage(pauses, provider, exception, cancellationToken) is { } outage)
            {
                if (outage.Kind == ProviderTransientRetry.FailureKind.RateLimited) place?.Refused(outage.RetryAfter);
                throw await PauseRunAsync(pauses!, connectionString, claim, provider, outage, ResumeState(pendingPartial), logger, cancellationToken);
            }
        }
        int? preparedMaxCompletionTokens = null;
        // What the user switched among the MCP tools and the agent was not told yet.
        var mcpNotice = new McpToolNotice();
        // The selection whose new tools had no room, and the compaction then in place: they are tried again with another one.
        (long Revision, Guid? Compaction)? mcpWithoutRoom = null;
        // Saved after the run was claimed: taken in before its status is written, which names it. A later change is a note on
        // a tool result, and this run may have none.
        if (mcpSelection is not null && !context.StatusRecorded
            && await mcpSelection.NewRevisionAsync(cancellationToken) is { } savedBeforeStart)
        {
            await ApplyMcpChangeAsync(mcpSelection, savedBeforeStart);
            if (mcpWithoutRoom is null) mcpNotice.Delivered();
            context = context with { McpChange = await mcpSelection.SinceLastRunAsync(cancellationToken) };
        }
        var preparedPrompt = await OrPauseAsync(PreparePromptAsync(
            provider,
            messages,
            HarnessToolChoice.Auto,
            promptMetrics,
            stepSettings,
            runtimeContextStatusService,
            providerRuntimeSystemMessage,
            cancellationToken,
            claim.ProviderReasoningEffort,
            contextTools.RecordMeasurement, replayPolicy: replayPolicy, prepareReasoning: PrepareReasoningAsync,
            statusSink: context.StatusSink(connectionString, claim, modelSupport.DatesPrompt), bounds: bounds));
        messages = preparedPrompt.Messages;
        preparedMaxCompletionTokens = preparedPrompt.MaxCompletionTokens;
        // The last boundary offered new skill guidance, which the next request's admission may still drop.
        var newGuidance = false;
        var lastAutomaticAttemptSequence = -1;
        // The last attempt that generated a summary without adopting it, and the compaction it left in place.
        (ContextRequestMeasurement At, Guid? Compaction)? unadopted = null;

        async Task<PreparedPrompt?> MaintainRequestAsync(
            IReadOnlyList<HarnessMessage> measuredMessages, ContextRequestMeasurement measurement)
        {
            if (conversationCompactionMaintenance is null
                || lastAutomaticAttemptSequence == toolSequence) return null;
            if (!conversationCompactionMaintenance.IsUnderPressure(measurement.PromptUsage,
                    measurement.MaximumUsage, measurement.ReservedResponseTokens ?? 0)) return null;
            // A summary can take minutes, and the next step's would mostly end like the last: wait until the context has
            // grown by a twentieth of its maximum, or leaves the reply no room.
            if (unadopted is var (at, compaction) && compaction == context.Compaction?.Id && at.UsageUnit == measurement.UsageUnit
                && measurement.PromptUsage < at.PromptUsage + at.MaximumUsage / 20
                && ConversationCompactionMaintenance.HasResponseHeadroom(measurement.PromptUsage, measurement.MaximumUsage,
                    measurement.ReservedResponseTokens ?? 0)) return null;
            lastAutomaticAttemptSequence = toolSequence;
            var outcome = await conversationCompactionMaintenance.MaintainAtBoundaryAsync(
                claim.OwnerUserId, claim.ConversationId, claim.Id, provider, measurement, cancellationToken,
                context.OmitCompactedPayloads);
            if (outcome.Status != "compacted")
            {
                if (outcome.CompactionId is not null) unadopted = (measurement, context.Compaction?.Id);
                return null;
            }
            context = await DeliverFramesAsync(
                await LoadContextAsync(connectionString, claim, cancellationToken, replayPolicy: replayPolicy,
                    omitCompactedPayloads: true),
                cancellationToken);
            contextTools.Context = context;
            contextTools.PreviousNoOp = null;
            MediaViewTool.PreservePendingMedia(measuredMessages, context.Messages);
            if (skillStore is not null)
            {
                skillSession = await SkillContextSession.CreateAsync(connectionString, skillStore, claim, provider,
                    context.AgentId, context.Compaction?.Id, context.CurrentRunMessages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.Content ?? "", cancellationToken);
                context = context with { Messages = await PrepareSkillsAsync(skillSession, context.Messages, logger, claim.Id, cancellationToken) };
            }
            var refreshed = await PreparePromptAsync(provider, context.Messages, HarnessToolChoice.Auto,
                promptMetrics, stepSettings, runtimeContextStatusService,
                providerRuntimeSystemMessage, cancellationToken, claim.ProviderReasoningEffort,
                contextTools.RecordMeasurement, replayPolicy: replayPolicy, prepareReasoning: PrepareReasoningAsync,
                statusSink: context.StatusSink(connectionString, claim, modelSupport.DatesPrompt), bounds: bounds);
            messages = refreshed.Messages;
            return refreshed;
        }

        var pressureNotices = new ExecutionPressureNotice(ownerRuntimes, claim.OwnerUserId);
        // A coding conversation's main agent that works alone for long is reminded to delegate (CodingLeadReminder), on the same
        // tool result and terms as the pressure notice, which goes first when both are due.
        var leadReminder = context.Lead ? new CodingLeadReminder(connectionString, claim, toolSequence) : null;
        // The latest tool result of a completed group whose next request has not been sent: the one that can still get a note.
        Guid? noteReceipt = null;

        // The user changed the MCP selection during this run (docs/mcp.md#changes-during-a-run). Only a tool that was switched on
        // changes the prompt, once, with the server instructions; the step's own admission then counts and compacts as ever.
        async Task ApplyMcpChangeAsync(McpRunSelection selection, long revision)
        {
            if (mcpWithoutRoom == (revision, context.Compaction?.Id)
                || await selection.ReadAsync(cancellationToken) is not { } change) return;
            if (change.Added.Length > 0)
            {
                var earlier = toolCatalog.Mcp;
                var wanted = await selection.CatalogAsync(change, cancellationToken);
                toolCatalog.UseMcp(wanted);
                var rebuilt = messages.ToList();
                rebuilt[0] = rebuilt[0].WithContent(HarnessTranscript.WithCompactionAwareness(context.SystemPrompt(wanted.Instructions)));
                if (await OrPauseAsync(CountWithRoomAsync(rebuilt)) is { } counted && await selection.AdoptAsync(change, cancellationToken))
                {
                    messages = rebuilt;
                    preparedMaxCompletionTokens = null;
                    bounds.Record(messages, counted);
                    mcpWithoutRoom = null;
                    mcpNotice.Switched([.. change.Added, .. change.BackOn], change.SwitchedOff);
                    deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                    return;
                }
                toolCatalog.UseMcp(earlier);
                mcpWithoutRoom = (change.Revision, context.Compaction?.Id);
            }
            if (!await selection.KeepAsync(change, cancellationToken)) return;
            mcpNotice.Switched(change.BackOn, change.SwitchedOff);
            mcpNotice.NoRoomFor(change.Added);
        }

        // The size of a prompt that leaves the reply its reserve, else null.
        async Task<int?> CountWithRoomAsync(List<HarnessMessage> candidate)
        {
            if (HarnessTranscript.MeasureUtf8(candidate, replayPolicy) > HarnessProviderLimits.MaxConversationContextContentBytes) return null;
            await PrepareReasoningAsync(candidate, cancellationToken);
            var tokens = ProviderResultContract.ValidatePromptTokenCount(await promptMetrics.CountPromptTokensAsync(provider, candidate,
                HarnessToolChoice.Auto, toolCatalog.Tools, new HarnessPromptMeasurementOptions(claim.ProviderReasoningEffort), cancellationToken));
            var reserved = (await stepSettings!.GetAsync(cancellationToken)).ReservedCompletionTokens;
            return ConversationCompactionMaintenance.HasResponseHeadroom(tokens,
                await ReadContextMaximumAsync(promptMetrics, provider, cancellationToken), reserved) ? tokens : null;
        }

        // Long events due at a boundary: the bound on the prompt's tokens decides, and what it refuses is counted.
        long KnownFreeTokens() => contextTools.Measurement is { UsageUnit: "tokens" } last && bounds.UpperBound(messages) is { } most
            ? LongEventAdmission.Limit(last.MaximumUsage, last.ReservedResponseTokens ?? 0) - most : 0;

        // At most one note, decided once per group for the request that first carries it. It then stays in messages, recorded
        // (ToolResultNotes), so a retry and every later request repeat the same bytes. counted: the reply's allowance of a prompt
        // that was counted without the note, which is counted again with it and gives the new allowance; null: the prompt has
        // room for a note and is counted afterwards. Returns the note that was added, if any.
        async Task<NotedToolResult?> AddToolResultNoteAsync(Guid receipt, int? counted)
        {
            if (mcpNotice.Note is { } change && await TryAddAsync(ToolResultNoteKind.McpTools, change) is { } besideChange)
            {
                mcpNotice.Delivered();
                return besideChange;
            }
            var sent = ToolResultNotes.SentBy(claim.Id, context.Frames);
            if (await pressureNotices.ReadAsync(sent, cancellationToken) is { } pressure
                && await TryAddAsync(pressure.Kind, pressure.Text, () => pressureNotices.IsCurrent(pressure)) is { } besidePressure)
            {
                pressureNotices.Delivered(pressure);
                return besidePressure;
            }
            if (leadReminder is not null && await leadReminder.ReadAsync(sent, toolSequence, cancellationToken) is { } reminder
                && await TryAddAsync(ToolResultNoteKind.LeadReminder, reminder) is { } besideReminder)
            {
                leadReminder.Delivered(toolSequence);
                return besideReminder;
            }
            return null;

            async Task<NotedToolResult?> TryAddAsync(ToolResultNoteKind kind, string text, Func<bool>? isCurrent = null)
            {
                if (await TryProjectToolNoteAsync(messages, receipt, kind, text, provider, promptMetrics, toolCatalog.Tools,
                        stepSettings, claim.ProviderReasoningEffort, replayPolicy, counted, cancellationToken)
                        is not { } noted
                    || isCurrent?.Invoke() == false
                    || !await ToolResultNotes.RecordAsync(connectionString, claim, context.ScopeId, context.StatusWindow, receipt,
                        kind, text, cancellationToken)) return null;
                messages[noted.Index] = noted.Message;
                context = context with { Frames = [.. context.Frames, ToolResultNotes.Frame(claim.Id, receipt, kind, text)] };
                if (noted.Admission is { } admission)
                {
                    bounds.Sends(messages, admission.PromptTokens, admission.MaximumTokens);
                    contextTools.RecordMeasurement(admission.PromptTokens, admission.MaximumTokens, admission.ReservedTokens);
                }
                return noted;
            }
        }

        // When pending steering was last looked for: at the start of the loop, the run was only just claimed or prepared.
        var steeringRead = 0L;
        while (true)
        {
            if (await toolCatalog.RefreshAsync(cancellationToken, recent: true)) preparedMaxCompletionTokens = null;
            // The last allowed step keeps the same tools and tool choice (a stable,
            // cache-reusable prefix) and only appends the step-limit notice.
            // A cron run near its maximum duration ends the same way (ScheduledRunTimeLimit), with its own texts.
            var stepFinal = claim.StepLimit is int stepLimit && providerSteps >= stepLimit - 1;
            var final = stepFinal ? FinalReply.ForSteps(claim.StepLimit!.Value)
                : claim.CronWrapUpAt is { } wrapUpAt && (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime >= wrapUpAt
                    ? FinalReply.ForTime(claim.CronMaxRunSeconds!.Value) : null;
            // Once per run (persisted across a provider pause): the notice for whichever limit came first.
            if (final is not null && !stepLimitNoticeSent)
            {
                var notice = await PersistFinalReplyNoticeAsync(connectionString, claim, final, cancellationToken);
                messages.Add(HarnessMessage.User(notice));
                preparedMaxCompletionTokens = null;
                stepLimitNoticeSent = true;
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
            }
            // Not for a call that is repeated, which sends the same request, and not for the last one, which may call no tool.
            if (mcpSelection is not null && toolCatalog.NewMcpRevision is { } newMcpRevision && final is null
                && transientRetries == 0 && retrySeed is null && pendingPartial is null)
                await ApplyMcpChangeAsync(mcpSelection, newMcpRevision);
            const HarnessToolChoice toolChoice = HarnessToolChoice.Auto;
            int maxCompletionTokens;
            if (preparedMaxCompletionTokens is int prepared)
            {
                maxCompletionTokens = prepared;
                preparedMaxCompletionTokens = null;
            }
            else
            {
                // With plenty of room the note joins its result first, so the step's one count includes it.
                if (noteReceipt is { } early && !stepLimitNoticeSent
                    && await HasRoomForNoteAsync(messages, bounds, promptMetrics, provider, stepSettings, cancellationToken))
                {
                    noteReceipt = null;
                    await AddToolResultNoteAsync(early, null);
                }
                if (newGuidance)
                {
                    // Append only new guidance; retained skill fragments stay stable. Refreshing runtime status
                    // here would rewrite an earlier user/system envelope and defeat
                    // stable-prefix reuse on every delivery. Exact whole-input
                    // admission still counts that retained snapshot and new guidance.
                    var refreshed = await OrPauseAsync(PreparePromptAsync(provider, messages, toolChoice,
                        promptMetrics, stepSettings, null,
                        null, cancellationToken, claim.ProviderReasoningEffort,
                        contextTools.RecordMeasurement, MaintainRequestAsync, replayPolicy, PrepareReasoningAsync, bounds: bounds));
                    messages = refreshed.Messages;
                    maxCompletionTokens = refreshed.MaxCompletionTokens;
                }
                else
                {
                    maxCompletionTokens = await OrPauseAsync(CalculateCompletionAdmissionAsync(
                        provider, messages, toolChoice, promptMetrics,
                        stepSettings, cancellationToken, claim.ProviderReasoningEffort,
                        contextTools.RecordMeasurement, MaintainRequestAsync, replayPolicy: replayPolicy, prepareReasoning: PrepareReasoningAsync,
                        bounds: bounds));
                }
            }
            newGuidance = false;
            // What the user sent while this request was prepared (a compaction can take a while) joins it now, not after the next
            // step. Not for a repeated or continued request, and not for the last one, which may call no tool.
            if (final is null && transientRetries == 0 && retrySeed is null && pendingPartial is null
                && (timeProvider ?? TimeProvider.System).GetElapsedTime(steeringRead) >= SteeringRereadAfter
                && await DeliverSteeringAsync())
            {
                if (skillSession is not null)
                    messages = await PrepareSkillsAsync(skillSession, messages, logger, claim.Id,
                        cancellationToken, atBoundary: runSequence > 1, systemRole: guidanceSystemRole);
                newGuidance = messages.Any(message => message.OptionalSkill);
                continue;
            }
            // A resumed run whose provider can continue the interrupted reply sends it back as the start of this
            // assistant turn (vLLM continue_final_message); any other interruption repeats the identical request and
            // the reply is regenerated. Either way the partial already shown stays on screen (ResumedTurnStream).
            var resumePartial = pendingPartial;
            var continuing = resumePartial is { Continuable: true } && !continuationRefused
                && providerTurnExecutor.SupportsAssistantContinuation;
            var continuationMessage = continuing
                ? HarnessMessage.Assistant(resumePartial!.Content,
                    reasoningContent: replayPolicy is ProviderReasoningReplayPolicy.Unknown || string.IsNullOrWhiteSpace(resumePartial.Reasoning)
                        ? null : resumePartial.Reasoning)
                : null;
            if (continuationMessage is not null)
            {
                // The continuation's prompt holds the partial reply: admit its own remaining allowance.
                maxCompletionTokens = await OrPauseAsync(CalculateCompletionAdmissionAsync(
                    provider, [.. messages, continuationMessage], toolChoice, promptMetrics,
                    stepSettings, cancellationToken, claim.ProviderReasoningEffort,
                    contextTools.RecordMeasurement, replayPolicy: replayPolicy, prepareReasoning: PrepareReasoningAsync));
            }
            var resumedStream = resumePartial is null ? null
                : new ResumedTurnStream(resumePartial, continuing, deltaBroadcaster, claim);
            resumedStream?.ShowPartial();
            // The provider's inactivity deadline runs on the worker's clock and is armed where its call starts below,
            // so work before the call (the eligibility read, skill input) is never counted as provider silence.
            using var providerDeadline = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider ?? TimeProvider.System);
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, providerDeadline.Token);
            void ResetProviderInactivityDeadline(int _)
            {
                providerDeadline.CancelAfter(provider.RequestTimeout);
                activityTracker?.ProviderProgress(claim.Id);
            }
            var streamedAssistantBytes = 0;
            var streamedReasoningBytes = 0;
            var toolCallStarted = false;
            var providerCallStarted = false;
            HarnessTurnResult? attemptTurn = null;
            ProviderTransientRetry.Decision? transientRetry = null;
            IHarnessCompletionLimitFailure? outputLimitCut = null;
            // The provider went down: pause the run (ProviderOutage.cs) with this partial output.
            ProviderTransientRetry.Failure? pauseFailure = null;
            RunResumePartial? pausePartial = null;
            var continuationRefusal = false;
            var uncountedRefusal = false;
            // While the provider limits its rate, the runs on it take turns (RunProviderPlaces).
            RunProviderPlaces.Place.Call? providerCall;
            try { providerCall = place is null ? null : await place.EnterAsync(cancellationToken); }
            catch (ProviderHeldException held) when (pauses is not null)
            {
                throw await PauseHeldRunAsync(pauses, connectionString, claim, provider, held, ResumeState(pendingPartial), logger, cancellationToken);
            }
            activityTracker?.BeginProviderTurn(claim.Id);
            try
            {
                await statistics.WrittenAsync();
                // Two independent looks at the database, side by side: neither writes for the other, and a request goes out after both.
                var eligible = EnsureClaimExecutionEligibleAsync(connectionString, claim.OwnerUserId, claim.Id, cancellationToken);
                try
                {
                    if (skillSession is not null)
                        messages = await skillSession.SubmitAsync(messages, cancellationToken);
                }
                finally { await eligible.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
                await eligible;
                if (noteReceipt is { } receipt && !stepLimitNoticeSent)
                {
                    noteReceipt = null;
                    if (await AddToolResultNoteAsync(receipt, maxCompletionTokens) is { Admission: { } admission })
                        maxCompletionTokens = admission.MaxCompletionTokens;
                }
                // Before the provider's timeout and foreground activity start, which describe its call alone.
                contextInjections.CaptureRequest(messages, toolCatalog.Tools);
                providerDeadline.CancelAfter(provider.RequestTimeout);
                using var foregroundActivity = skillActivity?.BeginForeground(provider);
                providerCallStarted = true;
                attemptTurn = await bounds.AnsweredAsync(RunProviderPlaces.Place.Call.ObserveAsync(providerCall, providerTurnExecutor.ExecuteTurnAsync(
                    provider,
                    new HarnessTurnRequest(
                        continuationMessage is null ? messages : [.. messages, continuationMessage],
                        provider.Model,
                        Tools: toolCatalog.Tools,
                        ContentDeltaCallback: delta =>
                        {
                            // A continuation's reply includes the partial it continues.
                            ProviderResultContract.AccumulateStreamingDelta(
                                ref streamedAssistantBytes, delta,
                                MaxAssistantContentBytes - (resumedStream?.ContinuedContentBytes ?? 0), "assistant output");
                            if (resumedStream is null)
                                deltaBroadcaster?.Publish(
                                    claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                            else resumedStream.Content(delta);
                            activityTracker?.ProviderProgress(claim.Id, responding: true);
                            return ValueTask.CompletedTask;
                        },
                        ReasoningDeltaCallback: delta =>
                        {
                            ProviderResultContract.AccumulateStreamingDelta(
                                ref streamedReasoningBytes, delta,
                                MaxReasoningContentBytes - (resumedStream?.ContinuedReasoningBytes ?? 0), "reasoning output");
                            if (resumedStream is null)
                                deltaBroadcaster?.PublishReasoning(
                                    claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                            else resumedStream.Reasoning(delta);
                            activityTracker?.ProviderProgress(claim.Id);
                            return ValueTask.CompletedTask;
                        },
                        MaxCompletionTokens: maxCompletionTokens,
                        Attribution: claim.UsageAttribution,
                        ReasoningEffort: claim.ProviderReasoningEffort,
                        ThinkingTokenBudget: -1,
                        ToolChoice: toolChoice,
                        ToolCallStartedCallback: call =>
                        {
                            ProviderResultContract.ValidateToolCallStart(call);
                            toolCallStarted = true;
                            // The call's arguments are still being written, which leaves time to start the environment it needs.
                            if (claim.CommandNodeId is null && RuntimeTools.Contains(call.Name))
                                _ = ownerRuntimes?.StartAheadAsync(claim.OwnerUserId);
                            deltaBroadcaster?.PublishToolCallStarted(
                                claim.OwnerUserId, claim.ConversationId, claim.Id, call);
                            activityTracker?.ProviderProgress(claim.Id);
                            return ValueTask.CompletedTask;
                        },
                        ToolCallDeltaCallback: piece =>
                        {
                            // The accepted call gets an ID of its own when this one is taken (WithOwnCallId); then the ID names another call.
                            deltaBroadcaster?.PublishToolCallDelta(claim.OwnerUserId, claim.ConversationId, claim.Id,
                                piece.CallId is { } id && seenProviderCallIds.Contains(id) ? piece with { CallId = null } : piece);
                            activityTracker?.ProviderProgress(claim.Id);
                            return ValueTask.CompletedTask;
                        },
                        ProviderProgressCallback: progress =>
                        {
                            ProviderTelemetryContract.ValidateProgress(progress);
                            deltaBroadcaster?.PublishProviderProgress(
                                claim.OwnerUserId, claim.ConversationId, claim.Id, progress);
                            activityTracker?.ProviderProgress(claim.Id);
                            return ValueTask.CompletedTask;
                        },
                        SubagentActivityCallback: activity =>
                        {
                            activityTracker?.ApplySubagent(claim.Id, activity);
                            return ValueTask.CompletedTask;
                        },
                        ResponseProgress: ResetProviderInactivityDeadline,
                        PromptCaching: HarnessPromptCaching.PreferReuse,
                        StatisticsWrite: statistics.Started,
                        RequestLane: claim.IsSubagent || claim.Heartbeat
                            ? HarnessProviderRequestLane.BackgroundMaintenance
                            : HarnessProviderRequestLane.ForegroundConversation,
                        Steering: steering,
                        SamplingSeed: retrySeed,
                        ContinueFinalMessage: continuationMessage is not null),
                    providerTimeout.Token)), cancellationToken);
                if (skillSession is not null) await AcceptSkillsAsync(skillSession, logger, claim.Id, cancellationToken);
            }
            // Retry only an attempt that produced nothing: no content, reasoning or
            // tool-call start was published, so nothing of it is saved or executed.
            catch (Exception exception) when (
                providerCallStarted && !cancellationToken.IsCancellationRequested
                && streamedAssistantBytes == 0 && streamedReasoningBytes == 0 && !toolCallStarted
                && (exception is not IHarnessProviderStreamFailure partial || IsEmptyPartial(partial.PartialTurn))
                && ProviderTransientRetry.Classify(exception, providerTimeout.IsCancellationRequested) is { } transient
                // Refused by a provider that serves others meanwhile, the run only waits for its turn: that is no outage.
                && (transientRetry = ProviderTransientRetry.Decide(transient, providerCall?.Contended == true ? 0 : transientRetries,
                    transientTimeoutRetries, claim.Id, runSequence)) is not null)
            {
                LogTransientProviderRetry(logger, claim, runSequence, transientRetry, exception);
            }
            // The provider would not continue the interrupted reply (it refused the request): regenerate it instead.
            catch (ProviderHttpStatusException exception) when (
                continuationMessage is not null && exception.StatusCode is >= 400 and <= 499 and not 429
                && !cancellationToken.IsCancellationRequested)
            {
                continuationRefusal = true;
                LogContinuationRefused(logger, claim, exception.StatusCode);
            }
            // Sent without a count, which would have shown that the provider's window is smaller by now: counted and admitted anew.
            catch (ProviderHttpStatusException exception) when (
                bounds.WentUncounted && continuationMessage is null && exception.StatusCode is >= 400 and <= 499 and not 429
                && !cancellationToken.IsCancellationRequested)
            {
                bounds.Refused();
                uncountedRefusal = true;
            }
            // A cut at the output limit is recovered below (OutputLimitContinuation).
            catch (Exception exception) when (
                exception is IHarnessCompletionLimitFailure limit && final is null
                && OutputLimitContinuation.CanRecover(limit, outputLimitRecoveries))
            {
                // The provider consumed this input and answered; only its output was cut.
                outputLimitCut = limit;
                if (skillSession is not null) await AcceptSkillsAsync(skillSession, logger, claim.Id, cancellationToken);
            }
            // Quick retries are spent (or the provider asked for a longer wait): the provider is down, so the run
            // pauses until it answers instead of failing. Nothing of this attempt was published.
            catch (Exception exception) when (
                pauses is not null && ProviderOutageSchedule.Participates(provider.Type)
                && providerCallStarted && !cancellationToken.IsCancellationRequested
                && streamedAssistantBytes == 0 && streamedReasoningBytes == 0 && !toolCallStarted
                && (exception is not IHarnessProviderStreamFailure partial || IsEmptyPartial(partial.PartialTurn))
                && ProviderTransientRetry.Classify(exception, providerTimeout.IsCancellationRequested) is { } transient)
            {
                pauseFailure = transient;
                pausePartial = pendingPartial;
            }
            // The stream disconnected after output: the provider went down mid-turn. Nothing of the turn is saved or
            // executed; the run pauses with the output received so far, which the resumed call continues or replaces.
            // A timeout after output is not an outage (a model that stalled would stall again) and fails below.
            catch (Exception exception) when (
                pauses is not null && ProviderOutageSchedule.Participates(provider.Type)
                && providerCallStarted && !cancellationToken.IsCancellationRequested
                && exception is IHarnessProviderStreamFailure interrupted
                && ProviderTransientRetry.Classify(exception, providerTimeout.IsCancellationRequested)
                    is { Kind: ProviderTransientRetry.FailureKind.Connection } disconnect)
            {
                pauseFailure = disconnect;
                pausePartial = resumedStream?.PartialForPause(interrupted.PartialTurn, toolCallStarted)
                    ?? RunResumePartialFrom(interrupted.PartialTurn, toolCallStarted);
            }
            // A transient failure that is no longer retried says why the run stopped.
            catch (Exception exception) when (
                providerCallStarted && !cancellationToken.IsCancellationRequested
                && streamedAssistantBytes == 0 && streamedReasoningBytes == 0 && !toolCallStarted
                && (exception is not IHarnessProviderStreamFailure partial || IsEmptyPartial(partial.PartialTurn))
                && ProviderTransientRetry.Classify(exception, providerTimeout.IsCancellationRequested) is { } transient
                && (transientRetries > 0 || transient.RetryAfter > ProviderTransientRetry.MaxRetryAfter))
            {
                // A timeout stays a timeout (an OperationCanceledException); other
                // transient failures keep their provider-unavailable form.
                if (transient.Kind == ProviderTransientRetry.FailureKind.Timeout
                    && providerTimeout.IsCancellationRequested && exception is OperationCanceledException)
                    throw new ProviderCallTimeoutException(exception, transientRetries + 1);
                throw new ProviderUnavailableException(ProviderTransientRetry.ExhaustedMessage(
                    FailureText(exception), transient, transientRetries), exception);
            }
            catch (Exception exception) when (
                exception is IHarnessProviderStreamFailure failure
                && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                // A failed continuation saves the reply it continued with what it added.
                runSequence = await PersistPartialProviderTurnAsync(
                    connectionString, claim, runSequence, resumedStream?.Saved(failure.PartialTurn) ?? failure.PartialTurn,
                    cancellationToken);
                if (exception is IHarnessCompletionLimitFailure
                    {
                        Usage:
                        {
                            PromptTokens: long,
                            CompletionTokens: long
                        } exhaustedUsage
                    } exhausted)
                {
                    await AccumulateAndPersistUsageAsync(
                        connectionString, claim, usageAccumulator, exhaustedUsage,
                        exhausted.ProviderMetrics, providerLabel, cancellationToken);
                }
                else if (exception is IHarnessCompletionLimitFailure { ProviderMetrics: { } limitMetrics })
                {
                    ProviderTelemetryContract.ValidateMetrics(limitMetrics);
                    await PersistUsageAsync(connectionString, claim, new(false, default, null, null, limitMetrics), cancellationToken);
                }
                deltaBroadcaster?.NotifyDurableStateChanged(
                    claim.OwnerUserId, claim.ConversationId);
                NotifySubagentParent(deltaBroadcaster, claim);
                throw;
            }
            // The user pressed Stop. What they read of the reply stays in the conversation.
            catch (OperationCanceledException exception) when (
                cancellationToken.IsCancellationRequested && exception is IHarnessProviderStreamFailure stopped)
            {
                await SaveStoppedOutputAsync(connectionString, claim, runSequence,
                    resumedStream?.Saved(stopped.PartialTurn) ?? stopped.PartialTurn, logger);
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                throw;
            }
            catch (OperationCanceledException exception) when (
                providerTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ProviderCallTimeoutException(exception);
            }
            finally
            {
                providerCall?.Dispose();
                if (skillSession is not null) await ReleaseSkillsAsync(skillSession, logger, claim.Id);
                activityTracker?.EndProviderTurn(claim.Id);
            }
            if (pauseFailure is not null)
                throw await PauseRunAsync(pauses!, connectionString, claim, provider, pauseFailure, ResumeState(pausePartial),
                    logger, cancellationToken);
            if (continuationRefusal || uncountedRefusal)
            {
                continuationRefused |= continuationRefusal;
                deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id);
                continue;
            }
            if (transientRetry is not null)
            {
                transientRetries = transientRetry.Attempt;
                if (transientRetry.Failure.Kind == ProviderTransientRetry.FailureKind.Timeout) transientTimeoutRetries++;
                // Progress telemetry may have been streamed; the retried call starts afresh.
                deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id);
                await Task.Delay(transientRetry.Delay, timeProvider ?? TimeProvider.System, cancellationToken);
                preparedMaxCompletionTokens = maxCompletionTokens;
                continue;
            }
            transientRetries = 0;
            transientTimeoutRetries = 0;
            // Content continues where it stopped; a continuation that reports reasoning broke that contract (a reasoning
            // parser took the continued text for reasoning). Its usage is billed and the turn is regenerated.
            if (continuationMessage is not null
                && !string.IsNullOrWhiteSpace(attemptTurn?.ReasoningContent ?? outputLimitCut?.PartialTurn.ReasoningContent))
            {
                await AccumulateAndPersistUsageAsync(connectionString, claim, usageAccumulator,
                    attemptTurn?.Usage ?? outputLimitCut?.Usage ?? new HarnessTurnUsage(null, null, null),
                    attemptTurn?.ProviderMetrics ?? outputLimitCut?.ProviderMetrics, providerLabel, cancellationToken);
                LogContinuationRefused(logger, claim, null);
                continuationRefused = true;
                deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id);
                continue;
            }
            if (outputLimitCut is not null)
            {
                // The cut response enters the ordinary paths: its text is continued, its
                // calls (all marked CutByOutputLimit) receive failed receipts.
                if (outputLimitCut.CutToolCalls.Count == 0) outputLimitRecoveries++;
                LogOutputLimitRecovery(logger, claim, runSequence, outputLimitCut, outputLimitRecoveries);
                attemptTurn = new HarnessTurnResult(null, null,
                    string.IsNullOrEmpty(outputLimitCut.PartialTurn.Content) ? null : outputLimitCut.PartialTurn.Content,
                    outputLimitCut.PartialTurn.ReasoningContent, outputLimitCut.CutToolCalls,
                    outputLimitCut.Usage ?? new HarnessTurnUsage(null, null, null),
                    outputLimitCut.CutToolCalls.Count > 0 ? HarnessFinishReason.ToolCalls : HarnessFinishReason.Completed,
                    ProviderMetrics: outputLimitCut.ProviderMetrics);
            }
            var turn = attemptTurn ?? throw new InvalidOperationException(
                $"{providerLabel} returned no provider turn.");
            if (resumedStream is not null)
            {
                // The interrupted output is consumed: continued (the turn is the partial plus what the provider added)
                // or replaced by the regenerated turn.
                if (continuationMessage is not null) turn = resumedStream.Continued(turn);
                pendingPartial = null;
            }
            if (!string.IsNullOrWhiteSpace(turn.AssistantContent))
                activityTracker?.MarkResponding(claim.Id);
            ValidateProviderTurnResult(
                turn, providerLabel,
                allowDeferredToolCalls: true,
                allowNativeIds: false,
                allowOrderedOutput: false);
            // A continued reply's prompt held its partial text too.
            if (continuationMessage is null && bounds.Reported(messages, turn.Usage.PromptTokens) is var (reported, maximum, reserved))
                contextTools.RecordMeasurement(reported, maximum, reserved);
            // A turn with tool calls saves its usage with them, in one transaction.
            var turnUsage = AccumulateUsage(usageAccumulator, turn.Usage, turn.ProviderMetrics, providerLabel);
            if (turn.ToolCalls.Count == 0)
            {
                await PersistUsageAsync(connectionString, claim, turnUsage, cancellationToken);
                NotifySubagentParent(deltaBroadcaster, claim);
                await statistics.WrittenAsync();
            }
            LogProviderTurn(logger, claim.Id, turn);
            // A model can sample its end token inside its reasoning: finish_reason stop
            // with reasoning only. Retry that turn once with another sampling seed, since a
            // prompt-seeded provider (TensorFold) would repeat the identical reply. The
            // attempt's usage is already recorded; its reasoning is not part of the transcript.
            // The retry repeats the turn's input, so pending media is released only below.
            if (turn.ToolCalls.Count == 0 && string.IsNullOrWhiteSpace(turn.AssistantContent)
                && !string.IsNullOrWhiteSpace(turn.ReasoningContent)
                && retrySeed is null && providerTurnExecutor.SupportsSamplingSeed)
            {
                retrySeed = EmptyTerminalRetrySeed(claim.Id, runSequence);
                LogEmptyTerminalRetry(logger, claim, runSequence, turn.ReasoningContent, retrySeed.Value);
                deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id);
                continue;
            }
            retrySeed = null;
            noteReceipt = null;
            providerSteps++;
            // Pixels served this continuation. Keep receipts/observations, not a
            // growing visual transcript that must be reprocessed on every call.
            MediaViewTool.ReleaseMedia(messages);
            mediaLeases.ReleaseAll();
            if (turn.ToolCalls.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(turn.AssistantContent))
                {
                    var reasoningSaved = !string.IsNullOrWhiteSpace(turn.ReasoningContent);
                    if (reasoningSaved)
                    {
                        await PersistPartialProviderTurnAsync(
                            connectionString, claim, runSequence,
                            new HarnessPartialTurn(null, turn.ReasoningContent), cancellationToken);
                        deltaBroadcaster?.NotifyDurableStateChanged(
                            claim.OwnerUserId, claim.ConversationId);
                    }
                    throw new InvalidOperationException(
                        EmptyTerminalResponseMessage(providerLabel, reasoningSaved));
                }

                if (Encoding.UTF8.GetByteCount(turn.AssistantContent) > MaxAssistantContentBytes)
                {
                    throw new InvalidOperationException(
                        $"{providerLabel} assistant content exceeded the {MaxAssistantContentBytes}-byte UTF-8 limit.");
                }

                // Deferred (HTTP) providers parse tool calls from model text server-side;
                // a rejected envelope arrives here as content. It is not an answer, and it
                // is never executed (see TextualToolCall). Native inline providers return
                // structured calls only, so their terminal path has no equivalent.
                // A reply cut at the output limit is kept and continued instead.
                string? nonterminalNotice = null;
                Func<Guid, string>? nonterminalReceipt = null;
                string? nonterminalCapacityFailure = null;
                if (TextualToolCall.Detect(turn.AssistantContent,
                        toolCatalog.Tools) is { } textualCall)
                {
                    badCalls.Observe(reply: null, valid: false);
                    var exhausted = final is not null || badCalls.Exhausted;
                    LogTextualToolCall(logger, claim, textualCall, badCalls.Count, exhausted);
                    if (exhausted)
                    {
                        await PersistPartialProviderTurnAsync(
                            connectionString, claim, runSequence,
                            new HarnessPartialTurn(turn.AssistantContent,
                                string.IsNullOrWhiteSpace(turn.ReasoningContent) ? null : turn.ReasoningContent),
                            cancellationToken);
                        deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id);
                        deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                        throw final is not null
                            ? await FinalReplyFailureAsync(connectionString, claim, final,
                                final.TextualToolCallFailure(providerLabel), cancellationToken)
                            : new InvalidOperationException(BadToolCalls.LimitMessage(providerLabel, TextualToolCall.Problem(textualCall)));
                    }
                    nonterminalNotice = TextualToolCall.Correction(textualCall, toolCatalog.Tools, badCalls.Plain, cut: outputLimitCut is not null);
                    nonterminalReceipt = messageId => $"textual_tool_call_correction:{messageId:D}";
                    nonterminalCapacityFailure =
                        "The provider returned a tool call as plain text, and Harness could not record its correction " +
                        "because this run's input message is at its size limit. Nothing from that text was executed.";
                }
                else if (outputLimitCut is not null)
                {
                    nonterminalNotice = OutputLimitContinuation.Notice;
                    nonterminalReceipt = OutputLimitContinuation.NoticeReceipt;
                    nonterminalCapacityFailure =
                        $"{providerLabel} reached its output limit, and Harness could not record the continuation notice " +
                        "because this run's input message is at its size limit; the partial reply was saved.";
                }
                if (nonterminalNotice is not null)
                {
                    var noticeReasoning = string.IsNullOrWhiteSpace(turn.ReasoningContent) ? null
                        : new HarnessReasoningReference(Guid.NewGuid(), Encoding.UTF8.GetByteCount(turn.ReasoningContent));
                    runSequence = await PersistNonterminalReplyAsync(
                        connectionString, claim, runSequence, turn.ReasoningContent,
                        turn.AssistantContent, nonterminalReceipt!, nonterminalNotice, nonterminalCapacityFailure!,
                        cancellationToken, noticeReasoning?.Id);
                    // The reply and its notice are durable: replace the transient
                    // stream with them while the run stays active for the next turn. A cut reply is kept and
                    // continued (spoken in voice); a tool call written as text is not an answer.
                    deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id,
                        kept: nonterminalNotice == OutputLimitContinuation.Notice);
                    deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                    voiceOutboxWakeSignal?.RunCommitted();
                    messages.Add(HarnessMessage.Assistant(turn.AssistantContent, reasoningContent:
                        replayPolicy == ProviderReasoningReplayPolicy.Unknown
                            || string.IsNullOrWhiteSpace(turn.ReasoningContent) ? null : turn.ReasoningContent)
                        .WithReasoningSource(replayPolicy == ProviderReasoningReplayPolicy.Unknown ? null : noticeReasoning));
                    messages.Add(HarnessMessage.User(nonterminalNotice));
                    HarnessReasoningReplay.ProjectMessages(messages, replayPolicy);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(turn.ReasoningContent))
                {
                    await PersistReasoningAsync(
                        connectionString, claim, runSequence++, turn.ReasoningContent, cancellationToken);
                }
                await PersistSuccessAsync(
                    connectionString, claim, runSequence, turn.AssistantContent,
                    null, cancellationToken, voiceOutboxWakeSignal,
                    final?.StopReason, finalReply: final is null);
                return;
            }

            var receivedCalls = turn.ToolCalls.Select(call => WithOwnCallId(call, seenProviderCallIds)).ToArray();
            var acceptedCalls = receivedCalls.Select(call =>
                ParseProviderToolCall(call, providerLabel, toolCatalog.Tools) with { ExecutionId = Guid.NewGuid() }).ToArray();
            if (final is null)
            {
                foreach (var call in acceptedCalls)
                    badCalls.Observe(providerSteps.ToString(CultureInfo.InvariantCulture), valid: call.ArgumentError is null);
                if (badCalls.Plain)
                    for (var index = 0; index < acceptedCalls.Length; index++)
                        acceptedCalls[index] = Plainly(acceptedCalls[index], receivedCalls[index], toolCatalog.Tools);
            }
            RejectNonTerminalCalls(acceptedCalls);
            if (final is not null)
            {
                for (var index = 0; index < acceptedCalls.Length; index++)
                    if (acceptedCalls[index].ArgumentError is null)
                        acceptedCalls[index] = RejectAfterParsing(acceptedCalls[index], final.ToolRejection);
            }
            foreach (var acceptedCall in acceptedCalls) LogCorrection(logger, claim, acceptedCall);
            var reasoningSequence = !string.IsNullOrWhiteSpace(turn.ReasoningContent)
                ? runSequence++
                : (int?)null;
            var assistantSequence = !string.IsNullOrWhiteSpace(turn.AssistantContent)
                ? runSequence++
                : (int?)null;
            var firstToolSequence = toolSequence + 1;
            var firstToolRunSequence = runSequence;
            var acceptedReasoning = reasoningSequence.HasValue
                ? new HarnessReasoningReference(Guid.NewGuid(), Encoding.UTF8.GetByteCount(turn.ReasoningContent!)) : null;
            try
            {
                await PersistAcceptedProviderTurnAsync(
                    connectionString, claim, context.AgentId,
                    reasoningSequence, turn.ReasoningContent,
                    assistantSequence, turn.AssistantContent,
                    firstToolSequence, firstToolRunSequence, acceptedCalls,
                    cancellationToken, reasoningId: acceptedReasoning?.Id, usage: turnUsage);
            }
            catch
            {
                await SaveUsageAloneAsync(connectionString, claim, turnUsage, logger);
                throw;
            }
            skillSession?.CallsAccepted(acceptedCalls.Select(call => (call.Call.Name, RecordedCommand(call))), cancellationToken);
            NotifySubagentParent(deltaBroadcaster, claim);
            toolSequence += acceptedCalls.Length;
            foreach (var acceptedCall in acceptedCalls) leadReminder?.Observe(acceptedCall.Call.Name, toolSequence);
            runSequence += acceptedCalls.Length;
            if (deltaBroadcaster is not null)
            {
                foreach (var acceptedCall in acceptedCalls)
                    deltaBroadcaster.AcknowledgeToolCallStarted(
                        claim.OwnerUserId, claim.ConversationId, claim.Id,
                        acceptedCall.Call.ProviderCallId);
            }

            // The provider turn and every accepted tool request are durable. Clear its
            // transient output now so the durable assistant message is not duplicated
            // while Core executes those tools.
            deltaBroadcaster?.ResetProviderTurn(
                claim.OwnerUserId, claim.ConversationId, claim.Id, kept: true);
            deltaBroadcaster?.NotifyDurableStateChanged(
                claim.OwnerUserId, claim.ConversationId);
            // Its text is a message of its own in a text channel, sent while the tools run.
            if (assistantSequence is not null) voiceOutboxWakeSignal?.RunCommitted();
            // The final step's calls are durable failed receipts; nothing runs.
            if (final is not null)
                throw await FinalReplyFailureAsync(connectionString, claim, final, final.ToolCallsFailure(
                    providerLabel, acceptedCalls.Select(call => call.Call.Name)), cancellationToken);
            if (badCalls.Exhausted)
                throw new InvalidOperationException(BadToolCalls.LimitMessage(providerLabel, acceptedCalls[^1].ArgumentError!));

            var replays = acceptedCalls.Select(call => ToolCallReplay.Create(ProviderCall(call))).ToArray();
            messages.Add(HarnessMessage.Assistant(
                turn.AssistantContent,
                replays.Select(replay => replay.Call).ToArray(),
                replayPolicy == ProviderReasoningReplayPolicy.Unknown || string.IsNullOrWhiteSpace(turn.ReasoningContent)
                    ? null : turn.ReasoningContent).WithReasoningSource(replayPolicy == ProviderReasoningReplayPolicy.Unknown ? null : acceptedReasoning));

            var toolContext = new ToolExecutionContext(
                connectionString,
                claim,
                context.AgentId,
                executionRoot,
                execJobStore,
                runtimeSettingsAccessor,
                memoryStore,
                memoryWikiStore,
                memoryEditQueue,
                deltaBroadcaster,
                execRuntime,
                logger,
                provider,
                cronJobStore,
                providerRegistry,
                cronJobWakeSignal,
                timeProvider ?? TimeProvider.System,
                conversationWakeStore,
                assistantAttachments,
                contextTools, modelSupport.Images, new MediaViewBudget(MediaLimits.Resolve(provider, modelSupport).EncodedBudget), modelSupport.Videos, skillStore, messages, subagents, WebSearch: webSearch, WebFetch: webFetch, CloakTools: cloakTools,
                SupportsAudioToolResults: modelSupport.Audio && nodeTools?.Media.RefusesSound(provider) != true,
                PromptMetrics: providerPromptMetrics, AdvertisedTools: toolCatalog.Tools, ToolPolicy: toolPolicy,
                Coding: contextTools.Coding, LanguageTools: languageTools, Mcp: mcpTools, Nodes: nodeSession, Media: nodeTools?.Media, ModelMediaLimits: modelSupport.MediaLimits, MediaLeases: mediaLeases,
                Ssh: ssh, ReasoningEfforts: modelSupport.ReasoningEfforts, OwnerRuntimes: ownerRuntimes, Ebay: ebay, ForegroundCommands: foregroundCommands);

            var awaited = new List<string>(); // The tools of the calls that this turn ends to wait for (BackgroundStart).
            for (var callIndex = 0; callIndex < acceptedCalls.Length; callIndex++)
            {
                var parsedCall = acceptedCalls[callIndex];
                var concurrency = CallConcurrency(parsedCall, claim.CommandNodeId);
                if (concurrency != ToolCallConcurrency.Exclusive)
                {
                    // A wave: consecutive calls of one concurrency class run together. Results join the
                    // provider context in call order whatever order they finish in.
                    var waveEnd = callIndex + 1;
                    while (waveEnd < acceptedCalls.Length
                           && CallConcurrency(acceptedCalls[waveEnd], claim.CommandNodeId) == concurrency)
                        waveEnd++;

                    var wave = acceptedCalls[callIndex..waveEnd];
                    var results = await ExecuteWaveAsync(toolContext, wave,
                        concurrency == ToolCallConcurrency.ConcurrentRead ? MaxConcurrentReadCalls : wave.Length, cancellationToken);
                    for (var waveIndex = 0; waveIndex < wave.Length; waveIndex++)
                    {
                        var waveCall = wave[waveIndex];
                        var replay = replays[callIndex + waveIndex];
                        if (waveCall.ArgumentError is not null)
                        {
                            messages.Add(ToolResultMessage(waveCall.Call.ProviderCallId,
                                replay.ResultContent(MalformedToolResultContent(waveCall.ArgumentError))).WithSource(waveCall.ExecutionId));
                            deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                            continue;
                        }
                        var waveResult = results[waveIndex]!;
                        messages.Add(HarnessMessage.ToolResult(waveCall.Call.ProviderCallId,
                            replay.ResultContent(ModelFacingResult(waveCall, waveResult.Content)),
                            waveResult.Image, waveResult.Video, waveResult.Audio).WithSource(waveCall.ExecutionId));
                        if (waveResult.Moved) toolContext = toolContext with { AfterMovedCommand = true };
                    }

                    callIndex = waveEnd - 1;
                    continue;
                }

                var result = await ExecuteAcceptedToolAsync(
                    toolContext, parsedCall, cancellationToken);
                if (result.TerminalContent is not null)
                {
                    if (contextTools.Coding is { } terminalCoding && acceptedCalls.Any(MayChangeFiles))
                        await terminalCoding.CompleteGroupAsync(runSequence - 1, cancellationToken);
                    await statistics.WrittenAsync();
                    await PersistSuccessAsync(
                        connectionString, claim, runSequence,
                        result.TerminalContent,
                        result.Asked ? parsedCall.ExecutionId : null,
                        cancellationToken, voiceOutboxWakeSignal);
                    return;
                }
                messages.Add(HarnessMessage.ToolResult(
                    parsedCall.Call.ProviderCallId,
                    replays[callIndex].ResultContent(ModelFacingResult(parsedCall, result.Content)),
                    result.Image, result.Video, result.Audio).WithSource(parsedCall.ExecutionId));
                if (result.Moved) toolContext = toolContext with { AfterMovedCommand = true };
                if (result.Yields) awaited.Add(parsedCall.Call.Name);
            }

            noteReceipt = messages.LastOrDefault(message => message.Kind == HarnessMessageKind.ToolResult)?.SourceMessageId;

            // D1.7: the completed group is a tool-group checkpoint when it could change files.
            if (contextTools.Coding is { } groupCoding && acceptedCalls.Any(MayChangeFiles))
                await groupCoding.CompleteGroupAsync(runSequence - 1, cancellationToken);

            if (awaited.Count > 0)
            {
                await statistics.WrittenAsync();
                await PersistSuccessAsync(connectionString, claim, runSequence, BackgroundStart.AssistantContent(awaited), null,
                    cancellationToken, voiceOutboxWakeSignal);
                return;
            }

            // What the next request needs from the database is read beside the look for new input, which mostly finds none. What the
            // person switched before they sent such input counts for the request that has it, so then it is read again.
            BeginStepReads();
            void BeginStepReads()
            {
                toolCatalog.BeginRefresh(cancellationToken);
                stepSettings?.Begin(cancellationToken);
                skillSession?.BeginBoundary(cancellationToken);
            }
            // Native steering owns wake delivery for steering-capable providers. Keeping
            // boundary delivery on the non-steering lane avoids racing an accepted offer
            // with the durable boundary claim.
            if (conversationWakeStore is not null
                && (providerCapabilities & ProviderCapabilities.RunSteering) == 0)
            {
                var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                var boundary = await conversationWakeStore.TryDeliverAtProviderBoundaryAsync(
                    claim, now, cancellationToken, room: new(KnownFreeTokens, PromptTokenBounds.RenderedMessageBytes));
                AddDelivered(boundary);
                if (boundary is { Withheld: { Count: > 0 } withheld }
                    && await OrPauseAsync(EventAdmission().FittingAsync(messages, withheld, bounds.Estimate(messages), cancellationToken)) is { Count: > 0 } fitting)
                    AddDelivered(await conversationWakeStore.TryDeliverAtProviderBoundaryAsync(
                        claim, now, cancellationToken, room: WakeRoom.None with { Counted = fitting }));

                void AddDelivered(ConversationWakeBoundaryDelivery? delivered)
                {
                    if (delivered is not { Count: > 0 }) return;
                    messages.Add(HarnessMessage.User(delivered.Content));
                    BeginStepReads();
                    preparedMaxCompletionTokens = null;
                    deltaBroadcaster?.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                }
            }
            // User steering accepted for this run (RunSteeringStore) joins it here, after
            // the group's saved results and before the next provider call. Native
            // steering providers receive it through their own steering lane instead.
            await DeliverSteeringAsync();
            async Task<bool> DeliverSteeringAsync()
            {
                if ((providerCapabilities & ProviderCapabilities.RunSteering) != 0) return false;
                steeringRead = (timeProvider ?? TimeProvider.System).GetTimestamp();
                if (await RunSteeringStore.DeliverAtBoundaryAsync(connectionString, claim, cancellationToken) is not { } steered) return false;
                // A follow-up is a new user input: active memory may note it, live before the follow-up and on replay
                // where its append starts in the run's input message.
                var steeredNote = activeMemory is null ? null
                    : await ActiveMemoryForSteeringAsync(activeMemory, connectionString, claim, context, steered, messages, cancellationToken);
                var followUp = steeredNote is null ? steered.Content : steeredNote + "\n\n" + steered.Content;
                if (steered.Joins && messages.FindLastIndex(message => message.Kind == HarnessMessageKind.User) is >= 0 and var earlier)
                    messages[earlier] = HarnessMessage.User(messages[earlier].Content + "\n\n" + followUp);
                else messages.Add(HarnessMessage.User(followUp));
                BeginStepReads();
                preparedMaxCompletionTokens = null;
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                if (notificationBroadcaster is not null && steered.Chatter is { } chatter)
                    foreach (var change in chatter)
                        notificationBroadcaster.NotifyChannelChatter(claim.OwnerUserId, change.ConversationId, change.EventId);
                return true;
            }
            if (contextTools.Pending is null) contextTools.PreviousNoOp = null;
            if (contextTools.Pending is not null)
            {
                context = await CompleteContextCheckpointAsync(connectionString, claim, provider, DeliverFramesAsync,
                    contextTools, conversationCompactionMaintenance, deltaBroadcaster, cancellationToken);
                lastAutomaticAttemptSequence = toolSequence; // The manual attempt already evaluated this boundary.
                MediaViewTool.PreservePendingMedia(messages, context.Messages);
                if (skillStore is not null)
                {
                    skillSession = await SkillContextSession.CreateAsync(connectionString, skillStore, claim, provider,
                        context.AgentId, context.Compaction?.Id, context.CurrentRunMessages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.Content ?? "", cancellationToken);
                    context = context with { Messages = await PrepareSkillsAsync(skillSession, context.Messages, logger, claim.Id, cancellationToken) };
                }
                var refreshed = await OrPauseAsync(PreparePromptAsync(provider, context.Messages,
                    HarnessToolChoice.Auto, promptMetrics, stepSettings,
                    runtimeContextStatusService, providerRuntimeSystemMessage, cancellationToken,
                    claim.ProviderReasoningEffort, contextTools.RecordMeasurement, MaintainRequestAsync, replayPolicy, PrepareReasoningAsync,
                    context.StatusSink(connectionString, claim, modelSupport.DatesPrompt), bounds));
                messages = refreshed.Messages;
                preparedMaxCompletionTokens = refreshed.MaxCompletionTokens;
            }
            else
            {
                if (skillSession is not null)
                    messages = await PrepareSkillsAsync(skillSession, messages, logger, claim.Id,
                        cancellationToken, atBoundary: true, systemRole: guidanceSystemRole);
                newGuidance = messages.Any(message => message.OptionalSkill);
            }
        }
    }

    private static async Task ExecuteInlineToolRunAsync(
        string connectionString,
        RunClaim claim,
        ProviderConfig provider,
        IProviderTurnExecutor providerTurnExecutor,
        HarnessProviderModelSupport modelSupport,
        RunContext context,
        ExecutionRoot executionRoot,
        AssistantDeltaBroadcaster? deltaBroadcaster,
        CancellationToken cancellationToken,
        ILogger<RunWorker>? logger,
        ExecJobStore? execJobStore,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor,
        MemoryStore? memoryStore,
        MemoryWikiStore? memoryWikiStore,
        MemoryEditQueue? memoryEditQueue,
        bool supportsNativeContinuation,
        string? continuationScope,
        IProviderPromptMetricsCapability? providerPromptMetrics,
        string providerDisplayName,
        IExecRuntime? execRuntime,
        RuntimeContextStatusService? runtimeContextStatusService,
        IProviderRuntimeSystemMessageCapability? providerRuntimeSystemMessage,
        CronJobStore? cronJobStore,
        IProviderRegistryReader? providerRegistry,
        CronJobWakeSignal? cronJobWakeSignal,
        TimeProvider? timeProvider,
        RunActivityTracker? activityTracker,
        IRunSteeringSource? steering,
        ConversationWakeStore? conversationWakeStore,
        AssistantAttachmentService? assistantAttachments,
        ContextToolSession contextTools,
        ConversationCompactionMaintenance? conversationCompactionMaintenance,
        SkillStore? skillStore, SkillContextSession? skillSession, SkillProviderActivity? skillActivity, SubagentStore? subagents, WebSearchService? webSearch,
        ICloakToolService? cloakTools, ConversationToolCatalog toolCatalog,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal, WebFetchService? webFetch, ToolCallPolicyChain? toolPolicy,
        LanguageToolService? languageTools, McpToolExecutor? mcpTools, NodeRunSession? nodeSession, MediaAdmission? mediaAdmission,
        SshService? ssh, Func<RunContext, CancellationToken, Task<RunContext>> deliverFrames, IOwnerRuntimes? ownerRuntimes = null,
        EbayService? ebay = null, RunProviderPlaces.Place? place = null, ForegroundCommands? foregroundCommands = null)
    {
        Task PrepareReasoningAsync(List<HarnessMessage> input, CancellationToken token) => HarnessReasoningReplay.MaterializeAsync(
            input, context.ReplayPolicy, connectionString, claim.OwnerUserId, claim.ConversationId, context.ScopeId, token);
        var continuationId = supportsNativeContinuation
            ? context.ProviderContinuationId
            : null;
        var systemPrompt = context.Messages.FirstOrDefault(message =>
                message.Kind == HarnessMessageKind.Instruction)?.Content
            ?? throw new InvalidOperationException(
                "Inline-tool provider transcript did not begin with a system instruction.");
        // The agent prompt that instruction was built from; only its edit fails the native turn.
        var agentSystemPrompt = context.AgentSystemPrompt;
        var continuationFingerprint = supportsNativeContinuation
            ? HarnessToolCatalog.ContinuationFingerprint(
                provider,
                continuationScope ?? throw new InvalidOperationException(
                    "Native continuation scope was unavailable."),
                systemPrompt, toolCatalog.Tools)
            : null;
        if (continuationId is not null
            && !string.Equals(
                context.ProviderContinuationFingerprint,
                continuationFingerprint,
                StringComparison.Ordinal))
        {
            await ClearProviderContinuationAsync(
                connectionString, claim, continuationId, cancellationToken);
            continuationId = null;
        }
        // The turn a branch's first one goes on from, in the thread of the conversation it was branched from.
        string? ForkTurnId() => continuationId is not null && continuationId == context.ProviderContinuationId
            ? context.ProviderContinuationForkTurnId : null;
        var unseen = continuationId is null ? null
            : await NativeThreads.UnseenAsync(connectionString, claim, context, continuationId, cancellationToken);
        if (continuationId is not null && unseen is null)
        {
            await ClearProviderContinuationAsync(connectionString, claim, continuationId, cancellationToken);
            continuationId = null;
        }
        var contextInjections = new ContextInjectionRecorder(connectionString, claim.OwnerUserId, claim.ConversationId, claim.Id, logger);
        using var mediaLeases = new MediaMemoryLeases();
        // Such an agent gets no runtime status, so what was switched among its MCP tools since its last turn, which of its questions
        // are still open, its task ledger and a branch's note go with its input. That input is new: this changes nothing that was sent.
        string? ledgerBlock = null;
        if (supportsNativeContinuation && context.LedgerStatus is { } ledgerStatus)
        {
            IReadOnlyList<SubagentStore.RosterMember> roster = [];
            if (context.Ledger)
                await using (var scope = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken))
                    roster = await SubagentStore.RosterAsync(scope.Connection, scope.Transaction, claim.ConversationId, cancellationToken);
            var notice = ledgerStatus.Native(roster);
            ledgerBlock = notice?.Lines;
            if (notice?.Told is { } replaced) await ConversationGoals.RecordToldAsync(connectionString, claim, replaced, cancellationToken);
        }
        List<HarnessMessage> WithTurnNotices(List<HarnessMessage> input)
        {
            var notices = string.Join("\n\n", new[]
            {
                context.FirstOfBranch ? ConversationBranchNote.InputBlock(context.BranchNote) : null,
                context.McpChange is { } change ? McpToolNotice.InputBlock(change) : null,
                context.OpenQuestions is { } open ? PendingUserQuestionStore.InputBlock(open) : null,
                ledgerBlock
            }.OfType<string>());
            if (notices.Length > 0 && input.FindIndex(message => message.Kind == HarnessMessageKind.User
                    && message.SourceMessageId == context.StatusAnchor) is >= 0 and var at)
                input[at] = input[at].WithContent(notices + "\n\n" + input[at].Content);
            return input;
        }
        var messages = supportsNativeContinuation
            ? WithTurnNotices(SelectNativeTurnMessages(context.Messages,
                [.. unseen?.Messages ?? [], .. RuntimeStatusFrames.ProjectInstructionsOnly(context.CurrentRunMessages, context.Frames)], continuationId))
            : context.Messages.ToList();
        if (skillStore is not null)
            skillSession = await SkillContextSession.CreateAsync(connectionString, skillStore, claim, provider,
                context.AgentId, context.Compaction?.Id,
                context.CurrentRunMessages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.Content ?? "",
                cancellationToken, supportsNativeContinuation, continuationId, continuationScope, context.Messages, timeProvider);
        if (skillSession is not null)
            messages = await PrepareSkillsAsync(skillSession, messages, logger, claim.Id, cancellationToken,
                nativeInputOnly: supportsNativeContinuation && continuationId is not null);
        DropOptionalSkillsForTransport(messages, HarnessProviderLimits.ConversationContextContentBytes(supportsNativeContinuation), context.ReplayPolicy);
        // The whole projected history as the input of a new native thread (or a rebuilt context window), with the
        // skills of that window.
        async Task PrepareFreshInputAsync()
        {
            messages = WithTurnNotices(context.Messages.ToList());
            if (skillStore is not null)
            {
                skillSession = await SkillContextSession.CreateAsync(connectionString, skillStore, claim, provider,
                    context.AgentId, context.Compaction?.Id,
                    context.CurrentRunMessages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.Content ?? "",
                    cancellationToken, supportsNativeContinuation, null, continuationScope, context.Messages, timeProvider);
                messages = await PrepareSkillsAsync(skillSession, messages, logger, claim.Id, cancellationToken);
            }
            DropOptionalSkillsForTransport(messages, HarnessProviderLimits.ConversationContextContentBytes(supportsNativeContinuation), context.ReplayPolicy);
        }
        int? preparedMaxCompletionTokens = null;
        if (!supportsNativeContinuation)
        {
            var preparedPrompt = await PreparePromptAsync(
                provider,
                messages,
                HarnessToolChoice.Auto,
                providerPromptMetrics
                    ?? throw new UnsupportedProviderCapabilityException(
                        provider.Type, nameof(IProviderPromptMetricsCapability)),
                runtimeSettingsAccessor,
                runtimeContextStatusService,
                providerRuntimeSystemMessage,
                cancellationToken,
                claim.ProviderReasoningEffort,
                contextTools.RecordMeasurement, replayPolicy: context.ReplayPolicy, prepareReasoning: PrepareReasoningAsync,
                statusSink: context.StatusSink(connectionString, claim));
            messages = preparedPrompt.Messages;
            preparedMaxCompletionTokens = preparedPrompt.MaxCompletionTokens;
        }
        var usageAccumulator = new RunUsageAccumulator();
        var resumeContextCheckpoint = false;
        var restoreMissingCodexThread = false;
        var toolSequence = 0;
        var runSequence = 1;
        string? pendingTerminalContent = null;
        Guid? pendingQuestionExecutionId = null;
        var pressureNotices = new ExecutionPressureNotice(ownerRuntimes, claim.OwnerUserId);
        var leadReminder = context.Lead ? new CodingLeadReminder(connectionString, claim, toolSequence) : null;
        var toolContext = new ToolExecutionContext(
            connectionString,
            claim,
            context.AgentId,
            executionRoot,
            execJobStore,
            runtimeSettingsAccessor,
            memoryStore,
            memoryWikiStore,
            memoryEditQueue,
            deltaBroadcaster,
            execRuntime,
            logger,
            provider,
            cronJobStore,
            providerRegistry,
            cronJobWakeSignal,
            timeProvider ?? TimeProvider.System,
            conversationWakeStore,
            assistantAttachments,
            contextTools, modelSupport.Images, SupportsVideoToolResults: modelSupport.Videos, Skills: skillStore, Subagents: subagents, WebSearch: webSearch, WebFetch: webFetch, CloakTools: cloakTools, SupportsAudioToolResults: modelSupport.Audio,
            PromptMetrics: providerPromptMetrics, AdvertisedTools: toolCatalog.Tools, NativeContinuation: supportsNativeContinuation,
            ToolPolicy: toolPolicy, Coding: contextTools.Coding, LanguageTools: languageTools, Mcp: mcpTools, Nodes: nodeSession, Media: mediaAdmission, ModelMediaLimits: modelSupport.MediaLimits, MediaLeases: mediaLeases,
            Ssh: ssh, ReasoningEfforts: modelSupport.ReasoningEfforts, OwnerRuntimes: ownerRuntimes, Ebay: ebay, ForegroundCommands: foregroundCommands);
        async Task<GuidanceOffer?> PrepareNativeGuidanceAsync(CancellationToken token)
        {
            if (skillSession is null || pendingTerminalContent is not null || contextTools.Pending is not null) return null;
            var input = await PrepareSkillsAsync(skillSession, messages, logger, claim.Id, token,
                atBoundary: true, nativeInputOnly: true);
            var skills = input.Where(message => message.OptionalSkill && message.Skill is not null).ToList();
            if (skills.Count == 0) return null;
            var reserve = runtimeSettingsAccessor is null ? 4096 : (await runtimeSettingsAccessor.GetAsync(token)).ReservedCompletionTokens;
            var retained = skillSession.RetainedBytes;
            string Text() => string.Join("\n\n", skills.Select(message => message.Content!));
            while (skills.Count > 0 && !GuidanceMessages.FitsNativeInput(contextTools.Measurement, retained, Text(), reserve))
                SkillForms.GiveWay(skills);
            if (skills.Count == 0) return null;
            var admitted = input.Where(message => !message.OptionalSkill).Concat(skills).ToList();
            // One native write, separate identities/receipts. A changed skill
            // selection cannot mutate the already measured offer's body.
            var offered = Text();
            var session = skillSession;
            return new(offered, async sendToken =>
            {
                var ready = false;
                try
                {
                    if (pendingTerminalContent is not null || contextTools.Pending is not null || token.IsCancellationRequested) return false;
                    await EnsureClaimExecutionEligibleAsync(connectionString, claim.OwnerUserId, claim.Id, sendToken);
                    var rechecked = await session.SubmitAsync(admitted, sendToken);
                    if (!skills.All(skill => rechecked.Any(message => message.Skill == skill.Skill))) return false;
                    await EnsureClaimExecutionEligibleAsync(connectionString, claim.OwnerUserId, claim.Id, sendToken);
                    if (!await session.IsCurrentAsync(sendToken)) return false;
                    ready = true;
                    return true;
                }
                finally
                {
                    if (!ready) await SkillAuxiliaryAsync(session.AbandonPreparedAsync, logger, claim.Id, CancellationToken.None);
                }
            }, async (accepted, receiptToken) =>
            {
                if (accepted) await AcceptSkillsAsync(session, logger, claim.Id, receiptToken);
                else await SkillAuxiliaryAsync(session.UnknownAsync, logger, claim.Id, receiptToken);
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                if (accepted)
                    contextInjections.CaptureWireText(new("guidance", "Guidance sent during the turn", "native_steer", offered, "after"));
            });
        }
        // The adapter owns safe boundaries and prioritizes human input.
        var guidanceTransport = !providerTurnExecutor.SupportsGuidance || skillSession is null
            ? null : new GuidanceTransport(
            async (thread, token) =>
            {
                if (skillSession is not null)
                    await SkillAuxiliaryAsync(receiptToken => skillSession.StartedAsync(thread, receiptToken), logger, claim.Id, token);
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
            }, PrepareNativeGuidanceAsync,
            async token =>
            {
                contextTools.ResetMeasurement();
                if (skillSession is not null)
                    await SkillAuxiliaryAsync(skillSession.NativeCompactedAsync, logger, claim.Id, token);
                deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
            });

        while (true)
        {
            if (restoreMissingCodexThread)
            {
                // This retry follows an exact pre-turn rejection. The already projected canonical
                // history includes the current run's original input and frames, and has no effects
                // from the rejected attempt. Forget only the missing continuation.
                await ClearProviderContinuationAsync(connectionString, claim, continuationId!, cancellationToken);
                continuationId = null;
                restoreMissingCodexThread = false;
                await PrepareFreshInputAsync();
            }
            if (await toolCatalog.RefreshAsync(cancellationToken))
            {
                preparedMaxCompletionTokens = null;
                if (supportsNativeContinuation)
                {
                    continuationFingerprint = HarnessToolCatalog.ContinuationFingerprint(provider,
                        continuationScope!, systemPrompt, toolCatalog.Tools);
                    if (continuationId is not null)
                    {
                        await ClearProviderContinuationAsync(connectionString, claim, continuationId, cancellationToken);
                        continuationId = null;
                        context = await LoadContextAsync(connectionString, claim, cancellationToken,
                            replayPolicy: context.ReplayPolicy,
                            maximumContentBytes: HarnessProviderLimits.MaxNativeContextContentBytes,
                            omitCompactedPayloads: context.OmitCompactedPayloads);
                        contextTools.Context = context;
                        await PrepareFreshInputAsync();
                    }
                }
            }
            int? maxCompletionTokens = null;
            if (!supportsNativeContinuation)
            {
                var promptMetrics = providerPromptMetrics
                    ?? throw new UnsupportedProviderCapabilityException(
                        provider.Type, nameof(IProviderPromptMetricsCapability));
                if (preparedMaxCompletionTokens is int prepared)
                {
                    maxCompletionTokens = prepared;
                    preparedMaxCompletionTokens = null;
                }
                else
                {
                    maxCompletionTokens = await CalculateCompletionAdmissionAsync(
                        provider, messages, HarnessToolChoice.Auto, promptMetrics,
                        runtimeSettingsAccessor, cancellationToken, claim.ProviderReasoningEffort,
                        contextTools.RecordMeasurement, replayPolicy: context.ReplayPolicy, prepareReasoning: PrepareReasoningAsync);
                }
            }
            using var callbackGate = new SemaphoreSlim(1, 1);
            var activeCallbacks = new HashSet<Task>();
            var callbacksClosed = false;
            var callbackAdmitted = false;
            Exception? callbackFailure = null;
            var outputPersistenceFailed = false;
            string? completedAssistantContent = null;
            string? movedStep = null; // The step (HarnessToolInvocation.Step) whose command moved to the background.
            string? awaitingStep = null; // The step after which the turn ends to wait for its background calls (BackgroundStart).
            var awaited = new List<string>();
            // The native turn's calls that wait for a result, and how many got one: a thread is kept only if it has them all.
            NativeThreads.Fence? nativeTurn = null;
            var openCalls = new HashSet<string>(StringComparer.Ordinal);
            var returnedCalls = 0;
            var seenCalls = new HashSet<string>(StringComparer.Ordinal);
            var badCalls = new BadToolCallStreak();
            Task<HarnessToolResult> AdmitToolAsync(
                HarnessToolInvocation invocation, CancellationToken token) =>
                AdmitCallback(async () =>
                {
                    ArgumentNullException.ThrowIfNull(invocation);
                    ProviderResultContract.ValidateToolCall(invocation.Call);
                    lock (openCalls)
                    {
                        invocation = invocation with { Call = WithOwnCallId(invocation.Call, seenCalls) };
                        openCalls.Add(invocation.Call.CallId);
                    }
                    var result = await HandleToolAsync(invocation, token);
                    lock (openCalls)
                    {
                        openCalls.Remove(invocation.Call.CallId);
                        returnedCalls++;
                    }
                    return result;
                });

            Task<T> AdmitCallback<T>(Func<Task<T>> start)
            {
                lock (activeCallbacks)
                {
                    if (callbacksClosed)
                        throw new InvalidOperationException("The provider turn no longer accepts tool callbacks.");
                    callbackAdmitted = true;
                    var task = start();
                    activeCallbacks.Add(task);
                    _ = task.ContinueWith(completed =>
                    {
                        lock (activeCallbacks)
                        {
                            activeCallbacks.Remove(completed);
                            if (completed.Exception is { } failure)
                                callbackFailure ??= failure.GetBaseException();
                            else if (completed.IsCanceled)
                                callbackFailure ??= new TaskCanceledException(completed);
                        }
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    return task;
                }
            }
            Task AdmitOutputAsync(IReadOnlyList<HarnessOutputItem> output, CancellationToken token) =>
                AdmitCallback(async () =>
                {
                    ProviderResultContract.ValidateOrderedOutput(output);
                    await callbackGate.WaitAsync(token);
                    try
                    {
                        // Terminal tool text belongs to Core; subsequent provider
                        // prose must not become an extra durable answer.
                        if (pendingTerminalContent is not null) return true;
                        try
                        {
                            runSequence = await CompletedOutputPersistence.PersistAsync(
                                connectionString, claim, runSequence, output, token);
                        }
                        catch
                        {
                            // An unacknowledged commit cannot safely be replayed as
                            // an aggregated partial message at a different sequence.
                            outputPersistenceFailed = true;
                            throw;
                        }
                        var assistant = output.LastOrDefault(item => !item.Reasoning
                            && !string.IsNullOrWhiteSpace(item.Content));
                        if (assistant is not null) completedAssistantContent = assistant.Content;
                        deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id, kept: true, callsGoOn: true);
                        deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                        if (assistant is not null) voiceOutboxWakeSignal?.RunCommitted();
                        return true;
                    }
                    finally { callbackGate.Release(); }
                });
            async Task<HarnessToolResult> HandleToolAsync(
                HarnessToolInvocation invocation,
                CancellationToken callbackCancellationToken)
            {
                ProviderResultContract.ValidateOrderedOutput(invocation.PrecedingOutput);
                ParsedToolCall parsedCall;
                await callbackGate.WaitAsync(callbackCancellationToken);
                try
                {
                    // The previous callback's result has been handed over to the native provider.
                    mediaLeases.ReleaseAll();
                    parsedCall = ParseProviderToolCall(
                        invocation.Call, providerDisplayName,
                        toolCatalog.Tools) with
                    {
                        ExecutionId = Guid.NewGuid()
                    };
                    badCalls.Observe(invocation.Step, valid: parsedCall.ArgumentError is null);
                    // The provider's own words to the model stay as they are: the record says what the model was told.
                    if (badCalls.Plain && invocation.Call.Refusal is null)
                        parsedCall = Plainly(parsedCall, invocation.Call, toolCatalog.Tools);
                    if (contextTools.Pending is not null || pendingTerminalContent is not null
                        && !(awaitingStep is not null && invocation.Step == awaitingStep && parsedCall.ContextCompact is null))
                    {
                        parsedCall = RejectAfterParsing(parsedCall, awaitingStep is null
                            ? "A terminal tool was already called and must be the final tool call in a turn."
                            : "Not run: your turn has ended to wait for the call you started with 'yield'.");
                    }
                    LogCorrection(logger, claim, parsedCall);
                    var precedingOutput = invocation.PrecedingOutput
                        .Where(item => !string.IsNullOrWhiteSpace(item.Content))
                        .ToArray();
                    try
                    {
                        await PersistAcceptedProviderTurnAsync(
                            connectionString, claim, context.AgentId,
                            null, null, null, null,
                            toolSequence + 1, runSequence + precedingOutput.Length, [parsedCall],
                            callbackCancellationToken,
                            Guid.NewGuid(),
                            precedingOutput);
                    }
                    catch (Exception acceptanceFailure) when (
                        !callbackCancellationToken.IsCancellationRequested && precedingOutput.Length > 0)
                    {
                        // The native transport has handed this output to us. Recover it
                        // only if acceptance did not commit; a lost commit response must
                        // not duplicate commentary already saved alongside the tool.
                        try
                        {
                            runSequence = await PersistUnacceptedInlineOutputAsync(
                                connectionString, claim, parsedCall.ExecutionId,
                                runSequence, precedingOutput, callbackCancellationToken);
                            deltaBroadcaster?.NotifyDurableStateChanged(
                                claim.OwnerUserId, claim.ConversationId);
                        }
                        catch (Exception recoveryFailure)
                        {
                            throw new AggregateException(
                                "Saving accepted provider output failed, and its recovery also failed.",
                                acceptanceFailure, recoveryFailure);
                        }
                        throw;
                    }
                    toolSequence++;
                    leadReminder?.Observe(parsedCall.Call.Name, toolSequence);
                    runSequence += precedingOutput.Length + 1;
                    deltaBroadcaster?.AcknowledgeToolCallStarted(
                        claim.OwnerUserId, claim.ConversationId, claim.Id,
                        parsedCall.Call.ProviderCallId);
                    // The output preceding this native tool call is now durable. Begin a
                    // fresh transient provider segment so later assistant items cannot be
                    // appended to the already-rendered pre-tool message.
                    deltaBroadcaster?.ResetProviderTurn(
                        claim.OwnerUserId, claim.ConversationId, claim.Id, kept: true, callsGoOn: true);
                    deltaBroadcaster?.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                    if (precedingOutput.Any(item => !item.Reasoning)) voiceOutboxWakeSignal?.RunCommitted();

                    if (parsedCall.ArgumentError is not null)
                    {
                        if (badCalls.Exhausted)
                            throw new InvalidOperationException(BadToolCalls.LimitMessage(providerDisplayName, parsedCall.ArgumentError));
                        return new HarnessToolResult(
                            MalformedToolResultContent(parsedCall.ArgumentError),
                            Success: false);
                    }
                    var toolResult = await ExecuteAcceptedToolAsync(
                        toolContext with
                        {
                            CurrentPrompt = skillSession?.KnownInput(messages) ?? messages,
                            KnownSkillRevisions = skillSession?.KnownRevisions,
                            AfterMovedCommand = movedStep is not null && invocation.Step == movedStep
                        }, parsedCall, callbackCancellationToken);
                    if (toolResult.Moved) movedStep = invocation.Step;
                    if (parsedCall.SkillLookup is not null && toolResult.Success)
                        skillSession?.ObserveLookup(toolResult.Content, parsedCall.ExecutionId);
                    // D1.7: each native callback is its own tool group.
                    if (contextTools.Coding is { } coding && MayChangeFiles(parsedCall))
                        await coding.CompleteGroupAsync(runSequence - 1, callbackCancellationToken);
                    if (toolResult.Yields)
                    {
                        awaitingStep = invocation.Step;
                        awaited.Add(parsedCall.Call.Name);
                        pendingTerminalContent = BackgroundStart.AssistantContent(awaited);
                    }
                    if (toolResult.TerminalContent is not null)
                    {
                        awaitingStep = null;
                        pendingTerminalContent = toolResult.TerminalContent;
                        pendingQuestionExecutionId = toolResult.Asked ? parsedCall.ExecutionId : null;
                    }
                    activityTracker?.ProviderProgress(claim.Id);
                    if (parsedCall.ContextCompact is null) contextTools.PreviousNoOp = null;
                    var modelFacing = ModelFacingResult(parsedCall, toolResult.Content);
                    if (toolResult.TerminalContent is null && contextTools.Pending?.ExecutionId != parsedCall.ExecutionId)
                    {
                        // The provider keeps the noted result in its own thread; the record renders it alike when Harness sends
                        // the history to a new one.
                        var sent = ToolResultNotes.SentBy(claim.Id, context.Frames);
                        if (await pressureNotices.ReadAsync(sent, callbackCancellationToken) is { } pressure)
                        {
                            if (await TryAddNoteAsync(pressure.Kind, pressure.Text)) pressureNotices.Delivered(pressure);
                        }
                        else if (leadReminder is not null
                            && await leadReminder.ReadAsync(sent, toolSequence, callbackCancellationToken) is { } reminder
                            && await TryAddNoteAsync(ToolResultNoteKind.LeadReminder, reminder))
                            leadReminder.Delivered(toolSequence);
                    }

                    async Task<bool> TryAddNoteAsync(ToolResultNoteKind kind, string text)
                    {
                        var noted = ToolResultNotes.Render(modelFacing, kind, text);
                        if (ReferenceEquals(noted, modelFacing)
                            || !await ToolResultNotes.RecordAsync(connectionString, claim, context.ScopeId, context.StatusWindow,
                                parsedCall.ExecutionId, kind, text, callbackCancellationToken)) return false;
                        modelFacing = noted;
                        context = context with { Frames = [.. context.Frames, ToolResultNotes.Frame(claim.Id, parsedCall.ExecutionId, kind, text)] };
                        return true;
                    }
                    contextInjections.CaptureNativeToolResult(parsedCall.ExecutionId, parsedCall.Call.ProviderCallId, modelFacing);
                    return new HarnessToolResult(
                        modelFacing, toolResult.Success,
                        ContextCheckpointRequested: contextTools.Pending?.ExecutionId == parsedCall.ExecutionId,
                        Image: toolResult.Image, Video: toolResult.Video, Audio: toolResult.Audio);
                }
                finally
                {
                    callbackGate.Release();
                }
            }

            var streamedAssistantBytes = 0;
            var streamedReasoningBytes = 0;
            // Billed usage the native provider reported for this call so far; recorded
            // when the call then fails, so a failed turn's consumed tokens are not lost.
            HarnessTurnUsage? reportedUsage = null;
            HarnessTurnResult result;
            using var providerCall = place is null ? null : await place.EnterAsync(cancellationToken);
            activityTracker?.BeginProviderTurn(claim.Id);
            try
            {
                Exception? providerFailure = null;
                try
                {
                    if (skillSession is not null)
                        messages = await skillSession.SubmitAsync(messages, cancellationToken);
                    await EnsureClaimExecutionEligibleAsync(connectionString, claim.OwnerUserId, claim.Id, cancellationToken);
                    if (supportsNativeContinuation)
                        nativeTurn = await NativeThreads.BeginAsync(connectionString, claim, ForkTurnId() is null ? continuationId : null, cancellationToken);
                    contextInjections.CaptureRequest(messages, toolCatalog.Tools, mediaEvidenceLabels: false,
                        wireTexts: NativeWireTexts(provider.Type, resumeContextCheckpoint, continuationId, messages));
                    using var foregroundActivity = skillActivity?.BeginForeground(provider);
                    result = await RunProviderPlaces.Place.Call.ObserveAsync(providerCall, providerTurnExecutor.ExecuteTurnAsync(
                        provider,
                        new HarnessTurnRequest(
                        messages,
                        provider.Model,
                        continuationId,
                        Tools: toolCatalog.Tools,
                        ReasoningEffort: claim.ProviderReasoningEffort,
                        OrderedToolCallback: AdmitToolAsync,
                        ContentDeltaCallback: delta =>
                        {
                            ProviderResultContract.AccumulateStreamingDelta(
                                ref streamedAssistantBytes, delta,
                                MaxAssistantContentBytes, "assistant output");
                            deltaBroadcaster?.Publish(
                                claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                            activityTracker?.ProviderProgress(claim.Id, responding: true);
                            return ValueTask.CompletedTask;
                        },
                            ReasoningDeltaCallback: delta =>
                        {
                            ProviderResultContract.AccumulateStreamingDelta(
                                ref streamedReasoningBytes, delta,
                                MaxReasoningContentBytes, "reasoning output");
                            deltaBroadcaster?.PublishReasoning(
                                claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                            activityTracker?.ProviderProgress(claim.Id);
                            return ValueTask.CompletedTask;
                        },
                            MaxCompletionTokens: maxCompletionTokens,
                            ThinkingTokenBudget: -1,
                            RunId: claim.Id,
                            Attribution: claim.UsageAttribution,
                            ContinuationForkTurnId: ForkTurnId(),
                            ToolCallStartedCallback: call =>
                            {
                                ProviderResultContract.ValidateToolCallStart(call);
                                deltaBroadcaster?.PublishToolCallStarted(
                                    claim.OwnerUserId, claim.ConversationId, claim.Id, call);
                                activityTracker?.ProviderProgress(claim.Id);
                                return ValueTask.CompletedTask;
                            },
                            ToolCallDeltaCallback: piece =>
                            {
                                deltaBroadcaster?.PublishToolCallDelta(
                                    claim.OwnerUserId, claim.ConversationId, claim.Id, piece);
                                activityTracker?.ProviderProgress(claim.Id);
                                return ValueTask.CompletedTask;
                            },
                            ProviderProgressCallback: progress =>
                            {
                                ProviderTelemetryContract.ValidateProgress(progress);
                                deltaBroadcaster?.PublishProviderProgress(
                                    claim.OwnerUserId, claim.ConversationId, claim.Id, progress);
                                activityTracker?.ProviderProgress(claim.Id);
                                return ValueTask.CompletedTask;
                            },
                            SubagentActivityCallback: activity =>
                            {
                                activityTracker?.ApplySubagent(claim.Id, activity);
                                return ValueTask.CompletedTask;
                            },
                            PromptCaching: HarnessPromptCaching.PreferReuse,
                            RequestLane: claim.IsSubagent || claim.Heartbeat
                                ? HarnessProviderRequestLane.BackgroundMaintenance
                                : HarnessProviderRequestLane.ForegroundConversation,
                            Steering: steering,
                            ContextCheckpointResume: resumeContextCheckpoint,
                            ContinuationScope: continuationScope,
                            UsageUpdatedCallback: usage =>
                            {
                                reportedUsage = usage;
                                if (usage.ContextTokens is long occupied && usage.ContextMaximumTokens is long capacity)
                                {
                                    // Native occupancy belongs to the provider, not a
                                    // reconstruction or accumulated billing counters.
                                    contextTools.RecordNativeMeasurement(occupied, capacity);
                                }
                                else contextTools.ResetMeasurement();
                            },
                            OutputCompletedCallback: AdmitOutputAsync,
                            Guidance: guidanceTransport),
                        cancellationToken));
                    if (skillSession is not null) await AcceptSkillsAsync(skillSession, logger, claim.Id, cancellationToken);
                }
                catch (Exception failure)
                {
                    providerFailure = failure;
                    throw;
                }
                finally
                {
                    Task[] pendingCallbacks;
                    lock (activeCallbacks)
                    {
                        callbacksClosed = true;
                        pendingCallbacks = activeCallbacks.ToArray();
                    }
                    // Providers may cancel their await before our tools have finished
                    // cancellation cleanup. Keep turn-owned resources alive until all
                    // admitted first-party callbacks actually settle.
                    var callbacksJoined = Task.WhenAll(pendingCallbacks);
                    try { await callbacksJoined; }
                    catch when (providerFailure is not null) { /* The provider failure stays primary. */ }
                    Exception? recordedCallbackFailure;
                    lock (activeCallbacks) recordedCallbackFailure = callbackFailure;
                    if (providerFailure is null)
                    {
                        if (recordedCallbackFailure is not null)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(recordedCallbackFailure).Throw();
                    }
                    else
                    {
                        // The provider's failure propagates unchanged; a distinct callback
                        // failure is still diagnosed rather than silently dropped.
                        foreach (var secondary in SecondaryCallbackFailures(providerFailure,
                                     recordedCallbackFailure, callbacksJoined.Exception))
                            LogSecondaryCallbackFailure(logger, claim, providerFailure, secondary);
                    }
                }
            }
            catch (Exception exception)
            {
                if (exception is CodexContinuationMissingException && provider.Type == ProviderTypes.Codex
                    && continuationId is not null && !callbackAdmitted && reportedUsage is null
                    && streamedAssistantBytes == 0 && streamedReasoningBytes == 0
                    && !cancellationToken.IsCancellationRequested)
                {
                    restoreMissingCodexThread = true;
                    continue;
                }
                // The success path below never runs here, so this is the one record. A
                // cancelled run still records what it consumed, within a short bound.
                if (reportedUsage is { PromptTokens: long, CompletionTokens: long } billed)
                {
                    using var bound = cancellationToken.IsCancellationRequested
                        ? new CancellationTokenSource(TimeSpan.FromSeconds(5)) : null;
                    try
                    {
                        await AccumulateAndPersistUsageAsync(connectionString, claim, usageAccumulator, billed,
                            null, providerDisplayName, bound?.Token ?? cancellationToken);
                    }
                    catch (Exception usageFailure)
                    {
                        // The provider failure stays primary; the lost record is diagnosed.
                        LogSecondaryCallbackFailure(logger, claim, exception, usageFailure);
                    }
                }
                if (exception is IHarnessProviderStreamFailure failure)
                {
                    if (!outputPersistenceFailed)
                    {
                        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                            await SaveStoppedOutputAsync(connectionString, claim, runSequence, failure.PartialTurn, logger);
                        else
                            await PersistPartialProviderTurnAsync(
                                connectionString, claim, runSequence,
                                failure.PartialTurn, cancellationToken);
                    }
                    if (failure.PartialTurn.Kept is { } kept && nativeTurn is not null && kept.AnsweredCalls == returnedCalls
                        && (continuationId is null || ForkTurnId() is not null || continuationId == kept.ContinuationId)
                        && await NativeThreads.KeepAsync(connectionString, claim, kept, nativeTurn, continuationFingerprint!, openCalls,
                            unseen?.Runs ?? [], logger)
                        && kept.NativeTurnId is not null && skillSession is not null)
                        await AcceptSkillsAsync(skillSession, logger, claim.Id, CancellationToken.None);
                    deltaBroadcaster?.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                }
                throw;
            }
            finally
            {
                if (skillSession is not null) await ReleaseSkillsAsync(skillSession, logger, claim.Id);
                activityTracker?.EndProviderTurn(claim.Id);
            }

            if (!string.IsNullOrWhiteSpace(result.AssistantContent)
                || result.OrderedOutput?.Any(item => !item.Reasoning
                    && !string.IsNullOrWhiteSpace(item.Content)) == true)
                activityTracker?.MarkResponding(claim.Id);

            ValidateProviderTurnResult(
                result, providerDisplayName,
                allowDeferredToolCalls: false,
                allowNativeIds: supportsNativeContinuation,
                allowOrderedOutput: true);
            await AccumulateAndPersistUsageAsync(
                connectionString, claim, usageAccumulator, result.Usage,
                result.ProviderMetrics, providerDisplayName, cancellationToken);
            NotifySubagentParent(deltaBroadcaster, claim);
            LogProviderTurn(logger, claim.Id, result);

            if (contextTools.Pending is not null)
            {
                if (!result.ContextCheckpoint)
                    throw new InvalidOperationException("Provider did not acknowledge the requested context checkpoint.");
                activityTracker?.ContextCheckpointCompleted(claim.Id);
                context = await CompleteContextCheckpointAsync(connectionString, claim, provider, deliverFrames,
                    contextTools, conversationCompactionMaintenance, deltaBroadcaster, cancellationToken);
                if (context.ProviderContinuationId is not null)
                    await ClearProviderContinuationAsync(connectionString, claim,
                        context.ProviderContinuationId, cancellationToken);
                continuationId = null;
                resumeContextCheckpoint = supportsNativeContinuation;
                await PrepareFreshInputAsync();
                if (!supportsNativeContinuation)
                {
                    var refreshed = await PreparePromptAsync(provider, messages, HarnessToolChoice.Auto,
                        providerPromptMetrics!, runtimeSettingsAccessor, runtimeContextStatusService,
                        providerRuntimeSystemMessage, cancellationToken, claim.ProviderReasoningEffort,
                        contextTools.RecordMeasurement, replayPolicy: context.ReplayPolicy, prepareReasoning: PrepareReasoningAsync,
                        statusSink: context.StatusSink(connectionString, claim));
                    messages = refreshed.Messages;
                    preparedMaxCompletionTokens = refreshed.MaxCompletionTokens;
                }
                deltaBroadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id);
                continue;
            }
            if (result.ContextCheckpoint)
                throw new InvalidOperationException("Provider returned an unrequested context checkpoint.");
            resumeContextCheckpoint = false;

            string? nativeTurnId = null;
            if (supportsNativeContinuation)
            {
                continuationId = RequireNativeProviderId(result.ContinuationId, "continuation");
                nativeTurnId = RequireNativeProviderId(result.NativeTurnId, "turn");
            }
            if (result.ToolCalls.Count != 0)
                throw new InvalidOperationException(
                    "Inline-tool provider returned deferred tool calls instead of executing configured callbacks.");
            var terminalAssistantContent = result.OrderedOutput is null
                ? result.AssistantContent
                : string.Join('\n', result.OrderedOutput
                    .Where(item => !item.Reasoning && !string.IsNullOrWhiteSpace(item.Content))
                    .Select(item => item.Content));
            if (string.IsNullOrWhiteSpace(terminalAssistantContent))
                terminalAssistantContent = completedAssistantContent;
            if (pendingTerminalContent is not null)
                terminalAssistantContent = pendingTerminalContent;
            if (string.IsNullOrWhiteSpace(terminalAssistantContent))
            {
                // Mirror the success path's reasoning selection: ordered output
                // owns its items, otherwise the aggregate reasoning is one row.
                var unansweredOutput = result.OrderedOutput?
                    .Where(item => !string.IsNullOrWhiteSpace(item.Content)).ToArray();
                var reasoningSaved = unansweredOutput is null
                    ? !string.IsNullOrWhiteSpace(result.ReasoningContent)
                    : unansweredOutput.Length != 0;
                if (unansweredOutput is { Length: > 0 })
                    await CompletedOutputPersistence.PersistAsync(
                        connectionString, claim, runSequence, unansweredOutput, cancellationToken);
                else if (unansweredOutput is null && reasoningSaved)
                    await PersistPartialProviderTurnAsync(
                        connectionString, claim, runSequence,
                        new HarnessPartialTurn(null, result.ReasoningContent), cancellationToken);
                if (reasoningSaved)
                    deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                throw new InvalidOperationException(
                    EmptyTerminalResponseMessage("Provider", reasoningSaved));
            }
            if (Encoding.UTF8.GetByteCount(terminalAssistantContent) > MaxAssistantContentBytes)
                throw new InvalidOperationException(
                    $"Provider assistant content exceeded the {MaxAssistantContentBytes}-byte UTF-8 limit.");
            if (result.ReasoningContent is { Length: > 0 } reasoning
                && Encoding.UTF8.GetByteCount(reasoning) > MaxReasoningContentBytes)
                throw new InvalidOperationException(
                    $"Provider reasoning content exceeded the {MaxReasoningContentBytes}-byte UTF-8 limit.");

            if (pendingTerminalContent is not null)
            {
                // Any provider prose after the terminal tool is transient. Core owns the
                // durable question so every provider and channel observes one contract.
                deltaBroadcaster?.ResetProviderTurn(
                    claim.OwnerUserId, claim.ConversationId, claim.Id);
            }
            await PersistInlineSuccessAsync(
                connectionString, claim, continuationId, nativeTurnId,
                runSequence,
                pendingTerminalContent is null ? result.ReasoningContent : null,
                terminalAssistantContent,
                pendingTerminalContent is null ? result.OrderedOutput : null,
                continuationFingerprint, agentSystemPrompt,
                pendingQuestionExecutionId,
                cancellationToken, voiceOutboxWakeSignal, finalReply: pendingTerminalContent is null, unseen?.Runs ?? []);
            return;
        }
    }

    // A call ID pairs a call with its result and is used once in a run. Some servers number the calls of every reply from the
    // start again, and a model that writes its own IDs repeats them. The call is a new one either way, so it gets an ID of its own.
    private static HarnessToolCall WithOwnCallId(HarnessToolCall call, HashSet<string> seen)
    {
        while (!seen.Add(call.CallId)) call = call with { CallId = HarnessToolCall.NewCallId() };
        return call;
    }

    private static ParsedToolCall Plainly(ParsedToolCall call, HarnessToolCall received, IReadOnlyList<HarnessToolDefinition> advertised) =>
        call.ArgumentError is not { } error ? call : call with
        {
            ArgumentError = BadToolCalls.Plainly(error, received, ToolCallNormalizer.ResolveName(received.Name, advertised).Tool)
        };

    // Central admission: resolve the advertised tool, normalize arguments against
    // its schema (ToolCallNormalizer), then run the tool's own parser on the
    // normalized form. The returned Call is what executes and is persisted in
    // provider_tool_name/provider_arguments_json; Correction keeps the provider's
    // original name/arguments for replay plus the note shown with the result.
    // A rejected call keeps its original name and arguments unchanged.
    private static ParsedToolCall ParseProviderToolCall(
        HarnessToolCall call,
        string providerLabel,
        IReadOnlyList<HarnessToolDefinition> advertised)
    {
        var received = new ToolCall(call.CallId, call.Name, call.ArgumentsJson);
        if (call.Refusal is { } refusal)
            return new(received, null, null, null, null, null, null, ArgumentError: refusal);
        if (call.Name == HarnessToolCall.Unnamed && !call.CutByOutputLimit)
            return new(received, null, null, null, null, null, null, ArgumentError: ToolCallNormalizer.UnnamedToolError(providerLabel));
        var resolution = ToolCallNormalizer.ResolveName(call.Name, advertised);
        if (call.CutByOutputLimit)
            return new(received, null, null, null, null, null, null,
                ArgumentError: ToolCallNormalizer.OutputLimitCutError(providerLabel, call.Name,
                    call.OversizedArgumentBytes ?? Encoding.UTF8.GetByteCount(call.ArgumentsJson)));
        if (call.OversizedArgumentBytes is { } oversizedBytes)
            return new(received, null, null, null, null, null, null,
                ArgumentError: ToolCallNormalizer.OversizedArgumentsError(
                    providerLabel, call.Name, resolution.Tool, oversizedBytes));
        if (resolution.Tool is not { } tool)
            return new(received, null, null, null, null, null, null,
                ArgumentError: ToolCallNormalizer.UnknownToolError(providerLabel, call.Name, resolution));

        // MCP tools are admitted against their compiled advertised schema (docs/mcp.md#execution).
        var schema = tool.Mcp is null ? ToolCallNormalizer.ForegroundSchema(tool.Name) : ToolCallNormalizer.Compile(tool.InputSchema);
        var arguments = ToolCallNormalizer.NormalizeArguments(tool.Name, schema, call.ArgumentsJson);
        var parsed = arguments.Error is null
            ? tool.Mcp is { } mcp
                ? McpArguments.TryValidate(tool, schema, arguments.ArgumentsJson, out var mcpError)
                    ? new ParsedToolCall(new ToolCall(call.CallId, tool.Name, arguments.ArgumentsJson), null, null, null, null, null, null, Mcp: mcp)
                    : new ParsedToolCall(new ToolCall(call.CallId, tool.Name, arguments.ArgumentsJson), null, null, null, null, null, null,
                        ArgumentError: mcpError)
                : ParseKnownToolCall(new ToolCall(call.CallId, tool.Name, arguments.ArgumentsJson), providerLabel)
            : null;
        var error = arguments.Error
            ?? (parsed!.ArgumentError is { } parserError
                ? ToolCallNormalizer.ExplainRejection(tool.Name, schema, arguments, parserError)
                : null);
        if (error is not null)
        {
            if (resolution.Match == ToolCallNormalizer.NameMatch.NearMiss)
                error = ToolCallNormalizer.NearMissRejectedError(providerLabel, call.Name, tool.Name, error);
            return new(received, null, null, null, null, null, null, ArgumentError: error);
        }

        var corrections = new List<string>();
        if (resolution.Match == ToolCallNormalizer.NameMatch.NearMiss)
            corrections.Add($"tool name '{tool.Name}' (not '{TextBounds.BoundDiagnostic(call.Name, 100)}')");
        corrections.AddRange(arguments.Corrections);
        if (ToolCallNormalizer.Note(corrections) is not { } note) return parsed!;
        return parsed! with
        {
            Correction = new ToolCallCorrection(
                resolution.Match == ToolCallNormalizer.NameMatch.NearMiss ? call.Name : null,
                arguments.Corrections.Count > 0 ? call.ArgumentsJson : null,
                note)
        };
    }

    // The admission outcome of one provider call, without persistence or
    // execution: the executed name/arguments, the model-facing error, and any
    // correction. Contract tests use it to exercise the real dispatch.
    internal sealed record ToolAdmission(
        string ExecutedName, string ExecutedArgumentsJson, string? Error, ToolCallCorrection? Correction);

    internal static ToolAdmission AdmitToolCall(
        HarnessToolCall call, string providerLabel, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        var parsed = ParseProviderToolCall(call, providerLabel, advertised);
        return new(parsed.Call.Name, parsed.Call.ArgumentsJson, parsed.ArgumentError, parsed.Correction);
    }

    // Node arguments are split off here, and a device tool is parsed where it runs, so every Harness
    // tool's own strict parser sees exactly what it always did (companion specification 17.1).
    private static ParsedToolCall ParseKnownToolCall(
        ToolCall call,
        string providerLabel)
    {
        if (NodeTools.DeviceOnly.Contains(call.Name))
            return new(call, null, null, null, null, null, null, Node: NodeArguments.None);
        if (!NodeTools.NodeCapable.Contains(call.Name)) return ParseHarnessToolCall(call, providerLabel);
        if (!NodeTools.TrySplit(call.ArgumentsJson, call.Name is ExecTool.Name or ExecInteractiveTool.Name,
                out var remaining, out var node, out var nodeError))
            return new(call, null, null, null, null, null, null, ArgumentError: nodeError);
        var parsed = ParseHarnessToolCall(call with { ArgumentsJson = remaining }, providerLabel);
        return parsed with { Call = call, Node = node };
    }

    private static ParsedToolCall ParseHarnessToolCall(
        ToolCall call,
        string providerLabel)
    {
        if (call.Name == ExecTool.Name)
        {
            return ExecTool.TryParseArguments(
                call.ArgumentsJson,
                out var command,
                out var background,
                out var parallel,
                out var steerOnComplete,
                out var timeoutSeconds,
                out var maxOutputBytes,
                out var yields,
                out var error)
                ? new ParsedToolCall(
                    call, command!, null, null, null, null, null,
                    Background: background, Yields: yields, Parallel: parallel,
                    TimeoutSeconds: timeoutSeconds,
                    SteerOnComplete: steerOnComplete,
                    MaxOutputBytes: maxOutputBytes)
                : Malformed(error);
        }
        if (call.Name == ExecInteractiveTool.Name)
        {
            return ExecInteractiveTool.TryParseArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    Interactive: arguments)
                : Malformed(error);
        }
        if (PlaywrightPageTool.IsTool(call.Name))
        {
            return PlaywrightPageTool.TryParseArguments(
                call.Name, call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    Playwright: arguments)
                : Malformed(error);
        }
        if (call.Name == ContextTools.StatusName)
        {
            return ContextTools.TryParseStatusArguments(call.ArgumentsJson, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, ContextStatus: true)
                : Malformed(error);
        }
        if (call.Name == ContextTools.CompactName)
        {
            return ContextTools.TryParseCompactArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, ContextCompact: arguments)
                : Malformed(error);
        }
        if (call.Name == ExecStatusTool.Name)
        {
            return ExecStatusTool.TryParseArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    ExecStatusJobId: arguments!.JobId,
                    ExecStatusWaitSeconds: arguments.WaitSeconds,
                    ExecStatusTailBytes: arguments.TailBytes,
                    ExecStatusWaitForStart: arguments.WaitForStart)
                : Malformed(error);
        }
        if (call.Name == ExecHistoryTool.Name)
        {
            return ExecHistoryTool.TryParseArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    ExecHistory: arguments)
                : Malformed(error);
        }
        if (call.Name == ExecCancelTool.Name)
        {
            return ExecCancelTool.TryParseArguments(
                call.ArgumentsJson, out var jobId, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    ExecCancelJobId: jobId)
                : Malformed(error);
        }
        if (call.Name == FileTools.ListName)
        {
            return FileTools.TryParseListArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    FileList: arguments)
                : Malformed(error);
        }
        if (call.Name == FileTools.SearchName)
        {
            return FileTools.TryParseSearchArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    FileSearch: arguments)
                : Malformed(error);
        }
        if (call.Name == FileTools.ReadName)
        {
            return FileTools.TryParseReadArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, arguments, null, null, null, null)
                : Malformed(error);
        }
        if (call.Name == FileTools.EditName)
        {
            return FileTools.TryParseEditArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, arguments, null, null, null)
                : Malformed(error);
        }
        if (call.Name == FileTools.CreateName)
        {
            return FileTools.TryParseCreateArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    CreateFile: arguments)
                : Malformed(error);
        }
        if (call.Name == LanguageTools.DiagnosticsName)
        {
            return LanguageTools.TryParseDiagnosticsArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Diagnostics: arguments)
                : Malformed(error);
        }
        if (call.Name == LanguageTools.NavigateName)
        {
            return LanguageTools.TryParseNavigateArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Navigate: arguments)
                : Malformed(error);
        }
        if (call.Name == AttachFileTool.Name)
        {
            return AttachFileTool.TryParseArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    Attachment: arguments)
                : Malformed(error);
        }
        if (call.Name == TextToSpeechTool.Name)
        {
            return TextToSpeechTool.TryParseArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    TextToSpeech: arguments)
                : Malformed(error);
        }
        if (call.Name == WebSearchTool.Name)
        {
            return WebSearchTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, WebSearch: arguments)
                : Malformed(error);
        }
        if (call.Name == EbayTool.Name)
        {
            return EbayTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Ebay: arguments)
                : Malformed(error);
        }
        if (call.Name == WebFetchTool.Name)
        {
            return WebFetchTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, WebFetch: arguments)
                : Malformed(error);
        }
        if (call.Name == SshTool.Name)
        {
            return SshTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Ssh: arguments,
                    Background: arguments!.Start.Requested, Yields: arguments.Start.Yields)
                : Malformed(error);
        }
        if (GitTools.IsKnown(call.Name))
        {
            return GitTools.TryParseArguments(call.Name, call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Git: arguments)
                : Malformed(error);
        }
        if (call.Name == SkillLookupTool.Name)
        {
            return SkillLookupTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, SkillLookup: arguments)
                : Malformed(error);
        }
        if (call.Name == SkillSaveTool.Name)
        {
            return SkillSaveTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, SkillSave: arguments)
                : Malformed(error);
        }
        if (CloakTools.IsKnown(call.Name))
        {
            return CloakTools.TryParseArguments(call.Name, call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Cloak: arguments)
                : Malformed(error);
        }
        if (call.Name == MediaViewTool.Name)
        {
            return MediaViewTool.TryParseArguments(call.ArgumentsJson, out var path, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, MediaViewPath: path)
                : Malformed(error);
        }
        if (call.Name == GenerateAudioTool.Name)
        {
            return GenerateAudioTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, AudioGeneration: arguments)
                : Malformed(error);
        }
        if (ImageTools.Names.Contains(call.Name) || call.Name == VideoGenerateTool.Name)
        {
            return ImageTools.TryParse(call.Name, call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Image: arguments,
                    Background: arguments!.Start.Requested, Yields: arguments.Start.Yields)
                : Malformed(error);
        }
        if (call.Name == MemoryTools.SearchName)
        {
            return MemoryTools.TryParseSearchArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, arguments, null, null)
                : Malformed(error);
        }
        if (call.Name == MemoryTools.GetName)
        {
            return MemoryTools.TryParseGetArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, arguments, null)
                : Malformed(error);
        }
        if (call.Name == MemoryTools.EditName)
        {
            return MemoryTools.TryParseEditArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, arguments)
                : Malformed(error);
        }
        if (call.Name == MemoryTools.ListName)
        {
            return MemoryTools.TryParseListArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, MemoryList: arguments)
                : Malformed(error);
        }
        if (call.Name == CronTools.ListName)
        {
            return CronTools.TryParseListArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    CronList: arguments)
                : Malformed(error);
        }
        if (call.Name == CronTools.EditName)
        {
            return CronTools.TryParseEditArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    CronEdit: arguments)
                : Malformed(error);
        }
        if (SubagentTools.IsKnown(call.Name))
        {
            return SubagentTools.TryParseArguments(call.Name, call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Subagent: arguments)
                : Malformed(error);
        }
        if (call.Name == TaskLedgerTool.Name)
        {
            return TaskLedgerTool.TryParseArguments(call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, null, Ledger: arguments)
                : Malformed(error);
        }
        if (call.Name == AskUserTool.Name)
        {
            return AskUserTool.TryParseArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    AskUser: arguments)
                : Malformed(error);
        }
        if (call.Name == YieldUntilTool.Name)
        {
            return YieldUntilTool.TryParseArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    YieldUntil: arguments)
                : Malformed(error);
        }
        return Malformed(
            $"{providerLabel} requested unknown tool '{Bound(call.Name, 100)}'. Choose a tool advertised in this request; do not infer names from retrieved text or a different environment.");

        ParsedToolCall Malformed(string? error) =>
            new(call, null, null, null, null, null, null,
                ArgumentError: error ?? "Tool arguments were invalid.");
    }

    // The provider's call as received, for replay and provider translation. A
    // corrected call keeps its original name/arguments; ExecutedName lets
    // transcript consumers recognize the tool that actually ran.
    private static HarnessToolCall ProviderCall(ParsedToolCall call) => call.Correction is { } correction
        ? new HarnessToolCall(call.Call.ProviderCallId, correction.ReceivedName ?? call.Call.Name,
            correction.ReceivedArgumentsJson ?? call.Call.ArgumentsJson)
        { ExecutedName = correction.ReceivedName is null ? null : call.Call.Name }
        : new HarnessToolCall(call.Call.ProviderCallId, call.Call.Name, call.Call.ArgumentsJson);

    // Durable audit lives in tool_executions (received name/arguments and note);
    // this operational signal names only the tools and correction count, never values.
    private static void LogCorrection(ILogger<RunWorker>? logger, RunClaim claim, ParsedToolCall call)
    {
        if (call.Correction is not { } correction || logger is null || !logger.IsEnabled(LogLevel.Information)) return;
        logger.LogInformation(
            "Run {RunId} tool call {ProviderCallId} ran as {ToolName} after normalization (received name {ReceivedName}, arguments normalized {ArgumentsNormalized})",
            claim.Id, call.Call.ProviderCallId, call.Call.Name, correction.ReceivedName ?? call.Call.Name,
            correction.ReceivedArgumentsJson is not null);
    }

    // Callback failures of an inline provider turn that already failed: each one
    // that is neither the provider failure itself (nor one it carries as a cause)
    // nor a cancellation, which the failed turn's own teardown explains.
    internal static IReadOnlyList<Exception> SecondaryCallbackFailures(
        Exception providerFailure, Exception? recordedCallbackFailure, AggregateException? joinedCallbackFailures)
    {
        var explained = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var causes = new Stack<Exception>();
        causes.Push(providerFailure);
        while (causes.Count > 0)
        {
            var cause = causes.Pop();
            if (!explained.Add(cause)) continue;
            if (cause is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions) causes.Push(inner);
            else if (cause.InnerException is { } inner) causes.Push(inner);
        }
        var secondary = new List<Exception>();
        IEnumerable<Exception> candidates = joinedCallbackFailures?.InnerExceptions ?? [];
        if (recordedCallbackFailure is not null) candidates = candidates.Prepend(recordedCallbackFailure);
        foreach (var candidate in candidates)
        {
            if (candidate is OperationCanceledException || explained.Contains(candidate)
                || explained.Contains(candidate.GetBaseException())) continue;
            explained.Add(candidate);
            secondary.Add(candidate);
        }
        return secondary;
    }

    // Exception types and the run only; the provider failure itself is reported by the run's owner.
    private static void LogSecondaryCallbackFailure(ILogger<RunWorker>? logger, RunClaim claim,
        Exception providerFailure, Exception callbackFailure)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Warning)) return;
        logger.LogWarning(callbackFailure,
            "Run {RunId} provider turn failed ({ProviderFailureType}); an admitted tool callback also failed ({CallbackFailureType})",
            claim.Id, providerFailure.GetType().Name, callbackFailure.GetType().Name);
    }

    // Sizes and tool names only: the cut text and arguments stay out of logs.
    private static void LogOutputLimitRecovery(ILogger<RunWorker>? logger, RunClaim claim, int runSequence,
        IHarnessCompletionLimitFailure cut, int recovery)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Warning)) return;
        logger.LogWarning(
            "Run {RunId} provider reply at run sequence {RunSequence} stopped at its output limit after {ContentBytes} content bytes{CutCalls}; continued replies so far: {Recovery} of at most {RecoveryLimit}",
            claim.Id, runSequence, Encoding.UTF8.GetByteCount(cut.PartialTurn.Content ?? ""),
            cut.CutToolCalls.Count == 0 ? "" : $" while writing {string.Join(",", cut.CutToolCalls.Select(call => call.Name))} (not run)",
            recovery, OutputLimitContinuation.MaxRecoveriesPerRun);
    }

    private static bool IsEmptyPartial(HarnessPartialTurn partial) =>
        string.IsNullOrEmpty(partial.Content) && string.IsNullOrEmpty(partial.ReasoningContent);

    // A pre-turn provider call (model metadata, thinking discovery, exact counting, context measurement) found the run's
    // provider down. Only the run's own shared HTTP provider pauses a run, and only when the hosted worker supplied the
    // pause coordinator; direct callers keep failing as before.
    private static ProviderTransientRetry.Failure? PreTurnOutage(RunProviderPauses? pauses, ProviderConfig provider,
        Exception exception, CancellationToken cancellationToken) =>
        pauses is not null && ProviderOutageSchedule.Participates(provider.Type) && !cancellationToken.IsCancellationRequested
            ? ProviderTransientRetry.Classify(exception, providerDeadlineExpired: false)
            : null;

    // Records the pause (the run releases its worker) and returns what the caller throws. A run that lost its execution
    // authority meanwhile (cancelled, stopped) cannot pause: that surfaces as the ordinary cancellation.
    private static async Task<RunPausedException> PauseRunAsync(RunProviderPauses pauses, string connectionString,
        RunClaim claim, ProviderConfig provider, ProviderTransientRetry.Failure failure, RunResumeState state,
        ILogger<RunWorker>? logger, CancellationToken cancellationToken) =>
        Paused(await pauses.PauseAsync(connectionString, claim, provider, failure, state, cancellationToken),
            ProviderTransientRetry.Describe(failure), claim, state, logger);

    // The same for a run whose request was held back: it joins the outage there is, or opens one for the wait it was asked for.
    private static async Task<RunPausedException> PauseHeldRunAsync(RunProviderPauses pauses, string connectionString,
        RunClaim claim, ProviderConfig provider, ProviderHeldException held, RunResumeState state,
        ILogger<RunWorker>? logger, CancellationToken cancellationToken) => held.Outage is { } outage
        ? Paused(await pauses.JoinAsync(connectionString, claim, outage, state, cancellationToken), "no request sent", claim, state, logger)
        : await PauseRunAsync(pauses, connectionString, claim, provider, held.Failure!, state, logger, cancellationToken);

    private static RunPausedException Paused(ProviderOutageSnapshot outage, string failure, RunClaim claim, RunResumeState state,
        ILogger<RunWorker>? logger)
    {
        if (logger?.IsEnabled(LogLevel.Information) == true)
            logger.LogInformation("Run {RunId} paused at output position {RunSequence} while provider {ProviderId} is down ({Failure}); partial output kept: {PartialBytes} bytes",
                claim.Id, state.RunSequence, outage.ProviderId, failure,
                Encoding.UTF8.GetByteCount(state.Partial?.Content ?? "") + Encoding.UTF8.GetByteCount(state.Partial?.Reasoning ?? ""));
        return new RunPausedException(outage);
    }

    private static RunResumePartial? RunResumePartialFrom(HarnessPartialTurn partial, bool toolCallStarted) =>
        string.IsNullOrEmpty(partial.Content) && string.IsNullOrEmpty(partial.ReasoningContent) ? null
            : new() { Content = NullIfEmpty(partial.Content), Reasoning = NullIfEmpty(partial.ReasoningContent), ToolCallStarted = toolCallStarted };

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static void LogContinuationRefused(ILogger<RunWorker>? logger, RunClaim claim, int? status)
    {
        if (logger?.IsEnabled(LogLevel.Warning) == true)
            logger.LogWarning("Run {RunId}: the provider did not continue the reply a provider outage interrupted ({Reason}); regenerating that turn",
                claim.Id, status is { } code ? $"HTTP {code}" : "it returned reasoning");
    }

    // The provider call IDs a resumed run's earlier execution accepted, so a reused ID is still refused.
    private static async Task<HashSet<string>> ReadRunProviderCallIdsAsync(string connectionString, RunClaim claim,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT provider_call_id FROM tool_executions WHERE run_id=@run AND owner_user_id=@owner AND provider_call_id IS NOT NULL",
            ownerDb.Connection);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetString(0));
        return ids;
    }

    // Provider failure type and status only; the request and any body stay out of logs.
    private static void LogTransientProviderRetry(ILogger<RunWorker>? logger, RunClaim claim, int runSequence,
        ProviderTransientRetry.Decision decision, Exception exception)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Warning)) return;
        logger.LogWarning(
            "Run {RunId} provider call at run sequence {RunSequence} failed before any output ({Failure}, {ExceptionType}); retry {Attempt} of at most {RetryLimit} after {DelayMilliseconds} ms{RetryAfter}",
            claim.Id, runSequence, ProviderTransientRetry.Describe(decision.Failure), exception.GetType().Name,
            decision.Attempt, ProviderTransientRetry.MaxRetries, (long)decision.Delay.TotalMilliseconds,
            decision.Failure.RetryAfter is { } retryAfter ? $" (provider Retry-After {(long)retryAfter.TotalSeconds} s)" : "");
    }

    // Sizes and identifiers only: the reasoning text stays out of logs.
    private static void LogEmptyTerminalRetry(ILogger<RunWorker>? logger, RunClaim claim, int runSequence,
        string reasoning, int seed)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Warning)) return;
        logger.LogWarning(
            "Run {RunId} provider turn at run sequence {RunSequence} stopped after {ReasoningBytes} reasoning bytes without an answer or tool call; retrying once with sampling seed {Seed}",
            claim.Id, runSequence, Encoding.UTF8.GetByteCount(reasoning), seed);
    }

    // A pure function of the run ID and the turn's run-output position, not a hidden RNG:
    // a retry's seed is reproducible from the run record, and retries at different
    // positions draw independent seeds. The key bytes are platform-independent (GUID's
    // fixed byte layout; the span always fits it) and the result is non-negative, as
    // ProviderTurnRequestContract requires.
    internal static int EmptyTerminalRetrySeed(Guid runId, int runSequence)
    {
        Span<byte> key = stackalloc byte[20];
        runId.TryWriteBytes(key);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(key[16..], runSequence);
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
            System.Security.Cryptography.SHA256.HashData(key)) & int.MaxValue;
    }

    // Names and fixed defect labels only: the textual arguments stay out of logs.
    private static void LogTextualToolCall(ILogger<RunWorker>? logger, RunClaim claim,
        TextualToolCall.Detection detection, int occurrence, bool exhausted)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Warning)) return;
        logger.LogWarning(
            "Run {RunId} provider returned tool-call markup for {ToolNames} as plain text ({Defects}); reply {Occurrence} in a row without a valid call (limit {Limit}), nothing executed{Outcome}",
            claim.Id, string.Join(",", detection.UnknownTool is null ? detection.ToolNames : [.. detection.ToolNames, "an unknown tool"]),
            detection.Defects.Count == 0 ? "no structural defect recognized" : string.Join("; ", detection.Defects),
            occurrence, BadToolCalls.Limit,
            exhausted ? "; failing the run" : "; returning a correction");
    }

    // A call refused after admission did not run, so it is recorded exactly as received.
    private static ParsedToolCall RejectAfterParsing(ParsedToolCall call, string error)
    {
        var received = ProviderCall(call);
        return call with
        {
            Call = new ToolCall(received.CallId, received.Name, received.ArgumentsJson),
            Correction = null,
            ArgumentError = error
        };
    }

    // D1.7 potentially mutating calls; read-only groups skip git entirely, and so does work on a device, which has no part of
    // the worktree. A node_copy may put a file there.
    private static bool MayChangeFiles(ParsedToolCall call) => call.ArgumentError is null
        && (call.EditFile is not null || call.CreateFile is not null || call.Command is not null && !call.Background
            || call.Interactive is not null || call.Git is { Mutating: true } || call.Call.Name == NodeTools.CopyName)
        && (call.Node?.Node is not { } node || string.Equals(node, NodeTarget.HarnessName, StringComparison.OrdinalIgnoreCase));

    private static string ModelFacingResult(ParsedToolCall call, string content) =>
        call.Correction is { } correction ? ToolCallNormalizer.WithNote(content, correction.Note) : content;

    private static void RejectNonTerminalCalls(ParsedToolCall[] calls)
    {
        // The turn ends after this step, so nothing is left that a checkpoint could serve.
        if (calls is [.. var before, { ContextCompact: not null }] && before.Any(call => call is { ArgumentError: null, Yields: true }))
            calls[^1] = RejectAfterParsing(calls[^1],
                $"{ContextTools.CompactName} was not run: another call of this step ends your turn ('yield').");
        for (var index = 0; index < calls.Length - 1; index++)
        {
            if (calls[index].AskUser is null && calls[index].YieldUntil is null
                && calls[index].ContextCompact is null && calls[index].Subagent?.Action != SubagentTools.Wait) continue;
            calls[index] = RejectAfterParsing(calls[index],
                $"{calls[index].Call.Name} ends the provider segment, so it must be the final tool call in a turn; " +
                "it was not run. Call it again as the last (or only) tool call after the other results arrive.");
        }
    }

    private static bool ExpectedMediaAdmissionFailure(Exception exception) => exception is
        ProviderContextUnavailableException or ProviderUnavailableException or ProviderProtocolException
        or UnsupportedProviderCapabilityException or IOException or TimeoutException;

    private static async Task CountActualMediaAsync(ToolExecutionContext context, ParsedToolCall call,
        HarnessToolResult result, CancellationToken cancellationToken)
    {
        if (result.Audio is not null && !context.SupportsAudioToolResults)
            throw new UnsupportedProviderCapabilityException(context.Provider.Type, "Raw audio input");
        var metrics = context.PromptMetrics ?? throw new UnsupportedProviderCapabilityException(
            context.Provider.Type, "Exact multimodal audio admission");
        // Validate actual bytes through selected-model multimodal preprocessing,
        // not tokenizer placeholders or model names. No generation or durable
        // synthetic turn is created; whole-context admission follows separately.
        HarnessMessage[] input =
        [
            HarnessMessage.Instruction("Harness actual-media admission check."),
            HarnessMessage.User("Inspect the supplied media."),
            HarnessMessage.Assistant(null, [new(call.Call.ProviderCallId, call.Call.Name, call.Call.ArgumentsJson)]),
            HarnessMessage.ToolResult(call.Call.ProviderCallId, result.Content, result.Image, result.Video, result.Audio)
        ];
        ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPromptTokensAsync(context.Provider,
            input, HarnessToolChoice.Auto, context.AdvertisedTools ?? HarnessToolCatalog.All,
            new(context.Claim.ProviderReasoningEffort), cancellationToken));
    }

    // Whether the model takes no sound at all, rather than not this file: a second of silence is within any limit.
    private static async Task<bool> RefusesSoundAsync(ToolExecutionContext context, ParsedToolCall call, CancellationToken cancellationToken)
    {
        var silence = EsphomeVoiceTurns.ToWave(new byte[2 * EsphomeVoiceTurns.SampleRate]);
        try
        {
            await CountActualMediaAsync(context, call, new("{}", true, Audio: new(Convert.ToBase64String(silence))), cancellationToken);
            return false;
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested && ExpectedMediaAdmissionFailure(failure))
        {
            return failure is ProviderContextDiagnosticException
            { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity };
        }
    }

    private static async Task<HarnessToolResult> AdmitMediaResultAsync(ToolExecutionContext context,
        ParsedToolCall call, HarnessToolResult result, bool retainCapture, CancellationToken cancellationToken)
    {
        var budget = context.MediaBudget ?? new MediaViewBudget(context.MediaLimits.EncodedBudget);
        var reserved = 0;
        try
        {
            reserved = budget.Reserve(result);
            if (result.Audio is not null && !context.NativeContinuation)
                await CountActualMediaAsync(context, call, result, cancellationToken);
            if (result.Audio is not null)
            {
                var accepted = System.Text.Json.Nodes.JsonNode.Parse(result.Content)?.AsObject()
                    ?? throw new ProviderProtocolException("Media viewing returned an invalid structured receipt.");
                accepted["media_input_admission"] = JsonSerializer.SerializeToNode(new
                {
                    status = "accepted",
                    scope = context.NativeContinuation ? "native provider input/accounting contract" : "selected model actual multimodal preprocessing and token accounting",
                    analysis_quality_proven = false
                });
                result = result with { Content = accepted.ToJsonString() };
            }
            return result;
        }
        catch (Exception original) when (!cancellationToken.IsCancellationRequested && ExpectedMediaAdmissionFailure(original))
        {
            // No request consumes a failed reservation. Callbacks are serialized;
            // release this reservation once without affecting admitted siblings.
            budget.Release(reserved);
            Exception? visualFailure = null;
            HarnessToolResult? subset = null;
            Exception? audioFailure = null;
            var statusCode = (original as ProviderContextDiagnosticException)?.StatusCode;
            // Video with its audio track can exceed the media budget although the video
            // alone fits: supply the video and say explicitly that the audio was omitted.
            var audioOverBudget = reserved == 0 && original is MediaViewBudgetExceededException
                && result.Audio is not null && (result.Image is not null || result.Video is not null);
            if (audioOverBudget)
            {
                var candidate = result with { Audio = null };
                try
                {
                    budget.Reserve(candidate);
                    subset = candidate;
                }
                catch (MediaViewBudgetExceededException subsetFailure) { visualFailure = subsetFailure; }
            }
            else if (result.Audio is not null && (result.Image is not null || result.Video is not null)
                && statusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
            {
                // A rejected combination is not proof that every modality is
                // unsupported. Qualify the visual subset on the SAME model and
                // retain the original raw sound and its exact rejection outcome.
                var candidate = result with { Audio = null };
                var visualReservation = 0;
                try
                {
                    visualReservation = budget.Reserve(candidate);
                    await CountActualMediaAsync(context, call, candidate, cancellationToken);
                    subset = candidate;
                }
                catch (Exception subsetFailure) when (!cancellationToken.IsCancellationRequested && ExpectedMediaAdmissionFailure(subsetFailure))
                {
                    budget.Release(visualReservation);
                    visualFailure = subsetFailure;
                }
            }
            if (subset is null && visualFailure is ProviderContextDiagnosticException
                { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity })
            {
                // An audio-only model can reject the video subset as well.
                // Qualify actual raw sound separately; never infer its support
                // from model names or treat a transient subset failure as a limit.
                var candidate = result with { Image = null, Video = null };
                var audioReservation = 0;
                try
                {
                    audioReservation = budget.Reserve(candidate);
                    await CountActualMediaAsync(context, call, candidate, cancellationToken);
                    subset = candidate;
                }
                catch (Exception subsetFailure) when (!cancellationToken.IsCancellationRequested && ExpectedMediaAdmissionFailure(subsetFailure))
                {
                    budget.Release(audioReservation);
                    audioFailure = subsetFailure;
                }
            }
            if (subset is null && !retainCapture)
            {
                if (statusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity
                    && result is { Audio: not null, Image: null, Video: null } && await RefusesSoundAsync(context, call, cancellationToken))
                {
                    context.Media?.RememberRefusesSound(context.Provider);
                    throw new MediaRefusalException(NodeErrors.ModelLacksModality,
                        $"The current model accepts no sound input: its server refused this file and also one second of silence (HTTP {(int)statusCode}). Do not claim to have heard it.",
                        call.MediaViewPath);
                }
                if (visualFailure is null) throw;
                throw new ProviderContextDiagnosticException(
                    TextBounds.BoundDiagnostic(original.Message, 500) + " Visual-only admission also failed: "
                    + TextBounds.BoundDiagnostic(visualFailure.Message, 500)
                    + (audioFailure is null ? "" : " Audio-only admission also failed: " + TextBounds.BoundDiagnostic(audioFailure.Message, 500)),
                    audioFailure is null ? new AggregateException(original, visualFailure) : new AggregateException(original, visualFailure, audioFailure))
                { StatusCode = statusCode };
            }
            var status = subset?.Audio is not null ? "audio_only_accepted"
                : subset is not null ? audioOverBudget ? "audio_omitted_over_budget" : "visual_only_accepted"
                : original is ProviderProtocolException ? "invalid_response"
                : statusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity
                ? "rejected" : statusCode == System.Net.HttpStatusCode.RequestEntityTooLarge
                ? "provider_budget_rejected" : reserved == 0 && original is IOException ? "transport_budget_exceeded" : "unavailable";
            var payload = System.Text.Json.Nodes.JsonNode.Parse(result.Content)?.AsObject()
                ?? throw new ProviderProtocolException("Media inspection returned an invalid structured receipt.");
            payload["model_image_input"] = subset?.Image is not null;
            payload["model_video_input"] = subset?.Video is not null;
            payload["model_audio_input"] = subset?.Audio is not null;
            if (subset?.Audio is null) payload["audio_input"] = null;
            const string AudioOmittedForBudget = "Audio was omitted: the video and its audio track together exceed the 28 MiB media budget, so only the video was supplied. The model did not hear this audio; inspect it separately, e.g. as a shorter WAV.";
            payload["audio_status"] = audioOverBudget && subset is not null ? AudioOmittedForBudget
                : subset?.Audio is not null
                ? "The current model admitted raw sound alone; the requested visual combination was rejected."
                : "Raw sound was retained, but the requested audio-containing input was not admitted. This does not prove that audio alone is unsupported.";
            if (subset?.Image is null && subset?.Video is null) payload["visual_input"] = null;
            payload["media_input_admission"] = JsonSerializer.SerializeToNode(new
            {
                status,
                http_status = statusCode is null ? (int?)null : (int)statusCode.Value,
                error_type = original.GetType().Name,
                error = TextBounds.BoundDiagnostic(original.Message, 500),
                captured_files_retained = retainCapture,
                source_files_retained = true,
                generation_sent = false,
                visual_only_error = visualFailure is null ? null : TextBounds.BoundDiagnostic(visualFailure.Message, 500),
                audio_only_error = audioFailure is null ? null : TextBounds.BoundDiagnostic(audioFailure.Message, 500),
                note = audioOverBudget && subset is not null ? AudioOmittedForBudget
                    : subset?.Audio is not null
                    ? "The same model admitted raw sound alone. Video remains available with its rejection diagnostics; no transcript or other model replaced sound."
                    : subset is not null ? "The same model admitted the visual subset; raw audio remains available for a separate inspection. No transcript or other model replaced sound."
                    : "The requested media inputs were not admitted to the current model. Files remain available; no transcript substitutes for audio."
            });
            if (context.Logger?.IsEnabled(LogLevel.Warning) == true)
                context.Logger.LogWarning("Media input admission {Status} for run {RunId}; source files were retained", status, context.Claim.Id);
            return result with { Content = payload.ToJsonString(), Image = subset?.Image, Video = subset?.Video, Audio = subset?.Audio };
        }
    }

    private static async Task<ExecutedToolResult> ExecuteAcceptedToolAsync(
        ToolExecutionContext context,
        ParsedToolCall call,
        CancellationToken cancellationToken)
    {
        await PersistToolStartedAsync(
            context.ConnectionString, context.Claim, call.ExecutionId, cancellationToken);
        context.DeltaBroadcaster?.NotifyDurableStateChanged(
            context.Claim.OwnerUserId, context.Claim.ConversationId, toolExecutionId: call.ExecutionId);

        try
        {
            // A turn resumed after a restart must not act on the owner's workspace or Pod (Harness-side file and coding tools need
            // no Pod) beside a command of the run it continues, which only the owner's startup recovery joins. Free once settled; a
            // recovery that does not complete in time is an ordinary admission failure below (execution_quarantined).
            if (context.OwnerRuntimes is { } owners)
                await owners.WaitStartupRecoveredAsync(context.Claim.OwnerUserId, cancellationToken);
            string content;
            string status;
            string? error;
            Guid? observedExecJobId = null;
            (string Path, bool Directory)? instructionTarget = null;

            // It was asked for together with a command that has not ended yet, and may count on its result.
            if (context.AfterMovedCommand)
            {
                const string NotStarted = "Not started: an earlier command of this step was moved to the background and is still running.";
                content = ModelInputJson.Serialize(new
                {
                    status = "not_started",
                    error = NotStarted,
                    next = "Call it again now if it does not depend on that command. If it does, wait for the command's result."
                });
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, content, "execution_failed", NotStarted, cancellationToken);
                NotifyChanged();
                return new(content, Success: false);
            }

            // An MCP call's live target supplies the read-only flag Plan mode checks.
            McpStore.CallTarget? mcpTarget = null;
            if (call.Mcp is { } mcpBinding)
                mcpTarget = await (context.Mcp ?? throw new InvalidOperationException(
                    "MCP tools are unavailable for this run; nothing was sent.")).TargetAsync(context.Claim.OwnerUserId, context.Claim.ConversationId, mcpBinding, cancellationToken);

            // Where a node-capable call runs, resolved once before policies, which depend on it. A node
            // failure is a normal failed result the model can act on, and the run continues (17.4).
            NodeRoute? nodeRoute = null;
            if (call.Node is { } nodeArguments)
            {
                nodeRoute = await NodeRunSession.Route(context.Nodes, context.Claim, call.Call.Name, call.Call.ArgumentsJson, nodeArguments,
                    call.Interactive?.SessionId, cancellationToken);
                if (nodeRoute.Failure is { } nodeFailure)
                {
                    var receipt = nodeFailure.Content();
                    await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                        call.ExecutionId, receipt, "execution_failed", nodeFailure.Error, cancellationToken);
                    NotifyChanged();
                    return new(receipt, Success: false);
                }
            }

            // Dispatch policies (deny rules) decide before anything executes.
            Func<string, bool>? hiddenPath = null;
            if (context.ToolPolicy is { } policy)
            {
                var decision = await policy.EvaluateAsync(new(context.Claim.OwnerUserId, context.AgentId,
                    context.Claim.ConversationId, context.Workspace, context.Root.ProjectId, context.Root.Mode, context.Claim.DisabledTools,
                    context.Claim.IsSubagent),
                    PolicyOperation(call, mcpTarget, nodeRoute), cancellationToken);
                if (decision.Refusal is { } refusal)
                {
                    var refused = nodeRoute?.DeviceLabel is { } refusedNode ? NodeReceipts.WithNode(refusal.Content, refusedNode) : refusal.Content;
                    await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                        call.ExecutionId, refused, "execution_failed", refusal.Error, cancellationToken);
                    NotifyChanged();
                    return new(refused, Success: false);
                }
                hiddenPath = decision.HiddenPath;
            }

            if (nodeRoute?.RunsOnDevice == true)
            {
                var settings = context.RuntimeSettingsAccessor is null ? null : await context.RuntimeSettingsAccessor.GetAsync(cancellationToken);
                NodeToolRequest nodeRequest = new(call.Call.Name, call.Call.ArgumentsJson, call.ExecutionId,
                    call.Command, call.Background, call.TimeoutSeconds, call.SteerOnComplete, call.Interactive,
                    call.ReadFile, call.EditFile, call.CreateFile, call.FileList, call.FileSearch,
                    context.AgentId, context.Workspace, context.Root.ProjectId is null ? null : context.Root.Descriptor,
                    context.SupportsImageToolResults, context.SupportsVideoToolResults, context.SupportsAudioToolResults,
                    context.MediaLimits, hiddenPath,
                    settings?.ForegroundExecTimeoutSeconds ?? RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds,
                    settings?.BackgroundExecTimeoutSeconds ?? RuntimeSettingsDefaults.DefaultBackgroundExecTimeoutSeconds,
                    context.MediaLeases, call.MaxOutputBytes ?? ExecTool.MaxOutputBytes, Yields: call.Yields);
                NodeToolOutcome noded;
                if (call is { Command: not null, Background: false })
                {
                    (noded, var movedReceipt) = await HoldAsync(context, call, call.Command, NodeRunSession.ForegroundLimit(nodeRequest), null,
                        nodeRoute.Target!.DeviceId, streams: true, (held, token) => context.Nodes!.ExecuteAsync(nodeRoute, nodeRequest with { Held = held }, token),
                        NodeRunSession.JobResult, cancellationToken);
                    if (movedReceipt is not null) return new(movedReceipt, Success: true, Moved: true);
                }
                else noded = await context.Nodes!.ExecuteAsync(nodeRoute, nodeRequest, cancellationToken);
                if (noded.Result.Image is not null || noded.Result.Video is not null || noded.Result.Audio is not null)
                    noded = noded with { Result = await AdmitMediaResultAsync(context, call, noded.Result, retainCapture: true, cancellationToken) };
                EnsureProviderToolResultBound(noded.Result.Content);
                if (noded.Exec is { } execResult)
                    await PersistToolCompletedAsync(context.ConnectionString, context.Claim, call.ExecutionId, execResult, noded.Result.Content, cancellationToken);
                else await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim, call.ExecutionId, noded.Result.Content,
                    noded.Result.Success ? "succeeded" : "execution_failed",
                    noded.Result.Success ? null : noded.Error, cancellationToken, mediaPreview: noded.Result.MediaPreview);
                NotifyChanged();
                return new(noded.Result.Content, noded.Result.Success, Image: noded.Result.Image, Video: noded.Result.Video, Audio: noded.Result.Audio,
                    Yields: call.Yields && noded.Result.Success);
            }

            if (context.Claim.IsSubagent && !context.Claim.MemberDelegates && call.Call.Name == SubagentTools.SubagentName)
                throw new InvalidOperationException("This subagent is at the nesting limit and cannot create or manage subagents; ask your parent with team send.");
            if (context.Claim.IsSubagent && call.AskUser is not null)
                throw new InvalidOperationException("A subagent has no user access: ask your parent with team send (to: parent), then team wait.");
            if (context.Claim.IsSubagent && call.YieldUntil is not null)
                throw new InvalidOperationException("A subagent cannot schedule its own continuation. Finish the assigned work or return a final summary explaining what is blocked.");
            if (call.Mcp is { } binding)
            {
                var broadcaster = context.DeltaBroadcaster;
                var (called, movedReceipt) = await HoldAsync(context, call, $"MCP call {binding.ServerName}/{binding.ToolName}",
                    TimeSpan.FromSeconds(McpConnectionManager.MaxCallTimeoutSeconds), null, null, streams: false, (held, token) =>
                    context.Mcp!.ExecuteAsync(new(context.Claim.OwnerUserId, context.Claim.ConversationId,
                    context.Claim.Id, call.ExecutionId, context.Workspace, binding, call.Call.ArgumentsJson,
                    context.SupportsImageToolResults, context.SupportsAudioToolResults,
                    broadcaster is null ? null : progress => broadcaster.PublishToolProgress(context.Claim.OwnerUserId,
                        context.Claim.ConversationId, context.Claim.Id, call.ExecutionId, progress),
                    context.MediaLimits, context.Media, held),
                    mcpTarget, token),
                    result => JobResult(result.Content, result.Success, "The MCP call failed or its outcome is uncertain; see its result."), cancellationToken);
                if (movedReceipt is not null) return new(movedReceipt, Success: true, Moved: true);
                if (called.Image is not null || called.Audio is not null)
                    called = await AdmitMediaResultAsync(context, call, called, retainCapture: true, cancellationToken);
                EnsureProviderToolResultBound(called.Content);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, called.Content, called.Success ? "succeeded" : "execution_failed",
                    called.Success ? null : $"MCP tool {binding.ServerName}/{TextBounds.BoundDiagnostic(binding.ToolName, 100)} failed or has an uncertain outcome; see the tool receipt.",
                    cancellationToken, mediaPreview: called.Success ? called.MediaPreview : null);
                NotifyChanged();
                return new(called.Content, called.Success, Image: called.Image, Audio: called.Audio);
            }
            if (call.Cloak is not null)
            {
                var service = context.CloakTools ?? throw new InvalidOperationException("Cloak tools are unavailable for this conversation.");
                var captured = await service.ExecuteAsync(context.Claim, context.AgentId, call.ExecutionId,
                    context.Workspace, call.Call.Name, call.Cloak, context.SupportsImageToolResults,
                    context.SupportsVideoToolResults, context.SupportsAudioToolResults, cancellationToken);
                captured = await AdmitMediaResultAsync(context, call, captured, retainCapture: true, cancellationToken);
                EnsureProviderToolResultBound(captured.Content);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, captured.Content, captured.Success ? "succeeded" : "execution_failed",
                    captured.Success ? null : "Cloak capture/discovery failed; see the tool receipt.", cancellationToken,
                    mediaPreview: captured.MediaPreview);
                NotifyChanged();
                return new(captured.Content, captured.Success, Image: captured.Image, Video: captured.Video, Audio: captured.Audio);
            }
            if (call.Git is not null)
            {
                var coding = context.Coding ?? throw new InvalidOperationException(
                    $"{call.Call.Name} is available only in coding conversations; nothing was run.");
                var (gitContent, gitSucceeded) = await coding.ExecuteToolAsync(call.Git, call.ExecutionId, cancellationToken);
                EnsureProviderToolResultBound(gitContent);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim, call.ExecutionId, gitContent,
                    gitSucceeded ? "succeeded" : "execution_failed",
                    gitSucceeded ? null : $"{call.Call.Name} {call.Git.Action} failed; see the tool receipt.", cancellationToken);
                NotifyChanged();
                return new(gitContent, gitSucceeded);
            }
            if (call.WebSearch is not null)
            {
                var search = context.WebSearch ?? throw new WebSearchException("not_configured",
                    "Web Search is unavailable for this run. Configure it in Settings → Web Search.");
                content = await search.ExecuteAsync(context.Claim.OwnerUserId, call.WebSearch, cancellationToken);
                EnsureProviderToolResultBound(content);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, content, "succeeded", null, cancellationToken);
                NotifyChanged();
                return new(content, Success: true);
            }
            if (call.Ebay is { } ebayArguments)
            {
                var service = context.Ebay ?? throw new EbayException("not_configured", "ebay_search is unavailable for this run. An Administrator can configure it in Settings → eBay.");
                content = await service.ExecuteAsync(ebayArguments, cancellationToken);
                EnsureProviderToolResultBound(content);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, content, "succeeded", null, cancellationToken);
                NotifyChanged();
                return new(content, Success: true);
            }
            if (call.Ssh is { } sshArguments)
            {
                var service = context.Ssh ?? throw new InvalidOperationException("SSH hosts are unavailable for this run; nothing was run.");
                var hosts = await service.Store.ListHostsAsync(context.Claim.OwnerUserId, cancellationToken);
                var ((sshContent, sshSucceeded), movedReceipt) = sshArguments.Action == SshTool.ListAction
                    ? ((SshTool.List(hosts, sshArguments.Match), true), null)
                    : await HoldAsync(context, call, SshTool.JobCommand(sshArguments), SshTool.Limit(sshArguments, hosts),
                        SshTool.Connects(sshArguments, hosts) ? RequireRuntime(context) : null, null, streams: false, (held, token) =>
                            SshTool.RunAsync(service, held?.Environment ?? RequireRuntime(context), context.Claim.OwnerUserId, hosts, sshArguments, token),
                        result => JobResult(result.Content, result.Success, "A target was refused or a host did not complete; see the result."), cancellationToken);
                if (movedReceipt is not null) return InBackground(call, movedReceipt);
                EnsureProviderToolResultBound(sshContent);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim, call.ExecutionId, sshContent,
                    sshSucceeded ? "succeeded" : "execution_failed",
                    sshSucceeded ? null : "ssh: a target was refused or a host did not complete; see the tool receipt.", cancellationToken);
                NotifyChanged();
                return new(sshContent, sshSucceeded);
            }
            if (call.WebFetch is not null)
            {
                var fetch = context.WebFetch ?? throw new WebFetchException("unavailable",
                    "web_fetch is unavailable for this run. No request was sent.");
                content = await fetch.ExecuteAsync(context.Claim.OwnerUserId, call.WebFetch, cancellationToken);
                EnsureProviderToolResultBound(content);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, content, "succeeded", null, cancellationToken);
                NotifyChanged();
                return new(content, Success: true);
            }
            if (call.Ledger is { } ledger)
            {
                var store = context.Subagents ?? throw new InvalidOperationException("The task ledger is unavailable for this run.");
                content = await store.LedgerAsync(context.Claim, call.ExecutionId, ledger, cancellationToken);
                NotifyChanged();
                return new(content, true);
            }
            if (call.Subagent is { } team)
            {
                var store = context.Subagents ?? throw new InvalidOperationException("Subagents are unavailable for this run.");
                if (team.Action == SubagentTools.Wait)
                {
                    content = await store.WaitAsync(context.Claim, call.ExecutionId, team, cancellationToken);
                    NotifyChanged();
                    return new(content, true, TerminalContent: "Waiting for the team.");
                }
                // An isolated member forks from a snapshot of this conversation's worktree (git, before the store's transaction).
                var isolated = team.Action == SubagentTools.Create && team.Isolation == SubagentWorktrees.Worktree;
                if (isolated) await store.CheckRoomAsync(context.Claim, cancellationToken);
                var fork = isolated
                    ? await (context.Coding ?? throw new InvalidOperationException(
                        "isolation worktree is available only in coding conversations; omit it. Nothing was created."))
                        .ForkForSubagentAsync(call.ExecutionId, cancellationToken)
                    : null;
                content = team.Action switch
                {
                    SubagentTools.Create => await store.CreateAsync(context.Claim, call.ExecutionId, team, context.ReasoningEfforts,
                        cancellationToken, fork),
                    SubagentTools.Status => await store.StatusAsync(context.Claim, call.ExecutionId, team.Handles, cancellationToken),
                    SubagentTools.Cancel => await store.CancelAsync(context.Claim, call.ExecutionId, team.Handles!, cancellationToken),
                    SubagentTools.Retire => await store.RetireAsync(context.Claim, call.ExecutionId, team.Handles!, cancellationToken,
                        team.DiscardUnmerged),
                    SubagentTools.Send => await store.SendAsync(context.Claim, call.ExecutionId, team, cancellationToken),
                    SubagentTools.Board => await store.BoardAsync(context.Claim, call.ExecutionId, team, cancellationToken),
                    _ => throw new InvalidOperationException("Unknown team operation.")
                };
                NotifyChanged();
                return new(content, true);
            }
            if (call.ContextStatus || call.ContextCompact is not null)
            {
                var session = context.ContextTools
                    ?? throw new InvalidOperationException("Context tools are unavailable for this run.");
                if (call.ContextStatus)
                {
                    var service = session.StatusService
                        ?? throw new InvalidOperationException("Context status is unavailable for this run.");
                    // Completed active iterations can become candidates during this
                    // run. Refresh only when status is requested; never recount tokens.
                    session.Context = await LoadContextAsync(context.ConnectionString, context.Claim, cancellationToken,
                        replayPolicy: session.Context.ReplayPolicy,
                        completedGroupsOnly: true, maximumContentBytes: HarnessProviderLimits.ConversationContextContentBytes(session.NativeContinuation),
                        omitCompactedPayloads: session.Context.OmitCompactedPayloads);
                    content = ContextTools.SerializeStatus(service.Create(context.Claim.Id,
                        session.Context.Compaction, session.Context.DurableMessages,
                        session.Context.DurableTools, session.Measurement, session.NativeContinuation,
                        context.Provider));
                }
                else if (!session.MaintenanceAvailable)
                {
                    throw new InvalidOperationException("Conversation compaction is unavailable.");
                }
                else if (session.PreviousNoOp is not null)
                {
                    content = ToolResultNote.Append(JsonSerializer.Serialize(session.PreviousNoOp, ContextTools.JsonOptions),
                        call.ContextCompact!.Note);
                }
                else
                {
                    if (session.Pending is not null)
                        throw new InvalidOperationException("A context checkpoint is already pending.");
                    session.Pending = call;
                    // Keep the execution running until the provider is quiescent and
                    // maintenance has a truthful outcome. Recovery marks it interrupted.
                    return new(ToolResultNote.Append(JsonSerializer.Serialize(new ConversationCompactionOutcome(
                        "deferred", "Accepted for the next safe provider checkpoint; not yet compacted."),
                        ContextTools.JsonOptions), call.ContextCompact!.Note), Success: true);
                }
                status = "succeeded";
                error = null;
                EnsureProviderToolResultBound(content);
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, content, status, error, cancellationToken);
                NotifyChanged();
                return new(content, Success: true);
            }
            else if (call.Command is not null && call.Background)
            {
                if (context.ExecJobStore is null)
                    throw new InvalidOperationException("Background exec storage is unavailable.");
                content = await PersistBackgroundExecQueuedAsync(
                    context.ConnectionString,
                    context.Claim,
                    context.AgentId,
                    call.ExecutionId,
                    call.Command,
                    call.TimeoutSeconds,
                    call.SteerOnComplete,
                    call.Yields,
                    context.ExecJobStore,
                    context.RuntimeSettingsAccessor,
                    cancellationToken);
                context.ExecJobStore.NotifyQueued(
                    context.Claim.OwnerUserId, context.Claim.ConversationId);
                context.DeltaBroadcaster?.NotifyDurableStateChanged(
                    context.Claim.OwnerUserId, context.Claim.ConversationId);
                return new(content, Success: true, Yields: call.Yields);
            }

            if (call.YieldUntil is not null)
            {
                if (context.ConversationWakeStore is null)
                    throw new InvalidOperationException(
                        "Conversation wake scheduling is unavailable for this run.");
                var scheduled = await context.ConversationWakeStore.ScheduleYieldAsync(
                    context.Claim,
                    call.ExecutionId,
                    call.YieldUntil,
                    context.TimeProvider.GetUtcNow().UtcDateTime,
                    cancellationToken);
                NotifyChanged();
                return new(
                    scheduled.ProviderResult,
                    Success: true,
                    TerminalContent: YieldUntilTool.AssistantContent(
                        scheduled.WakeAtUtc, call.YieldUntil.Reason, InstanceTimeZone.Current));
            }

            if (call.Command is not null)
            {
                var command = ExecTool.WithConversationBrowserSession(
                    call.Command, context.Claim.ConversationId);
                var timeoutSeconds = call.TimeoutSeconds
                    ?? (context.RuntimeSettingsAccessor is null
                        ? RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds
                        : (await context.RuntimeSettingsAccessor.GetAsync(cancellationToken))
                            .ForegroundExecTimeoutSeconds);
                var timeout = TimeSpan.FromSeconds(timeoutSeconds);
                ExecTool.ExecResult result;
                if (context.ForegroundCommands is { } commands)
                {
                    var outcome = await commands.ExecuteAsync(MovableCall(context, call, call.Command, timeout), RequireRuntime(context), cancellationToken);
                    // Saved with its job (ForegroundCommands). As with any background job, no worktree guard follows it.
                    if (outcome.Receipt is { } receipt) return new(receipt, Success: true, Moved: true);
                    result = outcome.Result!;
                }
                else result = await RequireRuntime(context).ExecuteAsync(
                    context.Root.Descriptor,
                    context.Claim.Id,
                    command,
                    timeout,
                    call.ExecutionId,
                    cancellationToken,
                    call.MaxOutputBytes ?? ExecTool.MaxOutputBytes);
                content = ProviderToolResultContent(result);
                if (context.Coding is { Mode: CodingMode.Build } coding)
                    content = await coding.AppendGuardAsync(content, cancellationToken);
                EnsureProviderToolResultBound(content);
                await PersistToolCompletedAsync(
                    context.ConnectionString,
                    context.Claim,
                    call.ExecutionId,
                    result,
                    content,
                    cancellationToken);
                NotifyToolReceiptChanged();
                return new(content, result.Status == "succeeded");
            }

            if (call.Interactive is not null)
            {
                var interactiveRuntime = RequireRuntime(context);
                int? activeSessionLimit = null;
                if (call.Interactive.Action == "start")
                {
                    activeSessionLimit = context.RuntimeSettingsAccessor is null
                        ? RuntimeSettingsDefaults.DefaultInteractiveSessionLimit
                        : (await context.RuntimeSettingsAccessor.GetAsync(cancellationToken))
                            .InteractiveSessionLimit;
                }
                var result = await interactiveRuntime.ExecuteInteractiveAsync(
                    context.Root.Descriptor,
                    context.Claim.Id,
                    call.Interactive,
                    activeSessionLimit,
                    cancellationToken);
                content = ExecInteractiveTool.ToProviderPayload(result, describeTerminal: call.Interactive.Action == "start"
                    || call.Interactive.Rows is not null || call.Interactive.Columns is not null).ToJsonString(ModelInputJson.Options);
                if (context.Coding is { Mode: CodingMode.Build } coding)
                    content = await coding.AppendGuardAsync(content, cancellationToken);
                EnsureProviderToolResultBound(content);
                var auditResult = InteractiveAuditResult(result);
                await PersistToolCompletedAsync(
                    context.ConnectionString,
                    context.Claim,
                    call.ExecutionId,
                    auditResult,
                    content,
                    cancellationToken);
                NotifyToolReceiptChanged();
                return new(content, auditResult.Status == "succeeded");
            }

            if (call.Playwright is not null)
            {
                var result = await RequireRuntime(context).ExecutePlaywrightAsync(
                    context.AgentId,
                    context.Claim.Id,
                    context.Claim.ConversationId,
                    context.Claim.IsSubagent
                        ? call.Playwright with { DefaultIdleMinutes = PlaywrightPageTool.SubagentIdleMinutes } : call.Playwright,
                    cancellationToken);
                // The browser runs in the agent workspace; a worktree conversation's tools look in the worktree.
                var mirror = context.Root.Kind == ExecutionRootKind.Worktree
                    ? await PlaywrightWorktreeMirror.MirrorAsync(context.Root.AgentServerPath, context.Root.ServerPath,
                        call.Playwright, result, context.Logger, cancellationToken)
                    : null;
                content = JsonSerializer.Serialize(
                    PlaywrightPageTool.ToProviderPayload(result, call.Playwright.Correction, mirror));
                EnsureProviderToolResultBound(content);
                status = result.Status switch
                {
                    "succeeded" => "succeeded",
                    "timed_out" => "timed_out",
                    _ => "execution_failed"
                };
                error = result.Error ?? (status == "succeeded"
                    ? null
                    : $"Playwright action '{call.Playwright.Action}' failed.");
                await PersistStructuredToolCompletedAsync(
                    context.ConnectionString,
                    context.Claim,
                    call.ExecutionId,
                    content,
                    status,
                    error,
                    cancellationToken);
                NotifyToolReceiptChanged();
                return new(content, status == "succeeded");
            }

            if (call.ExecStatusJobId is Guid statusJobId)
            {
                if (context.ExecJobStore is null)
                    throw new InvalidOperationException("Background exec storage is unavailable.");
                // A member that created members reaches their jobs as a root does (the same scoped lookup).
                var jobConversation = await context.ExecJobStore.ResolveAccessibleConversationAsync(context.Claim, statusJobId, cancellationToken)
                    ?? context.Claim.ConversationId;
                var read = await context.ExecJobStore.GetProviderPayloadReadAsync(
                    context.Claim.OwnerUserId,
                    jobConversation,
                    statusJobId,
                    cancellationToken,
                    TimeSpan.FromSeconds(call.ExecStatusWaitSeconds),
                    call.ExecStatusTailBytes,
                    call.ExecStatusWaitForStart);
                if (read.ObservedTerminal) observedExecJobId = statusJobId;
                content = ModelInputJson.Serialize(read.Payload);
                // An unknown job is a failed lookup, like every other tool's not-found result.
                status = read.Status is null ? "execution_failed" : "succeeded";
                error = read.NotFound;
            }
            else if (call.ExecHistory is not null)
            {
                if (context.ExecJobStore is null)
                    throw new InvalidOperationException("Background exec storage is unavailable.");
                var payload = await context.ExecJobStore.ListProviderPayloadAsync(
                    context.Claim.OwnerUserId,
                    context.Claim.ConversationId,
                    call.ExecHistory,
                    cancellationToken, context.Claim);
                content = ModelInputJson.Serialize(payload);
                status = "succeeded";
                error = null;
            }
            else if (call.ExecCancelJobId is Guid cancelJobId)
            {
                if (context.ExecJobStore is null)
                    throw new InvalidOperationException("Background exec storage is unavailable.");
                var jobConversation = await context.ExecJobStore.ResolveAccessibleConversationAsync(context.Claim, cancelJobId, cancellationToken)
                    ?? context.Claim.ConversationId;
                var cancellation = await context.ExecJobStore.CancelAsync(
                    context.Claim.OwnerUserId,
                    jobConversation,
                    cancelJobId,
                    cancellationToken);
                if (cancellation.Found) observedExecJobId = cancelJobId;
                error = cancellation.Found ? null
                    : await context.ExecJobStore.JobNotFoundAsync(context.Claim.OwnerUserId, context.Claim.ConversationId, cancellationToken);
                // Cancelling a job that already ended is not an error: the result says how it ended.
                content = cancellation.Cancelled
                    ? JsonSerializer.Serialize(new { job_id = cancelJobId, status = cancellation.Status })
                    : cancellation.Found
                        ? JsonSerializer.Serialize(new
                        {
                            job_id = cancelJobId,
                            status = cancellation.Status,
                            note = $"Nothing was cancelled: the job had already ended ({cancellation.Status})."
                        })
                        : JsonSerializer.Serialize(new { job_id = cancelJobId, status = cancellation.Status, error });
                status = cancellation.Found ? "succeeded" : "execution_failed";
            }
            else if (call.FileList is not null)
            {
                var result = ToolPolicyResultFilter.Apply(FileTools.List(
                    call.FileList, context.Workspace, cancellationToken), hiddenPath);
                content = FileTools.ProviderContent(result);
                instructionTarget = (result.Path, true);
                status = result.Outcome == "success" ? "succeeded" : "execution_failed";
                error = result.Outcome == "success" ? null : result.Error ?? result.Code;
            }
            else if (call.FileSearch is not null)
            {
                var result = ToolPolicyResultFilter.Apply(await FileTools.SearchAsync(
                    call.FileSearch, context.Workspace, cancellationToken), hiddenPath);
                content = FileTools.ProviderContent(result);
                status = result.Outcome == "success" ? "succeeded" : "execution_failed";
                error = result.Outcome == "success" ? null : result.Error ?? result.Code;
            }
            else if (call.ReadFile is not null)
            {
                var result = await FileTools.ReadAsync(
                    call.ReadFile, context.Workspace, cancellationToken, hiddenPath: hiddenPath);
                content = FileTools.ProviderContent(result);
                instructionTarget = (result.Path, false);
                status = result.Outcome is "success" ? "succeeded" : "execution_failed";
                error = result.Outcome is "success" ? null : result.Error ?? result.Code;
            }
            else if (call.EditFile is not null)
            {
                var baseline = context.LanguageTools is null ? null
                    : await context.LanguageTools.CaptureBaselineAsync(context.Root.Descriptor, context.Workspace, call.EditFile.Path, cancellationToken);
                var result = await FileTools.EditAsync(
                    call.EditFile, context.Workspace, cancellationToken);
                content = FileTools.ProviderContent(result);
                if (context.LanguageTools is not null)
                    content = await context.LanguageTools.AppendAfterEditAsync(content, baseline, context.Root.Descriptor, context.Workspace, cancellationToken);
                instructionTarget = (result.Path, false);
                status = result.Outcome is "success" or "noop"
                    ? "succeeded"
                    : "execution_failed";
                error = status == "succeeded" ? null : result.Error ?? result.Code;
            }
            else if (call.CreateFile is not null)
            {
                var baseline = context.LanguageTools is null ? null
                    : await context.LanguageTools.CaptureBaselineAsync(context.Root.Descriptor, context.Workspace, call.CreateFile.Path, cancellationToken);
                var result = await FileTools.CreateAsync(
                    call.CreateFile, context.Workspace, cancellationToken);
                content = FileTools.ProviderContent(result);
                if (context.LanguageTools is not null)
                    content = await context.LanguageTools.AppendAfterEditAsync(content, baseline, context.Root.Descriptor, context.Workspace, cancellationToken);
                instructionTarget = (result.Path, false);
                status = result.Outcome is "success" ? "succeeded" : "execution_failed";
                error = result.Outcome is "success" ? null : result.Error ?? result.Code;
            }
            else if (call.Diagnostics is not null || call.Navigate is not null)
            {
                var (languageContent, languageSuccess) = context.LanguageTools is null
                    ? (ModelInputJson.Serialize(new { status = LanguageStatus.Unavailable, error = "Language tools are unavailable in this runtime." }), false)
                    : call.Diagnostics is { Scope: LanguageTools.ProjectScope }
                        ? context.Coding is { } projectCoding
                            ? await projectCoding.ProjectDiagnosticsToolAsync(call.Diagnostics, cancellationToken)
                            : (ModelInputJson.Serialize(new
                            {
                                status = LanguageStatus.Unsupported,
                                scope = LanguageTools.ProjectScope,
                                error = "Project scope is available in coding conversations only; use diagnostics with a path here."
                            }), false)
                    : call.Diagnostics is not null
                        ? await context.LanguageTools.DiagnosticsToolAsync(context.Root.Descriptor, context.Workspace, call.Diagnostics, cancellationToken)
                        : await context.LanguageTools.NavigateToolAsync(context.Root.Descriptor, context.Workspace, call.Navigate!, cancellationToken);
                content = languageContent;
                status = languageSuccess ? "succeeded" : "execution_failed";
                error = languageSuccess ? null : "Language tool did not complete; see its status and error.";
            }
            else if (call.Attachment is not null)
            {
                if (context.AssistantAttachments is null)
                    throw new InvalidOperationException(
                        "Assistant attachment storage is unavailable for this run.");
                content = await context.AssistantAttachments.AttachFileAsync(
                    context.Claim, context.AgentId, call.ExecutionId,
                    context.Workspace, call.Attachment, cancellationToken);
                NotifyChanged();
                return new(content, Success: true);
            }
            else if (call.TextToSpeech is not null)
            {
                if (context.AssistantAttachments is null)
                    throw new InvalidOperationException(
                        "Text-to-speech attachment storage is unavailable for this run.");
                content = await context.AssistantAttachments.SynthesizeAsync(
                    context.Claim, context.AgentId, call.ExecutionId,
                    context.Workspace, call.TextToSpeech, cancellationToken);
                NotifyChanged();
                return new(content, Success: true);
            }
            else if (call.SkillLookup is not null)
            {
                using var lookupDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lookupDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var selected = Array.Empty<StoredSkill>();
                    var searchPerformed = false;
                    if (context.Skills is not null && call.SkillLookup.Id is { } skillId)
                    {
                        if (await context.Skills.ReadForLookupAsync(context.Claim.OwnerUserId, context.Claim.ConversationId, skillId, lookupDeadline.Token) is { } named)
                            selected = [named];
                        searchPerformed = true;
                    }
                    else if (context.Skills is not null && await context.Skills.GetModeAsync(context.Claim.OwnerUserId, lookupDeadline.Token) == SkillMode.Active)
                    {
                        var query = call.SkillLookup.Query ?? SkillLookupTool.TaskQuery(
                            context.ContextTools?.Context.CurrentRunMessages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.Content ?? "");
                        if (!string.IsNullOrWhiteSpace(query))
                        {
                            selected = (await context.Skills.LookupAsync(context.Claim.OwnerUserId, context.AgentId, query, lookupDeadline.Token)).ToArray();
                            searchPerformed = true;
                        }
                    }
                    content = await SkillLookupDelivery.CompleteAsync(context.ConnectionString, context.Claim,
                        context.AgentId, call.ExecutionId, context.Skills, selected, lookupDeadline.Token, searchPerformed, currentPrompt: context.CurrentPrompt, knownProcedures: context.KnownSkillRevisions,
                        inputNote: call.SkillLookup.Note, byId: call.SkillLookup.Id is not null, part: call.SkillLookup.Part,
                        wholeBytes: SkillLookupTool.WholeBytes(context.ContextTools?.Measurement));
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && lookupDeadline.IsCancellationRequested)
                {
                    throw new TimeoutException("Skill lookup exceeded its service deadline.", exception);
                }
                NotifyChanged();
                return new(content, true);
            }
            else if (call.SkillSave is not null)
            {
                content = SkillSaveTool.Result(await SkillLearningStore.RequestSkillAsync(context.ConnectionString,
                    context.Claim.OwnerUserId, context.Claim.Id, call.SkillSave.Note, cancellationToken));
                NotifyChanged();
                return new(content, true);
            }
            else if (call.MediaViewPath is not null)
            {
                var viewed = await MediaViewTool.ReadAsync(call.MediaViewPath, context.Workspace,
                    context.SupportsImageToolResults, context.SupportsVideoToolResults, cancellationToken, context.SupportsAudioToolResults,
                    context.Media, context.MediaLimits, context.Claim, call.ExecutionId, context.MediaLeases);
                viewed = await AdmitMediaResultAsync(context, call, viewed, retainCapture: false, cancellationToken);
                EnsureProviderToolResultBound(viewed.Content);
                // A file above the preview limit says so in its receipt; the UI offers the file itself.
                await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                    call.ExecutionId, viewed.Content, "succeeded", null, cancellationToken,
                    mediaPreview: viewed.MediaPreview ?? (context.Media is not null ? null : throw new InvalidOperationException("Media viewing produced no preview snapshot.")));
                NotifyChanged();
                return new(viewed.Content, true, Image: viewed.Image, Video: viewed.Video, Audio: viewed.Audio);
            }
            else if (call.Image is not null)
            {
                if (context.AssistantAttachments is null)
                    throw new InvalidOperationException("Image attachment storage is unavailable for this run.");
                var video = call.Image as VideoGenerateArguments;
                var broadcaster = context.DeltaBroadcaster;
                var (made, movedReceipt) = await HoldAsync(context, call, ImageTools.JobCommand(call.Call.Name, call.Image),
                    video is null ? TimeSpan.FromSeconds(HarnessProviderLimits.MaxRequestTimeoutSeconds) : ProviderVideoContract.MaxDuration,
                    null, null, streams: false, (held, token) => video is null
                        ? context.AssistantAttachments.GenerateImageAsync(context.Claim, context.AgentId, call.ExecutionId,
                            context.Workspace, call.Image, token, held)
                        : context.AssistantAttachments.GenerateVideoAsync(context.Claim, context.AgentId, call.ExecutionId, context.Workspace, video,
                            broadcaster is null ? null : at => broadcaster.PublishToolProgress(context.Claim.OwnerUserId, context.Claim.ConversationId,
                                context.Claim.Id, call.ExecutionId, new(at.Step, at.Steps > 0 ? at.Steps : null, at.Phase)), token, held),
                    result => JobResult(result, true, ""), cancellationToken, makesFile: true);
                if (movedReceipt is not null) return InBackground(call, movedReceipt);
                NotifyChanged();
                return new(made, Success: true);
            }
            else if (call.AudioGeneration is not null)
            {
                if (context.AssistantAttachments is null)
                    throw new InvalidOperationException("Audio attachment storage is unavailable for this run.");
                content = await context.AssistantAttachments.GenerateAudioAsync(
                    context.Claim, context.AgentId, call.ExecutionId,
                    context.Workspace, call.AudioGeneration, cancellationToken);
                NotifyChanged();
                return new(content, Success: true);
            }
            else if (call.Search is not null)
            {
                var inContext = context.ContextTools?.Context is { } loaded
                    ? new MessagesInContext(context.Claim.Id, loaded.DurableMessages, loaded.DurableTools) : null;
                content = await MemoryRecall().SearchAsync(call.Search, context.Claim.Id, inContext, cancellationToken);
                status = "succeeded";
                error = null;
            }
            else if (call.Get is not null)
            {
                content = await MemoryRecall().GetAsync(call.Get, cancellationToken);
                status = "succeeded";
                error = null;
            }
            else if (call.MemoryList is not null)
            {
                if (context.MemoryEditQueue is null)
                    throw new InvalidOperationException("Memory storage is unavailable for this run.");
                var recent = await context.MemoryEditQueue.ListRecentAsync(
                    context.Claim.OwnerUserId, context.AgentId, call.MemoryList.Limit, cancellationToken);
                var waiting = await MemoryRecall().WaitingAsync(null, [], cancellationToken);
                content = ModelInputJson.SerializeStored(new
                {
                    memories = recent.Select(item => new
                    {
                        id = MemoryTools.StableId(item.Id),
                        title = item.Title,
                        path = item.Path,
                        snippet = MemoryTools.Snippet(item.Content),
                        updated_at = item.UpdatedAt,
                        curation_status = item.CurationStatus
                    }),
                    requested_changes = waiting,
                    note = waiting is null ? null : MemoryRecallTool.WaitingNote
                });
                status = "succeeded";
                error = null;
            }
            else if (call.Edit is not null)
            {
                if (context.MemoryEditQueue is null)
                    throw new InvalidOperationException("Memory edits are unavailable for this run.");
                var queued = await context.MemoryEditQueue.EnqueueAsync(
                    context.Claim.OwnerUserId,
                    context.AgentId,
                    call.Edit.Action,
                    call.Edit.Content,
                    cancellationToken);
                content = MemoryTools.EditReceipt(call.Edit.Action, queued.CurationStatus, queued.Id,
                    canRead: !context.Claim.DisabledTools.Contains(MemoryTools.GetName));
                status = "succeeded";
                error = null;
            }
            else if (call.CronList is not null)
            {
                if (context.CronJobStore is null)
                    throw new InvalidOperationException("Scheduled-job tools are unavailable for this run.");
                var page = await context.CronJobStore.ListForToolAsync(
                    context.Claim.OwnerUserId,
                    context.AgentId,
                    call.CronList,
                    cancellationToken)
                    ?? throw new InvalidOperationException("The executing agent was not found.");
                IReadOnlyList<CronJobStore.CronRunSummary> runs = call.CronList.JobId is { } listedJob && page.Jobs.Count == 1
                    ? await context.CronJobStore.ListRunsAsync(context.Claim.OwnerUserId, listedJob, cancellationToken, CronTools.ListedRuns) ?? []
                    : [];
                // A job's replies are private conversation: a conversation that may not look those up gets the runs without them.
                var replies = runs.Count == 0 || context.Claim.DisabledTools.Contains(MemoryTools.SearchName) ? null
                    : await context.CronJobStore.ReadRepliesAsync(context.Claim.OwnerUserId, [.. runs.Select(run => run.Id)],
                        CronTools.NewestReplyLength + 1, cancellationToken);
                content = CronListProviderContent(page, call.CronList, runs, replies);
                status = "succeeded";
                error = null;
            }
            else if (call.CronEdit is not null)
            {
                var result = await ExecuteCronEditAsync(
                    context, call.CronEdit, cancellationToken);
                content = result.Content;
                status = result.Success ? "succeeded" : "execution_failed";
                error = result.Error;
            }
            else if (call.AskUser is not null
                     && (AskUserTool.IntentRefusal(call.AskUser, context.Coding is not null, context.Root.Mode)
                         ?? (await PendingUserQuestionStore.IsFullAsync(context.ConnectionString, context.Claim.OwnerUserId,
                             context.Claim.ConversationId, cancellationToken) ? PendingUserQuestionStore.TooMany : null)) is { } refusal)
            {
                content = ModelInputJson.Serialize(new { status = "refused", error = refusal });
                status = "execution_failed";
                error = refusal;
            }
            else if (call.AskUser is not null)
            {
                // The questions themselves are durable in provider_arguments_json.
                // Channel and first-party UI projections can render it without
                // holding this run open or coupling tool execution to a provider.
                content = AskUserTool.ProviderResult(call.AskUser.Note);
                status = "succeeded";
                error = null;
            }
            else
            {
                throw new InvalidOperationException("Tool request was not parsed.");
            }

            if (status == "succeeded" && instructionTarget is { } target)
            {
                var session = context.ContextTools
                    ?? throw new InvalidOperationException("Project instructions require this run's context session.");
                if (context.InstructionOrder is { } order) await order.WaitTurnAsync(call.ExecutionId, cancellationToken);
                try
                {
                    content = await ProjectInstructions.AppendNestedAsync(context.ConnectionString, context.Claim,
                        session.Context.ScopeId, session.Context.DurableTools, call.ExecutionId, context.Workspace,
                        target.Path, target.Directory, content, cancellationToken, hiddenPath);
                }
                finally { context.InstructionOrder?.Done(call.ExecutionId); }
            }
            EnsureProviderToolResultBound(content);
            await PersistStructuredToolCompletedAsync(
                context.ConnectionString,
                context.Claim,
                call.ExecutionId,
                content,
                status,
                error,
                cancellationToken,
                observedExecJobId);
            NotifyChanged();
            return new(
                content,
                status == "succeeded",
                status == "succeeded" && call.AskUser is not null
                    ? AskUserTool.AssistantContent(AskUserTool.ToQuestions(call.ExecutionId, call.AskUser)) : null,
                Asked: status == "succeeded" && call.AskUser is not null);
        }
        catch (OperationCanceledException exception)
        {
            var cancelled = call.Mcp is { } cancelledMcp
                ? "Tool execution was cancelled. " + McpToolExecutor.UncertainOutcome(cancelledMcp.ServerName)
                : "Tool execution was cancelled.";
            var cleanup = call.MediaViewPath is not null || call.Cloak is not null
                ? MediaPreparationFailure.ReadCleanup(exception) : null;
            var error = cleanup is null ? cancelled : MediaPreparationFailure.WithCleanup(exception, cancelled);
            var recorded = await TryPersistCancelledToolAsync(context, call.ExecutionId, error);
            if (!recorded && cleanup is { } diagnostic && context.Logger is { } logger)
            {
                try
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(
                            "Media tool {ToolExecutionId} was cancelled and snapshot cleanup failed ({CleanupErrorType}); its cancellation receipt could not be recorded: {CleanupError}",
                            call.ExecutionId, diagnostic.ErrorType, diagnostic.Error);
                }
                catch (Exception warningFailure)
                {
                    // Logging must not replace the owned cancellation/token.
                    exception.Data["MediaSnapshotWarningFailure"] = warningFailure;
                }
            }
            throw;
        }
        catch (ForegroundSettlementException)
        {
            // Do not give the provider another tool boundary while an owned
            // command may still be live. Run-level cleanup fences and joins it.
            throw;
        }
        catch (OwnerRuntimeUnavailableException failure)
        {
            // Raised at admission, before anything was sent: the model is told plainly, and nothing ran anywhere else.
            var content = JsonSerializer.Serialize(new
            {
                status = "execution_failed",
                code = failure.Code,
                error = failure.Message,
                executed = false,
                next = RuntimeUnavailableNextStep(failure.Code)
            });
            EnsureProviderToolResultBound(content);
            await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                call.ExecutionId, content, "execution_failed", TextBounds.BoundDiagnostic(failure.Message, ExecTool.MaxErrorLength), cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }
        catch (ExecJobAdmissionException failure) when (call.Background && call.Command is not null)
        {
            var content = JsonSerializer.Serialize(failure.ProviderPayload());
            EnsureProviderToolResultBound(content);
            await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                call.ExecutionId, content, "execution_failed", failure.Message, cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }
        catch (MediaRefusalException failure)
        {
            // A loud refusal, delivered to the model like any failed tool (companion specification 16.3).
            var content = failure.ToolResult();
            await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                call.ExecutionId, content, "execution_failed", TextBounds.BoundDiagnostic(failure.Message, ExecTool.MaxErrorLength), cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }
        catch (WebSearchException failure) when (call.Call.Name == WebSearchTool.Name)
        {
            var content = failure.ToolResult();
            EnsureProviderToolResultBound(content);
            await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                call.ExecutionId, content, "execution_failed", failure.Message, cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }
        catch (EbayException failure) when (call.Call.Name == EbayTool.Name)
        {
            var content = failure.ToolResult();
            EnsureProviderToolResultBound(content);
            await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                call.ExecutionId, content, "execution_failed", failure.Message, cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }
        catch (WebFetchException failure) when (call.Call.Name == WebFetchTool.Name)
        {
            var content = failure.ToolResult();
            EnsureProviderToolResultBound(content);
            await PersistStructuredToolCompletedAsync(context.ConnectionString, context.Claim,
                call.ExecutionId, content, "execution_failed", failure.Message, cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }
        catch (Exception exception)
        {
            var publicError = exception.Message;
            if (call.MediaViewPath is not null)
                publicError = MediaPreparationFailure.WithCleanup(exception, publicError);
            else if (call.Call.Name == WebSearchTool.Name)
                publicError = "Web Search could not complete or record its result. A remote request may have occurred; no usable result is being claimed.";
            else if (call.Call.Name == EbayTool.Name)
                publicError = "ebay_search could not complete or record its result. No listings are being claimed; retry once or continue without them.";
            else if (call.Call.Name == WebFetchTool.Name)
                publicError = "web_fetch could not complete or record its result. No page content is being claimed; retry once or continue without it.";
            else if (call.Call.Name == SkillLookupTool.Name)
                publicError = "Skill retrieval is unavailable; continue the task without procedural guidance.";
            else if (call.Call.Name == SkillSaveTool.Name)
                publicError = "The skill request could not be recorded; nothing was saved. Tell the user, or retry once.";
            else if (MemoryTools.IsKnown(call.Call.Name))
            {
                if (context.Logger?.IsEnabled(LogLevel.Warning) == true) context.Logger.LogWarning(
                    exception,
                    "Memory tool {MemoryTool} failed for run {RunId}",
                    call.Call.Name,
                    context.Claim.Id);
                // Only memory_edit writes. A failed read changed nothing, so its receipt must
                // not send the model to verify a write that never existed.
                publicError = call.Call.Name == MemoryTools.EditName
                    ? MemoryTools.EditFailure(canRead: !context.Claim.DisabledTools.Contains(MemoryTools.GetName))
                    : $"{call.Call.Name} could not read memory right now; nothing was changed. Retry once later, or continue without recalled memory and say that recall was unavailable.";
            }
            else if (CronTools.IsKnown(call.Call.Name))
            {
                if (context.Logger?.IsEnabled(LogLevel.Warning) == true) context.Logger.LogWarning(
                    exception,
                    "Cron tool {CronTool} failed for run {RunId}",
                    call.Call.Name,
                    context.Claim.Id);
                publicError = "Scheduled-job operation failed. Use cron_list to inspect current state before retrying a change; a failed response does not prove no job was created or updated. Do not guess its ID or revision.";
            }
            else if (call.Call.Name == YieldUntilTool.Name)
            {
                if (context.Logger?.IsEnabled(LogLevel.Warning) == true) context.Logger.LogWarning(
                    exception,
                    "Conversation wake tool failed for run {RunId}",
                    context.Claim.Id);
                publicError = exception.Message;
            }
            // The same status and error shape as a refusal: no command ran here, so no stdout, stderr or exit code.
            var failureError = Bound(publicError, ExecTool.MaxErrorLength);
            var content = ModelInputJson.Serialize(new { status = "execution_failed", error = failureError });
            await PersistStructuredToolCompletedAsync(
                context.ConnectionString,
                context.Claim,
                call.ExecutionId,
                content,
                "execution_failed",
                failureError,
                cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }

        void NotifyToolReceiptChanged() =>
            context.DeltaBroadcaster?.NotifyDurableStateChanged(context.Claim.OwnerUserId, context.Claim.ConversationId,
                toolExecutionId: context.Coding?.Mode == CodingMode.Build ? null : call.ExecutionId);

        void NotifyChanged() =>
            context.DeltaBroadcaster?.NotifyDurableStateChanged(
                context.Claim.OwnerUserId, context.Claim.ConversationId);

        MemoryRecallTool MemoryRecall() => new(context.Claim.OwnerUserId, context.AgentId, context.Claim.ConversationId,
            context.MemoryWikiStore, context.MemoryEditQueue, context.MemoryStore, context.Logger);
    }

    /// <summary>What a parsed call would run or touch, for dispatch policies.</summary>
    private static ToolPolicyOperation PolicyOperation(ParsedToolCall call, McpStore.CallTarget? mcpTarget = null, NodeRoute? nodeRoute = null)
    {
        // Device paths have no rules, and a command there is not Bash; only a node_copy's Harness side
        // has ordinary workspace paths (companion specification 17.3).
        if (nodeRoute?.RunsOnDevice == true)
            return new(call.Call.Name, null, nodeRoute.HarnessPaths ?? [], null, nodeRoute.DeviceLabel);
        var paths = new List<ToolPathAccess>();
        if (call.ReadFile is not null) paths.Add(new(call.ReadFile.Path, PathAccess.Read));
        if (call.EditFile is not null) paths.Add(new(call.EditFile.Path, PathAccess.ReadWrite));
        // A replacement (expected_sha256) also reads: its result diff shows the old content.
        if (call.CreateFile is not null)
            paths.Add(new(call.CreateFile.Path, call.CreateFile.ExpectedSha256 is null ? PathAccess.Write : PathAccess.ReadWrite));
        if (call.FileList is not null) paths.Add(new(call.FileList.Path, PathAccess.Read));
        if (call.FileSearch is not null) paths.Add(new(call.FileSearch.Path, PathAccess.Read));
        if (call.Attachment is not null) paths.Add(new(call.Attachment.Path, PathAccess.Read));
        if (call.MediaViewPath is not null) paths.Add(new(call.MediaViewPath, PathAccess.Read));
        if (call.Playwright is not null) paths.AddRange(PlaywrightPageTool.PolicyPaths(call.Playwright));
        // Interactive input after the start command is keystrokes, not analysable shell text.
        var shell = call.Command ?? (call.Interactive is { Action: "start" } ? call.Interactive.Command : null);
        return new(call.Call.Name, shell, paths,
            call.Mcp is { } mcp ? new McpToolPolicyFacts(mcp.ServerName, mcp.ToolName, mcpTarget?.ReadOnly ?? false) : null,
            RemoteEffect: call.Ssh is { Action: SshTool.RunAction });
    }

    internal const string CronRepliesWithheldNote = "The runs' replies are left out: this conversation may not look up memory or other conversations.";

    // Replies: by run, or null when this conversation may not read them.
    internal static string CronListProviderContent(
        CronToolPage page,
        CronTools.ListArguments arguments,
        IReadOnlyList<CronJobStore.CronRunSummary> runs,
        IReadOnlyDictionary<Guid, string>? replies)
    {
        if (arguments.JobId is not null)
        {
            var job = page.Jobs.SingleOrDefault();
            var newestReply = runs.FirstOrDefault(run => replies?.ContainsKey(run.Id) == true);
            return job is null
                ? JsonSerializer.Serialize(new { found = false })
                : JsonSerializer.Serialize(new
                {
                    found = true,
                    job = CronJobProviderPayload(job, fullPrompt: true),
                    runs = runs.Select(run =>
                    {
                        var reply = replies?.GetValueOrDefault(run.Id);
                        var length = run == newestReply ? CronTools.NewestReplyLength : CronTools.OlderReplyLength;
                        return new
                        {
                            status = run.Status,
                            scheduled_for = run.ScheduledFor,
                            started_at = run.StartedAt,
                            completed_at = run.CompletedAt,
                            timed_out = run.TimedOut ? true : (bool?)null,
                            error = run.Error,
                            delivery = run.Delivery,
                            delivery_detail = run.DeliveryDetail,
                            reply = reply is null ? null : TextBounds.Truncate(reply, length),
                            reply_truncated = reply?.Length > length ? true : (bool?)null
                        };
                    }),
                    note = replies is null && runs.Count > 0 ? CronRepliesWithheldNote : null
                }, ModelInputJson.EscapedWithoutNulls);
        }

        return JsonSerializer.Serialize(new
        {
            jobs = page.Jobs.Select(job => CronJobProviderPayload(job, fullPrompt: false)),
            has_more = page.HasMore,
            next_offset = page.HasMore ? arguments.Offset + page.Jobs.Count : (int?)null
        }, ModelInputJson.EscapedWithoutNulls);
    }

    internal static object CronJobProviderPayload(CronJobRecord job, bool fullPrompt)
    {
        var preview = CronTools.PromptPreview(job.Prompt);
        var finishedAt = job.OneShotAdmitted ? job.LastRun?.CompletedAt : null;
        if (!fullPrompt && finishedAt is not null)
            return new
            {
                job_id = job.Id,
                revision = job.Revision,
                prompt = preview,
                prompt_truncated = CronTools.PromptPreviewIsTruncated(job.Prompt),
                one_shot = true,
                finished_at = finishedAt,
                last_run_status = job.LastRun?.Status
            };
        return new
        {
            job_id = job.Id,
            revision = job.Revision,
            prompt = fullPrompt ? job.Prompt : preview,
            prompt_truncated = !fullPrompt && CronTools.PromptPreviewIsTruncated(job.Prompt),
            // An interval schedule names its seconds; a clock-time one its days, time and the instance zone.
            interval_seconds = job.LocalTime is null ? job.IntervalSeconds : (int?)null,
            schedule = job.LocalTime is { } at && job.Weekdays is { } days
                ? $"{CronSchedule.DescribeCalendar(at, days)} {InstanceTimeZone.Current.Id ?? "instance time"}" : null,
            paused = job.PausedAt is null ? (bool?)null : true,
            // Absent for every other job.
            heartbeat = job.Heartbeat is null ? null : "your heartbeat; only the user changes it, in the agent's settings",
            // Where each run's final reply is posted, or why it is not.
            delivers_to = job.DeliveryBinding is { } chosen
                ? chosen.Unavailable is null ? "a channel chosen in the Cron view" : "unavailable (the channel chosen in the Cron view cannot be reached)"
                : !job.DeliverToOrigin ? null
                : job.Origin is not { Available: true } ? "unavailable (the creating conversation or channel is gone)"
                : job.Origin.Kind == "channel" ? "the channel that created it" : job.Heartbeat is not null ? "a conversation the user chose" : "the conversation that created it",
            max_run_duration_seconds = job.MaxRunDurationSeconds,
            isolated = job.Isolated,
            one_shot = job.OneShot,
            provider = job.ProviderName,
            model = job.SelectedModel,
            reasoning_effort = job.ReasoningEffort,
            // An admitted one-shot has started its single run: it has no next run.
            next_run_at = job.OneShotAdmitted || job.PausedAt is not null ? (DateTime?)null : job.NextRunAt,
            one_shot_admitted = job.OneShotAdmitted && finishedAt is null ? true : (bool?)null,
            finished_at = finishedAt,
            // Why the scheduler holds due runs (CronJobRecord.Held), in words the model can pass on.
            on_hold = job.Held switch
            {
                null => null,
                "provider" => "The job's provider is disabled or no longer serves conversations; due runs wait until an Administrator enables it or the job is given another provider in the Cron view.",
                var reason => reason
            },
            pending = job.Pending,
            last_run_status = job.LastRun?.Status
        };
    }

    // A job has a conversation of its own (cron_jobs.conversation_id), so its replies never appear where it was
    // created; without this the model promises a reminder "here" that the people there never see.
    internal const string CronCreatedNote = "The job's occurrences run in a conversation of the job's own, shown in the Cron view; " +
        "replies there do not appear in this conversation or its channel. Say so when confirming the schedule. " +
        "cron_list with this job_id shows how its runs went.";
    // The default for a job created from a conversation people read: say where the results go. Each run is told how to
    // stay quiet (CronDelivery.RunNote).
    internal const string CronDeliversNote = "Each run's final reply is posted to this conversation (in a channel, as a " +
        "message there); the runs themselves are in the Cron view.";
    internal const string CronVoiceNote = "The job's occurrences run in a conversation of the job's own, shown in the Cron view; " +
        "results are never spoken into a voice conversation. Say so when confirming the schedule.";

    internal const string CronVoiceDeliveryError = "This job was created in a voice conversation; results are never spoken, " +
        "so delivery cannot be turned on. Its results are in the Cron view.";
    internal const string CronChosenChannelError = "This job's results go to a channel chosen in the Cron view; only the Cron view " +
        "changes where they go. Leave deliver out.";
    internal const string HeartbeatEditError = "This is your heartbeat. Only the user can change, pause, run or remove it, in the agent's " +
        "settings on the Agents page. Tell them what you would change.";
    private static readonly string CronJobNotFoundError = "Scheduled job was not found for this agent. It may have been removed, as " +
        $"a finished one-shot is after {CronJobStore.FinishedOneShotDays} days; call cron_list for current job_id values and do not guess IDs.";
    private const string CronOneShotRanError = "This one-shot job has already started its only run and will not run again. " +
        "Create a new job, or edit it with one_shot false to make it recurring.";

    private static async Task<CronToolExecutionResult> ExecuteCronEditAsync(
        ToolExecutionContext context,
        CronTools.EditArguments arguments,
        CancellationToken cancellationToken)
    {
        if (context.CronJobStore is null || context.ProviderRegistry is null)
            throw new InvalidOperationException("Scheduled-job tools are unavailable for this run.");

        var now = context.TimeProvider.GetUtcNow().UtcDateTime;
        if (arguments.Action == "create")
        {
            var provider = await context.ProviderRegistry.GetAsync(
                context.Claim.OwnerUserId,
                context.Provider.Id,
                cancellationToken);
            // The executing type chats; its Use for may have changed since admission (ProviderUsage).
            if (provider is null || !provider.Enabled
                || !string.Equals(provider.Type, context.Provider.Type, StringComparison.Ordinal)
                || !ProviderUsage.Allows(provider.UseFor, ProviderPurpose.Chat))
                return Failure("The executing provider changed or was disabled; the scheduled job was not created.");
            if (FirstRunError(arguments.FirstRunAt, now) is { } firstRunError) return Failure(firstRunError);
            var result = await context.CronJobStore.CreateAsync(
                context.Claim.OwnerUserId,
                context.AgentId,
                new CronJobInput(
                    arguments.Prompt!,
                    // A clock-time job keeps a day as its stored interval (the schedule an older build would follow).
                    arguments.IntervalSeconds ?? CronSchedule.SecondsPerDay,
                    arguments.MaxRunDurationSeconds ?? 3_600,
                    arguments.Isolated ?? false,
                    arguments.OneShot ?? false,
                    provider,
                    context.Claim.ProviderModel,
                    context.Claim.ProviderReasoningEffort,
                    NextRunAt: arguments.FirstRunAt,
                    LocalTime: arguments.At, Weekdays: arguments.Days, CalendarSet: true,
                    DeliverToOrigin: arguments.Deliver,
                    OriginRunId: context.Claim.Id),
                now,
                cancellationToken);
            if (result.Status != CronMutationStatus.Succeeded)
                return Failure(result.Status == CronMutationStatus.NotFound
                    ? "The executing agent was not found."
                    : "The provider changed while the scheduled job was being created; call cron_list before retrying.");
            context.CronJobWakeSignal?.Signal();
            return Success("created", result.Job!, result.Job!.Origin is { Kind: "voice" } ? CronVoiceNote
                : result.Job.DeliverToOrigin ? CronDeliversNote : CronCreatedNote);
        }

        var jobId = arguments.JobId!.Value;
        var page = await context.CronJobStore.ListForToolAsync(
            context.Claim.OwnerUserId,
            context.AgentId,
            new CronTools.ListArguments(jobId, 1, 0),
            cancellationToken);
        var current = page?.Jobs.SingleOrDefault();
        if (current is null) return Failure(CronJobNotFoundError);
        if (current.Heartbeat is not null) return Failure(HeartbeatEditError);
        if (current.OneShotAdmitted && arguments.Action != "remove" && arguments.OneShot != false)
            return Failure(CronOneShotRanError);

        if (arguments.Action is "pause" or "resume" or "run_now")
        {
            // Not definition edits (the revision stays), but the caller must have read the job it acts on.
            if (current.Revision != arguments.ExpectedRevision) return Failure(MutationError(CronMutationStatus.Conflict));
            var outcome = arguments.Action == "run_now"
                ? await context.CronJobStore.RunNowAsync(context.Claim.OwnerUserId, jobId, now, cancellationToken)
                : await context.CronJobStore.SetPausedAsync(context.Claim.OwnerUserId, jobId, arguments.Action == "pause", now, cancellationToken, context.AgentId);
            if (outcome != CronMutationStatus.Succeeded)
                return Failure(outcome switch
                {
                    CronMutationStatus.NotFound => CronJobNotFoundError,
                    CronMutationStatus.Conflict => arguments.Action == "pause" ? "The scheduled job is already paused." : "The scheduled job is not paused.",
                    CronMutationStatus.Active => "The scheduled job already has a queued or running run; nothing was started.",
                    CronMutationStatus.Paused => "The scheduled job is paused; resume it before run_now.",
                    CronMutationStatus.Unavailable => "The scheduled job's provider is disabled or no longer serves conversations; nothing was started.",
                    _ => "Scheduled job mutation failed."
                });
            context.CronJobWakeSignal?.Signal();
            var changed = (await context.CronJobStore.GetAsync(context.Claim.OwnerUserId, jobId, cancellationToken)) ?? current;
            return Success(arguments.Action switch { "pause" => "paused", "resume" => "resumed", _ => "run_requested" }, changed);
        }

        if (arguments.Action == "remove")
        {
            var status = await context.CronJobStore.DeleteAsync(
                context.Claim.OwnerUserId,
                jobId,
                cancellationToken,
                arguments.ExpectedRevision,
                context.AgentId);
            if (status != CronMutationStatus.Succeeded)
                return Failure(MutationError(status));
            context.CronJobWakeSignal?.Signal();
            return new(JsonSerializer.Serialize(new
            {
                status = "removed",
                job_id = jobId
            }), true, null);
        }

        var selectedProvider = await context.ProviderRegistry.GetAsync(
            context.Claim.OwnerUserId,
            current.ProviderId,
            cancellationToken);
        if (selectedProvider is null || !selectedProvider.Enabled
            || !ProviderUsage.Allows(selectedProvider.UseFor, ProviderPurpose.Chat))
            return Failure("The scheduled job's provider is unavailable or disabled; edit it in the Cron interface.");
        if (FirstRunError(arguments.FirstRunAt, now) is { } editFirstRunError) return Failure(editFirstRunError);
        if (arguments.FirstRunAt is not null && arguments.At is null && arguments.IntervalSeconds is null && current.LocalTime is not null)
            return Failure("first_run_at belongs to an interval schedule; this job runs at a clock time. Change at or days instead.");
        // A channel chosen in the Cron view is the owner's choice; the tool has no binding field and does not undo it.
        if (arguments.Deliver is not null && current.DeliveryBinding is not null)
            return Failure(CronChosenChannelError);
        if (arguments.Deliver == true && current.Origin is { Kind: "voice" })
            return Failure(CronVoiceDeliveryError);
        if (arguments.Deliver == true && current.Origin is null)
            return Failure("This job was not created from a conversation, so it has nowhere to deliver; its results are in the Cron view.");
        var updated = await context.CronJobStore.UpdateAsync(
            context.Claim.OwnerUserId,
            jobId,
            arguments.ExpectedRevision!.Value,
            new CronJobInput(
                arguments.Prompt ?? current.Prompt,
                arguments.IntervalSeconds ?? current.IntervalSeconds,
                arguments.MaxRunDurationSeconds ?? current.MaxRunDurationSeconds,
                arguments.Isolated ?? current.Isolated,
                arguments.OneShot ?? current.OneShot,
                selectedProvider,
                current.SelectedModel,
                current.ReasoningEffort,
                NextRunAt: arguments.FirstRunAt,
                // at (+ days) makes it a clock-time job, interval_seconds an interval job; neither keeps its kind.
                LocalTime: arguments.At, Weekdays: arguments.Days, CalendarSet: arguments.At is not null || arguments.IntervalSeconds is not null,
                DeliverToOrigin: arguments.Deliver),
            now,
            cancellationToken,
            context.AgentId);
        if (updated.Status != CronMutationStatus.Succeeded)
            return Failure(MutationError(updated.Status));
        context.CronJobWakeSignal?.Signal();
        return Success("updated", updated.Job!);

        static CronToolExecutionResult Success(string status, CronJobRecord job, string? note = null) => new(
            ToolResultNote.Append(JsonSerializer.Serialize(new
            {
                status,
                job = CronJobProviderPayload(job, fullPrompt: true)
            }, ModelInputJson.EscapedWithoutNulls), note),
            true,
            null);

        static CronToolExecutionResult Failure(string error) => new(
            JsonSerializer.Serialize(new { error }),
            false,
            error);

        static string? FirstRunError(DateTime? firstRunAt, DateTime utcNow) => firstRunAt is not { } first ? null
            : first <= utcNow ? $"first_run_at must be in the future; {YieldUntilTool.Now(utcNow)}."
            : first > utcNow.AddSeconds(CronSchedule.MaximumIntervalSeconds) ? "first_run_at must be within 365 days."
            : null;

        static string MutationError(CronMutationStatus status) => status switch
        {
            CronMutationStatus.NotFound => CronJobNotFoundError,
            CronMutationStatus.Active =>
                "A scheduled job cannot be changed while its run is queued or active; deletion also requires delegated and background processes to settle. Wait or inspect execution status before retrying.",
            CronMutationStatus.Conflict =>
                "The scheduled job changed since it was listed; call cron_list with this job_id to read its current " +
                "definition and revision, then decide whether the change is still needed.",
            CronMutationStatus.Unavailable =>
                "Browser cleanup is unavailable or unconfirmed. The scheduled job was retained; recover the execution runtime before retrying removal.",
            _ => "Scheduled job mutation failed."
        };
    }

    internal static ExecTool.ExecResult InteractiveAuditResult(InteractiveResult result) =>
        result.Status switch
        {
            "running" or "succeeded" or "terminated" =>
                new("succeeded", result.Output, "", result.ExitCode, null),
            "failed" when result.ExitCode is not null and not 0 =>
                new("failed", result.Output, "", result.ExitCode, null),
            "timed_out" =>
                new("timed_out", result.Output, "", null, result.Error),
            "execution_failed" or "output_limit_exceeded" =>
                new("execution_failed", result.Output, "", null,
                    result.Error ?? "Interactive execution failed."),
            _ => new("execution_failed", result.Output, "", null,
                "Interactive execution returned an invalid terminal state.")
        };

    private static async Task<bool> TryPersistCancelledToolAsync(
        ToolExecutionContext context,
        Guid executionId,
        string error)
    {
        try
        {
            using var persistenceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await PersistStructuredToolCompletedAsync(
                context.ConnectionString,
                context.Claim,
                executionId,
                MalformedToolResultContent(error),
                "execution_failed",
                error,
                persistenceTimeout.Token);
            context.DeltaBroadcaster?.NotifyDurableStateChanged(
                context.Claim.OwnerUserId, context.Claim.ConversationId);
            return true;
        }
        catch (Exception exception)
        {
            // Owner cancellation may already have made the run/tool terminal. Preserve the
            // original cancellation; startup/run recovery remains the fallback for a live row.
            // The discarded failure is kept for diagnosis, never in place of the cancellation.
            try
            {
                if (context.Logger is { } logger && logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(exception,
                        "Cancelled tool {ToolExecutionId} of run {RunId}: its cancellation receipt was not recorded",
                        executionId, context.Claim.Id);
            }
            catch (Exception loggingFailure) when (loggingFailure is not OutOfMemoryException)
            {
                // A failing log sink must not replace the owned cancellation either, so this
                // diagnostic is best effort by contract (as the caller's media warning is).
            }
            return false;
        }
    }

    private static HarnessMessage ToolResultMessage(
        string providerCallId,
        string content) =>
        HarnessMessage.ToolResult(providerCallId, content);

    /// <summary>
    /// What the model does after its owner's execution environment refused work (OwnerRuntimeCoordinator): whether a
    /// retry can help, and who acts when it cannot. The refusal text itself is the one the web shows the user.
    /// </summary>
    internal static string RuntimeUnavailableNextStep(string code) => code switch
    {
        OwnerRuntimeUnavailableException.Quarantined =>
            "Do not retry: commands, the browser and background jobs stay unavailable until the earlier execution environment " +
            "is proved stopped. Harness keeps trying by itself. Tell the user; if it lasts, an Administrator must open the " +
            "Runtime inspector (System status) and remove the Pod that will not stop.",
        OwnerRuntimeUnavailableException.Capacity =>
            "Temporary: every slot is busy. Continue with work that needs no command, or try once more later; do not loop.",
        OwnerRuntimeUnavailableException.AccountInactive =>
            "Do not retry: this account is disabled. Tell the user an Administrator must enable it.",
        OwnerRuntimeUnavailableException.NoRuntime =>
            "Do not retry: this installation runs no commands. Tell the user.",
        OwnerRuntimeUnavailableException.Stopped =>
            "The environment was stopped while idle; calling the tool again starts it.",
        _ =>
            "Try once more. If it fails again, stop and tell the user an Administrator must check the execution environment " +
            "(Runtime inspector under System status, and the execution Pod's events)."
    };

    // Model-facing JSON: keep quotes and Unicode in corrective text readable.
    private static string MalformedToolResultContent(string error) =>
        ModelInputJson.Serialize(new
        {
            error = Bound(error, ExecTool.MaxErrorLength)
        });

    private static void EnsureProviderToolResultBound(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaxProviderResponseBytes)
            throw new InvalidOperationException("Tool result exceeded the 1 MiB payload limit and was not delivered. Ask for less: a narrower path, range, filter or page.");
    }

    private static string RequireNativeProviderId(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Length > HarnessProviderLimits.MaxNativeIdLength)
            throw new InvalidOperationException($"Provider returned an invalid native {label} ID.");
        return value;
    }

    private static async Task ClearProviderContinuationAsync(
        string connectionString,
        RunClaim claim,
        string expectedContinuationId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE execution_scopes
            SET provider_continuation_id = NULL,
                provider_continuation_fingerprint = NULL
            WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run_id)
              AND conversation_id = @conversation_id AND owner_user_id = @owner_user_id
              AND provider_continuation_id = @expected_continuation_id
              AND EXISTS (
                  SELECT 1 FROM runs
                  WHERE id = @run_id AND owner_user_id = @owner_user_id
                    AND conversation_id = @conversation_id AND status = 'running');
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        AddActiveRunParameters(command, claim);
        command.Parameters.AddWithValue("expected_continuation_id", expectedContinuationId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException(
                "Stale provider continuation could not be cleared for the active run.");
    }

    private static async Task PersistInlineSuccessAsync(
        string connectionString,
        RunClaim claim,
        string? continuationId,
        string? nativeTurnId,
        int firstOutputRunSequence,
        string? reasoningContent,
        string assistantContent,
        IReadOnlyList<HarnessOutputItem>? orderedOutput,
        string? continuationFingerprint,
        string expectedAgentSystemPrompt,
        Guid? pendingQuestionExecutionId,
        CancellationToken cancellationToken,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal,
        bool finalReply,
        Guid[] unseenRuns)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (continuationId is not null)
        {
            // NO KEY: this fences writers of these rows and their deletion, and has no quarrel with a foreign-key check.
            // FOR UPDATE here conflicted with the context injection capture still in flight for this run's last tool:
            // its insert checks the conversation and then the run, while this locks the run and then the conversation,
            // so the two deadlocked and the finished run failed with 40P01.
            await using var command = new NpgsqlCommand("""
            SELECT CASE WHEN scope.provider_continuation_fork_turn_id IS NULL THEN scope.provider_continuation_id END, a.system_prompt
            FROM runs r
            INNER JOIN conversations c
              ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
            INNER JOIN agents a
              ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            INNER JOIN execution_scopes scope ON scope.id=r.execution_scope_id
            WHERE r.id = @run_id AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id AND r.status = 'running'
            FOR NO KEY UPDATE OF r, c, a, scope;
            """, connection, transaction);
            AddActiveRunParameters(command, claim);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException(
                    "Provider run was no longer active while saving its native IDs.");
            var existingThreadId = reader.IsDBNull(0) ? null : reader.GetString(0);
            if (existingThreadId is not null
                && !string.Equals(existingThreadId, continuationId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Provider continuation ID did not match the conversation's durable state.");
            // The turn ran on the agent prompt it was given. Project-level overlay changes
            // (upstream, language packs, project name) and the run-snapshotted MCP and
            // multi-user blocks do not fail it; the next run's continuation fingerprint
            // sees the new overlay and starts a fresh native thread.
            if (!string.Equals(reader.GetString(1), expectedAgentSystemPrompt, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Agent system prompt changed while the native provider turn was running.");
        }

        if (continuationId is not null && nativeTurnId is not null)
        {
            await using var command = new NpgsqlCommand("""
            UPDATE execution_scopes c
            SET provider_continuation_id = @thread_id,
                provider_continuation_fingerprint = @continuation_fingerprint
            FROM runs r
            WHERE r.id = @run_id AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id AND r.status = 'running'
              AND c.id = r.execution_scope_id AND c.owner_user_id = r.owner_user_id
              AND (c.provider_continuation_id IS NULL
                   OR c.provider_continuation_id = @thread_id OR c.provider_continuation_fork_turn_id IS NOT NULL);

            -- The runs whose messages this turn brought into the thread (NativeThreads.UnseenAsync).
            WITH brought AS (
                UPDATE runs SET provider_continuation_id = @thread_id, provider_native_turn_id = @turn_id
                WHERE owner_user_id = @owner_user_id AND conversation_id = @conversation_id AND id = ANY(@unseen_runs)
            )
            UPDATE runs
            SET provider_continuation_id = @thread_id,
                provider_native_turn_id = @turn_id
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running'
              ;
            """, connection, transaction);
            AddActiveRunParameters(command, claim);
            command.Parameters.AddWithValue("unseen_runs", unseenRuns);
            command.Parameters.AddWithValue("thread_id", continuationId);
            command.Parameters.AddWithValue("turn_id", nativeTurnId);
            command.Parameters.AddWithValue("continuation_fingerprint",
                continuationFingerprint ?? throw new InvalidOperationException(
                    "Native continuation fingerprint was unavailable."));
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 2)
                throw new InvalidOperationException(
                    "Provider native IDs could not be saved for the active run.");
        }

        var runSequence = firstOutputRunSequence;
        int? lastAssistantSequence = null;
        if (orderedOutput is not null)
        {
            foreach (var item in orderedOutput.Where(item =>
                         !string.IsNullOrWhiteSpace(item.Content)))
            {
                if (!item.Reasoning) lastAssistantSequence = runSequence;
                await InsertNativeOutputAsync(
                    connection, transaction, claim, runSequence++, item.Content,
                    item.Reasoning, cancellationToken);
            }
        }
        else if (!string.IsNullOrWhiteSpace(reasoningContent))
        {
            await InsertNativeOutputAsync(
                connection, transaction, claim, runSequence++, reasoningContent,
                reasoning: true, cancellationToken);
        }
        if (orderedOutput is null)
        {
            lastAssistantSequence = runSequence;
            await InsertNativeOutputAsync(
                connection, transaction, claim, runSequence, assistantContent,
                reasoning: false, cancellationToken);
        }

        if (lastAssistantSequence is int usageSequence)
            await CaptureAssistantUsageAsync(connection, transaction, claim, usageSequence, cancellationToken);

        if (pendingQuestionExecutionId is { } asked)
            await PendingUserQuestionStore.AddAsync(connection, transaction, claim, asked, cancellationToken);

        await using (var command = new NpgsqlCommand("""
            UPDATE runs SET status = 'succeeded',
                completed_at = GREATEST(clock_timestamp(), started_at), error = NULL
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """, connection, transaction))
        {
            AddActiveRunParameters(command, claim);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Provider run was no longer active while completing it.");
        }
        if (finalReply) await ConversationGoals.FinishTurnAsync(connection, transaction, claim, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        voiceOutboxWakeSignal?.RunCommitted();
    }

    // A completed provider call supplies a cumulative boundary; intermediate inline
    // output and partial failures do not. Never bridge an unknown previous boundary.
    internal static async Task CaptureAssistantUsageAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, RunClaim claim,
        int runSequence, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE messages m
            SET cumulative_completion_tokens = r.completion_tokens,
                completion_tokens = r.completion_tokens - CASE
                    WHEN previous.id IS NULL THEN 0 ELSE previous.cumulative_completion_tokens END
            FROM runs r
            LEFT JOIN LATERAL (
                SELECT p.id, p.cumulative_completion_tokens
                FROM messages p
                WHERE p.run_id = r.id AND p.role = 'assistant' AND p.run_sequence < @sequence
                ORDER BY p.run_sequence DESC LIMIT 1
            ) previous ON TRUE
            WHERE r.id = @run_id AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id AND r.status = 'running'
              AND m.run_id = r.id AND m.run_sequence = @sequence AND m.role = 'assistant';
            """, connection, transaction);
        AddActiveRunParameters(command, claim);
        command.Parameters.AddWithValue("sequence", runSequence);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Assistant usage boundary could not be saved for the active run.");
    }

    // One reasoning or assistant message of a running run (or of one that was just stopped); an assistant message takes the
    // files the run's earlier tools prepared for it.
    internal static async Task<Guid> InsertNativeOutputAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RunClaim claim,
        int runSequence,
        string content,
        bool reasoning,
        CancellationToken cancellationToken,
        Guid? storedOutputId = null,
        bool stopped = false)
    {
        var sql = reasoning
            ? """
              INSERT INTO reasoning_messages (
                  id, owner_user_id, conversation_id, run_id, run_sequence, content)
              SELECT @id, owner_user_id, conversation_id, id, @run_sequence, @content
              FROM runs WHERE id = @run_id AND owner_user_id = @owner_user_id
                AND conversation_id = @conversation_id AND status = @status;
              """
            : """
              INSERT INTO messages (
                  id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
              SELECT @id, owner_user_id, conversation_id, id, @run_sequence, 'assistant', @content
              FROM runs WHERE id = @run_id AND owner_user_id = @owner_user_id
                AND conversation_id = @conversation_id AND status = @status;
              """;
        var outputId = storedOutputId ?? Guid.NewGuid();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", outputId);
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("status", stopped ? "cancelled" : "running");
        AddActiveRunParameters(command, claim);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Run was no longer active while saving provider output.");
        if (!reasoning)
            await AttachPendingAssistantFilesAsync(
                connection, transaction, claim, outputId, runSequence,
                cancellationToken);
        return outputId;
    }

    internal static int CalculateProviderStreamByteLimit(int maxCompletionTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCompletionTokens);
        var calculated = MaxProviderResponseBytes
            + (long)maxCompletionTokens * ProviderStreamBytesPerCompletionToken;
        return (int)Math.Min(calculated, MaxProviderStreamBytes);
    }

    private static async Task<bool> GuidanceSystemRoleAsync(ProviderConfig provider, RuntimeContextStatusService? status,
        IProviderRuntimeSystemMessageCapability? capability, CancellationToken token)
    {
        if (status is null || capability is null) return false;
        try { return await status.IsSupportedAsync(provider, capability, token); }
        catch (Exception error) when (ProviderCapabilityFailures.IsExpected(error, token)) { return false; }
    }

    private static async Task ReleaseSkillsAsync(SkillContextSession session, ILogger<RunWorker>? logger, Guid runId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await session.ReleaseAsync(deadline.Token); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            // Run settlement/restart recovery also ends protection if storage is unavailable.
            if (logger?.IsEnabled(LogLevel.Warning) == true) logger.LogWarning("Skill dispatch protection will reconcile with run settlement for {RunId}", runId);
        }
    }

    private static Task AcceptSkillsAsync(SkillContextSession session, ILogger<RunWorker>? logger,
        Guid runId, CancellationToken token) =>
        SkillAuxiliaryAsync(session.AcceptAsync, logger, runId, token);

    private static async Task SkillAuxiliaryAsync(Func<CancellationToken, Task> operation, ILogger<RunWorker>? logger,
        Guid runId, CancellationToken parent)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(parent);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { await operation(deadline.Token); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException
            || exception is OperationCanceledException && !parent.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            // The input may already be accepted. Do not discard model output or
            // retry the input over an auxiliary receipt failure.
            if (logger?.IsEnabled(LogLevel.Warning) == true) logger.LogWarning("Skill receipt remains unconfirmed for run {RunId}", runId);
        }
    }

    private static async Task<List<HarnessMessage>> PrepareSkillsAsync(SkillContextSession session,
        List<HarnessMessage> messages, ILogger<RunWorker>? logger,
        Guid runId, CancellationToken token, bool atBoundary = false, bool systemRole = false, bool nativeInputOnly = false)
    {
        try { return await session.PrepareAsync(messages, token, atBoundary, systemRole, nativeInputOnly); }
        catch (SkillSelectionUnavailableException exception)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true) logger.LogWarning("Skill selection unavailable for run {RunId}; retained guidance preserved", runId);
            return exception.Messages;
        }
    }

    internal static void DropOptionalSkillsForTransport(List<HarnessMessage> messages,
        int maximumBytes = HarnessProviderLimits.MaxConversationContextContentBytes,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve)
    {
        // Provider projection may join either guidance type with two bytes.
        long ProjectedBytes() => (long)HarnessTranscript.MeasureUtf8(messages, replayPolicy)
            + 2L * messages.Count(message => message.Kind is HarnessMessageKind.SkillGuidance or HarnessMessageKind.Guidance);
        while (ProjectedBytes() > maximumBytes && SkillForms.GiveWay(messages)) { }
    }

    internal static async Task<PreparedPrompt> PreparePromptAsync(
        ProviderConfig provider,
        List<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        IProviderPromptMetricsCapability promptMetrics,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor,
        RuntimeContextStatusService? runtimeContextStatusService,
        IProviderRuntimeSystemMessageCapability? providerRuntimeSystemMessage,
        CancellationToken cancellationToken,
        string? reasoningEffort = null,
        Action<int, int, int>? recordMeasurement = null,
        Func<IReadOnlyList<HarnessMessage>, ContextRequestMeasurement, Task<PreparedPrompt?>>? maintainContext = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Unknown,
        Func<List<HarnessMessage>, CancellationToken, Task>? prepareReasoning = null,
        RuntimeStatusSink? statusSink = null,
        RunPromptBounds? bounds = null)
    {
        HarnessReasoningReplay.ProjectMessages(messages, replayPolicy);
        DropOptionalSkillsForTransport(messages, replayPolicy: replayPolicy);
        var pressureMessages = messages.Where(message => !message.OptionalSkill).ToList();
        // Transport safety net only: the conversation text bound is sized so the
        // exact token trigger below binds first at realistic bytes per token.
        if (maintainContext is not null
            && await maintainContext(pressureMessages, new ContextRequestMeasurement(0, default,
                HarnessTranscript.MeasureUtf8(pressureMessages, replayPolicy), HarnessProviderLimits.MaxConversationContextContentBytes,
                "utf8_bytes", null, false)) is { } transportCompacted)
            return transportCompacted;
        EnsureContextContentBudget(messages, replayPolicy);
        var contextMaximum = await ReadContextMaximumAsync(promptMetrics, provider, cancellationToken);
        var reservedHeadroom = (await (runtimeSettingsAccessor
                ?? throw new InvalidOperationException("Runtime settings are unavailable."))
            .GetAsync(cancellationToken)).ReservedCompletionTokens;
        var measurementOptions = new HarnessPromptMeasurementOptions(reasoningEffort);
        DropOptionalSkillsForTransport(messages, replayPolicy: replayPolicy);
        // Status is always a recorded frame at its run's input; there is no
        // unrecorded form. A run whose input already carries its frame in this
        // window (reload, checkpoint, restart) reuses it: no new text or counts.
        var statusDue = runtimeContextStatusService is not null
            && providerRuntimeSystemMessage is not null
            && !(statusSink ?? throw new InvalidOperationException(
                "Runtime status requires its run's frame recorder.")).Recorded;
        var skillAllowance = Math.Min(4096, contextMaximum * 8L / 100);
        // Skills the person attached go whole within a quarter of the context, else as cards that skill_lookup reads. Where
        // that tool is switched off, they take whatever room there is.
        var readable = bounds?.Offers(SkillLookupTool.Name) != false;
        var attachedAllowance = readable ? contextMaximum / 4 : contextMaximum;
        // With plenty of room nothing below can drop guidance, compact or refuse the prompt, so it needs no count of its own:
        // the status joins with an estimate, and the only count is of the prompt that is sent.
        var roomy = bounds is not null && bounds.HasRoom(messages, contextMaximum, reservedHeadroom)
            && SkillForms.FitsUncounted(messages, skillAllowance, attachedAllowance)
            && (!statusDue || await AddStatusAsync(null));
        // The provider reports the size of what is sent with its reply, and that then is the count.
        if (roomy && bounds!.SendsUncounted(messages, contextMaximum, reservedHeadroom) is { } most)
        {
            if (prepareReasoning is not null) await prepareReasoning(messages, cancellationToken);
            return new PreparedPrompt(messages, CalculateCompletionAdmission(contextMaximum, most, reservedHeadroom));
        }
        int? maintenanceTokens = null;
        long? baseTokens = null;
        if (!roomy && messages.Any(message => message.OptionalSkill))
        {
            // Before the prompt's own count, so that the last one is of what is sent.
            baseTokens = await CountPromptAsync(messages.Where(message => message.Kind != HarnessMessageKind.SkillGuidance).ToList());
            // Reuse this count only when its projection is also the exact
            // maintenance base, which keeps already delivered skills.
            if (maintainContext is not null)
                maintenanceTokens = messages.Any(message => message.Kind == HarnessMessageKind.SkillGuidance && !message.OptionalSkill)
                    ? await CountPromptAsync(messages.Where(message => !message.OptionalSkill).ToList()) : (int)baseTokens;
        }
        var promptTokenCount = await CountPromptAsync(messages);
        while (baseTokens is { } withoutGuidance && SkillForms.GiveWay(messages, promptTokenCount - withoutGuidance,
            skillAllowance, attachedAllowance, noRoom: (long)promptTokenCount + reservedHeadroom >= contextMaximum,
            underPressure: readable && bounds?.UnderPressure(promptTokenCount, contextMaximum, reservedHeadroom) == true))
            promptTokenCount = await CountPromptAsync(messages);
        contextMaximum = await ReadContextMaximumAsync(promptMetrics, provider, cancellationToken);
        var maintenanceMessages = messages;
        if (maintenanceTokens is not null && messages.Any(message => message.OptionalSkill))
            maintenanceMessages = messages.Where(message => !message.OptionalSkill).ToList();
        else maintenanceTokens = promptTokenCount;
        if (maintainContext is not null
            && await maintainContext(maintenanceMessages, new ContextRequestMeasurement(0, default,
                maintenanceTokens.Value, contextMaximum, "tokens", reservedHeadroom, true)) is { } compacted)
            return compacted;
        var maxCompletionTokens = CalculateCompletionAdmission(
            contextMaximum, promptTokenCount, reservedHeadroom);
        if (!roomy && statusDue && await AddStatusAsync(promptTokenCount))
            maxCompletionTokens = CalculateCompletionAdmission(contextMaximum, promptTokenCount, reservedHeadroom);

        bounds?.Sends(messages, promptTokenCount, contextMaximum);
        recordMeasurement?.Invoke(promptTokenCount, contextMaximum, reservedHeadroom);
        return new PreparedPrompt(messages, maxCompletionTokens);

        async Task<int> CountPromptAsync(IReadOnlyList<HarnessMessage> input)
        {
            var prepared = input as List<HarnessMessage> ?? input.ToList();
            if (prepareReasoning is not null) await prepareReasoning(prepared, cancellationToken);
            return ProviderResultContract.ValidatePromptTokenCount(await promptMetrics.CountPromptTokensAsync(
                provider, prepared, toolChoice, HarnessToolCatalog.All, measurementOptions, cancellationToken));
        }

        // Puts the run's status into messages. counted: the exact size of the prompt without it, which then is counted again with
        // it; null: the prompt has plenty of room and was not counted. False when it was not added.
        async Task<bool> AddStatusAsync(int? counted)
        {
            var useSystemRole = await runtimeContextStatusService!.IsSupportedAsync(
                provider, providerRuntimeSystemMessage!, cancellationToken);
            if ((counted ?? bounds!.Estimate(messages)) is not { } promptTokens) return false;
            var status = await runtimeContextStatusService.CreateAsync(
                statusSink!.OwnerUserId, promptTokens, contextMaximum, cancellationToken,
                providerRuntimeSystemMessage!.RuntimeSystemMessageTools, statusSink.MultiUserChannel, estimated: counted is null,
                promptDay: statusSink.DatesPrompt ? messages[0].ContextDay : null);
            // A lead's main goal stands before its ledger, which comes with the team's lines and leaves it the room.
            var mainGoal = statusSink.Ledger?.LeadGoal(messages);
            if (mainGoal is not null) status = RuntimeContextStatusService.WithTeam(status, mainGoal);
            var team = await statusSink.ReadTeamAsync(statusSink.Ledger?.Reserved(mainGoal) ?? 0, cancellationToken);
            if (team is not null) status = RuntimeContextStatusService.WithTeam(status, team.Lines);
            if (statusSink.ScheduleLine is { } schedule) status = RuntimeContextStatusService.WithTeam(status, schedule);
            if (statusSink.McpLine is { } mcpChange) status = RuntimeContextStatusService.WithTeam(status, mcpChange);
            if (statusSink.QuestionLine is { } openQuestions) status = RuntimeContextStatusService.WithTeam(status, openQuestions);
            if (statusSink.BranchLine is { } branched) status = RuntimeContextStatusService.WithTeam(status, branched);
            // Last, so nearest to the user's message, and in the room that is left: a status beyond its bound fails the turn.
            var ledgerLines = statusSink.Ledger?.Lines(messages, RuntimeStatusFrames.MaximumContentLength - status.Length - 1);
            if (ledgerLines is { } ofLedger) status = RuntimeContextStatusService.WithTeam(status, ofLedger.Lines);
            if (!RuntimeStatusFrames.TryProject(
                    messages, status, useSystemRole, statusSink.AnchorMessageId, out var projected, replayPolicy)) return false;
            var projectedTokens = counted is null ? (int?)null : await CountPromptAsync(projected);
            if (projectedTokens is { } withStatus
                    ? (long)contextMaximum - withStatus - reservedHeadroom < 1
                    : !bounds!.HasRoom(projected, contextMaximum, reservedHeadroom)) return false;
            // Record before sending, so later rebuilds render exactly what was
            // admitted. Lost run authority sends no status; admission then rejects.
            if (!await statusSink.TryRecordAsync(useSystemRole, status, cancellationToken)) return false;
            // Its board digest is now part of the run's recorded input: those posts are read.
            if (team is not null) await statusSink.RecordTeamAsync(team, cancellationToken);
            if (ledgerLines?.Told is { } replaced) await statusSink.RecordReplacedGoalAsync(replaced, cancellationToken);
            messages = projected;
            if (projectedTokens is { } tokens) promptTokenCount = tokens;
            return true;
        }
    }

    internal static async Task<int> ReadContextMaximumAsync(IProviderPromptMetricsCapability metrics, ProviderConfig provider,
        CancellationToken cancellationToken) =>
        ProviderResultContract.Validate(await metrics.GetOrchestrationMetadataAsync(provider, cancellationToken)).Capability.ContextMaximum
            ?? throw new ProviderContextUnavailableException("Provider context metadata was unavailable.");

    // Admission is null for a note that joins a prompt before its count.
    private readonly record struct NotedToolResult(int Index, HarnessMessage Message, NotedAdmission? Admission);
    private readonly record struct NotedAdmission(int PromptTokens, int MaximumTokens, int ReservedTokens, int MaxCompletionTokens);

    // Whether a note of any size can join this prompt without a count of its own. A provider that cannot be asked is met, and
    // handled, by the request's admission.
    private static async Task<bool> HasRoomForNoteAsync(IReadOnlyList<HarnessMessage> messages, RunPromptBounds bounds,
        IProviderPromptMetricsCapability metrics, ProviderConfig provider, IRuntimeSettingsAccessor? settings, CancellationToken cancellationToken)
    {
        if (settings is null) return false;
        try
        {
            return bounds.HasRoom(messages, await ReadContextMaximumAsync(metrics, provider, cancellationToken),
                (await settings.GetAsync(cancellationToken)).ReservedCompletionTokens, ToolResultNotes.MaximumRenderedBytes);
        }
        catch (Exception error) when (IsProviderReadFailure(error, cancellationToken)) { return false; }
    }

    private static bool IsProviderReadFailure(Exception error, CancellationToken cancellationToken) =>
        error is ProviderUnavailableException or ProviderContextUnavailableException
            or ProviderProtocolException or HttpRequestException or IOException or TimeoutException
        || error is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private static async Task<NotedToolResult?> TryProjectToolNoteAsync(
        IReadOnlyList<HarnessMessage> messages, Guid toolExecutionId, ToolResultNoteKind kind, string note, ProviderConfig provider,
        IProviderPromptMetricsCapability metrics, IReadOnlyList<HarnessToolDefinition> tools,
        IRuntimeSettingsAccessor? settings, string? reasoningEffort,
        ProviderReasoningReplayPolicy replayPolicy, int? admittedCompletionTokens, CancellationToken cancellationToken)
    {
        if (settings is null) return null;
        var index = -1;
        for (var candidate = messages.Count - 1; candidate >= 0; candidate--)
            if (messages[candidate].Kind == HarnessMessageKind.ToolResult && messages[candidate].SourceMessageId == toolExecutionId)
            {
                index = candidate;
                break;
            }
        if (index < 0 || messages[index].Content is not { } original) return null;
        var noted = ToolResultNotes.Render(original, kind, note);
        if (ReferenceEquals(original, noted)) return null;
        var projected = messages.ToArray();
        projected[index] = messages[index].WithContent(noted);
        if (HarnessTranscript.MeasureUtf8(projected, replayPolicy) > HarnessProviderLimits.MaxConversationContextContentBytes)
            return null;
        if (admittedCompletionTokens is not { } admitted) return new(index, projected[index], null);

        // Optional telemetry may never cause context compaction, exhaust the
        // provider budget, or turn a healthy base prompt into a provider outage.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var maximum = await ReadContextMaximumAsync(metrics, provider, deadline.Token);
            var count = ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPromptTokensAsync(
                provider, projected, HarnessToolChoice.Auto, tools,
                new HarnessPromptMeasurementOptions(reasoningEffort), deadline.Token));
            var reserved = (await settings.GetAsync(deadline.Token)).ReservedCompletionTokens;
            var available = (long)maximum - count - reserved;
            return available < 1 ? null
                : new(index, projected[index], new(count, maximum, reserved, (int)Math.Min(admitted, available)));
        }
        catch (Exception error) when (IsProviderReadFailure(error, cancellationToken))
        {
            return null;
        }
    }

    private static async Task<int> CalculateCompletionAdmissionAsync(
        ProviderConfig provider,
        List<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        IProviderPromptMetricsCapability promptMetrics,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor,
        CancellationToken cancellationToken,
        string? reasoningEffort = null,
        Action<int, int, int>? recordMeasurement = null,
        Func<IReadOnlyList<HarnessMessage>, ContextRequestMeasurement, Task<PreparedPrompt?>>? maintainContext = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Unknown,
        Func<List<HarnessMessage>, CancellationToken, Task>? prepareReasoning = null,
        RunPromptBounds? bounds = null)
    {
        HarnessReasoningReplay.ProjectMessages(messages, replayPolicy);
        if (maintainContext is not null
            && await maintainContext(messages, new ContextRequestMeasurement(0, default,
                HarnessTranscript.MeasureUtf8(messages, replayPolicy), HarnessProviderLimits.MaxConversationContextContentBytes,
                "utf8_bytes", null, false)) is { } transportCompacted)
            return transportCompacted.MaxCompletionTokens;
        EnsureContextContentBudget(messages, replayPolicy);
        var measurementOptions = new HarnessPromptMeasurementOptions(reasoningEffort);
        async Task<int> CountPromptAsync(IReadOnlyList<HarnessMessage> input)
        {
            var prepared = input as List<HarnessMessage> ?? input.ToList();
            if (prepareReasoning is not null) await prepareReasoning(prepared, cancellationToken);
            return await promptMetrics.CountPromptTokensAsync(
                provider, prepared, toolChoice, HarnessToolCatalog.All, measurementOptions, cancellationToken);
        }
        var reservedHeadroom = (await (runtimeSettingsAccessor
                ?? throw new InvalidOperationException("Runtime settings are unavailable."))
            .GetAsync(cancellationToken)).ReservedCompletionTokens;
        // With plenty of room nothing below compacts or refuses the prompt, and the provider reports its size with the reply.
        if (bounds is not null && await ReadContextMaximumAsync(promptMetrics, provider, cancellationToken) is var maximum
            && bounds.SendsUncounted(messages, maximum, reservedHeadroom) is { } most)
        {
            if (prepareReasoning is not null) await prepareReasoning(messages, cancellationToken);
            return CalculateCompletionAdmission(maximum, most, reservedHeadroom);
        }
        var maintenanceMessages = messages;
        int? maintenanceTokens = null;
        if (maintainContext is not null && messages.Any(message => message.OptionalSkill)
            && bounds?.HasRoom(messages, await ReadContextMaximumAsync(promptMetrics, provider, cancellationToken), reservedHeadroom) != true)
        {
            // Before the prompt's own count, so that the last one is of what is sent.
            maintenanceMessages = messages.Where(message => !message.OptionalSkill).ToList();
            maintenanceTokens = ProviderResultContract.ValidatePromptTokenCount(
                await CountPromptAsync(maintenanceMessages));
        }
        var promptTokenCount = ProviderResultContract.ValidatePromptTokenCount(
            await CountPromptAsync(messages));
        // After the count, whose reply can name a newer window than the metadata read before it.
        var contextMaximum = await ReadContextMaximumAsync(promptMetrics, provider, cancellationToken);
        if (maintainContext is not null
            && await maintainContext(maintenanceMessages, new ContextRequestMeasurement(0, default,
                maintenanceTokens ?? promptTokenCount, contextMaximum, "tokens", reservedHeadroom, true)) is { } compacted)
            return compacted.MaxCompletionTokens;
        bounds?.Sends(messages, promptTokenCount, contextMaximum);
        var admitted = CalculateCompletionAdmission(contextMaximum, promptTokenCount, reservedHeadroom);
        recordMeasurement?.Invoke(promptTokenCount, contextMaximum, reservedHeadroom);
        return admitted;
    }

    private static void EnsureContextContentBudget(IReadOnlyList<HarnessMessage> messages,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve)
    {
        var bytes = 0;
        var boundary = HarnessReasoningReplay.LastUserBoundary(messages);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Content is not null) HarnessTranscript.AddContextContentBytes(ref bytes, message.Content);
            if (!HarnessReasoningReplay.Includes(messages, index, replayPolicy, boundary)) continue;
            var reasoningBytes = message.ReasoningSource?.Utf8Bytes
                ?? (message.ReasoningContent is null ? 0 : Encoding.UTF8.GetByteCount(message.ReasoningContent));
            if (reasoningBytes > HarnessProviderLimits.MaxConversationContextContentBytes - bytes)
                throw new ProviderProtocolException("Provider context exceeded the aggregate UTF-8 content limit.");
            bytes += reasoningBytes;
        }
    }

    internal static int CalculateCompletionAdmission(
        int contextMaximum,
        int promptTokens,
        int reservedHeadroomTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        ArgumentOutOfRangeException.ThrowIfNegative(promptTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(reservedHeadroomTokens);
        var available = (long)contextMaximum - promptTokens - reservedHeadroomTokens;
        if (available < 1)
            throw new InvalidOperationException(
                $"Provider prompt requires {promptTokens} tokens in a {contextMaximum}-token context; " +
                $"{reservedHeadroomTokens} context tokens are reserved as headroom.");
        return checked((int)available);
    }

    private const string InterruptedRunRecoveryNotice =
        "[Harness run interrupted]\nHarness stopped or restarted before this turn finished. " +
        "Inspect recorded tool outcomes and current state before continuing the latest user request. " +
        "An interrupted tool may already have had side effects; do not blindly repeat it. " +
        "Do not resume work the user cancelled or superseded.\nInterrupted run: ";

    internal static readonly string EnvironmentLossRecoveryNotice =
        "[Harness run interrupted]\nHarness lost contact with the execution environment while a command was running, so that " +
        "command's outcome is unknown and it was not run again. A common cause is running out of memory: the environment's " +
        $"{OwnerPodTemplate.ExecutionMemoryLimit} limit is shared by every command running at once, background jobs included, and " +
        "exceeding it ends all of them. If the environment restarted, every process in it ended and /tmp and /dev/shm were " +
        "cleared; workspace files remain. Inspect recorded tool outcomes and current state before continuing the latest user " +
        "request. Do not blindly repeat an interrupted command, and do not run memory-heavy commands at the same time. " +
        "Do not resume work the user cancelled or superseded.\nInterrupted run: ";

    /// <summary>Whether a failed run queues a turn that continues it (a <c>runtime</c> wake).</summary>
    internal enum RunResume
    {
        None,
        /// <summary>The server stopped under it.</summary>
        AfterInterruption,
        /// <summary>Its execution environment was lost. A recovery turn may continue again after recorded progress and a distinct interruption.</summary>
        AfterEnvironmentLoss
    }

    internal static async Task MarkFailedAsync(
        string connectionString,
        Guid ownerUserId,
        Guid runId,
        string error,
        CancellationToken cancellationToken = default,
        AssistantDeltaBroadcaster? deltaBroadcaster = null,
        RunResume resume = RunResume.None,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal = null)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, requested_at)),
                error = CASE
                    WHEN status = 'pending' THEN 'Run failed before this tool began.'
                    WHEN position('__' in COALESCE(provider_tool_name, '')) > 0 THEN @mcp_failed
                    ELSE @interrupted_tool
                END,
                provider_result_content = CASE
                    WHEN provider_turn_id IS NULL THEN provider_result_content
                    ELSE jsonb_build_object('error', CASE
                        WHEN status = 'pending' THEN 'Run failed before this tool began.'
                        WHEN position('__' in COALESCE(provider_tool_name, '')) > 0 THEN @mcp_failed
                        ELSE @interrupted_tool
                    END)::text
                END
            WHERE run_id = @id AND owner_user_id = @owner AND status IN ('pending', 'running')
              AND EXISTS (SELECT 1 FROM runs WHERE runs.id = @id AND runs.owner_user_id = @owner AND runs.status = 'running');

            WITH RECURSIVE disposition AS (
                SELECT EXISTS (
                    SELECT 1 FROM cron_job_runs
                    WHERE run_id=@id AND cancellation_requested_at IS NOT NULL
                ) AS cancelled
            ), failed AS (
                UPDATE runs
                SET status = CASE WHEN disposition.cancelled THEN 'cancelled' ELSE 'failed' END,
                    completed_at = GREATEST(clock_timestamp(), started_at),
                    error = CASE WHEN disposition.cancelled THEN NULL ELSE @error END
                FROM disposition
                WHERE id = @id AND owner_user_id = @owner AND status = 'running'
                RETURNING id, owner_user_id, conversation_id, channel_origin_event_id, status,
                          execution_scope_id, autonomous_epoch,
                          provider_continuation_id IS NOT NULL AND provider_native_turn_id IS NULL AS native_turn_open
            ), recovery_chain (id, owner_user_id, conversation_id, execution_scope_id, autonomous_epoch) AS (
                SELECT id, owner_user_id, conversation_id, execution_scope_id, autonomous_epoch
                FROM failed WHERE @environment_loss AND status='failed'
                UNION
                SELECT parent.id, parent.owner_user_id, parent.conversation_id, parent.execution_scope_id,
                       parent.autonomous_epoch
                FROM recovery_chain child
                JOIN conversation_wakes wake ON wake.delivered_run_id=child.id AND wake.kind='runtime'
                    AND wake.delivery_kind='turn' AND wake.owner_user_id=child.owner_user_id
                JOIN runs parent ON parent.id=wake.source_id AND parent.owner_user_id=child.owner_user_id
                    AND parent.conversation_id=child.conversation_id AND parent.execution_scope_id=child.execution_scope_id
                    AND parent.autonomous_epoch=child.autonomous_epoch AND parent.status='failed'
            ), recovery_wakes AS (
                INSERT INTO conversation_wakes (
                    id, owner_user_id, conversation_id, kind, source_id,
                    content, wake_at, channel_origin_event_id)
                SELECT gen_random_uuid(), owner_user_id, conversation_id, 'runtime', id,
                    @recovery_notice || id::text, clock_timestamp(), channel_origin_event_id
                FROM failed
                WHERE @resume AND status='failed'
                  AND NOT EXISTS (SELECT 1 FROM cron_job_runs cr WHERE cr.run_id=failed.id)
                  -- A passive runtime notice does not make a turn a recovery attempt. An autonomous
                  -- recovery must record successful work before losing a different, identifiable command.
                  AND (NOT @environment_loss OR NOT EXISTS (
                      SELECT 1 FROM conversation_wakes prior
                      WHERE prior.delivered_run_id=failed.id AND prior.delivery_kind='turn'
                        AND prior.owner_user_id=failed.owner_user_id AND prior.kind='runtime'
                        AND NOT EXISTS (
                            SELECT 1
                            FROM LATERAL (
                                SELECT min(command) AS command, min(started_at) AS started_at
                                FROM tool_executions
                                WHERE owner_user_id=failed.owner_user_id AND run_id=failed.id
                                  AND provider_tool_name='exec' AND error=@interrupted_tool
                                HAVING count(*)=1
                            ) current_loss
                            CROSS JOIN LATERAL (
                                SELECT min(command) AS command
                                FROM tool_executions
                                WHERE owner_user_id=failed.owner_user_id AND run_id=prior.source_id
                                  AND provider_tool_name='exec' AND error=@interrupted_tool
                                HAVING count(*)=1
                            ) previous_loss
                            WHERE current_loss.command COLLATE "C" <> previous_loss.command COLLATE "C"
                              AND NOT EXISTS (
                                  SELECT 1 FROM recovery_chain ancestor
                                  JOIN tool_executions earlier ON earlier.run_id=ancestor.id AND earlier.owner_user_id=ancestor.owner_user_id
                                  WHERE ancestor.id<>failed.id AND earlier.provider_tool_name='exec'
                                    AND earlier.error=@interrupted_tool
                                    AND earlier.command COLLATE "C"=current_loss.command COLLATE "C"
                              )
                              AND EXISTS (
                                  SELECT 1 FROM tool_executions progress
                                  WHERE progress.owner_user_id=failed.owner_user_id AND progress.run_id=failed.id
                                    AND progress.status='succeeded' AND progress.completed_at <= current_loss.started_at
                              )
                        )
                  ))
                ON CONFLICT (kind, source_id) DO NOTHING
            )
            -- A native thread the run's turn did not go into, or whose end the provider confirmed, can go on (NativeThreads).
            UPDATE execution_scopes c
            SET provider_continuation_id = CASE WHEN failed.native_turn_open THEN NULL ELSE c.provider_continuation_id END,
                provider_continuation_fingerprint = CASE WHEN failed.native_turn_open THEN NULL ELSE c.provider_continuation_fingerprint END
            FROM failed
            WHERE c.id = (SELECT execution_scope_id FROM runs WHERE id=failed.id)
              AND c.owner_user_id = failed.owner_user_id
            RETURNING failed.conversation_id;
            """;

        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("error", Bound(error, MaxErrorLength));
        command.Parameters.AddWithValue("resume", resume != RunResume.None);
        command.Parameters.AddWithValue("environment_loss", resume == RunResume.AfterEnvironmentLoss);
        command.Parameters.AddWithValue("interrupted_tool", "Run failed while this tool was executing.");
        command.Parameters.AddWithValue("recovery_notice",
            resume == RunResume.AfterEnvironmentLoss ? EnvironmentLossRecoveryNotice : InterruptedRunRecoveryNotice);
        command.Parameters.AddWithValue("mcp_failed", "Run failed while this MCP tool was executing. "
            + McpToolExecutor.UncertainOutcome(null));
        Guid? conversationId = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (reader.FieldCount == 0 && await reader.NextResultAsync(cancellationToken))
            {
            }
            if (await reader.ReadAsync(cancellationToken))
                conversationId = reader.GetGuid(0);
        }
        await transaction.CommitAsync(cancellationToken);
        // The invalidation is deliberately after CommitAsync: an SSE reload must never
        // observe an event before the terminal state represented by that event is visible.
        voiceOutboxWakeSignal?.RunCommitted();
        if (conversationId is Guid conversation)
            deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversation);
    }

    private async Task MarkInterruptedDuringShutdownAsync(
        string connectionString,
        Guid ownerUserId,
        Guid runId,
        AssistantDeltaBroadcaster deltaBroadcaster)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await MarkFailedAsync(
                connectionString,
                ownerUserId,
                runId,
                "Server stopped while this run was executing.",
                timeout.Token,
                deltaBroadcaster,
                resume: RunResume.AfterInterruption,
                voiceOutboxWakeSignal: voiceWakeSignal);
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                exception,
                "Could not mark interrupted run {RunId} failed during shutdown; startup recovery will retry",
                runId);
        }
    }

    // The claimed run's execution scope, for the compacted-history payload floor.
    private const string ActiveRunScopeSql = "(SELECT execution_scope_id FROM runs WHERE id=@run_id)";

    // maximumContentBytes is the selected provider transport's conversation text
    // bound; native continuation keeps its 1 MiB history-injection bound.
    // omitCompactedPayloads: CompactedHistoryPayload.OmitSql chose the omitting form (read by the
    // claim or an earlier load's header) or a compaction was just adopted; then compacted-prefix
    // payloads are omitted.
    // Otherwise the statement is the original full load (also the tests' equivalence oracle).
    internal static async Task<RunContext> LoadContextAsync(
        string connectionString,
        RunClaim claim,
        CancellationToken cancellationToken,
        bool completedGroupsOnly = false,
        int maximumContentBytes = HarnessProviderLimits.MaxConversationContextContentBytes,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Unknown,
        bool omitCompactedPayloads = false)
    {
        var payloadOmit = omitCompactedPayloads;
        var payloadScope = payloadOmit ? ActiveRunScopeSql : null;
        var sql = $"""
            SELECT a.id, a.system_prompt, scope.provider_continuation_id,
                   scope.provider_continuation_fingerprint,
                   cc.id, cc.cutoff_kind, cc.cutoff_source_id, cc.content, cc.recent_content,
                   cc.context_tokens_before, cc.context_tokens_after,
                   cc.context_maximum_tokens, cc.protected_suffix_rendered_tokens,
                   cc.context_usage_unit, cc.completed_at, scope.id, {CompactedHistoryPayload.OmitSql("scope.id")},
                   scope.provider_continuation_fork_turn_id,
                   EXISTS (SELECT 1 FROM conversation_maintenance_failures failure
                       WHERE failure.execution_scope_id=scope.id AND failure.state='failed')
            FROM runs r
            INNER JOIN conversations c
                ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
            INNER JOIN agents a
                ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            INNER JOIN execution_scopes scope ON scope.id=r.execution_scope_id
            LEFT JOIN conversation_compactions cc
                ON cc.id = scope.active_compaction_id
               AND cc.owner_user_id = c.owner_user_id
               AND cc.conversation_id = c.id
               AND cc.status = 'succeeded'
            WHERE r.id = @run_id
              AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id
              AND r.status = 'running';

            SELECT m.id, m.run_id, m.run_sequence, m.role,
                   {CompactedHistoryPayload.Column(payloadOmit, AttachmentSql.MessageContent)},
                   m.created_at, {HarnessReasoningReplaySql.MessageContent},
                   {CompactedHistoryPayload.Column(payloadOmit, HarnessReasoningReplaySql.MessageReference)},
                   {CompactedHistoryPayload.Column(payloadOmit, DeliveredInput.VisiblePartsSql)}{CompactedHistoryPayload.FlagColumn(payloadOmit)}
            FROM messages m
            INNER JOIN runs r ON r.conversation_id = m.conversation_id
            {CompactedHistoryPayload.Join("m", payloadScope, isMessage: true, keep: "m.run_id = @run_id")}
            WHERE r.id = @run_id
              AND r.owner_user_id = @owner_user_id
              AND r.status = 'running'
              AND ((m.run_id IS NULL AND EXISTS (SELECT 1 FROM execution_scopes scope
                  WHERE scope.id=r.execution_scope_id AND scope.kind='ordinary'))
                  OR EXISTS (SELECT 1 FROM runs source WHERE source.id=m.run_id
                      AND source.execution_scope_id=r.execution_scope_id))
              AND {TranscriptVisibility.MessageSql("m")}
            ORDER BY m.created_at, m.id;

            SELECT te.id, te.run_id, te.run_sequence, te.provider_call_id,
                   te.provider_tool_name, {CompactedHistoryPayload.Column(payloadOmit, "te.provider_arguments_json")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_result_content")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_pair_summary")},
                   te.provider_turn_id,
                   te.assistant_message_id, te.requested_at, te.completed_at,
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_received_tool_name")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_received_arguments_json")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_correction_note")},
                   {HarnessReasoningReplaySql.ToolContent},
                   {CompactedHistoryPayload.Column(payloadOmit, HarnessReasoningReplaySql.ToolReference("te"))}{CompactedHistoryPayload.FlagColumn(payloadOmit)}
            FROM tool_executions te
            INNER JOIN runs active_run ON active_run.conversation_id = te.conversation_id
            {CompactedHistoryPayload.Join("te", payloadScope, isMessage: false, keep: "te.run_id = @run_id")}
            WHERE active_run.id = @run_id
              AND active_run.owner_user_id = @owner_user_id
              AND active_run.status = 'running'
              AND EXISTS (SELECT 1 FROM runs source WHERE source.id=te.run_id
                  AND source.execution_scope_id=active_run.execution_scope_id)
              AND {TranscriptVisibility.ToolSql("te")}
              AND te.status NOT IN ('pending', 'running')
              AND (NOT @completed_groups_only OR NOT EXISTS (
                  SELECT 1 FROM tool_executions sibling
                  WHERE sibling.run_id=te.run_id AND sibling.provider_turn_id=te.provider_turn_id
                    AND sibling.status IN ('pending', 'running')))
              AND te.provider_tool_name IS NOT NULL
              AND (te.provider_arguments_json IS NOT NULL OR te.raw_payload_retired_at IS NOT NULL)
              AND (te.provider_result_content IS NOT NULL OR te.provider_pair_summary IS NOT NULL)
              AND te.provider_turn_id IS NOT NULL
            ORDER BY te.requested_at, te.id;

            SELECT f.window_key, f.anchor_message_id, f.system_role, f.content, f.kind, f.source_sha256, f.input_offset, f.run_id
            FROM ({RuntimeStatusFrames.FrameUnionSql}) f
            INNER JOIN runs active_run ON active_run.execution_scope_id = f.scope_id
            WHERE active_run.id = @run_id
              AND active_run.owner_user_id = @owner_user_id
              AND active_run.status = 'running'
            ORDER BY f.created_at, f.anchor_message_id, f.kind;
            """;

        // Omitting: one snapshot, so the payload floor comes from the compaction the header returns.
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken,
            payloadOmit ? System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.ReadCommitted);
        var connection = ownerDb.Connection;
        var codingOverlay = await CodingOverlay.LoadAsync(connection, ownerDb.Transaction, claim.ConversationId, claim.Id, cancellationToken);
        var ledger = TaskLedgerStore.FormOf(claim.IsSubagent, codingOverlay, claim.DisabledTools);
        var mcpInstructions = await McpRunCatalog.LoadInstructionsAsync(connection, ownerDb.Transaction, claim.OwnerUserId, claim.ConversationId,
            claim.Id, cancellationToken);
        var multiUserChannel = await MultiUserChannel.LoadAsync(connection, ownerDb.Transaction, claim.OwnerUserId, claim.ConversationId,
            claim.Id, cancellationToken);
        var voiceChannel = await VoiceChannel.LoadAsync(connection, ownerDb.Transaction, claim.OwnerUserId, claim.ConversationId,
            claim.IsSubagent, cancellationToken);
        var mcpChange = await McpRunSelection.SinceLastRunAsync(connection, ownerDb.Transaction, claim, cancellationToken);
        // A subagent asks its parent, never the user.
        var openQuestions = claim.IsSubagent ? null
            : await PendingUserQuestionStore.NoticeAsync(connection, ownerDb.Transaction, claim, cancellationToken);
        var firstOfBranch = await ConversationBranchNote.IsDueAsync(connection, ownerDb.Transaction, claim, cancellationToken);
        var subagents = await SubagentNumber.LoadAsync(connection, ownerDb.Transaction, claim.OwnerUserId, claim.ConversationId, claim.Id,
            cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        command.Parameters.AddWithValue("completed_groups_only", completedGroupsOnly);
        command.Parameters.AddWithValue("include_reasoning", replayPolicy != ProviderReasoningReplayPolicy.Unknown);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Claimed run context was not found.");
        }

        var agentId = reader.GetGuid(0);
        var agentSystemPrompt = reader.GetString(1);
        string SystemPrompt(string? instructions) => CodingOverlay.EffectiveSystemPrompt(agentSystemPrompt, claim.IsSubagent, codingOverlay,
            instructions, multiUserChannel, claim.MemberDelegates, voiceChannel, subagents?.InPrompt ?? SubagentNumber.Automatic,
            ledger == TaskLedgerStore.Form.Chat);
        var providerContinuationId = reader.IsDBNull(2)
            ? null
            : reader.GetString(2);
        var providerContinuationFingerprint = reader.IsDBNull(3)
            ? null
            : reader.GetString(3);
        var compaction = ActiveConversationCompaction.Read(reader, 4);
        var scopeId = reader.GetGuid(15);
        var omitNext = reader.GetBoolean(16);
        var providerContinuationForkTurnId = reader.IsDBNull(17) ? null : reader.GetString(17);
        var maintenanceFailed = reader.GetBoolean(18);
        var durableMessages = new List<HarnessDurableMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            durableMessages.Add(HarnessDurableMessage.Read(reader, payloadOmit ? 9 : null));
        }

        var durableTools = new List<HarnessDurableToolExecution>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            durableTools.Add(HarnessDurableToolExecution.Read(reader, compaction?.CompletedAt, payloadOmit ? 17 : null));
        }

        // Other windows are kept for a day (RuntimeStatusFrames.RetiredSql); the scope holds few rows.
        var statusWindow = SkillContextSession.WindowKey(compaction?.Id, claim.ProviderId,
            claim.ProviderModel, claim.ProviderConfigurationJson, claim.ProviderReasoningEffort);
        // An active memory note has no window: it renders for as long as its message renders verbatim.
        var frames = new List<(string? Window, RuntimeStatusFrame Frame)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            frames.Add((reader.IsDBNull(0) ? null : reader.GetString(0), RuntimeStatusFrames.Read(reader, 1)));
        await reader.DisposeAsync();
        var continued = frames.Any(item => item.Window == statusWindow) ? null
            : await RuntimeStatusFrames.ContinueAsync(connection, ownerDb.Transaction, claim, scopeId, compaction?.Id, statusWindow,
                frames.Select(item => item.Window).OfType<string>(), cancellationToken);
        var statusFrames = frames.Where(item => item.Window is null || item.Window == statusWindow || item.Window == continued)
            .Select(item => item.Frame).ToList();
        // A frame whose turn the user took back (TranscriptVisibility) is not in the context, so what it said is said again.
        var shown = durableMessages.Select(message => message.Id).ToHashSet();
        statusFrames.RemoveAll(frame => frame.Kind != RuntimeFrameKind.ToolResultNote && !shown.Contains(frame.AnchorMessageId));
        var statusAnchor = durableMessages.SingleOrDefault(message =>
                message.RunId == claim.Id && message.RunSequence == 0 && message.Role == "user")?.Id
            ?? throw new InvalidOperationException("Claimed run did not contain its durable user input.");
        var statusRecorded = statusFrames.Any(frame => frame.AnchorMessageId == statusAnchor && frame.Kind == RuntimeFrameKind.Status);
        // A channel for several people keeps its status as it was; only a project's lead has a ledger there.
        var ledgerStatus = ledger == TaskLedgerStore.Form.None || multiUserChannel || statusRecorded ? null
            : await TaskLedgerStatus.LoadAsync(connection, ownerDb.Transaction, claim, ledger == TaskLedgerStore.Form.Lead, compaction?.RecentContent, cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);

        // The run's own rows are always loaded whole (CurrentRunMessages below).
        if (durableMessages.Any(message => message.RunId == claim.Id && message.PayloadOmitted))
            throw new InvalidOperationException("The claimed run's own input was loaded without its payload.");
        var replayHistory = HarnessReasoningReplay.Project(durableMessages, durableTools, replayPolicy);
        durableMessages = replayHistory.Messages.ToList();
        durableTools = replayHistory.Tools.ToList();
        var projected = ConversationCompactionProjection.Apply(
            durableMessages, durableTools, compaction);
        return new RunContext(
            agentId,
            RuntimeStatusFrames.Project(HarnessTranscript.CreateConversation(
                SystemPrompt(mcpInstructions), compaction,
                projected.Messages, projected.Tools, maximumContentBytes: maximumContentBytes, replayPolicy: replayPolicy),
                statusFrames),
            durableMessages
                .Where(message => message.RunId == claim.Id)
                .Select(message => HarnessMessage.FromStoredText(message.Role, message.Content, message.ReasoningContent).WithSource(message.Id))
                .ToList(),
            providerContinuationId,
            providerContinuationFingerprint,
            providerContinuationForkTurnId,
            compaction, projected.Messages, projected.Tools, replayPolicy, scopeId,
            statusWindow, statusAnchor, statusRecorded, statusFrames,
            agentSystemPrompt, SystemPrompt, omitNext, multiUserChannel, codingOverlay is { Lead: true }, codingOverlay is { Ledger: true },
            mcpChange, firstOfBranch, subagents, openQuestions, maintenanceFailed, ledgerStatus);
    }

    // Root project instructions are decided once per run and context window, before
    // that window's first request from this run: at admission and after adopting a
    // compaction. The frame renders at the run's durable input, inside its status.
    private static async Task<RunContext> DeliverProjectInstructionsAsync(string connectionString,
        RunClaim claim, RunContext context, string workspace, CancellationToken cancellationToken,
        CodingRunSession? coding = null)
    {
        context = await DeliverRootInstructionsAsync(connectionString, claim, context, workspace, cancellationToken);
        if (coding is null) return context;
        context = await DeliverCodingNoticeAsync(connectionString, claim, context, coding, cancellationToken);
        return await DeliverProjectDiagnosticsAsync(connectionString, claim, context, coding, cancellationToken);
    }

    // Active memory's note for the run's durable input (ActiveMemoryService), before every other frame of that input. A
    // recorded note is already in the loaded context; an input that already carries another frame (a run restarted after
    // a failed evaluation) gets none now, so its bytes stay as they were first sent.
    private static async Task<RunContext> DeliverActiveMemoryAsync(ActiveMemoryService activeMemory, RunClaim claim,
        RunContext context, CancellationToken cancellationToken)
    {
        if (context.Frames.Any(frame => frame.AnchorMessageId == context.StatusAnchor)) return context;
        var input = context.CurrentRunMessages.FirstOrDefault(message => message.Kind == HarnessMessageKind.User
            && message.SourceMessageId == context.StatusAnchor);
        if (input?.Content is not { Length: > 0 } text) return context;
        var block = await activeMemory.DeliverAsync(new(claim, context.ScopeId, context.StatusAnchor, 0, text,
            RecentTurns(context.Messages, context.StatusAnchor)), cancellationToken);
        if (block is null) return context;
        RuntimeStatusFrame frame = new(context.StatusAnchor, false, block, RuntimeFrameKind.ActiveMemory);
        return context with
        {
            Messages = RuntimeStatusFrames.ProjectInstructionsOnly(context.Messages, [frame]),
            Frames = [.. context.Frames, frame]
        };
    }

    // Active memory for a follow-up delivered at a tool boundary: anchored at its first append in the run's input message.
    private static async Task<string?> ActiveMemoryForSteeringAsync(ActiveMemoryService activeMemory, string connectionString,
        RunClaim claim, RunContext context, RunSteeringStore.BoundaryDelivery steered, IReadOnlyList<HarnessMessage> live,
        CancellationToken cancellationToken)
    {
        int? offset;
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken))
            offset = await ActiveMemoryService.AppendOffsetAsync(ownerDb.Connection, context.StatusAnchor, steered.FirstReceipt, cancellationToken);
        if (offset is not > 0) return null;
        return await activeMemory.DeliverAsync(new(claim, context.ScopeId, context.StatusAnchor, offset.Value, steered.Content,
            RecentTurns(live, null)), cancellationToken);
    }

    // The last few user and assistant turns before an input (the end of the list without an anchor), newest first, for active
    // memory's repetition guard.
    private static IReadOnlyList<string> RecentTurns(IReadOnlyList<HarnessMessage> messages, Guid? anchor)
    {
        var index = anchor is null ? -1 : messages.ToList().FindIndex(message => message.SourceMessageId == anchor);
        var end = index < 0 ? messages.Count : index;
        var turns = new List<string>();
        for (var at = end - 1; at >= 0 && turns.Count < 6; at--)
            if (messages[at].Kind is HarnessMessageKind.User or HarnessMessageKind.Assistant && messages[at].Content is { Length: > 0 } content)
                turns.Add(content);
        return turns;
    }

    // The frames a context window carries at the run's input, in their recording order: instructions (with the
    // coding notice and diagnostics), the node list, the SSH hosts when the run has the ssh tool, then a changed number of subagents.
    private static async Task<RunContext> DeliverRunFramesAsync(string connectionString, RunClaim claim, RunContext context,
        string workspace, CodingRunSession? coding, NodeRunSession? nodes, HarnessProviderModelSupport modelSupport, SshService? ssh,
        CancellationToken cancellationToken)
    {
        context = await DeliverProjectInstructionsAsync(connectionString, claim, context, workspace, cancellationToken, coding);
        context = await DeliverNodeFrameAsync(connectionString, claim, context, nodes, modelSupport, cancellationToken);
        if (ssh is not null) context = await DeliverSshFrameAsync(connectionString, claim, context, ssh, cancellationToken);
        return await DeliverSubagentNumberAsync(connectionString, claim, context, cancellationToken);
    }

    // The user's number of subagents (SubagentNumber): the run that begins a window records the number in its prompt; a later one
    // says a number that differs from the last one said, at its input. An input that was already sent stays as it is, and the
    // next turn says it.
    private static async Task<RunContext> DeliverSubagentNumberAsync(string connectionString, RunClaim claim, RunContext context,
        CancellationToken cancellationToken)
    {
        if (context.Subagents is not { } number) return context;
        if (!number.Recorded)
        {
            await SubagentNumber.RecordPromptAsync(connectionString, claim, context.ScopeId, number.InPrompt, cancellationToken);
            return context;
        }
        var said = context.Frames.LastOrDefault(frame => frame.Kind == RuntimeFrameKind.SubagentNumber) is { } last
            ? int.Parse(last.SourceSha256!, CultureInfo.InvariantCulture) : number.InPrompt;
        if (said == number.Current || context.StatusRecorded || context.DurableTools.Any(tool => tool.RunId == claim.Id)
            || context.DurableMessages.Any(message => message.RunId == claim.Id && message.RunSequence > 0)
            || context.Frames.Any(frame => frame.Kind == RuntimeFrameKind.SubagentNumber && frame.AnchorMessageId == context.StatusAnchor))
            return context;
        var content = SubagentNumber.Notice(number, said, context.MainAgent ? CodingLead.Role(context.Ledger, number.Current) : null);
        var key = number.Current.ToString(CultureInfo.InvariantCulture);
        if (!await NodeFrames.RecordFrameAsync("subagent_number_frames", connectionString, claim, context.ScopeId, context.StatusWindow,
                context.StatusAnchor, key, content, cancellationToken)) return context;
        RuntimeStatusFrame frame = new(context.StatusAnchor, false, content, RuntimeFrameKind.SubagentNumber, key);
        return context with
        {
            Messages = RuntimeStatusFrames.ProjectInstructionsOnly(context.Messages, [frame]),
            Frames = [.. context.Frames, frame]
        };
    }

    // The node list (NodeFrames): same anchor and window as the instruction frame, and only when the
    // list changed since this window's last, so a device going offline changes neither prompt nor catalog.
    private static async Task<RunContext> DeliverNodeFrameAsync(string connectionString, RunClaim claim, RunContext context,
        NodeRunSession? nodes, HarnessProviderModelSupport modelSupport, CancellationToken cancellationToken)
    {
        if (nodes is null || context.Frames.Any(frame => frame.Kind == RuntimeFrameKind.Nodes
                && frame.AnchorMessageId == context.StatusAnchor)) return context;
        if (await nodes.FrameContentAsync(modelSupport.Images, modelSupport.Videos, cancellationToken) is not { } content) return context;
        var key = NodeFrames.StateKey(content);
        if (context.Frames.LastOrDefault(frame => frame.Kind == RuntimeFrameKind.Nodes)?.SourceSha256 == key) return context;
        if (!context.Messages.Any(message => message.Kind == HarnessMessageKind.User
                && message.SourceMessageId == context.StatusAnchor))
            throw new InvalidOperationException("The node frame requires the run's durable input in its context.");
        if (!await NodeFrames.RecordAsync(connectionString, claim, context.ScopeId, context.StatusWindow,
                context.StatusAnchor, key, content, cancellationToken)) return context;
        RuntimeStatusFrame frame = new(context.StatusAnchor, false, content, RuntimeFrameKind.Nodes, key);
        return context with
        {
            Messages = RuntimeStatusFrames.ProjectInstructionsOnly(context.Messages, [frame]),
            Frames = [.. context.Frames, frame]
        };
    }

    // The SSH host list (SshFrames): same anchor, window and change rule as the node frame.
    private static async Task<RunContext> DeliverSshFrameAsync(string connectionString, RunClaim claim, RunContext context,
        SshService ssh, CancellationToken cancellationToken)
    {
        if (context.Frames.Any(frame => frame.Kind == RuntimeFrameKind.SshHosts && frame.AnchorMessageId == context.StatusAnchor)) return context;
        if (SshTool.FrameContent(await ssh.Store.ListHostsAsync(claim.OwnerUserId, cancellationToken)) is not { } content) return context;
        var key = NodeFrames.StateKey(content);
        if (context.Frames.LastOrDefault(frame => frame.Kind == RuntimeFrameKind.SshHosts)?.SourceSha256 == key) return context;
        if (!context.Messages.Any(message => message.Kind == HarnessMessageKind.User && message.SourceMessageId == context.StatusAnchor))
            throw new InvalidOperationException("The SSH host frame requires the run's durable input in its context.");
        if (!await SshFrames.RecordAsync(connectionString, claim, context.ScopeId, context.StatusWindow,
                context.StatusAnchor, key, content, cancellationToken)) return context;
        RuntimeStatusFrame frame = new(context.StatusAnchor, false, content, RuntimeFrameKind.SshHosts, key);
        return context with
        {
            Messages = RuntimeStatusFrames.ProjectInstructionsOnly(context.Messages, [frame]),
            Frames = [.. context.Frames, frame]
        };
    }

    // The project-diagnostics summary (ProjectDiagnosticsFrames): same anchor and window as the
    // coding notice, recorded after it, and only when the summary changed since this window's last.
    private static async Task<RunContext> DeliverProjectDiagnosticsAsync(string connectionString, RunClaim claim,
        RunContext context, CodingRunSession coding, CancellationToken cancellationToken)
    {
        if (context.Frames.Any(frame => frame.Kind == RuntimeFrameKind.ProjectDiagnostics
                && frame.AnchorMessageId == context.StatusAnchor)) return context;
        var noticed = context.Frames.LastOrDefault(frame => frame.Kind == RuntimeFrameKind.ProjectDiagnostics)?.SourceSha256;
        if (await coding.DiagnosticsFrameAsync(noticed, cancellationToken) is not { } due) return context;
        if (!context.Messages.Any(message => message.Kind == HarnessMessageKind.User
                && message.SourceMessageId == context.StatusAnchor))
            throw new InvalidOperationException("The project-diagnostics frame requires the run's durable input in its context.");
        if (!await ProjectDiagnosticsFrames.RecordAsync(connectionString, claim, context.ScopeId, context.StatusWindow,
                context.StatusAnchor, due.Key, due.Content, cancellationToken)) return context;
        RuntimeStatusFrame frame = new(context.StatusAnchor, false, due.Content, RuntimeFrameKind.ProjectDiagnostics, due.Key);
        return context with
        {
            Messages = RuntimeStatusFrames.ProjectInstructionsOnly(context.Messages, [frame]),
            Frames = [.. context.Frames, frame]
        };
    }

    // The coding-mode notice (CodingOverlay): same anchor and window as the instruction frame,
    // recorded after it, so it wraps the instructions at the run's input. A compaction starts a
    // new window, which re-announces Plan mode.
    private static async Task<RunContext> DeliverCodingNoticeAsync(string connectionString, RunClaim claim,
        RunContext context, CodingRunSession coding, CancellationToken cancellationToken)
    {
        if (context.Frames.Any(frame => frame.Kind == RuntimeFrameKind.Coding
                && frame.AnchorMessageId == context.StatusAnchor)) return context;
        var noticed = context.Frames.LastOrDefault(frame => frame.Kind == RuntimeFrameKind.Coding)?.SourceSha256;
        if (await coding.FrameAsync(noticed, cancellationToken) is not { } due) return context;
        if (!context.Messages.Any(message => message.Kind == HarnessMessageKind.User
                && message.SourceMessageId == context.StatusAnchor))
            throw new InvalidOperationException("The coding notice requires the run's durable input in its context.");
        if (!await CodingOverlay.RecordFrameAsync(connectionString, claim, context.ScopeId, context.StatusWindow,
                context.StatusAnchor, coding.Mode, due.Content, due.Rewinds, due.ForkNoted, cancellationToken, due.Checkpoints)) return context;
        RuntimeStatusFrame frame = new(context.StatusAnchor, false, due.Content, RuntimeFrameKind.Coding,
            coding.Mode == CodingMode.Plan ? "plan" : "build");
        return context with
        {
            Messages = RuntimeStatusFrames.ProjectInstructionsOnly(context.Messages, [frame]),
            Frames = [.. context.Frames, frame]
        };
    }

    private static async Task<RunContext> DeliverRootInstructionsAsync(string connectionString,
        RunClaim claim, RunContext context, string workspace, CancellationToken cancellationToken)
    {
        if (context.Frames.Any(frame => frame.Kind == RuntimeFrameKind.ProjectInstructions
                && frame.AnchorMessageId == context.StatusAnchor)) return context;
        var delivered = context.Frames.LastOrDefault(frame => frame.Kind == RuntimeFrameKind.ProjectInstructions);
        var next = ProjectInstructions.NextRootFrame(delivered?.SourceSha256,
            await ProjectInstructions.ReadAsync(workspace, ".", cancellationToken, claim.IsSubagent));
        if (next is null) return context;
        if (!context.Messages.Any(message => message.Kind == HarnessMessageKind.User
                && message.SourceMessageId == context.StatusAnchor))
            throw new InvalidOperationException("Project instructions require the run's durable input in its context.");
        // Lost execution authority records nothing and sends nothing; admission then rejects.
        if (!await ProjectInstructions.RecordFrameAsync(connectionString, claim, context.ScopeId,
                context.StatusWindow, context.StatusAnchor, next, cancellationToken)) return context;
        RuntimeStatusFrame frame = new(context.StatusAnchor, false, next.Content,
            RuntimeFrameKind.ProjectInstructions, next.SourceSha256);
        return context with
        {
            Messages = RuntimeStatusFrames.ProjectInstructionsOnly(context.Messages, [frame]),
            Frames = [.. context.Frames, frame]
        };
    }

    internal static async Task PersistToolStartedAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE tool_executions
            SET status = 'running', started_at = clock_timestamp()
            WHERE id = @id AND run_id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'pending'
              AND EXISTS (
                  SELECT 1 FROM runs run
                  WHERE run.id = @run_id
                    AND run.owner_user_id = @owner_user_id
                    AND run.conversation_id = @conversation_id
                    AND {ExecutionAuthoritySql});
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", executionId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Tool request was no longer pending in an active run.");
        }
    }

    // The command column of an accepted call: what the call does, in its own words. A call whose arguments cannot be read has none.
    private static string? RecordedCommand(ParsedToolCall call) => call.ArgumentError is not null ? null
        : call.Command ?? call.Interactive?.Command ?? (call.Playwright is null ? call.Call.Name : $"playwright {call.Playwright.Action}");

    private static async Task PersistAcceptedProviderTurnAsync(
        string connectionString,
        RunClaim claim,
        Guid agentId,
        int? reasoningSequence,
        string? reasoningContent,
        int? assistantSequence,
        string? assistantContent,
        int firstToolSequence,
        int firstToolRunSequence,
        IReadOnlyList<ParsedToolCall> calls,
        CancellationToken cancellationToken,
        Guid? turnGroupId = null,
        IReadOnlyList<HarnessOutputItem>? orderedOutput = null,
        Guid? reasoningId = null,
        UsageUpdate? usage = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        turnGroupId ??= Guid.NewGuid();
        Guid? assistantMessageId = null;

        // NO KEY, here and at the other output fences of a running run: it still excludes every writer of the row (status
        // changes, cancellation, deletion, the other fences), but not a foreign-key check of a row that references the run,
        // such as an in-flight context capture, which would otherwise wait for this transaction. Saving the usage locks it so too.
        if (usage is not null)
        {
            if (!await SaveUsageAsync(connection, claim, usage, cancellationToken))
                throw new InvalidOperationException(
                    "Run was no longer active while saving its accepted provider turn.");
        }
        else await using (var lockRun = new NpgsqlCommand("""
            SELECT 1
            FROM runs
            WHERE id = @run_id
              AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id
              AND status = 'running'
            FOR NO KEY UPDATE;
            """, connection, transaction))
        {
            AddActiveRunParameters(lockRun, claim);
            if (await lockRun.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException(
                    "Run was no longer active while saving its accepted provider turn.");
        }

        if (orderedOutput is not null
            && (reasoningSequence is not null || assistantSequence is not null))
            throw new ArgumentException(
                "Ordered provider output cannot be combined with legacy output fields.",
                nameof(orderedOutput));

        if (orderedOutput is not null)
        {
            var outputSequence = firstToolRunSequence - orderedOutput.Count;
            foreach (var item in orderedOutput)
            {
                if (string.IsNullOrWhiteSpace(item.Content))
                    throw new ArgumentException("Ordered provider output must not be blank.", nameof(orderedOutput));
                await InsertNativeOutputAsync(
                    connection, transaction, claim, outputSequence++, item.Content,
                    item.Reasoning, cancellationToken);
            }
        }

        if (reasoningSequence is int reasoningAt)
            await InsertNativeOutputAsync(connection, transaction, claim, reasoningAt, reasoningContent!,
                reasoning: true, cancellationToken, reasoningId);

        if (assistantSequence is int assistantAt)
        {
            assistantMessageId = await InsertNativeOutputAsync(connection, transaction, claim, assistantAt, assistantContent!,
                reasoning: false, cancellationToken);
            await CaptureAssistantUsageAsync(connection, transaction, claim, assistantAt, cancellationToken);
        }

        for (var index = 0; index < calls.Count; index++)
        {
            var parsedCall = calls[index];
            await using var insert = new NpgsqlCommand("""
                WITH accepted_at AS (SELECT clock_timestamp() AS value)
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id,
                    sequence, run_sequence, provider_call_id, provider_turn_id,
                    provider_tool_name, provider_arguments_json, assistant_message_id,
                    provider_received_tool_name, provider_received_arguments_json, provider_correction_note,
                    command, status, error, provider_result_content,
                    requested_at, completed_at)
                SELECT @id, @owner_user_id, @agent_id, @conversation_id, @run_id,
                       @sequence, @run_sequence, @provider_call_id, @provider_turn_id,
                       @provider_tool_name, @provider_arguments_json, @assistant_message_id,
                       @provider_received_tool_name, @provider_received_arguments_json, @provider_correction_note,
                       @command, @status, @error, @provider_result_content,
                       accepted_at.value,
                       CASE WHEN @status = 'malformed_arguments' THEN accepted_at.value ELSE NULL END
                FROM runs, accepted_at
                WHERE id = @run_id AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id AND status = 'running';
                """, connection, transaction);
            AddToolIdentityParameters(
                insert, parsedCall.ExecutionId, claim, agentId,
                firstToolSequence + index, firstToolRunSequence + index,
                parsedCall.Call.ProviderCallId);
            insert.Parameters.AddWithValue("provider_turn_id", turnGroupId.Value);
            insert.Parameters.AddWithValue("provider_tool_name", parsedCall.Call.Name);
            insert.Parameters.AddWithValue("provider_arguments_json", parsedCall.Call.ArgumentsJson);
            insert.Parameters.Add("provider_received_tool_name", NpgsqlDbType.Text).Value =
                (object?)parsedCall.Correction?.ReceivedName ?? DBNull.Value;
            insert.Parameters.Add("provider_received_arguments_json", NpgsqlDbType.Text).Value =
                (object?)parsedCall.Correction?.ReceivedArgumentsJson ?? DBNull.Value;
            insert.Parameters.Add("provider_correction_note", NpgsqlDbType.Text).Value =
                (object?)parsedCall.Correction?.Note ?? DBNull.Value;
            insert.Parameters.AddWithValue(
                "assistant_message_id", (object?)assistantMessageId ?? DBNull.Value);
            insert.Parameters.AddWithValue("command", (object?)RecordedCommand(parsedCall) ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "status", parsedCall.ArgumentError is null ? "pending" : "malformed_arguments");
            insert.Parameters.AddWithValue(
                "error", (object?)(parsedCall.ArgumentError is null
                    ? null
                    : Bound(parsedCall.ArgumentError, ExecTool.MaxErrorLength)) ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "provider_result_content", parsedCall.ArgumentError is null
                    ? DBNull.Value
                    : MalformedToolResultContent(parsedCall.ArgumentError));
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Run was no longer active while saving its accepted provider turn.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void AddActiveRunParameters(NpgsqlCommand command, RunClaim claim)
    {
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
    }

    private static async Task PersistToolCompletedAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        ExecTool.ExecResult result,
        string providerResultContent,
        CancellationToken cancellationToken,
        Guid? observedExecJobId = null,
        HarnessMediaSnapshot? mediaPreview = null)
    {
        // Preview insertion is part of the same statement as completion. Ordinary
        // tool results avoid touching the preview table altogether.
        var previewGuard = mediaPreview is null ? "" : "AND @status='succeeded'";
        var previewSql = mediaPreview is null ? "" : """
            , preview_saved AS (
                INSERT INTO tool_media_previews (tool_execution_id, media_type, content, sha256)
                SELECT id, @preview_type, @preview_content, @preview_sha FROM completed
            )
            """;
        var sql = $$"""
            WITH completed AS (
                UPDATE tool_executions
                SET status = @status,
                    stdout = @stdout,
                    stderr = @stderr,
                    error = @error,
                    exit_code = @exit_code,
                    provider_result_content = @provider_result_content,
                    completed_at = GREATEST(clock_timestamp(), started_at)
                WHERE id = @id
                  AND run_id = @run_id
                  AND owner_user_id = @owner_user_id
                  AND status = 'running'
                  {{previewGuard}}
                  AND EXISTS (
                      SELECT 1 FROM runs
                      WHERE runs.id = @run_id AND runs.owner_user_id = @owner_user_id
                        AND runs.status = 'running')
                RETURNING id, run_id, owner_user_id, conversation_id
            ), observed AS (
                UPDATE conversation_wakes wake
                SET delivered_at=clock_timestamp(), delivery_kind='observed',
                    delivered_run_id=completed.run_id
                FROM completed
                WHERE @status='succeeded' AND wake.kind='exec_job'
                  AND wake.source_id=@observed_job AND wake.delivered_at IS NULL AND wake.steering_run_id IS NULL
                  AND wake.owner_user_id=completed.owner_user_id
                  AND wake.conversation_id=completed.conversation_id
            )
            {{previewSql}}
            SELECT count(*) FROM completed;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        if (mediaPreview is not null)
        {
            command.Parameters.AddWithValue("preview_type", mediaPreview.MediaType);
            command.Parameters.AddWithValue("preview_content", mediaPreview.Content);
            command.Parameters.AddWithValue("preview_sha", mediaPreview.Sha256);
        }
        command.Parameters.AddWithValue("id", executionId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("status", result.Status);
        command.Parameters.AddWithValue("stdout", result.Stdout);
        command.Parameters.AddWithValue("stderr", result.Stderr);
        command.Parameters.AddWithValue("error", result.Error is null
            ? DBNull.Value : (object)Bound(result.Error, ExecTool.MaxErrorLength));
        command.Parameters.AddWithValue("exit_code", (object?)result.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_result_content", providerResultContent);
        command.Parameters.AddWithValue("observed_job", NpgsqlDbType.Uuid,
            (object?)observedExecJobId ?? DBNull.Value);
        if ((long)(await command.ExecuteScalarAsync(cancellationToken))! != 1)
        {
            throw new InvalidOperationException("Tool execution was no longer active while saving its result.");
        }
    }

    private static async Task<string> PersistBackgroundExecQueuedAsync(
        string connectionString, RunClaim claim, Guid agentId, Guid executionId,
        string commandText, int? requestedTimeoutSeconds, bool steerOnComplete, bool yields,
        ExecJobStore store,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor, CancellationToken cancellationToken)
    {
        var timeoutSeconds = requestedTimeoutSeconds
            ?? (runtimeSettingsAccessor is null
                ? RuntimeSettingsDefaults.DefaultBackgroundExecTimeoutSeconds
                : (await runtimeSettingsAccessor.GetAsync(cancellationToken)).BackgroundExecTimeoutSeconds);
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var timeoutPolicy = requestedTimeoutSeconds switch
        {
            -1 => "unlimited",
            not null => "override",
            null => "default"
        };
        var jobId = await store.EnqueueAsync(
            claim, agentId, executionId, commandText, timeoutPolicy, timeoutSeconds,
            steerOnComplete, yields,
            connection, transaction, cancellationToken);
        var providerContent = ModelInputJson.Serialize(await store.QueuedProviderPayloadAsync(
            claim.OwnerUserId, jobId, timeoutSeconds, steerOnComplete, yields, connection, transaction, cancellationToken));
        await using var complete = new NpgsqlCommand("""
            UPDATE tool_executions
            SET status = 'succeeded', stdout = @stdout, exit_code = 0,
                provider_result_content = @stdout,
                completed_at = GREATEST(clock_timestamp(), started_at)
            WHERE id = @id AND run_id = @run_id AND owner_user_id = @owner
              AND conversation_id = @conversation AND status = 'running';
            """, connection, transaction);
        complete.Parameters.AddWithValue("id", executionId);
        complete.Parameters.AddWithValue("run_id", claim.Id);
        complete.Parameters.AddWithValue("owner", claim.OwnerUserId);
        complete.Parameters.AddWithValue("conversation", claim.ConversationId);
        complete.Parameters.AddWithValue("stdout", providerContent);
        if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Background exec enqueue lost its active tool execution.");
        await transaction.CommitAsync(cancellationToken);
        return providerContent;
    }

    internal static Task PersistStructuredToolCompletedAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        string providerResultContent,
        string status,
        string? error,
        CancellationToken cancellationToken,
        Guid? observedExecJobId = null,
        HarnessMediaSnapshot? mediaPreview = null) =>
        PersistToolCompletedAsync(
            connectionString,
            claim,
            executionId,
            new ExecTool.ExecResult(
                status,
                "",
                "",
                status == "succeeded" ? 0 : null,
                error is null ? null : Bound(error, ExecTool.MaxErrorLength)),
            providerResultContent,
            cancellationToken,
            observedExecJobId, mediaPreview);

    private static ForegroundCommands.Command MovableCall(ToolExecutionContext context, ParsedToolCall call, string text, TimeSpan limit, Guid? device = null,
        bool makesFile = false) =>
        new(context.Claim, context.AgentId, context.Root, call.ExecutionId, text, limit, call.MaxOutputBytes ?? ExecTool.MaxOutputBytes,
            context.Claim is { CronConversation: false, BackgroundAfterSeconds: { } seconds } ? TimeSpan.FromSeconds(seconds) : null, device,
            new(call.Background, call.Yields), makesFile);

    // The model itself chose the background for a call it started there, so the rest of its step cannot count on the result.
    private static ExecutedToolResult InBackground(ParsedToolCall call, string receipt) =>
        new(receipt, Success: true, Moved: !call.Background, Yields: call.Yields);

    // A long call whose work this server follows itself; it too can move to the background (ForegroundCommands.HoldAsync).
    private static async Task<(T Result, string? MovedReceipt)> HoldAsync<T>(ToolExecutionContext context, ParsedToolCall call, string text, TimeSpan limit,
        IExecRuntime? runtime, Guid? device, bool streams, Func<IHeldCall?, CancellationToken, Task<T>> execute, Func<T, ExecTool.ExecResult> describe,
        CancellationToken cancellationToken, bool makesFile = false)
    {
        if (context.ForegroundCommands is not { } commands) return (await execute(null, cancellationToken), null);
        var (result, receipt) = await commands.HoldAsync(MovableCall(context, call, text, limit, device, makesFile), runtime, streams,
            held => execute(held, held.Token), describe, cancellationToken);
        return (result!, receipt);
    }

    private static ExecTool.ExecResult JobResult(string content, bool success, string failure) =>
        new(success ? "succeeded" : "execution_failed", content, "", success ? 0 : null, success ? null : failure);

    // No execution environment is not a reason to run anything elsewhere.
    private static IExecRuntime RequireRuntime(ToolExecutionContext context) =>
        context.ExecRuntime ?? throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NoRuntime,
            "This run has no execution environment; nothing was run.");

    private static string ProviderToolResultContent(ExecTool.ExecResult result) =>
        ExecTool.ProviderContent(result);

    private static void AddToolIdentityParameters(
        NpgsqlCommand command,
        Guid id,
        RunClaim claim,
        Guid agentId,
        int sequence,
        int runSequence,
        string providerCallId)
    {
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("provider_call_id", providerCallId);
    }

    private static async Task PersistReasoningAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        string content,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        await InsertNativeOutputAsync(ownerDb.Connection, ownerDb.Transaction, claim, runSequence, content,
            reasoning: true, cancellationToken);
    }

    internal static async Task<int> PersistUnacceptedInlineOutputAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        int runSequence,
        IReadOnlyList<HarnessOutputItem> output,
        CancellationToken cancellationToken)
    {
        ProviderResultContract.ValidateOrderedOutput(output);
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var runLock = new NpgsqlCommand("""
            SELECT 1 FROM runs
            WHERE id=@run_id AND owner_user_id=@owner_user_id
              AND conversation_id=@conversation_id AND status='running'
            FOR NO KEY UPDATE;
            """, connection, transaction))
        {
            AddActiveRunParameters(runLock, claim);
            if (await runLock.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("Run was no longer active while recovering provider output.");
        }
        // Separate command after obtaining the acceptance transaction's run lock:
        // under READ COMMITTED this sees even an ambiguously acknowledged commit.
        await using (var accepted = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM tool_executions
                WHERE id=@execution AND run_id=@run_id
                  AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id);
            """, connection, transaction))
        {
            AddActiveRunParameters(accepted, claim);
            accepted.Parameters.AddWithValue("execution", executionId);
            if (await accepted.ExecuteScalarAsync(cancellationToken) is true)
            {
                await transaction.CommitAsync(cancellationToken);
                return runSequence + output.Count + 1;
            }
        }
        foreach (var item in output)
            await InsertNativeOutputAsync(connection, transaction, claim,
                runSequence++, item.Content, item.Reasoning, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return runSequence;
    }

    // One transaction keeps a nonterminal reply and its Harness notice together: a
    // textual tool-call reply with its correction, or a reply cut at the output
    // limit with its continuation notice. The reply is an ordinary nonterminal
    // assistant message (reasoning first, as in the tool path; pending files and
    // usage attach to it). The notice uses the
    // existing Harness-authored input append (origin internal_wake, like boundary
    // wakes): it is appended to the run's user message with provenance, so replay,
    // compaction, provider translation and the UI see it as Harness input rather
    // than user intent. A rebuilt prompt sends it after the reply, as it was sent
    // live (DeliveredInput); its wording does not depend on that position.
    private static async Task<int> PersistNonterminalReplyAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        string? reasoningContent,
        string assistantContent,
        Func<Guid, string> noticeReceipt,
        string notice,
        string capacityFailure,
        CancellationToken cancellationToken,
        Guid? reasoningId = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var runLock = new NpgsqlCommand("""
            SELECT 1 FROM runs
            WHERE id=@run_id AND owner_user_id=@owner_user_id
              AND conversation_id=@conversation_id AND status='running'
            FOR NO KEY UPDATE;
            """, connection, transaction))
        {
            AddActiveRunParameters(runLock, claim);
            if (await runLock.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("Run was no longer active while saving a nonterminal reply.");
        }
        if (!string.IsNullOrWhiteSpace(reasoningContent))
            await InsertNativeOutputAsync(connection, transaction, claim, runSequence++,
                reasoningContent, reasoning: true, cancellationToken, reasoningId);
        var assistantSequence = runSequence++;
        var assistantMessageId = await InsertNativeOutputAsync(connection, transaction, claim, assistantSequence,
            assistantContent, reasoning: false, cancellationToken);
        await CaptureAssistantUsageAsync(connection, transaction, claim, assistantSequence, cancellationToken);

        var appended = await AppendHarnessNoticeAsync(connection, transaction, claim,
            noticeReceipt(assistantMessageId), notice, cancellationToken);
        // Without room for the notice the reply is still kept, and the run fails
        // explicitly rather than continuing without telling the model what happened.
        await transaction.CommitAsync(cancellationToken);
        if (!appended) throw new InvalidOperationException(capacityFailure);
        return runSequence;
    }

    // Harness-authored input (origin internal_wake) appended to the run's input
    // message with provenance, in the caller's run-locked transaction. It is sent
    // after the latest output, live and in a rebuilt prompt (DeliveredInput).
    private static async Task<bool> AppendHarnessNoticeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RunClaim claim,
        string receipt,
        string notice,
        CancellationToken cancellationToken)
    {
        var addition = "\n\n" + notice;
        await ConversationInputMutation.MarkAppendAsync(connection, transaction, "internal_wake",
            receipt, cancellationToken);
        await using var append = new NpgsqlCommand("""
            UPDATE messages
            SET content=content || @addition
            WHERE run_id=@run_id AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id
              AND role='user' AND run_sequence=0
              AND octet_length(content) <= @maximum_message_bytes - octet_length(@addition);
            """, connection, transaction);
        AddActiveRunParameters(append, claim);
        append.Parameters.AddWithValue("addition", addition);
        append.Parameters.AddWithValue("maximum_message_bytes", ConversationWakeStore.MaximumMessageBytes);
        if (await append.ExecuteNonQueryAsync(cancellationToken) == 1) return true;
        await ConversationInputMutation.ClearAppendAsync(connection, transaction, cancellationToken);
        return false;
    }

    /// <summary>The last provider call of a run that reached a limit: its step limit (RunStepLimit) or a cron run's
    /// maximum duration (ScheduledRunTimeLimit). Only the step limit records a stop reason, which the transcript shows.</summary>
    internal sealed record FinalReply(string Notice, Func<Guid, string> NoticeReceipt, string ToolRejection, string? StopReason,
        string CapacityFailure, Func<string, IEnumerable<string>, string> ToolCallsFailure, Func<string, string> TextualToolCallFailure)
    {
        internal static FinalReply ForSteps(int limit) => new(RunStepLimit.Notice(limit), RunStepLimit.NoticeReceipt, RunStepLimit.ToolRejection(limit),
            RunStepLimit.StopReason,
            $"This run reached its step limit of {limit} provider calls, and Harness could not " +
            "record the final summary notice because the run's input message is at its size limit.",
            (label, tools) => RunStepLimit.ToolCallsFailure(label, limit, tools),
            label => RunStepLimit.TextualToolCallFailure(label, limit));

        internal static FinalReply ForTime(int maxRunSeconds) => new(ScheduledRunTimeLimit.Notice(maxRunSeconds), ScheduledRunTimeLimit.NoticeReceipt,
            ScheduledRunTimeLimit.ToolRejection(maxRunSeconds), null,
            $"This scheduled run reached the end of its {ScheduledRunTimeLimit.Minutes(maxRunSeconds)} limit, and Harness could not " +
            "record the final summary notice because the run's input message is at its size limit.",
            (label, tools) => ScheduledRunTimeLimit.ToolCallsFailure(label, maxRunSeconds, tools),
            label => ScheduledRunTimeLimit.TextualToolCallFailure(label, maxRunSeconds));
    }

    // Records the final-reply notice before the last provider call. A run that
    // cannot record its notice stops explicitly.
    private static async Task<string> PersistFinalReplyNoticeAsync(
        string connectionString,
        RunClaim claim,
        FinalReply final,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var runLock = new NpgsqlCommand("""
            SELECT 1 FROM runs
            WHERE id=@run_id AND owner_user_id=@owner_user_id
              AND conversation_id=@conversation_id AND status='running'
            FOR NO KEY UPDATE;
            """, connection, transaction))
        {
            AddActiveRunParameters(runLock, claim);
            if (await runLock.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("Run was no longer active while recording its final-reply notice.");
        }
        var appended = await AppendHarnessNoticeAsync(connection, transaction, claim,
            final.NoticeReceipt(claim.Id), final.Notice, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (!appended) throw new InvalidOperationException(final.CapacityFailure);
        return final.Notice;
    }

    // The final reply asked for tools: record why the run ends (the step limit's stop reason) before
    // the explicit failure that ends it.
    private static async Task<InvalidOperationException> FinalReplyFailureAsync(
        string connectionString,
        RunClaim claim,
        FinalReply final,
        string message,
        CancellationToken cancellationToken)
    {
        if (final.StopReason is { } reason)
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
            var connection = ownerDb.Connection;
            await using var stop = new NpgsqlCommand("""
                UPDATE runs SET stop_reason=@stop_reason
                WHERE id=@run_id AND owner_user_id=@owner_user_id
                  AND conversation_id=@conversation_id AND status='running';
                """, connection);
            AddActiveRunParameters(stop, claim);
            stop.Parameters.AddWithValue("stop_reason", reason);
            await stop.ExecuteNonQueryAsync(cancellationToken);
        }
        return new InvalidOperationException(message);
    }

    internal static async Task<int> PersistPartialProviderTurnAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        HarnessPartialTurn partialTurn,
        CancellationToken cancellationToken,
        bool stopped = false)
    {
        ProviderResultContract.ValidatePartialTurn(partialTurn);
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var nextSequence = runSequence;
        if (stopped)
        {
            // Nobody read the unfinished reply on a channel or a voice device, and a saved message would be sent there.
            await using var shown = new NpgsqlCommand("""
                SELECT 1 FROM runs
                WHERE id = @run_id AND owner_user_id = @owner_user_id AND conversation_id = @conversation_id AND status = 'cancelled'
                  AND channel_origin_event_id IS NULL AND esphome_voice_device_id IS NULL AND transcript_hidden_by IS NULL
                FOR NO KEY UPDATE;
                """, connection, transaction);
            AddActiveRunParameters(shown, claim);
            if (await shown.ExecuteScalarAsync(cancellationToken) is null) return nextSequence;
        }

        if (partialTurn.ReasoningContent is { Length: > 0 } reasoning)
            await InsertNativeOutputAsync(connection, transaction, claim, nextSequence++, reasoning,
                reasoning: true, cancellationToken, stopped: stopped);
        if (!string.IsNullOrWhiteSpace(partialTurn.Content))
            await InsertNativeOutputAsync(connection, transaction, claim, nextSequence++, partialTurn.Content,
                reasoning: false, cancellationToken, stopped: stopped);

        await transaction.CommitAsync(cancellationToken);
        return nextSequence;
    }

    // The Stop is already recorded and the run's own token cancelled, so this has its own short time limit; the Stop stays the
    // run's outcome if saving fails.
    private static async Task SaveStoppedOutputAsync(string connectionString, RunClaim claim, int runSequence,
        HarnessPartialTurn partial, ILogger<RunWorker>? logger)
    {
        if (IsEmptyPartial(partial)) return;
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await PersistPartialProviderTurnAsync(connectionString, claim, runSequence, partial, bound.Token, stopped: true); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning(exception, "Run {RunId}: the reply it was stopped in could not be saved", claim.Id);
        }
    }

    private static async Task PersistSuccessAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        string content,
        Guid? pendingQuestionExecutionId,
        CancellationToken cancellationToken,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal,
        string? stopReason = null,
        // The agent ended the turn itself: not a wait, a question or a limit, which say when it goes on.
        bool finalReply = false)
    {
        const string completeSql = """
            UPDATE runs
            SET status = 'succeeded', completed_at = GREATEST(clock_timestamp(), started_at), error = NULL,
                stop_reason = @stop_reason
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """;

        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await InsertNativeOutputAsync(connection, transaction, claim, runSequence, content, reasoning: false, cancellationToken);
        await CaptureAssistantUsageAsync(connection, transaction, claim, runSequence, cancellationToken);

        if (pendingQuestionExecutionId is { } asked)
            await PendingUserQuestionStore.AddAsync(connection, transaction, claim, asked, cancellationToken);

        await using (var complete = new NpgsqlCommand(completeSql, connection, transaction))
        {
            complete.Parameters.Add("stop_reason", NpgsqlDbType.Text).Value = (object?)stopReason ?? DBNull.Value;
            complete.Parameters.AddWithValue("run_id", claim.Id);
            complete.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
            complete.Parameters.AddWithValue("conversation_id", claim.ConversationId);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Run was no longer active while completing it.");
            }
        }
        if (finalReply) await ConversationGoals.FinishTurnAsync(connection, transaction, claim, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        voiceOutboxWakeSignal?.RunCommitted();
    }

    private static async Task AttachPendingAssistantFilesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RunClaim claim,
        Guid messageId,
        int assistantRunSequence,
        CancellationToken cancellationToken)
    {
        var pending = new List<(Guid Id, long ByteLength)>();
        await using (var select = new NpgsqlCommand(BackgroundFiles.PendingSql, connection, transaction))
        {
            AddActiveRunParameters(select, claim);
            select.Parameters.AddWithValue(
                "assistant_run_sequence", assistantRunSequence);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                // A file made in the background that does not fit any more goes with the message after this one.
                if (!reader.GetBoolean(2) || BackgroundFiles.Fits(pending.Count, pending.Sum(item => item.ByteLength), reader.GetInt64(1)))
                    pending.Add((reader.GetGuid(0), reader.GetInt64(1)));
        }
        if (pending.Count == 0) return;
        if (pending.Count > AttachmentLimits.MaxFilesPerTurn
            || pending.Sum(item => item.ByteLength) > AttachmentLimits.MaxTurnBytes)
            throw new InvalidOperationException(
                "Pending assistant attachments exceeded the message delivery limit.");

        await using var attach = new NpgsqlCommand("""
            UPDATE message_attachments attachment
            SET message_id=@message_id,
                ordinal=ordered.ordinal - 1,
                attached_at=clock_timestamp()
            FROM unnest(@attachment_ids::uuid[]) WITH ORDINALITY ordered(id, ordinal)
            WHERE attachment.id=ordered.id
              AND attachment.owner_user_id=@owner_user_id
              AND attachment.conversation_id=@conversation_id
              AND attachment.message_id IS NULL
              AND attachment.source_tool_execution_id IS NOT NULL;
            """, connection, transaction);
        attach.Parameters.AddWithValue("message_id", messageId);
        attach.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        attach.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        attach.Parameters.AddWithValue(
            "attachment_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
            pending.Select(item => item.Id).ToArray());
        if (await attach.ExecuteNonQueryAsync(cancellationToken) != pending.Count)
            throw new InvalidOperationException(
                "Pending assistant attachments changed while being associated.");
    }

    private static void LogProviderTurn(ILogger<RunWorker>? logger, Guid runId, HarnessTurnResult turn)
    {
        if (logger?.IsEnabled(LogLevel.Information) != true) return;
        // Per-turn values, not run totals. Missing provider measurements remain unknown.
        logger.LogInformation(
            "Run {RunId} provider turn finished with reason {FinishReason} and {ToolCallCount} deferred tool calls; " +
            "prompt={PromptTokens} completion={CompletionTokens} cached={CachedPromptTokens} " +
            "cache_write={CacheWritePromptTokens} context={ContextTokens}/{ContextMaximumTokens} " +
            "ttft_ms={TimeToFirstTokenMilliseconds} queue_ms={QueueTimeMilliseconds} " +
            "input_ms={InputProcessingMilliseconds} generation_ms={GenerationMilliseconds}",
            runId, turn.FinishReason, turn.ToolCalls.Count,
            turn.Usage.PromptTokens, turn.Usage.CompletionTokens, turn.Usage.CachedPromptTokens,
            turn.Usage.CacheWritePromptTokens, turn.Usage.ContextTokens, turn.Usage.ContextMaximumTokens,
            turn.ProviderMetrics?.TimeToFirstTokenMilliseconds, turn.ProviderMetrics?.QueueTimeMilliseconds,
            turn.ProviderMetrics?.InputProcessingMilliseconds, turn.ProviderMetrics?.GenerationMilliseconds);
    }

    /// <summary>What a provider turn changes in its run's row: the run's totals so far, and what the provider last measured.</summary>
    private sealed record UsageUpdate(
        bool UpdateTotals, RunUsageSnapshot Totals, long? ContextTokens, long? ContextMaximumTokens, HarnessProviderMetrics? Metrics);

    private static async Task PersistUsageAsync(
        string connectionString,
        RunClaim claim,
        UsageUpdate update,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        if (!await SaveUsageAsync(ownerDb.Connection, claim, update, cancellationToken))
            throw new InvalidOperationException(
                "Run was no longer active while saving provider usage and metrics.");
    }

    // The calls of a turn could not be saved, and that ends the run. What the turn used is still the run's, unless the run was
    // stopped meanwhile. In a time of its own, for the run's token may be cancelled; the first failure stays the run's outcome.
    private static async Task SaveUsageAloneAsync(string connectionString, RunClaim claim, UsageUpdate usage, ILogger<RunWorker>? logger)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, bound.Token);
            await SaveUsageAsync(ownerDb.Connection, claim, usage, bound.Token);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning(exception, "Run {RunId}: the usage of a reply whose calls were not saved could not be saved either", claim.Id);
        }
    }

    // False when the run is no longer running. The row stays locked, as by FOR NO KEY UPDATE, until the transaction ends.
    private static async Task<bool> SaveUsageAsync(
        NpgsqlConnection connection,
        RunClaim claim,
        UsageUpdate update,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE runs SET
                prompt_tokens = CASE WHEN @update_usage THEN @prompt_tokens ELSE prompt_tokens END,
                completion_tokens = CASE WHEN @update_usage THEN @completion_tokens ELSE completion_tokens END,
                total_tokens = CASE WHEN NOT @update_usage THEN total_tokens
                    WHEN @prompt_tokens IS NULL THEN NULL
                    ELSE @prompt_tokens + @completion_tokens END,
                cached_prompt_tokens = CASE WHEN @update_usage THEN @cached_prompt_tokens ELSE cached_prompt_tokens END,
                cache_write_prompt_tokens = CASE WHEN @update_usage THEN @cache_write_prompt_tokens ELSE cache_write_prompt_tokens END,
                provider_context_tokens = CASE WHEN @update_context
                    THEN @context_tokens ELSE provider_context_tokens END,
                provider_context_maximum_tokens = CASE WHEN @update_context
                    THEN @context_maximum_tokens ELSE provider_context_maximum_tokens END,
                provider_metrics = @provider_metrics
            WHERE id = @id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        command.Parameters.AddWithValue("update_usage", update.UpdateTotals);
        command.Parameters.AddWithValue("update_context",
            update.ContextTokens.HasValue && update.ContextMaximumTokens.HasValue);
        void Add(string name, long? value) => command.Parameters.AddWithValue(name, NpgsqlDbType.Bigint, (object?)value ?? DBNull.Value);
        Add("prompt_tokens", update.Totals.PromptTokens);
        Add("completion_tokens", update.Totals.CompletionTokens);
        Add("cached_prompt_tokens", update.Totals.CachedPromptTokens);
        Add("cache_write_prompt_tokens", update.Totals.CacheWritePromptTokens);
        Add("context_tokens", update.ContextTokens);
        Add("context_maximum_tokens", update.ContextMaximumTokens);
        command.Parameters.AddWithValue(
            "provider_metrics", NpgsqlDbType.Jsonb,
            (object?)ProviderTelemetryContract.SerializeMetrics(update.Metrics) ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static UsageUpdate AccumulateUsage(
        RunUsageAccumulator accumulator,
        HarnessTurnUsage usage,
        HarnessProviderMetrics? providerMetrics,
        string providerDisplayName)
    {
        ValidateProviderUsage(usage, providerDisplayName);
        ProviderTelemetryContract.ValidateMetrics(providerMetrics);
        try
        {
            var updateTotals = accumulator.TryAccumulate(usage, out var snapshot);
            return new(updateTotals, snapshot, usage.ContextTokens, usage.ContextMaximumTokens, providerMetrics);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(
                $"{providerDisplayName} cumulative token usage overflowed.", exception);
        }
    }

    private static Task AccumulateAndPersistUsageAsync(
        string connectionString,
        RunClaim claim,
        RunUsageAccumulator accumulator,
        HarnessTurnUsage usage,
        HarnessProviderMetrics? providerMetrics,
        string providerDisplayName,
        CancellationToken cancellationToken) =>
        PersistUsageAsync(connectionString, claim, AccumulateUsage(accumulator, usage, providerMetrics, providerDisplayName), cancellationToken);

    internal static void ValidateProviderUsage(
        HarnessTurnUsage? usage,
        string providerDisplayName = "Provider")
    {
        if (usage is null
            || usage.PromptTokens.HasValue != usage.CompletionTokens.HasValue
            || usage.PromptTokens is < 0
            || usage.CompletionTokens is < 0
            || usage.CachedPromptTokens is < 0
            || usage.CacheWritePromptTokens is < 0
            || usage.ContextTokens.HasValue != usage.ContextMaximumTokens.HasValue
            || usage.ContextTokens is < 0
            || usage.ContextMaximumTokens is <= 0
            || usage.ContextTokens is > ProviderTelemetryContract.MaxJsonSafeInteger
            || usage.ContextMaximumTokens is > ProviderTelemetryContract.MaxJsonSafeInteger
            || (usage.CachedPromptTokens.HasValue && !usage.PromptTokens.HasValue)
            || (usage.CacheWritePromptTokens.HasValue && !usage.PromptTokens.HasValue)
            || (usage.CachedPromptTokens is long cached
                && usage.PromptTokens is long prompt && cached > prompt)
            || (usage.CacheWritePromptTokens is long cacheWrite
                && usage.PromptTokens is long promptForWrite && cacheWrite > promptForWrite))
            throw new ProviderProtocolException(
                $"{providerDisplayName} returned invalid token usage.");
    }

    internal static void ValidateProviderTurnResult(
        HarnessTurnResult? result,
        string providerDisplayName,
        bool allowDeferredToolCalls,
        bool allowNativeIds,
        bool allowOrderedOutput)
    {
        if (result is null || result.ToolCalls is null || result.Usage is null
            || !Enum.IsDefined(result.FinishReason)
            || result.ToolCalls.Any(call => call is null)
            || (result.OrderedOutput?.Any(item => item is null) ?? false))
            throw new ProviderProtocolException(
                $"{providerDisplayName} returned an invalid turn envelope.");
        if ((result.AssistantContent is { } text && !TextBounds.IsPersistable(text))
            || (result.ReasoningContent is { } thought && !TextBounds.IsPersistable(thought))
            || (result.ContinuationId is { } continuation && !TextBounds.IsPersistable(continuation))
            || (result.NativeTurnId is { } nativeTurn && !TextBounds.IsPersistable(nativeTurn)))
            throw new ProviderProtocolException(
                $"{providerDisplayName} returned unpersistable turn text.");
        if (result.AssistantContent is { } assistantContent
            && Encoding.UTF8.GetByteCount(assistantContent) > MaxAssistantContentBytes
            || result.ReasoningContent is { } reasoningContent
            && Encoding.UTF8.GetByteCount(reasoningContent) > MaxReasoningContentBytes)
            throw new ProviderProtocolException(
                $"{providerDisplayName} returned oversized turn output.");
        foreach (var call in result.ToolCalls) ProviderResultContract.ValidateToolCall(call);
        if (result.OrderedOutput is not null)
            ProviderResultContract.ValidateOrderedOutput(result.OrderedOutput);
        ProviderTelemetryContract.ValidateMetrics(result.ProviderMetrics);
        var hasDeferredCalls = result.ToolCalls.Count != 0;
        if (result.ContextCheckpoint && (allowDeferredToolCalls || !allowOrderedOutput
            || hasDeferredCalls || result.FinishReason != HarnessFinishReason.Completed
            || !string.IsNullOrWhiteSpace(result.AssistantContent)
            || !string.IsNullOrWhiteSpace(result.ReasoningContent)
            || result.OrderedOutput is { Count: > 0 }))
            throw new ProviderProtocolException(
                $"{providerDisplayName} returned an inconsistent context checkpoint.");
        if ((hasDeferredCalls && (!allowDeferredToolCalls
                                  || result.FinishReason != HarnessFinishReason.ToolCalls))
            || (!hasDeferredCalls && result.FinishReason != HarnessFinishReason.Completed)
            || (!allowNativeIds
                && (result.ContinuationId is not null || result.NativeTurnId is not null))
            || (!allowOrderedOutput && result.OrderedOutput is not null))
            throw new ProviderProtocolException(
                $"{providerDisplayName} returned an inconsistent turn envelope.");
    }

    internal static string FailureText(Exception exception)
    {
        return exception switch
        {
            ProviderUnavailableException => Bound(exception.Message, MaxErrorLength),
            IHarnessCompletionLimitFailure limit
                when HasPartialOutput(limit.PartialTurn) =>
                $"{CompletionLimitPrefix(exception.Message)}; partial output was saved.",
            IHarnessCompletionLimitFailure =>
                $"{CompletionLimitPrefix(exception.Message)}; no partial output was available.",
            OperationCanceledException when exception is IHarnessProviderStreamFailure failure
                && HasPartialOutput(failure.PartialTurn) => "Provider call timed out; partial output was saved.",
            OperationCanceledException when exception is IHarnessProviderStreamCancellation =>
                "Provider call timed out.",
            ProviderCallTimeoutException { Attempts: > 1 } timeout =>
                $"Provider call timed out (after {timeout.Attempts} attempts).",
            ProviderCallTimeoutException =>
                "Provider call timed out.",
            TimeoutException when exception is IHarnessProviderStreamFailure timeoutFailure
                && HasPartialOutput(timeoutFailure.PartialTurn) =>
                "Provider call timed out; partial output was saved.",
            TimeoutException => "Provider call timed out.",
            OperationCanceledException => "Run was cancelled.",
            ForegroundSettlementException => Bound(exception.Message, MaxErrorLength),
            OwnerRuntimeUnavailableException => Bound(exception.Message, MaxErrorLength),
            InvalidOperationException => Bound(exception.Message, MaxErrorLength),
            _ => "Run failed unexpectedly."
        };
    }

    // A provider can end its turn (finish_reason stop) after reasoning without an
    // answer or tool call. The run still fails, but its billed reasoning is durable.
    internal static string EmptyTerminalResponseMessage(string providerLabel, bool reasoningSaved) =>
        reasoningSaved
            ? $"{providerLabel} returned an empty terminal assistant response after reasoning; partial output was saved."
            : $"{providerLabel} returned an empty terminal assistant response.";

    private static bool HasPartialOutput(HarnessPartialTurn partialTurn) =>
        !string.IsNullOrWhiteSpace(partialTurn.Content)
        || partialTurn.ReasoningContent is { Length: > 0 };

    private static string CompletionLimitPrefix(string message) =>
        message.EndsWith('.') ? message[..^1] : message;

    /// <summary>How one accepted call of a provider turn may run beside its neighbours.</summary>
    internal enum ToolCallConcurrency
    {
        /// <summary>Runs alone, in call order: a serial barrier.</summary>
        Exclusive,
        /// <summary>A pure read (or a call with an argument error, which runs nothing); consecutive ones run together.</summary>
        ConcurrentRead,
        /// <summary>A foreground exec the model marked parallel; consecutive ones run together.</summary>
        ParallelExec
    }

    // Bounds one read wave's database connections and outbound requests; a larger group runs in turns.
    internal const int MaxConcurrentReadCalls = 8;

    // The real classification of one provider call, for contract tests (like AdmitToolCall).
    internal static ToolCallConcurrency ConcurrencyOf(HarnessToolCall call, IReadOnlyList<HarnessToolDefinition> advertised,
        Guid? defaultNodeId = null) => CallConcurrency(ParseProviderToolCall(call, "test", advertised), defaultNodeId);

    private static ToolCallConcurrency CallConcurrency(ParsedToolCall call, Guid? defaultNodeId)
    {
        if (call.ArgumentError is not null) return ToolCallConcurrency.ConcurrentRead;
        if (call.Command is not null && !call.Background && call.Parallel) return ToolCallConcurrency.ParallelExec;
        // A node-capable call joins a read wave only when it certainly runs on Harness: device calls stay serial.
        if (call.Node is { } node && (node.Node is not null || node.Shell is not null || node.Cwd is not null
                || node.Directory is not null || defaultNodeId is not null))
            return ToolCallConcurrency.Exclusive;
        // Each of these reads state and writes only its own receipt. Nested-instruction delivery for the
        // file reads is claimed atomically per directory; web search paces its own network; language
        // sessions serve concurrent users behind their document gate. An exec_status that waits is a
        // synchronization point: the calls after it read what the job left behind, so it stays serial.
        return call.ReadFile is not null || call.FileList is not null || call.FileSearch is not null
            || call.WebFetch is not null || call.WebSearch is not null || call.Ebay is not null
            || call.Search is not null || call.Get is not null || call.MemoryList is not null || call.CronList is not null
            || call.ExecStatusJobId is not null && call.ExecStatusWaitSeconds == 0 || call.ExecHistory is not null
            || call.Navigate is not null || call.Diagnostics is { Scope: not LanguageTools.ProjectScope }
            ? ToolCallConcurrency.ConcurrentRead
            : ToolCallConcurrency.Exclusive;
    }

    // Runs a wave with at most `limit` calls at once; a call with an argument error runs nothing (null result).
    // Web Search (as many as the provider takes at once) and web_fetch (WebFetchService.MaximumConcurrent) queue their calls inside
    // each call's own deadline, and memory_search embeds its query within a 2 s budget. Run serially, no call of
    // this run queued behind its siblings there, so siblings beyond those lanes wait here instead, before their
    // deadline starts. Calls are admitted in call order: a running call waits only on earlier calls (its lane, or
    // its turn to deliver instructions), which already hold their slots, so the wave always progresses. A
    // cancelled wave admits nothing further; unadmitted calls stay pending, as in serial execution.
    private static async Task<ExecutedToolResult?[]> ExecuteWaveAsync(ToolExecutionContext context, ParsedToolCall[] wave,
        int limit, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(limit, limit);
        var searches = new List<Task>();
        using var memoryLane = new SemaphoreSlim(1, 1);
        using var fetchLanes = new SemaphoreSlim(WebFetchService.MaximumConcurrent, WebFetchService.MaximumConcurrent);
        var order = new InstructionDeliveryOrder(wave.Where(call => call.ArgumentError is null
            && (call.ReadFile is not null || call.FileList is not null)).Select(call => call.ExecutionId));
        var waveContext = order.IsEmpty ? context : context with { InstructionOrder = order };
        var results = new ExecutedToolResult?[wave.Length];
        var running = new List<Task>(wave.Length);
        for (var index = 0; index < wave.Length && !cancellationToken.IsCancellationRequested; index++)
        {
            var call = wave[index];
            if (call.ArgumentError is not null) continue;
            // Not a lane of fixed width: the first answer tells how many searches the provider takes at once.
            while (call.WebSearch is not null && searches.Count >= (context.WebSearch?.ConcurrentRequests ?? 1))
                searches.Remove(await Task.WhenAny(searches));
            var lane = call.WebFetch is not null ? fetchLanes : call.Search is not null ? memoryLane : null;
            // Not cancellable: a cancelled run's running calls end promptly and free what is awaited here.
            if (lane is not null) await lane.WaitAsync(CancellationToken.None);
            await slots.WaitAsync(CancellationToken.None);
            if (cancellationToken.IsCancellationRequested)
            {
                slots.Release();
                lane?.Release();
                break;
            }
            var slot = index;
            running.Add(RunAsync(call, lane, slot));
            if (call.WebSearch is not null) searches.Add(running[^1]);
        }
        await Task.WhenAll(running);
        cancellationToken.ThrowIfCancellationRequested();
        return results;

        async Task RunAsync(ParsedToolCall call, SemaphoreSlim? lane, int slot)
        {
            try { results[slot] = await ExecuteAcceptedToolAsync(waveContext, call, cancellationToken); }
            finally
            {
                order.Done(call.ExecutionId);
                slots.Release();
                lane?.Release();
            }
        }
    }

    // Which file read of a wave delivers a nested AGENTS.md (claimed per directory) follows call order, as it did
    // serially: each such call claims only after the previous one has claimed or finished.
    private sealed class InstructionDeliveryOrder
    {
        private readonly Dictionary<Guid, (Task Previous, TaskCompletionSource Own)> _turns = [];

        internal InstructionDeliveryOrder(IEnumerable<Guid> executionIds)
        {
            var previous = Task.CompletedTask;
            foreach (var id in executionIds)
            {
                var own = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _turns[id] = (previous, own);
                previous = own.Task;
            }
        }

        internal bool IsEmpty => _turns.Count == 0;

        internal Task WaitTurnAsync(Guid executionId, CancellationToken cancellationToken) =>
            _turns.TryGetValue(executionId, out var turn) ? turn.Previous.WaitAsync(cancellationToken) : Task.CompletedTask;

        internal void Done(Guid executionId)
        {
            if (_turns.TryGetValue(executionId, out var turn)) turn.Own.TrySetResult();
        }
    }

    private static string Bound(string value, int length) =>
        TextBounds.BoundDiagnostic(value, length);

    // What a native adapter wraps around the message list it receives (CodexMessageTranslator, ClaudeCodeRuntime.Input).
    private static IReadOnlyList<ContextWireText> NativeWireTexts(string providerType, bool checkpointResume, string? continuationId,
        IReadOnlyList<HarnessMessage> messages)
    {
        var texts = new List<ContextWireText>();
        if (checkpointResume)
            texts.Add(new("native", "Checkpoint resume input", "native_input", providerType == ProviderTypes.ClaudeCode
                ? ClaudeCodeRuntime.ContextCheckpointResumeInput : CodexMessageTranslator.ContextCheckpointResumeInput));
        if (providerType == ProviderTypes.ClaudeCode && continuationId is null
            && SkillContextProjection.ForProvider(messages).Count(message => message.Kind is not (HarnessMessageKind.Instruction or HarnessMessageKind.RuntimeInstruction)) > (checkpointResume ? 0 : 1))
            texts.Add(new("native", "Fresh-session history wrapper", "native_input",
                ClaudeCodeRuntime.SettledContextHeader + "\n(prior messages as JSON)\n" + ClaudeCodeRuntime.CurrentRequestHeader));
        return texts;
    }

    internal sealed record RunClaim(Guid Id, Guid OwnerUserId, Guid ConversationId,
        Guid ProviderId, string ProviderName, string ProviderType, Uri? ProviderBaseUrl,
        string ProviderModel, string? ProviderReasoningEffort, TimeSpan ProviderRequestTimeout,
        string ProviderConfigurationJson = "{}", Guid AgentId = default,
        bool Isolated = false, Guid? ParentConversationId = null, int? StepLimit = null,
        // CompactedHistoryPayload.OmitSql for the run's scope at claim: the run's first context load
        // omits compacted-prefix payloads. A form choice only; never a correctness input.
        bool OmitCompactedPayloads = false,
        // The run's node snapshot (companion specification 17.2): null means Harness. In a project it is the device the
        // user chose, which only the device tools use without a node argument (NodeScopes.Project).
        Guid? DefaultNodeId = null, string NodeScope = NodeScopes.AnyDevice,
        // Tools an Administrator switched off for the run's channel binding (ChannelToolSwitches), as claimed.
        IReadOnlySet<string>? DisabledToolSet = null,
        // The conversation is a cron job's own (CronJobStore creates one per job): only such a run's end can let the
        // scheduler queue a pending occurrence or the retirement worker retire a finished one-shot job.
        bool CronConversation = false,
        // A run claimed again after a provider outage: what its paused execution kept in memory (ProviderOutage.cs), as
        // stored. Read through Resume inside the run's execution, so an unreadable record fails that run, not the worker.
        string? ResumeStateJson = null,
        // A member below the nesting limit when it was created (team_members.delegates): it has the subagent tool.
        bool MemberDelegates = false,
        // A cron job's run: when the scheduler cancels it (started_at + max_run_duration_seconds) and that duration
        // (ScheduledRunTimeLimit).
        DateTime? CronDeadline = null, int? CronMaxRunSeconds = null,
        // A subagent child's team: the conversation at its root (team_members.team_conversation_id).
        Guid? TeamConversationId = null,
        // An agent's heartbeat (AgentHeartbeat.cs): its requests go behind the conversations people wait for, as a subagent's do.
        bool Heartbeat = false,
        // The agent's setting when the run started: a foreground command still running after this long moves to the background.
        int? BackgroundAfterSeconds = null)
    {
        // The provider as snapshotted at admission.
        internal ProviderConfig Provider => new(ProviderId, OwnerUserId, ProviderName, ProviderType, ProviderBaseUrl, ProviderModel,
            ProviderRequestTimeout, Enabled: true, DisplayOrder: 0, ConfigurationJson: ProviderConfigurationJson);
        // Where a command or file tool runs that names no node: in a project always on Harness, in the worktree.
        internal Guid? CommandNodeId => NodeScopes.InProject(NodeScope) ? null : DefaultNodeId;
        internal DateTime? CronWrapUpAt => ScheduledRunTimeLimit.WrapUpAt(CronDeadline, CronMaxRunSeconds);
        // The run's provider calls in usage statistics: a subagent member's, a cron job's or ordinary chat.
        internal ProviderCallAttribution UsageAttribution => ProviderCallAttribution.For(OwnerUserId,
            IsSubagent ? ProviderCallPurpose.Subagent : CronConversation ? ProviderCallPurpose.Cron : ProviderCallPurpose.Chat);
        internal RunResumeState? Resume => ResumeStateJson is null ? null : RunResumeState.Parse(ResumeStateJson);
        internal IReadOnlySet<string> DisabledTools => DisabledToolSet ?? ChannelToolSwitches.Empty;
        // A subagent child's run: its parent conversation lists it (SubagentStore.ReadListAsync).
        internal bool IsSubagent => ParentConversationId is not null;
    }
    internal sealed class ProviderCallTimeoutException(Exception innerException, int attempts = 1) : OperationCanceledException(
        "The provider call timed out before its stream completed.", innerException)
    {
        // Including retries of a timeout before any output (ProviderTransientRetry).
        internal int Attempts { get; } = attempts;
    }

    private sealed class RunUsageAccumulator
    {
        private long promptTokens;
        private long completionTokens;
        private long cachedPromptTokens;
        private long cacheWritePromptTokens;
        private bool usageKnown = true;
        private bool cachedUsageKnown = true;
        private bool cacheWriteUsageKnown = true;

        // A resumed run continues its paused execution's totals, so no call is counted twice or dropped.
        internal static RunUsageAccumulator Restore(RunResumeUsage? usage) => usage is null ? new() : new()
        {
            promptTokens = usage.Prompt,
            completionTokens = usage.Completion,
            cachedPromptTokens = usage.Cached,
            cacheWritePromptTokens = usage.CacheWrite,
            usageKnown = usage.Known,
            cachedUsageKnown = usage.CachedKnown,
            cacheWriteUsageKnown = usage.CacheWriteKnown
        };

        internal RunResumeUsage Capture() => new()
        {
            Prompt = promptTokens,
            Completion = completionTokens,
            Cached = cachedPromptTokens,
            CacheWrite = cacheWritePromptTokens,
            Known = usageKnown,
            CachedKnown = cachedUsageKnown,
            CacheWriteKnown = cacheWriteUsageKnown
        };

        internal bool TryAccumulate(HarnessTurnUsage usage, out RunUsageSnapshot snapshot)
        {
            if (!usageKnown)
            {
                snapshot = default;
                return false;
            }
            if (usage.PromptTokens is not long prompt
                || usage.CompletionTokens is not long completion)
            {
                usageKnown = false;
                snapshot = new(null, null, null, null);
                return true;
            }
            promptTokens = checked(promptTokens + prompt);
            completionTokens = checked(completionTokens + completion);
            _ = checked(promptTokens + completionTokens);
            if (cachedUsageKnown && usage.CachedPromptTokens is long cached)
                cachedPromptTokens = checked(cachedPromptTokens + cached);
            else
                cachedUsageKnown = false;
            if (cacheWriteUsageKnown && usage.CacheWritePromptTokens is long cacheWrite)
                cacheWritePromptTokens = checked(cacheWritePromptTokens + cacheWrite);
            else
                cacheWriteUsageKnown = false;
            snapshot = new(
                promptTokens,
                completionTokens,
                cachedUsageKnown ? cachedPromptTokens : null,
                cacheWriteUsageKnown ? cacheWritePromptTokens : null);
            return true;
        }
    }

    /// <summary>The instance's settings as a run's own preparation reads them: once per step (StepRead).</summary>
    private sealed class StepSettings(IRuntimeSettingsAccessor settings) : IRuntimeSettingsAccessor
    {
        private readonly StepRead<RuntimeSettings> read = new(settings.GetAsync);

        internal void Begin(CancellationToken cancellationToken) => read.Begin(cancellationToken);

        public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default) => read.GetAsync(cancellationToken);
    }

    /// <summary>
    /// The statistics of a run's last provider call, written beside the run. The run waits for them before its next call and
    /// before its end, so one write at most is open and an ended run has all of its calls.
    /// </summary>
    private sealed class CallStatistics : IAsyncDisposable
    {
        private Task _write = Task.CompletedTask;

        internal void Started(Task write) => _write = write;

        internal Task WrittenAsync() => _write;

        public ValueTask DisposeAsync() => new(_write);
    }

    private readonly record struct RunUsageSnapshot(
        long? PromptTokens,
        long? CompletionTokens,
        long? CachedPromptTokens,
        long? CacheWritePromptTokens);
    internal static List<HarnessMessage> SelectNativeTurnMessages(
        IReadOnlyList<HarnessMessage> durableTranscript,
        IReadOnlyList<HarnessMessage> currentRunMessages,
        string? continuationId)
    {
        var selected = continuationId is null ? durableTranscript : currentRunMessages;
        if (selected.Count == 0)
            throw new InvalidOperationException("Provider turn has no new input for its native continuation.");
        return selected.ToList();
    }

    internal sealed record RunContext(
        Guid AgentId,
        List<HarnessMessage> Messages,
        List<HarnessMessage> CurrentRunMessages,
        string? ProviderContinuationId,
        string? ProviderContinuationFingerprint,
        string? ProviderContinuationForkTurnId,
        ActiveConversationCompaction? Compaction,
        IReadOnlyList<HarnessDurableMessage> DurableMessages,
        IReadOnlyList<HarnessDurableToolExecution> DurableTools,
        ProviderReasoningReplayPolicy ReplayPolicy, Guid ScopeId,
        string StatusWindow, Guid StatusAnchor, bool StatusRecorded,
        IReadOnlyList<RuntimeStatusFrame> Frames,
        // The agent's own prompt (agents.system_prompt) the system instruction was built from.
        string AgentSystemPrompt,
        // That system instruction for given MCP server instructions, the one part of it that can change during the run.
        Func<string?, string> SystemPrompt,
        // CompactedHistoryPayload.OmitSql for this scope as of this load: the next load's form.
        bool OmitCompactedPayloads = false,
        // The run's multi-user channel decision (MultiUserChannel.LoadAsync), made once at claim.
        bool MultiUserChannel = false,
        // The run is a coding conversation's main agent with the subagent tool (CodingLead); it leads (Lead) unless the user wants none.
        bool MainAgent = false,
        // That lead keeps a task ledger (TaskLedger).
        bool Ledger = false,
        // What the user switched among the MCP tools since the last run (McpRunSelection.SinceLastRunAsync).
        string? McpChange = null,
        // The first turn that a branch runs itself (ConversationBranchNote).
        bool FirstOfBranch = false,
        // The user's number of subagents (SubagentNumber); null for a subagent and without the subagent tool.
        SubagentNumber.State? Subagents = null,
        // Which of its questions the user has not answered (PendingUserQuestionStore.NoticeAsync).
        string? OpenQuestions = null,
        // An earlier maintenance failure is still open (ConversationMaintenanceFailures): the next pass that succeeds resolves it.
        bool MaintenanceFailed = false,
        // What the run's new status says of the task ledger and the user's goal; null without the ledger and once that status is recorded.
        TaskLedgerStatus? LedgerStatus = null)
    {
        internal int SubagentLimit => Subagents?.Current ?? SubagentNumber.Automatic;
        internal bool Lead => MainAgent && SubagentLimit != 0;

        // The team lines (SubagentStore.TeamStatusAsync) join the status when it is first created for the run.
        internal RuntimeStatusSink StatusSink(string connectionString, RunClaim claim, bool datesPrompt = false) =>
            new(claim.OwnerUserId, StatusAnchor, StatusRecorded, (systemRole, content, token) => RuntimeStatusFrames.RecordAsync(
                connectionString, claim, ScopeId, StatusWindow, StatusAnchor, systemRole, content, token),
                (reserved, token) => SubagentStore.TeamStatusAsync(connectionString, claim, MainAgent, Ledger, token, SubagentLimit, LedgerStatus?.Shown, reserved),
                (team, token) => SubagentStore.RecordDigestAsync(connectionString, claim, team, token), MultiUserChannel,
                claim.CronDeadline is { } deadline && claim.CronMaxRunSeconds is { } seconds
                    ? ScheduledRunTimeLimit.StatusLine(deadline, seconds, InstanceTimeZone.Current) : null, McpChange, datesPrompt, OpenQuestions,
                FirstOfBranch ? BranchNote : null, LedgerStatus,
                (replaced, token) => ConversationGoals.RecordToldAsync(connectionString, claim, replaced, token));

        /// <summary>What a branch's first turn is told. Both chats have the open items of the ledger now; a lead's parts are its own work.</summary>
        internal string BranchNote => !Ledger && LedgerStatus?.HasOpen == true ? $"{ConversationBranchNote.Text} {TaskLedgerTexts.Branch}" : ConversationBranchNote.Text;
    }
    internal sealed record PreparedPrompt(
        List<HarnessMessage> Messages,
        int MaxCompletionTokens);
    private sealed record ToolCall(string ProviderCallId, string Name, string ArgumentsJson);
    private sealed record ParsedToolCall(
        ToolCall Call,
        string? Command,
        FileTools.ReadFileArguments? ReadFile,
        FileTools.EditFileArguments? EditFile,
        MemoryTools.MemorySearchArguments? Search,
        MemoryTools.MemoryGetArguments? Get,
        MemoryTools.MemoryEditArguments? Edit,
        string? ArgumentError = null,
        Guid ExecutionId = default,
        bool Background = false,
        // With Background: the turn ends once the calls of its step have run (BackgroundStart).
        bool Yields = false,
        bool Parallel = false,
        int? TimeoutSeconds = null,
        bool SteerOnComplete = false,
        int? MaxOutputBytes = null,
        Guid? ExecStatusJobId = null,
        int ExecStatusWaitSeconds = 0,
        int ExecStatusTailBytes = ExecJobStore.TailBytes,
        bool ExecStatusWaitForStart = false,
        Guid? ExecCancelJobId = null,
        FileTools.CreateFileArguments? CreateFile = null,
        ExecHistoryTool.Arguments? ExecHistory = null,
        ExecInteractiveTool.Arguments? Interactive = null,
        CronTools.ListArguments? CronList = null,
        CronTools.EditArguments? CronEdit = null,
        FileTools.ListFileArguments? FileList = null,
        FileTools.SearchFileArguments? FileSearch = null,
        AskUserTool.Arguments? AskUser = null,
        YieldUntilTool.Arguments? YieldUntil = null,
        PlaywrightPageTool.Arguments? Playwright = null,
        AttachFileArguments? Attachment = null,
        TextToSpeechArguments? TextToSpeech = null,
        ImageToolArguments? Image = null,
        ProviderAudioGenerationRequest? AudioGeneration = null,
        bool ContextStatus = false,
        ContextCompactArguments? ContextCompact = null,
        MemoryTools.MemoryListArguments? MemoryList = null,
        string? MediaViewPath = null,
        SkillLookupTool.Arguments? SkillLookup = null,
        SkillSaveTool.Arguments? SkillSave = null,
        SubagentTools.Arguments? Subagent = null,
        TaskLedgerTool.Arguments? Ledger = null,
        WebSearchTool.Arguments? WebSearch = null,
        WebFetchTool.Arguments? WebFetch = null,
        CloakToolArguments? Cloak = null,
        ToolCallCorrection? Correction = null,
        GitTools.Arguments? Git = null,
        LanguageTools.DiagnosticsArguments? Diagnostics = null,
        LanguageTools.NavigateArguments? Navigate = null,
        McpToolBinding? Mcp = null,
        NodeArguments? Node = null,
        SshTool.Arguments? Ssh = null,
        EbayTool.Arguments? Ebay = null);
    private sealed record ExecutedToolResult(
        string Content,
        bool Success,
        string? TerminalContent = null,
        HarnessImageInput? Image = null,
        HarnessVideoInput? Video = null,
        HarnessAudioInput? Audio = null,
        // Its command goes on as a background job; the rest of its step does not start (AfterMovedCommand).
        bool Moved = false,
        // It started in the background and its turn ends to wait for it (BackgroundStart).
        bool Yields = false,
        // It asked the user: the run ends, and the call waits for its answer (PendingUserQuestionStore).
        bool Asked = false);
    private sealed record CronToolExecutionResult(string Content, bool Success, string? Error);
    private sealed record ToolExecutionContext(
        string ConnectionString,
        RunClaim Claim,
        Guid AgentId,
        ExecutionRoot Root,
        ExecJobStore? ExecJobStore,
        IRuntimeSettingsAccessor? RuntimeSettingsAccessor,
        MemoryStore? MemoryStore,
        MemoryWikiStore? MemoryWikiStore,
        MemoryEditQueue? MemoryEditQueue,
        AssistantDeltaBroadcaster? DeltaBroadcaster,
        IExecRuntime? ExecRuntime,
        ILogger<RunWorker>? Logger,
        ProviderConfig Provider,
        CronJobStore? CronJobStore,
        IProviderRegistryReader? ProviderRegistry,
        CronJobWakeSignal? CronJobWakeSignal,
        TimeProvider TimeProvider,
        ConversationWakeStore? ConversationWakeStore,
        AssistantAttachmentService? AssistantAttachments,
        ContextToolSession? ContextTools = null,
        bool SupportsImageToolResults = false,
        MediaViewBudget? MediaBudget = null,
        bool SupportsVideoToolResults = false,
        SkillStore? Skills = null,
        IReadOnlyList<HarnessMessage>? CurrentPrompt = null,
        SubagentStore? Subagents = null,
        IReadOnlySet<SkillRevisionIdentity>? KnownSkillRevisions = null,
        WebSearchService? WebSearch = null,
        WebFetchService? WebFetch = null,
        ICloakToolService? CloakTools = null,
        bool SupportsAudioToolResults = false,
        IProviderPromptMetricsCapability? PromptMetrics = null,
        IReadOnlyList<HarnessToolDefinition>? AdvertisedTools = null,
        bool NativeContinuation = false,
        ToolCallPolicyChain? ToolPolicy = null,
        CodingRunSession? Coding = null,
        LanguageToolService? LanguageTools = null,
        McpToolExecutor? Mcp = null,
        NodeRunSession? Nodes = null,
        MediaAdmission? Media = null,
        ProviderMediaLimits? ModelMediaLimits = null,
        MediaMemoryLeases? MediaLeases = null,
        SshService? Ssh = null,
        // The provider model's reasoning efforts, which subagent create accepts (HarnessProviderModelSupport).
        IReadOnlyList<string>? ReasoningEfforts = null,
        // Every tool waits for the owner's startup recovery (ExecuteAcceptedToolAsync).
        IOwnerRuntimes? OwnerRuntimes = null,
        EbayService? Ebay = null,
        // In a read wave: decides, in call order, which call delivers a nested instruction file.
        InstructionDeliveryOrder? InstructionOrder = null,
        ForegroundCommands? ForegroundCommands = null,
        bool AfterMovedCommand = false)
    {
        internal string Workspace => Root.ServerPath;
        // What this run's provider and model may be sent (companion specification 16.3).
        internal EffectiveMediaLimits MediaLimits => global::MediaLimits.Resolve(Provider.ConfigurationJson, ModelMediaLimits);
    }

    private sealed class ContextToolSession(
        ContextStatusService? statusService, RunContext context, bool nativeContinuation, TimeProvider timeProvider,
        bool maintenanceAvailable)
    {
        internal ContextStatusService? StatusService { get; } = statusService;
        internal RunContext Context { get; set; } = context;
        internal bool NativeContinuation { get; } = nativeContinuation;
        internal bool MaintenanceAvailable { get; } = maintenanceAvailable;
        internal ContextRequestMeasurement? Measurement { get; private set; }
        internal ParsedToolCall? Pending { get; set; }
        // The run's coding context (worktree roots only); set once the root is resolved.
        internal CodingRunSession? Coding { get; set; }
        internal ConversationCompactionOutcome? PreviousNoOp { get; set; }
        private int _requestSequence;

        internal void RecordMeasurement(int prompt, int maximum, int reserved) =>
            Measurement = new(++_requestSequence, timeProvider.GetUtcNow(), prompt, maximum,
                "tokens", reserved, IsExact: true);

        internal void RecordNativeMeasurement(long occupied, long capacity) =>
            Measurement = new(++_requestSequence, timeProvider.GetUtcNow(), occupied, capacity,
                "tokens", null, IsExact: false, IsProviderReported: true);
        internal void ResetMeasurement() => Measurement = null;
    }

    private static async Task<RunContext> CompleteContextCheckpointAsync(
        string connectionString, RunClaim claim, ProviderConfig provider,
        Func<RunContext, CancellationToken, Task<RunContext>> deliverFrames, ContextToolSession session, ConversationCompactionMaintenance? maintenance,
        AssistantDeltaBroadcaster? broadcaster, CancellationToken cancellationToken)
    {
        var call = session.Pending
            ?? throw new InvalidOperationException("No context checkpoint was requested.");
        var outcome = maintenance is null
            ? new ConversationCompactionOutcome("failed", "Conversation compaction is unavailable.")
            : await maintenance.CompactAsync(claim.OwnerUserId, claim.ConversationId, claim.Id,
                provider, call.ContextCompact!.Hint, cancellationToken, session.Context.OmitCompactedPayloads);
        await PersistStructuredToolCompletedAsync(connectionString, claim, call.ExecutionId,
            ToolResultNote.Append(JsonSerializer.Serialize(outcome, ContextTools.JsonOptions), call.ContextCompact!.Note),
            outcome.Status == "failed" ? "execution_failed" : "succeeded",
            outcome.Status == "failed" ? outcome.Reason : null, cancellationToken);
        session.Pending = null;
        // Reuse a no-op until another completed iteration changes the candidates.
        if (outcome.Status is "not_needed" or "no_eligible_history")
            session.PreviousNoOp = outcome with { Reason = outcome.Reason + " Already evaluated at this checkpoint; continue work before retrying." };
        session.Context = await LoadContextAsync(connectionString, claim, cancellationToken,
            replayPolicy: session.Context.ReplayPolicy,
            maximumContentBytes: HarnessProviderLimits.ConversationContextContentBytes(session.NativeContinuation),
            omitCompactedPayloads: outcome.Status == "compacted" || session.Context.OmitCompactedPayloads);
        // Only an adopted compaction starts a new window; otherwise this run's
        // earlier requests already carried its input unchanged.
        if (outcome.Status == "compacted")
            session.Context = await deliverFrames(session.Context, cancellationToken);
        session.ResetMeasurement();
        broadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
        return session.Context;
    }
}
