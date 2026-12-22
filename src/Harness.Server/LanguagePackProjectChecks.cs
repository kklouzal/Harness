using System.Text.Json.Serialization;

/// <summary>Finding counts of a whole check result, also when its item list was truncated.</summary>
internal sealed record ProjectCheckTotals(int Error, int Warning, int Info, int Hint)
{
    internal static readonly ProjectCheckTotals Zero = new(0, 0, 0, 0);

    internal static ProjectCheckTotals Of(IEnumerable<ProjectCheckItem> items)
    {
        var counts = new int[4];
        foreach (var item in items) counts[ProjectCheckItem.SeverityRank(item.Severity) ?? 3]++;
        return new(counts[0], counts[1], counts[2], counts[3]);
    }
}

/// <summary>
/// One project check's outcome (ledger contract A2; docs/language-packs.md#project-checks).
/// <c>Status</c>: <c>ok</c>, <c>timeout</c>, <c>failed</c>, <c>unavailable</c> or <c>skipped</c>.
/// <c>Scope</c> is <c>project</c> (the whole root was analysed) or <c>files</c>; a scoped run of a
/// <c>files</c> check lists the changed paths it covered in <c>ScopedPaths</c> (deleted ones too):
/// its items replace earlier items of exactly those paths. A <c>files</c> result without
/// <c>ScopedPaths</c> covered every file. A <c>skipped</c> result with <c>AnalyzedFiles</c> 0 says the
/// check does not apply to the root (no marker file); without it, that no changed path concerns the check.
/// <c>Totals</c> count every finding even when <c>Items</c>
/// was truncated. <c>CpuMs</c> and <c>PeakRssBytes</c> are sampled from /proc while the check ran.
/// </summary>
internal sealed record ProjectCheckResult(
    string Pack,
    string Check,
    string Status,
    long DurationMs,
    int? AnalyzedFiles,
    bool Truncated,
    ProjectCheckTotals Totals,
    IReadOnlyList<ProjectCheckItem> Items,
    string? Message = null,
    string? PackVersion = null,
    string Scope = "project",
    IReadOnlyList<string>? ScopedPaths = null,
    long? CpuMs = null,
    long? PeakRssBytes = null)
{
    internal static ProjectCheckResult Without(string pack, string check, string? version, string status, string? message) =>
        new(pack, check, status, 0, null, false, ProjectCheckTotals.Zero, [], message, version);
}

internal sealed record ProjectCheckReply(IReadOnlyList<ProjectCheckResult> Packs);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LanguageProjectCheckRequest(ExecRootDescriptor Root, IReadOnlyList<string>? Packs, int TimeoutSeconds,
    IReadOnlyList<string>? ChangedPaths = null);

/// <summary>
/// Server client of the execution container's <c>/v1/language/project-check</c> (ledger contract A3): runs the
/// project checks of a coding worktree on demand and returns the normalized results. Nothing runs
/// unless this is called; installed packs without project checks are not sent. Transport and
/// runtime failures become one <c>unavailable</c> result per requested pack, never an exception
/// (cancellation excepted).
/// </summary>
internal sealed class LanguagePackProjectChecks(ILanguagePackSource packs, IOwnerRuntimes owners) : IProjectCheckRunner
{
    internal const int MaximumTimeoutSeconds = 1_800;
    internal const int MaximumChangedPaths = 2_000;
    internal const int MaximumItemsPerCheck = 2_000;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan TransportGrace = TimeSpan.FromSeconds(20);

    // The exec runtime client buffers at most 1 MiB of reply (ExecRuntimeClient.MaximumRuntimeResponseBytes).
    internal const int MaximumReplyBytes = 960_000;

    private static readonly System.Text.Json.JsonSerializerOptions ReplyJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Runs the checks scoped to <paramref name="changedPaths"/> (null: a full run) within the default budget.</summary>
    public Task<ProjectCheckReply> RunAsync(ExecRootDescriptor root, IReadOnlyList<string>? packIds,
        IReadOnlyList<string>? changedPaths, CancellationToken cancellationToken) =>
        RunAsync(root, packIds, changedPaths, DefaultTimeout, cancellationToken);

    /// <summary>
    /// Runs the checks scoped to <paramref name="changedPaths"/> (root-relative; null for a full run)
    /// within <paramref name="timeout"/> (1 s to 30 min, shared by every check of the request).
    /// </summary>
    internal async Task<ProjectCheckReply> RunAsync(ExecRootDescriptor root, IReadOnlyList<string>? packIds,
        IReadOnlyCollection<string>? changedPaths, TimeSpan timeout, CancellationToken token)
    {
        if (root.Kind != ExecRootDescriptor.WorktreeKind)
            throw new ArgumentException("Project checks run in coding worktrees only.", nameof(root));
        if (timeout < TimeSpan.FromSeconds(1) || timeout > TimeSpan.FromSeconds(MaximumTimeoutSeconds))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        var installed = packs.Installed;
        var selected = (packIds is null
                ? installed.Where(pack => pack.Manifest.ProjectChecks.Count > 0).Select(pack => pack.Id)
                : packIds.Where(id => installed.FirstOrDefault(pack => pack.Id == id) is not { } pack || pack.Manifest.ProjectChecks.Count > 0))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (selected.Length == 0) return new ProjectCheckReply([]);
        var changed = changedPaths?.Distinct(StringComparer.Ordinal).ToArray();
        if (changed is { Length: > MaximumChangedPaths }) changed = null; // Too many changes to scope: check everything.
        try
        {
            // A passive root (an automatic analysis) never starts the Pod.
            await using var lease = root.RunningOnly
                ? await owners.AcquireIfRunningAsync(root.OwnerUserId, OwnerRuntimePurpose.Language, token)
                : await owners.AcquireAsync(root.OwnerUserId, OwnerRuntimePurpose.Language, token);
            return await lease.Runtime.PostLanguageRuntimeAsync<ProjectCheckReply>("v1/language/project-check",
                new LanguageProjectCheckRequest(root, selected, (int)Math.Ceiling(timeout.TotalSeconds), changed),
                timeout + TransportGrace, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is NotSupportedException or HttpRequestException or TimeoutException
                                          or InvalidOperationException or System.Text.Json.JsonException or IOException
                                          or OperationCanceledException or OwnerRuntimeUnavailableException)
        {
            var message = "The execution runtime's project checks are unavailable: " + TextBounds.BoundDiagnostic(exception.Message, 300);
            return new ProjectCheckReply(selected.Select(id =>
                ProjectCheckResult.Without(id, "", installed.FirstOrDefault(pack => pack.Id == id)?.Version, "unavailable", message)).ToArray());
        }
    }

    /// <summary>
    /// Keeps a reply within the runtime transport's byte bound: the check with the most items
    /// gives up its lowest-ranked items first (items are ordered by severity), and is marked
    /// truncated; totals still count every finding.
    /// </summary>
    internal static IReadOnlyList<ProjectCheckResult> FitReply(List<ProjectCheckResult> results, int maximumBytes)
    {
        // Exact serialized sizes under the endpoints' web defaults (which escape non-ASCII text).
        static int Estimate(ProjectCheckItem item) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(item, ReplyJson).Length + 1;
        var sizes = results.Select(result => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result with { Items = [] }, ReplyJson).Length
                                             + result.Items.Sum(Estimate)).ToArray();
        var total = sizes.Sum(size => (long)size);
        while (total > maximumBytes)
        {
            var index = Array.IndexOf(sizes, sizes.Max());
            var result = results[index];
            if (result.Items.Count == 0) break;
            var keep = result.Items.Count * 9 / 10;
            var items = result.Items.Take(keep).ToArray();
            var size = sizes[index] - result.Items.Skip(keep).Sum(Estimate);
            total -= sizes[index] - size;
            sizes[index] = size;
            results[index] = result with { Items = items, Truncated = true };
        }
        return results;
    }
}
