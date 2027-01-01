using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

/// <summary>
/// What a run reads of its <see cref="TaskLedger"/> and of the user's /goal (docs/context.md#the-task-ledger-in-the-status): in
/// its runtime status, or, for an agent that gets none, before its message. The names of the items stand in every turn that the
/// user starts, as the last line before their message. Items and main goal stand in full only when the context has no copy of
/// them near: after a change, after a summary, or when much was written since. A coding lead has its ledger in every status
/// (<see cref="SubagentStore.TeamStatusAsync"/>); for it, this adds the main goal and the last lines.
/// <para>The status is recorded and sent again unchanged, so nothing of this changes what a provider has cached.</para>
/// </summary>
internal sealed class TaskLedgerStatus
{
    // A copy is near while no more than this much newer text, or this many times its own length, follows it.
    private const int NearCharacters = 40_000;
    private const int NearTimes = 40;

    private const int MaximumGoalCharacters = 2_500;
    private const int ShownGoalCharacters = 2_400;
    private const int ShortGoalCharacters = 600;
    private const int MaximumNamesCharacters = 1_000;
    private const int MaximumNativeCharacters = 4_000;
    // What a full copy may take. Fixed, so that a copy in the context is recognized whatever room this status has.
    private static readonly int[] CopyCharacters = [5_000, 2_500];

    private readonly bool _lead;
    private readonly TaskLedger? _ledger;
    private readonly IReadOnlyDictionary<string, string> _numbers;
    private readonly (string Text, string Status, string? Reason)? _goal;
    private readonly string? _replaced;
    private readonly bool _event, _cutShort;
    private readonly string? _unlinked;

    private TaskLedgerStatus(bool lead, TaskLedger? ledger, IReadOnlyDictionary<string, string> numbers,
        (string, string, string?)? goal, string? replaced, bool startedByEvent, bool cutShort, string? unlinked) =>
        (_lead, _ledger, _numbers, _goal, _replaced, _event, _cutShort, _unlinked) = (lead, ledger, numbers, goal, replaced, startedByEvent, cutShort, unlinked);

    internal static readonly IReadOnlyDictionary<string, string> NoNumbers = new Dictionary<string, string>();

    /// <summary>The ledger alone, as a test or a preview of the texts needs it.</summary>
    internal static TaskLedgerStatus Of(bool lead, TaskLedger? ledger, IReadOnlyDictionary<string, string>? numbers = null,
        (string, string, string?)? goal = null, string? replaced = null, bool startedByEvent = false, bool cutShort = false, string? unlinked = null) =>
        new(lead, ledger, numbers ?? NoNumbers, goal, replaced, startedByEvent, cutShort, unlinked);

    /// <summary>For a run whose conversation has the ledger. One statement, and one more each for a ledger and its links.</summary>
    /// <param name="summary">The latest summary in the run's context.</param>
    internal static async Task<TaskLedgerStatus> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, RunWorker.RunClaim claim,
        bool lead, string? summary, CancellationToken token)
    {
        bool exists, wake, cutShort;
        (string, string, string?)? goal = null;
        string? replaced = null;
        await using (var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM task_ledger_revisions WHERE conversation_id=@conversation), {RunResponse.WakeSql("run")},
                -- The last turn before this one that had words of the user.
                COALESCE((SELECT {TaskLedgerMessages.CutShortSql("previous")} FROM runs previous JOIN execution_scopes scope ON scope.id=previous.execution_scope_id
                    WHERE previous.execution_scope_id=run.execution_scope_id AND previous.owner_user_id=run.owner_user_id
                      AND (previous.created_at, previous.id)<(run.created_at, run.id) AND previous.transcript_hidden_by IS NULL
                      AND (scope.context_reset_at IS NULL OR previous.created_at>scope.context_reset_at)
                      AND (NOT {RunResponse.WakeSql("previous")} OR EXISTS (SELECT 1 FROM messages input JOIN conversation_input_appends part ON part.message_id=input.id
                          WHERE input.run_id=previous.id AND input.run_sequence=0 AND part.origin='user_steering'))
                    ORDER BY previous.created_at DESC, previous.id DESC LIMIT 1), FALSE),
                goal.goal, goal.status, goal.reason, CASE WHEN {ConversationGoals.ReplacedUntoldSql} THEN goal.replaced_goal END
            FROM runs run LEFT JOIN conversation_goals goal ON goal.conversation_id=run.conversation_id AND goal.owner_user_id=run.owner_user_id
                AND {ConversationGoals.StandsSql}
            WHERE run.id=@run AND run.owner_user_id=@owner;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", claim.ConversationId);
            command.Parameters.AddWithValue("owner", claim.OwnerUserId);
            command.Parameters.AddWithValue("run", claim.Id);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("The run of a task ledger's status was not found.");
            (exists, wake, cutShort) = (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2));
            if (!reader.IsDBNull(3))
            {
                goal = (reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
                replaced = reader.IsDBNull(6) ? null : reader.GetString(6);
            }
        }
        var ledger = exists ? (await TaskLedgerStore.ReadAsync(connection, transaction, claim.ConversationId, token))?.Ledger : null;
        var numbers = ledger is null ? NoNumbers
            : await TaskLedgerMessages.NumbersAsync(connection, transaction, claim.OwnerUserId, claim.ConversationId, claim.Id, ledger, token);
        return new(lead, ledger, numbers, goal, replaced, wake, !wake && cutShort,
            TaskLedgerMessages.Unlinked(summary));
    }

    private bool MainGoal => _goal is { Status: "active" or "paused" or "blocked" };

    /// <summary>What the lead's ledger shows of this.</summary>
    internal TaskLedger.Shown Shown => new(_numbers, MainGoal);

    /// <summary>The ledger has something to do that a branch of the conversation took along.</summary>
    internal bool HasOpen => _ledger?.Parts.Any(part => part.State == TaskLedger.Open) == true;

    /// <summary>The main goal before a lead's own lines, in the forms it may take, the preferred one first: whole when no copy is near,
    /// how it begins, and at last only that it stands. Empty without one.</summary>
    internal IReadOnlyList<string> LeadGoals(IReadOnlyList<HarnessMessage> context) => !_lead || !MainGoal ? [] :
        [.. GoalDue(context) ? [GoalBlock(MaximumGoalCharacters)] : Array.Empty<string>(), GoalBlock(ShortGoalCharacters),
            TaskLedgerTexts.MainGoalNamed(_goal!.Value.Status == "blocked" ? "waits for the user" : _goal.Value.Status)];

    /// <summary>The room that the sentences at the end of a lead's status need (<see cref="Lines"/>). In a chat, the ledger itself gives way.</summary>
    internal int Reserved(IReadOnlyList<HarnessMessage> context) => !_lead ? 0 : (AfterSummary(context) is { } ask ? ask.Length + 1 : 0) + (Ending(int.MaxValue, []).Last is { } last ? last.Length + 1 : 0);

    /// <summary>
    /// The last lines of a run's new status within <paramref name="room"/> characters: what does not fit is left out, the copies
    /// first and the names of the items last. Null when there is nothing to say.
    /// </summary>
    /// <param name="context">The run's prompt without this status.</param>
    /// <returns>Told: the lines name the goal that the user's newer one replaced.</returns>
    internal (string Lines, string? Told)? Lines(IReadOnlyList<HarnessMessage> context, int room)
    {
        var before = new List<string>();
        // What nobody noted is lost without it, so it has the first claim on the room.
        var afterSummary = AfterSummary(context) is { } ask && ask.Length < room ? ask : null;
        if (afterSummary is not null) room -= afterSummary.Length + 1;
        var (names, last) = Ending(room, context);
        var left = room - (names is null ? 0 : names.Length + 1) - (last is null ? 0 : last.Length + 1);
        string? told = null, earlier = null;
        if (_replaced is { } replaced && !context.Any(message => message.Content?.Contains(EarlierGoal(replaced, MaximumGoalCharacters), StringComparison.Ordinal) == true))
            foreach (var characters in new[] { MaximumGoalCharacters, ShortGoalCharacters })
                if (told is null && EarlierGoal(replaced, characters) is var block && block.Length < left)
                    (earlier, told, left) = (block, replaced, left - block.Length - 1);
        if (!_lead && Copy(context, left - 1) is { } copy) before.Insert(0, copy);
        // The sentence that asks for a change stands nearest to the user's message, and nearest of all the one that asks for a call now.
        string?[] lines = [.. before, .. earlier is null ? new[] { names is null ? last : last is null ? names : $"{names} {last}" } : [names, earlier, last], afterSummary];
        var text = string.Join('\n', lines.Where(line => line is not null));
        return text.Length == 0 ? null : (text, told);
    }

    /// <summary>
    /// What the turns after a summary ask for, until the agent has named one of the messages to the ledger, at most
    /// <see cref="TaskLedgerMessages.ChancesAfterSummary"/> times: a model often only answers the next question. What an earlier
    /// summary asked for has other numbers and does not count.
    /// </summary>
    private string? AfterSummary(IReadOnlyList<HarnessMessage> context)
    {
        if (_unlinked is null) return null;
        var (ask, asked) = (TaskLedgerTexts.AfterSummary(_unlinked), 0);
        foreach (var message in context)
            if (message.Content?.Contains(ask, StringComparison.Ordinal) == true) asked++;
            else if (asked > 0 && message.ToolCalls.Any(call => call.Name == TaskLedgerTool.Name && Regex.IsMatch(call.ArgumentsJson, TaskLedgerMessages.NamesMessage))) return null;
        return asked < TaskLedgerMessages.ChancesAfterSummary ? ask : null;
    }

    /// <summary>For an agent that gets no status: the whole ledger and the last lines at each message of the user; in a turn that an
    /// event started only a replaced goal.</summary>
    internal (string Lines, string? Told)? Native(IReadOnlyList<SubagentStore.RosterMember> team)
    {
        var earlier = _replaced is { } replaced ? EarlierGoal(replaced, MaximumGoalCharacters) : null;
        var (names, last) = Ending(MaximumNativeCharacters, []);
        var copy = _event ? null : _lead
            ? string.Join('\n', new[] { MainGoal ? GoalBlock(ShortGoalCharacters) : null, _ledger?.Describe(team, MaximumNativeCharacters, Shown) }.OfType<string>())
            : string.Join('\n', new[]
            {
                Items(MaximumNativeCharacters) is { } items ? $"{TaskLedgerTexts.CopyHeader}{(MainGoal ? "\n" + GoalBlock(ShortGoalCharacters) : "")}\n{items}"
                    : MainGoal ? GoalBlock(ShortGoalCharacters) : null
            }.OfType<string>());
        var text = string.Join('\n', new[] { copy, _event ? null : names, earlier, last }.Where(line => !string.IsNullOrEmpty(line)));
        return text.Length == 0 ? null : (TaskLedgerTexts.InputBlock(text), _replaced);
    }

    // ---- The line of names, and what it asks for ----

    private (string? Names, string? Last) Ending(int room, IReadOnlyList<HarnessMessage> context)
    {
        var last = _event ? "" : (_lead ? TaskLedgerTrial.Nudge == "none" ? "" : TaskLedgerTexts.LeadNudge
            : TaskLedgerTrial.Nudge switch
            {
                "none" => "",
                "items" when Empty => "",
                _ => TaskLedgerTexts.Nudge(Empty)
            }) + (_cutShort ? " " + TaskLedgerTexts.CutShort : "");
        last = last.Trim();
        if (last.Length + 1 > room) last = "";
        // The words around the names, and the counts of those without room, take up to 150 characters.
        var names = _lead ? null : Names(Math.Min(MaximumNamesCharacters, room - last.Length - 150), context);
        if (names is null && !_lead && last.Length > 0 && Empty) names = "Task ledger: empty.";
        return (names, last.Length == 0 ? null : last);
    }

    private bool Empty => !MainGoal && _ledger?.NotClosed is null or 0;

    // "Task ledger: main goal (active); open: hotel, visa; blocked: refund; rules: no-nuts." Null without any.
    private string? Names(int maximum, IReadOnlyList<HarnessMessage> context)
    {
        if (maximum <= 0) return null;
        var groups = new List<string>();
        if (_goal is { } goal && (MainGoal || GoalPlace(context, goal.Text) is not null))
            groups.Add(goal.Status switch
            {
                "met" => "main goal: met",
                "stopped" => "main goal: ended by the user",
                "blocked" => "main goal (waits for the user)",
                _ => $"main goal ({goal.Status})"
            });
        var left = maximum;
        foreach (var (state, label) in new[] { (TaskLedger.Open, "open"), (TaskLedger.Blocked, "blocked"), (TaskLedger.Rule, "rules") })
            if (_ledger?.Parts.Where(part => part.State == state).Select(part => part.Id).ToArray() is { Length: > 0 } ids)
            {
                var names = TaskLedger.Names(ids, left);
                left -= names.Length;
                groups.Add($"{label}: {names}");
            }
        return groups.Count == 0 ? null : $"Task ledger: {string.Join("; ", groups)}.";
    }

    // ---- The copies ----

    private string? Copy(IReadOnlyList<HarnessMessage> context, int room)
    {
        var goal = MainGoal && GoalDue(context) ? new[] { MaximumGoalCharacters, ShortGoalCharacters }.Select(GoalBlock).FirstOrDefault(block => block.Length <= room) : null;
        var items = ItemsDue(context) ? CopyCharacters.Select(Items).FirstOrDefault(text =>
            text is not null && text.Length + TaskLedgerTexts.CopyHeader.Length + 2 + (goal?.Length ?? 0) <= room) : null;
        // A copy of the goal alone replaces no copy of the items.
        return items is null ? goal : $"{TaskLedgerTexts.CopyHeader}\n{(goal is null ? "" : goal + "\n")}{items}";
    }

    private string GoalBlock(int maximum) => GoalBlock(_goal!.Value.Text, _goal.Value.Status, _goal.Value.Reason, maximum);

    /// <summary>The main goal in the user's words, before a ledger.</summary>
    internal static string GoalBlock(string text, string status, string? reason, int maximum = int.MaxValue) =>
        $"{TaskLedgerTexts.MainGoalHeader(TaskLedgerTexts.GoalState(status, reason))}\n{TaskLedgerTexts.MainGoalOpen}{Cut(text, maximum)}{TaskLedgerTexts.MainGoalClose}";

    private static string EarlierGoal(string replaced, int maximum) =>
        TaskLedgerTexts.EarlierGoalOpen + Cut(replaced, maximum) + TaskLedgerTexts.EarlierGoalClose;

    private static string Cut(string goal, int maximum) => goal.Length <= maximum ? goal
        : TextBounds.Truncate(goal, Math.Min(maximum, ShownGoalCharacters)) + TaskLedgerTexts.GoalGoesOn;

    private string? Items(int maximum) => _ledger?.Items(_numbers, maximum);

    private bool GoalDue(IReadOnlyList<HarnessMessage> context) =>
        GoalPlace(context, _goal!.Value.Text) is not { } place || Far(context, place, Math.Min(_goal.Value.Text.Length, MaximumGoalCharacters));

    // Where the context last has the goal whole (or as much of it as is ever shown), if no other goal follows. A lead's status
    // that shows how it begins is no such place, but names the same goal.
    private static (int Message, int End)? GoalPlace(IReadOnlyList<HarnessMessage> context, string goal)
    {
        string whole = Cut(goal, MaximumGoalCharacters) + TaskLedgerTexts.MainGoalClose, start = Cut(goal, ShortGoalCharacters) + TaskLedgerTexts.MainGoalClose;
        for (var index = context.Count - 1; index >= 0; index--)
        {
            if (context[index].Content is not { } text) continue;
            // In a user's message the status stands first.
            if (context[index].Kind == HarnessMessageKind.User && ConversationGoals.Told(text, goal) is { } told)
                return told.Whole ? (index, told.At) : null;
            if (text.LastIndexOf(TaskLedgerTexts.MainGoalOpen, StringComparison.Ordinal) is not (>= 0 and var at)) continue;
            var copy = text.AsSpan(at + TaskLedgerTexts.MainGoalOpen.Length);
            if (copy.StartsWith(whole, StringComparison.Ordinal)) return (index, at);
            if (!copy.StartsWith(start, StringComparison.Ordinal)) return null;
        }
        return null;
    }

    // The last copy in the context is the newest. One that says the same is as good as another.
    private bool ItemsDue(IReadOnlyList<HarnessMessage> context)
    {
        if (_ledger is not { NotClosed: > 0 }) return false;
        for (var index = context.Count - 1; index >= 0; index--)
        {
            if (context[index].Content is not { } text || text.LastIndexOf(TaskLedgerTexts.CopyHeader, StringComparison.Ordinal) is not (>= 0 and var at)) continue;
            foreach (var items in CopyCharacters.Select(Items).OfType<string>())
            {
                var found = text.IndexOf("\n" + items, at, StringComparison.Ordinal);
                if (found < 0 || found != at + TaskLedgerTexts.CopyHeader.Length
                    && !text.AsSpan(0, found).EndsWith(TaskLedgerTexts.MainGoalClose, StringComparison.Ordinal)) continue;
                // It must end there too: a longer list may begin with these items.
                var rest = text[(found + 1 + items.Length)..];
                if (Continuations.Any(more => rest.StartsWith("\n" + more, StringComparison.Ordinal))) continue;
                return Far(context, (index, found), items.Length);
            }
            return true;
        }
        return true;
    }

    private static readonly string[] Continuations = ["- ", TaskLedgerTexts.OpenHeader, TaskLedgerTexts.BlockedHeader, TaskLedgerTexts.NumberedItems];

    private static bool Far(IReadOnlyList<HarnessMessage> context, (int Message, int At) place, int length)
    {
        long newer = context[place.Message].Content!.Length - place.At - length;
        for (var index = place.Message + 1; index < context.Count; index++) newer += context[index].Content?.Length ?? 0;
        return newer > Math.Max(NearCharacters, (long)length * NearTimes);
    }
}
