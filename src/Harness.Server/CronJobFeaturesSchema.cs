/// <summary>
/// Schema 18 (docs/execution.md#cron-and-isolated-occurrences): a cron job can be paused, can follow a calendar schedule
/// (a time of day on chosen weekdays, in the instance's time zone) instead of an interval, and can deliver each run's
/// reply to the conversation or channel that created it. Applied after schema 17's step; idempotent. Schema 32
/// (<see cref="DeliveryBindingSql"/>) lets a job deliver to a chosen channel binding instead.
/// </summary>
internal static class CronJobFeaturesSchema
{
    internal const string SchemaSql = """
        ALTER TABLE cron_jobs
            ADD COLUMN IF NOT EXISTS paused_at timestamp with time zone,
            -- A calendar schedule; both NULL is an interval schedule (interval_seconds). weekdays: bit 0 Monday .. bit 6 Sunday.
            ADD COLUMN IF NOT EXISTS local_time time,
            ADD COLUMN IF NOT EXISTS weekdays smallint,
            -- Where the job was created: the conversation and, for a channel conversation, the inbound event whose address
            -- (channel, thread or direct peer) its results are posted to.
            ADD COLUMN IF NOT EXISTS origin_conversation_id uuid,
            ADD COLUMN IF NOT EXISTS origin_event_id uuid,
            ADD COLUMN IF NOT EXISTS deliver_to_origin boolean NOT NULL DEFAULT false;
        DO $cron$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'cron_jobs_calendar_check' AND conrelid = 'cron_jobs'::regclass) THEN
                ALTER TABLE cron_jobs ADD CONSTRAINT cron_jobs_calendar_check CHECK (
                    (local_time IS NULL AND weekdays IS NULL) OR (local_time IS NOT NULL AND weekdays IS NOT NULL AND weekdays BETWEEN 1 AND 127));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'cron_jobs_origin_conversation_fkey' AND conrelid = 'cron_jobs'::regclass) THEN
                ALTER TABLE cron_jobs ADD CONSTRAINT cron_jobs_origin_conversation_fkey
                    FOREIGN KEY (origin_conversation_id) REFERENCES conversations (id) ON DELETE SET NULL;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'cron_jobs_origin_event_fkey' AND conrelid = 'cron_jobs'::regclass) THEN
                ALTER TABLE cron_jobs ADD CONSTRAINT cron_jobs_origin_event_fkey
                    FOREIGN KEY (origin_event_id) REFERENCES channel_inbound_events (id) ON DELETE SET NULL;
            END IF;
        END $cron$;
        CREATE INDEX IF NOT EXISTS cron_jobs_origin_conversation_idx ON cron_jobs (origin_conversation_id) WHERE origin_conversation_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS cron_jobs_origin_event_idx ON cron_jobs (origin_event_id) WHERE origin_event_id IS NOT NULL;

        -- What became of a run's reply (CronDelivery): NULL until decided, and for ever for a job that does not deliver.
        ALTER TABLE cron_job_runs
            ADD COLUMN IF NOT EXISTS delivery text,
            ADD COLUMN IF NOT EXISTS delivery_detail text,
            ADD COLUMN IF NOT EXISTS delivered_at timestamp with time zone;
        DO $cron$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'cron_job_runs_delivery_check' AND conrelid = 'cron_job_runs'::regclass) THEN
                ALTER TABLE cron_job_runs ADD CONSTRAINT cron_job_runs_delivery_check CHECK (
                    (delivery IS NULL OR delivery IN ('delivered', 'nothing', 'unavailable'))
                    AND (delivery_detail IS NULL OR char_length(delivery_detail) <= 500)
                    AND (delivered_at IS NULL) = (delivery IS NULL));
            END IF;
        END $cron$;

        -- A scheduled job's result is a channel message no inbound event asked for at that moment: it names the cron run it
        -- reports instead of a source event, and takes the lineage of its binding's route as it is when the row is written
        -- (below), so the claim's lineage check, the reply age limit and the per-address order apply to it unchanged.
        ALTER TABLE channel_outbox ALTER COLUMN source_event_id DROP NOT NULL;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS source_cron_run_id uuid;
        DO $cron$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'channel_outbox_source_cron_run_fkey' AND conrelid = 'channel_outbox'::regclass) THEN
                ALTER TABLE channel_outbox ADD CONSTRAINT channel_outbox_source_cron_run_fkey
                    FOREIGN KEY (source_cron_run_id) REFERENCES runs (id) ON DELETE CASCADE;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'channel_outbox_source_check' AND conrelid = 'channel_outbox'::regclass) THEN
                ALTER TABLE channel_outbox ADD CONSTRAINT channel_outbox_source_check CHECK (
                    (source_event_id IS NOT NULL) <> (source_cron_run_id IS NOT NULL)
                    AND (source_cron_run_id IS NULL OR (source_run_id IS NULL AND source_message_id IS NULL AND binding_id IS NOT NULL)));
            END IF;
        END $cron$;
        CREATE UNIQUE INDEX IF NOT EXISTS channel_outbox_source_cron_run_idx
            ON channel_outbox (source_cron_run_id) WHERE source_cron_run_id IS NOT NULL;

        -- Replies and voice responses take their lineage from the source event, never from the caller (schema 3). A
        -- scheduled job's result has no source event: its lineage is its binding's current route and its account's current
        -- connection, read here, and the row is refused when the binding has no route. No later statement can change it.
        CREATE OR REPLACE FUNCTION harness_copy_channel_lineage() RETURNS trigger LANGUAGE plpgsql AS $lineage$
        DECLARE source record;
        BEGIN
            IF NEW.source_event_id IS NULL THEN
                SELECT route.generation, account.connection_generation INTO source
                FROM channel_routes route JOIN channel_accounts account ON account.id = route.account_id
                WHERE route.binding_id = NEW.binding_id AND route.owner_user_id = NEW.owner_user_id AND route.account_id = NEW.account_id;
                IF NOT FOUND THEN
                    RAISE EXCEPTION 'a channel message without a source event needs its binding''s route' USING ERRCODE = '23514';
                END IF;
                NEW.route_generation := source.generation;
                NEW.connection_generation := source.connection_generation;
                RETURN NEW;
            END IF;
            SELECT binding_id, route_generation, connection_generation INTO source
            FROM channel_inbound_events WHERE id = NEW.source_event_id AND owner_user_id = NEW.owner_user_id;
            IF FOUND THEN
                NEW.binding_id := COALESCE(source.binding_id, NEW.binding_id);
                NEW.route_generation := source.route_generation;
                NEW.connection_generation := source.connection_generation;
            END IF;
            RETURN NEW;
        END
        $lineage$;
        """;

    /// <summary>
    /// Schema 63: an agent's heartbeat (AgentHeartbeat.cs, docs/execution.md#agent-heartbeat), its one job of kind
    /// 'heartbeat'. Its active hours are wall-clock times of the instance's time zone; a window whose end is not after its
    /// start runs past midnight, and <c>active_days</c> (bit 0 Monday .. bit 6 Sunday) names the days a window starts on. Idempotent.
    /// </summary>
    internal const string HeartbeatSql = """
        ALTER TABLE cron_jobs
            ADD COLUMN IF NOT EXISTS kind text NOT NULL DEFAULT 'job',
            -- Both NULL: all day.
            ADD COLUMN IF NOT EXISTS active_from time,
            ADD COLUMN IF NOT EXISTS active_until time,
            -- NULL: every day.
            ADD COLUMN IF NOT EXISTS active_days smallint,
            -- A due beat found no free place at its provider: the scheduler asks again at this time.
            ADD COLUMN IF NOT EXISTS held_until timestamp with time zone,
            -- Why Harness switched it off itself (paused_at): 'failures'. NULL when the user did.
            ADD COLUMN IF NOT EXISTS pause_reason text;
        DO $heartbeat$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'cron_jobs_heartbeat_check' AND conrelid = 'cron_jobs'::regclass) THEN
                ALTER TABLE cron_jobs ADD CONSTRAINT cron_jobs_heartbeat_check CHECK (
                    kind IN ('job', 'heartbeat')
                    AND (kind = 'heartbeat' OR (active_from IS NULL AND active_until IS NULL AND active_days IS NULL
                        AND held_until IS NULL AND pause_reason IS NULL))
                    AND (kind = 'job' OR (isolated AND NOT one_shot AND local_time IS NULL))
                    AND (active_from IS NULL) = (active_until IS NULL)
                    AND (active_from IS NULL OR active_from <> active_until)
                    AND (active_days IS NULL OR active_days BETWEEN 1 AND 127)
                    AND (pause_reason IS NULL OR (pause_reason = 'failures' AND paused_at IS NOT NULL)));
            END IF;
        END $heartbeat$;
        CREATE UNIQUE INDEX IF NOT EXISTS cron_jobs_agent_heartbeat_idx ON cron_jobs (agent_id) WHERE kind = 'heartbeat';
        """;

    /// <summary>
    /// Schema 32: a job can post its results to a text channel binding of its own agent chosen in the Cron view
    /// (<c>delivery_binding_id</c>) instead of to where it was created (<c>deliver_to_origin</c>); one destination at a
    /// time. The binding's owner is part of the key, so a job can only name one of its owner's bindings; removing the
    /// binding clears the choice (the job then keeps its results in Run history). Whether the binding still belongs to
    /// the job's agent, is a text channel and has an enabled route is checked when each result is delivered
    /// (<see cref="CronDelivery.BindingUnavailableSql"/>). The job's runs take the memory-lookup rule and tool switches
    /// of the binding they post to, whichever way it was chosen. Applied after schema 31's step; idempotent.
    /// </summary>
    internal const string DeliveryBindingSql = """
        ALTER TABLE cron_jobs ADD COLUMN IF NOT EXISTS delivery_binding_id uuid;
        DO $cron_binding$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'cron_jobs_delivery_binding_fkey' AND conrelid = 'cron_jobs'::regclass) THEN
                ALTER TABLE cron_jobs ADD CONSTRAINT cron_jobs_delivery_binding_fkey
                    FOREIGN KEY (delivery_binding_id, owner_user_id) REFERENCES channel_bindings (id, owner_user_id)
                    ON DELETE SET NULL (delivery_binding_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'cron_jobs_one_destination_check' AND conrelid = 'cron_jobs'::regclass) THEN
                ALTER TABLE cron_jobs ADD CONSTRAINT cron_jobs_one_destination_check
                    CHECK (NOT (deliver_to_origin AND delivery_binding_id IS NOT NULL));
            END IF;
        END $cron_binding$;
        CREATE INDEX IF NOT EXISTS cron_jobs_delivery_binding_idx ON cron_jobs (delivery_binding_id) WHERE delivery_binding_id IS NOT NULL;

        -- The memory-lookup rule follows the job's destination the same way; MultiUserMemoryLookups.TeamRootSql (schema 34,
        -- replayed after this step) defines harness_memory_lookups_blocked with this job branch.

        -- Tool switches (ChannelToolSwitches): the same job takes its destination binding's switched-off tools at each run's
        -- claim, so a tool the binding's owner turned off for the channel cannot act through a scheduled result either.
        -- Replaces the function ChannelToolSwitches.SchemaSql defines; that step is replayed before this one on every migration.
        CREATE OR REPLACE FUNCTION harness_run_disabled_tools(p_owner uuid, p_conversation uuid)
            RETURNS text[] LANGUAGE plpgsql STABLE AS $body$
        DECLARE
            result text[];
        BEGIN
            SELECT parent.disabled_tools INTO result
            FROM subagent_tasks task JOIN runs parent ON parent.id = task.parent_run_id
            WHERE task.child_conversation_id = p_conversation AND task.owner_user_id = p_owner
            ORDER BY task.created_at DESC, task.id DESC LIMIT 1;
            IF FOUND THEN RETURN COALESCE(result, '{}'); END IF;
            SELECT b.disabled_tools INTO result FROM channel_bindings b
            WHERE b.conversation_id = p_conversation AND b.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            SELECT b.disabled_tools INTO result FROM channel_binding_subconversations sc
            JOIN channel_bindings b ON b.id = sc.binding_id AND b.owner_user_id = sc.owner_user_id
            WHERE sc.conversation_id = p_conversation AND sc.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            -- A job that posts its results to a channel runs under that binding's switches, as the binding's own runs do.
            SELECT b.disabled_tools INTO result FROM cron_jobs j
            LEFT JOIN channel_inbound_events e ON e.id = j.origin_event_id AND e.owner_user_id = j.owner_user_id AND j.deliver_to_origin
            JOIN channel_bindings b ON b.id = COALESCE(j.delivery_binding_id, e.binding_id) AND b.owner_user_id = j.owner_user_id
            WHERE j.conversation_id = p_conversation AND j.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            RETURN '{}';
        END $body$;
        """;
}
