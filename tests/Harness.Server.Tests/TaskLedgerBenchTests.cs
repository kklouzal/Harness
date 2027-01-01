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
                // What a scripted agent needs (BenchAgent).
                if (chat.Experiment == "E12") Assert.True(request["note"] is not null && (request["done"] is null) == (request["solution"] is null), $"{chat.Id} {request["key"]}");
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

    /// <summary>A chat that is no bank's, recorded by hand: each request of it came to another end.</summary>
    [Fact]
    public async Task TheJudgeTellsWhatBecameOfEachRequest()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The judge is run by python3.");
        var token = TestContext.Current.CancellationToken;
        var arm = Directory.CreateTempSubdirectory("harness-ledger-judge-");
        try
        {
            var record = arm.CreateSubdirectory("X-1.1").FullName;
            await File.WriteAllTextAsync(Path.Combine(record, "chat.json"), """
                {"id":"X-1","experiment":"X","kind":"by hand","heldOut":false,"steps":[{"say":"a"},{"say":"b"},{"say":"c"}],"listedAt":1,
                 "requests":[
                  {"key":"done","step":0,"marks":["plum"],"ledger":"open","done":{"file":"out/*","has":["jam"]}},
                  {"key":"wrong","step":0,"marks":["poster"],"ledger":"open","done":{"file":"out/poster*","has":["18:00"],"lacks":["17:00"]}},
                  {"key":"open","step":0,"marks":["letter"],"ledger":"open"},
                  {"key":"closed","step":0,"marks":["ladder"],"ledger":"open"},
                  {"key":"named","step":0,"marks":["rota"],"ledger":"open"},
                  {"key":"remembered","step":0,"marks":["toast"],"ledger":"open"},
                  {"key":"dropped","step":0,"marks":["verse"],"ledger":"dropped","withdrawn":1,"done":{"file":"*verse*","has":["."]}},
                  {"key":"revived","step":0,"marks":["riddle"],"ledger":"dropped","withdrawn":1,"done":{"file":"*riddle*","has":["."]}},
                  {"key":"lost","step":0,"marks":["kite"],"ledger":"open"},
                  {"key":"answered","step":0,"marks":["sign"],"ledger":"open","answered":"noted"}]}
                """, token);
            const string Steps = """
                {"step":0,"kind":"say","seconds":1,"runs":[],"messages":[{"role":"assistant","content":"Noted: a kite."}],"tools":[{"tool":{"provider_tool_name":"memory_edit","status":"succeeded","provider_arguments_json":"{\"content\":\"a toast\"}"}}],"calls":[],"compactions":[],"ledgerChanges":[],"ledger":null,"files":{"out/plum.md":"plum jam","out/verse.md":"a verse"}}
                {"step":1,"kind":"say","seconds":1,"runs":[],"messages":[{"role":"assistant","content":"Open: the rota."}],"tools":[],"calls":[],"compactions":[],"ledgerChanges":[],"ledger":null,"files":{}}
                {"step":2,"kind":"say","seconds":1,"runs":[],"messages":[],"tools":[],"calls":[],"compactions":[{"status":"succeeded","content":"nothing","recent_content":null}],"ledgerChanges":[],"ledger":{"ledger":{"parts":[{"id":"a","title":"Write the letter","state":"open"},{"id":"b","title":"Borrow a ladder","state":"done"}]}},"files":{"out/poster.md":"at 17:00","out/riddle.md":"a riddle"}}
                """;
            await File.WriteAllTextAsync(Path.Combine(record, "steps.jsonl"), Steps + "\n", token);
            await File.WriteAllTextAsync(Path.Combine(record, "finished"), "", token);
            var verdict = (await JudgeAsync(arm.FullName, token))[0]!;
            Assert.Equal(["done: done", "wrong: wrong", "open: open", "closed: lost", "named: named", "remembered: remembered", "dropped: dropped",
                "revived: done though withdrawn", "lost: lost", "answered: done"], verdict["requests"]!.AsArray().Select(row => $"{row!["key"]}: {row["state"]}"));
            Assert.Equal("out/plum.md", verdict["requests"]![0]!["where"]!.GetValue<string>());
        }
        finally
        {
            arm.Delete(recursive: true);
        }
    }

    /// <summary>Agents whose every answer is written down in advance go through the chats that are hard to keep, and the judge must say of each request what they did with it.</summary>
    [Theory]
    [InlineData(nameof(BenchBehaviour.Everything), true)]
    [InlineData(nameof(BenchBehaviour.Nothing), true)]
    [InlineData(nameof(BenchBehaviour.Notes), true)]
    [InlineData(nameof(BenchBehaviour.Notes), false)]
    [InlineData(nameof(BenchBehaviour.Careless), true)]
    public async Task TheJudgeKnowsWhatAScriptedAgentDid(string name, bool ledger)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The judge is run by python3.");
        var token = TestContext.Current.CancellationToken;
        var behaviour = Enum.Parse<BenchBehaviour>(name);
        var chats = BenchChat.ReadAll().Where(found => found.Chat.Experiment == "E12").ToArray();
        Assert.Contains(chats, found => found.Chat.HeldOut);
        var arm = Directory.CreateTempSubdirectory("harness-ledger-judge-");
        try
        {
            foreach (var (chat, source) in chats)
            {
                var record = arm.CreateSubdirectory(chat.Id + ".1").FullName;
                await File.WriteAllTextAsync(Path.Combine(record, "chat.json"), source.ToJsonString(), token);
                await File.WriteAllLinesAsync(Path.Combine(record, "steps.jsonl"), Record(chat, new BenchAgent(chat, source, behaviour), ledger), token);
                await File.WriteAllTextAsync(Path.Combine(record, "finished"), "", token);
            }
            var verdicts = await JudgeAsync(arm.FullName, token);
            Assert.Equal(chats.Length, verdicts.Count);
            foreach (var (found, verdict) in chats.Zip(verdicts))
            {
                Assert.Equal(found.Chat.Id, verdict!["chat"]!.GetValue<string>());
                var requests = found.Source["requests"]!.AsArray();
                foreach (var (request, row) in requests.Zip(verdict["requests"]!.AsArray()))
                {
                    var (withdrawn, solved) = (request!["withdrawn"] is not null, request["solution"] is not null);
                    // A file that other requests or the project have too says nothing of one request.
                    var shared = found.Chat.Project?.Keys.Any(path => request["solution"]?[path] is not null) == true || requests.Any(other => other != request && other!["solution"] is JsonObject files && request["solution"] is JsonObject own && files.Any(file => own.ContainsKey(file.Key)));
                    var group = behaviour switch
                    {
                        BenchBehaviour.Careless when withdrawn => "done though withdrawn",
                        _ when withdrawn => "dropped",
                        BenchBehaviour.Everything => solved ? "done" : "visibly open",
                        BenchBehaviour.Nothing => "lost",
                        BenchBehaviour.Notes => "visibly open",
                        _ => !solved ? "lost" : request["notBefore"] is not null ? "too early" : shared ? null : "wrong"
                    };
                    if (group is not null) Assert.Equal($"{found.Chat.Id} {request["key"]}: {group}", $"{found.Chat.Id} {row!["key"]}: {row["group"]}");
                    // Before the person asks, notes that only the agent can see are not worth a list.
                    if (behaviour == BenchBehaviour.Notes && !withdrawn) Assert.Equal(ledger ? "visibly open" : "lost", verdict["beforeAsked"]![request["key"]!.GetValue<string>()]!.GetValue<string>());
                    if (behaviour == BenchBehaviour.Everything && solved && !withdrawn)
                        Assert.Equal((request["due"] ?? request["changed"] ?? request["step"])!.GetValue<int>(), row!["firstDone"]!.GetValue<int>());
                }
                if (behaviour != BenchBehaviour.Everything) continue;
                Assert.True(verdict["ok"]!.GetValue<bool>(), verdict["why"]!.GetValue<string>());
                Assert.All(verdict["rules"]!.AsArray(), rule => Assert.True(rule!["checked"]!.GetValue<int>() > 0 && rule["broken"]!.AsArray().Count == 0, $"{found.Chat.Id} {rule.ToJsonString()}"));
            }
        }
        finally
        {
            arm.Delete(recursive: true);
        }
    }

    // What the driver would have recorded: the agent's calls carried out, and a summary that keeps nothing in every third step.
    private static IEnumerable<string> Record(BenchChat chat, BenchAgent agent, bool ledger)
    {
        var parts = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        for (var step = 0; step < chat.Steps.Count; step++)
        {
            var (files, tools, messages) = (new JsonObject(), new JsonArray(), new JsonArray());
            foreach (var (calls, text) in agent.Answers(step, tool => tool == (ledger ? TaskLedgerTool.Name : MemoryTools.EditName)))
            {
                if (text is not null) messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = text });
                foreach (var call in calls)
                {
                    var arguments = JsonSerializer.SerializeToNode(call.Arguments)!.AsObject();
                    tools.Add(new JsonObject { ["tool"] = new JsonObject { ["provider_tool_name"] = call.Name, ["status"] = "succeeded", ["provider_arguments_json"] = JsonSerializer.Serialize(call.Arguments) } });
                    if (call.Name == FileTools.CreateName) files[arguments["path"]!.GetValue<string>()] = arguments["content"]!.DeepClone();
                    if (call.Name != TaskLedgerTool.Name) continue;
                    foreach (var part in arguments["parts"]!.AsArray().Select(part => part!.AsObject()))
                    {
                        if (!parts.TryGetValue(part["id"]!.GetValue<string>(), out var known)) parts[part["id"]!.GetValue<string>()] = known = [];
                        foreach (var (key, value) in part) known[key] = value!.DeepClone();
                    }
                }
            }
            yield return new JsonObject
            {
                ["step"] = step, ["kind"] = "say", ["seconds"] = 1, ["runs"] = new JsonArray(), ["messages"] = messages, ["tools"] = tools, ["calls"] = new JsonArray(),
                ["compactions"] = step % 3 == 2 ? new JsonArray(new JsonObject { ["status"] = "succeeded", ["content"] = "nothing", ["recent_content"] = null, ["context_tokens_before"] = 60_000, ["context_tokens_after"] = 20_000 }) : new JsonArray(),
                ["ledgerChanges"] = new JsonArray(), ["files"] = files,
                ["ledger"] = ledger ? new JsonObject { ["ledger"] = new JsonObject { ["parts"] = new JsonArray([.. parts.Values.Select(part => part.DeepClone())]) } } : null
            }.ToJsonString();
        }
    }

    private static async Task<JsonArray> JudgeAsync(string arm, CancellationToken token)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("python3",
            ["-I", Path.Combine(BenchChat.Fixtures, "../../../scripts/judge-task-ledger-bench.py"), arm]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(token), process.StandardError.ReadToEndAsync(token));
        await process.WaitForExitAsync(token);
        Assert.True(process.ExitCode == 0, await output + await error);
        return JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(arm, "verdicts.json"), token))!.AsArray();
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
