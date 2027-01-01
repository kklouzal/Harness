using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

/// <summary>Where a worker's fixed in-container layout comes from, and for tests, a real directory standing in for it.</summary>
internal sealed record NativeWorkerOptions(
    string SocketPath,
    string Token,
    Guid Owner,
    Guid Generation,
    string PodUid,
    string NativeRoot,
    string CodexExecutable = CodexSettings.DefaultExecutablePath,
    string ClaudeExecutable = ClaudeCodeSettings.DefaultExecutablePath,
    string CodexVersion = CodexSettings.DefaultRequiredVersion,
    TimeSpan? Heartbeat = null,
    string Role = OwnerPodTemplate.RoleOwner)
{
    internal string CodexHome => Path.Combine(NativeRoot, "codex");
    internal string ClaudeHome => Path.Combine(NativeRoot, "claude");
    internal string CodexManagedDirectory => Path.Combine(CodexHome, "work");
    internal string ClaudeManagedDirectory => Path.Combine(ClaudeHome, "work");
}

/// <summary>
/// The native-worker container's PID 1 (spec 9.2.2): one owner's Codex and Claude adapters behind a typed bridge on a
/// Unix socket. It connects to nothing of the server's and has no database, secret or workspace; everything it knows
/// about the world arrives through authenticated requests it validates against its handshake.
/// </summary>
internal static class NativeWorkerHost
{
    internal const string InvocationArgument = "--harness-native-worker";
    internal const string DefaultNativeRoot = "/var/lib/harness/native";
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string EnvelopeItem = "Harness.NativeEnvelope";

    internal static async Task RunAsync()
    {
        var control = OwnerRuntimeSettings.NativeControlInPod;
        var token = (await File.ReadAllTextAsync(Path.Combine(control, OwnerRuntimeSettings.TokenFileName))).Trim();
        if (token.Length < 32) throw new InvalidOperationException("The native worker's control token is invalid.");
        var options = new NativeWorkerOptions(
            Path.Combine(control, OwnerRuntimeSettings.SocketFileName), token,
            RequiredGuid("HARNESS_RUNTIME_OWNER"), RequiredGuid("HARNESS_RUNTIME_GENERATION"),
            Environment.GetEnvironmentVariable("HARNESS_RUNTIME_POD_UID") is { Length: > 0 } uid ? uid
                : throw new InvalidOperationException("The native worker has no Pod identity."),
            DefaultNativeRoot,
            Role: RequiredRole());
        // Refused sockets count as this container's termination evidence, which holds only for its PID 1.
        if (Environment.ProcessId != 1)
            throw new InvalidOperationException("The native worker must own PID 1 of its container.");
        ExecSandbox.ProtectRuntimeOwner();
        ComponentLifetime.HoldUntilExit(control);
        await using var app = await StartAsync(options);
        await app.WaitForShutdownAsync();
    }

    // Absent is the owner Pod's worker, which cannot start Claude sign-in. Only the sign-in Pod's template sets this.
    private static string RequiredRole() => Environment.GetEnvironmentVariable(OwnerPodTemplate.RoleEnvironmentVariable) switch
    {
        null => OwnerPodTemplate.RoleOwner,
        OwnerPodTemplate.RoleSignIn => OwnerPodTemplate.RoleSignIn,
        _ => throw new InvalidOperationException("The native worker's role is invalid.")
    };

    private static Guid RequiredGuid(string name) =>
        Guid.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value != Guid.Empty ? value
            : throw new InvalidOperationException($"The native worker requires {name}.");

    internal static async Task<WebApplication> StartAsync(NativeWorkerOptions options)
    {
        // The kubelet mounts whatever the host path reached, links included, and the server made that path. Only the private directory the
        // server creates for an owner is a home: a host directory anyone else owns, or a shared one like /tmp, is refused before anything runs.
        try { ClaudeCodeSettings.EnsurePrivateDirectory(options.NativeRoot); }
        catch (ProviderUnavailableException)
        {
            throw new InvalidOperationException("The native home must be a private directory owned by the worker's user.");
        }
        foreach (var directory in new[] { options.CodexHome, options.ClaudeHome, options.CodexManagedDirectory, options.ClaudeManagedDirectory })
            ClaudeCodeSettings.EnsurePrivateDirectory(directory);
        if (File.Exists(options.SocketPath)) File.Delete(options.SocketPath);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ApplicationName = "Harness.Server" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["CODEX_HOME"] = options.CodexHome });
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenUnixSocket(options.SocketPath, listen => listen.Protocols = HttpProtocols.Http1);
            // The framework's 30 MB default is below a turn with media. Back-pressure is the data rate here:
            // a worker waiting on a slow server must not have its stream dropped for writing slowly.
            kestrel.Limits.MaxRequestBodySize = NativeBridgeLimits.MaxTurnRequestBytes;
            kestrel.Limits.MinRequestBodyDataRate = null;
            kestrel.Limits.MinResponseDataRate = null;
            kestrel.Limits.MaxConcurrentConnections = 2L * NativeBridgeLimits.MaxConcurrentTurns + 16;
            kestrel.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        AddNativeServices(builder.Services, options);

        var app = builder.Build();
        var operations = app.Services.GetRequiredService<NativeWorkerOperations>();
        var identity = new WorkerBinding(options);
        MapBridge(app, operations, options, identity);
        await app.StartAsync();
        return app;
    }

    /// <summary>Everything below the bridge, as singletons: a worker serves exactly one owner, so nothing is keyed by owner.</summary>
    private static void AddNativeServices(IServiceCollection services, NativeWorkerOptions options)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new CodexSettings(options.CodexExecutable, options.CodexHome, options.CodexVersion));
        services.AddSingleton<ICodexAuthenticationScopeStore, CodexAuthenticationScopeStore>();
        services.AddSingleton<ICodexVersionProbe, CodexVersionProbe>();
        services.AddSingleton<ICodexStartupAdmission, CodexStartupAdmission>();
        services.AddSingleton<ICodexAppServerProcessFactory, CodexAppServerProcessFactory>();
        services.AddSingleton<CodexAppServerClient>();
        services.AddSingleton<CodexAppServerConnectionHost>();
        services.AddSingleton(sp => new CodexAppServerRuntime(sp.GetRequiredService<CodexAppServerConnectionHost>()));
        services.AddSingleton<ICodexAppServerRuntime>(sp => sp.GetRequiredService<CodexAppServerRuntime>());
        services.AddSingleton<CodexAccountService>();
        services.AddSingleton<ICodexAccountService>(sp => sp.GetRequiredService<CodexAccountService>());
        services.AddSingleton<CodexAuthenticationDiagnosticService>();
        services.AddSingleton<CodexProviderAdapter>();
        var claudeSettings = new ClaudeCodeSettings(options.ClaudeExecutable, options.ClaudeHome, ClaudeCodeSettings.DefaultRequiredVersion);
        services.AddSingleton(claudeSettings);
        services.AddSingleton(new ClaudeCodeAccountAdmission(ClaudeCodeAuthenticationJournal.For(claudeSettings)));
        services.AddSingleton<ClaudeCodeAccountService>();
        services.AddSingleton<IClaudeCodeAccountService>(sp => sp.GetRequiredService<ClaudeCodeAccountService>());
        services.AddSingleton<IClaudeCodeRuntime, ClaudeCodeRuntime>();
        services.AddSingleton<ClaudeCodeProviderAdapter>();
        services.AddSingleton(sp =>
        {
            var host = sp.GetRequiredService<CodexAppServerConnectionHost>();
            var codexAccounts = sp.GetRequiredService<CodexAccountService>();
            var claudeAccounts = sp.GetRequiredService<ClaudeCodeAccountService>();
            var diagnostics = sp.GetRequiredService<CodexAuthenticationDiagnosticService>();
            return new NativeWorkerOperations(
                options.Owner, options.CodexManagedDirectory, options.ClaudeManagedDirectory,
                sp.GetRequiredService<CodexProviderAdapter>(), sp.GetRequiredService<ClaudeCodeProviderAdapter>(),
                sp.GetRequiredService<ICodexAuthenticationScopeStore>(), sp.GetRequiredService<ClaudeCodeAccountAdmission>(),
                token => diagnostics.RunAsync(token),
                () => (codexAccounts.PendingLoginCount + claudeAccounts.PendingLoginCount,
                    claudeAccounts.UnsettledWriterCount,
                    host.IsQuarantined),
                host.RetireIdleAsync,
                options.Role);
        });
    }

    private sealed class WorkerBinding(NativeWorkerOptions options)
    {
        private Guid? _instance;
        private readonly object _gate = new();
        internal Guid Owner => options.Owner;
        internal Guid Generation => options.Generation;
        internal string PodUid => options.PodUid;
        internal string ContainerId { get; } = RuntimeIdentity.Current.InstanceId.ToString("N");

        /// <summary>The first handshake binds the instance. A later one for another instance is refused.</summary>
        internal bool Handshake(NativeHandshakeRequest request)
        {
            if (request.Owner != options.Owner || request.Generation != options.Generation
                || !string.Equals(request.PodUid, options.PodUid, StringComparison.Ordinal)
                || request.Protocol != NativeWorkerClient.ProtocolVersion || request.InstanceId == Guid.Empty
                || !string.Equals(request.Role, options.Role, StringComparison.Ordinal))
                return false;
            lock (_gate)
            {
                _instance ??= request.InstanceId;
                return _instance == request.InstanceId;
            }
        }

        internal bool Accepts(NativeEnvelope envelope)
        {
            lock (_gate)
                return _instance == envelope.InstanceId && envelope.OwnerUserId == options.Owner && envelope.Generation == options.Generation
                    && string.Equals(envelope.PodUid, options.PodUid, StringComparison.Ordinal)
                    && string.Equals(envelope.NativeContainerId, ContainerId, StringComparison.Ordinal);
        }
    }

    private sealed class BridgeRefusal(int status, string code, string message) : Exception(message)
    {
        internal int Status { get; } = status;
        internal string Code { get; } = code;
    }

    private static void MapBridge(WebApplication app, NativeWorkerOperations operations, NativeWorkerOptions options, WorkerBinding binding)
    {
        var expected = Encoding.UTF8.GetBytes($"Bearer {options.Token}");
        var sessions = new System.Collections.Concurrent.ConcurrentDictionary<Guid, NativeTurnSession>();
        // A terminating worker stops its turns itself, so their processes settle inside the Pod's grace period
        // rather than waiting out the host's shutdown timeout. The server sees an outcome it did not ask for: unknown.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            foreach (var session in sessions.Values) session.Cancel();
        });

        // Tokenless and content-free, for the kubelet's probes: a token on probe argv would be readable through /proc.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals("/healthz", StringComparison.Ordinal)) context.Response.StatusCode = StatusCodes.Status204NoContent;
            else await next(context);
        });
        app.Use(async (context, next) =>
        {
            var supplied = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
            if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        // Every call but the handshake names this exact worker. Nothing else about it is said to a caller that does not.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals("/v1/handshake", StringComparison.Ordinal)) { await next(context); return; }
            var envelope = NativeEnvelope.TryDecode(context.Request.Headers[NativeBridgeLimits.EnvelopeHeader]);
            if (envelope is null || !binding.Accepts(envelope))
            {
                await WriteErrorAsync(context, StatusCodes.Status409Conflict, NativeBridgeError.Binding, "This request is not for this worker.");
                return;
            }
            context.Items[EnvelopeItem] = envelope;
            if (options.Role == OwnerPodTemplate.RoleSignIn && !SignInPodServes(context.Request.Path, envelope))
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, NativeBridgeError.Unsupported, "A sign-in worker serves Claude sign-in only.");
                return;
            }
            try { await next(context); }
            catch (BridgeRefusal refusal) when (!context.Response.HasStarted) { await WriteErrorAsync(context, refusal.Status, refusal.Code, refusal.Message); }
            catch (Exception exception) when (!context.Response.HasStarted && Map(exception) is { } mapped)
            {
                await WriteErrorAsync(context, mapped.Status, mapped.Code, mapped.Message);
            }
        });

        app.MapPost("/v1/handshake", async (HttpContext context) =>
        {
            var request = await ReadAsync<NativeHandshakeRequest>(context, NativeBridgeLimits.MaxControlBytes);
            if (!binding.Handshake(request))
            {
                await WriteErrorAsync(context, StatusCodes.Status409Conflict, NativeBridgeError.Binding, "This handshake is not for this worker.");
                return;
            }
            await WriteAsync(context, new NativeWorkerIdentity(request.InstanceId, binding.Owner, binding.Generation, binding.PodUid,
                NativeWorkerClient.ProtocolVersion, RuntimeIdentity.Current, options.CodexVersion, ClaudeCodeSettings.DefaultRequiredVersion, options.Role));
        });
        app.MapGet("/v1/state", (HttpContext context) => WriteAsync(context, operations.ReadState()));
        app.MapPost("/v1/settle", async (HttpContext context) =>
        {
            var request = await ReadAsync<NativeSettleRequest>(context, NativeBridgeLimits.MaxControlBytes);
            var wait = TimeSpan.FromMilliseconds(Math.Clamp(request.WaitMilliseconds, 0, (int)NativeBridgeLimits.ControlRequest.TotalMilliseconds));
            await WriteAsync(context, await operations.Operations.SettleAsync(request.OperationId, wait, context.RequestAborted));
        });
        app.MapPost("/v1/retire-idle-hosts", async (HttpContext context) =>
            await WriteAsync(context, await operations.RetireIdleHostsAsync(context.RequestAborted)));

        // ---- Account and catalog. Each counts as a live operation while it runs: a native process may be behind it.
        app.MapPost("/v1/auth/scope", async (HttpContext context) =>
            await WriteAsync(context, await operations.ReadAuthScopeAsync(Kind(context), context.RequestAborted)));
        app.MapPost("/v1/auth/status", (HttpContext context) => Tracked(operations, async () =>
            await WriteAsync(context, await operations.ReadAuthenticationAsync(Kind(context), context.RequestAborted))));
        app.MapPost("/v1/auth/start", (HttpContext context) => Tracked(operations, async () =>
        {
            RequireLoginAuthority(context);
            await WriteAsync(context, await operations.StartLoginAsync(Kind(context), context.RequestAborted));
        }));
        app.MapPost("/v1/auth/poll", (HttpContext context) => Tracked(operations, async () =>
        {
            RequireLoginAuthority(context);
            var request = await ReadAsync<NativeLoginPoll>(context, NativeBridgeLimits.MaxControlBytes);
            var wait = TimeSpan.FromMilliseconds(Math.Clamp(request.WaitMilliseconds, 0, ProviderAuthenticationEndpoints.MaxPollWaitSeconds * 1000));
            await WriteAsync(context, await operations.PollLoginAsync(Kind(context), request.LoginId, wait, context.RequestAborted));
        }));
        app.MapPost("/v1/auth/cancel", (HttpContext context) => Tracked(operations, async () =>
        {
            RequireLoginAuthority(context);
            var request = await ReadAsync<NativeLoginTarget>(context, NativeBridgeLimits.MaxControlBytes);
            await WriteAsync(context, await operations.CancelLoginAsync(Kind(context), request.LoginId, context.RequestAborted));
        }));
        app.MapPost("/v1/auth/submit-code", (HttpContext context) => Tracked(operations, async () =>
        {
            RequireLoginAuthority(context);
            // A code stays in this body: never in a log, a header, an argument or a file.
            var request = await ReadAsync<NativeLoginCode>(context, ProviderAuthenticationEndpoints.MaxAuthorizationCodeBodyBytes);
            await WriteAsync(context, await operations.SubmitLoginCodeAsync(Kind(context), request.LoginId, request.AuthorizationCode, context.RequestAborted));
        }));
        app.MapPost("/v1/auth/abandon", async (HttpContext context) =>
        {
            await operations.AbandonLoginsAsync(context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        app.MapPost("/v1/auth/fence", (HttpContext context) => Tracked(operations, async () =>
        {
            RequireLoginAuthority(context);
            await WriteAsync(context, await operations.FenceExternalSignInAsync(Kind(context), context.RequestAborted));
        }));
        app.MapPost("/v1/auth/fence/release", (HttpContext context) => Tracked(operations, async () =>
        {
            RequireLoginAuthority(context);
            await WriteAsync(context, await operations.ReleaseExternalSignInFenceAsync(Kind(context), Envelope(context).AuthGeneration
                ?? throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "A fence's release names its generation."), context.RequestAborted));
        }));
        app.MapPost("/v1/auth/erase", (HttpContext context) => Tracked(operations, async () =>
        {
            RequireLoginAuthority(context);
            await WriteAsync(context, await operations.EraseAccountAsync(Kind(context), context.RequestAborted));
        }));
        app.MapPost("/v1/auth/diagnose", (HttpContext context) => Tracked(operations, async () =>
            await WriteAsync(context, await operations.DiagnoseAsync(context.RequestAborted))));
        app.MapPost("/v1/auth/continuation-scope", (HttpContext context) => Tracked(operations, async () =>
        {
            var request = await ReadAsync<NativeSnapshotRequest>(context, NativeBridgeLimits.MaxControlBytes);
            await WriteAsync(context, new NativeScopeReply(await operations.ReadContinuationScopeAsync(
                Kind(context), request.Provider, Envelope(context).ConfigurationRevision, context.RequestAborted)));
        }));
        app.MapPost("/v1/catalog/list", (HttpContext context) => Tracked(operations, async () =>
        {
            var request = await ReadAsync<NativeSnapshotRequest>(context, NativeBridgeLimits.MaxControlBytes);
            await WriteAsync(context, await operations.ListModelsAsync(
                Kind(context), request.Provider, Envelope(context).ConfigurationRevision, context.RequestAborted));
        }));
        app.MapPost("/v1/catalog/model-support", (HttpContext context) => Tracked(operations, async () =>
        {
            var request = await ReadAsync<NativeSnapshotRequest>(context, NativeBridgeLimits.MaxControlBytes);
            await WriteAsync(context, await operations.ReadModelSupportAsync(
                Kind(context), request.Provider, Envelope(context).ConfigurationRevision, context.RequestAborted));
        }));

        // ---- Turns.
        app.MapPost("/v1/turns", async (HttpContext context) =>
        {
            var envelope = Envelope(context);
            var kind = Kind(context);
            if (envelope.OperationId is not { } operation || envelope.ProviderId is null)
                throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "A turn needs its operation and provider.");
            var start = await ReadAsync<NativeTurnStart>(context, NativeBridgeLimits.MaxTurnRequestBytes);
            if (start.Provider.Id != envelope.ProviderId)
                throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "The provider snapshot does not match the operation.");
            switch (operations.Operations.TryBegin(operation))
            {
                case false: throw new BridgeRefusal(StatusCodes.Status409Conflict, NativeBridgeError.Conflict, "This operation has already been admitted.");
                case null: throw new BridgeRefusal(StatusCodes.Status429TooManyRequests, NativeBridgeError.Capacity, "Too many native turns are active.");
            }
            try
            {
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                context.Response.ContentType = "application/x-ndjson";
                await using var session = new NativeTurnSession(context.Response.Body, context.RequestAborted, options.Heartbeat,
                    steps: context.Request.Headers.ContainsKey(NativeBridgeLimits.StepsHeader),
                    kept: context.Request.Headers.ContainsKey(NativeBridgeLimits.KeptHeader),
                    arguments: context.Request.Headers.ContainsKey(NativeBridgeLimits.ArgumentsHeader));
                // Registered before the server can hear the turn opened, so a cancel it sends next finds it.
                sessions[operation] = session;
                try
                {
                    await context.Response.StartAsync(context.RequestAborted);
                    // Kestrel holds headers until a flush. The server's deadline for the open ends here, not at the first frame.
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    await operations.RunTurnAsync(session, kind, start, envelope.ConfigurationRevision, envelope.AuthGeneration);
                }
                finally { sessions.TryRemove(operation, out _); }
            }
            finally { operations.Operations.Finish(operation); }
        });
        app.MapPost("/v1/turns/{operation:guid}/reply", async (HttpContext context, Guid operation) =>
        {
            var session = Session(context, sessions, operation);
            var reply = await ReadAsync<NativeTurnReply>(context, NativeBridgeLimits.MaxReplyBytes);
            // A reply to a frame nothing is waiting on does not reach the runtime, including a repeat of an answered one.
            if (!session.Reply(reply))
                throw new BridgeRefusal(StatusCodes.Status409Conflict, NativeBridgeError.Conflict, "No frame is waiting for this reply.");
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        app.MapPost("/v1/turns/{operation:guid}/steer", async (HttpContext context, Guid operation) =>
        {
            var session = Session(context, sessions, operation);
            var request = await ReadAsync<NativeSteerRequest>(context, HarnessProviderLimits.MaxProviderRequestBytes);
            if (!await session.SteerAsync(request, context.RequestAborted))
                throw new BridgeRefusal(StatusCodes.Status409Conflict, NativeBridgeError.Conflict, "This turn is ending.");
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        // Requests a stop. It does not prove one: /v1/settle and /v1/state do.
        app.MapPost("/v1/turns/{operation:guid}/cancel", (HttpContext context, Guid operation) =>
        {
            Session(context, sessions, operation).Cancel();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
    }

    // The sign-in Pod runs no turn and holds no other kind's work: signing in, watching that settle, and reading what it left.
    private static readonly HashSet<string> SignInPodRoutes = new(StringComparer.Ordinal)
    {
        "/v1/state", "/v1/settle", "/v1/auth/scope", "/v1/auth/status", "/v1/auth/start", "/v1/auth/poll", "/v1/auth/cancel", "/v1/auth/submit-code", "/v1/catalog/list"
    };

    private static bool SignInPodServes(PathString path, NativeEnvelope envelope) =>
        path.Value is { } route && SignInPodRoutes.Contains(route) && envelope.NativeKind is null or ProviderTypes.ClaudeCode;

    private static NativeEnvelope Envelope(HttpContext context) => (NativeEnvelope)context.Items[EnvelopeItem]!;

    private static string Kind(HttpContext context) => NativeKinds.IsNative(Envelope(context).NativeKind)
        ? Envelope(context).NativeKind!
        : throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "This call needs a native kind.");

    // Interactive steps name the session that started them. The server checks it is that session; the worker only requires one.
    private static void RequireLoginAuthority(HttpContext context)
    {
        if (Envelope(context).OperationId is null)
            throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "A sign-in step needs its operation.");
    }

    private static NativeTurnSession Session(HttpContext context, System.Collections.Concurrent.ConcurrentDictionary<Guid, NativeTurnSession> sessions, Guid operation)
    {
        if (Envelope(context).OperationId != operation)
            throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "The envelope does not name this operation.");
        return sessions.TryGetValue(operation, out var session) ? session
            : throw new BridgeRefusal(StatusCodes.Status409Conflict, NativeBridgeError.Conflict, "This operation is not running.");
    }

    private static async Task Tracked(NativeWorkerOperations operations, Func<Task> work)
    {
        using var read = operations.Operations.BeginRead();
        await work();
    }

    private static async Task<T> ReadAsync<T>(HttpContext context, int maximumBytes)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = maximumBytes;
        var buffer = new ArrayBufferWriter<byte>(Math.Min(maximumBytes, (int)Math.Min(context.Request.ContentLength ?? 4096, maximumBytes) + 1));
        try
        {
            while (true)
            {
                var read = await context.Request.Body.ReadAsync(buffer.GetMemory(4096), context.RequestAborted);
                if (read == 0) break;
                buffer.Advance(read);
                if (buffer.WrittenCount > maximumBytes)
                    throw new BridgeRefusal(StatusCodes.Status413PayloadTooLarge, NativeBridgeError.Invalid, "The request exceeds its bound.");
            }
            return JsonSerializer.Deserialize<T>(buffer.WrittenSpan, NativeBridgeJson.Options)
                ?? throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "The request is empty.");
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException) { throw new BridgeRefusal(StatusCodes.Status413PayloadTooLarge, NativeBridgeError.Invalid, "The request exceeds its bound."); }
        catch (JsonException) { throw new BridgeRefusal(StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, "The request does not match the bridge contract."); }
    }

    private static async Task WriteAsync<T>(HttpContext context, T value)
    {
        context.Response.ContentType = "application/json";
        await context.Response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value, NativeBridgeJson.Options), context.RequestAborted);
    }

    private static Task WriteErrorAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return WriteAsync(context, new NativeBridgeError(code, message));
    }

    // The typed outcomes the server's endpoints map one to one: capacity 429, not found 404, code rejected 400, unsupported 404, unavailable 503.
    private static (int Status, string Code, string Message)? Map(Exception exception) => exception switch
    {
        ProviderAuthenticationCapacityException or CodexLoginCapacityException or CodexDiagnosticCapacityException =>
            (StatusCodes.Status429TooManyRequests, NativeBridgeError.Capacity, "Too many provider authentication sessions are active."),
        ProviderAuthenticationSessionNotFoundException or CodexLoginNotFoundException =>
            (StatusCodes.Status404NotFound, NativeBridgeError.LoginNotFound, "Provider authentication session was not found."),
        ProviderAuthenticationCodeRejectedException => (StatusCodes.Status400BadRequest, NativeBridgeError.CodeRejected, "The provider authorization code was invalid."),
        UnsupportedProviderCapabilityException => (StatusCodes.Status404NotFound, NativeBridgeError.Unsupported, exception.Message),
        ProviderUnavailableException => (StatusCodes.Status503ServiceUnavailable, NativeBridgeError.Unavailable, exception.Message),
        ProviderProtocolException => (StatusCodes.Status502BadGateway, NativeBridgeError.Protocol, exception.Message),
        ArgumentException => (StatusCodes.Status400BadRequest, NativeBridgeError.Invalid, exception.Message),
        IOException or TimeoutException or OperationCanceledException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception =>
            (StatusCodes.Status503ServiceUnavailable, NativeBridgeError.Unavailable, "The native provider is unavailable."),
        _ => null
    };
}
