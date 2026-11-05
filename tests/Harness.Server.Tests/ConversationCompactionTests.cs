using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CompactionSettingsTests
{
    [Fact]
    public void PolicyConfigurationDoesNotRequireALegacyProviderEndpoint()
    {
        var settings = CompactionPolicySettings.FromConfiguration(
            new ConfigurationBuilder().Build());

        Assert.Equal(70, settings.TriggerPercentage);
        Assert.Equal(32_768, settings.ProtectedSuffixTokens);
        Assert.Equal(1_024, settings.ReservedCompletionTokens);
    }

    [Fact]
    public void FromConfiguration_UsesIndependentLlamaCppEndpointAndDefaults()
    {
        var settings = CompactionSettings.FromConfiguration(Configuration(
            "http://compactor.internal:8082/base", "summary-model", "90"));

        Assert.Equal(new Uri("http://compactor.internal:8082/base/"), settings.BaseUrl);
        Assert.Equal("summary-model", settings.Model);
        Assert.Equal(TimeSpan.FromSeconds(90), settings.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(900), CompactionSettings.FromConfiguration(
            Configuration("http://compactor/", "summary-model", "900")).RequestTimeout);
    }

    [Theory]
    [InlineData("Compaction:BaseUrl", "not-a-url", "absolute HTTP or HTTPS")]
    [InlineData("Compaction:BaseUrl", "ftp://compactor/", "absolute HTTP or HTTPS")]
    [InlineData("Compaction:BaseUrl", "http://compactor/?key=secret", "query or fragment")]
    [InlineData("Compaction:RequestTimeoutSeconds", "0", "1 to 900")]
    [InlineData("Compaction:RequestTimeoutSeconds", "901", "1 to 900")]
    public void FromConfiguration_StrictlyValidatesValues(string key, string value, string expected)
    {
        var values = Values("http://compactor/", "summary-model", "120");
        values[key] = value;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CompactionSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Compaction:TriggerPercentage", "0", "1 to 100")]
    [InlineData("Compaction:TriggerPercentage", "101", "1 to 100")]
    [InlineData("Compaction:ProtectedSuffixTokens", "0", "1 to 1048576")]
    [InlineData("Compaction:ReservedCompletionTokens", "0", "1 to 131072")]
    public void PolicyConfigurationStrictlyValidatesValues(string key, string value, string expected)
    {
        var values = Values("http://compactor/", "summary-model", "120");
        values[key] = value;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CompactionPolicySettings.FromConfiguration(
                new ConfigurationBuilder().AddInMemoryCollection(values).Build()));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FromConfiguration_RequiresIndependentEndpointModelAndTimeout()
    {
        var missingEndpoint = Assert.Throws<InvalidOperationException>(() =>
            CompactionSettings.FromConfiguration(new ConfigurationBuilder().Build()));
        Assert.Contains("Compaction:BaseUrl", missingEndpoint.Message, StringComparison.Ordinal);

        var missingModel = Values("http://compactor/", "summary-model", "120");
        missingModel.Remove("Compaction:Model");
        Assert.Contains("Compaction:Model", Assert.Throws<InvalidOperationException>(() =>
            CompactionSettings.FromConfiguration(new ConfigurationBuilder()
                .AddInMemoryCollection(missingModel).Build())).Message, StringComparison.Ordinal);

        var missingTimeout = Values("http://compactor/", "summary-model", "120");
        missingTimeout.Remove("Compaction:RequestTimeoutSeconds");
        Assert.Contains("Compaction:RequestTimeoutSeconds", Assert.Throws<InvalidOperationException>(() =>
            CompactionSettings.FromConfiguration(new ConfigurationBuilder()
                .AddInMemoryCollection(missingTimeout).Build())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FromConfiguration_RejectsCredentialsAndOversizedTransportFields()
    {
        Assert.Throws<InvalidOperationException>(() => CompactionSettings.FromConfiguration(
            Configuration("https://user:secret@compactor/", "summary-model", "120")));
        Assert.Throws<InvalidOperationException>(() => CompactionSettings.FromConfiguration(
            Configuration("https://compactor/" + new string('x', 2_000), "summary-model", "120")));
        Assert.Throws<InvalidOperationException>(() => CompactionSettings.FromConfiguration(
            Configuration("https://compactor/", new string('m', ProviderConfig.MaxModelLength + 1), "120")));
    }

    [Fact]
    public void FromConfiguration_AcceptsThePreviousDefaultForUpgradeCompatibility()
    {
        var values = Values("http://compactor/", "summary-model", "120");
        values["Compaction:ReservedCompletionTokens"] = "8192";

        var settings = CompactionPolicySettings.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build());

        Assert.Equal(8_192, settings.ReservedCompletionTokens);
    }

    private static IConfiguration Configuration(string url, string model, string timeout) =>
        new ConfigurationBuilder().AddInMemoryCollection(Values(url, model, timeout)).Build();

    private static Dictionary<string, string?> Values(string url, string model, string timeout) => new()
    {
        ["Compaction:BaseUrl"] = url,
        ["Compaction:Model"] = model,
        ["Compaction:RequestTimeoutSeconds"] = timeout
    };
}

public sealed class ConversationCompactionAdmissionTests
{
    [Fact]
    public void TemporaryThresholdCrossingDoesNotCompactDurableHistoryEarly()
    {
        var boundary = new ContextRequestMeasurement(
            1, DateTimeOffset.UtcNow, 183_501, 262_144, "tokens", 4_096, true);

        Assert.False(ConversationCompactionMaintenance.ShouldAutomaticallyMaintain(
            173_434, 262_144, 70, boundary));
    }

    [Fact]
    public void AdmissionExhaustionCanCompactBelowTheDurableThreshold()
    {
        var boundary = new ContextRequestMeasurement(
            1, DateTimeOffset.UtcNow, 258_048, 262_144, "tokens", 4_096, true);

        Assert.True(ConversationCompactionMaintenance.ShouldAutomaticallyMaintain(
            173_434, 262_144, 70, boundary));
    }

    [Fact]
    public void ResponseHeadroomCheckDoesNotOverflowAtLongMaximum()
    {
        Assert.False(ConversationCompactionMaintenance.HasResponseHeadroom(
            long.MaxValue, 1, int.MaxValue));
        Assert.True(ConversationCompactionMaintenance.HasResponseHeadroom(0, long.MaxValue, 0));
    }
}

public sealed class ConversationCompactionPlannerTests
{
    [Fact]
    public void ManualPlanBypassesOnlyThresholdAndProtectsActiveRun()
    {
        var older = Unit(At(1), 100);
        var active = Unit(At(2), 100) with { IsCurrentActiveRun = true };
        var newer = Unit(At(3), 100);
        ContextUnit[] units = [older, active, newer];
        Assert.Null(ConversationCompactionPlanner.Plan(units, 300, 10_000, 70, 50));
        var manual = ConversationCompactionPlanner.Plan(units, 300, 10_000, 70, 50, bypassTrigger: true);
        Assert.NotNull(manual);
        Assert.Equal([older], manual.Prefix);
        Assert.Equal(200, manual.ProtectedSuffixRenderedTokens);
        Assert.Null(ConversationCompactionPlanner.Plan(units, 300, 10_000, 70, 301, bypassTrigger: true));
        Assert.Null(ConversationCompactionPlanner.Plan([active, newer], 200, 10_000, 70, 50, bypassTrigger: true));
    }

    [Fact]
    public void BuildUnits_GroupsLeadingLegacyAssistantsWithoutDataLoss()
    {
        var first = Message(null, null, "assistant", At(1), 10);
        var second = Message(null, null, "assistant", At(2), 20);
        var user = Message(null, null, "user", At(3), 30);
        var reply = Message(null, null, "assistant", At(4), 40);

        var units = ConversationCompactionPlanner.BuildUnits(
            [reply, second, user, first], [], currentActiveRunId: null);

        Assert.Equal(2, units.Count);
        Assert.Equal([first.Id, second.Id], units[0].Items.Select(item => item.SourceId));
        Assert.Equal(30, units[0].RenderedTokens);
        Assert.Equal([user.Id, reply.Id], units[1].Items.Select(item => item.SourceId));
        Assert.Equal(70, units[1].RenderedTokens);
        Assert.All(units, unit => Assert.Equal("ordinary_turn", unit.Kind));
    }

    [Fact]
    public void BuildUnits_GroupsEachRunlessUserAndFollowingAssistantsAsOrdinaryTurn()
    {
        var userOne = Message(null, null, "user", At(1), 10);
        var replyOne = Message(null, null, "assistant", At(2), 20);
        var replyTwo = Message(null, null, "assistant", At(3), 30);
        var userTwo = Message(null, null, "user", At(4), 40);

        var units = ConversationCompactionPlanner.BuildUnits(
            [replyTwo, userTwo, userOne, replyOne], [], currentActiveRunId: null);

        Assert.Equal(2, units.Count);
        Assert.Equal([userOne.Id, replyOne.Id, replyTwo.Id], units[0].Items.Select(item => item.SourceId));
        Assert.Equal([userTwo.Id], units[1].Items.Select(item => item.SourceId));
    }

    [Fact]
    public void BuildUnits_DecomposesToolRunIntoChronologicalAtomicUnits()
    {
        var runId = Guid.NewGuid();
        var user = Message(runId, 0, "user", At(1), 20);
        var assistantBeforeTool = Message(runId, 1, "assistant", At(2), 30);
        var assistantAfterTools = Message(runId, 5, "assistant", At(6), 40);
        var succeeded = Tool(runId, 2, At(3), 5, 7, ContextToolStatus.Succeeded);
        var failed = Tool(runId, 3, At(4), 11, 13, ContextToolStatus.Failed);
        var missing = Tool(runId, 4, At(5), 17, 0, ContextToolStatus.Running);

        var units = ConversationCompactionPlanner.BuildUnits(
            [assistantAfterTools, user, assistantBeforeTool],
            [missing, failed, succeeded],
            currentActiveRunId: null);

        Assert.Equal(
            ["run_messages", "tool_execution", "tool_execution", "tool_execution", "run_messages"],
            units.Select(unit => unit.Kind));
        Assert.Equal(
            [
                ContextItemKind.Message,
                ContextItemKind.Message,
                ContextItemKind.ToolCall,
                ContextItemKind.ToolResult,
                ContextItemKind.ToolCall,
                ContextItemKind.ToolResult,
                ContextItemKind.ToolCall,
                ContextItemKind.MissingToolResult,
                ContextItemKind.Message
            ],
            units.SelectMany(unit => unit.Items).Select(item => item.Kind));
        Assert.Equal(
            [0, 1, 2, 2, 3, 3, 4, 4, 5],
            units.SelectMany(unit => unit.Items).Select(item => item.RunSequence));
        Assert.Equal([50, 12, 24, 17, 40], units.Select(unit => unit.RenderedTokens));
        Assert.Equal(ContextToolStatus.Failed, units[2].Items[1].ToolStatus);
        Assert.Equal(ContextToolStatus.Running, units[3].Items[1].ToolStatus);
        Assert.All(
            units.Where(unit => unit.Kind == "tool_execution"),
            unit => Assert.Equal(2, unit.Items.Count));
    }

    [Theory]
    [InlineData(ContextToolStatus.Succeeded, ContextItemKind.ToolResult)]
    [InlineData(ContextToolStatus.Failed, ContextItemKind.ToolResult)]
    [InlineData(ContextToolStatus.TimedOut, ContextItemKind.ToolResult)]
    [InlineData(ContextToolStatus.MalformedArguments, ContextItemKind.ToolResult)]
    [InlineData(ContextToolStatus.ExecutionFailed, ContextItemKind.ToolResult)]
    [InlineData(ContextToolStatus.Running, ContextItemKind.MissingToolResult)]
    internal void BuildUnits_RepresentsEveryPersistedToolOutcome(
        ContextToolStatus status,
        ContextItemKind resultKind)
    {
        var runId = Guid.NewGuid();
        var units = ConversationCompactionPlanner.BuildUnits(
            [Message(runId, 0, "user", At(1), 10)],
            [Tool(runId, 1, At(2), 3, status == ContextToolStatus.Running ? 0 : 5, status)],
            currentActiveRunId: null);
        var tool = Assert.Single(units, unit => unit.Kind == "tool_execution");

        Assert.Equal(ContextItemKind.ToolCall, tool.Items[0].Kind);
        Assert.Equal(status, tool.Items[0].ToolStatus);
        Assert.Equal(resultKind, tool.Items[1].Kind);
        Assert.Equal(status, tool.Items[1].ToolStatus);
    }

    [Fact]
    public void BuildUnits_PreservesEverySourceAndProtectsEveryActiveRunUnit()
    {
        var runId = Guid.NewGuid();
        var user = Message(runId, 0, "user", At(1), 10);
        var firstText = Message(runId, 1, "assistant", At(1), 20);
        var firstTool = Tool(runId, 2, At(1), 3, 5, ContextToolStatus.Succeeded);
        var secondTool = Tool(runId, 3, At(1), 7, 11, ContextToolStatus.Failed);
        var finalText = Message(runId, 4, "assistant", At(1), 13);

        var units = ConversationCompactionPlanner.BuildUnits(
            [finalText, user, firstText],
            [secondTool, firstTool],
            currentActiveRunId: runId);

        Assert.Equal(
            [user.Id, firstText.Id, firstTool.Id, firstTool.Id, secondTool.Id, secondTool.Id, finalText.Id],
            units.SelectMany(unit => unit.Items).Select(item => item.SourceId));
        Assert.Equal(
            [0, 1, 2, 2, 3, 3, 4],
            units.SelectMany(unit => unit.Items).Select(item => item.RunSequence));
        Assert.All(units, unit => Assert.True(unit.IsCurrentActiveRun));
        Assert.Equal(69, units.Sum(unit => unit.RenderedTokens));
    }

    [Fact]
    public void BuildUnits_AndPlan_ProtectEveryUnitOfTheActiveRun()
    {
        var ordinary = Message(null, null, "user", At(1), 20);
        var runId = Guid.NewGuid();
        var activeUser = Message(runId, 0, "user", At(2), 30);
        var activeTool = Tool(runId, 1, At(3), 40, 50, ContextToolStatus.Succeeded);
        var activeReply = Message(runId, 2, "assistant", At(4), 60);
        var later = Message(null, null, "user", At(5), 300);
        var units = ConversationCompactionPlanner.BuildUnits(
            [later, activeReply, ordinary, activeUser],
            [activeTool],
            currentActiveRunId: runId);

        var plan = ConversationCompactionPlanner.Plan(
            units, 800, 1_000, 80, 300);

        Assert.NotNull(plan);
        Assert.Equal([ordinary.Id], plan.Prefix.SelectMany(unit => unit.Items).Select(item => item.SourceId));
        Assert.DoesNotContain(plan.Prefix, unit => unit.IsCurrentActiveRun);
        Assert.Equal(480, plan.ProtectedSuffixRenderedTokens);
    }

    [Fact]
    public void BuildUnits_OrdersOrdinaryTurnBeforeRunAtTiedTimestamp()
    {
        var runId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var ordinaryId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var timestamp = At(1);

        var units = ConversationCompactionPlanner.BuildUnits(
            [
                Message(runId, 0, "user", timestamp, 10),
                Message(null, null, "user", timestamp, 10, ordinaryId)
            ],
            [],
            currentActiveRunId: null);

        Assert.Equal([ordinaryId, runId], units.Select(unit => unit.Id));
    }

    [Fact]
    public void BuildUnits_OrdersRunsWithTiedTimestampsDeterministicallyById()
    {
        var earlierId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var laterId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var timestamp = At(1);

        var units = ConversationCompactionPlanner.BuildUnits(
            [
                Message(laterId, 0, "user", timestamp, 10),
                Message(earlierId, 0, "user", timestamp, 10)
            ],
            [],
            currentActiveRunId: laterId);

        Assert.Equal([earlierId, laterId], units.Select(unit => unit.Id));
        Assert.False(units[0].IsCurrentActiveRun);
        Assert.True(units[1].IsCurrentActiveRun);
    }

    [Fact]
    public void Plan_ChoosesOldestPrefixAndExtendsProtectedSuffixToUnitBoundary()
    {
        var units = new[]
        {
            Unit(At(1), 100),
            Unit(At(2), 200),
            Unit(At(3), 300),
            Unit(At(4), 400)
        };

        var plan = ConversationCompactionPlanner.Plan(
            units, 800, 1_000, 80, 450);

        Assert.NotNull(plan);
        Assert.Equal(units.Take(2), plan.Prefix);
        Assert.Same(units[1], plan.Cutoff);
        Assert.Equal(300, plan.PrefixRenderedTokens);
        Assert.Equal(700, plan.ProtectedSuffixRenderedTokens);
    }

    [Fact]
    public void Plan_ProtectsActiveRunWhereverItSorts()
    {
        var first = Unit(At(1), 100);
        var active = Unit(At(2), 100, active: true);
        var later = Unit(At(3), 400);

        var plan = ConversationCompactionPlanner.Plan(
            [first, active, later], 800, 1_000, 80, 300);

        Assert.NotNull(plan);
        Assert.Equal([first], plan.Prefix);
        Assert.Equal(500, plan.ProtectedSuffixRenderedTokens);
        Assert.DoesNotContain(plan.Prefix, unit => unit.IsCurrentActiveRun);
    }

    [Fact]
    public void MaintenanceEligibilityUsesThePlannedCutAndExcludesActiveIncomplete()
    {
        var outsideCut = ToolUnit(At(1), 10);
        var insideCut = Enumerable.Range(2, 9)
            .Select(minute => ToolUnit(At(minute), 10))
            .ToArray();
        var incomplete = ToolUnit(At(11), 10, completed: false);
        var active = ToolUnit(At(12), 10) with { IsCurrentActiveRun = true };
        ContextUnit[] units = [outsideCut, .. insideCut, incomplete, active];
        var cut = new CompactionCutPlan(units, active, 120, 0);

        var selected = ConversationCompactionPlanner.SelectCompletedToolPairsForMaintenance(units, cut);

        Assert.Equal(
            new[] { outsideCut.Id }.Concat(insideCut.Select(unit => unit.Id)),
            selected);
        Assert.Empty(ConversationCompactionPlanner.SelectCompletedToolPairsForMaintenance(units, null));
    }

    [Fact]
    public void Plan_UsesOnlyTheRecentTokenSuffixForCompletedPairProtection()
    {
        var oldest = Unit(At(1), 100);
        var largePair = ToolUnit(At(2), 500);
        var recent = Unit(At(3), 100);
        ContextUnit[] units = [oldest, largePair, recent];

        var plan = ConversationCompactionPlanner.Plan(
            units, 800, 1_000, 70, 100);

        Assert.NotNull(plan);
        Assert.Equal([oldest, largePair], plan.Prefix);
        Assert.Equal(
            [largePair.Id],
            ConversationCompactionPlanner.SelectCompletedToolPairsForMaintenance(units, plan));
    }

    [Fact]
    public void Plan_UsesCeilingTriggerBoundaryAndRequiresACompleteProtectedSuffix()
    {
        var units = new[] { Unit(At(1), 100), Unit(At(2), 200), Unit(At(3), 300) };

        Assert.Null(ConversationCompactionPlanner.Plan(units, 532, 666, 80, 300));
        var boundary = ConversationCompactionPlanner.Plan(units, 533, 666, 80, 300);
        Assert.NotNull(boundary);
        Assert.Equal([units[0], units[1]], boundary.Prefix);

        Assert.Null(ConversationCompactionPlanner.Plan(
            [Unit(At(1), 100), Unit(At(2), 200)], 800, 1_000, 80, 300));
    }

    [Fact]
    public void Plan_RejectsTokenSumOverflow()
    {
        Assert.Throws<OverflowException>(() => ConversationCompactionPlanner.Plan(
            [Unit(At(1), int.MaxValue), Unit(At(2), int.MaxValue), Unit(At(3), 1)],
            int.MaxValue,
            int.MaxValue,
            80,
            int.MaxValue));
    }

    [Theory]
    [InlineData(1_000, 900, true)]
    [InlineData(1_000, 901, false)]
    [InlineData(500, 450, true)]
    [InlineData(500, 451, false)]
    [InlineData(50, 0, true)]
    [InlineData(0, 0, false)]
    public void ToolPairSummaryRequiresTenPercentSavings(
        int rawCost,
        int summarizedCost,
        bool expected)
    {
        Assert.Equal(expected, ToolPairCompactionMaintenance.ProvidesUsefulSavings(
            rawCost, summarizedCost));
    }

    [Fact]
    public void ToolPairSummarySavingsRejectInvalidCosts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ToolPairCompactionMaintenance.ProvidesUsefulSavings(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ToolPairCompactionMaintenance.ProvidesUsefulSavings(1, -1));
    }

    [Theory]
    [InlineData(32_768, 262_144, 32_768)]
    [InlineData(32_768, 131_072, 32_768)]
    [InlineData(32_768, 8_192, 2_048)]
    [InlineData(131_072, 1_048_576, 131_072)]
    [InlineData(32_768, 3, 1)]
    public void EffectiveProtectedSuffixNeverConsumesMoreThanQuarterOfContext(
        int configured,
        int contextMaximum,
        int expected)
    {
        Assert.Equal(expected, ConversationCompactionPlanner.EffectiveProtectedSuffix(
            configured, contextMaximum));
    }

    private static ContextSourceMessage Message(
        Guid? runId,
        int? runSequence,
        string role,
        DateTime createdAt,
        int tokens,
        Guid? id = null) => new(id ?? Guid.NewGuid(), runId, runSequence, role, createdAt, tokens);

    private static ContextSourceToolExecution Tool(
        Guid runId,
        int runSequence,
        DateTime createdAt,
        int callTokens,
        int resultTokens,
        ContextToolStatus status) => new(
            Guid.NewGuid(), runId, runSequence, createdAt, callTokens, resultTokens, status);

    private static ContextUnit Unit(DateTime createdAt, int tokens, bool active = false) => new(
        Guid.NewGuid(), "ordinary_turn", createdAt, active,
        [new ContextItem(ContextItemKind.Message, Guid.NewGuid(), null, tokens)], tokens);

    private static ContextUnit ToolUnit(DateTime createdAt, int tokens, bool completed = true)
    {
        var id = Guid.NewGuid();
        var status = completed ? ContextToolStatus.Succeeded : ContextToolStatus.Running;
        return new ContextUnit(id, "tool_execution", createdAt, false,
            [
                new ContextItem(ContextItemKind.ToolCall, id, 1, tokens / 2, status),
                new ContextItem(
                    completed ? ContextItemKind.ToolResult : ContextItemKind.MissingToolResult,
                    id, 1, tokens - tokens / 2, status)
            ], tokens);
    }

    private static DateTime At(int minute) => new(2026, 8, 16, 0, minute, 0, DateTimeKind.Utc);
}

public sealed class ConversationCompactionPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task PersistingToolPairSummaryAtomicallyInvalidatesNativeContinuation()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"tool-pair-continuation-{Guid.NewGuid():N}", "Owner"));

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var conversation = await InsertConversation(connection, owner.Id, "Owner agent");
            var run = await InsertRun(connection, owner.Id, conversation);
            var tool = Guid.NewGuid();
            var compactedAt = new DateTime(2026, 8, 28, 12, 0, 0, DateTimeKind.Utc);
            await using (var setup = new NpgsqlCommand("""
                UPDATE execution_scopes
                SET provider_continuation_id = 'thread-before-compaction',
                    provider_continuation_fingerprint = repeat('a', 64)
                WHERE conversation_id = @conversation AND kind='ordinary';

                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, provider_turn_id, provider_tool_name,
                    provider_arguments_json, provider_result_content, command, status,
                    stdout, stderr, exit_code, requested_at, started_at, completed_at)
                SELECT @tool, @owner, c.agent_id, c.id, @run, 1, 1,
                       'call-before-compaction', @turn, 'exec', '{}', 'raw result', 'true',
                       'succeeded', '', '', 0, @at, @at, @at
                FROM conversations c WHERE c.id = @conversation;
                """, connection))
            {
                setup.Parameters.AddWithValue("conversation", conversation);
                setup.Parameters.AddWithValue("tool", tool);
                setup.Parameters.AddWithValue("owner", owner.Id);
                setup.Parameters.AddWithValue("run", run);
                setup.Parameters.AddWithValue("turn", Guid.NewGuid());
                setup.Parameters.AddWithValue("at", compactedAt.AddMinutes(-1));
                await setup.ExecuteNonQueryAsync();
            }

            await using var readScope = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run", connection);
            readScope.Parameters.AddWithValue("run", run);
            var scope = Assert.IsType<Guid>(await readScope.ExecuteScalarAsync());
            var expected = new ToolPairMaintenanceSnapshot("exec", "succeeded", "{}", "raw result",
                "call-before-compaction", run, scope);
            Assert.True(await ToolPairCompactionMaintenance
                .PersistSummaryAndInvalidateContinuationAsync(
                    connectionString, owner.Id, conversation, tool, "compact summary",
                    compactedAt, expected, CancellationToken.None));
            Assert.False(await ToolPairCompactionMaintenance
                .PersistSummaryAndInvalidateContinuationAsync(
                    connectionString, owner.Id, conversation, tool, "replacement",
                    compactedAt.AddMinutes(1), expected, CancellationToken.None));

            await using var check = new NpgsqlCommand("""
                SELECT c.provider_continuation_id, c.provider_continuation_fingerprint,
                       te.provider_pair_summary, te.provider_pair_compacted_at
                FROM execution_scopes c
                INNER JOIN tool_executions te ON te.conversation_id = c.conversation_id
                WHERE c.conversation_id = @conversation AND c.kind='ordinary' AND te.id = @tool;
                """, connection);
            check.Parameters.AddWithValue("conversation", conversation);
            check.Parameters.AddWithValue("tool", tool);
            await using var reader = await check.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
            Assert.Equal("compact summary", reader.GetString(2));
            Assert.Equal(compactedAt, reader.GetDateTime(3));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ToolPairLifecycleMigrationBackfillsOnceAndRetiresAtExactBoundaryIdempotently()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"tool_pair_lifecycle_{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var identityKey = $"tool-pair-lifecycle-{Guid.NewGuid():N}";
        var configuration = PostgresTestSupport.Configuration(connectionString, identityKey, "Owner");

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand(
                             $"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            var owner = await TestDatabase.InitializeAsync(configuration);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var conversation = await InsertConversation(connection, owner.Id, "Owner agent");
            var run = await InsertRun(connection, owner.Id, conversation);
            var tool = Guid.NewGuid();
            var summarizedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            await using (var removeNewLifecycleColumn = new NpgsqlCommand(
                             "ALTER TABLE tool_executions DROP COLUMN provider_pair_compacted_at CASCADE",
                             connection))
                await removeNewLifecycleColumn.ExecuteNonQueryAsync();

            const string insert = """
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, provider_turn_id, provider_tool_name,
                    provider_arguments_json, provider_result_content, provider_pair_summary,
                    provider_pair_summarized_at, command, status, stdout, stderr, exit_code,
                    requested_at, started_at, completed_at)
                SELECT @id, @owner, c.agent_id, c.id, @run, 1, 1,
                       'call_1', @turn, 'exec', '{}', 'raw result', '{"kind":"provider_tool_pair_summary"}',
                       @summarized_at, 'true', 'succeeded', '', '', 0,
                       @summarized_at, @summarized_at, @summarized_at
                FROM conversations c WHERE c.id = @conversation;
                """;
            await using (var insertCommand = new NpgsqlCommand(insert, connection))
            {
                insertCommand.Parameters.AddWithValue("id", tool);
                insertCommand.Parameters.AddWithValue("owner", owner.Id);
                insertCommand.Parameters.AddWithValue("run", run);
                insertCommand.Parameters.AddWithValue("turn", Guid.NewGuid());
                insertCommand.Parameters.AddWithValue("summarized_at", summarizedAt);
                insertCommand.Parameters.AddWithValue("conversation", conversation);
                await insertCommand.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.MigrateAsync(configuration);
            Assert.Equal(summarizedAt, await Scalar<DateTime>(connection,
                "SELECT provider_pair_compacted_at FROM tool_executions WHERE id = @id", tool));
            await DatabaseInitializer.MigrateAsync(configuration);
            Assert.Equal(summarizedAt, await Scalar<DateTime>(connection,
                "SELECT provider_pair_compacted_at FROM tool_executions WHERE id = @id", tool));

            await ToolPairCompactionMaintenance.RetireExpiredRawPayloadsAsync(
                connectionString, owner.Id, conversation, summarizedAt.AddDays(120).AddTicks(-1));
            Assert.Equal(0, await Scalar<int>(connection, """
                SELECT count(*)::integer FROM tool_executions
                WHERE id = @id AND raw_payload_retired_at IS NOT NULL
                """, tool));

            var boundary = summarizedAt.AddDays(120);
            await ToolPairCompactionMaintenance.RetireExpiredRawPayloadsAsync(
                connectionString, owner.Id, conversation, boundary);
            await ToolPairCompactionMaintenance.RetireExpiredRawPayloadsAsync(
                connectionString, owner.Id, conversation, boundary.AddDays(1));
            await using var check = new NpgsqlCommand("""
                SELECT provider_arguments_json, provider_result_content, raw_payload_retired_at,
                       provider_pair_compacted_at, provider_pair_summary, status, stdout, stderr
                FROM tool_executions WHERE id = @id
                """, connection);
            check.Parameters.AddWithValue("id", tool);
            await using var reader = await check.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
            Assert.Equal(boundary, reader.GetDateTime(2));
            Assert.Equal(summarizedAt, reader.GetDateTime(3));
            Assert.Contains("provider_tool_pair_summary", reader.GetString(4), StringComparison.Ordinal);
            Assert.Equal("succeeded", reader.GetString(5));
            Assert.Equal("", reader.GetString(6));
            Assert.Equal("", reader.GetString(7));
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task SchemaIsIdempotentAndEnforcesLifecycleIntegrityAndCasPublication()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var connectionString = schema.ConnectionString;
        var identityKey = $"compaction-{Guid.NewGuid():N}";
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, identityKey, "Owner"));
        var initializedAgain = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, identityKey, "Owner"));
        Assert.Equal(owner.Id, initializedAgain.Id);

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var conversation = await InsertConversation(connection, owner.Id, "Owner agent");
            var triggerRun = await InsertRun(connection, owner.Id, conversation);
            var first = Guid.NewGuid();

            await InsertPending(connection, first, owner.Id, conversation, null, triggerRun);
            await transaction.SaveAsync("before_nonreducing_usage");
            var nonreducing = await Assert.ThrowsAsync<PostgresException>(() =>
                Execute(connection, """
                    UPDATE conversation_compactions
                    SET context_tokens_before = 100, context_tokens_after = 100
                    WHERE id = @id
                    """, first));
            Assert.Equal(PostgresErrorCodes.CheckViolation, nonreducing.SqlState);
            Assert.Equal(
                "conversation_compactions_context_reduction_check",
                nonreducing.ConstraintName);
            await transaction.RollbackAsync("before_nonreducing_usage");

            await transaction.SaveAsync("before_duplicate_pending");
            var duplicatePending = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertPending(connection, Guid.NewGuid(), owner.Id, conversation, null, triggerRun));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicatePending.SqlState);
            Assert.Equal("conversation_compactions_one_pending_idx", duplicatePending.ConstraintName);
            await transaction.RollbackAsync("before_duplicate_pending");

            await CompleteSucceeded(connection, first);
            await Publish(connection, conversation, expected: null, replacement: first, expectedRows: 1);

            var second = Guid.NewGuid();
            await InsertPending(connection, second, owner.Id, conversation, first, triggerRun);
            await CompleteSucceeded(connection, second);
            await Publish(connection, conversation, expected: null, replacement: second, expectedRows: 0);
            await Publish(connection, conversation, expected: first, replacement: second, expectedRows: 1);

            await transaction.SaveAsync("before_immutable_update");
            var immutable = await Assert.ThrowsAsync<PostgresException>(() =>
                Execute(connection, "UPDATE conversation_compactions SET content = 'changed' WHERE id = @id", second));
            Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, immutable.SqlState);
            await transaction.RollbackAsync("before_immutable_update");

            await transaction.SaveAsync("before_immutable_delete");
            var immutableDelete = await Assert.ThrowsAsync<PostgresException>(() =>
                Execute(connection, "DELETE FROM conversation_compactions WHERE id = @id", second));
            Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, immutableDelete.SqlState);
            await transaction.RollbackAsync("before_immutable_delete");

            var active = await Scalar<Guid>(connection,
                "SELECT active_compaction_id FROM execution_scopes WHERE conversation_id = @id AND kind='ordinary'", conversation);
            Assert.Equal(second, active);
            await transaction.RollbackAsync();
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SchemaRejectsInvalidParentPointerMetadataAndBounds()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"compaction-a-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"compaction-b-{Guid.NewGuid():N}", "Other"));

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var ownerConversation = await InsertConversation(connection, owner.Id, "Owner agent");
            var otherConversation = await InsertConversation(connection, other.Id, "Other agent");
            var ownerRun = await InsertRun(connection, owner.Id, ownerConversation);
            var first = Guid.NewGuid();
            await InsertPending(connection, first, owner.Id, ownerConversation, null, ownerRun);

            var pendingPointer = await Assert.ThrowsAsync<PostgresException>(() =>
                Execute(connection,
                    "UPDATE execution_scopes SET active_compaction_id = @value WHERE conversation_id = @id AND kind='ordinary'",
                    ownerConversation,
                    first));
            Assert.Equal(PostgresErrorCodes.CheckViolation, pendingPointer.SqlState);

            var pendingParent = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertPending(connection, Guid.NewGuid(), owner.Id, ownerConversation, first, ownerRun));
            Assert.Equal(PostgresErrorCodes.CheckViolation, pendingParent.SqlState);

            await CompleteFailed(connection, first);
            var failedParent = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertPending(connection, Guid.NewGuid(), owner.Id, ownerConversation, first, ownerRun));
            Assert.Equal(PostgresErrorCodes.CheckViolation, failedParent.SqlState);

            var wrongOwner = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertPending(connection, Guid.NewGuid(), other.Id, ownerConversation, null, null));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, wrongOwner.SqlState);

            var wrongRun = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertPending(connection, Guid.NewGuid(), other.Id, otherConversation, null, ownerRun));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, wrongRun.SqlState);

            var invalidDigest = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertPending(connection, Guid.NewGuid(), other.Id, otherConversation, null, null, digest: "bad"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidDigest.SqlState);

            var otherPending = Guid.NewGuid();
            await InsertPending(connection, otherPending, other.Id, otherConversation, null, null);
            var oversizedError = await Assert.ThrowsAsync<PostgresException>(() =>
                CompleteFailed(connection, otherPending, new string('x', 1001)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, oversizedError.SqlState);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private static async Task<Guid> InsertConversation(NpgsqlConnection connection, Guid ownerId, string name)
    {
        var agentId = Guid.NewGuid();
        await using (var agent = new NpgsqlCommand(
            "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner, @name, '')", connection))
        {
            agent.Parameters.AddWithValue("id", agentId);
            agent.Parameters.AddWithValue("owner", ownerId);
            agent.Parameters.AddWithValue("name", name);
            await agent.ExecuteNonQueryAsync();
        }

        var conversationId = Guid.NewGuid();
        await using var conversation = new NpgsqlCommand(
            "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner, @agent, 'Compaction')", connection);
        conversation.Parameters.AddWithValue("id", conversationId);
        conversation.Parameters.AddWithValue("owner", ownerId);
        conversation.Parameters.AddWithValue("agent", agentId);
        await conversation.ExecuteNonQueryAsync();
        return conversationId;
    }

    private static async Task<Guid> InsertRun(NpgsqlConnection connection, Guid ownerId, Guid conversationId)
    {
        var id = Guid.NewGuid();
        const string sql = "INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@id, @owner, @conversation, 'succeeded')";
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task InsertPending(
        NpgsqlConnection connection,
        Guid id,
        Guid ownerId,
        Guid conversationId,
        Guid? parentId,
        Guid? triggerRunId,
        string digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")
    {
        const string sql = """
            INSERT INTO conversation_compactions (
                id, owner_user_id, conversation_id, parent_compaction_id, trigger_run_id, status,
                cutoff_kind, cutoff_source_id, cutoff_created_at, source_unit_count,
                source_rendered_tokens, source_digest, model,
                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                provider_request_timeout_seconds, provider_configuration)
            SELECT @id, @owner, @conversation, @parent, @trigger_run, 'pending',
                    'ordinary_turn', @cutoff, clock_timestamp(), 2, 100, @digest, 'summary-model',
                    p.id, p.name, p.type, p.base_url, 'summary-model', p.request_timeout_seconds, p.configuration
            FROM providers p WHERE p.id=harness_effective_chat_provider(@owner);
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("parent", (object?)parentId ?? DBNull.Value);
        command.Parameters.AddWithValue("trigger_run", (object?)triggerRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("cutoff", Guid.NewGuid());
        command.Parameters.AddWithValue("digest", digest);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CompleteSucceeded(NpgsqlConnection connection, Guid id) =>
        await Execute(connection, """
            UPDATE conversation_compactions
            SET status = 'succeeded', content = 'summary', recent_content = '',
                output_rendered_tokens = 10,
                completed_at = clock_timestamp()
            WHERE id = @id
            """, id);

    private static async Task CompleteFailed(
        NpgsqlConnection connection,
        Guid id,
        string error = "provider unavailable") =>
        await Execute(connection, """
            UPDATE conversation_compactions
            SET status = 'failed', error = @value, completed_at = clock_timestamp()
            WHERE id = @id
            """, id, error);

    private static async Task Publish(
        NpgsqlConnection connection,
        Guid conversationId,
        Guid? expected,
        Guid replacement,
        int expectedRows)
    {
        const string sql = """
            UPDATE execution_scopes
            SET active_compaction_id = @replacement
            WHERE conversation_id = @id AND kind='ordinary'
              AND active_compaction_id IS NOT DISTINCT FROM @expected
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("replacement", replacement);
        command.Parameters.AddWithValue("expected", (object?)expected ?? DBNull.Value);
        Assert.Equal(expectedRows, await command.ExecuteNonQueryAsync());
    }

    private static async Task Execute(
        NpgsqlConnection connection,
        string sql,
        Guid id,
        object? value = null)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        if (sql.Contains("@value", StringComparison.Ordinal))
            command.Parameters.AddWithValue("value", value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(NpgsqlConnection connection, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
