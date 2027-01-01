using Npgsql;
using NpgsqlTypes;

// The commands Harness itself provides on every surface. Each handler receives an
// already authorized route (except /new, see CommandAuthorization.Handler) and re-reads
// it under lock through the surface's authority before mutating anything.
internal sealed class BuiltInCommands(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters,
    RunCancellationCoordinator cancellationCoordinator,
    AssistantDeltaBroadcaster broadcaster,
    ChannelTypingWakeSignal typingWakeSignal,
    ChannelActivityWakeSignal activityWakeSignal,
    SubagentWakeSignal subagentWakeSignal,
    IChannelConversationControl conversationControl,
    ManualConversationCompactionService manualCompaction,
    TimeProvider timeProvider) : ICommandModule
{
    internal const string NewConversationTitle = "New conversation";

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // A delegated child transcript is continued through its parent; it only reports.
    private static readonly CommandAvailability NotSubagentChild =
        (route, _, _) => ValueTask.FromResult(!route.IsSubagentChild);

    public IEnumerable<CommandDefinition> Commands =>
    [
        new("new", "Start a fresh Harness conversation", CommandKind.Control, NewAsync,
            Availability: NotSubagentChild, HelpSummary: "start a fresh conversation",
            Authorization: CommandAuthorization.Handler),
        new("stop", "Stop the active Harness response", CommandKind.Control, StopAsync,
            new("scope", "all also stops the subagents still working", "[all]"),
            Aliases: [new("cancel", "Cancel the active Harness response")],
            HelpSummary: "stop the active response; all also stops its subagents"),
        new("model", "Show or select the Harness model", CommandKind.Control, ModelAsync,
            new("model", "Exact provider model ID; omit to show models", "[exact-model-id]"),
            Availability: NotSubagentChild, HelpSummary: "show or select the model"),
        new("think", "Show or select the thinking level", CommandKind.Control, ThinkAsync,
            new("level", "Exact thinking level; use default to reset", "[level|default]"),
            Availability: NotSubagentChild, HelpSummary: "show or select the thinking level"),
        new("status", "Show the current Harness conversation status", CommandKind.Control, StatusAsync,
            HelpSummary: "show this conversation's status"),
        new("help", "Show available Harness commands", CommandKind.Control, HelpAsync,
            HelpSummary: "show this message"),
        // LongRunning: a channel waits for the compaction it started, so its reply says how it ended (CompactAsync).
        new("compact", "Summarize older conversation history now", CommandKind.Control, CompactAsync,
            Availability: NotSubagentChild, HelpSummary: "summarize older history now", LongRunning: true),
        new("init", "Create or improve AGENTS.md for this workspace", CommandKind.Turn, InitAsync,
            new("focus", "Optional focus or constraints for AGENTS.md", "[focus]"),
            Availability: NotSubagentChild, HelpSummary: "create or improve the workspace AGENTS.md"),
    ];

    private async Task<CommandResult> HelpAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var listing = await invocation.Registry.ListAsync(
            invocation.RequiredRoute, invocation.Surface, cancellationToken);
        return CommandResult.Completed("command_help", CommandRegistry.HelpText(listing));
    }

    private async Task<CommandResult> StatusAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var route = invocation.RequiredRoute;
        string? runStatus;
        long backgroundCommands;
        DateTime? providerWaitSince;
        bool compacting;
        string? codingMode, branch;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, route.OwnerUserId, cancellationToken))
        {
            // The unfinished background commands are the ones /new waits for (ChannelConversationControl.HasActiveWorkAsync).
            await using var command = new NpgsqlCommand("""
                SELECT (SELECT status FROM runs
                        WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                          AND status IN ('queued','running')
                        ORDER BY created_at, id LIMIT 1),
                       (SELECT count(*) FROM exec_jobs
                        WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                          AND (status IN ('queued','running')
                              OR (started_at IS NOT NULL AND process_settled_at IS NULL))),
                       -- A run paused because its provider does not respond (providers.md#provider-outages).
                       (SELECT min(provider_wait_since) FROM runs
                        WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                          AND status IN ('queued','running')
                          AND provider_wait_since IS NOT NULL AND provider_wait_resume_at IS NULL),
                       -- New messages wait while a compaction is pending (ConversationTurnAdmissionService).
                       EXISTS (SELECT 1 FROM conversation_compactions
                        WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id AND status='pending'),
                       (SELECT mode FROM coding_conversations
                        WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id),
                       (SELECT branch_name FROM project_branches
                        WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id);
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner_user_id", route.OwnerUserId);
            command.Parameters.AddWithValue("conversation_id", route.ConversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            runStatus = reader.IsDBNull(0) ? null : reader.GetString(0);
            backgroundCommands = reader.GetInt64(1);
            providerWaitSince = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
            compacting = reader.GetBoolean(3);
            codingMode = reader.IsDBNull(4) ? null : reader.GetString(4);
            branch = reader.IsDBNull(5) ? null : reader.GetString(5);
        }
        return CommandResult.Completed("command_status",
            "Harness status\n" +
            $"Conversation: {route.Label}\n" +
            $"Provider: {route.Provider.Name}\n" +
            $"Model: {route.SelectedModel}\n" +
            $"Thinking: {DisplayReasoning(route.ReasoningEffort)}\n" +
            $"Run: {runStatus ?? "idle"}" +
            (providerWaitSince is { } since
                ? $" (paused: {route.Provider.Name} has not responded since {since.ToUniversalTime():HH:mm} UTC; it continues by itself)" : "") +
            (backgroundCommands > 0 ? $"\nBackground commands: {backgroundCommands} running" : "") +
            (compacting ? "\nCompaction: summarizing older history; new messages wait until it is done" : "") +
            (branch is null ? "" : $"\nBranch: {branch}") +
            (codingMode is null ? "" : $"\nMode: {codingMode}"));
    }

    private async Task<CommandResult> ModelAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var discovered = invocation.RequiredRoute;
        var requested = invocation.Arguments;
        if (!discovered.Provider.Enabled)
            return CommandResult.Completed("command_provider_unavailable",
                $"The selected Harness provider \"{discovered.Provider.Name}\" is disabled.");
        var models = await TryListModelsAsync(discovered.Provider with
        {
            Model = requested ?? discovered.SelectedModel
        }, cancellationToken);
        if (models is null)
            return CommandResult.Completed("command_provider_unavailable",
                $"Current model: \"{discovered.SelectedModel}\". The provider model catalog is temporarily unavailable.");
        if (requested is null)
            return CommandResult.Completed("command_model_listed",
                $"Current model: \"{discovered.SelectedModel}\". Available: {DisplayValues(models.Select(model => model.Id))}.");

        var selected = models.SingleOrDefault(model => string.Equals(model.Id, requested, StringComparison.Ordinal));
        if (selected is null)
            return CommandResult.Completed("command_model_rejected",
                $"Unknown model \"{requested}\". Available: {DisplayValues(models.Select(model => model.Id))}.");

        return await UpdateSelectionAsync(invocation, discovered, selected.Id, null, cancellationToken) switch
        {
            SelectionUpdateStatus.Updated => CommandResult.Completed("command_model_selected",
                $"Harness model set to \"{selected.Id}\"; thinking {DisplayReasoning(null)}.", conversationChanged: true),
            SelectionUpdateStatus.Busy => CommandResult.Completed("command_conversation_busy",
                "The Harness conversation is still running. Stop it or wait before changing models."),
            SelectionUpdateStatus.Changed => CommandResult.Completed("command_selection_changed",
                "The Harness provider or conversation changed while models were loading. Try /model again."),
            _ => CommandResult.Denied()
        };
    }

    private async Task<CommandResult> ThinkAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var discovered = invocation.RequiredRoute;
        var requested = invocation.Arguments;
        if (!discovered.Provider.Enabled)
            return CommandResult.Completed("command_provider_unavailable",
                $"The selected Harness provider \"{discovered.Provider.Name}\" is disabled.");
        var models = await TryListModelsAsync(
            discovered.Provider with { Model = discovered.SelectedModel }, cancellationToken);
        if (models is null)
            return CommandResult.Completed("command_provider_unavailable",
                $"Current thinking: {DisplayReasoning(discovered.ReasoningEffort)}. The provider model catalog is temporarily unavailable.");
        var model = models.SingleOrDefault(item => string.Equals(
            item.Id, discovered.SelectedModel, StringComparison.Ordinal));
        if (model is null)
            return CommandResult.Completed("command_model_unavailable",
                $"The current model \"{discovered.SelectedModel}\" is no longer present in the provider catalog.");
        var supported = model.SupportedReasoningEfforts ?? [];
        if (requested is null)
            return CommandResult.Completed("command_thinking_listed",
                $"Current thinking: {DisplayReasoning(model.CanonicalReasoningEffort(discovered.ReasoningEffort))}. " +
                $"Available: {(supported.Count == 0 ? "default only" : DisplayValues(supported.Append("default")))}.");

        var isDefault = string.Equals(requested, "default", StringComparison.OrdinalIgnoreCase);
        var requestedReasoning = model.CanonicalReasoningEffort(requested);
        var reasoning = isDefault
            ? null
            : supported.SingleOrDefault(value => string.Equals(value, requestedReasoning, StringComparison.Ordinal));
        if (reasoning is null && !isDefault)
            return CommandResult.Completed("command_thinking_rejected",
                $"Unsupported thinking level \"{requested}\". Available: " +
                $"{(supported.Count == 0 ? "default only" : DisplayValues(supported.Append("default")))}.");

        return await UpdateSelectionAsync(invocation, discovered, discovered.SelectedModel, reasoning, cancellationToken) switch
        {
            SelectionUpdateStatus.Updated => CommandResult.Completed("command_thinking_selected",
                $"Harness thinking set to {DisplayReasoning(reasoning)}.", conversationChanged: true),
            SelectionUpdateStatus.Busy => CommandResult.Completed("command_conversation_busy",
                "The Harness conversation is still running. Stop it or wait before changing thinking."),
            SelectionUpdateStatus.Changed => CommandResult.Completed("command_selection_changed",
                "The Harness provider or conversation changed while thinking levels were loading. Try /think again."),
            _ => CommandResult.Denied()
        };
    }

    // One conversation's work, or with "all" that of its subagents too (ConversationStop).
    private async Task<CommandResult> StopAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var all = string.Equals(invocation.Arguments, "all", StringComparison.OrdinalIgnoreCase);
        if (!all && invocation.Arguments is not null)
            return CommandResult.Failed("command_arguments_rejected",
                "Nothing was stopped. Use /stop for this conversation, or /stop all for its subagents too.");
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, invocation.Authority.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var planned = invocation.RequiredRoute;
        // A main agent's own Stop touches nothing of its team and waits for no lock of it.
        if (all || planned.IsSubagentChild)
            await SubagentStore.LockTeamOfAsync(connection, transaction, planned.OwnerUserId, planned.ConversationId, cancellationToken);
        var route = await invocation.Authority.ReadAsync(connection, transaction, true, cancellationToken);
        if (route is null) return CommandResult.Denied();
        if (route.ConversationId != planned.ConversationId)
            return CommandResult.Failed("command_conversation_changed",
                "Nothing was stopped: another conversation became active here at the same moment. Send the command again.");

        Guid? runId = null;
        await using (var active = new NpgsqlCommand("""
            SELECT id FROM runs
            WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
              AND status IN ('queued','running')
            ORDER BY created_at, id LIMIT 1 FOR NO KEY UPDATE;
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("owner_user_id", route.OwnerUserId);
            active.Parameters.AddWithValue("conversation_id", route.ConversationId);
            await using var reader = await active.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                runId = reader.GetGuid(0);
        }
        RunCancellationMutation? mutation = null;
        if (runId is { } run)
            mutation = await ConversationStop.StopRunAsync(connection, transaction, route.OwnerUserId, run, cancellationToken)
                ?? throw new InvalidOperationException("The locked active run could not be cancelled.");
        // An idle conversation can still have timers or detached jobs. Stop
        // their authority without deleting results or stopping the processes.
        else await ConversationStop.StopIdleAsync(connection, transaction, route.OwnerUserId, route.ConversationId,
            planned.IsSubagentChild, cancellationToken);
        var below = all
            ? await ConversationStop.StopBelowAsync(connection, transaction, route.OwnerUserId, route.ConversationId, cancellationToken)
            : ([], []);
        var working = all ? 0
            : (await SubagentStore.WorkingBelowAsync(connection, transaction, route.OwnerUserId, route.ConversationId, cancellationToken)).Count;
        var lists = all || planned.IsSubagentChild
            ? await SubagentStore.ListedInAsync(connection, transaction, route.OwnerUserId, [route.ConversationId, .. below.Conversations], cancellationToken)
            : [];
        await transaction.CommitAsync(cancellationToken);
        if (mutation?.StartedAt is not null) cancellationCoordinator.Cancel(mutation.RunId);
        foreach (var stopped in below.Runs) cancellationCoordinator.Cancel(stopped);
        // An active goal is paused now, also without a run. The lists of the parents and the team show the stopped subagents.
        foreach (var conversation in lists.Union(below.Conversations).Append(route.ConversationId))
            broadcaster.NotifyDurableStateChanged(route.OwnerUserId, conversation);
        if (lists.Count > 0) subagentWakeSignal.Signal();
        if (mutation is not null)
        {
            broadcaster.Complete(route.OwnerUserId, route.ConversationId, mutation.RunId);
            typingWakeSignal.Signal();
            activityWakeSignal.Signal();
        }
        return CommandResult.Completed(mutation is null && below.Conversations.Count == 0 ? "command_no_active_run" : "command_run_cancelled",
            (mutation, below.Conversations.Count) switch
            {
                ({ }, 0) => "Stopped the active Harness response.",
                ({ }, var count) => $"Stopped the active Harness response and {Subagents(count)}.",
                (null, 0) => "No Harness response is currently active. Pending autonomous follow-ups were stopped.",
                (null, var count) => $"Stopped {Subagents(count)}."
            } + StillWorking(working));
    }

    private static string Subagents(int count) => count == 1 ? "1 subagent" : $"{count} subagents";

    private static string StillWorking(int count) => count == 0 ? ""
        : $" {Subagents(count)} {(count == 1 ? "is" : "are")} still working; /stop all stops {(count == 1 ? "it" : "them")} too.";

    private async Task<CommandResult> NewAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Channel is { } channel)
        {
            var outcome = await conversationControl.StartFreshFromChannelAsync(new(
                channel.OwnerUserId, channel.AccountId, channel.Address, channel.NativeUserId, channel.EventKey), cancellationToken);
            return outcome.Status switch
            {
                ChannelConversationRotationStatus.Started or ChannelConversationRotationStatus.Replayed =>
                    CommandResult.Completed("conversation_rotated", "Started a fresh Harness conversation." +
                        (outcome.Rotation!.BranchName is { } branch
                            ? $" It works on the new branch {branch}, started from the project's default branch; the previous branch and its pull request are unchanged."
                            : "")),
                ChannelConversationRotationStatus.Busy => CommandResult.Failed("conversation_busy",
                    "The current Harness conversation is still working: a response is running or a background command has not finished. Try /new again when it is done."),
                ChannelConversationRotationStatus.ProviderUnavailable => CommandResult.Failed("provider_unavailable",
                    "A fresh Harness conversation could not be started because this conversation's chat provider is disabled. The binding's owner can choose another provider for the binding under Channels."),
                ChannelConversationRotationStatus.SubconversationRequired => CommandResult.Failed("invalid_subconversation",
                    "Start a fresh conversation from inside an individual sub-conversation."),
                ChannelConversationRotationStatus.DeniedOrNotFound => CommandResult.Denied(),
                _ => throw new InvalidOperationException(
                    $"Unexpected channel conversation rotation outcome '{outcome.Status}'.")
            };
        }
        // The web keeps the old conversation and opens a new one for the same agent
        // with the current provider, model and thinking selection.
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, invocation.Authority.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var route = await invocation.Authority.ReadAsync(connection, transaction, true, cancellationToken);
        if (route is null) return CommandResult.Denied();
        var created = CommandConversationIds.For(route.ConversationId, invocation.Request.RequestKey);
        // A retried request (same request ID) returns the conversation it created.
        if (await CommandConversationIds.ExistsAsync(connection, transaction, route.OwnerUserId, created, cancellationToken))
            return new(CommandStatus.Completed, "command_conversation_created",
                "Started a new Harness conversation.", CreatedConversationId: created);
        if (!await ChannelConversationControl.TryCloneConversationAsync(connection, transaction,
                route.OwnerUserId, route.AgentId, route.ConversationId, created, NewConversationTitle, cancellationToken))
            return CommandResult.Completed("command_provider_unavailable",
                $"A new conversation could not be started because the provider \"{route.Provider.Name}\" is disabled.");
        await transaction.CommitAsync(cancellationToken);
        return new(CommandStatus.Completed, "command_conversation_created",
            "Started a new Harness conversation.", CreatedConversationId: created);
    }

    // Below the two-minute channel inbox lease a long-running control command must stay under.
    internal static readonly TimeSpan ChannelCompactionWait = TimeSpan.FromSeconds(90);

    private async Task<CommandResult> CompactAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var route = invocation.RequiredRoute;
        var started = await ManualCompactionStart.StartAsync(_connectionString, manualCompaction,
            route.OwnerUserId, route.ConversationId, cancellationToken);
        // The web shows a compaction's progress and result itself. A channel has only this reply, so it waits (bounded
        // below the inbox lease) and says how the compaction ended; one still running is visible in /status.
        // An operation that already ended has left the supervisor's table; its outcome is then in the report.
        if (started == ManualCompactionStartStatus.Accepted && invocation.Surface == CommandSurface.Channel
            && (manualCompaction.Operation(route.OwnerUserId, route.ConversationId)
                ?? (manualCompaction.State(route.OwnerUserId, route.ConversationId).Outcome is { } ended ? Task.FromResult(ended) : null)) is { } operation)
        {
            using var waited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var first = await Task.WhenAny(operation, Task.Delay(ChannelCompactionWait, timeProvider, waited.Token));
            waited.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (first != operation)
                return CommandResult.Completed("command_compaction_started",
                    "Compacting older conversation history; it is taking a while. New messages wait until it is done, and /status shows when that is.");
            ConversationCompactionOutcome outcome;
            try { outcome = await operation; }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { return CommandResult.Failed("command_compaction_failed", "Compaction failed; the conversation is unchanged."); }
            return outcome.Status switch
            {
                "compacted" => CommandResult.Completed("command_compaction_finished",
                    outcome is { UsageBefore: { } before, UsageAfter: { } after, UsageUnit: var unit }
                        ? $"Compacted older conversation history: context use went from {before:N0} to {after:N0} {(unit == "utf8_bytes" ? "bytes" : "tokens")}."
                        : "Compacted older conversation history."),
                "failed" => CommandResult.Failed("command_compaction_failed",
                    $"Compaction failed; the conversation is unchanged. {TextBounds.Ellipsize(outcome.Reason, 300)}"),
                _ => CommandResult.Completed("command_compaction_not_needed",
                    $"Nothing was compacted. {TextBounds.Ellipsize(outcome.Reason, 300)}")
            };
        }
        return started switch
        {
            ManualCompactionStartStatus.Accepted => CommandResult.Completed("command_compaction_started",
                "Compacting older conversation history in the background."),
            ManualCompactionStartStatus.NotFound => CommandResult.Denied(),
            ManualCompactionStartStatus.ProviderDisabled => CommandResult.Completed("command_provider_unavailable",
                "The conversation provider is disabled."),
            ManualCompactionStartStatus.Busy => CommandResult.Completed("command_conversation_busy",
                "The conversation has queued or running work. Wait for it to finish before compacting."),
            ManualCompactionStartStatus.Pending or ManualCompactionStartStatus.Duplicate =>
                CommandResult.Completed("command_compaction_busy", "Conversation compaction is already in progress."),
            ManualCompactionStartStatus.Capacity => CommandResult.Completed("command_compaction_unavailable",
                "Manual compaction capacity is occupied; no preparation was started. Try again shortly."),
            ManualCompactionStartStatus.Stopping => CommandResult.Completed("command_compaction_unavailable",
                "Manual compaction is stopping; no preparation was started."),
            var status => throw new InvalidOperationException($"Unexpected manual compaction start '{status}'.")
        };
    }

    private static Task<CommandResult> InitAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CommandResult.TurnRequested(new(
            CommandTurnText.Compose("init", "built-in", InitPrompt(invocation.Arguments)))));
    }

    // Aligned with ProjectInstructions: the workspace root's AGENTS.md (CLAUDE.md only
    // when no AGENTS.md exists) is delivered to every run as the user's project
    // instructions; nested files apply below their directory.
    internal static string InitPrompt(string? focus) => $"""
        Create or improve the AGENTS.md file at the root of this workspace.

        Harness delivers that file to every run here as the user's project instructions (CLAUDE.md is read only when no AGENTS.md exists, and AGENTS.md files in subdirectories apply to work below them). Its purpose is to help a future agent avoid mistakes and become productive quickly, so keep only what an agent would likely get wrong without it.

        User focus or constraints (honor these): {focus ?? "none given"}

        Investigate first:
        - Read the highest-value sources: README files, root manifests and lockfiles, build, test, lint, format and typecheck configuration, CI workflows, task runners, and existing instruction files (AGENTS.md, CLAUDE.md, .cursorrules, .github/copilot-instructions.md).
        - Open a few representative source files only where the structure is still unclear: entry points, package boundaries, how components are wired together.
        - Prefer executable sources of truth over prose; when they disagree, trust the executable source. A cheap command (a version or help invocation, listing a script) may settle a fact; do not run long or destructive commands just to document them.

        Extract:
        - exact build, test, lint and run commands, including how to run a single test or a focused check, and any required order;
        - layout: the main directories, what owns what, the real entry points and package boundaries;
        - conventions that differ from language or framework defaults (generated code, migrations, naming, error handling);
        - gotchas: environment setup, required services, slow or flaky suites, generated artifacts, files that must not be edited.

        Write:
        - Short sections and bullets. A simple workspace gets a short file. Leave out generic advice, tutorials, exhaustive file trees and obvious conventions.
        - Only facts you verified in this workspace. Do not invent commands, versions or conventions; leave out what you could not determine.
        - If AGENTS.md exists, improve it in place: keep verified guidance, correct or remove stale claims, and preserve the user's own instructions. If only CLAUDE.md exists, base AGENTS.md on its verified content instead of duplicating it.
        - Ask the user (ask_user) only if something important cannot be learned from the workspace, in at most one short batch.

        Make the change with file_create or file_edit, then reply briefly with what you wrote or changed and anything you could not verify.
        """;

    private async Task<SelectionUpdateStatus> UpdateSelectionAsync(
        CommandInvocation invocation,
        CommandRoute discovered,
        string model,
        string? reasoning,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, invocation.Authority.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var current = await invocation.Authority.ReadAsync(connection, transaction, true, cancellationToken);
        if (current is null) return SelectionUpdateStatus.Denied;
        if (current.ConversationId != discovered.ConversationId
            || current.Provider != discovered.Provider
            || current.SelectedModel != discovered.SelectedModel
            || current.ReasoningEffort != discovered.ReasoningEffort)
            return SelectionUpdateStatus.Changed;
        await using (var active = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM runs
              WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                AND status IN ('queued','running'));
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("owner_user_id", current.OwnerUserId);
            active.Parameters.AddWithValue("conversation_id", current.ConversationId);
            if ((bool)(await active.ExecuteScalarAsync(cancellationToken))!)
                return SelectionUpdateStatus.Busy;
        }

        await using var update = new NpgsqlCommand("""
            UPDATE conversations SET
                selected_model=@model, reasoning_effort=@reasoning
            WHERE id=@conversation_id AND owner_user_id=@owner_user_id;
            """, connection, transaction);
        update.Parameters.AddWithValue("model", model);
        update.Parameters.Add("reasoning", NpgsqlDbType.Text).Value = (object?)reasoning ?? DBNull.Value;
        update.Parameters.AddWithValue("conversation_id", current.ConversationId);
        update.Parameters.AddWithValue("owner_user_id", current.OwnerUserId);
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        broadcaster.NotifyDurableStateChanged(current.OwnerUserId, current.ConversationId);
        return SelectionUpdateStatus.Updated;
    }

    private async Task<IReadOnlyList<ProviderModel>?> TryListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        try { return await providerAdapters.ListModelsAsync(provider, cancellationToken); }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            return null;
        }
    }

    private static string DisplayReasoning(string? value) =>
        value is null ? "provider default" : $"\"{value}\"";

    // A reply lists this many models; the rest are counted, so the list never reads as complete when it is not.
    private const int DisplayedValues = 20;

    private static string DisplayValues(IEnumerable<string> values)
    {
        var all = values.ToArray();
        if (all.Length == 0) return "none";
        var listed = string.Join(", ", all.Take(DisplayedValues).Select(value => $"\"{value}\""));
        return all.Length > DisplayedValues ? $"{listed}, and {all.Length - DisplayedValues} more" : listed;
    }

    private enum SelectionUpdateStatus { Updated, Denied, Busy, Changed }
}

// Conversations a command creates get an ID derived from the source conversation and
// the request key, so a retried request finds what the first attempt created.
internal static class CommandConversationIds
{
    internal static Guid For(Guid sourceConversationId, string? requestKey)
    {
        if (requestKey is null) return Guid.NewGuid();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"harness-command-conversation\n{sourceConversationId:D}\n{requestKey}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)(bytes[7] & 0x0f | 0x80);
        bytes[8] = (byte)(bytes[8] & 0x3f | 0x80);
        return new Guid(bytes);
    }

    internal static async Task<bool> ExistsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM conversations WHERE id=@id AND owner_user_id=@owner)", connection, transaction);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
