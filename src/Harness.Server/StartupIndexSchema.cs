internal static class StartupIndexSchema
{
    // Compile these authoritative definitions against empty LIKE tables:
    // PostgreSQL selects the target's real types, collations and default opclasses
    // without scanning retained data just to verify an unchanged index.
    internal const string Sql = """
        CREATE TEMPORARY TABLE expected_memory_index (LIKE agent_memories) ON COMMIT DROP;
        CREATE INDEX expected_memory_scope ON expected_memory_index (
            owner_user_id, agent_id, embedding_provider, embedding_model, embedding_dimensions,
            created_at DESC, memory_id);
        CREATE TEMPORARY TABLE expected_reasoning_index (LIKE reasoning_messages) ON COMMIT DROP;
        CREATE INDEX expected_reasoning_order ON expected_reasoning_index (conversation_id, created_at, id);
        CREATE TEMPORARY TABLE expected_outbox_index (LIKE channel_outbox) ON COMMIT DROP;
        CREATE INDEX expected_outbox_route ON expected_outbox_index (
            owner_user_id, account_id, conversation_kind, native_scope_id,
            native_conversation_id, native_thread_id, native_target_user_id,
            native_group_id, created_at, source_run_sequence, id)
            WHERE status IN ('queued', 'sending');
        CREATE TEMPORARY TABLE expected_compaction_index (LIKE conversation_compactions) ON COMMIT DROP;
        CREATE INDEX expected_compaction_success ON expected_compaction_index (
            owner_user_id, conversation_id, created_at, id) WHERE status='succeeded';
        CREATE TEMPORARY TABLE expected_retirement_index (LIKE managed_attachment_retirements) ON COMMIT DROP;
        CREATE INDEX expected_retirement_pending_source ON expected_retirement_index (
            owner_user_id, source_channel_event_id, channel_source_mutation_revision)
            WHERE completed_at IS NULL AND reason='channel_discarded';

        DO $index_migration$
        DECLARE
            definition record;
            actual record;
            expected record;
            target_table regclass;
            target_namespace oid;
            target_schema text;
        BEGIN
            FOR definition IN SELECT * FROM (VALUES
                ('agent_memories', 'agent_memories_scope_model_idx', 'expected_memory_scope'),
                ('reasoning_messages', 'reasoning_messages_conversation_order_idx', 'expected_reasoning_order'),
                ('channel_outbox', 'channel_outbox_route_work_idx', 'expected_outbox_route'),
                ('conversation_compactions', 'conversation_compactions_owner_success_order_idx', 'expected_compaction_success'),
                ('managed_attachment_retirements', 'managed_attachment_retirements_pending_source_idx', 'expected_retirement_pending_source')
            ) AS definitions(table_name, index_name, template_name)
            LOOP
                target_table := definition.table_name::regclass;
                SELECT relation.relnamespace, namespace.nspname
                INTO STRICT target_namespace, target_schema
                FROM pg_class relation JOIN pg_namespace namespace ON namespace.oid=relation.relnamespace
                WHERE relation.oid=target_table;
                SELECT relation.oid, relation.relkind, relation.relam,
                       index_definition.*,
                       ARRAY(SELECT attribute.attname FROM unnest(index_definition.indkey) WITH ORDINALITY key(attnum, position)
                             JOIN pg_attribute attribute ON attribute.attrelid=index_definition.indrelid
                                 AND attribute.attnum=key.attnum ORDER BY key.position) AS key_names,
                       pg_get_expr(index_definition.indpred,index_definition.indrelid) AS predicate
                INTO actual
                FROM pg_class relation LEFT JOIN pg_index index_definition ON index_definition.indexrelid=relation.oid
                WHERE relation.relnamespace=target_namespace AND relation.relname=definition.index_name;
                IF actual.oid IS NOT NULL AND (actual.relkind <> 'i' OR actual.indrelid IS DISTINCT FROM target_table::oid) THEN
                    RAISE EXCEPTION 'reserved startup index name is not an index on its owned table: %.%', target_schema, definition.index_name;
                END IF;
                SELECT relation.relam, index_definition.*,
                       ARRAY(SELECT attribute.attname FROM unnest(index_definition.indkey) WITH ORDINALITY key(attnum, position)
                             JOIN pg_attribute attribute ON attribute.attrelid=index_definition.indrelid
                                 AND attribute.attnum=key.attnum ORDER BY key.position) AS key_names,
                       pg_get_expr(index_definition.indpred,index_definition.indrelid) AS predicate,
                       pg_get_indexdef(relation.oid,0,false) AS index_definition_sql
                INTO STRICT expected
                FROM pg_class relation JOIN pg_index index_definition ON index_definition.indexrelid=relation.oid
                WHERE relation.oid=definition.template_name::regclass;

                IF actual.oid IS NOT NULL AND actual.relam=expected.relam
                    AND actual.indisvalid AND actual.indisready AND actual.indislive
                    AND NOT actual.indisunique AND NOT actual.indisexclusion
                    AND actual.indnkeyatts=expected.indnkeyatts AND actual.indnatts=expected.indnatts
                    AND actual.key_names=expected.key_names
                    AND actual.indoption=expected.indoption AND actual.indcollation=expected.indcollation
                    AND actual.indclass=expected.indclass AND actual.indexprs IS NULL
                    AND actual.predicate IS NOT DISTINCT FROM expected.predicate THEN
                    CONTINUE;
                END IF;
                IF actual.oid IS NOT NULL THEN
                    IF EXISTS (SELECT 1 FROM pg_constraint WHERE conindid=actual.oid) THEN
                        RAISE EXCEPTION 'reserved startup index backs a constraint; refusing to remove its contract: %.%', target_schema, definition.index_name;
                    END IF;
                    EXECUTE format('DROP INDEX %I.%I',target_schema,definition.index_name);
                END IF;
                -- Reuse PostgreSQL's parsed canonical suffix, not a separately
                -- maintained copy of key ordering/options/predicate syntax.
                EXECUTE format('CREATE INDEX %I ON %s%s',definition.index_name,target_table,
                    substr(expected.index_definition_sql,strpos(expected.index_definition_sql,' USING ')));
            END LOOP;
        END
        $index_migration$;
        """;
}
