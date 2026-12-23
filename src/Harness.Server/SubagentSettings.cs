using Npgsql;

/// <summary>
/// The instance-wide subagent limits (Settings -> Runtime -> Subagents, docs/execution.md#subagents): Administrators
/// only. One row (subagent_settings, schema 11, nesting and message limits schema 13), read where the limits are
/// enforced: delegation and nesting, activation admission (per agent and per team), the activation time limit,
/// retirement, team.wait, message budgets and the team token budget. The defaults reproduce the limits Harness had
/// before teams (depth 1: only the main agent delegates; no token budget).
/// </summary>
internal sealed record SubagentSettings(
    int ActiveChildrenPerAgent,
    int CreationsPerRun,
    int ActivationMinutes,
    int RetirementMinutes,
    int WaitTimeoutMinutes,
    int MaxDepth,
    int ActiveMembersPerTeam,
    int MessagesPerTurn,
    int MessagesPerActivation,
    // Provider input+output tokens of all members during one turn of the team's root; 0 = unlimited.
    long TeamTokenBudget,
    long Revision)
{
    internal static readonly SubagentSettings Defaults = new(4, 32, 60, 60, 60, 1, 8, 200, 20, 0, 0);
    internal const long MinimumTeamTokenBudget = 50_000, MaximumTeamTokenBudget = 50_000_000;

    internal static readonly (string Name, int Minimum, int Maximum)[] Ranges =
    [
        (nameof(ActiveChildrenPerAgent), 1, 16),
        (nameof(CreationsPerRun), 1, 128),
        (nameof(ActivationMinutes), 5, 240),
        (nameof(RetirementMinutes), 5, 1_440),
        (nameof(WaitTimeoutMinutes), 1, 1_440),
        (nameof(MaxDepth), 1, 4),
        (nameof(ActiveMembersPerTeam), 1, 64),
        (nameof(MessagesPerTurn), 10, 2_000),
        (nameof(MessagesPerActivation), 1, 200),
    ];

    internal string? Invalid()
    {
        int[] values = [ActiveChildrenPerAgent, CreationsPerRun, ActivationMinutes, RetirementMinutes, WaitTimeoutMinutes,
            MaxDepth, ActiveMembersPerTeam, MessagesPerTurn, MessagesPerActivation];
        for (var index = 0; index < Ranges.Length; index++)
            if (values[index] < Ranges[index].Minimum || values[index] > Ranges[index].Maximum)
                return $"{Ranges[index].Name} must be from {Ranges[index].Minimum} to {Ranges[index].Maximum}.";
        if (TeamTokenBudget != 0 && TeamTokenBudget is < MinimumTeamTokenBudget or > MaximumTeamTokenBudget)
            return $"{nameof(TeamTokenBudget)} must be 0 (unlimited) or from 50,000 to 50,000,000.";
        return Revision < 0 ? "Revision must be non-negative." : null;
    }

    // SQL reading one limit inside any statement (the row always exists: the migration seeds it).
    internal const string ActiveChildrenSql = "(SELECT active_children_per_agent FROM subagent_settings WHERE singleton)";
    /// <summary>Whether an activation's run is over its time limit. The limit counts from the run's start: a subagent that
    /// waits for a place at its provider has not worked yet.</summary>
    internal static string ExpiredSql(string run) =>
        $"{run}.started_at < clock_timestamp()-(SELECT make_interval(mins => activation_minutes) FROM subagent_settings WHERE singleton)";
    internal const string RetirementIntervalSql = "(SELECT make_interval(mins => retirement_minutes) FROM subagent_settings WHERE singleton)";
    internal const string TeamActiveSql = "(SELECT active_members_per_team FROM subagent_settings WHERE singleton)";
    internal const string TeamTokenBudgetSql = "(SELECT team_token_budget FROM subagent_settings WHERE singleton)";

    private const string Columns = "active_children_per_agent,creations_per_run,activation_minutes,retirement_minutes,wait_timeout_minutes,"
        + "max_depth,active_members_per_team,messages_per_turn,messages_per_activation,team_token_budget,revision";

    internal static async Task<SubagentSettings> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM subagent_settings WHERE singleton", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader)
            : throw new InvalidOperationException("The subagent settings row is missing; the migration seeds it.");
    }

    internal static async Task<SubagentSettings> ReadAsync(string connectionString, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        return await ReadAsync(connection, null, token);
    }

    // Null when the revision changed since it was read.
    internal static async Task<SubagentSettings?> UpdateAsync(string connectionString, SubagentSettings next, CancellationToken token)
    {
        if (next.Invalid() is { } error) throw new ArgumentException(error, nameof(next));
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var command = new NpgsqlCommand($"""
            UPDATE subagent_settings SET active_children_per_agent=@active,creations_per_run=@creations,
                activation_minutes=@activation,retirement_minutes=@retirement,wait_timeout_minutes=@wait,
                max_depth=@depth,active_members_per_team=@team_active,messages_per_turn=@turn_messages,
                messages_per_activation=@activation_messages,team_token_budget=@token_budget,
                revision=revision+1,updated_at=clock_timestamp()
            WHERE singleton AND revision=@revision
            RETURNING {Columns};
            """, connection);
        command.Parameters.AddWithValue("active", next.ActiveChildrenPerAgent);
        command.Parameters.AddWithValue("creations", next.CreationsPerRun);
        command.Parameters.AddWithValue("activation", next.ActivationMinutes);
        command.Parameters.AddWithValue("retirement", next.RetirementMinutes);
        command.Parameters.AddWithValue("wait", next.WaitTimeoutMinutes);
        command.Parameters.AddWithValue("depth", next.MaxDepth);
        command.Parameters.AddWithValue("team_active", next.ActiveMembersPerTeam);
        command.Parameters.AddWithValue("turn_messages", next.MessagesPerTurn);
        command.Parameters.AddWithValue("activation_messages", next.MessagesPerActivation);
        command.Parameters.AddWithValue("token_budget", next.TeamTokenBudget);
        command.Parameters.AddWithValue("revision", next.Revision);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader) : null;
    }

    private static SubagentSettings Read(NpgsqlDataReader reader) => new(reader.GetInt32(0), reader.GetInt32(1),
        reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7),
        reader.GetInt32(8), reader.GetInt64(9), reader.GetInt64(10));

    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/settings/subagents", async (IConfiguration configuration, CancellationToken token) =>
            Results.Ok(await ReadAsync(configuration.GetConnectionString("Postgres")!, token))).RequireAdministrator();
        app.MapPut("/api/settings/subagents", async (SubagentSettings request, IConfiguration configuration,
            SubagentWakeSignal wake, ConversationWakeSignal conversationWake, CancellationToken token) =>
        {
            if (request.Invalid() is { } error) return Results.BadRequest(new { error });
            var updated = await UpdateAsync(configuration.GetConnectionString("Postgres")!, request, token);
            if (updated is null)
                return Results.Conflict(new { error = "Settings changed since they were loaded. Refresh and try again." });
            // A raised limit can admit a queued member, and a shorter retirement can make members due now.
            conversationWake.Signal();
            wake.Signal();
            return Results.Ok(updated);
        }).RequireAdministrator();
    }
}
