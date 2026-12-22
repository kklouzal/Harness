using System.Text.Json;
using Npgsql;

// The owner side of device management (docs/api.md#devices). Protected by the web proxy key and the
// origin gate like every owner route; setup material additionally requires HTTPS. Each route acts on the
// signed-in account's own devices: another account's look exactly like ones that do not exist.
internal static class CompanionOwnerEndpoints
{
    internal static void MapCompanionOwner(this WebApplication app)
    {
        app.MapGet("/api/devices", ListAsync);
        app.MapGet("/api/devices/support", SupportAsync);
        app.MapPost("/api/devices/enrollments", CreateEnrollmentAsync);
        app.MapGet("/api/devices/enrollments/{id:guid}/setup", DownloadSetupAsync);
        app.MapGet("/api/devices/enrollments/{id:guid}/registration", DownloadRegistrationAsync);
        app.MapGet("/api/devices/installers/{platform}/{architecture}", DownloadGenericInstallerAsync);
        app.MapGet("/api/devices/{id:guid}/usage", UsageAsync);
        app.MapDelete("/api/devices/{deviceId:guid}/enrollments/{enrollmentId:guid}", DiscardSetupAsync);
        app.MapDelete("/api/devices/{id:guid}", RemoveAsync);
    }

    /// <summary>How many of each kind a usage answer lists by name; the counts are always whole.</summary>
    internal const int UsageListLimit = 20;

    // What is set to run its tools on this device: the owner's conversations, channel bindings and cron jobs. Removing the
    // device changes none of them, and their tool calls fail until each is pointed elsewhere, so the page lists them first.
    // Coding projects never appear: their conversations run on Harness (specification 17.2).
    private static async Task<IResult> UsageAsync(Guid id, CurrentIdentity identity, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var owner = identity.User.Id;
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM companion_devices WHERE id=@device AND owner_user_id=@owner AND state<>'pending'", scope.Connection))
        {
            exists.Parameters.AddWithValue("device", id);
            exists.Parameters.AddWithValue("owner", owner);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null) return Results.NotFound(new { error = "This device does not exist." });
        }
        async Task<(long Count, List<object> Items)> ReadAsync(string countSql, string listSql, Func<NpgsqlDataReader, object> read)
        {
            long count;
            await using (var counting = new NpgsqlCommand(countSql, scope.Connection))
            {
                counting.Parameters.AddWithValue("device", id);
                counting.Parameters.AddWithValue("owner", owner);
                count = (long)(await counting.ExecuteScalarAsync(cancellationToken))!;
            }
            var items = new List<object>();
            if (count == 0) return (count, items);
            await using var listing = new NpgsqlCommand(listSql, scope.Connection);
            listing.Parameters.AddWithValue("device", id);
            listing.Parameters.AddWithValue("owner", owner);
            listing.Parameters.AddWithValue("limit", UsageListLimit);
            await using var reader = await listing.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) items.Add(read(reader));
            return (count, items);
        }
        // A conversation a binding or a cron job owns takes its node from that binding or job, which the other lists show,
        // and a coding conversation runs on Harness: an earlier choice left on such a conversation decides nothing
        // (harness_node_selection reads those before conversations.default_node_id).
        const string webConversations = """
            FROM conversations c
            WHERE c.owner_user_id=@owner AND c.default_node_id=@device
              AND NOT EXISTS (SELECT 1 FROM cron_jobs j WHERE j.conversation_id=c.id AND j.owner_user_id=@owner)
              AND NOT EXISTS (SELECT 1 FROM channel_bindings b WHERE b.conversation_id=c.id AND b.owner_user_id=@owner)
              AND NOT EXISTS (SELECT 1 FROM channel_binding_subconversations sc WHERE sc.conversation_id=c.id AND sc.owner_user_id=@owner)
              AND NOT EXISTS (SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id=c.id)
            """;
        var conversations = await ReadAsync($"SELECT count(*) {webConversations}",
            $"SELECT c.id, c.agent_id, c.title {webConversations} ORDER BY lower(c.title), c.id LIMIT @limit",
            reader => new { id = reader.GetGuid(0), agentId = reader.GetGuid(1), title = reader.GetString(2) });
        var bindings = await ReadAsync(
            "SELECT count(*) FROM channel_bindings WHERE owner_user_id=@owner AND node_id=@device",
            "SELECT id, display_name FROM channel_bindings WHERE owner_user_id=@owner AND node_id=@device ORDER BY lower(display_name), id LIMIT @limit",
            reader => new { id = reader.GetGuid(0), name = reader.GetString(1) });
        var cronJobs = await ReadAsync(
            "SELECT count(*) FROM cron_jobs WHERE owner_user_id=@owner AND node_id=@device",
            """
            SELECT j.id, c.title, left(j.prompt, 120) FROM cron_jobs j
            JOIN conversations c ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
            WHERE j.owner_user_id=@owner AND j.node_id=@device ORDER BY lower(c.title), j.id LIMIT @limit
            """,
            reader => new { id = reader.GetGuid(0), conversationTitle = reader.GetString(1), prompt = reader.GetString(2) });
        return Results.Ok(new
        {
            conversations = new { count = conversations.Count, items = conversations.Items },
            bindings = new { count = bindings.Count, items = bindings.Items },
            cronJobs = new { count = cronJobs.Count, items = cronJobs.Items }
        });
    }

    internal sealed record CreateEnrollmentRequest(string Platform, string Architecture, string Delivery);

    private static async Task<IResult> ListAsync(
        bool? includeRevoked, CurrentIdentity identity, CompanionDeviceStore devices, ICompanionDeviceRouter router, CompanionPayloadStore payloads, CancellationToken cancellationToken)
    {
        var owner = identity.User.Id;
        var rows = await devices.ListDevicesAsync(owner, includeRevoked == true, cancellationToken);
        var labels = CompanionDeviceManagement.NodeLabels(rows);
        var enrollments = await devices.ListOpenEnrollmentsAsync(owner, cancellationToken);
        return Results.Ok(new
        {
            devices = rows.Select(device => DeviceView(device, labels[device.Id], router, payloads)).ToArray(),
            pending = enrollments.Select(EnrollmentView).ToArray()
        });
    }

    private static object DeviceView(CompanionDevice device, string nodeLabel, ICompanionDeviceRouter router, CompanionPayloadStore payloads)
    {
        var presence = router.GetPresence(device.Id);
        return new
        {
            id = device.Id,
            state = device.State,
            name = device.Hostname,
            nodeLabel,
            platform = device.Platform,
            osVersion = device.OsVersion,
            architecture = device.Architecture,
            version = device.Version,
            offeredVersion = payloads.Manifest?.Version,
            online = presence is not null,
            lastSeenAt = device.LastSeenAt,
            registeredAt = device.RegisteredAt,
            revokedAt = device.RevokedAt,
            agentStopped = presence?.AgentStopped ?? device.AgentStopped,
            desktop = presence?.Desktop,
            capabilities = presence?.Capabilities,
            certificate = new { serial = device.CredentialSerial, notAfter = device.CredentialNotAfter, generation = device.CredentialGeneration },
            trust = new
            {
                generation = device.TrustGenerationAck,
                successorRootInstalled = device.SuccessorRootAck,
                successorCredentialInUse = device.SuccessorCredentialAck,
                error = device.TrustError
            },
            serverCertificate = new { serial = device.ServerCertSerial, notAfter = device.ServerCertNotAfter },
            companionUrlAcknowledged = device.CompanionUrlAck,
            companionUrlError = device.CompanionUrlError,
            update = new { state = device.UpdateState, version = device.UpdateVersion, error = device.UpdateError }
        };
    }

    private static object EnrollmentView(CompanionEnrollment enrollment) => new
    {
        enrollmentId = enrollment.Id,
        deviceId = enrollment.DeviceId,
        platform = enrollment.Platform,
        architecture = enrollment.Architecture,
        delivery = enrollment.Delivery,
        state = enrollment.State,
        createdAt = enrollment.CreatedAt,
        expiresAt = enrollment.ExpiresAt,
        setupSha256 = enrollment.SetupSha256,
        setupFileName = enrollment.SetupFileName,
        setupDownloadedAt = enrollment.SetupDownloadedAt,
        bound = enrollment.OperationId is not null
    };

    private static async Task<IResult> SupportAsync(
        HttpRequest request, HttpsAutomationSettings settings, CompanionInstanceStore instances, CompanionTrustView trust,
        CompanionPayloadStore payloads, CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        var document = trust.Document;
        (string? Code, string? Reason) unavailable =
            !settings.Enabled ? ("kubernetes_required", "Devices require the Kubernetes deployment: device certificates are issued by cert-manager.")
            : instance.ManagedHostname is null ? ("hostname_missing", "Devices are not available yet: an Administrator needs to finish this server's HTTPS setup.")
            : instance.CompanionHostname is null ? ("companion_hostname_missing", "Devices are not available yet: an Administrator needs to finish this server's HTTPS setup.")
            : document is null ? ("device_ca_pending", "The device certificate authority is still being created. This takes a few minutes after saving a hostname.")
            : (null, null);
        var manifest = payloads.Manifest;
        return Results.Ok(new
        {
            available = unavailable.Code is null,
            code = unavailable.Code,
            reason = unavailable.Reason,
            https = CompanionHttpsRule.IsHttps(request),
            httpsUrl = instance.ManagedHostname is { } host ? $"https://{host}/" : null,
            companionUrl = instance.CompanionUrl,
            payloadProblem = payloads.Problem,
            version = manifest?.Version,
            unsigned = true,
            targets = (manifest?.Payloads ?? []).Select(entry => new
            {
                platform = entry.Platform,
                architecture = entry.Arch,
                format = entry.Format,
                fileName = entry.SetupFileName,
                size = entry.Size,
                sha256 = entry.Sha256,
                genericInstallerPath = GenericInstallerPath(entry),
                genericInstallerFileName = GenericInstallerFileName(entry),
                osMinimum = entry.OsMinimum,
                desktopBackends = entry.DesktopBackends,
                browsers = entry.Browsers
            }).ToArray(),
            roots = (document?.Generations ?? []).OrderBy(item => item.Generation).Select(item => new
            {
                generation = item.Generation,
                sha256 = TrustBundleDocument.RootFingerprint(item.RootPem)
            }).ToArray()
        });
    }

    private static async Task<IResult> CreateEnrollmentAsync(
        CreateEnrollmentRequest request, HttpRequest http, CurrentIdentity identity, CompanionDeviceStore devices, CompanionInstanceStore instances, CompanionTrustView trust,
        CompanionPayloadStore payloads, HttpsAutomationSettings settings, TimeProvider time, CancellationToken cancellationToken)
    {
        if (request.Delivery is not ("installer" or "registration"))
            return Results.BadRequest(new { error = "Delivery must be installer or registration.", code = "setup_invalid" });
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (!CompanionHttpsRule.IsHttps(http)) return HttpsRequired(instance);
        if (!settings.Enabled || instance.CompanionUrl is null || instance.HarnessUrl is null || trust.Document is null)
            return Results.Json(new { error = "Devices are not available yet. See /api/devices/support.", code = "setup_unavailable" }, statusCode: StatusCodes.Status409Conflict);
        var target = payloads.Find(request.Platform, request.Architecture);
        if (target is null && (request.Delivery == "installer" || payloads.Manifest is not null))
            return Results.BadRequest(new { error = "Harness carries no companion for this platform and architecture.", code = "setup_invalid" });
        var (device, enrollment) = await devices.CreateEnrollmentAsync(
            identity.User.Id, request.Platform, request.Architecture, request.Delivery, time.GetUtcNow() + CompanionDeviceManagement.EnrollmentLifetime, cancellationToken);
        return Results.Json(new
        {
            enrollmentId = enrollment.Id,
            deviceId = device.Id,
            platform = enrollment.Platform,
            architecture = enrollment.Architecture,
            delivery = enrollment.Delivery,
            expiresAt = enrollment.ExpiresAt,
            setupPath = $"/api/devices/enrollments/{enrollment.Id}/setup",
            registrationPath = $"/api/devices/enrollments/{enrollment.Id}/registration",
            fileName = target?.SetupFileName,
            unsigned = true
        }, statusCode: StatusCodes.Status201Created);
    }

    private static IResult HttpsRequired(CompanionInstance instance) => Results.Json(new
    {
        error = "Setup material contains a secret, so it is generated only over HTTPS.",
        code = "https_required",
        httpsUrl = instance.ManagedHostname is { } host ? $"https://{host}/" : null
    }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult? RefuseSetup(SetupSecretResult result) => result switch
    {
        SetupSecretResult.Replaced => null,
        SetupSecretResult.NotFound => Results.NotFound(new { error = "This setup does not exist.", code = "setup_invalid" }),
        SetupSecretResult.Bound => Results.Conflict(new { error = "This setup is already bound to a device. Generate a new one.", code = "enrollment_conflict" }),
        SetupSecretResult.Expired => Results.Json(new { error = "This setup expired. Generate a new one.", code = "setup_expired" }, statusCode: StatusCodes.Status410Gone),
        _ => Results.Json(new { error = "This setup was revoked.", code = "enrollment_revoked" }, statusCode: StatusCodes.Status403Forbidden)
    };

    private static void MarkPrivate(HttpResponse response)
    {
        response.Headers.CacheControl = "private, no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers.XContentTypeOptions = "nosniff";
    }

    // A personalized binary, stored nowhere: the prebuilt payload streamed, then its trailer. The
    // digest of exactly these bytes is recorded before they leave, in the transaction that swaps
    // the secret, so the comparison of section 6.2 works from any browser.
    private static async Task DownloadSetupAsync(
        Guid id, HttpContext context, CurrentIdentity identity, CompanionDeviceStore devices, CompanionInstanceStore instances, CompanionDeviceManagement management,
        CompanionPayloadStore payloads, TimeProvider time)
    {
        var cancellationToken = context.RequestAborted;
        var owner = identity.User.Id;
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (!CompanionHttpsRule.IsHttps(context.Request))
        {
            await HttpsRequired(instance).ExecuteAsync(context);
            return;
        }
        var enrollment = await devices.GetEnrollmentAsync(owner, id, cancellationToken);
        if (enrollment is null)
        {
            await RefuseSetup(SetupSecretResult.NotFound)!.ExecuteAsync(context);
            return;
        }
        var payload = payloads.Find(enrollment.Platform, enrollment.Architecture);
        if (payload is null)
        {
            await Results.Json(new { error = payloads.Problem ?? "Harness carries no companion for this platform and architecture.", code = "payload_missing" },
                statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context);
            return;
        }
        var registration = await management.BuildRegistrationAsync(enrollment, cancellationToken);
        if (registration is null)
        {
            await Results.Json(new { error = "Devices are not available yet. See /api/devices/support.", code = "setup_unavailable" },
                statusCode: StatusCodes.Status409Conflict).ExecuteAsync(context);
            return;
        }
        var (json, secretHash) = registration.Value;
        var trailer = CompanionDeviceManagement.BuildTrailer(json);
        var path = payloads.PathOf(payload);
        var digest = await CompanionDeviceManagement.DigestSetupAsync(path, trailer, cancellationToken);
        var result = await devices.ReplaceSetupSecretAsync(owner, id, secretHash, digest, payload.SetupFileName, time.GetUtcNow(), cancellationToken);
        if (RefuseSetup(result) is { } refusal)
        {
            await refusal.ExecuteAsync(context);
            return;
        }
        MarkPrivate(context.Response);
        context.Response.ContentType = "application/octet-stream";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{payload.SetupFileName}\"";
        context.Response.Headers["X-Harness-Setup-Sha256"] = digest;
        context.Response.ContentLength = payload.Size + trailer.Length;
        await context.Response.SendFileAsync(path, cancellationToken);
        await context.Response.Body.WriteAsync(trailer, cancellationToken);
    }

    private static async Task<IResult> DownloadRegistrationAsync(
        Guid id, HttpContext context, CurrentIdentity identity, CompanionDeviceStore devices, CompanionInstanceStore instances, CompanionDeviceManagement management,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var owner = identity.User.Id;
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (!CompanionHttpsRule.IsHttps(context.Request)) return HttpsRequired(instance);
        var enrollment = await devices.GetEnrollmentAsync(owner, id, cancellationToken);
        if (enrollment is null) return RefuseSetup(SetupSecretResult.NotFound)!;
        var registration = await management.BuildRegistrationAsync(enrollment, cancellationToken);
        if (registration is null)
            return Results.Json(new { error = "Devices are not available yet. See /api/devices/support.", code = "setup_unavailable" }, statusCode: StatusCodes.Status409Conflict);
        var (json, secretHash) = registration.Value;
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(json));
        var fileName = $"harness-registration-{enrollment.DeviceId:D}.json";
        var result = await devices.ReplaceSetupSecretAsync(owner, id, secretHash, digest, fileName, time.GetUtcNow(), cancellationToken);
        if (RefuseSetup(result) is { } refusal) return refusal;
        MarkPrivate(context.Response);
        return Results.File(json, "application/json", fileName, enableRangeProcessing: false);
    }

    private static string GenericInstallerPath(CompanionPayloadEntry entry) =>
        $"/api/devices/installers/{Uri.EscapeDataString(entry.Platform)}/{Uri.EscapeDataString(entry.Arch)}";

    private static string GenericInstallerFileName(CompanionPayloadEntry entry)
    {
        var extension = Path.GetExtension(entry.SetupFileName);
        return string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase)
            ? $"{entry.SetupFileName[..^extension.Length]}-generic{extension}"
            : $"{entry.SetupFileName}-generic";
    }

    // Section 6.3: the same binary with no trailer, which asks for a registration file. It holds no
    // secret, but it is what gets the elevation prompt, so it comes over HTTPS like setup material.
    private static async Task DownloadGenericInstallerAsync(
        string platform, string architecture, HttpContext context, CompanionInstanceStore instances, CompanionPayloadStore payloads)
    {
        var cancellationToken = context.RequestAborted;
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (!CompanionHttpsRule.IsHttps(context.Request))
        {
            await HttpsRequired(instance).ExecuteAsync(context);
            return;
        }
        var payload = payloads.Find(platform, architecture);
        if (payload is null)
        {
            await Results.Json(new { error = payloads.Problem ?? "Harness carries no companion for this platform and architecture.", code = "payload_missing" },
                statusCode: StatusCodes.Status404NotFound).ExecuteAsync(context);
            return;
        }
        MarkPrivate(context.Response);
        context.Response.ContentType = "application/octet-stream";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{GenericInstallerFileName(payload)}\"";
        context.Response.Headers["X-Harness-Setup-Sha256"] = payload.Sha256;
        context.Response.ContentLength = payload.Size;
        await context.Response.SendFileAsync(payloads.PathOf(payload), cancellationToken);
    }

    private static async Task<IResult> DiscardSetupAsync(
        Guid deviceId, Guid enrollmentId, CurrentIdentity identity, CompanionDeviceManagement management, CancellationToken cancellationToken) =>
        await management.RevokeAsync(identity.User.Id, deviceId, cancellationToken, pendingEnrollmentId: enrollmentId)
            ? Results.NoContent()
            : Results.NotFound(new { error = "This setup is no longer pending. Check All devices for the registered computer." });

    private static async Task<IResult> RemoveAsync(Guid id, CurrentIdentity identity, CompanionDeviceManagement management, CancellationToken cancellationToken) =>
        await management.RevokeAsync(identity.User.Id, id, cancellationToken)
            ? Results.NoContent()
            : Results.NotFound(new { error = "This device does not exist." });
}

// Section 8.5's HTTPS requirement: setup material leaves only over HTTPS. NGINX sets X-Forwarded-Proto
// from its truthful $scheme on every proxied request (https only on its TLS listener), and forging it
// exposes only the forger's own download. OwnerOriginGate already refuses a scheme other than the public
// origin's, so this matters on a loopback http development origin, where no setup material may leave.
internal static class CompanionHttpsRule
{
    internal static bool IsHttps(HttpRequest request)
    {
        var forwarded = request.Headers[OwnerOriginGate.ForwardedProtoHeader];
        return forwarded.Count == 1 && string.Equals(forwarded[0], "https", StringComparison.Ordinal);
    }
}
