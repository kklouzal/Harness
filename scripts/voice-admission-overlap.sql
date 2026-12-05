-- Export the bridge observation of another speaker at each target's utterance end.
-- Use the same owner_id, binding_id, start_utc, end_utc, and optional target_ids as voice-admission-replay.sql.
-- This private JSONL contains only the event ID, UTC timestamp, and nullable Boolean observation.
\set ON_ERROR_STOP on
\set QUIET on
\pset format unaligned
\pset tuples_only on
\pset pager off
\if :{?target_ids}
\set replay_filter_targets true
\else
\set replay_filter_targets false
\set target_ids '{}'
\endif

BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL statement_timeout = '60s';

SELECT isfinite(:'start_utc'::timestamptz) AND isfinite(:'end_utc'::timestamptz)
    AND :'start_utc'::timestamptz < :'end_utc'::timestamptz AS replay_valid_dates,
    EXISTS (
        SELECT 1
        FROM channel_bindings b
        JOIN agents a ON a.id = b.agent_id AND a.owner_user_id = b.owner_user_id
        WHERE b.id = :'binding_id'::uuid AND b.owner_user_id = :'owner_id'::uuid
          AND b.multi_user AND b.channel_mode = 'voice' AND b.conversation_kind = 'group'
    ) AS replay_valid_binding,
    NOT :'replay_filter_targets'::boolean OR cardinality(:'target_ids'::uuid[]) > 0 AS replay_valid_targets
\gset
\if :replay_valid_dates
\else
DO $$ BEGIN RAISE EXCEPTION 'Specify a finite, increasing replay interval'; END $$;
\endif
\if :replay_valid_binding
\else
DO $$ BEGIN RAISE EXCEPTION 'The owner and binding must identify a multi-user group voice binding'; END $$;
\endif
\if :replay_valid_targets
\else
DO $$ BEGIN RAISE EXCEPTION 'An explicit target_ids filter must contain at least one UUID'; END $$;
\endif

WITH targets AS (
    SELECT e.id, e.owner_user_id, e.account_id, e.native_scope_id, e.native_conversation_id, e.native_message_id,
           COALESCE(e.occurred_at, e.created_at) AS at
    FROM channel_inbound_events e
    WHERE e.binding_id = :'binding_id'::uuid AND e.owner_user_id = :'owner_id'::uuid
      AND e.kind = 'message' AND e.channel_mode = 'voice' AND e.conversation_kind = 'group'
      AND e.turn_revision = 0 AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
      AND (e.status = 'admitted' OR (e.status = 'ignored' AND e.disposition = 'agent_name_not_present'))
      AND COALESCE(e.occurred_at, e.created_at) >= :'start_utc'::timestamptz
      AND COALESCE(e.occurred_at, e.created_at) < :'end_utc'::timestamptz
      AND (NOT :'replay_filter_targets'::boolean OR e.id = ANY(:'target_ids'::uuid[]))
)
SELECT jsonb_build_object(
    'id', t.id, 'at', t.at,
    -- The scalar result permits zero or one source row. Duplicates raise a cardinality error before publication.
    'others_speaking', (
        SELECT NULLIF(flag, 'null'::jsonb)::boolean
        FROM unnest(array_agg(a.detail #> '{turn,othersSpeaking}') FILTER (WHERE a.id IS NOT NULL)) AS flags(flag)
    ))
FROM targets t
LEFT JOIN channel_voice_activity a ON a.owner_user_id = t.owner_user_id AND a.account_id = t.account_id
    AND a.native_scope_id IS NOT DISTINCT FROM t.native_scope_id
    AND a.native_conversation_id = t.native_conversation_id AND a.native_message_id = t.native_message_id
    AND a.kind = 'utterance'
GROUP BY t.id, t.at
ORDER BY t.at, t.id;

ROLLBACK;
