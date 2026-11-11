using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// <c>/api/language-packs</c> (docs/api.md): the packs this build offers with their install state,
/// install/uninstall operations (accepted, then run by <see cref="LanguagePackManager"/>), and the
/// execution container's language-server sessions. Packs are installation-wide tools.
/// </summary>
internal static class LanguagePackEndpoints
{
    internal static IEndpointRouteBuilder MapLanguagePacks(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/language-packs", async (LanguagePackManager manager, LanguagePackStore store, CancellationToken token) =>
        {
            await manager.WaitRecoveredAsync(token);
            var rows = await store.ListAsync(token);
            return Results.Ok(new
            {
                toolsVolume = new { available = manager.VolumeError is null, error = manager.VolumeError },
                packs = manager.Catalog.Packs.Select(pack => Describe(manager, rows, pack.Manifest)).ToArray()
            });
        }).RequireAdministrator();
        app.MapPost("/api/language-packs/{id}/install", async (string id, HttpContext context, LanguagePackManager manager,
            LanguagePackStore store, CurrentIdentity identity, CancellationToken token) =>
        {
            if (!await EmptyObjectBodyAsync(context, token))
                return Results.BadRequest(new { error = "Send an empty JSON object.", code = "invalid_request" });
            var outcome = await manager.RequestInstallAsync(id, identity.User.Id, token);
            return await ReplyAsync(outcome, id, manager, store, token);
        }).RequireAdministrator();
        app.MapDelete("/api/language-packs/{id}", async (string id, LanguagePackManager manager, LanguagePackStore store,
            CurrentIdentity identity, CancellationToken token) =>
            await ReplyAsync(await manager.RequestUninstallAsync(id, identity.User.Id, token), id, manager, store, token)).RequireAdministrator();
        app.MapGet("/api/language-packs/runtime", async (IOwnerRuntimes owners, CurrentIdentity identity, CancellationToken token) =>
        {
            // Passive: the caller's own environment, reported as stopped rather than started to ask.
            if (owners.TryRunning(identity.User.Id) is not { } runtime)
                return Results.Ok(new
                {
                    status = "stopped",
                    error = (string?)null,
                    limits = (object?)null,
                    sessions = Array.Empty<object>()
                });
            try
            {
                var reply = await runtime.PostLanguageRuntimeAsync<LanguageStatusReply>("v1/language/status",
                    new LanguageStatusRequest(), TimeSpan.FromSeconds(5), token);
                return Results.Ok(new
                {
                    status = "available",
                    error = (string?)null,
                    limits = new { reply.Limits.MaxSessions, reply.Limits.MemoryBudgetBytes, reply.Limits.IdleSeconds },
                    sessions = reply.Sessions.Take(64).Select(SessionView)
                });
            }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is NotSupportedException
                or HttpRequestException or TimeoutException or InvalidOperationException or System.Text.Json.JsonException
                or IOException or OperationCanceledException)
            {
                return Results.Ok(new
                {
                    status = "unavailable",
                    error = (string?)"The execution runtime did not report its language servers.",
                    limits = (object?)null,
                    sessions = Array.Empty<object>()
                });
            }
        }).RequireAdministrator();
        return app;
    }

    // One session of the caller's own Pod (the execution container serves one owner), so its agent is the caller's own. Keys are
    // agent:<agent> or worktree:<agent>:<project>:<conversation>:<mode>; only the kind and the agent are reported.
    internal static object SessionView(LanguageSessionStatus session)
    {
        var key = session.RootKey.Split(':');
        return new
        {
            session.PackId,
            session.PackVersion,
            root = key[0],
            agentId = key.Length > 1 && Guid.TryParse(key[1], out var agent) ? agent : (Guid?)null,
            session.State,
            session.RssBytes,
            session.StartedAt,
            lastUsedAt = session.LastUsedAt,
            session.Restarts,
            session.OpenDocuments,
            session.Error
        };
    }

    private static async Task<IResult> ReplyAsync(string outcome, string id, LanguagePackManager manager,
        LanguagePackStore store, CancellationToken token)
    {
        var (status, message) = outcome switch
        {
            "accepted" => (202, null),
            "unknown_pack" => (404, $"No language pack {id} is offered by this server."),
            "not_installed" => (404, $"Language pack {id} is not installed."),
            "already_installed" => (409, $"Language pack {id} is already installed at this version."),
            "operation_in_progress" => (409, $"Another operation for language pack {id} is in progress."),
            "tools_volume_unavailable" => (503, manager.VolumeError ?? "The tools volume is unavailable."),
            _ => throw new InvalidOperationException("Unknown language-pack operation outcome.")
        };
        if (status != 202) return Results.Json(new { error = message, code = outcome }, statusCode: status);
        var manifest = manager.Catalog.Find(id)?.Manifest ?? manager.Installed.FirstOrDefault(pack => pack.Id == id)?.Manifest;
        // A damaged pack this build no longer offers has no manifest to describe.
        return manifest is null
            ? Results.Json(new { id, operation = new { kind = "uninstall" } }, statusCode: 202)
            : Results.Json(Describe(manager, await store.ListAsync(token), manifest), statusCode: 202);
    }

    private static object Describe(LanguagePackManager manager, IReadOnlyList<LanguagePackRow> rows, LanguagePackManifest manifest)
    {
        var row = rows.FirstOrDefault(item => item.PackId == manifest.Id);
        var installed = manager.Installed.FirstOrDefault(pack => pack.Id == manifest.Id);
        var progress = manager.Progress(manifest.Id);
        return new
        {
            id = manifest.Id,
            language = manifest.Language,
            version = manifest.Version,
            summary = manifest.Summary,
            fileTypes = manifest.Files.Select(file => file.Pattern).ToArray(),
            features = new
            {
                diagnostics = true,
                navigation = true,
                formatter = manifest.Formatter?.Id,
                linters = manifest.Linters.Select(linter => linter.Id).ToArray()
            },
            requires = manifest.Requires.Select(requirement => new { name = requirement.Name, path = requirement.Path }).ToArray(),
            downloadBytes = manifest.DownloadBytes,
            components = manifest.Components.Select(component => new
            {
                id = component.Id,
                name = component.Name,
                version = component.Version,
                licence = component.Licence,
                licenceUrl = component.LicenceUrl,
                sourceUrl = component.Artifact.Url,
                bytes = component.Artifact.Bytes,
                sha256 = component.Artifact.Sha256
            }).ToArray(),
            defaultIgnores = manifest.DefaultIgnores,
            notes = manifest.Notes,
            // The language server's idle grace as the execution container applies it (the installed version's
            // manifest when installed); null: the runtime default, limits.idleSeconds of /runtime.
            idleSeconds = (installed?.Manifest ?? manifest).LanguageServer.IdleTimeoutMinutes * 60,
            // What the tools volume publishes is what agents use, so it is the installed pack even when its row has no
            // date (an install whose bookkeeping failed after the publish): it stays removable and its state is honest.
            installed = installed is null ? null : (object)new
            {
                version = installed.Version,
                installedAt = row?.InstalledAt,
                current = installed.Manifest.Sha256 == manifest.Sha256
            },
            operation = row?.Operation is null ? null : (object)new
            {
                kind = row.Operation,
                version = row.OperationVersion,
                startedAt = row.OperationStartedAt,
                phase = progress?.Phase ?? "queued",
                component = progress?.Component,
                bytesDone = progress?.BytesDone ?? 0,
                bytesTotal = progress?.BytesTotal ?? 0
            },
            lastError = row?.LastError is null ? null : (object)new { message = row.LastError, at = row.LastErrorAt }
        };
    }

    // Install takes no options: the pack and version are fixed by this server build.
    private static async Task<bool> EmptyObjectBodyAsync(HttpContext context, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()) return false;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 1024;
        try
        {
            await using var bounded = new BoundedReadStream(context.Request.Body, 1024,
                () => new InvalidDataException("Request body is too large."), leaveOpen: true);
            using var document = await System.Text.Json.JsonDocument.ParseAsync(bounded, cancellationToken: token);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && !document.RootElement.EnumerateObject().Any();
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidDataException) { return false; }
    }
}
