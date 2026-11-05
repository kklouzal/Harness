using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// These exercise the real observation/store boundary and require the existing
// isolated PostgreSQL test target. The provider is deterministic test transport,
// not a claim about the quality of a particular deployed language model.
[Collection(InstanceScope.Name)]
public sealed class GoalSummaryObservationTests
{
    [PostgreSqlFact]
    public Task OneEntrySummaryReturnsToTheSameObservationBeforeAtomicReplacement() => Verify("short");

    [PostgreSqlFact]
    public Task TwelveHundredCharactersCanBecomeTwoValidatedProgressDetails() => Verify("split");

    [PostgreSqlFact]
    public Task OverflowBeyondTwoEntriesCanBeDeclinedWithoutLosingTheOriginals() => Verify("too_long");

    [PostgreSqlFact]
    public Task ReversedRepeatedSelectionReusesSummaryAndStillUsesTheBoundedAllowance() => Verify("repeat");

    [PostgreSqlFact]
    public Task InvalidConstraintSelectionReturnsFeedbackWithoutCallingCompaction() => Verify("invalid");

    [PostgreSqlFact]
    public Task UnavailableCompactionDoesNotInvalidateAnOtherwiseValidFinalDecision() => Verify("missing");

    [PostgreSqlFact]
    public Task IncompleteSummaryReturnsFailureRatherThanTruncatedWording() => Verify("output_limit");

    [PostgreSqlFact]
    public Task HelperExecutionDoesNotConsumeEitherFinalDeltaCorrection() => Verify("corrections");

    [PostgreSqlFact]
    public Task HistoricalLookupAfterSummaryRetainsItsPairedToolResult() => Verify("context");

    [PostgreSqlFact]
    public Task AThirdHelperRequestIsNotAdvertisedAndGetsOnlyTheExistingSubmissionCorrection() => Verify("exhausted");

    [PostgreSqlFact]
    public Task SourceCorrectionDuringSummarizationCannotPublishAStaleReplacement() => Verify("source_edit");

    [PostgreSqlFact]
    public Task CurrentProgressChangeDuringSummarizationCannotOverwriteNewerLedgerWork() => Verify("state_change");

    [PostgreSqlFact]
    public Task RunningSummaryProtectsItsProviderButCompletedAuditDoesNotPinIt() => Verify("provider_guard");

    [PostgreSqlFact]
    public Task NewAndRepeatedInitializationRetainSummaryAuditBounds() => Verify("bootstrap");

    [PostgreSqlFact]
    public Task MalformedHelperArgumentsReturnFeedbackThatTheNextTemplateCanDecode() => Verify("malformed_summary");

    [PostgreSqlFact]
    public async Task FetchingMissingProgressCanRecoverAnEarlierInvalidSelectionInTheSameObservation()
    {
        await using var fixture = await Fixture.Create("short");
        var source = await fixture.Store.BeginAsync(fixture.Owner.Id, fixture.Conversation, fixture.Run,
            false, fixture.MainProvider, fixture.Token);
        var current = source.PersistentState!;
        // A bounded working view can lack a requested row. Keep another progress
        // row visible so the nonterminal helper remains an eligible private action.
        var restricted = source with
        {
            PersistentState = current with
            {
                Goals = current.Goals.Select(goal =>
            goal with { Details = goal.Details.Where(detail => detail.Alias != 2).ToArray() }).ToArray()
            }
        };
        var registry = new SummaryRegistry(fixture.Registry, fixture.SummaryProvider, false);
        var session = new GoalSummarySession(fixture.Store, new(registry, new([fixture.Plugin])));
        var missing = await session.ExecuteAsync(restricted, fixture.Owner.Id, fixture.Conversation,
            "{\"detailRefs\":[\"d2\"]}", TimeSpan.FromSeconds(5), fixture.Token);
        using (var result = JsonDocument.Parse(missing.Content))
        {
            Assert.Equal("invalid_request", result.RootElement.GetProperty("status").GetString());
            Assert.False(result.RootElement.GetProperty("cached").GetBoolean());
        }
        Assert.Equal(0, fixture.Plugin.SummaryCalls);
        var expanded = await fixture.Store.ExpandAsync(missing.Source, fixture.Owner.Id, fixture.Conversation,
            new PersistentGoalContextRequestException(["d2"], null), fixture.Token, preserveEvidenceWindow: true);
        var recovered = await session.ExecuteAsync(expanded, fixture.Owner.Id, fixture.Conversation,
            "{\"detailRefs\":[\"d2\"]}", TimeSpan.FromSeconds(5), fixture.Token);
        using (var result = JsonDocument.Parse(recovered.Content))
        {
            Assert.Equal("summarized", result.RootElement.GetProperty("status").GetString());
            Assert.False(result.RootElement.GetProperty("cached").GetBoolean());
            Assert.Equal(0, result.RootElement.GetProperty("remainingSummaryRequests").GetInt32());
        }
        Assert.Equal(1, fixture.Plugin.SummaryCalls);
        Assert.Equal(fixture.SeedProgress, await fixture.Progress());
        Assert.Equal(fixture.SeedPayload, await fixture.Payload());
    }

    [PostgreSqlFact]
    public async Task OptionalProviderResolutionTimeoutLeavesTimeToSubmitTheFinalDelta()
    {
        await using var fixture = await Fixture.Create("missing");
        var source = await fixture.Store.BeginAsync(fixture.Owner.Id, fixture.Conversation, fixture.Run,
            false, fixture.MainProvider, fixture.Token);
        var enteredResolution = false;
        var registry = new SummaryRegistry(fixture.Registry, fixture.SummaryProvider, false, async token =>
        {
            enteredResolution = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return fixture.SummaryProvider;
        });
        var session = new GoalSummarySession(fixture.Store, new(registry, new([fixture.Plugin])));
        using var parentDeadline = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        parentDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        var reply = await session.ExecuteAsync(source, fixture.Owner.Id, fixture.Conversation,
            "{\"detailRefs\":[\"d2\",\"d3\"]}", TimeSpan.FromSeconds(5), parentDeadline.Token);
        Assert.True(enteredResolution);
        Assert.False(parentDeadline.IsCancellationRequested);
        using var result = JsonDocument.Parse(reply.Content);
        Assert.Equal("unavailable", result.RootElement.GetProperty("status").GetString());
        Assert.False(result.RootElement.GetProperty("ledgerChanged").GetBoolean());
        Assert.Equal(0, fixture.Plugin.SummaryCalls);
        await fixture.Store.ApplyAsync(reply.Source, fixture.Owner.Id, fixture.Conversation,
            GoalLedgerTestDelta.Empty, null, parentDeadline.Token);
        Assert.Equal(fixture.SeedProgress + 1, await fixture.Progress());
        Assert.Equal(fixture.SeedPayload, await fixture.Payload());
    }

    [PostgreSqlFact]
    public async Task CallerCancellationDuringSummaryPreparationStillCancelsTheObservationWork()
    {
        await using var fixture = await Fixture.Create("missing");
        var source = await fixture.Store.BeginAsync(fixture.Owner.Id, fixture.Conversation, fixture.Run,
            false, fixture.MainProvider, fixture.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new SummaryRegistry(fixture.Registry, fixture.SummaryProvider, false, async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return fixture.SummaryProvider;
        });
        var session = new GoalSummarySession(fixture.Store, new(registry, new([fixture.Plugin])));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var work = session.ExecuteAsync(source, fixture.Owner.Id, fixture.Conversation,
            "{\"detailRefs\":[\"d2\"]}", TimeSpan.FromSeconds(30), caller.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), fixture.Token);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
            Assert.Equal(0, fixture.Plugin.SummaryCalls);
            Assert.Equal(fixture.SeedProgress, await fixture.Progress());
        }
        finally
        {
            await caller.CancelAsync();
            try { await work; }
            catch (OperationCanceledException) { }
        }
    }

    [PostgreSqlFact]
    public async Task RegistryStorageFailureIsNotReportedAsHarmlessProviderCompressionFailure()
    {
        await using var fixture = await Fixture.Create("missing");
        var source = await fixture.Store.BeginAsync(fixture.Owner.Id, fixture.Conversation, fixture.Run,
            false, fixture.MainProvider, fixture.Token);
        var failure = new TimeoutException("Registry storage unavailable");
        var registry = new SummaryRegistry(fixture.Registry, fixture.SummaryProvider, false,
            _ => Task.FromException<ProviderConfig?>(failure));
        var session = new GoalSummarySession(fixture.Store, new(registry, new([fixture.Plugin])));
        var observed = await Assert.ThrowsAsync<TimeoutException>(() => session.ExecuteAsync(source,
            fixture.Owner.Id, fixture.Conversation, "{\"detailRefs\":[\"d2\"]}", TimeSpan.FromSeconds(5), fixture.Token));
        Assert.Same(failure, observed);
        Assert.Equal(0, fixture.Plugin.SummaryCalls);
        Assert.Equal(fixture.SeedProgress, await fixture.Progress());
    }

    private static async Task Verify(string scenario)
    {
        // Repeated initialization runs the schema path again, which only a schema of the test's own may do.
        await using var schema = scenario == "bootstrap" ? new PrivatePostgresSchema() : null;
        if (schema is not null) await schema.InitializeAsync();
        await using var fixture = await Fixture.Create(scenario, schema?.ConnectionString);
        var plugin = fixture.Plugin;
        plugin.BeforeSummary = async () =>
        {
            Assert.Equal(fixture.SeedProgress, await fixture.Progress());
            Assert.Equal(fixture.SeedPayload, await fixture.Payload());
            if (scenario == "provider_guard")
            {
                // The provider need not remain a default once a request is
                // registered. Its running receipt is the deletion guard.
                await fixture.Sql("UPDATE provider_defaults SET default_compaction_provider_id=@main WHERE owner_user_id IS NULL");
                Assert.True((await fixture.Preview()).ActiveWork);
            }
            if (scenario == "state_change")
                await fixture.Sql("UPDATE goal_ledgers SET progress_revision=progress_revision+1 WHERE scope_id=@scope");
            if (scenario == "source_edit")
                await fixture.Sql("UPDATE messages SET content='Correction: the earlier progress was mistaken.' WHERE id=@initial");
        };
        using var broadcast = new AssistantDeltaBroadcaster();
        var registry = new SummaryRegistry(fixture.Registry, fixture.SummaryProvider, scenario == "missing");
        var adapters = new ProviderAdapterCatalog([plugin]);
        var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active, new HashSet<Guid>(), new HashSet<Guid>()),
            fixture.Store, registry, adapters, broadcast, NullLogger<GoalLedgerObserver>.Instance,
            new StaticRuntimeSettingsAccessor(16), new GoalProgressSummarizer(registry, adapters));
        var failed = scenario is "source_edit" or "state_change";
        if (failed)
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => observer.ObserveAsync(
                fixture.Owner.Id, fixture.Conversation, fixture.Run, false, fixture.Token));
        else
            Assert.NotNull(await observer.ObserveAsync(fixture.Owner.Id, fixture.Conversation, fixture.Run, false, fixture.Token));

        Assert.Equal(scenario is "invalid" or "malformed_summary" or "missing" ? 0 : 1, plugin.SummaryCalls);
        Assert.Equal(failed ? 1 : scenario is "corrections" or "exhausted" ? 4
            : scenario is "repeat" or "context" ? 3 : 2, plugin.GoalCalls);
        await using var connection = await fixture.Open();
        await using var audit = fixture.Command("""
            SELECT status,summary_requests::text,rejected_proposals::text,context_requests::text,
                prompt_tokens,completion_tokens,total_tokens,operations::text
            FROM conversation_goal_ledger_updates WHERE conversation_id=@conversation
            ORDER BY revision DESC LIMIT 1;
            """, connection);
        await using var reader = await audit.ExecuteReaderAsync(fixture.Token);
        Assert.True(await reader.ReadAsync(fixture.Token));
        Assert.Equal(failed ? "failed" : "succeeded", reader.GetString(0));
        using var summaries = JsonDocument.Parse(reader.GetString(1));
        using var rejections = JsonDocument.Parse(reader.GetString(2));
        using var context = JsonDocument.Parse(reader.GetString(3));
        Assert.Equal(scenario is "repeat" or "exhausted" ? 2 : 1, summaries.RootElement.GetArrayLength());
        Assert.Equal(scenario == "corrections" ? 2 : scenario == "exhausted" ? 1 : 0, rejections.RootElement.GetArrayLength());
        Assert.Equal(scenario == "context" ? 1 : 0, context.RootElement.GetArrayLength());
        Assert.Equal(plugin.GoalCalls * 100, reader.GetInt32(4));
        Assert.Equal(plugin.GoalCalls * 10, reader.GetInt32(5));
        Assert.Equal(plugin.GoalCalls * 110, reader.GetInt32(6));
        foreach (var entry in summaries.RootElement.EnumerateArray())
        {
            Assert.Equal("completed", entry.GetProperty("state").GetString());
            Assert.False(entry.GetProperty("result").GetProperty("ledgerChanged").GetBoolean());
            if (entry.TryGetProperty("usage", out var usage))
                Assert.Equal(20, usage.GetProperty("completionTokens").GetInt32());
        }
        if (scenario is "repeat" or "exhausted")
        {
            Assert.True(summaries.RootElement[1].GetProperty("cached").GetBoolean());
            Assert.False(summaries.RootElement[1].TryGetProperty("usage", out _));
            Assert.Equal(0, summaries.RootElement[1].GetProperty("result").GetProperty("remainingSummaryRequests").GetInt32());
        }
        if (scenario is "invalid" or "malformed_summary" or "missing" or "output_limit")
            Assert.NotEqual("summarized", summaries.RootElement[0].GetProperty("result").GetProperty("status").GetString());
        if (scenario == "split")
        {
            var returned = summaries.RootElement[0].GetProperty("result");
            Assert.Equal(1200, returned.GetProperty("characterCount").GetInt32());
            Assert.True(returned.GetProperty("splitRequired").GetBoolean());
            Assert.Equal(plugin.SummaryText, returned.GetProperty("summary").GetString());
        }
        await reader.DisposeAsync();
        Assert.Equal(2L, await fixture.Scalar("SELECT count(*) FROM messages WHERE conversation_id=@conversation"));
        Assert.Equal(0L, await fixture.Scalar("SELECT count(*) FROM tool_executions WHERE conversation_id=@conversation"));
        if (scenario == "provider_guard") Assert.False((await fixture.Preview()).ActiveWork);
        if (scenario == "bootstrap")
        {
            await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.Equal(1L, await fixture.Scalar("""
                SELECT count(*) FROM pg_constraint WHERE conrelid='conversation_goal_ledger_updates'::regclass
                    AND conname='goal_summary_requests_bound_check';
                """));
            await Assert.ThrowsAsync<PostgresException>(() => fixture.Sql("""
                UPDATE conversation_goal_ledger_updates SET summary_requests='[{},{},{}]'::jsonb
                WHERE conversation_id=@conversation;
                """));
        }
        if (failed)
        {
            // A true edit can mark support pending. It must not replace the
            // progress text, even though correction metadata changes legitimately.
            Assert.Equal("The coordinate mismatch was identified; live verification is pending.",
                await fixture.Scalar("SELECT payload->'details'->0->>'text' FROM goal_nodes WHERE scope_id=@scope"));
            return;
        }
        Assert.Equal(fixture.SeedProgress + 1, await fixture.Progress());
        if (scenario is "invalid" or "malformed_summary" or "missing" or "output_limit" or "too_long")
            Assert.Equal(fixture.SeedPayload, await fixture.Payload());
        else
        {
            using var node = JsonDocument.Parse(await fixture.Payload());
            var details = node.RootElement.GetProperty("details").EnumerateArray().ToArray();
            Assert.Equal("Never deploy without explicit user approval.", details[2].GetProperty("text").GetString());
            var progress = details.Where(d => d.GetProperty("kind").GetString() == "progress"
                && !d.GetProperty("retracted").GetBoolean()).ToArray();
            Assert.Equal(scenario == "split" ? 2 : 1, progress.Length);
            Assert.All(progress, detail =>
            {
                Assert.InRange(detail.GetProperty("text").GetString()!.EnumerateRunes().Count(), 1, 1024);
                Assert.Equal(fixture.InitialMessage.ToString(), Assert.Single(detail.GetProperty("evidenceRefs").EnumerateArray()).GetString());
            });
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required string ConnectionString { get; init; }
        internal required IConfiguration Configuration { get; init; }
        internal required CurrentUser Owner { get; init; }
        internal required ProviderRegistryStore Registry { get; init; }
        internal required ProviderConfig MainProvider { get; init; }
        internal required ProviderConfig SummaryProvider { get; init; }
        internal required GoalLedgerStore Store { get; init; }
        internal required ObservationPlugin Plugin { get; init; }
        internal Guid Agent { get; } = Guid.NewGuid();
        internal Guid Conversation { get; } = Guid.NewGuid();
        internal Guid Run { get; } = Guid.NewGuid();
        internal Guid InitialMessage { get; } = Guid.NewGuid();
        internal Guid Scope { get; private set; }
        internal string SeedPayload { get; private set; } = "";
        internal long SeedProgress { get; private set; }
        internal CancellationToken Token => TestContext.Current.CancellationToken;

        internal static async Task<Fixture> Create(string scenario, string? ownConnectionString = null)
        {
            var cs = ownConnectionString ?? InstanceScope.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(cs, $"goal-summary-{Guid.NewGuid():N}", "Goal summary tests");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var main = (await registry.GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken))!;
                var summary = main with { Id = Guid.NewGuid(), Name = "Summary fixture", Model = "summary-model" };
                var fixture = new Fixture
                {
                    ConnectionString = cs,
                    Configuration = configuration,
                    Owner = owner,
                    Registry = registry,
                    MainProvider = main,
                    SummaryProvider = summary,
                    Store = new(configuration),
                    Plugin = new(main.Type, summary.Id, scenario)
                };
                await fixture.Sql("""
                    INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,display_order,configuration)
                    SELECT @summary,owner_user_id,'Summary fixture',type,base_url,'summary-model',request_timeout_seconds,TRUE,display_order,'{}'::jsonb
                    FROM providers WHERE id=@main;
                    UPDATE provider_defaults SET default_goal_ledger_provider_id=@main,default_compaction_provider_id=@summary WHERE owner_user_id IS NULL;
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Goal summary','Do authorized work only.');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id) VALUES(@conversation,@owner,@agent,'Summary',@main);
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(@initial,@owner,@conversation,@run,0,'user',
                        'The coordinate mismatch was found and corrected. Targeted tests pass, live verification is pending. Never deploy without explicit approval.');
                    """);
                fixture.Scope = Assert.IsType<Guid>(await fixture.Scalar("SELECT execution_scope_id FROM runs WHERE id=@run"));
                var seed = await fixture.Store.BeginAsync(owner.Id, fixture.Conversation, fixture.Run, false, main, fixture.Token);
                string Delta() => JsonSerializer.Serialize(new
                {
                    decision = "apply",
                    operations = new[]
                {
                    fixture.Operation("add_goal", ("newRef", "new:fix"), ("parentRef", null), ("outcome", "Correct coordinate conversion"), ("state", "active"), ("origin", "user_explicit")),
                    fixture.Operation("add_detail", ("newRef", "new:found"), ("goalRef", "new:fix"), ("kind", "progress"), ("text", "The coordinate mismatch was identified; live verification is pending.")),
                    fixture.Operation("add_detail", ("newRef", "new:fixed"), ("goalRef", "new:fix"), ("kind", "progress"), ("text", "The fix was implemented and targeted tests passed; live verification is pending.")),
                    fixture.Operation("add_detail", ("newRef", "new:restriction"), ("goalRef", "new:fix"), ("kind", "constraint"), ("text", "Never deploy without explicit user approval.")),
                    fixture.Operation("set_focus", ("goalRef", "new:fix"), ("explanation", "Finish verification."))
                }
                });
                await fixture.Store.ApplyAsync(seed, owner.Id, fixture.Conversation, Delta(), null, fixture.Token);
                fixture.SeedPayload = await fixture.Payload(); fixture.SeedProgress = await fixture.Progress();
                await fixture.Sql("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,1,'assistant','Current progress can be consolidated; live verification remains pending.');
                    """);
                fixture.Plugin.Evidence = fixture.InitialMessage.ToString();
                return fixture;
            }
            catch { await PostgresTestSupport.DeleteUsers(cs, owner.Id); throw; }
        }
        private Dictionary<string, object?> Operation(string operation, params (string Key, object? Value)[] fields)
        {
            var values = new Dictionary<string, object?> { ["op"] = operation, ["evidenceRefs"] = new[] { InitialMessage.ToString() }, ["reason"] = "The supplied source establishes this state." };
            foreach (var (key, value) in fields) values[key] = value;
            return values;
        }
        internal async Task<NpgsqlConnection> Open()
        { var connection = new NpgsqlConnection(ConnectionString); try { await connection.OpenAsync(Token); return connection; } catch { await connection.DisposeAsync(); throw; } }
        internal NpgsqlCommand Command(string sql, NpgsqlConnection connection)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner.Id); command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("conversation", Conversation); command.Parameters.AddWithValue("run", Run);
            command.Parameters.AddWithValue("main", MainProvider.Id); command.Parameters.AddWithValue("summary", SummaryProvider.Id);
            command.Parameters.AddWithValue("initial", InitialMessage); command.Parameters.AddWithValue("scope", Scope);
            return command;
        }
        internal async Task Sql(string sql)
        { await using var connection = await Open(); await using var command = Command(sql, connection); await command.ExecuteNonQueryAsync(Token); }
        internal async Task<object?> Scalar(string sql)
        { await using var connection = await Open(); await using var command = Command(sql, connection); return await command.ExecuteScalarAsync(Token); }
        internal async Task<string> Payload() => Assert.IsType<string>(await Scalar("SELECT payload::text FROM goal_nodes WHERE scope_id=@scope"));
        internal async Task<long> Progress() => Assert.IsType<long>(await Scalar("SELECT progress_revision FROM goal_ledgers WHERE scope_id=@scope"));
        internal async Task<ProviderDeletionPreview> Preview()
        {
            var result = await ProviderDeletion.PreviewAsync(SummaryProvider.Id, Configuration, new CurrentIdentity(Owner),
                new ProviderPluginDescriptorCatalog([Plugin]), Token);
            return Assert.IsType<ProviderDeletionPreview>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        }
        public ValueTask DisposeAsync() => new(PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id));
    }

    private sealed class SummaryRegistry(IProviderRegistryReader original, ProviderConfig summary, bool missing,
        Func<CancellationToken, Task<ProviderConfig?>>? resolve = null) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid owner, Guid id, CancellationToken token) => original.GetAsync(owner, id, token);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid owner, CancellationToken token) => original.GetDefaultChatAsync(owner, token);
        public Task<ProviderConfig?> GetDefaultGoalLedgerAsync(Guid owner, CancellationToken token) => original.GetDefaultGoalLedgerAsync(owner, token);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid owner, CancellationToken token) =>
            resolve is null ? Task.FromResult<ProviderConfig?>(missing ? null : summary) : resolve(token);
    }

    private sealed class ObservationPlugin(string type, Guid summaryId, string scenario) : IProviderPlugin,
        IProviderPromptMetricsCapability, IProviderTextCompletionCapability, IProviderFunctionSubmissionCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Goal summary fixture", ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.FunctionSubmission, []);
        internal int GoalCalls { get; private set; }
        internal int SummaryCalls { get; private set; }
        internal string Evidence { get; set; } = "";
        internal Func<Task>? BeforeSummary { get; set; }
        internal string SummaryText => scenario == "split" ? new string('a', 600) + new string('b', 600)
            : scenario == "too_long" ? new string('x', 2400)
            : "Coordinate mismatch corrected; targeted tests pass. Live verification is still pending.";
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => GetOrchestrationMetadataAsync(provider, token);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => Task.FromResult(
            new ProviderMetadata(new(ProviderContextState.Available, 32768), new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice, CancellationToken token) =>
            CountPlainPromptTokensAsync(provider, messages, token);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        { Assert.Empty(tools); return CountPlainPromptTokensAsync(provider, messages, token); }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) =>
            Task.FromResult(Assert.Single(GoalGuidance.ForProvider(messages)).Content!.Length);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessTextCompletionOptions options, CancellationToken token)
        {
            Assert.False(options.EnableThinking);
            // Real tokenizer templates may decode historical tool-call arguments.
            foreach (var call in messages.SelectMany(message => message.ToolCalls))
            {
                using var decoded = JsonDocument.Parse(call.ArgumentsJson);
                Assert.Equal(JsonValueKind.Object, decoded.RootElement.ValueKind);
            }
            if (provider.Id == summaryId) { Assert.Null(options.Function); Assert.Null(options.AdditionalFunction); }
            else Assert.Equal(PersistentGoalLedgerContract.SubmissionFunction, options.Function);
            return Task.FromResult(100);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maximum, double? temperature, int bytes, HarnessPromptCaching caching, CancellationToken token) => throw new InvalidOperationException("Explicit options required.");
        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maximum, double? temperature, int bytes, HarnessPromptCaching caching, HarnessTextCompletionOptions options, CancellationToken token)
        {
            Assert.False(options.EnableThinking);
            if (provider.Id == summaryId)
            {
                SummaryCalls++;
                Assert.Null(options.Function); Assert.Null(options.AdditionalFunction);
                Assert.Equal(GoalProgressSummary.CompletionTokens, maximum);
                Assert.Equal(2, messages.Count);
                Assert.Contains("Never deploy without explicit user approval.", messages[1].Content);
                if (BeforeSummary is not null) await BeforeSummary();
                return new(SummaryText, scenario == "output_limit" ? HarnessFinishReason.OutputLimit : HarnessFinishReason.Completed, new(100, 20, 120));
            }
            GoalCalls++;
            Assert.Equal(PersistentGoalLedgerContract.SubmissionFunction, options.Function);
            if (GoalCalls == 1)
            {
                Assert.Equal(GoalProgressSummary.Function, options.AdditionalFunction);
                return Call(GoalProgressSummary.Name, scenario == "invalid" ? "{\"detailRefs\":[\"d4\"]}"
                    : scenario == "malformed_summary" ? "{\"detailRefs\":[" : "{\"detailRefs\":[\"d2\",\"d3\"]}");
            }
            var results = messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
            Assert.NotEmpty(results);
            var calls = messages.SelectMany(message => message.ToolCalls).ToArray();
            Assert.Equal(results.Length, calls.Length);
            Assert.Equal(calls.Length, calls.Select(call => call.CallId).Distinct().Count());
            foreach (var result in results)
            {
                var received = Assert.Single(calls, call => call.CallId == result.ToolCallId);
                if (received.Name != GoalProgressSummary.Name) continue;
                using var resultBody = JsonDocument.Parse(result.Content!);
                if (resultBody.RootElement.TryGetProperty("ledgerChanged", out var changed))
                    Assert.False(changed.GetBoolean());
                else
                    Assert.Equal("error", resultBody.RootElement.GetProperty("status").GetString());
            }
            if (scenario is "repeat" or "exhausted" && GoalCalls == 2)
                return Call(GoalProgressSummary.Name, "{\"detailRefs\":[\"d3\",\"d2\"]}");
            if (scenario is "repeat" or "exhausted" && GoalCalls >= 3) Assert.Null(options.AdditionalFunction);
            if (scenario == "exhausted" && GoalCalls == 3)
                return Call(GoalProgressSummary.Name, "{\"detailRefs\":[\"d2\"]}");
            if (scenario == "context" && GoalCalls == 2)
                return Call(PersistentGoalLedgerContract.SubmissionFunction.Name, "{\"decision\":\"need_context\",\"requests\":{\"detailRefs\":[\"d4\"]}}");
            if (scenario == "corrections" && GoalCalls < 4)
                return Call(PersistentGoalLedgerContract.SubmissionFunction.Name, "{\"decision\":\"apply\",\"operations\":{}}");
            if (scenario is "invalid" or "malformed_summary" or "missing" or "output_limit" or "too_long")
                return Call(PersistentGoalLedgerContract.SubmissionFunction.Name, GoalLedgerTestDelta.Empty);
            using var last = JsonDocument.Parse(results.Last(result => calls.Any(call => call.CallId == result.ToolCallId && call.Name == GoalProgressSummary.Name)
                && HasSummary(result.Content!)).Content!);
            Assert.Equal("summarized", last.RootElement.GetProperty("status").GetString());
            Assert.Equal(Evidence, Assert.Single(last.RootElement.GetProperty("evidenceRefs").EnumerateArray()).GetString());
            var text = last.RootElement.GetProperty("summary").GetString()!;
            static bool HasSummary(string content)
            {
                using var document = JsonDocument.Parse(content);
                return document.RootElement.TryGetProperty("summary", out _);
            }
            object Operation(string op, string alias, string? value = null)
            {
                var fields = new Dictionary<string, object?>
                {
                    ["op"] = op,
                    ["detailRef"] = alias,
                    ["evidenceRefs"] = new[] { Evidence },
                    ["reason"] = "Consolidate supported progress; preserve uncertainty."
                };
                if (value is not null) fields["text"] = value;
                return fields;
            }
            var operations = scenario == "split"
                ? new[] { Operation("revise_detail", "d2", text[..600]), Operation("revise_detail", "d3", text[600..]) }
                : new[] { Operation("revise_detail", "d2", text), Operation("retract_detail", "d3") };
            return Call(PersistentGoalLedgerContract.SubmissionFunction.Name, JsonSerializer.Serialize(new { decision = "apply", operations }));
        }
        private HarnessTextCompletion Call(string name, string arguments) =>
            new(arguments, HarnessFinishReason.Completed, new(100, 10, 110),
                new("call_" + GoalCalls.ToString(System.Globalization.CultureInfo.InvariantCulture), name, arguments));
    }
}
