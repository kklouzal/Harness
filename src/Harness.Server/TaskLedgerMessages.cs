using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The user's own messages behind the <see cref="TaskLedger"/>: an item's line is short, and its messages lead back to the exact
/// words. m31 is the conversation's 31st visible message with words of the user since the last Clear context: one that no event
/// started, or one a person added to while the agent worked. Neither later messages nor a rewind change an earlier number.
/// <para>A ledger links the id of the first original (messages.copied_from_id), which every branch of a branch shares.</para>
/// </summary>
internal static class TaskLedgerMessages
{
    internal const int MaximumReadCharacters = 32_000;
    private const int QuoteCharacters = 160;
    private const int FileNamesCharacters = 200;
    internal const int MaximumListedCharacters = 600;
    internal const int MaximumListCharacters = 16_000;
    internal const int LeastListCharacters = 4_000;
    private const int MinimumListedCharacters = 60;
    // How many turns may end without a call that names a message before a list after a summary counts as read.
    internal const int ChancesAfterSummary = 3;
    private const int MaximumUnlinkedRanges = 24;
    /// <summary>In the arguments of a call of the ledger: it names one of the numbered messages, so the agent has gone through them.
    /// In every form that the tool takes (<see cref="TaskLedgerTool.MessageNumber"/>). .NET and PostgreSQL read it alike.</summary>
    internal const string NamesMessage = """
        "(message|read)"\s*:\s*("\s*[mM]?[0-9]+(/[0-9]+)?\s*"|[0-9])
        """;
    // After the number in a line of the list: a message sent while the agent worked. In a turn that an event started, the first line has it too.
    private const string PerhapsLater = $"(?:, {TaskLedgerTexts.SummaryLater})?";

    // A part that a rewind took back is not visible; what joined a message before its first request belongs to it.
    private const string SteeringSql = """
        conversation_input_appends part WHERE part.message_id=m.id AND part.origin='user_steering'
            AND NOT COALESCE(part.after_sequence>0 AND part.after_sequence>=run.visible_through_sequence, FALSE)
        """;

    // Whether a summary, by its row's alias, stands in place of the messages row m.
    private static string SummarizedSql(string summary) => $"""
        COALESCE(m.created_at<{summary}.cutoff_created_at
            OR m.created_at={summary}.cutoff_created_at AND {summary}.cutoff_kind<>'{ConversationCompactionProjection.ProviderTurnKind}', FALSE)
        """;

    /// <summary>Whether a run ended before its agent had answered: it failed, was stopped or came to its step limit.</summary>
    internal static string CutShortSql(string run) => $"COALESCE({run}.status IN ('failed','cancelled') OR {run}.stop_reason IS NOT NULL, FALSE)";

    // turn: one row per message, with its number. Requires @scope_run, @conversation_id and @owner_user_id.
    private static readonly string TurnsSql = $"""
        WITH scope AS MATERIALIZED (
            SELECT known.id, known.context_reset_at, known.active_compaction_id, summary.cutoff_kind, summary.cutoff_created_at
            FROM execution_scopes known LEFT JOIN conversation_compactions summary ON summary.id=known.active_compaction_id AND summary.status='succeeded'
            WHERE known.id={ExecutionScopes.ContextSelectionSql}
        ), turn AS MATERIALIZED (
            SELECT m.id, COALESCE(m.copied_from_id, m.id) AS root, m.run_id, m.created_at, NOT {RunResponse.WakeSql("run")} AS opens,
                row_number() OVER (ORDER BY m.created_at, m.id)::integer AS number,
                {SummarizedSql("scope")} AS summarized, {CutShortSql("run")} AS cut_short
            FROM scope JOIN messages m ON m.execution_scope_id=scope.id LEFT JOIN runs run ON run.id=m.run_id
            WHERE m.conversation_id=@conversation_id AND m.owner_user_id=@owner_user_id AND m.role='user' AND COALESCE(m.run_sequence, 0)=0
              AND {TranscriptVisibility.MessageSql("m")} AND (scope.context_reset_at IS NULL OR m.created_at>scope.context_reset_at)
              AND (NOT {RunResponse.WakeSql("run")} OR EXISTS (SELECT 1 FROM {SteeringSql})))
        """;

    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation, Guid? run)
    {
        var command = new NpgsqlCommand(TurnsSql + "\n" + sql, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", owner);
        command.Parameters.AddWithValue("conversation_id", conversation);
        command.Parameters.Add("scope_run", NpgsqlDbType.Uuid).Value = (object?)run ?? DBNull.Value;
        return command;
    }

    /// <summary>A message of the user. <c>Summarized</c>: the model no longer has it word for word.</summary>
    internal sealed record Turn(Guid Id, Guid Root, Guid? RunId, int Number, bool Summarized)
    {
        internal string Name => $"m{Number.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The run's own message when it has words of the user, those with one of the numbers, and those a ledger links.</summary>
    internal static async Task<IReadOnlyList<Turn>> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        Guid conversation, Guid? run, IEnumerable<int> numbers, IEnumerable<Guid> roots, CancellationToken token)
    {
        await using var command = Command(
            "SELECT id, root, run_id, number, summarized FROM turn WHERE run_id=@scope_run OR number=ANY(@numbers) OR root=ANY(@roots) ORDER BY number;",
            connection, transaction, owner, conversation, run);
        command.Parameters.AddWithValue("numbers", numbers.ToArray());
        command.Parameters.AddWithValue("roots", roots.ToArray());
        var turns = new List<Turn>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            turns.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetInt32(3), reader.GetBoolean(4)));
        return turns;
    }

    private static IEnumerable<Guid> Linked(TaskLedger ledger) => ledger.Parts.Where(part => !part.Closed).SelectMany(part => part.Messages ?? []);

    /// <summary>The number of the user's first summarized message of each part that is not closed and has one, by the part's id.</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> NumbersAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid conversation, Guid? run, TaskLedger ledger, CancellationToken token)
    {
        var numbers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Linked(ledger).Any()) return numbers;
        var summarized = (await FindAsync(connection, transaction, owner, conversation, run, [], Linked(ledger), token)).Where(turn => turn.Summarized).ToArray();
        foreach (var part in ledger.Parts.Where(part => !part.Closed))
            if (summarized.FirstOrDefault(turn => part.Messages?.Contains(turn.Root) == true) is { } turn) numbers.Add(part.Id, turn.Name);
        return numbers;
    }

    /// <summary>What a person sees of each linked message: the visible message with that original. In a turn that an event started,
    /// it is the first message they sent while it ran.</summary>
    internal static async Task<IReadOnlyDictionary<Guid, Guid>> VisibleAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        Guid conversation, TaskLedger ledger, CancellationToken token)
    {
        var roots = ledger.Parts.SelectMany(part => part.Messages ?? []).Distinct().ToArray();
        var visible = new Dictionary<Guid, Guid>();
        if (roots.Length == 0) return visible;
        await using var command = Command($"""
            SELECT turn.root, CASE WHEN turn.opens THEN turn.id ELSE (SELECT part.id FROM {SteeringSql} ORDER BY part.start_offset LIMIT 1) END
            FROM turn JOIN messages m ON m.id=turn.id LEFT JOIN runs run ON run.id=m.run_id WHERE turn.root=ANY(@roots);
            """, connection, transaction, owner, conversation, null);
        command.Parameters.AddWithValue("roots", roots);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) visible[reader.GetGuid(0)] = reader.GetGuid(1);
        return visible;
    }

    // Said: what the person wrote, in the order sent: the message, then what they added while the agent worked on it.
    private sealed record Words(Guid Root, int Number, DateTime CreatedAt, bool CutShort, IReadOnlyList<Said> Said, string[] Files)
    {
        internal string Name => $"m{Number.ToString(CultureInfo.InvariantCulture)}";
        internal string Time => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc), InstanceTimeZone.Current.Zone)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    // Quoted: what the channel message that this one replies to said, as far as Harness still has it.
    private sealed record Said(string Text, bool Later, string? Quoted);

    // What a channel's message that joined a turn has as its receipt: its event's id (RunSteeringStore).
    private const string ChannelReceipt = "^channel:[0-9a-f]{32}:";

    // The message without what Harness added to it, then what they sent while the agent worked on it.
    private static async Task<List<Words>> WordsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation,
        Guid? run, string column, Array values, CancellationToken token)
    {
        await using var command = Command($"""
            SELECT turn.root, turn.number, turn.created_at, turn.cut_short,
                CASE WHEN turn.opens THEN {DeliveredMessages.OpeningContentSql("m")} END,
                -- A branch's run has no event; that of the first original has.
                (SELECT event.native_reply_content FROM messages original JOIN runs first ON first.id=original.run_id
                    JOIN channel_inbound_events event ON event.id=first.channel_origin_event_id WHERE original.id=turn.root AND turn.opens),
                added.texts, added.quotes,
                ARRAY(SELECT file.original_file_name FROM message_attachments file WHERE file.message_id=m.id ORDER BY file.ordinal)
            FROM turn JOIN messages m ON m.id=turn.id LEFT JOIN runs run ON run.id=m.run_id
            CROSS JOIN LATERAL (
                SELECT COALESCE(array_agg(substring(m.content FROM part.start_offset + 1 FOR part.end_offset - part.start_offset) ORDER BY part.start_offset), ARRAY[]::text[]) AS texts,
                    COALESCE(array_agg(COALESCE((SELECT event.native_reply_content FROM channel_inbound_events event
                        WHERE event.id=CASE WHEN part.receipt ~ '{ChannelReceipt}' THEN split_part(part.receipt,':',2)::uuid END), '') ORDER BY part.start_offset), ARRAY[]::text[]) AS quotes
                FROM {SteeringSql}) added
            WHERE turn.{column}=ANY(@values) ORDER BY turn.number;
            """, connection, transaction, owner, conversation, run);
        command.Parameters.AddWithValue("values", values);
        var words = new List<Words>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var said = new List<Said>();
            if (!reader.IsDBNull(4)) said.Add(new(ConversationGoals.Typed(reader.GetString(4)), false, reader.IsDBNull(5) ? null : reader.GetString(5)));
            said.AddRange(reader.GetFieldValue<string[]>(6).Zip(reader.GetFieldValue<string[]>(7),
                (text, quoted) => new Said(DeliveredMessages.Text("user_steering", text), true, quoted.Length == 0 ? null : quoted)));
            words.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetDateTime(2), reader.GetBoolean(3), said, reader.GetFieldValue<string[]>(8)));
        }
        return words;
    }

    /// <summary>The ledger tool's <c>read</c>: the user's exact words, by a number or by what an item links; null without a message.
    /// Words of more than <see cref="MaximumReadCharacters"/> come in parts, so that all of them can be read.</summary>
    internal static async Task<string?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation,
        Guid run, TaskLedgerTool.Reading read, int? number, IReadOnlyList<Guid>? roots, CancellationToken token)
    {
        var found = number is { } wanted
            ? await WordsAsync(connection, transaction, owner, conversation, run, "number", new[] { wanted }, token)
            : await WordsAsync(connection, transaction, owner, conversation, run, "root", (roots ?? []).ToArray(), token);
        if (found.Count == 0) return null;
        var text = string.Join("\n\n", found.Select(words => $"{words.Name} ({words.Time}):\n{string.Join("\n\n", words.Said.Select(said => said.Text))}" +
            (words.Files.Length == 0 ? "" : $"\nAttached files: {string.Join(", ", words.Files)}")));
        var parts = (text.Length + MaximumReadCharacters - 1) / MaximumReadCharacters;
        if (read.Part > parts) throw TaskLedger.Refused($"What {read.Of} gives has {parts} part{(parts == 1 ? "" : "s")}.");
        // Between two characters, not within a surrogate pair.
        int Start(int part) => Math.Min(part * MaximumReadCharacters, text.Length) is var at && at < text.Length && char.IsLowSurrogate(text[at]) ? at + 1 : at;
        return text[Start(read.Part - 1)..Start(read.Part)] + (read.Part == parts ? "" : TaskLedgerTexts.ReadGoesOn(read.Of, read.Part, parts));
    }

    // A text within the characters: its start and its end, with a mark in the place of the middle.
    private static string Shortened(string text, int maximum, int tail, string mark)
    {
        if (text.Length <= maximum) return text;
        var end = text.Length - tail;
        if (char.IsLowSurrogate(text[end])) end++;
        return TextBounds.Truncate(text, maximum - tail - mark.Length) + mark + text[end..];
    }

    // One line; what is asked for often stands at the end, which gets the larger part.
    private static string Short(string text, int maximum) => Shortened(TaskLedgerTexts.OneLine(text), maximum, maximum * 2 / 3, " … ");

    /// <summary>
    /// What Harness writes at the end of a summary: the user's own messages among those it replaces, so that a request nobody
    /// wrote down can still be found, one line each, also for what they sent while the agent worked. Each says which item it
    /// became, or that its turn was cut short. Those of earlier summaries are listed again until the agent has named
    /// one of them to the ledger in a turn that the user started and that ended well with their line in its context, or has had
    /// <see cref="ChancesAfterSummary"/> such turns: a model often only answers the next question. So are those for which a list
    /// had no room. The last line says up to which number older messages can be read. Null without any message.
    /// </summary>
    /// <param name="removed">The messages that the summary replaces and that are not also kept.</param>
    internal static async Task<string?> ListAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation, Guid? run,
        IReadOnlyCollection<Guid> removed, int maximum, CancellationToken token)
    {
        var (listed, older) = (new List<Guid>(), 0);
        await using (var command = Command($"""
            , seen AS MATERIALIZED (
                -- The summaries that such turns ended with. Only those behind the one that stands now: a rewind takes others back.
                WITH RECURSIVE standing AS (
                    SELECT summary.id, summary.parent_compaction_id, summary.completed_at, NULL::timestamptz AS replaced_at
                    FROM scope JOIN conversation_compactions summary ON summary.id=scope.active_compaction_id
                    UNION ALL
                    SELECT earlier.id, earlier.parent_compaction_id, earlier.completed_at, standing.completed_at
                    FROM standing JOIN conversation_compactions earlier ON earlier.id=standing.parent_compaction_id)
                SELECT summary.cutoff_kind, summary.cutoff_created_at, summary.recent_content ~ '(^|\n)m[0-9]+{PerhapsLater} (\(|to m|is )' AS lists, had.turns, had.called,
                    ARRAY(SELECT left(line[1], 9)::integer FROM regexp_matches(summary.recent_content, '\nm([0-9]+){PerhapsLater} \(', 'g') line) AS numbers
                FROM scope CROSS JOIN standing JOIN conversation_compactions summary ON summary.id=standing.id AND NOT summary.is_context_reset
                CROSS JOIN LATERAL (SELECT count(*) AS turns, COALESCE(bool_or(EXISTS (SELECT 1 FROM tool_executions call WHERE call.run_id=run.id
                        AND call.provider_tool_name='{TaskLedgerTool.Name}' AND call.status='succeeded' AND call.completed_at>standing.completed_at
                        AND call.provider_arguments_json ~ '{NamesMessage}')), FALSE) AS called
                    FROM runs run WHERE run.execution_scope_id=scope.id AND run.owner_user_id=@owner_user_id AND run.transcript_hidden_by IS NULL
                    AND run.visible_through_sequence IS NULL AND run.status='succeeded' AND NOT {CutShortSql("run")} AND NOT {RunResponse.WakeSql("run")}
                    AND run.completed_at>standing.completed_at AND (standing.replaced_at IS NULL OR run.completed_at<standing.replaced_at)
                    AND (run.id=summary.trigger_run_id OR run.started_at>standing.completed_at)) had
                WHERE had.turns>0)
            -- A summary without a list, from before the ledger or no longer stored whole, stands for all that it replaced.
            SELECT turn.id, turn.number, turn.id=ANY(@removed)
                OR COALESCE((SELECT sum(CASE WHEN seen.called OR NOT seen.lists THEN {ChancesAfterSummary} ELSE seen.turns END) FROM seen
                    WHERE {SummarizedSql("seen")} AND (NOT seen.lists OR turn.number=ANY(seen.numbers))), 0)<{ChancesAfterSummary}
            FROM turn JOIN messages m ON m.id=turn.id WHERE turn.summarized OR turn.id=ANY(@removed) ORDER BY turn.number;
            """, connection, transaction, owner, conversation, run))
        {
            command.Parameters.AddWithValue("removed", removed.ToArray());
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (reader.GetBoolean(2)) listed.Add(reader.GetGuid(0)); else older = reader.GetInt32(1);
            }
        }
        var words = listed.Count == 0 ? [] : await WordsAsync(connection, transaction, owner, conversation, run, "id", listed.ToArray(), token);
        var ledger = words.Count == 0 ? null : (await TaskLedgerStore.ReadAsync(connection, transaction, conversation, token))?.Ledger;
        return List([.. words.SelectMany(message => message.Said.Select((said, index) => Line(message, said, index == 0, ledger)))],
            older, Math.Min(maximum, MaximumListCharacters));
    }

    /// <summary>A line of the list: who the message is, and the person's own words.</summary>
    internal sealed record Listed(int Number, string Heading, string Text);

    private static Listed Line(Words message, Said said, bool first, TaskLedger? ledger)
    {
        var (note, text) = Own(said);
        string[] items = first ? [.. ledger?.Parts.Where(part => part.Messages?.Contains(message.Root) == true).Select(part => $"{part.Id}, {part.State}") ?? []] : [];
        string?[] known =
        [
            first ? message.Time : null,
            // Here Unlinked finds it, whatever the words after it are.
            items.Length == 0 ? null : TaskLedgerTexts.SummaryItems(items.Length <= 6 ? items : [.. items[..6], $"{items.Length - 6} more"]),
            note,
            first && message.Files.Length > 0 ? "attached: " + TextBounds.Ellipsize(TaskLedgerTexts.OneLine(string.Join(", ", message.Files)), FileNamesCharacters) : null,
            first && message.CutShort ? TaskLedgerTexts.SummaryCutShort : null
        ];
        var words = string.Join("; ", known.OfType<string>());
        return new(message.Number, message.Name + (said.Later ? ", " + TaskLedgerTexts.SummaryLater : "") + (words.Length == 0 ? "" : $" ({words})") + ": ", TaskLedgerTexts.OneLine(text));
    }

    /// <summary>The numbers of the messages that a summary's list shows without an item, as in "m3 to m5, m9"; null without any.</summary>
    internal static string? Unlinked(string? summary)
    {
        // The header begins a line; words of the person that repeat it do not.
        var start = summary is null ? -1 : ("\n" + summary).LastIndexOf("\n" + TaskLedgerTexts.SummaryHeader, StringComparison.Ordinal);
        if (start < 0) return null;
        var ranges = new List<(int First, int Last)>();
        foreach (Match line in Regex.Matches(summary![start..], $@"^m(\d+){PerhapsLater} \([\d: -]+(?!; on the ledger: |[\d: -])", RegexOptions.Multiline | RegexOptions.CultureInvariant))
        {
            var number = int.Parse(line.Groups[1].Value, CultureInfo.InvariantCulture);
            if (ranges.Count > 0 && ranges[^1].Last == number - 1) ranges[^1] = (ranges[^1].First, number);
            else ranges.Add((number, number));
        }
        string[] named = [.. ranges.Take(MaximumUnlinkedRanges).Select(range => range.First == range.Last ? $"m{range.First}" : $"m{range.First} to m{range.Last}")];
        return ranges.Count == 0 ? null : string.Join(", ", named) + (ranges.Count > named.Length ? $" and others up to m{ranges[^1].Last}" : "");
    }

    /// <summary>The person's own words of a message, without what others wrote in it: the messages of others that a channel collected
    /// before it, the one it replies to, the text of a command's template. The note names what was there.</summary>
    private static (string? Note, string Text) Own(Said said)
    {
        var text = ChannelAddressedTurns.Addressed(said.Text);
        var after = text.Length == said.Text.Length ? null : TaskLedgerTexts.SummaryAfterOthers;
        if (CommandTurnText.Command(text) is { } command) return (after, TaskLedgerTexts.SummaryCommand(command));
        if (ChannelInboundContent.Reply(text, said.Quoted) is not { } reply) return (after, text);
        var note = reply.Own is null ? TaskLedgerTexts.SummaryQuoteFirst : reply.Quoted is { } quoted ? $"reply to \"{Short(quoted, QuoteCharacters)}\"" : "a reply";
        return (after is null ? note : $"{after}; {note}", reply.Own ?? text);
    }

    /// <summary>The list within <paramref name="maximum"/> characters; null when it says nothing or not even one line fits. When the
    /// messages are many, all are cut shorter evenly, and after that the oldest join the line that only names them.</summary>
    /// <param name="older">The newest number of the summarized messages that are not among <paramref name="messages"/>; 0: none.</param>
    internal static string? List(IReadOnlyList<Listed> messages, int older, int maximum)
    {
        var room = maximum - TaskLedgerTexts.SummaryHeader.Length;
        // The longest text that lets all fit, by halving.
        int Size(int from, int length) => messages.Skip(from).Sum(message => 1 + message.Heading.Length + Math.Min(length, message.Text.Length))
            + (older == 0 ? 0 : 1 + TaskLedgerTexts.SummaryOlder(older).Length);
        var (low, high) = (MinimumListedCharacters, MaximumListedCharacters);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Size(0, middle) <= room) low = middle; else high = middle - 1;
        }
        var first = 0;
        // All of a message's lines go together.
        while (first < messages.Count && Size(first, low) > room)
            for (var number = messages[first].Number; first < messages.Count && messages[first].Number == number; first++) older = Math.Max(older, number);
        var text = new StringBuilder(first < messages.Count ? TaskLedgerTexts.SummaryHeader : "");
        foreach (var message in messages.Skip(first)) text.Append('\n').Append(message.Heading).Append(Short(message.Text, low));
        if (older > 0) text.Append(text.Length == 0 ? "" : "\n").Append(TaskLedgerTexts.SummaryOlder(older));
        return text.Length == 0 || text.Length > maximum ? null : text.ToString();
    }
}
