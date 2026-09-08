using Npgsql;
using NpgsqlTypes;
using System.Text.Json;

internal static class SkillEndpoints
{
    internal static void MapSkills(this WebApplication app)
    {
        app.MapGet("/api/skills/settings", async (SkillStore store, CurrentIdentity identity, CancellationToken ct) =>
            Results.Ok(new { mode = (await store.GetModeAsync(identity.User.Id, ct)).ToString().ToLowerInvariant() }));
        app.MapPut("/api/skills/settings", async (SkillModeRequest request, SkillStore store, CurrentIdentity identity, CancellationToken ct) =>
        {
            if (request.Mode is not ("disabled" or "shadow" or "active"))
                return Results.BadRequest(new { error = "Mode must be disabled, shadow, or active." });
            await store.SetModeAsync(identity.User.Id, SkillStore.ParseMode(request.Mode), ct);
            return Results.Ok(new { mode = request.Mode });
        });
        app.MapGet("/api/agents/{agentId:guid}/skills", ListAsync);
        app.MapGet("/api/agents/{agentId:guid}/skills/{skillId:guid}", DetailAsync);
        app.MapPost("/api/agents/{agentId:guid}/skills/{skillId:guid}/activate", async (Guid agentId, Guid skillId,
            SkillActivationRequest request, SkillStore store, CurrentIdentity identity, CancellationToken ct) =>
        {
            if (request.ExpectedRevision <= 0) return Results.BadRequest(new { error = "Expected revision must be positive." });
            IResult result = await store.ActivateAsync(identity.User.Id, agentId, skillId, request.ExpectedRevision, ct) switch
            {
                SkillActivationOutcome.Activated => Results.NoContent(),
                SkillActivationOutcome.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { error = "Activation requires active skills mode and the current unexpired shadow revision." })
            };
            return result;
        });
        app.MapPost("/api/agents/{agentId:guid}/skills/{skillId:guid}/retire",
            (Guid agentId, Guid skillId, IConfiguration config, CurrentIdentity identity, RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct) =>
                ChangeAsync(agentId, skillId, false, config, identity, cancellations, broadcaster, ct));
        app.MapDelete("/api/agents/{agentId:guid}/skills/{skillId:guid}",
            (Guid agentId, Guid skillId, IConfiguration config, CurrentIdentity identity, RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct) =>
                ChangeAsync(agentId, skillId, true, config, identity, cancellations, broadcaster, ct));
        app.MapGet("/api/agents/{agentId:guid}/skills/mining", async (Guid agentId,
            SkillLearningStore store, IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            await OwnsAgentAsync(configuration, identity.User.Id, agentId, ct)
                ? Results.Ok(await store.GetStatusAsync(identity.User.Id, agentId, ct)) : Results.NotFound());
        app.MapPost("/api/agents/{agentId:guid}/skills/mining/retry", async (Guid agentId,
            SkillLearningStore store, IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            await OwnsAgentAsync(configuration, identity.User.Id, agentId, ct)
                ? Results.Ok(await store.RetryAsync(identity.User.Id, agentId, ct)) : Results.NotFound());
        app.MapPost("/api/agents/{agentId:guid}/skills/mine", async (Guid agentId,
            SkillLearningStore store, IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            await OwnsAgentAsync(configuration, identity.User.Id, agentId, ct)
                ? Results.Ok(await store.RequestHistoryAsync(identity.User.Id, agentId, ct)) : Results.NotFound());
    }

    private static async Task<bool> OwnsAgentAsync(IConfiguration configuration, Guid owner, Guid agent, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<IResult> ListAsync(Guid agentId, Guid? after, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);
            SELECT s.id,r.document->>'title',s.status,r.revision,s.retirement_reason
            FROM skills s JOIN LATERAL (SELECT document,revision FROM skill_revisions
                WHERE skill_id=s.id AND body IS NOT NULL ORDER BY revision DESC LIMIT 1) r ON true
            WHERE s.owner_user_id=@owner AND s.agent_id=@agent AND (@after::uuid IS NULL OR s.id>@after)
            ORDER BY s.id LIMIT 51;
            """, connection);
        command.Parameters.AddWithValue("owner", identity.User.Id); command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        if (!reader.GetBoolean(0)) return Results.NotFound();
        await reader.NextResultAsync(ct);
        var skills = new List<SkillSummary>();
        while (await reader.ReadAsync(ct)) skills.Add(new SkillSummary(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        var hasMore = skills.Count > 50;
        if (hasMore) skills.RemoveAt(50);
        return Results.Ok(new { skills, hasMore, nextCursor = hasMore ? (Guid?)skills[^1].Id : null });
    }

    private static async Task<IResult> DetailAsync(Guid agentId, Guid skillId, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT s.id,r.revision,r.content_hash,r.document::text,r.body,r.validation,s.status,s.retirement_reason
            FROM skills s JOIN LATERAL(SELECT * FROM skill_revisions WHERE skill_id=s.id AND body IS NOT NULL ORDER BY revision DESC LIMIT 1) r ON true
            WHERE s.owner_user_id=@owner AND s.agent_id=@agent AND s.id=@id;
            """, connection);
        command.Parameters.AddWithValue("owner", identity.User.Id); command.Parameters.AddWithValue("agent", agentId); command.Parameters.AddWithValue("id", skillId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.NotFound();
        return Results.Ok(new
        {
            id = reader.GetGuid(0),
            revision = reader.GetInt32(1),
            contentHash = reader.GetString(2),
            document = JsonSerializer.Deserialize<SkillDocument>(reader.GetString(3), SkillContract.Json),
            body = reader.GetString(4),
            validation = reader.GetString(5),
            status = reader.GetString(6),
            retirementReason = reader.IsDBNull(7) ? null : reader.GetString(7)
        });
    }

    private static async Task<IResult> ChangeAsync(Guid agentId, Guid skillId, bool delete, IConfiguration configuration,
        CurrentIdentity identity, RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var cancelled = new List<RunCancellationMutation>();
        if (delete)
        {
            // Lock affected conversations before cancelling their runs, matching execution admission.
            await using (var affected = new NpgsqlCommand("""
                SELECT c.id FROM conversations c WHERE c.owner_user_id=@owner AND c.agent_id=@agent
                  AND c.id IN (SELECT s.conversation_id FROM execution_scopes s
                    WHERE s.id IN (SELECT scope_id FROM skill_retaining_scopes(@owner,@agent,@id)))
                ORDER BY c.id FOR UPDATE;
                """, connection, transaction))
            {
                affected.Parameters.AddWithValue("owner", identity.User.Id); affected.Parameters.AddWithValue("agent", agentId); affected.Parameters.AddWithValue("id", skillId);
                await using var reader = await affected.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) { }
            }
            // Source correction and the withdrawal trigger take skill before run.
            // Once held, a newly selected lookup cannot publish another reference.
            await using (var skillLock = new NpgsqlCommand("SELECT id FROM skills WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent FOR UPDATE", connection, transaction))
            {
                skillLock.Parameters.AddWithValue("id", skillId);
                skillLock.Parameters.AddWithValue("owner", identity.User.Id);
                skillLock.Parameters.AddWithValue("agent", agentId);
                if (await skillLock.ExecuteScalarAsync(ct) is null) return Results.NotFound();
            }
            while (true)
            {
                var runIds = new List<Guid>();
                await using (var active = new NpgsqlCommand("""
                    SELECT r.id FROM runs r WHERE r.owner_user_id=@owner AND r.status IN ('queued','running')
                      AND r.execution_scope_id IN (SELECT scope_id FROM skill_retaining_scopes(@owner,@agent,@id)) ORDER BY r.id LIMIT 100;
                    """, connection, transaction))
                {
                    active.Parameters.AddWithValue("owner", identity.User.Id); active.Parameters.AddWithValue("agent", agentId); active.Parameters.AddWithValue("id", skillId);
                    await using var reader = await active.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct)) runIds.Add(reader.GetGuid(0));
                }
                if (runIds.Count == 0) break;
                foreach (var run in runIds)
                {
                    var mutation = await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction, identity.User.Id, run, ct, suppressAutonomousWakes: true);
                    if (mutation is not null) cancelled.Add(mutation);
                }
            }
        }
        var sql = delete ? "DELETE FROM skills WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent"
            : "UPDATE skills SET active_revision=NULL,status='retired',retirement_reason=COALESCE(retirement_reason,'operator') WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", identity.User.Id); command.Parameters.AddWithValue("agent", agentId); command.Parameters.AddWithValue("id", skillId);
        if (await command.ExecuteNonQueryAsync(ct) == 0) return Results.NotFound();
        await transaction.CommitAsync(ct);
        foreach (var mutation in cancelled)
        {
            if (mutation.StartedAt is not null) cancellations.Cancel(mutation.RunId);
            broadcaster.NotifyDurableStateChanged(identity.User.Id, mutation.ConversationId);
            broadcaster.Complete(identity.User.Id, mutation.ConversationId, mutation.RunId);
        }
        return Results.NoContent();
    }
    private sealed record SkillModeRequest(string Mode);
    private sealed record SkillActivationRequest(int ExpectedRevision);
    private sealed record SkillSummary(Guid Id, string Title, string Status, int Revision, string? RetirementReason);
}
