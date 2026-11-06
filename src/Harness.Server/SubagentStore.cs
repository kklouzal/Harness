using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

// One child run per delegation. Runs remain authoritative for execution state;
// this relation owns delegation authority, report delivery, and cleanup settlement.
internal sealed class SubagentStore(
    IConfiguration configuration,
    RunCancellationCoordinator cancellation,
    RunWorkerWakeSignal runWake,
    ConversationWakeSignal conversationWake,
    AssistantDeltaBroadcaster broadcaster,
    SubagentWakeSignal? wake = null)
{
    internal const int MaximumActive = 4;
    internal const int MaximumPerRun = 32;
    internal const int MaximumSummaryCharacters = 8_000;
    // The parent conversation's live list (ReadListAsync): newest first, active children kept.
    internal const int MaximumListed = 32;
    internal const int MaximumListedErrorCharacters = 500;
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS subagent_tasks (
            id uuid PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            parent_conversation_id uuid NOT NULL,
            parent_run_id uuid NOT NULL,
            parent_execution_scope_id uuid NOT NULL,
            child_conversation_id uuid NOT NULL UNIQUE,
            creation_tool_id uuid NOT NULL UNIQUE REFERENCES tool_executions(id) ON DELETE CASCADE,
            title text NOT NULL CHECK(char_length(title) BETWEEN 1 AND 100),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            settled_at timestamptz,
            cancellation_reason text,
            cleanup_error text,
            summary text CHECK(char_length(summary) BETWEEN 1 AND 8000),
            reported_at timestamptz,
            FOREIGN KEY(parent_conversation_id,owner_user_id) REFERENCES conversations(id,owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY(child_conversation_id,owner_user_id) REFERENCES conversations(id,owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY(parent_run_id,owner_user_id,parent_conversation_id) REFERENCES runs(id,owner_user_id,conversation_id) ON DELETE CASCADE,
            FOREIGN KEY(id,owner_user_id,child_conversation_id) REFERENCES runs(id,owner_user_id,conversation_id) ON DELETE CASCADE,
            CHECK(child_conversation_id <> parent_conversation_id)
        );
        ALTER TABLE subagent_tasks ADD COLUMN IF NOT EXISTS cancellation_reason text;
        ALTER TABLE subagent_tasks ADD COLUMN IF NOT EXISTS cleanup_error text;
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_scope_idx ON subagent_tasks(parent_execution_scope_id,created_at,id);
        CREATE INDEX IF NOT EXISTS subagent_tasks_unreported_idx ON subagent_tasks(created_at,id) WHERE reported_at IS NULL;
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_conversation_idx ON subagent_tasks(parent_conversation_id,created_at,id);
        -- ReadListAsync's bounded probes: a parent's unreported (every active) children, and the children of its current turn's runs.
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_unreported_idx ON subagent_tasks(parent_conversation_id) WHERE reported_at IS NULL;
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_run_idx ON subagent_tasks(parent_run_id);
        -- ReadListAsync tells a parent's continuation runs (wake deliveries) from the runs that start a turn.
        CREATE INDEX IF NOT EXISTS conversation_wakes_turn_run_idx ON conversation_wakes(delivered_run_id) WHERE delivery_kind='turn';
        -- A subagent's conversation does not outlive its task. This fires after the deleting statement, because a
        -- statement deleting a parent and its child together (an agent's or account's whole history) cannot have
        -- a BEFORE trigger of its own remove a row it has yet to reach: PostgreSQL refuses with 27000.
        DROP TRIGGER IF EXISTS harness_delete_subagent_conversations_trigger ON conversations;
        DO $superseded$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'harness_delete_subagent_conversations'
                    AND pronamespace = current_schema()::regnamespace) THEN
                DROP FUNCTION harness_delete_subagent_conversations();
            END IF;
        END $superseded$;
        CREATE OR REPLACE FUNCTION harness_delete_subagent_conversation() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            DELETE FROM conversations WHERE id=OLD.child_conversation_id AND owner_user_id=OLD.owner_user_id;
            RETURN NULL;
        END $body$;
        DROP TRIGGER IF EXISTS subagent_tasks_delete_conversation ON subagent_tasks;
        CREATE TRIGGER subagent_tasks_delete_conversation AFTER DELETE ON subagent_tasks
            FOR EACH ROW EXECUTE FUNCTION harness_delete_subagent_conversation();
        """;

    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Postgres configuration is required.");

    internal async Task<string> CreateAsync(RunWorker.RunClaim parent, Guid toolId,
        SubagentTools.Arguments arguments, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, parent, token);
        Guid scope;
        await using (var command = new NpgsqlCommand("""
            SELECT r.execution_scope_id FROM runs r JOIN execution_scopes s ON s.id=r.execution_scope_id
            WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation AND r.status='running'
                AND r.autonomous_epoch=s.autonomous_epoch
                AND NOT EXISTS(SELECT 1 FROM subagent_tasks WHERE child_conversation_id=r.conversation_id)
            FOR UPDATE OF s;
            """, connection, transaction))
        {
            AddParent(command, parent);
            scope = await command.ExecuteScalarAsync(token) is Guid id ? id
                : throw new InvalidOperationException("Delegation requires an active parent run; subagents cannot delegate.");
        }
        await using (var count = new NpgsqlCommand("""
            SELECT count(*) FILTER(WHERE r.status IN ('queued','running') OR t.settled_at IS NULL),
                count(*) FILTER(WHERE t.parent_run_id=@run)
            FROM subagent_tasks t JOIN runs r ON r.id=t.id WHERE t.parent_execution_scope_id=@scope;
            """, connection, transaction))
        {
            count.Parameters.AddWithValue("scope", scope);
            count.Parameters.AddWithValue("run", parent.Id);
            await using var reader = await count.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            if (reader.GetInt64(0) >= MaximumActive || reader.GetInt64(1) >= MaximumPerRun)
                throw new InvalidOperationException($"Delegation limit reached: at most {MaximumActive} active children per scope and {MaximumPerRun} creations per parent run. Finish existing work before delegating more.");
        }
        var child = Guid.NewGuid();
        var childConversation = Guid.NewGuid();
        await using (var command = new NpgsqlCommand("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model,reasoning_effort)
                SELECT @conversation,@owner,c.agent_id,@title,@provider,@model,@reasoning FROM conversations c
                WHERE c.id=@parent_conversation AND c.owner_user_id=@owner;
            INSERT INTO runs(id,owner_user_id,conversation_id,status,provider_id,provider_name,provider_type,
                provider_base_url,provider_model,provider_reasoning_effort,provider_request_timeout_seconds,provider_configuration)
                SELECT @child,@owner,@conversation,'queued',provider_id,provider_name,provider_type,
                    provider_base_url,provider_model,provider_reasoning_effort,provider_request_timeout_seconds,provider_configuration
                FROM runs WHERE id=@parent AND owner_user_id=@owner AND status='running';
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@conversation,@child,0,'user',@prompt);
            INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,
                child_conversation_id,creation_tool_id,title)
                VALUES(@child,@owner,@parent_conversation,@parent,@scope,@conversation,@tool,@task_title);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", childConversation);
            command.Parameters.AddWithValue("owner", parent.OwnerUserId);
            command.Parameters.AddWithValue("parent_conversation", parent.ConversationId);
            command.Parameters.AddWithValue("parent", parent.Id);
            command.Parameters.AddWithValue("scope", scope);
            command.Parameters.AddWithValue("child", child);
            command.Parameters.AddWithValue("tool", toolId);
            command.Parameters.AddWithValue("title", "[Subagent] " + arguments.Title);
            command.Parameters.AddWithValue("task_title", arguments.Title!);
            command.Parameters.AddWithValue("prompt", arguments.Prompt!);
            command.Parameters.AddWithValue("provider", parent.ProviderId);
            command.Parameters.AddWithValue("model", parent.ProviderModel);
            command.Parameters.AddWithValue("reasoning", NpgsqlDbType.Text, (object?)parent.ProviderReasoningEffort ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(token);
        }
        var content = JsonSerializer.Serialize(new
        {
            subagent_id = child,
            conversation_id = childConversation,
            status = "queued",
            instruction = "Continue independent work. Reports arrive automatically; use subagent_wait when only delegated work remains."
        });
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        runWake.Signal();
        wake?.Signal();
        broadcaster.NotifyDurableStateChanged(parent.OwnerUserId, parent.ConversationId);
        return content;
    }

    internal async Task<string> StatusAsync(RunWorker.RunClaim parent, Guid toolId, Guid? taskId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, parent, token);
        var items = new List<object>();
        var observed = new List<Guid>();
        await using (var command = new NpgsqlCommand($"""
            SELECT t.id,t.title,CASE WHEN t.cleanup_error IS NOT NULL AND t.settled_at IS NULL THEN 'cleanup_failed' WHEN r.status='succeeded' AND EXISTS(SELECT 1 FROM tool_executions q
                WHERE q.run_id=t.id AND q.provider_tool_name='ask_user' AND q.status='succeeded') THEN 'blocked' ELSE r.status END,COALESCE(w.content,t.summary),CASE WHEN t.settled_at IS NOT NULL THEN COALESCE(t.cancellation_reason,r.error)
                ELSE COALESCE(t.cleanup_error,t.cancellation_reason,r.error) END,t.child_conversation_id,t.settled_at,
                w.id,w.delivered_at,w.steering_run_id,
                EXISTS(SELECT 1 FROM runs origin WHERE origin.id=t.parent_run_id AND origin.autonomous_epoch=parent.autonomous_epoch)
            FROM subagent_tasks t JOIN runs r ON r.id=t.id
            JOIN runs parent ON parent.id=@run AND parent.execution_scope_id=t.parent_execution_scope_id
            LEFT JOIN conversation_wakes w ON w.kind='subagent' AND w.source_id=t.id
            WHERE t.owner_user_id=@owner AND t.parent_conversation_id=@conversation AND (@task IS NULL OR t.id=@task)
              AND EXISTS (SELECT 1 FROM tool_executions creation WHERE creation.id=t.creation_tool_id
                  AND {TranscriptVisibility.ToolSql("creation")})
            ORDER BY (r.status IN ('queued','running') OR t.settled_at IS NULL) DESC,
                (w.id IS NOT NULL AND w.delivered_at IS NULL) DESC,t.created_at DESC,t.id DESC LIMIT 8;
            """, connection, transaction))
        {
            AddParent(command, parent);
            command.Parameters.AddWithValue("task", NpgsqlDbType.Uuid, (object?)taskId ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var pending = !reader.IsDBNull(7) && reader.IsDBNull(8) && reader.IsDBNull(9) && reader.GetBoolean(10);
                // Explicit ID retrieves an already-delivered report; list polls do not repeat it.
                var summary = (pending || taskId is not null) && !reader.IsDBNull(3) ? reader.GetString(3) : null;
                items.Add(new
                {
                    subagent_id = reader.GetGuid(0),
                    title = reader.GetString(1),
                    status = reader.IsDBNull(6) && reader.GetString(2) is not ("queued" or "running" or "cleanup_failed") ? "settling" : reader.GetString(2),
                    execution_settled = !reader.IsDBNull(6),
                    summary,
                    error = reader.IsDBNull(4) ? null : TextBounds.Truncate(reader.GetString(4), 1000),
                    conversation_id = reader.GetGuid(5)
                });
                if (pending) observed.Add(reader.GetGuid(7));
            }
        }
        // Wake operations lock the active run before reserving/delivering. Holding
        // that same lock makes report observation and tool persistence indivisible.
        if (observed.Count > 0)
        {
            await using var command = new NpgsqlCommand("""
                UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='observed',delivered_run_id=@run
                WHERE id=ANY(@ids) AND delivered_at IS NULL AND steering_run_id IS NULL;
                """, connection, transaction);
            command.Parameters.AddWithValue("ids", observed.ToArray());
            command.Parameters.AddWithValue("run", parent.Id);
            if (await command.ExecuteNonQueryAsync(token) != observed.Count)
                throw new InvalidOperationException("Subagent report delivery changed while recording status.");
        }
        var content = JsonSerializer.Serialize(new { subagents = items, limit = 8 });
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        return content;
    }

    internal async Task<string> CancelAsync(RunWorker.RunClaim parent, Guid toolId, Guid taskId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, parent, token);
        await using var command = new NpgsqlCommand("""
            SELECT t.id FROM subagent_tasks t JOIN runs p ON p.id=@run AND p.execution_scope_id=t.parent_execution_scope_id
            WHERE t.id=@task AND t.owner_user_id=@owner AND t.parent_conversation_id=@conversation;
            """, connection, transaction);
        AddParent(command, parent);
        command.Parameters.AddWithValue("task", taskId);
        if (await command.ExecuteScalarAsync(token) is not Guid)
            throw new InvalidOperationException("Subagent was not found in this parent execution scope.");
        var mutation = await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction,
            parent.OwnerUserId, taskId, token, suppressAutonomousWakes: true);
        var content = JsonSerializer.Serialize(new
        {
            subagent_id = taskId,
            status = mutation is null ? "already_terminal" : "cancellation_requested"
        });
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        cancellation.Cancel(taskId);
        wake?.Signal();
        broadcaster.NotifyDurableStateChanged(parent.OwnerUserId, parent.ConversationId);
        return content;
    }

    internal async Task<string> WaitAsync(RunWorker.RunClaim parent, Guid toolId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, parent, token);
        await using (var check = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM conversation_wakes WHERE steering_run_id=@run),
                EXISTS(SELECT 1 FROM subagent_tasks t JOIN runs p ON p.id=@run
                    AND p.execution_scope_id=t.parent_execution_scope_id
                    LEFT JOIN conversation_wakes w ON w.kind='subagent' AND w.source_id=t.id
                    WHERE t.owner_user_id=@owner AND t.parent_conversation_id=@conversation
                    AND EXISTS(SELECT 1 FROM runs origin WHERE origin.id=t.parent_run_id AND origin.autonomous_epoch=p.autonomous_epoch)
                    AND (t.reported_at IS NULL OR w.delivered_at IS NULL));
            """, connection, transaction))
        {
            AddParent(check, parent);
            await using var reader = await check.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            if (reader.GetBoolean(0))
                throw new InvalidOperationException("Events were steered into this run. Process their results and finish normally; outstanding children will still resume you automatically. Do not call subagent_wait again in this run.");
            if (!reader.GetBoolean(1))
                throw new InvalidOperationException("No outstanding subagents or undelivered reports remain. Continue or provide the final answer.");
        }
        const string content = "{\"status\":\"waiting\",\"instruction\":\"Stop now; a subagent completion will resume the parent.\"}";
        // ReserveSteering takes the same run lock and rejects this terminal receipt.
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        return content;
    }

    internal sealed record ListedSubagent(Guid Id, Guid ConversationId, string Title, string Status, DateTime CreatedAt,
        DateTime? StartedAt, DateTime? CompletedAt, double? OutputTokensPerSecond, string? Error);
    internal sealed record SubagentList(IReadOnlyList<ListedSubagent> Items, bool Truncated);

    // One listed child of `t` (subagent_tasks) and `r` (its run): the columns ReadItem reads, in order.
    private static readonly string ItemColumnsSql = """
        t.id,t.child_conversation_id,t.title,
            CASE WHEN t.cleanup_error IS NOT NULL AND t.settled_at IS NULL THEN 'failed'
                WHEN r.status='succeeded' AND EXISTS(SELECT 1 FROM tool_executions q
                    WHERE q.run_id=t.id AND q.provider_tool_name='ask_user' AND q.status='succeeded') THEN 'waiting'
                WHEN r.status='succeeded' THEN 'completed' ELSE r.status END AS status,
            t.created_at,r.started_at,r.completed_at,r.provider_metrics::text AS metrics,
            CASE WHEN t.settled_at IS NOT NULL THEN COALESCE(t.cancellation_reason,r.error)
                ELSE COALESCE(t.cleanup_error,t.cancellation_reason,r.error) END AS error
        """;
    // A child whose subagent_create receipt a rewind hid is never shown.
    private static readonly string VisibleSql = $"""
        EXISTS(SELECT 1 FROM tool_executions creation WHERE creation.id=t.creation_tool_id AND {TranscriptVisibility.ToolSql("creation")})
        """;

    private static ListedSubagent ReadItem(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1),
        reader.GetString(2), reader.GetString(3), reader.GetDateTime(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetDateTime(6),
        ProviderTelemetryContract.DeserializeMetrics(reader.IsDBNull(7) ? null : reader.GetString(7))?.DerivedOutputTokensPerSecond,
        reader.IsDBNull(8) ? null : TextBounds.Truncate(reader.GetString(8), MaximumListedErrorCharacters));

    /// <summary>
    /// The parent conversation's subagents for its live snapshot (docs/execution.md "Subagents"), or null when none
    /// is listed. Listed: every queued or running child, and the finished children delegated during the current
    /// turn: by the newest started, visible parent run that starts a turn (one not admitted by a wake delivery) or
    /// by a later continuation run. A child whose creation receipt a rewind hid is never listed. Newest first,
    /// at most <see cref="MaximumListed"/> (active children are kept when more exist; <c>Truncated</c> says so).
    /// Status: queued, running, waiting (ended asking the parent a question), completed, failed (also
    /// unconfirmed cleanup) or cancelled. The output rate is the derived output phase average of the child's
    /// latest provider call (runs.provider_metrics), the same value the composer's telemetry line shows.
    /// </summary>
    internal static async Task<SubagentList?> ReadListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            WITH turn AS (
                SELECT start.created_at,start.id FROM runs start
                WHERE start.owner_user_id=@owner AND start.conversation_id=@conversation
                    AND start.started_at IS NOT NULL AND start.transcript_hidden_by IS NULL
                    AND NOT EXISTS(SELECT 1 FROM conversation_wakes w WHERE w.delivered_run_id=start.id AND w.delivery_kind='turn')
                ORDER BY start.created_at DESC,start.id DESC LIMIT 1
            ),
            -- Bounded probes instead of a scan of the conversation's whole delegation history: an active child is
            -- never reported yet, and the current turn's children belong to its runs (all of them without a turn).
            listed AS (
                SELECT t.id FROM subagent_tasks t JOIN runs r ON r.id=t.id
                WHERE t.parent_conversation_id=@conversation AND t.reported_at IS NULL AND r.status IN ('queued','running')
                UNION
                SELECT t.id FROM runs origin JOIN subagent_tasks t ON t.parent_run_id=origin.id
                WHERE origin.owner_user_id=@owner AND origin.conversation_id=@conversation
                    AND (origin.created_at,origin.id) >= (COALESCE((SELECT created_at FROM turn),'-infinity'),
                        COALESCE((SELECT id FROM turn),'00000000-0000-0000-0000-000000000000'))
            )
            SELECT id,child_conversation_id,title,status,created_at,started_at,completed_at,metrics,error,
                row_number() OVER (ORDER BY active DESC,created_at DESC,id DESC) FROM (
            SELECT {ItemColumnsSql},r.status IN ('queued','running') AS active
            FROM listed JOIN subagent_tasks t ON t.id=listed.id JOIN runs r ON r.id=t.id
            WHERE t.owner_user_id=@owner AND t.parent_conversation_id=@conversation AND {VisibleSql}
            ORDER BY active DESC,t.created_at DESC,t.id DESC
            LIMIT {MaximumListed + 1}) candidate
            ORDER BY created_at DESC,id DESC;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        var items = new List<ListedSubagent>();
        var truncated = false;
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                if (reader.GetInt64(9) > MaximumListed) truncated = true;
                else items.Add(ReadItem(reader));
        return items.Count == 0 ? null : new(items, truncated);
    }

    /// <summary>
    /// The children one parent transcript row refers to, for its "Open subagent" control (any status, also those no
    /// longer listed), newest first and at most <see cref="MaximumListed"/>: the delegation <paramref name="subagentId"/>
    /// (a subagent report names it), or those of the succeeded tool row <paramref name="toolExecutionId"/>:
    /// subagent_create its child, subagent_status the children its receipt returned, subagent_cancel the child its receipt
    /// names, subagent_wait the children of its execution scope still unfinished when it was recorded. Receipts are the
    /// Harness-written JSON of StatusAsync and CancelAsync.
    /// Owner-scoped; null when the parent conversation is not the owner's. Rewound children are never returned.
    /// </summary>
    internal async Task<IReadOnlyList<ListedSubagent>?> ReadLinkedAsync(Guid ownerUserId, Guid conversationId,
        Guid? subagentId, Guid? toolExecutionId, CancellationToken token)
    {
        if (subagentId is null == toolExecutionId is null)
            throw new ArgumentException("Exactly one of the subagent and the tool execution selects the children.");
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token, System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var owned = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner)",
            connection, transaction))
        {
            owned.Parameters.AddWithValue("conversation", conversationId);
            owned.Parameters.AddWithValue("owner", ownerUserId);
            if (await owned.ExecuteScalarAsync(token) is not true) return null;
        }
        var ids = subagentId is { } single ? new[] { single } : [];
        DateTime? waitedAt = null;
        Guid? waitScope = null;
        if (toolExecutionId is { } toolId)
        {
            await using var tool = new NpgsqlCommand("""
                SELECT te.provider_tool_name,te.provider_result_content,te.completed_at,r.execution_scope_id
                FROM tool_executions te JOIN runs r ON r.id=te.run_id
                WHERE te.id=@tool AND te.owner_user_id=@owner AND te.conversation_id=@conversation AND te.status='succeeded';
                """, connection, transaction);
            tool.Parameters.AddWithValue("tool", toolId);
            tool.Parameters.AddWithValue("owner", ownerUserId);
            tool.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await tool.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return [];
            var name = reader.IsDBNull(0) ? null : reader.GetString(0);
            var result = reader.IsDBNull(1) ? null : reader.GetString(1);
            switch (name)
            {
                case SubagentTools.CancelName: ids = CancelledSubagent(result) is { } cancelled ? [cancelled] : []; break;
                case SubagentTools.StatusName: ids = ReportedSubagents(result); break;
                case SubagentTools.WaitName: waitedAt = reader.IsDBNull(2) ? null : reader.GetDateTime(2); waitScope = reader.GetGuid(3); break;
            }
        }
        await using var command = new NpgsqlCommand($"""
            SELECT {ItemColumnsSql}
            FROM subagent_tasks t JOIN runs r ON r.id=t.id
            WHERE t.owner_user_id=@owner AND t.parent_conversation_id=@conversation AND {VisibleSql}
                AND (t.id=ANY(@ids) OR t.creation_tool_id=@creation
                    OR (t.parent_execution_scope_id=@scope AND t.created_at<=@waited AND (r.completed_at IS NULL OR r.completed_at>@waited)))
            ORDER BY t.created_at DESC,t.id DESC LIMIT {MaximumListed};
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("ids", ids);
        // The creation receipt is known by the delegation itself (creation_tool_id), whatever the row names.
        command.Parameters.AddWithValue("creation", NpgsqlDbType.Uuid, (object?)toolExecutionId ?? DBNull.Value);
        command.Parameters.AddWithValue("scope", NpgsqlDbType.Uuid, (object?)waitScope ?? DBNull.Value);
        command.Parameters.AddWithValue("waited", NpgsqlDbType.TimestampTz, (object?)waitedAt ?? DBNull.Value);
        var items = new List<ListedSubagent>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) items.Add(ReadItem(reader));
        await transaction.CommitAsync(token);
        return items;
    }

    // A cancellation receipt (CancelAsync): { subagent_id, status }.
    private static Guid? CancelledSubagent(string? result)
    {
        if (result is null) return null;
        using var document = JsonDocument.Parse(result);
        return document.RootElement.TryGetProperty("subagent_id", out var value) && value.TryGetGuid(out var id) ? id : null;
    }

    // A status listing's receipt (StatusAsync): { subagents: [{ subagent_id, ... }], limit }.
    private static Guid[] ReportedSubagents(string? result)
    {
        if (result is null) return [];
        using var document = JsonDocument.Parse(result);
        return document.RootElement.TryGetProperty("subagents", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(item => item.TryGetProperty("subagent_id", out var value) && value.TryGetGuid(out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty).Take(MaximumListed).ToArray()
            : [];
    }

    // stopped: nothing of the task can still be running (it used no execution environment, or that was proved stopped);
    // only its settlement is unrecorded, which startup recovery (RecoverAsync) completes.
    internal async Task RecordCleanupFailureAsync(Guid ownerUserId, Guid runId, CancellationToken token, bool stopped = false)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE subagent_tasks SET cleanup_error=@error
            WHERE id=@id AND owner_user_id=@owner AND settled_at IS NULL
            RETURNING owner_user_id,parent_conversation_id,true;
            """, connection);
        command.Parameters.AddWithValue("error", stopped
            ? "Settlement could not be recorded, but nothing of this task is still running. It is settled when Harness next starts."
            : "Foreground cleanup or settlement could not be confirmed. This task remains quarantined until its execution environment is proved stopped; do not assume its processes stopped.");
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await NotifyChangedParentAsync(ownerDb, command, token);
        wake?.Signal();
    }

    internal async Task SettleAsync(Guid ownerUserId, Guid runId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE subagent_tasks SET settled_at=clock_timestamp() WHERE id=@id AND owner_user_id=@owner AND settled_at IS NULL
            RETURNING owner_user_id,parent_conversation_id,cleanup_error IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await NotifyChangedParentAsync(ownerDb, command, token);
        conversationWake.Signal();
        wake?.Signal();
    }

    // Unconfirmed cleanup lists a child as failed with its diagnostic until settlement (ReadListAsync). Both changes
    // happen after the child's run worker last notified the parent, so they notify the parent's stream themselves
    // when the listed state changed (the command returns owner, parent and whether it did), after committing
    // it: a stream that reloads on the notice must see the change.
    private async Task NotifyChangedParentAsync(OwnerTransaction ownerDb, NpgsqlCommand command, CancellationToken token)
    {
        (Guid Owner, Guid Parent)? changed = null;
        await using (var reader = await command.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token) && reader.GetBoolean(2)) changed = (reader.GetGuid(0), reader.GetGuid(1));
        await ownerDb.CommitAsync(token);
        if (changed is { } parent) broadcaster.NotifyDurableStateChanged(parent.Owner, parent.Parent);
    }

    // Startup recovery spans every account, one owner's transaction at a time.
    internal async Task RecoverAsync(CancellationToken token)
    {
        foreach (var ownerUserId in await AccountDirectory.AllOwnersAsync(connectionString, token))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
            await using var command = new NpgsqlCommand("""
                UPDATE subagent_tasks t SET settled_at=clock_timestamp() FROM runs r
                WHERE t.owner_user_id=@owner AND r.id=t.id AND r.status NOT IN ('queued','running') AND t.settled_at IS NULL;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await command.ExecuteNonQueryAsync(token);
        }
    }

    // Settlement of children, so every account: a disabled owner's expired child still ends. No new work starts here.
    // Returns whether any owner still has an outstanding child or an unrouted job notice (SubagentWorker's active state).
    internal async Task<bool> ReconcileAsync(CancellationToken token)
    {
        var active = false;
        foreach (var ownerUserId in await AccountDirectory.AllOwnersAsync(connectionString, token))
            active |= await ReconcileOwnerAsync(ownerUserId, token);
        return active;
    }

    private async Task<bool> ReconcileOwnerAsync(Guid ownerUserId, CancellationToken token)
    {
        // One batch: an owner with nothing outstanding costs this one round trip each poll.
        int routed;
        bool outstanding;
        bool unrouted;
        await using (var check = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using var batch = new NpgsqlBatch(check.Connection, check.Transaction);
            var route = new NpgsqlBatchCommand(ConversationWakeStore.RouteTerminalChildJobWakesSql);
            route.Parameters.AddWithValue("owner", ownerUserId);
            batch.BatchCommands.Add(route);
            // After the route: notices it skipped (locked, or beyond its batch) still wait.
            var pending = new NpgsqlBatchCommand("SELECT EXISTS(SELECT 1 FROM subagent_tasks WHERE owner_user_id=@owner AND reported_at IS NULL),"
                + ConversationWakeStore.UnroutedTerminalChildJobWakesSql);
            pending.Parameters.AddWithValue("owner", ownerUserId);
            batch.BatchCommands.Add(pending);
            await using var reader = await batch.ExecuteReaderAsync(token);
            while (reader.FieldCount == 0 && await reader.NextResultAsync(token)) { }
            await reader.ReadAsync(token);
            outstanding = reader.GetBoolean(0);
            unrouted = reader.GetBoolean(1);
            await reader.DisposeAsync();
            routed = route.RecordsAffected;
        }
        if (routed > 0) conversationWake.Signal();
        if (!outstanding) return unrouted;
        // Bound the batch. No provider calls and no transcript materialization.
        var cancelled = new List<Guid>();
        // Parents whose listed children changed status here (ReadListAsync).
        var changedParents = new HashSet<Guid>();
        var targets = new List<(Guid Id, string Reason, Guid Parent)>();
        await using (var read = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using var command = new NpgsqlCommand("""
                SELECT t.id,CASE WHEN t.created_at < clock_timestamp()-interval '1 hour'
                    THEN 'Subagent exceeded its one-hour lifetime.' ELSE 'Parent run failed, was cancelled, or its execution authority was revoked.' END,
                    t.parent_conversation_id
                FROM subagent_tasks t JOIN runs r ON r.id=t.id
                JOIN runs parent ON parent.id=t.parent_run_id JOIN execution_scopes s ON s.id=t.parent_execution_scope_id
                WHERE t.owner_user_id=@owner AND t.reported_at IS NULL AND r.status IN ('queued','running')
                    AND (parent.status IN ('failed','cancelled') OR parent.autonomous_epoch<>s.autonomous_epoch
                        OR t.created_at < clock_timestamp()-interval '1 hour') LIMIT 64;
                """, read.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) targets.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2)));
        }
        foreach (var target in targets)
        {
            await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token);
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            var mutation = await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction,
                ownerUserId, target.Id, token, suppressAutonomousWakes: true);
            if (mutation is null) continue;
            await using (var reason = new NpgsqlCommand("UPDATE subagent_tasks SET cancellation_reason=@reason WHERE id=@id AND owner_user_id=@owner", connection, transaction))
            {
                reason.Parameters.AddWithValue("id", target.Id);
                reason.Parameters.AddWithValue("owner", ownerUserId);
                reason.Parameters.AddWithValue("reason", target.Reason);
                await reason.ExecuteNonQueryAsync(token);
            }
            await transaction.CommitAsync(token);
            cancelled.Add(target.Id);
            changedParents.Add(target.Parent);
        }
        foreach (var id in cancelled) cancellation.Cancel(id);
        foreach (var parent in changedParents) broadcaster.NotifyDurableStateChanged(ownerUserId, parent);
        // Cancellation may predate worker registration, or happen through a user API.
        await using (var read = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using var command = new NpgsqlCommand("""
                SELECT t.id FROM subagent_tasks t JOIN runs r ON r.id=t.id
                WHERE t.owner_user_id=@owner AND t.settled_at IS NULL AND r.status='cancelled' LIMIT 64;
                """, read.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) cancellation.Cancel(reader.GetGuid(0));
        }
        await using var report = await OwnerDb.BeginAsync(connectionString, ownerUserId, token);
        var reportConnection = report.Connection;
        var tx = report.Transaction;
        // A child cancelled before it started (by the user or the parent) has no run worker to notify its parent.
        var unstartedParents = new HashSet<Guid>();
        await using (var command = new NpgsqlCommand("""
            UPDATE subagent_tasks t SET settled_at=clock_timestamp() FROM runs r
            WHERE t.owner_user_id=@owner AND r.id=t.id AND r.status NOT IN ('queued','running') AND r.started_at IS NULL AND t.settled_at IS NULL
            RETURNING t.parent_conversation_id;
            """, reportConnection, tx))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) unstartedParents.Add(reader.GetGuid(0));
        }
        var completed = new List<(Guid Id, string Status, string? Error, string? Summary, Guid[] Jobs, bool Recovered)>();
        await using (var command = new NpgsqlCommand("""
            SELECT t.id,CASE WHEN t.cleanup_error IS NOT NULL AND t.settled_at IS NULL THEN 'cleanup_failed' WHEN r.status='succeeded' AND EXISTS(SELECT 1 FROM tool_executions q
                WHERE q.run_id=t.id AND q.provider_tool_name='ask_user' AND q.status='succeeded') THEN 'blocked' ELSE r.status END,CASE WHEN t.settled_at IS NULL THEN COALESCE(t.cleanup_error,t.cancellation_reason,r.error)
                ELSE COALESCE(t.cancellation_reason,r.error) END,(SELECT content FROM messages m WHERE m.run_id=t.id AND m.role='assistant'
                ORDER BY m.run_sequence DESC,m.id DESC LIMIT 1),
                ARRAY(SELECT j.id FROM exec_jobs j WHERE j.conversation_id=t.child_conversation_id
                    AND (j.status IN ('queued','running')
                        OR (j.started_at IS NOT NULL AND j.process_settled_at IS NULL)
                        OR EXISTS(SELECT 1 FROM conversation_wakes w
                        WHERE w.kind='exec_job' AND w.source_id=j.id AND w.conversation_id=t.child_conversation_id
                            AND w.delivered_at IS NULL AND w.steering_run_id IS NOT NULL))
                    ORDER BY j.created_at,j.id LIMIT 16),
                t.cleanup_error IS NOT NULL AND t.settled_at IS NOT NULL
            FROM subagent_tasks t JOIN runs r ON r.id=t.id
            WHERE t.owner_user_id=@owner AND t.reported_at IS NULL AND (t.settled_at IS NOT NULL OR t.cleanup_error IS NOT NULL) AND r.status NOT IN ('queued','running')
            ORDER BY t.created_at,t.id LIMIT 32 FOR UPDATE OF t SKIP LOCKED;
            """, reportConnection, tx))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) completed.Add((reader.GetGuid(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<Guid[]>(4), reader.GetBoolean(5)));
        }
        foreach (var item in completed)
        {
            var summary = ReportSummary(item.Summary);
            var jobNotice = item.Jobs.Length == 0 ? "" : "\nDetached jobs to inspect: " + string.Join(", ", item.Jobs)
                + ". Manage these with exec_status/exec_cancel; exec_history lists delegated jobs.\n";
            var content = $"[Harness subagent result]\nSubagent: {item.Id:D}\nStatus: {item.Status}\n"
                + (item.Recovered ? "Foreground execution recovery completed. Earlier cleanup warnings in the run diagnostic are historical.\n" : "")
                + (item.Error is null ? "" : $"Error: {TextBounds.Truncate(item.Error, 1000)}\n") + jobNotice + "\n" + summary;
            await ConversationWakeStore.EnqueueSubagentCompletionAsync(reportConnection, tx, item.Id, content, token);
            await using var command = new NpgsqlCommand("UPDATE subagent_tasks SET summary=@summary,reported_at=clock_timestamp() WHERE id=@id AND owner_user_id=@owner", reportConnection, tx);
            command.Parameters.AddWithValue("id", item.Id);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("summary", summary);
            await command.ExecuteNonQueryAsync(token);
        }
        await report.CommitAsync(token);
        foreach (var parent in unstartedParents) broadcaster.NotifyDurableStateChanged(ownerUserId, parent);
        if (completed.Count > 0) conversationWake.Signal();
        return true;
    }

    internal static string ReportSummary(string? value)
    {
        // Normalize the forwarded report, not the canonical child transcript.
        // The wake contract requires trim-stable text; preserve leading code indentation.
        if (string.IsNullOrWhiteSpace(value)) return "No final summary was produced.";
        var summary = value.TrimEnd();
        return summary.Length <= MaximumSummaryCharacters ? summary
            : TextBounds.Truncate(summary, MaximumSummaryCharacters - 100)
                + "\n[Report truncated; full output remains in the child conversation.]";
    }

    private static async Task LockParentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim parent, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id FROM runs WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation AND status='running'
                AND autonomous_epoch=(SELECT autonomous_epoch FROM execution_scopes WHERE id=runs.execution_scope_id)
                AND NOT EXISTS(SELECT 1 FROM subagent_tasks WHERE child_conversation_id=@conversation) FOR UPDATE;
            """, connection, transaction);
        AddParent(command, parent);
        if (await command.ExecuteScalarAsync(token) is not Guid)
            throw new InvalidOperationException("Subagent controls require an active parent run.");
    }

    private static void AddParent(NpgsqlCommand command, RunWorker.RunClaim parent)
    {
        command.Parameters.AddWithValue("run", parent.Id);
        command.Parameters.AddWithValue("owner", parent.OwnerUserId);
        command.Parameters.AddWithValue("conversation", parent.ConversationId);
    }

    private static async Task CompleteToolAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim parent, Guid toolId, string content, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE tool_executions SET status='succeeded',completed_at=clock_timestamp(),provider_result_content=@content,error=NULL,exit_code=0
            WHERE id=@tool AND run_id=@run AND owner_user_id=@owner AND status='running'
                AND EXISTS(SELECT 1 FROM runs WHERE id=@run AND status='running');
            """, connection, transaction);
        command.Parameters.AddWithValue("tool", toolId);
        command.Parameters.AddWithValue("run", parent.Id);
        command.Parameters.AddWithValue("owner", parent.OwnerUserId);
        command.Parameters.AddWithValue("content", content);
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("Subagent control lost its active tool execution.");
    }
}
