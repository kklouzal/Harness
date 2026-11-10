using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Leaked Gemma channel markup on llama.cpp, end to end through the real adapter:
// the stored reply and reasoning rows (which channel delivery projects), the live
// deltas and the replayed history all see normalized text, while stored history
// with an earlier leak is left as it is.
public sealed partial class RunWorkerPostgreSqlTests
{
    private const string LegacyLeak = "<|channel>s\nthought\nLEAKED<channel|>EARLIER REPLY";

    private static string MarkupStream(params string[] contentPieces) =>
        string.Concat(contentPieces.Select((piece, index) => "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = index == 0 ? (object)new { role = "assistant", content = piece } : new { content = piece }, finish_reason = (string?)null } }
        }) + "\n\n"))
        + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: [DONE]\n\n";

    private static async Task SetEarlierAssistantAsync(Fixture fixture, string content)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE messages SET content=@content
            WHERE conversation_id=@conversation AND role='assistant' AND run_id IS NULL;
            """, connection);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<string> ReadEarlierAssistantAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT content FROM messages WHERE conversation_id=@conversation AND role='assistant' AND run_id IS NULL;",
            connection);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        return (string)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerReasoningMarkupCases
    {
        [PostgreSqlFact]
        public async Task LeakedChannelMarkupIsStoredStreamedAndReplayedAsReasoningAndReply()
        {
            var fixture = await CreateFixture();
            try
            {
                await SetEarlierAssistantAsync(fixture, LegacyLeak);
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, MarkupStream("<|chan", "nel>s\nthou", "ght\nREASON", "ING<chan", "nel|>REP", "LY"));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                using var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
                using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;

                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim, broadcaster,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label);

                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.Equal(
                    [
                        new TextualTurnRow("user", 0, "Second user"),
                        new TextualTurnRow("reasoning", 1, "thought\nREASONING"),
                        new TextualTurnRow("assistant", 2, "REPLY")
                    ],
                    await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId));

                var live = new List<AssistantDeltaBroadcaster.DeltaEvent>();
                while (subscription.Reader.TryRead(out var item)) live.Add(item);
                Assert.Equal("REPLY", string.Concat(live.Where(item => !item.Reasoning && item.Text is not null).Select(item => item.Text)));
                Assert.Equal("thought\nREASONING", string.Concat(live.Where(item => item.Reasoning && item.Text is not null).Select(item => item.Text)));

                // The earlier leak replays as its visible reply only; its stored row is unchanged.
                var request = Assert.Single(requests);
                var earlier = RequestMessages(request).Single(message => message.GetProperty("role").GetString() == "assistant");
                Assert.Equal("EARLIER REPLY", earlier.GetProperty("content").GetString());
                Assert.Equal(LegacyLeak, await ReadEarlierAssistantAsync(fixture));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AnEmptyChannelReplyFailsLikeAnyEmptyReplyAndStoresNoMarkup()
        {
            var fixture = await CreateFixture();
            try
            {
                using var client = new HttpClient(new StubHandler(_ =>
                    Task.FromResult(Sse(HttpStatusCode.OK, MarkupStream("<|channel>:\n", "<channel|>")))));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);

                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label));

                Assert.Equal(RunWorker.EmptyTerminalResponseMessage(label, reasoningSaved: false), failure.Message);
                Assert.Equal([new TextualTurnRow("user", 0, "Second user")],
                    await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
