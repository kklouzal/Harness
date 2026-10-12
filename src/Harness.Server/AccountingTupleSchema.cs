internal static class AccountingTupleSchema
{
    // Current tuple definitions live here once. NULL means wholly unknown,
    // not a zero counter or a partially known identity. The initializer applies
    // this inside its existing transaction before readiness/publication.
    internal static readonly string Sql = $$"""
        CREATE TEMPORARY TABLE expected_run_accounting_checks (
            prompt_tokens bigint, completion_tokens bigint, total_tokens bigint,
            provider_context_tokens bigint, provider_context_maximum_tokens bigint,
            CONSTRAINT runs_token_usage_check CHECK (
                (prompt_tokens IS NULL AND completion_tokens IS NULL AND total_tokens IS NULL)
                OR (prompt_tokens IS NOT NULL AND completion_tokens IS NOT NULL AND total_tokens IS NOT NULL
                    AND prompt_tokens >= 0 AND completion_tokens >= 0
                    AND total_tokens = prompt_tokens + completion_tokens)),
            CONSTRAINT runs_provider_context_usage_check CHECK (
                (provider_context_tokens IS NULL AND provider_context_maximum_tokens IS NULL)
                OR (provider_context_tokens IS NOT NULL AND provider_context_maximum_tokens IS NOT NULL
                    AND provider_context_tokens >= 0 AND provider_context_maximum_tokens > 0))
        ) ON COMMIT DROP;
        CREATE TEMPORARY TABLE expected_goal_accounting_checks (
            prompt_tokens integer, completion_tokens integer, total_tokens integer,
            provider_id uuid, provider_name text, provider_type text, provider_base_url text,
            provider_model text, provider_request_timeout_seconds integer,
            CONSTRAINT conversation_goal_ledger_updates_usage_check CHECK (
                (prompt_tokens IS NULL AND completion_tokens IS NULL AND total_tokens IS NULL)
                OR (prompt_tokens IS NOT NULL AND completion_tokens IS NOT NULL AND total_tokens IS NOT NULL
                    AND prompt_tokens >= 0 AND completion_tokens >= 0
                    AND total_tokens = prompt_tokens + completion_tokens)),
            CONSTRAINT conversation_goal_ledger_updates_provider_snapshot_check CHECK (
                (provider_id IS NULL AND provider_name IS NULL AND provider_type IS NULL
                    AND provider_base_url IS NULL AND provider_model IS NULL
                    AND provider_request_timeout_seconds IS NULL)
                OR (provider_id IS NOT NULL AND provider_name IS NOT NULL
                    AND provider_type IS NOT NULL AND provider_model IS NOT NULL
                    AND provider_request_timeout_seconds IS NOT NULL
                    AND provider_request_timeout_seconds BETWEEN 1 AND {{DatabaseInitializer.MaxRequestTimeoutSecondsSql}}))
        ) ON COMMIT DROP;
        CREATE TEMPORARY TABLE expected_wiki_tuple_checks (
            embedding public.vector, embedding_provider text, embedding_model text,
            embedding_dimensions integer, embedding_revision bigint, indexed_revision bigint,
            chunk_offset integer, chunk_keep_page_id uuid, chunk_keep_revision bigint,
            chunk_snapshot_revision bigint,
            CONSTRAINT memory_consolidation_page_state_embedding_shape_check CHECK (
                (embedding IS NULL AND embedding_provider IS NULL AND embedding_model IS NULL
                    AND embedding_dimensions IS NULL AND embedding_revision IS NULL)
                OR (embedding IS NOT NULL AND embedding_provider IS NOT NULL
                    AND embedding_provider=btrim(embedding_provider)
                    AND char_length(embedding_provider) BETWEEN 1 AND 2000
                    AND embedding_model IS NOT NULL AND embedding_model=btrim(embedding_model)
                    AND char_length(embedding_model) BETWEEN 1 AND 500
                    AND embedding_dimensions IS NOT NULL AND embedding_revision IS NOT NULL
                    AND embedding_dimensions BETWEEN 1 AND 4096
                    AND public.vector_dims(embedding)=embedding_dimensions
                    AND embedding_revision > 0)),
            CONSTRAINT memory_consolidation_page_state_chunk_shape_check CHECK (
                (chunk_offset=0 AND chunk_keep_page_id IS NULL
                    AND chunk_keep_revision IS NULL AND chunk_snapshot_revision IS NULL)
                OR (chunk_offset > 0 AND chunk_keep_page_id IS NOT NULL
                    AND chunk_keep_revision IS NOT NULL AND chunk_snapshot_revision IS NOT NULL
                    AND chunk_keep_revision > 0 AND chunk_snapshot_revision >= indexed_revision))
        ) ON COMMIT DROP;

        -- Only these two exact anonymous historical Wiki checks are superseded.
        -- Do not drop arbitrary/operator constraints by guessed name or substring.
        CREATE TEMPORARY TABLE legacy_wiki_tuple_checks (
            embedding public.vector, embedding_provider text, embedding_model text,
            embedding_dimensions integer, embedding_revision bigint, indexed_revision bigint,
            chunk_offset integer, chunk_keep_page_id uuid, chunk_keep_revision bigint,
            chunk_snapshot_revision bigint,
            CHECK ((embedding IS NULL AND embedding_provider IS NULL
                    AND embedding_model IS NULL AND embedding_dimensions IS NULL
                    AND embedding_revision IS NULL)
                OR (embedding IS NOT NULL AND embedding_provider IS NOT NULL
                    AND embedding_provider=btrim(embedding_provider)
                    AND char_length(embedding_provider) BETWEEN 1 AND 2000
                    AND embedding_model IS NOT NULL AND embedding_model=btrim(embedding_model)
                    AND char_length(embedding_model) BETWEEN 1 AND 500
                    AND embedding_dimensions BETWEEN 1 AND 4096
                    AND public.vector_dims(embedding)=embedding_dimensions
                    AND embedding_revision > 0)),
            CHECK ((chunk_offset=0 AND chunk_keep_page_id IS NULL
                    AND chunk_keep_revision IS NULL AND chunk_snapshot_revision IS NULL)
                OR (chunk_offset > 0 AND chunk_keep_page_id IS NOT NULL
                    AND chunk_keep_revision > 0 AND chunk_snapshot_revision >= indexed_revision))
        ) ON COMMIT DROP;

        DO $tuple_migration$
        DECLARE
            expected record;
            actual record;
            target_table regclass;
            reserved_name text;
        BEGIN
            FOR expected IN
                SELECT mapping.target, canonical.conname,
                       pg_get_constraintdef(canonical.oid, true) AS definition
                FROM (VALUES
                    ('runs', 'expected_run_accounting_checks'),
                    ('conversation_goal_ledger_updates', 'expected_goal_accounting_checks'),
                    ('memory_consolidation_page_state', 'expected_wiki_tuple_checks')
                ) mapping(target, template)
                JOIN pg_constraint canonical ON canonical.conrelid=mapping.template::regclass
                    AND canonical.contype='c'
                ORDER BY mapping.target, canonical.conname
            LOOP
                target_table := expected.target::regclass;
                -- Keep the fixed reserved identifier below PostgreSQL's name
                -- limit even for long canonical constraint names.
                reserved_name := '__harness_accounting_canonical';
                IF EXISTS (SELECT 1 FROM pg_constraint
                    WHERE conrelid=target_table AND conname=reserved_name) THEN
                    RAISE EXCEPTION 'reserved accounting migration constraint already exists: %', reserved_name;
                END IF;
                -- Compile the canonical expression against the actual table so
                -- attnums/type semantics can be compared without text guesses.
                EXECUTE format('ALTER TABLE %s ADD CONSTRAINT %I %s NOT VALID',
                    target_table, reserved_name, expected.definition);
                SELECT candidate.oid, candidate.contype, candidate.conkey, candidate.conbin,
                       candidate.convalidated,
                       canonical.contype AS expected_type, canonical.conkey AS expected_key,
                       canonical.conbin AS expected_expression
                INTO actual
                FROM pg_constraint canonical
                LEFT JOIN pg_constraint candidate
                    ON candidate.conrelid=target_table AND candidate.conname=expected.conname
                WHERE canonical.conrelid=target_table AND canonical.conname=reserved_name;
                IF actual.oid IS NOT NULL AND actual.contype=actual.expected_type
                    AND actual.conkey=actual.expected_key AND actual.conbin=actual.expected_expression THEN
                    EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I', target_table, reserved_name);
                    IF NOT actual.convalidated THEN
                        EXECUTE format('ALTER TABLE %s VALIDATE CONSTRAINT %I', target_table, expected.conname);
                    END IF;
                ELSE
                    IF actual.oid IS NOT NULL THEN
                        EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I', target_table, expected.conname);
                    END IF;
                    EXECUTE format('ALTER TABLE %s RENAME CONSTRAINT %I TO %I',
                        target_table, reserved_name, expected.conname);
                    -- Malformed retained rows fail initialization atomically,
                    -- naming the broken invariant; never infer or erase values.
                    EXECUTE format('ALTER TABLE %s VALIDATE CONSTRAINT %I', target_table, expected.conname);
                END IF;
            END LOOP;

            FOR actual IN
                SELECT candidate.conname
                FROM pg_constraint candidate
                WHERE candidate.conrelid='memory_consolidation_page_state'::regclass
                    AND candidate.contype='c'
                    AND candidate.conname NOT IN (
                        'memory_consolidation_page_state_embedding_shape_check',
                        'memory_consolidation_page_state_chunk_shape_check')
                    AND EXISTS (SELECT 1 FROM pg_constraint legacy
                        WHERE legacy.conrelid='legacy_wiki_tuple_checks'::regclass
                            AND legacy.contype='c'
                            AND pg_get_constraintdef(candidate.oid, true)=pg_get_constraintdef(legacy.oid, true))
            LOOP
                EXECUTE format('ALTER TABLE memory_consolidation_page_state DROP CONSTRAINT %I', actual.conname);
            END LOOP;
        END
        $tuple_migration$;
        """;
}
