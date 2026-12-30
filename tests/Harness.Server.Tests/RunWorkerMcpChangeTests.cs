using System.Net;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Server.Tests;

// The MCP selection changes while a run works (docs/mcp.md#changes-during-a-run): off is a refusal at the call and leaves the
// prompt as it was; on changes the prompt once, at the next step of an HTTP provider's run.
public sealed partial class RunWorkerPostgreSqlTests
{
    // Two servers with the reference server's tools: "ref", echo on at the start, and "more", off.
    private sealed class McpChangeRig(Fixture fixture) : IAsyncDisposable
    {
        internal McpSelectionStore Selections { get; private set; } = null!;
        internal McpToolExecutor Executor { get; private set; } = null!;
        internal McpStore Store { get; private set; } = null!;
        internal McpConnectionManager Connections { get; private set; } = null!;
        internal McpServerConfig Ref { get; private set; } = null!;
        internal McpServerConfig More { get; private set; } = null!;
        internal List<string> Bodies { get; } = [];
        private readonly WorkspaceSettings _workspace = Workspace(fixture);

        internal static async Task<McpChangeRig> CreateAsync(Fixture fixture, McpReferenceServer reference)
        {
            var token = TestContext.Current.CancellationToken;
            reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("slow"), McpReferenceServer.Tool("search")];
            var rig = new McpChangeRig(fixture);
            (rig.Store, rig.Connections, rig.Ref) = await McpServerAsync(fixture, reference);
            await McpTestServices.RemoveServerAsync(fixture.ConnectionString, "more");
            var more = await rig.Store.CreateServerAsync(fixture.UserId, new("more", reference.Url.AbsoluteUri, null, null, true, false, false,
                null, null, null, null), token);
            await rig.Connections.TestAsync(more.Config, Guid.Empty, token);
            rig.More = (await rig.Store.GetConfigAsync(more.Config.Id, token))!;
            rig.Selections = new McpSelectionStore(rig.Store);
            rig.Executor = McpTestServices.Executor(rig.Store, rig.Connections);
            await rig.SaveAsync(rig.Ref, true, ("echo", true));
            return rig;
        }

        // As the panel, the API and /mcp save it.
        internal async Task<McpSelectionStore.View> SaveAsync(McpServerConfig server, bool? enabled, params (string Tool, bool On)[] tools) =>
            (await Selections.UpdateAsync(fixture.UserId, fixture.ConversationId,
                [new(server.Id, enabled, [.. tools.Select(tool => new McpSelectionStore.ToolChange(tool.Tool, tool.On))])],
                (_, _) => (McpStatus.Unknown, null), TestContext.Current.CancellationToken))!;

        // As an Administrator switches a server for every account in Settings.
        internal async Task SwitchAsync(McpServerConfig server, bool on)
        {
            var token = TestContext.Current.CancellationToken;
            var input = new McpServerInput(null, null, null, null, null, null, null, null, null, null, null, Enabled: on);
            Assert.True(input.OnlySwitches);
            await Store.UpdateServerAsync(server.Id, (await Store.GetConfigAsync(server.Id, token))!.Revision, input, token);
            Connections.Switched(server.Id);
        }

        // The run then does not wait for the next save.
        internal Task AgeSavesAsync() => ExecuteAsync(fixture.ConnectionString, """
            UPDATE mcp_conversation_servers SET changed_at=changed_at-interval '1 minute' WHERE conversation_id=@id;
            UPDATE mcp_servers SET updated_at=updated_at-interval '1 minute'
            WHERE id IN (SELECT server_id FROM mcp_conversation_servers WHERE conversation_id=@id)
            """, fixture.ConversationId);

        internal async Task RunAsync(RunWorker.RunClaim claim, Func<int, Task<HttpResponseMessage>> reply, IProviderPromptMetricsCapability? metrics = null)
        {
            using var client = new HttpClient(new StubHandler(async request =>
            {
                Bodies.Add(await request.Content!.ReadAsStringAsync());
                return await reply(Bodies.Count);
            }));
            var (executor, _, label) = TextualCallProvider(claim.ProviderType, client);
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, _workspace, client, claim, providerTurnExecutor: executor,
                providerPromptMetrics: metrics ?? new ToolCountingMetrics(), providerDisplayName: label, runtimeContextStatusService: new RuntimeContextStatusService(),
                providerRuntimeSystemMessage: new RuntimeStatusCapability(true), mcpTools: Executor);
        }

        internal async Task<RunWorker.RunClaim> NextRunAsync(string providerType)
        {
            await QueueToolReplayContinuationAsync(fixture);
            return (await ClaimStoredAsync(fixture.ConnectionString, providerType)).Executed;
        }

        internal string[] McpTools(int request)
        {
            using var json = JsonDocument.Parse(Bodies[request]);
            return [.. json.RootElement.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!)
                .Where(name => name.StartsWith("ref__", StringComparison.Ordinal) || name.StartsWith("more__", StringComparison.Ordinal))];
        }

        internal string SystemText(int request)
        {
            using var json = JsonDocument.Parse(Bodies[request]);
            return MessagesText(json.RootElement).First();
        }

        // The requests that do not start with the messages and tools of the one before them.
        internal int[] PrefixChanges() => [.. Enumerable.Range(1, Math.Max(0, Bodies.Count - 1)).Where(index =>
        {
            var (earlier, later) = (Read(index - 1), Read(index));
            return earlier.Tools != later.Tools || !later.Messages.Take(earlier.Messages.Length).SequenceEqual(earlier.Messages);
        })];

        internal (string[] Messages, string Tools) Read(int request)
        {
            using var json = JsonDocument.Parse(Bodies[request]);
            return ([.. json.RootElement.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText())],
                json.RootElement.GetProperty("tools").GetRawText());
        }

        public async ValueTask DisposeAsync()
        {
            await McpTestServices.RemoveServerAsync(fixture.ConnectionString, "more");
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
        }
    }

    private static HttpResponseMessage CallReply(string id, string tool) =>
        Sse(HttpStatusCode.OK, ToolCallsStream([FunctionCall(0, id, tool, new { text = id })]));
    private static HttpResponseMessage DoneReply() => Sse(HttpStatusCode.OK, TextStream("Done."));

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerMcpChangeCases
    {
        // Switched off during a call, which completes; the next call is refused; then two tools are switched on, one of a server with
        // instructions of its own; then the conversation's next runs.
        [PostgreSqlTheory]
        [InlineData(ProviderTypes.LlamaCpp)]
        [InlineData(ProviderTypes.Vllm)]
        [InlineData(ProviderTypes.TensorFold)]
        public async Task OffRefusesTheNextCallInTheSamePromptAndOnChangesThePromptOnce(string providerType)
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, instructions: "Prefer echo.");
            await using var rig = await McpChangeRig.CreateAsync(fixture, reference);
            reference.Call = async (request, _, _) =>
            {
                // The first call is in flight: its server has it already.
                if (reference.CalledTools.Count == 1) await rig.SaveAsync(rig.Ref, null, ("echo", false));
                return new CallToolResult { Content = [new TextContentBlock { Text = "answer:" + request.Arguments!["text"].GetString() }] };
            };

            await rig.RunAsync((await ClaimStoredAsync(fixture.ConnectionString, providerType)).Executed, async request =>
            {
                switch (request)
                {
                    case 1: return CallReply("one", "ref__echo");
                    case 2: return CallReply("two", "ref__echo");
                    case 3:
                        await rig.SaveAsync(rig.More, true, ("search", true));
                        await rig.SaveAsync(rig.Ref, null, ("slow", true));
                        await rig.AgeSavesAsync();
                        return CallReply("three", "ref__echo");
                    case 4: return CallReply("four", "more__search");
                    default: return DoneReply();
                }
            });

            var receipts = await ReadReceiptsAsync(fixture);
            Assert.Equal(["succeeded", "execution_failed", "execution_failed", "succeeded"], receipts.Select(receipt => receipt.Status));
            Assert.Contains("answer:one", receipts[0].Result, StringComparison.Ordinal);
            Assert.All(receipts[1..3], receipt =>
            {
                Assert.Contains("switched_off", receipt.Result, StringComparison.Ordinal);
                Assert.Contains("nothing was sent", receipt.Result, StringComparison.Ordinal);
            });
            Assert.Equal(["echo", "search"], reference.CalledTools);

            // Told once each, on the result before the first request that it concerns.
            Assert.Equal(5, rig.Bodies.Count);
            Assert.Equal([0, 1, 1, 2, 2], rig.Bodies.Select(body => body.Split(McpToolNotice.NoteKey).Length - 1));
            Assert.Contains("Switched off: ref__echo; calls are refused.", rig.Bodies[1], StringComparison.Ordinal);
            Assert.Contains("Now available: more__search, ref__slow.", rig.Bodies[3], StringComparison.Ordinal);

            // The one change: tools and server instructions together, and nothing else that was sent.
            Assert.Equal([3], rig.PrefixChanges());
            Assert.Equal(["ref__echo"], rig.McpTools(2));
            Assert.Equal(["more__search", "ref__slow"], rig.McpTools(3));
            Assert.DoesNotContain("<mcp_server name=\"more\">", rig.SystemText(2), StringComparison.Ordinal);
            Assert.Contains("<mcp_server name=\"more\">", rig.SystemText(3), StringComparison.Ordinal);
            var (before, after) = (rig.Read(2).Messages, rig.Read(3).Messages);
            Assert.Equal(before[1..], after[1..before.Length]);

            // The following turn is the same prompt again, and has nothing to tell.
            await rig.RunAsync(await rig.NextRunAsync(providerType), _ => Task.FromResult(DoneReply()));
            Assert.Equal([3], rig.PrefixChanges());
            Assert.DoesNotContain("MCP tools changed since", rig.Bodies[5], StringComparison.Ordinal);
            // A change between turns is in the next one's catalogue and status.
            await rig.SaveAsync(rig.More, false);
            var last = await rig.NextRunAsync(providerType);
            await rig.RunAsync(last, _ => Task.FromResult(DoneReply()));
            Assert.Equal(["ref__slow"], rig.McpTools(6));
            Assert.Contains("MCP tools changed since your last turn: Switched off: more__search; calls are refused.",
                rig.Bodies[6], StringComparison.Ordinal);
            Assert.Equal(last.Id, await ScalarAsync<Guid>(fixture.ConnectionString, """
                SELECT id FROM runs WHERE conversation_id=@id AND mcp_selection_revision=harness_mcp_selection_revision(conversation_id)
                """, fixture.ConversationId));
        }

        // An Administrator switches whole servers while the agent works. A server that the prompt has goes off and on without a change
        // of the prompt, and what it was answering ends well; one that was off at the start comes with the next step.
        [PostgreSqlFact]
        public async Task AnAdministratorsSwitchOfAServerReachesTheRunningAgentAndKeepsTheConversationsChoices()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, instructions: "Prefer echo.");
            await using var rig = await McpChangeRig.CreateAsync(fixture, reference);
            await rig.SaveAsync(rig.More, true, ("search", true));
            await rig.SwitchAsync(rig.More, false);
            reference.Call = async (request, _, token) =>
            {
                if (reference.CalledTools.Count == 1)
                {
                    await rig.SwitchAsync(rig.Ref, false);
                    // Longer than a close at once takes.
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                }
                return new CallToolResult { Content = [new TextContentBlock { Text = "answer:" + request.Arguments!["text"].GetString() }] };
            };

            await rig.RunAsync((await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp)).Executed, async request =>
            {
                switch (request)
                {
                    case 1: return CallReply("one", "ref__echo");
                    case 2: return CallReply("two", "ref__echo");
                    case 3:
                        await rig.SwitchAsync(rig.Ref, true);
                        return CallReply("three", "ref__echo");
                    case 4:
                        await rig.SwitchAsync(rig.More, true);
                        await rig.AgeSavesAsync();
                        return CallReply("four", "ref__echo");
                    case 5: return CallReply("five", "more__search");
                    default: return DoneReply();
                }
            });

            var receipts = await ReadReceiptsAsync(fixture);
            Assert.Equal(["succeeded", "execution_failed", "succeeded", "succeeded", "succeeded"], receipts.Select(receipt => receipt.Status));
            Assert.Contains("answer:one", receipts[0].Result, StringComparison.Ordinal);
            Assert.Contains("server_disabled", receipts[1].Result, StringComparison.Ordinal);
            Assert.Contains("nothing was sent", receipts[1].Result, StringComparison.Ordinal);
            Assert.Equal(["echo", "echo", "echo", "search"], reference.CalledTools);

            Assert.Equal([0, 1, 1, 2, 3, 3], rig.Bodies.Select(body => body.Split(McpToolNotice.NoteKey).Length - 1));
            Assert.Contains("This conversation's MCP tools changed. Switched off: ref__echo; calls are refused.", ToolText(rig, 1), StringComparison.Ordinal);
            Assert.Contains("This conversation's MCP tools changed. Now available: ref__echo.", ToolText(rig, 3), StringComparison.Ordinal);
            Assert.Contains("This conversation's MCP tools changed. Now available: more__search.", ToolText(rig, 4), StringComparison.Ordinal);
            Assert.Equal([4], rig.PrefixChanges());
            Assert.Equal(["ref__echo"], rig.McpTools(3));
            Assert.Equal(["more__search", "ref__echo"], rig.McpTools(4));

            // Off between turns: the next prompt has nothing of the server, its instructions included, and says so once.
            await rig.SwitchAsync(rig.More, false);
            await rig.RunAsync(await rig.NextRunAsync(ProviderTypes.LlamaCpp), _ => Task.FromResult(DoneReply()));
            Assert.Equal(["ref__echo"], rig.McpTools(6));
            Assert.DoesNotContain("<mcp_server name=\"more\">", rig.SystemText(6), StringComparison.Ordinal);
            Assert.Contains("MCP tools changed since your last turn: Switched off: more__search; calls are refused.", rig.Bodies[6], StringComparison.Ordinal);
            // What is saved here meanwhile takes effect with the server.
            await rig.SaveAsync(rig.More, null, ("search", false));
            Assert.Equal([], (await rig.SaveAsync(rig.Ref, true)).Servers.Single(server => server.ServerId == rig.More.Id).Tools.Where(tool => tool.Enabled));
            await rig.SwitchAsync(rig.More, true);
            await rig.RunAsync(await rig.NextRunAsync(ProviderTypes.LlamaCpp), _ => Task.FromResult(DoneReply()));
            Assert.Equal(["ref__echo"], rig.McpTools(7));
            Assert.DoesNotContain("MCP tools changed since", rig.Bodies[7].Split("Switched off: more__search")[^1], StringComparison.Ordinal);

            static string ToolText(McpChangeRig rig, int request)
            {
                using var json = JsonDocument.Parse(rig.Bodies[request]);
                return MessagesText(json.RootElement).Last();
            }
        }

        // Three saves within seconds, as single commands make them: the run waits for the last one and its prompt changes once. What an
        // Administrator approves meanwhile changes nothing until the next turn.
        [PostgreSqlFact]
        public async Task SavesCloseTogetherAndARefreshedDescriptionCostOneChangeAtMost()
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            await using var rig = await McpChangeRig.CreateAsync(fixture, reference);
            var saves = Task.CompletedTask;
            await rig.RunAsync((await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp)).Executed, async request =>
            {
                switch (request)
                {
                    case 1:
                        await rig.SaveAsync(rig.Ref, null, ("slow", true));
                        saves = SaveMoreAsync();
                        return CallReply("one", "ref__echo");
                    case 2:
                        reference.Tools = [McpReferenceServer.Tool("echo", description: "Changed description."), McpReferenceServer.Tool("slow"),
                            McpReferenceServer.Tool("search")];
                        Assert.Equal(1, (await rig.Connections.RefreshAsync(rig.Ref, Guid.Empty, token)).Changed);
                        await rig.Store.ApproveToolAsync(rig.Ref.Id, "echo",
                            (await rig.Store.ListToolsAsync(rig.Ref.Id, token))!.Single(tool => tool.Name == "echo").PendingSha256!, token);
                        return CallReply("two", "ref__echo");
                    case 3: return CallReply("three", "ref__slow");
                    default: return DoneReply();
                }
            });
            await saves;
            Assert.Equal(["more__search", "ref__echo", "ref__slow"], rig.McpTools(1));
            Assert.Equal([1], rig.PrefixChanges());
            Assert.All(rig.Bodies, body => Assert.DoesNotContain("Changed description.", body, StringComparison.Ordinal));

            async Task SaveMoreAsync()
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                await rig.SaveAsync(rig.More, true);
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                await rig.SaveAsync(rig.More, null, ("search", true));
            }
        }

        // A save before the claim is in its snapshot; one right after it, before the first request, is taken in by that request.
        [PostgreSqlFact]
        public async Task ASaveAgainstARunStartIsInTheFirstRequest()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            await using var rig = await McpChangeRig.CreateAsync(fixture, reference);
            // Queued work locks nothing: its run takes the selection of its start.
            Assert.False((await rig.SaveAsync(rig.Ref, null, ("slow", true))).ReachesRunningAgent);
            var claim = (await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp)).Executed;
            Assert.True(await ScalarAsync<bool>(fixture.ConnectionString, """
                SELECT mcp_selection_revision=harness_mcp_selection_revision(conversation_id) AND jsonb_array_length(mcp_tools)=2 FROM runs WHERE id=@id
                """, claim.Id));
            await rig.SaveAsync(rig.More, true, ("search", true));
            await rig.AgeSavesAsync();
            await rig.RunAsync(claim, request => Task.FromResult(request == 1 ? CallReply("one", "more__search") : DoneReply()));
            Assert.Equal(["more__search", "ref__echo", "ref__slow"], rig.McpTools(0));
            Assert.Empty(rig.PrefixChanges());
            Assert.Equal("succeeded", Assert.Single(await ReadReceiptsAsync(fixture)).Status);
            // It has had these tools from its first request on: no change to tell.
            Assert.All(rig.Bodies, body => Assert.DoesNotContain("MCP tools changed", body, StringComparison.Ordinal));

            // An agent that knows other tools is told in its status, also when its run calls no tool, and once.
            var next = await rig.NextRunAsync(ProviderTypes.LlamaCpp);
            await rig.SaveAsync(rig.Ref, null, ("slow", false), ("search", true));
            await rig.AgeSavesAsync();
            await rig.RunAsync(next, _ => Task.FromResult(DoneReply()));
            Assert.Equal(["more__search", "ref__echo", "ref__search"], rig.McpTools(2));
            Assert.Contains("MCP tools changed since your last turn: Now available: ref__search. Switched off: ref__slow; calls are refused.",
                rig.Bodies[2], StringComparison.Ordinal);
            await rig.RunAsync(await rig.NextRunAsync(ProviderTypes.LlamaCpp), _ => Task.FromResult(DoneReply()));
            Assert.Equal(2, rig.Bodies[3].Split("MCP tools changed").Length);
            Assert.Equal([2], rig.PrefixChanges());
        }

        // The definitions would leave the reply no room: the run goes on with the prompt it has, and says so once. A later selection
        // that fits is taken in.
        [PostgreSqlFact]
        public async Task AToolWithoutRoomInTheContextWaitsAndTheRunGoesOn()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            await using var rig = await McpChangeRig.CreateAsync(fixture, reference);
            var metrics = new ToolCountingMetrics("more__search", 8_190);
            await rig.RunAsync((await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp)).Executed, async request =>
            {
                if (request == 1)
                {
                    await rig.SaveAsync(rig.More, true, ("search", true));
                    await rig.SaveAsync(rig.Ref, null, ("echo", false));
                    await rig.AgeSavesAsync();
                }
                if (request == 3)
                {
                    await rig.SaveAsync(rig.More, false);
                    await rig.SaveAsync(rig.Ref, null, ("echo", true), ("slow", true));
                    await rig.AgeSavesAsync();
                }
                return request < 5 ? CallReply($"call-{request}", "ref__echo") : DoneReply();
            }, metrics);
            // Counted once with the tool that has no room, and not again at the next step.
            Assert.Equal(1, metrics.CountsWithTool);
            Assert.Contains("Switched off: ref__echo; calls are refused. Switched on, but the context has no room for them now: more__search;",
                rig.Bodies[1], StringComparison.Ordinal);
            Assert.Equal([0, 1, 1, 2, 2], rig.Bodies.Select(body => body.Split(McpToolNotice.NoteKey).Length - 1));
            Assert.Equal(["ref__echo"], rig.McpTools(2));
            Assert.Equal(["ref__echo", "ref__slow"], rig.McpTools(3));
            // The agent was told that echo is off, and is told that it is on again.
            Assert.Contains("Now available: ref__echo, ref__slow.", rig.Bodies[3], StringComparison.Ordinal);
            Assert.Equal([3], rig.PrefixChanges());
            Assert.Equal(["execution_failed", "execution_failed", "succeeded", "succeeded"],
                (await ReadReceiptsAsync(fixture)).Select(receipt => receipt.Status));
        }

        // A native agent's tools and a subagent's stay as its run began; a tool switched off is refused there too.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANativeAgentAndASubagentGetNewToolsWithTheirNextRun(bool native)
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            await using var rig = await McpChangeRig.CreateAsync(fixture, reference);
            if (native)
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    Assert.Equal(["ref__echo"], request.Tools!.Where(tool => tool.Mcp is not null).Select(tool => tool.Name));
                    Assert.False((await rig.SaveAsync(rig.More, true, ("search", true))).ReachesRunningAgent);
                    await rig.SaveAsync(rig.Ref, null, ("echo", false));
                    await rig.AgeSavesAsync();
                    var refused = await request.OrderedToolCallback!(new(new("one", "ref__echo", "{\"text\":\"one\"}"), []), token);
                    Assert.False(refused.Success);
                    return new HarnessTurnResult("mcp-thread", "mcp-turn", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, (await RunWorker.ClaimAsync(fixture.ConnectionString))!,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    mcpTools: rig.Executor);
            }
            else
            {
                var claim = (await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp)).Executed with { ParentConversationId = Guid.NewGuid() };
                await rig.RunAsync(claim, async request =>
                {
                    if (request == 1)
                    {
                        await rig.SaveAsync(rig.More, true, ("search", true));
                        await rig.SaveAsync(rig.Ref, null, ("echo", false));
                        await rig.AgeSavesAsync();
                    }
                    return request < 3 ? CallReply($"call-{request}", "ref__echo") : DoneReply();
                });
                Assert.Empty(rig.PrefixChanges());
                Assert.Equal(["ref__echo"], rig.McpTools(2));
            }
            Assert.Empty(reference.CalledTools);
            Assert.All(await ReadReceiptsAsync(fixture), receipt => Assert.Contains("switched_off", receipt.Result, StringComparison.Ordinal));

            await QueueToolReplayContinuationAsync(fixture);
            var next = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            Assert.Equal("more__search", await ScalarAsync<string>(fixture.ConnectionString,
                "SELECT string_agg(tool->>'harness_name', ',') FROM runs, jsonb_array_elements(mcp_tools) tool WHERE id=@id", next.Id));
            const string change = "MCP tools changed since your last turn: Now available: more__search. Switched off: ref__echo; calls are refused.";
            var context = await RunWorker.LoadContextAsync(fixture.ConnectionString, next, TestContext.Current.CancellationToken);
            Assert.Equal(change, context.McpChange);
            if (!native) return; // Its status says so.
            // A native agent has no status: its input says so, before the person's own words.
            string? input = null;
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, next,
                providerTurnExecutor: new DelegateTurnExecutor((_, request, _) =>
                {
                    input = request.Messages.Last(message => message.Kind == HarnessMessageKind.User).Content;
                    return Task.FromResult(new HarnessTurnResult("mcp-thread-2", "mcp-turn-2", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                }), providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, mcpTools: rig.Executor);
            Assert.StartsWith($"[Harness MCP tools]\n{change}\n[/Harness MCP tools]\n\n", input, StringComparison.Ordinal);
        }
    }

    // Counts a prompt whose tools include one name as large as told, any other as small.
    private sealed class ToolCountingMetrics(string? tool = null, int tokens = 0) : IProviderPromptMetricsCapability
    {
        internal int CountsWithTool { get; private set; }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new ProviderContextCapability(ProviderContextState.Available, 8_195),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(3);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options, CancellationToken cancellationToken)
        {
            if (!tools.Any(candidate => candidate.Name == tool)) return Task.FromResult(3);
            CountsWithTool++;
            return Task.FromResult(tokens);
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
