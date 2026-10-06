using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLearningWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public Task NoCandidateUsesOneMockedCall() => RunLearningAsync(false, 1);

    [PostgreSqlFact]
    public Task PublishedShadowProcedureUsesExactlyThreeMockedCalls() => RunLearningAsync(true, 3);

    [PostgreSqlFact]
    public Task ShadowCandidateCannotBecomeActiveAcrossAModeChange() => RunLearningAsync(true, 3, true);

    [PostgreSqlFact]
    public Task HistoricalLearningDeliversReviewedBytesOnlyAfterExplicitActivation() => RunLearningAsync(true, 3, false, true);

    [PostgreSqlFact]
    public Task ForegroundArrivalDuringCountingDefersWithoutConsumingGenerationRetry() => RunLearningAsync(false, 1, deferDuringCount: true);

    [PostgreSqlFact]
    public Task ForegroundArrivalDuringRuntimePolicyReadDefersWithoutConsumingGenerationRetry() =>
        RunLearningAsync(false, 1, deferDuringSettings: true);

    [PostgreSqlFact]
    public Task IncompleteOutputPersistsBoundedFailureAndUsageWithoutRetry() => RunLearningAsync(false, 1, incomplete: true);

    [PostgreSqlFact]
    public Task NullJsonOutputIsHeldWithoutCrashingWorkerOrRetrying() => RunLearningAsync(false, 1, nullOutput: true);

    [PostgreSqlFact]
    public Task CapacityDeclinePreservesFrozenWorkAndUsageWithoutRetry() => RunLearningAsync(false, 1, capacityExceeded: true);

    [PostgreSqlFact]
    public Task MissingFunctionCallPersistsUsageAndHoldsWithoutRetry() => RunLearningAsync(false, 1, missingCall: true);

    [PostgreSqlFact]
    public Task RefinementReviewReceivesExactTargetEvenWhenRenamed() => RunLearningAsync(true, 3, refine: true);

    [PostgreSqlFact]
    public Task DiscoveryValidationUsesPairedToolErrorAndRecovers() => RunLearningAsync(false, 2, repairStage: "submit_skill_discovery");

    [PostgreSqlFact]
    public Task CandidateValidationUsesPairedToolErrorAndRecovers() => RunLearningAsync(true, 4, repairStage: "submit_skill_candidate");

    [PostgreSqlFact]
    public Task ReviewValidationUsesPairedToolErrorAndRecovers() => RunLearningAsync(true, 4, repairStage: "submit_skill_review");

    [PostgreSqlFact]
    public Task RejectedFunctionSubmissionReceivesPairedErrorAndRecovers() => RunLearningAsync(false, 2, repairStage: "submit_skill_discovery", rejectedFunction: true);

    [PostgreSqlFact]
    public Task RepeatedInvalidSubmissionStopsAtExistingThreeCallBound() => RunLearningAsync(false, 3, repairStage: "submit_skill_discovery", exhaustCorrections: true);

    [PostgreSqlFact]
    public Task EmptyArgumentsOnIdentifiedCallReceiveToolError() => RunLearningAsync(false, 2,
        repairStage: "submit_skill_discovery", emptyArguments: true);

    [PostgreSqlFact]
    public Task PreviouslySpentAttemptReducesCorrectionAllowance() => RunLearningAsync(false, 2,
        repairStage: "submit_skill_discovery", exhaustCorrections: true, initialAttempts: 1);

    private static async Task RunLearningAsync(bool candidate, int expectedCalls, bool switchMode = false, bool deliver = false, bool deferDuringCount = false, bool incomplete = false, bool nullOutput = false, bool missingCall = false, bool refine = false, bool capacityExceeded = false, string? repairStage = null, bool exhaustCorrections = false, bool rejectedFunction = false, int initialAttempts = 0, bool emptyArguments = false, bool deferDuringSettings = false)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-loop-{Guid.NewGuid():N}", "Skill loop test");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill loop','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill loop');
                INSERT INTO messages(id,conversation_id,role,content) VALUES(@message,@conversation,'user','The archive member validation and extraction passed an independent readback.');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            StoredSkill? predecessor = null;
            if (refine)
            {
                await using var transaction = await connection.BeginTransactionAsync(ct);
                predecessor = await catalog.PublishAsync(connection, transaction, owner.Id, agent, SkillContractTests.Example,
                    [new("message", message, SkillContract.HashContent("The archive member validation and extraction passed an independent readback."))], true, ct);
                Assert.NotNull(predecessor);
                await transaction.CommitAsync(ct);
            }
            await store.RequestHistoryAsync(owner.Id, agent, ct);
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config)
                .GetDefaultChatAsync(owner.Id, ct)) with
            { RequestTimeout = TimeSpan.FromSeconds(5) };
            var plugin = new LearningPlugin(provider.Type, candidate, message, incomplete, nullOutput, missingCall, predecessor, capacityExceeded, repairStage, exhaustCorrections, rejectedFunction, emptyArguments);
            var activity = new SkillProviderActivity();
            IDisposable? foregroundDuringPreflight = null;
            var runtime = deferDuringSettings ? new PreflightRuntimeSettings(
                () => foregroundDuringPreflight = activity.BeginForeground(provider)) : null;
            using var worker = new SkillLearningWorker(store, catalog, new Registry(provider), new ProviderAdapterCatalog([plugin]),
                new DatabaseInitializationReadiness(), new RuntimeRecoveryReadiness(), activity, NullLogger<SkillLearningWorker>.Instance, runtime);
            using (var foreground = activity.BeginForeground(provider))
            {
                Assert.True(await worker.ProcessOneAsync(ct));
                Assert.Equal(0, plugin.Calls);
            }
            await using (var available = new NpgsqlCommand("UPDATE skill_learning_jobs SET available_at=clock_timestamp() WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection))
            { available.Parameters.AddWithValue("conversation", conversation); await available.ExecuteNonQueryAsync(ct); }
            if (deferDuringCount || deferDuringSettings)
            {
                if (deferDuringCount) plugin.OnCount = () => foregroundDuringPreflight = activity.BeginForeground(provider);
                try
                {
                    Assert.True(await worker.ProcessOneAsync(ct));
                    Assert.Equal(0, plugin.Calls);
                    await using var deferred = new NpgsqlCommand("""
                        SELECT j.attempts,j.stage,j.available_at>clock_timestamp(),c.status,c.prompt_tokens,c.completion_tokens,c.id
                        FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                        JOIN skill_learning_calls c ON c.job_id=j.id WHERE s.conversation_id=@conversation;
                        """, connection);
                    deferred.Parameters.AddWithValue("conversation", conversation);
                    Guid receipt;
                    await using (var reader = await deferred.ExecuteReaderAsync(ct))
                    {
                        Assert.True(await reader.ReadAsync(ct));
                        Assert.Equal(0, reader.GetInt32(0)); Assert.Equal("discovery", reader.GetString(1));
                        Assert.True(reader.GetBoolean(2)); Assert.Equal("deferred", reader.GetString(3));
                        Assert.Equal(0, reader.GetInt32(4)); Assert.Equal(0, reader.GetInt32(5));
                        receipt = reader.GetGuid(6);
                    }
                    Assert.False(await worker.ProcessOneAsync(ct));
                    // Lost-ack replay cannot refund a second time or change the deadline.
                    await using var jobRead = new NpgsqlCommand("UPDATE skill_learning_jobs SET available_at=clock_timestamp() WHERE id=(SELECT job_id FROM skill_learning_calls WHERE id=@receipt)", connection);
                    jobRead.Parameters.AddWithValue("receipt", receipt); await jobRead.ExecuteNonQueryAsync(ct);
                    var job = (await store.NextAsync(ct))!;
                    await store.DeferUndispatchedAsync(job, receipt, ct);
                    Assert.NotNull(await store.NextAsync(ct));
                }
                finally { plugin.OnCount = null; runtime?.Disable(); foregroundDuringPreflight?.Dispose(); }
            }
            if (initialAttempts > 0)
            {
                await using var spent = new NpgsqlCommand("UPDATE skill_learning_jobs SET attempts=@attempts WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection);
                spent.Parameters.AddWithValue("attempts", initialAttempts);
                spent.Parameters.AddWithValue("conversation", conversation);
                await spent.ExecuteNonQueryAsync(ct);
            }
            for (var stage = 0; stage < (candidate ? 4 : 1); stage++)
            {
                if (switchMode && stage == 3) await catalog.SetModeAsync(owner.Id, SkillMode.Active, ct);
                Assert.True(await worker.ProcessOneAsync(ct));
            }
            Assert.Equal(expectedCalls, plugin.Calls);
            if (switchMode) Assert.Null(await store.NextAsync(ct));
            var status = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal(switchMode || incomplete || nullOutput || missingCall || capacityExceeded || exhaustCorrections ? 0 : 1, status.Completed);
            Assert.Equal(incomplete || nullOutput || missingCall || capacityExceeded || exhaustCorrections ? 1 : 0, status.Failed);
            Assert.Equal(switchMode ? 1 : 0, status.Stale);
            if (incomplete || nullOutput || missingCall || capacityExceeded)
            {
                Assert.Equal(capacityExceeded ? "capacity_exceeded; stage=discovery; path=$.capacityExceeded; reason=capacity_exceeded" : missingCall ? "invalid_response:missing_call" : incomplete ? "invalid_response:incomplete:output_limit; stage=discovery; path=$; reason=contract_violation" : "invalid_response:invalid_schema; stage=discovery; path=$; reason=expected_object", status.LastFailure);
                Assert.Equal(30, status.CompletionTokens);
                Assert.Equal(0, status.UnknownUsageCalls);
                Assert.False(await worker.ProcessOneAsync(ct));
                Assert.Equal(1, plugin.Calls);
            }
            if (exhaustCorrections)
            {
                Assert.StartsWith("invalid_response:invalid_schema", status.LastFailure);
                Assert.False(await worker.ProcessOneAsync(ct));
                Assert.Equal(3 - initialAttempts, plugin.Calls);
            }
            Assert.Equal(0, status.Pending);
            Assert.Equal(expectedCalls, status.Calls);
            Assert.Equal(expectedCalls * 100, status.PromptTokens);
            Assert.Empty(await catalog.LookupAsync(owner.Id, agent, "zebra archive", ct));
            var related = await catalog.SearchForLearningAsync(owner.Id, agent, "zebra archive", ct);
            Assert.Equal(candidate && !switchMode ? 1 : 0, related.Count);
            if (refine)
            {
                var revised = Assert.Single(related);
                Assert.Equal(predecessor!.Id, revised.Id);
                Assert.Equal(2, revised.Revision);
                Assert.Equal(plugin.ReviewedBody, revised.Body);
            }
            await using var verify = new NpgsqlCommand("SELECT state->'Candidate',published_count,jsonb_array_length(state->'Sources') FROM skill_learning_jobs WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection);
            verify.Parameters.AddWithValue("conversation", conversation);
            await using (var reader = await verify.ExecuteReaderAsync(ct))
            {
                Assert.True(await reader.ReadAsync(ct));
                Assert.Equal("null", reader.GetString(0));
                Assert.Equal(candidate && !switchMode ? 1 : 0, reader.GetInt32(1));
                if (capacityExceeded) Assert.Equal(1, reader.GetInt32(2));
            }
            if (deliver)
            {
                var learned = Assert.Single(related);
                Assert.Equal("shadow", learned.Status);
                Assert.Equal(plugin.ReviewedBody, learned.Body);
                await catalog.SetModeAsync(owner.Id, SkillMode.Active, ct);
                Assert.Empty(await catalog.LookupAsync(owner.Id, agent, "zebra archive", ct));
                Assert.Equal(SkillActivationOutcome.Activated,
                    await catalog.ActivateAsync(owner.Id, agent, learned.Id, learned.Revision, ct));
                var selected = Assert.Single(await catalog.LookupAsync(owner.Id, agent, "zebra archive", ct));
                Assert.Equal(learned.ContentHash, selected.ContentHash);
                Assert.Equal(plugin.ReviewedBody, selected.Body);
                var nextConversation = Guid.NewGuid(); var nextRun = Guid.NewGuid(); var anchor = Guid.NewGuid();
                const string task = "Validate a different zebra archive";
                await using (var nextTask = new NpgsqlCommand("""
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Subsequent task');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                      VALUES(@anchor,@owner,@conversation,@run,0,'user',@task);
                    """, connection))
                {
                    nextTask.Parameters.AddWithValue("conversation", nextConversation); nextTask.Parameters.AddWithValue("owner", owner.Id);
                    nextTask.Parameters.AddWithValue("agent", agent); nextTask.Parameters.AddWithValue("run", nextRun);
                    nextTask.Parameters.AddWithValue("anchor", anchor); nextTask.Parameters.AddWithValue("task", task);
                    await nextTask.ExecuteNonQueryAsync(ct);
                }
                var claim = new RunWorker.RunClaim(nextRun, owner.Id, nextConversation, provider.Id, provider.Name, provider.Type,
                    provider.BaseUrl, provider.Model, null, provider.RequestTimeout);
                var context = await SkillContextSession.CreateAsync(cs, catalog, claim, provider, agent, null, task, ct);
                var prepared = await context.PrepareAsync([HarnessMessage.User(task).WithSource(anchor)], null, ct);
                var outgoing = await context.SubmitAsync(prepared, ct);
                var guidance = Assert.Single(outgoing, item => item.Skill is not null);
                Assert.Equal(learned.Id, guidance.Skill!.SkillId);
                Assert.Equal(learned.Revision, guidance.Skill.Revision);
                Assert.Equal(SkillContextSession.Render(selected), guidance.Content);
                Assert.EndsWith(plugin.ReviewedBody!, guidance.Content!);
                await context.AcceptAsync(ct);
                Assert.Equal(3, plugin.Calls); // Retrieval/context delivery performed no generation.
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class PreflightRuntimeSettings(Action callback) : IRuntimeSettingsAccessor
    {
        private Action? pending = callback;
        internal void Disable() => pending = null;
        public async Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            // Model the independently awaited store boundary, not just a sync getter.
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            pending?.Invoke();
            return await new StaticRuntimeSettingsAccessor(16).GetAsync(cancellationToken);
        }
    }

    private sealed class Registry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultEmbeddingAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) => throw new InvalidOperationException("Skill learning must use the goal-ledger provider.");
        public Task<ProviderConfig?> GetDefaultSkillLearningAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
    }
    private sealed class LearningPlugin(string providerType, bool candidate, Guid source, bool incomplete, bool nullOutput, bool missingCall, StoredSkill? predecessor, bool capacityExceeded, string? repairStage, bool exhaustCorrections, bool rejectedFunction, bool emptyArguments) : IProviderPlugin, IProviderPromptMetricsCapability, IProviderTextCompletionCapability, IProviderFunctionSubmissionCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(providerType, "Mock learner", ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.FunctionSubmission, []);
        public int Calls { get; private set; }
        public Action? OnCount { get; set; }
        public string? ReviewedBody { get; private set; }
        private HarnessFunctionDefinition? countedFunction;
        private IReadOnlyList<HarnessMessage>? countedMessages;
        private int correctionCalls;
        private CancellationToken? correctionDeadline;
        private string InvalidSubmission => emptyArguments ? "" : "{\"readRequests\":[]}";
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(new ProviderMetadata(new ProviderContextCapability(ProviderContextState.Available, 32768), new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice, CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Private function parameters must be counted.");
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Null(options.JsonSchema);
            countedFunction = Assert.IsType<HarnessFunctionDefinition>(options.Function);
            countedMessages = messages;
            OnCount?.Invoke();
            return Task.FromResult(100);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken) => throw new InvalidOperationException("Private function submission is required.");
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Null(options.JsonSchema);
            Assert.NotNull(options.Function);
            Assert.Same(countedFunction, options.Function);
            Assert.Same(countedMessages, messages);
            Assert.False(options.EnableThinking);
            Assert.Equal(SkillLearningContract.CompletionTokens, maxCompletionTokens);
            if (missingCall) throw new ProviderFunctionSubmissionException("Mock learner", "missing_call", new(100, 30, 130));
            if (nullOutput) return Task.FromResult(new HarnessTextCompletion("null", HarnessFinishReason.Completed, new(100, 30, 130)));
            if (incomplete) return Task.FromResult(new HarnessTextCompletion("{\"routines\":[]   ", HarnessFinishReason.OutputLimit, new(100, 30, 130)));
            if (options.Function.Name == repairStage)
            {
                if (correctionDeadline is { } previousDeadline) Assert.Equal(previousDeadline, cancellationToken);
                else correctionDeadline = cancellationToken;
                if (correctionCalls++ > 0)
                {
                    Assert.Equal(1, messages.Count(message => message.Kind == HarnessMessageKind.User));
                    var result = messages[^1];
                    Assert.Equal(HarnessMessageKind.ToolResult, result.Kind);
                    var assistant = messages[^2];
                    Assert.Equal(HarnessMessageKind.Assistant, assistant.Kind);
                    var previous = Assert.Single(assistant.ToolCalls);
                    Assert.Equal(previous.CallId, result.ToolCallId);
                    Assert.Equal(repairStage, previous.Name);
                    Assert.Equal(emptyArguments ? "{}" : InvalidSubmission, previous.ArgumentsJson);
                    Assert.Contains(rejectedFunction ? "unexpected_call" : emptyArguments ? "invalid_json" : "invalid_schema", result.Content);
                    Assert.Contains("no learning state was changed", result.Content);
                }
                if (correctionCalls == 1 && rejectedFunction)
                    throw new ProviderFunctionSubmissionException("Mock learner", "unexpected_call", new(100, 30, 130),
                        receivedCalls: [new HarnessToolCall("reused-call-id", options.Function.Name, InvalidSubmission)]);
                if (correctionCalls == 1 || exhaustCorrections)
                    return Task.FromResult(new HarnessTextCompletion(InvalidSubmission, HarnessFinishReason.Completed,
                        new(100, 30, 130), FunctionCall: new HarnessToolCall("reused-call-id", options.Function.Name, InvalidSubmission)));
            }
            string text;
            switch (options.Function.Name)
            {
                case "submit_skill_discovery":
                    text = JsonSerializer.Serialize(new { routines = candidate ? new[] { new { operation = "Validate zebra archive", avoidedDiscovery = "Unsafe path discovery", evidenceRefs = new[] { source.ToString("D") }, unknowns = "" } } : [], unresolved = Array.Empty<SkillUnresolved>(), capacityExceeded, readRequests = Array.Empty<SkillLearningRead>() });
                    break;
                case "submit_skill_candidate":
                    text = JsonSerializer.Serialize(new { candidate = predecessor is null ? SkillContractTests.Example : SkillContractTests.Example with { Title = "Inspect package containment" }, evidenceRefs = new[] { source.ToString("D") }, existingSkillId = predecessor?.Id, expectedRevision = predecessor?.Revision, readRequests = Array.Empty<SkillLearningRead>() }, SkillContract.Json);
                    break;
                case "submit_skill_review":
                    var payload = JsonSerializer.Deserialize<JsonElement>(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
                    if (predecessor is null)
                    {
                        Assert.Equal(JsonValueKind.Null, payload.GetProperty("existingSkillId").ValueKind);
                        Assert.Equal(JsonValueKind.Null, payload.GetProperty("expectedRevision").ValueKind);
                    }
                    else
                    {
                        Assert.Equal(predecessor.Id, payload.GetProperty("existingSkillId").GetGuid());
                        Assert.Equal(predecessor.Revision, payload.GetProperty("expectedRevision").GetInt32());
                        var comparison = Assert.Single(payload.GetProperty("related").EnumerateArray(), item => item.GetProperty("id").GetGuid() == predecessor.Id);
                        Assert.Equal(predecessor.Body, comparison.GetProperty("body").GetString());
                    }
                    ReviewedBody = SkillContract.Render(payload.GetProperty("candidate").Deserialize<SkillDocument>(SkillContract.Json)!);
                    text = JsonSerializer.Serialize(new { workToken = payload.GetProperty("workToken").GetString(), approved = true, sourceFidelity = true, outcomeSupported = true, privacySafe = true, boundedApplicability = true, evidenceRefs = new[] { source.ToString("D") }, issues = Array.Empty<string>(), readRequests = Array.Empty<SkillLearningRead>() });
                    break;
                default: throw new InvalidOperationException("Unexpected model stage.");
            }
            return Task.FromResult(new HarnessTextCompletion(text, HarnessFinishReason.Completed, new(100, 30, 130),
                FunctionCall: new HarnessToolCall("reused-call-id", options.Function.Name, text)));
        }
    }
}
