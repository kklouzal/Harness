using Npgsql;
using NpgsqlTypes;

// The rewind visibility mask (docs/context.md "Rewind"). A files-and-conversation rewind
// becomes final at the next admitted turn: runs after the target in its execution scope are
// hidden whole (runs.transcript_hidden_by), a target rewound to a tool-group boundary keeps
// only its prefix (runs.visible_through_sequence), and later run-less messages are hidden
// individually (messages.transcript_hidden_by). Rows are never deleted: the UI shows hidden
// rows collapsed, while every model-facing reader (provider context, estimates, compaction
// and pair summarizers, the skill learner, memory recall and dreaming) filters them
// with these predicates before ConversationCompactionProjection.Apply.
internal static class TranscriptVisibility
{
    internal const string SchemaSql = """
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS transcript_hidden_by uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS visible_through_sequence integer;
        ALTER TABLE messages ADD COLUMN IF NOT EXISTS transcript_hidden_by uuid;
        DO $transcript_visibility$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='runs'::regclass
                AND conname='runs_visible_through_sequence_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_visible_through_sequence_check
                    CHECK (visible_through_sequence IS NULL OR visible_through_sequence >= 0);
            END IF;
            -- A run-bound message is hidden through its run; only run-less rows carry a mark.
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='messages'::regclass
                AND conname='messages_transcript_hidden_run_less_check') THEN
                ALTER TABLE messages ADD CONSTRAINT messages_transcript_hidden_run_less_check
                    CHECK (transcript_hidden_by IS NULL OR run_id IS NULL);
            END IF;
        END $transcript_visibility$;
        -- Transcript-only rewinds (edit and resend in a conversation without a project). Each is
        -- applied by the admission of its edited turn in the same transaction, so rows are only
        -- ever applied; the hidden rows' transcript_hidden_by names them.
        CREATE TABLE IF NOT EXISTS conversation_rewinds (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            target_run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            applied_run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS conversation_rewinds_conversation_idx ON conversation_rewinds(conversation_id, created_at);
        CREATE INDEX IF NOT EXISTS runs_transcript_hidden_idx
            ON runs (transcript_hidden_by) WHERE transcript_hidden_by IS NOT NULL;
        CREATE INDEX IF NOT EXISTS messages_transcript_hidden_idx
            ON messages (transcript_hidden_by) WHERE transcript_hidden_by IS NOT NULL;
        """;

    /// <summary>True when the <c>messages</c> row aliased <paramref name="alias"/> is visible.</summary>
    internal static string MessageSql(string alias) =>
        $"({alias}.transcript_hidden_by IS NULL AND {RunRowSql(alias)})";

    /// <summary>True when the <c>tool_executions</c> or <c>reasoning_messages</c> row aliased
    /// <paramref name="alias"/> (both carry run_id and run_sequence) is visible.</summary>
    internal static string ToolSql(string alias) => $"({RunRowSql(alias)})";

    /// <summary>True when the <c>exec_jobs</c> row aliased <paramref name="alias"/> was started by
    /// a visible tool execution.</summary>
    internal static string ExecJobSql(string alias) =>
        $"EXISTS (SELECT 1 FROM tool_executions transcript_job_tool WHERE transcript_job_tool.id={alias}.tool_execution_id AND {ToolSql("transcript_job_tool")})";

    // A NULL run_id (run-less message) never matches; NULL visible_through_sequence keeps the run whole.
    private static string RunRowSql(string alias) => $"""
        NOT EXISTS (SELECT 1 FROM runs transcript_run WHERE transcript_run.id={alias}.run_id
            AND (transcript_run.transcript_hidden_by IS NOT NULL
                 OR {alias}.run_sequence > transcript_run.visible_through_sequence))
        """;

    /// <summary>
    /// Makes a rewind final inside the admitting transaction, which already holds the
    /// conversation row lock and has refused active runs and pending compactions. Hides the
    /// later transcript, rolls the active compaction back to the newest one whose cutoff is still
    /// visible, clears the native continuation, advances the evidence epoch, revokes
    /// autonomous follow-ups (autonomous epoch), drops skill deliveries anchored in hidden rows,
    /// unfinished Dream pages with a hidden member (with their uncurated candidates) and
    /// pending questions asked in hidden runs (in any scope). Violated rewind invariants throw; the caller's transaction then rolls back whole.
    /// A <see cref="PendingConversationRewind.Supersede"/> rewind (a voice turn replaced by the combined
    /// turn that carries its utterances, <see cref="ChannelVoiceCoalescing"/>) hides only its target,
    /// which must be the conversation's latest run and must not have run a tool with side effects. Rows
    /// that turn did not write stay as they are: later run-less messages (owner notes) stay visible
    /// (the evidence epoch still advances, as at a context reset; the hidden user text returns verbatim in
    /// the combined turn), and the autonomous epoch is kept, so earlier turns' wakes and background jobs are not revoked.
    /// </summary>
    internal static async Task ApplyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, PendingConversationRewind rewind, CancellationToken cancellationToken)
    {
        Guid scopeId;
        DateTime targetCreatedAt;
        DateTime targetStartedAt;
        int? previousVisibleThrough;
        await using (var target = new NpgsqlCommand("""
            SELECT r.execution_scope_id, r.created_at, start.created_at, r.status,
                   r.transcript_hidden_by IS NOT NULL, r.visible_through_sequence
            FROM runs r
            JOIN messages start ON start.run_id=r.id AND start.run_sequence=0 AND start.role='user'
            WHERE r.id=@target AND r.owner_user_id=@owner AND r.conversation_id=@conversation
            FOR UPDATE OF r;
            """, connection, transaction))
        {
            target.Parameters.AddWithValue("target", rewind.TargetRunId);
            target.Parameters.AddWithValue("owner", ownerUserId);
            target.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await target.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The rewind target run is not a turn of this conversation.");
            if (reader.GetString(3) is "queued" or "running")
                throw new InvalidOperationException("The rewind target run is still active.");
            if (reader.GetBoolean(4))
                throw new InvalidOperationException("The rewind target run is already hidden by an earlier rewind.");
            scopeId = reader.GetGuid(0);
            targetCreatedAt = reader.GetDateTime(1);
            targetStartedAt = reader.GetDateTime(2);
            previousVisibleThrough = reader.IsDBNull(5) ? null : reader.GetInt32(5);
        }
        var visibleThrough = rewind.VisibleThroughRunSequence;
        if (rewind.Supersede && !rewind.HidesTarget)
            throw new InvalidOperationException("A voice supersede hides its target run.");
        if (rewind.HidesTarget && visibleThrough is not null)
            throw new InvalidOperationException("A rewind that hides its target run cannot keep part of it visible.");
        if (visibleThrough < 0)
            throw new InvalidOperationException("The rewind point must not precede the target run's user message.");
        if (visibleThrough > previousVisibleThrough)
            throw new InvalidOperationException("The rewind point lies in a part of the target run that an earlier rewind hid.");
        await using (var scope = new NpgsqlCommand(
            "SELECT 1 FROM execution_scopes WHERE id=@scope FOR UPDATE", connection, transaction))
        {
            scope.Parameters.AddWithValue("scope", scopeId);
            await scope.ExecuteScalarAsync(cancellationToken);
        }

        if (rewind.Supersede)
        {
            await using var later = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM runs WHERE conversation_id=@conversation
                    AND (created_at, id) > (@target_created, @target))
                """, connection, transaction);
            later.Parameters.AddWithValue("conversation", conversationId);
            later.Parameters.AddWithValue("target_created", NpgsqlDbType.TimestampTz, targetCreatedAt);
            later.Parameters.AddWithValue("target", rewind.TargetRunId);
            if (await later.ExecuteScalarAsync(cancellationToken) is true)
                throw new InvalidOperationException("A voice supersede target is not the conversation's latest run.");
        }

        var tailHidden = false;
        if (visibleThrough is int through)
        {
            // A visible prefix must end at a tool-group boundary: no provider turn may keep only
            // part of its results, and no assistant tool call may lose its results.
            await using var tail = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM tool_executions te WHERE te.run_id=@target AND te.run_sequence>@through
                        AND (EXISTS (SELECT 1 FROM tool_executions sibling WHERE sibling.run_id=te.run_id
                                AND sibling.provider_turn_id=te.provider_turn_id AND sibling.run_sequence<=@through)
                             OR EXISTS (SELECT 1 FROM messages assistant WHERE assistant.id=te.assistant_message_id
                                AND assistant.run_sequence<=@through))),
                    EXISTS (SELECT 1 FROM (
                        SELECT run_sequence FROM messages WHERE run_id=@target
                        UNION ALL SELECT run_sequence FROM tool_executions WHERE run_id=@target
                        UNION ALL SELECT run_sequence FROM reasoning_messages WHERE run_id=@target) row
                        WHERE row.run_sequence>@through AND (@previous IS NULL OR row.run_sequence<=@previous))
                    -- What reached the agent after that tool group is in the tail too (DeliveredMessages).
                    OR EXISTS (SELECT 1 FROM conversation_input_appends part JOIN messages input ON input.id=part.message_id
                        WHERE input.run_id=@target AND part.after_sequence>0 AND part.after_sequence>=@through
                          AND (@previous IS NULL OR part.after_sequence<@previous));
                """, connection, transaction);
            tail.Parameters.AddWithValue("target", rewind.TargetRunId);
            tail.Parameters.AddWithValue("through", through);
            tail.Parameters.Add("previous", NpgsqlDbType.Integer).Value = (object?)previousVisibleThrough ?? DBNull.Value;
            await using var reader = await tail.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetBoolean(0))
                throw new InvalidOperationException("The rewind point splits a tool group of the target run.");
            tailHidden = reader.GetBoolean(1);
        }

        await using (var hide = new NpgsqlCommand("""
            WITH hidden AS (
                UPDATE runs SET transcript_hidden_by=@rewind
                WHERE execution_scope_id=@scope AND owner_user_id=@owner AND conversation_id=@conversation
                  AND transcript_hidden_by IS NULL
                  AND ((created_at, id) > (@target_created, @target) OR (@hides_target AND id=@target))
                RETURNING status
            ), run_less AS (
                UPDATE messages SET transcript_hidden_by=@rewind
                WHERE execution_scope_id=@scope AND owner_user_id=@owner AND conversation_id=@conversation
                  AND run_id IS NULL AND transcript_hidden_by IS NULL AND created_at > @target_started
                  AND NOT @supersede
                RETURNING 1
            ), prefix AS (
                UPDATE runs SET visible_through_sequence=@through
                WHERE id=@target AND @tail_hidden
                RETURNING 1
            )
            SELECT EXISTS (SELECT 1 FROM hidden WHERE status IN ('queued', 'running')),
                   (SELECT count(*) FROM run_less) + (SELECT count(*) FROM prefix);
            """, connection, transaction))
        {
            hide.Parameters.AddWithValue("rewind", rewind.RewindId);
            hide.Parameters.AddWithValue("scope", scopeId);
            hide.Parameters.AddWithValue("owner", ownerUserId);
            hide.Parameters.AddWithValue("conversation", conversationId);
            hide.Parameters.AddWithValue("target", rewind.TargetRunId);
            hide.Parameters.AddWithValue("target_created", NpgsqlDbType.TimestampTz, targetCreatedAt);
            hide.Parameters.AddWithValue("target_started", NpgsqlDbType.TimestampTz, targetStartedAt);
            hide.Parameters.Add("through", NpgsqlDbType.Integer).Value = (object?)visibleThrough ?? DBNull.Value;
            hide.Parameters.AddWithValue("tail_hidden", tailHidden);
            hide.Parameters.AddWithValue("hides_target", rewind.HidesTarget);
            hide.Parameters.AddWithValue("supersede", rewind.Supersede);
            await using var reader = await hide.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            // Admission refuses queued/running runs before applying; a hit is a broken invariant.
            if (reader.GetBoolean(0))
                throw new InvalidOperationException("A rewind cannot hide a queued or running turn.");
        }

        // Walk the compaction chain from the active one. Every member's cutoff was visible
        // before this rewind, so "still visible" now means "at or before the rewind point";
        // a run cutoff on the target itself covered the tail this rewind just hid.
        var chain = new List<(Guid Id, bool Valid, bool Reset, DateTime? CompletedAt)>();
        Guid? activeCompactionId = null;
        await using (var walk = new NpgsqlCommand($"""
            WITH RECURSIVE chain(id, depth) AS (
                SELECT cc.id, 0 FROM conversation_compactions cc
                JOIN execution_scopes scope ON scope.active_compaction_id=cc.id WHERE scope.id=@scope
                UNION ALL
                SELECT parent.id, chain.depth + 1
                FROM chain JOIN conversation_compactions child ON child.id=chain.id
                JOIN conversation_compactions parent ON parent.id=child.parent_compaction_id
            )
            SELECT cc.id, cc.status='succeeded' AND CASE cc.cutoff_kind
                    WHEN '{ConversationCompactionProjection.RunKind}' THEN EXISTS (SELECT 1 FROM runs source
                            WHERE source.id=cc.cutoff_source_id AND source.transcript_hidden_by IS NULL)
                        AND NOT (cc.cutoff_source_id=@target AND @tail_hidden)
                    WHEN '{ConversationCompactionProjection.ProviderTurnKind}' THEN EXISTS (SELECT 1 FROM tool_executions te
                            WHERE te.provider_turn_id=cc.cutoff_source_id AND te.conversation_id=@conversation)
                        AND NOT EXISTS (SELECT 1 FROM tool_executions te
                            WHERE te.provider_turn_id=cc.cutoff_source_id AND te.conversation_id=@conversation
                              AND NOT {ToolSql("te")})
                    WHEN '{ConversationCompactionProjection.OrdinaryTurnKind}' THEN EXISTS (SELECT 1 FROM messages m
                            WHERE m.id=cc.cutoff_source_id AND {MessageSql("m")})
                    END,
                cc.is_context_reset, cc.completed_at
            FROM chain JOIN conversation_compactions cc ON cc.id=chain.id
            ORDER BY chain.depth;
            """, connection, transaction))
        {
            walk.Parameters.AddWithValue("scope", scopeId);
            walk.Parameters.AddWithValue("conversation", conversationId);
            walk.Parameters.AddWithValue("target", rewind.TargetRunId);
            walk.Parameters.AddWithValue("tail_hidden", tailHidden);
            await using var reader = await walk.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.IsDBNull(1))
                    throw new InvalidOperationException("A compaction in the active chain has an unknown cutoff kind.");
                chain.Add((reader.GetGuid(0), reader.GetBoolean(1), reader.GetBoolean(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3)));
            }
        }
        var kept = chain.FindIndex(item => item.Valid);
        if (kept >= 0) activeCompactionId = chain[kept].Id;
        var removed = kept < 0 ? chain : chain.Take(kept).ToList();
        // A rolled-back context reset no longer bounds the evidence; the newest reset still in
        // the chain (or none) does. Each reset recorded its compaction and scope in one statement.
        var resetChanged = removed.Any(item => item.Reset);
        var resetAt = kept < 0 ? null : chain.Skip(kept).FirstOrDefault(item => item.Reset).CompletedAt;

        await using (var scope = new NpgsqlCommand($"""
            UPDATE execution_scopes
            SET active_compaction_id=CASE WHEN @rolled_back THEN @active ELSE active_compaction_id END,
                provider_continuation_id=NULL,
                provider_continuation_fingerprint=NULL,
                context_reset_at=CASE WHEN @reset_changed THEN @reset_at ELSE context_reset_at END,
                evidence_epoch=evidence_epoch+1,
                autonomous_epoch=autonomous_epoch+CASE WHEN @supersede THEN 0 ELSE 1 END
            WHERE id=@scope;

            -- An unfinished Dream page with a member hidden now is invalidated at once, as a content
            -- change is: its uncurated candidates are discarded (BEFORE DELETE trigger) before the
            -- curator can apply them, and its visible members are paged again. Pages that finished the
            -- memory review and curated results stay (they are not retracted).
            DELETE FROM memory_dream_pages page
            WHERE page.owner_user_id=@owner AND page.conversation_id=@conversation
              AND page.stage_one_completed_at IS NULL
              AND EXISTS (SELECT 1 FROM memory_dream_page_messages item
                  JOIN messages member ON member.id=item.source_message_id
                  WHERE item.page_id=page.id AND NOT {MessageSql("member")});
            -- A page in the skill stage has finished its memory review: it is not paged again, it ends.
            {MemoryMaintenanceStore.FinishSkillStageSql("page", $"page.owner_user_id=@owner AND page.conversation_id=@conversation AND EXISTS (SELECT 1 FROM memory_dream_page_messages item JOIN messages member ON member.id=item.source_message_id WHERE item.page_id=page.id AND NOT {MessageSql("member")})")}

            -- Guidance delivered inside hidden rows is no longer in context; its delivery
            -- record would otherwise block the same skill revision in this window.
            DELETE FROM skill_context_deliveries delivery
            WHERE delivery.scope_id=@scope
              AND (EXISTS (SELECT 1 FROM messages anchor WHERE anchor.id=delivery.anchor_message_id
                      AND NOT {MessageSql("anchor")})
                   OR EXISTS (SELECT 1 FROM tool_executions boundary WHERE boundary.id=delivery.boundary_tool_id
                      AND NOT {ToolSql("boundary")}));

            -- A question asked in a hidden run can no longer be answered, whichever scope's turn
            -- applies the rewind (the admitting turn clears only its own scope's questions); its
            -- card and notification go with it (as PendingUserQuestionStore.ClearAsync).
            WITH stale AS (
                DELETE FROM pending_user_questions pending
                WHERE pending.owner_user_id=@owner AND pending.conversation_id=@conversation
                  AND EXISTS (SELECT 1 FROM tool_executions question WHERE question.id=pending.tool_execution_id
                      AND NOT {ToolSql("question")})
                RETURNING pending.tool_execution_id
            )
            DELETE FROM user_notification_events event USING stale
            WHERE event.owner_user_id=@owner AND event.question_execution_id=stale.tool_execution_id;
            """, connection, transaction))
        {
            scope.Parameters.AddWithValue("scope", scopeId);
            scope.Parameters.AddWithValue("owner", ownerUserId);
            scope.Parameters.AddWithValue("conversation", conversationId);
            scope.Parameters.AddWithValue("rolled_back", removed.Count > 0);
            scope.Parameters.Add("active", NpgsqlDbType.Uuid).Value = (object?)activeCompactionId ?? DBNull.Value;
            scope.Parameters.AddWithValue("reset_changed", resetChanged);
            scope.Parameters.Add("reset_at", NpgsqlDbType.TimestampTz).Value = (object?)resetAt ?? DBNull.Value;
            scope.Parameters.AddWithValue("supersede", rewind.Supersede);
            await scope.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
