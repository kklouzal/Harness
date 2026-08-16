using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CompactionSettingsTests
{
    [Fact]
    public void FromConfiguration_UsesIndependentLlamaCppEndpointAndDefaults()
    {
        var settings = CompactionSettings.FromConfiguration(Configuration(
            "http://compactor.internal:8082/base", "summary-model", "90"));

        Assert.Equal(new Uri("http://compactor.internal:8082/base/"), settings.BaseUrl);
        Assert.Equal("summary-model", settings.Model);
        Assert.Equal(TimeSpan.FromSeconds(90), settings.RequestTimeout);
        Assert.Equal(80, settings.TriggerPercentage);
        Assert.Equal(32_768, settings.ProtectedSuffixTokens);
        Assert.Equal(8_192, settings.ReservedCompletionTokens);
    }

    [Theory]
    [InlineData("Compaction:BaseUrl", "not-a-url", "absolute HTTP or HTTPS")]
    [InlineData("Compaction:BaseUrl", "ftp://compactor/", "absolute HTTP or HTTPS")]
    [InlineData("Compaction:BaseUrl", "http://compactor/?key=secret", "query or fragment")]
    [InlineData("Compaction:RequestTimeoutSeconds", "0", "1 to 600")]
    [InlineData("Compaction:RequestTimeoutSeconds", "601", "1 to 600")]
    [InlineData("Compaction:TriggerPercentage", "0", "1 to 100")]
    [InlineData("Compaction:TriggerPercentage", "101", "1 to 100")]
    [InlineData("Compaction:ProtectedSuffixTokens", "0", "1 to 1048576")]
    [InlineData("Compaction:ReservedCompletionTokens", "0", "1 to 131072")]
    public void FromConfiguration_StrictlyValidatesValues(string key, string value, string expected)
    {
        var values = Values("http://compactor/", "summary-model", "120");
        values[key] = value;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CompactionSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));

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
    public void FromConfiguration_BoundsCompletionReserveBelowProtectedSuffix()
    {
        var values = Values("http://compactor/", "summary-model", "120");
        values["Compaction:ProtectedSuffixTokens"] = "100";
        values["Compaction:ReservedCompletionTokens"] = "100";

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CompactionSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));

        Assert.Contains("must be less", exception.Message, StringComparison.Ordinal);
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

public sealed class ConversationCompactionPlannerTests
{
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

    private static DateTime At(int minute) => new(2026, 8, 16, 0, minute, 0, DateTimeKind.Utc);
}

public sealed class ConversationCompactionPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task SchemaIsIdempotentAndEnforcesLifecycleIntegrityAndCasPublication()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var identityKey = $"compaction-{Guid.NewGuid():N}";
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, identityKey, "Owner"));
        var initializedAgain = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                "SELECT active_compaction_id FROM conversations WHERE id = @id", conversation);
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
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"compaction-a-{Guid.NewGuid():N}", "Owner"));
        var other = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                    "UPDATE conversations SET active_compaction_id = @value WHERE id = @id",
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
                source_rendered_tokens, source_digest, model)
            VALUES (@id, @owner, @conversation, @parent, @trigger_run, 'pending',
                    'ordinary_turn', @cutoff, clock_timestamp(), 2, 100, @digest, 'summary-model');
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
            SET status = 'succeeded', content = 'summary', output_rendered_tokens = 10,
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
            UPDATE conversations
            SET active_compaction_id = @replacement
            WHERE id = @id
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
