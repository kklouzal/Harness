internal static class MemoryIndexSchema
{
    internal static readonly string Sql = $$"""
        ALTER TABLE memory_index_jobs ALTER COLUMN attempts TYPE bigint;
        ALTER TABLE memory_index_jobs DROP CONSTRAINT IF EXISTS memory_index_jobs_attempts_json_safe;
        ALTER TABLE memory_index_jobs ADD CONSTRAINT memory_index_jobs_attempts_json_safe
            CHECK(attempts BETWEEN 0 AND {{ProviderTelemetryContract.MaxJsonSafeInteger}});
        ALTER TABLE agent_memories ADD COLUMN IF NOT EXISTS embedding_provider_fingerprint bytea
            CHECK(embedding_provider_fingerprint IS NULL OR octet_length(embedding_provider_fingerprint)=32);
        CREATE UNIQUE INDEX IF NOT EXISTS agent_memories_chunk_identity_idx
            ON agent_memories(source_message_id,owner_user_id,agent_id,embedding_provider_fingerprint,embedding_dimensions);
        CREATE TABLE IF NOT EXISTS agent_memory_embedding_chunks(
            source_message_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            provider_fingerprint bytea NOT NULL CHECK(octet_length(provider_fingerprint)=32),
            dimensions integer NOT NULL CHECK(dimensions BETWEEN 1 AND {{HarnessProviderLimits.MaxEmbeddingDimensions}}),
            ordinal integer NOT NULL CHECK(ordinal BETWEEN 1 AND {{HarnessProviderLimits.MaxEmbeddingChunks - 1}}),
            embedding public.vector NOT NULL CHECK(public.vector_dims(embedding)=dimensions),
            PRIMARY KEY(source_message_id,ordinal),
            FOREIGN KEY(source_message_id,owner_user_id,agent_id,provider_fingerprint,dimensions)
                REFERENCES agent_memories(source_message_id,owner_user_id,agent_id,embedding_provider_fingerprint,embedding_dimensions)
                ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
        );
        ALTER TABLE memory_consolidation_page_state ADD COLUMN IF NOT EXISTS embedding_provider_fingerprint bytea
            CHECK(embedding_provider_fingerprint IS NULL OR octet_length(embedding_provider_fingerprint)=32);
        CREATE UNIQUE INDEX IF NOT EXISTS memory_consolidation_chunk_identity_idx
            ON memory_consolidation_page_state(page_id,owner_user_id,agent_id,embedding_provider_fingerprint,embedding_dimensions,embedding_revision);
        CREATE TABLE IF NOT EXISTS memory_consolidation_embedding_chunks(
            page_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            provider_fingerprint bytea NOT NULL CHECK(octet_length(provider_fingerprint)=32),
            dimensions integer NOT NULL CHECK(dimensions BETWEEN 1 AND {{HarnessProviderLimits.MaxEmbeddingDimensions}}),
            revision bigint NOT NULL CHECK(revision>0),
            ordinal integer NOT NULL CHECK(ordinal BETWEEN 1 AND {{HarnessProviderLimits.MaxEmbeddingChunks - 1}}),
            embedding public.vector NOT NULL CHECK(public.vector_dims(embedding)=dimensions),
            PRIMARY KEY(page_id,ordinal),
            FOREIGN KEY(page_id,owner_user_id,agent_id,provider_fingerprint,dimensions,revision)
                REFERENCES memory_consolidation_page_state(page_id,owner_user_id,agent_id,embedding_provider_fingerprint,embedding_dimensions,embedding_revision)
                ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
        );
        -- EmbeddingIndexProfile: the profile fingerprint is the embedding-space identity
        -- of stored vectors (no request timeout); the attempt fingerprint, the profile's
        -- former formula, keys index jobs and failures so a timeout change still retries.
        CREATE OR REPLACE FUNCTION harness_embedding_attempt_fingerprint(p providers)
        RETURNS bytea LANGUAGE SQL IMMUTABLE AS $attempt$
            SELECT sha256(convert_to(string_agg(octet_length(convert_to(field,'UTF8'))::text || ':' || field,'' ORDER BY ordinal),'UTF8'))
            FROM unnest(ARRAY[p.id::text,p.type,coalesce(p.base_url,''),p.model,
                coalesce(p.embedding_dimensions::text,''),p.configuration::text,p.request_timeout_seconds::text,'{{EmbeddingIndexProfile.PolicyVersion}}']
                || CASE WHEN p.embedding_space_generation > 0
                    THEN ARRAY[p.embedding_space_generation::text] ELSE ARRAY[]::text[] END)
                WITH ORDINALITY AS fields(field,ordinal);
        $attempt$;
        DO $space_identity$
        DECLARE relabel boolean := EXISTS (SELECT 1 FROM pg_proc
            WHERE proname='harness_embedding_profile_fingerprint'
              AND pg_get_functiondef(oid) LIKE '%request_timeout_seconds%');
        BEGIN
            CREATE OR REPLACE FUNCTION harness_embedding_profile_fingerprint(p providers)
            RETURNS bytea LANGUAGE SQL IMMUTABLE AS $profile$
                SELECT sha256(convert_to(string_agg(octet_length(convert_to(field,'UTF8'))::text || ':' || field,'' ORDER BY ordinal),'UTF8'))
                FROM unnest(ARRAY[p.id::text,p.type,coalesce(p.base_url,''),p.model,
                    coalesce(p.embedding_dimensions::text,''),p.configuration::text,'{{EmbeddingIndexProfile.PolicyVersion}}']
                    || CASE WHEN p.embedding_space_generation > 0
                        THEN ARRAY[p.embedding_space_generation::text] ELSE ARRAY[]::text[] END)
                    WITH ORDINALITY AS fields(field,ordinal);
            $profile$;
            -- Once, when replacing the formula that included the timeout: vectors that
            -- were current under it are current under the new identity. Relabel them
            -- (and their chunks, checked at commit by the deferred keys); never rebuild.
            -- Vectors already stale stay stale and are rebuilt as before.
            IF relabel THEN
                UPDATE agent_memory_embedding_chunks chunk
                SET provider_fingerprint=harness_embedding_profile_fingerprint(p)
                FROM agent_memories memory JOIN providers p
                    ON p.id::text=memory.embedding_provider AND (p.owner_user_id IS NULL OR p.owner_user_id=memory.owner_user_id)
                WHERE chunk.source_message_id=memory.source_message_id
                  AND chunk.provider_fingerprint=memory.embedding_provider_fingerprint
                  AND memory.embedding_provider_fingerprint=harness_embedding_attempt_fingerprint(p);
                UPDATE agent_memories memory
                SET embedding_provider_fingerprint=harness_embedding_profile_fingerprint(p)
                FROM providers p
                WHERE p.id::text=memory.embedding_provider AND (p.owner_user_id IS NULL OR p.owner_user_id=memory.owner_user_id)
                  AND memory.embedding_provider_fingerprint=harness_embedding_attempt_fingerprint(p);
                UPDATE memory_consolidation_embedding_chunks chunk
                SET provider_fingerprint=harness_embedding_profile_fingerprint(p)
                FROM memory_consolidation_page_state page JOIN providers p
                    ON p.id::text=page.embedding_provider AND (p.owner_user_id IS NULL OR p.owner_user_id=page.owner_user_id)
                WHERE chunk.page_id=page.page_id
                  AND chunk.provider_fingerprint=page.embedding_provider_fingerprint
                  AND page.embedding_provider_fingerprint=harness_embedding_attempt_fingerprint(p);
                UPDATE memory_consolidation_page_state page
                SET embedding_provider_fingerprint=harness_embedding_profile_fingerprint(p)
                FROM providers p
                WHERE p.id::text=page.embedding_provider AND (p.owner_user_id IS NULL OR p.owner_user_id=page.owner_user_id)
                  AND page.embedding_provider_fingerprint=harness_embedding_attempt_fingerprint(p);
            END IF;
        END $space_identity$;
        CREATE OR REPLACE FUNCTION harness_reset_memory_index_failure()
        RETURNS trigger LANGUAGE plpgsql AS $reset$
        BEGIN
            IF NEW.last_error IS NULL AND NEW.locked_at IS NULL
                AND NEW.available_at IS DISTINCT FROM OLD.available_at THEN
                NEW.failure_attempts=0; NEW.failure_kind=NULL; NEW.failure_code=NULL; NEW.quarantined_at=NULL;
            END IF;
            RETURN NEW;
        END $reset$;
        DROP TRIGGER IF EXISTS memory_index_failure_reset ON memory_index_jobs;
        CREATE TRIGGER memory_index_failure_reset BEFORE UPDATE ON memory_index_jobs
            FOR EACH ROW EXECUTE FUNCTION harness_reset_memory_index_failure();
        """;
}
