using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

// The worker as its image starts it: the real entry point, PID 1 of its own PID namespace, the fixed in-container paths,
// and an environment holding nothing but its identity. bubblewrap provides the namespaces; a real Pod's mounts and
// security context are staging's. CLIs here are the fake ones, since the pinned binaries are not on this host.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class NativeWorkerProcessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hnw-p-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _generation = Guid.NewGuid();
    private const string PodUid = "pod-process";

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }

    private static string? Find(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
        .Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);

    private static string ServerOutput()
    {
        var directory = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(directory, "src", "Harness.Server")))
            directory = Path.GetDirectoryName(directory) ?? throw new InvalidOperationException("Repository root not found.");
        // The build these tests belong to: bin/<configuration>/<framework>.
        var framework = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        return Path.Combine(directory, "src", "Harness.Server", "bin", framework.Parent!.Name, framework.Name);
    }

    private ProcessStartInfo Start(bool pidOne, string? role = null, UnixFileMode? nativeMode = null)
    {
        var bubblewrap = Find("bwrap");
        Assert.SkipWhen(bubblewrap is null, "bubblewrap provides the worker's PID namespace on this host.");
        var dotnet = Find("dotnet");
        Assert.SkipWhen(dotnet is null, "The dotnet host is not on PATH.");
        dotnet = File.ResolveLinkTarget(dotnet!, returnFinalTarget: true)?.FullName ?? dotnet;
        var control = Directory.CreateDirectory(Path.Combine(_root, "control")).FullName;
        var native = Directory.CreateDirectory(Path.Combine(_root, "native")).FullName;
        var binary = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        foreach (var directory in new[] { control, native }) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (nativeMode is { } mode) File.SetUnixFileMode(native, mode);
        File.WriteAllText(Path.Combine(control, "token"), new string('t', 44));
        foreach (var (name, script) in new[] { ("claude", FakeCliScripts.Claude), ("codex", FakeCliScripts.Codex), ("codex-code-mode-host", "#!/bin/sh\necho 'Usage: codex-code-mode-host [options]'\n") })
        {
            File.WriteAllText(Path.Combine(binary, name), script);
            File.SetUnixFileMode(Path.Combine(binary, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var start = new ProcessStartInfo(bubblewrap!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        var arguments = new List<string> { "--clearenv", "--unshare-pid", "--die-with-parent", "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc",
            "--tmpfs", "/tmp", "--tmpfs", "/run", "--bind", control, OwnerRuntimeSettings.NativeControlInPod,
            "--tmpfs", "/var/lib", "--bind", native, NativeWorkerHost.DefaultNativeRoot,
            "--ro-bind", ServerOutput(), "/tmp/app", "--tmpfs", "/usr/local/bin" };
        if (pidOne) arguments.Add("--as-pid-1");
        foreach (var name in new[] { "claude", "codex", "codex-code-mode-host" })
            arguments.AddRange(["--ro-bind", Path.Combine(binary, name), "/usr/local/bin/" + name]);
        foreach (var (name, value) in new[]
        {
            ("HARNESS_RUNTIME_OWNER", _owner.ToString("D")), ("HARNESS_RUNTIME_GENERATION", _generation.ToString("D")), ("HARNESS_RUNTIME_POD_UID", PodUid),
            ("ASPNETCORE_HTTP_PORTS", ""), ("PATH", "/usr/bin:/bin"), ("DOTNET_ROOT", Path.GetDirectoryName(dotnet)!)
        })
            arguments.AddRange(["--setenv", name, value]);
        if (role is not null) arguments.AddRange(["--setenv", OwnerPodTemplate.RoleEnvironmentVariable, role]);
        arguments.AddRange(["--chdir", "/tmp/app", dotnet, "/tmp/app/Harness.Server.dll", NativeWorkerHost.InvocationArgument]);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static int? WorkerPid(int bubblewrap)
    {
        var pending = new Stack<int>([bubblewrap]);
        while (pending.TryPop(out var pid))
        {
            var directory = $"/proc/{pid}";
            if (!Directory.Exists(directory)) continue;
            var line = File.ReadLines($"{directory}/status").FirstOrDefault(item => item.StartsWith("NSpid:", StringComparison.Ordinal));
            var spaces = line?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (spaces.Length == 3 && spaces[^1] == "1") return pid;
            foreach (var task in Directory.GetDirectories($"{directory}/task"))
                foreach (var child in File.ReadAllText(Path.Combine(task, "children")).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    pending.Push(int.Parse(child, System.Globalization.CultureInfo.InvariantCulture));
        }
        return null;
    }

    [Fact]
    public async Task TheEntryPointStartsAsPidOneWithOnlyItsIdentityAndStopsOnTermination()
    {
        using var process = Process.Start(Start(pidOne: true))!;
        var logs = new[] { process.StandardOutput.ReadToEndAsync(Token), process.StandardError.ReadToEndAsync(Token) };
        var socket = Path.Combine(_root, "control", OwnerRuntimeSettings.SocketFileName);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(socket))
        {
            if (process.HasExited)
            {
                var output = await logs[0] + await logs[1];
                Assert.SkipWhen(output.Contains("bwrap:", StringComparison.Ordinal), "This host does not allow the namespaces bubblewrap needs: " + output);
                Assert.Fail("The worker exited during startup: " + output);
            }
            Assert.True(DateTime.UtcNow < deadline, "The worker did not create its socket.");
            await Task.Delay(50, Token);
        }
        try
        {
            using var client = new NativeWorkerClient(socket, Path.Combine(_root, "control", "token"));
            var identity = await client.HandshakeAsync(Guid.NewGuid(), _owner, _generation, PodUid, Token);
            Assert.Equal(_owner, identity.Owner);
            // The evidence of its end that a closed listener alone is not: held for as long as this process lives.
            Assert.True(ComponentLifetime.IsHeld(Path.Combine(_root, "control")));
            Assert.Equal(CodexSettings.DefaultRequiredVersion, identity.CodexVersion);
            Assert.False((await client.GetStateAsync(Token)).HasLiveWork);

            // A launch through the production worker, with its fixed home under the mount: this owner's, and no one else's.
            var status = await client.ReadAuthenticationAsync(new(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid()), Token);
            Assert.False(status.Authenticated);
            var launch = File.ReadAllLines(Path.Combine(_root, "native", "claude", "launches.jsonl"))[0];
            Assert.Contains(NativeWorkerHost.DefaultNativeRoot + "/claude", launch, StringComparison.Ordinal);
            // Nothing it was given and nothing it launched carries a database, secret or workspace setting.
            Assert.DoesNotContain("\"inherited\": true", launch, StringComparison.Ordinal);

            var pid = WorkerPid(process.Id);
            Assert.NotNull(pid);
            // The termination the kubelet sends: it exits on its own, and a refused socket is the evidence the coordinator relies on.
            using (var kill = Process.Start("kill", ["-TERM", pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)])) await kill.WaitForExitAsync(Token);
            await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(40), Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.False(File.Exists(socket));
    }

    // The role is what the sign-in Pod's template sets and what the policy pins: the real entry point takes it from there and nowhere else.
    [Fact]
    public async Task TheEntryPointTakesItsRoleFromItsEnvironment()
    {
        using var process = Process.Start(Start(pidOne: true, OwnerPodTemplate.RoleSignIn))!;
        var logs = new[] { process.StandardOutput.ReadToEndAsync(Token), process.StandardError.ReadToEndAsync(Token) };
        var socket = Path.Combine(_root, "control", OwnerRuntimeSettings.SocketFileName);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(socket))
        {
            if (process.HasExited)
            {
                var output = await logs[0] + await logs[1];
                Assert.SkipWhen(output.Contains("bwrap:", StringComparison.Ordinal), "This host does not allow the namespaces bubblewrap needs: " + output);
                Assert.Fail("The worker exited during startup: " + output);
            }
            Assert.True(DateTime.UtcNow < deadline, "The worker did not create its socket.");
            await Task.Delay(50, Token);
        }
        try
        {
            using var refused = new NativeWorkerClient(socket, Path.Combine(_root, "control", "token"));
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => refused.HandshakeAsync(Guid.NewGuid(), _owner, _generation, PodUid, Token));
            using var client = new NativeWorkerClient(socket, Path.Combine(_root, "control", "token"));
            Assert.Equal(OwnerPodTemplate.RoleSignIn, (await client.HandshakeAsync(Guid.NewGuid(), _owner, _generation, PodUid, Token, OwnerPodTemplate.RoleSignIn)).Role);
            var call = new NativeCall(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid(), BrowserSessionId: Guid.NewGuid());
            var challenge = await client.StartLoginAsync(call, Token);
            await client.CancelLoginAsync(call, challenge.LoginId, Token);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    [Fact]
    public async Task TheEntryPointRefusesARoleItDoesNotKnow()
    {
        using var process = Process.Start(Start(pidOne: true, "anything-else"))!;
        var output = process.StandardOutput.ReadToEndAsync(Token);
        var errors = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        var text = await output + await errors;
        Assert.SkipWhen(text.Contains("bwrap:", StringComparison.Ordinal), "This host does not allow the namespaces bubblewrap needs: " + text);
        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("role is invalid", text, StringComparison.Ordinal);
    }

    // AC44: a server that made the owner's native leaf a link to a shared host directory, like the node's /tmp, gets a worker that refuses it
    // before it writes or launches anything there.
    [Fact]
    public async Task TheEntryPointRefusesAHomeThatIsNotItsPrivateDirectory()
    {
        const UnixFileMode shared = UnixFileMode.StickyBit | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        using var process = Process.Start(Start(pidOne: true, nativeMode: shared))!;
        var output = process.StandardOutput.ReadToEndAsync(Token);
        var errors = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        var text = await output + await errors;
        Assert.SkipWhen(text.Contains("bwrap:", StringComparison.Ordinal), "This host does not allow the namespaces bubblewrap needs: " + text);
        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("native home must be a private directory", text, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "native")));
        Assert.False(File.Exists(Path.Combine(_root, "control", OwnerRuntimeSettings.SocketFileName)));
    }

    // Refused sockets count as termination evidence only because the worker is its container's PID 1.
    [Fact]
    public async Task TheEntryPointRefusesToRunAsAnythingButPidOne()
    {
        using var process = Process.Start(Start(pidOne: false))!;
        var output = process.StandardOutput.ReadToEndAsync(Token);
        var errors = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        var text = await output + await errors;
        Assert.SkipWhen(text.Contains("bwrap:", StringComparison.Ordinal), "This host does not allow the namespaces bubblewrap needs: " + text);
        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("must own PID 1", text, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "control", OwnerRuntimeSettings.SocketFileName)));
    }
}
