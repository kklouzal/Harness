using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using ConnectionInfo = Renci.SshNet.ConnectionInfo;

/// <summary>What one host did with one call (docs/design/ssh-implementation.md section 5).</summary>
internal sealed record SshHostOutcome(string Status, object Executed, int? ExitCode = null, string? ExitSignal = null,
    SshCapture? Stdout = null, SshCapture? Stderr = null, string? Error = null, bool Retryable = false, long DurationMs = 0);

/// <summary>The result of a Devices Test (section 4).</summary>
internal sealed record SshTestOutcome(string Status, string? HostKeyAlgorithm, string? HostKeyFingerprint, bool Pinned, bool Matches,
    string? Auth, string? Error);

internal static class SshStatuses
{
    internal const string Ok = "ok";
    internal const string TimedOut = "timed_out";
    internal const string Unavailable = "unavailable";
    internal const string Unreachable = "unreachable";
    internal const string HostKeyChanged = "host_key_changed";
    internal const string HostKeyUnconfirmed = "host_key_unconfirmed";
    internal const string AuthRefused = "auth_refused";
    internal const string SshFailed = "ssh_failed";
    internal const string ExecutionUnavailable = "execution_unavailable";
    internal const string KeyUnavailable = "key_unavailable";
    internal const string ConnectionLost = "connection_lost";
    internal const string Cancelled = "cancelled";
}

/// <summary>
/// Opens SSH sessions for an owner: the key is decrypted only in this process, the host key must match the pin,
/// and the TCP connection is made by the owner's execution Pod through <see cref="SshProxyRelay"/>. Nothing is retried.
/// </summary>
internal sealed class SshService(SshStore store, CredentialProtector protector, SshSessions sessions, ILogger<SshService> logger)
{
    internal const int MaximumSessionsPerOwner = 16;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _ownerSessions = new();

    internal SshStore Store => store;

    internal static string KeyAssociatedData(Guid keyId) => $"harness:ssh-key:v1:{keyId:D}";

    internal bool CredentialStorageAvailable(out string? reason) => protector.Available(out reason);

    internal byte[] ProtectKey(Guid keyId, SshKeys.Material material)
    {
        var plaintext = SshKeys.Serialize(material);
        try
        {
            if (plaintext.Length > SshKeys.MaximumStoredBytes)
                throw new SshKeys.SshKeyException("key_invalid", "The private key is too large.");
            return protector.Protect(plaintext, KeyAssociatedData(keyId));
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private async Task<(PrivateKeyFile? Key, string? Error)> OpenKeyAsync(Guid owner, Guid keyId, CancellationToken cancellationToken)
    {
        var ciphertext = await store.ReadKeyCiphertextAsync(owner, keyId, cancellationToken);
        if (ciphertext is null) return (null, "The host's SSH key no longer exists.");
        byte[] plaintext;
        try { plaintext = protector.Unprotect(ciphertext, KeyAssociatedData(keyId), SshKeys.MaximumStoredBytes); }
        catch (CredentialProtectionException exception)
        {
            return (null, exception.Failure switch
            {
                CredentialProtectionFailure.Unavailable => "Harness cannot read stored SSH keys: the credential key is not available. An Administrator must provide it.",
                CredentialProtectionFailure.KeyChanged => "The credential key changed since this SSH key was stored; create or import the key again.",
                _ => "The stored SSH key is unreadable; create or import it again."
            });
        }
        try { return (SshKeys.Open(SshKeys.Deserialize(plaintext)), null); }
        catch (SshKeys.SshKeyException exception) { return (null, exception.Message); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }


    private async Task<SemaphoreSlim> EnterOwnerAsync(Guid owner, CancellationToken cancellationToken)
    {
        var gate = _ownerSessions.GetOrAdd(owner, _ => new SemaphoreSlim(MaximumSessionsPerOwner, MaximumSessionsPerOwner));
        await gate.WaitAsync(cancellationToken);
        return gate;
    }

    /// <summary>Runs one command on one ready host and records how it went.</summary>
    internal async Task<SshHostOutcome> RunAsync(IExecRuntime runtime, Guid owner, SshHostRecord host, string command, TimeSpan timeout,
        int stdoutBudget, int stderrBudget, CancellationToken cancellationToken)
    {
        if (host.State != SshHostStates.Ready)
            return new(SshStatuses.Unavailable, false, Error: host.State == SshHostStates.Disabled
                ? $"{host.Name} is disabled in Devices → SSH. Nothing was run."
                : $"{host.Name} has no confirmed host key. Ask the user to confirm it with Test in Devices → SSH. Nothing was run.");
        var started = Stopwatch.GetTimestamp();
        SshHostOutcome outcome;
        string? mismatch;
        var sent = new StrongBox<bool>();
        var gate = await EnterOwnerAsync(owner, cancellationToken);
        try { (outcome, mismatch) = await RunCoreAsync(runtime, owner, host, command, timeout, stdoutBudget, stderrBudget, sent, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // One host's unexpected failure (a database read, a library fault) becomes that host's result, so a
            // fleet call still reports what every other host did and whether this one may have run the command.
            logger.LogWarning(exception, "An SSH call to host {HostId} failed unexpectedly.", host.Id);
            (outcome, mismatch) = (sent.Value
                ? new(SshStatuses.SshFailed, "unknown", Error: $"Harness failed after sending the command to {host.Name} ({exception.GetType().Name}); it may or may not have run there.")
                : new(SshStatuses.SshFailed, false, Error: $"Harness could not open the SSH session to {host.Name} ({exception.GetType().Name}). Nothing was run."),
                null);
        }
        finally { gate.Release(); }
        outcome = outcome with { DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds };
        try
        {
            await store.RecordOutcomeAsync(owner, host.Id, outcome.Status, host.Pin?.Fingerprint, mismatch, CancellationToken.None);
        }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or InvalidOperationException)
        {
            // An observation for the Devices page; the call's own result stands.
            logger.LogWarning(exception, "Recording an SSH outcome failed.");
        }
        return outcome;
    }

    private async Task<(SshHostOutcome Outcome, string? Mismatch)> RunCoreAsync(IExecRuntime runtime, Guid owner, SshHostRecord host, string command, TimeSpan timeout,
        int stdoutBudget, int stderrBudget, StrongBox<bool> sent, CancellationToken cancellationToken)
    {
        var (key, keyError) = await OpenKeyAsync(owner, host.KeyId, cancellationToken);
        if (key is null) return (new(SshStatuses.KeyUnavailable, false, Error: keyError + " Nothing was run."), null);
        using (key)
        {
            var pin = host.Pin!;
            var (client, check, failure) = await sessions.ConnectAsync(runtime, host, key,
                observed => CryptographicOperations.FixedTimeEquals(observed.Key, pin.Key), cancellationToken);
            if (failure is not null) return (failure, failure.Status == SshStatuses.HostKeyChanged ? check.Fingerprint : null);
            using (client)
            {
                sent.Value = true;
                return (await SshSessions.ExecuteAsync(client!, host, command, timeout, stdoutBudget, stderrBudget, cancellationToken), null);
            }
        }
    }


    /// <summary>
    /// The Devices Test (section 4): reads the host key, pins it when the person accepted exactly that fingerprint,
    /// and then checks that the key authenticates. It runs no command.
    /// </summary>
    internal async Task<SshTestOutcome> TestAsync(IExecRuntime runtime, Guid owner, SshHostRecord host, string? acceptFingerprint,
        CancellationToken cancellationToken)
    {
        var (key, keyError) = await OpenKeyAsync(owner, host.KeyId, cancellationToken);
        if (key is null) return new(SshStatuses.KeyUnavailable, null, null, host.Pin is not null, false, null, keyError);
        using (key)
        {
            var gate = await EnterOwnerAsync(owner, cancellationToken);
            try
            {
                // Probe without a pin restriction: the person is choosing which key to trust.
                var probeHost = host with { Pin = null };
                var (client, check, failure) = await sessions.ConnectAsync(runtime, probeHost, key, observed =>
                    host.Pin is { } pin ? CryptographicOperations.FixedTimeEquals(observed.Key, pin.Key) || Accepted(observed)
                        : Accepted(observed), cancellationToken);
                bool Accepted(SshSessions.HostKeyCheck observed) => acceptFingerprint is not null
                    && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(observed.Fingerprint!), Encoding.ASCII.GetBytes(acceptFingerprint));
                var matches = host.Pin is { } current && check.Key is not null && CryptographicOperations.FixedTimeEquals(check.Key, current.Key);
                if (check.Fingerprint is null)
                {
                    client?.Dispose();
                    return new(failure?.Status ?? SshStatuses.SshFailed, null, null, host.Pin is not null, false, null, failure?.Error);
                }
                if (!check.Trusted)
                    return new(SshStatuses.HostKeyUnconfirmed, check.Algorithm, check.Fingerprint, host.Pin is not null, false, null,
                        host.Pin is null ? "Confirm this host key fingerprint matches the host's own before trusting it."
                            : $"The host presented a different key from the confirmed {host.Pin.Fingerprint}.");
                var pinned = host.Pin is not null;
                if (!matches)
                {
                    // A changed pin is the person's explicit acceptance of exactly this key.
                    if (!await store.PinAsync(owner, host.Id, host.Address, host.Port, check.Algorithm!, check.Key!, check.Fingerprint, cancellationToken))
                    {
                        client?.Dispose();
                        return new(SshStatuses.Unavailable, check.Algorithm, check.Fingerprint, false, false, null,
                            "The host's address or port changed during the test; test again.");
                    }
                    pinned = true;
                }
                using (client)
                {
                    var auth = failure?.Status == SshStatuses.AuthRefused ? "refused" : client is not null ? "ok" : null;
                    var status = auth == "ok" ? SshStatuses.Ok : failure?.Status ?? SshStatuses.SshFailed;
                    try { await store.RecordOutcomeAsync(owner, host.Id, status, null, null, CancellationToken.None); }
                    catch (Exception exception) when (exception is Npgsql.NpgsqlException or InvalidOperationException)
                    {
                        logger.LogWarning(exception, "Recording an SSH test outcome failed.");
                    }
                    return new(status, check.Algorithm, check.Fingerprint, pinned, true, auth, failure?.Error);
                }
            }
            finally { gate.Release(); }
        }
    }
}

/// <summary>
/// The SSH protocol side (docs/design/ssh-implementation.md section 5): one connection through the owner's Pod with
/// a host key decision, and one command on it with bounded output. Keys arrive opened; storage is the caller's.
/// </summary>
internal sealed class SshSessions(SshProxyRelay relay)
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    // SSH.NET's own deadline covers the proxy handshake, which includes the Pod's connect.
    private static readonly TimeSpan ClientTimeout = ConnectTimeout + TimeSpan.FromSeconds(5);

    internal sealed class HostKeyCheck
    {
        internal string? Algorithm;
        internal byte[]? Key;
        internal string? Fingerprint;
        internal bool Trusted;
    }

    /// <summary>
    /// Connects and authenticates. <paramref name="trust"/> decides on the observed key; a refused key ends the
    /// connection before authentication. The caller disposes the client.
    /// </summary>
    internal async Task<(SshClient? Client, HostKeyCheck Check, SshHostOutcome? Failure)> ConnectAsync(IExecRuntime runtime, SshHostRecord host,
        PrivateKeyFile key, Func<HostKeyCheck, bool> trust, CancellationToken cancellationToken)
    {
        var check = new HostKeyCheck();
        IExecRuntime ready;
        try { ready = await runtime.ReadyAsync(cancellationToken); }
        catch (OwnerRuntimeUnavailableException exception)
        {
            return (null, check, new(SshStatuses.ExecutionUnavailable, false, Error: $"The execution environment is unavailable ({exception.Code}): {exception.Message} Nothing was run.",
                Retryable: exception.Code is OwnerRuntimeUnavailableException.Capacity or OwnerRuntimeUnavailableException.StartFailed));
        }
        var ticket = relay.Issue(ready, host.Address, host.Port, ConnectTimeout);
        var info = new ConnectionInfo(host.Address, host.Port, host.Username, ProxyTypes.Socks5, "127.0.0.1", relay.Port,
            ticket.User, ticket.Password, new PrivateKeyAuthenticationMethod(host.Username, key));
        info.Timeout = ClientTimeout;
        if (host.Pin is { } pin) RestrictHostKeyAlgorithms(info, pin.Algorithm);
        var client = new SshClient(info);
        client.HostKeyReceived += (_, e) =>
        {
            check.Key = e.HostKey;
            check.Algorithm = SshKeys.ReadWireType(e.HostKey);
            check.Fingerprint = SshKeys.Fingerprint(e.HostKey);
            e.CanTrust = check.Trusted = trust(check);
        };
        try
        {
            await client.ConnectAsync(cancellationToken);
            return (client, check, null);
        }
        catch (Exception exception)
        {
            client.Dispose();
            if (ConnectFailure(exception, host, check, ticket, cancellationToken) is not { } failure) throw;
            return (null, check, failure);
        }
        finally { relay.Revoke(ticket); }
    }

    private static SshHostOutcome? ConnectFailure(Exception exception, SshHostRecord host, HostKeyCheck check, SshProxyRelay.Ticket ticket,
        CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            return new(SshStatuses.Cancelled, false, Error: "Cancelled before the command was sent.");
        if (check.Fingerprint is not null && !check.Trusted)
            return host.Pin is null
                ? new(SshStatuses.Unavailable, false, Error: $"{host.Name} has no confirmed host key. Ask the user to confirm it with Test in Devices → SSH. Nothing was run.")
                : new(SshStatuses.HostKeyChanged, false, Error: $"{host.Name} presented host key {check.Fingerprint}, not the confirmed {host.Pin.Fingerprint}. " +
                    "This can mean the host was reinstalled or something is intercepting the connection. Nothing was run. Tell the user; only they can accept the new key in Devices → SSH.");
        if (ticket.Failure is { } relayFailure)
            return new(SshStatuses.Unreachable, false, Error: relayFailure.Code == TcpRelay.Codes.TimedOut
                ? $"Could not connect to {host.Address}:{host.Port} from the execution environment: {relayFailure.Message} The host may be down, or the account's network allowlist may not include it. Nothing was run."
                : $"Could not connect to {host.Address}:{host.Port} from the execution environment: {relayFailure.Message} Nothing was run.",
                Retryable: relayFailure.Code is TcpRelay.Codes.TimedOut or TcpRelay.Codes.Unreachable or TcpRelay.Codes.Refused or TcpRelay.Codes.Overload);
        return exception switch
        {
            SshAuthenticationException => new(SshStatuses.AuthRefused, false,
                Error: $"{host.Name} refused key authentication for {host.Username}. Nothing was run. Ask the user to install this host's SSH key ({host.KeyName}) for {host.Username}; Devices → SSH shows its public key."),
            SshOperationTimeoutException or ProxyException => new(SshStatuses.Unreachable, false, Retryable: true,
                Error: $"Connecting to {host.Address}:{host.Port} did not complete in time. Nothing was run."),
            SshConnectionException connection => new(SshStatuses.SshFailed, false,
                Error: $"The SSH connection to {host.Name} failed before the command was sent ({connection.DisconnectReason}): {Bounded(connection.Message)}"),
            SshException ssh => new(SshStatuses.SshFailed, false, Error: $"SSH with {host.Name} failed before the command was sent: {Bounded(ssh.Message)}"),
            SocketException or IOException => new(SshStatuses.Unreachable, false, Retryable: true,
                Error: $"The connection to {host.Address}:{host.Port} failed before the command was sent. Nothing was run."),
            _ => null
        };
    }

    private static string Bounded(string text) => text.Length <= 300 ? text : text[..300];

    // Only the pinned key's family, so a different preference order cannot present a different key of the same host.
    private static void RestrictHostKeyAlgorithms(ConnectionInfo info, string pinnedAlgorithm)
    {
        var allowed = pinnedAlgorithm == "ssh-rsa" ? new[] { "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa" } : [pinnedAlgorithm];
        foreach (var name in info.HostKeyAlgorithms.Keys.ToArray())
            if (!allowed.Contains(name, StringComparer.Ordinal)) info.HostKeyAlgorithms.Remove(name);
    }

    internal static async Task<SshHostOutcome> ExecuteAsync(SshClient client, SshHostRecord host, string command, TimeSpan timeout,
        int stdoutBudget, int stderrBudget, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var ssh = client.CreateCommand(command, Encoding.UTF8);
        var stdout = new SshCapture.Builder(stdoutBudget);
        var stderr = new SshCapture.Builder(stderrBudget);
        // Started before the command, so nothing it writes is buffered without bound.
        var execute = ssh.ExecuteAsync(deadline.Token);
        var readOut = Drain(ssh.OutputStream, stdout);
        var readErr = Drain(ssh.ExtendedOutputStream, stderr);
        try
        {
            await execute;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            await SettleReadersAsync(readOut, readErr);
            return cancellationToken.IsCancellationRequested
                ? new(SshStatuses.Cancelled, "unknown", Stdout: stdout.Build(), Stderr: stderr.Build(),
                    Error: "Cancelled after the command was sent; it may still be running on the host.")
                : new(SshStatuses.TimedOut, true, Stdout: stdout.Build(), Stderr: stderr.Build(),
                    Error: $"The command did not finish within {timeout.TotalSeconds:0} s. Harness closed the channel; the process may still be running on {host.Name}.");
        }
        catch (Exception exception) when (exception is SshConnectionException or SshException or SocketException or IOException or ObjectDisposedException)
        {
            await SettleReadersAsync(readOut, readErr);
            return new(SshStatuses.ConnectionLost, "unknown", Stdout: stdout.Build(), Stderr: stderr.Build(),
                Error: $"The connection to {host.Name} was lost after the command was sent; it may or may not have run to completion.");
        }
        await SettleReadersAsync(readOut, readErr);
        return new(SshStatuses.Ok, true, ssh.ExitStatus, ssh.ExitSignal, stdout.Build(), stderr.Build());
    }

    // SSH.NET 2026.0.0's output PipeStream has only a blocking Read (no ReadAsync override), so Stream.ReadAsync would
    // hold a thread-pool thread for the whole command, up to 900 s, two per host. Each stream is read on its own
    // thread instead; the read ends when the command completes, is cancelled or is disposed (SSH.NET disposes both).
    private static Task Drain(Stream stream, SshCapture.Builder capture) => Task.Factory.StartNew(() =>
    {
        var buffer = new byte[16_384];
        int read;
        while ((read = stream.Read(buffer)) > 0) capture.Append(buffer.AsSpan(0, read));
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Both streams end when the channel closes; a reader that does not finish shortly after is abandoned, not awaited forever.
    private static async Task SettleReadersAsync(Task readOut, Task readErr)
    {
        try { await Task.WhenAll(readOut, readErr).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception exception) when (exception is TimeoutException or ObjectDisposedException or IOException or SshException) { }
    }
}

/// <summary>Bounded output: the first and last bytes within a budget, and how many arrived in all.</summary>
internal sealed record SshCapture(string Text, long TotalBytes, bool Truncated)
{
    internal sealed class Builder(int budget)
    {
        private readonly int _headBudget = Math.Max(0, budget - budget / 3);
        private readonly int _tailBudget = budget / 3;
        private readonly MemoryStream _head = new();
        private readonly Queue<byte[]> _tail = new();
        private int _tailBytes;
        private long _total;
        private readonly Lock _lock = new();

        internal void Append(ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                _total += data.Length;
                var toHead = Math.Min(data.Length, _headBudget - (int)_head.Length);
                if (toHead > 0)
                {
                    _head.Write(data[..toHead]);
                    data = data[toHead..];
                }
                if (data.IsEmpty || _tailBudget == 0) return;
                if (data.Length > _tailBudget) data = data[^_tailBudget..];
                _tail.Enqueue(data.ToArray());
                _tailBytes += data.Length;
                while (_tailBytes - _tail.Peek().Length >= _tailBudget)
                    _tailBytes -= _tail.Dequeue().Length;
            }
        }

        internal SshCapture Build()
        {
            lock (_lock)
            {
                var head = _head.GetBuffer().AsSpan(0, (int)_head.Length);
                if (_total <= head.Length) return new(Encoding.UTF8.GetString(head), _total, false);
                var tailBytes = _tail.SelectMany(chunk => chunk).ToArray();
                if (tailBytes.Length > _tailBudget) tailBytes = tailBytes[^_tailBudget..];
                var omitted = _total - head.Length - tailBytes.Length;
                if (omitted <= 0) return new(Encoding.UTF8.GetString([.. head, .. tailBytes]), _total, false);
                // Both cuts move to a character boundary, so a character split by them is omitted whole rather than
                // shown as U+FFFD; its bytes count as omitted.
                var keptHead = head[..CompletePrefixLength(head)];
                var tail = tailBytes.AsSpan();
                for (var skipped = 0; skipped < 3 && !tail.IsEmpty && (tail[0] & 0xC0) == 0x80; skipped++) tail = tail[1..];
                omitted += head.Length - keptHead.Length + tailBytes.Length - tail.Length;
                return new($"{Encoding.UTF8.GetString(keptHead)}\n[... {omitted} bytes omitted ...]\n{Encoding.UTF8.GetString(tail)}", _total, true);
            }
        }

        // Without a UTF-8 sequence that the last bytes start but do not finish.
        private static int CompletePrefixLength(ReadOnlySpan<byte> bytes)
        {
            for (var back = 1; back <= Math.Min(3, bytes.Length); back++)
            {
                var value = bytes[^back];
                if ((value & 0xC0) == 0x80) continue;
                var length = value >= 0xF0 ? 4 : value >= 0xE0 ? 3 : value >= 0xC0 ? 2 : 1;
                return length > back ? bytes.Length - back : bytes.Length;
            }
            return bytes.Length;
        }
    }
}
