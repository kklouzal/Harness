using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Npgsql;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record WikiLintIssue(string Code, string Path, string Message, bool Error = false);
internal sealed record WikiPageStructure(string[] Links, string[] Headings, WikiLintIssue[] Issues);
internal sealed record WikiRequestOutcome(Guid RequestId, string Status, string Reason, string[] PagePaths);
internal sealed class MemoryCurationDeferredException(string message) : Exception(message);
internal sealed class WikiEditorialException(IReadOnlyList<WikiLintIssue> issues)
    : Exception(string.Join("; ", issues.Take(8).Select(issue => $"{issue.Code} ({issue.Path}): {issue.Message}")))
{
    internal IReadOnlyList<WikiLintIssue> Issues { get; } = issues;
}

// Parse structure, never render untrusted HTML. The one internal-link form is
// wiki:canonical/path, preferably [label](wiki:canonical/path). CommonMark
// <wiki:canonical/path> autolinks have the same target. Code spans/fences
// are literal examples, not references or headings.
internal static class MemoryWikiEditorial
{
    internal const int TargetPageBytes = 24 * 1024;
    internal const int MaxIssues = 24;
    internal const int MaxInternalLinks = 64;
    internal const int MaxLinkScanBytes = 2 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseAutoLinks().Build();

    internal static WikiPageStructure Inspect(string path, string markdown)
    {
        if (!TextBounds.IsPersistable(markdown) || Encoding.UTF8.GetByteCount(markdown) > MemoryWikiValidation.MaxMarkdownBytes)
            throw new WikiEditorialException([new("wiki_text_invalid", path, "Supply bounded valid Unicode without NUL.", true)]);
        var document = Markdown.Parse(markdown, Pipeline);
        var issues = new List<WikiLintIssue>();
        var headings = document.Descendants<HeadingBlock>().ToArray();
        var titles = headings.Select(heading => Plain(heading.Inline)).ToArray();
        void Warn(string code, string message) { if (issues.Count < MaxIssues) issues.Add(new(code, path, message)); }
        if (headings.Count(heading => heading.Level == 1) > 1)
            Warn("wiki_multiple_titles", "Use one topic title; organize subordinate subjects with lower-level headings.");
        if (titles.Where(value => value.Length > 0).GroupBy(value => value, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            Warn("wiki_repeated_heading", "Repeated headings obscure the topic; combine related sections without losing caveats.");
        if (headings.Length > 3 && titles.Count(value => Regex.IsMatch(value, @"\b\d{4}-\d{2}-\d{2}\b", RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(50))) > headings.Length / 2)
            Warn("wiki_timeline_shape", "Most headings are dates. Prefer current knowledge by topic; keep history only where it explains decisions or temporal facts.");
        if (headings.Length == 0 && markdown.Length > 1500)
            Warn("wiki_reference_shape", "A substantial article lacks topic headings. Organize the current knowledge, restrictions and unresolved questions without inventing a rigid template or dropping history.");
        var paragraphs = document.Descendants<ParagraphBlock>().Select(block => Plain(block.Inline)).Where(text => text.Length > 100).ToArray();
        if (paragraphs.GroupBy(value => value, StringComparer.Ordinal).Any(group => group.Count() > 1))
            Warn("wiki_repeated_paragraph", "Exact paragraphs repeat. Keep one complete statement with its qualifications.");
        if (Encoding.UTF8.GetByteCount(markdown) > TargetPageBytes)
            Warn("wiki_large_topic", "This page exceeds the 24 KiB editorial target. Use coherent subtopics only when all preserved content can be seen; do not truncate legacy knowledge.");
        var links = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inline in document.Descendants())
        {
            var target = InternalTarget(inline);
            if (target is null) continue;
            if (target.Length == 0)
            {
                if (issues.Count < MaxIssues) issues.Add(new("wiki_link_invalid", path,
                    "Internal links must use [label](wiki:lowercase/path), without fragments, queries, or images.", true));
                continue;
            }
            if (links.Contains(target)) continue;
            if (links.Count == MaxInternalLinks)
            {
                issues.Add(new("wiki_link_bound", path, "Keep at most 64 distinct internal links per article; use coherent topic pages rather than a giant hand-maintained index.", true));
                break;
            }
            links.Add(target);
        }
        return new(links.Order(StringComparer.Ordinal).ToArray(), titles.Take(64).ToArray(), issues.ToArray());
    }

    // The canonical target of an internal link; "" for an internal link that is
    // invalid; null for anything else. A CommonMark angle-bracket URI is an
    // AutolinkInline, not a LinkInline. Both render as navigable links in the
    // Wiki, so both participate in the same final-state and backlink proof.
    private static string? InternalTarget(MarkdownObject inline)
    {
        var url = inline switch
        {
            LinkInline link => link.Url,
            AutolinkInline link => link.Url,
            _ => null
        };
        if (url is null || !url.StartsWith("wiki:", StringComparison.OrdinalIgnoreCase)) return null;
        var target = url[5..];
        return inline is LinkInline { IsImage: true } || !MemoryWikiValidation.TryNormalizePath(target, out var normalized, out _)
            || target != normalized || target.Contains('#') || target.Contains('?') ? "" : target;
    }

    // Every valid internal link of a stored page. Unlike Inspect, there is no
    // per-article cap: the 64-link limit governs what may be written, while an
    // inbound proof must also see the links of an older page beyond it. Stored
    // Markdown is bounded by its column CHECK, so the set is bounded too.
    internal static HashSet<string> LinkTargets(string markdown)
    {
        var links = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inline in Markdown.Parse(markdown, Pipeline).Descendants())
            if (InternalTarget(inline) is { Length: > 0 } target) links.Add(target);
        return links;
    }

    private static string Namespace(string path) => path.LastIndexOf('/') is var slash && slash >= 0 ? path[..slash] : "";

    private static string Plain(ContainerInline? inline) => inline is null ? "" : string.Concat(
        inline.Descendants().Select(item => item switch
        {
            LiteralInline literal => literal.Content.ToString(),
            CodeInline code => code.Content,
            AutolinkInline link => link.Url,
            LineBreakInline => " ",
            _ => ""
        })).Trim();

    internal static void ValidateOutcomes(IReadOnlyList<MemoryEditQueue.MemoryEditRequest> requests,
        MemoryCuratorWorker.ParsedCuratorDecision decision, IReadOnlyList<MemoryEditQueue.ContextPage> context, bool recallSupplied = false) =>
        ValidateOutcomes(requests, decision, context, MemoryCuratorChangeReview.ModeOf(requests), recallSupplied);

    // The statuses each mode permits (design 7.3): needs_change only in the additive pass and only for a nomination with
    // change authority; updated for a revise or a change review; removed for a forget or a change review.
    private static string? StatusProblem(MemoryEditQueue.MemoryEditRequest request, string status, CuratorMode mode) => status switch
    {
        "applied" or "already_represented" or "not_retained" or "deferred" => null,
        "needs_change" when mode == CuratorMode.AdditionsOnly && MemoryCuratorChangeReview.MayNeedChange(request) => null,
        "needs_change" => request.Action == MemoryEditAction.Nominate && mode == CuratorMode.AdditionsOnly
            ? $"needs_change is not available to this request (authority {request.Authority}); append it qualified and attributed, or not_retained"
            : "needs_change is only for a nominate request in the additive pass",
        "updated" when mode == CuratorMode.Change || request.Action == MemoryEditAction.Revise => null,
        "removed" when mode == CuratorMode.Change || request.Action == MemoryEditAction.Forget => null,
        _ => $"{status} is not an outcome of this request"
    };

    internal static void ValidateOutcomes(IReadOnlyList<MemoryEditQueue.MemoryEditRequest> requests,
        MemoryCuratorWorker.ParsedCuratorDecision decision, IReadOnlyList<MemoryEditQueue.ContextPage> context, CuratorMode mode,
        bool recallSupplied = false)
    {
        var outcomes = decision.Outcomes;
        if (outcomes.Count != requests.Count || outcomes.Select(item => item.RequestId).Distinct().Count() != requests.Count
            || outcomes.Any(outcome => requests.All(request => request.Id != outcome.RequestId)))
        {
            var missing = requests.Where(request => outcomes.All(outcome => outcome.RequestId != request.Id)).Select(request => request.Id.ToString("D"));
            var repeated = outcomes.GroupBy(outcome => outcome.RequestId).Where(group => group.Count() > 1).Select(group => group.Key.ToString("D"));
            throw new WikiEditorialException([new("wiki_request_coverage", "outcomes",
                $"Supply exactly one outcome for every admitted editRequest; no request was applied. Missing: [{string.Join(", ", missing)}]; repeated: [{string.Join(", ", repeated)}].", true)]);
        }
        if (outcomes.Any(outcome => outcome.Status == "deferred"))
        {
            // Name what makes this deferral partial, so the correction either finishes every request or defers them all.
            var undeferred = outcomes.Where(outcome => outcome.Status != "deferred").Select(outcome => $"{outcome.RequestId:D} is {outcome.Status}").ToArray();
            var problem = undeferred.Length > 0
                    ? $"Some requests are deferred while others are not ({string.Join("; ", undeferred)}). Either give every request a final outcome, or defer all of them"
                : decision.Operations.Count != 0 || decision.SuppressedMemoryIds.Count != 0
                    ? $"A deferred batch has {decision.Operations.Count} page operations and {decision.SuppressedMemoryIds.Count} suppressions; a deferral applies nothing, so return empty arrays or give final outcomes instead"
                : outcomes.Any(outcome => outcome.PagePaths is null || outcome.PagePaths.Length != 0)
                    ? "Deferred outcomes name no destination pages; return empty pagePaths"
                : outcomes.Any(outcome => string.IsNullOrWhiteSpace(outcome.Reason) || !TextBounds.IsPersistable(outcome.Reason)
                    || outcome.Reason.EnumerateRunes().Count() > 256)
                    ? "Each deferred outcome needs a specific reason of 1–256 characters"
                : null;
            if (problem is not null)
                throw new WikiEditorialException([new("wiki_deferred_batch", "outcomes", problem + ". An unfinished ordered batch must defer every request with a reason and no page writes, suppressions or destination paths.", true)]);
            throw new MemoryCurationDeferredException("No requests or pages were changed: "
                + string.Join("; ", outcomes.Select(outcome => outcome.RequestId.ToString("D") + ": " + outcome.Reason)));
        }
        var known = context.Select(page => page.Path).ToHashSet(StringComparer.Ordinal);
        var writes = decision.Operations.Where(op => op.Action == CuratorPageAction.Upsert).Select(op => op.Path).ToHashSet(StringComparer.Ordinal);
        var removed = decision.Operations.Where(op => op.Action == CuratorPageAction.Delete).Select(op => op.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var outcome in outcomes)
        {
            var request = requests.Single(item => item.Id == outcome.RequestId);
            if (StatusProblem(request, outcome.Status, mode) is { } statusProblem)
                throw new WikiEditorialException([new("wiki_outcome_shape", outcome.RequestId.ToString(),
                    statusProblem + "; no request was applied.", true)]);
            if (string.IsNullOrWhiteSpace(outcome.Reason) || !TextBounds.IsPersistable(outcome.Reason)
                || outcome.Reason.EnumerateRunes().Count() > 256 || outcome.PagePaths is null
                || outcome.PagePaths.Length > MemoryCuratorWorker.MaxOperations
                || outcome.PagePaths.Distinct(StringComparer.Ordinal).Count() != outcome.PagePaths.Length
                || outcome.Status is ("not_retained" or "deferred") && outcome.PagePaths.Length != 0)
                throw new WikiEditorialException([new("wiki_outcome_shape", outcome.RequestId.ToString(),
                    (outcome.Status is "not_retained" && outcome.PagePaths is { Length: > 0 } ? "not_retained names destination pages; return empty pagePaths. " : "")
                    + "Supply valid distinct page paths and a specific reason; not_retained and deferred have no destination pages.", true)]);
            if (outcome.Status == "needs_change")
            {
                // The conflicting pages are the supplied ones its change review loads again, as they are then (at most five);
                // none when only a supplied recall record conflicts (round 38). This pass writes nothing for the request.
                if (outcome.PagePaths.Length == 0 && !recallSupplied || outcome.PagePaths.Any(path => !known.Contains(path)))
                    throw new WikiEditorialException([new("wiki_outcome_target", outcome.RequestId.ToString(),
                        "needs_change names the conflicting supplied existing pages (one to five pagePaths from existingPages), or none when only an existingMemories record conflicts; no request was applied.", true)]);
                continue;
            }
            var written = writes.Count == 0 ? "this batch writes no page" : $"this batch writes {string.Join(", ", writes)}";
            var additive = request.Action is MemoryEditAction.Remember or MemoryEditAction.Nominate;
            // An explicit revise or forget keeps its applied rules; Core only records what it did (NormalizeRevisionOutcomes).
            var status = mode == CuratorMode.Revision && outcome.Status is "updated" or "removed" ? "applied" : outcome.Status;
            var problem = status != "removed" && outcome.PagePaths.FirstOrDefault(removed.Contains) is { } deleted
                    ? $"pagePaths names {deleted}, which this batch deletes"
                : status == "removed" && outcome.PagePaths.FirstOrDefault(path => !writes.Contains(path) && !removed.Contains(path)) is { } kept
                    ? $"removed names {kept}, which this batch neither changes nor deletes"
                : status is "updated" or "removed" && decision.Operations.Count == 0 && decision.SuppressedMemoryIds.Count == 0
                    ? $"{status}, but this batch has no operations or suppressions; use already_represented, not_retained or deferred"
                : status == "updated" && !outcome.PagePaths.Any(writes.Contains)
                    ? $"updated, but its pagePaths [{string.Join(", ", outcome.PagePaths)}] name no page written by this batch ({written})"
                : outcome.PagePaths.FirstOrDefault(path => !known.Contains(path) && !writes.Contains(path)) is { } unknown
                    ? $"pagePaths names {unknown}, which is neither a supplied existing page nor written by this batch ({written})"
                : status == "already_represented" && outcome.PagePaths.FirstOrDefault(path => !known.Contains(path)) is { } fresh
                    ? $"already_represented names {fresh}, which is not a supplied existing page; mark a request whose page this batch writes applied"
                : status == "already_represented" && additive && outcome.PagePaths.Length == 0
                    ? "already_represented needs the supplied existing page that represents it"
                : status == "applied" && decision.Operations.Count == 0 && decision.SuppressedMemoryIds.Count == 0
                    ? "applied, but this batch has no operations or suppressions; use already_represented, not_retained or deferred"
                : status == "applied" && additive && !outcome.PagePaths.Any(writes.Contains)
                    ? $"applied, but its pagePaths [{string.Join(", ", outcome.PagePaths)}] name no page written by this batch ({written})"
                : null;
            if (problem is not null)
                throw new WikiEditorialException([new("wiki_outcome_target", outcome.RequestId.ToString(),
                    problem + ". Outcome references must identify actual retained pages; applied remembers need a page written by this batch, and already_represented remembers need a supplied existing page.", true)]);
        }
    }

    // Correct an invalid selection against the immutable supplied view before
    // publication. This does not establish that the model chose the right fact
    // to withdraw; action authority and exact live source checks remain in the
    // store's atomic apply path.
    internal static void ValidateSuppressions(IReadOnlyList<MemoryEditQueue.MemoryEditRequest> requests,
        IReadOnlyList<Guid> suppressedMemoryIds, IReadOnlyList<MemoryEditQueue.ContextMemory> supplied)
    {
        if (suppressedMemoryIds.Count == 0) return;
        if (!requests.Any(MemoryCuratorChangeReview.MaySuppress))
            throw new WikiEditorialException([new("wiki_suppression_action", "suppressMemoryIds",
                "Only an admitted revise or forget request, or a change review with direct or speaker authority, permits suppression. This batch has neither; return an empty suppressMemoryIds array. No operations were applied.", true)]);
        if (suppressedMemoryIds.Count != suppressedMemoryIds.Distinct().Count())
            throw new WikiEditorialException([new("wiki_suppression_identity", "suppressMemoryIds",
                "Copy each selected id from existingMemories at most once. No operations were applied.", true)]);
        var known = supplied.Select(memory => memory.Id).ToHashSet();
        if (suppressedMemoryIds.Any(id => !known.Contains(id)))
            throw new WikiEditorialException([new("wiki_suppression_identity", "suppressMemoryIds",
                "Suppress only exact ids supplied in existingMemories, not page ids, request ids, or invented ids. "
                + (known.Count == 0 ? "No existing memories were supplied; return an empty array. "
                    : "Supplied ids: " + string.Join(", ", supplied.Take(MemoryCuratorWorker.MaxContextMemories).Select(memory => memory.Id.ToString("D"))) + ". ")
                + "No operations were applied.", true)]);
    }

    // Every curated page writer participates in this short lock. Source/lease
    // locks are acquired first by callers; no network/model work holds the lock.
    internal static async Task AcquireAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid agent, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0));", connection, transaction);
        command.Parameters.AddWithValue("key", $"wiki-edit/{owner:D}/{agent:D}");
        await command.ExecuteNonQueryAsync(token);
    }

    // One bounded batch of the agent's pages in path order (C collation), after
    // the path `after` when given: at most 256 bodies and 2 MiB of Markdown. A
    // further row with a null body marks that more pages follow the batch; a
    // page is at most 1 MiB, so every batch returns at least one body.
    internal static NpgsqlCommand LinkScanCommand(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid agent, IReadOnlyList<string> excludedPaths, string? after = null)
    {
        var command = new NpgsqlCommand("""
            WITH candidates AS MATERIALIZED (
                SELECT id,path,title,octet_length(markdown) AS size
                FROM agent_memory_wiki_pages
                WHERE owner_user_id=@owner AND agent_id=@agent AND NOT(path=ANY(@excluded))
                  AND (@after::text IS NULL OR path COLLATE "C" > @after::text COLLATE "C")
                ORDER BY path COLLATE "C" LIMIT 257
            ), bounded AS (
                SELECT *,sum(size) OVER(ORDER BY path COLLATE "C") AS bytes,
                    row_number() OVER(ORDER BY path COLLATE "C") AS ordinal
                FROM candidates
            )
            SELECT bounded.id,bounded.path,bounded.title,
                CASE WHEN bounded.ordinal<=256 AND bounded.bytes<=@budget THEN page.markdown ELSE NULL END
            FROM bounded JOIN agent_memory_wiki_pages page ON page.id=bounded.id
                AND page.owner_user_id=@owner AND page.agent_id=@agent
            WHERE bounded.bytes-bounded.size<=@budget
            ORDER BY bounded.path COLLATE "C";
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("excluded", excludedPaths.ToArray());
        command.Parameters.AddWithValue("budget", MaxLinkScanBytes);
        command.Parameters.AddWithValue("after", NpgsqlTypes.NpgsqlDbType.Text, (object?)after ?? DBNull.Value);
        return command;
    }

    internal static async Task ValidateFinalAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid agent, IReadOnlyList<MemoryEditQueue.CuratorPageOperation> operations,
        bool privacyWithdrawal, CancellationToken token)
    {
        var writes = operations.Where(op => op.Action == CuratorPageAction.Upsert).ToDictionary(op => op.Path, StringComparer.Ordinal);
        var removed = operations.Where(op => op.Action == CuratorPageAction.Delete).Select(op => op.Path).ToHashSet(StringComparer.Ordinal);
        var issues = new List<WikiLintIssue>();
        var changedPaths = writes.Keys.Concat(removed).ToArray();
        var duplicateTopics = writes.Values
            .GroupBy(op => (Namespace(op.Path), op.Title!.Trim().ToUpperInvariant()))
            .Where(group => group.Count() > 1 && group.Any(op => op.ExistingPageId is null));
        foreach (var group in duplicateTopics)
            issues.Add(new("wiki_topic_collision", group.First().Path, "A new page and another retained write claim the same namespace/title. Choose one canonical subject page or distinct subject titles.", true));
        foreach (var op in writes.Values)
        {
            var structure = Inspect(op.Path, op.Markdown!);
            issues.AddRange(structure.Issues.Where(issue => issue.Error));
            // New topic collisions are actionable identity feedback, not a reason
            // to invent a differently spelled path for the same visible subject.
            if (op.ExistingPageId is null)
            {
                await using var collision = new NpgsqlCommand("""
                    SELECT id,path FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent
                      AND lower(btrim(title))=lower(btrim(@title)) AND NOT(path=ANY(@changed))
                      AND CASE WHEN strpos(path,'/')=0 THEN '' ELSE regexp_replace(path,'/[^/]*$','') END
                        = CASE WHEN strpos(@path,'/')=0 THEN '' ELSE regexp_replace(@path,'/[^/]*$','') END
                    ORDER BY path COLLATE "C",id LIMIT 1;
                    """, connection, transaction);
                collision.Parameters.AddWithValue("owner", owner); collision.Parameters.AddWithValue("agent", agent);
                collision.Parameters.AddWithValue("title", op.Title!); collision.Parameters.AddWithValue("path", op.Path);
                collision.Parameters.AddWithValue("changed", changedPaths);
                await using var reader = await collision.ExecuteReaderAsync(token);
                if (await reader.ReadAsync(token))
                    issues.Add(new("wiki_topic_collision", op.Path, $"Existing topic {reader.GetGuid(0):D} at {reader.GetString(1)} has this title. Load/reuse its full body or choose a genuinely distinct subject/title.", true));
            }
            var unresolved = structure.Links.Where(target => !writes.ContainsKey(target)).ToArray();
            if (unresolved.Length == 0) continue;
            var existing = new HashSet<string>(StringComparer.Ordinal);
            await using (var targets = new NpgsqlCommand("SELECT path FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent AND path=ANY(@paths);", connection, transaction))
            {
                targets.Parameters.AddWithValue("owner", owner); targets.Parameters.AddWithValue("agent", agent); targets.Parameters.AddWithValue("paths", unresolved);
                await using var reader = await targets.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) existing.Add(reader.GetString(0));
            }
            var missing = unresolved.Where(target => removed.Contains(target) || !existing.Contains(target)).ToArray();
            if (missing.Length == 0) continue;
            var oldLinks = Array.Empty<string>();
            await using (var old = new NpgsqlCommand("SELECT markdown FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent AND path=@path;", connection, transaction))
            {
                old.Parameters.AddWithValue("owner", owner); old.Parameters.AddWithValue("agent", agent); old.Parameters.AddWithValue("path", op.Path);
                if (await old.ExecuteScalarAsync(token) is string prior) oldLinks = Inspect(op.Path, prior).Links;
            }
            foreach (var target in missing)
                // Missing old links do not strand unrelated safe corrections.
                if (removed.Contains(target) || !oldLinks.Contains(target, StringComparer.Ordinal))
                    issues.Add(new("wiki_link_missing", op.Path, $"Target {target} is absent from the proposed final Wiki. Create it in this batch, use an existing target, or remove the unsupported link.", true));
        }
        // Forgiveness of old lint never authorizes an ordinary merge to leave
        // dangling references. Explicit privacy withdrawal takes precedence over
        // navigation; deleted knowledge is not retained solely to preserve a link.
        // Every retained page is read, one bounded batch at a time, so the proof
        // is complete however large the Wiki is; it stops early only once the
        // issues already reported fill the correction.
        if (removed.Count > 0 && !privacyWithdrawal)
        {
            string? after = null;
            while (issues.Count < MaxIssues)
            {
                string? last = null; var more = false;
                await using (var inbound = LinkScanCommand(connection, transaction, owner, agent, changedPaths, after))
                await using (var reader = await inbound.ExecuteReaderAsync(token))
                {
                    while (await reader.ReadAsync(token))
                    {
                        if (reader.IsDBNull(3)) { more = true; break; }
                        last = reader.GetString(1);
                        foreach (var target in LinkTargets(reader.GetString(3)).Where(removed.Contains).Order(StringComparer.Ordinal))
                            issues.Add(new("wiki_inbound_link", target, $"Retained page {last} links here. Load and update that page or retain this identity.", true));
                    }
                }
                if (!more) break;
                after = last ?? throw new InvalidOperationException("A Wiki link-scan batch returned no page body.");
            }
        }
        if (issues.Count > 0) throw new WikiEditorialException(issues.Take(MaxIssues).ToArray());
    }
}
