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
    private const int ReadTailCharacters = 8_000;
    internal const int MaximumListedCharacters = 600;
    internal const int MaximumListCharacters = 16_000;
    private const int MinimumListedCharacters = 60;

    // A part that a rewind took back is not visible; what joined a message before its first request belongs to it.
    private const string SteeringSql = """
        conversation_input_appends part WHERE part.message_id=m.id AND part.origin='user_steering'
            AND NOT COALESCE(part.after_sequence>0 AND part.after_sequence>=run.visible_through_sequence, FALSE)
        """;

    // turn: one row per message, with its number. Requires @scope_run, @conversation_id and @owner_user_id.
    private static readonly string TurnsSql = $"""
        WITH scope AS MATERIALIZED (
            SELECT known.id, known.context_reset_at, summary.cutoff_kind, summary.cutoff_created_at
            FROM execution_scopes known LEFT JOIN conversation_compactions summary ON summary.id=known.active_compaction_id AND summary.status='succeeded'
            WHERE known.id={ExecutionScopes.ContextSelectionSql}
        ), turn AS MATERIALIZED (
            SELECT m.id, COALESCE(m.copied_from_id, m.id) AS root, m.run_id, m.created_at, NOT {RunResponse.WakeSql("run")} AS opens,
                row_number() OVER (ORDER BY m.created_at, m.id)::integer AS number,
                COALESCE(m.created_at<scope.cutoff_created_at
                    OR m.created_at=scope.cutoff_created_at AND scope.cutoff_kind<>'{ConversationCompactionProjection.ProviderTurnKind}', FALSE) AS summarized,
                COALESCE(run.status IN ('failed','cancelled'), FALSE) AS cut_short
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

    private sealed record Words(Guid Root, int Number, DateTime CreatedAt, bool CutShort, string Text, bool Shortened, string[] Files)
    {
        internal string Name => $"m{Number.ToString(CultureInfo.InvariantCulture)}";
        internal string Time => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc), InstanceTimeZone.Current.Zone)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    // The user's words alone: the message without what Harness added to it, then what they sent while the agent worked on it.
    private static async Task<List<Words>> WordsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation,
        Guid? run, string column, Array values, int maximum, CancellationToken token)
    {
        await using var command = Command($"""
            SELECT turn.root, turn.number, turn.created_at, turn.cut_short,
                CASE WHEN turn.opens THEN left({DeliveredMessages.OpeningContentSql("m")}, @maximum + 1) END,
                ARRAY(SELECT left(substring(m.content FROM part.start_offset + 1 FOR part.end_offset - part.start_offset), @maximum + 1)
                    FROM {SteeringSql} ORDER BY part.start_offset),
                ARRAY(SELECT file.original_file_name FROM message_attachments file WHERE file.message_id=m.id ORDER BY file.ordinal)
            FROM turn JOIN messages m ON m.id=turn.id LEFT JOIN runs run ON run.id=m.run_id
            WHERE turn.{column}=ANY(@values) ORDER BY turn.number;
            """, connection, transaction, owner, conversation, run);
        command.Parameters.AddWithValue("values", values);
        command.Parameters.AddWithValue("maximum", maximum);
        var words = new List<Words>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            string[] texts = [.. reader.IsDBNull(4) ? [] : new[] { reader.GetString(4) }, .. reader.GetFieldValue<string[]>(5)];
            var shortened = texts.Any(text => text.Length > maximum);
            if (!reader.IsDBNull(4)) texts[0] = ConversationGoals.Typed(texts[0]);
            words.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetDateTime(2), reader.GetBoolean(3), string.Join("\n\n",
                texts.Select((text, index) => index == 0 && !reader.IsDBNull(4) ? text : DeliveredMessages.Text("user_steering", text))), shortened,
                reader.GetFieldValue<string[]>(6)));
        }
        return words;
    }

    /// <summary>The ledger tool's <c>read</c>: the user's exact words, by a number or by what an item links; null without a message.</summary>
    internal static async Task<string?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation,
        Guid run, int? number, IReadOnlyList<Guid>? roots, CancellationToken token)
    {
        // A message holds far less than an item's eight may; the whole is cut below.
        const int All = 1_000_000;
        var found = number is { } wanted
            ? await WordsAsync(connection, transaction, owner, conversation, run, "number", new[] { wanted }, All, token)
            : await WordsAsync(connection, transaction, owner, conversation, run, "root", (roots ?? []).ToArray(), All, token);
        if (found.Count == 0) return null;
        var text = string.Join("\n\n", found.Select(words => $"{words.Name} ({words.Time}):\n{words.Text}" +
            (words.Files.Length == 0 ? "" : $"\nAttached files: {string.Join(", ", words.Files)}")));
        if (text.Length <= MaximumReadCharacters) return text;
        const string Mark = "\n\n… (the middle is left out) …\n\n";
        var tail = text.Length - ReadTailCharacters;
        if (char.IsLowSurrogate(text[tail])) tail++;
        return TextBounds.Truncate(text, MaximumReadCharacters - ReadTailCharacters - Mark.Length) + Mark + text[tail..];
    }

    /// <summary>
    /// What Harness writes at the end of a summary: the user's own messages among those it replaces, so that a request nobody
    /// wrote down can still be found. Each says which item it became, or that its turn was cut short. When they are many, all
    /// are cut shorter evenly, and after that the oldest are only named. Null without such messages.
    /// </summary>
    /// <param name="removed">The messages that the summary replaces and that are not also kept.</param>
    internal static async Task<string?> ListAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation, Guid? run,
        IReadOnlyCollection<Guid> removed, int maximum, CancellationToken token)
    {
        if (TaskLedgerTrial.List == "off" || removed.Count == 0) return null;
        // Blanks are folded below, so a text may be longer here than it is listed.
        var words = await WordsAsync(connection, transaction, owner, conversation, run, "id", removed.ToArray(), MaximumListedCharacters * 4, token);
        if (words.Count == 0) return null;
        var ledger = (await TaskLedgerStore.ReadAsync(connection, transaction, conversation, token))?.Ledger;
        return List([.. words.Select(message => (message.Number, Heading(message, ledger), Line(message), message.Shortened))], Math.Min(maximum, MaximumListCharacters));

        static string Line(Words message) => TaskLedgerTexts.OneLine(message.Text +
            (message.Files.Length == 0 ? "" : $" (attached: {string.Join(", ", message.Files)})"));
    }

    private static string Heading(Words message, TaskLedger? ledger)
    {
        string[] items = [.. ledger?.Parts.Where(part => part.Messages?.Contains(message.Root) == true).Select(part => $"{part.Id}, {part.State}") ?? []];
        string[] known = [message.Time, .. items.Length == 0 ? [] : new[] { TaskLedgerTexts.SummaryItems(items.Length <= 6 ? items : [.. items[..6], $"{items.Length - 6} more"]) },
            .. message.CutShort ? [TaskLedgerTexts.SummaryCutShort] : Array.Empty<string>()];
        return $"{message.Name} ({string.Join("; ", known)}): ";
    }

    /// <summary>The numbers of the messages that a summary's list shows without an item, as in "m3 to m5, m9"; null without any.</summary>
    internal static string? Unlinked(string? summary)
    {
        var start = summary?.LastIndexOf(TaskLedgerTexts.SummaryHeader, StringComparison.Ordinal) ?? -1;
        if (start < 0) return null;
        var ranges = new List<(int First, int Last)>();
        foreach (var line in summary![start..].Split('\n').Skip(1))
        {
            // "m3 (time; on the ledger: …): text", or "m1 to m12: read them with ledger."
            var known = Regex.Match(line, @"^m(\d+)(?: to m(\d+):|:| \((?![^()]*; on the ledger: ))", RegexOptions.CultureInvariant);
            if (!known.Success) continue;
            var first = int.Parse(known.Groups[1].Value, CultureInfo.InvariantCulture);
            var last = known.Groups[2].Success ? int.Parse(known.Groups[2].Value, CultureInfo.InvariantCulture) : first;
            if (ranges.Count > 0 && ranges[^1].Last == first - 1) ranges[^1] = (ranges[^1].First, last);
            else ranges.Add((first, last));
        }
        return ranges.Count == 0 ? null : string.Join(", ", ranges.Select(range => range.First == range.Last ? $"m{range.First}" : $"m{range.First} to m{range.Last}"));
    }

    /// <summary>The list within <paramref name="maximum"/> characters; null when not even the line that names them fits.</summary>
    internal static string? List(IReadOnlyList<(int Number, string Heading, string Text, bool Shortened)> messages, int maximum)
    {
        var room = maximum - TaskLedgerTexts.SummaryHeader.Length - 2;
        // The longest text that lets all fit, by halving.
        int Size(int from, int length) => messages.Skip(from).Sum(message => 1 + message.Heading.Length + Math.Min(length + 1, message.Text.Length + 1));
        var (low, high) = (MinimumListedCharacters, MaximumListedCharacters);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Size(0, middle) <= room) low = middle; else high = middle - 1;
        }
        var first = 0;
        // The line that names the oldest takes this much.
        const int RestCharacters = 60;
        if (Size(0, low) > room)
            while (first < messages.Count && RestCharacters + Size(first, low) > room) first++;
        if (first > 0 && room < RestCharacters) return null;
        var text = new StringBuilder(TaskLedgerTexts.SummaryHeader);
        if (first > 0) text.Append('\n').Append(TaskLedgerTexts.SummaryRest(messages[0].Number, messages[first - 1].Number));
        foreach (var message in messages.Skip(first))
            text.Append('\n').Append(message.Heading).Append(message.Text.Length > low || message.Shortened
                ? TextBounds.Truncate(message.Text, low) + "…" : message.Text);
        return text.ToString();
    }
}
