using System.Globalization;
using System.Text;
using System.Text.Json;
using Harness.Storage;
using Npgsql;

/// <summary>
/// Coding projects API (PHASE2-DESIGN D2, docs/api.md "Coding projects"). Owner-scoped; request
/// and response bodies use the API's camelCase JSON. Service conflicts map to 409, missing rows to
/// 404, invalid input to 400; git failures are reported as 409 with git's bounded diagnostic.
/// </summary>
internal static class CodingEndpoints
{
    internal const int MaxTitleLength = 200;
    internal const int MaxBrowserEntries = 1000;
    internal const int MaxFileBytes = 256 * 1024;

    internal static void MapCoding(this WebApplication app)
    {
        app.MapGet("/api/projects", ListProjectsAsync);
        app.MapPost("/api/projects", CreateProjectAsync);
        app.MapGet("/api/projects/{projectId:guid}", GetProjectAsync);
        app.MapPut("/api/projects/{projectId:guid}", UpdateProjectAsync);
        app.MapDelete("/api/projects/{projectId:guid}", DeleteProjectAsync);
        app.MapGet("/api/projects/{projectId:guid}/deletion", DeletionCheckAsync);
        app.MapPut("/api/projects/{projectId:guid}/default-branch", RenameDefaultBranchAsync);
        app.MapGet("/api/projects/{projectId:guid}/conversations", ListConversationsAsync);
        app.MapPost("/api/projects/{projectId:guid}/conversations", CreateConversationAsync);
        app.MapGet("/api/projects/{projectId:guid}/files", ListFilesAsync);
        app.MapGet("/api/projects/{projectId:guid}/file", ReadFileAsync);
        app.MapGet("/api/projects/{projectId:guid}/storage", StorageAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/coding", CodingStateAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/project-sources", ProjectSourcesAsync);
        app.MapPut("/api/conversations/{conversationId:guid}/coding/mode", SetModeAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/coding/sync", SyncAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/checkpoints", ListCheckpointsAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/checkpoints", SaveMilestoneAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/checkpoints/{checkpointId:guid}/diff", CheckpointDiffAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/diff", DiffAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/rewind", RewindAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/rewind/redo", RedoAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/parked-branches/{memberId:guid}/diff", ParkedDiffAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/parked-branches/{memberId:guid}/merge", MergeParkedAsync);
        app.MapDelete("/api/conversations/{conversationId:guid}/parked-branches/{memberId:guid}", DeleteParkedAsync);
        app.MapCodingTerminals();
        app.MapProjectDiagnostics();
    }

    /// <summary>
    /// The copy a project starts from: the directory <c>path</c> (its content becomes the project's root; default the whole
    /// workspace), or <c>paths</c>, files and folders kept in place. <c>conversationId</c> moves that conversation into the
    /// project; its agent's workspace is the source, and what to copy must be said.
    /// </summary>
    internal sealed record ImportRequest(Guid? AgentId, string? Path, Guid? ConversationId = null, string?[]? Paths = null);

    internal sealed record CloneRequest(string? Url, string? Token)
    {
        public override string ToString() => $"CloneRequest {{ Url = {Url}, Token = [redacted] }}";
    }

    internal sealed record CreateProjectRequest(string? Name, string? DefaultBranch, Guid? DefaultAgentId, Guid? DefaultProviderId,
        string? DefaultModel, ImportRequest? Import,
        [property: System.Text.Json.Serialization.JsonPropertyName("clone")] CloneRequest? CloneSource = null,
        StorageRequest? Storage = null, ProjectLanguageRequest? Language = null, bool? AddDefaultIgnores = null);

    /// <summary>
    /// Where a project lives (docs/remote-storage.md): <c>kind</c> <c>local</c> (default), <c>nfs</c>
    /// (<c>server</c>, <c>export</c>) or <c>smb</c> (<c>server</c>, <c>share</c>, <c>credential</c>), with
    /// optional <c>subdirectory</c> and allowlisted <c>options</c>. The credential is write-only.
    /// </summary>
    internal sealed record StorageRequest(string? Kind, string? Server, string? Export, string? Share, string? Subdirectory,
        string[]? Options, StorageCredentialRequest? Credential);

    internal sealed record StorageCredentialRequest(string? Username, string? Password, string? Domain)
    {
        public override string ToString() => $"StorageCredentialRequest {{ Username = {Username}, Domain = {Domain}, Password = [redacted] }}";
    }

    internal sealed record UpdateProjectRequest(long? Revision, string? Name, Guid? DefaultAgentId, Guid? DefaultProviderId,
        string? DefaultModel, long? SoftQuotaBytes, StorageRequest? Storage = null, SmbCredentialUpdate? StorageCredential = null,
        ProjectLanguageRequest? Language = null);

    /// <summary>Absent: settings unchanged (update) or defaults (create); present: replaces both values.</summary>
    internal sealed record ProjectLanguageRequest(string[]? Packs, bool? FormatOnEdit);

    internal sealed record DefaultBranchRequest(long? Revision, string? Name);

    internal sealed record CreateConversationRequest(string? Title, Guid? AgentId, Guid? ForkFromCheckpointId, int? SubagentNumber = null);

    // Undefined is the legacy request. Explicit null must never opt a caller into unscoped cancellation.
    internal sealed record ModeRequest(string? Mode, long? Revision, bool? CancelRunning,
        JsonElement ExpectedRunningJobs = default, JsonElement ExpectedOpenTerminals = default);

    internal sealed record RewindRequest(Guid? CheckpointId, string? Scope);

    internal sealed record MilestoneRequest(string? Label);

    private static IResult Invalid(string error) => Results.BadRequest(new { error });

    // An absent or foreign row is 404 with the error envelope every non-2xx carries (docs/api.md "Scope and errors").
    internal static IResult ProjectNotFound() => Results.NotFound(new { error = "The project was not found." });

    internal static IResult ConversationNotFound() => Results.NotFound(new { error = "The coding conversation was not found." });

    /// <summary>The 409 for a conversation without a worktree: <c>{ error }</c>, plus <c>code</c> when it was removed.</summary>
    internal static IResult WorktreeUnavailable(CodingWorktreeUnavailableException exception) => exception.Code is { } code
        ? Results.Conflict(new { error = exception.Message, code })
        : Results.Conflict(new { error = exception.Message });

    internal static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (CodingRunningJobsException exception)
        {
            return Results.Conflict(new { error = exception.Message, runningJobs = exception.Jobs, openTerminals = exception.Terminals });
        }
        catch (CodingSettlingException exception) { return Results.Conflict(new { error = exception.Message, code = "turn_settling" }); }
        catch (CodingConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
        catch (CodingWorktreeUnavailableException exception) { return WorktreeUnavailable(exception); }
        catch (KeyNotFoundException exception) { return Results.NotFound(new { error = exception.Message }); }
        catch (ProjectImport.ImportException exception) { return Invalid(exception.Message); }
        catch (RemoteStorageValidationException exception)
        {
            return Results.BadRequest(new { error = exception.Message, field = $"storage.{exception.Field}" });
        }
        catch (ArgumentException exception) { return Invalid(exception.Message); }
        catch (GitOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        catch (ProjectStorageOfflineException exception)
        {
            return Results.Json(new { error = exception.Message, code = ProjectStorageOfflineException.Code },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (OwnerRuntimeUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message, code = exception.Code },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (UpstreamException exception)
        {
            return Results.Json(new { error = exception.Message, code = exception.Code }, statusCode: UpstreamApi.Status(exception.Code));
        }
    }

    // Projects -------------------------------------------------------------------------------------

    // Its conversations' count and newest activity and its place are the project list's: null in an answer about one project.
    private static object ToResponse(CodingProject project, int? conversationCount = null, DateTime? lastActivityAt = null, long? position = null) => new
    {
        project.Id,
        project.Name,
        project.DefaultBranch,
        project.DefaultAgentId,
        project.DefaultProviderId,
        project.DefaultModel,
        project.StorageKind,
        storage = StorageSettingsResponse(project),
        project.State,
        project.MainCommit,
        project.SoftQuotaBytes,
        project.Revision,
        project.CreatedAt,
        project.UpdatedAt,
        language = new { packs = project.Language?.Packs, formatOnEdit = project.Language?.FormatOnEdit },
        conversationCount,
        lastActivityAt,
        position
    };

    // Pack ids this server offers or has installed, or that the project's saved selection already
    // names (a pack the server stopped offering stays selectable-away and never blocks an
    // unrelated save, such as an SMB credential replacement); at most 16, each once.
    private static bool ValidLanguage(ProjectLanguageRequest? request, LanguagePackManager packs, out ProjectLanguageSettings? settings,
        out string? error, IReadOnlyCollection<string>? saved = null)
    {
        settings = null;
        error = null;
        if (request is null) return true;
        if (request.Packs is { } ids)
        {
            var known = packs.Catalog.Packs.Select(pack => pack.Manifest.Id).Concat(packs.Installed.Select(pack => pack.Id))
                .Concat(saved ?? []).ToHashSet(StringComparer.Ordinal);
            if (ids.Length > 16 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || ids.Any(id => id is null || !known.Contains(id)))
            {
                error = "language.packs lists at most 16 distinct language-pack ids this server offers (see /api/language-packs) or the project already selects, or is null for all installed packs.";
                return false;
            }
        }
        settings = new ProjectLanguageSettings(request.Packs, request.FormatOnEdit);
        return true;
    }

    // The default ignores of the project's packs (its selection, else every installed pack), not already listed.
    internal static string DefaultIgnores(ProjectLanguageSettings? language, IReadOnlyList<InstalledLanguagePack> installed)
    {
        var packs = installed.Where(pack => language?.Packs is not { } ids || ids.Contains(pack.Id, StringComparer.Ordinal))
            .OrderBy(pack => pack.Id, StringComparer.Ordinal).ToArray();
        var lines = packs.SelectMany(pack => pack.Manifest.DefaultIgnores).Distinct(StringComparer.Ordinal).ToArray();
        return lines.Length == 0 ? "" : $"# Language packs ({string.Join(", ", packs.Select(pack => pack.Id))})\n{string.Join('\n', lines)}\n";
    }

    private static object ToResponse(CodingBranch branch) => new
    {
        branch.ConversationId,
        branch.ProjectId,
        branch.AgentId,
        branch.Title,
        branch.BranchName,
        branch.BaseCommit,
        branch.ForkedFromCheckpointId,
        branch.Status,
        worktree = new { state = branch.WorktreeState, error = branch.WorktreeError },
        mode = CodingModes.Name(branch.Mode),
        branch.ModeRevision,
        branch.SyncOperation,
        branch.LastActivityAt,
        branch.CreatedAt
    };

    // Non-secret share settings; the SMB credential is never returned (see the storage endpoint).
    private static object? StorageSettingsResponse(CodingProject project) => project.Storage is not { } storage ? null : new
    {
        storage.Kind,
        storage.Server,
        storage.Export,
        storage.Share,
        storage.Subdirectory,
        options = storage.Options ?? []
    };

    /// <summary>The remote settings of a create request; null for local storage.</summary>
    private static (RemoteStorageSettings? Settings, SmbCredential? Credential) ParseStorage(StorageRequest? request)
    {
        if (request is null || request.Kind is null or "local")
        {
            if (request is not null && (request.Server ?? request.Export ?? request.Share ?? request.Subdirectory) is not null
                || request?.Options is { Length: > 0 } || request?.Credential is not null)
                throw new RemoteStorageValidationException("kind", "Local storage takes no share settings; set kind to nfs or smb.");
            return (null, null);
        }
        RemoteStorageValidation.ParseKind(request.Kind);
        var settings = new RemoteStorageSettings(request.Kind, request.Server ?? "", request.Export, request.Share,
            request.Subdirectory, request.Options ?? []);
        var credential = request.Credential is { } given ? new SmbCredential(given.Username ?? "", given.Password ?? "", given.Domain) : null;
        return (settings, credential);
    }

    private static async Task<IResult> ListProjectsAsync(CodingService service, CurrentIdentity identity, CancellationToken cancellationToken) =>
        Results.Ok((await service.Store.ListProjectsAsync(identity.User.Id, cancellationToken))
            .Select(item => ToResponse(item.Project, item.ConversationCount, item.LastActivityAt, item.Position)));

    private static Task<IResult> CreateProjectAsync(CreateProjectRequest request, CodingService service, CurrentIdentity identity,
        LanguagePackManager packs, ProviderPluginDescriptorCatalog providerPlugins, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (!ValidLanguage(request.Language, packs, out var language, out var languageError)) return Invalid(languageError!);
        if (request.AddDefaultIgnores == true && request.CloneSource is not null)
            return Invalid("addDefaultIgnores applies to new and imported projects; a cloned history is not rewritten. Add the ignores in a conversation.");
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > CodingSchema.MaximumProjectNameLength || !TextBounds.IsPersistable(name))
            return Invalid($"name must contain 1 to {CodingSchema.MaximumProjectNameLength} characters after trimming.");
        var branch = request.DefaultBranch?.Trim() is { Length: > 0 } value ? value : "main";
        if (!CodingSchema.IsValidDefaultBranch(branch))
            return Invalid($"defaultBranch must be {CodingSchema.DefaultBranchRule}.");
        if (!ValidModel(request.DefaultProviderId, request.DefaultModel, out var model, out var modelError)) return Invalid(modelError!);
        if (await ProviderCannotChatAsync(request.DefaultProviderId, service, providerPlugins, identity.User.Id, cancellationToken) is { } refusal)
            return refusal;
        string? path = null;
        IReadOnlyList<string>? paths = null;
        if (request.Import is { } import)
        {
            if (import.ConversationId == Guid.Empty || import.AgentId == Guid.Empty || import.ConversationId is null && import.AgentId is null)
                return Invalid("import.agentId names the agent whose workspace is copied, or import.conversationId the conversation that moves.");
            if (import.Paths is not null && import.Path is not null)
                return Invalid("import takes path (one directory, which becomes the project's root) or paths (files and folders kept in place), not both.");
            if (import.ConversationId is not null && import.Paths is null && import.Path is null)
                return Invalid("import.paths or import.path says which files come with import.conversationId ([] for none).");
            if (import.Paths is { } chosen)
            {
                paths = ProjectImport.NormalizeSourcePaths(chosen);
                if (paths is null)
                    return Invalid($"import.paths must hold at most {ProjectImport.MaximumPaths} relative paths inside the agent workspace (no '..').");
            }
            else
            {
                path = ProjectImport.NormalizeSourcePath(import.Path);
                if (path is null) return Invalid("import.path must be a relative directory inside the agent workspace (no '..').");
            }
        }
        if (request.CloneSource is { } clone && (request.Import is not null || string.IsNullOrWhiteSpace(clone.Url)))
            return Invalid("clone needs url (https://github.com/OWNER/REPOSITORY) and excludes import.");
        var (storage, credential) = ParseStorage(request.Storage);
        var created = await service.CreateProjectAsync(identity.User.Id, name, branch, request.DefaultAgentId,
            request.DefaultProviderId, model, request.Import?.AgentId, path, cancellationToken,
            request.CloneSource?.Url, request.CloneSource?.Token, storage, credential, language,
            request.AddDefaultIgnores == true ? DefaultIgnores(language, packs.Installed) : null, paths, request.Import?.ConversationId);
        return Results.Created($"/api/projects/{created.Project.Id}", new
        {
            project = ToResponse(created.Project),
            import = created.Import,
            omittedFiles = created.OmittedFiles.Take(GitEngine.MaximumOmittedReported),
            conversation = created.Conversation is { } moved ? ToResponse(moved.Branch) : null,
            worktreeError = created.Conversation?.WorktreeError
        });
    });

    private static Task<IResult> ProjectSourcesAsync(Guid conversationId, CodingService service, WorkspaceSettings workspaces,
        CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
        await ProjectFromConversation.SourcesAsync(service.Store, workspaces, identity.User.Id, conversationId, cancellationToken) is { } sources
            ? Results.Ok(sources) : ApiErrors.NotFound("conversation"));

    /// <summary>
    /// A pinned provider must be able to run the project's conversations: its type and Use for setting
    /// (<see cref="ProviderPluginDescriptor.Supports(ProviderPurpose, ProviderUseFor)"/>). One missing, foreign or being
    /// removed is left to the projects trigger, which refuses it as before.
    /// </summary>
    private static async Task<IResult?> ProviderCannotChatAsync(Guid? providerId, CodingService service,
        ProviderPluginDescriptorCatalog providerPlugins, Guid ownerUserId, CancellationToken cancellationToken)
    {
        if (providerId is not { } id) return null;
        await using var ownerDb = await service.Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT type, (configuration->'useFor')::text FROM providers WHERE id = @id AND (owner_user_id IS NULL OR owner_user_id = @owner)",
            ownerDb.Connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return providerPlugins.TryGet(reader.GetString(0), out var descriptor)
            && descriptor.Supports(ProviderPurpose.Chat, ProviderUsage.FromStored(reader.IsDBNull(1) ? null : reader.GetString(1)))
            ? null
            : Results.Conflict(new { error = ProviderUsage.NotForConversations });
    }

    private static bool ValidModel(Guid? provider, string? model, out string? normalized, out string? error)
    {
        normalized = model?.Trim() is { Length: > 0 } text ? text : null;
        error = null;
        if (normalized is not null && (normalized.Length > 500 || !TextBounds.IsPersistable(normalized)))
            error = "defaultModel must be at most 500 characters.";
        else if (normalized is not null && provider is null)
            error = "defaultModel needs defaultProviderId.";
        return error is null;
    }

    private static async Task<IResult> GetProjectAsync(Guid projectId, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) =>
        await service.Store.GetProjectAsync(identity.User.Id, projectId, cancellationToken) is { } project
            ? Results.Ok(ToResponse(project)) : ProjectNotFound();

    private static Task<IResult> UpdateProjectAsync(Guid projectId, UpdateProjectRequest request, CodingService service,
        CurrentIdentity identity, LanguagePackManager packs, ProviderPluginDescriptorCatalog providerPlugins,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (request.Revision is not > 0) return Invalid("revision must be the project's current positive revision.");
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > CodingSchema.MaximumProjectNameLength || !TextBounds.IsPersistable(name))
            return Invalid($"name must contain 1 to {CodingSchema.MaximumProjectNameLength} characters after trimming.");
        if (!ValidModel(request.DefaultProviderId, request.DefaultModel, out var model, out var modelError)) return Invalid(modelError!);
        var quota = request.SoftQuotaBytes ?? 10L * 1024 * 1024 * 1024;
        if (quota is < 1024 * 1024 or > 1L << 50) return Invalid("softQuotaBytes must be between 1 MiB and 1 PiB.");
        var current = await service.Store.GetProjectAsync(identity.User.Id, projectId, cancellationToken);
        if (current is null) return ProjectNotFound();
        if (!ValidLanguage(request.Language, packs, out var language, out var languageError, current.Language?.Packs))
            return Invalid(languageError!);
        // A pin left unchanged is not judged again, as with the projects trigger: a provider changed since is refused at
        // its next turn, as a disabled one is.
        if (request.DefaultProviderId != current.DefaultProviderId
            && await ProviderCannotChatAsync(request.DefaultProviderId, service, providerPlugins, identity.User.Id, cancellationToken) is { } refusal)
            return refusal;
        // A project's storage is fixed at creation (docs/remote-storage.md): moving a repository,
        // its worktrees and caches between storages is not done in place. Repeating the current
        // settings is accepted, so a settings form can send them back unchanged.
        if (request.Storage is not null)
        {
            var (storage, _) = ParseStorage(request.Storage with { Credential = null });
            if (!SameStorage(storage, current.Storage))
                return Results.Conflict(new
                {
                    error = "A project's storage cannot be changed after creation. Create a new project on the other storage " +
                            "(import or clone), then delete this one.",
                    code = "storage_change_unsupported"
                });
        }
        // The credential is checked before the row is saved, so a refused credential changes nothing.
        if (request.StorageCredential is { Action: not "keep" } credentialUpdate)
            await service.ValidateStorageCredentialUpdateAsync(current, credentialUpdate, cancellationToken);
        var project = await service.Store.UpdateProjectAsync(identity.User.Id, projectId, request.Revision.Value, name,
            request.DefaultAgentId, request.DefaultProviderId, model, quota, cancellationToken, language);
        if (project is null) return ProjectNotFound();
        if (request.StorageCredential is { Action: not "keep" } update)
            await service.UpdateStorageCredentialAsync(project, update, cancellationToken);
        return Results.Ok(ToResponse(project));
    });

    private static Task<IResult> RenameDefaultBranchAsync(Guid projectId, DefaultBranchRequest request, CodingService service,
        CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (request.Revision is not > 0) return Invalid("revision must be the project's current positive revision.");
        var name = request.Name?.Trim() ?? "";
        if (!CodingSchema.IsValidDefaultBranch(name))
            return Invalid($"name must be {CodingSchema.DefaultBranchRule}.");
        return Results.Ok(ToResponse(await service.RenameDefaultBranchAsync(identity.User.Id, projectId, request.Revision.Value, name,
            cancellationToken)));
    });

    private static bool SameStorage(RemoteStorageSettings? requested, RemoteStorageSettings? current) =>
        requested is null || current is null
            ? requested is null && current is null
            : requested.Kind == current.Kind && requested.Server == current.Server && requested.Export == current.Export
              && requested.Share == current.Share && requested.Subdirectory == current.Subdirectory
              && (requested.Options ?? []).SequenceEqual(current.Options ?? [], StringComparer.Ordinal);

    /// <summary>
    /// Before a client deletes a project's conversations in order to delete the project: whatever refuses the project's
    /// deletion regardless of them (a channel binding that targets it), so the client deletes nothing for a project that stays.
    /// </summary>
    private static Task<IResult> DeletionCheckAsync(Guid projectId, CodingService service, ProjectStorage projectStorage, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
        {
            var project = await service.Store.GetProjectAsync(identity.User.Id, projectId, cancellationToken);
            if (project is null) return ProjectNotFound();
            // A remote project's deletion ends with the unmount of its share: a helper that does not answer is known here.
            var blocker = await service.Store.ProjectDeletionBlockerAsync(identity.User.Id, projectId, cancellationToken)
                          ?? (project.IsRemote ? await projectStorage.UnmountBlockerAsync(identity.User.Id, projectId, cancellationToken) : null);
            return Results.Ok(new { blocker });
        });

    private static Task<IResult> DeleteProjectAsync(Guid projectId, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
        await service.DeleteProjectAsync(identity.User.Id, projectId, cancellationToken) ? Results.NoContent() : ProjectNotFound());

    /// <summary>
    /// The live conversations with each branch's ahead/behind against the default branch (null while
    /// its branch does not exist: worktree pending, archived, or git unavailable), its pull request, and
    /// whether it is working (<c>running</c>) or waits for an answer (<c>needsInput</c>).
    /// </summary>
    private static async Task<IResult> ListConversationsAsync(Guid projectId, CodingService service, UpstreamService upstream,
        CurrentIdentity identity, ILogger<CodingService> logger, CancellationToken cancellationToken)
    {
        var project = await service.Store.GetProjectAsync(identity.User.Id, projectId, cancellationToken);
        if (project is null) return ProjectNotFound();
        // Retention retires a merged branch's refs after 30 days, not its conversation: the transcript is still the
        // user's (and still counts for the project's deletion), so the row stays listed as long as the conversation exists.
        var branches = (await service.Store.ListBranchesAsync(identity.User.Id, projectId, includeRetired: true, cancellationToken))
            .Where(branch => branch.ConversationExists && !branch.IsMember).ToArray();
        IReadOnlyDictionary<string, (int Ahead, int Behind)> counts = new Dictionary<string, (int, int)>();
        if (project.State == "ready" && branches.Length > 0)
        {
            try { counts = await service.BranchAheadBehindAsync(project, cancellationToken); }
            // The git calls pass the storage gate (GitEngine.RunAsync). An offline share leaves the rows
            // (database state) listed with unknown counts, as the coding state reports it in gitError.
            catch (ProjectStorageOfflineException) { }
            // A passive read, so a stopped environment is not started for it: the counts are simply unknown.
            catch (OwnerRuntimeUnavailableException) { }
            catch (Exception failure) when (failure is GitOperationException or InvalidOperationException or IOException)
            {
                // The rail shows unknown counts; the selected conversation's coding state reports git errors.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(failure, "Branch counts of project {ProjectId} could not be read", projectId);
            }
        }
        var pulls = await upstream.ListPullRequestSummariesAsync(identity.User.Id, projectId, cancellationToken);
        var works = await service.Store.ListConversationWorkAsync(identity.User.Id, projectId, cancellationToken);
        return Results.Ok(branches.Select(branch =>
        {
            var known = counts.TryGetValue($"refs/heads/{branch.BranchName}", out var count);
            var listed = works.TryGetValue(branch.ConversationId, out var work);
            // ToResponse's fields plus the rail's branch details.
            return new
            {
                branch.ConversationId,
                branch.ProjectId,
                branch.AgentId,
                branch.Title,
                branch.BranchName,
                branch.BaseCommit,
                branch.ForkedFromCheckpointId,
                branch.Status,
                worktree = new { state = branch.WorktreeState, error = branch.WorktreeError },
                mode = CodingModes.Name(branch.Mode),
                branch.ModeRevision,
                branch.SyncOperation,
                // Its newest turn, as in the other lists; a conversation deleted between the two reads keeps its branch's time.
                lastActivityAt = listed ? work.LastActivityAt : branch.LastActivityAt,
                branch.CreatedAt,
                position = work.Position,
                ahead = known ? count.Ahead : (int?)null,
                behind = known ? count.Behind : (int?)null,
                pullRequest = pulls.TryGetValue(branch.ConversationId, out var pull)
                    ? new { number = pull.Number, state = pull.State, url = pull.Url } : null,
                running = work.Running,
                needsInput = work.NeedsInput
            };
        }));
    }

    private static Task<IResult> CreateConversationAsync(Guid projectId, CreateConversationRequest request, CodingService service,
        CurrentIdentity identity, ProviderPluginDescriptorCatalog providerPlugins, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var title = request.Title?.Trim() is { Length: > 0 } value ? value : "New coding conversation";
        if (title.Length > MaxTitleLength || !TextBounds.IsPersistable(title))
            return Invalid($"title must contain at most {MaxTitleLength} characters after trimming.");
        if (request.SubagentNumber is { } number && !SubagentNumber.IsValid(number)) return Invalid(SubagentNumber.Error);
        var project = await service.Store.GetProjectAsync(identity.User.Id, projectId, cancellationToken);
        if (project is null) return ProjectNotFound();
        // A project without its own provider takes the person's Chat preference, as a chat conversation does: refused
        // with the fix when that provider cannot serve it, before a branch and worktree are made for it.
        if (project.DefaultProviderId is null)
        {
            await using var ownerDb = await service.Store.ScopeAsync(identity.User.Id, cancellationToken);
            if (await RefusedConversationProvider.UnusablePersonalDefaultAsync(
                    ownerDb.Connection, ownerDb.Transaction, identity.User.Id, providerPlugins, cancellationToken) is { } unusable)
                return Results.Conflict(new { error = unusable, code = "default_provider_unusable" });
            await using var effective = new NpgsqlCommand("SELECT harness_effective_chat_provider(@owner) IS NULL", ownerDb.Connection, ownerDb.Transaction);
            effective.Parameters.AddWithValue("owner", identity.User.Id);
            if (await effective.ExecuteScalarAsync(cancellationToken) is true) return FeatureEndpoints.NoChatProvider(identity.User);
        }
        var created = await service.CreateConversationAsync(identity.User.Id, project, request.AgentId, title,
            request.ForkFromCheckpointId, cancellationToken, request.SubagentNumber);
        return Results.Created($"/api/conversations/{created.Branch.ConversationId}/coding",
            new { conversation = ToResponse(created.Branch), worktreeError = created.WorktreeError });
    });

    // Conversation coding state --------------------------------------------------------------------

    private static Task<IResult> CodingStateAsync(Guid conversationId, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var branch = await service.Store.GetBranchAsync(identity.User.Id, conversationId, cancellationToken);
        if (branch is null || !branch.ConversationExists) return ConversationNotFound();
        var diagnostics = await service.Store.ListOpenDiagnosticsAsync(identity.User.Id, branch.ProjectId, branch.ConversationId, 20, cancellationToken);
        var latest = await service.Store.LatestCheckpointAsync(identity.User.Id, conversationId, cancellationToken);
        CodingPendingRewind? pendingRewind;
        Guid? buildRequest;
        IReadOnlyList<CodingParkedBranch> parked;
        await using (var ownerDb = await service.Store.ScopeAsync(identity.User.Id, cancellationToken))
        {
            pendingRewind = await CodingStore.PendingRewindAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, cancellationToken);
            buildRequest = await CodingStore.BuildRequestAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, cancellationToken);
            parked = await service.ParkedBranchesAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, cancellationToken);
        }
        object? git = null;
        string? gitError = null;
        if (branch.WorktreeState == "present")
        {
            try
            {
                // This view is re-read on every state change, so it never starts a Pod. Stopped, the git
                // part is absent: not an error, and the rest of the view is the database's.
                var worktree = service.Worktree(branch) with { Passive = true };
                var engine = service.Engine;
                var head = await engine.CurrentBranchAsync(worktree.Root, cancellationToken);
                var (ahead, behind) = await engine.AheadBehindAsync(worktree.Root, $"refs/heads/{branch.BaseBranch}", cancellationToken);
                var (entries, truncated) = await engine.StatusAsync(worktree.Root, 50, cancellationToken);
                var conflicts = branch.SyncOperation is null ? [] : await engine.ConflictedPathsAsync(worktree.Root, cancellationToken);
                var violations = await service.GuardAsync(worktree, null, cancellationToken);
                git = new
                {
                    head = head is null ? null : head["refs/heads/".Length..],
                    ahead,
                    behind,
                    changed = entries.Select(entry => new { status = entry.Status, path = entry.Path }),
                    changedTruncated = truncated,
                    conflicts,
                    invariantViolations = violations
                };
            }
            catch (OwnerRuntimeUnavailableException exception) when (exception.Code == OwnerRuntimeUnavailableException.Stopped) { }
            catch (Exception exception) when (exception is GitOperationException or ProjectStorageOfflineException or OwnerRuntimeUnavailableException)
            { gitError = exception.Message; }
        }
        return Results.Ok(new
        {
            conversation = ToResponse(branch),
            @base = branch.BaseBranch,
            planPath = CodingOverlay.PlanPath(branch.ConversationId),
            // A branched conversation's plan is the original's until it writes its own.
            earlierPlanPath = await service.EarlierPlanAsync(branch, cancellationToken),
            git,
            gitError,
            latestCheckpoint = latest is null ? null : CheckpointResponse(latest),
            pendingRewind = PendingRewindResponse(pendingRewind),
            buildRequested = BuildRequestedResponse(buildRequest),
            diagnostics,
            // Isolated subagents of this conversation that retired with unmerged work (docs/coding.md#isolated-subagent-branches).
            parkedBranches = parked.Select(ParkedResponse)
        });
    });

    private static object ParkedResponse(CodingParkedBranch branch) => new
    {
        conversationId = branch.ConversationId,
        handle = branch.Handle,
        title = branch.Title,
        branch = branch.BranchName,
        parkedAt = branch.ParkedAt,
        unmerged = branch.Unmerged is not { } work ? null : new { commits = work.Commits, files = work.Files, insertions = work.Insertions, deletions = work.Deletions }
    };

    private static Task<IResult> ParkedDiffAsync(Guid conversationId, Guid memberId, int? maxBytes, CodingService service,
        CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (!ValidBound(maxBytes, out var bound)) return Invalid($"maxBytes must be from {GitTools.MinMaxBytes} to {GitTools.MaxMaxBytes}.");
        var (diff, from, member) = await service.ParkedDiffAsync(identity.User.Id, conversationId, memberId, bound, cancellationToken);
        return Results.Ok(new
        {
            branch = member.BranchName,
            fromCommit = from,
            filesChanged = diff.Stats.FilesChanged,
            insertions = diff.Stats.Insertions,
            deletions = diff.Stats.Deletions,
            patch = diff.Text,
            truncated = diff.Truncated
        });
    });

    private static Task<IResult> MergeParkedAsync(Guid conversationId, Guid memberId, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        try
        {
            var merged = await service.MergeParkedAsync(identity.User.Id, conversationId, memberId, cancellationToken);
            return Results.Ok(new
            {
                status = merged.Status,
                commit = merged.Commit,
                filesChanged = merged.Stats.FilesChanged,
                insertions = merged.Stats.Insertions,
                deletions = merged.Stats.Deletions
            });
        }
        catch (CodingMergeConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message, code = "merge_conflicts", conflicts = exception.Conflicts.Take(200) });
        }
    });

    private static Task<IResult> DeleteParkedAsync(Guid conversationId, Guid memberId, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        await service.DeleteParkedAsync(identity.User.Id, conversationId, memberId, cancellationToken);
        return Results.NoContent();
    });

    private static Task<IResult> SetModeAsync(Guid conversationId, ModeRequest request, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var mode = request.Mode switch
        {
            "plan" => CodingMode.Plan,
            "build" => CodingMode.Build,
            _ => (CodingMode?)null
        };
        if (mode is null) return Invalid("mode must be plan or build.");
        if (request.Revision is <= 0) return Invalid("revision must be positive when given.");
        CodingPlanConfirmation? confirmation = null;
        if (request.ExpectedRunningJobs.ValueKind != JsonValueKind.Undefined || request.ExpectedOpenTerminals.ValueKind != JsonValueKind.Undefined)
        {
            if (mode != CodingMode.Plan || request.CancelRunning != true)
                return Invalid("Expected work is only valid when switching to Plan with cancelRunning: true.");
            // A lower current scheduler setting can coexist with work admitted under
            // an earlier setting. Use the supported ceiling when bounding the request.
            var jobs = ExpectedIds(request.ExpectedRunningJobs, "expectedRunningJobs", ExecJobSchedulingPolicy.MaximumOwnerLimit);
            var terminals = ExpectedIds(request.ExpectedOpenTerminals, "expectedOpenTerminals", CodingTerminalService.PerConversationLimit);
            if (jobs.Count == 0 && terminals.Count == 0)
                return Invalid("Confirm at least one background job or terminal.");
            confirmation = new(jobs, terminals);
        }
        var (current, revision) = await service.SetModeAsync(identity.User.Id, conversationId, mode.Value, request.Revision,
            request.CancelRunning == true, cancellationToken, confirmation);
        return Results.Ok(new { mode = CodingModes.Name(current), revision });
    });

    private static HashSet<Guid> ExpectedIds(JsonElement value, string field, int limit)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > limit)
            throw new ArgumentException($"{field} must be an array of at most {limit} IDs.");
        var ids = new HashSet<Guid>();
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id) || id == Guid.Empty || !ids.Add(id))
                throw new ArgumentException($"{field} must contain distinct, nonempty UUIDs.");
        return ids;
    }

    /// <summary>
    /// The user's "Sync with base": <c>{ status: synced | up_to_date, ahead, behind }</c>, or <c>409 sync_conflicts</c>
    /// with the conflicted paths (at most 200) after the rebase was undone. A rebase that fails for another reason is a
    /// plain <c>409</c> with git's diagnostic (<see cref="CodingService.SyncWithBaseAsync"/> undid it first).
    /// </summary>
    private static Task<IResult> SyncAsync(Guid conversationId, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        try
        {
            var synced = await service.SyncWithBaseAsync(identity.User.Id, conversationId, cancellationToken);
            return Results.Ok(new { status = synced.Status, ahead = synced.Ahead, behind = synced.Behind });
        }
        catch (CodingSyncConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message, code = "sync_conflicts", conflicts = exception.Conflicts.Take(200) });
        }
    });

    internal static object? PendingRewindResponse(CodingPendingRewind? rewind) => rewind is null ? null : new
    {
        rewindId = rewind.RewindId,
        scope = rewind.Scope,
        checkpointId = rewind.CheckpointId,
        sequence = rewind.Sequence,
        restoredFileCount = rewind.RestoredFileCount,
        createdAt = rewind.CreatedAt,
        redoable = rewind.Redoable
    };

    /// <summary>The Plan-mode question that asks to switch to Build (<c>ask_user</c> intent), by tool execution ID.</summary>
    internal static object? BuildRequestedResponse(Guid? questionId) => questionId is { } id ? new { questionId = id } : null;

    internal static object CheckpointResponse(CodingCheckpoint checkpoint) => new
    {
        checkpoint.Id,
        checkpoint.Sequence,
        kind = CodingCheckpoint.KindName(checkpoint.Kind),
        checkpoint.RunId,
        checkpoint.RunSequence,
        checkpoint.Label,
        commit = checkpoint.CommitSha,
        checkpoint.FilesChanged,
        checkpoint.Insertions,
        checkpoint.Deletions,
        checkpoint.OmittedFiles,
        available = !checkpoint.RefDeleted,
        branchStart = checkpoint.IsBranchStart,
        checkpoint.CreatedAt
    };

    private static async Task<IResult> ListCheckpointsAsync(Guid conversationId, int? limit, int? before, CodingService service,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 200) return Invalid("limit must be from 1 to 200.");
        if (before is < 1) return Invalid("before must be a positive checkpoint sequence.");
        var branch = await service.Store.GetBranchAsync(identity.User.Id, conversationId, cancellationToken);
        if (branch is null) return ConversationNotFound();
        var size = limit ?? 50;
        var page = await service.Store.ListCheckpointsAsync(identity.User.Id, conversationId, size + 1, before, cancellationToken);
        return Results.Ok(new { checkpoints = page.Take(size).Select(CheckpointResponse), more = page.Count > size });
    }

    /// <summary>
    /// The user's milestone: <c>{ label }</c> (one line, 1 to <see cref="CodingSchema.MaximumCheckpointLabelLength"/>
    /// characters after trimming; the rule of <c>git_checkpoint save</c>) commits the uncommitted changes under that name:
    /// <c>{ status: saved, checkpoint }</c>, or <c>{ status: no_changes, checkpoint: null, note }</c> when there are none.
    /// </summary>
    private static Task<IResult> SaveMilestoneAsync(Guid conversationId, MilestoneRequest request, CodingService service,
        CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var label = request.Label?.Trim();
        if (string.IsNullOrEmpty(label) || label.Length > CodingSchema.MaximumCheckpointLabelLength || !TextBounds.IsPersistable(label)
            || label.Any(char.IsControl))
            return Invalid($"label must be one line of 1 to {CodingSchema.MaximumCheckpointLabelLength} characters after trimming.");
        var saved = await service.SaveUserMilestoneAsync(identity.User.Id, conversationId, label, cancellationToken);
        return Results.Ok(saved is null
            ? new { status = "no_changes", checkpoint = (object?)null, note = (string?)CodingService.NothingToSave }
            : new { status = "saved", checkpoint = (object?)CheckpointResponse(saved), note = (string?)null });
    });

    /// <summary>
    /// A checkpoint's change, from the base that its recorded stats count: a turn commit or a
    /// milestone against its parent commit (the branch tip before it, so the whole turn), a step
    /// or a sync against the previous checkpoint, the branch start against nothing. <c>from</c>
    /// (a checkpoint of this conversation) overrides the base.
    /// </summary>
    private static Task<IResult> CheckpointDiffAsync(Guid conversationId, Guid checkpointId, Guid? from, bool? statOnly, int? maxBytes,
        CodingService service, CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (!ValidBound(maxBytes, out var bound)) return Invalid($"maxBytes must be from {GitTools.MinMaxBytes} to {GitTools.MaxMaxBytes}.");
        var root = await service.CheckpointReadRootAsync(identity.User.Id, conversationId, cancellationToken);
        var checkpoint = await service.Store.GetCheckpointAsync(identity.User.Id, conversationId, checkpointId, cancellationToken)
                         ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation.");
        string @base;
        CodingCheckpoint? fromCheckpoint = null;
        string? fromCommit = null;
        if (from is { } requested)
        {
            fromCheckpoint = await service.Store.GetCheckpointAsync(identity.User.Id, conversationId, requested, cancellationToken)
                             ?? throw new KeyNotFoundException("The from checkpoint was not found in this conversation.");
            @base = "checkpoint";
        }
        // Where a branch started is counted from the last checkpoint that came with its history.
        else if (checkpoint.Kind is CodingCheckpointKind.Turn or CodingCheckpointKind.Milestone && !checkpoint.IsBranchStart)
        {
            fromCommit = await service.Engine.ResolveAsync(root, checkpoint.CommitSha + "^1", cancellationToken)
                         ?? throw new CodingConflictException("The commit before this checkpoint is no longer available.");
            @base = "parent";
        }
        else
        {
            fromCheckpoint = checkpoint.Sequence == 1 ? null
                : (await service.Store.ListCheckpointsAsync(identity.User.Id, conversationId, 1, checkpoint.Sequence, cancellationToken)).FirstOrDefault();
            @base = fromCheckpoint is null ? "none" : "previous";
        }
        fromCommit ??= fromCheckpoint?.CommitSha;
        var fromTree = fromCheckpoint?.TreeSha
                       ?? (fromCommit is null ? checkpoint.TreeSha : await service.Engine.TreeOfAsync(root, fromCommit, cancellationToken));
        var (text, truncated) = await service.Engine.DiffAsync(root, fromTree, checkpoint.TreeSha, null, statOnly == true, bound,
            cancellationToken);
        return Results.Ok(new
        {
            checkpoint = CheckpointResponse(checkpoint),
            @base,
            from = fromCheckpoint?.Id,
            fromCommit,
            diff = text,
            truncated
        });
    });

    private static Task<IResult> DiffAsync(Guid conversationId, string? @base, string? path, bool? statOnly, int? maxBytes,
        CodingService service, CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (!ValidBound(maxBytes, out var bound)) return Invalid($"maxBytes must be from {GitTools.MinMaxBytes} to {GitTools.MaxMaxBytes}.");
        var branch = await service.RequireLiveBranchAsync(identity.User.Id, conversationId, cancellationToken);
        var worktree = service.Worktree(branch);
        var engine = service.Engine;
        string from;
        switch (@base ?? "base")
        {
            case "base": from = await service.MergeBaseAsync(worktree, cancellationToken); break;
            case "head": from = await engine.HeadAsync(worktree.Root, cancellationToken); break;
            default:
                if (!Guid.TryParseExact(@base, "D", out var checkpointId))
                    return Invalid("base must be base, head or a checkpoint ID.");
                from = (await service.Store.GetCheckpointAsync(identity.User.Id, conversationId, checkpointId, cancellationToken)
                        ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation.")).CommitSha;
                break;
        }
        IReadOnlyList<string>? paths = null;
        if (path is not null)
            paths = [GitTools.RelativePath(path, worktree.ServerPath) ?? throw new ArgumentException("path is outside the worktree.")];
        var diff = await service.WorktreeDiffAsync(worktree, from, paths, statOnly == true, bound, cancellationToken);
        return Results.Ok(new
        {
            from,
            diff.Stats.FilesChanged,
            diff.Stats.Insertions,
            diff.Stats.Deletions,
            diff = diff.Text,
            truncated = diff.Truncated,
            omittedFiles = diff.OmittedFiles.Take(GitEngine.MaximumOmittedReported)
        });
    });

    private static bool ValidBound(int? maxBytes, out int bound)
    {
        bound = maxBytes ?? GitTools.DefaultMaxBytes;
        return bound is >= GitTools.MinMaxBytes and <= GitTools.MaxMaxBytes;
    }

    private static Task<IResult> RewindAsync(Guid conversationId, RewindRequest request, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (request.CheckpointId is not { } checkpointId) return Invalid("checkpointId is required.");
        if (request.Scope is not ("files" or "files_and_conversation"))
            return Invalid("scope must be files or files_and_conversation.");
        var outcome = await service.RewindAsync(identity.User.Id, conversationId, checkpointId, request.Scope, cancellationToken);
        return Results.Ok(new
        {
            rewindId = outcome.Rewind.Id,
            outcome.Rewind.Scope,
            outcome.Rewind.State,
            checkpoint = CheckpointResponse(outcome.Checkpoint),
            restoredFiles = outcome.RestoredPaths,
            branchResetTo = outcome.ResetTo,
            conversationHiddenAtNextMessage = outcome.Rewind.Scope == "files_and_conversation"
        });
    });

    private static Task<IResult> RedoAsync(Guid conversationId, CodingService service, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var rewind = await service.RedoAsync(identity.User.Id, conversationId, cancellationToken);
        return Results.Ok(new { rewindId = rewind.Id, rewind.State });
    });

    // File browser and storage ---------------------------------------------------------------------

    private static async Task<(CodingProject Project, ExecRootDescriptor Root, string Commit)?> ResolveRefAsync(
        CodingService service, Guid owner, Guid projectId, string? reference, CancellationToken cancellationToken)
    {
        var project = await service.Store.GetProjectAsync(owner, projectId, cancellationToken);
        if (project is not { State: "ready" }) return null;
        var root = CodingService.ProjectRoot(project);
        var name = reference?.Trim() is { Length: > 0 } text ? text : project.DefaultBranch;
        string revision;
        if (GitEngine.IsSha(name)) revision = name + "^{commit}";
        else if (name == project.DefaultBranch || IsConversationBranch(name))
            revision = $"refs/heads/{name}";
        else throw new ArgumentException(
            "ref must be the default branch, a conversation branch (harness/...), a full commit hash, or worktree with conversationId.");
        var commit = await service.Engine.ResolveAsync(root, revision, cancellationToken)
                     ?? throw new KeyNotFoundException("The ref was not found in this project.");
        return (project, root, commit);
    }

    // The longest name project_branches allows is an isolated subagent's: harness/sub/<63 characters>/<24 characters>.
    private const int MaxBranchNameLength = 100;

    internal static bool IsConversationBranch(string name) => name.StartsWith("harness/", StringComparison.Ordinal)
        && name.Length <= MaxBranchNameLength && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '/' or '-');

    internal const int MaxBrowserPathLength = 4096;

    /// <summary>
    /// A file-browser path exactly as a listing returned its names, joined with <c>/</c>: nothing is
    /// trimmed or rewritten (a name may hold backslashes, spaces at either end or a leading
    /// <c>-</c>); no segment is empty, <c>.</c> or <c>..</c>, and there is no NUL or unpaired
    /// surrogate. Null, empty, <c>.</c> and <c>/</c> name the root. Git reads it only inside
    /// <c>&lt;commit&gt;:&lt;path&gt;</c>, the worktree only beneath its confined descriptor.
    /// </summary>
    private static string? BrowserPath(string? path)
    {
        if (path is null or "" or "." or "/") return "";
        if (path.Length > MaxBrowserPathLength || !TextBounds.IsPersistable(path)) return null;
        return path.Split('/').Any(segment => segment is "" or "." or "..") ? null : path;
    }

    internal const string WorktreeRef = "worktree";

    /// <summary>
    /// The live worktree of a conversation of this project for <c>ref=worktree&amp;conversationId=</c>:
    /// its server path, or why it cannot be read. Null when no worktree read was requested.
    /// </summary>
    private static async Task<(string? Path, IResult? Refusal)?> WorktreeAsync(CodingService service, Guid owner, Guid projectId,
        string? reference, Guid? conversationId, CancellationToken cancellationToken)
    {
        if (conversationId is not { } id) return null;
        if (reference != WorktreeRef) return (null, Invalid("conversationId reads a working tree: pass ref=worktree with it."));
        var branch = await service.Store.GetBranchAsync(owner, id, cancellationToken);
        if (branch is null || !branch.ConversationExists || branch.ProjectId != projectId)
            return (null, Results.NotFound(new { error = "The coding conversation was not found in this project." }));
        // The storage gate for server-side tree access outside git: an offline share is 503.
        await service.Engine.RequireProjectTreeAsync(owner, projectId, cancellationToken);
        if (branch.WorktreeState == "present") return (service.Worktree(branch).ServerPath, null);
        return (null, branch.WorktreeState is "removed" or "removing"
            ? Results.Conflict(new
            {
                error = "This conversation's worktree was removed (its branch was merged or abandoned); browse its branch or a commit instead.",
                code = CodingWorktreeUnavailableException.RemovedCode
            })
            : Results.Conflict(new
            {
                error = branch.WorktreeState == "reclaiming"
                    ? "Maintenance is cleaning this conversation's worktree right now; try again in a moment."
                    : "This conversation's worktree is not created yet; it is created before the next turn runs."
            }));
    }

    // The worktree's .git file is git's link to its administration, not project content.
    private static bool IsGitMetadata(string relative) => relative == ".git" || relative.StartsWith(".git/", StringComparison.Ordinal);

    private static Task<IResult> ListFilesAsync(Guid projectId, string? path, string? @ref, Guid? conversationId, CodingService service,
        CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var relative = BrowserPath(path);
        if (relative is null) return Invalid("path must be a relative path inside the repository.");
        if (await WorktreeAsync(service, identity.User.Id, projectId, @ref, conversationId, cancellationToken) is { } worktree)
            return worktree.Refusal ?? ListWorktree(worktree.Path!, relative);
        if (await ResolveRefAsync(service, identity.User.Id, projectId, @ref, cancellationToken) is not { } resolved)
            return Results.NotFound(new { error = "The project was not found or is not ready." });
        var treeish = relative.Length == 0 ? resolved.Commit + "^{tree}" : $"{resolved.Commit}:{relative}";
        var result = await service.Engine.RunAsync(resolved.Root, ["ls-tree", "-z", "-l", treeish], token: cancellationToken);
        if (result.Status != "succeeded") return Results.NotFound(new { error = "The path is not a directory at this ref." });
        var entries = new List<object>();
        var truncated = result.StdoutTruncated;
        var omitted = 0;
        ReadOnlyMemory<byte> remaining = result.Stdout;
        while (!remaining.IsEmpty)
        {
            var end = remaining.Span.IndexOf((byte)0);
            var record = end < 0 ? remaining.Span : remaining.Span[..end];
            remaining = end < 0 ? ReadOnlyMemory<byte>.Empty : remaining[(end + 1)..];
            var tab = record.IndexOf((byte)'\t');
            if (tab < 0) continue;
            var fields = Encoding.ASCII.GetString(record[..tab]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4) continue;
            // Names are returned exactly as stored; one that is not UTF-8 cannot be named in a
            // request, so it is counted, not shown.
            if (BrowserName(record[(tab + 1)..]) is not { } name) { omitted++; continue; }
            // Past the bound only `omitted` is still counted (it covers the whole directory).
            if (entries.Count == MaxBrowserEntries) { truncated = true; continue; }
            entries.Add(new
            {
                name,
                type = fields[1] switch { "tree" => "directory", "commit" => "submodule", _ => fields[0] == "120000" ? "symlink" : "file" },
                mode = fields[0],
                size = long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : (long?)null
            });
        }
        return Results.Ok(new { commit = resolved.Commit, path = relative, entries, truncated, omitted });
    });

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static string? BrowserName(ReadOnlySpan<byte> raw)
    {
        try { return StrictUtf8.GetString(raw); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>
    /// A directory of the live worktree, with the file tools' confinement: every component is opened
    /// beneath the worktree on owned descriptors without following symbolic or magic links, and
    /// entries are inspected without following links. Special files are not listed; names sort
    /// ordinally. <c>commit</c> is null: this is no commit's state.
    /// </summary>
    private static IResult ListWorktree(string worktree, string relative)
    {
        if (IsGitMetadata(relative)) return Results.NotFound(new { error = "The path is not a directory in the working tree." });
        // The first MaxBrowserEntries listable names (ordinal) are selected while enumerating, in a
        // max-heap holding one more (its presence is `truncated`): memory stays bounded however large
        // the directory is. A name that cannot make the cut is not inspected, unless it may be one
        // that is counted in `omitted`.
        var kept = new PriorityQueue<(string Name, WorkspaceFileSystem.EntryInfo Info), string>(
            MaxBrowserEntries + 2, Comparer<string>.Create((left, right) => string.CompareOrdinal(right, left)));
        var omitted = 0;
        try
        {
            using var directory = new WorkspaceFileSystem.DirectoryHandle(
                WorkspaceFileSystem.OpenDirectory(worktree, relative.Length == 0 ? "." : relative), ".");
            foreach (var name in directory.EnumerateEntryNames())
            {
                if (relative.Length == 0 && name == ".git") continue;
                // The runtime decodes a name that is not UTF-8 lossily (U+FFFD), so it no longer
                // names its entry: such names are counted, not shown (as for git listings).
                if (!TextBounds.IsPersistable(name)) { omitted++; continue; }
                var full = kept.Count > MaxBrowserEntries;
                if (full && string.CompareOrdinal(name, kept.Peek().Name) > 0 && !name.Contains('\uFFFD')) continue;
                var info = directory.Inspect(name);
                if (info.Kind == WorkspaceFileSystem.EntryKind.Missing)
                {
                    if (name.Contains('\uFFFD')) omitted++;
                    continue;
                }
                if (info.Kind == WorkspaceFileSystem.EntryKind.Other) continue;
                if (!full) kept.Enqueue((name, info), name);
                else if (string.CompareOrdinal(name, kept.Peek().Name) < 0) kept.EnqueueDequeue((name, info), name);
            }
        }
        catch (IOException)
        {
            return Results.NotFound(new { error = "The path is not a directory in the working tree (or passes through a symbolic link)." });
        }
        var truncated = kept.Count > MaxBrowserEntries;
        if (truncated) kept.Dequeue();
        var found = new (string Name, WorkspaceFileSystem.EntryInfo Info)[kept.Count];
        for (var index = found.Length - 1; index >= 0; index--) found[index] = kept.Dequeue();
        var entries = found.Select(entry => new
        {
            name = entry.Name,
            type = entry.Info.Kind switch
            {
                WorkspaceFileSystem.EntryKind.Directory => "directory",
                WorkspaceFileSystem.EntryKind.SymbolicLink => "symlink",
                _ => "file"
            },
            mode = entry.Info.Kind switch
            {
                WorkspaceFileSystem.EntryKind.Directory => "040000",
                WorkspaceFileSystem.EntryKind.SymbolicLink => "120000",
                _ => entry.Info.Executable ? "100755" : "100644"
            },
            size = entry.Info.Kind == WorkspaceFileSystem.EntryKind.Directory ? (long?)null : entry.Info.Size
        });
        return Results.Ok(new { commit = (string?)null, path = relative, entries, truncated, omitted });
    }

    private static Task<IResult> ReadFileAsync(Guid projectId, string? path, string? @ref, Guid? conversationId, CodingService service,
        CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var relative = BrowserPath(path);
        if (string.IsNullOrEmpty(relative)) return Invalid("path must name a file inside the repository.");
        if (await WorktreeAsync(service, identity.User.Id, projectId, @ref, conversationId, cancellationToken) is { } worktree)
            return worktree.Refusal ?? await ReadWorktreeFileAsync(worktree.Path!, relative, cancellationToken);
        if (await ResolveRefAsync(service, identity.User.Id, projectId, @ref, cancellationToken) is not { } resolved)
            return Results.NotFound(new { error = "The project was not found or is not ready." });
        var spec = $"{resolved.Commit}:{relative}";
        var type = await service.Engine.RunAsync(resolved.Root, ["cat-file", "-t", spec], token: cancellationToken);
        if (type.Status != "succeeded" || Encoding.UTF8.GetString(type.Stdout).Trim() != "blob")
            return Results.NotFound(new { error = "The path is not a file at this ref." });
        // Every git run passes the storage gate first (an offline share is 503); a read that still
        // fails (the repository changed or became unreadable underneath) is the type check's 404.
        var sized = await service.Engine.RunAsync(resolved.Root, ["cat-file", "-s", spec], token: cancellationToken);
        if (sized.Status != "succeeded" || !long.TryParse(Encoding.UTF8.GetString(sized.Stdout).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var size))
            return Results.NotFound(new { error = "The path is not a file at this ref." });
        var blob = await service.Engine.RunAsync(resolved.Root, ["cat-file", "blob", spec], token: cancellationToken);
        if (blob.Status != "succeeded") return Results.Conflict(new { error = "The file could not be read." });
        return FileResponse(resolved.Commit, relative, size, blob.Stdout.AsSpan(0, Math.Min(blob.Stdout.Length, MaxFileBytes)));
    });

    /// <summary>A regular file of the live worktree, opened with the file tools' confinement (no links, no special files).</summary>
    private static async Task<IResult> ReadWorktreeFileAsync(string worktree, string relative, CancellationToken cancellationToken)
    {
        if (IsGitMetadata(relative)) return Results.NotFound(new { error = "The path is not a file in the working tree." });
        FileStream stream;
        try { stream = WorkspaceFileSystem.OpenFileForRead(relative, worktree); }
        catch (IOException)
        {
            return Results.NotFound(new { error = "The path is not a regular file in the working tree (or passes through a symbolic link)." });
        }
        await using (stream)
        {
            var size = stream.Length;
            var buffer = new byte[(int)Math.Min(size, MaxFileBytes)];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
                if (count == 0) break;
                read += count;
            }
            // A file the agent is rewriting may have shrunk since its size was read.
            return FileResponse(null, relative, Math.Max(size, read), buffer.AsSpan(0, read));
        }
    }

    /// <summary>Text up to <see cref="MaxFileBytes"/> (a cut keeps whole UTF-8 sequences), or binary without content.</summary>
    private static IResult FileResponse(string? commit, string relative, long size, ReadOnlySpan<byte> bytes)
    {
        var binary = bytes[..Math.Min(bytes.Length, 8000)].Contains((byte)0);
        string? content = null;
        if (!binary)
        {
            var take = bytes.Length;
            if (size > take)
            {
                var start = take;
                while (start > 0 && take - start < 3 && (bytes[start - 1] & 0xc0) == 0x80) start--;
                if (start > 0 && bytes[start - 1] >= 0xc0) take = start - 1;
            }
            try { content = new UTF8Encoding(false, true).GetString(bytes[..take]); }
            catch (DecoderFallbackException) { binary = true; }
        }
        return Results.Ok(new { commit, path = relative, size, binary, content, truncated = size > MaxFileBytes });
    }

    /// <summary>
    /// <c>refresh</c> checks a remote share now; <c>measure</c> schedules a storage measurement now and defaults to
    /// <c>refresh</c>, so <c>refresh=true&amp;measure=false</c> (the web's Check now) only checks the share.
    /// </summary>
    private static async Task<IResult> StorageAsync(Guid projectId, bool? refresh, bool? measure, CodingService service,
        WorkspaceSettings workspaces, ProjectStorage projectStorage, ProjectStorageCredentialStore credentials, CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        var project = await service.Store.GetProjectAsync(identity.User.Id, projectId, cancellationToken);
        if (project is null) return ProjectNotFound();
        var measureNow = measure ?? refresh == true;
        var location = await LocationAsync(project, refresh == true, projectStorage, credentials, cancellationToken);
        await using var ownerDb = await service.Store.ScopeAsync(identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE coding_maintenance SET due_at = LEAST(due_at, clock_timestamp())
            WHERE @measure AND project_id = @project AND task = 'measure';
            SELECT m.result::text, m.last_completed_at FROM coding_maintenance m WHERE m.project_id = @project AND m.task = 'measure';
            SELECT count(*) FROM coding_checkpoints k JOIN project_branches b ON b.conversation_id = k.conversation_id
            WHERE b.project_id = @project AND k.kind = 'snapshot' AND k.ref_deleted_at IS NULL;
            """, connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("measure", measureNow);
        string? measured = null;
        DateTime? measuredAt = null;
        long snapshots;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                measured = reader.IsDBNull(0) ? null : reader.GetString(0);
                measuredAt = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
            }
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            snapshots = reader.GetInt64(0);
        }
        var measurement = measured is null ? null
            : System.Text.Json.JsonSerializer.Deserialize<CodingStorageMeasurement>(measured, CodingMaintenance.JsonOptions);
        // Free space is the workspace disk's; a remote project's share is not inspected here.
        var disk = project.IsRemote ? null : CodingMaintenance.Disk(workspaces.ManagedRootPath);
        var warnings = (await CodingStore.ListOpenDiagnosticsAsync(connection, ownerDb.Transaction, projectId, null, 20, cancellationToken))
            .Where(diagnostic => diagnostic.Kind is "storage_warning" or "maintenance_failed");
        return Results.Ok(new
        {
            location,
            measurement,
            measuredAt,
            // Whether a measurement was scheduled (the settings' "A new measurement is scheduled").
            refreshRequested = measureNow,
            snapshotCount = snapshots,
            softQuotaBytes = project.SoftQuotaBytes,
            disk = disk is { } value ? new { totalBytes = value.Total, freeBytes = value.Free } : null,
            warnings
        });
    }

    /// <summary>
    /// Where the project lives: <c>kind</c>, <c>state</c> (<c>online</c>/<c>offline</c>/<c>unknown</c>)
    /// with its <c>reason</c>, the non-secret settings, whether an SMB credential is stored, the git
    /// configuration probed at creation, and the known differences of the share (docs/remote-storage.md).
    /// </summary>
    internal static async Task<object> LocationAsync(CodingProject project, bool refresh, ProjectStorage projectStorage,
        ProjectStorageCredentialStore credentials, CancellationToken cancellationToken)
    {
        if (project.Storage is not { } storage)
            return new { kind = "local", state = ProjectStorageStatus.Online, reason = (string?)null, differences = Array.Empty<string>() };
        if (refresh) await projectStorage.CheckNowAsync(project.OwnerUserId, project.Id, storage, cancellationToken);
        var status = projectStorage.GetStatus(project.Id);
        var credential = storage.Kind == "smb" ? await credentials.GetViewAsync(project.Id, cancellationToken) : null;
        return new
        {
            kind = storage.Kind,
            state = status.State,
            reason = status.Reason,
            checkedAt = status.CheckedAt,
            probeMilliseconds = status.ProbeMilliseconds,
            source = status.Source,
            settings = StorageSettingsResponse(project),
            credential,
            gitConfig = project.StorageCompatibility?.GitConfig,
            differences = StorageDifferences(storage, project.StorageCompatibility)
        };
    }

    internal static IReadOnlyList<string> StorageDifferences(RemoteStorageSettings storage, GitCompatibilityReport? compatibility)
    {
        var differences = new List<string>
        {
            "Hard links cannot cross between local storage and the share; dependency caches live on the share with the project.",
            "If the share stops answering, the project goes offline: runs, rewinds, git and pull-request actions are refused until it answers again; nothing falls back to local storage."
        };
        if (storage.Kind == "smb")
            differences.Add("SMB stores symbolic links as mfsymlinks files and gives every file the same mode and owner (uid/gid 1654); chmod is ignored.");
        else if (storage.Options?.Contains("vers=3", StringComparer.Ordinal) == true)
            differences.Add("NFSv3 byte-range locks are local to the Harness node (nolock): do not let other machines write this export.");
        if (compatibility is not null) differences.AddRange(compatibility.Notes);
        differences.Add("Language-server file watching sees only changes made through Harness, not changes made directly on the file server.");
        return differences;
    }
}


/// <summary>The bounded, database-only <c>coding</c> section of the conversation state stream.</summary>
internal static class CodingStateSnapshot
{
    internal sealed record State(Guid ProjectId, string ProjectName, string Branch, string Base, string? MainCommit, string Mode,
        long ModeRevision, string WorktreeState, string? WorktreeError, string? SyncOperation, int CheckpointCount, object? LatestCheckpoint,
        object? PendingRewind, object? BuildRequested, IReadOnlyList<CodingDiagnostic> Diagnostics, IReadOnlyList<Terminal> Terminals,
        long? ProjectDiagnosticsRevision, int ParkedBranches);

    /// <summary>An open (or cleanup-unconfirmed) project terminal; its live state comes from the terminal API.</summary>
    internal sealed record Terminal(Guid Id, string Mode, DateTime CreatedAt, string? CleanupError);

    internal static async Task<State?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, CancellationToken cancellationToken)
    {
        Guid projectId;
        string projectName, branch, baseBranch, mode, worktree;
        string? sync, mainCommit, worktreeError;
        long revision;
        long? problemsRevision;
        int count, parked;
        await using (var command = new NpgsqlCommand("""
            -- The base as GET .../coding reports it (CodingBranch.BaseBranch): an isolated subagent's is its source's branch.
            SELECT p.id, p.name, b.branch_name, COALESCE(source.branch_name, p.default_branch), cc.mode, cc.mode_revision, b.worktree_state, cc.sync_operation,
                (SELECT count(*)::int FROM coding_checkpoints k WHERE k.conversation_id = b.conversation_id), p.main_commit,
                (SELECT a.revision FROM project_diagnostic_analyses a WHERE a.conversation_id = b.conversation_id),
                -- Isolated subagents' parked branches (GET .../coding lists them): a change re-reads that view.
                (SELECT count(*)::int FROM project_branches parked WHERE parked.source_conversation_id = b.conversation_id
                    AND parked.status = 'parked'),
                b.worktree_error
            FROM coding_conversations cc
            JOIN project_branches b ON b.conversation_id = cc.conversation_id
            JOIN projects p ON p.id = b.project_id
            LEFT JOIN project_branches source ON source.conversation_id = b.source_conversation_id
            WHERE cc.conversation_id = @conversation AND cc.owner_user_id = @owner;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            projectId = reader.GetGuid(0);
            projectName = reader.GetString(1);
            branch = reader.GetString(2);
            baseBranch = reader.GetString(3);
            mode = reader.GetString(4);
            revision = reader.GetInt64(5);
            worktree = reader.GetString(6);
            sync = reader.IsDBNull(7) ? null : reader.GetString(7);
            count = reader.GetInt32(8);
            mainCommit = reader.IsDBNull(9) ? null : reader.GetString(9);
            problemsRevision = reader.IsDBNull(10) ? null : reader.GetInt64(10);
            parked = reader.GetInt32(11);
            worktreeError = reader.IsDBNull(12) ? null : reader.GetString(12);
        }
        object? latest = null;
        await using (var command = new NpgsqlCommand($"""
            SELECT {CodingStore.CheckpointColumns}
            FROM coding_checkpoints k WHERE k.conversation_id = @conversation ORDER BY k.sequence DESC LIMIT 1;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                latest = CodingEndpoints.CheckpointResponse(CodingStore.ReadCheckpoint(reader, 0));
        }
        var pendingRewind = await CodingStore.PendingRewindAsync(connection, transaction, conversationId, cancellationToken);
        var buildRequest = await CodingStore.BuildRequestAsync(connection, transaction, conversationId, cancellationToken);
        var diagnostics = await CodingStore.ListOpenDiagnosticsAsync(connection, transaction, projectId, conversationId, 10,
            cancellationToken);
        var terminals = new List<Terminal>();
        await using (var command = new NpgsqlCommand("""
            SELECT id, mode, created_at, cleanup_error FROM coding_terminals
            WHERE conversation_id = @conversation AND owner_user_id = @owner ORDER BY created_at, id;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                terminals.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetDateTime(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return new(projectId, projectName, branch, baseBranch, mainCommit, mode, revision, worktree, worktreeError, sync, count, latest,
            CodingEndpoints.PendingRewindResponse(pendingRewind), CodingEndpoints.BuildRequestedResponse(buildRequest), diagnostics, terminals,
            problemsRevision, parked);
    }
}
