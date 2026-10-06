// One canonical native authority model. Aggregate API fields are projections,
// not a second writable availability source. All DDL runs in initialization's
// existing transaction; malformed retained state fails closed, never coerces.
internal static class ChannelNativeAvailabilitySchema
{
    internal const string Sql = """
        CREATE TEMP TABLE __harness_native_fact_migration(initial boolean NOT NULL) ON COMMIT DROP;
        DO $native_facts$
        DECLARE present integer;
        BEGIN
            IF EXISTS(SELECT 1 FROM channel_bindings WHERE NOT ((native_available AND native_availability_reason IS NULL)
                OR (NOT native_available AND native_availability_reason IS NOT NULL AND char_length(native_availability_reason) BETWEEN 1 AND 100)))
                OR EXISTS(SELECT 1 FROM channel_binding_subconversations WHERE NOT ((native_available AND native_availability_reason IS NULL)
                    OR (NOT native_available AND native_availability_reason IS NOT NULL AND char_length(native_availability_reason) BETWEEN 1 AND 100))) THEN
                RAISE EXCEPTION 'retained native availability aggregate has invalid legacy shape';
            END IF;
            SELECT count(*) INTO present FROM pg_attribute WHERE attrelid='channel_bindings'::regclass
                AND NOT attisdropped AND attname=ANY(ARRAY['native_scope_available','native_scope_observed_at',
                    'native_conversation_available','native_conversation_observed_at','native_subconversation_available',
                    'native_subconversation_observed_at','native_type_matches','native_type_observed_at',
                    'native_other_blocker','native_other_observed_at','native_legacy_reason']);
            IF present NOT IN (0,11) THEN RAISE EXCEPTION 'channel native availability has a partial authority migration'; END IF;
            INSERT INTO __harness_native_fact_migration VALUES(present=0);
            IF present=0 THEN
                IF to_regclass(format('%I.%I',current_schema(),'channel_native_scope_permissions')) IS NOT NULL
                    OR to_regclass(format('%I.%I',current_schema(),'channel_native_child_facts')) IS NOT NULL THEN
                    RAISE EXCEPTION 'channel native availability has authority tables without its complete binding migration';
                END IF;
                ALTER TABLE channel_bindings ADD COLUMN native_scope_available boolean DEFAULT TRUE,
                    ADD COLUMN native_scope_observed_at timestamptz,
                    ADD COLUMN native_conversation_available boolean DEFAULT TRUE,
                    ADD COLUMN native_conversation_observed_at timestamptz,
                    ADD COLUMN native_subconversation_available boolean DEFAULT TRUE,
                    ADD COLUMN native_subconversation_observed_at timestamptz,
                    ADD COLUMN native_type_matches boolean,
                    ADD COLUMN native_type_observed_at timestamptz,
                    ADD COLUMN native_other_blocker text,
                    ADD COLUMN native_other_observed_at timestamptz,
                    ADD COLUMN native_legacy_reason text;
                UPDATE channel_bindings SET
                    native_scope_available=CASE WHEN native_available THEN TRUE ELSE NULL END,
                    native_scope_observed_at=native_observed_at,
                    native_conversation_available=CASE WHEN native_available THEN TRUE ELSE NULL END,
                    native_conversation_observed_at=native_observed_at,
                    native_subconversation_available=CASE WHEN native_available THEN TRUE ELSE NULL END,
                    native_subconversation_observed_at=native_observed_at,
                    native_type_matches=CASE WHEN native_availability_reason='conversation_type_mismatch' THEN FALSE ELSE NULL END,
                    native_type_observed_at=CASE WHEN native_availability_reason='conversation_type_mismatch' THEN native_observed_at ELSE NULL END,
                    native_other_blocker=CASE WHEN NOT native_available AND native_availability_reason NOT IN
                        ('scope_unavailable','conversation_unavailable','subconversation_unavailable','conversation_type_mismatch','view_permission_missing')
                        OR native_availability_reason='view_permission_missing' AND native_scope_id IS NULL
                        THEN native_availability_reason ELSE NULL END,
                    native_other_observed_at=CASE WHEN NOT native_available AND native_availability_reason NOT IN
                        ('scope_unavailable','conversation_unavailable','subconversation_unavailable','conversation_type_mismatch','view_permission_missing')
                        OR native_availability_reason='view_permission_missing' AND native_scope_id IS NULL
                        THEN native_observed_at ELSE NULL END,
                    native_legacy_reason=CASE WHEN NOT native_available THEN native_availability_reason ELSE NULL END;
            ELSE
                IF to_regclass(format('%I.%I',current_schema(),'channel_native_scope_permissions')) IS NULL
                    OR to_regclass(format('%I.%I',current_schema(),'channel_native_child_facts')) IS NULL THEN
                    RAISE EXCEPTION 'channel native availability authority table is missing';
                END IF;
            END IF;
        END
        $native_facts$;
        CREATE TABLE IF NOT EXISTS channel_native_scope_permissions(
            owner_user_id uuid NOT NULL,account_id uuid NOT NULL,native_scope_id text NOT NULL,
            view_text boolean NOT NULL,observed_at timestamptz,
            CONSTRAINT channel_native_scope_permissions_pkey PRIMARY KEY(owner_user_id,account_id,native_scope_id),
            CONSTRAINT channel_native_scope_permissions_account_fkey FOREIGN KEY(account_id,owner_user_id)
                REFERENCES channel_accounts(id,owner_user_id) ON DELETE CASCADE,
            CONSTRAINT channel_native_scope_permissions_id_check CHECK(native_scope_id=btrim(native_scope_id)
                AND char_length(native_scope_id) BETWEEN 1 AND 500));
        CREATE TABLE IF NOT EXISTS channel_native_child_facts(
            owner_user_id uuid NOT NULL,binding_id uuid NOT NULL,native_subconversation_id text NOT NULL,
            native_available boolean,native_observed_at timestamptz,native_blocker_reason text,
            native_blocker_observed_at timestamptz,native_legacy_reason text,
            CONSTRAINT channel_native_child_facts_pkey PRIMARY KEY(owner_user_id,binding_id,native_subconversation_id),
            CONSTRAINT channel_native_child_facts_binding_fkey FOREIGN KEY(binding_id,owner_user_id)
                REFERENCES channel_bindings(id,owner_user_id) ON DELETE CASCADE,
            CONSTRAINT channel_native_child_facts_id_check CHECK(native_subconversation_id=btrim(native_subconversation_id)
                AND char_length(native_subconversation_id) BETWEEN 1 AND 500),
            CONSTRAINT channel_native_child_facts_reason_check CHECK(
                (native_blocker_reason IS NULL OR char_length(native_blocker_reason) BETWEEN 1 AND 100)
                AND (native_legacy_reason IS NULL OR char_length(native_legacy_reason) BETWEEN 1 AND 100)));
        DO $native_shape$
        DECLARE expected record; actual record;
        BEGIN
            FOR expected IN SELECT * FROM (VALUES
                ('channel_bindings','native_available','boolean',true),
                ('channel_bindings','native_availability_reason','text',false),
                ('channel_bindings','native_observed_at','timestamp with time zone',false),
                ('channel_bindings','native_scope_available','boolean',false),
                ('channel_bindings','native_scope_observed_at','timestamp with time zone',false),
                ('channel_bindings','native_conversation_available','boolean',false),
                ('channel_bindings','native_conversation_observed_at','timestamp with time zone',false),
                ('channel_bindings','native_subconversation_available','boolean',false),
                ('channel_bindings','native_subconversation_observed_at','timestamp with time zone',false),
                ('channel_bindings','native_type_matches','boolean',false),
                ('channel_bindings','native_type_observed_at','timestamp with time zone',false),
                ('channel_bindings','native_other_blocker','text',false),
                ('channel_bindings','native_other_observed_at','timestamp with time zone',false),
                ('channel_bindings','native_legacy_reason','text',false),
                ('channel_binding_subconversations','native_available','boolean',true),
                ('channel_binding_subconversations','native_availability_reason','text',false),
                ('channel_binding_subconversations','native_observed_at','timestamp with time zone',false),
                ('channel_native_scope_permissions','owner_user_id','uuid',true),
                ('channel_native_scope_permissions','account_id','uuid',true),
                ('channel_native_scope_permissions','native_scope_id','text',true),
                ('channel_native_scope_permissions','view_text','boolean',true),
                ('channel_native_scope_permissions','observed_at','timestamp with time zone',false),
                ('channel_native_child_facts','owner_user_id','uuid',true),
                ('channel_native_child_facts','binding_id','uuid',true),
                ('channel_native_child_facts','native_subconversation_id','text',true),
                ('channel_native_child_facts','native_available','boolean',false),
                ('channel_native_child_facts','native_observed_at','timestamp with time zone',false),
                ('channel_native_child_facts','native_blocker_reason','text',false),
                ('channel_native_child_facts','native_blocker_observed_at','timestamp with time zone',false),
                ('channel_native_child_facts','native_legacy_reason','text',false)
            ) v(table_name,column_name,type_name,required) LOOP
                SELECT atttypid,attnotnull INTO actual FROM pg_attribute
                    WHERE attrelid=expected.table_name::regclass AND attname=expected.column_name AND NOT attisdropped;
                IF NOT FOUND OR actual.atttypid<>expected.type_name::regtype OR actual.attnotnull<>expected.required THEN
                    RAISE EXCEPTION 'native availability authority column %.% is incompatible',expected.table_name,expected.column_name;
                END IF;
            END LOOP;
            FOR expected IN SELECT * FROM (VALUES
                ('channel_native_scope_permissions','channel_native_scope_permissions_pkey','p',ARRAY['owner_user_id','account_id','native_scope_id'],NULL::text,NULL::text[]),
                ('channel_native_scope_permissions','channel_native_scope_permissions_account_fkey','f',ARRAY['account_id','owner_user_id'],'channel_accounts',ARRAY['id','owner_user_id']),
                ('channel_native_child_facts','channel_native_child_facts_pkey','p',ARRAY['owner_user_id','binding_id','native_subconversation_id'],NULL::text,NULL::text[]),
                ('channel_native_child_facts','channel_native_child_facts_binding_fkey','f',ARRAY['binding_id','owner_user_id'],'channel_bindings',ARRAY['id','owner_user_id'])
            ) v(table_name,constraint_name,kind,keys,parent_table,parent_keys) LOOP
                SELECT c.*,ARRAY(SELECT a.attname::text FROM unnest(c.conkey) WITH ORDINALITY k(num,position)
                    JOIN pg_attribute a ON a.attrelid=c.conrelid AND a.attnum=k.num ORDER BY k.position) AS key_names,
                    ARRAY(SELECT a.attname::text FROM unnest(c.confkey) WITH ORDINALITY k(num,position)
                    JOIN pg_attribute a ON a.attrelid=c.confrelid AND a.attnum=k.num ORDER BY k.position) AS parent_names
                INTO actual FROM pg_constraint c WHERE conrelid=expected.table_name::regclass AND conname=expected.constraint_name;
                IF NOT FOUND OR actual.contype::text<>expected.kind OR actual.key_names<>expected.keys
                    OR NOT actual.convalidated OR actual.condeferrable
                    OR expected.kind='f' AND (actual.confrelid<>expected.parent_table::regclass
                        OR actual.parent_names<>expected.parent_keys OR actual.confdeltype<>'c' OR actual.confupdtype<>'a') THEN
                    RAISE EXCEPTION 'native availability authority constraint % is incompatible',expected.constraint_name;
                END IF;
            END LOOP;
        END
        $native_shape$;
        DO $native_checks$
        DECLARE expected record; actual record; canonical record;
        BEGIN
            FOR expected IN SELECT * FROM (VALUES
                ('channel_bindings','channel_bindings_native_fact_reason_check',
                    '(native_other_blocker IS NULL OR char_length(native_other_blocker) BETWEEN 1 AND 100) AND (native_legacy_reason IS NULL OR char_length(native_legacy_reason) BETWEEN 1 AND 100)'),
                ('channel_native_scope_permissions','channel_native_scope_permissions_id_check',
                    'native_scope_id=btrim(native_scope_id) AND char_length(native_scope_id) BETWEEN 1 AND 500'),
                ('channel_native_child_facts','channel_native_child_facts_id_check',
                    'native_subconversation_id=btrim(native_subconversation_id) AND char_length(native_subconversation_id) BETWEEN 1 AND 500'),
                ('channel_native_child_facts','channel_native_child_facts_reason_check',
                    '(native_blocker_reason IS NULL OR char_length(native_blocker_reason) BETWEEN 1 AND 100) AND (native_legacy_reason IS NULL OR char_length(native_legacy_reason) BETWEEN 1 AND 100)')
            ) v(table_name,constraint_name,expression) LOOP
                IF EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid=expected.table_name::regclass AND conname='__harness_native_canonical_check') THEN
                    RAISE EXCEPTION 'reserved native availability constraint already exists';
                END IF;
                EXECUTE format('ALTER TABLE %I ADD CONSTRAINT __harness_native_canonical_check CHECK(%s) NOT VALID',expected.table_name,expected.expression);
                SELECT oid,contype,conkey,conbin,convalidated INTO actual FROM pg_constraint
                    WHERE conrelid=expected.table_name::regclass AND conname=expected.constraint_name;
                SELECT contype,conkey,conbin INTO STRICT canonical FROM pg_constraint
                    WHERE conrelid=expected.table_name::regclass AND conname='__harness_native_canonical_check';
                IF actual.oid IS NOT NULL AND actual.contype=canonical.contype AND actual.conkey=canonical.conkey AND actual.conbin=canonical.conbin THEN
                    EXECUTE format('ALTER TABLE %I DROP CONSTRAINT __harness_native_canonical_check',expected.table_name);
                    IF NOT actual.convalidated THEN EXECUTE format('ALTER TABLE %I VALIDATE CONSTRAINT %I',expected.table_name,expected.constraint_name); END IF;
                ELSE
                    IF actual.oid IS NOT NULL THEN EXECUTE format('ALTER TABLE %I DROP CONSTRAINT %I',expected.table_name,expected.constraint_name); END IF;
                    EXECUTE format('ALTER TABLE %I RENAME CONSTRAINT __harness_native_canonical_check TO %I',expected.table_name,expected.constraint_name);
                    EXECUTE format('ALTER TABLE %I VALIDATE CONSTRAINT %I',expected.table_name,expected.constraint_name);
                END IF;
            END LOOP;
        END
        $native_checks$;
        -- Retained negative view certificates dominate absence of a grant. An
        -- old available route did not prove view_text. No positive is inferred.
        DO $native_seed$ BEGIN
        IF (SELECT initial FROM __harness_native_fact_migration) THEN
        INSERT INTO channel_native_scope_permissions(owner_user_id,account_id,native_scope_id,view_text,observed_at)
        SELECT owner_user_id,account_id,native_scope_id,FALSE,max(native_observed_at)
        FROM channel_bindings WHERE native_availability_reason='view_permission_missing' AND native_scope_id IS NOT NULL
        GROUP BY owner_user_id,account_id,native_scope_id ON CONFLICT DO NOTHING;
        INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,
            native_available,native_observed_at,native_blocker_reason,native_blocker_observed_at,native_legacy_reason)
        SELECT owner_user_id,binding_id,native_subconversation_id,
            CASE WHEN native_available THEN TRUE ELSE NULL END,native_observed_at,
            CASE WHEN NOT native_available AND native_availability_reason<>'subconversation_unavailable' THEN native_availability_reason ELSE NULL END,
            CASE WHEN NOT native_available AND native_availability_reason<>'subconversation_unavailable' THEN native_observed_at ELSE NULL END,
            CASE WHEN NOT native_available THEN native_availability_reason ELSE NULL END
        FROM channel_binding_subconversations ON CONFLICT DO NOTHING;
        END IF;
        END $native_seed$;

        CREATE OR REPLACE FUNCTION harness_project_native_binding(value channel_bindings)
        RETURNS channel_bindings LANGUAGE plpgsql VOLATILE AS $projection$
        DECLARE permission boolean; permission_at timestamptz;
        BEGIN
            IF value.native_scope_id IS NOT NULL AND value.channel_mode='text' THEN
                SELECT view_text,observed_at INTO permission,permission_at FROM channel_native_scope_permissions
                    WHERE owner_user_id=value.owner_user_id AND account_id=value.account_id AND native_scope_id=value.native_scope_id;
            END IF;
            value.native_available := (value.native_scope_id IS NULL OR value.native_scope_available IS TRUE)
                AND value.native_conversation_available IS TRUE
                AND (value.native_thread_id IS NULL OR value.native_subconversation_available IS TRUE)
                AND value.native_type_matches IS NOT FALSE AND permission IS NOT FALSE AND value.native_other_blocker IS NULL;
            IF value.native_available THEN
                value.native_availability_reason:=NULL;
                value.native_observed_at:=GREATEST(value.native_scope_observed_at,value.native_conversation_observed_at,
                    CASE WHEN value.native_thread_id IS NOT NULL THEN value.native_subconversation_observed_at END,
                    value.native_type_observed_at,permission_at);
            ELSIF permission IS FALSE THEN
                value.native_availability_reason:='view_permission_missing';value.native_observed_at:=permission_at;
            ELSIF value.native_type_matches IS FALSE THEN
                value.native_availability_reason:='conversation_type_mismatch';value.native_observed_at:=value.native_type_observed_at;
            ELSIF value.native_other_blocker IS NOT NULL THEN
                value.native_availability_reason:=value.native_other_blocker;value.native_observed_at:=value.native_other_observed_at;
            ELSIF value.native_thread_id IS NOT NULL AND value.native_subconversation_available IS FALSE THEN
                value.native_availability_reason:='subconversation_unavailable';value.native_observed_at:=value.native_subconversation_observed_at;
            ELSIF value.native_conversation_available IS FALSE THEN
                value.native_availability_reason:='conversation_unavailable';value.native_observed_at:=value.native_conversation_observed_at;
            ELSIF value.native_scope_id IS NOT NULL AND value.native_scope_available IS FALSE THEN
                value.native_availability_reason:='scope_unavailable';value.native_observed_at:=value.native_scope_observed_at;
            ELSE
                value.native_availability_reason:=CASE
                    WHEN value.native_legacy_reason='scope_unavailable' AND value.native_scope_available IS NOT TRUE THEN value.native_legacy_reason
                    WHEN value.native_legacy_reason='conversation_unavailable' AND value.native_conversation_available IS NOT TRUE THEN value.native_legacy_reason
                    WHEN value.native_legacy_reason='subconversation_unavailable' AND value.native_thread_id IS NOT NULL AND value.native_subconversation_available IS NOT TRUE THEN value.native_legacy_reason
                    ELSE 'visibility_unknown' END;
                value.native_observed_at:=GREATEST(value.native_scope_observed_at,value.native_conversation_observed_at,
                    CASE WHEN value.native_thread_id IS NOT NULL THEN value.native_subconversation_observed_at END);
            END IF;
            RETURN value;
        END
        $projection$;
        CREATE OR REPLACE FUNCTION harness_guard_native_binding_projection() RETURNS trigger LANGUAGE plpgsql AS $projection$
        BEGIN
            IF TG_OP='INSERT' THEN
                PERFORM id FROM channel_accounts WHERE id=NEW.account_id AND owner_user_id=NEW.owner_user_id FOR UPDATE;
            ELSE
                IF ROW(NEW.native_available,NEW.native_availability_reason,NEW.native_observed_at)
                    IS DISTINCT FROM ROW(OLD.native_available,OLD.native_availability_reason,OLD.native_observed_at) THEN
                    RAISE EXCEPTION 'channel availability aggregate is a read-only fact projection' USING ERRCODE='23514';
                END IF;
                IF ROW(NEW.account_id,NEW.native_scope_id,NEW.native_conversation_id,NEW.native_thread_id,
                    NEW.conversation_kind,NEW.routing_mode,NEW.channel_mode) IS DISTINCT FROM
                    ROW(OLD.account_id,OLD.native_scope_id,OLD.native_conversation_id,OLD.native_thread_id,
                    OLD.conversation_kind,OLD.routing_mode,OLD.channel_mode) THEN
                    NEW.native_scope_available:=NULL;NEW.native_conversation_available:=NULL;NEW.native_subconversation_available:=NULL;
                    NEW.native_type_matches:=NULL;NEW.native_other_blocker:=NULL;NEW.native_other_observed_at:=NULL;
                    NEW.native_legacy_reason:=NULL;
                    NEW.native_scope_observed_at:=clock_timestamp();NEW.native_conversation_observed_at:=NEW.native_scope_observed_at;
                    NEW.native_subconversation_observed_at:=NEW.native_scope_observed_at;NEW.native_type_observed_at:=NEW.native_scope_observed_at;
                    DELETE FROM channel_native_child_facts WHERE owner_user_id=OLD.owner_user_id AND binding_id=OLD.id;
                END IF;
            END IF;
            RETURN harness_project_native_binding(NEW);
        END
        $projection$;
        DROP TRIGGER IF EXISTS channel_native_binding_projection ON channel_bindings;
        CREATE TRIGGER channel_native_binding_projection BEFORE INSERT OR UPDATE ON channel_bindings
            FOR EACH ROW EXECUTE FUNCTION harness_guard_native_binding_projection();

        CREATE OR REPLACE FUNCTION harness_project_native_child() RETURNS trigger LANGUAGE plpgsql AS $child$
        DECLARE fact channel_native_child_facts; available boolean; reason text; observed timestamptz;
        BEGIN
            SELECT * INTO fact FROM channel_native_child_facts WHERE owner_user_id=NEW.owner_user_id
                AND binding_id=NEW.binding_id AND native_subconversation_id=NEW.native_subconversation_id;
            IF NOT FOUND THEN RAISE EXCEPTION 'native child mapping requires an owned exact child fact' USING ERRCODE='23514'; END IF;
            available:=fact.native_available IS TRUE AND fact.native_blocker_reason IS NULL;
            reason:=CASE WHEN available THEN NULL ELSE COALESCE(fact.native_blocker_reason,
                CASE WHEN fact.native_available IS FALSE THEN 'subconversation_unavailable' END,fact.native_legacy_reason,'visibility_unknown') END;
            observed:=CASE WHEN fact.native_blocker_reason IS NOT NULL THEN fact.native_blocker_observed_at ELSE fact.native_observed_at END;
            IF TG_OP='UPDATE' AND ROW(NEW.native_available,NEW.native_availability_reason,NEW.native_observed_at)
                IS DISTINCT FROM ROW(OLD.native_available,OLD.native_availability_reason,OLD.native_observed_at)
                AND ROW(NEW.native_available,NEW.native_availability_reason,NEW.native_observed_at)
                    IS DISTINCT FROM ROW(available,reason,observed) THEN
                RAISE EXCEPTION 'native child availability is a read-only exact fact projection' USING ERRCODE='23514';
            END IF;
            NEW.native_available:=available;NEW.native_availability_reason:=reason;NEW.native_observed_at:=observed;
            RETURN NEW;
        END
        $child$;
        DROP TRIGGER IF EXISTS channel_native_child_projection ON channel_binding_subconversations;
        CREATE TRIGGER channel_native_child_projection BEFORE INSERT OR UPDATE ON channel_binding_subconversations
            FOR EACH ROW EXECUTE FUNCTION harness_project_native_child();
        CREATE OR REPLACE FUNCTION harness_lock_native_child_fact() RETURNS trigger LANGUAGE plpgsql AS $child$
        BEGIN
            IF TG_OP='UPDATE' AND ROW(NEW.owner_user_id,NEW.binding_id,NEW.native_subconversation_id)
                IS DISTINCT FROM ROW(OLD.owner_user_id,OLD.binding_id,OLD.native_subconversation_id) THEN
                RAISE EXCEPTION 'native child fact identity is immutable' USING ERRCODE='23514';
            END IF;
            IF TG_OP='DELETE' THEN
                PERFORM id FROM channel_bindings WHERE id=OLD.binding_id AND owner_user_id=OLD.owner_user_id FOR UPDATE;
                RETURN OLD;
            END IF;
            PERFORM id FROM channel_bindings WHERE id=NEW.binding_id AND owner_user_id=NEW.owner_user_id FOR UPDATE;
            RETURN NEW;
        END
        $child$;
        DROP TRIGGER IF EXISTS channel_native_child_fact_fence ON channel_native_child_facts;
        CREATE TRIGGER channel_native_child_fact_fence BEFORE INSERT OR UPDATE OR DELETE ON channel_native_child_facts
            FOR EACH ROW EXECUTE FUNCTION harness_lock_native_child_fact();
        CREATE OR REPLACE FUNCTION harness_refresh_native_child_projection() RETURNS trigger LANGUAGE plpgsql AS $child$
        BEGIN
            UPDATE channel_binding_subconversations SET native_observed_at=native_observed_at
                WHERE owner_user_id=NEW.owner_user_id AND binding_id=NEW.binding_id AND native_subconversation_id=NEW.native_subconversation_id;
            RETURN NULL;
        END
        $child$;
        DROP TRIGGER IF EXISTS channel_native_child_fact_projection ON channel_native_child_facts;
        CREATE TRIGGER channel_native_child_fact_projection AFTER INSERT OR UPDATE ON channel_native_child_facts
            FOR EACH ROW EXECUTE FUNCTION harness_refresh_native_child_projection();
        CREATE OR REPLACE FUNCTION harness_refresh_native_scope_projection() RETURNS trigger LANGUAGE plpgsql AS $scope$
        BEGIN
            UPDATE channel_bindings SET native_type_matches=native_type_matches
                WHERE owner_user_id=NEW.owner_user_id AND account_id=NEW.account_id AND native_scope_id=NEW.native_scope_id AND channel_mode='text';
            RETURN NULL;
        END
        $scope$;
        DROP TRIGGER IF EXISTS channel_native_scope_projection ON channel_native_scope_permissions;
        CREATE TRIGGER channel_native_scope_projection AFTER INSERT OR UPDATE ON channel_native_scope_permissions
            FOR EACH ROW EXECUTE FUNCTION harness_refresh_native_scope_projection();
        CREATE OR REPLACE FUNCTION harness_guard_native_scope_fact() RETURNS trigger LANGUAGE plpgsql AS $scope$
        BEGIN
            IF TG_OP='UPDATE' AND ROW(NEW.owner_user_id,NEW.account_id,NEW.native_scope_id)
                IS DISTINCT FROM ROW(OLD.owner_user_id,OLD.account_id,OLD.native_scope_id) THEN
                RAISE EXCEPTION 'native scope permission identity is immutable' USING ERRCODE='23514';
            END IF;
            IF TG_OP='DELETE' THEN
                IF EXISTS(SELECT 1 FROM channel_accounts WHERE id=OLD.account_id AND owner_user_id=OLD.owner_user_id) THEN
                    RAISE EXCEPTION 'current native scope permission may retire only with its owned account' USING ERRCODE='23514';
                END IF;
                RETURN OLD;
            END IF;
            RETURN NEW;
        END
        $scope$;
        DROP TRIGGER IF EXISTS channel_native_scope_fact_guard ON channel_native_scope_permissions;
        CREATE TRIGGER channel_native_scope_fact_guard BEFORE UPDATE OR DELETE ON channel_native_scope_permissions
            FOR EACH ROW EXECUTE FUNCTION harness_guard_native_scope_fact();
        -- Recompute only semantic projections, not input authority. This also
        -- applies retained scope denials to routes whose legacy grant was unknown.
        DO $native_validate$
        BEGIN
            IF (SELECT initial FROM __harness_native_fact_migration) THEN
                UPDATE channel_bindings SET native_scope_available=native_scope_available;
                UPDATE channel_binding_subconversations SET native_observed_at=native_observed_at;
            ELSE
                IF EXISTS(SELECT 1 FROM channel_bindings current CROSS JOIN LATERAL harness_project_native_binding(current) projected
                    WHERE ROW(current.native_available,current.native_availability_reason,current.native_observed_at)
                        IS DISTINCT FROM ROW(projected.native_available,projected.native_availability_reason,projected.native_observed_at)) THEN
                    RAISE EXCEPTION 'retained channel native aggregate disagrees with its canonical facts';
                END IF;
                IF EXISTS(SELECT 1 FROM channel_binding_subconversations child
                    LEFT JOIN channel_native_child_facts fact ON fact.owner_user_id=child.owner_user_id AND fact.binding_id=child.binding_id
                        AND fact.native_subconversation_id=child.native_subconversation_id
                    WHERE fact.binding_id IS NULL OR child.native_available IS DISTINCT FROM
                        (fact.native_available IS TRUE AND fact.native_blocker_reason IS NULL)
                        OR child.native_availability_reason IS DISTINCT FROM CASE
                            WHEN fact.native_available IS TRUE AND fact.native_blocker_reason IS NULL THEN NULL
                            ELSE COALESCE(fact.native_blocker_reason,CASE WHEN fact.native_available IS FALSE THEN 'subconversation_unavailable' END,
                                fact.native_legacy_reason,'visibility_unknown') END
                        OR child.native_observed_at IS DISTINCT FROM CASE WHEN fact.native_blocker_reason IS NOT NULL
                            THEN fact.native_blocker_observed_at ELSE fact.native_observed_at END) THEN
                    RAISE EXCEPTION 'retained native child projection disagrees with its canonical exact fact';
                END IF;
            END IF;
        END
        $native_validate$;
        """;
}
