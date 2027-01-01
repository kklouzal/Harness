using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Hybrid recall over the Wiki passage index and, optionally, transcript vectors (docs/memory.md#active-memory): a
/// cosine search and a PostgreSQL English full-text search per source, merged by reciprocal-rank fusion. Wiki passages
/// rank above transcripts; transcripts keep the small recency weight message recall always had. Every row is read in one
/// owner-scoped snapshot. Used by active memory and by memory_search.
/// </summary>
internal sealed class MemoryRecallSearch(string connectionString)
{
    // Reciprocal-rank fusion constant (Cormack et al.); each list contributes 1/(K + rank).
    internal const int FusionK = 60;
    internal const double WikiBoost = 1.5;
    // The former 0.02 recency weight relative to a top semantic score, on the fused scale (two lists at rank 1).
    internal const double RecencyWeight = 0.02 * 2.0 / (FusionK + 1);
    internal const int ListSize = 20;
    private const int TranscriptContentCharacters = 20_000;
    // Full-text indexing of a transcript message stops here (agent_memories.search_vector); a vector covers the rest.
    internal const int MaximumIndexedTranscriptCharacters = 20_000;

    /// <summary>
    /// What one search reads. <paramref name="LiteralWords"/> matches the words as written (PostgreSQL's <c>simple</c>
    /// configuration, computed per passage) instead of English full text: memory_search's query of only stop words, such as
    /// a person named Will or May, which English full text cannot match at all. Saved memories only, never transcripts.
    /// <paramref name="Query"/> is the query as memory_search reads it: its names are more terms of the text query
    /// (<see cref="RecallWords.NamesQuery"/>), and its words place a text without a vector (<see cref="PlaceWaiting"/>).
    /// </summary>
    internal sealed record Scope(bool Transcripts, Guid? ExcludeConversation, bool ExplicitRemembers, bool WholePageFallback,
        bool LiteralWords = false, RecallWords? Query = null);

    internal sealed record Result(IReadOnlyList<ActiveMemoryCandidate> Candidates, IReadOnlyList<double> VectorBackground);

    private sealed record Row(string Key, bool Wiki, Guid SourceId, string Title, string Header, string Content, DateTime Timestamp,
        double? Cosine, long? VectorRank, long? LexicalRank, bool LexicalMatch);

    private static string Configuration(bool literal) => literal ? "'simple'::regconfig" : "'english'::regconfig";

    // The passage's full-text vector: stored for English, computed once per passage (WikiSql's lateral) for literal words.
    private static string TextVector(bool literal) => literal ? "text_search.vector" : "p.search_vector";

    // current_passages is read three times, so PostgreSQL materializes it: it carries each passage's cosine distance, match
    // and rank (computed once, as before) rather than its vector and tsvector, which at 10,000 passages spilled about 16 MB
    // to disk and was read back twice. The literal configuration's
    // vector is computed once per passage (OFFSET 0 keeps it from being inlined into each use).
    internal static string WikiSql(bool literal) => $"""
        WITH q AS (SELECT CASE WHEN @tsquery = '' THEN NULL ELSE to_tsquery({Configuration(literal)}, @tsquery) END AS query),
        current_passages AS (
            SELECT p.page_id, p.ordinal, p.header, p.content, w.title, w.updated_at,
                   CASE WHEN @embedded AND p.embedding_fingerprint = @fingerprint AND p.embedding_dimensions = @dimensions
                       THEN p.embedding OPERATOR(public.<=>) @embedding::public.vector END AS distance,
                   COALESCE({TextVector(literal)} @@ q.query, FALSE) AS matched,
                   CASE WHEN {TextVector(literal)} @@ q.query THEN ts_rank_cd({TextVector(literal)}, q.query) END AS relevance
            FROM memory_wiki_passages p
            JOIN agent_memory_wiki_pages w ON w.id = p.page_id AND w.revision = p.page_revision
                AND w.owner_user_id = @owner AND w.agent_id = @agent
            CROSS JOIN q
            {(literal ? "CROSS JOIN LATERAL (SELECT to_tsvector('simple'::regconfig, p.header || E'\\n' || p.content) AS vector OFFSET 0) text_search" : "")}
            WHERE p.owner_user_id = @owner AND p.agent_id = @agent
              AND NOT EXISTS (SELECT 1 FROM agent_memory_recall_suppressions suppression
                  WHERE suppression.owner_user_id = @owner AND suppression.agent_id = @agent
                    AND suppression.memory_id = p.page_id)
        ), vec AS (
            SELECT page_id, ordinal, row_number() OVER (ORDER BY distance, page_id, ordinal) AS rank
            FROM (SELECT page_id, ordinal, distance FROM current_passages
                  WHERE distance IS NOT NULL
                  ORDER BY distance, page_id, ordinal LIMIT @k) nearest
        ), lex AS (
            -- A passage whose page/section header names the subject ranks first, as the page's topic always did.
            SELECT page_id, ordinal, row_number() OVER (ORDER BY topic DESC, relevance DESC, page_id, ordinal) AS rank
            FROM (SELECT c.page_id, c.ordinal, to_tsvector({Configuration(literal)}, c.header) @@ q.query AS topic, c.relevance
                  FROM current_passages c CROSS JOIN q
                  WHERE c.matched
                  ORDER BY topic DESC, c.relevance DESC, c.page_id, c.ordinal LIMIT @k) matched
        )
        SELECT 'w:' || c.page_id || ':' || c.ordinal, c.page_id, c.title, c.header, c.content, c.updated_at,
               1 - c.distance, vec.rank, lex.rank, c.matched
        FROM current_passages c
        LEFT JOIN vec ON vec.page_id = c.page_id AND vec.ordinal = c.ordinal
        LEFT JOIN lex ON lex.page_id = c.page_id AND lex.ordinal = c.ordinal
        WHERE vec.rank IS NOT NULL OR lex.rank IS NOT NULL;
        """;

    // memory_search only: a page whose passages are not yet built at its current revision is matched whole, lexically,
    // so an edit is never invisible while the indexer catches up; and explicit remembers still awaiting curation.
    internal static string FallbackSql(bool literal) => $"""
        WITH q AS (SELECT CASE WHEN @tsquery = '' THEN NULL ELSE to_tsquery({Configuration(literal)}, @tsquery) END AS query),
        pages AS (
            SELECT w.id, w.title, w.markdown, w.updated_at,
                   (to_tsvector({Configuration(literal)}, w.title || ' ' || w.path) @@ q.query)::integer * 1000000
                       + ts_rank_cd(to_tsvector({Configuration(literal)}, left(w.title || E'\n' || w.markdown, 200000)), q.query) AS relevance
            FROM agent_memory_wiki_pages w CROSS JOIN q
            WHERE @fallback AND q.query IS NOT NULL AND w.owner_user_id = @owner AND w.agent_id = @agent
              AND NOT EXISTS (SELECT 1 FROM memory_wiki_passages p WHERE p.page_id = w.id AND p.page_revision = w.revision)
              AND NOT EXISTS (SELECT 1 FROM agent_memory_recall_suppressions suppression
                  WHERE suppression.owner_user_id = @owner AND suppression.agent_id = @agent AND suppression.memory_id = w.id)
              AND to_tsvector({Configuration(literal)}, left(w.title || ' ' || w.path || E'\n' || w.markdown, 200000)) @@ q.query
        ), remembers AS (
            SELECT stored.id, stored.content, stored.updated_at,
                   ts_rank_cd(to_tsvector({Configuration(literal)}, stored.content), q.query) AS relevance
            FROM memory_write_candidates stored CROSS JOIN q
            WHERE @explicit AND q.query IS NOT NULL AND stored.owner_user_id = @owner AND stored.agent_id = @agent
              AND stored.origin = 'explicit' AND stored.action = 'remember'
              AND stored.status IN ('pending', 'processing', 'failed')
              AND NOT EXISTS (SELECT 1 FROM agent_memory_recall_suppressions suppression
                  WHERE suppression.owner_user_id = stored.owner_user_id AND suppression.agent_id = stored.agent_id
                    AND suppression.memory_id = stored.id)
              AND to_tsvector({Configuration(literal)}, stored.content) @@ q.query
        )
        SELECT 'p:' || id, id, title, 'Page: ' || title, markdown, updated_at, relevance FROM pages
        UNION ALL
        SELECT 'e:' || id, id, '', '', content, updated_at, relevance FROM remembers
        ORDER BY 7 DESC, 2
        LIMIT @k;
        """;

    internal static string TranscriptSql => $"""
        WITH q AS (SELECT CASE WHEN @tsquery = '' THEN NULL ELSE to_tsquery('english'::regconfig, @tsquery) END AS query),
        excluded AS MATERIALIZED (
            SELECT @current::uuid AS id WHERE @current::uuid IS NOT NULL
            UNION SELECT b.conversation_id FROM channel_bindings b WHERE b.owner_user_id = @owner AND b.multi_user
            UNION SELECT sc.conversation_id FROM channel_binding_subconversations sc
                JOIN channel_bindings b ON b.id = sc.binding_id AND b.owner_user_id = sc.owner_user_id
                WHERE sc.owner_user_id = @owner AND b.multi_user
            UNION SELECT task.conversation_id FROM team_members task WHERE task.owner_user_id = @owner
            -- Beats that were indexed before the index left them out (AgentHeartbeat.ConversationSql).
            UNION SELECT heartbeat.conversation_id FROM cron_jobs heartbeat WHERE heartbeat.owner_user_id = @owner AND heartbeat.kind = 'heartbeat'
        ), held AS MATERIALIZED (
            -- What a branch took over from its original is in its context already, like its own messages.
            SELECT copied_from_id AS id FROM messages WHERE conversation_id = @current AND copied_from_id IS NOT NULL
        ), eligible AS NOT MATERIALIZED (
            -- Inlined where it is used: each list checks only its nearest rows, in order, until it is full.
            SELECT am.memory_id, am.source_message_id, am.conversation_id, am.content, am.embedding,
                   am.embedding_provider_fingerprint, am.embedding_dimensions, am.index_version, am.search_vector,
                   m.created_at, c.title
            FROM agent_memories am
            JOIN messages m ON m.id = am.source_message_id AND m.owner_user_id = @owner
                AND m.conversation_id = am.conversation_id AND m.role IN ('user', 'assistant')
                AND {TranscriptVisibility.MessageSql("m")}
            JOIN conversations c ON c.id = m.conversation_id AND c.owner_user_id = @owner AND c.agent_id = @agent
            LEFT JOIN runs r ON r.id = m.run_id AND r.owner_user_id = @owner
            WHERE am.owner_user_id = @owner AND am.agent_id = @agent
              AND am.conversation_id NOT IN (SELECT id FROM excluded)
              AND am.source_message_id NOT IN (SELECT id FROM held)
              -- Other people's words: a run of a multi-user channel binding, whatever the binding is now.
              AND NOT COALESCE(r.multi_user_channel, FALSE)
              AND NOT EXISTS (SELECT 1 FROM memory_index_jobs job WHERE job.source_message_id = am.source_message_id)
              AND NOT EXISTS (SELECT 1 FROM agent_memory_recall_suppressions suppression
                  WHERE suppression.owner_user_id = am.owner_user_id AND suppression.agent_id = am.agent_id
                    AND suppression.memory_id IN (am.memory_id, am.source_message_id))
        ), nearest AS MATERIALIZED (
            -- Every current-profile vector of the agent, a long message by its best window, nearest first. Only the vectors
            -- are read here; the eligibility joins run below for the nearest rows alone:
            -- exact, and 145 ms instead of 370 ms at 20,000 messages. The excluded conversations (multi-user
            -- bindings, subagent children) are left out here already, as the old full scan did, so an agent whose history is
            -- mostly there neither scores those vectors nor checks those rows one by one.
            SELECT memory_id, max(cosine) AS cosine
            FROM (SELECT am.memory_id, 1 - (am.embedding OPERATOR(public.<=>) @embedding::public.vector) AS cosine
                  FROM agent_memories am
                  WHERE @embedded AND am.owner_user_id = @owner AND am.agent_id = @agent
                    AND am.embedding_provider_fingerprint = @fingerprint AND am.embedding_dimensions = @dimensions
                    AND am.index_version = @index_version AND am.conversation_id NOT IN (SELECT id FROM excluded)
                  UNION ALL
                  SELECT am.memory_id, 1 - (chunk.embedding OPERATOR(public.<=>) @embedding::public.vector)
                  FROM agent_memory_embedding_chunks chunk
                  JOIN agent_memories am ON am.source_message_id = chunk.source_message_id
                  WHERE @embedded AND am.owner_user_id = @owner AND am.agent_id = @agent
                    AND am.embedding_provider_fingerprint = @fingerprint AND am.embedding_dimensions = @dimensions
                    AND am.index_version = @index_version AND am.conversation_id NOT IN (SELECT id FROM excluded)) windows
            GROUP BY memory_id
            ORDER BY cosine DESC, memory_id
        ), vec AS (
            SELECT memory_id, cosine, row_number() OVER (ORDER BY cosine DESC, memory_id) AS rank
            FROM (SELECT n.memory_id, n.cosine FROM nearest n
                  WHERE EXISTS (SELECT 1 FROM eligible e WHERE e.memory_id = n.memory_id)
                  ORDER BY n.cosine DESC, n.memory_id LIMIT @k) listed
        ), matched AS MATERIALIZED (
            SELECT am.memory_id, ts_rank_cd(am.search_vector, q.query) AS relevance
            FROM agent_memories am CROSS JOIN q
            WHERE q.query IS NOT NULL AND am.owner_user_id = @owner AND am.agent_id = @agent AND am.search_vector @@ q.query
              AND am.conversation_id NOT IN (SELECT id FROM excluded)
            ORDER BY relevance DESC, am.memory_id
        ), lex AS (
            SELECT memory_id, row_number() OVER (ORDER BY relevance DESC, memory_id) AS rank
            FROM (SELECT x.memory_id, x.relevance FROM matched x
                  WHERE EXISTS (SELECT 1 FROM eligible e WHERE e.memory_id = x.memory_id)
                  ORDER BY x.relevance DESC, x.memory_id LIMIT @k) listed
        ), chosen AS (
            SELECT memory_id FROM vec UNION SELECT memory_id FROM lex
        )
        SELECT 't:' || e.memory_id, e.memory_id, e.title, '', left(e.content, {TranscriptContentCharacters}), e.created_at,
               CASE WHEN @embedded AND e.embedding_provider_fingerprint = @fingerprint AND e.embedding_dimensions = @dimensions
                       AND e.index_version = @index_version
                   THEN GREATEST(1 - (e.embedding OPERATOR(public.<=>) @embedding::public.vector),
                       COALESCE((SELECT max(1 - (chunk.embedding OPERATOR(public.<=>) @embedding::public.vector))
                           FROM agent_memory_embedding_chunks chunk WHERE chunk.source_message_id = e.source_message_id),
                           '-Infinity'::double precision)) END,
               vec.rank, lex.rank, COALESCE(e.search_vector @@ q.query, FALSE)
        FROM chosen JOIN eligible e ON e.memory_id = chosen.memory_id CROSS JOIN q
        LEFT JOIN vec ON vec.memory_id = e.memory_id
        LEFT JOIN lex ON lex.memory_id = e.memory_id;
        """;

    /// <summary>The fused candidates (best first, at most <paramref name="limit"/>) and the cosine background of the vector lists.</summary>
    internal async Task<Result> SearchAsync(Guid owner, Guid agent, IReadOnlyList<string> words, MemoryStore.QueryEmbedding? embedding,
        Scope scope, int limit, CancellationToken cancellationToken)
    {
        if (scope.LiteralWords && scope.Transcripts)
            throw new ArgumentException("Literal-word matching applies to saved memories only.", nameof(scope));
        var tsquery = string.Join(" | ", new[] { ActiveMemoryText.TsQuery(words), scope.Query?.NamesQuery ?? "" }.Where(terms => terms.Length > 0));
        var rows = new List<Row>();
        // One snapshot: curation replaces an explicit request with Wiki content atomically.
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken, System.Data.IsolationLevel.RepeatableRead);
        await using (var wiki = Command(WikiSql(scope.LiteralWords), ownerDb, owner, agent, tsquery, embedding))
            await ReadAsync(wiki, rows, wiki: true, cancellationToken);
        if (scope.WholePageFallback || scope.ExplicitRemembers)
        {
            await using var fallback = Command(FallbackSql(scope.LiteralWords), ownerDb, owner, agent, tsquery, embedding);
            fallback.Parameters.AddWithValue("fallback", scope.WholePageFallback);
            fallback.Parameters.AddWithValue("explicit", scope.ExplicitRemembers);
            await using var reader = await fallback.ExecuteReaderAsync(cancellationToken);
            long rank = 0;
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new(reader.GetString(0), true, reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetDateTime(5), null, null, ++rank, true));
        }
        if (scope.Transcripts)
        {
            await using var transcripts = Command(TranscriptSql, ownerDb, owner, agent, tsquery, embedding);
            transcripts.Parameters.Add("current", NpgsqlDbType.Uuid).Value = (object?)scope.ExcludeConversation ?? DBNull.Value;
            transcripts.Parameters.AddWithValue("index_version", AttachmentIndexProjection.Version);
            await ReadAsync(transcripts, rows, wiki: false, cancellationToken);
        }
        await ownerDb.CommitAsync(cancellationToken);
        if (embedding is not null && scope.Query is { } query) PlaceWaiting(rows, query);
        var now = DateTime.UtcNow;
        var fused = rows.Select(row => new ActiveMemoryCandidate(row.Key, row.Wiki, row.SourceId, row.Title, row.Header,
                row.Wiki ? row.Content : BestWindow(row.Content, words), row.Timestamp, row.Cosine, row.LexicalMatch,
                Fuse(row, now)))
            .OrderByDescending(candidate => candidate.Fused).ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
            .Take(limit).ToArray();
        var background = rows.Where(row => row.VectorRank is not null && row.Cosine is { } cosine && double.IsFinite(cosine))
            .Select(row => row.Cosine!.Value).OrderDescending().Take(ListSize).ToArray();
        return new(fused, background);
    }

    // A saved text whose vector is still made (a new or edited page, a request that waits for curation) is missing in the
    // list by meaning because its place there is unknown, not because it is far off. So its place by words stands for
    // both, counted among all saved texts found: behind each that has more of the query's words, or as many and a vector
    // or a better place in its list of words. A long page counts by its best part, as a passage is one. The text that was
    // asked for comes first this way, and one that only shares a common word stays behind those that share more. Outside
    // the first ListSize it keeps the points of its one list, as all do when no vector is missing or none was asked for.
    // Chosen with the questions of tests/fixtures/memory-search-recall.json.
    private static void PlaceWaiting(List<Row> rows, RecallWords query)
    {
        static bool Waits(Row row) => row.Wiki && row.Cosine is null;
        if (!rows.Any(Waits)) return;
        var found = rows.Select(row => (Row: row, Waits: Waits(row),
            Share: query.Share(row.Header + "\n" + query.Cut(row.Content, WikiPassages.TargetLength).Text))).ToArray();
        for (var index = 0; index < found.Length; index++)
        {
            var (row, waits, share) = found[index];
            if (!waits) continue;
            var place = found.Count(other => other.Share > share
                || other.Share == share && (!other.Waits || other.Row.LexicalRank <= row.LexicalRank));
            if (place <= ListSize) rows[index] = row with { VectorRank = place, LexicalRank = place };
        }
    }

    private static double Fuse(Row row, DateTime now)
    {
        var score = (row.VectorRank is { } vector ? 1.0 / (FusionK + vector) : 0) + (row.LexicalRank is { } lexical ? 1.0 / (FusionK + lexical) : 0);
        if (row.Wiki) return score * WikiBoost;
        var age = Math.Max(0, (now - row.Timestamp.ToUniversalTime()).TotalSeconds);
        return score + RecencyWeight * Math.Exp(-age / (365.0 * 86400.0));
    }

    private static NpgsqlCommand Command(string sql, OwnerTransaction ownerDb, Guid owner, Guid agent, string tsquery, MemoryStore.QueryEmbedding? embedding)
    {
        var command = new NpgsqlCommand(sql, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("tsquery", tsquery);
        command.Parameters.AddWithValue("k", ListSize);
        command.Parameters.AddWithValue("embedded", embedding is not null);
        command.Parameters.Add("embedding", NpgsqlDbType.Text).Value = embedding is null ? DBNull.Value : MemoryStore.ToVectorLiteral(embedding.Vector);
        command.Parameters.Add("fingerprint", NpgsqlDbType.Bytea).Value = (object?)embedding?.Fingerprint ?? DBNull.Value;
        command.Parameters.AddWithValue("dimensions", embedding?.Dimensions ?? 0);
        return command;
    }

    private static async Task ReadAsync(NpgsqlCommand command, List<Row> rows, bool wiki, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            double? cosine = reader.IsDBNull(6) ? null : reader.GetDouble(6);
            if (cosine is { } value) MemorySemanticScore.RequireFinite(value, reader.GetGuid(1), wiki ? "wiki passage" : "message");
            rows.Add(new(reader.GetString(0), wiki, reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetDateTime(5), cosine, reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.GetBoolean(9)));
        }
    }

    /// <summary>A Wiki page or an explicit request as memory_search shows it.</summary>
    /// <param name="Cosine">Of its best passage; null when it was found by words alone.</param>
    /// <param name="Text">The passages it was found by, whole.</param>
    /// <param name="Bodies">The same passages as <see cref="NormalizeBody"/> compares them, without their headers.</param>
    internal sealed record PageHit(Guid Id, DateTime Updated, string Snippet, double? Cosine, string Text, IReadOnlyList<string> Bodies);

    // A long header leaves room for the passage under it.
    private const int MaximumShownHeader = 200;

    /// <summary>
    /// memory_search's pages from fused candidates: each Wiki page (or explicit request) once, by its memory id, in the
    /// order of its best passage. The snippet is that passage under its header (page title and section), a long one by the
    /// part with the query's words, and, when it was matched before the results were full, the page's second-best one. An
    /// exact duplicate body is left out (separate identities stay stored).
    /// </summary>
    internal static List<PageHit> ToolResults(IReadOnlyList<ActiveMemoryCandidate> candidates, int limit,
        RecallWords words, ISet<string> seenContent)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MemoryTools.MaxLimit);
        var results = new List<PageHit>(limit);
        var pages = new Dictionary<Guid, (int Index, string Header, bool Complete)>();
        foreach (var candidate in candidates)
        {
            if (results.Count == limit) break;
            var known = pages.TryGetValue(candidate.SourceId, out var page);
            var body = NormalizeBody(candidate.Content);
            if (page.Complete || !seenContent.Add(body)) continue;
            var header = candidate.Header.Length == 0 ? "" : TextBounds.Ellipsize(candidate.Header, MaximumShownHeader) + "\n";
            var text = header + candidate.Content;
            if (!known)
            {
                pages[candidate.SourceId] = (results.Count, candidate.Header, false);
                results.Add(new(candidate.SourceId, candidate.Timestamp, header + Shown(header.Length), candidate.Cosine, text, [body]));
                continue;
            }
            pages[candidate.SourceId] = page with { Complete = true };
            var first = results[page.Index];
            results[page.Index] = first with
            {
                Snippet = first.Snippet + (candidate.Header == page.Header ? "\n…\n" + Shown(0) : "\n\n" + header + Shown(header.Length)),
                Cosine = candidate.Cosine is { } cosine ? Math.Max(cosine, first.Cosine ?? cosine) : first.Cosine,
                Text = first.Text + "\n" + text,
                Bodies = [.. first.Bodies, body]
            };

            string Shown(int taken) => words.Cut(candidate.Content, MemoryTools.MaxSnippetLength - taken).Text;
        }
        return results;
    }

    internal static string NormalizeBody(string content) =>
        string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>A long transcript message is represented by its ~600-character window that shares the most query words.</summary>
    internal static string BestWindow(string content, IReadOnlyList<string> words)
    {
        if (content.Length <= WikiPassages.TargetLength) return content;
        var query = words.ToHashSet(StringComparer.Ordinal);
        string? best = null;
        var bestScore = -1;
        foreach (var window in WikiPassages.Cut(content, WikiPassages.TargetLength))
        {
            var score = ActiveMemoryText.ContentWords(window).Count(query.Contains);
            if (score > bestScore) (best, bestScore) = (window, score);
        }
        return best ?? TextBounds.Truncate(content, WikiPassages.TargetLength);
    }
}
