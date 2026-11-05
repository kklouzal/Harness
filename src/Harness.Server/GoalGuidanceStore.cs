using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

// One bounded delivery window per immutable execution scope. This is not a
// second goal ledger or transcript: it stores only guidance and its receipts.
internal sealed class GoalGuidanceStore(string connectionString)
{
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS goal_guidance_contexts (
            scope_id uuid PRIMARY KEY REFERENCES execution_scopes(id) ON DELETE CASCADE,
            version bigint NOT NULL CHECK(version > 0),
            payload jsonb NOT NULL CHECK(jsonb_typeof(payload)='object' AND octet_length(payload::text)<=4194304),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE OR REPLACE FUNCTION harness_invalidate_goal_guidance() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF NEW.evidence_epoch IS DISTINCT FROM OLD.evidence_epoch THEN
                DELETE FROM goal_guidance_contexts WHERE scope_id=NEW.id;
            END IF;
            RETURN NEW;
        END $body$;
        DROP TRIGGER IF EXISTS harness_goal_guidance_epoch ON execution_scopes;
        CREATE TRIGGER harness_goal_guidance_epoch AFTER UPDATE OF evidence_epoch ON execution_scopes
            FOR EACH ROW EXECUTE FUNCTION harness_invalidate_goal_guidance();
        """;

    internal async Task<GoalGuidanceLoad> LoadAsync(Guid owner, Guid run, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT scope.id,scope.evidence_epoch,COALESCE(delivery.version,0),delivery.payload::text,
                   goals.semantic_revision,latest.revision,latest.ledger::text,
                   COALESCE(goals.accepted_epoch=scope.evidence_epoch
                     AND goals.dirty_generation=goals.observed_generation AND goals.initialized,FALSE),
                   anchor.id,COALESCE(anchor.is_user,FALSE),
                   COALESCE((SELECT jsonb_agg(jsonb_build_object('id',node.id,'state',node.state) ORDER BY node.alias)
                       FROM goal_nodes node WHERE node.scope_id=scope.id AND node.state IN ('satisfied','cancelled')
                         AND EXISTS(SELECT 1 FROM jsonb_array_elements(COALESCE(delivery.payload->'delivered'->'goals','[]'::jsonb)) old_goal
                             WHERE old_goal->>'id'=node.id::text AND old_goal->>'state' IS DISTINCT FROM node.state)), '[]'::jsonb)::text
            FROM runs run JOIN execution_scopes scope ON scope.id=run.execution_scope_id
            LEFT JOIN goal_ledgers goals ON goals.scope_id=scope.id
            LEFT JOIN goal_guidance_contexts delivery ON delivery.scope_id=scope.id
            LEFT JOIN LATERAL (
                SELECT revision,ledger FROM conversation_goal_ledger_updates
                WHERE execution_scope_id=scope.id AND owner_user_id=@owner
                  AND status='succeeded' AND evidence_version=scope.evidence_epoch
                ORDER BY revision DESC LIMIT 1
            ) latest ON TRUE
            LEFT JOIN LATERAL (
                SELECT id,is_user FROM (
                    SELECT id,run_sequence,role='user' AS is_user FROM messages WHERE run_id=run.id AND role IN ('user','assistant')
                    UNION ALL SELECT id,run_sequence,FALSE FROM tool_executions WHERE run_id=run.id AND completed_at IS NOT NULL
                ) evidence ORDER BY run_sequence DESC,id DESC LIMIT 1
            ) anchor ON TRUE
            WHERE run.id=@run AND run.owner_user_id=@owner AND scope.owner_user_id=@owner AND scope.kind<>'legacy_unknown';
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("run", run);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new GoalGuidanceChangedException();
        var scope = reader.GetGuid(0);
        var epoch = reader.GetInt64(1);
        var state = reader.IsDBNull(3) ? null : Parse(reader.GetString(3));
        // A stale row left by a concurrent initialization cannot be a current
        // retention/diff authority, even if a source mutation won its race.
        if (state?.Epoch != epoch) state = null;
        var current = reader.GetBoolean(7) && !reader.IsDBNull(6) && !reader.IsDBNull(4)
            ? new GoalGuidanceSource(scope, epoch, reader.GetInt64(4), reader.GetInt64(5),
                GoalLedgerContract.ParseStored(reader.GetString(6)),
                JsonSerializer.Deserialize<GoalGuidanceTerminal[]>(reader.GetString(10), GoalGuidance.Json) ?? []) : null;
        return new(scope, epoch, reader.GetInt64(2), state, current, reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetBoolean(9));
    }

    internal static async Task<GoalGuidanceState?> ReadAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid owner, Guid scope, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT delivery.payload::text FROM goal_guidance_contexts delivery
            JOIN execution_scopes scope ON scope.id=delivery.scope_id
            WHERE scope.id=@scope AND scope.owner_user_id=@owner AND scope.kind<>'legacy_unknown'
              AND delivery.payload->>'epoch'=scope.evidence_epoch::text;
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is string json ? Parse(json) : null;
    }

    // A single conditional write advances one delivery version. The short write
    // never holds a transaction while counting or contacting a model. Epoch
    // invalidation/deletion either wins before this predicate or removes the row
    // afterward. No hidden source archive or foreign-owner read is possible.
    internal async Task<long> SaveAsync(Guid owner, Guid run, Guid scope, long epoch, long version,
        GoalGuidanceState state, long? requiredGoalRevision, CancellationToken token)
    {
        Validate(state);
        var json = JsonSerializer.Serialize(state, GoalGuidance.Json);
        if (Encoding.UTF8.GetByteCount(json) > GoalGuidance.MaximumStateBytes)
            throw new GoalGuidanceChangedException();
        const string authority = """
            EXISTS(SELECT 1 FROM runs run JOIN execution_scopes scope ON scope.id=run.execution_scope_id
                WHERE run.id=@run AND run.owner_user_id=@owner AND run.status='running'
                  AND scope.id=@scope AND scope.owner_user_id=@owner AND scope.kind<>'legacy_unknown' AND scope.evidence_epoch=@epoch
                  AND (@goal_revision::bigint IS NULL OR EXISTS(SELECT 1 FROM goal_ledgers goals
                    WHERE goals.scope_id=scope.id AND goals.semantic_revision=@goal_revision
                      AND goals.accepted_epoch=scope.evidence_epoch
                      AND goals.dirty_generation=goals.observed_generation)))
            """;
        var sql = version == 0 ? $"""
            INSERT INTO goal_guidance_contexts(scope_id,version,payload)
            SELECT @scope,1,@payload WHERE {authority}
            ON CONFLICT(scope_id) DO NOTHING RETURNING version;
            """ : $"""
            UPDATE goal_guidance_contexts SET payload=@payload,version=version+1,updated_at=clock_timestamp()
            WHERE scope_id=@scope AND version=@version AND {authority}
            RETURNING version;
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Serialize only this small write against evidence-epoch invalidation.
        // SHARE conflicts with a non-key epoch UPDATE, unlike KEY SHARE. The
        // invalidation trigger either deletes this commit afterward or this
        // recheck sees the newer epoch and stores nothing. No source rows/model
        // calls are held while this lock is owned.
        await using (var fence = new NpgsqlCommand("""
            SELECT id FROM execution_scopes WHERE id=@scope AND owner_user_id=@owner
              AND evidence_epoch=@epoch FOR SHARE;
            """, connection, transaction))
        {
            fence.Parameters.AddWithValue("scope", scope);
            fence.Parameters.AddWithValue("owner", owner);
            fence.Parameters.AddWithValue("epoch", epoch);
            if (await fence.ExecuteScalarAsync(token) is not Guid) throw new GoalGuidanceChangedException();
        }
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("epoch", epoch);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, json);
        command.Parameters.AddWithValue("goal_revision", NpgsqlDbType.Bigint, (object?)requiredGoalRevision ?? DBNull.Value);
        var saved = await command.ExecuteScalarAsync(token) is long result ? result : throw new GoalGuidanceChangedException();
        await transaction.CommitAsync(token);
        return saved;
    }

    // Recheck immediately before additive input. This is admission authority,
    // not a distributed transaction with the provider or a rollback of old tools.
    internal async Task<bool> IsCurrentAsync(Guid owner, Guid run, Guid scope, long epoch,
        long revision, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM runs run JOIN execution_scopes scope ON scope.id=run.execution_scope_id
                JOIN goal_ledgers goals ON goals.scope_id=scope.id
                WHERE run.id=@run AND run.owner_user_id=@owner AND run.status='running'
                  AND scope.id=@scope AND scope.kind<>'legacy_unknown' AND scope.evidence_epoch=@epoch
                  AND goals.semantic_revision=@revision AND goals.accepted_epoch=scope.evidence_epoch
                  AND goals.dirty_generation=goals.observed_generation);
            """, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("scope", scope); command.Parameters.AddWithValue("epoch", epoch);
        command.Parameters.AddWithValue("revision", revision);
        return await command.ExecuteScalarAsync(token) is true;
    }

    internal static GoalGuidanceState Parse(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > GoalGuidance.MaximumStateBytes) throw new GoalGuidanceChangedException();
        var state = JsonSerializer.Deserialize<GoalGuidanceState>(json, GoalGuidance.Json)
            ?? throw new GoalGuidanceChangedException();
        Validate(state);
        return state;
    }

    internal static void Validate(GoalGuidanceState state)
    {
        static bool ValidFrame(GoalGuidanceFrame? frame) => frame is not null && frame.Id != Guid.Empty
            && frame.AnchorId != Guid.Empty && frame.Revision >= 0 && frame.Cost >= 0
            && frame.Unit is "tokens" or "utf8_bytes" && !string.IsNullOrWhiteSpace(frame.Content)
            && TextBounds.IsPersistable(frame.Content)
            && Encoding.UTF8.GetByteCount(frame.Content) <= GoalGuidance.MaximumFrameBytes;
        static bool ValidView(Guid[]? ids, GoalLedger? ledger) => ids is null
            || ledger is { Goals: not null } && ledger.Goals.All(goal => goal is not null)
                && ids.Length <= PersistentGoalProjection.MaximumGoals
                && ids.All(id => id != Guid.Empty) && ids.Distinct().Count() == ids.Length
                && ids.All(id => ledger.Goals.Any(goal => goal.Id == id));
        if (state.WindowId == Guid.Empty || string.IsNullOrEmpty(state.Key) || state.Key.Length > 128 || state.Epoch < 0
            || state.RoutineUsed is < 0 or > GoalGuidance.RoutineAllowance
            || state.Unit is not ("tokens" or "utf8_bytes")
            || !ValidView(state.DeliveredViewGoalIds, state.Delivered) || state.Frames is null || state.Frames.Length > GoalGuidance.MaximumFrames
            || state.Frames.Any(frame => !ValidFrame(frame))
            || state.Frames.Select(frame => frame.Id).Distinct().Count() != state.Frames.Length
            || state.Frames.Sum(frame => Encoding.UTF8.GetByteCount(frame.Content)) > GoalGuidance.MaximumRetainedBytes
            || state.Pending is { } pending && (!ValidFrame(pending.Frame) || pending.Ledger is null
                || !ValidView(pending.ViewGoalIds, pending.Ledger)
                || !pending.Frame.Critical && pending.Frame.Cost > GoalGuidance.RoutineAllowance - state.RoutineUsed
                || state.Frames.Length >= GoalGuidance.MaximumFrames || state.Frames.Any(frame => frame.Id == pending.Frame.Id)
                || state.Frames.Sum(frame => Encoding.UTF8.GetByteCount(frame.Content))
                   + Encoding.UTF8.GetByteCount(pending.Frame.Content) > GoalGuidance.MaximumRetainedBytes))
            throw new GoalGuidanceChangedException();
    }

    internal static GoalGuidanceStatus Status(GoalGuidanceState state) => new(state.Status, state.WindowId.ToString(),
        state.ObservedRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        state.DeliveredRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture), state.DeliveredAt,
        state.Frames.Sum(f => Encoding.UTF8.GetByteCount(f.Content))
            + (state.Pending is { } p ? Encoding.UTF8.GetByteCount(p.Frame.Content) : 0),
        state.RoutineUsed + (state.Pending is { Frame.Critical: false } routine ? routine.Frame.Cost : 0),
        state.Unit, state.RetentionUnknown);
}
internal sealed record GoalGuidanceSource(Guid ScopeId, long Epoch, long SemanticRevision, long ObservationRevision, GoalLedger Ledger, IReadOnlyList<GoalGuidanceTerminal> TerminalStates);
internal sealed record GoalGuidanceLoad(Guid ScopeId, long Epoch, long Version, GoalGuidanceState? State, GoalGuidanceSource? Current, Guid? AnchorId, bool AnchorIsUser);
internal sealed class GoalGuidanceChangedException() : Exception("Goal guidance state changed or was unavailable; no delivery is confirmed.");
