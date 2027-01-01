using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

// The native worker over its real Unix socket (spec 9.2, 13, AC79, AC81-AC89). Each worker is the production host
// (NativeWorkerHost.StartAsync) in this process, launching real child processes. Those children are fake CLIs written
// below: they exercise the worker's launches, cwd, environment, protocol handling and the bridge, but say nothing about
// the pinned vendor binaries, which only a real Pod can prove (spec 14.4).
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class NativeWorkerBridgeTests : IAsyncDisposable
{
    private readonly List<WorkerFixture> _workers = [];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        // Newest first: a sign-in worker shares its root with the owner's worker, which owns it.
        foreach (var worker in Enumerable.Reverse(_workers)) await worker.DisposeAsync();
    }

    private async Task<WorkerFixture> WorkerAsync(Guid? owner = null, string? root = null, string role = OwnerPodTemplate.RoleOwner)
    {
        var worker = await WorkerFixture.StartAsync(owner ?? Guid.NewGuid(), root, role);
        _workers.Add(worker);
        return worker;
    }

    // The owner's sign-in Pod: its own worker on its own socket, over that owner's one home.
    private Task<WorkerFixture> SignInPodBeside(WorkerFixture owner) => WorkerAsync(owner.Owner, owner.Root, OwnerPodTemplate.RoleSignIn);

    private TwoOwners Runtimes(params WorkerFixture[] workers)
    {
        var runtimes = new TwoOwners(workers.Select(worker => (worker.Owner, (INativeWorkerClient)worker.Client)).ToArray());
        runtimes.SignInPod = async owner => (await SignInPodBeside(workers.Single(worker => worker.Owner == owner))).Client;
        return runtimes;
    }

    private static ProviderConfig Provider(string kind, Guid owner, string model = "probe-model", int timeoutSeconds = 30) =>
        new(Guid.NewGuid(), owner, "Personal " + kind, kind, null, model, TimeSpan.FromSeconds(timeoutSeconds), true, 0);

    private static HarnessToolDefinition Tool(string name)
    {
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        return new(name, "Synthetic tool " + name, schema.RootElement.Clone());
    }

    private static NativeCall TurnCall(ProviderConfig provider, Guid? run = null, long? generation = 0) =>
        new(provider.Type, provider.Id, NativeProviderSnapshot.From(provider).Revision, Guid.NewGuid(), run, null, generation);

    // ---- AC79: launches, working directory, callbacks.

    [Fact]
    public async Task ClaudeTurnRunsInTheManagedDirectoryWithTheRestrictedArgumentsAndExactCallbacks()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var run = Guid.NewGuid();
        var calls = new List<HarnessToolInvocation>();
        var streamed = new StringBuilder();
        var usage = new List<HarnessTurnUsage>();
        const string png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

        var result = await worker.Client.ExecuteTurnAsync(TurnCall(provider, run), provider, new(
            [HarnessMessage.Instruction("Policy"), HarnessMessage.User("/clear @/etc/hosts text stays text.")], provider.Model,
            Tools: [Tool("exec")],
            OrderedToolCallback: (invocation, _) =>
            {
                calls.Add(invocation);
                return Task.FromResult(new HarnessToolResult("receipt", true, Image: new(png)));
            },
            ContentDeltaCallback: text => { streamed.Append(text); return ValueTask.CompletedTask; },
            UsageUpdatedCallback: usage.Add,
            // A path a caller sets must not reach the worker: the wire has no field for it.
            WorkingDirectory: "/workspaces/forbidden"), Token);

        var launch = worker.LastClaudeLaunch();
        Assert.Equal(worker.Options.ClaudeManagedDirectory, launch.GetProperty("cwd").GetString());
        var argv = launch.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!).ToArray();
        foreach (var required in new[] { "--safe-mode", "--restricted", "--strict-mcp-config", "--setting-sources=", "--tools=", "--disable-slash-commands" })
            Assert.Contains(required, argv);
        Assert.DoesNotContain(argv, argument => argument.Contains("forbidden", StringComparison.Ordinal));
        Assert.Equal(worker.Options.ClaudeHome, launch.GetProperty("home").GetString());
        Assert.False(launch.GetProperty("inherited").GetBoolean());

        var call = Assert.Single(calls);
        Assert.Equal("exec", call.Call.Name);
        Assert.Equal("toolu_fixture", call.Call.CallId);
        Assert.Equal("Before tool.", Assert.Single(call.PrecedingOutput).Content);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Equal("Before tool.", streamed.ToString());
        Assert.NotEmpty(usage);
        // What the CLI received over the bridge: the same text, unexpanded, and the tool's image.
        var received = worker.ClaudeReceived();
        Assert.Contains("/clear @/etc/hosts text stays text.", received, StringComparison.Ordinal);
        Assert.Contains("image/png", received, StringComparison.Ordinal);
        Assert.DoesNotContain("forbidden", received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CodexTurnSendsTheManagedDirectoryEverywhereAProjectPathUsedToGo()
    {
        var worker = await WorkerAsync();
        worker.SetCodexSignedIn();
        var provider = Provider(ProviderTypes.Codex, worker.Owner, "fixture-model");
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offered = 0;
        var calls = new List<HarnessToolCall>();

        var result = await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new(
            [HarnessMessage.Instruction("Policy"), HarnessMessage.User("Do the thing.")], provider.Model,
            Tools: [Tool("exec")],
            OrderedToolCallback: (invocation, _) =>
            {
                calls.Add(invocation.Call);
                return Task.FromResult(new HarnessToolResult("receipt", true));
            },
            WorkingDirectory: "/workspaces/forbidden",
            Guidance: new(
                (threadId, _) => { started.TrySetResult(threadId); return Task.CompletedTask; },
                _ => { Interlocked.Increment(ref offered); return Task.FromResult<GuidanceOffer?>(null); },
                _ => Task.CompletedTask)), Token);

        Assert.Equal("fixture-thread", await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal("exec", Assert.Single(calls).Name);
        Assert.Equal("fixture-thread", result.ContinuationId);
        var requests = worker.CodexRequests();
        var managed = worker.Options.CodexManagedDirectory;
        foreach (var method in new[] { "thread/start", "turn/start" })
            Assert.Equal(managed, requests.Single(request => request.GetProperty("method").GetString() == method).GetProperty("params").GetProperty("cwd").GetString());
        Assert.Equal(managed, requests.Single(request => request.GetProperty("method").GetString() == "config/read").GetProperty("params").GetProperty("cwd").GetString());
        Assert.DoesNotContain("forbidden", File.ReadAllText(worker.CodexRequestLog), StringComparison.Ordinal);
        var thread = requests.Single(request => request.GetProperty("method").GetString() == "thread/start").GetProperty("params");
        Assert.Empty(thread.GetProperty("environments").EnumerateArray());
        Assert.False(thread.GetProperty("config").GetProperty("agents.enabled").GetBoolean());

        // Resume keeps the managed directory too: a resumed thread is never re-rooted in a project.
        await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new(
            [HarnessMessage.User("Again.")], provider.Model, ContinuationId: "fixture-thread"), Token);
        var resume = worker.CodexRequests().Single(request => request.GetProperty("method").GetString() == "thread/resume");
        Assert.Equal(managed, resume.GetProperty("params").GetProperty("cwd").GetString());
    }

    [Fact]
    public async Task APreturnMissingCodexContinuationKeepsItsRecoveryCategoryAcrossTheWorker()
    {
        var worker = await WorkerAsync();
        worker.SetCodexSignedIn();
        var provider = Provider(ProviderTypes.Codex, worker.Owner, "fixture-model");
        var request = new HarnessTurnRequest([HarnessMessage.User("Continue")], provider.Model,
            ContinuationId: "019b0000-0000-7000-8000-000000000000");
        await Assert.ThrowsAsync<CodexContinuationMissingException>(() =>
            worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token));
        Assert.Contains(worker.CodexRequests(), frame => frame.GetProperty("method").GetString() == "thread/resume");
        Assert.DoesNotContain(worker.CodexRequests(), frame => frame.GetProperty("method").GetString() == "turn/start");
    }

    [Fact]
    public async Task SteeringCrossesTheBridgeAndItsOutcomeComesBack()
    {
        var worker = await WorkerAsync();
        worker.SetCodexSignedIn();
        var provider = Provider(ProviderTypes.Codex, worker.Owner, "fixture-model");
        var steering = new SingleSteering("Change course.");

        await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new(
            [HarnessMessage.User("wait-for-steer")], provider.Model, Steering: steering), Token);

        Assert.True(await steering.Instruction.Delivery.WaitAsync(TimeSpan.FromSeconds(5), Token));
        var steer = worker.CodexRequests().Single(request => request.GetProperty("method").GetString() == "turn/steer");
        Assert.Contains("Change course.", steer.GetRawText(), StringComparison.Ordinal);
    }

    private sealed class SingleSteering(string content) : IRunSteeringSource
    {
        internal RunSteeringInstruction Instruction { get; } = new(content);
        public async IAsyncEnumerable<RunSteeringInstruction> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return Instruction;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    // The inactivity deadline is the provider's, paused while a tool runs. A remote callback must pause it the same.
    [Fact]
    public async Task ACallbackLongerThanTheProviderTimeoutDoesNotTimeOutTheTurn()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner, timeoutSeconds: 2);

        var result = await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new(
            [HarnessMessage.User("Slow tool.")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4), token);
                return new HarnessToolResult("late receipt", true);
            }), Token);

        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Contains("late receipt", worker.ClaudeReceived(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoOwnersWorkersKeepSeparateHomesWithConcurrentTurns()
    {
        var alice = await WorkerAsync();
        var bob = await WorkerAsync();
        alice.SetClaudeSignedIn();
        bob.SetClaudeSignedIn();
        var aliceProvider = Provider(ProviderTypes.ClaudeCode, alice.Owner);
        var bobProvider = Provider(ProviderTypes.ClaudeCode, bob.Owner);
        Task<HarnessTurnResult> Turn(WorkerFixture worker, ProviderConfig provider) => worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new(
            [HarnessMessage.User("Hello " + worker.Owner)], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: (_, _) => Task.FromResult(new HarnessToolResult("receipt", true))), Token);

        await Task.WhenAll(Turn(alice, aliceProvider), Turn(bob, bobProvider));

        Assert.Equal(alice.Options.ClaudeHome, alice.LastClaudeLaunch().GetProperty("home").GetString());
        Assert.Equal(bob.Options.ClaudeHome, bob.LastClaudeLaunch().GetProperty("home").GetString());
        Assert.DoesNotContain(bob.Owner.ToString(), alice.ClaudeReceived(), StringComparison.Ordinal);
        Assert.DoesNotContain(alice.Owner.ToString(), bob.ClaudeReceived(), StringComparison.Ordinal);
    }

    // ---- AC86 and spec 9.2.2: the envelope, on every call, in the worker.

    [Fact]
    public async Task EveryRouteRefusesAMissingTokenOrAnEnvelopeForAnotherWorker()
    {
        var worker = await WorkerAsync();
        using var raw = worker.RawClient();
        using (var health = await raw.GetAsync("http://worker/healthz", Token))
        {
            Assert.Equal(HttpStatusCode.NoContent, health.StatusCode);
            Assert.Empty(await health.Content.ReadAsByteArrayAsync(Token));
        }
        foreach (var path in new[] { "v1/state", "v1/auth/status", "v1/catalog/list", "v1/turns", "v1/settle", "v1/handshake" })
        {
            using var noToken = await raw.PostAsync("http://worker/" + path, null, Token);
            Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        }
        raw.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", worker.Options.Token);

        var good = await worker.GoodEnvelopeAsync();
        var refused = new[]
        {
            good with { OwnerUserId = Guid.NewGuid() },
            good with { Generation = Guid.NewGuid() },
            good with { PodUid = "recycled-pod" },
            good with { InstanceId = Guid.NewGuid() },
            good with { NativeContainerId = "another-process" }
        };
        foreach (var envelope in refused)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://worker/v1/state");
            request.Headers.TryAddWithoutValidation(NativeBridgeLimits.EnvelopeHeader, envelope.Encode());
            using var response = await raw.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains(NativeBridgeError.Binding, await response.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        }
        using (var none = await raw.GetAsync("http://worker/v1/state", Token)) Assert.Equal(HttpStatusCode.Conflict, none.StatusCode);
        using (var request = new HttpRequestMessage(HttpMethod.Get, "http://worker/v1/state"))
        {
            request.Headers.TryAddWithoutValidation(NativeBridgeLimits.EnvelopeHeader, good.Encode());
            using var accepted = await raw.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        // A handshake for another identity, or later for another instance, is refused. The first instance stays bound.
        var handshakes = new[]
        {
            new NativeHandshakeRequest(good.InstanceId, Guid.NewGuid(), good.Generation, good.PodUid, NativeWorkerClient.ProtocolVersion, OwnerPodTemplate.RoleOwner),
            new NativeHandshakeRequest(good.InstanceId, good.OwnerUserId, Guid.NewGuid(), good.PodUid, NativeWorkerClient.ProtocolVersion, OwnerPodTemplate.RoleOwner),
            new NativeHandshakeRequest(good.InstanceId, good.OwnerUserId, good.Generation, "recycled-pod", NativeWorkerClient.ProtocolVersion, OwnerPodTemplate.RoleOwner),
            new NativeHandshakeRequest(good.InstanceId, good.OwnerUserId, good.Generation, good.PodUid, NativeWorkerClient.ProtocolVersion + 1, OwnerPodTemplate.RoleOwner),
            new NativeHandshakeRequest(good.InstanceId, good.OwnerUserId, good.Generation, good.PodUid, NativeWorkerClient.ProtocolVersion, OwnerPodTemplate.RoleSignIn),
            new NativeHandshakeRequest(Guid.NewGuid(), good.OwnerUserId, good.Generation, good.PodUid, NativeWorkerClient.ProtocolVersion, OwnerPodTemplate.RoleOwner)
        };
        foreach (var handshake in handshakes)
        {
            using var response = await raw.PostAsync("http://worker/v1/handshake", Json(handshake), Token);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
    }

    [Fact]
    public async Task RepliesAndBodiesAreRefusedUnlessTheyMatchWhatTheWorkerIsWaitingFor()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var call = TurnCall(provider);
        using var raw = worker.AuthorizedClient();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = worker.Client.ExecuteTurnAsync(call, provider, new(
            [HarnessMessage.User("Hold on a tool.")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new HarnessToolResult("receipt", true);
            }), Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);

        var good = await worker.GoodEnvelopeAsync();
        var envelope = good with { NativeKind = provider.Type, OperationId = call.OperationId };
        async Task<HttpStatusCode> PostAsync(string path, object? body, NativeEnvelope? with = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://worker/" + path) { Content = body is null ? null : Json(body) };
            request.Headers.TryAddWithoutValidation(NativeBridgeLimits.EnvelopeHeader, (with ?? envelope).Encode());
            using var response = await raw.SendAsync(request, Token);
            return response.StatusCode;
        }
        // A frame nothing waits on, an operation that is not running, and an envelope naming a different one.
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync($"v1/turns/{call.OperationId:D}/reply", new NativeTurnReply(99_999)));
        var absent = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync($"v1/turns/{absent:D}/cancel", null, envelope with { OperationId = absent }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync($"v1/turns/{call.OperationId:D}/cancel", null, envelope with { OperationId = Guid.NewGuid() }));
        // A body the contract does not have: no field of it can name an owner, node or permission.
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync($"v1/turns/{call.OperationId:D}/reply", new { seq = 1, node = "another-node" }));
        // The same operation twice would be a replay: it never starts.
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync("v1/turns", MinimalStart(provider), envelope with
        {
            ProviderId = provider.Id,
            ConfigurationRevision = NativeProviderSnapshot.From(provider).Revision,
            AuthGeneration = 0
        }));
        // A provider snapshot that is not the configuration the envelope names fails the turn before any launch.
        var launches = worker.ClaudeLaunchCount();
        var other = Guid.NewGuid();
        using (var request = new HttpRequestMessage(HttpMethod.Post, "http://worker/v1/turns") { Content = Json(MinimalStart(provider)) })
        {
            request.Headers.TryAddWithoutValidation(NativeBridgeLimits.EnvelopeHeader, (envelope with
            {
                OperationId = other,
                ProviderId = provider.Id,
                ConfigurationRevision = "not-this-revision",
                AuthGeneration = 0
            }).Encode());
            using var response = await raw.SendAsync(request, Token);
            var text = await response.Content.ReadAsStringAsync(Token);
            Assert.Contains("invalid_argument", text, StringComparison.Ordinal);
        }
        Assert.Equal(launches, worker.ClaudeLaunchCount());
        // A body over its route's bound. The worker refuses it from the declared length and closes the connection
        // without reading the body, so a client still sending it may see its write fail before the 413 arrives. With
        // Expect: 100-continue the body waits for the worker's answer, which makes the refusal the observed outcome.
        var oversized = new string('x', ProviderAuthenticationEndpoints.MaxAuthorizationCodeBodyBytes + 1);
        var waitForAnswer = UnixSocketHttp.Handler(worker.Options.SocketPath);
        waitForAnswer.Expect100ContinueTimeout = TimeSpan.FromMinutes(1);
        using (var expecting = new HttpClient(waitForAnswer))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "http://worker/v1/auth/submit-code") { Content = Json(new NativeLoginCode("login", oversized)) })
        {
            expecting.DefaultRequestHeaders.Authorization = raw.DefaultRequestHeaders.Authorization;
            request.Headers.ExpectContinue = true;
            request.Headers.TryAddWithoutValidation(NativeBridgeLimits.EnvelopeHeader, envelope.Encode());
            using var response = await expecting.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        }

        release.TrySetResult();
        await turn;
    }

    private static NativeTurnStart MinimalStart(ProviderConfig provider) => new(
        NativeProviderSnapshot.From(provider), [NativeWireMessage.From(HarnessMessage.User("Hello"))], provider.Model, null, null, null, null, null, null,
        HarnessToolChoice.Auto, HarnessPromptCaching.PreferReuse, false, HarnessProviderRequestLane.ForegroundConversation,
        new(false, false, false, false, false, false, false, false, false));

    private static ByteArrayContent Json<T>(T value)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, NativeBridgeJson.Options));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    // ---- AC86: a worker that breaks the contract, over a real socket. It gets to choose nothing.

    private static HarnessTurnRequest ToolRequest(ProviderConfig provider, Func<HarnessToolInvocation, CancellationToken, Task<HarnessToolResult>> tool, params string[] advertised) =>
        new([HarnessMessage.User("Hello")], provider.Model, Tools: advertised.Select(Tool).ToArray(), OrderedToolCallback: tool);

    private static readonly NativeWireResult Done = new("session", "turn", "Done.", null, new(1, 1, 0), HarnessFinishReason.Completed, null, false);

    public static TheoryData<string> Violations => new()
    {
        "unadvertised", "out-of-order", "unknown-field", "after-terminal", "unadmitted", "oversized-frame", "negative-usage",
        "padded-heartbeat", "padded-tool"
    };

    [Theory]
    [MemberData(nameof(Violations))]
    public async Task ABrokenStreamStopsTheTurnAndDispatchesNothingFurther(string violation)
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var dispatched = new ConcurrentQueue<string>();
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            switch (violation)
            {
                case "unadvertised":
                    await turn.ToolAsync("call-1", "not_advertised");
                    break;
                case "out-of-order":
                    await turn.WriteAsync(new NativeFrame(7, NativeFrameTypes.Content, Text: "x"));
                    break;
                case "unknown-field":
                    await turn.WriteRawAsync("""{"seq":1,"type":"tool","owner":"someone-else","node":"another","call":{"callId":"c","name":"exec","argumentsJson":"{}"}}""");
                    break;
                case "after-terminal":
                    await turn.TerminalAsync(Done);
                    await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Content, Text: "late"));
                    break;
                case "unadmitted":
                    await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.GuidancePrepare));
                    break;
                case "oversized-frame":
                    await turn.WriteRawAsync("""{"seq":1,"type":"content","text":"x""");
                    var chunk = new byte[1024 * 1024];
                    Array.Fill(chunk, (byte)'x');
                    for (var written = 0; written < NativeBridgeLimits.MaxFrameBytes + chunk.Length; written += chunk.Length)
                        await turn.WriteBytesAsync(chunk);
                    break;
                case "negative-usage":
                    await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Terminal,
                        Result: Done with { Usage = new(-1, 1, 0) }));
                    break;
                // Heartbeats and tool calls are outside the stream bound, so anything riding along would be stream nothing counts.
                case "padded-heartbeat":
                    await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Heartbeat, Text: new string('x', 1024)));
                    break;
                case "padded-tool":
                    await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Tool, Text: new string('x', 1024),
                        Call: new("call-1", "exec", "{}"), Output: []));
                    break;
            }
            await turn.HoldOpenAsync();
        });

        var request = ToolRequest(provider, (invocation, _) =>
        {
            dispatched.Enqueue(invocation.Call.CallId);
            return Task.FromResult(new HarnessToolResult("receipt", true));
        }, "exec");
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token).WaitAsync(TimeSpan.FromSeconds(60), Token));
        Assert.Empty(dispatched);
    }

    [Fact]
    public async Task AnOverlargeStreamIsRefusedEvenWhenEveryFrameIsWithinItsBound()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var text = new string('x', 900 * 1024);
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            // Output frames are acknowledged one at a time, as a real worker's would be, but their total is bounded.
            while (true) await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Usage, Usage: new(1, 1, 0), Text: text));
        });
        var request = new HarnessTurnRequest([HarnessMessage.User("Hello")], provider.Model, UsageUpdatedCallback: _ => { });
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token).WaitAsync(TimeSpan.FromSeconds(60), Token));
    }

    // A normal tool frame, with the output that preceded its call, still dispatches; that output counts toward the stream's bound.
    [Fact]
    public async Task AToolFramesPrecedingOutputDispatchesWithItAndCountsAgainstTheStream()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var output = new HarnessOutputItem[] { new(false, new string('a', 1024 * 1024)), new(true, new string('r', 1024 * 1024)) };
        await using (var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Tool, Call: new("call-1", "exec", "{}"), Output: output));
            await turn.ReadReplyAsync();
            await turn.TerminalAsync(Done);
        }))
        {
            IReadOnlyList<HarnessOutputItem>? seen = null;
            var result = await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, ToolRequest(provider, (invocation, _) =>
            {
                seen = invocation.PrecedingOutput;
                return Task.FromResult(new HarnessToolResult("receipt", true));
            }, "exec"), Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
            Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
            Assert.Equal(output.Select(item => (item.Reasoning, item.Content)), seen!.Select(item => (item.Reasoning, item.Content)));
        }

        // Unanswered calls each holding 2 MiB of output: the stream's 64 MiB bound ends the turn before the callback limit could.
        var dispatched = 0;
        await using var flooding = await ScriptedWorker.StartAsync(async turn =>
        {
            for (var call = 0; call < NativeBridgeLimits.MaxOutstandingCallbacks; call++)
                await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Tool, Call: new($"call-{call}", "exec", "{}"), Output: output));
            await turn.HoldOpenAsync();
        });
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => flooding.Client.ExecuteTurnAsync(TurnCall(provider), provider, ToolRequest(provider, async (_, token) =>
        {
            Interlocked.Increment(ref dispatched);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HarnessToolResult("unreachable", true);
        }, "exec"), Token).WaitAsync(TimeSpan.FromSeconds(60), Token));
        Assert.InRange(Volatile.Read(ref dispatched), 1, (int)(NativeBridgeLimits.MaxStreamBytes / (2 * 1024 * 1024)));
    }

    [Fact]
    public async Task LossAfterADispatchedToolIsAnUnknownOutcomeAndTheToolIsNeverReplayed()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var dispatched = 0;
        var toolDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moreRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Content, Text: "Partial."));
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Tool, Call: new("call-1", "exec", "{}"), Output: []));
            await toolDone.Task;
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Content, Text: "More."));
            // An abort resets the connection, and a reset discards what the reader has not taken yet. A worker that vanishes
            // mid-frame loses that frame, which is not what this test is about: it vanishes after the server read it.
            await moreRead.Task;
            turn.Abort();
        });
        var request = new HarnessTurnRequest([HarnessMessage.User("Hello")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: (_, _) =>
            {
                Interlocked.Increment(ref dispatched);
                toolDone.TrySetResult();
                return Task.FromResult(new HarnessToolResult("effect happened", true));
            },
            ContentDeltaCallback: delta =>
            {
                if (delta == "More.") moreRead.TrySetResult();
                return ValueTask.CompletedTask;
            });

        var failure = await Assert.ThrowsAsync<NativeBridgeLostException>(() =>
            worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token).WaitAsync(TimeSpan.FromSeconds(30), Token));

        Assert.Equal(1, Volatile.Read(ref dispatched));
        Assert.Equal("More.", failure.PartialTurn.Content);
        Assert.Contains("unknown", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsAssignableFrom<IHarnessProviderStreamFailure>(failure);
    }

    // The CLI cancelled a call the server was still running. The worker has stopped waiting, so its refusal of the late reply is not a lost bridge.
    [Fact]
    public async Task AReplyToACallTheNativeSideCancelledIsNotALostBridge()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            turn.RefuseReplies(replied);
            var tool = turn.NextSeq();
            await turn.WriteAsync(new NativeFrame(tool, NativeFrameTypes.Tool, Call: new("call-1", "exec", "{}"), Output: []));
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Cancel, Target: tool));
            await replied.Task;
            await turn.TerminalAsync(Done);
        });
        var request = ToolRequest(provider, async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            return new HarnessToolResult("unreachable", true);
        }, "exec");

        var result = await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.True(cancelled.Task.IsCompletedSuccessfully);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
    }

    // The worker still waits for the reply that did not arrive, so its heartbeats are all that will ever follow.
    [Fact]
    public async Task AReplyThatCannotBeDeliveredEndsTheTurnWhileTheWorkerOnlyBeats()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            turn.LosesReplies = true;
            await turn.ToolAsync("call-1", "exec");
            while (true)
            {
                await Task.Delay(20, turn.Aborted);
                await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Heartbeat));
            }
        });
        await Assert.ThrowsAsync<NativeBridgeLostException>(() => worker.Client.ExecuteTurnAsync(TurnCall(provider), provider,
            ToolRequest(provider, (_, _) => Task.FromResult(new HarnessToolResult("done", true)), "exec"), Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
    }

    [Fact]
    public async Task AStreamThatGoesSilentCountsAsLost()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        await using var worker = await ScriptedWorker.StartAsync(turn => turn.HoldOpenAsync(), TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAsync<NativeBridgeLostException>(() => worker.Client.ExecuteTurnAsync(TurnCall(provider), provider,
            new([HarnessMessage.User("Hello")], provider.Model), Token).WaitAsync(TimeSpan.FromSeconds(30), Token));
    }

    [Fact]
    public async Task AfterACancelNothingNewIsDispatchedAndTheWorkersWordIsAwaited()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var dispatched = 0;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var replies = new TaskCompletionSource<NativeTurnReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Heartbeat));
            await turn.CancelRequested.WaitAsync(TimeSpan.FromSeconds(10));
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Tool, Call: new("after-cancel", "exec", "{}"), Output: []));
            replies.TrySetResult(await turn.ReadReplyAsync());
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Terminal, Failure: new(NativeFailure.Cancelled, "stopped")));
        });
        var request = ToolRequest(provider, (_, _) =>
        {
            Interlocked.Increment(ref dispatched);
            return Task.FromResult(new HarnessToolResult("should not run", true));
        }, "exec");
        var turn = worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, caller.Token);
        await Task.Delay(100, Token);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Equal(0, Volatile.Read(ref dispatched));
        Assert.Equal(NativeTurnReply.ErrorCancelled, (await replies.Task.WaitAsync(TimeSpan.FromSeconds(5), Token)).Error);
    }

    // Reading one frame at a time is the back-pressure: while the consumer holds a delta, nothing further is read.
    [Fact]
    public async Task ASlowConsumerStopsTheServerReadingFurtherFrames()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var seen = 0;
        var firstHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            for (var index = 0; index < 5; index++) await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Content, Text: "x"));
            await turn.TerminalAsync(Done);
        });
        var request = new HarnessTurnRequest([HarnessMessage.User("Hello")], provider.Model, ContentDeltaCallback: async _ =>
        {
            if (Interlocked.Increment(ref seen) == 1)
            {
                firstHeld.TrySetResult();
                await release.Task;
            }
        });
        var turn = worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token);
        await firstHeld.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Task.Delay(300, Token);
        Assert.Equal(1, Volatile.Read(ref seen));
        release.TrySetResult();
        await turn.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(5, Volatile.Read(ref seen));
    }

    // The worker's side of that: a stream the server is not reading blocks the runtime's callback, with nothing buffered.
    [Fact]
    public async Task AWriteTheServerIsNotReadingBlocksTheRuntimesCallback()
    {
        var blocking = new BlockingStream();
        await using var session = new NativeTurnSession(blocking, Token, TimeSpan.FromHours(1));
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var request = session.BuildRequest(MinimalStart(provider) with { Callbacks = new(false, false, true, false, false, false, false, false, false) }, "/managed");
        Assert.Equal("/managed", request.WorkingDirectory);
        var delta = request.ContentDeltaCallback!("x").AsTask();
        await blocking.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await Task.Delay(100, Token);
        Assert.False(delta.IsCompleted);
        blocking.Release.TrySetResult();
        await delta.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    // A call names the response it came with to a server that asks. An earlier server refuses a tool frame with a field it does
    // not know, and asks for nothing; an earlier worker names no step, which this server reads as none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AToolFrameNamesItsStepOnlyToAServerThatAsked(bool asked)
    {
        var written = new MemoryStream();
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        await using (var session = new NativeTurnSession(written, Token, TimeSpan.FromHours(1), steps: asked))
        {
            var request = session.BuildRequest(MinimalStart(provider) with { Callbacks = new(true, false, false, false, false, false, false, false, false) }, "/managed");
            _ = request.OrderedToolCallback!(new(new HarnessToolCall("call-1", "exec", "{}"), [], "msg_1"), Token);
            await TestWait.UntilAsync(() => written.Length > 0);
        }
        var frame = Encoding.UTF8.GetString(written.ToArray()).Split('\n')[0];
        Assert.Contains("call-1", frame, StringComparison.Ordinal);
        Assert.Equal(asked, frame.Contains("msg_1", StringComparison.Ordinal));
        Assert.Equal(asked, frame.Contains("step", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("msg_1")]
    public async Task AToolFramesStepReachesTheCallback(string? step)
    {
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Tool, Call: new("call-1", "exec", "{}"), Step: step));
            await turn.ReadReplyAsync();
            await turn.TerminalAsync(Done);
        });
        string? seen = "none";
        await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, ToolRequest(provider, (invocation, _) =>
        {
            seen = invocation.Step;
            return Task.FromResult(new HarnessToolResult("receipt", true));
        }, "exec"), Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal(step, seen);
    }

    // The pieces of a call that is being written go to a server that asks for them; an earlier one refuses the frame.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACallsPiecesGoOnlyToAServerThatAsked(bool asked)
    {
        var written = new MemoryStream();
        await using var session = new NativeTurnSession(written, Token, TimeSpan.FromHours(1), arguments: asked);
        var callback = session.BuildRequest(MinimalStart(Provider(ProviderTypes.ClaudeCode, Guid.NewGuid())), "/managed").ToolCallDeltaCallback;
        Assert.Equal(asked, callback is not null);
        if (callback is null) return;
        await callback(new(0, "call-1", "exec", ""));
        await callback(new(0, null, null, "{\"command"));
        await callback(new(0, null, null, "", Dropped: true));
        var frames = Encoding.UTF8.GetString(written.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<NativeFrame>(line, NativeBridgeJson.Options)!).ToArray();
        Assert.All(frames, frame => Assert.Equal((NativeFrameTypes.ToolArguments, 0L), (frame.Type, frame.Target)));
        Assert.Equal([("call-1", null, null), (null, "{\"command", null), (null, null, true)], frames.Select(frame => (frame.Call?.CallId, frame.Text, frame.Flag)));
    }

    [Fact]
    public async Task ACallsPiecesReachTheRunAndCountNowhere()
    {
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        // More than the stream's bound in pieces: they are only shown, and what is kept of them is bounded there.
        var text = new string('x', 8 * 1024 * 1024);
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.ToolArguments, Target: 3, Call: new("call-1", "exec", "")));
            for (var piece = 0; piece < 9; piece++) await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.ToolArguments, Target: 3, Text: text));
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.ToolArguments, Target: 3, Flag: true));
            await turn.TerminalAsync(Done);
        });
        var pieces = new List<(int, string?, string?, int, bool)>();
        var request = ToolRequest(provider, (_, _) => throw new InvalidOperationException("No call was made."), "exec") with
        {
            ToolCallDeltaCallback = piece => { pieces.Add((piece.Index, piece.CallId, piece.Name, piece.Text.Length, piece.Dropped)); return ValueTask.CompletedTask; }
        };
        await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal([(3, "call-1", "exec", 0, false), .. Enumerable.Repeat((3, (string?)null, (string?)null, text.Length, false), 9), (3, null, null, 0, true)], pieces);
    }

    [Theory]
    [InlineData("no index")]
    [InlineData("unadvertised tool")]
    [InlineData("foreign field")]
    [InlineData("not asked for")]
    public async Task AMalformedPieceBreaksTheContract(string fault)
    {
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            var frame = new NativeFrame(turn.NextSeq(), NativeFrameTypes.ToolArguments, Target: 0, Call: new("call-1", "exec", ""), Text: "{");
            await turn.WriteAsync(fault switch
            {
                "no index" => frame with { Target = null },
                "unadvertised tool" => frame with { Call = new("call-1", "other", "") },
                "foreign field" => frame with { Step = "msg_1" },
                _ => frame
            });
            await turn.HoldOpenAsync();
        });
        var request = ToolRequest(provider, (_, _) => throw new InvalidOperationException("No call was made."), "exec") with
        {
            ToolCallDeltaCallback = fault == "not asked for" ? null : _ => ValueTask.CompletedTask
        };
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token).WaitAsync(TimeSpan.FromSeconds(30), Token));
    }

    // A stopped turn that the native side kept says so to a server that reads it, and so does a call the provider refused itself.
    [Fact]
    public async Task AStoppedTurnsKeptThreadReachesTheServer()
    {
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        var kept = new NativeKeptTurn("session", "turn", 1);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            started.TrySetResult();
            await turn.CancelRequested.WaitAsync(TimeSpan.FromSeconds(10));
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Terminal,
                Failure: new(NativeFailure.Cancelled, "stopped", new HarnessPartialTurn("Half", null, kept))));
        });
        var stopped = worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new([HarnessMessage.User("Hello")], provider.Model), caller.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await caller.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Equal(new HarnessPartialTurn("Half", null, kept), Assert.IsAssignableFrom<IHarnessProviderStreamFailure>(failure).PartialTurn);
    }

    [Fact]
    public async Task ACallTheProviderRefusedAndARepeatedIdReachTheServer()
    {
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            foreach (var call in new NativeWireToolCall[] { new("call-1", "Bash", "{}", Refusal: "No such tool."), new("call-2", "exec", "{}"), new("call-2", "exec", "{}") })
            {
                await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Tool, Call: call));
                await turn.ReadReplyAsync();
            }
            await turn.TerminalAsync(Done);
        });
        var calls = new List<(string, string, string?)>();
        await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, ToolRequest(provider, (invocation, _) =>
        {
            calls.Add((invocation.Call.CallId, invocation.Call.Name, invocation.Call.Refusal));
            return Task.FromResult(new HarnessToolResult("receipt", true));
        }, "exec"), Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal([("call-1", "Bash", "No such tool."), ("call-2", "exec", null), ("call-2", "exec", null)], calls);
    }

    // A server from before this release refuses a frame with a field it does not know, so its worker sends none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedCallIsNamedOnlyToAServerThatAsked(bool asked)
    {
        var written = new MemoryStream();
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        await using var session = new NativeTurnSession(written, Token, TimeSpan.FromHours(1), kept: asked);
        var request = session.BuildRequest(MinimalStart(provider) with { Callbacks = new(true, false, false, false, false, false, false, false, false) }, "/managed");
        var call = request.OrderedToolCallback!(new(new HarnessToolCall("call-1", "Bash", "{}") { Refusal = "No such tool." }, []), Token);
        if (asked)
        {
            await TestWait.UntilAsync(() => written.Length > 0);
            Assert.Contains("No such tool.", Encoding.UTF8.GetString(written.ToArray()), StringComparison.Ordinal);
        }
        else
        {
            await Assert.ThrowsAsync<ProviderProtocolException>(() => call);
            Assert.Equal(0, written.Length);
        }
    }

    private sealed class BlockingStream : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    // A steer the worker does not answer within the control deadline is not a lost turn: the worker may still have offered it,
    // so its steering frame settles it. Before, the deadline's cancellation escaped the steering lane and replaced the turn's result.
    [Fact]
    public async Task ASteerTheWorkerDoesNotAnswerInTimeLeavesTheTurnAndItsLateOutcomeStands()
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var steerId = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerAbandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The control deadline also bounds the client's handshake, which a loaded host (the full gate) took over 300 ms to
        // answer; two seconds keeps the unanswered steer well past its deadline without timing out the handshake.
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            var id = await steerId.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await steerAbandoned.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Steering, Flag: true, Id: id));
            await turn.TerminalAsync(Done);
        }, steer: async context =>
        {
            var request = await JsonSerializer.DeserializeAsync<NativeSteerRequest>(context.Request.Body, NativeBridgeJson.Options, context.RequestAborted);
            steerId.TrySetResult(request!.Id);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
            catch (OperationCanceledException) { steerAbandoned.TrySetResult(); }
        }, control: TimeSpan.FromSeconds(2));
        var steering = new SingleSteering("Change course.");

        var result = await worker.Client.ExecuteTurnAsync(TurnCall(provider), provider,
            new([HarnessMessage.User("Hello")], provider.Model, Steering: steering), Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.True(await steering.Instruction.Delivery.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    // A steer refused because the turn is ending was never offered: the request's own refusal answers it, so the worker
    // sends no steering frame naming it, which the server would read as a broken contract.
    [Fact]
    public async Task ASteerRefusedAsTheTurnEndsIsNeverReportedOnTheStream()
    {
        var stream = new MemoryStream();
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        var session = new NativeTurnSession(stream, Token, TimeSpan.FromHours(1));
        _ = session.BuildRequest(MinimalStart(provider) with { Callbacks = new(false, false, false, false, false, false, false, true, false) }, "/managed");
        await session.CompleteAsync(Done.ToResult(), null);

        Assert.False(await session.SteerAsync(new(Guid.NewGuid(), "Too late."), Token));
        await Task.Delay(300, Token);

        var frames = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<NativeFrame>(line, NativeBridgeJson.Options)!).ToArray();
        Assert.Equal(NativeFrameTypes.Terminal, Assert.Single(frames).Type);
        await session.DisposeAsync();
    }

    // Output a worker streams must be text: a textless delta is a broken contract, not a null handed to the run.
    [Theory]
    [InlineData(NativeFrameTypes.Content)]
    [InlineData(NativeFrameTypes.Reasoning)]
    public async Task ATextlessDeltaBreaksTheContract(string type)
    {
        var provider = Provider(ProviderTypes.Codex, Guid.NewGuid());
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), type));
            await turn.TerminalAsync(Done);
            await turn.HoldOpenAsync();
        });
        var deltas = new List<string?>();
        var request = new HarnessTurnRequest([HarnessMessage.User("Hello")], provider.Model,
            ContentDeltaCallback: delta => { deltas.Add(delta); return ValueTask.CompletedTask; },
            ReasoningDeltaCallback: delta => { deltas.Add(delta); return ValueTask.CompletedTask; });

        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token).WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Empty(deltas);
    }

    [Fact]
    public async Task ReleasingAStreamFailureKeepsItsCategoryAcrossTheBridge()
    {
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        var partial = new HarnessPartialTurn("Partial.", null);
        foreach (var (failure, check) in new (NativeFailure, Action<Exception>)[]
        {
            (new(NativeFailure.Unavailable, "gone"), exception => Assert.IsType<ProviderUnavailableException>(exception)),
            (new(NativeFailure.Unavailable, "gone", partial), exception => Assert.Equal("Partial.", Assert.IsType<ClaudeCodeStreamException>(exception).PartialTurn.Content)),
            // A provider's limit stays one, with the wait it asked for.
            (new(NativeFailure.RateLimited, "limit reached", partial, RetryAfterSeconds: 90), exception =>
            {
                var limited = Assert.IsType<NativeRateLimitException>(exception);
                Assert.Equal(("limit reached", "Partial.", TimeSpan.FromSeconds(90)), (limited.Message, limited.PartialTurn.Content, limited.RetryAfter));
                Assert.Same(limited, NativeRateLimitException.Find(limited));
            }),
            (new(NativeFailure.RateLimited, "limit reached"), exception => Assert.Null(Assert.IsType<NativeRateLimitException>(exception).RetryAfter)),
            (new(NativeFailure.Protocol, "bad", partial), exception => Assert.IsType<CodexAppServerPartialProtocolException>(exception)),
            (new(NativeFailure.Timeout, "slow", partial), exception => Assert.IsType<CodexAppServerPartialTimeoutException>(exception)),
            (new(NativeFailure.Unsupported, "no", Capability: "RunSteering"), exception => Assert.Equal("RunSteering", Assert.IsType<UnsupportedProviderCapabilityException>(exception).Capability)),
            (new(NativeFailure.InvalidArgument, "no"), exception => Assert.IsType<ArgumentException>(exception)),
        })
        {
            await using var worker = await ScriptedWorker.StartAsync(turn => turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Terminal, Failure: failure)));
            var request = new HarnessTurnRequest([HarnessMessage.User("Hello")], provider.Model);
            check(await Assert.ThrowsAnyAsync<Exception>(() => worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, request, Token)));
        }
    }

    // The race a held tool makes on cancel: its callback's end reaches the worker before the cancel, so the worker reports that failure, not a cancellation.
    [Fact]
    public async Task AFailureAfterTheCallerStoppedIsThatStopWhileOneBeforeItStaysAFailure()
    {
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await written.Task;
            await turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Terminal, Failure: new NativeFailure(NativeFailure.Unavailable, "could not complete")));
        }))
        {
            var stopped = worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new([HarnessMessage.User("Hello")], provider.Model), caller.Token);
            await caller.CancelAsync();
            written.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WaitAsync(TimeSpan.FromSeconds(30), Token));
        }
        await using (var worker = await ScriptedWorker.StartAsync(turn =>
            turn.WriteAsync(new NativeFrame(turn.NextSeq(), NativeFrameTypes.Terminal, Failure: new NativeFailure(NativeFailure.Unavailable, "could not complete")))))
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
    }

    [Fact]
    public async Task AToolCallbackFailureOnTheServerIsTheTurnsFailure()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var original = new InvalidOperationException("The server could not record this tool.");
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new(
            [HarnessMessage.User("Failing tool.")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: (_, _) => throw original), Token));
        Assert.True(ReferenceEquals(failure, original) || ReferenceEquals(failure.InnerException, original), failure.ToString());
    }

    // ---- Adapters (AC85, AC87, AC83, AC84).

    // AC87: the same capabilities as ever, none added for moving the process. Workflows check the same flags.
    [Fact]
    public void ServerAdaptersDeclareExactlyTheNativeDescriptorsAndTheirCapabilities()
    {
        var runtimes = new TestOwnerRuntimes();
        ProviderAdapterCatalog catalog = new([NativeAdapters.Codex(runtimes), NativeAdapters.Claude(runtimes)]);
        Assert.Same(CodexProviderAdapter.PluginDescriptor, catalog.ResolvePlugin(ProviderTypes.Codex).Descriptor);
        Assert.Same(ClaudeCodeProviderAdapter.PluginDescriptor, catalog.ResolvePlugin(ProviderTypes.ClaudeCode).Descriptor);
        foreach (var kind in new[] { ProviderTypes.Codex, ProviderTypes.ClaudeCode })
        {
            var descriptor = catalog.GetDescriptor(kind);
            Assert.True(descriptor.TypeSupports(ProviderPurpose.Chat));
            foreach (var purpose in new[] { ProviderPurpose.SkillLearning, ProviderPurpose.Compaction, ProviderPurpose.MemoryCurator,
                ProviderPurpose.Embedding, ProviderPurpose.SpeechToText, ProviderPurpose.TextToSpeech, ProviderPurpose.ImageGeneration })
                Assert.False(descriptor.TypeSupports(purpose));
            Assert.True(catalog.ResolveCapability<IProviderChatCapability>(kind).TurnExecutor.SupportsImageToolResults);
            Assert.False(catalog.ResolveCapability<IProviderChatCapability>(kind).TurnExecutor.SupportsVideoToolResults);
        }
        Assert.True(catalog.ResolveCapability<IProviderChatCapability>(ProviderTypes.Codex).TurnExecutor.SupportsGuidance);
        Assert.False(catalog.ResolveCapability<IProviderChatCapability>(ProviderTypes.ClaudeCode).TurnExecutor.SupportsGuidance);
        Assert.True(catalog.TryResolveCapability<IProviderRunSteeringCapability>(ProviderTypes.Codex, out _));
        Assert.False(catalog.TryResolveCapability<IProviderRunSteeringCapability>(ProviderTypes.ClaudeCode, out _));
    }

    // AC85: a native model always needs the owner's worker, even when every tool it has targets a companion. The worker
    // sees only names; which node a call targets is decided on the server, and no `harness` tool appears unless advertised.
    [Fact]
    public async Task NativeInferenceWithOnlyCompanionToolsTakesAPodLeaseAndKeepsTheToolsExact()
    {
        var owner = Guid.NewGuid();
        await using var worker = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.ToolAsync("call-1", "device_shell");
            await turn.ReadReplyAsync();
            await turn.TerminalAsync(Done);
        });
        var runtimes = new TwoOwners((owner, worker.Client));
        var adapter = NativeAdapters.Codex(runtimes);
        var provider = Provider(ProviderTypes.Codex, owner);
        var seen = new List<string>();
        await adapter.ExecuteTurnAsync(provider, ToolRequest(provider, (invocation, _) =>
        {
            seen.Add(invocation.Call.Name);
            return Task.FromResult(new HarnessToolResult("ran on the device", true));
        }, "device_shell"), Token);
        Assert.Equal(["device_shell"], seen);
        Assert.Equal([OwnerRuntimePurpose.Native], runtimes.Purposes);

        // A `harness` tool the turn did not advertise is refused rather than run.
        await using var hostile = await ScriptedWorker.StartAsync(async turn =>
        {
            await turn.ToolAsync("call-2", "exec");
            await turn.HoldOpenAsync();
        });
        var other = NativeAdapters.Codex(new TwoOwners((owner, hostile.Client)));
        seen.Clear();
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => other.ExecuteTurnAsync(provider, ToolRequest(provider, (invocation, _) =>
        {
            seen.Add(invocation.Call.Name);
            return Task.FromResult(new HarnessToolResult("must not run", true));
        }, "device_shell"), Token).WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Empty(seen);
    }

    // AC85's other half: an HTTP model reaches no runtime at all, which is how the adapters are built: only the native ones hold IOwnerRuntimes.
    [Fact]
    public void OnlyTheNativeWorkerAdaptersDependOnOwnerRuntimes()
    {
        var plugins = typeof(IProviderPlugin).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IProviderPlugin).IsAssignableFrom(type)).ToArray();
        Assert.Contains(typeof(LlamaCppProviderAdapter), plugins);
        foreach (var plugin in plugins)
        {
            var usesRuntimes = plugin.GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Any(constructor => constructor.GetParameters().Any(parameter => parameter.ParameterType == typeof(IOwnerRuntimes)));
            Assert.Equal(typeof(NativeWorkerProviderAdapter).IsAssignableFrom(plugin), usesRuntimes);
        }
    }

    // AC83, AC84: presets share one account; passive reads never wake; a new generation retires what the old one verified.
    [Fact]
    public async Task PassiveReadsNeverWakeAndPresetsShareOneAccountUntilItsGenerationMoves()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var inner = Runtimes(worker);
        var stoppedRuntimes = new StoppedThenRunning(inner);
        var metadata = new InMemoryNativeMetadata();
        var adapter = NativeAdapters.Claude(stoppedRuntimes, metadata);
        var preset = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var second = Provider(ProviderTypes.ClaudeCode, worker.Owner, "other-model");

        // Stopped, nothing known: not signed out, and no wake however often it is asked.
        for (var index = 0; index < 3; index++)
        {
            var status = await adapter.GetAuthenticationStatusAsync(preset, Token);
            Assert.False(status.Known);
            Assert.False(status.Authenticated);
            Assert.Equal(OwnerRuntimeStates.Stopped, status.RuntimeState);
            Assert.Equal(ProviderHealthState.Unverified, (await adapter.GetHealthAsync(preset, Token)).State);
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ListModelsAsync(preset, Token));
        }
        Assert.Equal(0, inner.Acquisitions);

        // An explicit refresh wakes, verifies, and is what later passive reads answer from.
        var refreshed = await adapter.RefreshAsync(preset, Token);
        Assert.True(refreshed.Authentication.Authenticated);
        Assert.Equal(1, inner.Acquisitions);
        var known = await adapter.GetAuthenticationStatusAsync(second, Token);
        Assert.True(known.Known);
        Assert.True(known.Authenticated);
        Assert.NotNull(known.VerifiedAt);
        Assert.Equal("probe-model", Assert.Single(await adapter.ListModelsAsync(second, Token)).Id);
        Assert.Equal(1, inner.Acquisitions);

        // A second preset is the same account, so deleting the first changes nothing here: there is one row per owner and kind.
        var homes = worker.ClaudeLaunches().Select(launch => launch.GetProperty("home").GetString()).Distinct();
        Assert.Equal([worker.Options.ClaudeHome], homes);

        // A sign-in moves the generation. The catalog that older account listed no longer counts, whatever the Pod did.
        var actor = new ProviderAuthenticationActor(worker.Owner, null);
        var challenge = await adapter.StartAuthenticationAsync(actor, Token);
        await adapter.SubmitAuthenticationCodeAsync(actor, challenge.LoginId, "good-code#owned-state", Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        // The sign-in Pod verified its own result before it went, so nothing woke the owner's Pod to learn it.
        Assert.Equal(1, inner.Acquisitions);
        Assert.Equal("probe-model", Assert.Single(await adapter.ListModelsAsync(preset, Token)).Id);
        var snapshot = NativeProviderSnapshot.From(preset);
        var scopeBefore = await worker.Client.ReadAuthScopeAsync(new(preset.Type), Token);
        Assert.False(await metadata.SaveCatalogAsync(worker.Owner, preset.Type, [new ProviderModel("older-account-model")],
            scopeBefore.Generation!.Value - 1, "native:test", DateTimeOffset.UtcNow, Token));
        Assert.Equal("probe-model", Assert.Single(await adapter.ListModelsAsync(preset, Token)).Id);
        var after = await adapter.RefreshAsync(preset, Token);
        Assert.Equal("probe-model", Assert.Single(after.Models!).Id);
        Assert.Equal("probe-model", Assert.Single(await adapter.ListModelsAsync(preset, Token)).Id);

        // Nor does one listed under another image, until something verifies it again.
        var updated = new ClaudeCodeWorkerProviderAdapter(stoppedRuntimes, metadata, NativeAdapters.Logins(stoppedRuntimes), TimeProvider.System, "native:next");
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => updated.ListModelsAsync(preset, Token));

        // A continuation belongs to one authentication generation: the same preset's scope differs across a sign-in.
        var scopeA = await adapter.GetContinuationScopeAsync(preset, Token);
        var again = await adapter.StartAuthenticationAsync(actor, Token);
        await adapter.SubmitAuthenticationCodeAsync(actor, again.LoginId, "good-code#owned-state", Token);
        await adapter.PollAuthenticationAsync(actor, again.LoginId, TimeSpan.FromSeconds(10), Token);
        Assert.NotEqual(scopeA, await adapter.GetContinuationScopeAsync(preset, Token));
        Assert.Equal(snapshot, NativeProviderSnapshot.From(preset));
    }

    [Fact]
    public async Task AnUnavailableRuntimeIsReportedPlainlyWithNoFallback()
    {
        var runtimes = new TestOwnerRuntimes();
        var adapter = NativeAdapters.Claude(runtimes);
        var provider = Provider(ProviderTypes.ClaudeCode, Guid.NewGuid());
        var failure = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
        Assert.IsType<OwnerRuntimeUnavailableException>(failure.InnerException);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.RefreshAsync(provider, Token));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.StartAuthenticationAsync(new(provider.OwnerUserId!.Value, null), Token));
        // A native provider with no owner is a broken row, not something to run under anyone's account.
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.GetContinuationScopeAsync(provider with { OwnerUserId = Guid.Empty }, Token));
    }

    private sealed class StoppedThenRunning(TwoOwners inner) : IOwnerRuntimes
    {
        public IReadOnlyCollection<Guid> RunningOwners => inner.Acquisitions == 0 ? [] : inner.RunningOwners;
        public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken) => inner.AcquireAsync(owner, purpose, cancellationToken);
        public IExecRuntime? TryRunning(Guid owner) => null;
        public INativeWorkerClient? TryRunningNative(Guid owner) => inner.Acquisitions == 0 ? null : inner.TryRunningNative(owner);
        public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) => Task.FromResult(inner.Acquisitions == 0
            ? new OwnerRuntimeStatus(OwnerRuntimeStates.Stopped, null, null, null, false)
            : new OwnerRuntimeStatus(OwnerRuntimeStates.Ready, Guid.NewGuid(), null, null, false));
        public void MarkActivity(Guid owner) { }
        public Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken) => GetStatusAsync(owner, cancellationToken);
        public Task<Guid> StartClaudeSignInAsync(Guid owner, Func<INativeWorkerClient, CancellationToken, Task> start, CancellationToken cancellationToken) => inner.StartClaudeSignInAsync(owner, start, cancellationToken);
        public INativeWorkerClient? TryRunningClaudeSignIn(Guid owner) => inner.TryRunningClaudeSignIn(owner);
        public bool IsClaudeSignInPending(Guid owner) => inner.IsClaudeSignInPending(owner);
        public Task EndClaudeSignInAsync(Guid owner, Guid signIn, CancellationToken cancellationToken) => inner.EndClaudeSignInAsync(owner, signIn, cancellationToken);
    }

    // AC80 on the real worker: its pathname can be exactly the platform's bound.
    [Fact]
    public async Task TheRealWorkerListensAtTheLongestSupportedSocketPath()
    {
        var (owner, generation) = (Guid.NewGuid(), Guid.NewGuid());
        var control = "/tmp/" + Guid.NewGuid().ToString("N")[..8];
        var parent = Directory.CreateDirectory(control).FullName;
        try
        {
            var settings = new OwnerRuntimeSettings("ns", "node", "e", "n", "/h/w", "/h/n", "/h/c", "/h/t", parent, parent, control,
                1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            var socket = settings.ControlSocketPath(owner, generation, OwnerRuntimeSettings.ComponentNative);
            Assert.Equal(OwnerRuntimeSettings.MaximumSocketPathBytes, Encoding.UTF8.GetByteCount(socket));
            Directory.CreateDirectory(Path.GetDirectoryName(socket)!);
            var nativeRoot = Directory.CreateDirectory(Path.Combine(parent, "n")).FullName;
            File.SetUnixFileMode(nativeRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var token = new string('t', 44);
            await File.WriteAllTextAsync(settings.ControlTokenPath(owner, generation, OwnerRuntimeSettings.ComponentNative), token, Token);
            await using var app = await NativeWorkerHost.StartAsync(new(socket, token, owner, generation, "pod", nativeRoot));
            using var client = new NativeWorkerClient(socket, settings.ControlTokenPath(owner, generation, OwnerRuntimeSettings.ComponentNative));
            var identity = await client.HandshakeAsync(Guid.NewGuid(), owner, generation, "pod", Token);
            Assert.Equal(owner, identity.Owner);
            Assert.False((await client.GetStateAsync(Token)).HasLiveWork);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    // ---- Sign-in, across the bridge (AC81, AC82).

    [Fact]
    public async Task ClaudeSignInRunsThroughTheWorkerAndKeepsTheCodeOutOfArguments()
    {
        var worker = await WorkerAsync(role: OwnerPodTemplate.RoleSignIn);
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());

        var challenge = await worker.Client.StartLoginAsync(call, Token);
        Assert.Equal(ProviderAuthenticationFlowKind.BrowserAuthorizationCode, challenge.FlowKind);
        Assert.Null(challenge.UserCode);
        Assert.True((await worker.Client.GetStateAsync(Token)).PendingLogins > 0);
        Assert.True((await worker.Client.GetStateAsync(Token)).HasLiveWork);
        Assert.Null((await worker.Client.ReadAuthScopeAsync(call, Token)).Generation);

        var submitted = await worker.Client.SubmitLoginCodeAsync(call, challenge.LoginId, "good-code#owned-state", Token);
        Assert.NotEqual(ProviderAuthenticationCompletionState.Failed, submitted.State);
        var completion = await worker.Client.PollLoginAsync(call, challenge.LoginId, TimeSpan.FromSeconds(10), Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, completion.State);

        var status = await worker.Client.ReadAuthenticationAsync(call, Token);
        Assert.True(status.Authenticated);
        Assert.Equal(1, status.AuthGeneration);
        Assert.False(status.Unresolved);
        await Eventually(async () => !(await worker.Client.GetStateAsync(Token)).HasLiveWork);
        Assert.DoesNotContain("good-code", File.ReadAllText(worker.ClaudeLaunchLog), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CodexSignInUsesTheDeviceCodeFlowInItsOwnHome()
    {
        var worker = await WorkerAsync();
        var call = new NativeCall(ProviderTypes.Codex, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());

        var challenge = await worker.Client.StartLoginAsync(call, Token);
        Assert.Equal(ProviderAuthenticationFlowKind.DeviceCode, challenge.FlowKind);
        Assert.Equal("FIXT-CODE", challenge.UserCode);
        Assert.True((await worker.Client.GetStateAsync(Token)).PendingLogins > 0);
        // No device-code path touches anything but this worker's own home; the fake reads CODEX_HOME to prove which it was given.
        worker.FinishCodexLogin();
        var completion = await worker.Client.PollLoginAsync(call, challenge.LoginId, TimeSpan.FromSeconds(10), Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, completion.State);
        var status = await worker.Client.ReadAuthenticationAsync(call, Token);
        Assert.True(status.Authenticated);
        Assert.Equal(1, status.AuthGeneration);
        Assert.Equal(worker.Options.CodexHome, File.ReadAllText(Path.Combine(worker.Options.CodexHome, "served-home")));
    }

    [Fact]
    public async Task AliceAndBobSignInAtOnceAndForeignLoginIdsRevealNothing()
    {
        var alice = await WorkerAsync();
        var bob = await WorkerAsync();
        var runtimes = Runtimes(alice, bob);
        var adapter = NativeAdapters.Claude(runtimes);
        var (aliceSession, bobSession, adminSession) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var aliceActor = new ProviderAuthenticationActor(alice.Owner, aliceSession);
        var bobActor = new ProviderAuthenticationActor(bob.Owner, bobSession);

        var challenges = await Task.WhenAll(
            adapter.StartAuthenticationAsync(aliceActor, Token), adapter.StartAuthenticationAsync(bobActor, Token));
        Assert.NotEqual(challenges[0].LoginId, challenges[1].LoginId);
        Assert.Equal([alice.Options.ClaudeHome], alice.ClaudeLaunches().Select(launch => launch.GetProperty("home").GetString()).Distinct());
        Assert.Equal([bob.Options.ClaudeHome], bob.ClaudeLaunches().Select(launch => launch.GetProperty("home").GetString()).Distinct());

        // Another Administrator has no exemption: the wrong owner, even from a real session, is plain not-found.
        var foreign = new[]
        {
            new ProviderAuthenticationActor(Guid.NewGuid(), adminSession),      // another account
            new ProviderAuthenticationActor(bob.Owner, bobSession),             // the other owner's own session
            new ProviderAuthenticationActor(alice.Owner, Guid.NewGuid())        // the right owner, a different session
        };
        foreach (var actor in foreign)
        {
            await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => adapter.PollAuthenticationAsync(actor, challenges[0].LoginId, TimeSpan.Zero, Token));
            await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => adapter.CancelAuthenticationAsync(actor, challenges[0].LoginId, Token));
            await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => adapter.SubmitAuthenticationCodeAsync(actor, challenges[0].LoginId, "stolen", Token));
        }
        // None of that reached Alice's login.
        var pending = await adapter.PollAuthenticationAsync(aliceActor, challenges[0].LoginId, TimeSpan.Zero, Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Pending, pending.State);
        // A made-up id gets the same answer as hers did.
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => adapter.PollAuthenticationAsync(aliceActor, "made-up", TimeSpan.Zero, Token));

        await adapter.CancelAuthenticationAsync(aliceActor, challenges[0].LoginId, Token);
        await adapter.CancelAuthenticationAsync(bobActor, challenges[1].LoginId, Token);
    }

    [Fact]
    public async Task PollingNeverWakesOrExtendsAndTheSessionsEndCancelsTheSignIn()
    {
        var worker = await WorkerAsync();
        var runtimes = Runtimes(worker);
        var authority = new AccountAuthorityRegistry();
        var adapter = NativeAdapters.Claude(runtimes, logins: NativeAdapters.Logins(runtimes, authority));
        var session = Guid.NewGuid();
        var actor = new ProviderAuthenticationActor(worker.Owner, session);

        var challenge = await adapter.StartAuthenticationAsync(actor, Token);
        // Its own Pod: a sign-in wakes nothing of the owner's, and neither does following it.
        var acquired = runtimes.Acquisitions;
        Assert.Equal(0, acquired);
        var signInWorker = runtimes.SignInClients.Single();
        for (var index = 0; index < 3; index++)
        {
            var poll = await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.Zero, Token);
            // The expiry is the login's own, fixed when it started.
            Assert.Equal(challenge.ExpiresAt, poll.ExpiresAt);
        }
        Assert.Equal(acquired, runtimes.Acquisitions);

        authority.InvalidateSession(session);
        // Follow-up is closed at once, and the worker's writer is retired behind it.
        await Eventually(async () =>
        {
            try { await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.Zero, Token); return false; }
            catch (ProviderAuthenticationSessionNotFoundException) { return true; }
        });
        await Eventually(async () => !(await signInWorker.GetStateAsync(Token)).HasLiveWork);
        Assert.False(runtimes.IsSignInActive(worker.Owner));
        // Cancellation promises no rollback: the outcome stays unresolved, and only a sign-in resolves it.
        var scope = await worker.Client.ReadAuthScopeAsync(new(ProviderTypes.ClaudeCode), Token);
        Assert.True(scope.Unresolved);
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var refused = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ExecuteTurnAsync(provider,
            new([HarnessMessage.User("Hello")], provider.Model), Token));
        Assert.Contains("Sign in again", refused.Message, StringComparison.Ordinal);
    }

    // A settled Codex sign-in is verified once, by the worker that settled it. Every later poll, cancel or code answers from the
    // record and last-known, as the endpoints' status read and the reconciler's catalog do: none of them acquires or asks the worker.
    [Fact]
    public async Task ASettledCodexSignInIsVerifiedOnceAndLaterFollowUpsWakeNothing()
    {
        var worker = await WorkerAsync();
        var counting = new CountingWorker(worker.Client);
        var runtimes = new TwoOwners((worker.Owner, counting));
        var metadata = new InMemoryNativeMetadata();
        var adapter = NativeAdapters.Codex(runtimes, metadata);
        var actor = new ProviderAuthenticationActor(worker.Owner, null);

        var challenge = await adapter.StartAuthenticationAsync(actor, Token);
        Assert.Equal(1, runtimes.Acquisitions);
        worker.FinishCodexLogin();
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
            (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        // The first settled poll saved the account and its catalog, through the worker it already had.
        var known = await metadata.ReadAsync(worker.Owner, ProviderTypes.Codex, Token);
        Assert.True(known!.Authenticated);
        Assert.NotNull(known.AccountVerifiedAt);
        Assert.NotEmpty(known.Models!);
        Assert.Equal(1, runtimes.Acquisitions);
        var calls = counting.Calls;

        for (var index = 0; index < 3; index++)
        {
            Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
                (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);
            Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await adapter.CancelAuthenticationAsync(actor, challenge.LoginId, Token)).State);
            Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
                (await adapter.SubmitAuthenticationCodeAsync(actor, challenge.LoginId, "late-code", Token)).State);
            Assert.True((await adapter.RefreshAuthenticationStatusAsync(actor, Token)).Authenticated);
            Assert.NotEmpty((await adapter.ReadLastKnownAsync(worker.Owner, Token)).Models!);
        }
        Assert.Equal(1, runtimes.Acquisitions);
        Assert.Equal(calls, counting.Calls);
    }

    [Fact]
    public async Task ARestartedServerAbandonsSignInsItCanNoLongerFollowUp()
    {
        var worker = await WorkerAsync();
        // Codex's, in the owner's worker. A Claude sign-in's Pod is deleted outright by a restarted server (spec 13.1).
        var call = new NativeCall(ProviderTypes.Codex, OperationId: Guid.NewGuid());
        await worker.Client.StartLoginAsync(call, Token);
        Assert.True((await worker.Client.GetStateAsync(Token)).PendingLogins > 0);
        await worker.Client.AbandonLoginsAsync(Token);
        await Eventually(async () => (await worker.Client.GetStateAsync(Token)).PendingLogins == 0);
    }

    // ---- AC83, AC88: generations survive a Pod; a marker blocks use, not recovery.

    [Fact]
    public async Task AColdWorkerOnTheSameHomeKnowsTheGenerationAndTheUnresolvedMarker()
    {
        var owner = Guid.NewGuid();
        var root = Directory.CreateTempSubdirectory("hnw-").FullName;
        var first = await WorkerFixture.StartAsync(owner, root, OwnerPodTemplate.RoleSignIn);
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid());
        var challenge = await first.Client.StartLoginAsync(call, Token);
        await first.Client.SubmitLoginCodeAsync(call, challenge.LoginId, "good-code#owned-state", Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await first.Client.PollLoginAsync(call, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        Assert.Equal(1, (await first.Client.ReadAuthScopeAsync(call, Token)).Generation);
        await first.StopAsync();

        var second = await WorkerAsync(owner, root);
        Assert.Equal(1, (await second.Client.ReadAuthScopeAsync(call, Token)).Generation);
        Assert.True(File.Exists(Path.Combine(second.Options.ClaudeHome, ".harness", "authentication-scope.json")));

        // The process stops with a login's outcome unknown, as an interrupted credential publication would leave it.
        var interrupted = new ClaudeCodeAuthenticationJournal(new(second.Options.ClaudeHome, "Claude"));
        interrupted.Publish(1, ready: false);
        await second.StopAsync();

        var third = await WorkerAsync(owner, root);
        third.SetClaudeSignedIn();
        var scope = await third.Client.ReadAuthScopeAsync(call, Token);
        Assert.True(scope.Unresolved);
        Assert.Null(scope.Generation);
        // A retained file does not prove anything: inference stays blocked with valid-looking credentials on disk.
        var runtimes = Runtimes(third);
        var adapter = NativeAdapters.Claude(runtimes);
        var provider = Provider(ProviderTypes.ClaudeCode, owner);
        var launches = third.ClaudeLaunchCount();
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
        Assert.Equal(launches, third.ClaudeLaunchCount());
        // And it does not by itself pin compute: no writer is live.
        Assert.False((await third.Client.GetStateAsync(Token)).HasLiveWork);

        // Owner sign-in recovers it, and the generation moved on.
        var actor = new ProviderAuthenticationActor(owner, null);
        var recovery = await adapter.StartAuthenticationAsync(actor, Token);
        await adapter.SubmitAuthenticationCodeAsync(actor, recovery.LoginId, "good-code#owned-state", Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await adapter.PollAuthenticationAsync(actor, recovery.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        Assert.Equal(2, (await third.Client.ReadAuthScopeAsync(call, Token)).Generation);
        var after = await adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: (_, _) => Task.FromResult(new HarnessToolResult("receipt", true))), Token);
        Assert.Equal(HarnessFinishReason.Completed, after.FinishReason);
    }

    [Fact]
    public void ACorruptJournalBlocksUseAndCannotBeWrittenOver()
    {
        var home = Directory.CreateTempSubdirectory("hnw-journal-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, ".harness"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(home, ".harness", "authentication-scope.json"), "{\"version\":1}");
            File.SetUnixFileMode(Path.Combine(home, ".harness", "authentication-scope.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var admission = new ClaudeCodeAccountAdmission(new(new(home, "Claude")));
            Assert.Null(admission.KnownGeneration);
            Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
            Assert.Throws<ProviderUnavailableException>(admission.BeginManagedLogin);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void AFailedJournalCommitRefusesTheLoginBeforeAnyNativeWriterStarts()
    {
        var home = Directory.CreateTempSubdirectory("hnw-journal-").FullName;
        try
        {
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(home, ".harness"), "a file where the directory belongs");
            var admission = new ClaudeCodeAccountAdmission(new(new(home, "Claude")));
            Assert.Throws<ProviderUnavailableException>(admission.BeginManagedLogin);
        }
        finally { File.Delete(Path.Combine(home, ".harness")); Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public async Task ACodexGenerationLikewiseSurvivesAndAPendingMarkerBlocks()
    {
        var owner = Guid.NewGuid();
        var root = Directory.CreateTempSubdirectory("hnw-").FullName;
        var first = await WorkerFixture.StartAsync(owner, root);
        var call = new NativeCall(ProviderTypes.Codex, OperationId: Guid.NewGuid());
        var challenge = await first.Client.StartLoginAsync(call, Token);
        first.FinishCodexLogin();
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await first.Client.PollLoginAsync(call, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        Assert.Equal(1, (await first.Client.ReadAuthScopeAsync(call, Token)).Generation);
        await first.StopAsync();

        var second = await WorkerFixture.StartAsync(owner, root);
        Assert.Equal(1, (await second.Client.ReadAuthScopeAsync(call, Token)).Generation);
        await second.StopAsync();

        // A login that never reached its outcome leaves the durable marker behind, as an interrupted publication would.
        var settings = new CodexSettings(second.Options.CodexExecutable, second.Options.CodexHome, CodexSettings.DefaultRequiredVersion);
        await new CodexAuthenticationScopeStore(settings).BeginLoginAsync(Token);

        var third = await WorkerAsync(owner, root);
        third.SetCodexSignedIn();
        var scope = await third.Client.ReadAuthScopeAsync(call, Token);
        Assert.True(scope.Unresolved);
        Assert.False((await third.Client.GetStateAsync(Token)).HasLiveWork);
        var adapter = NativeAdapters.Codex(new TwoOwners((owner, third.Client)));
        var provider = Provider(ProviderTypes.Codex, owner, "fixture-model");
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
        Assert.DoesNotContain(third.CodexRequests(), request => request.GetProperty("method").GetString() == "turn/start");

        // Owner sign-in recovers it, and the generation moves on.
        File.Delete(Path.Combine(third.Options.CodexHome, "finish-login"));
        var recovery = await third.Client.StartLoginAsync(call, Token);
        third.FinishCodexLogin();
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await third.Client.PollLoginAsync(call, recovery.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        Assert.Equal(2, (await third.Client.ReadAuthScopeAsync(call, Token)).Generation);
    }

    // ---- Drain, settlement.

    [Fact]
    public async Task IdleHostsRetireForDrainAndAnUnknownOperationIsSettled()
    {
        var worker = await WorkerAsync();
        worker.SetCodexSignedIn();
        var status = await worker.Client.ReadAuthenticationAsync(new(ProviderTypes.Codex, OperationId: Guid.NewGuid()), Token);
        Assert.True(status.Authenticated);
        // The idle host stays up between reads, and is not live work.
        Assert.False((await worker.Client.GetStateAsync(Token)).HasLiveWork);
        var retired = await worker.Client.RetireIdleHostsAsync(Token);
        Assert.True(retired.SettlementConfirmed);
        await Eventually(() => Task.FromResult(worker.CodexProcessesExited()));
        var settlement = await worker.Client.SettleAsync(Guid.NewGuid(), TimeSpan.Zero, Token);
        Assert.True(settlement.SettlementConfirmed);
        Assert.False(settlement.PendingLiveOwner);
    }

    // The explicit diagnostic, with its whole result, over the socket and in the caller's own worker.
    [Fact]
    public async Task TheCodexDiagnosticRunsInTheOwnersWorker()
    {
        var worker = await WorkerAsync();
        var adapter = NativeAdapters.Codex(new TwoOwners((worker.Owner, worker.Client)));
        var result = await adapter.DiagnoseAsync(worker.Owner, Token);
        Assert.Equal("settled", result.State);
        Assert.False(result.Before!.AccountPresent);
        Assert.False(result.After!.AccountPresent);
        Assert.True(result.HoldCompleted);
    }

    [Fact]
    public async Task ATurnPinsTheWorkerUntilItsProcessSettlesEvenAfterTheServerGoesAway()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var call = TurnCall(provider);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var turn = worker.Client.ExecuteTurnAsync(call, provider, new(
            [HarnessMessage.User("Hold on a tool.")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new HarnessToolResult("unreachable", true);
            }), caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
        Assert.True((await worker.Client.GetStateAsync(Token)).ActiveOperations > 0);
        var pending = await worker.Client.SettleAsync(call.OperationId!.Value, TimeSpan.Zero, Token);
        Assert.False(pending.SettlementConfirmed);
        Assert.True(pending.PendingLiveOwner);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(TimeSpan.FromSeconds(30), Token));
        await Eventually(async () => (await worker.Client.GetStateAsync(Token)).ActiveOperations == 0);
        Assert.True((await worker.Client.SettleAsync(call.OperationId.Value, TimeSpan.Zero, Token)).SettlementConfirmed);
    }

    private async Task SignInThroughTheWorkerAsync(WorkerFixture worker, NativeCall call)
    {
        // Each kind where it runs: Codex in the owner's worker, Claude in its own Pod over the same home.
        var login = call.Kind == ProviderTypes.Codex ? worker : await SignInPodBeside(worker);
        var challenge = await login.Client.StartLoginAsync(call, Token);
        if (call.Kind == ProviderTypes.Codex) worker.FinishCodexLogin();
        else await login.Client.SubmitLoginCodeAsync(call, challenge.LoginId, "good-code#owned-state", Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await login.Client.PollLoginAsync(call, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        if (call.Kind != ProviderTypes.Codex) await login.StopAsync();
    }

    private static string HomeOf(WorkerFixture worker, string kind) => kind == ProviderTypes.Codex ? worker.Options.CodexHome : worker.Options.ClaudeHome;

    // AC83: erasing moves the generation, removes what the CLI stored, and leaves only Harness's own record of having done so.
    [Theory]
    [InlineData(ProviderTypes.Codex)]
    [InlineData(ProviderTypes.ClaudeCode)]
    public async Task ErasingAnAccountRemovesItsFilesMovesItsGenerationAndInvalidatesItsCatalog(string kind)
    {
        var worker = await WorkerAsync();
        var call = new NativeCall(kind, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());
        await SignInThroughTheWorkerAsync(worker, call);
        await Eventually(async () => !(await worker.Client.GetStateAsync(Token)).HasLiveWork);
        var home = HomeOf(worker, kind);
        var outside = Directory.CreateTempSubdirectory("hnw-outside-").FullName;
        File.WriteAllText(Path.Combine(outside, "kept"), "not the account's");
        File.WriteAllText(Path.Combine(home, kind == ProviderTypes.Codex ? "auth.json" : ".credentials.json"), "secret");
        Directory.CreateDirectory(Path.Combine(home, "sessions", "nested"));
        File.WriteAllText(Path.Combine(home, "sessions", "nested", "transcript"), "private");
        Directory.CreateSymbolicLink(Path.Combine(home, "linked"), outside);

        var runtimes = new TwoOwners((worker.Owner, worker.Client));
        var metadata = new InMemoryNativeMetadata();
        NativeWorkerProviderAdapter adapter = kind == ProviderTypes.Codex ? NativeAdapters.Codex(runtimes, metadata) : NativeAdapters.Claude(runtimes, metadata);
        var provider = Provider(kind, worker.Owner, "fixture-model");
        await adapter.RefreshOwnerAsync(worker.Owner, Token);
        var before = await metadata.ReadAsync(worker.Owner, kind, Token);
        Assert.True(before!.Authenticated);
        Assert.NotNull(before.DisplayIdentifier);

        try
        {
            await adapter.EraseAccountAsync(new(worker.Owner, null), Token);

            Assert.Equal(OwnerRuntimePurpose.NativeLogin, runtimes.Purposes.Last());
            // Before anything reads the account: that starts the CLI again, which writes its own files.
            Assert.Equal(
                [".harness", "work"],
                new DirectoryInfo(home).EnumerateFileSystemInfos().Select(entry => entry.Name).Order());
            Assert.True(File.Exists(Path.Combine(outside, "kept")));
            var scope = await worker.Client.ReadAuthScopeAsync(call, Token);
            Assert.Equal(before.AuthGeneration + 1, scope.Generation);
            Assert.False(scope.Unresolved);
            Assert.False((await worker.Client.ReadAuthenticationAsync(call, Token)).Authenticated);

            var after = await metadata.ReadAsync(worker.Owner, kind, Token);
            Assert.False(after!.Authenticated);
            Assert.Null(after.AccountType);
            Assert.Null(after.DisplayIdentifier);
            Assert.Null(after.PlanType);
            Assert.Equal(scope.Generation, after.AuthGeneration);
            Assert.Null(after.Models);
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ListModelsAsync(provider, Token));

            // A sign-in after the erase starts from the moved generation, so nothing earlier can attach to it.
            await SignInThroughTheWorkerAsync(worker, call);
            Assert.Equal(scope.Generation + 1, (await worker.Client.ReadAuthScopeAsync(call, Token)).Generation);
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Fact]
    public async Task APendingCodexSignInFencesAnEraseWhichChangesNothing()
    {
        var worker = await WorkerAsync();
        var call = new NativeCall(ProviderTypes.Codex, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());
        var challenge = await worker.Client.StartLoginAsync(call, Token);
        var marker = Path.Combine(worker.Options.CodexHome, "stored-by-the-cli");
        File.WriteAllText(marker, "kept");

        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => worker.Client.EraseAccountAsync(call, Token));

        Assert.True(File.Exists(marker));
        await worker.Client.CancelLoginAsync(call, challenge.LoginId, Token);
    }

    // ---- OD9: Claude sign-in runs only in its own Pod, and the fence crosses Pods.

    // Staging measured it: while pending, `claude auth login` listens on loopback, which an agent command in the same Pod can reach and make fail.
    [Fact]
    public async Task AnOwnerPodsWorkerRefusesClaudeSignInWithNoFallback()
    {
        var worker = await WorkerAsync();
        var launches = worker.ClaudeLaunchCount();
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());

        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => worker.Client.StartLoginAsync(call, Token));

        Assert.Equal(launches, worker.ClaudeLaunchCount());
        Assert.False((await worker.Client.GetStateAsync(Token)).HasLiveWork);
        // Nothing changed: it is refused, not unresolved.
        Assert.False((await worker.Client.ReadAuthScopeAsync(call, Token)).Unresolved);
        // Codex's device-code flow opens no listener and stays where it was.
        var codex = new NativeCall(ProviderTypes.Codex, OperationId: Guid.NewGuid());
        var device = await worker.Client.StartLoginAsync(codex, Token);
        await worker.Client.CancelLoginAsync(codex, device.LoginId, Token);
    }

    [Fact]
    public async Task ASignInPodsWorkerDoesNothingElse()
    {
        var owner = await WorkerAsync();
        var signIn = await SignInPodBeside(owner);
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid());
        var provider = Provider(ProviderTypes.ClaudeCode, owner.Owner);
        var snapshot = NativeProviderSnapshot.From(provider);
        var configured = new NativeCall(provider.Type, provider.Id, snapshot.Revision, Guid.NewGuid());

        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => signIn.Client.StartLoginAsync(new(ProviderTypes.Codex, OperationId: Guid.NewGuid()), Token));
        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => signIn.Client.EraseAccountAsync(call, Token));
        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => signIn.Client.FenceExternalSignInAsync(call, Token));
        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => signIn.Client.ReadContinuationScopeAsync(configured, snapshot, Token));
        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => signIn.Client.ReadModelSupportAsync(configured, snapshot, Token));
        await Assert.ThrowsAnyAsync<Exception>(() => signIn.Client.ExecuteTurnAsync(TurnCall(provider), provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
        Assert.Equal(0, signIn.ClaudeLaunchCount());
    }

    // Identity binds the role too: neither Pod can stand in for the other, and neither client takes the other's word.
    [Fact]
    public async Task AWorkersHandshakeBindsItsRole()
    {
        var owner = await WorkerAsync();
        var signIn = await SignInPodBeside(owner);
        Assert.Equal(OwnerPodTemplate.RoleSignIn, (await signIn.Client.HandshakeAsync(signIn.Instance, signIn.Owner, signIn.Options.Generation, signIn.Options.PodUid, Token, OwnerPodTemplate.RoleSignIn)).Role);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => signIn.Client.HandshakeAsync(signIn.Instance, signIn.Owner, signIn.Options.Generation, signIn.Options.PodUid, Token));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => owner.Client.HandshakeAsync(owner.Instance, owner.Owner, owner.Options.Generation, owner.Options.PodUid, Token, OwnerPodTemplate.RoleSignIn));
    }

    [Fact]
    public async Task ARunningTurnFencesASignInInAnotherPodAndNothingChanges()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner) with { RequestTimeout = TimeSpan.FromMinutes(5) };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new(
            [HarnessMessage.User("Hold on a tool.")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new HarnessToolResult("unreachable", true);
            }), caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid());
        var before = await worker.Client.ReadAuthScopeAsync(call, Token);

        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => worker.Client.FenceExternalSignInAsync(call, Token));

        Assert.Equal(before, await worker.Client.ReadAuthScopeAsync(call, Token));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(30), Token));
    }

    // How a running worker learns the new generation: from the home, at its next admission. Nobody has to tell it.
    [Fact]
    public async Task AFencedWorkerRefusesTurnsAndReadsTheNewGenerationFromTheHomeAfterASignInElsewhere()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var snapshot = NativeProviderSnapshot.From(provider);
        var configured = new NativeCall(provider.Type, provider.Id, snapshot.Revision, Guid.NewGuid());
        var scopeBefore = await worker.Client.ReadContinuationScopeAsync(configured, snapshot, Token);

        var fenced = await worker.Client.FenceExternalSignInAsync(call, Token);
        Assert.Equal(new NativeAuthScope(0, false), fenced);
        var pending = await worker.Client.ReadAuthScopeAsync(call, Token);
        Assert.True(pending.Unresolved);
        var launches = worker.ClaudeLaunchCount();
        var adapter = NativeAdapters.Claude(new TwoOwners((worker.Owner, worker.Client)));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => worker.Client.ExecuteTurnAsync(TurnCall(provider), provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
        Assert.Equal(launches, worker.ClaudeLaunchCount());
        // The worker's idle state is not pinned by a sign-in in another Pod: nothing runs here.
        Assert.False((await worker.Client.GetStateAsync(Token)).HasLiveWork);

        var signIn = await SignInPodBeside(worker);
        var challenge = await signIn.Client.StartLoginAsync(call, Token);
        Assert.True((await worker.Client.ReadAuthScopeAsync(call, Token)).Unresolved);
        await signIn.Client.SubmitLoginCodeAsync(call, challenge.LoginId, "good-code#owned-state", Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await signIn.Client.PollLoginAsync(call, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);

        var after = await worker.Client.ReadAuthScopeAsync(call, Token);
        Assert.Equal(new NativeAuthScope(1, false), after);
        Assert.True((await worker.Client.ReadAuthenticationAsync(call, Token)).Authenticated);
        Assert.NotEqual(scopeBefore, await worker.Client.ReadContinuationScopeAsync(configured with { OperationId = Guid.NewGuid() }, snapshot, Token));
        var result = await adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: (_, _) => Task.FromResult(new HarnessToolResult("receipt", true))), Token);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
    }

    // The Pod dies with its login's outcome unknown: every worker on the home reads that, and only a new sign-in clears it.
    [Fact]
    public async Task ASignInPodLostMidLoginLeavesTheHomeUnresolved()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid());
        await worker.Client.FenceExternalSignInAsync(call, Token);
        var signIn = await SignInPodBeside(worker);
        await signIn.Client.StartLoginAsync(call, Token);

        await signIn.StopAsync();

        Assert.True((await worker.Client.ReadAuthScopeAsync(call, Token)).Unresolved);
        var again = await SignInPodBeside(worker);
        var challenge = await again.Client.StartLoginAsync(call, Token);
        await again.Client.SubmitLoginCodeAsync(call, challenge.LoginId, "good-code#owned-state", Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await again.Client.PollLoginAsync(call, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);
        Assert.Equal(new NativeAuthScope(1, false), await worker.Client.ReadAuthScopeAsync(call, Token));
    }

    // A sign-in that never launched changed nothing, so the account must not read as one that went wrong. Only the exact mark comes off.
    [Fact]
    public async Task AFenceComesOffOnlyOverItsOwnMark()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid());
        Assert.Equal(new NativeAuthScope(0, false), await worker.Client.FenceExternalSignInAsync(call, Token));
        Assert.Equal(new NativeAuthScope(0, false), await worker.Client.ReleaseExternalSignInFenceAsync(call with { AuthGeneration = 0 }, Token));

        // Already unresolved, there is nothing to undo.
        await worker.Client.FenceExternalSignInAsync(call, Token);
        Assert.Equal(new NativeAuthScope(null, true), await worker.Client.FenceExternalSignInAsync(call, Token));
        // Another generation's mark is not this fence's.
        Assert.True((await worker.Client.ReleaseExternalSignInFenceAsync(call with { AuthGeneration = 9 }, Token)).Unresolved);
    }

    // Found in a real browser in staging: a sign-in Pod lost with no recorded outcome answered 503 to poll and cancel alike, and the card could never start again.
    [Fact]
    public async Task ASignInPodLostWithNoOutcomeReadsAsFailedAndAnotherCanStart()
    {
        var worker = await WorkerAsync();
        var runtimes = Runtimes(worker);
        var adapter = NativeAdapters.Claude(runtimes, new InMemoryNativeMetadata());
        var actor = new ProviderAuthenticationActor(worker.Owner, Guid.NewGuid());
        var challenge = await adapter.StartAuthenticationAsync(actor, Token);
        var signIn = runtimes.CurrentSignIn(worker.Owner);
        await runtimes.EndClaudeSignInAsync(worker.Owner, signIn, Token);

        Assert.Equal(ProviderAuthenticationCompletionState.Failed, (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.Zero, Token)).State);
        Assert.Equal(ProviderAuthenticationCompletionState.Failed, (await adapter.CancelAuthenticationAsync(actor, challenge.LoginId, Token)).State);
    }

    // The poll that reads the outcome ends the sign-in's Pod, and with it a cancel that was on its way there.
    [Fact]
    public async Task ACancelThatLosesItsWorkerToASettledPollReportsTheSettledOutcome()
    {
        var owner = Guid.NewGuid();
        var signIn = new SettledSignIn();
        var runtimes = new TwoOwners((owner, signIn)) { SignInPod = _ => Task.FromResult<INativeWorkerClient>(signIn) };
        var adapter = NativeAdapters.Claude(runtimes, new InMemoryNativeMetadata());
        var actor = new ProviderAuthenticationActor(owner, Guid.NewGuid());
        var challenge = await adapter.StartAuthenticationAsync(actor, Token);
        signIn.BeforeCancelFails = async () => Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
            (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.Zero, Token)).State);

        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await adapter.CancelAuthenticationAsync(actor, challenge.LoginId, Token)).State);
        Assert.False(runtimes.IsSignInActive(owner));
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.Zero, Token)).State);
    }

    // The server is what refuses an erase across Pods: an owner's worker cannot tell a pending sign-in elsewhere from an unresolved account, which erase must still clear.
    [Fact]
    public async Task APendingSignInInItsOwnPodRefusesTurnsChecksAndErasesAndThenLetsThemThrough()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var runtimes = Runtimes(worker);
        var metadata = new InMemoryNativeMetadata();
        var adapter = NativeAdapters.Claude(runtimes, metadata);
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var actor = new ProviderAuthenticationActor(worker.Owner, Guid.NewGuid());
        await adapter.RefreshOwnerAsync(worker.Owner, Token);
        var acquired = runtimes.Acquisitions;

        var challenge = await adapter.StartAuthenticationAsync(actor, Token);
        var cli = Path.Combine(worker.Options.ClaudeHome, "stored-by-the-cli");
        File.WriteAllText(cli, "kept");

        var refused = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model), Token));
        Assert.Contains("in progress", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.RefreshOwnerAsync(worker.Owner, Token));
        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => adapter.EraseAccountAsync(actor, Token));
        // One per owner.
        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => adapter.StartAuthenticationAsync(actor, Token));
        Assert.True(File.Exists(cli));
        Assert.Equal(acquired, runtimes.Acquisitions);

        await adapter.SubmitAuthenticationCodeAsync(actor, challenge.LoginId, "good-code#owned-state", Token);
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.FromSeconds(10), Token)).State);

        // Its Pod has gone, the result was read first, and the outcome stays readable without it.
        Assert.False(runtimes.IsSignInActive(worker.Owner));
        Assert.Null(runtimes.TryRunningClaudeSignIn(worker.Owner));
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, (await adapter.PollAuthenticationAsync(actor, challenge.LoginId, TimeSpan.Zero, Token)).State);
        var known = await metadata.ReadAsync(worker.Owner, ProviderTypes.ClaudeCode, Token);
        Assert.True(known!.Authenticated);
        Assert.Equal(1, known.AuthGeneration);
        var status = await adapter.RefreshAuthenticationStatusAsync(actor, Token);
        Assert.True(status.Authenticated);
        Assert.Equal(acquired, runtimes.Acquisitions);
        Assert.Equal(HarnessFinishReason.Completed, (await adapter.ExecuteTurnAsync(provider, new([HarnessMessage.User("Hello")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: (_, _) => Task.FromResult(new HarnessToolResult("receipt", true))), Token)).FinishReason);
    }

    [Fact]
    public async Task ARunningClaudeTurnFencesAnErase()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        // Outlasts the erase's wait for the fence, so the turn is still the one holding it when that wait ends.
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner) with { RequestTimeout = TimeSpan.FromMinutes(5) };
        var call = TurnCall(provider);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var turn = worker.Client.ExecuteTurnAsync(call, provider, new(
            [HarnessMessage.User("Hold on a tool.")], provider.Model, Tools: [Tool("exec")],
            OrderedToolCallback: async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new HarnessToolResult("unreachable", true);
            }), caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);

        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() =>
            worker.Client.EraseAccountAsync(new(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid()), Token));
        Assert.True(File.Exists(Path.Combine(worker.Options.ClaudeHome, "signed-in")));

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(TimeSpan.FromSeconds(30), Token));
    }

    // An erase that could not finish must not read as either outcome: only a new sign-in resolves it.
    [Theory]
    [InlineData(ProviderTypes.Codex)]
    [InlineData(ProviderTypes.ClaudeCode)]
    public async Task AnEraseThatCannotFinishLeavesTheAccountUnresolved(string kind)
    {
        var worker = await WorkerAsync();
        var call = new NativeCall(kind, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());
        await SignInThroughTheWorkerAsync(worker, call);
        await Eventually(async () => !(await worker.Client.GetStateAsync(Token)).HasLiveWork);
        var stuck = Directory.CreateDirectory(Path.Combine(HomeOf(worker, kind), "stuck")).FullName;
        File.WriteAllText(Path.Combine(stuck, "file"), "undeletable");
        File.SetUnixFileMode(stuck, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var metadata = new InMemoryNativeMetadata();
            var runtimes = new TwoOwners((worker.Owner, worker.Client));
            NativeWorkerProviderAdapter adapter = kind == ProviderTypes.Codex ? NativeAdapters.Codex(runtimes, metadata) : NativeAdapters.Claude(runtimes, metadata);
            await adapter.RefreshOwnerAsync(worker.Owner, Token);
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.EraseAccountAsync(new(worker.Owner, null), Token));
            Assert.True((await worker.Client.ReadAuthScopeAsync(call, Token)).Unresolved);
            var known = await metadata.ReadAsync(worker.Owner, kind, Token);
            Assert.True(known!.NeedsSignIn);
            Assert.Null(known.DisplayIdentifier);
        }
        finally { File.SetUnixFileMode(stuck, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public async Task ErasingOneOwnersAccountLeavesAnothersAlone()
    {
        var alice = await WorkerAsync();
        var bob = await WorkerAsync();
        var call = new NativeCall(ProviderTypes.Codex, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());
        await SignInThroughTheWorkerAsync(alice, call);
        await SignInThroughTheWorkerAsync(bob, call);
        var adapter = NativeAdapters.Codex(new TwoOwners((alice.Owner, alice.Client), (bob.Owner, bob.Client)));

        await adapter.EraseAccountAsync(new(alice.Owner, null), Token);

        Assert.False((await alice.Client.ReadAuthenticationAsync(call, Token)).Authenticated);
        var other = await bob.Client.ReadAuthenticationAsync(call, Token);
        Assert.True(other.Authenticated);
        Assert.Equal(1, other.AuthGeneration);
    }

    [Fact]
    public async Task ACatalogAndSupportCrossTheBridgeAndKeepTheirValidation()
    {
        var worker = await WorkerAsync();
        worker.SetClaudeSignedIn();
        var provider = Provider(ProviderTypes.ClaudeCode, worker.Owner);
        var snapshot = NativeProviderSnapshot.From(provider);
        var call = new NativeCall(provider.Type, provider.Id, snapshot.Revision, Guid.NewGuid());
        var catalog = await worker.Client.ListModelsAsync(call, snapshot, Token);
        Assert.Equal("probe-model", Assert.Single(ProviderModelCatalogContract.Normalize(catalog.Models)).Id);
        await Assert.ThrowsAsync<ArgumentException>(() => worker.Client.ListModelsAsync(call with { ConfigurationRevision = "stale" }, snapshot, Token));
        var support = await worker.Client.ReadModelSupportAsync(call, snapshot, Token);
        Assert.False(support.Videos);
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not hold in time.");
            await Task.Delay(50, Token);
        }
    }

    /// <summary>Runtimes standing in for the coordinator: each owner has exactly its own worker, and leases are counted.</summary>
    private sealed class TwoOwners(params (Guid Owner, INativeWorkerClient Native)[] owners) : IOwnerRuntimes
    {
        private int _acquisitions;
        internal int Acquisitions => Volatile.Read(ref _acquisitions);
        internal ConcurrentQueue<OwnerRuntimePurpose> Purposes { get; } = new();
        // The coordinator's half of a sign-in, in the order it does it, over real workers. Its Pod lifecycle has its own tests with fake Pods.
        internal Func<Guid, Task<INativeWorkerClient>>? SignInPod { get; set; }
        private readonly ConcurrentDictionary<Guid, (Guid Id, INativeWorkerClient Worker)> _signIns = new();
        internal ConcurrentQueue<INativeWorkerClient> SignInClients { get; } = new();
        internal bool IsSignInActive(Guid owner) => _signIns.ContainsKey(owner);
        internal Guid CurrentSignIn(Guid owner) => _signIns[owner].Id;
        public async Task<Guid> StartClaudeSignInAsync(Guid owner, Func<INativeWorkerClient, CancellationToken, Task> start, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid();
            if (!_signIns.TryAdd(owner, (id, null!)))
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Capacity, "A sign-in is already in progress for this account.");
            await owners.Single(item => item.Owner == owner).Native.FenceExternalSignInAsync(new(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid()), cancellationToken);
            var worker = await SignInPod!(owner);
            _signIns[owner] = (id, worker);
            SignInClients.Enqueue(worker);
            await start(worker, cancellationToken);
            return id;
        }
        public INativeWorkerClient? TryRunningClaudeSignIn(Guid owner) => _signIns.TryGetValue(owner, out var signIn) ? signIn.Worker : null;
        public bool IsClaudeSignInPending(Guid owner) => _signIns.ContainsKey(owner);
        public Task EndClaudeSignInAsync(Guid owner, Guid signIn, CancellationToken cancellationToken)
        {
            if (_signIns.TryGetValue(owner, out var current) && current.Id == signIn) _signIns.TryRemove(owner, out _);
            return Task.CompletedTask;
        }
        public IReadOnlyCollection<Guid> RunningOwners => owners.Select(item => item.Owner).ToArray();
        public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _acquisitions);
            Purposes.Enqueue(purpose);
            return Task.FromResult(new OwnerRuntimeLease(owner, Guid.NewGuid(), null!, owners.Single(item => item.Owner == owner).Native, () => { }));
        }
        public IExecRuntime? TryRunning(Guid owner) => null;
        public INativeWorkerClient? TryRunningNative(Guid owner) => owners.Where(item => item.Owner == owner).Select(item => item.Native).FirstOrDefault();
        public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) =>
            Task.FromResult(new OwnerRuntimeStatus(OwnerRuntimeStates.Ready, Guid.NewGuid(), null, null, false));
        public void MarkActivity(Guid owner) { }
        public Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken) => GetStatusAsync(owner, cancellationToken);
    }

    /// <summary>A real worker whose sign-in and account calls are counted; anything else a test did not expect is refused.</summary>
    private sealed class CountingWorker(INativeWorkerClient inner) : UnusedNativeWorker
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        private T Counted<T>(T call)
        {
            Interlocked.Increment(ref _calls);
            return call;
        }
        public override Task<NativeLoginStart> StartLoginAsync(NativeCall call, CancellationToken cancellationToken) => Counted(inner.StartLoginAsync(call, cancellationToken));
        public override Task<NativeLoginCompletion> PollLoginAsync(NativeCall call, string loginId, TimeSpan wait, CancellationToken cancellationToken) =>
            Counted(inner.PollLoginAsync(call, loginId, wait, cancellationToken));
        public override Task<NativeLoginCompletion> CancelLoginAsync(NativeCall call, string loginId, CancellationToken cancellationToken) =>
            Counted(inner.CancelLoginAsync(call, loginId, cancellationToken));
        public override Task<NativeLoginCompletion> SubmitLoginCodeAsync(NativeCall call, string loginId, string authorizationCode, CancellationToken cancellationToken) =>
            Counted(inner.SubmitLoginCodeAsync(call, loginId, authorizationCode, cancellationToken));
        public override Task<NativeAuthStatusReply> ReadAuthenticationAsync(NativeCall call, CancellationToken cancellationToken) => Counted(inner.ReadAuthenticationAsync(call, cancellationToken));
        public override Task<NativeCatalogReply> ListModelsAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) =>
            Counted(inner.ListModelsAsync(call, provider, cancellationToken));
    }

    /// <summary>A sign-in that has succeeded, on a worker that is gone by the time a cancel reaches it.</summary>
    private sealed class SettledSignIn : UnusedNativeWorker
    {
        private static readonly DateTimeOffset Expires = DateTimeOffset.UtcNow.AddMinutes(5);
        internal Func<Task> BeforeCancelFails { get; set; } = () => Task.CompletedTask;
        public override Task<NativeAuthScope> FenceExternalSignInAsync(NativeCall call, CancellationToken cancellationToken) => Task.FromResult(new NativeAuthScope(0, false));
        public override Task<NativeLoginStart> StartLoginAsync(NativeCall call, CancellationToken cancellationToken) =>
            Task.FromResult(new NativeLoginStart("settled-login", "https://sign-in.test/", null, Expires, ProviderAuthenticationFlowKind.BrowserAuthorizationCode));
        public override Task<NativeLoginCompletion> PollLoginAsync(NativeCall call, string loginId, TimeSpan wait, CancellationToken cancellationToken) =>
            Task.FromResult(new NativeLoginCompletion(ProviderAuthenticationCompletionState.Succeeded, Expires));
        public override Task<NativeAuthStatusReply> ReadAuthenticationAsync(NativeCall call, CancellationToken cancellationToken) =>
            Task.FromResult(new NativeAuthStatusReply(true, "claude", null, null, null, false));
        public override async Task<NativeLoginCompletion> CancelLoginAsync(NativeCall call, string loginId, CancellationToken cancellationToken)
        {
            await BeforeCancelFails();
            throw new IOException("The sign-in's Pod has gone.");
        }
    }

    /// <summary>A hostile or broken worker: real HTTP over a real socket, with whatever frames its script writes.</summary>
    private sealed class ScriptedWorker : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _directory;
        internal NativeWorkerClient Client { get; }

        private ScriptedWorker(WebApplication app, NativeWorkerClient client, string directory)
        {
            _app = app;
            Client = client;
            _directory = directory;
        }

        internal static async Task<ScriptedWorker> StartAsync(Func<ScriptedTurn, Task> script, TimeSpan? silence = null,
            Func<HttpContext, Task>? steer = null, TimeSpan? control = null)
        {
            var directory = Directory.CreateTempSubdirectory("hnw-s-").FullName;
            var socket = Path.Combine(directory, "w.sock");
            var tokenPath = Path.Combine(directory, "token");
            await File.WriteAllTextAsync(tokenPath, new string('t', 44));
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options =>
            {
                options.ListenUnixSocket(socket, listen => listen.Protocols = HttpProtocols.Http1);
                options.Limits.MinResponseDataRate = null;
            });
            var app = builder.Build();
            var (owner, generation, instance) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var replies = System.Threading.Channels.Channel.CreateUnbounded<NativeTurnReply>();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ScriptedTurn? current = null;
            app.MapPost("/v1/handshake", async (HttpContext context) =>
            {
                var request = await JsonSerializer.DeserializeAsync<NativeHandshakeRequest>(context.Request.Body, NativeBridgeJson.Options, context.RequestAborted);
                await context.Response.WriteAsync(JsonSerializer.Serialize(new NativeWorkerIdentity(request!.InstanceId, owner, generation, "pod", NativeWorkerClient.ProtocolVersion,
                    RuntimeIdentity.Current, "codex", "claude", OwnerPodTemplate.RoleOwner), NativeBridgeJson.Options), context.RequestAborted);
            });
            app.MapPost("/v1/auth/scope", async (HttpContext context) =>
                await context.Response.WriteAsync(JsonSerializer.Serialize(new NativeAuthScope(0, false), NativeBridgeJson.Options), context.RequestAborted));
            app.MapPost("/v1/settle", async (HttpContext context) =>
                await context.Response.WriteAsync(JsonSerializer.Serialize(new NativeSettlement(true, false), NativeBridgeJson.Options), context.RequestAborted));
            app.MapPost("/v1/turns", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/x-ndjson";
                await context.Response.StartAsync(context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                var turn = current = new ScriptedTurn(context, replies.Reader, cancelled.Task);
                try { await script(turn); }
                catch (OperationCanceledException) { /* The client went away, which many scripts are waiting for. */ }
                catch (IOException) { }
            });
            app.MapPost("/v1/turns/{operation:guid}/reply", async (HttpContext context, Guid operation) =>
            {
                var reply = await JsonSerializer.DeserializeAsync<NativeTurnReply>(context.Request.Body, NativeBridgeJson.Options, context.RequestAborted);
                if (current?.LosesReplies == true)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                if (current?.RefusedReplies is { } refused)
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new NativeBridgeError(NativeBridgeError.Conflict, "Nothing waits."), NativeBridgeJson.Options), context.RequestAborted);
                    refused.TrySetResult();
                    return;
                }
                await replies.Writer.WriteAsync(reply!);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
            });
            if (steer is not null) app.MapPost("/v1/turns/{operation:guid}/steer", (HttpContext context, Guid operation) => steer(context));
            app.MapPost("/v1/turns/{operation:guid}/cancel", (HttpContext context, Guid operation) =>
            {
                cancelled.TrySetResult();
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });
            await app.StartAsync();
            var client = new NativeWorkerClient(socket, tokenPath, silence, control);
            await client.HandshakeAsync(instance, owner, generation, "pod", TestContext.Current.CancellationToken);
            return new(app, client, directory);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1))) await _app.StopAsync(stop.Token);
            await _app.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class ScriptedTurn(HttpContext context, System.Threading.Channels.ChannelReader<NativeTurnReply> replies, Task cancelRequested)
    {
        private long _sequence;
        internal TaskCompletionSource? RefusedReplies { get; private set; }
        internal void RefuseReplies(TaskCompletionSource refused) => RefusedReplies = refused;
        internal bool LosesReplies { get; set; }
        internal CancellationToken Aborted => context.RequestAborted;
        internal Task CancelRequested => cancelRequested;
        internal long NextSeq() => ++_sequence;

        internal async Task WriteAsync(NativeFrame frame)
        {
            await context.Response.Body.WriteAsync(NativeFrameCodec.Encode(frame), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }

        internal async Task WriteRawAsync(string line)
        {
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(line + (line.EndsWith('}') ? "\n" : "")), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }

        internal async Task WriteBytesAsync(byte[] bytes)
        {
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }

        internal Task ToolAsync(string callId, string name) =>
            WriteAsync(new NativeFrame(NextSeq(), NativeFrameTypes.Tool, Call: new(callId, name, "{}"), Output: []));

        internal Task TerminalAsync(NativeWireResult result) =>
            WriteAsync(new NativeFrame(NextSeq(), NativeFrameTypes.Terminal, Result: result));

        internal async Task<NativeTurnReply> ReadReplyAsync() => await replies.ReadAsync(context.RequestAborted);
        internal Task HoldOpenAsync() => Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
        internal void Abort() => context.Abort();
    }
}
