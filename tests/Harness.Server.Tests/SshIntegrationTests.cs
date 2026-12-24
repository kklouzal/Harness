using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Renci.SshNet;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// An unprivileged OpenSSH server on loopback, for the current user, with Ed25519 and RSA host keys. Tests add
/// authorized keys as they need them.
/// </summary>
internal sealed class SshdServer : IAsyncDisposable
{
    internal const string SshdPath = "/usr/sbin/sshd";
    private readonly DirectoryInfo _directory;
    private readonly Process _process;
    internal int Port { get; }
    internal string User { get; } = Environment.UserName;
    internal string AuthorizedKeys => Path.Combine(_directory.FullName, "authorized_keys");
    internal string HostKeyPath(string kind) => Path.Combine(_directory.FullName, $"host_{kind}");

    private SshdServer(DirectoryInfo directory, Process process, int port)
    {
        _directory = directory;
        _process = process;
        Port = port;
    }

    internal static bool Available => File.Exists(SshdPath) && File.Exists("/usr/bin/ssh-keygen");

    internal static async Task<SshdServer> StartAsync(string hostKeyKind = "ed25519")
    {
        var directory = Directory.CreateTempSubdirectory("harness-sshd-");
        var hostKey = Path.Combine(directory.FullName, $"host_{hostKeyKind}");
        await RunAsync("/usr/bin/ssh-keygen", "-q", "-t", hostKeyKind, "-N", "", "-f", hostKey);
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "authorized_keys"), "");
        var port = FreePort();
        var config = Path.Combine(directory.FullName, "sshd_config");
        await File.WriteAllTextAsync(config, $"""
            Port {port}
            ListenAddress 127.0.0.1
            HostKey {hostKey}
            AuthorizedKeysFile {Path.Combine(directory.FullName, "authorized_keys")}
            PidFile {Path.Combine(directory.FullName, "sshd.pid")}
            UsePAM no
            StrictModes no
            PasswordAuthentication no
            KbdInteractiveAuthentication no
            """);
        var process = Process.Start(new ProcessStartInfo(SshdPath) { ArgumentList = { "-D", "-e", "-f", config }, RedirectStandardError = true })!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port);
                break;
            }
            catch (SocketException) when (DateTime.UtcNow < deadline && !process.HasExited) { await Task.Delay(50); }
        }
        return new SshdServer(directory, process, port);
    }

    internal async Task AuthorizeAsync(string publicKeyLine) => await File.AppendAllTextAsync(AuthorizedKeys, publicKeyLine + "\n");

    internal async Task<string> FingerprintAsync(string kind = "ed25519")
    {
        var output = await RunAsync("/usr/bin/ssh-keygen", "-l", "-E", "sha256", "-f", HostKeyPath(kind) + ".pub");
        return output.Split(' ')[1];
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static async Task<string> RunAsync(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{file} failed: {await process.StandardError.ReadToEndAsync()}");
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        await _process.WaitForExitAsync();
        _process.Dispose();
        try { _directory.Delete(recursive: true); } catch (IOException) { }
    }
}

/// <summary>The sidecar's real relay route on a Unix socket, behind the same bearer check as the runtime host.</summary>
internal sealed class RelayRuntime : IExecRuntime, IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly DirectoryInfo _directory;
    internal string SocketPath { get; }
    internal const string Token = "relay-test-token-0123456789abcdef0123456789";
    internal int Opened;

    private RelayRuntime(WebApplication app, DirectoryInfo directory, string socketPath)
    {
        _app = app;
        _directory = directory;
        SocketPath = socketPath;
    }

    internal static async Task<RelayRuntime> StartAsync()
    {
        var directory = Directory.CreateTempSubdirectory("harness-relay-");
        var socket = Path.Combine(directory.FullName, "runtime.sock");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socket, listen => listen.Protocols = HttpProtocols.Http1));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.Authorization.ToString() != $"Bearer {Token}")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        TcpRelay.Map(app);
        await app.StartAsync();
        return new RelayRuntime(app, directory, socket);
    }

    public async Task<(Stream? Stream, TcpRelay.Failure? Failure)> OpenTcpRelayAsync(string host, int port, TimeSpan connectTimeout,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Opened);
        return await TcpRelay.OpenAsync(SocketPath, $"Bearer {Token}", host, port, connectTimeout, cancellationToken);
    }

    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
        Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
        PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset,
        int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { _directory.Delete(recursive: true); } catch (IOException) { }
    }
}

public sealed class SshIntegrationTests
{
    private static SshHostRecord Host(SshdServer server, string address = "127.0.0.1", SshHostKeyPin? pin = null, int? port = null) => new(
        Guid.NewGuid(), "test-host", address, port ?? server.Port, server.User, Guid.NewGuid(), "test-key", "linux", ["test"], "", true,
        pin, null, null, null, null, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static async Task<(PrivateKeyFile Key, SshKeys.PublicKey Public)> AuthorizedKeyAsync(SshdServer server, string kind = SshKeys.GenerateEd25519)
    {
        var (material, publicKey) = SshKeys.Generate(kind);
        await server.AuthorizeAsync(publicKey.Line);
        return (SshKeys.Open(material), publicKey);
    }

    private static async Task<SshHostKeyPin> PinAsync(SshSessions sessions, RelayRuntime runtime, SshHostRecord host, PrivateKeyFile key)
    {
        var (client, check, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
        Assert.Null(failure);
        client!.Dispose();
        return new(check.Algorithm!, check.Key!, check.Fingerprint!, DateTimeOffset.UtcNow);
    }

    private static (SshProxyRelay Relay, SshSessions Sessions) Sessions()
    {
        var relay = new SshProxyRelay(NullLogger<SshProxyRelay>.Instance);
        return (relay, new SshSessions(relay));
    }

    [Fact]
    public async Task RunsThroughTheRelayWithExitCodeStdoutAndStderr()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (key, _) = await AuthorizedKeyAsync(server);
        var pin = await PinAsync(sessions, runtime, Host(server), key);
        Assert.Equal(await server.FingerprintAsync(), pin.Fingerprint);
        Assert.Equal("ssh-ed25519", pin.Algorithm);

        var host = Host(server, pin: pin);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, host, key, check => check.Key!.AsSpan().SequenceEqual(pin.Key), CancellationToken.None);
        Assert.Null(failure);
        using (client)
        {
            var outcome = await SshSessions.ExecuteAsync(client!, host, "printf 'out\\n'; printf 'err\\n' >&2; exit 7", TimeSpan.FromSeconds(30), 4096, 1024, CancellationToken.None);
            Assert.Equal(SshStatuses.Ok, outcome.Status);
            Assert.Equal(7, outcome.ExitCode);
            Assert.Equal("out\n", outcome.Stdout!.Text);
            Assert.Equal("err\n", outcome.Stderr!.Text);
            Assert.False(outcome.Stdout.Truncated);
        }
        Assert.Equal(2, runtime.Opened);
    }

    [Fact]
    public async Task AChangedHostKeyIsRefusedBeforeAuthentication()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (key, _) = await AuthorizedKeyAsync(server);
        var wrong = new SshHostKeyPin("ssh-ed25519", new byte[51], "SHA256:" + new string('A', 43), DateTimeOffset.UtcNow);
        var host = Host(server, pin: wrong);
        var (client, check, failure) = await sessions.ConnectAsync(runtime, host, key,
            observed => observed.Key!.AsSpan().SequenceEqual(wrong.Key), CancellationToken.None);
        Assert.Null(client);
        Assert.Equal(SshStatuses.HostKeyChanged, failure!.Status);
        Assert.Equal(false, failure.Executed);
        Assert.Equal(await server.FingerprintAsync(), check.Fingerprint);
        Assert.Contains(check.Fingerprint!, failure.Error);
    }

    [Fact]
    public async Task AnUnauthorizedKeyReportsAuthRefused()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (material, _) = SshKeys.Generate(SshKeys.GenerateEd25519);
        using var key = SshKeys.Open(material);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, Host(server), key, _ => true, CancellationToken.None);
        Assert.Null(client);
        Assert.Equal(SshStatuses.AuthRefused, failure!.Status);
        Assert.Contains("test-key", failure.Error);
    }

    [Fact]
    public async Task ARefusedPortIsUnreachableWithTheRelaysReason()
    {
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (material, _) = SshKeys.Generate(SshKeys.GenerateEd25519);
        using var key = SshKeys.Open(material);
        var host = new SshHostRecord(Guid.NewGuid(), "closed", "127.0.0.1", SshdServer.FreePort(), "nobody", Guid.NewGuid(), "k", "linux", [], "", true,
            null, null, null, null, null, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
        Assert.Null(client);
        Assert.Equal(SshStatuses.Unreachable, failure!.Status);
        Assert.Contains("refused", failure.Error);
        Assert.True(failure.Retryable);
    }

    [Fact]
    public async Task AnUnresolvableNameIsUnreachable()
    {
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (material, _) = SshKeys.Generate(SshKeys.GenerateEd25519);
        using var key = SshKeys.Open(material);
        var host = new SshHostRecord(Guid.NewGuid(), "nowhere", "does-not-exist.invalid", 22, "nobody", Guid.NewGuid(), "k", "linux", [], "", true,
            null, null, null, null, null, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var (_, _, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
        Assert.Equal(SshStatuses.Unreachable, failure!.Status);
        Assert.Contains("does not resolve", failure.Error);
    }

    [Fact]
    public async Task ATimeoutClosesTheChannelAndKeepsPartialOutput()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (key, _) = await AuthorizedKeyAsync(server);
        var host = Host(server);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
        Assert.Null(failure);
        using (client)
        {
            var started = Stopwatch.StartNew();
            var outcome = await SshSessions.ExecuteAsync(client!, host, "echo started; sleep 30", TimeSpan.FromSeconds(2), 4096, 1024, CancellationToken.None);
            Assert.Equal(SshStatuses.TimedOut, outcome.Status);
            Assert.Equal(true, outcome.Executed);
            Assert.Equal("started\n", outcome.Stdout!.Text);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), started.Elapsed.ToString());
        }
    }

    [Fact]
    public async Task ACancelledCommandIsReportedAsMayHaveRun()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (key, _) = await AuthorizedKeyAsync(server);
        var host = Host(server);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
        Assert.Null(failure);
        using (client)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var started = Stopwatch.StartNew();
            var outcome = await SshSessions.ExecuteAsync(client!, host, "echo started; sleep 30", TimeSpan.FromSeconds(60), 4096, 1024, cancel.Token);
            Assert.Equal(SshStatuses.Cancelled, outcome.Status);
            Assert.Equal("unknown", outcome.Executed);
            Assert.Equal("started\n", outcome.Stdout!.Text);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), started.Elapsed.ToString());
        }
    }

    [Fact]
    public async Task ACommandEndedBySignalReportsTheSignal()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (key, _) = await AuthorizedKeyAsync(server);
        var host = Host(server);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
        Assert.Null(failure);
        using (client)
        {
            var outcome = await SshSessions.ExecuteAsync(client!, host, "kill -KILL $$", TimeSpan.FromSeconds(30), 4096, 1024, CancellationToken.None);
            Assert.Equal(SshStatuses.Ok, outcome.Status);
            Assert.Equal(true, outcome.Executed);
            Assert.Null(outcome.ExitCode);
            Assert.Equal("KILL", outcome.ExitSignal);
        }
    }

    // A host whose call fails unexpectedly (here: the key cannot be read from an unreachable database) is that host's
    // result, executed false; the fleet call still reports every host instead of failing as a whole.
    [Fact]
    public async Task AnUnexpectedFailureBecomesThatHostsResult()
    {
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var store = new SshStore($"Host=127.0.0.1;Port={SshdServer.FreePort()};Username=nobody;Password=x;Database=none;Timeout=2;Pooling=false");
        var ssh = new SshService(store, new CredentialProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), sessions,
            NullLogger<SshService>.Instance);
        var pin = new SshHostKeyPin("ssh-ed25519", new byte[51], "SHA256:" + new string('A', 43), DateTimeOffset.UtcNow);
        SshHostRecord Ready(string name) => new(Guid.NewGuid(), name, "127.0.0.1", 22, "nobody", Guid.NewGuid(), "k", "linux", ["fleet"], "",
            true, pin, null, null, null, null, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var hosts = new[] { Ready("one"), Ready("two") };
        Assert.True(SshTool.TryParseArguments("""{"action":"run","targets":["tag:fleet"],"command":"true"}""", out var arguments, out var error), error);
        var (content, success) = await SshTool.RunAsync(ssh, runtime, Guid.NewGuid(), hosts, arguments!, CancellationToken.None);
        Assert.False(success);
        var results = System.Text.Json.JsonDocument.Parse(content).RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(["one", "two"], results.Select(result => result.GetProperty("host").GetString()));
        Assert.All(results, result =>
        {
            Assert.Equal(SshStatuses.SshFailed, result.GetProperty("status").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.False, result.GetProperty("executed").ValueKind);
            Assert.Contains("Nothing was run", result.GetProperty("error").GetString());
        });
        Assert.Equal(0, runtime.Opened);
    }

    [Fact]
    public async Task LargeOutputKeepsHeadAndTailWithinTheBudget()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (key, _) = await AuthorizedKeyAsync(server);
        var host = Host(server);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
        Assert.Null(failure);
        using (client)
        {
            var outcome = await SshSessions.ExecuteAsync(client!, host, "echo FIRST; head -c 5000000 /dev/zero | tr '\\0' x; echo; echo LAST",
                TimeSpan.FromSeconds(60), 3000, 1000, CancellationToken.None);
            Assert.Equal(SshStatuses.Ok, outcome.Status);
            Assert.True(outcome.Stdout!.Truncated);
            Assert.StartsWith("FIRST\n", outcome.Stdout.Text);
            Assert.EndsWith("\nLAST\n", outcome.Stdout.Text);
            Assert.Equal(5_000_000 + "FIRST\n".Length + "\nLAST\n".Length, outcome.Stdout.TotalBytes);
            Assert.True(Encoding.UTF8.GetByteCount(outcome.Stdout.Text) < 3200);
        }
    }

    [Fact]
    public async Task RsaHostKeysPinAndRestrictToTheirFamily()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        await using var server = await SshdServer.StartAsync("rsa");
        await using var runtime = await RelayRuntime.StartAsync();
        var (relay, sessions) = Sessions();
        await using var _ = relay;
        var (key, _) = await AuthorizedKeyAsync(server, SshKeys.GenerateRsa);
        var pin = await PinAsync(sessions, runtime, Host(server), key);
        Assert.Equal("ssh-rsa", pin.Algorithm);
        Assert.Equal(await server.FingerprintAsync("rsa"), pin.Fingerprint);
        var (client, _, failure) = await sessions.ConnectAsync(runtime, Host(server, pin: pin), key,
            check => check.Key!.AsSpan().SequenceEqual(pin.Key), CancellationToken.None);
        Assert.Null(failure);
        client!.Dispose();
    }

    [Fact]
    public async Task TheRelayRefusesAWrongTicketAndASecondUse()
    {
        await using var runtime = await RelayRuntime.StartAsync();
        await using var relay = new SshProxyRelay(NullLogger<SshProxyRelay>.Instance);
        var ticket = relay.Issue(runtime, "127.0.0.1", 22, TimeSpan.FromSeconds(5));
        Assert.Equal(1, await Socks5AuthAsync(relay.Port, ticket.User, "wrong"));
        // The failed attempt consumed the ticket: the right password no longer works either.
        Assert.Equal(1, await Socks5AuthAsync(relay.Port, ticket.User, ticket.Password));
        var second = relay.Issue(runtime, "127.0.0.1", 22, TimeSpan.FromSeconds(5));
        Assert.Equal(0, await Socks5AuthAsync(relay.Port, second.User, second.Password));
        Assert.Equal(0, runtime.Opened);
    }

    [Fact]
    public async Task TheRelayRefusesADestinationOtherThanTheTickets()
    {
        await using var runtime = await RelayRuntime.StartAsync();
        await using var relay = new SshProxyRelay(NullLogger<SshProxyRelay>.Instance);
        var ticket = relay.Issue(runtime, "127.0.0.1", 22, TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, relay.Port);
        var stream = client.GetStream();
        await AuthenticateAsync(stream, ticket.User, ticket.Password);
        await stream.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, 0, 23 });
        var reply = new byte[10];
        await stream.ReadExactlyAsync(reply);
        Assert.Equal(2, reply[1]);
        Assert.Equal(0, runtime.Opened);
    }

    [Fact]
    public async Task TheSidecarRouteRefusesWithoutTheControlToken()
    {
        await using var runtime = await RelayRuntime.StartAsync();
        var (stream, failure) = await TcpRelay.OpenAsync(runtime.SocketPath, "Bearer wrong-token-0123456789abcdef0123456789", "127.0.0.1", 22,
            TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Null(stream);
        Assert.Equal(TcpRelay.Codes.RuntimeRefused, failure!.Code);
    }

    [Theory]
    [InlineData("", 22)]
    [InlineData("host name", 22)]
    [InlineData("127.0.0.1", 0)]
    [InlineData("127.0.0.1", 65536)]
    [InlineData("fe80::1%eth0", 22)]
    [InlineData("-leading.example", 22)]
    public void InvalidTargetsAreRefused(string host, int port) => Assert.False(TcpRelay.IsValidTarget(host, port));

    [Theory]
    [InlineData("router.lan", 22)]
    [InlineData("172.16.8.1", 2222)]
    [InlineData("::1", 22)]
    [InlineData("a-b.c-d.example.", 22)]
    public void ValidTargetsAreAccepted(string host, int port) => Assert.True(TcpRelay.IsValidTarget(host, port));

    private static async Task<int> Socks5AuthAsync(int port, string user, string password)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        return await AuthenticateAsync(client.GetStream(), user, password);
    }

    private static async Task<int> AuthenticateAsync(NetworkStream stream, string user, string password)
    {
        await stream.WriteAsync(new byte[] { 5, 1, 2 });
        var method = new byte[2];
        await stream.ReadExactlyAsync(method);
        Assert.Equal(2, method[1]);
        var request = new List<byte> { 1, (byte)user.Length };
        request.AddRange(Encoding.ASCII.GetBytes(user));
        request.Add((byte)password.Length);
        request.AddRange(Encoding.ASCII.GetBytes(password));
        await stream.WriteAsync(request.ToArray());
        var status = new byte[2];
        await stream.ReadExactlyAsync(status);
        return status[1];
    }
}
