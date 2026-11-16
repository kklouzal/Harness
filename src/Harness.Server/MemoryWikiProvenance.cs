using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

// Per-block Wiki provenance ("blame", docs/memory.md "Block provenance", round 38): for every unit of a page
// (MemoryWikiBlocks), the curated request that wrote it, that request's authority class, its subject and its effective time.
// Every Core page writer stores it with the body it describes (agent_memory_wiki_pages.block_provenance, schema 42): a unit
// whose identity (MemoryWikiBlocks.Key) the page already had keeps that unit's provenance, and a new or changed unit takes
// the writer's. Stored provenance is valid only for the exact body it names (its hash); a page without valid provenance
// (written before schema 42, or by a writer that recorded none) is resolved from its page history and the curated requests
// whose outcome named it, and whatever stays unresolved is `unknown`, which the change-review gates treat as
// person-established, with the page's newest known source time.
internal static class MemoryWikiProvenance
{
    internal const string Direct = MemoryAuthority.Direct;
    internal const string Speaker = MemoryAuthority.Speaker;
    internal const string Observed = MemoryAuthority.Observed;
    internal const string Reported = MemoryAuthority.Reported;
    internal const string Explicit = "explicit";
    internal const string Restore = "restore";
    internal const string Unknown = "unknown";
    internal const string OwnerSubject = "owner";

    // Schema 42 (round 38; 43 once round 34's 41/42 are renumbered at integration). Null: no provenance recorded yet.
    internal const string SchemaSql = """
        ALTER TABLE agent_memory_wiki_pages ADD COLUMN IF NOT EXISTS block_provenance jsonb;
        DO $provenance$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'agent_memory_wiki_pages'::regclass
                    AND conname = 'agent_memory_wiki_pages_block_provenance_check') THEN
                ALTER TABLE agent_memory_wiki_pages ADD CONSTRAINT agent_memory_wiki_pages_block_provenance_check
                    CHECK (block_provenance IS NULL OR jsonb_typeof(block_provenance) = 'object');
            END IF;
        END $provenance$;
        """;

    // Origin: a class above. Request: the curated request that wrote it (none for a restore or an unknown origin). Subject:
    // "owner" for direct, explicit and restore, the speaker's hash for speaker (null when the request had several), null
    // otherwise. Label: what the change review shows (a speaker's visible label), never an id or hash. At: effective time.
    internal sealed record BlockSource(string Origin, Guid? Request, string? Subject, string? Label, DateTime At);

    internal sealed record Entry(
        [property: JsonPropertyName("h")] string Hash,
        [property: JsonPropertyName("o")] string Origin,
        [property: JsonPropertyName("r")] Guid? Request,
        [property: JsonPropertyName("s")] string? Subject,
        [property: JsonPropertyName("l")] string? Label,
        [property: JsonPropertyName("t")] DateTime At)
    {
        internal BlockSource Source => new(Origin, Request, Subject, Label, At);
    }

    // What a page row stores: the body hash it describes and one entry per unit, in page order.
    internal sealed record Stored(
        [property: JsonPropertyName("md")] string Markdown,
        [property: JsonPropertyName("b")] IReadOnlyList<Entry> Blocks);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static string Serialize(Stored stored) => JsonSerializer.Serialize(stored, Json);

    // Person-established origins: only direct authority changes them (MemoryWikiProvenance.ChangeViolation).
    internal static bool PersonEstablished(string origin) => origin is not (Observed or Reported);

    // The stored provenance of `markdown`, or null when it is absent, unreadable or describes another body.
    internal static IReadOnlyList<BlockSource>? Read(string? json, string markdown)
    {
        if (json is null) return null;
        Stored? stored;
        try { stored = JsonSerializer.Deserialize<Stored>(json, Json); }
        catch (JsonException) { return null; }
        if (stored?.Blocks is null || stored.Markdown != MemoryWikiBlocks.HashOf(markdown)) return null;
        var units = MemoryWikiBlocks.Parse(markdown);
        if (units.Count != stored.Blocks.Count || units.Where((unit, index) => unit.Hash != stored.Blocks[index].Hash).Any()) return null;
        return stored.Blocks.Select(entry => entry.Source).ToArray();
    }

    // The provenance of a new body: each unit takes the first unused earlier unit with the same identity (in order), else
    // the writer's source.
    internal static Stored Carry(IEnumerable<(string Hash, BlockSource Source)> earlier, string markdown, BlockSource writer)
    {
        var pool = new Dictionary<string, Queue<BlockSource>>(StringComparer.Ordinal);
        foreach (var (hash, source) in earlier)
        {
            if (!pool.TryGetValue(hash, out var queue)) pool[hash] = queue = new();
            queue.Enqueue(source);
        }
        var entries = MemoryWikiBlocks.Parse(markdown).Select(unit =>
        {
            var source = pool.TryGetValue(unit.Hash, out var queue) && queue.Count > 0 ? queue.Dequeue() : writer;
            return new Entry(unit.Hash, source.Origin, source.Request, source.Subject, source.Label, source.At);
        }).ToArray();
        return new(MemoryWikiBlocks.HashOf(markdown), entries);
    }

    internal static IEnumerable<(string Hash, BlockSource Source)> Pairs(string markdown, IReadOnlyList<BlockSource> sources) =>
        MemoryWikiBlocks.Parse(markdown).Zip(sources, (unit, source) => (unit.Hash, source));

    // What a curated request writes as. A nomination's class is its live authority; a speaker's subject is the one speaker
    // its evidence names (several: no subject, so only direct authority changes the block).
    internal static BlockSource Writer(MemoryEditQueue.MemoryEditRequest request)
    {
        if (request.Action != MemoryEditAction.Nominate)
            return new(Explicit, request.Id, OwnerSubject, null, request.EffectiveAt);
        return FromAuthority(request.Id, request.Authority, request.Evidence, request.EffectiveAt);
    }

    private static BlockSource FromAuthority(Guid id, string? authority, IReadOnlyList<MemoryEvidence> evidence, DateTime at)
    {
        switch (authority)
        {
            case Direct: return new(Direct, id, OwnerSubject, null, at);
            case Speaker:
                var speakers = SpeakerHashes(evidence);
                var label = speakers.Count == 1
                    ? evidence.SelectMany(item => item.Speakers).First(speaker => speaker.Hash == speakers.First()).Label : null;
                return new(Speaker, id, speakers.Count == 1 ? speakers.First() : null, label, at);
            case Observed or Reported: return new(authority, id, null, null, at);
            default: return new(Unknown, id, null, null, at);
        }
    }

    // The non-owner speakers of a request's human group evidence, by hash.
    internal static IReadOnlySet<string> SpeakerHashes(IReadOnlyList<MemoryEvidence> evidence) => evidence
        .Where(item => item.Human && item.Group).SelectMany(item => item.Speakers)
        .Where(speaker => !speaker.Owner && speaker.Hash is not null).Select(speaker => speaker.Hash!)
        .ToHashSet(StringComparer.Ordinal);

    // The protection of a source: who may change it (ChangeViolation).
    private static (string Class, string? Subject) Protection(BlockSource source) => source.Origin switch
    {
        Direct or Explicit or Restore => ("owner", OwnerSubject),
        Speaker => (Speaker, source.Subject),
        Observed or Reported => (Observed, null),
        _ => (Unknown, null)
    };

    // Several requests writing one page in one batch: Core cannot tell which wrote which block, so a block keeps a single
    // class only when every writer has the same protection; otherwise it is unknown (person-established). Its time is the
    // newest writer's, which only makes the time gate stricter.
    internal static BlockSource Combine(IReadOnlyList<BlockSource> writers, DateTime fallbackAt)
    {
        if (writers.Count == 0) return new(Unknown, null, null, null, fallbackAt);
        var newest = writers.MaxBy(writer => writer.At)!;
        return writers.Select(Protection).Distinct().Count() == 1 ? newest : new(Unknown, null, null, null, newest.At);
    }

    // The writer of a batch's page: the requests whose outcome names it, else every request of the batch.
    internal static BlockSource BatchWriter(IReadOnlyList<MemoryEditQueue.MemoryEditRequest> requests,
        IReadOnlyList<WikiRequestOutcome>? outcomes, string path, DateTime now)
    {
        var named = (outcomes ?? []).Where(outcome => outcome.PagePaths.Contains(path, StringComparer.Ordinal))
            .Select(outcome => requests.FirstOrDefault(request => request.Id == outcome.RequestId)).OfType<MemoryEditQueue.MemoryEditRequest>().ToArray();
        return Combine((named.Length > 0 ? named : requests).Select(Writer).ToArray(), now);
    }

    // The change-review gate on replacing or deleting one block (round 38): the request's evidence must be newer than the
    // block's source; direct may then change any block, speaker only blocks that same speaker wrote, observed only blocks of
    // observed or reported origin, and reported nothing. Null when allowed, else the reason for the correction feedback.
    internal static string? ChangeViolation(MemoryEditQueue.MemoryEditRequest request, BlockSource block)
    {
        if (!(request.EffectiveAt > block.At))
            return $"its source ({Describe(block)}) is not older than this request's evidence ({Date(request.EffectiveAt)}); a statement established by newer evidence stands";
        return request.Authority switch
        {
            Direct => null,
            Speaker when SpeakerHashes(request.Evidence) is { Count: 1 } own && block.Origin == Speaker && block.Subject is { } subject && own.Contains(subject) => null,
            Speaker => $"it was written by {Describe(block)}, and speaker authority changes only what that same speaker established",
            Observed when !PersonEstablished(block.Origin) => null,
            Observed => $"it was established by {Describe(block)}, and observed authority changes only what an assistant report established",
            _ => $"authority {request.Authority} changes no existing knowledge"
        };
    }

    // The model-facing label of a block's provenance, e.g. "owner · 2026-11-15" (never an id or hash).
    internal static string Describe(BlockSource source) => (source.Origin switch
    {
        Direct or Explicit or Restore => "owner",
        Speaker => source.Label ?? "a group participant",
        Observed => "an assistant report",
        Reported => "a reported note",
        _ => "unknown"
    }) + " · " + Date(source.At);

    private static string Date(DateTime at) => at.ToUniversalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    internal sealed record PageProvenance(Guid PageId, string Markdown, IReadOnlyList<BlockSource> Blocks)
    {
        internal IEnumerable<(string Hash, BlockSource Source)> Pairs => MemoryWikiProvenance.Pairs(Markdown, Blocks);
    }

    // The provenance of each existing page's current body (stored, else resolved; see the class comment). Read in the
    // caller's transaction when it writes, so the body cannot move underneath.
    internal static async Task<IReadOnlyDictionary<Guid, PageProvenance>> LoadAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid owner, Guid agent, IReadOnlyCollection<Guid> pageIds, CancellationToken token)
    {
        var result = new Dictionary<Guid, PageProvenance>();
        if (pageIds.Count == 0) return result;
        var pages = new List<(Guid Id, string Path, string Markdown, string? Json, DateTime CreatedAt, DateTime UpdatedAt)>();
        await using (var command = new NpgsqlCommand("""
            SELECT id, path, markdown, block_provenance::text, created_at, updated_at FROM agent_memory_wiki_pages
            WHERE owner_user_id=@owner AND agent_id=@agent AND id=ANY(@ids);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("ids", pageIds.Distinct().ToArray());
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                pages.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetDateTime(4), reader.GetDateTime(5)));
        }
        var unresolved = new List<(Guid Id, string Path, string Markdown, string? Json, DateTime CreatedAt, DateTime UpdatedAt)>();
        foreach (var page in pages)
            if (Read(page.Json, page.Markdown) is { } stored) result[page.Id] = new(page.Id, page.Markdown, stored);
            else unresolved.Add(page);
        if (unresolved.Count > 0)
            foreach (var page in await ResolveAsync(connection, transaction, owner, agent, unresolved, token))
                result[page.PageId] = page;
        return result;
    }

    private sealed record HistoryRow(string Change, string? Markdown, string Cause, Guid[] Requests, DateTime ChangedAt);
    private sealed record SourceRequest(Guid Id, BlockSource Writer, string[] Paths, DateTime UpdatedAt, IReadOnlySet<string> Words);

    // Lowercase words of at least three letters or digits.
    internal static IReadOnlySet<string> Words(string text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var word = new System.Text.StringBuilder();
        foreach (var character in text + " ")
        {
            if (char.IsLetterOrDigit(character)) { word.Append(char.ToLowerInvariant(character)); continue; }
            if (word.Length >= 3) words.Add(word.ToString());
            word.Clear();
        }
        return words;
    }

    // The curated sources that state a block: at least MinMatchWords of its words, and at least half of them, occur in the
    // source's content. Several: one protection, else unknown, at the newest of their times.
    internal const int MinMatchWords = 3;
    private static BlockSource? Matched(string block, IReadOnlyList<SourceRequest> sources)
    {
        var words = Words(block);
        if (words.Count < MinMatchWords) return null;
        var matches = sources.Where(source => words.Count(source.Words.Contains) is var shared && shared >= MinMatchWords && shared * 2 >= words.Count)
            .Select(source => source.Writer).ToArray();
        return matches.Length == 0 ? null : Combine(matches, DateTime.MinValue);
    }

    // Backfill (best effort): the page history walked oldest first, each write's new units taking that write's source; for
    // units no recorded write explains, the curated sources whose content states the unit (Matched), else the page's curated
    // sources when they are complete and all of one protection, else unknown, at the newest known source time (the page's
    // update time when none is known).
    private static async Task<IReadOnlyList<PageProvenance>> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid agent, IReadOnlyList<(Guid Id, string Path, string Markdown, string? Json, DateTime CreatedAt, DateTime UpdatedAt)> pages,
        CancellationToken token)
    {
        var history = new Dictionary<Guid, List<HistoryRow>>();
        await using (var command = new NpgsqlCommand("""
            SELECT page_id, change, markdown, cause, request_ids, changed_at FROM agent_memory_wiki_page_history
            WHERE owner_user_id=@owner AND agent_id=@agent AND page_id=ANY(@pages) ORDER BY page_id, changed_at, id;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("pages", pages.Select(page => page.Id).ToArray());
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (!history.TryGetValue(reader.GetGuid(0), out var rows)) history[reader.GetGuid(0)] = rows = [];
                rows.Add(new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                    reader.GetFieldValue<Guid[]>(4), reader.GetDateTime(5)));
            }
        }
        var requests = new Dictionary<Guid, SourceRequest>();
        DateTime? receiptsSince;
        await using (var command = new NpgsqlCommand("""
            SELECT candidate.id, candidate.origin, candidate.authority,
                   CASE WHEN candidate.origin='explicit' THEN candidate.created_at ELSE candidate.effective_at END,
                   candidate.evidence_provenance::text,
                   ARRAY(SELECT jsonb_array_elements_text(CASE WHEN jsonb_typeof(candidate.curation_outcome->'pagePaths')='array'
                       THEN candidate.curation_outcome->'pagePaths' ELSE '[]'::jsonb END)),
                   candidate.updated_at, left(candidate.content, @chars)
            FROM memory_write_candidates candidate
            WHERE candidate.owner_user_id=@owner AND candidate.agent_id=@agent
              AND (candidate.id=ANY(@requests) OR candidate.status='curated'
                   AND candidate.curation_outcome->>'status' IN ('applied','updated','removed')
                   AND jsonb_typeof(candidate.curation_outcome->'pagePaths')='array'
                   AND candidate.curation_outcome->'pagePaths' ?| @paths);
            SELECT min(receipt.updated_at) FROM memory_write_candidates receipt
            WHERE receipt.owner_user_id=@owner AND receipt.curation_outcome IS NOT NULL;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("requests", history.Values.SelectMany(rows => rows).SelectMany(row => row.Requests).Distinct().ToArray());
            command.Parameters.AddWithValue("paths", pages.Select(page => page.Path).Distinct().ToArray());
            command.Parameters.AddWithValue("chars", 4000);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetGuid(0);
                var at = reader.GetDateTime(3);
                // A Dream row (a nomination, or an older remember) is its stored authority class (null: unknown).
                var writer = reader.GetString(1) == "explicit"
                    ? new BlockSource(Explicit, id, OwnerSubject, null, at)
                    : FromAuthority(id, reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(4) ? [] : MemoryAuthority.ParseProvenance(reader.GetString(4)), at);
                requests[id] = new(id, writer, reader.GetFieldValue<string[]>(5), reader.GetDateTime(6), Words(reader.GetString(7)));
            }
            await reader.NextResultAsync(token);
            await reader.ReadAsync(token);
            receiptsSince = reader.IsDBNull(0) ? null : reader.GetDateTime(0);
        }
        var resolved = new List<PageProvenance>();
        foreach (var page in pages)
        {
            var rows = history.GetValueOrDefault(page.Id) ?? [];
            var sources = requests.Values.Where(request => request.UpdatedAt >= page.CreatedAt && request.Paths.Contains(page.Path)).ToArray();
            var unrecorded = rows.Where(row => row.Cause is not ("curation" or "change_review" or "tidy")).ToArray();
            var newest = sources.Select(source => source.Writer.At)
                .Concat(rows.SelectMany(row => row.Requests).Select(id => requests.GetValueOrDefault(id)?.Writer.At).OfType<DateTime>())
                .Concat(unrecorded.Select(row => row.ChangedAt))
                .DefaultIfEmpty(page.UpdatedAt).Max();
            // Every source is known when receipts predate the page and no write came from outside curation.
            var complete = sources.Length > 0 && receiptsSince is { } since && page.CreatedAt >= since && unrecorded.Length == 0;
            var fallback = complete ? Combine(sources.Select(source => source.Writer).ToArray(), newest) is { Origin: not Unknown } uniform
                    ? uniform with { At = newest } : new BlockSource(Unknown, null, null, null, newest)
                : new BlockSource(Unknown, null, null, null, newest);
            // A stale stored record still names the sources of the units the body kept.
            var earlier = new List<(string Hash, BlockSource Source)>();
            if (page.Json is not null)
                try
                {
                    if (JsonSerializer.Deserialize<Stored>(page.Json, Json)?.Blocks is { } stale)
                        earlier.AddRange(stale.Select(entry => (entry.Hash, entry.Source)));
                }
                catch (JsonException) { }
            // A unit no recorded write explains takes the curated sources that state it (best effort: round 38's first GB10
            // replay refused a correct correction because every unit of a page took its newest source's time), else the
            // fallback. The marker (never stored) tells those units apart.
            var marker = fallback with { Request = Guid.NewGuid() };
            var walked = Walk(rows, page.Markdown, marker, row => row.Cause switch
            {
                "curation" or "change_review" when row.Requests.Select(id => requests.GetValueOrDefault(id)).OfType<SourceRequest>().ToArray() is { Length: > 0 } writers
                    => Combine((writers.Where(writer => writer.Paths.Contains(page.Path)).ToArray() is { Length: > 0 } named ? named : writers)
                        .Select(writer => writer.Writer).ToArray(), row.ChangedAt),
                "restore" => new BlockSource(Restore, null, OwnerSubject, null, row.ChangedAt),
                _ => new BlockSource(Unknown, null, null, null, row.ChangedAt)
            });
            var carried = Carry(earlier.Concat(walked), page.Markdown, marker);
            var units = MemoryWikiBlocks.Parse(page.Markdown);
            resolved.Add(new(page.Id, page.Markdown, carried.Blocks.Select((entry, index) => entry.Source != marker ? entry.Source
                : Matched(units[index].Text, sources) ?? fallback).ToArray()));
        }
        return resolved;
    }

    // Rows hold the version each write replaced (none for a creation); the version a write produced is the next row's, or
    // the current body after the last one, or nothing after a delete.
    private static IReadOnlyList<(string Hash, BlockSource Source)> Walk(IReadOnlyList<HistoryRow> rows, string current,
        BlockSource fallback, Func<HistoryRow, BlockSource> writerOf)
    {
        if (rows.Count == 0) return [];
        var first = rows[0].Change == "created" ? "" : rows[0].Markdown ?? "";
        IReadOnlyList<(string Hash, BlockSource Source)> state = MemoryWikiBlocks.Parse(first).Select(unit => (unit.Hash, fallback)).ToArray();
        for (var index = 0; index < rows.Count; index++)
        {
            var after = rows[index].Change == "deleted" ? "" : index + 1 < rows.Count ? rows[index + 1].Markdown ?? "" : current;
            var carried = Carry(state, after, writerOf(rows[index]));
            state = carried.Blocks.Select(entry => (entry.Hash, entry.Source)).ToArray();
        }
        return state;
    }
}
