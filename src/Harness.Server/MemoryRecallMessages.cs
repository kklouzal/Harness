using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The messages a run's context already holds, so that memory_search does not answer a question with that question: what
/// the last load of the conversation kept (after compaction, pruning and rewinds) and what the run has written since.
/// A message that a summary replaced is not in context and is found.
/// </summary>
internal sealed class MessagesInContext
{
    private readonly HashSet<string> _texts;

    internal MessagesInContext(Guid runId, IReadOnlyList<HarnessDurableMessage> messages, IReadOnlyList<HarnessDurableToolExecution> tools)
    {
        RunId = runId;
        Ids = [.. messages.Select(message => message.Id)];
        LoadedThrough = messages.Where(message => message.RunId == runId).Select(message => message.RunSequence ?? -1)
            .Concat(tools.Where(tool => tool.RunId == runId).Select(tool => tool.RunSequence)).DefaultIfEmpty(-1).Max();
        _texts = messages.Select(message => MemoryRecallSearch.NormalizeBody(message.Content)).ToHashSet(StringComparer.Ordinal);
    }

    internal Guid RunId { get; }

    internal Guid[] Ids { get; }

    /// <summary>The run's last row in that load; its later messages were written after it and are in context.</summary>
    internal int LoadedThrough { get; }

    /// <summary>The same text as a message in context, such as a question asked before in another conversation.</summary>
    internal bool HasText(string content) => _texts.Contains(MemoryRecallSearch.NormalizeBody(content));
}

/// <summary>Where a recalled message comes from: its conversation, and who wrote which part of it.</summary>
/// <param name="Writer">Who wrote the message when that is not a person: the agent, a scheduled job or Harness itself.</param>
/// <param name="Labelled">A run of a multi-user channel: each person's words carry their name (ChannelSenderLabel).</param>
/// <param name="Person">The name of the channel person it came from, when the message carries none.</param>
/// <param name="Parts">What joined the message while its run worked, by the stored text's code points.</param>
internal sealed partial record MessageSource(Guid ConversationId, string Title, string? Writer, bool Labelled, string? Person,
    IReadOnlyList<MessageSource.Part> Parts)
{
    internal const string User = "user";
    private const int MaximumNames = 5;

    internal sealed record Part(int Start, int End, bool Harness, bool Channel);

    /// <summary>
    /// Who wrote the words at <paramref name="position"/> of the message's text, as its transcript names them: user, agent or
    /// a channel person's visible name, never an ID or address.
    /// </summary>
    internal string From(string text, int position)
    {
        position = Math.Clamp(position, 0, text.Length);
        var places = Places(text);
        var part = PartAt(position);
        if (part is { Harness: true }) return "Harness";
        if (part is null && Writer is not null) return Writer;
        if (!Labelled) return Person is not null && part is null or { Channel: true } ? Named(Person) : User;
        // The label before these words is their writer's; words before the first label are introduced by it.
        string? name = null;
        foreach (Match label in Label().Matches(text))
        {
            if (PartAt(label.Index) != part) continue;
            if (name is not null && label.Index > position) break;
            name = label.Groups[1].Value;
        }
        return name is null ? User : Named(name);

        Part? PartAt(int index) => places.FirstOrDefault(place => index >= place.Start && index < place.End).Part;
    }

    // The parts' places in the text. They are stored in code points, in the order of the text.
    private (Part Part, int Start, int End)[] Places(string text)
    {
        var (at, points) = (0, 0);
        int Index(int point)
        {
            for (; points < point && at < text.Length; points++) at += char.IsSurrogatePair(text, at) ? 2 : 1;
            return at;
        }
        return [.. Parts.Select(part => (part, Index(part.Start), Index(part.End)))];
    }

    // A person may be called what Harness calls another writer.
    private static string Named(string name) => name.ToLowerInvariant() is User or "agent" or "harness" or "scheduled job" ? $"{User} \"{name}\"" : name;

    /// <summary>Everyone who wrote the message, for a reader of the whole text.</summary>
    internal string From(string text)
    {
        if (!Labelled || Writer is not null) return From(text, 0);
        var names = Label().Matches(text).Select(label => Named(label.Groups[1].Value)).Distinct(StringComparer.Ordinal).ToArray();
        return names.Length == 0 ? User : string.Join(", ", names.Take(MaximumNames)) + (names.Length > MaximumNames ? " and others" : "");
    }

    // ChannelSenderLabel.Prefix, which only Harness places at the start of a line (ChannelSenderLabel.Neutralize).
    [GeneratedRegex(@"^\[user: ([^\[\]\r\n]{1,131})\]: ", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Label();
}

internal sealed partial class MemoryStore
{
    /// <summary>Messages found per word of a search by words. A word that more have weighs little anyway.</summary>
    internal const int WordHits = MessageWordSearch.MaximumMessages;
    private const int WordCandidates = 40;
    private static readonly TimeSpan WordSearchBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Whether the <c>messages</c> row <paramref name="alias"/> may be recalled by the agent (@owner_user_id, @agent_id):
    /// the one place for these conditions, used by memory_search with and without embeddings and by memory_get. The
    /// conversations of multi-user channels belong to it: lookups made inside such a channel are refused before any search
    /// (harness_memory_lookups_blocked), while the owner's private conversations find its messages. The agent's heartbeat
    /// does not (<see cref="AgentHeartbeat.ConversationSql"/>), nor what a branch copied: its original is found.
    /// </summary>
    internal static string RecallableSql(string alias) => $"""
        ({alias}.owner_user_id = @owner_user_id AND {alias}.role IN ('user', 'assistant') AND {alias}.copied_from_id IS NULL
         AND EXISTS (SELECT 1 FROM conversations own WHERE own.id = {alias}.conversation_id AND {RecallableConversationSql})
         AND {TranscriptVisibility.MessageSql(alias)}
         AND NOT EXISTS (SELECT 1 FROM agent_memory_recall_suppressions suppression
             WHERE suppression.owner_user_id = @owner_user_id AND suppression.agent_id = @agent_id
               AND suppression.memory_id IN ({alias}.id,
                   (SELECT indexed.memory_id FROM agent_memories indexed WHERE indexed.source_message_id = {alias}.id),
                   (SELECT retired.memory_id FROM memory_index_retirements retired WHERE retired.source_message_id = {alias}.id))))
        """;

    private static string RecallableConversationSql => $"""
        own.owner_user_id = @owner_user_id AND own.agent_id = @agent_id AND NOT {AgentHeartbeat.ConversationSql("own.id")}
        """;

    // MessagesInContext, by @in_context, @current_run and @loaded_through (AddInContext). In a branch the original of a copy that
    // is in context counts as in context too.
    private static string NotInContextSql(string alias) => $"""
        ({alias}.id NOT IN (SELECT unnest(@in_context))
         AND {alias}.id NOT IN (SELECT held.copied_from_id FROM messages held WHERE held.id = ANY(@in_context) AND held.copied_from_id IS NOT NULL)
         AND ({alias}.run_id = @current_run AND {alias}.run_sequence > @loaded_through) IS NOT TRUE)
        """;

    private static void AddInContext(NpgsqlCommand command, MessagesInContext? inContext)
    {
        command.Parameters.AddWithValue("in_context", NpgsqlDbType.Array | NpgsqlDbType.Uuid, inContext?.Ids ?? []);
        command.Parameters.Add("current_run", NpgsqlDbType.Uuid).Value = (object?)inContext?.RunId ?? DBNull.Value;
        command.Parameters.AddWithValue("loaded_through", inContext?.LoadedThrough ?? -1);
    }

    /// <summary>
    /// The indexed text of a message without what a rewind took back from its end (DeliveredInput.VisibleContentSql).
    /// </summary>
    private const string VisibleIndexedContentSql = $"""
        CASE WHEN m.delivered_inputs IS NULL OR ({DeliveredInput.VisibleContentSql}) = m.content THEN am.content
             ELSE ({DeliveredInput.VisibleContentSql}) END
        """;

    // Each word finds its newest messages, at most WordHits (MessageWordSearch); the last search is all words together, so that
    // a message with every word is found however common each one is. Ranking all matches with ts_rank_cd instead took 4 seconds
    // at 20,000 messages and put common words first. The messages are read in the order of their rank, until enough of them
    // may be recalled.
    internal static readonly string WordSearchSql = $"""
        WITH {WordRankingSql(RecallableConversationSql)}
        SELECT m.id, m.conversation_id, m.role, left({DeliveredInput.VisibleContentSql}, {ConversationMessageSearch.MaximumIndexedCharacters}),
               m.created_at, exp(-GREATEST(0, EXTRACT(EPOCH FROM (clock_timestamp() - m.created_at))) / (365.0 * 86400.0)),
               ARRAY(SELECT found.messages::integer FROM found ORDER BY found.position)
        FROM ranked JOIN messages m ON m.id = ranked.message_id
        WHERE {RecallableSql("m")} AND {NotInContextSql("m")}
        ORDER BY ranked.every_word DESC, ranked.weight DESC, ranked.created_at DESC, ranked.message_id
        LIMIT {WordCandidates};
        """;

    /// <summary>
    /// The queries hits, found (how many messages each search found) and ranked (each message by the weight of its words) over
    /// @searches (<see cref="WordSearches"/>) in the conversations <c>own</c> that meet the condition <paramref name="conversations"/>.
    /// </summary>
    internal static string WordRankingSql(string conversations) => $"""
        hits AS MATERIALIZED (
            SELECT hit.search, hit.message_id, hit.created_at
            FROM harness_find_messages(@searches, ARRAY(SELECT own.id FROM conversations own WHERE {conversations}), {WordHits}) hit
        ), found AS MATERIALIZED (
            SELECT asked.position, count(hits.message_id) AS messages
            FROM generate_subscripts(@searches, 1) asked(position) LEFT JOIN hits ON hits.search = asked.position
            GROUP BY asked.position
        ), ranked AS (
            SELECT hits.message_id, hits.created_at, bool_or(hits.search = cardinality(@searches)) AS every_word,
                   sum(ln(1 + {WordHits} / greatest(found.messages, 1)::double precision)) AS weight
            FROM hits JOIN found ON found.position = hits.search
            GROUP BY hits.message_id, hits.created_at
            ORDER BY every_word DESC, weight DESC, hits.created_at DESC, hits.message_id
        )
        """;

    /// <summary>
    /// The agent's messages by the words of the query, without embeddings: names as written, other words by their
    /// beginning, a rare word before a common one. <see cref="RecallWords"/> comes back weighted by how rare its words are.
    /// </summary>
    internal async Task<(IReadOnlyList<MemorySearchResult> Messages, RecallWords Words)> SearchWordsAsync(
        Guid ownerUserId, Guid agentId, RecallWords words, int limit, MessagesInContext? inContext, CancellationToken cancellationToken)
    {
        if (words.Terms.Count == 0) return ([], words);
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(WordSearchSql, ownerDb.Connection) { CommandTimeout = (int)WordSearchBudget.TotalSeconds };
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("searches", WordSearches(words));
        AddInContext(command, inContext);
        var rows = new List<(Guid Id, Guid Conversation, string Role, string Content, DateTime CreatedAt, double Recency)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                if (rows.Count == 0) words = words.Weighted(reader.GetFieldValue<int[]>(6)[..words.Terms.Count], WordHits);
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetDateTime(4), reader.GetDouble(5)));
            }
        // The index finds candidates; the words themselves decide, by the same reading as the pages' (RecallWords).
        var candidates = rows.Select(row => (Row: row, Share: words.Share(row.Content))).Where(candidate => candidate.Share > 0)
            .Select(candidate => new MemorySearchResult(candidate.Row.Id, candidate.Row.Conversation, candidate.Row.Role, candidate.Row.Content,
                candidate.Row.CreatedAt, 0, candidate.Share, candidate.Row.Recency, candidate.Share + 0.02 * candidate.Row.Recency, [], candidate.Row.Id))
            .OrderByDescending(message => message.Score).ThenByDescending(message => message.CreatedAt).ThenBy(message => message.Id);
        return (Diverse(candidates, limit, inContext), words);
    }

    internal static string[] WordSearches(RecallWords words) =>
        [.. words.Terms.Select(term => term.Search), MessageWordSearch.All(words.Terms.Select(term => term.Search))];

    // Exact duplicates, a text already in context and one long conversation do not fill a small result. The order is kept.
    private static List<MemorySearchResult> Diverse(IEnumerable<MemorySearchResult> candidates, int limit, MessagesInContext? inContext)
    {
        var results = new List<MemorySearchResult>(limit);
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var conversations = new Dictionary<Guid, int>();
        foreach (var candidate in candidates)
        {
            if (!texts.Add(MemoryRecallSearch.NormalizeBody(candidate.Content)) || inContext?.HasText(candidate.Content) == true) continue;
            conversations.TryGetValue(candidate.ConversationId, out var count);
            if (count >= 2) continue;
            conversations[candidate.ConversationId] = count + 1;
            results.Add(candidate);
            if (results.Count == limit) break;
        }
        return results;
    }

    /// <summary>The conversation and the writers of these messages, which a caller has already found recallable.</summary>
    internal async Task<IReadOnlyDictionary<Guid, MessageSource>> SourcesAsync(
        Guid ownerUserId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        var sources = new Dictionary<Guid, MessageSource>();
        if (messageIds.Count == 0) return sources;
        const string sql = $"""
            SELECT message.id, conversation.id, conversation.title, {MemoryMaintenanceStore.DreamOriginSql},
                   COALESCE(run.multi_user_channel, FALSE), sender.shown, sender.username, sender.label,
                   (SELECT jsonb_agg(jsonb_build_array(part.start_offset, part.end_offset, part.origin = 'internal_wake',
                        part.receipt LIKE 'channel:%') ORDER BY part.start_offset)
                    FROM conversation_input_appends part WHERE part.message_id = message.id)::text
            FROM messages message
            JOIN conversations conversation ON conversation.id = message.conversation_id AND conversation.owner_user_id = @owner
            LEFT JOIN runs run ON run.id = message.run_id
            LEFT JOIN LATERAL (
                SELECT event.native_user_display_name AS shown, event.native_user_name AS username, allowed.display_name AS label
                FROM channel_inbound_events event
                LEFT JOIN channel_allowed_users allowed ON allowed.binding_id = event.binding_id
                    AND allowed.owner_user_id = event.owner_user_id AND allowed.native_user_id = event.native_user_id
                WHERE event.run_id = message.run_id AND event.owner_user_id = @owner AND event.kind = 'message'
                ORDER BY event.created_at, event.id LIMIT 1) sender ON message.role = 'user'
            WHERE message.id = ANY(@ids) AND message.owner_user_id = @owner;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("ids", messageIds.Distinct().ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            sources[reader.GetGuid(0)] = new(reader.GetGuid(1), reader.GetString(2), reader.GetString(3) switch
            {
                "user_request" => null,
                // A subagent's task is its parent's, and its report is the same agent's work.
                "assistant_report" or "delegated_assistant_report" or "delegated_instruction" => "agent",
                "scheduled_request" => "scheduled job",
                _ => "Harness"
            }, reader.GetBoolean(4), ChannelSenderLabel.Named(Text(5), Text(6)) ?? ChannelSenderLabel.Sanitize(Text(7)), Parts(Text(8)));
        }
        return sources;

        static IReadOnlyList<MessageSource.Part> Parts(string? json)
        {
            if (json is null) return [];
            using var document = JsonDocument.Parse(json);
            return [.. document.RootElement.EnumerateArray().Select(part =>
                new MessageSource.Part(part[0].GetInt32(), part[1].GetInt32(), part[2].GetBoolean(), part[3].GetBoolean()))];
        }
    }

    internal sealed record Neighbour(Guid Id, string Content);

    /// <summary>The recallable messages with text right before and after one, each at most <paramref name="count"/>, in order.</summary>
    internal async Task<(IReadOnlyList<Neighbour> Before, IReadOnlyList<Neighbour> After)> NeighboursAsync(
        Guid ownerUserId, Guid agentId, MemoryRecord message, int count, int maximumCharacters, CancellationToken cancellationToken)
    {
        string Side(string comparison, string order) => $"""
            SELECT m.id, left({DeliveredInput.VisibleContentSql}, @characters)
            FROM messages m
            WHERE m.conversation_id = @conversation AND (m.created_at, m.id) {comparison} (@created_at, @id)
              AND btrim(m.content) <> '' AND {RecallableSql("m")}
            ORDER BY m.created_at {order}, m.id {order} LIMIT @count;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(Side("<", "DESC") + Side(">", "ASC"), ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation", message.ConversationId);
        command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, message.CreatedAt);
        command.Parameters.AddWithValue("id", message.SourceMessageId);
        command.Parameters.AddWithValue("count", count);
        command.Parameters.AddWithValue("characters", maximumCharacters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var before = await ReadAsync();
        before.Reverse();
        await reader.NextResultAsync(cancellationToken);
        return (before, await ReadAsync());

        async Task<List<Neighbour>> ReadAsync()
        {
            var side = new List<Neighbour>(count);
            while (await reader.ReadAsync(cancellationToken)) side.Add(new(reader.GetGuid(0), reader.GetString(1)));
            return side;
        }
    }
}
