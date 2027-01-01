using System.Diagnostics;
using System.Text;
using Npgsql;

/// <summary>
/// "Find related messages" below the results of the search box (<see cref="ConversationMessageSearch"/>), which wants every word:
/// the messages with any of the words, a rare word before a common one, and those nearest in meaning, merged by rank. Only on
/// request, never while somebody types: the typed text goes to the embedding provider, which has the messages already. Without
/// a provider the words alone answer. It is the account searching its own messages, so both lists keep to what the search box
/// finds: conversations the rails list, and nothing that a rewind hid.
/// </summary>
internal static class ConversationRelatedMessages
{
    internal const int MaximumRows = 8;
    internal const int MaximumPerConversation = 2;
    private const int Candidates = 40;
    private const int SnippetCharacters = 200;
    // For each statement.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    private sealed record Found(ConversationMessageSearch.Hit Hit, string Content, bool Shown, Guid[] Parts, int[] PartStarts);

    // Also without what a rewind to a step within a run took back: the index keeps its rows.
    private static readonly string VisibleSql = $"{ConversationMessageSearch.FindableSql("m")} AND {TranscriptVisibility.MessageSql("m")}";

    internal static readonly string WordsSql = $"""
        WITH {MemoryStore.WordRankingSql($"own.owner_user_id=@owner AND {ConversationMessageSearch.ListedSql("own.id")}")}
        SELECT m.id, ARRAY(SELECT found.messages::integer FROM found ORDER BY found.position)
        FROM ranked JOIN messages m ON m.id=ranked.message_id AND m.owner_user_id=@owner
        WHERE {VisibleSql}
        ORDER BY ranked.every_word DESC, ranked.weight DESC, ranked.created_at DESC, ranked.message_id
        LIMIT @candidates;
        """;

    // Every vector of the account's listed conversations, a long message by its best part, from the vectors alone; the other
    // conditions then run for the nearest only, in this order, until enough are found (MemoryStore.SearchSql).
    internal static readonly string MeaningSql = $"""
        WITH listed AS MATERIALIZED (
            SELECT own.id FROM conversations own WHERE own.owner_user_id=@owner AND {ConversationMessageSearch.ListedSql("own.id")}
        ), nearest AS MATERIALIZED (
            SELECT part.source_message_id, part.created_at, max(part.cosine) AS cosine
            FROM (SELECT am.source_message_id, am.created_at, 1 - (am.embedding OPERATOR(public.<=>) @embedding::public.vector) AS cosine
                  FROM agent_memories am
                  WHERE am.owner_user_id=@owner AND am.embedding_provider_fingerprint=@fingerprint AND am.embedding_dimensions=@dimensions
                    AND am.index_version=@index_version AND am.conversation_id IN (SELECT id FROM listed)
                  UNION ALL
                  SELECT am.source_message_id, am.created_at, 1 - (chunk.embedding OPERATOR(public.<=>) @embedding::public.vector)
                  FROM agent_memory_embedding_chunks chunk
                  JOIN agent_memories am ON am.source_message_id=chunk.source_message_id
                  WHERE am.owner_user_id=@owner AND am.embedding_provider_fingerprint=@fingerprint AND am.embedding_dimensions=@dimensions
                    AND am.index_version=@index_version AND am.conversation_id IN (SELECT id FROM listed)) part
            GROUP BY part.source_message_id, part.created_at
            ORDER BY cosine DESC, part.created_at DESC, part.source_message_id
        )
        SELECT n.source_message_id FROM nearest n
        WHERE EXISTS (SELECT 1 FROM messages m WHERE m.id=n.source_message_id AND m.owner_user_id=@owner AND {VisibleSql})
          -- Its text changed since.
          AND NOT EXISTS (SELECT 1 FROM memory_index_jobs job WHERE job.source_message_id=n.source_message_id)
        ORDER BY n.cosine DESC, n.created_at DESC, n.source_message_id
        LIMIT @candidates;
        """;

    // @shown are the hits already on the page: a message, or a part that reached the agent later in its turn (DeliveredMessages).
    private static readonly string RowsSql = $"""
        SELECT c.id, c.agent_id, a.name, c.title, cc.project_id, m.id, m.run_id, m.role, m.created_at,
               left({DeliveredInput.VisibleContentSql}, {ConversationMessageSearch.MaximumIndexedCharacters}),
               m.id=ANY(@shown) OR EXISTS (SELECT 1 FROM conversation_input_appends part WHERE part.message_id=m.id AND part.id=ANY(@shown)),
               ARRAY(SELECT part.id FROM conversation_input_appends part WHERE part.message_id=m.id ORDER BY part.start_offset),
               ARRAY(SELECT part.start_offset FROM conversation_input_appends part WHERE part.message_id=m.id ORDER BY part.start_offset)
        FROM messages m
        JOIN conversations c ON c.id=m.conversation_id AND c.owner_user_id=@owner
        JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=@owner
        LEFT JOIN coding_conversations cc ON cc.conversation_id=c.id
        WHERE m.owner_user_id=@owner AND m.id IN (SELECT unnest(@ids) UNION SELECT unnest(@shown)
            UNION SELECT part.message_id FROM conversation_input_appends part WHERE part.id=ANY(@shown));
        """;

    internal static void MapConversationRelatedMessages(this WebApplication app) =>
        app.MapGet("/api/conversations/message-search/related", async (
            string? q, Guid[]? shown, MemoryStore memory, IConfiguration configuration, CurrentIdentity identity,
            ILogger<MemoryStore> logger, CancellationToken token) =>
        {
            var text = q?.Trim() ?? string.Empty;
            if (text.Length is 0 or > ConversationMessageSearch.MaxQueryLength || !TextBounds.IsPersistable(text))
                return Results.BadRequest(new { error = $"q must contain 1 to {ConversationMessageSearch.MaxQueryLength} characters." });
            shown ??= [];
            if (shown.Length > ConversationMessageSearch.MaxResults)
                return Results.BadRequest(new { error = $"shown may name at most {ConversationMessageSearch.MaxResults} messages." });
            // Punctuation only: nothing to look for.
            if (!text.EnumerateRunes().Any(Rune.IsLetterOrDigit)) return Results.Ok(Array.Empty<ConversationMessageSearch.Hit>());
            var started = Stopwatch.GetTimestamp();
            var hits = await FindAsync(text, shown, memory, configuration.GetConnectionString("Postgres")!, identity.User.Id, logger, token);
            if (hits is null)
                return Results.Json(new { error = "The search for related messages took too long. Try again, or use fewer words." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Related messages: {Rows} shown, {Milliseconds} ms", hits.Count,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Results.Ok(hits);
        });

    // Null when neither list, or not the messages themselves, could be read in time.
    private static async Task<IReadOnlyList<ConversationMessageSearch.Hit>?> FindAsync(string text, Guid[] shown, MemoryStore memory,
        string connectionString, Guid owner, ILogger logger, CancellationToken token)
    {
        var words = RecallWords.Parse(text);
        var embedding = await memory.TryEmbedSearchAsync(owner, text, logger, token);
        // What is on the page already takes no place from what is not.
        var candidates = Candidates + shown.Length;
        int[]? counts = null;
        var byWords = words.Terms.Count == 0 ? [] : await ReadAsync(WordsSql, command =>
        {
            command.Parameters.AddWithValue("searches", MemoryStore.WordSearches(words));
            command.Parameters.AddWithValue("candidates", candidates);
        }, reader =>
        {
            counts ??= reader.GetFieldValue<int[]>(1);
            return reader.GetGuid(0);
        });
        var byMeaning = embedding is null ? null : await ReadAsync(MeaningSql, command =>
        {
            command.Parameters.AddWithValue("embedding", MemoryStore.ToVectorLiteral(embedding.Vector));
            command.Parameters.AddWithValue("fingerprint", embedding.Fingerprint);
            command.Parameters.AddWithValue("dimensions", embedding.Dimensions);
            command.Parameters.AddWithValue("index_version", AttachmentIndexProjection.Version);
            command.Parameters.AddWithValue("candidates", candidates);
        }, reader => reader.GetGuid(0));
        if (byWords is null && byMeaning is null) return null;
        if (counts is not null) words = words.Weighted(counts[..words.Terms.Count], MemoryStore.WordHits);

        Guid[] ids = [.. (byWords ?? []).Union(byMeaning ?? [])];
        if (ids.Length == 0) return [];
        var rows = await ReadAsync(RowsSql, command =>
        {
            command.Parameters.AddWithValue("ids", ids);
            command.Parameters.AddWithValue("shown", shown);
        }, Row);
        if (rows is null) return null;
        var messages = rows.ToDictionary(row => row.Hit.MessageId);
        // The index finds candidates; the words themselves decide, in the text that is still visible.
        var ordered = (byWords ?? []).Where(messages.ContainsKey).Select(id => (Id: id, Share: words.Share(messages[id].Content)))
            .Where(candidate => candidate.Share > 0).OrderByDescending(candidate => candidate.Share)
            .ThenByDescending(candidate => messages[candidate.Id].Hit.CreatedAt).ThenBy(candidate => candidate.Id).Select(candidate => candidate.Id);
        var scores = new Dictionary<Guid, double>();
        foreach (var list in new[] { ordered, byMeaning ?? [] })
        {
            var rank = 0;
            foreach (var id in list.Where(id => messages.TryGetValue(id, out var row) && !row.Shown))
                scores[id] = scores.GetValueOrDefault(id) + 1.0 / (MemoryRecallSearch.FusionK + ++rank);
        }

        var hits = new List<ConversationMessageSearch.Hit>(MaximumRows);
        var texts = rows.Where(row => row.Shown).Select(row => MemoryRecallSearch.NormalizeBody(row.Content)).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, _) in scores.OrderByDescending(score => score.Value).ThenByDescending(score => messages[score.Key].Hit.CreatedAt).ThenBy(score => score.Key))
        {
            var row = messages[id];
            if (string.IsNullOrWhiteSpace(row.Content) || !texts.Add(MemoryRecallSearch.NormalizeBody(row.Content))
                || hits.Count(hit => hit.ConversationId == row.Hit.ConversationId) == MaximumPerConversation) continue;
            hits.Add(Shown(row, words));
            if (hits.Count == MaximumRows) break;
        }
        return hits;

        static Found Row(NpgsqlDataReader reader) => new(
            new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.GetString(7), reader.GetDateTime(8), ""),
            reader.GetString(9), reader.GetBoolean(10), reader.GetFieldValue<Guid[]>(11), reader.GetFieldValue<int[]>(12));

        // Null when it ran out of time. Each statement has a transaction of its own, which a timeout ends.
        async Task<List<T>?> ReadAsync<T>(string sql, Action<NpgsqlCommand> bind, Func<NpgsqlDataReader, T> read)
        {
            try
            {
                await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
                await using var command = new NpgsqlCommand(sql, ownerDb.Connection) { CommandTimeout = (int)Budget.TotalSeconds };
                command.Parameters.AddWithValue("owner", owner);
                bind(command);
                var result = new List<T>();
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) result.Add(read(reader));
                return result;
            }
            catch (NpgsqlException exception) when (exception.InnerException is TimeoutException && !token.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("A part of the search for related messages took too long");
                return null;
            }
        }
    }

    // The excerpt with the words, and the message it stands in: a part that reached the agent later is a message of its own there.
    private static ConversationMessageSearch.Hit Shown(Found row, RecallWords words)
    {
        var excerpt = words.Cut(row.Content, SnippetCharacters);
        // Counted as PostgreSQL does, in code points.
        var position = row.Content.Take(excerpt.Position).Count(character => !char.IsLowSurrogate(character));
        var part = Array.FindLastIndex(row.PartStarts, start => start <= position);
        return row.Hit with
        {
            MessageId = part < 0 ? row.Hit.MessageId : row.Parts[part],
            Snippet = string.Join(' ', excerpt.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        };
    }
}
