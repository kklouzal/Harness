-- Export a private JSONL replay of one multi-user group voice binding with psql -X.
-- Pass owner_id, binding_id, start_utc (inclusive), and end_utc (exclusive) as -v variables.
-- Pass reference_only=true for a sidecar of retrospective native Audience rule inputs, never model inputs.
-- Pass include_display_names=true to add bounded, single-line native names from the individual human events.
-- An optional nonempty target_ids PostgreSQL UUID array restricts the targets without restricting their history.
-- Redirect stdout to a private file. Speaker aliases are stable within the binding, but the transcript can identify people.
-- This is a retained-data reconstruction. Current agent name and final event dispositions may differ from their historical
-- values, and earlier receipt creation proves availability of the transcript without proving when inference first read it.
-- Revisions and deletions are excluded because the snapshot no longer has their original text.
\set ON_ERROR_STOP on
\set QUIET on
\pset format unaligned
\pset tuples_only on
\pset pager off
\if :{?reference_only}
\else
\set reference_only false
\endif
\if :{?include_display_names}
\else
\set include_display_names false
\endif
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

WITH binding AS MATERIALIZED (
    SELECT b.id, b.owner_user_id, a.name AS agent, a.gender AS agent_gender
    FROM channel_bindings b
    JOIN agents a ON a.id = b.agent_id AND a.owner_user_id = b.owner_user_id
    WHERE b.id = :'binding_id'::uuid AND b.owner_user_id = :'owner_id'::uuid
), speakers AS MATERIALIZED (
    SELECT e.native_user_id,
           'Speaker ' || row_number() OVER (ORDER BY min(e.created_at), e.native_user_id COLLATE "C") AS alias
    FROM channel_inbound_events e
    JOIN binding b ON b.id = e.binding_id AND b.owner_user_id = e.owner_user_id
    WHERE e.kind = 'message' AND e.channel_mode = 'voice' AND e.conversation_kind = 'group'
    GROUP BY e.native_user_id
), targets AS (
    SELECT e.id, b.id AS binding_id, b.owner_user_id, b.agent, b.agent_gender, sp.alias AS speaker,
           CASE WHEN :'include_display_names'::boolean AND NOT :'reference_only'::boolean THEN
               NULLIF(rtrim(left(btrim(regexp_replace(e.native_user_display_name COLLATE "C",
                   U&'[\0001-\001F\007F-\009F\00A0\1680\2000-\200A\2028-\202F\205F\2066-\2069\3000]+',
                   ' ', 'g')), 40)), '')
           END AS speaker_name,
           e.content, e.created_at, COALESCE(e.occurred_at, e.created_at) AS at,
           e.status, e.disposition_detail
    FROM channel_inbound_events e
    JOIN binding b ON b.id = e.binding_id AND b.owner_user_id = e.owner_user_id
    JOIN speakers sp ON sp.native_user_id = e.native_user_id
    WHERE e.kind = 'message' AND e.channel_mode = 'voice' AND e.conversation_kind = 'group'
      AND e.turn_revision = 0 AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
      AND (e.status = 'admitted' OR (e.status = 'ignored' AND e.disposition = 'agent_name_not_present'))
      AND COALESCE(e.occurred_at, e.created_at) >= :'start_utc'::timestamptz
      AND COALESCE(e.occurred_at, e.created_at) < :'end_utc'::timestamptz
      AND (NOT :'replay_filter_targets'::boolean OR e.id = ANY(:'target_ids'::uuid[]))
)
SELECT CASE WHEN :'reference_only'::boolean THEN jsonb_build_object(
    'id', t.id,
    'at', t.at,
    'reference', jsonb_build_object('agent_gender', t.agent_gender, 'last_reply', ctx.reference_reply,
        'earlier', ctx.reference_earlier))
ELSE jsonb_build_object(
    'id', t.id,
    'at', t.at,
    'baseline', COALESCE(s.live_decision, CASE WHEN t.status = 'admitted' THEN 'respond' ELSE 'ignore' END),
    'reason', COALESCE(s.live_reason, CASE
        WHEN t.status = 'ignored' THEN 'none'
        WHEN t.disposition_detail = 'audience' THEN 'audience'
        ELSE 'unrecorded' END),
    'audience', CASE WHEN s.event_id IS NOT NULL THEN jsonb_build_object(
        'release', s.release, 'scored_at', s.scored_at, 'latency_ms', s.latency_ms,
        'probability', s.agent_probability,
        'agent_top', CASE WHEN s.agent_probability IS NOT NULL AND s.people IS NOT NULL THEN
            NOT EXISTS (SELECT 1 FROM jsonb_array_elements(s.people) person
                WHERE NOT (person->>'isAgent')::boolean AND (person->>'probability')::double precision > s.agent_probability)
            END,
        'has_error', s.error IS NOT NULL) END,
    'scene', jsonb_build_object(
        'agent', t.agent, 'speaker', t.speaker, 'utterance', t.content,
        'history', ctx.history, 'playback', ctx.playback,
        'room', jsonb_build_object('roster_source', s.roster_source, 'present_count', s.present_count,
            'active_speakers', s.active_speakers, 'crowded', s.crowded))
        || jsonb_strip_nulls(jsonb_build_object('speaker_name', t.speaker_name))) END
FROM targets t
LEFT JOIN channel_addressee_scores s ON s.event_id = t.id AND s.binding_id = t.binding_id AND s.owner_user_id = t.owner_user_id
CROSS JOIN LATERAL (
    -- Keep the production voice lookback and its individual bounds for human and agent lines. A first-audio marker
    -- records handoff to the bridge, which can still wait for a quiet room. Only confirmed playback with no partial
    -- delivery error contributes text. The retained text is an approximation of synthesized speech, not an audio record.
    WITH recent_replies AS MATERIALIZED (
        SELECT o.id, o.content, o.first_audio_at,
               COALESCE(o.first_audio_at, o.completed_at) AS heard_at,
               (o.status = 'played' AND o.completed_at IS NOT NULL
                   OR o.status IN ('playing', 'indeterminate') AND o.first_audio_at IS NOT NULL) AS reference_eligible,
               COALESCE(o.completed_at, CASE WHEN o.status = 'indeterminate' THEN LEAST(o.updated_at, t.at) END, t.at)
                   AS reference_ended_at,
               CASE
                   WHEN o.status = 'played' AND o.last_error IS NULL AND o.completed_at < t.at THEN 'completed'
                   WHEN o.status IN ('played', 'indeterminate') AND COALESCE(o.completed_at, o.updated_at) < t.at
                       THEN 'ended_unconfirmed'
                   ELSE 'in_progress_or_unconfirmed'
               END AS playback_state,
               CASE
                   WHEN o.status IN ('played', 'indeterminate') AND COALESCE(o.completed_at, o.updated_at) < t.at
                       THEN COALESCE(o.completed_at, o.updated_at)
               END AS settled_at,
               sp.alias AS addressed_to
        FROM channel_voice_outbox o
        LEFT JOIN runs r ON r.id = o.source_run_id AND r.owner_user_id = o.owner_user_id
        LEFT JOIN channel_inbound_events origin ON origin.id = COALESCE(r.channel_origin_event_id, o.source_event_id)
            AND origin.owner_user_id = o.owner_user_id AND origin.binding_id = t.binding_id
        LEFT JOIN speakers sp ON sp.native_user_id = origin.native_user_id
        WHERE o.binding_id = t.binding_id AND o.owner_user_id = t.owner_user_id AND o.source_run_id IS NOT NULL
          AND o.created_at >= t.at - interval '12 minutes' AND o.created_at < t.at
          AND (o.first_audio_at < t.at OR (o.first_audio_at IS NULL AND o.status = 'played' AND o.completed_at < t.at))
        ORDER BY heard_at DESC, o.id DESC
        LIMIT 8
    ), earlier_humans AS (
        SELECT e.id, COALESCE(e.occurred_at, e.created_at) AS at, sp.alias AS speaker, e.content,
               CASE WHEN :'include_display_names'::boolean AND NOT :'reference_only'::boolean THEN
                   NULLIF(rtrim(left(btrim(regexp_replace(e.native_user_display_name COLLATE "C",
                       U&'[\0001-\001F\007F-\009F\00A0\1680\2000-\200A\2028-\202F\205F\2066-\2069\3000]+',
                       ' ', 'g')), 40)), '')
               END AS speaker_name
        FROM channel_inbound_events e
        JOIN speakers sp ON sp.native_user_id = e.native_user_id
        WHERE e.binding_id = t.binding_id AND e.owner_user_id = t.owner_user_id
          AND e.kind = 'message' AND e.channel_mode = 'voice' AND e.conversation_kind = 'group'
          AND e.turn_revision = 0 AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
          AND (e.status = 'admitted' OR (e.status = 'ignored' AND e.disposition = 'agent_name_not_present'))
          AND e.created_at >= t.at - interval '12 minutes' AND e.created_at <= t.created_at
          AND COALESCE(e.occurred_at, e.created_at) >= t.at - interval '120 seconds'
          AND COALESCE(e.occurred_at, e.created_at) < t.at
        ORDER BY at DESC, e.id DESC
        LIMIT 16
    ), history AS (
        SELECT h.id, h.at, h.speaker, h.content, 'human' AS role, NULL::text AS addressed_to, h.speaker_name
        FROM earlier_humans h
        UNION ALL
        SELECT r.id, r.heard_at, t.agent, r.content, 'agent', r.addressed_to, NULL::text AS speaker_name
        FROM recent_replies r
        -- A stored terminal reply can exceed the renderer's 4,000 UTF-16 character speech budget. A UTF-8
        -- byte count at or below it proves this text alone could not exceed that budget.
        WHERE r.playback_state = 'completed' AND r.heard_at >= t.at - interval '120 seconds'
          AND octet_length(r.content) <= 4000
    )
    SELECT (SELECT COALESCE(jsonb_agg(jsonb_strip_nulls(jsonb_build_object(
                    'speaker', h.speaker, 'text', h.content, 'seconds_ago', extract(epoch FROM t.at - h.at),
                    'role', h.role, 'addressed_to', h.addressed_to, 'speaker_name', h.speaker_name))
                ORDER BY h.at, h.role, h.id), '[]'::jsonb)
            FROM history h) AS history,
           (SELECT jsonb_build_object('state', playback_state,
                    'started_seconds_ago', extract(epoch FROM t.at - first_audio_at),
                    'ended_seconds_ago', extract(epoch FROM t.at - settled_at), 'addressed_to', addressed_to)
            FROM recent_replies ORDER BY heard_at DESC, id DESC LIMIT 1) AS playback,
           (SELECT jsonb_build_object('text', content,
                    'started_seconds_ago', extract(epoch FROM t.at - heard_at),
                    'ended_seconds_ago', extract(epoch FROM t.at - reference_ended_at), 'addressed_to', addressed_to)
            FROM recent_replies WHERE reference_eligible ORDER BY heard_at DESC, id DESC LIMIT 1) AS reference_reply,
           -- The retrospective rule is evaluated with the production query's occurrence-time history window. Its live
           -- counterpart could only read the rows visible at the time its query ran, which the snapshot cannot prove.
           (SELECT COALESCE(jsonb_agg(jsonb_build_object('speaker', h.speaker,
                        'seconds_ago', extract(epoch FROM t.at - h.at)) ORDER BY h.at, h.id), '[]'::jsonb)
            FROM (
                SELECT e.id, COALESCE(e.occurred_at, e.created_at) AS at, sp.alias AS speaker
                FROM channel_inbound_events e
                JOIN speakers sp ON sp.native_user_id = e.native_user_id
                WHERE e.binding_id = t.binding_id AND e.owner_user_id = t.owner_user_id AND e.kind = 'message'
                  AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
                  AND (e.status = 'admitted' OR (e.status = 'ignored' AND e.disposition = 'agent_name_not_present'))
                  AND e.created_at >= t.at - interval '12 minutes' AND e.created_at < t.at + interval '10 minutes'
                  AND COALESCE(e.occurred_at, e.created_at) >= t.at - interval '120 seconds'
                  AND COALESCE(e.occurred_at, e.created_at) < t.at
                ORDER BY at DESC, e.id DESC
                LIMIT 16
            ) h) AS reference_earlier
) ctx
ORDER BY t.at, t.id;

ROLLBACK;
