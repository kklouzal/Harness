using Npgsql;

// Scope identity is server-owned and survives schedule edits, follow-ups and stops.
internal static class ExecutionScopes
{
    // Used inside an owned conversation query; @scope_run is an optional run
    // selector. Explicit missing/foreign runs never fall back to another scope.
    internal const string ContextSelectionSql = """
        COALESCE(
            (SELECT execution_scope_id FROM runs
             WHERE id=@scope_run AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id),
            (SELECT execution_scope_id FROM runs
             WHERE @scope_run IS NULL AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id
             ORDER BY (status='running') DESC, created_at DESC, id DESC LIMIT 1),
            (SELECT id FROM execution_scopes
             WHERE @scope_run IS NULL AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id
               AND kind='ordinary'))
        """;

    internal const string MigrationSql = """
        CREATE TABLE IF NOT EXISTS execution_scopes (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            kind text NOT NULL CHECK (kind IN ('ordinary','isolated','legacy_unknown')),
            root_run_id uuid,
            autonomous_epoch bigint NOT NULL DEFAULT 0 CHECK (autonomous_epoch>=0),
            evidence_epoch bigint NOT NULL DEFAULT 0 CHECK (evidence_epoch>=0),
            context_reset_at timestamp with time zone,
            provider_continuation_id text,
            provider_continuation_fingerprint text,
            active_compaction_id uuid,
            UNIQUE(id,owner_user_id,conversation_id),
            FOREIGN KEY(conversation_id,owner_user_id) REFERENCES conversations(id,owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY(active_compaction_id,owner_user_id,conversation_id)
                REFERENCES conversation_compactions(id,owner_user_id,conversation_id),
            CHECK ((provider_continuation_id IS NULL AND provider_continuation_fingerprint IS NULL)
                OR (provider_continuation_id IS NOT NULL AND provider_continuation_fingerprint ~ '^[0-9a-f]{64}$'))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS execution_scopes_ordinary_idx
            ON execution_scopes(conversation_id) WHERE kind='ordinary';
        ALTER TABLE execution_scopes ADD COLUMN IF NOT EXISTS context_reset_at timestamp with time zone;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS execution_scope_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS autonomous_epoch bigint NOT NULL DEFAULT 0;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS request_resume_run_id uuid;
        ALTER TABLE conversation_wakes ADD COLUMN IF NOT EXISTS execution_scope_id uuid;
        ALTER TABLE messages ADD COLUMN IF NOT EXISTS execution_scope_id uuid;

        -- Skip migrated scopes before INSERT: BEFORE triggers run even when
        -- ON CONFLICT would discard the fresh identity and its compaction pointer.
        INSERT INTO execution_scopes(owner_user_id,conversation_id,kind,evidence_epoch,
            provider_continuation_id,provider_continuation_fingerprint,active_compaction_id)
        SELECT owner_user_id,id,'ordinary',goal_ledger_evidence_version,
            CASE WHEN EXISTS(SELECT 1 FROM cron_job_runs cr WHERE cr.conversation_id=conversations.id
                AND NOT EXISTS(SELECT 1 FROM conversation_goal_ledger_updates gl WHERE gl.run_id=cr.run_id AND NOT gl.isolated)) THEN NULL ELSE provider_continuation_id END,
            CASE WHEN EXISTS(SELECT 1 FROM cron_job_runs cr WHERE cr.conversation_id=conversations.id
                AND NOT EXISTS(SELECT 1 FROM conversation_goal_ledger_updates gl WHERE gl.run_id=cr.run_id AND NOT gl.isolated)) THEN NULL ELSE provider_continuation_fingerprint END,
            CASE WHEN EXISTS(SELECT 1 FROM cron_job_runs cr WHERE cr.conversation_id=conversations.id
                AND NOT EXISTS(SELECT 1 FROM conversation_goal_ledger_updates gl WHERE gl.run_id=cr.run_id AND NOT gl.isolated)) THEN NULL ELSE active_compaction_id END
        FROM conversations
        WHERE NOT EXISTS (SELECT 1 FROM execution_scopes scope
            WHERE scope.conversation_id=conversations.id AND scope.kind='ordinary')
        ON CONFLICT (conversation_id) WHERE kind='ordinary' DO NOTHING;

        -- A mutable cron setting cannot establish historical isolation. Retain
        -- unproven occurrences separately; a new known occurrence can resume work.
        INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
        SELECT r.id,r.owner_user_id,r.conversation_id,
            CASE WHEN EXISTS (SELECT 1 FROM conversation_goal_ledger_updates gl
                WHERE gl.run_id=r.id AND gl.isolated) THEN 'isolated' ELSE 'legacy_unknown' END,r.id
        FROM runs r WHERE r.execution_scope_id IS NULL
            AND EXISTS (SELECT 1 FROM cron_job_runs cr WHERE cr.run_id=r.id)
            AND NOT EXISTS (SELECT 1 FROM conversation_goal_ledger_updates gl WHERE gl.run_id=r.id AND NOT gl.isolated)
        ON CONFLICT (id) DO NOTHING;
        UPDATE runs r SET execution_scope_id=CASE
            WHEN EXISTS (SELECT 1 FROM execution_scopes s WHERE s.id=r.id) THEN r.id
            ELSE (SELECT id FROM execution_scopes s WHERE s.conversation_id=r.conversation_id AND s.kind='ordinary') END
        WHERE execution_scope_id IS NULL;
        UPDATE runs r SET status='failed',completed_at=GREATEST(clock_timestamp(),COALESCE(started_at,created_at)),
            error='Historical scheduled occurrence isolation cannot be established. Start a new occurrence explicitly.'
        WHERE status='queued' AND EXISTS(SELECT 1 FROM execution_scopes scope
            WHERE scope.id=r.execution_scope_id AND scope.kind='legacy_unknown');
        UPDATE messages m SET execution_scope_id=COALESCE(
            (SELECT execution_scope_id FROM runs WHERE id=m.run_id),
            (SELECT id FROM execution_scopes WHERE conversation_id=m.conversation_id AND kind='ordinary'))
        WHERE execution_scope_id IS NULL;
        UPDATE conversation_goal_ledger_updates gl SET execution_scope_id=r.execution_scope_id
            FROM runs r WHERE r.id=gl.run_id AND gl.execution_scope_id IS NULL;
        ALTER TABLE messages ALTER COLUMN execution_scope_id SET NOT NULL;
        CREATE INDEX IF NOT EXISTS messages_execution_scope_idx ON messages(execution_scope_id,created_at,id);
        ALTER TABLE runs ALTER COLUMN execution_scope_id SET NOT NULL;
        CREATE INDEX IF NOT EXISTS runs_execution_scope_idx ON runs(execution_scope_id,created_at,id);
        DO $scope_constraints$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='runs'::regclass AND conname='runs_execution_scope_fk') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_execution_scope_fk
                    FOREIGN KEY(execution_scope_id,owner_user_id,conversation_id)
                    REFERENCES execution_scopes(id,owner_user_id,conversation_id);
                ALTER TABLE messages ADD CONSTRAINT messages_execution_scope_fk
                    FOREIGN KEY(execution_scope_id,owner_user_id,conversation_id)
                    REFERENCES execution_scopes(id,owner_user_id,conversation_id);
                ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_execution_scope_fk
                    FOREIGN KEY(execution_scope_id,owner_user_id,conversation_id)
                    REFERENCES execution_scopes(id,owner_user_id,conversation_id);
            END IF;
        END $scope_constraints$;

        DO $scope_root_constraints$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='execution_scopes'::regclass
                AND conname='execution_scopes_root_shape_check') THEN
                ALTER TABLE execution_scopes ADD CONSTRAINT execution_scopes_root_shape_check CHECK (
                    (kind='ordinary' AND root_run_id IS NULL) OR (kind<>'ordinary' AND root_run_id IS NOT NULL));
                ALTER TABLE execution_scopes ADD CONSTRAINT execution_scopes_root_fk
                    FOREIGN KEY(root_run_id,owner_user_id,conversation_id)
                    REFERENCES runs(id,owner_user_id,conversation_id) DEFERRABLE INITIALLY DEFERRED;
                IF EXISTS(SELECT 1 FROM execution_scopes scope JOIN runs root ON root.id=scope.root_run_id
                    WHERE root.execution_scope_id<>scope.id) THEN
                    RAISE EXCEPTION 'Historical occurrence root does not belong to its scope' USING ERRCODE='23514';
                END IF;
            END IF;
        END $scope_root_constraints$;
        CREATE OR REPLACE FUNCTION harness_validate_scope_root() RETURNS trigger LANGUAGE plpgsql AS $scope_root$
        BEGIN
            IF EXISTS(SELECT 1 FROM execution_scopes scope JOIN runs root ON root.id=scope.root_run_id
                WHERE scope.id=NEW.id AND root.execution_scope_id<>scope.id) THEN
                RAISE EXCEPTION 'Occurrence root must belong to its execution scope' USING ERRCODE='23514';
            END IF;
            RETURN NULL;
        END $scope_root$;
        DROP TRIGGER IF EXISTS harness_validate_scope_root_trigger ON execution_scopes;
        CREATE CONSTRAINT TRIGGER harness_validate_scope_root_trigger AFTER INSERT ON execution_scopes
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION harness_validate_scope_root();

        CREATE OR REPLACE FUNCTION harness_validate_scope() RETURNS trigger LANGUAGE plpgsql AS $validate_scope$
        BEGIN
            IF TG_OP='UPDATE' AND (NEW.id IS DISTINCT FROM OLD.id OR NEW.owner_user_id IS DISTINCT FROM OLD.owner_user_id
                OR NEW.conversation_id IS DISTINCT FROM OLD.conversation_id OR NEW.kind IS DISTINCT FROM OLD.kind
                OR NEW.root_run_id IS DISTINCT FROM OLD.root_run_id) THEN
                RAISE EXCEPTION 'Execution scope identity is immutable' USING ERRCODE='23514';
            END IF;
            IF NEW.active_compaction_id IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM conversation_compactions cc LEFT JOIN runs r ON r.id=cc.trigger_run_id
                WHERE cc.id=NEW.active_compaction_id AND cc.owner_user_id=NEW.owner_user_id
                    AND cc.conversation_id=NEW.conversation_id AND cc.status='succeeded'
                    AND (r.execution_scope_id=NEW.id OR (cc.trigger_run_id IS NULL AND NEW.kind='ordinary'))) THEN
                RAISE EXCEPTION 'Active compaction must be succeeded and belong to this execution scope' USING ERRCODE='23514';
            END IF;
            RETURN NEW;
        END $validate_scope$;
        DROP TRIGGER IF EXISTS harness_validate_scope_trigger ON execution_scopes;
        CREATE TRIGGER harness_validate_scope_trigger BEFORE INSERT OR UPDATE ON execution_scopes
            FOR EACH ROW EXECUTE FUNCTION harness_validate_scope();

        CREATE OR REPLACE FUNCTION harness_create_ordinary_scope() RETURNS trigger LANGUAGE plpgsql AS $ordinary$
        BEGIN
            INSERT INTO execution_scopes(owner_user_id,conversation_id,kind)
                VALUES(NEW.owner_user_id,NEW.id,'ordinary');
            RETURN NEW;
        END $ordinary$;
        DROP TRIGGER IF EXISTS harness_create_ordinary_scope_trigger ON conversations;
        CREATE TRIGGER harness_create_ordinary_scope_trigger AFTER INSERT ON conversations
            FOR EACH ROW EXECUTE FUNCTION harness_create_ordinary_scope();

        CREATE OR REPLACE FUNCTION harness_invalidate_scope_provider() RETURNS trigger LANGUAGE plpgsql AS $provider_scope$
        BEGIN
            IF NEW.provider_id IS DISTINCT FROM OLD.provider_id OR NEW.selected_model IS DISTINCT FROM OLD.selected_model THEN
                UPDATE execution_scopes SET provider_continuation_id=NULL,provider_continuation_fingerprint=NULL
                    WHERE conversation_id=NEW.id AND owner_user_id=NEW.owner_user_id;
            END IF;
            RETURN NEW;
        END $provider_scope$;
        DROP TRIGGER IF EXISTS harness_invalidate_scope_provider_trigger ON conversations;
        CREATE TRIGGER harness_invalidate_scope_provider_trigger AFTER UPDATE OF provider_id,selected_model ON conversations
            FOR EACH ROW EXECUTE FUNCTION harness_invalidate_scope_provider();

        CREATE OR REPLACE FUNCTION harness_assign_execution_scope() RETURNS trigger LANGUAGE plpgsql AS $scope$
        BEGIN
            IF TG_OP='UPDATE' THEN
                IF NEW.execution_scope_id IS DISTINCT FROM OLD.execution_scope_id
                    OR NEW.autonomous_epoch IS DISTINCT FROM OLD.autonomous_epoch
                    OR NEW.request_answer_to_question_id IS DISTINCT FROM OLD.request_answer_to_question_id
                    OR NEW.request_resume_run_id IS DISTINCT FROM OLD.request_resume_run_id THEN
                    RAISE EXCEPTION 'Run execution scope and authority are immutable' USING ERRCODE='23514';
                END IF;
                RETURN NEW;
            END IF;
            IF NEW.execution_scope_id IS NULL THEN
                INSERT INTO execution_scopes(owner_user_id,conversation_id,kind)
                    VALUES(NEW.owner_user_id,NEW.conversation_id,'ordinary')
                    ON CONFLICT(conversation_id) WHERE kind='ordinary' DO NOTHING;
                SELECT id,autonomous_epoch INTO NEW.execution_scope_id,NEW.autonomous_epoch
                    FROM execution_scopes WHERE conversation_id=NEW.conversation_id AND kind='ordinary';
            ELSE
                SELECT autonomous_epoch INTO NEW.autonomous_epoch FROM execution_scopes
                    WHERE id=NEW.execution_scope_id AND owner_user_id=NEW.owner_user_id
                        AND conversation_id=NEW.conversation_id;
            END IF;
            RETURN NEW;
        END $scope$;
        DROP TRIGGER IF EXISTS harness_assign_execution_scope_trigger ON runs;
        CREATE TRIGGER harness_assign_execution_scope_trigger BEFORE INSERT OR UPDATE OF execution_scope_id,autonomous_epoch,request_answer_to_question_id,request_resume_run_id
            ON runs FOR EACH ROW EXECUTE FUNCTION harness_assign_execution_scope();

        CREATE OR REPLACE FUNCTION harness_assign_message_scope() RETURNS trigger LANGUAGE plpgsql AS $message_scope$
        BEGIN
            IF NEW.run_id IS NOT NULL THEN
                SELECT execution_scope_id INTO NEW.execution_scope_id FROM runs WHERE id=NEW.run_id;
            ELSE
                SELECT id INTO NEW.execution_scope_id FROM execution_scopes
                    WHERE conversation_id=NEW.conversation_id AND kind='ordinary';
            END IF;
            RETURN NEW;
        END $message_scope$;
        DROP TRIGGER IF EXISTS harness_assign_message_scope_trigger ON messages;
        CREATE TRIGGER harness_assign_message_scope_trigger BEFORE INSERT OR UPDATE OF run_id ON messages
            FOR EACH ROW EXECUTE FUNCTION harness_assign_message_scope();

        CREATE OR REPLACE FUNCTION harness_assign_wake_scope() RETURNS trigger LANGUAGE plpgsql AS $wake_scope$
        BEGIN
            IF NEW.execution_scope_id IS NULL THEN
                SELECT r.execution_scope_id INTO NEW.execution_scope_id FROM runs r
                WHERE r.owner_user_id=NEW.owner_user_id AND r.conversation_id=NEW.conversation_id
                    AND r.id=CASE NEW.kind
                        WHEN 'timer' THEN (SELECT run_id FROM tool_executions WHERE id=NEW.source_id)
                        WHEN 'exec_job' THEN (SELECT COALESCE(task.parent_run_id, job.originating_run_id)
                            FROM exec_jobs job LEFT JOIN subagent_tasks task
                                ON task.id=job.originating_run_id AND task.owner_user_id=job.owner_user_id
                                AND task.parent_conversation_id=NEW.conversation_id
                            WHERE job.id=NEW.source_id AND job.owner_user_id=NEW.owner_user_id
                              AND (job.conversation_id=NEW.conversation_id OR task.id IS NOT NULL))
                        WHEN 'runtime' THEN NEW.source_id
                        WHEN 'subagent' THEN (SELECT task.parent_run_id FROM subagent_tasks task
                            WHERE task.id=NEW.source_id AND task.owner_user_id=NEW.owner_user_id
                              AND task.parent_conversation_id=NEW.conversation_id) END;
                IF NEW.execution_scope_id IS NULL AND NEW.kind='runtime' THEN
                    SELECT id INTO NEW.execution_scope_id FROM execution_scopes
                        WHERE conversation_id=NEW.conversation_id AND owner_user_id=NEW.owner_user_id AND kind='ordinary';
                END IF;
            END IF;
            RETURN NEW;
        END $wake_scope$;
        DROP TRIGGER IF EXISTS harness_assign_wake_scope_trigger ON conversation_wakes;
        CREATE TRIGGER harness_assign_wake_scope_trigger BEFORE INSERT OR UPDATE OF execution_scope_id
            ON conversation_wakes FOR EACH ROW EXECUTE FUNCTION harness_assign_wake_scope();
        UPDATE conversation_wakes SET execution_scope_id=NULL WHERE execution_scope_id IS NULL;
        """;

    internal static async Task MigrateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(MigrationSql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
