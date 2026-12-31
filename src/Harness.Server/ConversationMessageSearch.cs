using System.Text;
using Npgsql;

// Search in message text for the owner's own conversations (the rail's search box and the "Go to" palette). This is the
// account searching what it wrote and was told in the web app: it is not a model memory lookup, reads no memory index
// and is offered to no agent, so the multi-user memory rule (docs/memory.md) does not apply to it.
//
// Index: GIN over to_tsvector('simple', left(content, 100000)) (messages_content_search_idx, schema version 21). Measured on 150,000
// synthetic messages (average 1,554 characters, 253 MB of table) in the local test PostgreSQL:
//   no index, ILIKE '%text%'      0.9-1.05 s per query (parallel sequential scan)
//   pg_trgm GIN                   index 239 MB (94 % of the table), built in 76 s; a rare substring 0.3 ms, but a
//                                 common short one falls back to the sequential scan (0.92 s)
//   full-text GIN ('simple')      index 53 MB (21 %), built in 46 s; a rare word 0.07 ms, two words 5 ms, a word that
//                                 77 % of all messages contain 77 ms; ts_headline for the 20 returned rows adds ~10 ms
// So words (with a prefix match on each, which is how people type a search) rather than arbitrary substrings.
// 'simple' keeps every word as written (no language stemming or stop words): messages mix languages, code and names.
//
// Only a message's first MaximumIndexedCharacters are indexed and searched. A tsvector holds at most 1,048,575 bytes of
// words and positions and PostgreSQL refuses to build a larger one, while a message may hold 1 MiB: unbounded, a 900 KB
// message of distinct short tokens (a pasted log, table or dump) needs 1.46 MB, so the index build of the migration
// would fail on such a row and so would every later insert of one. The worst text found for the bound (address-like
// tokens, which the parser also splits into host and path) needs 0.37 MB for 100,000 characters.
internal static class ConversationMessageSearch
{
    internal const int MaxQueryLength = 100;
    internal const int MaxResults = 50;
    internal const int MaxTerms = 8;
    internal const int MaximumIndexedCharacters = 100_000;

    // The indexed expression for a messages row under the given alias prefix ("" or "m."); the query must repeat it
    // exactly for the planner to use the index.
    private static string IndexedVector(string prefix) => $"to_tsvector('simple', left({prefix}content, {MaximumIndexedCharacters}))";

    internal static readonly string SchemaSql = $"""
        CREATE INDEX IF NOT EXISTS messages_content_search_idx
            ON messages USING gin (({IndexedVector("")}));

        """;

    internal const string DownSql = "DROP INDEX IF EXISTS messages_content_search_idx;";

    internal sealed record Hit(
        Guid ConversationId, Guid AgentId, string AgentName, string Title, Guid? ProjectId,
        Guid MessageId, Guid? RunId, string Role, DateTime CreatedAt, string Snippet);

    /// <summary>
    /// The to_tsquery('simple') text for what the user typed: each word (letters and digits; anything else separates)
    /// as a quoted prefix term, all required. The index's parser keeps a file name, path, host, address or version
    /// ("api.md", "10.0.3") as one lexeme, whose later words no term of their own finds, so a typed run of several words
    /// also matches as it was typed, read by that same parser. Null when the text holds no word. A word is letters and
    /// digits only and a run is quoted, so nothing the user types is tsquery syntax.
    /// </summary>
    internal static string? PrefixQuery(string text)
    {
        var terms = new List<string>();
        var count = 0;
        foreach (var run in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var words = new List<string>();
            var word = new StringBuilder();
            var (position, end) = (0, 0);
            void Flush()
            {
                if (word.Length > 0 && count < MaxTerms)
                {
                    words.Add(Term(word.ToString()));
                    count++;
                }
                word.Clear();
            }
            foreach (var rune in run.EnumerateRunes())
            {
                position += rune.Utf16SequenceLength;
                if (Rune.IsLetterOrDigit(rune))
                {
                    word.Append(rune.ToString());
                    end = position;
                }
                else Flush();
            }
            Flush();
            if (words.Count == 0) continue;
            var all = string.Join(" & ", words);
            // The parser drops markup tags and entities whole, so a run holding one would match on what is left of it.
            terms.Add(words.Count == 1 || run.AsSpan(0, end).IndexOfAny('<', ';') >= 0 ? all : $"({all} | {Term(run[..end])})");
        }
        return terms.Count == 0 ? null : string.Join(" & ", terms);

        static string Term(string value) => $"'{value.ToLowerInvariant()
            .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal)}':*";
    }

    // Whether the search lists the messages row: in a conversation that the rails list, and not hidden by a rewind.
    private static string ListedSql(string message) => $"""
        ({message}.transcript_hidden_by IS NULL
            AND NOT EXISTS (SELECT 1 FROM runs r WHERE r.id={message}.run_id AND r.transcript_hidden_by IS NOT NULL)
            AND NOT EXISTS (SELECT 1 FROM cron_jobs j WHERE j.conversation_id={message}.conversation_id)
            AND NOT EXISTS (SELECT 1 FROM team_members t WHERE t.conversation_id={message}.conversation_id))
        """;

    internal static void MapConversationMessageSearch(this WebApplication app) =>
        app.MapGet("/api/conversations/message-search", async (
            string? q, int? limit, IConfiguration configuration, CurrentIdentity identity, CancellationToken token) =>
        {
            var text = q?.Trim() ?? string.Empty;
            if (text.Length is 0 or > MaxQueryLength || !TextBounds.IsPersistable(text))
                return Results.BadRequest(new { error = $"q must contain 1 to {MaxQueryLength} characters." });
            if (limit is < 1 or > MaxResults)
                return Results.BadRequest(new { error = $"limit must be between 1 and {MaxResults}." });
            // Punctuation only: nothing to look for, which is an empty result rather than an error.
            if (PrefixQuery(text) is not { } query) return Results.Ok(Array.Empty<Hit>());
            // The newest matching messages first (found through the index, then ordered), their snippets only for the
            // rows returned. Each hit names its run (null for a message without one), which is the history position
            // a page opens the conversation at (docs/api.md "History windows"). The same conversations the rails list (no cron-job conversations, no subagent children),
            // nothing a rewind hid, and a branch's copy only when its original is not found.
            var sql = $"""
                WITH query AS (SELECT to_tsquery('simple', @query) AS terms),
                found AS (
                    SELECT m.id, m.conversation_id, m.run_id, m.role, m.created_at, m.content
                    FROM messages m, query
                    WHERE m.owner_user_id=@owner
                      AND {IndexedVector("m.")} @@ query.terms
                      AND {ListedSql("m")}
                      AND (m.copied_from_id IS NULL OR NOT EXISTS (SELECT 1 FROM messages original
                          WHERE original.id=m.copied_from_id AND {ListedSql("original")}))
                    ORDER BY m.created_at DESC, m.id
                    LIMIT @limit)
                -- A match only in what reached the agent later in the turn names that message (DeliveredMessages).
                SELECT c.id, c.agent_id, a.name, c.title, cc.project_id,
                       COALESCE((SELECT part.id FROM conversation_input_appends part WHERE part.message_id=found.id
                           AND to_tsvector('simple', substring(found.content FROM part.start_offset + 1 FOR part.end_offset - part.start_offset)) @@ query.terms
                           AND NOT to_tsvector('simple', {DeliveredMessages.OpeningContentSql("found")}) @@ query.terms
                           ORDER BY part.start_offset LIMIT 1), found.id), found.role, found.created_at, found.run_id,
                       ts_headline('simple', left(found.content, 20000), query.terms,
                           'MaxWords=24, MinWords=8, MaxFragments=1, StartSel="", StopSel=""')
                FROM found
                CROSS JOIN query
                INNER JOIN conversations c ON c.id=found.conversation_id AND c.owner_user_id=@owner
                INNER JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
                LEFT JOIN coding_conversations cc ON cc.conversation_id=c.id
                ORDER BY found.created_at DESC, found.id;
                """;
            var hits = new List<Hit>();
            await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, token);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", identity.User.Id);
            command.Parameters.AddWithValue("query", query);
            command.Parameters.AddWithValue("limit", limit ?? 20);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                hits.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetGuid(5), reader.IsDBNull(8) ? null : reader.GetGuid(8),
                    reader.GetString(6), reader.GetDateTime(7),
                    string.Join(' ', reader.GetString(9).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
            return Results.Ok(hits);
        });
}
