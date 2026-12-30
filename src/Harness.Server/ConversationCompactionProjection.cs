using Npgsql;

internal sealed record ActiveConversationCompaction(
    Guid Id,
    string CutoffKind,
    Guid CutoffSourceId,
    string ArchiveContent,
    string RecentContent = "",
    ConversationCompactionReceipt? Receipt = null,
    DateTime? CompletedAt = null)
{
    internal static ActiveConversationCompaction? Read(
        NpgsqlDataReader reader,
        int offset = 0)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.IsDBNull(offset)) return null;
        var receipt = reader.IsDBNull(offset + 5)
                      || reader.IsDBNull(offset + 6)
                      || reader.IsDBNull(offset + 7)
                      || reader.IsDBNull(offset + 8)
            ? null
            : new ConversationCompactionReceipt(
                reader.GetInt64(offset + 5), reader.GetInt64(offset + 6),
                reader.GetInt64(offset + 7), reader.GetInt64(offset + 8),
                reader.GetString(offset + 9));
        return new ActiveConversationCompaction(
            reader.GetGuid(offset), reader.GetString(offset + 1),
            reader.GetGuid(offset + 2), reader.GetString(offset + 3),
            reader.GetString(offset + 4), receipt, reader.IsDBNull(offset + 10) ? null : reader.GetDateTime(offset + 10));
    }
}

internal sealed record ConversationCompactionReceipt(
    long ContextUsageBefore,
    long ContextUsageAfter,
    long ContextUsageMaximum,
    long ProtectedSuffixUsage,
    string UsageUnit);

internal sealed record ConversationHistoryGroup(
    string Kind,
    Guid SourceId,
    DateTime CreatedAt,
    IReadOnlyList<HarnessDurableMessage> Messages,
    IReadOnlyList<HarnessDurableToolExecution> Tools);

internal sealed record ProjectedConversationHistory(
    IReadOnlyList<HarnessDurableMessage> Messages,
    IReadOnlyList<HarnessDurableToolExecution> Tools);

internal static class ConversationCompactionProjection
{
    internal const string OrdinaryTurnKind = "ordinary_turn";
    internal const string RunKind = "run";
    internal const string ProviderTurnKind = "provider_turn";

    // Runs named by either split ID are grouped by provider turn; other runs stay whole.
    // Maintenance splits its active run and, when needed, a completed boundary run;
    // Apply splits the run owning a provider-turn cutoff.
    internal static IReadOnlyList<ConversationHistoryGroup> BuildGroups(
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        Guid? splitRunId = null,
        Guid? boundarySplitRunId = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);

        var groups = new List<(ConversationHistoryGroup Group, int TieBreak, Guid EnvelopeId, int Sequence)>();
        var ordinary = messages.Where(message => message.RunId is null)
            .OrderBy(message => message.CreatedAt)
            .ThenBy(message => message.Id);
        var pending = new List<HarnessDurableMessage>();
        foreach (var message in ordinary)
        {
            if (message.Role == "user" && pending.Count > 0)
                AddOrdinaryGroup(groups, pending);
            pending.Add(message);
        }
        AddOrdinaryGroup(groups, pending);

        var runMessages = messages.Where(message => message.RunId.HasValue)
            .GroupBy(message => message.RunId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var runTools = tools.GroupBy(tool => tool.RunId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var runId in runMessages.Keys.Concat(runTools.Keys).Distinct().Order())
        {
            var groupedMessages = runMessages.GetValueOrDefault(runId) ?? [];
            var groupedTools = runTools.GetValueOrDefault(runId) ?? [];
            var start = groupedMessages.SingleOrDefault(message => message.RunSequence == 0)
                ?? throw new InvalidOperationException(
                    $"Durable run '{runId}' did not contain its user message.");
            if (start.Role != "user")
                throw new InvalidOperationException(
                    $"Durable run '{runId}' did not begin with a user message.");
            if ((runId == splitRunId || runId == boundarySplitRunId) && groupedTools.Length > 0)
            {
                // Each group keeps its user anchor so it is independently renderable.
                // Consumers combining groups must deduplicate messages by durable ID.
                var previousSequence = 0;
                foreach (var turn in groupedTools.GroupBy(tool => tool.TurnGroupId)
                             .OrderBy(turn => turn.Min(tool => tool.RunSequence)))
                {
                    var turnTools = turn.OrderBy(tool => tool.RunSequence).ToArray();
                    var lastSequence = turnTools[^1].RunSequence;
                    if (turnTools[0].RunSequence <= previousSequence
                        || (long)lastSequence - turnTools[0].RunSequence + 1 != turnTools.Length)
                        throw new InvalidOperationException("Durable provider turn tools are not contiguous.");
                    var turnMessages = groupedMessages.Where(message => message.RunSequence == 0
                            || message.RunSequence > previousSequence && message.RunSequence <= lastSequence)
                        .OrderBy(message => message.RunSequence).ToArray();
                    var assistantIds = turnTools.Select(tool => tool.AssistantMessageId).Distinct().ToArray();
                    if (assistantIds.Length != 1 || assistantIds[0] is Guid assistantId
                        && !turnMessages.Any(message => message.Id == assistantId && message.Role == "assistant"))
                        throw new InvalidOperationException("Durable provider turn assistant linkage crosses a compaction boundary.");
                    groups.Add((new ConversationHistoryGroup(
                        ProviderTurnKind, turn.Key, start.CreatedAt, turnMessages, turnTools),
                        1, runId, lastSequence));
                    previousSequence = lastSequence;
                }
                var tail = groupedMessages.Where(message => message.RunSequence == 0
                    || message.RunSequence > previousSequence).ToArray();
                if (tail.Length > 1)
                    groups.Add((new ConversationHistoryGroup(
                        RunKind, runId, start.CreatedAt, tail, []), 1, runId, int.MaxValue));
            }
            else
            {
                groups.Add((new ConversationHistoryGroup(
                    RunKind,
                    runId,
                    start.CreatedAt,
                    groupedMessages,
                    groupedTools), 1, runId, 0));
            }
        }

        return groups
            .OrderBy(entry => entry.Group.CreatedAt)
            .ThenBy(entry => entry.TieBreak)
            .ThenBy(entry => entry.EnvelopeId)
            .ThenBy(entry => entry.Sequence)
            .Select(entry => entry.Group)
            .ToArray();
    }

    internal static ProjectedConversationHistory Apply(
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        ActiveConversationCompaction? compaction)
    {
        var projected = Project(messages, tools, compaction);
        // CompactedHistoryPayload omits only rows that strictly precede the cutoff group; a
        // retained one would mean its bound was wrong, and its empty payload must never be sent.
        if (projected.Messages.Any(message => message.PayloadOmitted) || projected.Tools.Any(tool => tool.PayloadOmitted))
            throw new InvalidOperationException("Compacted history retained a row that was loaded without its payload.");
        return projected;
    }

    private static ProjectedConversationHistory Project(
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        ActiveConversationCompaction? compaction)
    {
        if (compaction is null) return new(messages, tools);

        Guid? splitRunId = null;
        HarnessDurableMessage? retainedAnchor = null;
        if (compaction.CutoffKind == ProviderTurnKind)
        {
            var cutoffRuns = tools.Where(tool => tool.TurnGroupId == compaction.CutoffSourceId)
                .Select(tool => tool.RunId).Distinct().ToArray();
            if (cutoffRuns.Length != 1)
                throw new InvalidOperationException("Active conversation compaction provider turn was not present in durable history.");
            splitRunId = cutoffRuns[0];
            retainedAnchor = messages.Single(message => message.RunId == splitRunId && message.RunSequence == 0);
        }
        var groups = BuildGroups(messages, tools, splitRunId);
        var cutoff = -1;
        for (var index = 0; index < groups.Count; index++)
        {
            if (groups[index].Kind == compaction.CutoffKind
                && groups[index].SourceId == compaction.CutoffSourceId)
            {
                cutoff = index;
                break;
            }
        }
        if (cutoff < 0)
            throw new InvalidOperationException(
                "Active conversation compaction cutoff was not present in durable history.");

        var suffix = groups.Skip(cutoff + 1).ToArray();
        return new ProjectedConversationHistory(
            (retainedAnchor is null ? suffix.SelectMany(group => group.Messages)
                : suffix.SelectMany(group => group.Messages).Prepend(retainedAnchor))
                .DistinctBy(message => message.Id).ToArray(),
            suffix.SelectMany(group => group.Tools).ToArray());
    }

    private static void AddOrdinaryGroup(
        ICollection<(ConversationHistoryGroup Group, int TieBreak, Guid EnvelopeId, int Sequence)> groups,
        List<HarnessDurableMessage> pending)
    {
        if (pending.Count == 0) return;
        var grouped = pending.ToArray();
        var last = grouped[^1];
        groups.Add((new ConversationHistoryGroup(
            OrdinaryTurnKind,
            last.Id,
            grouped[0].CreatedAt,
            grouped,
            []), 0, last.Id, 0));
        pending.Clear();
    }
}

// Compacted-prefix payload omission for the four history loaders (foreground run context,
// context estimate, conversation and tool-pair maintenance). Every row's metadata is still
// selected, so ConversationCompactionProjection groups, validates and cuts exactly as with a
// full load; only the payload (content, arguments, results, reasoning references) of rows that
// cannot survive the cut is left out. Proof, with S the cutoff group's CreatedAt:
// - Groups are ordered by CreatedAt first, so a group whose CreatedAt is strictly below S
//   precedes the cutoff group and is dropped. The provider-turn split's retained anchor has
//   CreatedAt = S, as does every group of the split run, so it is never strictly below.
// - harness_compacted_payload_floor is a lower bound T <= S: a run cutoff's (or the split run's) user message is its
//   sequence-zero anchor (one user message per run); for an ordinary cutoff it is the latest
//   in-scope visible run-less user message strictly before the cutoff message (or the cutoff
//   message itself), a subset of the users that can start that group. Ties never omit.
// - A row's group CreatedAt is at most its bound: a run row's run user message (looked up in
//   the scope; a run whose user message is elsewhere is never omitted), a run-less message's
//   own created_at (an ordinary group starts at its earliest message).
// So bound < T implies the row's group precedes the cutoff group. Apply rejects any omitted
// row it would return.
// Persisted T and run set (conversation_compaction_payload_floors) are computed when the compaction
// becomes active, and T stays a lower bound of S afterwards: S depends only on rows at or before the
// cutoff; rows are inserted at the current time (never backdated), so later rows follow the cutoff;
// and a rewind that keeps the compaction active keeps its cutoff visible, so the cutoff lies at or
// before the rewind point and the run-less users up to it (hidden only after the target's start), the
// cutoff run's anchor and the split run's anchor all stay visible. A rewind that hides the cutoff rolls
// the compaction back, and the trigger recomputes the reactivated parent's row then. The stored run set
// equals the set computed at load for every existing row: a later run's user message follows T, and
// rewinds hide rows without changing created_at. Payload decoding of omitted rows is not performed:
// those rows are never rendered, measured or sent.
internal static class CompactedHistoryPayload
{
    // A timestamptz lower bound of the active compaction's cutoff-group start for an execution
    // scope, or NULL (no active compaction, or no bound known: nothing is omitted). A PL/pgSQL
    // function so the loaders' statements do not plan its three branches on every load.
    internal static readonly string SchemaSql = $"""
        CREATE OR REPLACE FUNCTION harness_compacted_payload_floor(target_scope uuid) RETURNS timestamptz
        LANGUAGE plpgsql STABLE AS $function$
        BEGIN
            RETURN (SELECT CASE floor_cc.cutoff_kind
                WHEN '{ConversationCompactionProjection.RunKind}' THEN (SELECT floor_anchor.created_at
                    FROM messages floor_anchor
                    WHERE floor_anchor.run_id=floor_cc.cutoff_source_id AND floor_anchor.role='user')
                WHEN '{ConversationCompactionProjection.ProviderTurnKind}' THEN (SELECT min(floor_anchor.created_at)
                    FROM tool_executions floor_tool
                    JOIN messages floor_anchor ON floor_anchor.run_id=floor_tool.run_id AND floor_anchor.role='user'
                    WHERE floor_tool.provider_turn_id=floor_cc.cutoff_source_id
                      AND floor_tool.conversation_id=floor_cc.conversation_id)
                WHEN '{ConversationCompactionProjection.OrdinaryTurnKind}' THEN (SELECT max(floor_user.created_at)
                    FROM messages floor_cut
                    JOIN messages floor_user ON floor_user.conversation_id=floor_cut.conversation_id
                        AND floor_user.owner_user_id=floor_cut.owner_user_id
                        AND floor_user.run_id IS NULL AND floor_user.role='user'
                        AND floor_user.execution_scope_id=floor_scope.id
                        AND {TranscriptVisibility.MessageSql("floor_user")}
                        AND (floor_user.created_at < floor_cut.created_at OR floor_user.id=floor_cut.id)
                    WHERE floor_cut.id=floor_cc.cutoff_source_id AND floor_cut.conversation_id=floor_cc.conversation_id)
             END
             FROM execution_scopes floor_scope
             JOIN conversation_compactions floor_cc ON floor_cc.id=floor_scope.active_compaction_id
                AND floor_cc.owner_user_id=floor_scope.owner_user_id
                AND floor_cc.conversation_id=floor_scope.conversation_id
                AND floor_cc.status='succeeded'
             WHERE floor_scope.id=target_scope);
        END
        $function$;

        -- The persisted floor (docs/context.md, history loaders), one row per ACTIVE compaction: its floor
        -- ('-infinity' when no bound is known) and the scope's runs whose user message precedes it, as
        -- {"run id": true}, and the payload bytes a loader would omit (OmitSql's break-even input). Written in the transaction that makes a compaction active (publication, context
        -- reset, a rewind's rollback to a parent) and removed when it stops being active, so storage is
        -- bounded by the number of execution scopes. A side table, so succeeded compactions stay
        -- immutable. Without a row the loaders compute the same values (recovery). Older images ignore it; the trigger keeps
        -- maintaining it under them.
        CREATE TABLE IF NOT EXISTS conversation_compaction_payload_floors (
            payload_compaction_id uuid PRIMARY KEY REFERENCES conversation_compactions(id) ON DELETE CASCADE,
            payload_floor_at timestamptz NOT NULL,
            payload_prefix_runs jsonb,
            payload_prefix_bytes bigint NOT NULL
        );
        -- The loaders' bound: the persisted row, or (recovery: a compaction activated before the table
        -- existed and not yet backfilled) the same values computed. One call per statement.
        CREATE OR REPLACE FUNCTION harness_compacted_payload_bound(target_scope uuid,
            OUT floor_at timestamptz, OUT prefix_runs jsonb)
        LANGUAGE plpgsql STABLE AS $function$
        BEGIN
            SELECT stored.payload_floor_at, stored.payload_prefix_runs INTO floor_at, prefix_runs
            FROM execution_scopes scope
            JOIN conversation_compaction_payload_floors stored ON stored.payload_compaction_id=scope.active_compaction_id
            WHERE scope.id=target_scope;
            IF FOUND THEN
                IF floor_at = '-infinity'::timestamptz THEN
                    floor_at := NULL;
                    prefix_runs := NULL;
                END IF;
                RETURN;
            END IF;
            floor_at := harness_compacted_payload_floor(target_scope);
            IF floor_at IS NOT NULL THEN
                SELECT jsonb_object_agg(anchor.run_id::text, TRUE) INTO prefix_runs FROM messages anchor
                WHERE anchor.execution_scope_id=target_scope AND anchor.role='user'
                  AND anchor.run_id IS NOT NULL AND anchor.created_at < floor_at;
            END IF;
        END
        $function$;
        CREATE OR REPLACE FUNCTION harness_record_compacted_payload_floor(target_scope uuid) RETURNS void
        LANGUAGE sql AS $function$
            INSERT INTO conversation_compaction_payload_floors
                (payload_compaction_id, payload_floor_at, payload_prefix_runs, payload_prefix_bytes)
            SELECT compaction.id, COALESCE(bound.floor_at, '-infinity'::timestamptz), bound.prefix_runs,
                   CASE WHEN bound.floor_at IS NULL THEN 0 ELSE (
                       COALESCE((SELECT sum(octet_length(sized_message.content)::bigint) FROM messages sized_message
                           WHERE sized_message.execution_scope_id=scope.id
                             AND CASE WHEN sized_message.run_id IS NULL THEN sized_message.created_at < bound.floor_at
                                 ELSE COALESCE(bound.prefix_runs ? sized_message.run_id::text, FALSE) END), 0)
                     + COALESCE((SELECT sum(COALESCE(octet_length(sized_tool.provider_arguments_json), 0)::bigint
                             + COALESCE(octet_length(sized_tool.provider_result_content), 0)
                             + COALESCE(octet_length(sized_tool.provider_pair_summary), 0)
                             + COALESCE(octet_length(sized_tool.provider_received_arguments_json), 0)
                             + COALESCE(octet_length(sized_tool.provider_correction_note), 0))
                           FROM tool_executions sized_tool
                           WHERE sized_tool.conversation_id=scope.conversation_id
                             AND COALESCE(bound.prefix_runs ? sized_tool.run_id::text, FALSE)), 0))::bigint END
            FROM execution_scopes scope
            JOIN conversation_compactions compaction ON compaction.id=scope.active_compaction_id
             AND compaction.owner_user_id=scope.owner_user_id AND compaction.conversation_id=scope.conversation_id
             AND compaction.status='succeeded'
            CROSS JOIN LATERAL harness_compacted_payload_bound(scope.id) bound
            WHERE scope.id=target_scope
            ON CONFLICT (payload_compaction_id) DO NOTHING;
        $function$;
        CREATE OR REPLACE FUNCTION harness_persist_compacted_payload_floor() RETURNS trigger
        LANGUAGE plpgsql AS $function$
        BEGIN
            IF OLD.active_compaction_id IS NOT NULL THEN
                DELETE FROM conversation_compaction_payload_floors WHERE payload_compaction_id=OLD.active_compaction_id;
            END IF;
            IF NEW.active_compaction_id IS NOT NULL THEN
                PERFORM harness_record_compacted_payload_floor(NEW.id);
            END IF;
            RETURN NULL;
        END
        $function$;
        DROP TRIGGER IF EXISTS execution_scopes_compacted_payload_floor ON execution_scopes;
        CREATE TRIGGER execution_scopes_compacted_payload_floor
            AFTER UPDATE OF active_compaction_id ON execution_scopes FOR EACH ROW
            WHEN (NEW.active_compaction_id IS DISTINCT FROM OLD.active_compaction_id)
            EXECUTE FUNCTION harness_persist_compacted_payload_floor();
        -- Backfill: active compactions published before the table existed (bounded by the number of
        -- execution scopes; a no-op once every active compaction has its row).
        SELECT harness_record_compacted_payload_floor(scope.id) FROM execution_scopes scope
        WHERE scope.active_compaction_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM conversation_compaction_payload_floors existing
            WHERE existing.payload_compaction_id=scope.active_compaction_id);
        """;

    // Payload bytes below which a compacted load uses the full-load statements. The omitting form
    // has a fixed cost of about 0.5 ms per load (same-binary probe, near-empty compaction: paired
    // omit-full +0.5 ms median; the cross-binary A/B put it about 0.6 ms above the uncompacted
    // region) and pays back about 6.7-7.8 µs per KB of omitted payload (2000- and 300-run
    // prefixes), so it breaks even near 0.5 ms / 7.8 µs per KB = 64 KB. Both forms return the same
    // projection; this only picks the cheaper one.
    internal const long OmissionBreakEvenBytes = 64 * 1024;

    // A boolean SQL expression: whether a load of the execution scope `scope` should use the
    // omitting form. That is true when it has an active compaction whose stored prefix payload
    // reaches the break-even, or has no stored row yet (recovery: the bound is computed and may
    // omit). It is false without an active compaction. It is read with the claim, the estimate's
    // scope and the run context header, so it adds no round trip.
    internal static string OmitSql(string scope) => $"""
        COALESCE((SELECT omit_scope.active_compaction_id IS NOT NULL
                AND COALESCE(omit_stored.payload_prefix_bytes >= {OmissionBreakEvenBytes}, TRUE)
            FROM execution_scopes omit_scope
            LEFT JOIN conversation_compaction_payload_floors omit_stored
                ON omit_stored.payload_compaction_id=omit_scope.active_compaction_id
            WHERE omit_scope.id={scope}), FALSE)
        """;

    // FROM-clause addition for the messages (or tool_executions) row aliased rowAlias: the scope's
    // bound row (floor, and the runs whose user message precedes it as a JSON object keyed by run
    // ID; one user message per run), then the per-row `payload.omitted` flag. keep is a predicate
    // that never omits (e.g. the active run's own rows); messages need isMessage for their run-less
    // bound. A null scope adds nothing: the loader's original statement, used whenever no active
    // compaction is known and kept as the tests' equivalence oracle.
    // The bound is one function scan (evaluated once and materialized, so a rescan under any join
    // order or stale statistics re-reads one row) and the flag is a key lookup, so the statement
    // adds almost nothing to plan: inlined, the floor's subqueries cost ~1.9 ms of planning per
    // load, and a per-row subplan crossed the JIT threshold (~0.5 s of compilation). OFFSET 0 keeps
    // the flag from being copied into every payload column.
    internal static string Join(string rowAlias, string? scope, bool isMessage, string? keep = null) => scope is null ? "" : $"""
        CROSS JOIN harness_compacted_payload_bound({scope}) payload_floor
        CROSS JOIN LATERAL (SELECT CASE
            WHEN payload_floor.floor_at IS NULL{(keep is null ? "" : $" OR ({keep})")} THEN FALSE
            {(isMessage ? $"WHEN {rowAlias}.run_id IS NULL THEN {rowAlias}.created_at < payload_floor.floor_at" : "")}
            ELSE COALESCE(payload_floor.prefix_runs ? {rowAlias}.run_id::text, FALSE)
            END AS omitted OFFSET 0) payload
        """;

    // A payload column, NULL for an omitted row (CASE evaluates the column only when kept). Without
    // omission every helper returns the loader's original statement text unchanged.
    internal static string Column(bool omit, string expression) =>
        omit ? $"CASE WHEN payload.omitted THEN NULL ELSE {expression} END" : expression;

    // The trailing flag column (with its comma); read at the reader's omittedColumn.
    internal static string FlagColumn(bool omit) => omit ? ", payload.omitted" : "";
}
