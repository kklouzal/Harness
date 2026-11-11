using System.Globalization;

/// <summary>
/// The Problems view API (docs/api.md#project-diagnostics): the cached project diagnostics of a coding
/// conversation's worktree, and a re-run request that only queues an analysis (never waits for it).
/// </summary>
internal static class ProjectDiagnosticsEndpoints
{
    internal const int DefaultLimit = 200;
    internal const int MaximumLimit = 500;

    internal static void MapProjectDiagnostics(this WebApplication app)
    {
        app.MapGet("/api/conversations/{conversationId:guid}/project-diagnostics", GetAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/project-diagnostics/analyze", AnalyzeAsync);
    }

    private static Task<IResult> GetAsync(Guid conversationId, string? path, string? severity, int? limit, string? cursor,
        CodingService coding, ProjectDiagnosticsService diagnostics, CurrentIdentity identity, CancellationToken cancellationToken) =>
        CodingEndpoints.GuardAsync(async () =>
        {
            var bound = limit ?? DefaultLimit;
            if (bound is < 1 or > MaximumLimit) return Invalid($"limit must be from 1 to {MaximumLimit}.");
            if (severity is not (null or "error" or "warning" or "all")) return Invalid("severity must be error, warning or all.");
            if (path is not null && !ProjectDiagnostics.IsRootRelativePath(path)) return Invalid("path must be a worktree-relative path without '..' segments.");
            ProjectDiagnosticsCursor? after = null;
            if (cursor is not null && (after = ProjectDiagnosticsCursor.Decode(cursor)) is null) return Invalid("cursor is not valid.");
            var branch = await coding.Store.GetBranchAsync(identity.User.Id, conversationId, cancellationToken);
            if (branch is null || !branch.ConversationExists) return CodingEndpoints.ConversationNotFound();
            var activity = Activity(diagnostics.Scheduler.Activity(conversationId));
            if (!await diagnostics.AppliesAsync(branch, cancellationToken))
                return Results.Ok(new { applies = false, activity, analysis = (object?)null, checks = Array.Empty<object>(), files = Array.Empty<object>(), nextCursor = (string?)null });
            var page = await diagnostics.Store.PageAsync(identity.User.Id, conversationId,
                new(path, ProjectDiagnosticsService.MaximumSeverity(severity ?? "all"), bound, after), cancellationToken);
            if (page is null)
                return Results.Ok(new { applies = true, activity, analysis = (object?)null, checks = Array.Empty<object>(), files = Array.Empty<object>(), nextCursor = (string?)null });
            var summary = page.Summary.Summary;
            return Results.Ok(new
            {
                applies = true,
                activity,
                analysis = new
                {
                    state = page.Stale ? "stale" : "current",
                    commit = summary.Commit,
                    uncommittedChanges = summary.Dirty,
                    analyzedAt = summary.AnalyzedAt,
                    filesChangedSince = page.Summary.FilesChangedSince,
                    revision = page.Summary.Revision,
                    files = summary.Files,
                    totals = Totals(summary.Totals)
                },
                checks = page.Checks.Select(check => new
                {
                    pack = check.Pack,
                    check = check.Check,
                    status = check.Status,
                    message = check.Message,
                    attemptedAt = check.AttemptedAt,
                    durationMs = check.DurationMs,
                    analyzedAt = check.AnalyzedAt,
                    current = page.IsCurrent(check),
                    coverage = check.Coverage,
                    analyzedFiles = check.AnalyzedFiles,
                    truncated = check.Truncated,
                    totals = Totals(check.Totals)
                }),
                files = page.Items.GroupBy(item => item.Path).Select(group => new
                {
                    path = group.Key,
                    problems = group.Select(item => new
                    {
                        id = item.Id.ToString(CultureInfo.InvariantCulture),
                        severity = ProjectDiagnostics.SeverityNames[item.Severity],
                        line = item.Line,
                        column = item.Column,
                        message = item.Message,
                        source = item.Source,
                        code = item.Code,
                        pack = item.Pack,
                        check = item.Check
                    })
                }),
                nextCursor = page.Next?.Encode()
            });
        });

    private static Task<IResult> AnalyzeAsync(Guid conversationId, CodingService coding, ProjectDiagnosticsService diagnostics,
        CurrentIdentity identity, CancellationToken cancellationToken) => CodingEndpoints.GuardAsync(async () =>
    {
        var branch = await coding.Store.GetBranchAsync(identity.User.Id, conversationId, cancellationToken);
        if (branch is null || !branch.ConversationExists) return CodingEndpoints.ConversationNotFound();
        if (branch.WorktreeState is "removed" or "removing")
            return Results.Conflict(new
            {
                error = CodingWorktreeUnavailableException.RemovedMessage,
                code = CodingWorktreeUnavailableException.RemovedCode
            });
        if (branch.WorktreeState != "present")
            return Results.Conflict(new { error = "The conversation's worktree is not ready yet; it is created at its next turn." });
        if (!await diagnostics.AppliesAsync(branch, cancellationToken))
            return Results.Conflict(new { error = "No installed language pack applies to this project.", code = "no_language_pack" });
        var activity = diagnostics.Scheduler.Request(identity.User.Id, conversationId, ProjectAnalysisTrigger.Rerun);
        return Results.Accepted(value: new { activity = Activity(activity) });
    });

    private static string Activity(ProjectAnalysisActivity activity) => activity switch
    {
        ProjectAnalysisActivity.Running => "running",
        ProjectAnalysisActivity.Queued => "queued",
        _ => "idle"
    };

    private static object Totals(LanguageDiagnosticTotals totals) => new
    {
        error = totals.Error,
        warning = totals.Warning,
        information = totals.Information,
        hint = totals.Hint
    };

    private static IResult Invalid(string error) => Results.BadRequest(new { error });
}
