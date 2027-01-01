using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The rows a branch takes over (<see cref="ConversationBranchService"/>), one statement a table. <c>@source</c> and
/// <c>@branch</c> are the two conversations, <c>@scope</c> and <c>@branch_scope</c> their contexts, <c>@runs</c> the copied
/// turns; <c>@cut_run</c> is the one that is copied only up to a message sent while it worked.
/// </summary>
internal static class ConversationBranchCopy
{
    /// <summary>One table's copy: <c>From</c> gives the source rows; a column has its own expression in <c>Set</c>, is taken
    /// as it is (<c>Same</c>), or stays at its default (<c>Left</c>, with the reason beside it). Every column of the table is in
    /// one of the three, which a test checks: a new column needs a decision here.</summary>
    internal sealed record Table(string Name, string Alias, string From, (string Column, string Value)[] Set, string[] Same, string[] Left)
    {
        internal string Sql { get; } = $"""
            INSERT INTO {Name} ({string.Join(", ", Set.Select(item => item.Column).Concat(Same))})
            SELECT {string.Join(", ", Set.Select(item => item.Value).Concat(Same.Select(column => $"{Alias}.{column}")))}
            {From};
            """;
    }

    private static string Id(string source) => $"harness_branch_id(@branch, {source})";
    private static string Root(string alias) => $"COALESCE({alias}.copied_from_id, {alias}.id)";

    // The last stored row of a turn r that is copied: what a rewind hid of it stays behind, and the rest of the cut turn.
    private const string Through = "LEAST(r.visible_through_sequence, CASE WHEN r.id=@cut_run THEN @cut_sequence END, 2147483647)";

    private static readonly string[] MessageColumns = ["role", "created_at", "owner_user_id", "run_sequence", "completion_tokens",
        "cumulative_completion_tokens"];

    private static Table Messages(string from) => new("messages", "m", from,
        [
            ("id", Id("m.id")), ("conversation_id", "@branch"), ("run_id", Id("m.run_id")), ("execution_scope_id", "@branch_scope"),
            ("copied_from_id", Root("m")),
            ("content", $"CASE WHEN m.run_id=@cut_run AND m.role='user' THEN left(m.content, @cut_offset) ELSE {DeliveredInput.VisibleContentSql} END"),
            ("delivered_inputs", $"""
                CASE WHEN m.run_id=@cut_run AND m.role='user' THEN (SELECT jsonb_agg(listed.part ORDER BY listed.position)
                    FROM jsonb_array_elements(m.delivered_inputs) WITH ORDINALITY listed(part, position)
                    WHERE (listed.part->>1)::integer < @cut_offset) ELSE ({DeliveredInput.VisiblePartsSql})::jsonb END
                """)
        ],
        // Skill learning's own time, set at every insert; it reads no copy.
        MessageColumns, Left: ["transcript_hidden_by", "goal_ledger_changed_at"]);

    // In this order: a row comes after what it refers to.
    internal static readonly Table[] Tables =
    [
        new("runs", "r", "FROM runs r WHERE r.id=ANY(@runs)",
            [
                ("id", Id("r.id")), ("conversation_id", "@branch"), ("execution_scope_id", "@branch_scope"), ("copied_from_id", Root("r")),
                // The rest of the cut turn, and how it ended, belongs to the original.
                ("status", "CASE WHEN r.id=@cut_run THEN 'cancelled' ELSE r.status END"),
                ("error", "CASE WHEN r.id=@cut_run THEN NULL ELSE r.error END"),
                ("stop_reason", "CASE WHEN r.id=@cut_run THEN NULL ELSE r.stop_reason END"),
                ("completed_at", "CASE WHEN r.id=@cut_run THEN @as_of ELSE r.completed_at END"),
                // Which native thread holds the turn, for the thread that the branch forks (NativeThreads): the cut one, more of it.
                ("provider_continuation_id", "CASE WHEN r.id=@cut_run THEN NULL ELSE r.provider_continuation_id END"),
                ("provider_native_turn_id", "CASE WHEN r.id=@cut_run THEN NULL ELSE r.provider_native_turn_id END")
            ],
            ["owner_user_id", "request_id", "created_at", "started_at", "request_content_sha256", "prompt_tokens", "completion_tokens",
                "total_tokens", "cached_prompt_tokens", "cache_write_prompt_tokens", "provider_context_tokens",
                "provider_context_maximum_tokens", "provider_metrics", "provider_id", "provider_name", "provider_type",
                "provider_base_url", "provider_model", "provider_configuration", "provider_reasoning_effort",
                "provider_request_timeout_seconds",
                "multi_user_channel", "step_limit", "mcp_tools", "mcp_instructions", "mcp_selection_revision", "default_node_id",
                "node_scope", "disabled_tools", "request_skill_ids"],
            Left:
            [
                // The original's channel, voice device, question, interrupted turn and stops: a branch has none of them.
                "channel_origin_event_id", "esphome_voice_device_id", "esphome_voice_revision", "esphome_voice_active_memory",
                "esphome_voice_active_memory_summarize", "request_answer_to_question_id", "request_resume_run_id", "autonomous_epoch",
                // Only a running turn waits for its provider.
                "provider_wait_since", "provider_wait_resume_at", "provider_wait_state", "provider_wait_notice",
                // The subagents stay with the original.
                "team_goes_on",
                // What a rewind hid is not copied at all.
                "transcript_hidden_by", "visible_through_sequence"
            ]),
        Messages($"FROM messages m JOIN runs r ON r.id=m.run_id WHERE m.run_id=ANY(@runs) AND m.run_sequence<={Through}"),
        Messages("""
            FROM messages m WHERE m.conversation_id=@source AND m.execution_scope_id=@scope AND m.run_id IS NULL
                AND m.transcript_hidden_by IS NULL
                AND (m.created_at<@run_less_before OR m.created_at=@run_less_before AND (m.id<@run_less_id OR @run_less_included AND m.id=@run_less_id))
            """),
        new("tool_executions", "te", $"""
            FROM tool_executions te JOIN runs r ON r.id=te.run_id
            WHERE te.run_id=ANY(@runs) AND te.run_sequence<={Through} AND te.status NOT IN ('pending','running')
            """,
            [
                ("id", Id("te.id")), ("conversation_id", "@branch"), ("run_id", Id("te.run_id")),
                ("provider_turn_id", Id("te.provider_turn_id")), ("assistant_message_id", Id("te.assistant_message_id")),
                ("copied_from_id", Root("te")),
                // A summary made after the point, unless the output itself is gone since.
                .. new[] { "provider_pair_summary", "provider_pair_summarized_at", "provider_pair_compacted_at" }.Select(column => (column,
                    $"CASE WHEN te.provider_pair_summarized_at<=@as_of OR te.raw_payload_retired_at IS NOT NULL THEN te.{column} END"))
            ],
            ["owner_user_id", "agent_id", "sequence", "run_sequence", "provider_call_id", "provider_tool_name", "provider_arguments_json",
                "provider_result_content", "raw_payload_retired_at", "provider_received_tool_name", "provider_received_arguments_json",
                "provider_correction_note", "command", "status", "stdout", "stderr", "error", "exit_code", "requested_at", "started_at",
                "completed_at"],
            // As for messages.
            Left: ["goal_ledger_changed_at"]),
        new("reasoning_messages", "rm", $"""
            FROM reasoning_messages rm JOIN runs r ON r.id=rm.run_id WHERE rm.run_id=ANY(@runs) AND rm.run_sequence<={Through}
            """,
            [("id", Id("rm.id")), ("conversation_id", "@branch"), ("run_id", Id("rm.run_id"))],
            ["owner_user_id", "run_sequence", "content", "created_at"], Left: []),
        new("conversation_input_appends", "part", """
            FROM conversation_input_appends part JOIN messages m ON m.id=part.message_id JOIN runs r ON r.id=m.run_id
            WHERE part.conversation_id=@source AND m.run_id=ANY(@runs)
                AND NOT COALESCE(r.id=@cut_run AND part.start_offset>=@cut_offset, FALSE)
                AND NOT COALESCE(part.after_sequence>0 AND part.after_sequence>=r.visible_through_sequence, FALSE)
            """,
            [("id", Id("part.id")), ("message_id", Id("part.message_id")), ("conversation_id", "@branch")],
            ["origin", "receipt", "start_offset", "end_offset", "content_sha256", "after_sequence", "delivered_at"], Left: []),
        new("message_skill_attachments", "chosen", """
            FROM message_skill_attachments chosen JOIN messages m ON m.id=chosen.message_id WHERE m.run_id=ANY(@runs)
            """,
            [("message_id", Id("chosen.message_id"))], ["skill_id", "owner_user_id", "ordinal"], Left: []),
        // The path stays the original's: it is part of the text the model saw, and the file is in the agent's workspace. A project
        // conversation's worktree gets a copy at that path (ProjectFromConversation.CopyBranchFilesAsync).
        new("message_attachments", "file", $"""
            FROM message_attachments file LEFT JOIN messages carrier ON carrier.id={Id("file.message_id")}
                LEFT JOIN tool_executions tool ON tool.id={Id("file.source_tool_execution_id")}
            WHERE file.conversation_id=@source AND file.owner_user_id=@owner AND (carrier.id IS NOT NULL OR tool.id IS NOT NULL)
            """,
            [
                ("id", Id("file.id")), ("conversation_id", "@branch"), ("message_id", "carrier.id"),
                ("ordinal", "CASE WHEN carrier.id IS NOT NULL THEN file.ordinal END"),
                ("attached_at", "CASE WHEN carrier.id IS NOT NULL THEN file.attached_at END"),
                ("source_tool_execution_id", "tool.id"), ("content_of", "COALESCE(file.content_of, file.id)"), ("copied_from_id", Root("file"))
            ],
            ["owner_user_id", "agent_id", "original_file_name", "kind", "media_type", "byte_length", "sha256", "workspace_relative_path",
                "created_at"],
            // The bytes are content_of's. A channel's message and its file belong to the original.
            Left: ["content", "source_channel_event_id", "native_source_attachment_id"]),
        new("tool_media_previews", "preview", """
            FROM tool_media_previews preview JOIN tool_executions te ON te.id=preview.tool_execution_id
                JOIN runs r ON r.id=te.run_id
            WHERE te.run_id=ANY(@runs) AND te.run_sequence<=
            """ + Through,
            [("tool_execution_id", Id("preview.tool_execution_id")), ("content_of", "COALESCE(preview.content_of, preview.tool_execution_id)")],
            ["media_type", "sha256"], Left: ["content"]),
        // The agent's own task list, as of the point.
        new("task_ledger_revisions", "entry", $"""
            FROM task_ledger_revisions entry JOIN tool_executions copy ON copy.id={Id("entry.tool_execution_id")}
            WHERE entry.conversation_id=@source
            """,
            [("tool_execution_id", "copy.id"), ("conversation_id", "@branch")],
            ["owner_user_id", "revision", "closed_parts", "ledger", "created_at"], Left: []),
        new("project_instruction_deliveries", "delivery", $"""
            FROM project_instruction_deliveries delivery JOIN tool_executions copy ON copy.id={Id("delivery.tool_execution_id")}
            WHERE delivery.scope_id=@scope
            """,
            [("scope_id", "@branch_scope"), ("tool_execution_id", "copy.id")], ["directory", "source_sha256", "created_at"], Left: []),
        new("active_memory_notes", "note", $"""
            FROM active_memory_notes note JOIN messages copy ON copy.id={Id("note.anchor_message_id")}
            WHERE note.scope_id=@scope AND note.input_offset<=char_length(copy.content)
            """,
            [("anchor_message_id", "copy.id"), ("conversation_id", "@branch"), ("scope_id", "@branch_scope"), ("run_id", Id("note.run_id"))],
            ["input_offset", "owner_user_id", "agent_id", "outcome", "mode", "content", "source_keys", "scores", "latency_ms", "created_at"],
            Left: []),
        // As the original has them now: the devices' folders and the MCP selection.
        new("conversation_node_state", "state", "FROM conversation_node_state state WHERE state.conversation_id=@source",
            [("conversation_id", "@branch")], ["device_id", "owner_user_id", "working_directory", "updated_at"], Left: []),
        new("mcp_conversation_servers", "chosen", "FROM mcp_conversation_servers chosen WHERE chosen.conversation_id=@source",
            [("conversation_id", "@branch")], ["owner_user_id", "server_id", "enabled", "revision", "changed_at"], Left: []),
        new("mcp_conversation_tools", "chosen", "FROM mcp_conversation_tools chosen WHERE chosen.conversation_id=@source",
            [("conversation_id", "@branch")], ["owner_user_id", "server_id", "tool_name", "enabled"], Left: [])
    ];

    // A new conversation is given the servers and tools that are on by default, at commit; what the original does not have stays off.
    private const string UnselectedMcpSql = """
        INSERT INTO mcp_conversation_servers (conversation_id, owner_user_id, server_id, enabled)
        SELECT @branch, @owner, server.id, FALSE FROM mcp_servers server WHERE server.default_enabled AND server.retired_at IS NULL
        ON CONFLICT DO NOTHING;
        INSERT INTO mcp_conversation_tools (conversation_id, owner_user_id, server_id, tool_name, enabled)
        SELECT @branch, @owner, tool.server_id, tool.tool_name, FALSE
        FROM mcp_server_tools tool JOIN mcp_servers server ON server.id=tool.server_id
        WHERE server.default_enabled AND server.retired_at IS NULL AND tool.default_enabled AND tool.removed_at IS NULL
        ON CONFLICT DO NOTHING;
        """;

    // The summaries of the original's chain, newest first: the newest that was complete at the point and ends inside what was
    // copied (the same test as a rewind's, TranscriptVisibility.ApplyAsync), and those before it. Oldest first into the table,
    // whose rows must find their parent.
    private static readonly Table Compactions = new("conversation_compactions", "summary", $"""
        FROM (WITH RECURSIVE chain(id, depth) AS (
                SELECT scope.active_compaction_id, 0 FROM execution_scopes scope WHERE scope.id=@scope AND scope.active_compaction_id IS NOT NULL
                UNION ALL
                SELECT child.parent_compaction_id, chain.depth + 1 FROM chain JOIN conversation_compactions child ON child.id=chain.id
                WHERE child.parent_compaction_id IS NOT NULL)
            SELECT chain.id, chain.depth, min(chain.depth) FILTER (WHERE cc.status='succeeded' AND cc.completed_at<=@as_of AND CASE cc.cutoff_kind
                    WHEN '{ConversationCompactionProjection.RunKind}' THEN cc.cutoff_source_id IS DISTINCT FROM @cut_run
                        AND EXISTS (SELECT 1 FROM runs copy WHERE copy.id={Id("cc.cutoff_source_id")})
                    WHEN '{ConversationCompactionProjection.ProviderTurnKind}' THEN EXISTS (SELECT 1 FROM tool_executions copy
                        WHERE copy.conversation_id=@branch AND copy.provider_turn_id={Id("cc.cutoff_source_id")})
                    WHEN '{ConversationCompactionProjection.OrdinaryTurnKind}' THEN EXISTS (SELECT 1 FROM messages copy
                        WHERE copy.id={Id("cc.cutoff_source_id")}) END) OVER () AS applied
            FROM chain JOIN conversation_compactions cc ON cc.id=chain.id) chain
        JOIN conversation_compactions summary ON summary.id=chain.id
        WHERE chain.depth>=chain.applied ORDER BY chain.depth DESC
        """,
        [
            ("id", Id("summary.id")), ("conversation_id", "@branch"), ("parent_compaction_id", Id("summary.parent_compaction_id")),
            ("trigger_run_id", $"(SELECT copy.id FROM runs copy WHERE copy.id={Id("summary.trigger_run_id")})"),
            ("cutoff_source_id", Id("summary.cutoff_source_id"))
        ],
        ["owner_user_id", "is_context_reset", "status", "cutoff_kind", "cutoff_created_at", "source_unit_count", "source_rendered_tokens",
            "source_digest", "output_rendered_tokens", "context_tokens_before", "context_tokens_after", "context_maximum_tokens",
            "protected_suffix_rendered_tokens", "context_usage_unit", "model", "content", "recent_content", "error", "payload_pruned_at",
            "created_at", "completed_at", "provider_id", "provider_name", "provider_type", "provider_base_url", "provider_model",
            "provider_configuration", "provider_request_timeout_seconds"],
        Left: []);

    // Context frames of the windows @from_windows, under the copied summary's keys (RuntimeStatusFrames): a frame table's own
    // columns are those besides its key.
    private static Table Frames(string name, params string[] own) => new(name, "f", $"""
        FROM {name} f JOIN unnest(@from_windows::text[], @to_windows::text[]) AS w(source_key, branch_key) ON w.source_key=f.window_key
            JOIN messages anchor ON anchor.id={Id("f.anchor_message_id")}
        WHERE f.scope_id=@scope
        """,
        [("scope_id", "@branch_scope"), ("window_key", "w.branch_key"), ("anchor_message_id", "anchor.id"), ("run_id", Id("f.run_id"))],
        [.. own, "content", "created_at"], Left: []);

    internal static readonly Table[] Windowed =
    [
        Frames("runtime_status_frames", "system_role"), Frames("project_instruction_frames", "source_sha256"), Frames("coding_frames", "mode"),
        Frames("project_diagnostic_frames", "summary_key"), Frames("node_frames", "state_key"), Frames("ssh_frames", "state_key"),
        Frames("subagent_number_frames", "state_key"),
        new("tool_result_notes", "note", $"""
            FROM tool_result_notes note JOIN unnest(@from_windows::text[], @to_windows::text[]) AS w(source_key, branch_key) ON w.source_key=note.window_key
                JOIN tool_executions copy ON copy.id={Id("note.tool_execution_id")}
            WHERE note.scope_id=@scope
            """,
            [("tool_execution_id", "copy.id"), ("scope_id", "@branch_scope"), ("window_key", "w.branch_key"), ("run_id", Id("note.run_id"))],
            ["kind", "content", "created_at"], Left: []),
        // Skill texts the model has in its context, or in the native thread that the branch forks.
        new("skill_context_deliveries", "d", $"""
            FROM skill_context_deliveries d JOIN unnest(@from_windows::text[], @to_windows::text[]) AS w(source_key, branch_key) ON w.source_key=d.window_key
                JOIN messages anchor ON anchor.id={Id("d.anchor_message_id")}
                LEFT JOIN tool_executions boundary ON boundary.id={Id("d.boundary_tool_id")}
            WHERE d.scope_id=@scope AND d.status='accepted' AND (d.native_thread_id IS NULL OR d.native_thread_id=@forked_thread) AND d.run_id=ANY(@runs)
                AND (d.boundary_tool_id IS NULL OR boundary.id IS NOT NULL)
            """,
            [
                ("scope_id", "@branch_scope"), ("window_key", "w.branch_key"), ("anchor_message_id", "anchor.id"),
                ("run_id", Id("d.run_id")), ("boundary_tool_id", "boundary.id")
            ],
            ["skill_id", "revision", "delivery_order", "status", "created_at", "guidance_created_at", "after_anchor", "system_role", "form",
                "native_thread_id", "native_uncertain"],
            // Which running turn needs it.
            Left: ["needed_run_id"])
    ];

    // A project conversation's checkpoints up to the point and the rewinds that explain them: what an edit, /undo or another
    // branch of the copied turns goes back to. The commits are shared with the original; one ref of the branch keeps them
    // (CodingService.KeepCopiedCheckpointsAsync). What a note told the agent after the point, it is told here again.
    private static string NotedBefore(string alias) => $"CASE WHEN {alias}.noted_at<@run_less_before THEN {alias}.noted_at END";
    private static readonly Table[] Checkpoints =
    [
        new("coding_checkpoints", "k", $"""
            FROM coding_checkpoints k LEFT JOIN runs r ON r.id=k.run_id AND r.conversation_id=@source
            WHERE k.conversation_id=@source AND k.ref_deleted_at IS NULL AND (k.kind='base'
                -- The person's own, and those of subagents that work in the same worktree.
                OR r.id IS NULL AND k.created_at<@files_before
                OR r.id=ANY(@runs) AND ({Through}=2147483647 OR k.kind<>'turn'
                    AND COALESCE(k.run_sequence<={Through}, r.id=@cut_run AND k.created_at<@files_before)))
            """,
            [
                ("id", Id("k.id")), ("conversation_id", "@branch"), ("run_id", Id("k.run_id")), ("copied_from_id", Root("k")),
                ("ref_name", "'refs/harness/checkpoints/'||@branch::text||'/history'"), ("noted_at", NotedBefore("k"))
            ],
            ["sequence", "kind", "run_sequence", "commit_sha", "tree_sha", "label", "files_changed", "insertions", "deletions", "omitted_files",
                "created_at"],
            Left: ["ref_deleted_at"]),
        new("coding_rewinds", "w", $"""
            FROM coding_rewinds w JOIN coding_checkpoints copy ON copy.id={Id("w.checkpoint_id")}
            WHERE w.conversation_id=@source AND w.created_at<@files_before AND w.state NOT IN ('pending','redone')
            """,
            [
                ("id", Id("w.id")), ("conversation_id", "@branch"), ("checkpoint_id", "copy.id"), ("target_run_id", Id("w.target_run_id")),
                // Nothing to redo here: the branch has no safety point.
                ("state", "'superseded'"), ("settled_at", "COALESCE(w.settled_at, w.created_at)"),
                ("safety_ref", $"'refs/harness/safety/'||@branch::text||'/'||{Id("w.id")}"), ("noted_at", NotedBefore("w"))
            ],
            ["scope", "origin", "visible_through_run_sequence", "safety_commit", "previous_tip", "reset_tip", "restored_paths", "hides_target",
                "created_at"],
            Left: ["applied_run_id"])
    ];

    internal static IEnumerable<Table> All => [.. Tables, Compactions, .. Windowed, .. Checkpoints];

    /// <param name="filesBefore">For a project conversation: the time up to which its checkpoints belong to the point.</param>
    internal static async Task CopyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid source, Guid branch,
        ConversationBranchPoint point, DateTime? filesBefore, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var branchScope = Guid.Empty;
        Guid[] runs = [];
        string[] from = [], to = [];
        string? forkedThread = null;
        // Messages without a turn (notes of the owner, commands) are placed by their time: a kept turn keeps those up to its end.
        var (runLessBefore, runLessId, runLessIncluded) = point.RunId is null ? (point.CreatedAt, point.MessageId, point.Reply)
            : (point.KeepsRun ? point.AsOf : point.RunCreatedAt!.Value, Guid.Empty, false);
        await using (var scope = Command("SELECT id FROM execution_scopes WHERE conversation_id=@branch AND kind='ordinary'"))
            branchScope = (Guid)(await scope.ExecuteScalarAsync(cancellationToken))!;
        await using (var select = Command("""
            SELECT COALESCE(array_agg(r.id ORDER BY r.created_at, r.id), '{}') FROM runs r
            WHERE r.execution_scope_id=@scope AND r.conversation_id=@source AND r.owner_user_id=@owner
              AND r.transcript_hidden_by IS NULL AND r.status NOT IN ('queued','running')
              AND CASE WHEN @run::uuid IS NULL THEN r.created_at<@point_at
                  ELSE (r.created_at, r.id)<(@run_at, @run) OR @keeps_run AND r.id=@run END;
            """))
        {
            select.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)point.RunId ?? DBNull.Value;
            select.Parameters.Add("run_at", NpgsqlDbType.TimestampTz).Value = (object?)point.RunCreatedAt ?? DBNull.Value;
            select.Parameters.AddWithValue("point_at", point.CreatedAt);
            select.Parameters.AddWithValue("keeps_run", point.KeepsRun);
            runs = (Guid[])(await select.ExecuteScalarAsync(cancellationToken))!;
        }
        // The rows that hold the files' bytes stay until this commits.
        await using (var holders = Command("""
            SELECT 1 FROM message_attachments WHERE id IN (SELECT COALESCE(file.content_of, file.id) FROM message_attachments file
                WHERE file.conversation_id=@source AND file.owner_user_id=@owner) ORDER BY id FOR KEY SHARE;
            """))
            await holders.ExecuteNonQueryAsync(cancellationToken);

        foreach (var table in Tables) await CopyTableAsync(table);
        await using (var unselected = Command(UnselectedMcpSql)) await unselected.ExecuteNonQueryAsync(cancellationToken);
        await CopyTableAsync(Compactions);
        var (summary, branchSummary) = await SummaryAsync();
        // Codex forks a thread at any of its turns. Claude Code can only fork a session as it is now, so its history goes to a new one.
        await using (var fork = Command("""
            UPDATE execution_scopes scope SET provider_continuation_id=original.provider_continuation_id,
                provider_continuation_fingerprint=original.provider_continuation_fingerprint,
                provider_continuation_fork_turn_id=held.provider_native_turn_id
            FROM execution_scopes original JOIN LATERAL (
                SELECT r.provider_native_turn_id FROM runs r
                WHERE r.id=ANY(@runs) AND r.id IS DISTINCT FROM @cut_run AND r.provider_type='codex'
                  AND r.provider_continuation_id=original.provider_continuation_id
                ORDER BY r.created_at DESC, r.id DESC LIMIT 1) held ON held.provider_native_turn_id IS NOT NULL
            WHERE scope.id=@branch_scope AND original.id=@scope
            RETURNING scope.provider_continuation_id;
            """))
            forkedThread = await fork.ExecuteScalarAsync(cancellationToken) as string;
        (from, to) = await WindowsAsync(summary, branchSummary);
        if (from.Length > 0) foreach (var table in Windowed) await CopyTableAsync(table);
        if (filesBefore is not null) foreach (var table in Checkpoints) await CopyTableAsync(table);
        await using (var settle = Command($"""
            -- By UPDATE: a trigger then records what the summary covers (CompactedHistoryPayload), and starts a new number.
            UPDATE execution_scopes SET active_compaction_id=@summary WHERE id=@branch_scope AND @summary IS NOT NULL;
            UPDATE execution_scopes scope SET prompt_subagent_number=original.prompt_subagent_number,
                context_reset_at=(SELECT max(reset.completed_at) FROM conversation_compactions reset
                    WHERE reset.conversation_id=@branch AND reset.is_context_reset)
            FROM execution_scopes original WHERE scope.id=@branch_scope AND original.id=@scope;
            -- The files of the message that becomes the draft, staged again.
            INSERT INTO message_attachments (id, owner_user_id, agent_id, conversation_id, original_file_name, kind, media_type, byte_length,
                sha256, content_of, workspace_relative_path)
            SELECT {Id("file.id")}, file.owner_user_id, file.agent_id, @branch, file.original_file_name, file.kind, file.media_type, file.byte_length,
                file.sha256, COALESCE(file.content_of, file.id), file.workspace_relative_path
            FROM message_attachments file WHERE file.message_id=@draft_message ORDER BY file.ordinal;
            """))
        {
            settle.Parameters.Add("summary", NpgsqlDbType.Uuid).Value = (object?)branchSummary ?? DBNull.Value;
            settle.Parameters.Add("draft_message", NpgsqlDbType.Uuid).Value = point.Reply || point.Part is not null ? DBNull.Value : point.MessageId;
            await settle.ExecuteNonQueryAsync(cancellationToken);
        }

        async Task CopyTableAsync(Table table)
        {
            await using var command = Command(table.Sql);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // The applied summary, in both conversations.
        async Task<(Guid? Source, Guid? Branch)> SummaryAsync()
        {
            await using var command = Command($"""
                SELECT original.id, copy.id FROM conversation_compactions copy
                JOIN conversation_compactions original ON original.conversation_id=@source AND {Id("original.id")}=copy.id
                WHERE copy.conversation_id=@branch AND NOT EXISTS (SELECT 1 FROM conversation_compactions child WHERE child.parent_compaction_id=copy.id);
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetGuid(1)) : (null, null);
        }

        // The windows a copied turn can have used with that summary, and their keys in the branch. A native thread's keep theirs.
        async Task<(string[], string[])> WindowsAsync(Guid? sourceSummary, Guid? copiedSummary)
        {
            var efforts = new List<(Guid Provider, string Model, string Configuration, string? Effort, bool Copied, bool HasFrames)>();
            await using (var command = Command("""
                SELECT provider_id, provider_model, provider_configuration::text, provider_reasoning_effort, bool_or(id=ANY(@runs)) FROM runs
                WHERE execution_scope_id=@scope AND owner_user_id=@owner GROUP BY 1, 2, 3, 4 ORDER BY max(created_at) FILTER (WHERE id=ANY(@runs)) DESC NULLS LAST;
                SELECT DISTINCT window_key FROM runtime_status_frames WHERE scope_id=@scope;
                """))
            {
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    efforts.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetBoolean(4), false));
                await reader.NextResultAsync(cancellationToken);
                var framed = new HashSet<string>(StringComparer.Ordinal);
                while (await reader.ReadAsync(cancellationToken)) framed.Add(reader.GetString(0));
                efforts = [.. efforts.Select(run => run with { HasFrames = framed.Contains(Key(run, sourceSummary)) })];
            }
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var model in efforts.GroupBy(run => (run.Provider, run.Model, run.Configuration)))
            {
                var copied = model.Where(run => run.Copied).ToArray();
                // A later turn with another reasoning effort took the window over (RuntimeStatusFrames.ContinueAsync): the branch
                // has it under the effort of its own last turn, from which its next one takes it over in the same way.
                if (copied.Length > 0 && !copied.Any(run => run.HasFrames) && model.FirstOrDefault(run => run.HasFrames) is { Model: not null } later)
                    keys[Key(later, sourceSummary)] = Key(copied[0], copiedSummary);
                else foreach (var run in copied) keys[Key(run, sourceSummary)] = Key(run, copiedSummary);
            }
            static string Key((Guid Provider, string Model, string Configuration, string? Effort, bool Copied, bool HasFrames) run, Guid? summary) =>
                SkillContextSession.WindowKey(summary, run.Provider, run.Model, run.Configuration, run.Effort);
            if (forkedThread is not null)
            {
                await using var command = Command(
                    "SELECT DISTINCT window_key FROM skill_context_deliveries WHERE scope_id=@scope AND native_thread_id=@forked_thread;");
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) keys.TryAdd(reader.GetString(0), reader.GetString(0));
            }
            return ([.. keys.Keys], [.. keys.Values]);
        }

        NpgsqlCommand Command(string sql)
        {
            var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = timeoutSeconds };
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("source", source);
            command.Parameters.AddWithValue("branch", branch);
            command.Parameters.AddWithValue("scope", point.ScopeId);
            command.Parameters.AddWithValue("branch_scope", branchScope);
            command.Parameters.AddWithValue("runs", runs);
            command.Parameters.AddWithValue("as_of", point.AsOf);
            command.Parameters.Add("cut_run", NpgsqlDbType.Uuid).Value = point.Part is null ? DBNull.Value : point.RunId!.Value;
            command.Parameters.Add("cut_sequence", NpgsqlDbType.Integer).Value = (object?)point.Part?.AfterSequence ?? DBNull.Value;
            command.Parameters.Add("cut_offset", NpgsqlDbType.Integer).Value = (object?)point.Part?.Start ?? DBNull.Value;
            command.Parameters.AddWithValue("run_less_before", runLessBefore);
            command.Parameters.AddWithValue("run_less_id", runLessId);
            command.Parameters.AddWithValue("run_less_included", runLessIncluded);
            command.Parameters.Add("files_before", NpgsqlDbType.TimestampTz).Value = (object?)filesBefore ?? DBNull.Value;
            command.Parameters.Add("forked_thread", NpgsqlDbType.Text).Value = (object?)forkedThread ?? DBNull.Value;
            command.Parameters.AddWithValue("from_windows", from);
            command.Parameters.AddWithValue("to_windows", to);
            return command;
        }
    }
}
