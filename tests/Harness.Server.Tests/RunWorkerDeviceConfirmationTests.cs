using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Device protections (docs/design/device-protections.md) on the real run loop and PostgreSQL with a fake device: a call the
// policy holds back waits on a durable confirmation the owner answers, and only an approval dispatches it. The commands are
// ones the policy classifies the same way in every implementation: an absolute delete outside the approved folders asks
// (folders offered /srv and /srv/data), sudo is catastrophic (once only), and ls is free.
public sealed partial class RunWorkerPostgreSqlTests
{
    private const string OutsideDelete = "rm /srv/data/old.log";

    private static DeviceConfirmationService Confirmations(string connectionString, TimeSpan? timeout = null) =>
        new(PostgresTestSupport.Configuration(connectionString, "unused", "unused"), new AssistantDeltaBroadcaster(), [],
            NullLogger<DeviceConfirmationService>.Instance)
        { Timeout = timeout ?? TimeSpan.FromMinutes(5) };

    private static NodeToolService Protected(NodeRig rig, DeviceConfirmationService? confirmations)
    {
        var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
        return new(rig.Router, new PostgresDeviceCallJournal(configuration), rig.Books, configuration, rig.Workspaces, TimeProvider.System,
            new MediaAdmission(rig.Workspaces, new TestOwnerRuntimes(), configuration, TimeProvider.System),
            options: new NodeToolOptions { ReconnectGrace = TimeSpan.FromMilliseconds(50), PollInterval = TimeSpan.FromMilliseconds(5), DesktopKeepalive = TimeSpan.FromHours(1) },
            confirmations: confirmations);
    }

    // The device as its hello reports it, with the default folders written then.
    private static async Task HelloAsync(NodeRig rig)
    {
        await rig.SqlAsync("""
            UPDATE companion_devices SET platform='linux', capability_summary='{"home":"/home/me"}'::jsonb WHERE id=@device
            """);
        await using var scope = await OwnerDb.ScopeAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Token);
        await DeviceApprovedFolders.SeedAsync(scope.Connection, scope.Transaction, rig.Fixture.UserId, rig.Device, "linux", "/home/me", rig.Token);
    }

    private static DeviceConfirmationService.CallContext Call(NodeRig rig) =>
        new(rig.Fixture.UserId, rig.Fixture.ConversationId, rig.Fixture.RunId, Guid.NewGuid(), rig.Device, "dev-01", ExecTool.Name);

    private static IReadOnlyList<DeviceActionFinding> Findings(string command, IReadOnlyList<string> folders) =>
        DeviceActionPolicy.Classify(new(ExecTool.Name, "linux", "bash", command, "/home/me", [], "/home/me", folders)).Findings;

    private static async Task<DeviceConfirmationService.View> PendingConfirmationAsync(NodeRig rig, int count = 1)
    {
        IReadOnlyList<DeviceConfirmationService.View> pending = [];
        await TestWait.UntilAsync(async () =>
        {
            await using var scope = await OwnerDb.ScopeAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, CancellationToken.None);
            pending = await DeviceConfirmationService.ListPendingAsync(scope.Connection, null, rig.Fixture.UserId, rig.Fixture.ConversationId, CancellationToken.None);
            return pending.Count == count;
        });
        return pending[^1];
    }

    private static void ScriptExec(NodeRig rig) => rig.Router.OnCall = (call, _) => call.Method switch
    {
        CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
        CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call,
            new CompanionInspectResult("exited", 0, null, null, Stream("", 0), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")),
        _ => FakeDeviceRouter.Ok(call, new { })
    };

    private static int Starts(NodeRig rig) => rig.Router.Calls.Count(call => call.Method == CompanionProtocol.Methods.ProcessStart);

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerDeviceConfirmationCases
    {
        // Allow, confirm-approve and confirm-decline through RunWorker: only what the owner approved reaches the device.
        [PostgreSqlFact]
        public async Task ADeviceCallThePoliciesHoldBackRunsOnlyOnceTheOwnerApprovesIt()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            ScriptExec(rig);
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            var service = Protected(rig, confirmations);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            var results = new List<HarnessToolResult>();
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                // Allowed: no card, straight to the device.
                results.Add(await request.OrderedToolCallback!(new(new("free", ExecTool.Name, JsonSerializer.Serialize(new { command = "ls /srv", node = "dev-01" })), []), token));
                Assert.Equal(1, Starts(rig));

                // Asks, and the owner approves once: then it runs.
                var approved = request.OrderedToolCallback!(new(new("ask-1", ExecTool.Name, JsonSerializer.Serialize(new { command = OutsideDelete, node = "dev-01" })), []), token);
                var card = await PendingConfirmationAsync(rig);
                Assert.Equal(1, Starts(rig));
                Assert.Equal((ExecTool.Name, "dev-01", OutsideDelete, false), (card.ToolName, card.Node, card.Summary, card.OnceOnly));
                Assert.Equal(["once", "conversation", "folder", "decline"], card.Decisions);
                Assert.Equal(["/srv", "/srv/data"], card.FolderChoices);
                Assert.Equal("delete_outside_folders", Assert.Single(card.Findings).Kind);
                Assert.Equal("approved_once", await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token));
                results.Add(await approved);
                Assert.Equal(2, Starts(rig));

                // Asks again (approving once grants nothing), and the owner declines: nothing reaches the device.
                var declined = request.OrderedToolCallback!(new(new("ask-2", ExecTool.Name, JsonSerializer.Serialize(new { command = OutsideDelete, node = "dev-01" })), []), token);
                card = await PendingConfirmationAsync(rig);
                Assert.Equal("declined", await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "decline", null, "web", null, token));
                results.Add(await declined);
                return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
            });
            await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                execRuntime: new RecordingExecRuntime(rig.Workspaces), runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));

            Assert.Equal("succeeded", (string)JsonNode.Parse(results[0].Content)!["status"]!);
            Assert.Equal("succeeded", (string)JsonNode.Parse(results[1].Content)!["status"]!);
            var refused = JsonNode.Parse(results[2].Content)!;
            Assert.False(results[2].Success);
            Assert.Equal(("refused", NodeErrors.ConfirmationDeclined, "dev-01", false), ((string)refused["status"]!, (string)refused["code"]!,
                (string)refused["node"]!, (bool)refused["executed"]!));
            Assert.Contains("declined", (string)refused["error"]!);
            Assert.Equal("delete_outside_folders", (string)refused["confirmation"]!["findings"]![0]!["kind"]!);
            Assert.Equal(2, Starts(rig));
            // The declined call was never journaled: nothing was reserved for it.
            Assert.Equal(2L, await rig.ScalarAsync<long>("SELECT count(*) FROM companion_device_calls WHERE owner_user_id=@owner AND method='process.start'"));
            Assert.Equal("succeeded", await RunStatusAsync(rig));
        }

        // D13 review: what the owner approves is what runs. A relative delete is classified in the conversation's directory; the
        // directory changing while its card waits (another call with cwd) does not move the approved command elsewhere.
        [PostgreSqlFact]
        public async Task AnApprovedCallRunsInTheDirectoryItWasClassifiedIn()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            ScriptExec(rig);
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            var service = Protected(rig, confirmations);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            HarnessToolResult? result = null;
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                var asked = request.OrderedToolCallback!(new(new("ask", ExecTool.Name, JsonSerializer.Serialize(new { command = "rm -rf build", node = "dev-01" })), []), token);
                var card = await PendingConfirmationAsync(rig);
                Assert.Equal("/home/me/build", Assert.Single(Assert.Single(card.Findings).Targets));
                await rig.SqlAsync("""
                    INSERT INTO conversation_node_state (conversation_id, device_id, owner_user_id, working_directory)
                    VALUES (@conversation, @device, @owner, '/srv/other')
                    """);
                await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token);
                result = await asked;
                return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
            });
            await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                execRuntime: new RecordingExecRuntime(rig.Workspaces), runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));

            Assert.True(result!.Success, result.Content);
            var start = JsonSerializer.SerializeToElement(rig.Router.Calls.Single(call => call.Method == CompanionProtocol.Methods.ProcessStart).Params);
            Assert.Equal("/home/me", start.GetProperty("cwd").GetString());
        }

        // A line typed into a device terminal is a command too: it is analysed when its newline is sent, even across calls. An alias
        // the terminal's start command or an earlier line defines is read with its text where a later line uses it.
        [PostgreSqlFact]
        public async Task ALineSubmittedToADeviceTerminalIsCheckedWhenItsNewlineArrives()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var (supervisor, store, _) = JobRig(rig);
            var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            var service = new NodeToolService(rig.Router, new PostgresDeviceCallJournal(configuration), rig.Books, configuration, rig.Workspaces,
                TimeProvider.System, new MediaAdmission(rig.Workspaces, new TestOwnerRuntimes(), configuration, TimeProvider.System), supervisor,
                new NodeToolOptions { ReconnectGrace = TimeSpan.FromMilliseconds(50), PollInterval = TimeSpan.FromMilliseconds(5), DesktopKeepalive = TimeSpan.FromHours(1) },
                confirmations);
            var starts = 0;
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult($"pty-{Interlocked.Increment(ref starts)}", 1)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, Terminal("running", "$ ")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            int Stdin() => rig.Router.Calls.Count(call => call.Method == CompanionProtocol.Methods.ProcessStdin);
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                var results = new List<HarnessToolResult>();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    Task<HarnessToolResult> Send(string id, object arguments) =>
                        request.OrderedToolCallback!(new(new(id, ExecInteractiveTool.Name, JsonSerializer.Serialize(arguments)), []), token);
                    results.Add(await Send("start", new { action = "start", command = "bash", node = "dev-01", wait_seconds = 0 }));
                    var session = (Guid)JsonNode.Parse(results[0].Content)!["session_id"]!;
                    // Keys without a newline are not a command yet.
                    results.Add(await Send("keys", new { action = "interact", session_id = session, input = "rm /srv/da", raw = true, wait_seconds = 0 }));
                    Assert.Equal(1, Stdin());
                    // The newline submits "rm /srv/data/old.log": it asks, the owner declines, and the line is not sent.
                    var submitted = Send("enter", new { action = "interact", session_id = session, input = "ta/old.log", wait_seconds = 0 });
                    var card = await PendingConfirmationAsync(rig);
                    Assert.Equal(OutsideDelete, card.Summary);
                    await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "decline", null, "web", null, token);
                    results.Add(await submitted);
                    Assert.Equal(1, Stdin());
                    // Ctrl+U clears the typed keys; the alias's definition runs, and a later call's use of it asks.
                    results.Add(await Send("alias", new { action = "interact", session_id = session, input = "\u0015alias x='bash -c'\n", wait_seconds = 0 }));
                    Assert.Equal(2, Stdin());
                    async Task DeclineAsync(string id, Guid terminal, string line)
                    {
                        var used = Send(id, new { action = "interact", session_id = terminal, input = line + "\n", wait_seconds = 0 });
                        var aliasCard = await PendingConfirmationAsync(rig);
                        Assert.Equal(line, aliasCard.Summary);
                        await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, aliasCard.Id, "decline", null, "web", null, token);
                        Assert.Equal(NodeErrors.ConfirmationDeclined, (string)JsonNode.Parse((await used).Content)!["code"]!);
                    }
                    await DeclineAsync("use", session, "x 'rm /srv/data/old.log'");
                    Assert.Equal(2, Stdin());
                    // An alias the start command defines.
                    var started = await Send("start-2", new { action = "start", command = "alias y=xargs; bash", node = "dev-01", wait_seconds = 0 });
                    var second = (Guid)JsonNode.Parse(started.Content)!["session_id"]!;
                    await DeclineAsync("use-2", second, "echo /srv/data/old.log | y rm");
                    Assert.Equal(2, Stdin());
                    return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service,
                    execRuntime: new RecordingExecRuntime(rig.Workspaces), execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                Assert.Equal(NodeErrors.ConfirmationDeclined, (string)JsonNode.Parse(results[2].Content)!["code"]!);
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // The companion creates missing folders only inside the folder a write names, so only an approved one is named.
        [PostgreSqlFact]
        public async Task ADeviceWriteNamesTheApprovedFolderItsMissingFoldersMayBeCreatedIn()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            rig.Router.OnUpload = (_, _, _, _, _) => Task.FromResult(new CompanionCallOutcome(Guid.NewGuid(), "ok", null, null, true));
            rig.Router.OnCall = (call, _) => call.Method == CompanionProtocol.Methods.FileWrite
                ? FakeDeviceRouter.Ok(call, new CompanionWriteResult("x", 1, new string('b', 64))) : FakeDeviceRouter.Ok(call, new { });
            await File.WriteAllTextAsync(Path.Combine(rig.WorkspaceOf, "local.txt"), "x", rig.Token);
            object Copy(string path) => new { from_node = "harness", from_path = "local.txt", to_node = "dev-01", to_path = path };
            object Create(string path) => new { node = "dev-01", path, content = "x" };
            var results = await NodeTurnAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, [
                (NodeTools.CopyName, Copy("Harness/new/a.txt")),
                (NodeTools.CopyName, Copy("/home/me/Harness-2/a.txt")),
                (NodeTools.CopyName, Copy("/home/me/Harness/../other/a.txt")),
                (FileTools.CreateName, Create("/tmp/new/a.txt")),
                (FileTools.CreateName, Create("/home/me/elsewhere/a.txt"))]);
            Assert.All(results, result => Assert.True(result.Success, result.Content));
            Assert.Equal(["/home/me/Harness", null, null], rig.Router.UploadedUnder);
            Assert.Equal(["/tmp", null], rig.Router.Calls.Where(call => call.Method == CompanionProtocol.Methods.FileWrite)
                .Select(call => JsonSerializer.SerializeToElement(call.Params).Deserialize<CompanionWriteParams>()!.CreateUnder));
        }

        // Each answer, as the service records it and as the next call sees it.
        [PostgreSqlFact]
        public async Task EachAnswerOfADeviceConfirmationIsRecordedAndOnlyItsGrantOutlivesTheCall()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            var token = rig.Token;
            var defaults = await DeviceApprovedFolders.ForCallAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Fixture.ConversationId, rig.Device, token);
            Assert.Equal(["/home/me/Harness", "/tmp", "/var/tmp"], defaults.Order(StringComparer.Ordinal));
            Assert.Empty(Findings("rm /home/me/Harness/build.log", defaults));
            var findings = Findings(OutsideDelete, defaults);
            Assert.NotEmpty(findings);

            async Task<(DeviceConfirmationService.Outcome Outcome, DeviceConfirmationService.View Card)> AskAsync(Func<DeviceConfirmationService.View, Task> answer)
            {
                var asked = confirmations.RequestAsync(Call(rig), OutsideDelete, new(findings), token);
                var card = await PendingConfirmationAsync(rig);
                await answer(card);
                return (await asked, card);
            }
            async Task<T> Scalar<T>(string sql, Guid id) => await rig.ScalarAsync<T>(sql, ("id", id));

            // Refused answers change nothing: a folder that was not offered, a folder with another decision, an unknown decision.
            var (once, onceCard) = await AskAsync(async card =>
            {
                foreach (var (decision, folder, field) in new[] { ("folder", "/srv/other", "folder"), ("folder", (string?)null, "folder"),
                    ("once", "/srv", "folder"), ("always", null, "decision") })
                {
                    var invalid = await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                        confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, decision, folder, "web", null, token));
                    Assert.Equal((400, field), (invalid.HttpStatus, invalid.Field));
                }
                Assert.Equal(404, (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                    confirmations.AnswerAsync(rig.Fixture.UserId, Guid.NewGuid(), card.Id, "once", null, "web", null, token))).HttpStatus);
                await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token);
            });
            Assert.True(once.Approved);
            Assert.Equal("approved_once/web", await Scalar<string>("SELECT status||'/'||answered_by FROM device_action_confirmations WHERE id=@id", onceCard.Id));
            Assert.Equal(409, (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, onceCard.Id, "decline", null, "web", null, token))).HttpStatus);

            // This conversation: the deepest folder offered is granted to later calls here, on this device only.
            var (conversation, conversationCard) = await AskAsync(card =>
                confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "conversation", null, "web", null, token));
            Assert.Equal("approved_conversation", conversation.Status);
            var granted = await DeviceApprovedFolders.ForCallAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Fixture.ConversationId, rig.Device, token);
            Assert.Contains("/srv/data", granted);
            Assert.DoesNotContain("/srv", granted);
            Assert.Empty(Findings("rm /srv/data/other.log", granted));
            Assert.NotEmpty(Findings("rm /srv/web/index.html", granted));
            Assert.DoesNotContain("/srv/data", await DeviceApprovedFolders.ForCallAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId,
                Guid.NewGuid(), rig.Device, token));
            Assert.Equal("{/srv/data}", await Scalar<string>("SELECT granted_folders::text FROM device_action_confirmations WHERE id=@id", conversationCard.Id));

            // Add folder: the chosen depth joins the device's approved folders, for every conversation.
            var (folder, _) = await AskAsync(card =>
                confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "folder", "/srv", "web", null, token));
            Assert.Equal("approved_folder", folder.Status);
            Assert.Equal("confirmation", await rig.ScalarAsync<string>(
                "SELECT created_by FROM device_approved_folders WHERE device_id=@device AND path='/srv'", ("device", rig.Device)));
            Assert.Equal(2L, (await DeviceApprovedFolders.ReadAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, token))!.Revision);

            // Decline.
            var (declined, _) = await AskAsync(card =>
                confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "decline", null, "web", null, token));
            Assert.False(declined.Approved);
            Assert.Equal("declined", declined.Status);
        }

        [PostgreSqlFact]
        public async Task ACatastrophicCommandIsApprovedOnlyOnceAndNothingElseIsOffered()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            var token = rig.Token;
            var decision = new DeviceActionDecision(Findings("sudo rm /srv/data/old.log", []));
            Assert.True(decision.OnceOnly);
            var asked = confirmations.RequestAsync(Call(rig), "sudo rm /srv/data/old.log", decision, token);
            var card = await PendingConfirmationAsync(rig);
            Assert.True(card.OnceOnly);
            Assert.Equal(["once", "decline"], card.Decisions);
            Assert.Empty(card.FolderChoices);
            foreach (var (choice, folder) in new[] { ("conversation", (string?)null), ("folder", "/srv") })
                Assert.Equal("decision", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                    confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, choice, folder, "web", null, token))).Field);
            await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token);
            Assert.Equal("approved_once", (await asked).Status);
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM device_approved_folders WHERE device_id=@device AND path LIKE '/srv%'",
                ("device", rig.Device)));
        }

        // Expiry, the run ending, the pending bound and a run nobody attends: each ends in "not run", and the row says why.
        [PostgreSqlFact]
        public async Task AnUnansweredDeviceConfirmationExpiresAndAnEndedRunOrAFullConversationRefuses()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var token = rig.Token;
            var findings = Findings(OutsideDelete, []);

            var expiring = Confirmations(rig.Fixture.ConnectionString, TimeSpan.FromSeconds(1));
            Assert.Equal("expired", (await expiring.RequestAsync(Call(rig), OutsideDelete, new(findings), token)).Status);
            Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM device_action_confirmations WHERE conversation_id=@conversation AND status='expired'"));

            // An answer after the deadline changes nothing, also when the row still reads pending because closing it failed.
            var late = await rig.ScalarAsync<Guid>("SELECT id FROM device_action_confirmations WHERE conversation_id=@conversation AND status='expired'");
            foreach (var row in new[] { "expired", "pending" })
            {
                await rig.SqlAsync("UPDATE device_action_confirmations SET status=@status, resolution=NULL, resolved_at=CASE WHEN @status='pending' THEN NULL ELSE clock_timestamp() END WHERE id=@id",
                    ("status", row), ("id", late));
                foreach (var (choice, folder) in new[] { ("once", (string?)null), ("conversation", null), ("folder", "/srv") })
                    Assert.Equal("confirmation_closed", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                        expiring.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, late, choice, folder, "web", null, token))).Code);
                Assert.Equal(row, await rig.ScalarAsync<string>("SELECT status FROM device_action_confirmations WHERE id=@id", ("id", late)));
            }
            Assert.DoesNotContain(await DeviceApprovedFolders.ForCallAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Fixture.ConversationId,
                rig.Device, token), folder => folder.StartsWith("/srv", StringComparison.Ordinal));

            // An answer that meets the deadline: the call runs exactly when the answer was accepted.
            var racing = Confirmations(rig.Fixture.ConnectionString, TimeSpan.FromMilliseconds(400));
            foreach (var delay in new[] { 250, 330, 370, 390, 400, 410, 430 })
            {
                var asked = racing.RequestAsync(Call(rig), OutsideDelete, new(findings), token);
                var card = await PendingConfirmationAsync(rig);
                var left = card.CreatedAt.AddMilliseconds(delay) - DateTime.UtcNow;
                if (left > TimeSpan.Zero) await Task.Delay(left, token);
                var accepted = true;
                try { await racing.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token); }
                catch (DeviceConfirmationException refusal) when (refusal.Code == "confirmation_closed") { accepted = false; }
                Assert.Equal(accepted ? "approved_once" : "expired", (await asked).Status);
            }

            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            using (var ending = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var asked = confirmations.RequestAsync(Call(rig), OutsideDelete, new(findings), ending.Token);
                var card = await PendingConfirmationAsync(rig);
                await ending.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
                Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM device_action_confirmations WHERE id=@id", ("id", card.Id)));
                Assert.Equal(409, (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                    confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token))).HttpStatus);
            }

            using (var full = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var waiting = Enumerable.Range(0, DeviceConfirmationService.MaxPendingPerConversation)
                    .Select(_ => confirmations.RequestAsync(Call(rig), OutsideDelete, new(findings), full.Token)).ToArray();
                await PendingConfirmationAsync(rig, DeviceConfirmationService.MaxPendingPerConversation);
                Assert.Equal("limit", (await confirmations.RequestAsync(Call(rig), OutsideDelete, new(findings), token)).Status);
                await full.CancelAsync();
                foreach (var task in waiting) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            }

            // A scheduled run has nobody to answer: refused at once, with no card.
            await rig.SqlAsync("""
                INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,next_run_at)
                VALUES(@job,@owner,@agent,@conversation,'p',3600,60,FALSE,FALSE,clock_timestamp()+interval '1 day');
                INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                VALUES(@job,@run,@owner,@agent,@conversation,clock_timestamp());
                """, ("job", Guid.NewGuid()), ("run", rig.Fixture.RunId));
            var before = await rig.ScalarAsync<long>("SELECT count(*) FROM device_action_confirmations WHERE conversation_id=@conversation");
            Assert.Equal("unattended", (await confirmations.RequestAsync(Call(rig), OutsideDelete, new(findings), token)).Status);
            Assert.Equal(before, await rig.ScalarAsync<long>("SELECT count(*) FROM device_action_confirmations WHERE conversation_id=@conversation"));
            var receipt = JsonNode.Parse(DeviceProtectionReceipts.Refused("dev-01", "unattended", new(findings), ["dev-01"]).Content())!;
            Assert.Equal(NodeErrors.ConfirmationUnavailable, (string)receipt["code"]!);
            Assert.Contains("nothing was run", (string)receipt["error"]!);
            Assert.Contains("/srv/data", (string)receipt["error"]!);
        }

        // Defaults are written at the first hello that reports a home and OS, and once removed they stay removed.
        [PostgreSqlFact]
        public async Task DefaultFoldersAreWrittenOnceAndTheOwnerCanRemoveThem()
        {
            await using var rig = await NodeRigAsync();
            var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
            var devices = new CompanionDeviceStore(configuration);
            var token = rig.Token;
            DeviceHelloUpdate Hello(string os, string home) => new("dev-01", os, "1", "x86_64", "1", "serial", 1, null, null, null, "server", null, null,
                "idle", null, null, false, JsonSerializer.Serialize(new { home }), 1, home);
            async Task<string[]> FoldersAsync() => (await DeviceApprovedFolders.ReadAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, token))!
                .Folders.Select(folder => folder.Path).ToArray();

            // A hello without a home writes nothing yet.
            Assert.True(await devices.ApplyHelloAsync(rig.Fixture.UserId, rig.Device, Hello("windows", ""), DateTimeOffset.UtcNow, token));
            Assert.Empty(await FoldersAsync());
            Assert.True(await devices.ApplyHelloAsync(rig.Fixture.UserId, rig.Device, Hello("windows", @"C:\Users\me"), DateTimeOffset.UtcNow, token));
            var view = (await DeviceApprovedFolders.ReadAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, token))!;
            Assert.Equal(DeviceActionPolicy.DefaultApprovedFolders("windows", @"C:\Users\me").Order(StringComparer.Ordinal), view.Folders.Select(folder => folder.Path));
            Assert.All(view.Folders, folder => Assert.Equal("default", folder.CreatedBy));
            Assert.Equal(("windows", @"C:\Users\me"), (view.Os, view.Home));

            // The owner keeps one and adds one; a later hello writes nothing back.
            Assert.Equal(1L, view.Revision);
            var kept = view.Folders[0].Path;
            var replaced = (await DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, 1, [kept, @"D:/Projects/"], token))!;
            Assert.Equal([(kept, "default"), (@"D:\Projects", "user")], replaced.Folders.Select(folder => (folder.Path, folder.CreatedBy)));
            Assert.Equal(2L, replaced.Revision);
            // An edit from a stale read would lose what changed since: refused, and nothing changes.
            Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, 1, [], token))).Code);
            Assert.Equal(2, (await FoldersAsync()).Length);
            await DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, 2, [], token);
            Assert.True(await devices.ApplyHelloAsync(rig.Fixture.UserId, rig.Device, Hello("windows", @"C:\Users\me"), DateTimeOffset.UtcNow, token));
            Assert.Empty(await FoldersAsync());

            // What the owner may list: absolute paths of the device's OS, never a root, the home or above it, a system folder or a
            // protected location, each once, and a bounded number.
            foreach (var path in new[] { @"C:\", @"C:\Users\me", @"C:\Users", "relative", @"D:\a\..\b", @"C:\Windows\Temp",
                @"C:\Program Files\App", @"C:\Users\me\.ssh" })
                Assert.Equal("folders[0]", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                    DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, 3, [path], token))).Field);
            Assert.Equal("folders[1]", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, 3, [@"D:\x", @"d:\X\"], token))).Field);
            Assert.Equal("folders", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, 3,
                    [.. Enumerable.Range(0, DeviceApprovedFolders.MaxFolders + 1).Select(item => $@"D:\f{item}")], token))).Field);
            Assert.Null(await DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, Guid.NewGuid(), 0, [], token));
        }

        // Row-level security: another owner sees neither the folders nor the confirmations, and cannot answer one.
        [PostgreSqlFact]
        public async Task AnotherOwnerCanNeitherSeeNorAnswerADevicesFoldersOrConfirmations()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var other = await CreateFixture();
            try
            {
                var confirmations = Confirmations(rig.Fixture.ConnectionString);
                var token = rig.Token;
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var asked = confirmations.RequestAsync(Call(rig), OutsideDelete, new(Findings(OutsideDelete, [])), stop.Token);
                var card = await PendingConfirmationAsync(rig);

                Assert.Null(await DeviceApprovedFolders.ReadAsync(rig.Fixture.ConnectionString, other.UserId, rig.Device, token));
                Assert.Null(await DeviceApprovedFolders.ReplaceAsync(rig.Fixture.ConnectionString, other.UserId, rig.Device, 1, ["/srv"], token));
                Assert.Empty(await DeviceApprovedFolders.ForCallAsync(rig.Fixture.ConnectionString, other.UserId, rig.Fixture.ConversationId, rig.Device, token));
                Assert.Equal(404, (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                    confirmations.AnswerAsync(other.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token))).HttpStatus);
                await using (var scope = await OwnerDb.ScopeAsync(rig.Fixture.ConnectionString, other.UserId, token))
                {
                    Assert.Empty(await DeviceConfirmationService.ListPendingAsync(scope.Connection, null, other.UserId, rig.Fixture.ConversationId, token));
                    await using var count = new NpgsqlCommand(
                        "SELECT (SELECT count(*) FROM device_approved_folders) + (SELECT count(*) FROM device_action_confirmations)", scope.Connection);
                    Assert.Equal(0L, (long)(await count.ExecuteScalarAsync(token))!);
                }
                // The owner's card is untouched.
                Assert.Equal("pending", await rig.ScalarAsync<string>("SELECT status FROM device_action_confirmations WHERE id=@id", ("id", card.Id)));
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(other.ConnectionString, other.UserId);
            }
        }

        // A waiting confirmation needs the owner: a needs_input notification and an attention entry while it is pending.
        [PostgreSqlFact]
        public async Task AWaitingConfirmationAsksForTheOwnersAttentionUntilItIsAnswered()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var token = rig.Token;
            var attention = new UserNotificationBroadcaster();
            using var subscription = attention.Subscribe(rig.Fixture.UserId)!;
            var confirmations = new DeviceConfirmationService(PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused"),
                new AssistantDeltaBroadcaster(), [], NullLogger<DeviceConfirmationService>.Instance, attention);
            var call = Call(rig);
            var asked = confirmations.RequestAsync(call, OutsideDelete, new(Findings(OutsideDelete, [])), token);
            var card = await PendingConfirmationAsync(rig);
            Assert.Equal($"needs_input/{call.ToolExecutionId}/true", await rig.ScalarAsync<string>("""
                SELECT kind || '/' || question_execution_id || '/' || (run_id IS NULL) FROM user_notification_events WHERE device_confirmation_id=@id
                """, ("id", card.Id)));
            // The attention worker's notification names the card, so the page says it needs approval, not input.
            var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            using (var worker = new UserNotificationWorker(configuration, readiness, attention, WebPushSettings.FromConfiguration(configuration),
                       NullLogger<UserNotificationWorker>.Instance))
            {
                await worker.StartAsync(token);
                try
                {
                    UserNotification? toasted = null;
                    await TestWait.UntilAsync(() =>
                    {
                        while (toasted is null && subscription.Reader.TryRead(out var item)) toasted = item.Notification;
                        return Task.FromResult(toasted is not null);
                    });
                    Assert.Equal(("needs_input", call.ToolExecutionId, card.Id), (toasted!.Kind, toasted.QuestionExecutionId, toasted.DeviceConfirmationId));
                }
                finally { await worker.StopAsync(token); }
            }
            while (subscription.Reader.TryRead(out _)) { }
            var page = await AttentionPages.ReadAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, null, null, null, token);
            Assert.Equal(1L, page.DeviceConfirmations.TotalCount);
            var waiting = Assert.Single(page.DeviceConfirmations.Conversations);
            Assert.Equal((rig.Fixture.ConversationId, rig.Fixture.AgentId, 1), (waiting.ConversationId, waiting.AgentId, waiting.Count));

            await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token);
            await asked;
            Assert.True(subscription.Reader.TryRead(out var changed) && changed.InvalidatesAttention);
            page = await AttentionPages.ReadAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, null, null, null, token);
            Assert.Equal(0L, page.DeviceConfirmations.TotalCount);
            Assert.Empty(page.DeviceConfirmations.Conversations);
        }

        // The wire shapes the web decodes strictly, checked in as tests/fixtures/device-protections-wire.json, which
        // web/src/deviceProtections.test.ts decodes too: a real pending card as the conversation snapshot serializes it, a real
        // approved-folders view as its route returns it, and the attention page's device confirmations. Ids, times and names are
        // replaced by the fixture's; any renamed, added or dropped field fails here or there.
        [PostgreSqlFact]
        public async Task TheWireShapesAreTheFixtureTheWebDecodes()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var token = rig.Token;
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var call = Call(rig);
            var asked = confirmations.RequestAsync(call, OutsideDelete, new(Findings(OutsideDelete, [])), stop.Token);
            var card = await PendingConfirmationAsync(rig);
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var folders = (await DeviceApprovedFolders.ReadAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, rig.Device, token))!;
            var page = await AttentionPages.ReadAsync(rig.Fixture.ConnectionString, rig.Fixture.UserId, null, null, null, token);
            var actual = new JsonObject
            {
                ["pendingCard"] = JsonNode.Parse(ConversationEvents.SerializeBounded(card).Span),
                ["approvedFolders"] = JsonSerializer.SerializeToNode(DeviceProtectionEndpoints.View(folders), web),
                ["attentionDeviceConfirmations"] = JsonSerializer.SerializeToNode(page, web)!["deviceConfirmations"]!.DeepClone()
            };
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);

            var ids = new Dictionary<string, string>
            {
                [card.Id.ToString("D")] = "10000000-0000-4000-8000-000000000001",
                [rig.Fixture.RunId.ToString("D")] = "10000000-0000-4000-8000-000000000002",
                [call.ToolExecutionId.ToString("D")] = "10000000-0000-4000-8000-000000000003",
                [rig.Device.ToString("D")] = "10000000-0000-4000-8000-000000000004",
                [rig.Fixture.ConversationId.ToString("D")] = "10000000-0000-4000-8000-000000000005",
                [rig.Fixture.AgentId.ToString("D")] = "10000000-0000-4000-8000-000000000006",
            };
            var stable = new Dictionary<string, string>
            {
                ["createdAt"] = "2026-11-07T10:00:00.123456Z",
                ["expiresAt"] = "2026-11-07T10:10:00.123456Z",
                ["conversationTitle"] = "Clean the build",
                ["agentName"] = "Coder",
            };
            Normalize(actual);
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
            var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "tests/fixtures/device-protections-wire.json")))!;
            var differences = new[] { "pendingCard", "approvedFolders", "attentionDeviceConfirmations" }
                .Where(section => !JsonNode.DeepEquals(expected[section], actual[section]))
                .Select(section => $"{section} differs from the fixture; the server now sends:\n{actual[section]!.ToJsonString(new JsonSerializerOptions { WriteIndented = true })}");
            Assert.True(!differences.Any(), string.Join("\n", differences));

            void Normalize(JsonNode? node)
            {
                switch (node)
                {
                    case JsonObject item:
                        foreach (var (key, value) in item.ToArray())
                            if (value is JsonValue leaf && leaf.TryGetValue<string>(out var text) && stable.TryGetValue(key, out var replacement))
                            {
                                // Times keep the server's own format: ISO 8601 in UTC with microseconds at most.
                                if (key.EndsWith("At", StringComparison.Ordinal))
                                    Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,7})?Z$", text);
                                item[key] = replacement;
                            }
                            else Normalize(value);
                        break;
                    case JsonArray list:
                        for (var index = 0; index < list.Count; index++)
                            if (list[index] is JsonValue leaf && leaf.TryGetValue<string>(out var text) && ids.TryGetValue(text, out var id)) list[index] = id;
                            else Normalize(list[index]);
                        break;
                    case JsonValue leaf when leaf.TryGetValue<string>(out var text) && ids.TryGetValue(text, out var id):
                        node.ReplaceWith(id);
                        break;
                }
            }
        }

        // A folder the policy does not let be approved is never added or granted, whatever a card offers.
        [PostgreSqlFact]
        public async Task ASystemFolderIsNeitherAddedNorGrantedFromACard()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            var token = rig.Token;
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            DeviceActionFinding[] system = [new(DeviceActionKind.DeleteOutsideFolders, "rm deletes /etc/nginx/old.conf.", ["/etc/nginx/old.conf"], ["/etc", "/etc/nginx"])];
            var asked = confirmations.RequestAsync(Call(rig), "rm /etc/nginx/old.conf", new(system), stop.Token);
            var card = await PendingConfirmationAsync(rig);
            Assert.Equal("folder", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "folder", "/etc/nginx", "web", null, token))).Field);
            Assert.Equal("decision", (await Assert.ThrowsAsync<DeviceConfirmationException>(() =>
                confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "conversation", null, "web", null, token))).Field);
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM device_approved_folders WHERE device_id=@device AND path LIKE '/etc%'",
                ("device", rig.Device)));
            Assert.Equal("approved_once", await confirmations.AnswerAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, card.Id, "once", null, "web", null, token));
            Assert.True((await asked).Approved);
        }
    }
}
