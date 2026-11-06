using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LanguagePackReference(string Id, string Version);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LanguageSyncRequest(ExecRootDescriptor Root, LanguagePackReference Pack, string Path,
    string? Content, string? BaselineContent, int WaitMilliseconds);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LanguageDiagnosticsRequest(ExecRootDescriptor Root, LanguagePackReference Pack, string? Path,
    bool Directory, int WaitMilliseconds);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LanguageNavigateRequest(ExecRootDescriptor Root, LanguagePackReference Pack, string Action,
    string Path, int Line, int Column, string? NewName, string? Query);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LanguageFormatRequest(ExecRootDescriptor Root, LanguagePackReference Pack, string Path,
    string? ContentBase64);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LanguageStatusRequest;

/// <summary>Problem counts of a whole (possibly truncated) diagnostic list.</summary>
internal sealed record LanguageDiagnosticTotals(int Error, int Warning, int Information, int Hint)
{
    internal static LanguageDiagnosticTotals Of(IEnumerable<LanguageDiagnostic> items)
    {
        var list = items.ToArray();
        return new(list.Count(item => item.Severity == "error"), list.Count(item => item.Severity == "warning"),
            list.Count(item => item.Severity == "information"), list.Count(item => item.Severity == "hint"));
    }
}

/// <summary>
/// <c>Truncated</c>: a list exceeded the reply bound, so a delta computed from these lists would
/// be wrong; <c>CurrentTotals</c> always counts the whole current list.
/// </summary>
internal sealed record LanguageSyncReply(string Status, string? Message, IReadOnlyList<LanguageDiagnostic>? Baseline,
    bool BaselineComplete, IReadOnlyList<LanguageDiagnostic> Current, bool Complete, LanguageDiagnosticTotals CurrentTotals,
    bool Truncated);

internal sealed record LanguageDiagnosticsReply(string Status, string? Message,
    IReadOnlyList<LanguageFileDiagnostics> Files, int AnalysedFiles, bool Truncated);

internal sealed record LanguageNavigateReply(string Status, string? Message, JsonObject? Result);

internal sealed record LanguageFormatReply(string Status, string? Message, string? ContentBase64, long DurationMilliseconds);

internal sealed record LanguageRuntimeLimits(int MaxSessions, long MemoryBudgetBytes, int IdleSeconds);

internal sealed record LanguageStatusReply(IReadOnlyList<LanguageSessionStatus> Sessions, LanguageRuntimeLimits Limits);

/// <summary>
/// Execution-container language-server control (<c>/v1/language/*</c>), behind the runtime's
/// bearer-token middleware like every control endpoint. Requests name an execution root by
/// descriptor and a pack by id and exact version; the execution container maps both to paths itself and
/// verifies the pack against the published index. Domain outcomes (starting, timeout,
/// unavailable, unsupported) are 200 replies with a status; malformed requests are 400.
/// </summary>
internal static class LanguageServerEndpoints
{
    internal const int MaximumWaitMilliseconds = 30_000;
    internal const int MaximumContentBytes = 1 << 20;
    internal const int MaximumFormatBytes = 256 << 10;
    internal const int MaximumNameCharacters = 256;
    internal const int MaximumReplyDiagnostics = 200;
    internal const int MaximumReplyTotalDiagnostics = 500;
    internal static readonly string[] Actions = ["definition", "references", "symbols", "hover", "rename_preview"];

    internal static IEndpointRouteBuilder MapLanguageServerEndpoints(this IEndpointRouteBuilder app,
        OwnerWorkspace workspaces, LanguageServerManager manager)
    {
        app.MapPost("/v1/language/sync", async (LanguageSyncRequest request, HttpContext context) =>
            await HandleAsync(async () =>
            {
                Validate(request.Pack, request.Path);
                ValidateContent(request.Content, "content");
                ValidateContent(request.BaselineContent, "baseline content");
                ValidateWait(request.WaitMilliseconds);
                var root = ResolveRoot(workspaces, request.Root);
                var pack = manager.ResolvePack(request.Pack.Id, request.Pack.Version);
                var result = await manager.SyncAsync(root, pack, request.Path, request.Content, request.BaselineContent,
                    TimeSpan.FromMilliseconds(request.WaitMilliseconds), context.RequestAborted);
                return Results.Ok(new LanguageSyncReply(result.Status, result.Message, result.Baseline?.Take(MaximumReplyDiagnostics).ToArray(),
                    result.BaselineComplete, result.Current.Take(MaximumReplyDiagnostics).ToArray(), result.Complete,
                    LanguageDiagnosticTotals.Of(result.Current),
                    result.Current.Count > MaximumReplyDiagnostics || (result.Baseline?.Count ?? 0) > MaximumReplyDiagnostics));
            }, message => new LanguageSyncReply(message.Status, message.Message, null, false, [], false,
                new LanguageDiagnosticTotals(0, 0, 0, 0), false)));
        app.MapPost("/v1/language/diagnostics", async (LanguageDiagnosticsRequest request, HttpContext context) =>
            await HandleAsync(async () =>
            {
                if (request.Path is not null || !request.Directory) Validate(request.Pack, request.Path ?? "");
                else Validate(request.Pack, null);
                ValidateWait(request.WaitMilliseconds);
                var root = ResolveRoot(workspaces, request.Root);
                var pack = manager.ResolvePack(request.Pack.Id, request.Pack.Version);
                var result = await manager.DiagnosticsAsync(root, pack, request.Path, request.Directory,
                    TimeSpan.FromMilliseconds(request.WaitMilliseconds), context.RequestAborted);
                var budget = MaximumReplyTotalDiagnostics;
                var files = new List<LanguageFileDiagnostics>();
                var truncated = false;
                foreach (var file in result.Files)
                {
                    if (budget <= 0) { truncated = true; break; }
                    var items = file.Diagnostics.Take(Math.Min(budget, MaximumReplyDiagnostics)).ToArray();
                    truncated |= items.Length < file.Diagnostics.Count;
                    budget -= items.Length;
                    files.Add(file with { Diagnostics = items });
                }
                return Results.Ok(new LanguageDiagnosticsReply(result.Status, result.Message, files, result.AnalysedFiles, truncated));
            }, message => new LanguageDiagnosticsReply(message.Status, message.Message, [], 0, false)));
        app.MapPost("/v1/language/navigate", async (LanguageNavigateRequest request, HttpContext context) =>
            await HandleAsync(async () =>
            {
                Validate(request.Pack, request.Path);
                if (!Actions.Contains(request.Action, StringComparer.Ordinal))
                    throw new ArgumentException("Navigation action is not supported.");
                if (request.Action != "symbols" && (request.Line is < 1 or > 10_000_000 || request.Column is < 1 or > 1_000_000))
                    throw new ArgumentException("Navigation position is outside its supported range.");
                if (request.Action == "rename_preview" != (request.NewName is not null)
                    || request.NewName is { } name && (name.Length is 0 or > MaximumNameCharacters || !TextBounds.IsPersistable(name)
                        || name.Any(char.IsControl)))
                    throw new ArgumentException("Rename requires one valid new name; other actions take none.");
                if (request.Query is not null && (request.Action != "symbols" || request.Query.Length > MaximumNameCharacters
                        || !TextBounds.IsPersistable(request.Query)))
                    throw new ArgumentException("A symbol query is valid only for the symbols action.");
                var root = ResolveRoot(workspaces, request.Root);
                var pack = manager.ResolvePack(request.Pack.Id, request.Pack.Version);
                var result = await manager.NavigateAsync(root, pack, new LanguageNavigation(request.Action, request.Path,
                    request.Line, request.Column, request.NewName, request.Query), context.RequestAborted);
                return Results.Ok(new LanguageNavigateReply(LanguageStatus.Ok, null, result));
            }, message => new LanguageNavigateReply(message.Status, message.Message, null)));
        app.MapPost("/v1/language/format", async (LanguageFormatRequest request, HttpContext context) =>
            await HandleAsync(async () =>
            {
                Validate(request.Pack, request.Path);
                string? content = null;
                if (request.ContentBase64 is not null)
                {
                    if (request.ContentBase64.Length > (MaximumFormatBytes + 2) / 3 * 4)
                        throw new ArgumentException("Formatter content exceeds its byte limit.");
                    try { content = LanguagePackText.StrictUtf8.GetString(Convert.FromBase64String(request.ContentBase64)); }
                    catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
                    { throw new ArgumentException("Formatter content must be base64 UTF-8 text."); }
                }
                var root = ResolveRoot(workspaces, request.Root);
                var pack = manager.ResolvePack(request.Pack.Id, request.Pack.Version);
                var result = await manager.FormatAsync(root, pack, request.Path, content, context.RequestAborted);
                if (result.Content is { } formatted && Encoding.UTF8.GetByteCount(formatted) > MaximumFormatBytes)
                    return Results.Ok(new LanguageFormatReply(LanguageStatus.Failed,
                        "Formatter output exceeds the formatter byte limit.", null, result.DurationMilliseconds));
                return Results.Ok(new LanguageFormatReply(result.Status, result.Message,
                    result.Content is null ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(result.Content)),
                    result.DurationMilliseconds));
            }, message => new LanguageFormatReply(message.Status, message.Message, null, 0)));
        var projectChecks = new LanguageProjectCheckRunner(manager);
        app.MapPost("/v1/language/project-check", async (LanguageProjectCheckRequest request, HttpContext context) =>
            await HandleAsync(async () =>
            {
                if (request.TimeoutSeconds is < 1 or > LanguagePackProjectChecks.MaximumTimeoutSeconds)
                    throw new ArgumentException("Project-check timeout is outside its supported range.");
                if (request.Packs is { } ids && (ids.Count > 32 || ids.Any(id => id is null || id.Length is 0 or > 32
                        || !LanguagePackManifest.IsSafeRelativePath(id) || id.Contains('/'))))
                    throw new ArgumentException("Project-check pack ids are invalid.");
                if (request.ChangedPaths is { } changed && (changed.Count > LanguagePackProjectChecks.MaximumChangedPaths
                        || changed.Any(path => path is null || !LanguagePackManifest.IsSafeRelativePath(path, ProjectCheckItem.MaximumPathCharacters))))
                    throw new ArgumentException("Changed paths must be at most 2,000 safe root-relative paths.");
                var root = ResolveProjectCheckRoot(workspaces, request.Root);
                var reply = await projectChecks.RunAsync(root, request.Packs, request.ChangedPaths,
                    TimeSpan.FromSeconds(request.TimeoutSeconds), context.RequestAborted);
                return Results.Ok(reply);
            }, message => new ProjectCheckReply((request.Packs ?? [""]).Select(id =>
                ProjectCheckResult.Without(id, "", null, message.Status, message.Message)).ToArray())));
        app.MapPost("/v1/language/status", (LanguageStatusRequest _) => Results.Ok(new LanguageStatusReply(manager.Status(),
            new LanguageRuntimeLimits(manager.Options.MaximumSessions, manager.Options.MemoryBudgetBytes,
                (int)manager.Options.IdleTimeout.TotalSeconds))));
        return app;
    }

    /// <summary>
    /// Maps a descriptor to its directory and sandbox policy exactly like the exec endpoints
    /// (<see cref="ExecSandboxRoots.Prepare"/>): an agent workspace, or a coding worktree in build
    /// or plan mode. The key separates modes because their policies differ.
    /// </summary>
    internal static LanguageRoot ResolveRoot(OwnerWorkspace workspaces, ExecRootDescriptor root)
    {
        ExecRootDescriptor.Validate(root, allowAgent: true, allowWorktree: true, allowProject: false);
        PreparedSandboxRoot prepared;
        try { prepared = ExecSandboxRoots.Prepare(workspaces, root); }
        catch (InvalidOperationException exception)
        {
            throw new LanguageOperationException(LanguageStatus.Unavailable, exception.Message);
        }
        var key = root.Kind == ExecRootDescriptor.AgentKind
            ? $"agent:{root.AgentId:D}"
            : $"worktree:{root.AgentId:D}:{root.ProjectId:D}:{root.ConversationId:D}:{root.Mode}";
        return new LanguageRoot(key, prepared.WorkingDirectory, prepared.Policy);
    }

    /// <summary>
    /// Project checks run in coding worktrees only (either mode: the check's own policy makes the
    /// worktree read-only), so their caches live under the project, outside the worktree.
    /// </summary>
    internal static ProjectCheckRoot ResolveProjectCheckRoot(OwnerWorkspace workspaces, ExecRootDescriptor root)
    {
        ExecRootDescriptor.Validate(root, allowAgent: false, allowWorktree: true, allowProject: false);
        PreparedSandboxRoot prepared;
        try { prepared = ExecSandboxRoots.Prepare(workspaces, root); }
        catch (InvalidOperationException exception)
        {
            throw new LanguageOperationException(LanguageStatus.Unavailable, exception.Message);
        }
        var repository = prepared.GitCommonDirectory!;
        return new ProjectCheckRoot(prepared.WorkingDirectory, repository, Path.GetDirectoryName(repository)!, root.ConversationId!.Value);
    }

    private static void Validate(LanguagePackReference? pack, string? path)
    {
        if (pack is null || pack.Id is null || pack.Version is null || pack.Id.Length is 0 or > 32 || pack.Version.Length is 0 or > 64
            || !LanguagePackManifest.IsSafeRelativePath(pack.Id) || pack.Id.Contains('/')
            || !LanguagePackManifest.IsSafeRelativePath(pack.Version) || pack.Version.Contains('/'))
            throw new ArgumentException("Language pack reference is invalid.");
        if (path is not null && (path.Length > 1024 || !LanguagePackManifest.IsSafeRelativePath(path)))
            throw new ArgumentException("Path must be a safe root-relative path.");
    }

    private static void ValidateContent(string? content, string name)
    {
        if (content is not null && (!TextBounds.IsPersistable(content) || Encoding.UTF8.GetByteCount(content) > MaximumContentBytes))
            throw new ArgumentException($"Document {name} is invalid or exceeds {MaximumContentBytes} bytes.");
    }

    private static void ValidateWait(int milliseconds)
    {
        if (milliseconds is < 0 or > MaximumWaitMilliseconds)
            throw new ArgumentException("Wait is outside its supported range.");
    }

    private static async Task<IResult> HandleAsync<T>(Func<Task<IResult>> operation, Func<LanguageOperationException, T> outcome)
    {
        try { return await operation(); }
        catch (LanguageOperationException exception) { return Results.Ok(outcome(exception)); }
        catch (Exception exception) when (exception is IOException or TimeoutException)
        {
            // A server that crashed or broke the protocol mid-request; its session restarts with backoff.
            return Results.Ok(outcome(new LanguageOperationException(LanguageStatus.Unavailable,
                "The language server became unavailable during the request: " + TextBounds.BoundDiagnostic(exception.Message, 300))));
        }
        catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
    }
}
