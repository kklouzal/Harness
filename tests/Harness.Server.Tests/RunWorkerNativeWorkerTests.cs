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

    [PostgreSqlFact]
    public async Task ANativeRunDispatchesItsToolsOnTheServerAndRecordsTheirReceipts()
    {
        var (fixture, worker, adapter) = await NativeRunRigAsync();
        await using var _ = worker;
        try
        {
            worker.ScriptCodexToolCalls((ExecTool.Name, new { command = "printf bridged" }));
            var runtime = new RecordingExecRuntime(Workspace(fixture));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                providerTurnExecutor: adapter, execRuntime: runtime,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);

            Assert.Equal(1, runtime.CallCount);
            var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
            Assert.Equal("printf bridged", tool.Command);
            Assert.Contains("bridged", tool.ProviderResultContent, StringComparison.Ordinal);
            Assert.Null(await ReadRunError(fixture.ConnectionString, fixture.RunId));

            // The CLI received the receipt, ran in its managed directory, and was told nothing of the workspace.
            var log = File.ReadAllText(worker.CodexRequestLog);
            Assert.Contains("bridged", log, StringComparison.Ordinal);
            Assert.DoesNotContain(Workspace(fixture).ManagedRootPath, log, StringComparison.Ordinal);
            Assert.Contains(worker.Options.CodexManagedDirectory, log, StringComparison.Ordinal);
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    // A deny rule still applies on the server: the worker relays what the model asked for and decides nothing.
    [PostgreSqlFact]
    public async Task ADenyRuleRefusesANativeCallOnTheServerAndTheCliHearsTheRefusal()
    {
        var (fixture, worker, adapter) = await NativeRunRigAsync();
        await using var _ = worker;
        try
        {
            var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            await DatabaseInitializer.MigrateAsync(configuration);
            var store = new DenyRuleStore(configuration);
            var rule = await store.CreateAsync(fixture.UserId, new(DenyRuleScope.Agent, null, fixture.AgentId,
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
                providerTurnExecutor: adapter, execRuntime: new RecordingExecRuntime(workspace),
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
        await using var _ = worker;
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
            await Assert.ThrowsAnyAsync<Exception>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                providerTurnExecutor: adapter, execRuntime: runtime,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));

            Assert.Equal(1, runtime.CallCount);
            Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }
}
