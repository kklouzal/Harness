using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Node routing through the real run loop and PostgreSQL, with a fake device behind the router seam: the
// run snapshot, every failure as a normal receipt, device jobs in exec_jobs, policies and desktop tools.
public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed class NodeRig : IAsyncDisposable
    {
        internal required Fixture Fixture { get; init; }
        internal required Guid Device { get; init; }
        internal required FakeDeviceRouter Router { get; init; }
        internal required NodeToolService Service { get; init; }
        internal required WorkspaceSettings Workspaces { get; init; }
        internal required CountingBookSource Books { get; init; }
        internal string WorkspaceOf => Workspaces.EnsureAgentWorkspace(Fixture.UserId, Fixture.AgentId);
        internal CancellationToken Token => TestContext.Current.CancellationToken;

        public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(Fixture.ConnectionString, Fixture.UserId);

        internal async Task SqlAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Fixture.UserId);
            command.Parameters.AddWithValue("agent", Fixture.AgentId);
            command.Parameters.AddWithValue("conversation", Fixture.ConversationId);
            command.Parameters.AddWithValue("device", Device);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Fixture.UserId);
            command.Parameters.AddWithValue("conversation", Fixture.ConversationId);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync(Token))!;
        }
    }

    private static async Task<Guid> InsertDeviceAsync(Fixture fixture, string hostname, string state = "active", Guid? owner = null)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at, last_seen_at, revoked_at)
            VALUES (@id, @owner, @state, @hostname, '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), clock_timestamp(),
                    CASE WHEN @state='revoked' THEN clock_timestamp() END);
            """, connection);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("owner", owner ?? fixture.UserId);
        insert.Parameters.AddWithValue("state", state);
        insert.Parameters.AddWithValue("hostname", hostname);
        await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private static CompanionDevicePresence Present(Guid owner, Guid device, string hostname = "dev-01", bool stopped = false, string[]? capabilities = null) => new(
        device, owner, Guid.NewGuid(), 1, 1, hostname, "linux", "x86_64", "1", capabilities ?? ["process", "pty", "file", "artifact", "desktop", "recording"],
        new(true, "x11", null), [new("bash", "/bin/bash")], "/home/me", stopped, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30));

    internal sealed class CountingBookSource(INodeBookSource inner) : INodeBookSource
    {
        private int _reads;
        internal int Reads => Volatile.Read(ref _reads);

        public Task<NodeBook> ReadAsync(Guid ownerUserId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            return inner.ReadAsync(ownerUserId, cancellationToken);
        }
    }

    private static async Task<NodeRig> NodeRigAsync(string hostname = "dev-01", bool online = true, MediaMemoryGate? memory = null, Fixture? of = null)
    {
        var fixture = of ?? await CreateFixture();
        await ConfigureCodexProvider(fixture);
        return await NodeRigOfAsync(fixture, hostname, online, memory);
    }

    private static async Task<NodeRig> NodeRigOfAsync(Fixture fixture, string hostname = "dev-01", bool online = true, MediaMemoryGate? memory = null)
    {
        var device = await InsertDeviceAsync(fixture, hostname);
        var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
        var router = new FakeDeviceRouter();
        if (online) router.Presences[device] = Present(fixture.UserId, device, hostname);
        var workspaces = Workspace(fixture);
        var books = new CountingBookSource(new CompanionNodeBookSource(new CompanionDeviceStore(configuration)));
        var service = new NodeToolService(router, new PostgresDeviceCallJournal(configuration), books,
            configuration, workspaces, TimeProvider.System, new MediaAdmission(workspaces, new TestOwnerRuntimes(), configuration, TimeProvider.System, memory: memory),
            options: new NodeToolOptions { ReconnectGrace = TimeSpan.FromMilliseconds(50), PollInterval = TimeSpan.FromMilliseconds(5), DesktopKeepalive = TimeSpan.FromHours(1) });
        return new NodeRig { Fixture = fixture, Device = device, Router = router, Service = service, Workspaces = workspaces, Books = books };
    }

    // Runs one native turn that makes these tool calls in order, returning each result.
    private static async Task<IReadOnlyList<HarnessToolResult>> NodeTurnAsync(NodeRig rig, RunWorker.RunClaim claim, IEnumerable<(string Tool, object Arguments)> calls,
        ToolCallPolicyChain? policy = null, Action<HarnessTurnRequest>? observe = null, IExecRuntime? runtime = null, ExecJobStore? jobs = null, bool images = true, bool videos = true, IRuntimeSettingsAccessor? settings = null,
        ForegroundCommands? commands = null, ImagePixelLimits? pixels = null)
    {
        var results = new List<HarnessToolResult>();
        var executor = new DelegateTurnExecutor(async (_, request, token) =>
        {
            observe?.Invoke(request);
            var index = 0;
            foreach (var (tool, arguments) in calls)
                results.Add(await request.OrderedToolCallback!(new(new($"node-call-{index++}", tool, JsonSerializer.Serialize(arguments)), []), token));
            return new("node-thread", "node-turn", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
        }, supportsImageToolResults: images, supportsVideoToolResults: videos, mediaLimits: new(ImagePixels: pixels));
        await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim,
            providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
            nodeTools: rig.Service, toolPolicy: policy, execRuntime: runtime ?? new RecordingExecRuntime(rig.Workspaces), execJobStore: jobs,
            runtimeSettingsAccessor: settings ?? new StaticRuntimeSettingsAccessor(100), foregroundCommands: commands);
        return results;
    }

    private static async Task<string> RunStatusAsync(NodeRig rig) =>
        await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", rig.Fixture.RunId));

    public static TheoryData<string, string, bool, bool> OutageCases => new()
    {
        { "offline", "device_offline", false, true },
        { "stopped", "device_stopped_by_user", false, false },
        { "updating", "device_updating", false, true },
        { "capability", "capability_missing", false, false },
        { "revoked", "registration_removed", false, false }
    };

    private static CompanionStreamChunk Stream(string text, long offset = 0) =>
        new(Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), offset, offset + text.Length, 0, false);

    private static byte[] TinyPng() =>
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static void ScriptDesktop(NodeRig rig, byte[] frame, string? busyConversation = null)
    {
        var digest = Convert.ToHexString(SHA256.HashData(frame)).ToLowerInvariant();
        rig.Router.OnDownload = async (artifact, destination) =>
        {
            await destination.WriteAsync(frame);
            return new(new(Guid.NewGuid(), "ok", null, null, true), null, frame.Length);
        };
        rig.Router.OnCall = (call, _) => call.Method switch
        {
            CompanionProtocol.Methods.DesktopAcquire => busyConversation is null
                ? FakeDeviceRouter.Ok(call, new CompanionAcquireResult("desktop-1", 120))
                : new(call.CallId ?? Guid.NewGuid(), "error", null, new(CompanionProtocol.Errors.DesktopBusy, $"Held by {busyConversation}.", false, true), true),
            CompanionProtocol.Methods.DesktopCapture => FakeDeviceRouter.Ok(call,
                new CompanionCaptureResult("frame-1", "d0", 3, "2026-11-02T18:00:00Z", 1, 1, "image/png", "artifact-1", frame.Length, digest)),
            CompanionProtocol.Methods.DesktopPerform => FakeDeviceRouter.Ok(call, new CompanionPerformResult(1, null, null, [], null)),
            _ => FakeDeviceRouter.Ok(call, new { })
        };
    }

    // Two displays, "first" the primary: a capture takes the one it names, of the given size, within the asked bounds. Returns what
    // was asked for, one per frame, which are frame-1, frame-2 and so on.
    private static List<CompanionCaptureParams> ScriptScreens(NodeRig rig, Func<CompanionCaptureParams, (int Width, int Height)> size)
    {
        ScriptDesktop(rig, TinyPng());
        var (other, taken) = (rig.Router.OnCall, new List<CompanionCaptureParams>());
        CompanionCaptureResult Take(CompanionCaptureParams capture)
        {
            taken.Add(capture);
            var (width, height) = size(capture);
            var scale = Math.Min(1, Math.Min((double)(capture.MaxWidth ?? width) / width, (double)(capture.MaxHeight ?? height) / height));
            return new($"frame-{taken.Count}", capture.DisplayId ?? "first", 3, "2026-11-02T18:00:00Z", (int)(width * scale + 1e-6), (int)(height * scale + 1e-6), "image/png",
                $"artifact-{taken.Count}", TinyPng().Length, Convert.ToHexString(SHA256.HashData(TinyPng())).ToLowerInvariant());
        }
        rig.Router.OnCall = (call, token) => call.Method switch
        {
            CompanionProtocol.Methods.DesktopCapture => FakeDeviceRouter.Ok(call, Take((CompanionCaptureParams)call.Params!)),
            CompanionProtocol.Methods.DesktopPerform => FakeDeviceRouter.Ok(call, new CompanionPerformResult(1, null, null, [],
                ((JsonElement)call.Params!).Deserialize<CompanionPerformParams>(CompanionFrames.ReadOptions)!.CaptureAfter is { } capture ? Take(capture) : null)),
            _ => other(call, token)
        };
        return taken;
    }

    private static (DeviceJobSupervisor Supervisor, ExecJobStore Store, ExecJobCancellationCoordinator Cancellations) JobRig(NodeRig rig, IHostApplicationLifetime? lifetime = null,
        DeviceJobWakeSignal? wake = null)
    {
        var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
        var signal = new ExecJobWakeSignal();
        var broadcaster = new AssistantDeltaBroadcaster();
        var cancellations = new ExecJobCancellationCoordinator();
        var roots = new ExecutionRootResolver(rig.Workspaces, NoCodingRootSource.Instance);
        var wakes = new ConversationWakeStore(configuration, new ConversationWakeSignal());
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        var supervisor = new DeviceJobSupervisor(configuration, roots, signal, cancellations, readiness, broadcaster, rig.Router, TimeProvider.System,
            NullLogger<DeviceJobSupervisor>.Instance, wakes, null,
            new NodeToolOptions { BackgroundReconnectGrace = TimeSpan.FromMilliseconds(100), PollInterval = TimeSpan.FromMilliseconds(10) }, lifetime, wake);
        return (supervisor, new ExecJobStore(configuration, roots, signal, broadcaster, cancellations, wakes), cancellations);
    }

    private static NodeToolService WithJobs(NodeRig rig, DeviceJobSupervisor supervisor)
    {
        var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
        return new(rig.Router, new PostgresDeviceCallJournal(configuration),
            new CompanionNodeBookSource(new CompanionDeviceStore(configuration)), configuration, rig.Workspaces, TimeProvider.System,
            new MediaAdmission(rig.Workspaces, new TestOwnerRuntimes(), configuration, TimeProvider.System), supervisor,
            new NodeToolOptions { ReconnectGrace = TimeSpan.FromMilliseconds(50), PollInterval = TimeSpan.FromMilliseconds(5), DesktopKeepalive = TimeSpan.FromHours(1) });
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        T value;
        do
        {
            value = await read();
            if (done(value)) return value;
            await Task.Delay(25);
        } while (DateTime.UtcNow < deadline);
        throw new Xunit.Sdk.XunitException($"{what}: still {value}.");
    }

    private static CompanionInspectResult Terminal(string state, string output = "", long offset = 0, int? exit = null, string reason = CompanionProtocol.JobCancelRequestedReason) =>
        new(state, exit, null, state == "running" ? null : reason, Stream(output, offset), Stream(""), "2026-11-02T18:00:00Z", state == "running" ? null : "2026-11-02T18:00:01Z");

    private static async Task<Guid> InsertSessionAsync(NodeRig rig, Guid run, string deviceJob)
    {
        _ = rig.WorkspaceOf;
        var tool = Guid.NewGuid();
        await rig.SqlAsync("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,requested_at,completed_at,exit_code)
            SELECT @tool,@owner,@agent,@conversation,@run,1,1,'pty',gen_random_uuid(),'exec_interactive','{}','bash','succeeded',now,now,0 FROM (SELECT clock_timestamp() AS now) t;
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,status,started_at,process_settled_at,device_id,device_job_id,pty_rows,pty_columns,stdout_path)
            VALUES(@tool,@owner,@agent,@conversation,@run,@tool,'bash','running',clock_timestamp(),clock_timestamp(),@device,@device_job,40,120,'.harness/exec-jobs/' || @conversation::text || '/' || @tool::text || '/stdout.log');
            """, ("tool", tool), ("run", run), ("device_job", deviceJob));
        return tool;
    }

    private sealed class StoppingLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerNodeCases
    {
        [PostgreSqlFact]
        public async Task TheRunSnapshotsItsDefaultAtClaimAndAChangedSelectionWaitsForTheNextRun()
        {
            await using var rig = await NodeRigAsync();
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal(rig.Device, claim.DefaultNodeId);
            Assert.Equal(NodeScopes.AnyDevice, claim.NodeScope);
            // The selection changes while the run is active: its snapshot and its tools do not.
            await rig.SqlAsync("UPDATE conversations SET default_node_id=NULL WHERE id=@conversation");
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.FileStat
                ? FakeDeviceRouter.Ok(call, new CompanionStatResult("/home/me/a", "file", 2, null, null))
                : call.Method == CompanionProtocol.Methods.FileRead
                    ? FakeDeviceRouter.Ok(call, new CompanionReadResult("/home/me/a", Convert.ToBase64String("hi"u8), 0, 2, new string('0', 64)))
                    : FakeDeviceRouter.Ok(call, new { });
            var results = await NodeTurnAsync(rig, claim, [(FileTools.ReadName, new { path = "a" })]);
            var receipt = JsonNode.Parse(results[0].Content)!;
            Assert.Equal("dev-01", (string)receipt["node"]!);
            Assert.Equal("/home/me/a", (string)receipt["path"]!);
            Assert.Contains("hi", (string)receipt["content"]!);
            Assert.Equal("succeeded", await RunStatusAsync(rig));

            // The next run takes the new selection.
            var next = await InsertQueuedRunAsync(rig.Fixture, "Next");
            var nextClaim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal(next, nextClaim.Id);
            Assert.Null(nextClaim.DefaultNodeId);
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, nextClaim.OwnerUserId, next, "Fixture run is not executed.");
        }

        [PostgreSqlFact]
        public async Task AResumedRunKeepsItsSnapshotEvenWhenItsSelectionIsNowHarness()
        {
            await using var rig = await NodeRigAsync();
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            await rig.SqlAsync("UPDATE conversations SET default_node_id=NULL WHERE id=@conversation");
            await rig.SqlAsync("UPDATE runs SET status='queued' WHERE id=@id", ("id", claim.Id));
            var resumed = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal(claim.Id, resumed.Id);
            Assert.Equal(rig.Device, resumed.DefaultNodeId);
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
        }

        [PostgreSqlFact]
        public async Task ABindingAndACronJobFixTheirConversationToTheirNode()
        {
            await using var rig = await NodeRigAsync();
            var account = Guid.NewGuid();
            var binding = Guid.NewGuid();
            await rig.SqlAsync("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Node account','cloak','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,node_id)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room',@device);
                """, ("account", account), ("binding", binding));
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, NodeScopes.Fixed), (claim.DefaultNodeId, claim.NodeScope));
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");

            await rig.SqlAsync("DELETE FROM channel_bindings WHERE id=@binding", ("binding", binding));
            var conversationRun = await InsertQueuedRunAsync(rig.Fixture, "Cron");
            await rig.SqlAsync("""
                INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,next_run_at,node_id)
                VALUES(gen_random_uuid(),@owner,@agent,@conversation,'p',3600,60,FALSE,FALSE,clock_timestamp()+interval '1 day',@device);
                """);
            var cron = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal(conversationRun, cron.Id);
            Assert.Equal((rig.Device, NodeScopes.Fixed), (cron.DefaultNodeId, cron.NodeScope));
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, cron.OwnerUserId, cron.Id, "Fixture run is not executed.");
        }

        [PostgreSqlFact]
        public async Task AnUnrestrictedBindingOnlyDefaultsToItsNode()
        {
            await using var rig = await NodeRigAsync();
            var account = Guid.NewGuid();
            var binding = Guid.NewGuid();
            await rig.SqlAsync("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Node account','cloak','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,node_restricted)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room',FALSE);
                """, ("account", account), ("binding", binding));
            // Left at Harness, the agent is still told of the device and can name it.
            var open = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((null, NodeScopes.AnyDevice), (open.DefaultNodeId, open.NodeScope));
            IReadOnlyList<HarnessToolDefinition>? tools = null;
            var results = await NodeTurnAsync(rig, open, [(ExecTool.Name, new { command = "ls", node = "dev-01" })], observe: request => tools = request.Tools);
            Assert.True(tools!.Single(tool => tool.Name == ExecTool.Name).InputSchema.GetProperty("properties").TryGetProperty("node", out _));
            Assert.DoesNotContain(NodeErrors.NodeNotPermitted, results.Single().Content, StringComparison.Ordinal);

            // A device as the default stays only the default.
            await rig.SqlAsync("UPDATE channel_bindings SET node_id=@device WHERE id=@binding", ("binding", binding));
            await InsertQueuedRunAsync(rig.Fixture, "Defaulted");
            var defaulted = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, NodeScopes.AnyDevice), (defaulted.DefaultNodeId, defaulted.NodeScope));
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, defaulted.OwnerUserId, defaulted.Id, "Fixture run is not executed.");

            // Restricting it again applies from the next run, and the same call is refused.
            await rig.SqlAsync("UPDATE channel_bindings SET node_id=NULL, node_restricted=TRUE WHERE id=@binding", ("binding", binding));
            await InsertQueuedRunAsync(rig.Fixture, "Restricted");
            var restricted = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((null, NodeScopes.Fixed), (restricted.DefaultNodeId, restricted.NodeScope));
            var refused = await NodeTurnAsync(rig, restricted, [(ExecTool.Name, new { command = "ls", node = "dev-01" })]);
            Assert.Contains(NodeErrors.NodeNotPermitted, refused.Single().Content, StringComparison.Ordinal);
        }

        [PostgreSqlFact]
        public async Task ASubConversationFollowsItsBindingsRestriction()
        {
            await using var rig = await NodeRigAsync();
            var account = Guid.NewGuid();
            var binding = Guid.NewGuid();
            var parent = Guid.NewGuid();
            await rig.SqlAsync("""
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@parent,@owner,@agent,'Room');
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Node account','cloak','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,routing_mode,node_id,node_restricted)
                VALUES(@binding,@owner,@account,@agent,@parent,'Room','group','server','room','subconversation',@device,FALSE);
                INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,native_available,native_observed_at)
                VALUES(@owner,@binding,'thread',TRUE,clock_timestamp());
                INSERT INTO channel_binding_subconversations(id,owner_user_id,binding_id,agent_id,native_subconversation_id,conversation_id)
                VALUES(gen_random_uuid(),@owner,@binding,@agent,'thread',@conversation);
                """, ("account", account), ("binding", binding), ("parent", parent));
            var open = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, NodeScopes.AnyDevice), (open.DefaultNodeId, open.NodeScope));
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, open.OwnerUserId, open.Id, "Fixture run is not executed.");

            await rig.SqlAsync("UPDATE channel_bindings SET node_restricted=TRUE WHERE id=@binding", ("binding", binding));
            await InsertQueuedRunAsync(rig.Fixture, "Restricted");
            var restricted = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, NodeScopes.Fixed), (restricted.DefaultNodeId, restricted.NodeScope));
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, restricted.OwnerUserId, restricted.Id, "Fixture run is not executed.");
        }

        [PostgreSqlFact]
        public async Task TheCatalogHasNodeToolsWhenADeviceCanBeReachedAndNotForAHarnessFixedConversation()
        {
            await using var rig = await NodeRigAsync();
            IReadOnlyList<HarnessToolDefinition>? tools = null;
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            await NodeTurnAsync(rig, claim, [], observe: request => tools = request.Tools);
            Assert.Contains(tools!, tool => tool.Name == NodeTools.DesktopViewName);
            Assert.True(tools!.Single(tool => tool.Name == ExecTool.Name).InputSchema.GetProperty("properties").TryGetProperty("node", out _));

            // A device going offline changes nothing here, by construction: no online state is read.
            rig.Router.Presences.Clear();
            var offlineRun = await InsertQueuedRunAsync(rig.Fixture, "Offline");
            IReadOnlyList<HarnessToolDefinition>? offline = null;
            await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [], observe: request => offline = request.Tools);
            Assert.True(HarnessToolCatalog.StructurallyEqual(tools!, offline!));

            // Bound and left at Harness: nothing is advertised, and a raw call naming a device is refused.
            var account = Guid.NewGuid();
            await rig.SqlAsync("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Node account','cloak','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room');
                """, ("account", account));
            await InsertQueuedRunAsync(rig.Fixture, "Bound");
            var bound = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((null, NodeScopes.Fixed), (bound.DefaultNodeId, bound.NodeScope));
            IReadOnlyList<HarnessToolDefinition>? fixedTools = null;
            var results = await NodeTurnAsync(rig, bound, [(ExecTool.Name, new { command = "ls", node = "dev-01" })], observe: request => fixedTools = request.Tools);
            Assert.DoesNotContain(fixedTools!, tool => NodeTools.DeviceOnly.Contains(tool.Name));
            Assert.False(fixedTools!.Single(tool => tool.Name == ExecTool.Name).InputSchema.GetProperty("properties").TryGetProperty("node", out _));
            var refused = JsonNode.Parse(results[0].Content)!;
            Assert.Equal(NodeErrors.NodeNotPermitted, (string)refused["code"]!);
            Assert.False((bool)refused["executed"]!);
            Assert.Empty(rig.Router.Calls);
        }

        [PostgreSqlTheory]
        [MemberData(nameof(OutageCases), MemberType = typeof(RunWorkerPostgreSqlTests))]
        public async Task ANodeFailureIsANormalReceiptAndTheRunContinues(string state, string code, bool executed, bool retryable)
        {
            await using var rig = await NodeRigAsync();
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            switch (state)
            {
                case "offline": rig.Router.Presences.Clear(); break;
                case "stopped": rig.Router.Presences[rig.Device] = Present(rig.Fixture.UserId, rig.Device, stopped: true); break;
                case "updating": await rig.SqlAsync("UPDATE companion_devices SET update_state='applying' WHERE id=@device"); break;
                case "capability": rig.Router.Presences[rig.Device] = Present(rig.Fixture.UserId, rig.Device, capabilities: ["file"]); break;
                case "revoked": await rig.SqlAsync("UPDATE companion_devices SET state='revoked', revoked_at=clock_timestamp() WHERE id=@device"); break;
            }
            var harness = new RecordingExecRuntime(rig.Workspaces);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(ExecTool.Name, new { command = "touch /tmp/x" })], runtime: harness);
            var receipt = JsonNode.Parse(results[0].Content)!;
            Assert.Equal(code, (string)receipt["code"]!);
            Assert.Equal(executed, (bool)receipt["executed"]!);
            Assert.Equal(retryable, (bool)receipt["retryable"]!);
            Assert.Equal(state == "capability" ? ["harness", "dev-01"] : ["harness"], receipt["available_nodes"]!.AsArray().Select(node => (string)node!));
            Assert.False(results[0].Success);
            // No fallback: Harness ran nothing and the device got no process. The run still finished.
            Assert.Equal(0, harness.CallCount);
            Assert.DoesNotContain(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.ProcessStart);
            Assert.Equal("succeeded", await RunStatusAsync(rig));
        }

        // A device's unreadable answer says nothing about what it did, and it is still only a tool result.
        [PostgreSqlFact]
        public async Task AnUnreadableDeviceAnswerIsAnUnknownOutcomeAndTheRunContinues()
        {
            await using var rig = await NodeRigAsync();
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            rig.Router.OnCall = (call, _) => new CompanionCallOutcome(call.CallId ?? Guid.NewGuid(), "ok", null, null, true);
            var results = await NodeTurnAsync(rig, claim, [(FileTools.ReadName, new { path = "a" })]);
            var receipt = JsonNode.Parse(results[0].Content)!;
            Assert.False(results[0].Success);
            Assert.Equal("unknown", (string)receipt["executed"]!);
            Assert.Equal("succeeded", await RunStatusAsync(rig));
        }

        [PostgreSqlFact]
        public async Task ASearchOfOneNamedFileFindsItInsideAHiddenFolderToo()
        {
            await using var rig = await NodeRigAsync();
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.FileSearch
                ? FakeDeviceRouter.Ok(call, new CompanionSearchResult([new(((CompanionSearchParams)call.Params!).Path, 3, "needle")], false))
                : FakeDeviceRouter.Ok(call, new { });
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(FileTools.SearchName, new { query = "needle", path = "/home/me/.config/app.conf", node = "dev-01" })]);
            Assert.Equal(3, (int)Assert.Single(JsonNode.Parse(results[0].Content)!["matches"]!.AsArray())!["line"]!);
        }

        [PostgreSqlFact]
        public async Task ADeviceListingLeavesRepositoryContentsOutAndABoundedCommandReturnsItsEnd()
        {
            await using var rig = await NodeRigAsync();
            var output = string.Concat(Enumerable.Range(1, 3000).Select(number => $"{number}\n"));
            var inspects = 0;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.FileList => FakeDeviceRouter.Ok(call, new CompanionListResult(new[]
                    { (".git", "directory"), (".git/HEAD", "file"), ("src", "directory"), ("src/a.cs", "file") }
                    .Select(entry => new CompanionListEntry(((CompanionListParams)call.Params!).Path + "/" + entry.Item1, entry.Item2, entry.Item2 == "file" ? 7 : 4096)).ToArray(), false)),
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, ++inspects == 1
                    ? new CompanionInspectResult("running", null, null, null, Stream(output), Stream(""), "2026-11-02T18:00:00Z", null)
                    : new CompanionInspectResult("exited", 0, null, null, Stream("", output.Length), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [
                (FileTools.ListName, new { path = "/srv/app", recursive = true, include_hidden = true, node = "dev-01" }),
                (ExecTool.Name, new { command = "seq 1 3000", max_output_bytes = 1024, node = "dev-01" })]);
            var listing = JsonNode.Parse(results[0].Content)!;
            Assert.Equal([("/srv/app/.git", null), ("/srv/app/src", null), ("/srv/app/src/a.cs", 7L)],
                listing["entries"]!.AsArray().Select(entry => ((string)entry!["path"]!, (long?)entry["bytes"])));
            Assert.Contains("The contents of 1 .git or Harness runtime directory are left out", results[0].Content, StringComparison.Ordinal);
            var stdout = (string)JsonNode.Parse(results[1].Content)!["stdout"]!;
            Assert.InRange(stdout.Length, 512, 1024);
            Assert.Contains("HARNESS_SPILL", stdout, StringComparison.Ordinal);
            Assert.EndsWith("2999\n3000\n", stdout, StringComparison.Ordinal);
        }

        // The model gets only the path of what Harness saved, in a result that names the device: read there, it would not be found.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheSavedRestOfADevicesOutputIsReadByItsPathAloneWhereTheDeviceIsTheDefault(bool fixedToIt)
        {
            await using var rig = await NodeRigAsync();
            if (fixedToIt)
                await rig.SqlAsync("""
                    INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                    VALUES(@account,@owner,'Node account','cloak','{}','authenticated',TRUE);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,node_id)
                    VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room',@device);
                    """, ("account", Guid.NewGuid()));
            else await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var output = string.Concat(Enumerable.Range(1, 3000).Select(number => $"line {number}\n"));
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, ((CompanionInspectParams)call.Params!).StdoutOffset is > 0 and var read
                    ? Terminal("exited", "", read, exit: 0) : Terminal("exited", output, exit: 0)),
                CompanionProtocol.Methods.FileStat => new(call.CallId ?? Guid.NewGuid(), "error", null,
                    new(CompanionProtocol.Errors.PathNotFound, "No such file.", false, false), true),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            string Saved() => Path.GetRelativePath(rig.WorkspaceOf, Assert.Single(Directory.GetFiles(Path.Combine(rig.WorkspaceOf, ".harness/exec-output"), "stdout.log", SearchOption.AllDirectories)));
            // Read lazily: the later calls name the path the first one's result gives.
            IEnumerable<(string, object)> Calls()
            {
                yield return (ExecTool.Name, new { command = "seq", max_output_bytes = 1024 });
                yield return (FileTools.ReadName, new { path = Saved(), start_line = 1500, end_line = 1500 });
                yield return (FileTools.SearchName, new { path = "./" + Saved(), query = "line 1501" });
                yield return (FileTools.ReadName, new { path = Saved(), start_line = 1500, end_line = 1500, node = "harness" });
                yield return (FileTools.ReadName, new { path = "notes.txt" });
                yield return (FileTools.ReadName, new { path = Saved() + "/../../../../notes.txt" });
                yield return (FileTools.ReadName, new { path = ".harness/exec-output/" });
            }
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, Calls());
            Assert.Equal((Saved(), "dev-01"), ((string)JsonNode.Parse(results[0].Content)!["stdout_spill_path"]!, (string)JsonNode.Parse(results[0].Content)!["node"]!));
            Assert.All(results.Skip(1).Take(3), result => Assert.True(result.Success, result.Content));
            Assert.Contains("line 1500", results[1].Content, StringComparison.Ordinal);
            Assert.Equal(1501, (int)Assert.Single(JsonNode.Parse(results[2].Content)!["matches"]!.AsArray())!["line"]!);
            // Every other path stays the device's, the folder of all saved output too.
            Assert.All(results.Skip(4), result => Assert.Equal(("dev-01", CompanionProtocol.Errors.PathNotFound),
                ((string)JsonNode.Parse(result.Content)!["node"]!, (string)JsonNode.Parse(result.Content)!["code"]!)));
        }

        [PostgreSqlFact]
        public async Task ACopyIsRefusedForADigestTheDeviceWouldNotCompare()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(NodeTools.CopyName, new { from_path = "a", to_node = "dev-01", to_path = "/tmp/a", expected_sha256 = new string('A', 64) })]);
            Assert.Contains("64 lowercase hex", results[0].Content);
            Assert.Empty(rig.Router.Calls);
        }

        // Its digest covers the whole file: the prefix would pass the compare-and-swap and replace it.
        [PostgreSqlFact]
        public async Task AFileThatGrewPastOneReadIsNotEdited()
        {
            await using var rig = await NodeRigAsync();
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.FileStat
                ? FakeDeviceRouter.Ok(call, new CompanionStatResult("/home/me/a", "file", 2, null, null))
                : call.Method == CompanionProtocol.Methods.FileRead
                    ? FakeDeviceRouter.Ok(call, new CompanionReadResult("/home/me/a", Convert.ToBase64String("hi"u8), 0, 500_000, new string('0', 64)))
                    : FakeDeviceRouter.Ok(call, new { });
            var results = await NodeTurnAsync(rig, claim, [(FileTools.EditName, new { path = "a", old_text = "hi", new_text = "ho" })]);
            var receipt = JsonNode.Parse(results[0].Content)!;
            Assert.Equal(CompanionProtocol.Errors.FileChanged, (string)receipt["code"]!);
            Assert.DoesNotContain(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.FileWrite);
        }

        [PostgreSqlFact]
        public async Task AnUnknownOutcomeReachesTheModelNothingIsRepeatedAndTheRunContinues()
        {
            await using var rig = await NodeRigAsync();
            var asked = 0;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => new(call.CallId!.Value, "unknown", null, new(CompanionProtocol.Errors.OutcomeUnknown, "connection ended", true, false), true),
                CompanionProtocol.Methods.CallInspect => FakeDeviceRouter.Ok(call, asked++ == 0 ? new CompanionCallInspectResult("unknown", null, null, null, null)
                    : new CompanionCallInspectResult("started", null, null, null, "unattached")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(ExecTool.Name, new { command = "make", node = "dev-01", timeout_seconds = 5 })]);
            var receipt = JsonNode.Parse(results[0].Content)!;
            Assert.Equal(CompanionProtocol.Errors.OutcomeUnknown, (string)receipt["code"]!);
            Assert.Equal("unknown", (string)receipt["executed"]!);
            Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.ProcessStart);
            // It is asked about once for its outcome, and once more for a job it may have started: nothing here would follow that one.
            Assert.Equal(2, asked);
            Assert.Equal("unattached", ((CompanionJobParams)Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.ProcessCancel).Params!).JobId);
            Assert.Equal("succeeded", await RunStatusAsync(rig));
            // The journal says the same: no terminal outcome, and the call has its record.
            Assert.Equal("unknown", await rig.ScalarAsync<string>("SELECT state FROM companion_device_calls WHERE owner_user_id=@owner"));
        }

        [PostgreSqlFact]
        public async Task AForegroundCommandRunsOnTheDeviceWithTheExecReceiptAndItsWorkingDirectoryPersists()
        {
            await using var rig = await NodeRigAsync();
            var inspects = 0;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, ++inspects == 1
                    ? new CompanionInspectResult("running", null, null, null, Stream("out"), Stream(""), "2026-11-02T18:00:00Z", null)
                    : new CompanionInspectResult("exited", 0, null, null, Stream("", 3), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [
                (ExecTool.Name, new { command = "pwd", node = "dev-01", shell = "bash", cwd = "/srv/app" }),
                (ExecTool.Name, new { command = "pwd", node = "dev-01" })]);
            var receipt = JsonNode.Parse(results[0].Content)!;
            Assert.Equal("succeeded", (string)receipt["status"]!);
            Assert.Equal("out", (string)receipt["stdout"]!);
            Assert.Equal("dev-01", (string)receipt["node"]!);
            var starts = rig.Router.Calls.Where(call => call.Method == CompanionProtocol.Methods.ProcessStart)
                .Select(call => JsonSerializer.SerializeToElement(call.Params)).ToArray();
            Assert.Equal("/bin/bash", starts[0].GetProperty("executable").GetString());
            Assert.Equal(["-c", "pwd"], starts[0].GetProperty("args").EnumerateArray().Select(item => item.GetString()!));
            Assert.Equal("/srv/app", starts[0].GetProperty("cwd").GetString());
            Assert.Equal("/srv/app", starts[1].GetProperty("cwd").GetString());
            Assert.Equal("/srv/app", await rig.ScalarAsync<string>("SELECT working_directory FROM conversation_node_state WHERE conversation_id=@conversation"));
        }

        [PostgreSqlFact]
        public async Task AForegroundCommandThatCannotBeFollowedIsCancelled()
        {
            await using var rig = await NodeRigAsync();
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => new(call.CallId ?? Guid.NewGuid(), "ok", null, null, true),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(ExecTool.Name, new { command = "make", node = "dev-01" })]);
            Assert.Equal("unknown", (string)JsonNode.Parse(results[0].Content)!["executed"]!);
            Assert.Equal("job-1", ((CompanionJobParams)Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.ProcessCancel).Params!).JobId);
        }

        // Dispatch reuses the device list its route was resolved from: one read per device call, after the run's one for its frame.
        [PostgreSqlFact]
        public async Task EachDeviceCallReadsTheDeviceListOnce()
        {
            await using var rig = await NodeRigAsync();
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call,
                    new CompanionInspectResult("exited", 0, null, null, Stream("", 0), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var before = 0;
            var results = await NodeTurnAsync(rig, claim, [(ExecTool.Name, new { command = "true", node = "dev-01" }), (ExecTool.Name, new { command = "true", node = "dev-01" })],
                observe: _ => before = rig.Books.Reads);
            Assert.All(results, result => Assert.Equal("succeeded", (string)JsonNode.Parse(result.Content)!["status"]!));
            Assert.Equal(2, rig.Books.Reads - before);
        }

        [PostgreSqlTheory]
        [InlineData(120, 120_000)]
        [InlineData(7_200, 3_600_000)] // A default above the device maximum applies up to it; only a model's own request is refused.
        public async Task AForegroundCommandWithNoTimeoutFollowsTheOwnersSetting(int setting, long expectedMs)
        {
            await using var rig = await NodeRigAsync();
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call,
                    new CompanionInspectResult("exited", 0, null, null, Stream(""), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            await NodeTurnAsync(rig, claim, [(ExecTool.Name, new { command = "pwd", node = "dev-01" })],
                settings: new StaticRuntimeSettingsAccessor(100, foregroundExecTimeoutSeconds: setting));
            var start = JsonSerializer.SerializeToElement(rig.Router.Calls.Single(call => call.Method == CompanionProtocol.Methods.ProcessStart).Params);
            Assert.Equal(expectedMs, start.GetProperty("runtime_timeout_ms").GetInt64());
        }

        // Spec 15.3: the claiming run's owner decides what exists. Another owner's device is unknown by name and
        // by ID, online or not, and a hostname they share is this owner's device with no suffix to give it away.
        [PostgreSqlFact]
        public async Task ARunSeesOnlyItsOwnersNodes()
        {
            await using var rig = await NodeRigAsync();
            var other = await TestDatabase.ProvisionAsync(rig.Fixture.ConnectionString, $"node-other-{Guid.NewGuid():N}", "Other owner");
            try
            {
                var twin = await InsertDeviceAsync(rig.Fixture, "dev-01", owner: other.Id);
                var distinct = await InsertDeviceAsync(rig.Fixture, "theirs", owner: other.Id);
                rig.Router.Presences[twin] = Present(other.Id, twin, "dev-01");
                rig.Router.Presences[distinct] = Present(other.Id, distinct, "theirs");
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                Assert.Equal(rig.Fixture.UserId, claim.OwnerUserId);
                var results = await NodeTurnAsync(rig, claim, [
                    (NodeTools.DesktopViewName, new { node = distinct.ToString("D") }),
                    (NodeTools.DesktopViewName, new { node = twin.ToString("D") }),
                    (NodeTools.DesktopViewName, new { node = "theirs" })]);
                foreach (var result in results)
                {
                    var receipt = JsonNode.Parse(result.Content)!;
                    Assert.Equal(NodeErrors.NodeUnknown, (string)receipt["code"]!);
                    Assert.Equal(["harness", "dev-01"], receipt["available_nodes"]!.AsArray().Select(node => (string)node!));
                }
                Assert.Empty(rig.Router.Calls);
                await using var session = rig.Service.OpenRun(claim);
                var frame = await session.FrameContentAsync(true, true, rig.Token);
                Assert.Contains("dev-01", frame, StringComparison.Ordinal);
                Assert.DoesNotContain("theirs", frame, StringComparison.Ordinal);
                Assert.DoesNotContain("dev-01-", frame, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, other.Id);
            }
        }

        // The session's owner came from its own authentication; a run for anyone else sends it nothing.
        [PostgreSqlFact]
        public async Task ASessionAuthenticatedForAnotherOwnerReceivesNothing()
        {
            await using var rig = await NodeRigAsync();
            rig.Router.Presences[rig.Device] = Present(Guid.NewGuid(), rig.Device);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(ExecTool.Name, new { command = "pwd", node = "dev-01" })]);
            Assert.Equal(CompanionProtocol.Errors.RegistrationRemoved, (string)JsonNode.Parse(results[0].Content)!["code"]!);
            Assert.Empty(rig.Router.Calls);
        }

        // AC55: an account fence and a person's Stop Agent are each their own refusal. Neither falls back to Harness or
        // another node, and reactivating the account does not lift what the person chose on that computer.
        [PostgreSqlFact]
        public async Task AC55AFenceAndALocalStopRefuseWithNoFallbackAndReactivationKeepsTheStop()
        {
            await using var rig = await NodeRigAsync();
            var harness = new RecordingExecRuntime(rig.Workspaces);
            rig.Router.Presences[rig.Device] = Present(rig.Fixture.UserId, rig.Device, stopped: true);
            rig.Router.Fenced.Add(rig.Device);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(ExecTool.Name, new { command = "pwd", node = "dev-01" })], runtime: harness);
            var fenced = JsonNode.Parse(results[0].Content)!;
            Assert.Equal(NodeErrors.AccountDisabled, (string)fenced["code"]!);
            Assert.False((bool)fenced["retryable"]!);

            rig.Router.Fenced.Clear();
            await InsertQueuedRunAsync(rig.Fixture, "After reactivation");
            var next = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var after = await NodeTurnAsync(rig, next, [(ExecTool.Name, new { command = "pwd", node = "dev-01" })], runtime: harness);
            Assert.Equal(CompanionProtocol.Errors.DeviceStoppedByUser, (string)JsonNode.Parse(after[0].Content)!["code"]!);
            Assert.Equal(0, harness.CallCount);
            Assert.Empty(rig.Router.Calls);
        }

        // AC54: a disabled account's running device job is cancelled from its row, and its output is no longer read.
        [PostgreSqlFact]
        public async Task ADisabledAccountsRunningJobIsCancelledFromItsRow()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-disabled");
            var (supervisor, store, _) = JobRig(rig);
            var cancelled = false;
            rig.Router.OnCall = (call, _) =>
            {
                if (call.Method == CompanionProtocol.Methods.ProcessCancel) cancelled = true;
                return call.Method == CompanionProtocol.Methods.ProcessInspect
                    ? FakeDeviceRouter.Ok(call, cancelled ? Terminal("cancelled") : Terminal("running"))
                    : FakeDeviceRouter.Ok(call, new { });
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                await rig.SqlAsync("UPDATE users SET state='disabled' WHERE id=@owner");
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.True(cancelled, "the device was asked to end it");
                Assert.Equal("cancelled", finished.Status);
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        [PostgreSqlFact]
        public async Task ShellAndCwdAreRefusedOnHarnessAndDesktopToolsNeedADevice()
        {
            await using var rig = await NodeRigAsync();
            var harness = new RecordingExecRuntime(rig.Workspaces);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [
                (ExecTool.Name, new { command = "pwd", cwd = "/x" }),
                (ExecTool.Name, new { command = "pwd", node = "harness", shell = "pwsh" }),
                (NodeTools.DesktopViewName, new { }),
                (NodeTools.DesktopActName, new { node = "harness", actions = new object[] { new { op = "wait", duration_ms = 1 } } }),
                (NodeTools.DesktopViewName, new { node = "nothing-here" })], runtime: harness);
            Assert.Contains("apply only on a device", (string)JsonNode.Parse(results[0].Content)!["error"]!);
            Assert.Contains("apply only on a device", (string)JsonNode.Parse(results[1].Content)!["error"]!);
            Assert.Equal(NodeErrors.NodeRequired, (string)JsonNode.Parse(results[2].Content)!["code"]!);
            Assert.Equal(NodeErrors.NodeRequired, (string)JsonNode.Parse(results[3].Content)!["code"]!);
            Assert.Equal(NodeErrors.NodeUnknown, (string)JsonNode.Parse(results[4].Content)!["code"]!);
            Assert.Equal(0, harness.CallCount);
            Assert.Empty(rig.Router.Calls);
        }

        [PostgreSqlFact]
        public async Task DenyRulesCoverToolsEverywhereAndShellAndPathsOnlyOnHarness()
        {
            await using var rig = await NodeRigAsync();
            var store = new DenyRuleStore(PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused"));
            var policy = DenyRulePolicy(rig.Fixture);
            await rig.SqlAsync("""
                INSERT INTO deny_rules(id,owner_user_id,scope,agent_id,kind,effect,pattern,access,note,position)
                VALUES (gen_random_uuid(),@owner,'agent',@agent,'shell','deny','rm *',NULL,'',100),
                       (gen_random_uuid(),@owner,'agent',@agent,'path','deny','secrets/**','read','',101),
                       (gen_random_uuid(),@owner,'agent',@agent,'tool','deny','file_search',NULL,'',102);
                """);
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job", null)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, new CompanionInspectResult("exited", 0, null, null, Stream(""), Stream(""), "2026-11-02T18:00:00Z", null)),
                CompanionProtocol.Methods.FileStat => FakeDeviceRouter.Ok(call, new CompanionStatResult("/home/me/secrets/a", "file", 1, null, null)),
                CompanionProtocol.Methods.FileRead => FakeDeviceRouter.Ok(call, new CompanionReadResult("/home/me/secrets/a", Convert.ToBase64String("x"u8), 0, 1, new string('0', 64))),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var harness = new RecordingExecRuntime(rig.Workspaces);
            // The device's own protections still ask before a delete outside its approved folders, so this one is inside them:
            // what is shown is that no shell deny rule reaches it.
            await HelloAsync(rig);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [
                (ExecTool.Name, new { command = "rm -rf build", node = "dev-01", cwd = "/home/me/Harness" }),
                (ExecTool.Name, new { command = "rm -rf build" }),
                (FileTools.ReadName, new { path = "secrets/a", node = "dev-01" }),
                (FileTools.ReadName, new { path = "secrets/a" }),
                (FileTools.SearchName, new { query = "x", node = "dev-01" })], policy: policy, runtime: harness);
            Assert.True(results[0].Success);
            Assert.Equal("dev-01", (string)JsonNode.Parse(results[0].Content)!["node"]!);
            Assert.Equal("refused", (string)JsonNode.Parse(results[1].Content)!["status"]!);
            Assert.True(results[2].Success);
            Assert.Equal("refused", (string)JsonNode.Parse(results[3].Content)!["status"]!);
            // A tool rule covers every node, and the receipt names the node.
            var tool = JsonNode.Parse(results[4].Content)!;
            Assert.Equal("refused", (string)tool["status"]!);
            Assert.Equal("dev-01", (string)tool["node"]!);
            Assert.Equal(0, harness.CallCount);
        }

        [PostgreSqlFact]
        public async Task FileEditIsAHashCheckedReadAndWriteAndAConflictingWriterIsNotOverwritten()
        {
            await using var rig = await NodeRigAsync();
            var digest = new string('a', 64);
            object? written = null;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.FileStat => FakeDeviceRouter.Ok(call, new CompanionStatResult("/home/me/a.txt", "file", 6, null, digest)),
                CompanionProtocol.Methods.FileRead => FakeDeviceRouter.Ok(call, new CompanionReadResult("/home/me/a.txt", Convert.ToBase64String("hello\n"u8), 0, 6, digest)),
                CompanionProtocol.Methods.FileWrite => Write(call),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            CompanionCallOutcome Write(CompanionCall call)
            {
                written = call.Params;
                return FakeDeviceRouter.Ok(call, new CompanionWriteResult("/home/me/a.txt", 5, new string('b', 64)));
            }
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [
                (FileTools.EditName, new { path = "a.txt", old_text = "hello", new_text = "bye", node = "dev-01" }),
                (FileTools.CreateName, new { path = "new.txt", content = "n", node = "dev-01" })]);
            Assert.True(results[0].Success, results[0].Content);
            var edit = JsonNode.Parse(results[0].Content)!;
            Assert.Equal("/home/me/a.txt", (string)edit["path"]!);
            Assert.Equal("dev-01", (string)edit["node"]!);
            var writes = rig.Router.Calls.Where(call => call.Method == CompanionProtocol.Methods.FileWrite).Select(call => (CompanionWriteParams)JsonSerializer.Deserialize<CompanionWriteParams>(
                JsonSerializer.SerializeToElement(call.Params).GetRawText())!).ToArray();
            Assert.Equal(digest, writes[0].ExpectedSha256);
            Assert.Equal("bye\n", Encoding.UTF8.GetString(Convert.FromBase64String(writes[0].DataB64)));
            Assert.True(writes[1].CreateOnly);
            Assert.Equal("/home/me/new.txt", writes[1].Path);

            await InsertQueuedRunAsync(rig.Fixture, "Conflict");
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.FileStat => FakeDeviceRouter.Ok(call, new CompanionStatResult("/home/me/a.txt", "file", 6, null, digest)),
                CompanionProtocol.Methods.FileRead => FakeDeviceRouter.Ok(call, new CompanionReadResult("/home/me/a.txt", Convert.ToBase64String("hello\n"u8), 0, 6, digest)),
                CompanionProtocol.Methods.FileWrite => new(call.CallId!.Value, "error", null, new(CompanionProtocol.Errors.FileChanged, "It changed.", false, false), true),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var conflict = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!,
                [(FileTools.EditName, new { path = "a.txt", old_text = "hello", new_text = "bye", node = "dev-01" })]);
            Assert.False(conflict[0].Success);
            Assert.Equal(CompanionProtocol.Errors.FileChanged, (string)JsonNode.Parse(conflict[0].Content)!["code"]!);
        }

        [PostgreSqlFact]
        public async Task DesktopViewStoresTheFrameSuppliesItLiveAndReleasesTheDesktopWithTheRun()
        {
            await using var rig = await NodeRigAsync();
            var png = TinyPng();
            ScriptDesktop(rig, png);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [
                (NodeTools.DesktopViewName, new { node = "dev-01" }),
                (NodeTools.DesktopActName, new { node = "dev-01", frame_id = "frame-1", actions = new object[] { new { op = "click", x = 1, y = 1 } } })]);
            Assert.True(results[0].Success, results[0].Content);
            var view = JsonNode.Parse(results[0].Content)!;
            Assert.Equal("visual_input", (string)view["status"]!);
            Assert.Equal("frame-1", (string)view["frame_id"]!);
            Assert.True((bool)view["model_can_see"]!);
            Assert.Contains("untrusted", (string)view["note"]!);
            Assert.NotNull(results[0].Image);
            var path = (string)view["workspace_path"]!;
            Assert.StartsWith(".harness/device-output/", path);
            Assert.Equal(png, await File.ReadAllBytesAsync(Path.Combine(rig.WorkspaceOf, path), rig.Token));
            Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM tool_media_previews p JOIN tool_executions t ON t.id=p.tool_execution_id WHERE t.conversation_id=@conversation"));
            Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM companion_device_outputs WHERE conversation_id=@conversation"));
            // Bounds fit the model; one owner across the loop; the action references the frame.
            var capture = JsonSerializer.SerializeToElement(rig.Router.Calls.First(call => call.Method == CompanionProtocol.Methods.DesktopCapture).Params);
            Assert.Equal(MediaLimits.DefaultBytes, capture.GetProperty("max_bytes").GetInt64());
            Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.DesktopAcquire);
            Assert.Equal("frame-1", JsonSerializer.SerializeToElement(rig.Router.Calls.First(call => call.Method == CompanionProtocol.Methods.DesktopPerform).Params).GetProperty("frame_id").GetString());
            Assert.Contains("does not prove", (string)JsonNode.Parse(results[1].Content)!["reminder"]!);
            Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.DesktopRelease);
            // Origin is display data supplied by Harness.
            var acquire = rig.Router.Calls.First(call => call.Method == CompanionProtocol.Methods.DesktopAcquire);
            Assert.Equal("Worker", acquire.Origin!.Agent);
        }

        [PostgreSqlFact]
        public async Task TheFrameAfterAnActionShowsTheDisplayThatWasActedOn()
        {
            await using var rig = await NodeRigAsync();
            var frames = ScriptScreens(rig, _ => (1, 1));
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.DesktopActName, new { node = "dev-01", capture_after = true, actions = new object[] { new { op = "wait", duration_ms = 1 } } }),
                (NodeTools.DesktopViewName, new { node = "dev-01", display = "second" }),
                (NodeTools.DesktopActName, new { node = "dev-01", frame_id = "frame-2", capture_after = true, actions = new object[] { new { op = "click", x = 0, y = 0 } } }),
                (NodeTools.DesktopActName, new { node = "dev-01", capture_after = true, actions = new object[] { new { op = "key_chord", keys = new[] { "ENTER" } } } }),
                (NodeTools.DesktopActName, new { node = "dev-01", frame_id = "frame-1", capture_after = true, actions = new object[] { new { op = "click", x = 0, y = 0 } } })]);
            Assert.All(results, result => Assert.True(result.Success, result.Content));
            Assert.Equal(["first", "second", "second", "second", "first"], results.Select(result => (string)JsonNode.Parse(result.Content)!["display_id"]!));
            Assert.Equal(5, frames.Count);
        }

        // A provider shrinks a larger picture before the model sees it, and the places the model then names are in the smaller one.
        [PostgreSqlFact]
        public async Task AScreenIsCapturedAtTheSizeItsModelSees()
        {
            await using var rig = await NodeRigAsync();
            var frames = ScriptScreens(rig, capture => capture.CropWidth is { } width ? (width * 2, capture.CropHeight!.Value * 2)
                : capture.DisplayId == "second" ? (1080, 1920) : (1920, 1080));
            var act = new object[] { new { op = "wait", duration_ms = 1 } };
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.DesktopActName, new { node = "dev-01", capture_after = true, actions = act }),
                (NodeTools.DesktopViewName, new { node = "dev-01" }),
                (NodeTools.DesktopActName, new { node = "dev-01", capture_after = true, actions = act }),
                (NodeTools.DesktopViewName, new { node = "dev-01", display = "second" }),
                (NodeTools.DesktopViewName, new { node = "dev-01", crop = new { x = 0, y = 0, width = 960, height = 540 } }),
                (NodeTools.DesktopViewName, new { node = "dev-01" })], pixels: ClaudeCodeProtocol.ImagePixels("claude-haiku-4-5"));
            Assert.Equal([(1456, 819), (1456, 819), (1456, 819), (819, 1456), (1456, 819), (1456, 819)], results.Select(result =>
                ((int)JsonNode.Parse(result.Content)!["width"]!, (int)JsonNode.Parse(result.Content)!["height"]!)));
            // Only the first look at each screen is taken twice, and its first frame does not stay on the device.
            Assert.Equal(8, frames.Count);
            Assert.Equal(["artifact-1", "artifact-5"], rig.Router.Calls.Where(call => call.Method == CompanionProtocol.Methods.ArtifactDelete)
                .Select(call => ((CompanionArtifactDeleteParams)call.Params!).ArtifactId).Where(artifact => artifact is "artifact-1" or "artifact-5"));

            // Where the whole screen reaches the model as it is, it is taken once and not made smaller.
            await InsertQueuedRunAsync(rig.Fixture, "Again");
            var whole = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!,
                [(NodeTools.DesktopViewName, new { node = "dev-01" })], pixels: ClaudeCodeProtocol.ImagePixels("claude-opus-5-5"));
            Assert.Equal((1920, 9), ((int)JsonNode.Parse(whole[0].Content)!["width"]!, frames.Count));
        }

        [PostgreSqlFact]
        public async Task AModelThatCannotSeeGetsNoPixelsAndIsToldSo()
        {
            await using var rig = await NodeRigAsync();
            ScriptDesktop(rig, TinyPng());
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!,
                [(NodeTools.DesktopViewName, new { node = "dev-01" })], images: false, videos: false);
            var view = JsonNode.Parse(results[0].Content)!;
            Assert.Equal("saved_not_visible", (string)view["status"]!);
            Assert.False((bool)view["model_can_see"]!);
            Assert.Equal(NodeErrors.ModelLacksModality, (string)view["code"]!);
            Assert.Null(results[0].Image);
            Assert.True(File.Exists(Path.Combine(rig.WorkspaceOf, (string)view["workspace_path"]!)));
        }

        // A capture or recording the model is not shown is saved without being read back into server memory, so it needs no
        // media lease: a full media budget does not refuse it.
        [PostgreSqlFact]
        public async Task ACaptureOrRecordingTheModelCannotSeeIsSavedWithoutAMediaLease()
        {
            var full = new MediaMemoryGate(1024, maximumWaiters: 0);
            using var held = await full.AcquireAsync(1024, TimeSpan.FromSeconds(5), CancellationToken.None);
            await using var rig = await NodeRigAsync(memory: full);
            ScriptDesktop(rig, TinyPng());
            var view = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!,
                [(NodeTools.DesktopViewName, new { node = "dev-01" })], images: false, videos: false);
            var receipt = JsonNode.Parse(view[0].Content)!;
            Assert.Equal("saved_not_visible", (string)receipt["status"]!);
            Assert.True(File.Exists(Path.Combine(rig.WorkspaceOf, (string)receipt["workspace_path"]!)));
            Assert.Equal(1024, full.HeldBytes);
        }

        [PostgreSqlFact]
        public async Task ARecordingTheModelCannotSeeIsSavedWithoutAMediaLease()
        {
            var full = new MediaMemoryGate(1024, maximumWaiters: 0);
            using var held = await full.AcquireAsync(1024, TimeSpan.FromSeconds(5), CancellationToken.None);
            await using var rig = await NodeRigAsync(memory: full);
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.DesktopAcquire => FakeDeviceRouter.Ok(call, new CompanionAcquireResult("desktop-1", 120)),
                CompanionProtocol.Methods.RecordingStart => FakeDeviceRouter.Ok(call, new CompanionRecordingStartResult("rec-1")),
                CompanionProtocol.Methods.RecordingStop => FakeDeviceRouter.Ok(call, new CompanionRecordingResult("rec-1", "complete", "artifact-1", 4, 3, 64, 64, "video/mp4", null, null)),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            rig.Router.OnDownload = async (_, destination) =>
            {
                await destination.WriteAsync(new byte[] { 0, 0, 0, 0 });
                return new(new(Guid.NewGuid(), "ok", null, null, true), null, 4);
            };
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.DesktopRecordName, new { node = "dev-01", action = "start", seconds = 10 }),
                (NodeTools.DesktopRecordName, new { node = "dev-01", action = "stop", recording_id = "rec-1" })], videos: false);
            var stop = JsonNode.Parse(results[1].Content)!;
            Assert.False((bool)stop["model_can_see"]!, results[1].Content);
            Assert.True(File.Exists(Path.Combine(rig.WorkspaceOf, (string)stop["workspace_path"]!)));
            Assert.Equal(1024, full.HeldBytes);
        }

        [PostgreSqlFact]
        public async Task ABusyDesktopIsRetryableAndNamesItsHolderWithoutQueueing()
        {
            await using var rig = await NodeRigAsync();
            ScriptDesktop(rig, TinyPng(), busyConversation: "Fix the build");
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [(NodeTools.DesktopViewName, new { node = "dev-01" })]);
            var receipt = JsonNode.Parse(results[0].Content)!;
            Assert.Equal(CompanionProtocol.Errors.DesktopBusy, (string)receipt["code"]!);
            Assert.True((bool)receipt["retryable"]!);
            Assert.Contains("Fix the build", (string)receipt["error"]!);
            Assert.False((bool)receipt["executed"]!);
            Assert.DoesNotContain(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.DesktopCapture);
        }

        [PostgreSqlFact]
        public async Task OverLimitTextAndPartialBatchesAreStatedExactly()
        {
            await using var rig = await NodeRigAsync();
            ScriptDesktop(rig, TinyPng());
            var original = rig.Router.OnCall;
            rig.Router.OnCall = (call, token) => call.Method == CompanionProtocol.Methods.DesktopPerform
                ? FakeDeviceRouter.Ok(call, new CompanionPerformResult(2, 2, new(CompanionProtocol.Errors.DisplayChanged, "The layout changed.", false, false), ["n"], null))
                : original(call, token);
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.DesktopActName, new { node = "dev-01", actions = new object[] { new { op = "text", text = new string('x', 61_441) } } }),
                (NodeTools.DesktopActName, new { node = "dev-01", actions = new object[] { new { op = "wait", duration_ms = 1 } } })]);
            var over = JsonNode.Parse(results[0].Content)!;
            Assert.Equal(CompanionProtocol.Errors.RequestTooLarge, (string)over["code"]!);
            Assert.Contains("61440", (string)over["error"]!);
            var partial = JsonNode.Parse(results[1].Content)!;
            Assert.Equal(CompanionProtocol.Errors.DisplayChanged, (string)partial["code"]!);
            Assert.Equal(2, (int)partial["partial"]!["completed"]!);
            Assert.Equal(2, (int)partial["partial"]!["failed_index"]!);
            Assert.Equal("unknown", (string)partial["executed"]!); // The first actions did run.
            Assert.DoesNotContain(":null", results[1].Content);
            Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.DesktopPerform);
        }

        [PostgreSqlFact]
        public async Task ARecordingWhoseDesktopLeaseWasLostAcquiresItOnceMore()
        {
            await using var rig = await NodeRigAsync();
            var acquired = 0;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.DesktopAcquire => FakeDeviceRouter.Ok(call, new CompanionAcquireResult($"desktop-{++acquired}", 120)),
                CompanionProtocol.Methods.RecordingStart => JsonSerializer.SerializeToElement(call.Params).GetProperty("desktop_session_id").GetString() == "desktop-1"
                    ? new(call.CallId ?? Guid.NewGuid(), "error", null, new(CompanionProtocol.Errors.DesktopSessionInvalid, "ended", false, true), true)
                    : FakeDeviceRouter.Ok(call, new CompanionRecordingStartResult("rec-1")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(NodeTools.DesktopRecordName, new { node = "dev-01", action = "start", seconds = 5 })]);
            Assert.True(results[0].Success, results[0].Content);
            Assert.Equal("rec-1", (string)JsonNode.Parse(results[0].Content)!["recording_id"]!);
            Assert.Equal(2, acquired);
        }

        [PostgreSqlFact]
        public async Task ARecordingIsCappedByTheModelAndAModelWithNoVideoPathGetsAClearReceipt()
        {
            await using var rig = await NodeRigAsync();
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.DesktopAcquire => FakeDeviceRouter.Ok(call, new CompanionAcquireResult("desktop-1", 120)),
                CompanionProtocol.Methods.RecordingStart => FakeDeviceRouter.Ok(call, new CompanionRecordingStartResult("rec-1")),
                CompanionProtocol.Methods.RecordingStop => FakeDeviceRouter.Ok(call, new CompanionRecordingResult("rec-1", "capped", "artifact-1", 4, 3, 64, 64, "video/mp4", null, null)),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            rig.Router.OnDownload = async (_, destination) =>
            {
                await destination.WriteAsync(new byte[] { 0, 0, 0, 0 });
                return new(new(Guid.NewGuid(), "ok", null, null, true), null, 4);
            };
            // No video path: the default cap, a saved file, no frames, and a clear receipt (A66).
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.DesktopRecordName, new { node = "dev-01", action = "start", seconds = 10 }),
                (NodeTools.DesktopRecordName, new { node = "dev-01", action = "stop", recording_id = "rec-1" })], videos: false);
            Assert.Contains("cannot see video", (string)JsonNode.Parse(results[0].Content)!["note"]!);
            var start = JsonSerializer.SerializeToElement(rig.Router.Calls.First(call => call.Method == CompanionProtocol.Methods.RecordingStart).Params);
            Assert.Equal(MediaLimits.DefaultBytes, start.GetProperty("byte_cap").GetInt64());
            var stop = JsonNode.Parse(results[1].Content)!;
            Assert.Equal("capped", (string)stop["status"]!);
            Assert.False((bool)stop["model_can_see"]!);
            Assert.Contains("attach_file", (string)stop["warning"]!);
            Assert.Contains("byte cap", (string)stop["note"]!);
            // The device reported no digest and no reason: the receipt leaves them out instead of stating nulls.
            Assert.DoesNotContain(":null", results[1].Content);
            Assert.Null(results[1].Video);
            Assert.True(File.Exists(Path.Combine(rig.WorkspaceOf, (string)stop["workspace_path"]!)));
        }

        // inspect and stop describe one recording alike: running, ended on the device, and saved here.
        [PostgreSqlFact]
        public async Task InspectingARecordingSaysWhatIsLeftToDoAndWhereItWasSaved()
        {
            await using var rig = await NodeRigAsync();
            var inspected = 0;
            var ended = new CompanionRecordingResult("rec-1", "complete", "artifact-1", 4, 3, 1920, 1080, "video/mp4", null, null);
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.DesktopAcquire => FakeDeviceRouter.Ok(call, new CompanionAcquireResult("desktop-1", 120)),
                CompanionProtocol.Methods.RecordingStart => FakeDeviceRouter.Ok(call, new CompanionRecordingStartResult("rec-1")),
                CompanionProtocol.Methods.RecordingInspect when inspected++ == 0 => FakeDeviceRouter.Ok(call, new CompanionRecordingResult("rec-1", "recording", null, 0, 0, 0, 0, null, null, null)),
                CompanionProtocol.Methods.RecordingInspect or CompanionProtocol.Methods.RecordingStop => FakeDeviceRouter.Ok(call, ended),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var downloads = 0;
            rig.Router.OnDownload = async (_, destination) =>
            {
                Assert.Equal(1, ++downloads); // The device drops the file once it was fetched.
                await destination.WriteAsync(new byte[] { 0, 0, 0, 0 });
                return new(new(Guid.NewGuid(), "ok", null, null, true), null, 4);
            };
            object Record(string action) => new { node = "dev-01", action, recording_id = "rec-1" };
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.DesktopRecordName, new { node = "dev-01", action = "start", seconds = 10 }),
                (NodeTools.DesktopRecordName, Record("inspect")), (NodeTools.DesktopRecordName, Record("inspect")),
                (NodeTools.DesktopRecordName, Record("stop")), (NodeTools.DesktopRecordName, Record("inspect")),
                (NodeTools.DesktopRecordName, Record("stop"))], videos: false);
            Assert.All(results, result => Assert.True(result.Success, result.Content));
            var receipts = results.Select(result => JsonNode.Parse(result.Content)!.AsObject()).ToArray();
            Assert.Contains("scaled down to fit 1920x1080", (string)receipts[0]["note"]!);
            // The device's zeros for a running recording are not measurements.
            Assert.Equal(["status", "node", "recording_id"], receipts[1].Select(property => property.Key));
            Assert.Contains("action stop", (string)receipts[2]["note"]!);
            Assert.False(receipts[2].ContainsKey("workspace_path"));
            var path = (string)receipts[3]["workspace_path"]!;
            Assert.All(receipts[4..], receipt => Assert.Equal((path, 1920), ((string)receipt["workspace_path"]!, (int)receipt["width"]!)));
            // The run's end stops only a recording that is still the device's.
            Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.RecordingStop);
        }

        [Fact]
        public void ARecordingCapIsWhatTheModelsRequestCanCarry()
        {
            var ten = MediaLimits.Resolve("{\"mediaLimitBytes\":10485760}", null);
            Assert.Equal(10_485_760, NodeRunSession.RecordingByteCap(ten, supportsVideos: true));
            // No effective limit passes what one request can carry.
            var huge = MediaLimits.Resolve("{\"mediaLimitBytes\":1073741824}", null);
            Assert.Equal(huge.SendableBytes("video/mp4"), NodeRunSession.RecordingByteCap(huge, supportsVideos: true));
            Assert.True(NodeRunSession.RecordingByteCap(huge, supportsVideos: true) <= MediaLimits.ModelCeilingBytes);
            // The real run's defect: at the 25 MiB default a recording stopped at 25 MiB, the request carries about 22, and a
            // noisy screen cannot compress enough, so a recording made to fit was refused as unusable.
            var byDefault = MediaLimits.Resolve("{}", null);
            var cap = NodeRunSession.RecordingByteCap(byDefault, supportsVideos: true);
            Assert.Equal(byDefault.SendableBytes("video/mp4"), cap);
            Assert.True(cap < MediaLimits.DefaultBytes);
            Assert.True((cap + 2) / 3 * 4 + MediaLimits.DataUrlOverheadCharacters <= byDefault.EncodedBudget);
            // Not sent to a model, so only the default limit applies.
            Assert.Equal(MediaLimits.DefaultBytes, NodeRunSession.RecordingByteCap(byDefault, supportsVideos: false));
        }

        [PostgreSqlFact]
        public async Task NodeCopyMovesAFileBothWaysAndAFixedConversationOnlyToItsNode()
        {
            await using var rig = await NodeRigAsync();
            var payload = Encoding.UTF8.GetBytes("copied");
            var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.ArtifactFromPath
                ? FakeDeviceRouter.Ok(call, new CompanionArtifactInfo("artifact-1", payload.Length, digest, "text/plain", "2026-11-03T00:00:00Z"))
                : FakeDeviceRouter.Ok(call, new { });
            rig.Router.OnDownload = async (_, destination) =>
            {
                await destination.WriteAsync(payload);
                return new(new(Guid.NewGuid(), "ok", null, null, true), null, payload.Length);
            };
            (string Path, byte[] Content, string Digest, string? Expected)? uploaded = null;
            rig.Router.OnUpload = async (path, content, size, sha, expected) =>
            {
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy);
                uploaded = (path, copy.ToArray(), sha, expected);
                return new(Guid.NewGuid(), "ok", null, null, true);
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            await File.WriteAllTextAsync(Path.Combine(rig.WorkspaceOf, "local.txt"), "to device", rig.Token);
            var results = await NodeTurnAsync(rig, claim, [
                (NodeTools.CopyName, new { from_node = "dev-01", from_path = "/home/me/a.txt", to_path = "fetched/a.txt" }),
                (NodeTools.CopyName, new { from_node = "dev-01", from_path = "/home/me/a.txt", to_path = "fetched/a.txt" }),
                (NodeTools.CopyName, new { from_path = "local.txt", from_node = "harness", to_node = "dev-01", to_path = "copy.txt" }),
                (NodeTools.CopyName, new { from_path = "a", to_path = "b" })]);
            Assert.True(results[0].Success, results[0].Content);
            Assert.Equal("copied", await File.ReadAllTextAsync(Path.Combine(rig.WorkspaceOf, "fetched/a.txt"), rig.Token));
            Assert.Equal(digest, (string)JsonNode.Parse(results[0].Content)!["sha256"]!);
            Assert.DoesNotContain(":null", results[0].Content);
            // An existing destination is replaced only against its digest.
            Assert.False(results[1].Success);
            Assert.Contains("already exists", (string)JsonNode.Parse(results[1].Content)!["error"]!);
            Assert.True(results[2].Success, results[2].Content);
            Assert.Equal("/home/me/copy.txt", uploaded!.Value.Path);
            Assert.Equal("to device", Encoding.UTF8.GetString(uploaded.Value.Content));
            // Both sides resolved to Harness: this conversation's default is Harness, and to_node defaults too.
            Assert.Contains("two different nodes", (string)JsonNode.Parse(results[3].Content)!["error"]!);
            // Artifacts do not linger on the device.
            Assert.Equal(2, rig.Router.Calls.Count(call => call.Method == CompanionProtocol.Methods.ArtifactDelete));

            // Fixed to the device: Harness is allowed as the other side, and only that.
            var other = await InsertDeviceAsync(rig.Fixture, "win-01");
            var account = Guid.NewGuid();
            await rig.SqlAsync("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Node account','cloak','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,node_id)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room',@device);
                """, ("account", account));
            await InsertQueuedRunAsync(rig.Fixture, "Fixed");
            var fixedResults = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.CopyName, new { from_path = "/home/me/a.txt", to_path = "fixed.txt" }),
                (NodeTools.CopyName, new { from_path = "/home/me/a.txt", to_node = "win-01", to_path = "x" })]);
            Assert.True(fixedResults[0].Success, fixedResults[0].Content);
            Assert.Equal(NodeErrors.NodeNotPermitted, (string)JsonNode.Parse(fixedResults[1].Content)!["code"]!);
            Assert.DoesNotContain("win-01", JsonNode.Parse(fixedResults[1].Content)!["available_nodes"]!.ToJsonString());
        }

        [PostgreSqlFact]
        public async Task TheNodeNoticeIsAFrameAtTheRunsInputAndChangesOnlyWithTheList()
        {
            await using var rig = await NodeRigAsync();
            HarnessTurnRequest? first = null;
            await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [], observe: request => first = request);
            var input = first!.Messages.Last(message => message.Kind == HarnessMessageKind.User).Content!;
            Assert.Contains(NodeFrames.BlockOpen, input);
            Assert.Contains("- dev-01: online, linux, shells bash, desktop ready", input);
            Assert.Contains("Tools run on harness by default.", input);
            Assert.DoesNotContain("dev-01", first.Messages.First(message => message.Kind == HarnessMessageKind.Instruction).Content);
            Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM node_frames f JOIN runs r ON r.id=f.run_id WHERE r.conversation_id=@conversation"));

            // The same list is not sent again in this window, but a change is (A62).
            await InsertQueuedRunAsync(rig.Fixture, "Same list");
            await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, []);
            Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM node_frames f JOIN runs r ON r.id=f.run_id WHERE r.conversation_id=@conversation"));
            rig.Router.Presences.Clear();
            await InsertQueuedRunAsync(rig.Fixture, "Offline now");
            HarnessTurnRequest? offline = null;
            await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [], observe: request => offline = request);
            Assert.Contains("- dev-01: offline", offline!.Messages.Last(message => message.Kind == HarnessMessageKind.User).Content);
            Assert.Equal(2L, await rig.ScalarAsync<long>("SELECT count(*) FROM node_frames f JOIN runs r ON r.id=f.run_id WHERE r.conversation_id=@conversation"));
        }

        [PostgreSqlFact]
        public async Task ABackgroundDeviceJobIsAnExecJobWithItsOutputStatusAndWake()
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            var service = WithJobs(rig, supervisor);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var read = 0L;
            rig.Router.OnCall = (call, _) =>
            {
                switch (call.Method)
                {
                    case CompanionProtocol.Methods.ProcessStart:
                        return FakeDeviceRouter.Ok(call, new CompanionStartResult("job-9", 1));
                    case CompanionProtocol.Methods.ProcessInspect:
                        if (read == 0)
                        {
                            read = 5;
                            return FakeDeviceRouter.Ok(call, new CompanionInspectResult("running", null, null, null, Stream("hello"), Stream(""), "2026-11-02T18:00:00Z", null));
                        }
                        return FakeDeviceRouter.Ok(call, release.Task.IsCompleted
                            ? new CompanionInspectResult("exited", 4, null, "boom", Stream("", 5), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")
                            : new CompanionInspectResult("running", null, null, null, Stream("", 5), Stream(""), "2026-11-02T18:00:00Z", null));
                    default:
                        return FakeDeviceRouter.Ok(call, new { });
                }
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                var results = new List<HarnessToolResult>();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    results.Add(await request.OrderedToolCallback!(new(new("bg", ExecTool.Name, JsonSerializer.Serialize(new { command = "make", node = "dev-01", background = true, steer_on_complete = true })), []), token));
                    return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                    execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                var receipt = JsonNode.Parse(results[0].Content)!;
                Assert.Equal("running", (string)receipt["status"]!);
                Assert.Equal("dev-01", (string)receipt["node"]!);
                var jobId = (Guid)receipt["job_id"]!;
                Assert.Equal("job-9", await rig.ScalarAsync<string>("SELECT device_job_id FROM exec_jobs WHERE id=@id", ("id", jobId)));
                // No sidecar slot: it occupies none of the sidecar's capacity.
                var capacity = await store.ReadCapacityAsync(rig.Fixture.UserId, rig.Token);
                Assert.Equal((0L, 0L), (capacity.FiniteRunning, capacity.FiniteOccupied));

                // exec_status reads the row and logs as usual.
                await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, jobId, rig.Token),
                    read => JsonSerializer.SerializeToNode(read.Payload)!["stdout_tail"]!.GetValue<string>() == "hello", "stdout tail");
                release.SetResult();
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, jobId, rig.Token),
                    read => read.ObservedTerminal, "terminal job");
                Assert.Equal("failed", finished.Status);
                var payload = JsonSerializer.SerializeToNode(finished.Payload)!;
                Assert.Equal(4, (int)payload["exit_code"]!);
                Assert.True((bool)payload["steer_on_complete"]!);
                Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", jobId)));
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        [PostgreSqlFact]
        public async Task ABackgroundJobWhoseDeviceDisconnectsReportsPartialOutputAndNothingIsRepeated()
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            var service = WithJobs(rig, supervisor);
            var lost = false;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 1)),
                CompanionProtocol.Methods.ProcessInspect when !lost => Part(call),
                CompanionProtocol.Methods.ProcessInspect => new(Guid.NewGuid(), "error", null, new(NodeErrors.DeviceOffline, "gone", false, true), false),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            CompanionCallOutcome Part(CompanionCall call)
            {
                lost = true;
                return FakeDeviceRouter.Ok(call, new CompanionInspectResult("running", null, null, null, Stream("partial"), Stream(""), "2026-11-02T18:00:00Z", null));
            }
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                var results = new List<HarnessToolResult>();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    results.Add(await request.OrderedToolCallback!(new(new("bg", ExecTool.Name, JsonSerializer.Serialize(new { command = "make", node = "dev-01", background = true })), []), token));
                    return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                    execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                var jobId = (Guid)JsonNode.Parse(results[0].Content)!["job_id"]!;
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, jobId, rig.Token),
                    read => read.ObservedTerminal, "interrupted job");
                Assert.Equal("interrupted", finished.Status);
                var payload = JsonSerializer.SerializeToNode(finished.Payload)!;
                Assert.Equal("partial", (string)payload["stdout_tail"]!);
                Assert.Contains("outcome is unknown", (string)payload["error"]!);
                Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", jobId)));
                Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.ProcessStart);
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        [PostgreSqlFact]
        public async Task CancellingADeviceJobAsksTheDeviceAndStaysCancelled()
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            var service = WithJobs(rig, supervisor);
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 1)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, new CompanionInspectResult(
                    rig.Router.Calls.Any(item => item.Method == CompanionProtocol.Methods.ProcessCancel) ? "cancelled" : "running", null, null, null, Stream(""), Stream(""), "2026-11-02T18:00:00Z", null)),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                var results = new List<HarnessToolResult>();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    results.Add(await request.OrderedToolCallback!(new(new("bg", ExecTool.Name, JsonSerializer.Serialize(new { command = "sleep 1000", node = "dev-01", background = true })), []), token));
                    return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                    execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                var jobId = (Guid)JsonNode.Parse(results[0].Content)!["job_id"]!;
                await EventuallyAsync(() => Task.FromResult(rig.Router.Calls.Count(call => call.Method == CompanionProtocol.Methods.ProcessInspect)), count => count > 0, "following");
                var cancel = await store.CancelAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, jobId, rig.Token);
                Assert.True(cancel.Cancelled);
                await EventuallyAsync(() => Task.FromResult(rig.Router.Calls.Any(call => call.Method == CompanionProtocol.Methods.ProcessCancel)), sent => sent, "process.cancel");
                await EventuallyAsync(() => rig.ScalarAsync<bool>("SELECT output_drained IS TRUE FROM exec_jobs WHERE id=@id", ("id", jobId)), drained => drained, "completion");
                Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", jobId)));
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // A start without an answer leaves the turn to go on: it has nothing to wait for, and its reply is a reply.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACommandOnADeviceEndsTheTurnOnlyOnceItHasStarted(bool starts)
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            var service = WithJobs(rig, supervisor);
            var release = new TaskCompletionSource();
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => starts ? FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 1))
                    : new(call.CallId ?? Guid.NewGuid(), "unknown", null, new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown, "no answer", true, false), true),
                CompanionProtocol.Methods.CallInspect => FakeDeviceRouter.Ok(call, new CompanionCallInspectResult("unknown", null, null, null, null)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, release.Task.IsCompleted
                    ? new CompanionInspectResult("exited", 0, null, null, ((CompanionInspectParams)call.Params!).StdoutOffset == 0 ? Stream("built") : Stream("", 5), Stream(""),
                        "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")
                    : new CompanionInspectResult("running", null, null, null, Stream(""), Stream(""), "2026-11-02T18:00:00Z", null)),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                var results = new List<HarnessToolResult>();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    results.Add(await request.OrderedToolCallback!(new(new("bg", ExecTool.Name, JsonSerializer.Serialize(new { command = "make", node = "dev-01", background = true, @yield = true })), []), token));
                    return new("t", "t", "The device did not answer.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                    execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));

                Assert.Equal(starts, results[0].Success);
                Assert.Equal(starts ? "Paused until a command ends. Harness will wake this conversation then." : "The device did not answer.",
                    await rig.ScalarAsync<string>("SELECT content FROM messages WHERE run_id=@run AND role='assistant' ORDER BY run_sequence DESC LIMIT 1", ("run", claim.Id)));
                Assert.Equal(starts, await rig.ScalarAsync<bool>("SELECT moved AND yielded FROM exec_jobs WHERE originating_run_id=@run", ("run", claim.Id)));
                if (!starts) return;
                release.SetResult();
                // The notice is the result, as for a command that was moved.
                Assert.Contains("\nbuilt\n", await EventuallyAsync(() => rig.ScalarAsync<string>(
                    "SELECT COALESCE((SELECT content FROM conversation_wakes WHERE kind='exec_job' AND conversation_id=@conversation), '')", ("conversation", rig.Fixture.ConversationId)),
                    notice => notice!.Length > 0, "notice"), StringComparison.Ordinal);
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // A43 and 12.3: a server or proxy replacement ends the connection, so the device has cancelled the job. The row is not the
        // sidecar's to interrupt blindly: the next lifetime reads how the job really ended, with its output, and reports it interrupted.
        [PostgreSqlFact]
        public async Task AfterAServerRestartADeviceJobIsReadFromTheDeviceAndReportedInterrupted()
        {
            await using var rig = await NodeRigAsync();
            _ = rig.WorkspaceOf;
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var tool = Guid.NewGuid();
            await rig.SqlAsync("""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,requested_at,completed_at,exit_code)
                SELECT @tool,@owner,@agent,@conversation,@run,1,1,'bg',gen_random_uuid(),'exec','{}','exec','succeeded',now,now,0 FROM (SELECT clock_timestamp() AS now) t;
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,status,started_at,process_settled_at,device_id,device_job_id,stdout_path,stderr_path)
                VALUES(@job,@owner,@agent,@conversation,@run,@tool,'make','running',clock_timestamp(),clock_timestamp(),@device,'job-1',
                    '.harness/exec-jobs/' || @conversation::text || '/' || @tool::text || '/stdout.log', '.harness/exec-jobs/' || @conversation::text || '/' || @tool::text || '/stderr.log');
                """, ("tool", tool), ("run", claim.Id), ("job", tool));
            var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
            var worker = new ExecJobWorker(configuration, new ExecutionRootResolver(rig.Workspaces, NoCodingRootSource.Instance), new ExecJobWakeSignal(), new ExecJobCancellationCoordinator(),
                new DatabaseInitializationReadiness(), new AssistantDeltaBroadcaster(), new TestOwnerRuntimes(new RecordingExecRuntime(rig.Workspaces)), NullLogger<ExecJobWorker>.Instance);
            await worker.ReconcileAtServerStartAsync(rig.Token);
            Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", tool)));

            var (supervisor, store, _) = JobRig(rig);
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.ProcessInspect
                ? FakeDeviceRouter.Ok(call, new CompanionInspectResult("cancelled", null, 15, "The connection to Harness was lost.", Stream(((CompanionInspectParams)call.Params!).StdoutOffset == 0 ? "partial" : "", ((CompanionInspectParams)call.Params!).StdoutOffset ?? 0), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z"))
                : FakeDeviceRouter.Ok(call, new { });
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, tool, rig.Token),
                    read => read.ObservedTerminal, "terminal job");
                Assert.Equal("interrupted", finished.Status);
                var payload = JsonSerializer.SerializeToNode(finished.Payload)!;
                Assert.Equal("partial", payload["stdout_tail"]!.GetValue<string>());
                Assert.Contains("The connection to Harness was lost.", payload["error"]!.GetValue<string>(), StringComparison.Ordinal);
                Assert.Contains("No command was replayed", payload["error"]!.GetValue<string>(), StringComparison.Ordinal);
                Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", tool)));
                Assert.DoesNotContain(rig.Router.Calls, sent => sent.Method == CompanionProtocol.Methods.ProcessStart);
            }
            finally
            {
                await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        [PostgreSqlFact]
        public async Task ACrashBetweenReservationAndHandleBecomesUnknownAndIsNeverRepeated()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var orphanTool = Guid.NewGuid();
            var followedTool = Guid.NewGuid();
            var call = Guid.NewGuid();
            await rig.SqlAsync("""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,requested_at,completed_at,exit_code)
                SELECT tool.id,@owner,@agent,@conversation,@run,tool.seq,tool.seq,'bg'||tool.seq,gen_random_uuid(),'exec','{}','exec','succeeded',clock_timestamp(),clock_timestamp(),0
                FROM (VALUES (@orphan::uuid,1),(@followed::uuid,2)) AS tool(id,seq);
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,status,started_at,process_settled_at,device_id,device_job_id)
                VALUES(@orphan,@owner,@agent,@conversation,@run,@orphan,'make','running',clock_timestamp(),clock_timestamp(),@device,NULL),
                      (@followed,@owner,@agent,@conversation,@run,@followed,'make','running',clock_timestamp(),clock_timestamp(),@device,'job-1');
                INSERT INTO companion_device_calls(call_id,owner_user_id,device_id,run_id,tool_execution_id,method,request_sha256,state,admission_expires_at)
                VALUES(@call,@owner,@device,@run,@orphan,'process.start',decode(repeat('00',32),'hex'),'started',clock_timestamp()+interval '1 minute');
                """, ("orphan", orphanTool), ("followed", followedTool), ("run", claim.Id), ("call", call));
            var (supervisor, _, _) = JobRig(rig);
            await supervisor.SettleCrashWindowAsync(rig.Token);
            Assert.Equal("interrupted", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", orphanTool)));
            Assert.Contains("No command was replayed", await rig.ScalarAsync<string>("SELECT error FROM exec_jobs WHERE id=@id", ("id", orphanTool)));
            Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", followedTool)));
            Assert.Equal("unknown", await rig.ScalarAsync<string>("SELECT state FROM companion_device_calls WHERE call_id=@call", ("call", call)));
            Assert.DoesNotContain(rig.Router.Calls, sent => sent.Method == CompanionProtocol.Methods.ProcessStart);
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
        }

        // A publish's answer can be lost with its connection. Asked again when the device is back: nothing is sent twice.
        // An edited file too large for one call is published the same way as a copy.
        [PostgreSqlFact]
        public async Task AnUploadWhosePublishAnswerWasLostAsksTheDeviceInsteadOfSendingAgain()
        {
            await using var rig = await NodeRigAsync();
            await File.WriteAllTextAsync(Path.Combine(rig.WorkspaceOf, "lost.txt"), "lost answer", rig.Token);
            var large = Encoding.UTF8.GetBytes("old" + new string('n', NodeRunSession.DirectWriteBytes));
            var digest = Convert.ToHexString(SHA256.HashData(large)).ToLowerInvariant();
            var end = Guid.NewGuid();
            var uploads = 0;
            rig.Router.OnUpload = (_, _, _, _, _) =>
            {
                uploads++;
                return Task.FromResult(new CompanionCallOutcome(end, "unknown", null, new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown, "The connection ended.", true, false), true));
            };
            rig.Router.OnDownload = async (_, destination) =>
            {
                await destination.WriteAsync(large);
                return new(new(Guid.NewGuid(), "ok", null, null, true), null, large.Length);
            };
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                "call.inspect" => FakeDeviceRouter.Ok(call, new CompanionCallInspectResult("completed", "ok", JsonSerializer.SerializeToElement(new { path = "/home/me/lost.txt" }), null, null)),
                CompanionProtocol.Methods.FileStat => FakeDeviceRouter.Ok(call, new CompanionStatResult("/home/me/large.txt", "file", large.Length, null, digest)),
                CompanionProtocol.Methods.ArtifactFromPath => FakeDeviceRouter.Ok(call, new CompanionArtifactInfo("artifact-1", large.Length, digest, "text/plain", "2026-11-03T00:00:00Z")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [
                (NodeTools.CopyName, new { from_node = "harness", from_path = "lost.txt", to_node = "dev-01", to_path = "/home/me/lost.txt" }),
                (FileTools.EditName, new { path = "large.txt", old_text = "old", new_text = "new", node = "dev-01" })]);
            Assert.Equal("copied", (string)JsonNode.Parse(results[0].Content)!["status"]!);
            Assert.True(results[1].Success, results[1].Content);
            Assert.Equal(2, uploads);
        }

        // The model would otherwise read the same piece with every call.
        [PostgreSqlFact]
        public async Task ATerminalWhoseDeviceRepeatsItsOutputIsAFailedCall()
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("pty-1", 1)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, Terminal("running", "ready\n")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var results = new List<HarnessToolResult>();
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                results.Add(await request.OrderedToolCallback!(new(new("pty", ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "start", command = "bash", node = "dev-01", wait_seconds = 0 })), []), token));
                results.Add(await request.OrderedToolCallback!(new(new("pty2", ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "interact", session_id = (string)JsonNode.Parse(results[0].Content)!["session_id"]!, wait_seconds = 0 })), []), token));
                return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
            });
            await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!,
                providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                nodeTools: WithJobs(rig, supervisor), execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
            Assert.Equal("ready\n", (string)JsonNode.Parse(results[0].Content)!["output"]!);
            Assert.False(results[1].Success);
            Assert.DoesNotContain("ready", results[1].Content, StringComparison.Ordinal);
            Assert.Equal("succeeded", await RunStatusAsync(rig));
        }

        // As on Harness: one answer holds 32 KiB, and what the program left beyond that is still there to read after its end.
        [PostgreSqlTheory]
        [InlineData(0)]
        [InlineData(5)]
        public async Task ATerminalsLongOutputIsReadToItsEndAfterItsProgramEnded(int wait)
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            var output = string.Concat(Enumerable.Range(0, 5_000).Select(line => $"{line:D7}\n"));
            rig.Router.OnCall = (call, _) =>
            {
                if (call.Method == CompanionProtocol.Methods.ProcessStart) return FakeDeviceRouter.Ok(call, new CompanionStartResult("pty-1", 1));
                if (call.Method != CompanionProtocol.Methods.ProcessInspect) return FakeDeviceRouter.Ok(call, new { });
                var asked = (CompanionInspectParams)call.Params!;
                var offset = (int)asked.StdoutOffset!.Value;
                return FakeDeviceRouter.Ok(call, Terminal("exited", output.Substring(offset, Math.Min(asked.MaxBytes!.Value, output.Length - offset)), offset, exit: 0));
            };
            var results = new List<HarnessToolResult>();
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                results.Add(await request.OrderedToolCallback!(new(new("pty", ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "start", command = "report", node = "dev-01", wait_seconds = wait })), []), token));
                foreach (var id in new[] { "pty2", "pty3" })
                    results.Add(await request.OrderedToolCallback!(new(new(id, ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "interact", session_id = (string)JsonNode.Parse(results[0].Content)!["session_id"]!, wait_seconds = wait, node = "dev-01" })), []), token));
                return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
            });
            await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!,
                providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                nodeTools: WithJobs(rig, supervisor), execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
            var (first, rest) = (JsonNode.Parse(results[0].Content)!, JsonNode.Parse(results[1].Content)!);
            Assert.Equal((ExecInteractiveTool.MaxResultOutputBytes, true), (((string)first["output"]!).Length, (bool)first["has_more"]!));
            Assert.Equal(("exited", false), ((string)rest["status"]!, (bool)rest["has_more"]!));
            Assert.Equal(output, (string)first["output"]! + (string)rest["output"]!);
            Assert.Contains("session_not_found", results[2].Content, StringComparison.Ordinal);
        }

        // Spec 4.2 and 17.4: the same pair as a job, listed with its run's sessions, read by exec_status, and it ends with its run.
        [PostgreSqlFact]
        public async Task AnInteractiveDeviceSessionIsARowListedWithItsRunAndEndsWithIt()
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            var service = WithJobs(rig, supervisor);
            var cancelled = false;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("pty-1", 1)),
                CompanionProtocol.Methods.ProcessCancel => Cancel(call),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, cancelled
                    ? Terminal("cancelled", "", 6)
                    : ((CompanionInspectParams)call.Params!).StdoutOffset == 0 ? Terminal("running", "ready\n") : Terminal("running", "", 6)),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            CompanionCallOutcome Cancel(CompanionCall call)
            {
                cancelled = true;
                return FakeDeviceRouter.Ok(call, new { });
            }
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                var results = new List<HarnessToolResult>();
                var agent = rig.Fixture.AgentId;
                IReadOnlyList<InteractiveSessionSummary> listed = [];
                object? status = null;
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    results.Add(await request.OrderedToolCallback!(new(new("pty", ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "start", command = "bash", node = "dev-01", wait_seconds = 0 })), []), token));
                    var session = (Guid)JsonNode.Parse(results[0].Content)!["session_id"]!;
                    listed = await EventuallyAsync(() => DeviceTerminals.ListAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, agent, claim.Id, token),
                        items => items.Count == 1 && items[0].OutputBytes >= 0, "listed session");
                    status = (await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, token),
                        read => JsonSerializer.SerializeToNode(read.Payload)!["stdout_tail"]!.GetValue<string>() == "ready\n", "exec_status tail")).Payload;
                    results.Add(await request.OrderedToolCallback!(new(new("pty2", ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "interact", session_id = session, rows = 30, columns = 100, wait_seconds = 0 })), []), token));
                    return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                    execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                var receipt = JsonNode.Parse(results[0].Content)!;
                var id = (Guid)receipt["session_id"]!;
                Assert.Equal("dev-01", (string)receipt["node"]!);
                Assert.Equal("ready\n", (string)receipt["output"]!);
                Assert.Equal("pty-1", await rig.ScalarAsync<string>("SELECT device_job_id FROM exec_jobs WHERE id=@id", ("id", id)));
                Assert.Equal(rig.Device, await rig.ScalarAsync<Guid>("SELECT device_id FROM exec_jobs WHERE id=@id", ("id", id)));
                Assert.Equal(30, await rig.ScalarAsync<int>("SELECT pty_rows FROM exec_jobs WHERE id=@id", ("id", id)));
                Assert.Equal(100, await rig.ScalarAsync<int>("SELECT pty_columns FROM exec_jobs WHERE id=@id", ("id", id)));
                var session = Assert.Single(listed);
                Assert.Equal((id, "bash", "running", "dev-01"), (session.SessionId, session.Command, session.Status, session.NodeLabel));
                Assert.Equal("running", JsonSerializer.SerializeToNode(status)!["status"]!.GetValue<string>());

                // The run closed it, so the row settles from the device's answer, and with nobody to tell, no wake.
                Assert.True(cancelled);
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, id, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.Equal("cancelled", finished.Status);
                Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", id)));
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // Owner, 2026-11-04: no PTY left running on a device with nothing able to reach it. The state a server restart or a
        // run that could not close it leaves: a row whose run is over, with the device connected and the job still running.
        [PostgreSqlFact]
        public async Task ASessionThatOutlivedItsRunIsCancelledFromItsRow()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-orphan");
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "The server restarted.");
            var (supervisor, store, _) = JobRig(rig);
            var cancelled = false;
            rig.Router.OnCall = (call, _) =>
            {
                if (call.Method == CompanionProtocol.Methods.ProcessCancel) cancelled = true;
                return call.Method == CompanionProtocol.Methods.ProcessInspect
                    ? FakeDeviceRouter.Ok(call, cancelled ? Terminal("cancelled") : Terminal("running"))
                    : FakeDeviceRouter.Ok(call, new { });
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.True(cancelled, "the device was asked to end it");
                Assert.Equal("cancelled", finished.Status);
                Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", session)));
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // A restart ended the run and the connection together, and the device, back in time to answer, had ended the session
        // itself. Harness asked it to as well, on finding the run over, but that is not what ended it: replacement, 2026-11-04.
        [PostgreSqlFact]
        public async Task ASessionTheDeviceEndedOnLosingItsConnectionIsInterruptedEvenThoughItsRunIsOver()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-restart");
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "The server restarted.");
            var (supervisor, store, _) = JobRig(rig);
            // Its answers until Harness has asked, so the report is decided with that request made.
            var asked = false;
            rig.Router.OnCall = (call, _) =>
            {
                if (call.Method == CompanionProtocol.Methods.ProcessCancel) asked = true;
                return call.Method == CompanionProtocol.Methods.ProcessInspect
                    ? FakeDeviceRouter.Ok(call, asked ? Terminal("cancelled", reason: "The connection to Harness was lost.") : Terminal("running"))
                    : FakeDeviceRouter.Ok(call, new { });
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.True(asked);
                Assert.Equal("interrupted", finished.Status);
                Assert.Contains("The connection to Harness was lost.", JsonSerializer.SerializeToNode(finished.Payload)!["error"]!.GetValue<string>());
                Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", session)));
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        [PostgreSqlFact]
        public async Task ADatabaseOutageAsAJobEndsDoesNotTurnItsResultIntoAFailure()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-outage");
            // The first attempt to record an end fails as a restarting server's connections do. A sequence outlives the rollback.
            await rig.SqlAsync($$"""
                CREATE SEQUENCE job_end_attempts;
                GRANT USAGE ON SEQUENCE job_end_attempts TO {{TestDatabase.RuntimeRole}};
                CREATE FUNCTION fail_first_job_end() RETURNS trigger LANGUAGE plpgsql AS $fixture$
                BEGIN
                    IF NEW.status <> 'running' AND nextval('job_end_attempts') = 1 THEN
                        RAISE EXCEPTION 'Synthetic outage' USING ERRCODE='57P01';
                    END IF;
                    RETURN NEW;
                END $fixture$;
                CREATE TRIGGER fail_first_job_end BEFORE UPDATE ON exec_jobs FOR EACH ROW EXECUTE FUNCTION fail_first_job_end();
                """);
            var (supervisor, store, _) = JobRig(rig);
            rig.Router.OnCall = (call, _) => FakeDeviceRouter.Ok(call,
                call.Method == CompanionProtocol.Methods.ProcessInspect ? Terminal("exited", exit: 0) : new { });
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.Equal("succeeded", finished.Status);
                Assert.Equal(2L, await rig.ScalarAsync<long>("SELECT last_value FROM job_end_attempts"));
            }
            finally
            {
                await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
                await rig.SqlAsync("DROP TRIGGER fail_first_job_end ON exec_jobs; DROP FUNCTION fail_first_job_end(); DROP SEQUENCE job_end_attempts;");
            }
        }

        // Nothing signals a job that is still running: the watch signals only when the first one starts or the last one ends.
        [PostgreSqlFact]
        public async Task AJobWhoseFollowerEndedInAnOutageIsFollowedAgainAtTheNextPassAlthoughNothingSignals()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-follower-outage");
            var (supervisor, store, _) = JobRig(rig, wake: new() { Watched = true });
            var inspections = 0;
            rig.Router.OnCall = (call, _) => call.Method != CompanionProtocol.Methods.ProcessInspect ? FakeDeviceRouter.Ok(call, new { })
                : Interlocked.Increment(ref inspections) == 1 ? throw new TimeoutException("Synthetic outage")
                : FakeDeviceRouter.Ok(call, Terminal("exited", exit: 0));
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                // Well before the slow pass of a watched worker (BackgroundWorkWatch.FallbackInterval).
                Assert.Equal("succeeded", (await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session")).Status);
            }
            finally
            {
                await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // The close reached the device, then the server was killed before reading the answer, so nothing in memory remembers
        // asking and the first scan can still find the run running. The device's reason says it was closed.
        [PostgreSqlFact]
        public async Task ASessionClosedJustBeforeAServerCrashIsStillReportedClosed()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-crash");
            var (supervisor, store, _) = JobRig(rig);
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.ProcessInspect
                ? FakeDeviceRouter.Ok(call, Terminal("cancelled"))
                : FakeDeviceRouter.Ok(call, new { });
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.Equal("cancelled", finished.Status);
                Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", session)));
            }
            finally
            {
                await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // While the server stops, a run's own cleanup runs, and then the worker marks it failed. Neither may end a session
        // as closed: the socket is about to do it, and the next start reports it interrupted.
        [PostgreSqlFact]
        public async Task WhileTheServerStopsNothingEndsASessionAsClosed()
        {
            await using var rig = await NodeRigAsync();
            var stopping = new StoppingLifetime();
            var (supervisor, store, _) = JobRig(rig, stopping);
            var service = WithJobs(rig, supervisor);
            var cancels = 0;
            rig.Router.OnCall = (call, _) =>
            {
                if (call.Method == CompanionProtocol.Methods.ProcessCancel) Interlocked.Increment(ref cancels);
                return call.Method switch
                {
                    CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("pty-stop", 1)),
                    CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, Terminal("running")),
                    _ => FakeDeviceRouter.Ok(call, new { })
                };
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                var results = new List<HarnessToolResult>();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    results.Add(await request.OrderedToolCallback!(new(new("pty", ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "start", command = "bash", node = "dev-01", wait_seconds = 0 })), []), token));
                    stopping.StopApplication();
                    return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                    execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                var id = (Guid)JsonNode.Parse(results[0].Content)!["session_id"]!;
                // The run is over, its cleanup has run, and the scan has had its chance to see that.
                await Task.Delay(TimeSpan.FromSeconds(5));
                Assert.Equal(0, Volatile.Read(ref cancels));
                Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", id)));
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // A device that never answers again cancelled its own work on losing the connection; Harness says it does not know, once.
        [PostgreSqlFact]
        public async Task ASessionWhoseDeviceDisconnectsIsReportedWithAWakeAndItsPartialOutput()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-lost");
            var (supervisor, store, _) = JobRig(rig);
            var inspected = 0;
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.ProcessInspect
                ? inspected++ == 0
                    ? FakeDeviceRouter.Ok(call, Terminal("running", "partial"))
                    : new(call.CallId ?? Guid.NewGuid(), "error", null, new CompanionErrorBody(NodeErrors.DeviceOffline, "gone", true, false), false)
                : FakeDeviceRouter.Ok(call, new { });
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.Equal("interrupted", finished.Status);
                Assert.Equal("partial", JsonSerializer.SerializeToNode(finished.Payload)!["stdout_tail"]!.GetValue<string>());
                Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND source_id=@id", ("id", session)));
                var listed = Assert.Single(await DeviceTerminals.ListAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId,
                    rig.Fixture.AgentId, claim.Id, rig.Token));
                Assert.Equal("execution_failed", listed.Status);
            }
            finally
            {
                await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // The first 1 MiB, then it ends, as a Harness session: a browser's validator refuses a longer one.
        [PostgreSqlFact]
        public async Task ADeviceSessionEndsAtTheSameOutputLimitAsAHarnessSession()
        {
            await using var rig = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var session = await InsertSessionAsync(rig, claim.Id, "pty-loud");
            var (supervisor, store, _) = JobRig(rig);
            var offset = 0L;
            var cancelled = false;
            var chunk = new string('x', (int)CompanionProtocol.ProcessChunkBytes);
            rig.Router.OnCall = (call, _) =>
            {
                if (call.Method == CompanionProtocol.Methods.ProcessCancel) cancelled = true;
                if (call.Method != CompanionProtocol.Methods.ProcessInspect) return FakeDeviceRouter.Ok(call, new { });
                if (cancelled) return FakeDeviceRouter.Ok(call, Terminal("cancelled", "", ((CompanionInspectParams)call.Params!).StdoutOffset ?? 0));
                var answer = Terminal("running", chunk, offset);
                offset += chunk.Length;
                return FakeDeviceRouter.Ok(call, answer);
            };
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var finished = await EventuallyAsync(() => store.GetProviderPayloadReadAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, session, rig.Token),
                    read => read.ObservedTerminal, "terminal session");
                Assert.True(cancelled);
                Assert.Equal(DeviceJobSupervisor.OutputLimitStatus, finished.Status);
                Assert.Equal((long)ExecInteractiveTool.MaxSessionOutputBytes, await rig.ScalarAsync<long>("SELECT stdout_bytes FROM exec_jobs WHERE id=@id", ("id", session)));
                var listed = Assert.Single(await DeviceTerminals.ListAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId,
                    rig.Fixture.AgentId, claim.Id, rig.Token));
                Assert.Equal("output_limit_exceeded", listed.Status);
            }
            finally
            {
                await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, claim.OwnerUserId, claim.Id, "Fixture run is not executed.");
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // A start with no answer may have spawned, and a connected device would otherwise run that PTY to its limit, unreachable.
        [PostgreSqlFact]
        public async Task AStartWithNoAnswerIsAskedAboutAndWhatItStartedIsCancelled()
        {
            await using var rig = await NodeRigAsync();
            var (supervisor, store, _) = JobRig(rig);
            var service = WithJobs(rig, supervisor);
            var cancelledJob = (string?)null;
            var inspects = 0;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => new(call.CallId ?? Guid.NewGuid(), "unknown", null, new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown, "no answer", true, false), true),
                // The journal asks first and reports unknown; the second asking finds what it spawned.
                "call.inspect" => FakeDeviceRouter.Ok(call, inspects++ == 0
                    ? new CompanionCallInspectResult("unknown", null, null, null, null)
                    : new CompanionCallInspectResult("started", null, null, null, "pty-unattached")),
                CompanionProtocol.Methods.ProcessCancel => Cancelled(call),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            CompanionCallOutcome Cancelled(CompanionCall call)
            {
                cancelledJob = ((CompanionJobParams)call.Params!).JobId;
                return FakeDeviceRouter.Ok(call, new { });
            }
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = new List<HarnessToolResult>();
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                results.Add(await request.OrderedToolCallback!(new(new("pty", ExecInteractiveTool.Name, JsonSerializer.Serialize(new { action = "start", command = "bash", node = "dev-01", wait_seconds = 0 })), []), token));
                return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
            });
            await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
            Assert.Equal("pty-unattached", cancelledJob);
            Assert.Equal("unknown", (string)JsonNode.Parse(results[0].Content)!["executed"]!);
            Assert.Equal("interrupted", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE originating_run_id=@run", ("run", claim.Id)));
        }

        // What the browser's read-only terminal shows, from the log on Harness, for the frame contract it validates.
        [Fact]
        public void ATerminalFrameHoldsBackACharacterStillArriving()
        {
            var workspace = Path.Combine(Path.GetTempPath(), "harness-terminal-frame-" + Guid.NewGuid().ToString("N"));
            var conversation = Guid.NewGuid();
            var session = Guid.NewGuid();
            var relative = ExecJobStore.JobOutputPath(conversation, session, "stdout.log");
            var path = Path.Combine(workspace, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                InteractiveSessionSummary Summary(string status) => new(session, Guid.NewGuid(), Guid.NewGuid(), "bash", status, null, 0, 40, 120, DateTime.UtcNow, status == "running" ? null : DateTime.UtcNow, null);
                var bytes = Encoding.UTF8.GetBytes("héllo");
                File.WriteAllBytes(path, bytes[..2]);
                var frame = DeviceTerminals.ReadFrame(workspace, conversation, Summary("running"), relative, 0);
                InteractiveTerminalEvents.Validate(frame, session, 0, false);
                Assert.Equal(("h", 1L, 2L, true), (frame.Output, frame.NextOffset, frame.OutputBytes, frame.HasMore));

                File.WriteAllBytes(path, bytes);
                frame = DeviceTerminals.ReadFrame(workspace, conversation, Summary("running"), relative, 1);
                InteractiveTerminalEvents.Validate(frame, session, 1, false);
                Assert.Equal(("éllo", bytes.Length * 1L, false), (frame.Output, frame.NextOffset, frame.HasMore));

                // At its end, nothing more is coming: what is left is shown as it is.
                File.WriteAllBytes(path, bytes[..2]);
                frame = DeviceTerminals.ReadFrame(workspace, conversation, Summary("terminated"), relative, 1);
                InteractiveTerminalEvents.Validate(frame, session, 1, false);
                Assert.Equal((2L, false), (frame.NextOffset, frame.HasMore));

                // No log yet is an empty terminal, and a forged path reads nothing.
                File.Delete(path);
                frame = DeviceTerminals.ReadFrame(workspace, conversation, Summary("running"), relative, 0);
                Assert.Equal(("", 0L), (frame.Output, frame.OutputBytes));
                Assert.Equal("", DeviceTerminals.ReadFrame(workspace, conversation, Summary("running"), "../../etc/passwd", 0).Output);
            }
            finally
            {
                Directory.Delete(workspace, recursive: true);
            }
        }

        [PostgreSqlFact]
        public async Task DeviceCapturesAndTheirPreviewsExpireOnScheduleAndOtherMediaStays()
        {
            await using var rig = await NodeRigAsync();
            ScriptDesktop(rig, TinyPng());
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = await NodeTurnAsync(rig, claim, [(NodeTools.DesktopViewName, new { node = "dev-01" })]);
            var path = (string)JsonNode.Parse(results[0].Content)!["workspace_path"]!;
            var full = Path.Combine(rig.WorkspaceOf, path);
            Assert.True(File.Exists(full));
            var other = Path.Combine(rig.WorkspaceOf, "keep.png");
            await File.WriteAllBytesAsync(other, TinyPng(), rig.Token);
            var execution = await rig.ScalarAsync<Guid>("SELECT tool_execution_id FROM companion_device_outputs WHERE conversation_id=@conversation");
            var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            var service = new MediaRetentionService(configuration, rig.Workspaces, new ExecutionRootResolver(rig.Workspaces, NoCodingRootSource.Instance), readiness,
                TimeProvider.System, NullLogger<MediaRetentionService>.Instance);

            // Not yet due.
            await service.SweepAsync(rig.Token);
            Assert.True(File.Exists(full));
            Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM tool_media_previews WHERE tool_execution_id=@id", ("id", execution)));

            await rig.SqlAsync("UPDATE companion_device_outputs SET created_at=clock_timestamp()-interval '8 days' WHERE tool_execution_id=@id", ("id", execution));
            await service.SweepAsync(rig.Token);
            Assert.False(File.Exists(full));
            Assert.True(File.Exists(other));
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM tool_media_previews WHERE tool_execution_id=@id", ("id", execution)));
            Assert.True(await rig.ScalarAsync<bool>("SELECT expired_at IS NOT NULL FROM companion_device_outputs WHERE tool_execution_id=@id", ("id", execution)));
            // A second sweep has nothing left to do, and its receipt is still the record.
            await service.SweepAsync(rig.Token);
        }
    }
}
