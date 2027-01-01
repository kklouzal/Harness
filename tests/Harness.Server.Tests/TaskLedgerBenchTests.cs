using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>What the live bench of the task ledger must keep without a model: its chats can be driven and judged, and it sends nothing it may not.</summary>
public sealed class TaskLedgerBenchTests
{
    [Fact]
    public void EveryChatCanBeDrivenAndJudged()
    {
        var chats = BenchChat.ReadAll();
        Assert.Equal(chats.Count, chats.Select(found => found.Chat.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var (chat, source) in chats)
        {
            Assert.StartsWith(chat.Experiment + "-", chat.Id, StringComparison.Ordinal);
            Assert.NotEmpty(chat.Steps);
            foreach (var step in chat.Steps)
                Assert.True((step.Say is null ? 0 : 1) + (step.Goal is null ? 0 : 1) + (step.Compact ? 1 : 0) + (step.Ledger is "on" or "off" ? 1 : 0) == 1, chat.Id);
            foreach (var request in source["requests"]?.AsArray() ?? [])
            {
                Assert.InRange(request!["step"]!.GetValue<int>(), 0, chat.Steps.Count - 1);
                Assert.NotEmpty(request["marks"]!.AsArray());
            }
            foreach (var file in (chat.Files ?? []).Concat(chat.Steps.SelectMany(step => step.Files ?? [])).Where(file => file.Value.ValueKind == JsonValueKind.Object))
            {
                var text = BenchDocuments.Write(file.Value, 1);
                Assert.Equal(text, BenchDocuments.Write(file.Value, 1));
                Assert.All(file.Value.GetProperty("facts").EnumerateArray(), fact => Assert.Contains(fact.GetString()!, text, StringComparison.Ordinal));
            }
        }
        // A third of every bank stays unseen while texts are chosen.
        foreach (var bank in chats.Where(found => found.Chat.Experiment is "E1" or "E2" or "E3" or "E4" or "E8").GroupBy(found => found.Chat.Experiment))
            Assert.InRange(bank.Count(found => found.Chat.HeldOut) / (double)bank.Count(), 0.25, 0.4);
    }

    [Fact]
    public async Task OnlyTheServersChatRequestsAreSentAndRecorded()
    {
        var directory = Directory.CreateTempSubdirectory("harness-live-traffic-").FullName;
        try
        {
            var traffic = new LiveTraffic(new Uri("https://model.test/"), directory, window: 32_000);
            using var server = new Server();
            using var client = new HttpClient(new LiveTraffic.Handler(traffic) { InnerHandler = server });
            var token = TestContext.Current.CancellationToken;
            foreach (var address in new[] { "https://elsewhere.test/v1/chat/completions", "https://model.test/v1/embeddings", "https://model.test/v1/rerank" })
                await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(address, new StringContent("{}"), token));
            Assert.Equal(0, server.Requests);

            var health = JsonNode.Parse(await client.GetStringAsync("https://model.test/health", token))!;
            Assert.Equal(32_000, health["context_length"]!.GetValue<int>());
            using (var request = new HttpRequestMessage(HttpMethod.Post, "https://model.test/v1/chat/completions") { Content = new StringContent("{\"messages\":[]}") })
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
                Assert.Equal(Server.Stream, await response.Content.ReadAsStringAsync(token));
            }
            var line = JsonNode.Parse((await File.ReadAllLinesAsync(Path.Combine(directory, "traffic.jsonl"), token))[^1])!;
            Assert.Equal(7, line["usage"]!["prompt_tokens"]!.GetValue<int>());
            Assert.True(File.Exists(Path.Combine(directory, "0002.request.json.gz")) && File.Exists(Path.Combine(directory, "0002.response.gz")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Server : HttpMessageHandler
    {
        internal const string Stream = "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":2}}\n\ndata: [DONE]\n\n";
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.Method == HttpMethod.Get ? new StringContent("{\"context_length\":1048576}", Encoding.UTF8, "application/json")
                    : new StringContent(Stream, Encoding.UTF8, "text/event-stream")
            });
        }
    }
}
