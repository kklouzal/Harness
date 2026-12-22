using System.Text.RegularExpressions;

// Project-wide diagnostics (docs/language-packs.md#project-wide-diagnostics): the contract the view
// consumes from the packs workstream's project checks, validated at this boundary before anything is cached.

/// <summary>
/// The pack project checks of one execution root (ledger §A3; <see cref="LanguagePackProjectChecks"/>).
/// <paramref name="changedPaths"/> is the optional scoping hint: root-relative paths changed since the
/// last analysis; null asks for a whole-root run. A check that cannot scope runs on the whole root and
/// says so through <see cref="ProjectCheckResult.ScopedPaths"/> (null). A result with an empty
/// <c>Check</c> reports a whole pack that could not run (unavailable runtime or pack).
/// </summary>
internal interface IProjectCheckRunner
{
    Task<ProjectCheckReply> RunAsync(ExecRootDescriptor root, IReadOnlyList<string>? packIds, IReadOnlyList<string>? changedPaths,
        CancellationToken cancellationToken);
}

/// <summary>
/// Shared vocabulary and bounds of the project-diagnostics cache. The item bounds are the project-check
/// contract's (<see cref="ProjectCheckItem"/>, <see cref="LanguagePackProjectChecks"/>), so a reply the
/// packs produce always fits the cache.
/// </summary>
internal static partial class ProjectDiagnostics
{
    internal const int MaximumItemsPerCheck = LanguagePackProjectChecks.MaximumItemsPerCheck;
    internal const int MaximumMessageLength = ProjectCheckItem.MaximumMessageCharacters;
    internal const int MaximumLabelLength = ProjectCheckItem.MaximumLabelCharacters;
    internal const int MaximumPathLength = ProjectCheckItem.MaximumPathCharacters;
    internal const int MaximumChecksPerAnalysis = 64;
    internal const int MaximumScopedPaths = 500;
    internal const string LanguageServerCheck = LanguagePackManifest.ReservedCheckId;

    internal static readonly string[] Statuses = ["ok", "timeout", "failed", "unavailable", "skipped"];

    /// <summary>Severity ranks as stored (<see cref="ProjectCheckItem.SeverityRank"/>), named as the tool and API report them.</summary>
    internal static readonly string[] SeverityNames = ["error", "warning", "information", "hint"];

    internal static bool IsCheckId(string value) => CheckIdPattern().IsMatch(value);

    internal static bool IsRootRelativePath(string value) => LanguagePackManifest.IsSafeRelativePath(value, MaximumPathLength);

    [GeneratedRegex("^[a-z][a-z0-9_.-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CheckIdPattern();
}

/// <summary>A validated problem as cached (severity as its rank).</summary>
internal sealed record CachedDiagnostic(string Path, int Line, int Column, int Severity, string Message, string? Source, string? Code);

/// <summary>Where a check's stored results come from.</summary>
internal static class ProjectDiagnosticCoverage
{
    /// <summary>The whole root at the stored identity.</summary>
    internal const string Root = "root";

    /// <summary>Only some files (a scoped run without a whole-root result to merge into).</summary>
    internal const string Files = "files";

    /// <summary>The files a running language server had analysed.</summary>
    internal const string OpenFiles = "open_files";
}

/// <summary>
/// One check's validated outcome for the cache. <c>Results</c> is null when the attempt produced no
/// usable results (the previous results, if any, are kept and labelled with their older identity);
/// <c>NotApplicable</c> removes them, since the root is no longer one the check applies to.
/// <c>ReplacePaths</c> null replaces every stored item of the check; otherwise exactly those files.
/// </summary>
internal sealed record CheckOutcome(string Pack, string Check, string Status, string? Message, long DurationMs,
    CheckResults? Results, bool AdvanceIdentity = false, bool NotApplicable = false);

internal sealed record CheckResults(string Coverage, IReadOnlyList<string>? ReplacePaths, int? AnalyzedFiles, bool Truncated,
    LanguageDiagnosticTotals Totals, IReadOnlyList<CachedDiagnostic> Items);

internal static class ProjectCheckReplies
{
    /// <summary>
    /// Validates one runner result at the boundary. A result that breaks the item contract keeps the
    /// previous results and reports <c>failed</c> with the reason (never a silently repaired list).
    /// </summary>
    internal static CheckOutcome Validate(ProjectCheckResult result, bool scopedRun)
    {
        var duration = Math.Max(0, result.DurationMs);
        var message = result.Message is { Length: > 0 } text ? TextBounds.BoundDiagnostic(text, CodingSchema.MaximumDiagnosticMessageLength) : null;
        CheckOutcome Failed(string reason) => new(result.Pack, result.Check, "failed",
            TextBounds.BoundDiagnostic("The check's reply broke the project-check contract: " + reason, CodingSchema.MaximumDiagnosticMessageLength),
            duration, null);
        if (!ProjectDiagnostics.Statuses.Contains(result.Status, StringComparer.Ordinal)) return Failed($"unknown status '{TextBounds.BoundDiagnostic(result.Status, 40)}'");
        if (result.Status == "skipped")
        {
            // A whole-root run skips a check only because the root has nothing for it. A scoped run also skips
            // one that none of the changed files concern: its results stay valid.
            var notApplicable = !scopedRun || result.AnalyzedFiles == 0;
            return new(result.Pack, result.Check, "skipped", message, duration, null, AdvanceIdentity: !notApplicable, NotApplicable: notApplicable);
        }
        if (result.Status != "ok") return new(result.Pack, result.Check, result.Status, message, duration, null);
        if (result.Items.Count > ProjectDiagnostics.MaximumItemsPerCheck) return Failed($"more than {ProjectDiagnostics.MaximumItemsPerCheck} items");
        var totals = result.Totals;
        if (totals.Error < 0 || totals.Warning < 0 || totals.Info < 0 || totals.Hint < 0) return Failed("negative totals");
        if (result.AnalyzedFiles is < 0) return Failed("negative analyzedFiles");
        var items = new List<CachedDiagnostic>(result.Items.Count);
        var counted = new int[4];
        foreach (var item in result.Items)
        {
            if (!ProjectDiagnostics.IsRootRelativePath(item.Path)) return Failed("an item path is not a safe root-relative path");
            if (ProjectCheckItem.SeverityRank(item.Severity) is not { } rank) return Failed($"unknown severity '{TextBounds.BoundDiagnostic(item.Severity, 40)}'");
            if (item.Line < 0 || item.Column < 0) return Failed("negative position");
            if (item.Message.Length is 0 or > ProjectDiagnostics.MaximumMessageLength || !TextBounds.IsPersistable(item.Message))
                return Failed($"a message is empty, longer than {ProjectDiagnostics.MaximumMessageLength} characters or not valid text");
            if (!Label(item.Source) || !Label(item.Code)) return Failed($"a source or code is longer than {ProjectDiagnostics.MaximumLabelLength} characters or not valid text");
            counted[rank]++;
            items.Add(new(item.Path, item.Line, item.Column, rank, item.Message, Empty(item.Source), Empty(item.Code)));
        }
        if (counted[0] > totals.Error || counted[1] > totals.Warning || counted[2] > totals.Info || counted[3] > totals.Hint)
            return Failed("totals count fewer problems than the items");
        var truncated = result.Truncated || counted.Sum() < totals.Error + totals.Warning + totals.Info + totals.Hint;
        IReadOnlyList<string>? replace = null;
        if (result.ScopedPaths is { } checkedPaths)
        {
            if (checkedPaths.Any(path => !ProjectDiagnostics.IsRootRelativePath(path))) return Failed("a checked path is not a safe root-relative path");
            // A scoped run re-analysed the files it was given and every file it reports on.
            replace = checkedPaths.Concat(items.Select(item => item.Path)).Distinct(StringComparer.Ordinal).ToArray();
        }
        return new(result.Pack, result.Check, "ok", message, duration, new(replace is null ? ProjectDiagnosticCoverage.Root : ProjectDiagnosticCoverage.Files,
            replace, result.AnalyzedFiles, truncated, new(totals.Error, totals.Warning, totals.Info, totals.Hint), items));

        static bool Label(string? value) => value is null || value.Length <= ProjectDiagnostics.MaximumLabelLength && TextBounds.IsPersistable(value);
        static string? Empty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>
    /// The language servers' already-known diagnostics of one pack (the execution container's directory listing,
    /// which never starts a server) as a pseudo-check. Null when no server of the pack has analysed
    /// anything: earlier results are then kept rather than replaced by an empty list.
    /// </summary>
    internal static CheckOutcome? FromLanguageServer(string pack, LanguageDiagnosticsReply? reply, string? failure, long durationMs)
    {
        if (failure is not null || reply is null)
            return new(pack, ProjectDiagnostics.LanguageServerCheck, "unavailable", TextBounds.BoundDiagnostic(failure ?? "no reply", CodingSchema.MaximumDiagnosticMessageLength), durationMs, null);
        if (reply.Status != LanguageStatus.Ok)
            return new(pack, ProjectDiagnostics.LanguageServerCheck, "failed",
                TextBounds.BoundDiagnostic(reply.Message ?? reply.Status, CodingSchema.MaximumDiagnosticMessageLength), durationMs, null);
        if (reply.Files.Count == 0) return null;
        var items = new List<CachedDiagnostic>();
        var truncated = reply.Truncated;
        foreach (var file in reply.Files)
        {
            if (!ProjectDiagnostics.IsRootRelativePath(file.Path))
                return new(pack, ProjectDiagnostics.LanguageServerCheck, "failed", "The language-server listing named a path outside the root.", durationMs, null);
            foreach (var item in file.Diagnostics)
            {
                if (items.Count == ProjectDiagnostics.MaximumItemsPerCheck) { truncated = true; break; }
                if (item.Line < 0 || item.Column < 0)
                    return new(pack, ProjectDiagnostics.LanguageServerCheck, "failed", "The language-server listing had a negative position.", durationMs, null);
                // The execution container's own ranking: unknown LSP severities are hints there too.
                items.Add(new(file.Path, item.Line, item.Column, LanguageSession.SeverityRank(item.Severity),
                    TextBounds.BoundDiagnostic(item.Message.Length == 0 ? "(no message)" : item.Message, ProjectDiagnostics.MaximumMessageLength),
                    Bound(item.Source), Bound(item.Code)));
            }
        }
        return new(pack, ProjectDiagnostics.LanguageServerCheck, "ok", null, durationMs,
            new(ProjectDiagnosticCoverage.OpenFiles, null, reply.AnalysedFiles, truncated, Totals(items), items));

        static string? Bound(string? value) => string.IsNullOrEmpty(value) ? null : TextBounds.BoundDiagnostic(value, ProjectDiagnostics.MaximumLabelLength);
    }

    internal static LanguageDiagnosticTotals Totals(IEnumerable<CachedDiagnostic> items)
    {
        var counts = new int[4];
        foreach (var item in items) counts[item.Severity]++;
        return new(counts[0], counts[1], counts[2], counts[3]);
    }
}
