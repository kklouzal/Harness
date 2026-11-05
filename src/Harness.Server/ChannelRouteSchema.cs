/// <summary>
/// Schema of binding-first channel routing (spec 10.2, 10.3): the conversion of channel connections from
/// owned rows to instance configuration, the routing projection, the global event receipts, and the
/// triggers that keep lineage immutable. Application code cannot forget a fence these enforce.
/// </summary>
internal static class ChannelRouteSchema
{
    // Runs before the channel tables' CREATE statements, which describe the converted shape. Only a database
    // whose connections still have owners has anything to do. IDs are kept; state directories keep their
    // on-disk namespace. Connections of different owners that authenticate one native identity cannot be told
    // apart as global configuration, and merging them would pick a winner, so the migration refuses.
    internal const string OwnerConversionSql = """
        DO $channel_owner_conversion$
        DECLARE
            ambiguous text;
            table_name text;
            legacy record;
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute
                WHERE attrelid = to_regclass(format('%I.%I', current_schema(), 'channel_accounts'))
                  AND attname = 'owner_user_id' AND NOT attisdropped) THEN
                RETURN;
            END IF;
            IF to_regclass(format('%I.%I', current_schema(), 'channel_account_runtime')) IS NOT NULL THEN
                SELECT string_agg(account.id::text, ', ' ORDER BY account.id) INTO ambiguous
                FROM channel_accounts account
                JOIN channel_account_runtime runtime ON runtime.account_id = account.id
                WHERE runtime.bot_id IN (
                    SELECT other_runtime.bot_id FROM channel_account_runtime other_runtime
                    JOIN channel_accounts other ON other.id = other_runtime.account_id
                    WHERE other_runtime.bot_id IS NOT NULL
                    GROUP BY other_runtime.bot_id HAVING count(DISTINCT other.owner_user_id) > 1);
                IF ambiguous IS NOT NULL THEN
                    RAISE EXCEPTION 'channel connections % of different owners authenticate the same native identity; remove one before upgrading', ambiguous;
                END IF;
            END IF;
            SELECT string_agg(account.id::text, ', ' ORDER BY account.id) INTO ambiguous
            FROM channel_accounts account
            WHERE account.authentication_state = 'authenticated' AND account.authentication_display_name IS NOT NULL
              AND (account.type, account.configuration, account.authentication_display_name) IN (
                SELECT other.type, other.configuration, other.authentication_display_name FROM channel_accounts other
                WHERE other.authentication_state = 'authenticated' AND other.authentication_display_name IS NOT NULL
                GROUP BY other.type, other.configuration, other.authentication_display_name
                HAVING count(DISTINCT other.owner_user_id) > 1);
            IF ambiguous IS NOT NULL THEN
                RAISE EXCEPTION 'channel connections % of different owners cannot be told apart; remove one before upgrading', ambiguous;
            END IF;

            ALTER TABLE channel_accounts
                ADD COLUMN state_namespace uuid,
                ADD COLUMN created_by_user_id uuid REFERENCES users (id) ON DELETE SET NULL,
                ADD COLUMN connection_generation bigint NOT NULL DEFAULT 1 CHECK (connection_generation >= 1),
                ADD COLUMN native_identity text,
                ADD COLUMN retired_at timestamp with time zone,
                ADD CONSTRAINT channel_accounts_retired_check CHECK (retired_at IS NULL OR NOT enabled);
            UPDATE channel_accounts SET state_namespace = owner_user_id, created_by_user_id = owner_user_id;
            ALTER TABLE channel_accounts
                ALTER COLUMN state_namespace SET NOT NULL,
                ALTER COLUMN state_namespace SET DEFAULT gen_random_uuid();
            IF to_regclass(format('%I.%I', current_schema(), 'channel_account_runtime')) IS NOT NULL THEN
                UPDATE channel_accounts account SET native_identity = runtime.bot_id
                FROM channel_account_runtime runtime WHERE runtime.account_id = account.id;
            END IF;
            -- The composite foreign keys of the child tables go with the column.
            ALTER TABLE channel_accounts DROP COLUMN owner_user_id CASCADE;

            IF to_regclass(format('%I.%I', current_schema(), 'channel_account_runtime')) IS NOT NULL THEN
                ALTER TABLE channel_account_runtime DROP COLUMN owner_user_id CASCADE;
                ALTER TABLE channel_account_runtime
                    ADD PRIMARY KEY (account_id),
                    ADD FOREIGN KEY (account_id) REFERENCES channel_accounts (id) ON DELETE CASCADE;
            END IF;
            IF to_regclass(format('%I.%I', current_schema(), 'channel_native_scope_permissions')) IS NOT NULL THEN
                ALTER TABLE channel_native_scope_permissions DROP COLUMN owner_user_id CASCADE;
                ALTER TABLE channel_native_scope_permissions
                    ADD CONSTRAINT channel_native_scope_permissions_pkey PRIMARY KEY (account_id, native_scope_id),
                    ADD CONSTRAINT channel_native_scope_permissions_account_fkey FOREIGN KEY (account_id)
                        REFERENCES channel_accounts (id) ON DELETE CASCADE;
            END IF;
            IF to_regclass(format('%I.%I', current_schema(), 'channel_topology_events')) IS NOT NULL THEN
                ALTER TABLE channel_topology_events DROP COLUMN owner_user_id CASCADE;
                ALTER TABLE channel_topology_events ADD UNIQUE (account_id, event_key);
            END IF;
            FOREACH table_name IN ARRAY ARRAY['channel_inbound_events', 'channel_message_mutations'] LOOP
                IF to_regclass(format('%I.%I', current_schema(), table_name)) IS NOT NULL THEN
                    FOR legacy IN SELECT conname FROM pg_constraint
                        WHERE conrelid = table_name::regclass AND contype = 'u'
                          AND pg_get_constraintdef(oid) = 'UNIQUE (owner_user_id, account_id, event_key)'
                    LOOP
                        EXECUTE format('ALTER TABLE %I DROP CONSTRAINT %I', table_name, legacy.conname);
                    END LOOP;
                    EXECUTE format('ALTER TABLE %I ADD UNIQUE (account_id, event_key)', table_name);
                END IF;
            END LOOP;
            FOREACH table_name IN ARRAY ARRAY['channel_bindings', 'channel_inbound_events', 'channel_message_mutations',
                'channel_outbox', 'channel_voice_outbox', 'channel_topology_events'] LOOP
                IF to_regclass(format('%I.%I', current_schema(), table_name)) IS NOT NULL THEN
                    EXECUTE format('ALTER TABLE %I ADD FOREIGN KEY (account_id) REFERENCES channel_accounts (id)', table_name);
                END IF;
            END LOOP;
            IF to_regclass(format('%I.%I', current_schema(), 'channel_voice_outbox')) IS NOT NULL THEN
                FOR legacy IN SELECT conname FROM pg_constraint
                    WHERE conrelid = 'channel_voice_outbox'::regclass AND contype = 'f'
                      AND confrelid = 'channel_bindings'::regclass
                LOOP
                    EXECUTE format('ALTER TABLE channel_voice_outbox DROP CONSTRAINT %I', legacy.conname);
                END LOOP;
            END IF;
            DROP INDEX IF EXISTS channel_bindings_native_address_idx;
        END
        $channel_owner_conversion$;
        """;

    internal static readonly string Sql = $"""
        CREATE TEMP TABLE __harness_channel_route_migration(initial boolean NOT NULL) ON COMMIT DROP;
        INSERT INTO __harness_channel_route_migration
        SELECT to_regclass(format('%I.%I', current_schema(), 'channel_routes')) IS NULL;

        -- The routing projection: how an event finds its binding before any owner is known. Maintained
        -- only by the binding's triggers; it holds no private content and is not a directory.
        CREATE TABLE IF NOT EXISTS channel_routes (
            binding_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            account_id uuid NOT NULL REFERENCES channel_accounts (id),
            native_scope_id text,
            native_conversation_id text NOT NULL,
            native_thread_id text,
            generation bigint NOT NULL CHECK (generation >= 1),
            generation_started_at timestamp with time zone NOT NULL,
            enabled boolean NOT NULL,
            FOREIGN KEY (binding_id, owner_user_id) REFERENCES channel_bindings (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS channel_routes_address_idx
            ON channel_routes (account_id, native_scope_id, native_conversation_id, native_thread_id) NULLS NOT DISTINCT;
        CREATE INDEX IF NOT EXISTS channel_routes_lookup_idx ON channel_routes (account_id, native_conversation_id);
        CREATE INDEX IF NOT EXISTS channel_routes_owner_idx ON channel_routes (owner_user_id, account_id);

        -- A closed route by opaque ID, for diagnostics after its private binding is gone (spec 10.3).
        CREATE TABLE IF NOT EXISTS channel_route_tombstones (
            binding_id uuid PRIMARY KEY,
            account_id uuid NOT NULL REFERENCES channel_accounts (id),
            last_generation bigint NOT NULL,
            closed_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX IF NOT EXISTS channel_route_tombstones_account_idx ON channel_route_tombstones (account_id, closed_at DESC);
        CREATE INDEX IF NOT EXISTS channel_route_tombstones_retention_idx ON channel_route_tombstones (closed_at);

        -- Tombstones are diagnostics, kept as long as admitted receipts and other channel history (the storage
        -- governance floor, ledger MC13). The serving role cannot delete them, so a bounded batch past that age
        -- is removed here; the caller chooses neither the age nor any other row.
        CREATE OR REPLACE FUNCTION harness_prune_channel_route_tombstones(p_limit integer) RETURNS integer
            LANGUAGE sql SECURITY DEFINER AS $prune$
            WITH removed AS (
                DELETE FROM channel_route_tombstones WHERE binding_id IN (
                    SELECT binding_id FROM channel_route_tombstones
                    WHERE closed_at < clock_timestamp() - make_interval(days => {StorageGovernanceStore.MinimumAgeDays})
                    ORDER BY closed_at, binding_id
                    LIMIT LEAST(GREATEST(p_limit, 0), 10000))
                RETURNING 1)
            SELECT count(*)::integer FROM removed
        $prune$;

        -- One compact receipt per authenticated connection and event key, whatever became of the event: the
        -- mapping to its original owner and route generation outlives the private row and even the owner, so
        -- a replay after rebinding cannot run under another owner. No FK to users for that reason.
        CREATE TABLE IF NOT EXISTS channel_event_receipts (
            id uuid PRIMARY KEY,
            account_id uuid NOT NULL REFERENCES channel_accounts (id),
            stream text NOT NULL CHECK (stream IN ('inbound', 'mutation')),
            event_key text NOT NULL CHECK (char_length(event_key) BETWEEN 1 AND 500),
            disposition text NOT NULL CHECK (disposition IN (
                'admitted', 'no_route', 'route_disabled', 'owner_ineligible', 'not_authorized', 'connection_fenced',
                'route_changed', 'provenance_too_old', 'provenance_ambiguous', 'source_not_found', 'ambiguous_source')),
            native_message_id text CHECK (native_message_id IS NULL OR char_length(native_message_id) BETWEEN 1 AND 500),
            owner_user_id uuid,
            binding_id uuid,
            route_generation bigint,
            connection_generation bigint,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (account_id, stream, event_key),
            CONSTRAINT channel_event_receipts_admitted_check CHECK (disposition <> 'admitted'
                OR (owner_user_id IS NOT NULL AND binding_id IS NOT NULL AND route_generation IS NOT NULL
                    AND connection_generation IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS channel_event_receipts_source_idx
            ON channel_event_receipts (account_id, native_message_id)
            WHERE stream = 'inbound' AND disposition = 'admitted';
        CREATE INDEX IF NOT EXISTS channel_event_receipts_retention_idx ON channel_event_receipts (created_at);
        CREATE INDEX IF NOT EXISTS channel_event_receipts_owner_idx ON channel_event_receipts (owner_user_id)
            WHERE owner_user_id IS NOT NULL;

        -- Affected owners of a coordinated connection change (spec 9.4), one resumable row each. A row
        -- leaves only when that owner's work of this connection generation has settled.
        CREATE TABLE IF NOT EXISTS channel_connection_maintenance (
            account_id uuid NOT NULL REFERENCES channel_accounts (id),
            owner_user_id uuid NOT NULL,
            connection_generation bigint NOT NULL,
            suspend_reason text CHECK (suspend_reason IS NULL OR suspend_reason IN ('connection_deleted', 'connection_identity_changed')),
            attempt_count integer NOT NULL DEFAULT 0,
            lease_until timestamp with time zone,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (account_id, owner_user_id)
        );

        CREATE OR REPLACE FUNCTION harness_channel_route_generation() RETURNS trigger LANGUAGE plpgsql AS $route$
        BEGIN
            IF NEW.owner_user_id <> OLD.owner_user_id THEN
                RAISE EXCEPTION 'a channel binding is never transferred to another owner' USING ERRCODE = '23514';
            END IF;
            -- Closing, reopening or re-addressing a route ends its generation: what was admitted under the
            -- earlier one can never send through this one, and an event older than this instant is refused.
            IF ROW(NEW.account_id, NEW.native_scope_id, NEW.native_conversation_id, NEW.native_thread_id,
                   NEW.conversation_kind, NEW.routing_mode, NEW.channel_mode, NEW.enabled)
               IS DISTINCT FROM
               ROW(OLD.account_id, OLD.native_scope_id, OLD.native_conversation_id, OLD.native_thread_id,
                   OLD.conversation_kind, OLD.routing_mode, OLD.channel_mode, OLD.enabled) THEN
                NEW.route_generation := OLD.route_generation + 1;
                NEW.route_generation_started_at := clock_timestamp();
            ELSE
                NEW.route_generation := OLD.route_generation;
                NEW.route_generation_started_at := OLD.route_generation_started_at;
            END IF;
            RETURN NEW;
        END
        $route$;
        DROP TRIGGER IF EXISTS channel_binding_route_generation ON channel_bindings;
        CREATE TRIGGER channel_binding_route_generation BEFORE UPDATE ON channel_bindings
            FOR EACH ROW EXECUTE FUNCTION harness_channel_route_generation();

        CREATE OR REPLACE FUNCTION harness_project_channel_route() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER AS $route$
        BEGIN
            INSERT INTO channel_routes (binding_id, owner_user_id, account_id, native_scope_id, native_conversation_id,
                native_thread_id, generation, generation_started_at, enabled)
            VALUES (NEW.id, NEW.owner_user_id, NEW.account_id, NEW.native_scope_id, NEW.native_conversation_id,
                NEW.native_thread_id, NEW.route_generation, NEW.route_generation_started_at, NEW.enabled)
            ON CONFLICT (binding_id) DO UPDATE SET account_id = EXCLUDED.account_id,
                native_scope_id = EXCLUDED.native_scope_id, native_conversation_id = EXCLUDED.native_conversation_id,
                native_thread_id = EXCLUDED.native_thread_id, generation = EXCLUDED.generation,
                generation_started_at = EXCLUDED.generation_started_at, enabled = EXCLUDED.enabled;
            RETURN NULL;
        END
        $route$;
        DROP TRIGGER IF EXISTS channel_binding_route_inserted ON channel_bindings;
        CREATE TRIGGER channel_binding_route_inserted AFTER INSERT ON channel_bindings
            FOR EACH ROW EXECUTE FUNCTION harness_project_channel_route();
        DROP TRIGGER IF EXISTS channel_binding_route_updated ON channel_bindings;
        CREATE TRIGGER channel_binding_route_updated AFTER UPDATE ON channel_bindings
            FOR EACH ROW WHEN (OLD.route_generation IS DISTINCT FROM NEW.route_generation)
            EXECUTE FUNCTION harness_project_channel_route();

        CREATE OR REPLACE FUNCTION harness_tombstone_channel_route() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER AS $route$
        BEGIN
            INSERT INTO channel_route_tombstones (binding_id, account_id, last_generation)
            VALUES (OLD.id, OLD.account_id, OLD.route_generation)
            ON CONFLICT (binding_id) DO NOTHING;
            RETURN OLD;
        END
        $route$;
        DROP TRIGGER IF EXISTS channel_binding_route_closed ON channel_bindings;
        CREATE TRIGGER channel_binding_route_closed BEFORE DELETE ON channel_bindings
            FOR EACH ROW EXECUTE FUNCTION harness_tombstone_channel_route();

        -- A connection's disablement, deletion, or credential, endpoint or identity replacement ends its
        -- generation in the transaction that makes the change, so new references and dispatch are fenced
        -- for every owner at once; each affected owner's work then settles from its maintenance row. A
        -- changed endpoint proves nothing about the identity it will authenticate.
        CREATE OR REPLACE FUNCTION harness_channel_connection_generation() RETURNS trigger LANGUAGE plpgsql AS $connection$
        BEGIN
            IF NEW.configuration IS DISTINCT FROM OLD.configuration THEN
                NEW.native_identity := NULL;
            END IF;
            IF NEW.connection_generation = OLD.connection_generation AND (
                (OLD.enabled AND NOT NEW.enabled)
                OR NEW.configuration IS DISTINCT FROM OLD.configuration
                OR (OLD.retired_at IS NULL AND NEW.retired_at IS NOT NULL)
                OR (OLD.native_identity IS NOT NULL AND NEW.native_identity IS NOT NULL
                    AND NEW.native_identity <> OLD.native_identity)) THEN
                NEW.connection_generation := OLD.connection_generation + 1;
            END IF;
            RETURN NEW;
        END
        $connection$;
        DROP TRIGGER IF EXISTS channel_connection_generation ON channel_accounts;
        CREATE TRIGGER channel_connection_generation BEFORE UPDATE ON channel_accounts
            FOR EACH ROW EXECUTE FUNCTION harness_channel_connection_generation();

        CREATE OR REPLACE FUNCTION harness_channel_connection_maintenance() RETURNS trigger LANGUAGE plpgsql AS $connection$
        DECLARE reason text;
        BEGIN
            reason := CASE
                WHEN NEW.retired_at IS NOT NULL THEN 'connection_deleted'
                WHEN NEW.configuration IS DISTINCT FROM OLD.configuration
                     OR (OLD.native_identity IS NOT NULL AND NEW.native_identity IS NOT NULL
                         AND NEW.native_identity <> OLD.native_identity) THEN 'connection_identity_changed'
            END;
            INSERT INTO channel_connection_maintenance (account_id, owner_user_id, connection_generation, suspend_reason)
            SELECT DISTINCT NEW.id, route.owner_user_id, NEW.connection_generation, reason
            FROM channel_routes route WHERE route.account_id = NEW.id
            ON CONFLICT (account_id, owner_user_id) DO UPDATE
            SET connection_generation = EXCLUDED.connection_generation,
                suspend_reason = COALESCE(EXCLUDED.suspend_reason, channel_connection_maintenance.suspend_reason),
                lease_until = NULL, updated_at = clock_timestamp();
            RETURN NULL;
        END
        $connection$;
        DROP TRIGGER IF EXISTS channel_connection_maintenance_enqueued ON channel_accounts;
        CREATE TRIGGER channel_connection_maintenance_enqueued AFTER UPDATE ON channel_accounts
            FOR EACH ROW WHEN (OLD.connection_generation IS DISTINCT FROM NEW.connection_generation)
            EXECUTE FUNCTION harness_channel_connection_maintenance();

        -- Whether work of this lineage may still act: its exact route generation is the current enabled one,
        -- on the connection generation it was admitted under, for an active Administrator, and no suspension
        -- of that owner's bindings there is still pending. The last: a changed identity ends the connection
        -- generation at once, but the bindings stay enabled until their owner's maintenance row is worked, and
        -- the restarted bridge carries the new generation; native addresses alone prove no destination then
        -- (spec 10.3). Reads only rows without private content.
        CREATE OR REPLACE FUNCTION harness_channel_lineage_current(
            p_binding uuid, p_route_generation bigint, p_connection_generation bigint)
            RETURNS boolean LANGUAGE sql STABLE AS $lineage$
            SELECT EXISTS (
                SELECT 1 FROM channel_routes route
                JOIN channel_accounts account ON account.id = route.account_id
                JOIN users owner_account ON owner_account.id = route.owner_user_id
                WHERE route.binding_id = p_binding AND route.generation = p_route_generation AND route.enabled
                  AND account.connection_generation = p_connection_generation
                  AND account.enabled AND account.retired_at IS NULL
                  AND account.authentication_state IN ('not_required', 'authenticated')
                  AND owner_account.state = 'active' AND owner_account.role = 'Administrator'
                  AND NOT EXISTS (SELECT 1 FROM channel_connection_maintenance pending
                      WHERE pending.account_id = route.account_id AND pending.owner_user_id = route.owner_user_id
                        AND pending.suspend_reason IS NOT NULL))
        $lineage$;

        -- Replies and voice responses take their lineage from the source event, never from the caller,
        -- and no later statement can change it: a retry cannot adopt a new owner or destination.
        CREATE OR REPLACE FUNCTION harness_copy_channel_lineage() RETURNS trigger LANGUAGE plpgsql AS $lineage$
        DECLARE source record;
        BEGIN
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
        DROP TRIGGER IF EXISTS channel_outbox_lineage_copied ON channel_outbox;
        CREATE TRIGGER channel_outbox_lineage_copied BEFORE INSERT ON channel_outbox
            FOR EACH ROW EXECUTE FUNCTION harness_copy_channel_lineage();
        DROP TRIGGER IF EXISTS channel_voice_outbox_lineage_copied ON channel_voice_outbox;
        CREATE TRIGGER channel_voice_outbox_lineage_copied BEFORE INSERT ON channel_voice_outbox
            FOR EACH ROW EXECUTE FUNCTION harness_copy_channel_lineage();

        CREATE OR REPLACE FUNCTION harness_guard_channel_lineage() RETURNS trigger LANGUAGE plpgsql AS $lineage$
        BEGIN
            IF NEW.owner_user_id <> OLD.owner_user_id OR NEW.account_id <> OLD.account_id
               OR (OLD.binding_id IS NOT NULL AND NEW.binding_id IS DISTINCT FROM OLD.binding_id)
               OR (OLD.route_generation IS NOT NULL AND NEW.route_generation IS DISTINCT FROM OLD.route_generation)
               OR (OLD.connection_generation IS NOT NULL AND NEW.connection_generation IS DISTINCT FROM OLD.connection_generation)
               OR NEW.native_scope_id IS DISTINCT FROM OLD.native_scope_id
               OR NEW.native_conversation_id IS DISTINCT FROM OLD.native_conversation_id THEN
                RAISE EXCEPTION 'channel lineage is immutable' USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END
        $lineage$;
        DROP TRIGGER IF EXISTS channel_inbound_lineage_guard ON channel_inbound_events;
        CREATE TRIGGER channel_inbound_lineage_guard BEFORE UPDATE ON channel_inbound_events
            FOR EACH ROW EXECUTE FUNCTION harness_guard_channel_lineage();
        DROP TRIGGER IF EXISTS channel_outbox_lineage_guard ON channel_outbox;
        CREATE TRIGGER channel_outbox_lineage_guard BEFORE UPDATE ON channel_outbox
            FOR EACH ROW EXECUTE FUNCTION harness_guard_channel_lineage();
        DROP TRIGGER IF EXISTS channel_voice_outbox_lineage_guard ON channel_voice_outbox;
        CREATE TRIGGER channel_voice_outbox_lineage_guard BEFORE UPDATE ON channel_voice_outbox
            FOR EACH ROW EXECUTE FUNCTION harness_guard_channel_lineage();

        -- A scope permission describes the connection, so one observation reaches the bindings and child
        -- facts of every owner there, in one transaction. Returns nothing; the writer has no owner context.
        CREATE OR REPLACE FUNCTION harness_record_native_scope_permission(
            p_account uuid, p_scope text, p_granted boolean, p_observed timestamptz) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER AS $scope$
        BEGIN
            PERFORM id FROM channel_accounts WHERE id = p_account AND retired_at IS NULL FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            PERFORM count(*) FROM (SELECT id FROM channel_bindings
                WHERE account_id = p_account AND native_scope_id = p_scope AND channel_mode = 'text'
                ORDER BY id FOR UPDATE) locked;
            INSERT INTO channel_native_scope_permissions (account_id, native_scope_id, view_text, observed_at)
            VALUES (p_account, p_scope, p_granted, p_observed)
            ON CONFLICT (account_id, native_scope_id) DO UPDATE
            SET view_text = EXCLUDED.view_text, observed_at = EXCLUDED.observed_at
            WHERE channel_native_scope_permissions.observed_at IS NULL
               OR channel_native_scope_permissions.observed_at < EXCLUDED.observed_at;
            UPDATE channel_native_child_facts fact
            SET native_blocker_reason = NULL, native_blocker_observed_at = p_observed
            FROM channel_bindings binding
            WHERE p_granted AND fact.binding_id = binding.id AND fact.owner_user_id = binding.owner_user_id
              AND binding.account_id = p_account AND binding.native_scope_id = p_scope AND binding.channel_mode = 'text'
              AND fact.native_blocker_reason = 'view_permission_missing'
              AND EXISTS (SELECT 1 FROM channel_native_scope_permissions permission
                  WHERE permission.account_id = p_account AND permission.native_scope_id = p_scope
                    AND permission.view_text AND permission.observed_at = p_observed)
              AND (fact.native_blocker_observed_at IS NULL OR fact.native_blocker_observed_at < p_observed);
        END
        $scope$;

        DO $channel_route_definers$
        DECLARE definer regprocedure;
        BEGIN
            FOR definer IN SELECT p.oid::regprocedure FROM pg_proc p
                WHERE p.pronamespace = current_schema()::regnamespace AND p.prosecdef
                  AND p.proname IN ('harness_project_channel_route', 'harness_tombstone_channel_route',
                                    'harness_record_native_scope_permission', 'harness_prune_channel_route_tombstones')
            LOOP
                EXECUTE format('ALTER FUNCTION %s SET search_path = %I, pg_temp', definer, current_schema());
                EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', definer);
            END LOOP;
        END
        $channel_route_definers$;

        -- First conversion only: every binding gets its route, every kept event and delivery its lineage and
        -- receipt. Generation 1 is what a binding starts at, so nothing admitted before the upgrade is fenced
        -- by it. An event or delivery of a binding that no longer exists keeps generation 0, never current.
        -- Unsettled input with no binding to establish its route is settled, never reinterpreted.
        DO $channel_route_backfill$
        BEGIN
            IF NOT (SELECT initial FROM __harness_channel_route_migration) THEN RETURN; END IF;
            INSERT INTO channel_routes (binding_id, owner_user_id, account_id, native_scope_id, native_conversation_id,
                native_thread_id, generation, generation_started_at, enabled)
            SELECT id, owner_user_id, account_id, native_scope_id, native_conversation_id,
                native_thread_id, route_generation, route_generation_started_at, enabled
            FROM channel_bindings;
            UPDATE channel_inbound_events event SET binding_id = binding.id
            FROM channel_bindings binding
            WHERE event.binding_id IS NULL AND binding.owner_user_id = event.owner_user_id
              AND binding.account_id = event.account_id
              AND binding.native_scope_id IS NOT DISTINCT FROM event.native_scope_id
              AND binding.native_conversation_id = event.native_conversation_id
              AND (binding.native_thread_id IS NOT DISTINCT FROM event.native_thread_id
                   OR (binding.routing_mode = 'subconversation' AND binding.native_thread_id IS NULL
                       AND event.native_thread_id IS NOT NULL));
            UPDATE channel_inbound_events event
            SET route_generation = CASE WHEN EXISTS (SELECT 1 FROM channel_bindings binding WHERE binding.id = event.binding_id)
                    THEN 1 ELSE 0 END,
                connection_generation = 1
            WHERE event.binding_id IS NOT NULL;
            UPDATE channel_inbound_events
            SET status = 'ignored', disposition = 'no_route', lease_until = NULL, updated_at = clock_timestamp()
            WHERE binding_id IS NULL AND status IN ('received', 'processing');
            INSERT INTO channel_event_receipts (id, account_id, stream, event_key, disposition, native_message_id,
                owner_user_id, binding_id, route_generation, connection_generation, created_at)
            SELECT id, account_id, 'inbound', event_key,
                CASE WHEN binding_id IS NULL THEN 'no_route' ELSE 'admitted' END, native_message_id,
                owner_user_id, binding_id, route_generation, connection_generation, created_at
            FROM channel_inbound_events;
            INSERT INTO channel_event_receipts (id, account_id, stream, event_key, disposition, native_message_id,
                owner_user_id, binding_id, route_generation, connection_generation, created_at)
            SELECT mutation.id, mutation.account_id, 'mutation', mutation.event_key,
                CASE WHEN source.binding_id IS NULL THEN 'source_not_found' ELSE 'admitted' END, mutation.native_message_id,
                mutation.owner_user_id, source.binding_id, source.route_generation, source.connection_generation, mutation.created_at
            FROM channel_message_mutations mutation
            LEFT JOIN channel_inbound_events source ON source.id = mutation.source_event_id;
            UPDATE channel_outbox outbox
            SET binding_id = event.binding_id, route_generation = event.route_generation,
                connection_generation = event.connection_generation
            FROM channel_inbound_events event WHERE event.id = outbox.source_event_id;
            UPDATE channel_outbox
            SET status = 'failed', last_error = 'No channel route could be established for this delivery when connections became global.',
                lease_until = NULL, updated_at = clock_timestamp()
            WHERE binding_id IS NULL AND status IN ('queued', 'sending');
            UPDATE channel_voice_outbox outbox
            SET route_generation = event.route_generation, connection_generation = event.connection_generation
            FROM channel_inbound_events event WHERE event.id = outbox.source_event_id;
        END
        $channel_route_backfill$;
        """;
}
