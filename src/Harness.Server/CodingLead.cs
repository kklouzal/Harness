using Npgsql;

/// <summary>
/// The lead role of a coding conversation (docs/coding.md#the-main-agent-leads): its main agent keeps the whole picture and
/// gives the work to subagents. The subagent tool says what it can do; this says whose job it is to use it, at the four
/// moments the main agent decides how to work:
/// <list type="bullet">
/// <item><see cref="Role"/>, in the coding block of the system prompt: the standing role and its working cycle.</item>
/// <item><see cref="TurnRule"/>, in the status at a turn's input, beside the line that asks for tools first.</item>
/// <item><see cref="ReportRule"/>, after the reports of its subagents: integrate, then start what comes next.</item>
/// <item><see cref="CodingLeadReminder"/>, during a long stretch of its own tool calls with no subagent at work.</item>
/// </list>
/// A lead also keeps the parts of its task in the <see cref="TaskLedger"/>, unless that is switched off. The texts name the
/// user's number of subagents (<see cref="SubagentNumber"/>) when there is one; with 0 nobody leads and none of them is said.
/// Only the coding conversation itself leads: a subagent works on its own task, and ordinary chat has no lead. A channel
/// binding that switches the subagent tool off has none either (<see cref="ReadAsync"/>).
/// </summary>
internal static class CodingLead
{
    // Fixed texts, so the prompt prefix stays cached. They name the cycle and the one exception (small work), not the tools'
    // options, which their definitions have.
    internal static string Role(bool ledger, int number = SubagentNumber.Automatic)
    {
        string With(string text) => ledger ? text : "";
        var give = number switch
        {
            SubagentNumber.Automatic => $"create a subagent for each, all independent parts at once{With(", naming its part")}. Parts that edit files at the same time get isolation worktree.",
            1 => $"give them to one subagent at a time{With(", naming the part")}: the user wants at most one at work. When it has finished, give it the next part with send, or create another when nothing it learned helps.",
            _ => $"give them to subagents{With(", naming the part")}, at most {number} at work at the same time: the user set this number. Start that many at once when as many parts are independent, and when one has finished, give it the next part with send, or create another when nothing it learned helps. Parts that edit files at the same time get isolation worktree."
        };
        return $"""
            Your role here is the lead. You hold the whole picture and own the result; your subagents do the work. Except for a question or one small change, which you do yourself, work like this:
            1. Understand the goal, what exists, what remains and what depends on what. Give broad reading and searching to subagents too.
            2. Split the work into parts that stand on their own (an investigation, a feature, a fix, tests, a review){With(", write them in the ledger with what each needs first and when it is done,")} and {give} A subagent knows only its prompt: give it the goal, its scope and files, what you already learned, the constraints, how to verify and what to report. Where parts touch, fix what they share (names, formats, files) in every prompt concerned.
            3. Oversee: answer questions, redirect with send, tell a subagent when another one's work changes its own, and give a finished subagent the next step of its part. Do not redo their work; when nothing is left for you to do meanwhile, wait.
            4. Integrate: check each report against the code (git_inspect diff), merge isolated work (git_sync), fix what does not fit together and run the project's checks on the combined result.{With(" Only then is a part done: mark it in the ledger.")}
            5. Keep going: whenever a subagent reports, start the next part that is ready. Finish only when the whole task is done and checked, then tell the user the result. In Plan mode the plan is the whole task: use subagents, without isolation, to investigate for it.
            {With("The ledger stays when your history is summarized, so keep it true: add parts you discover, drop those not wanted any more, and mark a part blocked, with what you need, when only the user can help. While parts can go on and nobody works on them, Harness sends you back to them.\n")}
            """;
    }

    internal static string TurnRule(int number = SubagentNumber.Automatic) =>
        "You are the lead: for more than a question or one small change, give the " + number switch
        {
            SubagentNumber.Automatic => "independent parts to subagents, all at once,",
            1 => "parts to a subagent, one at work at a time as the user wants,",
            _ => $"independent parts to subagents, at most {number} at work at the same time as the user wants,"
        } + " then check and combine their work.";

    internal const string StartLedgerRule = "With more than two parts, write them in the ledger first.";

    internal const string ReportRule =
        "As the lead: check the reported work against the code, merge what is ready, then start the next part or give a subagent " +
        "more to do. Finish only when the whole task is done and checked.";

    /// <summary>For the reports of subagents that went on when the user asked for none.</summary>
    private const string AloneReportRule =
        "Check the reported work against the code and merge what is ready, then do the rest yourself: the user wants no subagents here. " +
        "Finish only when the whole task is done and checked.";

    internal const string ReportLedgerRule = "Mark each part you checked and merged done in the ledger.";

    internal static string Reminder(int calls, int number = SubagentNumber.Automatic) =>
        $"When this result came, you had made {calls} tool calls with no subagent at work. You are the lead: give the " + number switch
        {
            SubagentNumber.Automatic => "independent parts that remain to subagents,",
            1 => "parts that remain to a subagent, one at work at a time,",
            _ => $"independent parts that remain to subagents, at most {number} at work at the same time,"
        } + " with what you have learned in their prompts. If only one small piece is left, finish it yourself.";

    // The key of the note on a tool result (ToolCallNormalizer.WithNote).
    internal const string ReminderKey = "harness_lead_reminder";

    /// <summary>
    /// Whether the conversation has a lead: it codes in a worktree of its own, is nobody's subagent, and the run (or, without
    /// one, its latest: <see cref="ChannelToolSwitches.ReadSnapshotAsync"/>) has the subagent tool; and whether that lead has
    /// the ledger tool (<see cref="TaskLedger"/>). Whether it leads now is also the user's choice (<see cref="SubagentNumber"/>): the
    /// ledger stays in use without subagents.
    /// </summary>
    internal static async Task<(bool Lead, bool Ledger)> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        Guid conversation, Guid? runId, CancellationToken token)
    {
        await using (var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM coding_conversations WHERE conversation_id=@conversation AND owner_user_id=@owner)
                AND NOT EXISTS (SELECT 1 FROM team_members WHERE conversation_id=@conversation);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("owner", owner);
            if (await command.ExecuteScalarAsync(token) is not true) return default;
        }
        var disabled = await ChannelToolSwitches.ReadSnapshotAsync(connection, transaction, owner, conversation, runId, token);
        return disabled.Contains(SubagentTools.SubagentName) ? default : (true, !disabled.Contains(TaskLedgerTool.Name));
    }

    /// <summary>
    /// What a lead reads after its subagents' reports: where the task stands, the line about its team, who waits for its reply,
    /// and what to do with the reports; null for others.
    /// </summary>
    internal static async Task<string?> ReportLinesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid conversation, Guid? runId, CancellationToken token)
    {
        var (lead, ledger) = await ReadAsync(connection, transaction, owner, conversation, runId, token);
        if (!lead) return null;
        var roster = await SubagentStore.RosterAsync(connection, transaction, conversation, token);
        var stored = ledger ? await TaskLedgerStore.ReadAsync(connection, transaction, conversation, token) : null;
        string[] waiting = [.. roster.Where(member => member.AwaitsReply).Select(member => member.Handle)];
        var number = await SubagentNumber.ReadAsync(connection, transaction, conversation, token);
        return (stored is null ? "" : stored.Ledger.Summary(roster) + "\n") + $"{RosterLine(roster) ?? "Team now: nobody is working."}\n" +
            (waiting.Length == 0 ? "" : SubagentStore.WaitingLine(waiting) + "\n") + (number == 0 ? AloneReportRule : ReportRule) + (stored is null ? "" : " " + ReportLedgerRule);
    }

    /// <summary>
    /// "Team now: Working: a-1, b-2. Ended, not merged: c-3. Finished: d-4. Failed or cancelled: e-5." Null without live
    /// subagents. A waiting subagent is listed as working: a question to the lead has a line of its own (SubagentStore.WaitingLine).
    /// </summary>
    /// <param name="maximum">What the names may take; those without room are counted.</param>
    internal static string? RosterLine(IReadOnlyList<SubagentStore.RosterMember> roster, int maximum = int.MaxValue)
    {
        roster = [.. roster.Where(member => !member.Retired)];
        if (roster.Count == 0) return null;
        static string Group(SubagentStore.RosterMember member) => member switch
        {
            { Working: true } => "Working",
            { Unmerged: true } => "Ended, not merged",
            { State: "finished" } => "Finished",
            _ => "Failed or cancelled"
        };
        string[] order = ["Working", "Ended, not merged", "Finished", "Failed or cancelled"];
        var groups = roster.ToLookup(Group, member => member.Handle);
        return "Team now: " + (groups.Contains(order[0]) ? "" : "nobody is working. ") + string.Join(" ", order.Where(groups.Contains).Select(name =>
        {
            var names = TaskLedger.Names(groups[name], maximum);
            maximum -= names.Length;
            return $"{name}: {names}.";
        }));
    }
}

/// <summary>
/// One run's reminder to a lead that works alone: after <see cref="FirstAfter"/> of its own tool calls since it last used the
/// subagent tool and since the last of its subagents stopped working, then after twice as many each time, at most
/// <see cref="Maximum"/> per run and context window. It is a note on the latest tool result (<see cref="ToolResultNotes"/>),
/// where it stays; it is no part of the stored result. A run resumed after a provider outage counts its calls afresh, but not
/// the reminders its context still holds.
/// </summary>
internal sealed class CodingLeadReminder(string connectionString, RunWorker.RunClaim claim, int toolSequence)
{
    // A small change is done before this; a turn that explores, edits and tests on its own passes it.
    internal const int FirstAfter = 25;
    internal const int Maximum = 3;

    private int _since = toolSequence;

    /// <summary>Counts from here again: the lead used the subagent tool.</summary>
    internal void Observe(string toolName, int sequence)
    {
        if (toolName == SubagentTools.SubagentName) _since = sequence;
    }

    /// <summary>The reminder due before the next request, or null. <paramref name="notes"/>: the run's notes in this window.</summary>
    internal async Task<string?> ReadAsync(IReadOnlyList<ToolResultNoteKind> notes, int sequence, CancellationToken token)
    {
        var sent = notes.Count(kind => kind == ToolResultNoteKind.LeadReminder);
        if (sent >= Maximum || sequence - _since < FirstAfter << sent) return null;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        var roster = await SubagentStore.RosterAsync(ownerDb.Connection, ownerDb.Transaction, claim.ConversationId, token);
        // Calls made beside a working subagent do not count: the lead was not working alone.
        _since = roster.Any(member => member.Working) ? sequence
            : _since + await SubagentStore.CallsBesideSubagentsAsync(ownerDb.Connection, ownerDb.Transaction, claim, _since, token);
        var calls = sequence - _since;
        if (calls < FirstAfter << sent) return null;
        // The number as it is now: the user may have changed it during the run.
        var number = await SubagentNumber.ReadAsync(ownerDb.Connection, ownerDb.Transaction, claim.ConversationId, token);
        return number == 0 ? null : CodingLead.Reminder(calls, number);
    }

    internal void Delivered(int sequence) => _since = sequence;
}
