using System.Net;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// What a viewer is told of a tool call while a run's provider writes it, through the real adapter, and that the durable
// transcript is the same however the call was cut into pieces.
public sealed partial class RunWorkerPostgreSqlTests
{
    // Hands out one part per read. A part was parsed, and its pieces published, when the next one is asked for.
    private sealed class SteppedStream(IEnumerable<string> parts, Action? asked = null, TimeSpan pause = default, string after = "end") : Stream
    {
        private readonly IEnumerator<string> _parts = parts.GetEnumerator();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            asked?.Invoke();
            await Task.Delay(pause, cancellationToken);
            if (!_parts.MoveNext())
            {
                if (after == "silence") await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return after == "break" ? throw new IOException("Connection reset by peer.") : 0;
            }
            return Encoding.UTF8.GetBytes(_parts.Current, buffer.Span);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Stepped(SteppedStream stream) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(stream) { Headers = { ContentType = new("text/event-stream") } } };

    private static string CallPiece(string call, string? finish = null) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[" + call + "]},\"finish_reason\":" + (finish is null ? "null" : "\"" + finish + "\"") + "}]}\n\n";

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerStreamedToolCallCases
    {
        [PostgreSqlTheory]
        // A whole call, one cut at the output limit, one whose arguments are no JSON: each is in the transcript as a call.
        [InlineData("{\\\"path\\\":\\\"a.txt\\\"}", "tool_calls", "kept")]
        [InlineData("{\\\"path\\\":\\\"a.t", "length", "kept")]
        [InlineData("{path", "tool_calls", "kept")]
        // The connection breaks inside the call: nothing of it is recorded.
        [InlineData("{\\\"path\\\":\\\"a.t", null, "dropped")]
        public async Task ACallIsToldPieceByPieceAndEndsAsTheTranscriptHasIt(string arguments, string? finish, string ended)
        {
            var fixture = await CreateFixture();
            try
            {
                using var broadcaster = new AssistantDeltaBroadcaster();
                AssistantDeltaBroadcaster.Subscription? subscription = null;
                var seen = new List<LiveToolCalls.Piece>();
                void Look() { while (subscription!.LiveToolCalls.TryRead(out var piece)) seen.Add(piece); }
                var half = arguments.IndexOf(':') is > 0 and var colon ? colon : 1;
                string[] parts =
                [
                    CallPiece("{\"index\":0,\"type\":\"function\",\"function\":{\"name\":\"no_such_tool\",\"arguments\":\"\"}}"),
                    CallPiece("{\"index\":0,\"id\":\"late\",\"function\":{\"arguments\":\"" + arguments[..half] + "\"}}"),
                    CallPiece("{\"index\":0,\"function\":{\"arguments\":\"" + arguments[half..] + "\"}}"),
                    .. finish is null ? Array.Empty<string>() : [CallPiece("", finish), UsageChunk(10, 8) + "data: [DONE]\n\n"]
                ];
                var requests = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++requests == 1
                    ? Stepped(new(parts, Look, after: finish is null ? "break" : "end"))
                    : Sse(HttpStatusCode.OK, MarkupStream("Done.")))));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
                using (subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!)
                {
                    var run = () => ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim, broadcaster,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label);
                    if (finish is null)
                    {
                        await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamUnavailableException>(run);
                        broadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
                    }
                    else await run();
                    Look();
                }

                var text = arguments.Replace("\\\"", "\"", StringComparison.Ordinal);
                Assert.Equal([(null, "", null), ("late", text[..text.IndexOf(text.Contains(':') ? ':' : 'p')], null), ("late", text[text.IndexOf(text.Contains(':') ? ':' : 'p')..], null), ("late", "", ended)],
                    seen.Select(piece => (piece.ProviderCallId, piece.Text, piece.Ended)));
                Assert.All(seen, piece => Assert.Equal(("no_such_tool", claim.Id), (piece.Name, piece.RunId)));
                Assert.Equal(ended == "kept" ? 1L : 0L, await ScalarAsync<long>(fixture.ConnectionString, "SELECT count(*) FROM tool_executions WHERE run_id=@id", fixture.RunId));
                // The next request has the call's result; a broken one is not repeated, since the call had begun.
                Assert.Equal(ended == "kept" ? 2 : 1, requests);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The timeout is a limit on silence: an answer that takes longer than it, with a sign of life more often, is not cut off.
        [PostgreSqlFact]
        public async Task EverySignOfLifeStartsTheTimeoutAgain()
        {
            var fixture = await CreateFixture();
            try
            {
                string[] signs =
                [
                    ": keepalive\n\n", ": keepalive\n\n", ": keepalive\n\n", ": keepalive\n\n",
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}]}\n\n",
                    "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}]}\n\n", "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}]}\n\n",
                    "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}]}\n\n", "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}]}\n\n",
                    CallPiece("{\"index\":0,\"id\":\"slow\",\"type\":\"function\",\"function\":{\"name\":\"no_such_tool\",\"arguments\":\"\"}}"),
                    CallPiece("{\"index\":0,\"function\":{\"arguments\":\"{\"}}"), CallPiece("{\"index\":0,\"function\":{\"arguments\":\"\"}}"),
                    CallPiece("{\"index\":0,\"function\":{\"arguments\":\"}\"}}"), CallPiece("", "tool_calls"), UsageChunk(10, 8), "data: [DONE]\n\n"
                ];
                var requests = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++requests == 1
                    ? Stepped(new(signs, pause: TimeSpan.FromMilliseconds(500))) : Sse(HttpStatusCode.OK, MarkupStream("Done.")))));
                await RunAsync(fixture, client, TimeSpan.FromSeconds(1.75));
                Assert.Equal(2, requests);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        // Silent in the middle of a call: the timeout ends the request, and it is not repeated, because the call had begun.
        [InlineData(false)]
        // Only keep-alives, for ever: the run waits until the person stops it.
        [InlineData(true)]
        public async Task ASilentProviderTimesOutAndOneThatOnlyLivesIsStoppedByThePerson(bool alive)
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = 0;
                string[] begun = [CallPiece("{\"index\":0,\"id\":\"cut\",\"type\":\"function\",\"function\":{\"name\":\"no_such_tool\",\"arguments\":\"{\"}}")];
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    requests++;
                    return Task.FromResult(Stepped(alive ? new(Enumerable.Repeat(": keepalive\n\n", 100_000), pause: TimeSpan.FromMilliseconds(200)) : new(begun, after: "silence")));
                }));
                using var person = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                var run = RunAsync(fixture, client, TimeSpan.FromSeconds(1), person.Token);
                if (alive)
                {
                    await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
                    Assert.False(run.IsCompleted);
                    await person.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
                }
                else
                    Assert.Equal("Provider call timed out.", RunWorker.FailureText(await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken))));
                Assert.Equal(1, requests);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        private static async Task RunAsync(Fixture fixture, HttpClient client, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp) with { ProviderRequestTimeout = timeout },
                providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, cancellationToken: cancellationToken);
        }
    }
}
