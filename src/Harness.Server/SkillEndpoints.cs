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
        app.MapGet("/api/skills", (Guid? after, string? status, string? query, string? origin, bool? attachable, IConfiguration configuration,
            CurrentIdentity identity, CancellationToken ct) => ListAsync(null, after, status, query, configuration, identity, ct, origin, attachable ?? false));
        app.MapPost("/api/skills", async (UserSkillRequest request, SkillStore store, CurrentIdentity identity, CancellationToken ct) =>
        {
            if (Invalid(request.Document) is { } invalid) return invalid;
            var created = await store.CreateUserSkillAsync(identity.User.Id, request.Document!, ct);
            return Results.Json(new { id = created.Id, revision = created.Revision }, statusCode: StatusCodes.Status201Created);
        });
        app.MapPut("/api/skills/{skillId:guid}", async (Guid skillId, UserSkillRequest request, SkillStore store, CurrentIdentity identity, CancellationToken ct) =>
        {
            if (request.ExpectedRevision is not > 0) return Results.BadRequest(new { error = "Expected revision must be positive." });
            if (Invalid(request.Document) is { } invalid) return invalid;
            var (outcome, revision) = await store.ReviseUserSkillAsync(identity.User.Id, skillId, request.ExpectedRevision.Value, request.Document!, ct);
            return outcome switch
            {
                SkillStore.UserSkillChange.NotFound => ApiErrors.NotFound("skill"),
                SkillStore.UserSkillChange.Conflict => Results.Conflict(new
                {
                    error = "This skill changed since you opened it (it was edited, retired or restored elsewhere). Reload it, then make your change again.",
                    code = "skill_revision_conflict",
                    revision
                }),
                _ => Results.Ok(new { id = skillId, revision, changed = outcome == SkillStore.UserSkillChange.Changed })
            };
        });
        app.MapPost("/api/skills/{skillId:guid}/restore", async (Guid skillId, SkillStore store, CurrentIdentity identity, CancellationToken ct) =>
            await store.RestoreUserSkillAsync(identity.User.Id, skillId, ct) ? Results.NoContent()
                : Results.Conflict(new { error = "Only a skill of your own that you retired, or a learned skill retired as unused or as a duplicate, can be restored.", code = "skill_not_restorable" }));
        app.MapPost("/api/skills/{skillId:guid}/keep", async (Guid skillId, SkillStore store, CurrentIdentity identity, CancellationToken ct) =>
            await store.KeepAsync(identity.User.Id, skillId, ct) is { } kept
                ? Results.Json(new { id = kept.Id, created = kept.Created }, statusCode: kept.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK)
                : ApiErrors.NotFound("learned skill"));
        app.MapGet("/api/skills/{skillId:guid}", (Guid skillId, IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            DetailAsync(null, skillId, configuration, identity, ct));
        app.MapPost("/api/skills/{skillId:guid}/activate", (Guid skillId, SkillActivationRequest request,
            SkillStore store, CurrentIdentity identity, CancellationToken ct) => ActivateAsync(null, skillId, request, store, identity, ct));
        app.MapPost("/api/skills/{skillId:guid}/retire", (Guid skillId, IConfiguration config, CurrentIdentity identity,
            RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct) =>
            ChangeAsync(null, skillId, false, config, identity, cancellations, broadcaster, ct));
        app.MapDelete("/api/skills/{skillId:guid}", (Guid skillId, IConfiguration config, CurrentIdentity identity,
            RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct) =>
            ChangeAsync(null, skillId, true, config, identity, cancellations, broadcaster, ct));
        app.MapGet("/api/skills/mining", (SkillLearningStore store, IProviderRegistryReader providers, ProviderAdapterCatalog adapters,
            CurrentIdentity identity, CancellationToken ct) => MiningAsync(null, store, providers, adapters, identity, ct));
        app.MapPost("/api/skills/mining/retry", (SkillLearningStore store, CurrentIdentity identity, CancellationToken ct) =>
            RetryAsync(null, store, identity, ct));
        app.MapPost("/api/skills/mine", (SkillLearningStore store, CurrentIdentity identity, CancellationToken ct) =>
            MineAsync(null, store, identity, ct));

        // Compatible URL aliases for existing integrations. The agent must be
        // owned, but it is not an access partition for published procedures.
        app.MapGet("/api/agents/{agentId:guid}/skills", ListAsync);
        app.MapGet("/api/agents/{agentId:guid}/skills/{skillId:guid}", DetailAsync);
        app.MapPost("/api/agents/{agentId:guid}/skills/{skillId:guid}/activate", ActivateAsync);
        app.MapPost("/api/agents/{agentId:guid}/skills/{skillId:guid}/retire",
            (Guid agentId, Guid skillId, IConfiguration config, CurrentIdentity identity, RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct) =>
                ChangeAsync(agentId, skillId, false, config, identity, cancellations, broadcaster, ct));
        app.MapDelete("/api/agents/{agentId:guid}/skills/{skillId:guid}",
            (Guid agentId, Guid skillId, IConfiguration config, CurrentIdentity identity, RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct) =>
                ChangeAsync(agentId, skillId, true, config, identity, cancellations, broadcaster, ct));
        app.MapGet("/api/agents/{agentId:guid}/skills/mining", async (Guid agentId,
            SkillLearningStore store, IProviderRegistryReader providers, ProviderAdapterCatalog adapters,
            IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            await OwnsAgentAsync(configuration, identity.User.Id, agentId, ct)
                ? await MiningAsync(agentId, store, providers, adapters, identity, ct) : ApiErrors.NotFound("agent"));
        app.MapPost("/api/agents/{agentId:guid}/skills/mining/retry", async (Guid agentId,
            SkillLearningStore store, IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            await OwnsAgentAsync(configuration, identity.User.Id, agentId, ct)
                ? await RetryAsync(agentId, store, identity, ct) : ApiErrors.NotFound("agent"));
        app.MapPost("/api/agents/{agentId:guid}/skills/mine", async (Guid agentId,
            SkillLearningStore store, IConfiguration configuration, CurrentIdentity identity, CancellationToken ct) =>
            await OwnsAgentAsync(configuration, identity.User.Id, agentId, ct)
                ? await MineAsync(agentId, store, identity, ct) : ApiErrors.NotFound("agent"));
    }

    private static async Task<IResult> ActivateAsync(Guid? agentId, Guid skillId, SkillActivationRequest request,
        SkillStore store, CurrentIdentity identity, CancellationToken ct)
    {
        if (request.ExpectedRevision <= 0) return Results.BadRequest(new { error = "Expected revision must be positive." });
        return await store.ActivateAsync(identity.User.Id, agentId, skillId, request.ExpectedRevision, ct) switch
        {
            SkillActivationOutcome.Activated => Results.NoContent(),
            SkillActivationOutcome.NotFound => ApiErrors.NotFound("skill"),
            _ => Results.Conflict(new { error = "Activation requires active skills mode and the current unexpired shadow revision." })
        };
    }
    // The readiness answer is the worker's own test, so "ready" here means a queued job would not fail for want of a provider.
    private static async Task<IResult> MiningAsync(Guid? sourceAgent, SkillLearningStore store, IProviderRegistryReader providers,
        ProviderAdapterCatalog adapters, CurrentIdentity identity, CancellationToken ct)
    {
        var provider = await providers.GetDefaultSkillLearningAsync(identity.User.Id, ct);
        return Results.Ok(await store.GetStatusAsync(identity.User.Id, sourceAgent, ct) with
        {
            LearningProviderReady = provider is not null && SkillLearningWorker.CanLearnWith(provider, adapters)
        });
    }
    private static async Task<IResult> RetryAsync(Guid? sourceAgent, SkillLearningStore store, CurrentIdentity identity, CancellationToken ct) =>
        Results.Ok(await store.RetryAsync(identity.User.Id, sourceAgent, ct));
    private static async Task<IResult> MineAsync(Guid? sourceAgent, SkillLearningStore store, CurrentIdentity identity, CancellationToken ct) =>
        Results.Ok(await store.RequestHistoryAsync(identity.User.Id, sourceAgent, ct));

    private static async Task<bool> OwnsAgentAsync(IConfiguration configuration, Guid owner, Guid agent, CancellationToken ct)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, owner, ct);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    internal const int MaximumListQueryCharacters = 160;

    // The same rules a learned skill meets, with more room (SkillContract.Render), named by the part they concern.
    private static IResult? Invalid(SkillDocument? document)
    {
        if (document is null) return Results.BadRequest(new { error = "A skill document is required." });
        try { SkillContract.Render(document, userWritten: true); return null; }
        catch (ArgumentException exception)
        {
            var field = exception.ParamName;
            return Results.BadRequest(new { error = exception.Message.Split(" (Parameter", 2)[0], field });
        }
    }

    // One page of the owner's library in title order (then id, so equal titles keep one order). `after` names the
    // last skill of the previous page; its current title is read here, so a cursor needs no other state. A cursor
    // skill deleted since then yields an empty final page. The counts cover the whole library, not the filter.
    // origin narrows to the owner's own skills ("user") or the learned ones, counts included; attachable keeps the
    // skills a message can carry (active or shadow), for the composer's picker. query keeps the skills whose title and
    // summary have every typed word (TypedWords).
    private static async Task<IResult> ListAsync(Guid? agentId, Guid? after, string? status, string? query, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken ct, string? origin = null, bool attachable = false)
    {
        if (status is not (null or "active" or "shadow" or "retired"))
            return Results.BadRequest(new { error = "Status must be active, shadow, or retired." });
        if (origin is not (null or "user" or "learned"))
            return Results.BadRequest(new { error = "Origin must be user or learned." });
        query = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        if (query is not null && (query.Length > MaximumListQueryCharacters || query.Contains('\0')))
            return Results.BadRequest(new { error = $"Search text may have at most {MaximumListQueryCharacters} characters." });
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, ct);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT @agent::uuid IS NULL OR EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);
            SELECT s.origin,s.status,count(*) FROM skills s WHERE s.owner_user_id=@owner
              AND EXISTS(SELECT 1 FROM skill_revisions r WHERE r.skill_id=s.id AND r.body IS NOT NULL) GROUP BY s.origin,s.status;
            WITH library AS (
                SELECT s.id,r.document->>'title' AS title,COALESCE(r.document->>'summary','') AS summary,s.status,r.revision,
                    s.retirement_reason,s.agent_id,origin.name AS origin_name,s.last_used_at,r.created_at AS revised_at,
                    CASE WHEN s.origin='learned' THEN GREATEST(s.last_used_at,s.activated_at)+make_interval(days => {StorageGovernanceStore.MinimumAgeDays}) END AS expires_at,
                    s.origin,octet_length(r.body) AS body_bytes,r.validation
                FROM skills s JOIN LATERAL (SELECT document,revision,created_at,body,validation FROM skill_revisions
                    WHERE skill_id=s.id AND body IS NOT NULL ORDER BY revision DESC LIMIT 1) r ON true
                LEFT JOIN agents origin ON origin.id=s.agent_id AND origin.owner_user_id=s.owner_user_id
                WHERE s.owner_user_id=@owner AND (@origin::text IS NULL OR s.origin=@origin))
            SELECT l.id,l.title,l.status,l.revision,l.retirement_reason,l.agent_id,l.origin_name,l.summary,l.last_used_at,l.revised_at,l.expires_at,l.origin,
                l.body_bytes,l.validation
            FROM library l
            WHERE (@status::text IS NULL OR l.status=@status) AND (NOT @attachable OR l.status IN ('active','shadow'))
              AND NOT EXISTS (SELECT 1 FROM unnest(@words) word WHERE strpos(lower(l.title || ' ' || l.summary),lower(word))=0)
              AND (@after::uuid IS NULL OR (lower(l.title),l.id)>(SELECT lower(c.title),c.id FROM library c WHERE c.id=@after))
            ORDER BY lower(l.title),l.id LIMIT 51;
            """, connection);
        command.Parameters.AddWithValue("owner", identity.User.Id); command.Parameters.AddWithValue("agent", NpgsqlDbType.Uuid, (object?)agentId ?? DBNull.Value);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Text, (object?)status ?? DBNull.Value);
        command.Parameters.AddWithValue("words", TypedWords.Of(query));
        command.Parameters.AddWithValue("origin", NpgsqlDbType.Text, (object?)origin ?? DBNull.Value);
        command.Parameters.AddWithValue("attachable", attachable);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("agent");
        await reader.NextResultAsync(ct);
        long active = 0, shadow = 0, retired = 0, user = 0, learned = 0;
        while (await reader.ReadAsync(ct))
        {
            var count = reader.GetInt64(2);
            if (reader.GetString(0) == "user") user += count; else learned += count;
            if (origin is not null && reader.GetString(0) != origin) continue;
            switch (reader.GetString(1))
            {
                case "active": active = count; break;
                case "shadow": shadow = count; break;
                default: retired = count; break;
            }
        }
        await reader.NextResultAsync(ct);
        var skills = new List<SkillSummary>();
        while (await reader.ReadAsync(ct)) skills.Add(new SkillSummary(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetDateTime(8), reader.GetDateTime(9),
            reader.IsDBNull(10) ? null : reader.GetDateTime(10), reader.GetString(11),
            SkillContextSession.DeliveredBytes(reader.GetGuid(0), reader.GetInt32(3), reader.GetString(13), reader.GetInt32(12))));
        var hasMore = skills.Count > 50;
        if (hasMore) skills.RemoveAt(50);
        // counts: by status within the origin asked for (all when none); originCounts: each tab's total.
        return Results.Ok(new
        {
            skills,
            hasMore,
            nextCursor = hasMore ? (Guid?)skills[^1].Id : null,
            counts = new { active, shadow, retired },
            originCounts = new { user, learned }
        });
    }

    private static async Task<IResult> DetailAsync(Guid? agentId, Guid skillId, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken ct)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, ct);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT s.id,r.revision,r.content_hash,r.document::text,r.body,r.validation,s.status,s.retirement_reason,s.agent_id,origin.name,s.origin
            FROM skills s JOIN LATERAL(SELECT * FROM skill_revisions WHERE skill_id=s.id AND body IS NOT NULL ORDER BY revision DESC LIMIT 1) r ON true
            LEFT JOIN agents origin ON origin.id=s.agent_id AND origin.owner_user_id=s.owner_user_id
            WHERE s.owner_user_id=@owner AND s.id=@id
              AND (@agent::uuid IS NULL OR EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner));
            """, connection);
        command.Parameters.AddWithValue("owner", identity.User.Id); command.Parameters.AddWithValue("agent", NpgsqlDbType.Uuid, (object?)agentId ?? DBNull.Value); command.Parameters.AddWithValue("id", skillId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return ApiErrors.NotFound("skill");
        return Results.Ok(new
        {
            id = reader.GetGuid(0),
            revision = reader.GetInt32(1),
            contentHash = reader.GetString(2),
            document = JsonSerializer.Deserialize<SkillDocument>(reader.GetString(3), SkillContract.Json),
            body = reader.GetString(4),
            validation = reader.GetString(5),
            status = reader.GetString(6),
            retirementReason = reader.IsDBNull(7) ? null : reader.GetString(7),
            originAgentId = reader.IsDBNull(8) ? (Guid?)null : reader.GetGuid(8),
            originAgentName = reader.IsDBNull(9) ? null : reader.GetString(9),
            origin = reader.GetString(10)
        });
    }

    private static async Task<IResult> ChangeAsync(Guid? agentId, Guid skillId, bool delete, IConfiguration configuration,
        CurrentIdentity identity, RunCancellationCoordinator cancellations, AssistantDeltaBroadcaster broadcaster, CancellationToken ct)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, ct);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (agentId is { } requestingAgent)
        {
            await using var owns = new NpgsqlCommand("SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner FOR KEY SHARE", connection, transaction);
            owns.Parameters.AddWithValue("agent", requestingAgent);
            owns.Parameters.AddWithValue("owner", identity.User.Id);
            if (await owns.ExecuteScalarAsync(ct) is null) return ApiErrors.NotFound("agent");
        }
        var cancelled = new List<RunCancellationMutation>();
        if (delete)
        {
            // Lock affected conversations before cancelling their runs, matching execution admission.
            await using (var affected = new NpgsqlCommand("""
                SELECT c.id FROM conversations c WHERE c.owner_user_id=@owner
                  AND c.id IN (SELECT s.conversation_id FROM execution_scopes s
                    WHERE s.id IN (SELECT scope_id FROM skill_retaining_scopes(@owner,@id)))
                ORDER BY c.id FOR UPDATE;
                """, connection, transaction))
            {
                affected.Parameters.AddWithValue("owner", identity.User.Id); affected.Parameters.AddWithValue("id", skillId);
                await using var reader = await affected.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) { }
            }
            // Source correction and the withdrawal trigger take skill before run.
            // Once held, a newly selected lookup cannot publish another reference.
            await using (var skillLock = new NpgsqlCommand("SELECT id FROM skills WHERE id=@id AND owner_user_id=@owner FOR UPDATE", connection, transaction))
            {
                skillLock.Parameters.AddWithValue("id", skillId);
                skillLock.Parameters.AddWithValue("owner", identity.User.Id);
                if (await skillLock.ExecuteScalarAsync(ct) is null) return ApiErrors.NotFound("skill");
            }
            // The runs this deletion stops say why, as those the withdrawal trigger stops do.
            string? title = null;
            var own = false;
            await using (var named = new NpgsqlCommand("""
                SELECT left(r.document->>'title',200),s.origin='user' FROM skills s LEFT JOIN LATERAL (SELECT document FROM skill_revisions
                    WHERE skill_id=s.id AND document IS NOT NULL ORDER BY revision DESC LIMIT 1) r ON true
                WHERE s.id=@id;
                """, connection, transaction))
            {
                named.Parameters.AddWithValue("id", skillId);
                await using var reader = await named.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct)) (title, own) = (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetBoolean(1));
            }
            var reason = SkillStore.DeletedSkillStopReason(title, own);
            // In the run lock order (created_at, id), as the withdrawal trigger and every other multi-run cancellation.
            while (true)
            {
                var runIds = new List<Guid>();
                await using (var active = new NpgsqlCommand("""
                    SELECT r.id FROM runs r WHERE r.owner_user_id=@owner AND r.status IN ('queued','running')
                      AND r.execution_scope_id IN (SELECT scope_id FROM skill_retaining_scopes(@owner,@id)) ORDER BY r.created_at,r.id LIMIT 100;
                    """, connection, transaction))
                {
                    active.Parameters.AddWithValue("owner", identity.User.Id); active.Parameters.AddWithValue("id", skillId);
                    await using var reader = await active.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct)) runIds.Add(reader.GetGuid(0));
                }
                if (runIds.Count == 0) break;
                foreach (var run in runIds)
                {
                    var mutation = await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction, identity.User.Id, run, ct, suppressAutonomousWakes: true, reason: reason);
                    if (mutation is not null) cancelled.Add(mutation);
                }
            }
        }
        var sql = delete ? "DELETE FROM skills WHERE id=@id AND owner_user_id=@owner"
            : "UPDATE skills SET active_revision=NULL,status='retired',retirement_reason=COALESCE(retirement_reason,'operator') WHERE id=@id AND owner_user_id=@owner";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", identity.User.Id); command.Parameters.AddWithValue("id", skillId);
        if (await command.ExecuteNonQueryAsync(ct) == 0) return ApiErrors.NotFound("skill");
        await transaction.CommitAsync(ct);
        foreach (var mutation in cancelled)
        {
            if (mutation.StartedAt is not null) cancellations.Cancel(mutation.RunId);
            broadcaster.NotifyDurableStateChanged(identity.User.Id, mutation.ConversationId);
            broadcaster.Complete(identity.User.Id, mutation.ConversationId, mutation.RunId);
        }
        return Results.NoContent();
    }
    internal sealed record SkillModeRequest(string Mode);
    internal sealed record SkillActivationRequest(int ExpectedRevision);
    // ExpiresAt is when the inactivity sweep may remove the skill unless a qualifying use renews it first.
    // ExpiresAt is null for the owner's own skills (origin "user"), which the sweep never removes. DeliveredBytes is what
    // the whole text takes in the model's input, headers included.
    private sealed record SkillSummary(Guid Id, string Title, string Status, int Revision, string? RetirementReason, Guid? OriginAgentId, string? OriginAgentName,
        string Summary, DateTime? LastUsedAt, DateTime RevisedAt, DateTime? ExpiresAt, string Origin, int DeliveredBytes);
    internal sealed record UserSkillRequest(SkillDocument? Document, int? ExpectedRevision = null);
}
