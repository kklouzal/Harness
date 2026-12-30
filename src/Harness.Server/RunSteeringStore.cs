using System.Text.Json.Serialization;
using Npgsql;

// Durable steering for runs whose provider has no native steering but whose
// tool loop Harness owns (deferred/HTTP providers). An accepted request is a
// pending 'boundary' row. The run worker delivers pending rows at its next
// tool-group boundary, after the group's results are saved and before the next
// provider call, as user-authored input in the same run: an append to the
// run's input message with origin user_steering and the request ID as receipt,
// exactly like an acknowledged native steering follow-up.
//
// Text-channel input that arrives while such a run is active waits first in its
// inbox, marked with the run (ChannelInboxWorker); the same boundary delivers it
// (receipt channel:<event>:<revision>, the identity its turn would have had) if
// it is still first in its address's inbox, still authorized and still routed to
// this conversation. Otherwise it simply stays queued and becomes an ordinary
// turn once the run ends, exactly as before.
//
// A row still pending when the run becomes terminal (any path: answer, failure,
// cancellation, restart recovery) is never lost: at that transition's commit a
// deferred trigger turns it into the conversation's next queued turn. The first
// pending request becomes the new run's message (with its request ID, so a
// client replaying it as an ordinary turn resolves the same run); later ones are
// appended to it as user steering, in acceptance order. The run row lock orders
// acceptance, boundary delivery and the terminal transition: a request either
// commits before the transition (and is delivered or promoted) or observes the
// terminal run and is refused, for the client to send as a new turn.
//
// The same store holds the conversation's message queue (ConversationTurnQueue.cs): a pending 'queued' row is a
// message kept for when the run has ended, as a turn of its own. The run worker never delivers it at a boundary;
// the same deferred trigger promotes it (QueueSchemaSql).
internal static class RunSteeringStore
{
    internal const string Addition = "\n\n[User steering follow-up]\n";

    /// <summary>What was added to a run's input message (<see cref="DeliveredMessages"/>) without what set it apart there.</summary>
    internal static string WithoutAddition(string addition) =>
        addition.StartsWith(Addition, StringComparison.Ordinal) ? addition[Addition.Length..] : addition.TrimStart('\n');

    /// <summary>What the conversation snapshot shows of messages for the working agent that it has not got yet: the run they
    /// wait on, how many wait, and the newest of them (at most <see cref="PendingShown"/>, in acceptance order), each with
    /// the start of its text.</summary>
    internal sealed record PendingSteering(Guid RunId, int Count, IReadOnlyList<PendingSteeringRequest> Requests);

    /// <param name="Shortened">Only the start of a longer text is here.</param>
    /// <param name="Channel">It came through a channel, whose inbox still holds it; <c>Sender</c> names who wrote it there. Only a
    /// message steered in Harness can be taken back.</param>
    internal sealed record PendingSteeringRequest(Guid Id, string RequestId, string Preview, bool Shortened, DateTime AcceptedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Channel = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sender = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MessageSkillChip>? Skills = null);

    internal const int PendingShown = 8;
    internal const int PendingPreviewCharacters = 2_000;

    /// <summary>What waits for the next step of the conversation's active run: accepted steering and the text-channel messages
    /// that wait behind that run; null when nothing does. A request whose run has ended is no longer pending here: that
    /// transition's commit made it the next turn.</summary>
    internal static async Task<PendingSteering?> ReadPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            WITH active AS (SELECT id FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner AND status IN ('queued','running'))
            SELECT waiting.id, waiting.run_id, waiting.request_id, left(waiting.content, {PendingPreviewCharacters}),
                   char_length(waiting.content)>{PendingPreviewCharacters}, waiting.created_at, waiting.channel, waiting.sender, count(*) OVER ()
            FROM (
                SELECT s.id, s.run_id, s.request_id, s.content, s.created_at, FALSE AS channel, NULL::text AS sender
                FROM active JOIN run_steering_requests s ON s.run_id=active.id
                WHERE s.disposition='boundary' AND s.delivery_status='pending'
                UNION ALL
                SELECT e.id, e.steering_run_id, 'channel:' || e.id::text, e.content, e.created_at, TRUE,
                       COALESCE(e.sender_label, e.native_user_display_name, e.native_user_name)
                FROM active JOIN channel_inbound_events e ON e.steering_run_id=active.id
                WHERE e.owner_user_id=@owner AND e.status='received' AND e.disposition='waiting_for_steering_boundary'
                  AND e.kind='message' AND e.content IS NOT NULL
            ) waiting
            ORDER BY waiting.created_at DESC, waiting.id DESC LIMIT {PendingShown};
            {MessageSkillChips.QueuedSql("FROM run_steering_requests s", """
                WHERE s.conversation_id=@conversation AND s.owner_user_id=@owner AND s.disposition='boundary' AND s.delivery_status='pending'
                """)}
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var requests = new List<PendingSteeringRequest>();
        Guid run = default;
        var count = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            run = reader.GetGuid(1);
            count = checked((int)reader.GetInt64(8));
            requests.Add(new(reader.GetGuid(0), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetDateTime(5),
                reader.GetBoolean(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        if (requests.Count == 0) return null;
        requests.Reverse();
        await reader.NextResultAsync(cancellationToken);
        var skills = await MessageSkillChips.ReadAsync(reader, cancellationToken);
        return new(run, count, [.. requests.Select(request => request with { Skills = skills.GetValueOrDefault(request.Id) })]);
    }

    internal const string SchemaSql = """
        ALTER TABLE run_steering_requests ADD COLUMN IF NOT EXISTS promoted_run_id uuid;
        DO $run_steering$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='run_steering_requests'::regclass
                  AND conname='run_steering_requests_disposition_check'
                  AND pg_get_constraintdef(oid) LIKE '%next_turn%') THEN
                ALTER TABLE run_steering_requests
                    DROP CONSTRAINT IF EXISTS run_steering_requests_disposition_check;
                ALTER TABLE run_steering_requests ADD CONSTRAINT run_steering_requests_disposition_check
                    CHECK (disposition IN ('steer','restart','boundary','next_turn'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='run_steering_requests'::regclass
                  AND conname='run_steering_requests_promotion_check') THEN
                ALTER TABLE run_steering_requests ADD CONSTRAINT run_steering_requests_promotion_check
                    CHECK ((disposition='next_turn') = (promoted_run_id IS NOT NULL)
                        AND (disposition<>'next_turn' OR delivery_status='delivered'));
            END IF;
        END $run_steering$;
        -- A text-channel message waiting behind a steerable active run of its
        -- conversation (ChannelInboxWorker); the inbox still owns it until delivery.
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS steering_run_id uuid;
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS steering_binding_id uuid;
        CREATE INDEX IF NOT EXISTS channel_inbound_events_steering_idx
            ON channel_inbound_events (steering_run_id, created_at, id)
            WHERE status='received' AND steering_run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS run_steering_requests_pending_boundary_idx
            ON run_steering_requests (run_id, created_at, id)
            WHERE disposition='boundary' AND delivery_status='pending';

        """ + SchemaTwentyPromotionSql + """
        DROP TRIGGER IF EXISTS runs_promote_pending_steering ON runs;
        CREATE CONSTRAINT TRIGGER runs_promote_pending_steering
            AFTER UPDATE OF status ON runs DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW
            WHEN (OLD.status IN ('queued','running') AND NEW.status NOT IN ('queued','running'))
            EXECUTE FUNCTION promote_pending_run_steering();
        """;

    // The promotion function as schemas up to 20 had it (steering only). Schema 21 replaces it (QueueSchemaSql below, which
    // runs later in every migration); this text stays as the source of the down step (QueueDownSql).
    internal const string SchemaTwentyPromotionSql = """
        CREATE OR REPLACE FUNCTION promote_pending_run_steering() RETURNS trigger AS $function$
        DECLARE
            ended record;
            pending record;
            active_run uuid;
            owner_run uuid;
            same_content boolean;
            request_taken boolean;
            next_run uuid;
            next_message uuid;
        BEGIN
            -- Deferred to commit: re-read the final row, which may since have been
            -- deleted with its conversation (cascading these requests too).
            SELECT id, owner_user_id, conversation_id, execution_scope_id, status INTO ended
            FROM runs WHERE id=NEW.id;
            IF NOT FOUND OR ended.status IN ('queued','running') THEN RETURN NULL; END IF;
            -- The ended run held the conversation's single active slot, and other
            -- writers saw it active until this commit, so normally none exists.
            -- Defensively, a run that is active anyway takes the requests at its
            -- own boundary (or end) instead of failing this terminal transition.
            SELECT id INTO active_run FROM runs
            WHERE conversation_id=ended.conversation_id AND status IN ('queued','running') AND id<>ended.id;
            FOR pending IN
                SELECT id, request_id, content FROM run_steering_requests
                WHERE run_id=ended.id AND disposition='boundary' AND delivery_status='pending'
                ORDER BY created_at, id FOR UPDATE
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
                    UPDATE run_steering_requests moved SET run_id=active_run
                    WHERE moved.id=pending.id AND NOT EXISTS (SELECT 1 FROM run_steering_requests taken
                        WHERE taken.run_id=active_run AND taken.request_id=pending.request_id);
                    CONTINUE;
                END IF;
                IF owner_run IS NULL AND next_run IS NULL THEN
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
                    -- Like any admitted turn, new user input supersedes an open question.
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
            RETURN NULL;
        END
        $function$ LANGUAGE plpgsql;
        """;

    // Schema 21: the server-side message queue (ConversationTurnQueue.cs). A queued message is a pending row with
    // disposition 'queued': held until its run ends, never delivered at a boundary. The promotion function gains its
    // second mode: pending steering still forms the next turn first; otherwise the first queued row becomes the next
    // run and message (its staged files bound to that message, those removed meanwhile left out), and every later
    // queued row moves to that run and waits for its end, so each entry is one turn, in acceptance order.
    //
    // The queue is held while the conversation waits for the person:
    // - An open question (pending_user_questions). A queued message was written before the question existed, so it
    //   neither answers nor removes it: nothing is promoted while the conversation has one. The rows stay pending on
    //   the ended run. The question's removal (answered, dismissed, or superseded by a turn) fires the same function
    //   through pending_user_questions_release_turn_queue, in that commit: with a turn now active (the answer) the
    //   rows move to it and follow its end; with none the first row becomes the next turn.
    // - harness.hold_turn_queue = 'on' in the ending transaction (ConversationTurnQueueService.StopAndHoldAsync, for
    //   a deletion that must stop the run first): the rows stay for the deletion to discard, or, if it is refused,
    //   for the person.
    // So the function serves the conversation, not one run: at every run end and question removal it takes each ended
    // run that still has pending rows, oldest waiting row first. Rows held with no question open are sent by the
    // next such event, which in practice is the end of the next turn.
    internal const string HoldSetting = "harness.hold_turn_queue";

    internal const string QueueSchemaSql = """
        ALTER TABLE run_steering_requests ADD COLUMN IF NOT EXISTS attachment_ids uuid[] NOT NULL DEFAULT '{}';
        DO $run_queue$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='run_steering_requests'::regclass
                  AND conname='run_steering_requests_disposition_check'
                  AND pg_get_constraintdef(oid) LIKE '%queued%') THEN
                ALTER TABLE run_steering_requests
                    DROP CONSTRAINT IF EXISTS run_steering_requests_disposition_check;
                ALTER TABLE run_steering_requests ADD CONSTRAINT run_steering_requests_disposition_check
                    CHECK (disposition IN ('steer','restart','boundary','next_turn','queued'));
            END IF;
        END $run_queue$;
        CREATE INDEX IF NOT EXISTS run_steering_requests_pending_queue_idx
            ON run_steering_requests (run_id, created_at, id)
            WHERE disposition='queued' AND delivery_status='pending';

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
        """;

    // Schema 21's down step for the queue: messages still queued are deleted (schema 20 has nowhere to keep them), then
    // the question trigger, the index, the column, the check and the promotion function are as schema 20 left them.
    internal const string QueueDownSql = """
        DELETE FROM run_steering_requests WHERE disposition='queued';
        DROP TRIGGER pending_user_questions_release_turn_queue ON pending_user_questions;
        DROP INDEX run_steering_requests_pending_queue_idx;
        ALTER TABLE run_steering_requests DROP COLUMN attachment_ids;
        ALTER TABLE run_steering_requests DROP CONSTRAINT run_steering_requests_disposition_check;
        ALTER TABLE run_steering_requests ADD CONSTRAINT run_steering_requests_disposition_check
            CHECK (disposition IN ('steer','restart','boundary','next_turn'));

        """ + SchemaTwentyPromotionSql;

    // FirstReceipt names the first append (conversation_input_appends.receipt), where an active memory note goes. Joins: these
    // follow-ups come right after others, with no work in between, so a rebuilt prompt has all of them in one message
    // (DeliveredInput.Read) and the live one must too.
    internal sealed record BoundaryDelivery(string Content, bool ClearedPendingQuestion, string FirstReceipt = "",
        IReadOnlyList<ChannelChatterChange>? Chatter = null, bool Joins = false);

    // Called at a tool-group boundary of the active run. Requests that no longer
    // fit the run's input message stay pending and become the next turn instead.
    internal static async Task<BoundaryDelivery?> DeliverAtBoundaryAsync(
        string connectionString,
        RunWorker.RunClaim claim,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        Guid scopeId;
        // NO KEY, as RunWorker's output fences: it excludes the steering API and every writer of the run row, not a
        // foreign-key check of a row referencing the run.
        await using (var run = new NpgsqlCommand("""
            SELECT execution_scope_id FROM runs WHERE id=@run AND owner_user_id=@owner
                AND conversation_id=@conversation AND status='running' FOR NO KEY UPDATE;
            """, connection, transaction))
        {
            AddRun(run, claim);
            if (await run.ExecuteScalarAsync(cancellationToken) is not Guid scope) return null;
            scopeId = scope;
        }
        var pending = new List<(Guid Id, DateTime CreatedAt, string RequestId, string Content)>();
        await using (var select = new NpgsqlCommand("""
            SELECT id, created_at, request_id, content FROM run_steering_requests
            WHERE run_id=@run AND disposition='boundary' AND delivery_status='pending'
            ORDER BY created_at, id FOR UPDATE;
            """, connection, transaction))
        {
            AddRun(select, claim);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                pending.Add((reader.GetGuid(0), reader.GetDateTime(1), reader.GetString(2), reader.GetString(3)));
        }
        // Text-channel input waiting behind this run, still first in its inbox and
        // still authorized and routed to this conversation. An edit must pass the
        // inbox's address gate again when the binding requires the agent's name.
        var channel = new List<(Guid Id, DateTime CreatedAt, string Receipt, string Content, Guid BindingId, string Label,
            string? ReplyLabel, ChannelChatterChange[] Chatter)>();
        await using (var select = new NpgsqlCommand("""
            SELECT e.id, e.created_at, e.turn_revision, e.content, e.native_reply_message_id,
                   e.native_reply_user_id, e.native_reply_content, b.id,
                   e.sender_label, b.multi_user, e.native_user_display_name, u.display_name,
                   e.reply_label, e.native_reply_user_display_name, ru.display_name, e.native_user_name,
                   e.native_reply_user_name,
                   CASE WHEN a.type='cloak' AND b.multi_user AND e.conversation_kind='group'
                       THEN COALESCE(h.conversation_id, @conversation) END,
                   peers.event_ids, peers.conversation_ids
            FROM channel_inbound_events e
            INNER JOIN channel_accounts a ON a.id=e.account_id
            INNER JOIN channel_bindings b ON b.id=e.steering_binding_id
                AND b.owner_user_id=e.owner_user_id AND b.account_id=e.account_id
            INNER JOIN channel_allowed_users u ON u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
                AND u.native_user_id=e.native_user_id
            LEFT JOIN channel_allowed_users ru ON ru.binding_id=b.id AND ru.owner_user_id=b.owner_user_id
                AND ru.native_user_id=e.native_reply_user_id
            LEFT JOIN channel_binding_subconversations sc ON sc.binding_id=b.id
                AND sc.owner_user_id=b.owner_user_id AND sc.native_subconversation_id=e.native_thread_id
                AND b.routing_mode='subconversation'
            LEFT JOIN channel_chatter_history h ON h.event_id=e.id AND h.owner_user_id=e.owner_user_id AND NOT h.retired
            LEFT JOIN LATERAL (
                SELECT array_agg(peer.id ORDER BY peer.id) AS event_ids,
                    array_agg(COALESCE(ph.conversation_id, peer.conversation_id, @conversation) ORDER BY peer.id) AS conversation_ids
                FROM channel_inbound_events peer
                LEFT JOIN channel_chatter_history ph ON ph.event_id=peer.id AND ph.owner_user_id=peer.owner_user_id AND NOT ph.retired
                WHERE peer.context_event_id=e.id AND peer.owner_user_id=e.owner_user_id
                    AND peer.kind='message' AND peer.conversation_kind='group'
                    AND (peer.status='admitted' OR (peer.status='ignored'
                        AND peer.disposition IN ('agent_name_not_present', 'message_deleted')))
            ) peers ON a.type='cloak' AND b.multi_user AND e.conversation_kind='group'
            WHERE e.owner_user_id=@owner AND e.steering_run_id=@run AND e.status='received'
              AND e.kind='message' AND e.channel_mode='text' AND e.content IS NOT NULL
              AND e.question_id IS NULL AND e.native_attachments='[]'::jsonb
              AND (e.disposition='waiting_for_steering_boundary'
                   OR (e.disposition='message_edited' AND NOT b.require_agent_name))
              AND a.enabled AND a.authentication_state IN ('not_required','authenticated')
              AND b.route_generation=e.route_generation AND a.connection_generation=e.connection_generation
              AND b.enabled AND b.native_available AND b.channel_mode='text' AND u.enabled
              AND COALESCE(sc.conversation_id, b.conversation_id)=@conversation
              AND b.conversation_kind=e.conversation_kind
              AND b.native_scope_id IS NOT DISTINCT FROM e.native_scope_id
              AND b.native_conversation_id=e.native_conversation_id
              AND ((b.routing_mode='single' AND b.native_thread_id IS NOT DISTINCT FROM e.native_thread_id)
                   OR (b.routing_mode='subconversation' AND b.native_thread_id IS NULL
                       AND e.native_thread_id IS NOT NULL AND sc.id IS NOT NULL AND sc.native_available))
              AND NOT EXISTS (SELECT 1 FROM channel_inbound_events earlier
                  WHERE earlier.owner_user_id=e.owner_user_id AND earlier.account_id=e.account_id
                    AND earlier.kind='message'
                    AND earlier.native_scope_id IS NOT DISTINCT FROM e.native_scope_id
                    AND earlier.native_conversation_id=e.native_conversation_id
                    AND earlier.native_thread_id IS NOT DISTINCT FROM e.native_thread_id
                    AND earlier.status IN ('received','processing')
                    AND (earlier.created_at, earlier.id) < (e.created_at, e.id))
            ORDER BY e.created_at, e.id
            FOR UPDATE OF e SKIP LOCKED;
            """, connection, transaction))
        {
            AddRun(select, claim);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // The event's first projection decides its labels (ChannelSenderLabel, ChannelReplyLabel),
                // stored when it is delivered.
                var label = reader.IsDBNull(8)
                    ? ChannelSenderLabel.Decide(reader.GetBoolean(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.IsDBNull(15) ? null : reader.GetString(15), reader.IsDBNull(11) ? null : reader.GetString(11))
                    : reader.GetString(8);
                var replyMessageId = reader.IsDBNull(4) ? null : reader.GetString(4);
                var replyLabel = replyMessageId is null ? null : reader.IsDBNull(12)
                    ? ChannelReplyLabel.Decide(reader.IsDBNull(13) ? null : reader.GetString(13),
                        reader.IsDBNull(16) ? null : reader.GetString(16),
                        reader.IsDBNull(14) ? null : reader.GetString(14))
                    : reader.GetString(12);
                var eventId = reader.GetGuid(0);
                ChannelChatterChange[] chatter = [];
                if (!reader.IsDBNull(17))
                {
                    var conversation = reader.GetGuid(17);
                    chatter = reader.IsDBNull(18) ? [new(conversation, eventId)] :
                        [new(conversation, eventId), .. reader.GetFieldValue<Guid[]>(18).Zip(reader.GetFieldValue<Guid[]>(19),
                            (peer, peerConversation) => new ChannelChatterChange(peerConversation, peer))];
                }
                channel.Add((eventId, reader.GetDateTime(1), $"channel:{eventId:N}:{reader.GetInt32(2)}",
                    ChannelInboundContent.Project(reader.GetString(3), label, replyMessageId,
                        reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                        replyLabel),
                    reader.GetGuid(7), label, replyLabel, chatter));
            }
        }
        var ordered = pending.Select(request => (request.CreatedAt, Web: (Guid?)request.Id, Channel: (Guid?)null,
                Receipt: request.RequestId, request.Content, BindingId: Guid.Empty, Label: "", ReplyLabel: (string?)null,
                Chatter: Array.Empty<ChannelChatterChange>()))
            .Concat(channel.Select(item => (item.CreatedAt, Web: (Guid?)null, Channel: (Guid?)item.Id,
                item.Receipt, item.Content, item.BindingId, item.Label, item.ReplyLabel, item.Chatter)))
            .OrderBy(item => item.CreatedAt).ToArray();
        var delivered = new List<string>();
        var chatterChanges = new List<ChannelChatterChange>();
        string? firstReceipt = null;
        foreach (var request in ordered)
        {
            await ConversationInputMutation.MarkAppendAsync(connection, transaction,
                "user_steering", request.Receipt, cancellationToken);
            await using var append = new NpgsqlCommand("""
                UPDATE messages SET content=content || @addition
                WHERE run_id=@run AND owner_user_id=@owner AND conversation_id=@conversation
                  AND role='user' AND run_sequence=0
                  AND octet_length(content) <= @maximum - octet_length(@addition);
                """, connection, transaction);
            AddRun(append, claim);
            append.Parameters.AddWithValue("addition", Addition + request.Content);
            append.Parameters.AddWithValue("maximum", ConversationWakeStore.MaximumMessageBytes);
            // Keep order rather than skip ahead; what does not fit stays queued.
            if (await append.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await ConversationInputMutation.ClearAppendAsync(connection, transaction, cancellationToken);
                break;
            }
            await using var mark = new NpgsqlCommand(request.Web is not null
                ? """
                  UPDATE run_steering_requests SET delivery_status='delivered', delivered_at=clock_timestamp()
                  WHERE id=@id AND delivery_status='pending';
                  """
                : """
                  UPDATE channel_inbound_events
                  SET status='admitted', disposition='steered_at_boundary', binding_id=@binding,
                      conversation_id=@conversation, sender_label=@sender_label, reply_label=@reply_label,
                      disposition_detail=CASE WHEN disposition='message_edited' THEN 'always' ELSE disposition_detail END,
                      lease_until=NULL, error=NULL,
                      updated_at=clock_timestamp()
                  WHERE id=@id AND status='received';
                  """, connection, transaction);
            mark.Parameters.AddWithValue("id", request.Web ?? request.Channel!.Value);
            mark.Parameters.AddWithValue("binding", request.BindingId);
            mark.Parameters.AddWithValue("sender_label", request.Label);
            ChannelInboxStore.AddNullableText(mark, "reply_label", request.ReplyLabel);
            mark.Parameters.AddWithValue("conversation", claim.ConversationId);
            if (await mark.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("A pending steering request changed during boundary delivery.");
            delivered.Add(request.Content);
            chatterChanges.AddRange(request.Chatter);
            firstReceipt ??= request.Receipt;
        }
        if (delivered.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }
        bool joins;
        await using (var before = new NpgsqlCommand("""
            SELECT COALESCE((delivered_inputs->(-@count-1)->>3)::boolean
                AND delivered_inputs->(-@count-1)->>0=delivered_inputs->(-@count)->>0,false)
            FROM messages WHERE run_id=@run AND owner_user_id=@owner AND conversation_id=@conversation AND role='user' AND run_sequence=0;
            """, connection, transaction))
        {
            AddRun(before, claim);
            before.Parameters.AddWithValue("count", delivered.Count);
            joins = await before.ExecuteScalarAsync(cancellationToken) is true;
        }
        // Delivered user input supersedes an open question of this run's scope, as
        // for native steering and admitted turns.
        var cleared = await PendingUserQuestionStore.ClearAsync(connection, transaction,
            claim.OwnerUserId, claim.ConversationId, null, cancellationToken, scopeId);
        await transaction.CommitAsync(cancellationToken);
        return new(string.Join("\n\n", delivered.Select(content => Addition.TrimStart('\n') + content)), cleared, firstReceipt!,
            chatterChanges, joins);
    }

    private static void AddRun(NpgsqlCommand command, RunWorker.RunClaim claim)
    {
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
    }
}
