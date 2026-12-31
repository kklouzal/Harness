namespace Harness.Server.Tests;

// Restores the schema-65 catalog from schema 70: the indexes and functions of background work (70); the search by words (69); one unanswered question per conversation, whose newest stays, and the promotion
// function and trigger with which an open question held the queued messages (66); jobs do not know that a turn waits for them,
// and a member waits only for a running one (68). What branches added goes last (67).
public static class SchemaSixtyFiveRestore
{
    internal const string Sql = BackgroundWorkSchemaRollback.Sql + MessageWordSearchSchemaRollback.Sql + """
        DO $restore67$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 68 THEN RETURN; END IF;
            ALTER TABLE exec_jobs DROP COLUMN yielded;
            EXECUTE replace(pg_get_functiondef('harness_member_waits_for_children()'::regprocedure),
                'command.status IN (''queued'',''running'')', 'command.status = ''running''');

            DELETE FROM user_notification_events event USING pending_user_questions question, pending_user_questions newer
            WHERE event.question_execution_id=question.tool_execution_id AND newer.conversation_id=question.conversation_id
              AND (newer.created_at, newer.tool_execution_id) > (question.created_at, question.tool_execution_id);
            DELETE FROM pending_user_questions question USING pending_user_questions newer
            WHERE newer.conversation_id=question.conversation_id
              AND (newer.created_at, newer.tool_execution_id) > (question.created_at, question.tool_execution_id);
            DROP INDEX channel_outbox_question_retirement_idx;
            UPDATE channel_outbox SET elicitation_retired_at=NULL, elicitation_retirement_attempts=0, elicitation_retirement_error=NULL
            WHERE source_elicitation_id IS NULL;
            ALTER TABLE channel_outbox DROP CONSTRAINT channel_outbox_elicitation_retirement_check;
            ALTER TABLE channel_outbox ADD CONSTRAINT channel_outbox_elicitation_retirement_check
                CHECK (elicitation_retirement_attempts >= 0
                    AND (elicitation_retirement_error IS NULL OR char_length(elicitation_retirement_error) <= 1000)
                    AND (source_elicitation_id IS NOT NULL OR (elicitation_retired_at IS NULL
                        AND elicitation_retirement_attempts = 0 AND elicitation_retirement_error IS NULL)));
            DROP INDEX pending_user_questions_conversation_idx;
            ALTER TABLE pending_user_questions DROP COLUMN channel_answers;
            ALTER TABLE pending_user_questions DROP CONSTRAINT pending_user_questions_pkey;
            ALTER TABLE pending_user_questions ADD CONSTRAINT pending_user_questions_pkey PRIMARY KEY (conversation_id);
            ALTER TABLE pending_user_questions ADD CONSTRAINT pending_user_questions_tool_execution_id_key UNIQUE (tool_execution_id);

            CREATE OR REPLACE FUNCTION promote_pending_run_steering() RETURNS trigger AS $function$
            DECLARE
                target_conversation uuid;
                ended record;
                pending record;
                active_run uuid;
                active_takes_queue boolean;
                owner_run uuid;
                same_content boolean;
                request_taken boolean;
                next_run uuid;
                next_message uuid;
            BEGIN
                -- A deletion that stops the run first keeps what waits behind it unsent.
                IF current_setting('harness.hold_turn_queue', true) = 'on' THEN RETURN NULL; END IF;
                IF TG_TABLE_NAME = 'runs' THEN
                    -- Deferred to commit: re-read the final row, which may since have been
                    -- deleted with its conversation (cascading these requests too).
                    SELECT conversation_id INTO target_conversation
                    FROM runs WHERE id=NEW.id AND status NOT IN ('queued','running');
                ELSE
                    -- A question was removed (pending_user_questions_release_turn_queue).
                    target_conversation := OLD.conversation_id;
                END IF;
                IF target_conversation IS NULL THEN RETURN NULL; END IF;
                -- The run that just ended, and any ended run whose queue was held. Each run's row lock orders this with
                -- a message that joins a held queue (ConversationTurnQueueService).
                FOR ended IN
                    SELECT r.id, r.owner_user_id, r.conversation_id, r.execution_scope_id
                    FROM runs r
                    JOIN (SELECT run_id, min(created_at) AS first_waiting FROM run_steering_requests
                          WHERE conversation_id=target_conversation AND delivery_status='pending'
                            AND disposition IN ('boundary','queued')
                          GROUP BY run_id) waiting ON waiting.run_id=r.id
                    WHERE r.status NOT IN ('queued','running')
                    ORDER BY waiting.first_waiting, r.id
                    FOR UPDATE OF r
                LOOP
                    next_run := NULL;
                    next_message := NULL;
                    -- The ended run held the conversation's single active slot, and other
                    -- writers saw it active until this commit, so normally none exists.
                    -- A run that is active anyway (the answer to a question whose removal
                    -- released a held queue; defensively, any other) takes the requests at
                    -- its own boundary or end instead of failing this transaction. A queued
                    -- message joins only a run an ordinary turn can follow, as at acceptance;
                    -- behind any other it stays where it is until that run has ended.
                    SELECT active.id, COALESCE(scope.kind='ordinary', FALSE)
                               AND NOT EXISTS (SELECT 1 FROM cron_job_runs WHERE run_id=active.id)
                    INTO active_run, active_takes_queue
                    FROM runs active LEFT JOIN execution_scopes scope ON scope.id=active.execution_scope_id
                    WHERE active.conversation_id=ended.conversation_id AND active.status IN ('queued','running')
                      AND active.id<>ended.id;
                    -- Steering was meant for the ended run and goes first; queued messages follow, each in acceptance order.
                    FOR pending IN
                        SELECT id, request_id, content, disposition, attachment_ids FROM run_steering_requests
                        WHERE run_id=ended.id AND disposition IN ('boundary','queued') AND delivery_status='pending'
                        ORDER BY (disposition='queued'), created_at, id FOR UPDATE
                    LOOP
                        -- A client that already sent this request as an ordinary turn owns it.
                        -- The same ID with other content cannot claim it; the new turn then
                        -- carries no request ID rather than collide with that turn's.
                        SELECT id, request_content_sha256 IS NOT DISTINCT FROM sha256(convert_to(pending.content, 'UTF8'))
                        INTO owner_run, same_content FROM runs
                        WHERE owner_user_id=ended.owner_user_id AND conversation_id=ended.conversation_id
                          AND request_id=pending.request_id;
                        request_taken := owner_run IS NOT NULL;
                        IF NOT COALESCE(same_content, FALSE) THEN owner_run := NULL; END IF;
                        IF owner_run IS NULL AND active_run IS NOT NULL THEN
                            IF pending.disposition='queued' AND NOT active_takes_queue THEN CONTINUE; END IF;
                            UPDATE run_steering_requests moved SET run_id=active_run
                            WHERE moved.id=pending.id AND NOT EXISTS (SELECT 1 FROM run_steering_requests taken
                                WHERE taken.run_id=active_run AND taken.request_id=pending.request_id);
                            CONTINUE;
                        END IF;
                        IF owner_run IS NULL AND next_run IS NULL THEN
                            -- Held: the conversation waits for the person's answer. Only queued rows are left here
                            -- (steering is ordered first and, like any turn, supersedes the question).
                            IF pending.disposition='queued' AND EXISTS (SELECT 1 FROM pending_user_questions question
                                    WHERE question.conversation_id=ended.conversation_id) THEN
                                EXIT;
                            END IF;
                            next_run := gen_random_uuid();
                            next_message := gen_random_uuid();
                            -- Acceptance admits only ordinary-scope, non-scheduled runs.
                            INSERT INTO runs (id, owner_user_id, conversation_id, request_id,
                                request_content_sha256, execution_scope_id, status)
                            VALUES (next_run, ended.owner_user_id, ended.conversation_id,
                                CASE WHEN request_taken THEN NULL ELSE pending.request_id END,
                                CASE WHEN request_taken THEN NULL ELSE sha256(convert_to(pending.content, 'UTF8')) END,
                                ended.execution_scope_id, 'queued');
                            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                            VALUES (next_message, ended.owner_user_id, ended.conversation_id, next_run, 0, 'user',
                                pending.content);
                            -- A queued message takes its staged files, as an admitted turn does
                            -- (ConversationTurnAdmissionService); one removed since is left out.
                            UPDATE message_attachments attachment
                            SET message_id=next_message, ordinal=kept.ordinal, attached_at=clock_timestamp()
                            FROM (SELECT staged.id, (row_number() OVER (ORDER BY listed.position))::integer - 1 AS ordinal
                                  FROM unnest(pending.attachment_ids) WITH ORDINALITY listed(id, position)
                                  JOIN message_attachments staged ON staged.id=listed.id
                                  WHERE staged.owner_user_id=ended.owner_user_id
                                    AND staged.conversation_id=ended.conversation_id AND staged.message_id IS NULL
                                    AND staged.source_tool_execution_id IS NULL
                                    AND staged.source_channel_event_id IS NULL) kept
                            WHERE attachment.id=kept.id AND attachment.message_id IS NULL;
                            -- Like any admitted turn, steering that forms the next turn supersedes an open question.
                            WITH cleared AS (
                                DELETE FROM pending_user_questions question
                                WHERE question.owner_user_id=ended.owner_user_id
                                  AND question.conversation_id=ended.conversation_id
                                  AND EXISTS (SELECT 1 FROM runs asking WHERE asking.id=question.run_id
                                      AND asking.execution_scope_id=ended.execution_scope_id)
                                RETURNING tool_execution_id
                            )
                            DELETE FROM user_notification_events event USING cleared
                            WHERE event.owner_user_id=ended.owner_user_id
                              AND event.question_execution_id=cleared.tool_execution_id;
                            owner_run := next_run;
                        ELSIF owner_run IS NULL AND pending.disposition='queued' THEN
                            -- One turn per queued message: it waits for the end of the turn just formed.
                            UPDATE run_steering_requests SET run_id=next_run WHERE id=pending.id;
                            CONTINUE;
                        ELSIF owner_run IS NULL THEN
                            PERFORM set_config('harness.input_origin', 'user_steering', true);
                            PERFORM set_config('harness.input_receipt', pending.request_id, true);
                            UPDATE messages SET content=content || E'\n\n[User steering follow-up]\n' || pending.content
                            WHERE id=next_message;
                            owner_run := next_run;
                        END IF;
                        UPDATE run_steering_requests
                        SET disposition='next_turn', delivery_status='delivered',
                            delivered_at=clock_timestamp(), promoted_run_id=owner_run
                        WHERE id=pending.id;
                    END LOOP;
                END LOOP;
                RETURN NULL;
            END
            $function$ LANGUAGE plpgsql;

            DROP TRIGGER IF EXISTS pending_user_questions_release_turn_queue ON pending_user_questions;
            CREATE CONSTRAINT TRIGGER pending_user_questions_release_turn_queue
                AFTER DELETE ON pending_user_questions DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION promote_pending_run_steering();
            UPDATE harness_schema_version SET version=67;
        END $restore67$;

        """ + ConversationBranchSchemaRollback.Sql;
}
