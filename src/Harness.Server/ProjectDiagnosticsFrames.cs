using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;

/// <summary>
/// The per-turn <c>[Harness project diagnostics]</c> frame of coding conversations (ledger §B3). It is
/// a runtime frame at the run's durable input, recorded with the coding notice's anchor and window
/// (never the stable system prompt, so the cached prompt prefix is untouched), and only when the
/// summary's change key differs from the one this context window last saw.
/// </summary>
internal static class ProjectDiagnosticsFrames
{
    internal const string BlockOpen = "[Harness project diagnostics]";
    internal const string BlockClose = "[/Harness project diagnostics]";
    internal const int MaximumContentBytes = 1_536;
    internal const int MaximumSampleMessage = 160;
    internal const int MaximumPath = 100;
    private const int MaximumNotCurrent = 300;

    internal const string DetailsLine =
        "Details: call diagnostics with scope \"project\" (optional path, severity, limit; cursor for the next page; refresh: true re-analyses).";

    /// <summary>
    /// The frame due for this summary, or null: nothing analysed yet, unchanged since the window last
    /// saw it, or no problems in a window that has not been told about any.
    /// </summary>
    internal static string? Content(ProjectSummaryState? state, string? lastNoticedKey)
    {
        if (state is null || state.Key == lastNoticedKey) return null;
        var summary = state.Summary;
        var totals = summary.Totals;
        var problems = totals.Error + totals.Warning + totals.Information + totals.Hint;
        if (problems == 0 && lastNoticedKey is null) return null;
        var head = new StringBuilder(BlockOpen).Append('\n')
            .Append("Project analysis of commit ").Append(summary.Commit[..12])
            .Append(summary.Dirty ? " with uncommitted changes" : "")
            .Append(", ").Append(summary.AnalyzedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC: ")
            .Append(problems == 0 ? "no problems found" : $"{Counts(totals)} in {Plural(summary.Files, "file")}").Append(".\n");
        if (state.FilesChangedSince) head.Append("Files changed after this analysis, so it may be out of date.\n");
        if (!summary.Checks.Any(check => check.Coverage == ProjectDiagnosticCoverage.Root))
            head.Append("Coverage: only the files the language servers have open; no whole-project check ran.\n");
        var notCurrent = summary.Checks.Where(check => !check.Current || check.Status is not ("ok" or "skipped"))
            .Select(check => $"{check.Pack}/{check.Check} ({check.Status}{(check.Current ? "" : ", earlier results")})").ToArray();
        var tail = new StringBuilder();
        if (notCurrent.Length > 0)
            tail.Append(TextBounds.BoundDiagnostic("Not current: " + string.Join(", ", notCurrent) + ".", MaximumNotCurrent)).Append('\n');
        if (problems > 0) tail.Append(DetailsLine).Append('\n');
        tail.Append(BlockClose);
        var budget = MaximumContentBytes - Encoding.UTF8.GetByteCount(head.ToString()) - Encoding.UTF8.GetByteCount(tail.ToString());
        var body = new StringBuilder();
        if (summary.TopFiles.Count > 0)
        {
            var line = new StringBuilder("Top files:");
            foreach (var file in summary.TopFiles)
            {
                var part = $" {TextBounds.BoundDiagnostic(file.Path, MaximumPath)} ({Counts(new(file.Error, file.Warning, file.Information, file.Hint))});";
                if (Encoding.UTF8.GetByteCount(line.ToString()) + Encoding.UTF8.GetByteCount(part) + 1 > budget) break;
                line.Append(part);
            }
            if (line.Length > "Top files:".Length)
            {
                line.Length--; // the last ';'
                line.Append(".\n");
                budget -= Encoding.UTF8.GetByteCount(line.ToString());
                body.Append(line);
            }
        }
        var samples = new StringBuilder();
        foreach (var item in summary.Samples)
        {
            var label = item.Source is null ? "" : item.Code is null ? $" [{item.Source}]" : $" [{item.Source} {item.Code}]";
            var line = $"- {TextBounds.BoundDiagnostic(item.Path, MaximumPath)}:{item.Line}:{item.Column} {Severity(item.Severity)}{label}: " +
                       TextBounds.BoundDiagnostic(item.Message.ReplaceLineEndings(" "), MaximumSampleMessage) + "\n";
            var header = samples.Length == 0 ? "Examples:\n" : "";
            if (Encoding.UTF8.GetByteCount(header + line) > budget) break;
            budget -= Encoding.UTF8.GetByteCount(header + line);
            samples.Append(header).Append(line);
        }
        var content = head.Append(body).Append(samples).Append(tail).ToString();
        return Encoding.UTF8.GetByteCount(content) <= MaximumContentBytes
            ? content
            : throw new InvalidOperationException("The project-diagnostics frame exceeded its bound.");
    }

    private static string Severity(string severity) => severity == "information" ? "info" : severity;

    internal static string Counts(LanguageDiagnosticTotals totals)
    {
        var parts = new List<string>();
        if (totals.Error > 0) parts.Add(Plural(totals.Error, "error"));
        if (totals.Warning > 0) parts.Add(Plural(totals.Warning, "warning"));
        if (totals.Information > 0) parts.Add($"{totals.Information} info");
        if (totals.Hint > 0) parts.Add(Plural(totals.Hint, "hint"));
        return parts.Count == 0 ? "no problems" : string.Join(", ", parts);
    }

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>
    /// Records the frame at the run's durable input under the run's execution authority (the coding
    /// notice's statement shape); other windows' frames are retired. False when authority was lost.
    /// </summary>
    internal static async Task<bool> RecordAsync(string connectionString, RunWorker.RunClaim claim, Guid scopeId, string windowKey,
        Guid anchorMessageId, string summaryKey, string content, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            WITH authority AS MATERIALIZED (
                SELECT run.id FROM runs run
                WHERE run.id=@run AND run.owner_user_id=@owner AND run.conversation_id=@conversation
                  AND run.execution_scope_id=@scope AND {RunWorker.ExecutionAuthoritySql}
            ), anchor AS MATERIALIZED (
                SELECT m.id FROM messages m JOIN authority ON authority.id=m.run_id
                WHERE m.id=@anchor AND m.run_sequence=0 AND m.role='user' AND m.execution_scope_id=@scope
            ), retired AS (
                DELETE FROM project_diagnostic_frames f USING anchor WHERE f.scope_id=@scope AND f.window_key<>@window
            ), recorded AS (
                INSERT INTO project_diagnostic_frames(scope_id,window_key,anchor_message_id,run_id,summary_key,content)
                SELECT @scope,@window,anchor.id,@run,@key,@content FROM anchor
                ON CONFLICT (scope_id,window_key,anchor_message_id) DO UPDATE
                    SET summary_key=EXCLUDED.summary_key,content=EXCLUDED.content
                RETURNING 1
            )
            SELECT EXISTS(SELECT 1 FROM authority),EXISTS(SELECT 1 FROM recorded);
            """, connection);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("scope", scopeId);
        command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("anchor", anchorMessageId);
        command.Parameters.AddWithValue("key", summaryKey);
        command.Parameters.AddWithValue("content", content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Project-diagnostics frame recording returned no result.");
        if (reader.GetBoolean(0) && !reader.GetBoolean(1))
            throw new InvalidOperationException("Project-diagnostics frame anchor was not the run's durable input.");
        return reader.GetBoolean(1);
    }
}

/// <summary>
/// The project-diagnostics surfaces over the cache and the scheduler: the turn frame, the
/// <c>diagnostics</c> tool's project scope (ledger §B4) and the Problems API (§B5).
/// </summary>
internal sealed class ProjectDiagnosticsService(ProjectDiagnosticsStore store, ProjectDiagnosticsScheduler scheduler,
    LanguageToolService languageTools, ILogger<ProjectDiagnosticsService> logger)
{
    internal ProjectDiagnosticsStore Store => store;
    internal ProjectDiagnosticsScheduler Scheduler => scheduler;

    internal sealed record FrameDue(string Content, string Key);

    /// <summary>
    /// The frame due at a coding conversation's turn (one indexed read), or null. A worktree never
    /// analysed is queued for its first analysis here when an installed pack applies to its project
    /// (the same read returns the project's selection); nothing is read or queued without packs.
    /// </summary>
    internal async Task<FrameDue?> FrameAsync(Guid ownerUserId, Guid worktree, string? lastNoticedKey, CancellationToken cancellationToken)
    {
        if (languageTools.Installed.Count == 0) return null;
        var started = Stopwatch.GetTimestamp();
        var (exists, state, selected) = await store.LoadFrameStateAsync(ownerUserId, worktree, cancellationToken);
        if (exists && state is null && languageTools.Applicable(new ProjectLanguageSettings(selected, null)).Count > 0)
            scheduler.Request(ownerUserId, worktree, ProjectAnalysisTrigger.Initial);
        var content = ProjectDiagnosticsFrames.Content(state, lastNoticedKey);
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Project-diagnostics frame for worktree {Worktree}: {Outcome} in {Elapsed} ms", worktree,
                content is null ? "none" : "due", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return content is null ? null : new(content, state!.Key);
    }

    /// <summary>The <c>diagnostics</c> tool with <c>scope: "project"</c>: the cached results, never blocking on an analysis.</summary>
    internal async Task<(string Content, bool Success)> ToolAsync(ExecRootDescriptor root, string workspace,
        LanguageTools.DiagnosticsArguments arguments, CancellationToken cancellationToken)
    {
        var ownerUserId = root.OwnerUserId;
        if (root.Kind != ExecRootDescriptor.WorktreeKind || root.ConversationId is not { } worktree)
            return Receipt(LanguageStatus.Unsupported, "Project scope is available in coding conversations only; use diagnostics with a path here.");
        if (languageTools.Installed.Count == 0)
            return Receipt(LanguageStatus.Unavailable, "No language pack is installed; install one in Settings → Language packs.");
        if (languageTools.Applicable(await languageTools.SettingsAsync(root, cancellationToken)).Count == 0)
            return Receipt(LanguageStatus.Unavailable, "This project's settings select no installed language pack.");
        string? path = null;
        string? pathNote = null;
        if (arguments.Path is { } requested)
        {
            path = WorkspacePathNormalization.Normalize(requested, workspace, out pathNote).TrimEnd('/');
            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
            if (path is "" or ".") path = null;
            else if (!ProjectDiagnostics.IsRootRelativePath(path))
                return Receipt(LanguageStatus.Failed, "path must be a workspace-relative path without '..' segments.");
        }
        ProjectDiagnosticsCursor? cursor = null;
        if (arguments.Cursor is { } text && (cursor = ProjectDiagnosticsCursor.Decode(text)) is null)
            return Receipt(LanguageStatus.Failed, "cursor is not one this tool issued; call again without cursor.");
        ProjectDiagnosticsPage? page;
        try
        {
            page = await store.PageAsync(ownerUserId, worktree, new(path, MaximumSeverity(arguments.Severity), arguments.Limit, cursor), cancellationToken);
        }
        catch (ArgumentException exception) { return Receipt(LanguageStatus.Failed, exception.Message); }
        // The agent asking is a trigger: a missing cache, files changed since it, or refresh queue an
        // analysis at once (a check that keeps failing at an unchanged tree is retried only on refresh).
        var outdated = page is null || page.Summary.FilesChangedSince;
        var stale = page is null || page.Stale;
        ProjectAnalysisActivity? started = outdated || arguments.Refresh ? scheduler.Request(ownerUserId, worktree, ProjectAnalysisTrigger.Requested) : null;
        var activity = started ?? scheduler.Activity(worktree);
        var result = new JsonObject { ["status"] = LanguageStatus.Ok, ["scope"] = "project" };
        if (page is null)
        {
            result["analysis"] = new JsonObject { ["state"] = "none", ["running"] = activity != ProjectAnalysisActivity.Idle };
            result["note"] = "No project analysis exists yet; one has started in the background. Continue working and call again later.";
            return (result.ToJsonString(ModelInputJson.Options), true);
        }
        var summary = page.Summary.Summary;
        result["analysis"] = new JsonObject
        {
            ["state"] = stale ? "stale" : "current",
            ["commit"] = summary.Commit,
            ["uncommitted_changes"] = summary.Dirty,
            ["analyzed_at"] = summary.AnalyzedAt.ToString("u", CultureInfo.InvariantCulture),
            ["files_changed_since"] = page.Summary.FilesChangedSince,
            ["running"] = activity != ProjectAnalysisActivity.Idle
        };
        result["totals"] = Totals(summary.Totals);
        result["checks"] = new JsonArray(page.Checks.Select(check => (JsonNode)ToolCheck(check, page.IsCurrent(check))).ToArray());
        var files = new JsonArray();
        foreach (var group in page.Items.GroupBy(item => item.Path))
            files.Add(new JsonObject
            {
                ["path"] = group.Key,
                ["problems"] = new JsonArray(group.Select(item =>
                {
                    var entry = new JsonObject
                    {
                        ["severity"] = ProjectDiagnostics.SeverityNames[item.Severity],
                        ["line"] = item.Line,
                        ["column"] = item.Column,
                        ["message"] = item.Message,
                        ["check"] = $"{item.Pack}/{item.Check}"
                    };
                    if (item.Source is not null) entry["source"] = item.Source;
                    if (item.Code is not null) entry["code"] = item.Code;
                    return (JsonNode)entry;
                }).ToArray())
            });
        result["files"] = files;
        if (page.Next is { } next) result["next_cursor"] = next.Encode();
        if (pathNote is not null) result["path_note"] = pathNote;
        result["note"] = (stale ? "These results are not current for the files on disk" + (started is not null ? "; a new analysis has started, call again later."
                                 : arguments.Refresh ? "." : "; call again with refresh: true to run the checks again.") + " "
                             : arguments.Refresh ? "The results are current; a refresh re-analyses only when the files or packs changed or a check did not finish. " : "")
                         + "Problems are listed by path and line; a check marked coverage open_files saw only the files its language server had open.";
        return (result.ToJsonString(ModelInputJson.Options), true);
    }

    private static JsonObject ToolCheck(StoredCheck check, bool current)
    {
        var entry = new JsonObject
        {
            ["check"] = $"{check.Pack}/{check.Check}",
            ["status"] = check.Status,
            ["current"] = current,
            ["coverage"] = check.Coverage,
            ["truncated"] = check.Truncated,
            ["totals"] = Totals(check.Totals)
        };
        if (check.AnalyzedAt is { } at) entry["analyzed_at"] = at.ToString("u", CultureInfo.InvariantCulture);
        if (check.Message is not null) entry["message"] = check.Message;
        return entry;
    }

    internal static int MaximumSeverity(string severity) => severity switch { "error" => 0, "warning" => 1, _ => 3 };

    private static JsonObject Totals(LanguageDiagnosticTotals totals) => new()
    {
        ["error"] = totals.Error,
        ["warning"] = totals.Warning,
        ["information"] = totals.Information,
        ["hint"] = totals.Hint
    };

    private static (string, bool) Receipt(string status, string message) =>
        (ModelInputJson.Serialize(new { status, scope = "project", error = message }), false);

    /// <summary>Whether any applicable pack exists for the worktree's project (the Problems view's unsupported state).</summary>
    internal async Task<bool> AppliesAsync(CodingBranch branch, CancellationToken cancellationToken) =>
        languageTools.Installed.Count > 0
        && languageTools.Applicable(await languageTools.SettingsAsync(branch.BuildRoot, cancellationToken)).Count > 0;
}
