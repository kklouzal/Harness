using System.Text;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task<(HarnessReasoningReference Reference, Guid Scope)> ReadReasoningReference(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT reasoning.id,octet_length(reasoning.content),source.execution_scope_id
            FROM reasoning_messages reasoning INNER JOIN runs source ON source.id=reasoning.run_id
            WHERE reasoning.run_id=@run;
            """, connection);
        command.Parameters.AddWithValue("run", fixture.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (new(reader.GetGuid(0), reader.GetInt32(1)), reader.GetGuid(2));
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ReasoningReferenceCacheCases
    {
        [PostgreSqlFact]
        public async Task ReasoningRestoreAcceptsToolArgumentsOutsideTheContentBudget()
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                const string analysis = "r";
                await RunWorker.PersistPartialProviderTurnAsync(fixture.ConnectionString, claim, 1,
                    new("answer", analysis), TestContext.Current.CancellationToken);
                var (reference, scope) = await ReadReasoningReference(fixture);
                var messages = ReasoningReferenceCacheTests.CreateArgumentTranscript(128, reference);
                var fullTextBytes = HarnessTranscript.MeasureUtf8(messages, ProviderReasoningReplayPolicy.CurrentUserTurn);
                Assert.True(fullTextBytes > HarnessProviderLimits.MaxConversationContextContentBytes);
                Assert.True(fullTextBytes < HarnessProviderLimits.MaxConversationRequestBytes);

                await HarnessReasoningReplay.MaterializeAsync(messages, ProviderReasoningReplayPolicy.CurrentUserTurn,
                    fixture.ConnectionString, fixture.UserId, fixture.ConversationId, scope, TestContext.Current.CancellationToken);

                Assert.Equal(analysis, messages[1].ReasoningContent);
                Assert.Equal(reference, messages[1].ReasoningSource);
                Assert.Equal(fullTextBytes, HarnessTranscript.MeasureUtf8(messages, ProviderReasoningReplayPolicy.CurrentUserTurn));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExcludedReasoningRestoresFromDurableStorageAfterTemporaryUserCarrierDisappears(bool visual)
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                const string analysis = "Owned analysis 🧠";
                await RunWorker.PersistPartialProviderTurnAsync(fixture.ConnectionString, claim, 1,
                    new("answer", analysis), TestContext.Current.CancellationToken);
                var (reference, scope) = await ReadReasoningReference(fixture);
                var assistant = HarnessMessage.Assistant("answer", visual
                    ? [new("image", MediaViewTool.Name, "{\"path\":\"fixture.png\"}")] : null, analysis).WithReasoningSource(reference);
                var messages = new List<HarnessMessage> { HarnessMessage.User("task"), assistant };
                if (visual) messages.Add(HarnessMessage.ToolResult("image", "receipt", new("data:image/png;base64," + Convert.ToBase64String(GeneratedImageSanitizerTests.CreatePng(false)))));
                else messages.Add(HarnessMessage.GoalGuidance("optional notice", pending: true));

                await HarnessReasoningReplay.MaterializeAsync(messages, ProviderReasoningReplayPolicy.CurrentUserTurn,
                    fixture.ConnectionString, fixture.UserId, fixture.ConversationId, scope, TestContext.Current.CancellationToken);
                Assert.Null(messages[1].ReasoningContent);
                Assert.Equal(reference, messages[1].ReasoningSource);
                if (visual) MediaViewTool.ReleaseMedia(messages);
                else messages.RemoveAt(2);
                await HarnessReasoningReplay.MaterializeAsync(messages, ProviderReasoningReplayPolicy.CurrentUserTurn,
                    fixture.ConnectionString, fixture.UserId, fixture.ConversationId, scope, TestContext.Current.CancellationToken);
                Assert.Equal(analysis, messages[1].ReasoningContent);
                Assert.Equal(analysis, assistant.ReasoningContent); // Immutable original was not changed.
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT content FROM reasoning_messages WHERE id=@id", connection);
                command.Parameters.AddWithValue("id", reference.Id);
                Assert.Equal(analysis, await command.ExecuteScalarAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        [InlineData("missing")]
        [InlineData("length")]
        [InlineData("owner")]
        [InlineData("scope")]
        public async Task ReasoningRestoreFailureDoesNotPublishAStagedEvictionOrCrossScopeData(string failure)
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                const string analysis = "Private analysis";
                await RunWorker.PersistPartialProviderTurnAsync(fixture.ConnectionString, claim, 1,
                    new("answer", analysis), TestContext.Current.CancellationToken);
                var (reference, scope) = await ReadReasoningReference(fixture);
                var cached = HarnessMessage.Assistant("cached", reasoningContent: analysis).WithReasoningSource(reference);
                var requested = failure switch
                {
                    "missing" => new HarnessReasoningReference(Guid.NewGuid(), reference.Utf8Bytes),
                    "length" => reference with { Utf8Bytes = reference.Utf8Bytes + 1 },
                    _ => reference
                };
                var messages = new List<HarnessMessage>
                {
                    HarnessMessage.User("task"), cached, HarnessMessage.GoalGuidance("new input"),
                    HarnessMessage.Assistant("active").WithReasoningSource(requested)
                };
                await Assert.ThrowsAsync<ProviderProtocolException>(() => HarnessReasoningReplay.MaterializeAsync(messages,
                    ProviderReasoningReplayPolicy.CurrentUserTurn, fixture.ConnectionString,
                    failure == "owner" ? Guid.NewGuid() : fixture.UserId, fixture.ConversationId,
                    failure == "scope" ? Guid.NewGuid() : scope, TestContext.Current.CancellationToken));
                Assert.Same(cached, messages[1]);
                Assert.Equal(analysis, messages[1].ReasoningContent);
                Assert.Null(messages[3].ReasoningContent);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}

public sealed class ReasoningReferenceCacheTests
{
    [Fact]
    public async Task FullRequestArgumentsAreBoundedBeforeReasoningDatabaseAccess()
    {
        var messages = CreateArgumentTranscript(512, new(Guid.NewGuid(), 1));
        var assistant = messages[1];
        Assert.True(HarnessTranscript.MeasureUtf8(messages, ProviderReasoningReplayPolicy.CurrentUserTurn)
            > HarnessProviderLimits.MaxConversationRequestBytes);
        var contentBytes = messages.Sum(message => Encoding.UTF8.GetByteCount(message.Content ?? "")) + 1;
        Assert.True(contentBytes < HarnessProviderLimits.MaxConversationContextContentBytes);

        var failure = await Assert.ThrowsAsync<ProviderProtocolException>(() => HarnessReasoningReplay.MaterializeAsync(messages,
            ProviderReasoningReplayPolicy.CurrentUserTurn, "not a connection string", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Contains("aggregate UTF-8 request limit", failure.Message);
        Assert.Same(assistant, messages[1]);
        Assert.Null(messages[1].ReasoningContent);
    }

    internal static List<HarnessMessage> CreateArgumentTranscript(int callCount, HarnessReasoningReference reference)
    {
        // A parser-valid call of exactly the transport limit: content at file_create's byte cap,
        // the remainder in the (bounded) path.
        const string envelope = "{\"path\":\"\",\"content\":\"\"}";
        var content = new string('界', FileTools.MaxCallTextBytes / 3) + new string('x', FileTools.MaxCallTextBytes % 3);
        var path = new string('p', HarnessProviderLimits.MaxToolArgumentsBytes - Encoding.UTF8.GetByteCount(envelope)
            - FileTools.MaxCallTextBytes);
        Assert.InRange(path.Length, 1, FileTools.MaxPathLength);
        var arguments = $"{{\"path\":\"{path}\",\"content\":\"{content}\"}}";
        Assert.Equal(HarnessProviderLimits.MaxToolArgumentsBytes, Encoding.UTF8.GetByteCount(arguments));
        Assert.True(FileTools.TryParseCreateArguments(arguments, out _, out var argumentError), argumentError);
        var calls = Enumerable.Range(0, callCount).Select(index => new HarnessToolCall($"call-{index}", FileTools.CreateName, arguments)).ToArray();
        var assistant = HarnessMessage.Assistant(null, calls).WithReasoningSource(reference);
        var messages = new List<HarnessMessage> { HarnessMessage.User("task"), assistant };
        messages.AddRange(calls.Select(call => HarnessMessage.ToolResult(call.CallId, "receipt")));
        HarnessTranscript.Validate(messages);

        return messages;
    }

    [Fact]
    public async Task ActiveReasoningBytesAreRejectedBeforeLoadingOrPublishing()
    {
        var messages = new List<HarnessMessage> { HarnessMessage.User("task") };
        for (var index = 0; index < 9; index++)
            messages.Add(HarnessMessage.Assistant("answer").WithReasoningSource(new(Guid.NewGuid(), HarnessProviderLimits.MaxReasoningContentBytes)));
        var failure = await Assert.ThrowsAsync<ProviderProtocolException>(() => HarnessReasoningReplay.MaterializeAsync(messages,
            ProviderReasoningReplayPolicy.CurrentUserTurn, "not a connection string", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Contains("aggregate UTF-8 content limit", failure.Message);
        Assert.All(messages, message => Assert.Null(message.ReasoningContent));
    }
}
