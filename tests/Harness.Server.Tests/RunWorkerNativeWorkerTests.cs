using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// AC79, AC85, AC86 through the real run loop and PostgreSQL: the server adapter, the real worker on a real socket and a
// fake CLI process. Tools still decide and dispatch on the server, with the receipts that decision always left.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task<(Fixture Fixture, WorkerFixture Worker, CodexWorkerProviderAdapter Adapter)> NativeRunRigAsync(WorkerFixture? worker = null)
    {
        var fixture = await CreateFixture();
        await ConfigureCodexProvider(fixture);
        worker ??= await WorkerFixture.StartAsync(fixture.UserId, null);
        worker.SetCodexSignedIn();
        var adapter = NativeAdapters.Codex(new TestOwnerRuntimes(native: worker.Client));
        return (fixture, worker, adapter);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerNativeWorkerCases
    {
        [PostgreSqlFact]
        public async Task NativeToolCallbackReceivesPressureWithoutChangingTheDurableResult()
        {
            var (fixture, worker, adapter) = await NativeRunRigAsync();
            await using var ownedWorker = worker;
            try
            {
                worker.ScriptCodexToolCalls((ExecTool.Name, new { command = "printf pressure-fixture" }));
                var runtime = new RecordingExecRuntime(Workspace(fixture))
                {
                    Pressure = new(3_600_000_000, 4_294_967_296, 1, 0, 0)
                };
                var owners = new TestOwnerRuntimes(runtime);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: adapter, providerNativeContinuation: adapter, execRuntime: runtime,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    ownerRuntimes: owners);

                var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Contains("pressure-fixture", tool.ProviderResultContent, StringComparison.Ordinal);
                Assert.DoesNotContain("harness_execution_pressure", tool.ProviderResultContent, StringComparison.Ordinal);
                Assert.Contains("harness_execution_pressure", File.ReadAllText(worker.CodexRequestLog), StringComparison.Ordinal);
                Assert.Equal(0, owners.AcquireAttempts);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The same reminder a lead gets through the deferred loop (RunWorkerCodingCases), on the native callback's result.
        [PostgreSqlFact]
        public async Task ANativeLeadThatWorksAloneIsRemindedOnceInItsToolResult()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var (fixture, worker, adapter) = await NativeRunRigAsync();
            await using var ownedWorker = worker;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                worker.ScriptCodexToolCalls([.. Enumerable.Range(0, CodingLeadReminder.FirstAfter + 1)
                    .Select(_ => (FileTools.ListName, (object)new { path = "." }))]);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, rig.Workspaces, null, claim,
                    providerTurnExecutor: adapter, providerNativeContinuation: adapter, execRuntime: rig.Runtime,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    executionRoots: rig.Roots, coding: rig.Hooks);

                var tools = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(CodingLeadReminder.FirstAfter + 1, tools.Length);
                Assert.DoesNotContain(tools, tool => tool.ProviderResultContent?.Contains(CodingLead.ReminderKey, StringComparison.Ordinal) == true);
                Assert.Equal(2, File.ReadAllText(worker.CodexRequestLog).Split(CodingLead.ReminderKey).Length);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ANativeRunDispatchesItsToolsOnTheServerAndRecordsTheirReceipts()
        {
            var (fixture, worker, adapter) = await NativeRunRigAsync();
            await using var ownedWorker = worker;
            try
            {
                worker.ScriptCodexToolCalls((ExecTool.Name, new { command = "printf bridged" }));
                var runtime = new RecordingExecRuntime(Workspace(fixture));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: adapter, providerNativeContinuation: adapter, execRuntime: runtime,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);

                Assert.Equal(1, runtime.CallCount);
                var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("printf bridged", tool.Command);
                Assert.Contains("bridged", tool.ProviderResultContent, StringComparison.Ordinal);
                await using (var connection = new Npgsql.NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var status = new Npgsql.NpgsqlCommand("SELECT status FROM runs WHERE id=@id", connection);
                    status.Parameters.AddWithValue("id", fixture.RunId);
                    Assert.Equal("succeeded", await status.ExecuteScalarAsync(TestContext.Current.CancellationToken));
                }

                // The CLI received the receipt, and every working directory it was given is its managed one, never the workspace.
                Assert.Contains("bridged", File.ReadAllText(worker.CodexRequestLog), StringComparison.Ordinal);
                var rooted = worker.CodexRequests().Where(request => request.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                    && parameters.TryGetProperty("cwd", out _)).ToArray();
                Assert.NotEmpty(rooted);
                Assert.All(rooted, request => Assert.Equal(worker.Options.CodexManagedDirectory, request.GetProperty("params").GetProperty("cwd").GetString()));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A deny rule still applies on the server: the worker relays what the model asked for and decides nothing.
        [PostgreSqlFact]
        public async Task ADenyRuleRefusesANativeCallOnTheServerAndTheCliHearsTheRefusal()
        {
            var (fixture, worker, adapter) = await NativeRunRigAsync();
            await using var ownedWorker = worker;
            try
            {
                var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
                await DatabaseInitializer.MigrateAsync(configuration);
                var store = new DenyRuleStore(configuration);
                var rule = await store.CreateAsync(fixture.UserId, administrator: false, new(DenyRuleScope.Agent, null, fixture.AgentId,
                    new(DenyRuleKind.Path, DenyRuleEffect.Deny, PathAccess.Read, "secrets/**", "Vault copies only."), true, null),
                    TestContext.Current.CancellationToken);
                Assert.Equal(DenyRuleMutationStatus.Succeeded, rule.Status);
                var workspace = Workspace(fixture);
                var root = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                Directory.CreateDirectory(Path.Combine(root, "secrets"));
                await File.WriteAllTextAsync(Path.Combine(root, "secrets", "key"), "s3cret\n", TestContext.Current.CancellationToken);
                worker.ScriptCodexToolCalls((FileTools.ReadName, new { path = "secrets/key" }));

                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: adapter, providerNativeContinuation: adapter, execRuntime: new RecordingExecRuntime(workspace),
                    toolPolicy: DenyRulePolicy(fixture),
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);

                var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.DoesNotContain("s3cret", tool.ProviderResultContent, StringComparison.Ordinal);
                var log = File.ReadAllText(worker.CodexRequestLog);
                Assert.DoesNotContain("s3cret", log, StringComparison.Ordinal);
                Assert.Contains("Vault copies only", log, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The bridge goes away while a tool is running. Its effect stands and is recorded, the run says the outcome is unknown, and nothing runs again.
        [PostgreSqlFact]
        public async Task ABridgeLostDuringAToolFailsTheRunAsUnknownAndNeverRunsTheToolAgain()
        {
            var (fixture, worker, adapter) = await NativeRunRigAsync();
            await using var ownedWorker = worker;
            try
            {
                worker.ScriptCodexToolCalls((ExecTool.Name, new { command = "true" }));
                var runtime = new RecordingExecRuntime(Workspace(fixture))
                {
                    ExecutionOverride = async _ =>
                    {
                        await worker.StopAsync();
                        return new ExecTool.ExecResult("completed", "the effect happened", "", 0, null);
                    }
                };
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var failure = await Assert.ThrowsAsync<NativeBridgeLostException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: adapter, providerNativeContinuation: adapter, execRuntime: runtime,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));

                Assert.Contains("unknown", failure.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(failure.Message, RunWorker.FailureText(failure));
                Assert.Equal(1, runtime.CallCount);
                var receipt = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("true", receipt.Command);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // AC85: native inference needs the owner's Pod, the tool still goes only to the chosen companion, and the execution container is not touched.
        [PostgreSqlFact]
        public async Task ANativeRunWithACompanionToolRunsTheToolOnTheCompanionOnly()
        {
            await using var rig = await NodeRigAsync();
            await using var worker = await WorkerFixture.StartAsync(rig.Fixture.UserId, null);
            worker.SetCodexSignedIn();
            var runtimes = new TestOwnerRuntimes(native: worker.Client);
            var adapter = NativeAdapters.Codex(runtimes);
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            rig.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, new CompanionInspectResult("exited", 0, null, null,
                    ((CompanionInspectParams)call.Params!).StdoutOffset is > 0 and var read ? Stream("", read) : Stream("from the device"), Stream(""),
                    "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            worker.ScriptCodexToolCalls((ExecTool.Name, new { command = "uname" }));
            var harnessRuntime = new RecordingExecRuntime(rig.Workspaces);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;

            await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspaces, null, claim,
                providerTurnExecutor: adapter, providerNativeContinuation: adapter, nodeTools: rig.Service, execRuntime: harnessRuntime,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));

            Assert.Equal(0, harnessRuntime.CallCount);
            Assert.Single(rig.Router.Calls, call => call.Method == CompanionProtocol.Methods.ProcessStart);
            Assert.Contains("from the device", Assert.Single(await ReadToolExecutions(rig.Fixture.ConnectionString, rig.Fixture.RunId)).ProviderResultContent, StringComparison.Ordinal);
            Assert.Contains("from the device", File.ReadAllText(worker.CodexRequestLog), StringComparison.Ordinal);
            Assert.All(runtimes.Acquired, item => Assert.Equal(OwnerRuntimePurpose.Native, item.Purpose));
            Assert.NotEmpty(runtimes.Acquired);
        }
    }
}
