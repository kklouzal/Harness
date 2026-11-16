using Npgsql;
using System.Text;
using System.Text.Json;

// A nomination's evidence as Core records it (MemoryNominationSchema.ProvenanceFunctionSql): never model output.
internal sealed record MemoryEvidence(Guid MessageId, DateTime At, string Origin, bool Group, bool Voice,
    IReadOnlyList<MemorySpeaker> Speakers, bool? ToolsSucceeded, bool HarnessEvents = false,
    bool UnlistedSpeakers = false)
{
    // What the curator sees: when, from which kind of source, the visible speaker labels; never ids or hashes.
    internal object ModelFacing() => new
    {
        at = MemoryCuratorWorker.CanonicalTimestamp(At),
        source = Source,
        speakers = Speakers.Count == 0 ? null : Speakers.Select(speaker => speaker.Label).ToArray(),
        spoken = Voice ? true : (bool?)null,
        toolsSucceeded = ToolsSucceeded
    };

    // Only a message every word of which a person wrote: Harness appends events to a running turn's user message
    // (ConversationWakes steer/boundary), and Core cannot tell which words are whose.
    internal bool Human => Origin == "user_request" && !HarnessEvents;

    internal string Source => Origin switch
    {
        "user_request" when HarnessEvents => Group ? "group message with Harness events appended" : "user message with Harness events appended",
        "user_request" when !Group => "user",
        "user_request" when !UnlistedSpeakers && Speakers.Count > 0 && Speakers.All(speaker => speaker.Owner) => "owner in group",
        "user_request" => "group participant",
        "delegated_instruction" => "delegated instruction",
        "scheduled_request" => "scheduled request",
        "internal_continuation" => "internal continuation",
        "delegated_assistant_report" => "delegated assistant report",
        _ => "assistant report"
    };
}

// Hash: the salted hash of the sender's native id (provenance only; never model-facing).
internal sealed record MemorySpeaker(string Label, bool Owner, bool Ambiguous, string? Hash = null);

// Authority classes (design section 6) and what each permits in a change review.
internal static class MemoryAuthority
{
    internal const string Direct = "direct";
    internal const string Speaker = "speaker";
    internal const string Observed = "observed";
    internal const string Reported = "reported";

    // Whether speaker and observed nominations may change knowledge under the per-block provenance gates
    // (MemoryWikiProvenance.ChangeViolation, round 38). Off: they are add-only, like reported, as round 34 shipped them after
    // GB10 showed an observed report changing a person's preference and profession and every tuned change-review wording
    // approving a speaker's older claim about another person (review/feature-audit-20261111/stage1-r34-tuning.md). The gates
    // now refuse both in Core; this switches on only after the GB10 re-measurement passes round 34's destructive bars on the
    // trap fixtures (review/feature-audit-20261111/curator-r38.md). The one switch of that behaviour.
    internal static readonly bool ProvenanceGatedChange = false;

    // May return needs_change in the additive pass, and so reach a change review.
    internal static bool MayChange(string? authority) =>
        authority is Direct || ProvenanceGatedChange && authority is Speaker or Observed;
    // May remove knowledge, delete a page or suppress recall (speaker only its own blocks, by the provenance gates).
    internal static bool MayWithdraw(string? authority) => authority is Direct || ProvenanceGatedChange && authority is Speaker;

    internal static IReadOnlyList<MemoryEvidence> ParseProvenance(string json)
    {
        using var document = JsonDocument.Parse(json);
        var evidence = new List<MemoryEvidence>();
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            var speakers = entry.TryGetProperty("speakers", out var list)
                ? list.EnumerateArray().Select(speaker => new MemorySpeaker(speaker.GetProperty("label").GetString()!,
                    speaker.GetProperty("owner").GetBoolean(), speaker.GetProperty("ambiguous").GetBoolean(),
                    speaker.TryGetProperty("hash", out var hash) && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null)).ToArray()
                : [];
            evidence.Add(new(entry.GetProperty("message").GetGuid(), entry.GetProperty("at").GetDateTime().ToUniversalTime(),
                entry.GetProperty("origin").GetString()!, entry.GetProperty("group").GetBoolean(),
                entry.GetProperty("voice").GetBoolean(), speakers,
                entry.TryGetProperty("toolsSucceeded", out var tools) ? tools.GetBoolean() : null,
                entry.TryGetProperty("harnessEvents", out var events) && events.GetBoolean(),
                entry.TryGetProperty("unlistedSpeakers", out var unlisted) && unlisted.GetBoolean()));
        }
        return evidence;
    }
}

internal sealed partial class MemoryEditQueue
{
    internal const int MaxLaterWithdrawals = 12;
    internal const int LaterWithdrawalChars = 500;
    internal const int MaxPageSources = 8;
    internal const int PageSourceChars = 400;
    internal const int MaxExcerptBytes = 12 * 1024;
    internal const int HumanExcerptChars = 2_000;
    internal const int AssistantExcerptChars = 1_000;

    internal sealed record LiveEvidence(string Authority, IReadOnlyList<MemoryEvidence> Evidence);

    // The class of each nomination's evidence as it is now: a message deleted or hidden by a rewind no longer counts
    // (design 6, E25). Deleted or rewound evidence never authorizes a change.
    internal async Task<IReadOnlyDictionary<Guid, LiveEvidence>> LoadEvidenceAsync(Guid owner, Guid agent,
        IReadOnlyCollection<Guid> requestIds, CancellationToken token)
    {
        var result = new Dictionary<Guid, LiveEvidence>();
        if (requestIds.Count == 0) return result;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT candidate.id, provenance.value::text, harness_memory_evidence_authority(provenance.value)
            FROM memory_write_candidates candidate
            CROSS JOIN LATERAL (SELECT harness_memory_evidence_provenance(@owner, candidate.evidence_message_ids) AS value) provenance
            WHERE candidate.id=ANY(@ids) AND candidate.owner_user_id=@owner AND candidate.agent_id=@agent
              AND candidate.action='nominate';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("ids", requestIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            result[reader.GetGuid(0)] = new(reader.GetString(2), MemoryAuthority.ParseProvenance(reader.GetString(1)));
        return result;
    }

    internal sealed record LaterWithdrawal(string Content, string EffectiveAt, string Outcome);

    // Tombstones (K8): the agent's curated explicit revise/forget requests and Dream updated/removed requests whose
    // effectiveAt is later than `after`, ranked by lexical match to the batch, then by recency.
    internal async Task<IReadOnlyList<LaterWithdrawal>> LaterWithdrawalsAsync(Guid owner, Guid agent, DateTime after,
        string query, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            WITH {QueryTermsSql}, withdrawals AS (
                SELECT stored.content,
                       CASE WHEN stored.origin='explicit' THEN stored.created_at ELSE stored.effective_at END AS effective_at,
                       COALESCE(stored.curation_outcome->>'status', 'applied') AS outcome
                FROM memory_write_candidates stored
                WHERE stored.owner_user_id=@owner AND stored.agent_id=@agent AND stored.status='curated'
                  AND ((stored.origin='explicit' AND stored.action IN ('revise','forget')
                        AND COALESCE(stored.curation_outcome->>'status', 'applied') IN ('applied','updated','removed'))
                    OR (stored.origin='dream' AND stored.curation_outcome->>'status' IN ('updated','removed')))
            )
            SELECT left(withdrawal.content, @chars), withdrawal.effective_at, withdrawal.outcome
            FROM withdrawals withdrawal
            CROSS JOIN LATERAL (SELECT lower(withdrawal.content) AS content OFFSET 0) lowered
            WHERE withdrawal.effective_at > @after
            ORDER BY (SELECT count(*) FROM query_terms term WHERE lowered.content LIKE ('%' || term.term || '%')) DESC,
                     withdrawal.effective_at DESC
            LIMIT @limit;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("after", after); command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("chars", LaterWithdrawalChars); command.Parameters.AddWithValue("limit", MaxLaterWithdrawals);
        var result = new List<LaterWithdrawal>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            result.Add(new(reader.GetString(0), MemoryCuratorWorker.CanonicalTimestamp(reader.GetDateTime(1)), reader.GetString(2)));
        return result;
    }

    internal sealed record PageSource(string Content, string EffectiveAt, string Origin, string Authority);
    // Sources: up to MaxPageSources ranked by lexical match; NewestSourceAt: the newest of all of the page's known sources,
    // null when none is known; KnownSince: set when the page predates outcome receipts, so sources before it are unknown.
    // NewerThan is the temporal page-delete gate (design K7): evidence newer than every known source, of a page with one.
    internal sealed record PageSources(IReadOnlyList<PageSource> Sources, DateTime? NewestSourceAt, DateTime? KnownSince)
    {
        internal bool NewerThan(DateTime effectiveAt) => NewestSourceAt is { } newest && effectiveAt > newest
            && (KnownSince is null || effectiveAt > KnownSince);
    }

    // The curated requests whose applied, updated or removed outcome named the page since it was created (design 7.2).
    // The newest source also counts what the page history still knows (30 days): the requests of every recorded write of
    // the page, and the time of each write no request made (consolidation merges, restores, unrecorded writers), whose
    // content may come from newer evidence than any listed source.
    internal async Task<PageSources> PageSourcesAsync(Guid owner, Guid agent, Guid pageId, string path, DateTime pageCreatedAt,
        string query, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            WITH {QueryTermsSql}, sources AS (
                SELECT stored.content, stored.origin,
                       CASE WHEN stored.origin='explicit' THEN stored.created_at ELSE stored.effective_at END AS effective_at,
                       CASE WHEN stored.origin='explicit' THEN 'explicit' ELSE COALESCE(stored.authority, 'unknown') END AS authority
                FROM memory_write_candidates stored
                WHERE stored.owner_user_id=@owner AND stored.agent_id=@agent AND stored.status='curated'
                  AND stored.updated_at >= @created_at
                  AND stored.curation_outcome->>'status' IN ('applied','updated','removed')
                  AND jsonb_typeof(stored.curation_outcome->'pagePaths')='array'
                  AND stored.curation_outcome->'pagePaths' @> jsonb_build_array(@path::text)
            )
            SELECT left(source.content, @chars), source.effective_at, source.origin, source.authority,
                   (SELECT max(effective_at) FROM sources)
            FROM sources source
            CROSS JOIN LATERAL (SELECT lower(source.content) AS content OFFSET 0) lowered
            ORDER BY (SELECT count(*) FROM query_terms term WHERE lowered.content LIKE ('%' || term.term || '%')) DESC,
                     source.effective_at DESC
            LIMIT @limit;
            SELECT min(receipt.updated_at) FROM memory_write_candidates receipt
            WHERE receipt.owner_user_id=@owner AND receipt.curation_outcome IS NOT NULL;
            SELECT GREATEST(
                (SELECT max(CASE WHEN written.origin='explicit' THEN written.created_at ELSE written.effective_at END)
                 FROM agent_memory_wiki_page_history version
                 JOIN memory_write_candidates written ON written.id=ANY(version.request_ids) AND written.owner_user_id=@owner
                 WHERE version.owner_user_id=@owner AND version.agent_id=@agent AND version.page_id=@page),
                (SELECT max(version.changed_at) FROM agent_memory_wiki_page_history version
                 WHERE version.owner_user_id=@owner AND version.agent_id=@agent AND version.page_id=@page
                   AND version.cause NOT IN ('curation', 'change_review', 'tidy')));
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("path", path); command.Parameters.AddWithValue("created_at", pageCreatedAt);
        command.Parameters.AddWithValue("page", pageId);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("chars", PageSourceChars); command.Parameters.AddWithValue("limit", MaxPageSources);
        var sources = new List<PageSource>();
        DateTime? newest = null;
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            sources.Add(new(reader.GetString(0), MemoryCuratorWorker.CanonicalTimestamp(reader.GetDateTime(1)),
                reader.GetString(2), reader.GetString(3)));
            newest ??= reader.GetDateTime(4);
        }
        await reader.NextResultAsync(token);
        await reader.ReadAsync(token);
        var receiptsSince = reader.IsDBNull(0) ? (DateTime?)null : reader.GetDateTime(0);
        await reader.NextResultAsync(token);
        await reader.ReadAsync(token);
        if (!reader.IsDBNull(0) && (newest is null || reader.GetDateTime(0) > newest)) newest = reader.GetDateTime(0);
        // Without any receipt every source is unknown; a page older than the first receipt has unknown older sources.
        DateTime? knownSince = receiptsSince is null ? DateTime.MaxValue : pageCreatedAt < receiptsSince ? receiptsSince : null;
        return new(sources, newest, knownSince);
    }

    internal sealed record EvidenceExcerpt(object Evidence, string Text);

    // Bounded excerpts of a nomination's live evidence for its change review: read now, never stored (design 6).
    internal async Task<IReadOnlyList<EvidenceExcerpt>> ExcerptsAsync(Guid owner, MemoryEditRequest request,
        CancellationToken token)
    {
        if (request.Evidence.Count == 0) return [];
        var ids = request.Evidence.Select(item => item.MessageId).ToArray();
        var texts = new Dictionary<Guid, string>();
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token))
        await using (var command = new NpgsqlCommand($"""
            SELECT message.id, message.content FROM messages message
            WHERE message.id=ANY(@ids) AND message.owner_user_id=@owner AND {TranscriptVisibility.MessageSql("message")};
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("ids", ids); command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                texts[reader.GetGuid(0)] = reader.GetString(1);
        }
        var excerpts = new List<EvidenceExcerpt>();
        var used = 0;
        // Human evidence first, then reports; each kind oldest first.
        foreach (var item in request.Evidence.OrderByDescending(item => item.Human).ThenBy(item => item.At))
        {
            if (!texts.TryGetValue(item.MessageId, out var message)) continue;
            var text = Excerpt(message, request.Content, item.Human ? HumanExcerptChars : AssistantExcerptChars);
            var bytes = Encoding.UTF8.GetByteCount(text);
            if (used + bytes > MaxExcerptBytes) continue;
            used += bytes;
            excerpts.Add(new(item.ModelFacing(), text));
        }
        return excerpts;
    }

    // The whole text up to `limit` characters; otherwise the window of `limit` characters (at word boundaries) sharing the
    // most words with the nomination, marked with the original length.
    internal static string Excerpt(string content, string nomination, int limit)
    {
        if (content.Length <= limit) return content;
        var wanted = Words(nomination).ToHashSet(StringComparer.Ordinal);
        var starts = new List<int> { 0 };
        for (var index = 1; index < content.Length; index++)
            if (char.IsWhiteSpace(content[index - 1]) && !char.IsWhiteSpace(content[index])) starts.Add(index);
        var best = 0; var bestScore = -1;
        foreach (var begin in starts.Where(start => start <= content.Length - limit).Append(content.Length - limit))
        {
            var score = Words(content.Substring(begin, limit)).Count(wanted.Contains);
            if (score > bestScore) { bestScore = score; best = begin; }
        }
        // Never split a surrogate pair at either end.
        if (best > 0 && char.IsLowSurrogate(content[best])) best++;
        var length = Math.Min(limit, content.Length - best);
        if (length > 0 && char.IsHighSurrogate(content[best + length - 1])) length--;
        return content.Substring(best, length) + $" …[excerpt of {content.Length} characters]";
    }

    private static IEnumerable<string> Words(string text)
    {
        var word = new StringBuilder();
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character)) { word.Append(char.ToLowerInvariant(character)); continue; }
            if (word.Length >= 3) yield return word.ToString();
            word.Clear();
        }
        if (word.Length >= 3) yield return word.ToString();
    }

    // Other pages of the agent holding any of the removed texts (whitespace-normalized, case-insensitive), at most four,
    // excluding pages already supplied (design 7.2 gate 4).
    internal async Task<IReadOnlyList<MemoryWikiStore.WikiPage>> PagesContainingAsync(Guid owner, Guid agent,
        IReadOnlyCollection<string> texts, IReadOnlyCollection<Guid> excluded, CancellationToken token)
    {
        if (texts.Count == 0) return [];
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT page.id FROM agent_memory_wiki_pages page
            CROSS JOIN LATERAL (SELECT lower(regexp_replace(page.markdown, '\s+', ' ', 'g')) AS body OFFSET 0) normalized
            WHERE page.owner_user_id=@owner AND page.agent_id=@agent AND NOT (page.id=ANY(@excluded))
              AND EXISTS (SELECT 1 FROM unnest(@texts) wanted(text) WHERE strpos(normalized.body, wanted.text) > 0)
            ORDER BY page.path COLLATE "C" LIMIT 4;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("excluded", excluded.ToArray());
        command.Parameters.AddWithValue("texts", texts.ToArray());
        var ids = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) ids.Add(reader.GetGuid(0));
        var store = new MemoryWikiStore(_connectionString);
        var pages = new List<MemoryWikiStore.WikiPage>();
        foreach (var id in ids)
            if (await store.GetByIdAsync(owner, agent, id, token) is { } page) pages.Add(page);
        return pages;
    }

    // At most 32 distinct lowercase terms of at least two characters, as SearchAsync uses.
    private const string QueryTermsSql = """
        query_terms AS (
            SELECT DISTINCT term
            FROM regexp_split_to_table(lower(@query), '[^[:alnum:]]+') AS term
            WHERE char_length(term) >= 2
            ORDER BY term
            LIMIT 32
        )
        """;
}
