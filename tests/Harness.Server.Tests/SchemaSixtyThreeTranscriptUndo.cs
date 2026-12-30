namespace Harness.Server.Tests;

// Undoes "Schema 64: what reached the agent during a run as messages of their own" (DeliveredMessages.SchemaSql and
// ConversationCompactionResponse.SchemaSql): the columns, both indexes and the trigger function that fills the columns.
internal static class SchemaSixtyThreeTranscriptUndo
{
    internal const string Sql = """
            DROP INDEX IF EXISTS tool_executions_summarized_idx;
            DROP INDEX IF EXISTS conversation_input_appends_conversation_idx;
            ALTER TABLE conversation_input_appends DROP COLUMN IF EXISTS conversation_id,
                DROP COLUMN IF EXISTS after_sequence, DROP COLUMN IF EXISTS delivered_at;
            CREATE OR REPLACE FUNCTION invalidate_edited_goal_ledger_evidence()
            RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE
                origin text := current_setting('harness.input_origin',true);
                receipt text := current_setting('harness.input_receipt',true);
                latest integer;
            BEGIN
                NEW.goal_ledger_changed_at=goal_ledger_evidence_timestamp(
                    NEW.owner_user_id,NEW.conversation_id,clock_timestamp());
                PERFORM set_config('harness.input_origin','',true);
                PERFORM set_config('harness.input_receipt','',true);
                IF origin IN ('user_steering','internal_wake') AND length(receipt)>0
                    AND starts_with(NEW.content,OLD.content) AND length(NEW.content)>length(OLD.content) THEN
                    INSERT INTO conversation_input_appends(message_id,origin,receipt,start_offset,end_offset,content_sha256)
                    VALUES(NEW.id,origin,receipt,char_length(OLD.content),char_length(NEW.content),
                        sha256(convert_to(substring(NEW.content FROM char_length(OLD.content)+1),'UTF8')));
                    IF NEW.run_sequence=0 THEN
                        latest := GREATEST(
                            COALESCE((SELECT max(stored.run_sequence) FROM messages stored WHERE stored.run_id=NEW.run_id),0),
                            COALESCE((SELECT max(stored.run_sequence) FROM tool_executions stored WHERE stored.run_id=NEW.run_id),0));
                        IF latest>0 OR EXISTS (SELECT 1 FROM runs run WHERE run.id=NEW.run_id AND run.status='running') THEN
                            NEW.delivered_inputs := COALESCE(OLD.delivered_inputs,'[]'::jsonb) || jsonb_build_array(jsonb_build_array(
                                latest,char_length(OLD.content),char_length(NEW.content),origin='user_steering'));
                        END IF;
                    END IF;
                ELSE
                    NEW.delivered_inputs := NULL;
                    DELETE FROM conversation_input_appends WHERE message_id=NEW.id;
                    UPDATE execution_scopes
                    SET evidence_epoch=evidence_epoch+1,provider_continuation_id=NULL,
                        provider_continuation_fingerprint=NULL,active_compaction_id=NULL
                    WHERE id=NEW.execution_scope_id AND owner_user_id=NEW.owner_user_id;
                END IF;
                RETURN NEW;
            END;
            $$;

        """;
}
