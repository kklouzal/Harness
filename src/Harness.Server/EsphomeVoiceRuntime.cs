using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class EsphomeVoiceChangeSignal : CoalescingWakeSignal;

internal sealed class EsphomeVoiceRuntime(
    IConfiguration configuration,
    EsphomeVoiceStore devices,
    EsphomeVoicePresence presence,
    EsphomeVoiceTurns turns,
    EsphomeReplyAudio audio,
    EsphomeVoiceChangeSignal changes,
    ILogger<EsphomeVoiceRuntime> logger) : BackgroundService
{
    private const int MaximumSessions = 16;
    private const int MaximumLineLength = EsphomeVoiceTurns.MaximumPcmBytes / 3 * 4 + 1_024;
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(3);
    private readonly string _connectionString = ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly Dictionary<Guid, Session> _sessions = [];

    // Registered before RunWorker. A voice turn has no transport session to reply to across a server restart.
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await turns.RetireUnsettledAsync(starting: true, cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var failed = false;
                try
                {
                    if (audio.Configured) await ReconcileAsync(stoppingToken);
                    await turns.RetireUnsettledAsync(starting: false, stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("ESPHome voice reconciliation failed ({FailureType}).", e.GetType().Name);
                    await RetireAllAsync();
                    failed = true;
                }
                await WaitForChangeAsync(failed, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await RetireAllAsync(); }
    }

    // A changed device or account signals. Otherwise a pass is due after one that failed, and for a session that ended.
    private async Task WaitForChangeAsync(bool failed, CancellationToken token)
    {
        var since = Stopwatch.GetTimestamp();
        while (!await changes.WaitAsync(ReconcileInterval, token))
            if (failed || _sessions.Values.Any(session => session.Task.IsCompleted)
                || Stopwatch.GetElapsedTime(since) >= changes.Idle(TimeSpan.Zero)) return;
    }

    private async Task ReconcileAsync(CancellationToken token)
    {
        var desired = new Dictionary<Guid, EsphomeVoiceRegistration>();
        var observed = new HashSet<Guid>();
        foreach (var owner in await AccountDirectory.OwnersWithEnabledEsphomeVoiceAsync(_connectionString, token))
        {
            foreach (var device in await devices.ReadEnabledAsync(owner, token))
            {
                observed.Add(device.Id);
                if (devices.IsAddressAllowed(device.Host, device.Port) && desired.Count < MaximumSessions)
                    desired[device.Id] = device;
                else
                    presence.Set(device.Id, device.Revision, "offline", "The voice device is outside the allowed network or capacity.");
            }
        }
        // Revoke every obsolete stream before waiting for any one turn to settle.
        var retired = _sessions.Values.Where(session => session.Task.IsCompleted ||
            !desired.TryGetValue(session.Device.Id, out var device) || device.Revision != session.Device.Revision).ToArray();
        foreach (var session in retired) _sessions.Remove(session.Device.Id);
        await Task.WhenAll(retired.Select(RetireAsync));
        foreach (var device in desired.Values.Where(device => !_sessions.ContainsKey(device.Id)))
        {
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            _sessions.Add(device.Id, new(device, lifetime, RunSessionAsync(device, lifetime.Token)));
        }
        presence.PruneExcept(observed);
    }

    private async Task RunSessionAsync(EsphomeVoiceRegistration device, CancellationToken token)
    {
        presence.Set(device.Id, device.Revision, "connecting");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var processInfo = new ProcessStartInfo(configuration["VoiceDevices:PythonPath"] ?? "/opt/harness-esphome/bin/python")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        processInfo.Environment.Clear();
        processInfo.ArgumentList.Add("-I");
        processInfo.ArgumentList.Add("-u");
        processInfo.ArgumentList.Add(configuration["VoiceDevices:BridgePath"] ?? "/opt/harness-esphome/bridge.py");
        try
        {
            using var process = Process.Start(processInfo) ?? throw new IOException("ESPHome bridge did not start.");
            var stderr = DrainAsync(process.StandardError, lifetime.Token);
            string disconnectReason;
            try
            {
                var key = devices.DecryptKey(device);
                try
                {
                    await SendAsync(process.StandardInput, new
                    {
                        type = "configure",
                        host = device.Host,
                        port = device.Port,
                        encryptionKey = Convert.ToBase64String(key),
                        continuousListening = device.ContinuousListening,
                        endSilenceMs = device.EndSilenceMs
                    }, lifetime.Token);
                }
                finally { CryptographicOperations.ZeroMemory(key); }
                disconnectReason = await ReceiveAsync(device, process, lifetime.Token);
            }
            finally
            {
                await lifetime.CancelAsync();
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
                try { await stderr; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            }
            if (!token.IsCancellationRequested)
                presence.Set(device.Id, device.Revision, "offline", disconnectReason);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            presence.Set(device.Id, device.Revision, "offline", "The ESPHome voice connection is unavailable.");
            logger.LogWarning("ESPHome voice session {DeviceId} ended ({FailureType}).", device.Id, e.GetType().Name);
        }
        finally { audio.Revoke(device.Id, device.Revision); }
    }

    private async Task<string> ReceiveAsync(EsphomeVoiceRegistration device, Process process, CancellationToken token)
    {
        var lines = new BridgeLines(process.StandardOutput);
        var ready = false;
        CancellationTokenSource? turnLifetime = null;
        Task? turn = null;
        Guid currentTurn = default;
        try
        {
            while (await lines.NextAsync(token) is { } line)
            {
                if (turn is { IsCompleted: true })
                {
                    await turn;
                    turnLifetime!.Dispose();
                    turnLifetime = null;
                    turn = null;
                }
                using var json = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 5 });
                var message = json.RootElement;
                var kind = message.GetProperty("type").GetString();
                switch (kind)
                {
                    case "status":
                        var state = message.GetProperty("state").GetString();
                        if (state is not ("connecting" or "ready" or "listening" or "offline") ||
                            state == "listening" && !device.ContinuousListening)
                            throw new InvalidDataException("Unexpected ESPHome bridge status.");
                        if (state == "offline") return DisconnectReason(message);
                        ready = state is "ready" or "listening";
                        if (!ready && turnLifetime is not null) await turnLifetime.CancelAsync();
                        presence.Set(device.Id, device.Revision, state);
                        break;
                    case "utterance":
                        if (!ready) throw new InvalidDataException("Unexpected ESPHome turn.");
                        var ambient = message.TryGetProperty("ambient", out var mode) && mode.GetBoolean();
                        if (ambient && !device.ContinuousListening)
                            throw new InvalidDataException("The voice device is not authorized for continuous capture.");
                        // The peer clears its cancelled turn before our database cleanup necessarily finishes.
                        // Settle the old turn before either task can write to the bridge's input.
                        if (turn is not null)
                        {
                            await turnLifetime!.CancelAsync();
                            await turn;
                            turnLifetime.Dispose();
                            turnLifetime = null;
                            turn = null;
                        }
                        audio.Revoke(device.Id, device.Revision, currentTurn);
                        currentTurn = message.GetProperty("turnId").GetGuid();
                        var pcm = message.GetProperty("pcm").GetBytesFromBase64();
                        var maximumBytes = ambient ? EsphomeVoiceTurns.MaximumAmbientPcmBytes : EsphomeVoiceTurns.MaximumPcmBytes;
                        if (currentTurn == Guid.Empty || pcm.Length == 0 || pcm.Length > maximumBytes || (pcm.Length & 1) != 0)
                        {
                            CryptographicOperations.ZeroMemory(pcm);
                            throw new InvalidDataException("Invalid ESPHome audio.");
                        }
                        turnLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                        turnLifetime.CancelAfter(TimeSpan.FromSeconds(105 - pcm.Length / (2 * EsphomeVoiceTurns.SampleRate)));
                        turn = ProcessTurnAsync(device, currentTurn, pcm, ambient, process.StandardInput, turnLifetime.Token, token);
                        break;
                    case "cancel":
                    case "playback":
                        if (message.GetProperty("turnId").GetGuid() == currentTurn)
                        {
                            if (turnLifetime is not null) await turnLifetime.CancelAsync();
                            audio.Revoke(device.Id, device.Revision, currentTurn);
                            if (kind == "playback")
                            {
                                var error = message.GetProperty("state").GetString() switch
                                {
                                    "finished" => null,
                                    "failed" => "The voice device could not play the last reply.",
                                    "unconfirmed" => "The voice device did not confirm playback before the turn expired.",
                                    _ => throw new InvalidDataException("Unknown ESPHome playback outcome.")
                                };
                                presence.Set(device.Id, device.Revision, "ready", error);
                            }
                        }
                        break;
                    default: throw new InvalidDataException("Unknown ESPHome bridge event.");
                }
            }
            return "The voice transport disconnected.";
        }
        finally
        {
            if (turnLifetime is not null)
            {
                await turnLifetime.CancelAsync();
                try { await turn!; }
                finally { turnLifetime.Dispose(); }
            }
        }
    }

    internal static string DisconnectReason(JsonElement message)
    {
        // Only expose recognized adapter diagnostics. A peer or a replacement process can control stderr and JSON.
        if (!message.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String)
            return "The voice transport disconnected.";
        return error.GetString() switch
        {
            "ESPHome authentication or connection failed." => "Check the device address, ESPHome encryption key and network connection.",
            "The device does not advertise ESPHome voice audio and playback." => "The device does not support ESPHome voice capture and playback.",
            "The ESPHome device closed the voice subscription." => "The voice subscription closed. Check whether another controller owns it.",
            _ => "The voice transport disconnected."
        };
    }

    private async Task ProcessTurnAsync(EsphomeVoiceRegistration device, Guid turnId, byte[] pcm, bool ambient, StreamWriter input,
        CancellationToken work, CancellationToken session)
    {
        try
        {
            var reply = await turns.ReplyAsync(device, turnId, pcm, ambient, work);
            if (reply is null && ambient)
            {
                work.ThrowIfCancellationRequested();
                await SendAsync(input, new { type = "skip", turnId }, work);
                return;
            }
            if (reply is not null && audio.Publish(device, turnId, reply.RunId, reply.Wave) is { } url)
            {
                work.ThrowIfCancellationRequested();
                await SendAsync(input, new { type = "reply", turnId, url }, work);
                return;
            }
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception e)
        {
            presence.Set(device.Id, device.Revision, "ready", "The last voice turn could not complete.");
            logger.LogWarning("ESPHome voice turn on {DeviceId} did not complete ({FailureType}).", device.Id, e.GetType().Name);
        }
        finally { CryptographicOperations.ZeroMemory(pcm); }
        audio.Revoke(device.Id, device.Revision, turnId);
        if (!session.IsCancellationRequested)
        {
            using var send = CancellationTokenSource.CreateLinkedTokenSource(session);
            send.CancelAfter(TimeSpan.FromSeconds(3));
            await SendAsync(input, new { type = "fail", turnId }, send.Token);
        }
    }

    private static async Task SendAsync(StreamWriter input, object message, CancellationToken token)
    {
        await input.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);
        await input.FlushAsync(token);
    }

    // Diagnostics may contain peer data; drain them to avoid a pipe stall without retaining or logging them.
    private static async Task DrainAsync(StreamReader stderr, CancellationToken token)
    {
        var buffer = new char[1024];
        while (await stderr.ReadAsync(buffer, token) > 0) { }
    }

    private static async Task RetireAsync(Session session)
    {
        try { await OwnedTaskSettlement.CancelAndJoinAsync(session.Lifetime, [session.Task]); }
        finally { session.Lifetime.Dispose(); }
    }

    private async Task RetireAllAsync()
    {
        var retired = _sessions.Values.ToArray();
        _sessions.Clear();
        await Task.WhenAll(retired.Select(RetireAsync));
        presence.PruneExcept(new HashSet<Guid>());
    }

    private sealed record Session(EsphomeVoiceRegistration Device, CancellationTokenSource Lifetime, Task Task);

    internal sealed class BridgeLines(StreamReader source)
    {
        private readonly char[] _buffer = new char[8192];
        private int _position;
        private int _count;

        public async Task<string?> NextAsync(CancellationToken token)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_position == _count)
                {
                    _count = await source.ReadAsync(_buffer, token);
                    _position = 0;
                    if (_count == 0)
                    {
                        if (line.Length != 0) throw new EndOfStreamException("Partial ESPHome bridge message.");
                        return null;
                    }
                }
                var end = Array.IndexOf(_buffer, '\n', _position, _count - _position);
                var length = (end < 0 ? _count : end) - _position;
                if (length > MaximumLineLength - line.Length) throw new InvalidDataException("Oversized ESPHome bridge message.");
                line.Append(_buffer, _position, length);
                _position += length;
                if (end < 0) continue;
                _position++;
                return line.ToString();
            }
        }
    }
}

// Audio URLs are narrow, short-lived bearer capabilities. No cookie, device PSK, or proxy credential is in a URL.
internal sealed class EsphomeReplyAudio(IConfiguration configuration)
{
    private const int Capacity = 16;
    // LibreEcho retries the entire GET up to six times after a read stall.
    private const int MaximumFetches = 7;
    private readonly object _gate = new();
    private readonly Dictionary<string, Reply> _pending = new(StringComparer.Ordinal);
    private readonly Uri? _baseUri = ReadBaseUri(configuration["VoiceDevices:PlaybackBaseUrl"]);

    internal bool Configured => _baseUri is not null;

    internal static Uri? ReadBaseUri(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Port <= 0 || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 800)
            return null;
        if (uri.HostNameType == UriHostNameType.IPv4) return uri;
        if (uri.HostNameType != UriHostNameType.Dns) return null;
        try
        {
            // The firmware takes an ASCII DNS name for both resolution and TLS verification.
            return new UriBuilder(uri) { Host = KubernetesHttpsAutomation.NormalizeHostname(uri.Host) }.Uri;
        }
        catch (ArgumentException) { return null; }
    }

    internal string? Publish(EsphomeVoiceRegistration device, Guid turn, Guid run, byte[] bytes)
    {
        if (_baseUri is null || bytes.Length is 0 or > EsphomeVoiceTurns.MaximumReplyBytes) return null;
        lock (_gate)
        {
            foreach (var expired in _pending.Where(item => item.Value.Expires <= DateTimeOffset.UtcNow).Select(item => item.Key).ToArray())
                _pending.Remove(expired);
            if (_pending.Count >= Capacity) return null;
            var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _pending.Add(ticket, new(device.OwnerUserId, device.Id, device.Revision, turn, run, bytes,
                DateTimeOffset.UtcNow.AddSeconds(120)));
            return new Uri(_baseUri, $"{ApiProxyKeyGate.VoiceDeviceAudioFamily}/{ticket}").AbsoluteUri;
        }
    }

    internal void Revoke(Guid device, Guid revision, Guid? turn = null)
    {
        lock (_gate)
        {
            foreach (var entry in _pending.Where(item => item.Value.Device == device && item.Value.Revision == revision &&
                         (turn is null || item.Value.Turn == turn)).Select(item => item.Key).ToArray())
                _pending.Remove(entry);
        }
    }

    internal Reply? TryFetch(string ticket)
    {
        if (ticket.Length != 64) return null;
        lock (_gate)
        {
            if (!_pending.TryGetValue(ticket, out var result)) return null;
            if (result.Expires <= DateTimeOffset.UtcNow)
            {
                _pending.Remove(ticket);
                return null;
            }
            if (++result.Fetches == MaximumFetches) _pending.Remove(ticket);
            return result;
        }
    }

    internal static void MapEsphomeReplyAudio(WebApplication app)
    {
        app.MapGet(ApiProxyKeyGate.VoiceDeviceAudioFamily + "/{ticket}", async (string ticket, HttpContext http,
            EsphomeReplyAudio audio, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!http.Request.IsHttps) return Results.NotFound();
            var reply = audio.TryFetch(ticket);
            if (reply is null) return Results.NotFound();
            var turns = http.RequestServices.GetRequiredService<EsphomeVoiceTurns>();
            return await turns.CurrentReplyAsync(reply.Owner, reply.Device, reply.Revision, reply.Run, token)
                ? Results.File(reply.Bytes, "audio/wav")
                : Results.NotFound();
        }).AllowAnonymous();
    }

    internal sealed record Reply(Guid Owner, Guid Device, Guid Revision, Guid Turn, Guid Run, byte[] Bytes, DateTimeOffset Expires)
    {
        internal int Fetches { get; set; }
    }
}
