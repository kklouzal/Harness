using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The Skill Library's outcome numbers and report (docs/skills.md "Outcomes and the post-run pass";
/// docs/api.md): per skill, its uses by triage, missed opportunities, recurrences and measured benefit; for the owner,
/// misses by cause, uses by trigger and triage, lifecycle events and the provider calls this adds. Plus the owner's
/// keep / not helpful verdict.
/// </summary>
internal static class SkillOutcomeEndpoints
{
    internal const int ReportDays = 30;

    internal sealed record VerdictRequest(string? Verdict);

    internal static void MapSkillOutcomes(this WebApplication app)
    {
        app.MapGet("/api/skills/outcomes", (IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            OutcomesAsync(configuration, identity.User.Id, ct));
        app.MapPut("/api/skills/{skillId:guid}/verdict", (Guid skillId, VerdictRequest request, IConfiguration configuration,
            CurrentIdentity identity, CancellationToken ct) => VerdictAsync(configuration, identity.User.Id, skillId, request, ct));
    }

    private static string ConnectionString(IConfiguration configuration) =>
        ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    internal static async Task<IResult> OutcomesAsync(IConfiguration configuration, Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString(configuration), owner, cancellationToken);
        var connection = ownerDb.Connection;
        var skills = new List<object>();
        await using (var command = new NpgsqlCommand("""
            -- The uses and the observations are read once each and grouped, not once per skill and number.
            WITH used AS (
                SELECT skill_id,
                    count(*) FILTER(WHERE evaluated_at IS NOT NULL) AS uses,
                    count(*) FILTER(WHERE evaluated_at IS NOT NULL AND triage='clean') AS clean,
                    count(*) FILTER(WHERE evaluated_at IS NOT NULL AND triage='learnable') AS learnable,
                    count(*) FILTER(WHERE evaluated_at IS NOT NULL AND triage='ignored') AS ignored,
                    count(*) FILTER(WHERE evaluated_at IS NOT NULL AND corrected) AS corrected,
                    count(*) FILTER(WHERE pitfall_hit) AS pitfalls
                FROM skill_uses WHERE owner_user_id=@owner GROUP BY skill_id),
            observed AS (
                SELECT skill_id,
                    count(*) FILTER(WHERE kind='missed') AS missed,
                    count(*) FILTER(WHERE kind='recurrence' AND confirmation<>'pending') AS recurrences,
                    count(*) FILTER(WHERE kind='recurrence' AND confirmation='pending') AS pending_recurrences,
                    count(*) FILTER(WHERE kind='procedure' AND delivered) AS with_runs,
                    avg(tool_calls) FILTER(WHERE kind='procedure' AND delivered) AS with_calls,
                    avg(errors) FILTER(WHERE kind='procedure' AND delivered) AS with_errors,
                    count(*) FILTER(WHERE kind='procedure' AND NOT delivered) AS without_runs,
                    avg(tool_calls) FILTER(WHERE kind='procedure' AND NOT delivered) AS without_calls,
                    avg(errors) FILTER(WHERE kind='procedure' AND NOT delivered) AS without_errors
                FROM skill_observations WHERE owner_user_id=@owner GROUP BY skill_id)
            SELECT s.id,s.owner_verdict,
                COALESCE(u.uses,0),COALESCE(u.clean,0),COALESCE(u.learnable,0),COALESCE(u.ignored,0),COALESCE(u.corrected,0),
                COALESCE(o.missed,0),COALESCE(o.recurrences,0),COALESCE(o.pending_recurrences,0),
                COALESCE(o.with_runs,0),o.with_calls,o.with_errors,
                COALESCE(o.without_runs,0),o.without_calls,o.without_errors,
                COALESCE(u.pitfalls,0)
            FROM skills s LEFT JOIN used u ON u.skill_id=s.id LEFT JOIN observed o ON o.skill_id=s.id
            WHERE s.owner_user_id=@owner ORDER BY s.id;
            """, connection))
        {
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                double? Average(int column) => reader.IsDBNull(column) ? null : Math.Round((double)reader.GetDecimal(column), 1);
                skills.Add(new
                {
                    id = reader.GetGuid(0),
                    verdict = reader.IsDBNull(1) ? null : reader.GetString(1),
                    uses = reader.GetInt64(2),
                    clean = reader.GetInt64(3),
                    learnable = reader.GetInt64(4),
                    ignored = reader.GetInt64(5),
                    corrected = reader.GetInt64(6),
                    missed = reader.GetInt64(7),
                    recurrences = reader.GetInt64(8),
                    pendingRecurrences = reader.GetInt64(9),
                    pitfallHits = reader.GetInt64(16),
                    // The same procedure performed with the skill delivered versus without it (before it existed or when it
                    // was not delivered): tool calls and failed calls per occurrence.
                    benefit = new
                    {
                        with = new { runs = reader.GetInt64(10), toolCalls = Average(11), errors = Average(12) },
                        without = new { runs = reader.GetInt64(13), toolCalls = Average(14), errors = Average(15) },
                    },
                });
            }
        }
        var report = await ReportAsync(connection, owner, cancellationToken);
        return Results.Ok(new { skills, report });
    }

    private static async Task<object> ReportAsync(NpgsqlConnection connection, Guid owner, CancellationToken cancellationToken)
    {
        async Task<Dictionary<string, long>> CountsAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("since", DateTimeOffset.UtcNow.AddDays(-ReportDays));
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) result[reader.GetString(0)] = reader.GetInt64(1);
            return result;
        }
        var misses = await CountsAsync("SELECT cause,count(*) FROM skill_observations WHERE owner_user_id=@owner AND kind='missed' AND observed_at>=@since GROUP BY cause");
        var triggers = await CountsAsync("SELECT trigger,count(*) FROM skill_uses WHERE owner_user_id=@owner AND delivered_at>=@since GROUP BY trigger");
        var triage = await CountsAsync("SELECT COALESCE(triage,'pending'),count(*) FROM skill_uses WHERE owner_user_id=@owner AND delivered_at>=@since GROUP BY 1");
        var events = await CountsAsync("SELECT action,count(*) FROM skill_curator_events WHERE owner_user_id=@owner AND at>=@since GROUP BY action");
        var recurrences = await CountsAsync("SELECT confirmation,count(*) FROM skill_observations WHERE owner_user_id=@owner AND kind='recurrence' AND observed_at>=@since GROUP BY confirmation");
        var reviews = await CountsAsync("SELECT status,count(*) FROM skill_usage_reviews WHERE owner_user_id=@owner GROUP BY status");
        // Model calls the outcomes cause: recurrence and duplicate confirmations and usage reviews (SkillCurationQueue), made by
        // skill learning behind the background gate. The match pass and the delivery triggers make none.
        var added = (await CountsAsync("""
            SELECT 'calls',count(*) FROM skill_learning_calls c JOIN skill_learning_jobs j ON j.id=c.job_id
            JOIN execution_scopes s ON s.id=j.scope_id
            WHERE s.owner_user_id=@owner AND c.created_at>=@since AND c.status<>'deferred'
              -- One path, because every use of the stored state decompresses it again.
              AND jsonb_path_exists(j.state, '$ ? (@.Confirm.type()=="object" || @.Usage.type()=="object")')
            """)).GetValueOrDefault("calls");
        return new
        {
            days = ReportDays,
            missesByCause = misses,
            usesByTrigger = triggers,
            usesByTriage = triage,
            lifecycle = events,
            recurrences,
            usageReviews = reviews,
            providerCallsAdded = added,
        };
    }

    internal static async Task<IResult> VerdictAsync(IConfiguration configuration, Guid owner, Guid skillId, VerdictRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Verdict is not (null or "keep" or "not_helpful"))
            return Results.BadRequest(new { error = "Verdict must be keep, not_helpful or null.", code = "invalid_verdict" });
        await using var ownerDb = await OwnerDb.BeginAsync(ConnectionString(configuration), owner, cancellationToken);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        // Not helpful sends an Active learned skill back to Learning (no longer delivered), from now as a demotion does, so the
        // retention sweep does not take it for one that never recurred; a later recurrence does not promote it again while the
        // verdict stands. Keep protects it from helpfulness demotion.
        await using var command = new NpgsqlCommand("""
            UPDATE skills SET owner_verdict=@verdict,owner_verdict_at=CASE WHEN @verdict::text IS NULL THEN NULL ELSE clock_timestamp() END,
                activated_at=CASE WHEN @verdict='not_helpful' AND status='active' AND origin='learned' THEN clock_timestamp() ELSE activated_at END,
                status=CASE WHEN @verdict='not_helpful' AND status='active' AND origin='learned' THEN 'shadow' ELSE status END
            WHERE id=@id AND owner_user_id=@owner AND status<>'retired' RETURNING status;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", skillId); command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("verdict", NpgsqlDbType.Text, (object?)request.Verdict ?? DBNull.Value);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string status) return ApiErrors.NotFound("skill");
        await SkillOutcomeStore.EventAsync(connection, transaction, owner, skillId, "verdict",
            request.Verdict switch { "keep" => "Marked keep.", "not_helpful" => "Marked not helpful.", _ => "Verdict cleared." }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new { id = skillId, verdict = request.Verdict, status });
    }
}
