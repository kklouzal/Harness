// Schema 42 (round 34, review/feature-audit-20261111/stage1-r34-design.md): Dream stage 1 nominates, the curator decides.
// A Dream row is a `nominate` request with Core-computed evidence provenance and an authority class; historical curated
// Dream rows keep their stored action. Pages are created in the schema-4 shape (DatabaseInitializer) and converted here,
// so a fresh database and an upgraded one reach the same catalog.
//
// Provenance and authority are computed in SQL, by one pair of functions that the Dream insert, the curator's recheck and
// this migration's backfill all call: there is no second implementation to drift.
internal static class MemoryNominationSchema
{
    // At most this many evidence entries (the Dream evidence bound) and this many speaker labels per entry.
    internal const int MaxSpeakersPerMessage = 4;
    // 16 entries of at most 4 labels of at most 131 characters with their hashes stay below this bound.
    internal const int MaxProvenanceBytes = 16_384;

    // One entry per still-visible evidence message (deleted or rewound messages drop out), oldest first:
    // message, at, origin (MemoryMaintenanceStore.DreamOriginSql), group (the run's multi_user_channel), voice (an inbound
    // voice event of the run), speakers (group user messages: each stored sender label, a salted hash of its native id, never
    // model-facing, whether that id is the owner's configured Cloak user id on a Cloak account, and whether the label maps to
    // two native ids in the conversation), toolsSucceeded (assistant messages: the run has a succeeded tool execution),
    // harnessEvents (present and true only for a user message Harness appended events to while its turn ran: a steered or
    // boundary wake, ConversationWakes; Core cannot tell which words are the person's) and unlistedSpeakers (present and
    // true only for a group user message with a sender the list leaves out: an unlabelled one, or more than the bound).
    // The owner's configured Cloak user id: users.cloak_user_id, stored as 32 lowercase hex digits; a native Cloak id compares
    // in that form (ChannelReplyRoster.NormalizedId). The evidence owner is the binding owner, and only a Cloak account's sender
    // can match (another channel type's native ids are a different namespace).
    internal static readonly string ProvenanceFunctionSql = $$"""
        CREATE OR REPLACE FUNCTION harness_memory_evidence_provenance(p_owner uuid, p_messages uuid[])
            RETURNS jsonb LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(jsonb_agg(entry.value ORDER BY entry.at, entry.id), '[]'::jsonb)
            FROM (
                SELECT message.id, message.created_at AS at, jsonb_strip_nulls(jsonb_build_object(
                    'message', message.id,
                    'at', message.created_at,
                    'origin', origin.value,
                    'group', COALESCE(run.multi_user_channel, FALSE),
                    'voice', EXISTS (SELECT 1 FROM channel_inbound_events voice
                        WHERE voice.owner_user_id=p_owner AND voice.run_id=message.run_id AND voice.channel_mode='voice'),
                    'harnessEvents', CASE WHEN message.role='user' AND EXISTS (SELECT 1 FROM conversation_wakes wake
                        WHERE wake.owner_user_id=p_owner AND wake.delivered_run_id=message.run_id
                          AND wake.delivery_kind IN ('steer', 'boundary')) THEN TRUE END,
                    'unlistedSpeakers', CASE WHEN message.role='user' AND COALESCE(run.multi_user_channel, FALSE) AND (
                        EXISTS (SELECT 1 FROM channel_inbound_events unlabelled
                            WHERE unlabelled.owner_user_id=p_owner AND unlabelled.run_id=message.run_id AND unlabelled.kind='message'
                              AND COALESCE(unlabelled.sender_label, '')='')
                        OR (SELECT count(*) FROM (SELECT DISTINCT labelled.sender_label, labelled.account_id, labelled.native_user_id
                            FROM channel_inbound_events labelled
                            WHERE labelled.owner_user_id=p_owner AND labelled.run_id=message.run_id AND labelled.kind='message'
                              AND labelled.sender_label<>'') listed) > {{MaxSpeakersPerMessage}}) THEN TRUE END,
                    'speakers', CASE WHEN message.role='user' AND COALESCE(run.multi_user_channel, FALSE) THEN COALESCE((
                        SELECT jsonb_agg(jsonb_build_object('label', speaker.label, 'hash', speaker.hash,
                                'owner', speaker.owner, 'ambiguous', speaker.ambiguous) ORDER BY speaker.label, speaker.hash)
                        FROM (
                            SELECT DISTINCT event.sender_label AS label,
                                   left(encode(sha256(convert_to(event.account_id::text || ':' || event.native_user_id, 'UTF8')), 'hex'), 16) AS hash,
                                   (account.type='cloak' AND owner_account.cloak_user_id IS NOT NULL
                                       AND owner_account.cloak_user_id=lower(replace(event.native_user_id, '-', ''))) AS owner,
                                   EXISTS (SELECT 1 FROM channel_inbound_events other
                                       WHERE other.owner_user_id=p_owner AND other.conversation_id=event.conversation_id
                                         AND other.sender_label=event.sender_label
                                         AND (other.native_user_id<>event.native_user_id OR other.account_id<>event.account_id)) AS ambiguous
                            FROM channel_inbound_events event
                            JOIN channel_accounts account ON account.id=event.account_id
                            LEFT JOIN users owner_account ON owner_account.id=p_owner
                            WHERE event.owner_user_id=p_owner AND event.run_id=message.run_id
                              AND event.kind='message' AND event.sender_label IS NOT NULL AND event.sender_label<>''
                            ORDER BY 1, 2
                            LIMIT {{MaxSpeakersPerMessage}}
                        ) speaker), '[]'::jsonb) END,
                    'toolsSucceeded', CASE WHEN message.role='assistant' THEN EXISTS (
                        SELECT 1 FROM tool_executions tool
                        WHERE tool.owner_user_id=p_owner AND tool.run_id=message.run_id AND tool.status='succeeded') END
                )) AS value
                FROM (SELECT DISTINCT unnest(p_messages) AS id) wanted
                JOIN messages message ON message.id=wanted.id AND message.owner_user_id=p_owner
                LEFT JOIN runs run ON run.id=message.run_id AND run.owner_user_id=p_owner
                CROSS JOIN LATERAL (SELECT {{MemoryMaintenanceStore.DreamOriginSql}} AS value) origin
                WHERE {{TranscriptVisibility.MessageSql("message")}}
                ORDER BY message.created_at, message.id
                LIMIT {{MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages}}
            ) entry
        $body$;

        -- The strongest class the evidence supports (design section 6, owner decisions 2026-11-15):
        -- direct   a user_request outside a group run, or one in a group run whose every speaker is the owner's Cloak id;
        -- speaker  a user_request in a group run whose speakers are all listed and unambiguous;
        -- observed no user_request at all, and an assistant message whose run had a succeeded tool call;
        -- reported anything else (orchestration input, unsupported assistant reports, ambiguous, unlabelled or unlisted
        --          speakers, and a user message carrying appended Harness events: human authority needs a message whose
        --          every word a person wrote, which counts as user_request for the observed rule all the same).
        CREATE OR REPLACE FUNCTION harness_memory_evidence_authority(p_provenance jsonb)
            RETURNS text LANGUAGE sql IMMUTABLE AS $body$
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM jsonb_array_elements(p_provenance) e
                    WHERE e->>'origin'='user_request' AND NOT e ? 'harnessEvents' AND (NOT (e->>'group')::boolean
                        OR (jsonb_array_length(COALESCE(e->'speakers', '[]'::jsonb)) > 0 AND NOT e ? 'unlistedSpeakers'
                            AND NOT EXISTS (SELECT 1 FROM jsonb_array_elements(e->'speakers') s
                                WHERE NOT (s->>'owner')::boolean)))) THEN 'direct'
                WHEN EXISTS (SELECT 1 FROM jsonb_array_elements(p_provenance) e
                    WHERE e->>'origin'='user_request' AND (e->>'group')::boolean
                      AND NOT e ? 'harnessEvents' AND NOT e ? 'unlistedSpeakers'
                      AND jsonb_array_length(COALESCE(e->'speakers', '[]'::jsonb)) > 0
                      AND NOT EXISTS (SELECT 1 FROM jsonb_array_elements(e->'speakers') s
                          WHERE (s->>'ambiguous')::boolean)) THEN 'speaker'
                WHEN NOT EXISTS (SELECT 1 FROM jsonb_array_elements(p_provenance) e WHERE e->>'origin'='user_request')
                    AND EXISTS (SELECT 1 FROM jsonb_array_elements(p_provenance) e
                        WHERE e->>'origin' IN ('assistant_report', 'delegated_assistant_report')
                          AND (e->>'toolsSucceeded')::boolean) THEN 'observed'
                ELSE 'reported'
            END
        $body$;
        """;

    internal static readonly string SchemaSql = $$"""
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS authority text;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS evidence_provenance jsonb;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS curation_stage text NOT NULL DEFAULT 'additive';
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS conflict_paths text[];
        {{ProvenanceFunctionSql}}
        DO $nominations$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='memory_write_candidates'::regclass
                    AND conname='memory_write_candidates_nomination_check') THEN
                -- Old-design Dream rows that are not curated yet become nominations (K10). Two rows the new identity
                -- would make equal (remember and revise of the same content on one page) keep the oldest.
                DELETE FROM memory_write_candidates duplicate
                USING memory_write_candidates kept
                WHERE duplicate.origin='dream' AND kept.origin='dream'
                  AND duplicate.status IN ('pending', 'processing') AND kept.status IN ('pending', 'processing')
                  AND duplicate.owner_user_id=kept.owner_user_id AND duplicate.agent_id=kept.agent_id
                  AND duplicate.content_hash=kept.content_hash AND duplicate.dream_page_id=kept.dream_page_id
                  AND (kept.created_at, kept.id) < (duplicate.created_at, duplicate.id);
                ALTER TABLE memory_write_candidates DROP CONSTRAINT IF EXISTS memory_write_candidates_action_check;
                UPDATE memory_write_candidates
                SET action='nominate',
                    evidence_provenance=harness_memory_evidence_provenance(owner_user_id, evidence_message_ids),
                    authority=harness_memory_evidence_authority(
                        harness_memory_evidence_provenance(owner_user_id, evidence_message_ids)),
                    -- Leases of the old build are dead after the deploy restart.
                    status=CASE WHEN status='processing' THEN 'pending' ELSE status END,
                    locked_at=NULL, lease_id=NULL,
                    available_at=CASE WHEN status='processing' THEN clock_timestamp() ELSE available_at END,
                    updated_at=GREATEST(clock_timestamp(), updated_at)
                WHERE origin='dream' AND status IN ('pending', 'processing', 'failed');
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_action_check
                    CHECK (action IN ('remember', 'revise', 'forget', 'nominate'));
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_nomination_check CHECK (
                    (origin='explicit' AND action IN ('remember', 'revise', 'forget'))
                    OR (origin='dream' AND (action='nominate' OR status='curated')));
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_authority_check CHECK (
                    (authority IS NULL OR authority IN ('direct', 'speaker', 'observed', 'reported'))
                    AND (action<>'nominate' OR (authority IS NOT NULL AND evidence_provenance IS NOT NULL)));
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_provenance_check CHECK (
                    evidence_provenance IS NULL OR (jsonb_typeof(evidence_provenance)='array'
                        AND jsonb_array_length(evidence_provenance) <= {{MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages}}
                        AND octet_length(evidence_provenance::text) <= {{MaxProvenanceBytes}}));
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_curation_stage_check CHECK (
                    curation_stage IN ('additive', 'change') AND (curation_stage='additive' OR action='nominate'));
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_conflict_paths_check CHECK (
                    conflict_paths IS NULL OR cardinality(conflict_paths) BETWEEN 1 AND 5);
            END IF;
        END $nominations$;
        """;
}
