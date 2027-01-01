using System.Text;
using Npgsql;

// Search in message text for the owner's own conversations (the rail's search box and the "Go to" palette). This is the
// account searching what it wrote and was told in the web app: it is not a model memory lookup and is offered to no agent, so
// the multi-user memory rule (docs/memory.md) does not apply to it. This search goes by words alone and reads no memory index;
// "Find related messages", which a person asks for after it, does (ConversationRelatedMessages).
//
// Index: GIN over to_tsvector('simple', left(content, 100000)) (messages_content_search_idx, schema version 21). The kind of index was
// chosen on 150,000 synthetic messages (average 1,554 characters, 253 MB of table) in the local test PostgreSQL, as the
// schema's owner, so without row-level security:
//   no index, ILIKE '%text%'      0.9-1.05 s per query (parallel sequential scan)
//   pg_trgm GIN                   index 239 MB (94 % of the table), built in 76 s; a rare substring 0.3 ms, but a
//                                 common short one falls back to the sequential scan (0.92 s)
//   full-text GIN ('simple')      index 53 MB (21 %), built in 46 s; a rare word 0.07 ms, two words 5 ms, a word that
//                                 77 % of all messages contain 77 ms; ts_headline for the 20 returned rows adds ~10 ms
// The serving role never got that index: below a row-level policy @@ is no index condition (MessageWordSearch). Whole
// searches as that role, with 20,000 / 200,000 synthetic messages of about 220 words:
//   a condition on messages       2.6 s / 29-35 s, whatever the word (every text of the owner parsed again)
//   harness_find_messages (used)  a rare word or a name 3-5 ms / 3 ms, a common word 31 / 209 ms, one letter 53 / 479 ms,
//                                 eight common words 38 / 304 ms, the costliest text found for 100 characters 0.3 / 3.4 s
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
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    // The indexed expression for a messages row under the given alias prefix ("" or "m."); the query must repeat it
    // exactly for the planner to use the index.
    internal static string IndexedVector(string prefix) => $"to_tsvector('simple', left({prefix}content, {MaximumIndexedCharacters}))";

    internal static readonly string SchemaSql = $"""
        CREATE INDEX IF NOT EXISTS messages_content_search_idx
            ON messages USING gin (({IndexedVector("")}));

        """;

    internal const string DownSql = "DROP INDEX IF EXISTS messages_content_search_idx;";

    internal sealed record Hit(
        Guid ConversationId, Guid AgentId, string AgentName, string Title, Guid? ProjectId,
        Guid MessageId, Guid? RunId, string Role, DateTime CreatedAt, string Snippet);

    /// <summary>
    /// What the user typed as a <see cref="MessageWordSearch"/>: each word (letters and digits; anything else separates) as the
    /// beginning of one, all required. The index's parser keeps a file name, path, host, address or version ("api.md",
    /// "10.0.3") as one lexeme, whose later words no word of their own finds, so a typed run of several words also matches as
    /// it was typed, read by that same parser. Null when the text holds no word.
    /// </summary>
    internal static string? Search(string text)
    {
        var search = new List<string>();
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
                    words.Add(MessageWordSearch.Beginning(word.ToString()));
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
            // The parser drops markup tags and entities whole, so a run holding one would match on what is left of it.
            if (words.Count <= 1 || run.AsSpan(0, end).IndexOfAny('<', ';') >= 0) search.AddRange(words);
            else search.Add(MessageWordSearch.Either(MessageWordSearch.Together(words), MessageWordSearch.Beginning(run[..end])));
        }
        return search.Count == 0 ? null : MessageWordSearch.All(search);
    }

    // A conversation that the rails list.
    internal static string ListedSql(string conversation) => $"""
        (NOT EXISTS (SELECT 1 FROM cron_jobs j WHERE j.conversation_id={conversation})
            AND NOT EXISTS (SELECT 1 FROM team_members t WHERE t.conversation_id={conversation}))
        """;

    // A message that may be found: no rewind hid it, also none to a step within its run. A branch's copy only when its
    // original is not found: deleted, rewound, or in a conversation the rails do not list.
    internal static string FindableSql(string message) => $"""
        {TranscriptVisibility.MessageSql(message)}
          AND ({message}.copied_from_id IS NULL OR NOT EXISTS (SELECT 1 FROM messages original
              WHERE original.id={message}.copied_from_id AND {TranscriptVisibility.MessageSql("original")} AND {ListedSql("original.conversation_id")}))
        """;

    // The newest matching messages first, their snippets only for the rows returned. Each hit names its run (null for
    // a message without one), which is the history position a page opens the conversation at (docs/api.md "History
    // windows"). The same conversations the rails list (no cron-job conversations, no subagent children), and nothing
    // a rewind hid: a message counts with the text it still has (DeliveredInput), as its index entry does not.
    internal static readonly string SearchSql = $"""
        WITH query AS MATERIALIZED (SELECT harness_message_query(@search) AS terms),
        found AS (
            SELECT m.id, m.conversation_id, m.run_id, m.role, m.created_at, {DeliveredInput.VisibleContentSql} AS content
            FROM harness_find_messages(ARRAY[@search], ARRAY(SELECT own.id FROM conversations own
                WHERE own.owner_user_id=@owner AND {ListedSql("own.id")}), {MessageWordSearch.MaximumMessages}) hit
            INNER JOIN messages m ON m.id=hit.message_id AND m.owner_user_id=@owner
            CROSS JOIN query
            WHERE {FindableSql("m")}
              AND (NOT EXISTS (SELECT 1 FROM runs rewound WHERE rewound.id=m.run_id AND rewound.visible_through_sequence IS NOT NULL)
                  OR to_tsvector('simple', left({DeliveredInput.VisibleContentSql}, {MaximumIndexedCharacters})) @@ query.terms)
            ORDER BY hit.created_at DESC, hit.message_id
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
            if (Search(text) is not { } search) return Results.Ok(Array.Empty<Hit>());
            var hits = new List<Hit>();
            await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, token);
            await using var command = new NpgsqlCommand(SearchSql, ownerDb.Connection) { CommandTimeout = (int)Budget.TotalSeconds };
            command.Parameters.AddWithValue("owner", identity.User.Id);
            command.Parameters.AddWithValue("search", search);
            command.Parameters.AddWithValue("limit", limit ?? 20);
            try
            {
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    hits.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetGuid(5), reader.IsDBNull(8) ? null : reader.GetGuid(8),
                        reader.GetString(6), reader.GetDateTime(7),
                        string.Join(' ', reader.GetString(9).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
            }
            catch (NpgsqlException exception) when (exception.InnerException is TimeoutException && !token.IsCancellationRequested)
            {
                return Results.Json(new { error = "The search in messages took too long. Try a longer or rarer word." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            return Results.Ok(hits);
        });
}
