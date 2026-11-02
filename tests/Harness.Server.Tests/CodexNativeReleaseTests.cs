using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

[SupportedOSPlatform("linux")]
public sealed class CodexNativeReleaseTests
{
    [Fact]
    public async Task RequiredNativePairMatchesQualifiedRelease()
    {
        var fixture = new NativeFixture();
        Exception? primary = null;
        try
        {
            var directory = Path.GetDirectoryName(fixture.Executable)!;
            Assert.Equal("b93f6811d3f653f0fb83be4050d857fb9abbb111dfa2ce160563327daff7f306",
                await HashAsync(fixture.Executable));
            Assert.Equal("8ee4f472e92ac226a189e98998633b2d07f989f208515750764db660369f2926",
                await HashAsync(Path.Combine(directory, "codex-code-mode-host")));
            Assert.Equal("3a81c19ad10a70436529c58e77898e2a447abe80167f813fc20ec34bd9eafdeb",
                await HashAsync(Path.Combine(directory, "codex-resources", "bwrap")));
            var identity = await RunMetadataCommandAsync(fixture, fixture.Options(["--version"]));
            Assert.Equal(0, identity.Exit);
            Assert.Equal("codex-cli 0.164.0", identity.Output.Trim());
            var host = await RunMetadataCommandAsync(fixture, fixture.Options(["--help"]) with
            { FileName = Path.Combine(directory, "codex-code-mode-host") });
            Assert.Equal(0, host.Exit);
            Assert.Contains("--listen", host.Output, StringComparison.Ordinal);
            var bwrap = await RunMetadataCommandAsync(fixture, fixture.Options(["--version"]) with
            { FileName = Path.Combine(directory, "codex-resources", "bwrap") });
            Assert.Equal(0, bwrap.Exit);
            Assert.Equal("bubblewrap built for Codex", bwrap.Output.Trim());
        }
        catch (Exception failure) { primary = failure; }
        var cleanup = fixture.RetireMetadataFixtureAsync();
        try { await cleanup.WaitAsync(TimeSpan.FromSeconds(55)); }
        catch (Exception failure)
        {
            var contextual = new InvalidOperationException(
                $"Native metadata fixture cleanup failed or remains owned; private home: {fixture.Home}", failure);
            primary = primary is null ? contextual : new AggregateException(primary, contextual);
        }
        if (primary is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
    }

    [Fact]
    public async Task ActualNativeMetadataAndIsolatedExperimentalThreadDrainByNormalEofWithoutAuthentication()
    {
        var fixture = new NativeFixture();
        var processFactory = new RecordingNativeFactory();
        var client = new CodexAppServerClient(processFactory);
        CodexAppServerConnection? connection = null;
        Exception? primary = null;
        try
        {
            // Independently make the native controls true in persisted policy.
            // The production thread override must take precedence.
            await File.WriteAllTextAsync(Path.Combine(fixture.Home, "config.toml"),
                "[features]\nrequest_permissions_tool = true\ndeferred_executor = true\n");
            connection = client.CreateConnection(fixture.Options(["app-server", "--stdio"]));
            Assert.True(processFactory.Process!.MayPersistCredentials);
            Assert.True(connection.HasUnsettledProcessOwnership);
            await CodexAppServerClient.InitializeConnectionAsync(connection,
                new("harness", "1", "Harness"), TimeSpan.FromSeconds(30), default,
                new(ExperimentalApi: true));
            Assert.Equal(fixture.Home, connection.InitializeResponse!.CodexHome);
            var account = await connection.RequestAsync<CodexAppServerProtocol.GetAccountResponse>(
                CodexAppServerProtocol.AccountReadMethod, new CodexAppServerProtocol.GetAccountParams(false));
            Assert.Null(account.Account);
            Assert.True(account.RequiresOpenaiAuth);
            var catalog = await connection.RequestAsync<CodexAppServerProtocol.ModelListResponse>(
                CodexAppServerProtocol.ModelListMethod,
                new CodexAppServerProtocol.ModelListParams(Limit: 100, IncludeHidden: true));
            Assert.NotEmpty(catalog.Data);
            var model = catalog.Data.First(item => item.InputModalities.Contains("text", StringComparer.Ordinal));
            Assert.All(catalog.Data, item =>
            {
                Assert.NotEmpty(item.SupportedReasoningEfforts);
                Assert.Contains(item.SupportedReasoningEfforts,
                    effort => effort.ReasoningEffort == item.DefaultReasoningEffort);
            });
            var config = await connection.RequestAsync<JsonElement>(CodexAppServerProtocol.ConfigReadMethod,
                new CodexAppServerProtocol.ConfigReadParams(fixture.Home));
            var seededFeatures = config.GetProperty("config").GetProperty("features");
            Assert.True(seededFeatures.GetProperty("request_permissions_tool").GetBoolean());
            Assert.True(seededFeatures.GetProperty("deferred_executor").GetBoolean());
            var policy = (IReadOnlyDictionary<string, JsonElement>)typeof(CodexAppServerRuntime)
                .GetField("IsolatedThreadConfig", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            Assert.False(policy["features.request_permissions_tool"].GetBoolean());
            Assert.False(policy["features.deferred_executor"].GetBoolean());
            using var schema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}");
            var thread = await connection.RequestAsync<CodexAppServerProtocol.ThreadStartResponse>(
                CodexAppServerProtocol.ThreadStartMethod, new CodexAppServerProtocol.ThreadStartParams(
                    Cwd: fixture.Home, Model: model.Id,
                    DynamicTools: [new("function", "harness_native_schema_witness",
                        "Synthetic metadata witness; no invocation is performed.", schema.RootElement)],
                    Config: policy, Environments: [], Ephemeral: true));
            Assert.False(string.IsNullOrWhiteSpace(thread.Thread.Id));
            Assert.Equal(model.ModelName, thread.Model);
            Assert.Equal(fixture.Home, thread.Cwd);
            // No turn/start, account/login/start or inference request is sent.
            await connection.RetireCredentialWriterAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(processFactory.Process!.HasExited);
            Assert.Equal(0, processFactory.Process.ExitCode);
            Assert.False(processFactory.Process.KillCalled);
            Assert.False(connection.HasUnsettledProcessOwnership);
        }
        catch (Exception failure) { primary = failure; }
        // The owned cleanup retains this fixture after a bounded caller wait.
        // It never removes a home beneath an unsettled native process.
        var cleanup = CleanupNativeFixtureAsync(connection, processFactory, fixture);
        try { await cleanup.WaitAsync(TimeSpan.FromSeconds(55)); }
        catch (Exception failure)
        {
            var contextual = new InvalidOperationException(
                $"Native fixture cleanup failed or remains owned; private home: {fixture.Home}", failure);
            primary = primary is null ? contextual : new AggregateException(primary, contextual);
        }
        if (primary is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
    }

    private static async Task<string> HashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
    }

    private static async Task CleanupNativeFixtureAsync(
        CodexAppServerConnection? connection, RecordingNativeFactory factory, NativeFixture fixture)
    {
        var failures = new List<Exception>();
        var process = factory.Process;
        if (connection is not null)
        {
            try { await connection.RetireCredentialWriterAsync(); }
            catch (Exception failure) { failures.Add(failure); }
            try { await connection.DisposeAsync(); }
            catch (Exception failure) { failures.Add(failure); }
            var cleanup = (Task?)typeof(CodexAppServerConnection)
                .GetField("_cleanupTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection);
            if (cleanup is not null)
            {
                try { await cleanup; }
                catch (Exception failure) { failures.Add(failure); }
            }
        }
        var factorySettled = false;
        try { await factory.DisposeAsync(); factorySettled = true; }
        catch (Exception failure) { failures.Add(failure); }
        if (factorySettled && (process is null || process.PhysicalExitObserved && process.Disposed))
        {
            try { fixture.Dispose(); }
            catch (Exception failure) { failures.Add(failure); }
        }
        else failures.Add(new InvalidOperationException("The native fixture remains quarantined; its private home is retained."));
        if (failures.Count != 0) throw new AggregateException(failures);
    }

    private static async Task<(int Exit, string Output)> RunMetadataCommandAsync(
        NativeFixture fixture, CodexAppServerLaunchOptions options)
    {
        var info = CodexAppServerProcessFactory.BuildStartInfo(options, static _ => null);
        var result = await fixture.MetadataProbe.ProbePreparedAsync(info, CancellationToken.None);
        return (result.ExitCode, result.StandardOutput + result.StandardError);
    }

    private sealed class NativeFixture : IDisposable
    {
        internal string Executable { get; }
        internal string Home { get; }
        private readonly string _temporary;
        internal CodexVersionProbe MetadataProbe { get; } = new();
        internal NativeFixture()
        {
            // Release qualification of the pinned binaries, not a code test: runs only when given them.
            var executable = Environment.GetEnvironmentVariable("HARNESS_TEST_CODEX_NATIVE_PATH");
            var root = Environment.GetEnvironmentVariable("HARNESS_TEST_CODEX_NATIVE_HOME_ROOT");
            Assert.SkipWhen(string.IsNullOrEmpty(executable) || string.IsNullOrEmpty(root),
                "Set HARNESS_TEST_CODEX_NATIVE_PATH to the pinned Codex release and HARNESS_TEST_CODEX_NATIVE_HOME_ROOT to a private directory outside /tmp.");
            Executable = executable!;
            Assert.True(Path.IsPathFullyQualified(Executable));
            Assert.True(Path.IsPathFullyQualified(root));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(root));
            var identity = Guid.NewGuid().ToString("N");
            Home = Path.Combine(root, identity);
            _temporary = Path.Combine(root, identity + "-tmp");
            Directory.CreateDirectory(Home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(_temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        internal CodexAppServerLaunchOptions Options(IReadOnlyList<string> arguments) => new(
            Executable, arguments, Home, new Dictionary<string, string?>
            {
                ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
                ["CODEX_HOME"] = Home,
                ["XDG_CONFIG_HOME"] = Home,
                ["XDG_CACHE_HOME"] = Home,
                ["XDG_DATA_HOME"] = Home,
                ["XDG_RUNTIME_DIR"] = Home,
                ["TMPDIR"] = _temporary,
                ["LANG"] = "C.UTF-8",
                ["LC_ALL"] = "C.UTF-8",
                ["SSL_CERT_FILE"] = null,
                ["SSL_CERT_DIR"] = null
            });
        internal async Task RetireMetadataFixtureAsync()
        {
            await MetadataProbe.DisposeAsync();
            Dispose();
        }
        public void Dispose()
        {
            Directory.Delete(Home, recursive: true);
            Directory.Delete(_temporary, recursive: true);
        }
    }

    private sealed class RecordingNativeFactory : ICodexAppServerProcessFactory, IAsyncDisposable
    {
        private readonly CodexAppServerProcessFactory _factory = new();
        internal RecordingNativeProcess? Process { get; private set; }
        public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options) =>
            Process = new(_factory.Start(options));
        public ValueTask DisposeAsync() => _factory.DisposeAsync();
    }

    private sealed class RecordingNativeProcess(ICodexAppServerProcess process) : ICodexAppServerProcess
    {
        public bool MayPersistCredentials => process.MayPersistCredentials;
        private int _physicalExitObserved;
        private int _disposed;
        internal bool KillCalled { get; private set; }
        internal bool PhysicalExitObserved => Volatile.Read(ref _physicalExitObserved) != 0;
        internal bool Disposed => Volatile.Read(ref _disposed) != 0;
        public Stream StandardInput => process.StandardInput;
        public Stream StandardOutput => process.StandardOutput;
        public Stream StandardError => process.StandardError;
        public bool HasExited => process.HasExited;
        public int? ExitCode => process.ExitCode;
        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            await process.WaitForExitAsync(cancellationToken);
            if (!process.HasExited) throw new InvalidOperationException("The real native process did not exit.");
            Volatile.Write(ref _physicalExitObserved, 1);
        }
        public void Kill() { KillCalled = true; process.Kill(); }
        public void CloseStandardInput() => process.CloseStandardInput();
        public async ValueTask DisposeAsync()
        {
            await process.DisposeAsync();
            Volatile.Write(ref _disposed, 1);
        }
    }
}
