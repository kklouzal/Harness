using Npgsql;

/// <summary>
/// The instance-wide subagent limits (Settings -> Execution -> Subagents, docs/execution.md#subagents): Administrators
/// only. One row (subagent_settings, schema 11), read where the limits are enforced: delegation, activation admission,
/// the activation time limit, retirement and team.wait. The defaults reproduce the limits Harness had before teams.
/// </summary>
internal sealed record SubagentSettings(
    int ActiveChildrenPerAgent,
    int CreationsPerRun,
    int ActivationMinutes,
    int RetirementMinutes,
    int WaitTimeoutMinutes,
    long Revision)
{
    internal static readonly SubagentSettings Defaults = new(4, 32, 60, 60, 60, 0);

    internal static readonly (string Name, int Minimum, int Maximum)[] Ranges =
    [
        (nameof(ActiveChildrenPerAgent), 1, 16),
        (nameof(CreationsPerRun), 1, 128),
        (nameof(ActivationMinutes), 5, 240),
        (nameof(RetirementMinutes), 5, 1_440),
        (nameof(WaitTimeoutMinutes), 1, 1_440),
    ];

    internal string? Invalid()
    {
        int[] values = [ActiveChildrenPerAgent, CreationsPerRun, ActivationMinutes, RetirementMinutes, WaitTimeoutMinutes];
        for (var index = 0; index < Ranges.Length; index++)
            if (values[index] < Ranges[index].Minimum || values[index] > Ranges[index].Maximum)
                return $"{Ranges[index].Name} must be from {Ranges[index].Minimum} to {Ranges[index].Maximum}.";
        return Revision < 0 ? "Revision must be non-negative." : null;
    }

    // SQL reading one limit inside any statement (the row always exists: the migration seeds it).
    internal const string ActiveChildrenSql = "(SELECT active_children_per_agent FROM subagent_settings WHERE singleton)";
    internal const string ActivationIntervalSql = "(SELECT make_interval(mins => activation_minutes) FROM subagent_settings WHERE singleton)";
    internal const string RetirementIntervalSql = "(SELECT make_interval(mins => retirement_minutes) FROM subagent_settings WHERE singleton)";

    private const string Columns = "active_children_per_agent,creations_per_run,activation_minutes,retirement_minutes,wait_timeout_minutes,revision";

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
                revision=revision+1,updated_at=clock_timestamp()
            WHERE singleton AND revision=@revision
            RETURNING {Columns};
            """, connection);
        command.Parameters.AddWithValue("active", next.ActiveChildrenPerAgent);
        command.Parameters.AddWithValue("creations", next.CreationsPerRun);
        command.Parameters.AddWithValue("activation", next.ActivationMinutes);
        command.Parameters.AddWithValue("retirement", next.RetirementMinutes);
        command.Parameters.AddWithValue("wait", next.WaitTimeoutMinutes);
        command.Parameters.AddWithValue("revision", next.Revision);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader) : null;
    }

    private static SubagentSettings Read(NpgsqlDataReader reader) => new(reader.GetInt32(0), reader.GetInt32(1),
        reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt64(5));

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
