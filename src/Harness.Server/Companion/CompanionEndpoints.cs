using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;

// The companion route family: reachable only with the companion proxy's key (ApiProxyKeyGate).
// Wire shapes are src/Harness.Companion/docs/http-contract.md; behavior is section 7 to 9 of the
// companion specification.
internal static class CompanionEndpoints
{
    private const int MaxBodyBytes = 64 * 1024;

    internal static void MapCompanion(this WebApplication app)
    {
        // Machine routes: each requires its own device or enrollment proof, never a browser session.
        var machine = app.MapGroup("").AllowAnonymous();
        machine.MapPost("/api/companion/enroll", (HttpContext context, CompanionEnrollmentService enrollment) =>
            GuardAsync(context, async () =>
            {
                var request = await ReadBodyAsync<CompanionEnrollRequest>(context, CompanionProtocol.Errors.SetupInvalid);
                return Results.Json(await enrollment.EnrollAsync(request, context.RequestAborted));
            }));
        machine.MapPost("/api/companion/certificate-challenges", (HttpContext context, CompanionEnrollmentService enrollment) =>
            GuardAsync(context, async () =>
            {
                var request = await ReadBodyAsync<CompanionChallengeRequest>(context, CompanionProtocol.Errors.CertificateInvalid);
                return Results.Json(await enrollment.CreateChallengeAsync(request, context.RequestAborted));
            }));
        machine.MapPost("/api/companion/certificate-renewals", (HttpContext context, CompanionEnrollmentService enrollment) =>
            GuardAsync(context, async () =>
            {
                var request = await ReadBodyAsync<CompanionRenewalRequest>(context, CompanionProtocol.Errors.CertificateInvalid);
                return Results.Json(await enrollment.RenewAsync(request, context.RequestAborted));
            }));
        machine.MapGet("/api/companion/trust", (HttpContext context, CompanionTrustView trust, CompanionInstanceStore instances) =>
            GuardAsync(context, async () =>
            {
                var instance = await instances.GetInstanceAsync(context.RequestAborted);
                var document = trust.Document
                    ?? throw new CompanionRefusal(503, CompanionProtocol.Errors.ServerUnreachable, "The trust document is not ready yet.", true, 30);
                return Results.Json(CompanionPublicTrust.Build(document, instance));
            }));
        machine.Map("/api/companion/connect", ConnectAsync);
        machine.MapGet("/api/companion/updates/manifest", (HttpContext context, string platform, string arch,
            CompanionClientAuthenticator authenticator, CompanionPayloadStore payloads) =>
            GuardAsync(context, async () =>
            {
                await authenticator.AuthenticateAsync(context.Request, context.RequestAborted);
                var manifest = payloads.Manifest;
                var entry = payloads.Find(platform, arch);
                if (manifest is null || entry is null)
                    throw new CompanionRefusal(404, CompanionProtocol.Errors.UpdateUnavailable, "Harness carries no companion for this platform.");
                return Results.Json(new CompanionUpdateManifest(
                    manifest.Version, entry.Sha256, entry.Size, entry.Format,
                    manifest.ProtocolMin, manifest.ProtocolMax, entry.OsMinimum, manifest.LauncherContract));
            }));
        machine.MapGet("/api/companion/updates/{version}/{platform}/{arch}", (HttpContext context, string version, string platform, string arch,
            CompanionClientAuthenticator authenticator, CompanionPayloadStore payloads) =>
            GuardAsync(context, async () =>
            {
                await authenticator.AuthenticateAsync(context.Request, context.RequestAborted);
                var manifest = payloads.Manifest;
                var entry = payloads.Find(platform, arch);
                if (manifest is null || entry is null || manifest.Version != version)
                    throw new CompanionRefusal(404, CompanionProtocol.Errors.UpdateUnavailable, "Harness carries no such companion payload.");
                return Results.File(payloads.PathOf(entry), "application/octet-stream", enableRangeProcessing: true);
            }));
        machine.MapPost("/api/companion/unregister", (HttpContext context, CompanionClientAuthenticator authenticator, CompanionDeviceManagement management) =>
            GuardAsync(context, async () =>
            {
                var device = await authenticator.AuthenticateAsync(context.Request, context.RequestAborted);
                await management.RevokeAsync(device.Owner, device.Device.Id, context.RequestAborted);
                return Results.NoContent();
            }));
    }

    // Every check of section 8.4 runs before the upgrade, so a refused device never reaches a socket.
    private static async Task ConnectAsync(
        HttpContext context,
        CompanionClientAuthenticator authenticator,
        CompanionDeviceRouter router,
        IHostApplicationLifetime lifetime,
        ILoggerFactory loggers)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        AuthenticatedDevice device;
        try
        {
            device = await authenticator.AuthenticateAsync(context.Request, context.RequestAborted);
            if (!context.WebSockets.IsWebSocketRequest)
                throw new CompanionRefusal(400, CompanionProtocol.Errors.InvalidParams, "This route accepts only a WebSocket upgrade.");
        }
        catch (CompanionRefusal refusal)
        {
            await WriteRefusalAsync(context, refusal);
            return;
        }
        catch (NpgsqlException)
        {
            await WriteRefusalAsync(context, Unavailable());
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            // Liveness is the protocol's own heartbeat; nothing else should write to this socket.
            KeepAliveInterval = TimeSpan.Zero,
            DangerousEnableCompression = false
        });
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
        try
        {
            await router.RunConnectionAsync(socket, device, stopping.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or NpgsqlException)
        {
            // Server shutdown or a lost connection: section 12.3's control-connection loss.
            var logger = loggers.CreateLogger("CompanionEndpoints");
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Device {Device} connection ended: {Reason}", device.Device.Id, exception.GetType().Name);
        }
    }

    private static async Task<IResult> GuardAsync(HttpContext context, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (CompanionRefusal refusal)
        {
            return RefusalResult(context, refusal);
        }
        catch (NpgsqlException)
        {
            return RefusalResult(context, Unavailable());
        }
    }

    private static CompanionRefusal Unavailable() =>
        new(503, CompanionProtocol.Errors.ServerUnreachable, "Harness cannot reach its database right now.", true, 5);

    internal static IResult RefusalResult(HttpContext context, CompanionRefusal refusal)
    {
        if (refusal.RetryAfterSeconds is { } seconds)
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new
        {
            code = refusal.Code,
            message = refusal.Message,
            retryable = refusal.Retryable,
            retry_after_seconds = refusal.RetryAfterSeconds
        }, statusCode: refusal.Status);
    }

    private static Task WriteRefusalAsync(HttpContext context, CompanionRefusal refusal) =>
        RefusalResult(context, refusal).ExecuteAsync(context);

    // Bounded, strict JSON with every required field present; never logged, since it can hold a secret.
    private static async Task<T> ReadBodyAsync<T>(HttpContext context, string invalidCode)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBodyBytes;
        CompanionRefusal Invalid() => new(400, invalidCode, "The request body is not valid.");
        try
        {
            await using var bounded = new BoundedReadStream(context.Request.Body, MaxBodyBytes, static () => new InvalidDataException());
            return await JsonSerializer.DeserializeAsync<T>(bounded, CompanionFrames.ReadOptions, context.RequestAborted) ?? throw Invalid();
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or BadHttpRequestException or NotSupportedException)
        {
            throw Invalid();
        }
    }
}

internal sealed record CompanionUpdateManifest(
    [property: System.Text.Json.Serialization.JsonPropertyName("version")] string Version,
    [property: System.Text.Json.Serialization.JsonPropertyName("sha256")] string Sha256,
    [property: System.Text.Json.Serialization.JsonPropertyName("size")] long Size,
    [property: System.Text.Json.Serialization.JsonPropertyName("format")] string Format,
    [property: System.Text.Json.Serialization.JsonPropertyName("protocol_min")] int ProtocolMin,
    [property: System.Text.Json.Serialization.JsonPropertyName("protocol_max")] int ProtocolMax,
    [property: System.Text.Json.Serialization.JsonPropertyName("os_minimum")] string OsMinimum,
    [property: System.Text.Json.Serialization.JsonPropertyName("launcher_contract")] int LauncherContract);

// GET /api/companion/trust: public data, also spooled unchanged for the trust helper.
internal static class CompanionPublicTrust
{
    internal static object Build(TrustBundleDocument document, CompanionInstance instance)
    {
        var roots = document.Generations.OrderBy(item => item.Generation).Select(item => new
        {
            certificate_pem = item.RootPem,
            fingerprint_sha256 = TrustBundleDocument.RootFingerprint(item.RootPem)
        }).ToArray();
        var steps = document.Generations.Where(item => item.CrossPem is not null).OrderBy(item => item.Generation).Select(item => new
        {
            root_pem = item.RootPem,
            cross_certificate_pem = item.CrossPem!
        }).ToArray();
        var retiring = document.Generations.Where(item => item.RetirementPem is not null).OrderBy(item => item.Generation).ToArray();
        return new
        {
            schema = 1,
            instance_id = instance.InstanceId,
            trust_generation = document.Generations.Max(item => item.Generation),
            companion_url = instance.CompanionUrl,
            phase = document.Phase,
            roots,
            steps,
            retirements = retiring.Select(item => item.RetirementPem!).ToArray(),
            transition = document.StartedAt is null ? null : new
            {
                started_at = document.StartedAt,
                cutover_at = document.CutoverAt,
                failure = document.Failure
            },
            device_ca = new
            {
                active_generation = document.ActiveGeneration,
                staged_generation = document.Staged?.Generation
            },
            roots_to_retire = retiring.Select(item => TrustBundleDocument.RootFingerprint(item.RootPem)).ToArray()
        };
    }
}
