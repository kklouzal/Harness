using Npgsql;

/// <summary>
/// <c>/goal</c> (docs/commands.md, Goals): a goal starts the conversation's next turn, or takes effect when the turn that is running
/// ends. It is a turn command, so a channel reads it as message text and in order; showing, pausing and ending a goal only reply.
/// </summary>
internal sealed class GoalCommands(IConfiguration configuration, AssistantDeltaBroadcaster broadcaster) : ICommandModule
{
    private const string NoGoal = "No goal is set. Send /goal followed by what you want done.";

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public IEnumerable<CommandDefinition> Commands =>
    [
        new("goal", "Keep working until a goal is met", CommandKind.Turn, RunAsync,
            new("goal", "What should be done at the end; or pause, resume or stop; omit to show the goal and the task ledger", "[goal|pause|resume|stop]"),
            Availability: (route, _, _) => ValueTask.FromResult(!route.IsSubagentChild), HelpSummary: "keep working until a goal is met"),
    ];

    private async Task<CommandResult> RunAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, invocation.Authority.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (await invocation.Authority.ReadAsync(connection, transaction, true, cancellationToken) is not { } route) return CommandResult.Denied();
        var (owner, conversation) = (route.OwnerUserId, route.ConversationId);
        // The run's row lock orders a new goal with that run's end, which looks for it.
        Guid? activeRun;
        await using (var state = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM cron_jobs WHERE conversation_id=@conversation), harness_multi_user_conversation(@owner, @conversation);
            SELECT id FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner AND status IN ('queued','running') FOR NO KEY UPDATE;
            """, connection, transaction))
        {
            state.Parameters.AddWithValue("owner", owner);
            state.Parameters.AddWithValue("conversation", conversation);
            await using var reader = await state.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetBoolean(0))
                return CommandResult.Failed("command_goal_rejected", "A scheduled job's conversation cannot have a goal.");
            if (reader.GetBoolean(1) && invocation.Surface == CommandSurface.Channel)
                return CommandResult.Failed("command_goal_rejected", "A channel for several people cannot set a goal. Set it in the Harness web app.");
            await reader.NextResultAsync(cancellationToken);
            activeRun = await reader.ReadAsync(cancellationToken) ? reader.GetGuid(0) : null;
        }
        var goal = await ConversationGoals.ReadViewAsync(connection, transaction, owner, conversation, cancellationToken);
        ConversationGoalStart start;
        switch (invocation.Arguments?.ToLowerInvariant())
        {
            case null:
                var ledger = await TaskLedgerStore.ReadViewAsync(connection, transaction, owner, conversation, cancellationToken);
                return CommandResult.Completed("command_goal", (goal is null ? NoGoal : Describe(goal)) + (ledger is null ? "" : Describe(ledger)));
            case "stop" or "pause" or "resume" when goal is null:
                return CommandResult.Completed("command_goal", NoGoal);
            case "stop":
                return await EndAsync("stopped", null, "The goal is ended.");
            case "pause":
                return goal!.Status == "active" ? await EndAsync("paused", "Paused by you.", "The goal is paused. /goal resume goes on with it.")
                    : CommandResult.Completed("command_goal", Describe(goal));
            case "resume":
                if (goal!.Status == "active") return CommandResult.Completed("command_goal", Describe(goal));
                start = new(goal.Text, Resumes: true);
                break;
            default:
                start = new(invocation.Arguments);
                break;
        }
        if (activeRun is not { } run) return CommandResult.TurnRequested(new(ConversationGoals.TurnText(start), Goal: start));
        await ConversationGoals.StartAsync(connection, transaction, owner, conversation, run, start, told: false, cancellationToken);
        return await SaveAsync($"The goal is {(start.Resumes ? "active again" : "set")}. The agent goes on with it when this turn ends.");

        async Task<CommandResult> EndAsync(string status, string? reason, string reply)
        {
            await ConversationGoals.SetStatusAsync(connection, transaction, owner, conversation, status, reason, cancellationToken,
                "active", "paused", "met", "blocked");
            return await SaveAsync(reply);
        }

        async Task<CommandResult> SaveAsync(string reply)
        {
            await transaction.CommitAsync(cancellationToken);
            broadcaster.NotifyDurableStateChanged(owner, conversation);
            return CommandResult.Completed("command_goal", reply);
        }
    }

    /// <summary>The task ledger in words, for a person without the web app's panel: what is to do, what waits, the rules and what was closed last.</summary>
    internal static string Describe(TaskLedgerStore.View ledger)
    {
        const int Listed = 20, LastClosed = 5;
        var closed = ledger.Parts.Where(part => part.State is TaskLedger.Done or TaskLedger.Dropped).ToArray();
        return string.Concat(new[]
        {
            List("To do", ledger.Parts.Where(part => part.State is not (TaskLedger.Blocked or TaskLedger.Rule or TaskLedger.Done or TaskLedger.Dropped))),
            List("Waiting", ledger.Parts.Where(part => part.State == TaskLedger.Blocked)),
            List("Rules", ledger.Parts.Where(part => part.State == TaskLedger.Rule)),
            List("Last closed", closed.TakeLast(LastClosed), closed: true)
        }) is { Length: > 0 } lists ? "\n\nTask Ledger" + lists : "";

        static string List(string heading, IEnumerable<TaskLedgerStore.ViewPart> items, bool closed = false)
        {
            var parts = items.ToArray();
            return parts.Length == 0 ? "" : $"\n{heading}:" + string.Concat(parts.Take(Listed).Select(part =>
                $"\n- {part.Title}{(closed ? $" ({part.State})" : "")}{(!closed && part.Note is not null ? $" ({part.Note})" : "")}"))
                + (parts.Length > Listed ? $"\n- and {parts.Length - Listed} more" : "");
        }
    }

    private static string Describe(ConversationGoals.View goal) =>
        $"Goal: {goal.Text}\n" + goal.Status switch
        {
            "active" => $"Active. Sent on {goal.FollowUps} of at most {goal.MaximumFollowUps} times." +
                (goal.Waiting ? " It waits for work in the background." : ""),
            "met" => "Met." + (goal.Reason is null ? "" : $" {goal.Reason}"),
            "blocked" => "Blocked: it needs you." + (goal.Reason is null ? "" : $" {goal.Reason}") + "\nSend /goal resume to go on.",
            _ => $"Paused. {goal.Reason}\nSend /goal resume to go on.",
        };
}
