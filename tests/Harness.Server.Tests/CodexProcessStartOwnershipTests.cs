using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Harness.Server.Tests;

[SupportedOSPlatform("linux")]
public sealed class CodexProcessStartOwnershipTests
{
    [Fact]
    public async Task ActualRedirectDecoderFailureOccursAfterChildAssociation()
    {
        using var fixture = new ChildFixture();
        using var process = new Process { StartInfo = fixture.Info() };
        process.StartInfo.StandardOutputEncoding = new FailingDecoderEncoding();
        try
        {
            Assert.Throws<InvalidOperationException>(() => process.Start());
            Assert.True(process.Id > 0);
            Assert.False(process.HasExited);
            // This public stream exists before the failing stdout decoder.
            process.StandardInput.Close();
            await fixture.WaitForAsync("eof");
        }
        finally
        {
            fixture.Release();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, process.ExitCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task FailedAppServerStartIsOwnedUntilActualExitAndOnlyNormalExitCanRejoin(int exitCode)
    {
        using var fixture = new ChildFixture(exitCode);
        var starts = 0;
        var factory = new CodexAppServerProcessFactory(info =>
        {
            if (++starts == 1) info.StandardOutputEncoding = new FailingDecoderEncoding();
        });
        var failure = Assert.Throws<CodexAppServerProcessStartupException>(() => factory.Start(fixture.Options()));
        try
        {
            var owner = failure.RetainedOwnership!;
            var process = (Process)owner.GetType().GetProperty("Process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
            Assert.True(process.Id > 0);
            await fixture.WaitForAsync("eof");
            Assert.False(process.HasExited);
            Assert.False(failure.Retirement.IsCompleted);
            Assert.Throws<CodexAppServerProcessStartupException>(() => factory.Start(fixture.Options()));
            Assert.Equal(1, starts);
            fixture.Release();
            await failure.Retirement.WaitAsync(TimeSpan.FromSeconds(10));
            if (exitCode == 0)
            {
                var replacement = factory.Start(fixture.Options());
                replacement.CloseStandardInput();
                var stdout = replacement.StandardOutput.CopyToAsync(Stream.Null);
                var stderr = replacement.StandardError.CopyToAsync(Stream.Null);
                await replacement.WaitForExitAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
                await Task.WhenAll(stdout, stderr);
                await replacement.DisposeAsync();
                Assert.Equal(2, starts);
            }
            else
            {
                Assert.Throws<CodexAppServerProcessStartupException>(() => factory.Start(fixture.Options()));
                Assert.Equal(1, starts);
            }
        }
        finally
        {
            fixture.Release();
            await failure.Retirement.WaitAsync(TimeSpan.FromSeconds(10));
            if (exitCode == 0) await factory.DisposeAsync();
            else await Assert.ThrowsAsync<CodexAppServerProcessStartupException>(() => factory.DisposeAsync().AsTask());
        }
    }

    [Fact]
    public async Task VersionProbeOwnsPostSpawnSetupFailureAndCanReuseOnlyAfterPhysicalCleanup()
    {
        using var fixture = new ChildFixture();
        await using var probe = new CodexVersionProbe();
        var info = fixture.Info();
        var associated = 0;
        info.StandardOutputEncoding = new FailingDecoderEncoding(() =>
        {
            var owner = typeof(CodexVersionProbe).GetField("_owned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(probe)!;
            associated = ((Process)owner.GetType().GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!).Id;
        });
        var failure = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => probe.ProbePreparedAsync(info, default));
        Assert.True(associated > 0);
        Assert.Contains("synthetic post-spawn decoder failure", failure.ToString(), StringComparison.Ordinal);
        fixture.Release();
        var recoveredInfo = CodexAppServerProcessFactory.BuildStartInfo(new(
            "/bin/sh", ["-c", "printf recovered"], fixture.Home,
            new Dictionary<string, string?> { ["CODEX_HOME"] = fixture.Home }), static _ => null);
        var recovered = await probe.ProbePreparedAsync(recoveredInfo, default);
        Assert.Equal(0, recovered.ExitCode);
        Assert.Equal("recovered", recovered.StandardOutput);
        Assert.Null(typeof(CodexVersionProbe).GetField("_owned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(probe));
    }

    [Fact]
    public async Task ManagedLoginStartupFailureKeepsDurablePendingEvenAfterQualifiedProcessRetirement()
    {
        using var fixture = new ChildFixture();
        var settings = new CodexSettings(fixture.Script, fixture.Home, CodexSettings.DefaultRequiredVersion);
        var factory = new CodexAppServerProcessFactory(info => info.StandardOutputEncoding = new FailingDecoderEncoding());
        var scope = new CodexAuthenticationScopeStore(settings);
        Assert.Equal(0, await scope.ReadGenerationAsync());
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        var service = new CodexAccountService(host, settings, TimeProvider.System, scope);
        try
        {
            var failure = await Assert.ThrowsAsync<CodexAppServerProcessStartupException>(() => service.StartDeviceCodeLoginAsync());
            await fixture.WaitForAsync("eof");
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => scope.ReadGenerationAsync());
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => new CodexAuthenticationScopeStore(settings).ReadGenerationAsync());
            fixture.Release();
            await failure.Retirement.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => scope.ReadGenerationAsync());
        }
        finally
        {
            fixture.Release();
            await factory.DisposeAsync();
            await service.DisposeAsync();
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task FailedStartClosesExposedOutputPipeOnlyAfterItsReaderAndActualChildSettle()
    {
        using var fixture = new ChildFixture();
        SafePipeHandle? outputHandle = null;
        CodexAppServerProcessFactory? factory = null;
        factory = new(info => info.StandardErrorEncoding = new FailingDecoderEncoding(() =>
        {
            var owner = typeof(CodexAppServerProcessFactory).GetField("_failedStart", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(factory)!;
            var process = (Process)owner.GetType().GetProperty("Process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
            outputHandle = Assert.IsAssignableFrom<PipeStream>(process.StandardOutput.BaseStream).SafePipeHandle;
        }));
        var failure = Assert.Throws<CodexAppServerProcessStartupException>(() => factory.Start(fixture.Options()));
        try
        {
            await fixture.WaitForAsync("eof");
            Assert.False(outputHandle!.IsClosed);
            fixture.Release();
            await failure.Retirement.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(outputHandle.IsClosed);
        }
        finally { fixture.Release(); await factory.DisposeAsync(); }
    }

    [Fact]
    public async Task SuccessfulProcessWrapperClosesAllExposedPipesAfterActualExitAndConsumerJoins()
    {
        using var fixture = new ChildFixture();
        await using var factory = new CodexAppServerProcessFactory();
        var process = factory.Start(fixture.Options());
        var input = Assert.IsAssignableFrom<PipeStream>(process.StandardInput);
        var output = Assert.IsAssignableFrom<PipeStream>(process.StandardOutput);
        var error = Assert.IsAssignableFrom<PipeStream>(process.StandardError);
        var inputHandle = input.SafePipeHandle;
        var outputHandle = output.SafePipeHandle;
        var errorHandle = error.SafePipeHandle;
        var stdout = output.CopyToAsync(Stream.Null);
        var stderr = error.CopyToAsync(Stream.Null);
        try
        {
            process.CloseStandardInput();
            await fixture.WaitForAsync("eof");
            Assert.False(outputHandle.IsClosed);
            Assert.False(errorHandle.IsClosed);
        }
        finally
        {
            fixture.Release();
            await process.WaitForExitAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
            await Task.WhenAll(stdout, stderr);
            await process.DisposeAsync();
        }
        Assert.True(inputHandle.IsClosed);
        Assert.True(outputHandle.IsClosed);
        Assert.True(errorHandle.IsClosed);
    }

    [Fact]
    public async Task VersionProbeClosesExternallyHeldPipesAfterReadersAndControlsRetire()
    {
        using var fixture = new ChildFixture();
        await using var probe = new CodexVersionProbe();
        var info = CodexAppServerProcessFactory.BuildStartInfo(new(
            "/bin/sh", ["-c", "printf ready >\"$CODEX_HOME/ready\"; while [ ! -f \"$CODEX_HOME/release\" ]; do sleep 0.01; done; printf metadata"],
            fixture.Home, new Dictionary<string, string?> { ["CODEX_HOME"] = fixture.Home }), static _ => null);
        var operation = probe.ProbePreparedAsync(info, default);
        await fixture.WaitForAsync("ready");
        var owner = typeof(CodexVersionProbe).GetField("_owned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(probe)!;
        var process = (Process)owner.GetType().GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        var inputHandle = Assert.IsAssignableFrom<PipeStream>(process.StandardInput.BaseStream).SafePipeHandle;
        var outputHandle = Assert.IsAssignableFrom<PipeStream>(process.StandardOutput.BaseStream).SafePipeHandle;
        var errorHandle = Assert.IsAssignableFrom<PipeStream>(process.StandardError.BaseStream).SafePipeHandle;
        try
        {
            Assert.False(outputHandle.IsClosed);
            Assert.False(errorHandle.IsClosed);
        }
        finally { fixture.Release(); await operation; }
        Assert.True(inputHandle.IsClosed);
        Assert.True(outputHandle.IsClosed);
        Assert.True(errorHandle.IsClosed);
    }

    private sealed class FailingDecoderEncoding(Action? afterSpawn = null) : UTF8Encoding
    {
        public override Decoder GetDecoder()
        {
            afterSpawn?.Invoke();
            throw new InvalidOperationException("synthetic post-spawn decoder failure");
        }
    }

    private sealed class ChildFixture : IDisposable
    {
        internal string Home { get; } = Directory.CreateTempSubdirectory("harness-codex-start-owner-").FullName;
        internal string Script { get; }
        private readonly int _exitCode;
        internal ChildFixture(int exitCode = 0)
        {
            _exitCode = exitCode;
            Script = Path.Combine(Home, "synthetic-native");
            File.WriteAllText(Script,
                "#!/bin/sh\ncat >/dev/null\nprintf eof >\"$CODEX_HOME/eof\"\nwhile [ ! -f \"$CODEX_HOME/release\" ]; do sleep 0.01; done\nexit \"${SYNTHETIC_EXIT_CODE:-0}\"\n");
            File.SetUnixFileMode(Script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        internal CodexAppServerLaunchOptions Options() => new(Script, [], Home,
            new Dictionary<string, string?> { ["CODEX_HOME"] = Home, ["SYNTHETIC_EXIT_CODE"] = _exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        internal ProcessStartInfo Info() => CodexAppServerProcessFactory.BuildStartInfo(Options(), static _ => null);
        internal void Release() => File.WriteAllText(Path.Combine(Home, "release"), "release");
        internal async Task WaitForAsync(string file)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(Path.Combine(Home, file))) await Task.Delay(10, deadline.Token);
        }
        public void Dispose() => Directory.Delete(Home, recursive: true);
    }
}
