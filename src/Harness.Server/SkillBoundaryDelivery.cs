using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Extends the existing skill context session; no scheduler, extra model or
// independent context reconstruction. Only safe foreground boundaries call it.
internal sealed partial class SkillContextSession
{
    private readonly TimeProvider clock;
    private string? threadId;
    private string? lastCatalogVersion;
    private DateTimeOffset lastSelectionAt;
    private SkillMode? lastMode;
    private string? lastTaskHash;
    private readonly Dictionary<SkillRevisionIdentity, InputSize> admissionBlocked = [];

    // Eligibility hint only, not a token estimate. A rejected optional procedure
    // should not cause repeated tokenizer requests as unchanged history grows.
    // Actual counting decides admission after a genuine smaller-input opportunity.
    private readonly record struct InputSize(long Text, long Visual)
    {
        internal static InputSize Measure(IReadOnlyList<HarnessMessage> input)
        {
            var required = input.Where(message => !message.OptionalSkill).ToArray();
            var text = HarnessTranscript.MeasureUtf8(required);
            long visual = 0;
            foreach (var message in required)
            {
                if (message.Image is { } image) visual += Encoding.UTF8.GetByteCount(image.DataUrl);
                if (message.Video is { } video) visual += Encoding.UTF8.GetByteCount(video.DataUrl);
                if (message.Audio is { } audio) visual += Encoding.UTF8.GetByteCount(audio.Data);
            }
            return new(text, visual);
        }
        internal bool MoreRoomThan(InputSize previous) => Text < previous.Text || Visual < previous.Visual;
    }

    private IReadOnlyList<StoredSkill> selected = [];
    private readonly HashSet<(Guid, int)> confirmed = [];
    // Acceptance history and current presence are different facts. Opaque
    // compaction clears presence; later acknowledged new bodies establish it
    // individually without reconfirming older history.
    private readonly HashSet<(Guid, int)> presentAutomatic = [];
    private SkillGuidanceReference[] outgoingDispatch = [];
    private readonly HashSet<SkillRevisionIdentity> knownLookups = [];
    private readonly HashSet<SkillRevisionIdentity> confirmedLookups = [];
    private readonly Dictionary<SkillRevisionIdentity, int> lookupSizes = [];
    private readonly HashSet<Guid> observedLookupSources = [];
    private readonly HashSet<string> observedUnanchoredLookups = new(StringComparer.Ordinal);
    private SkillGuidanceReference[] proposedDispatch = [];
    private bool nativeDeliveryUnknown;
    private bool nativeRetentionUnknown;
    private bool knowledgeFull;
    private Boundary? selectionBoundary;

    internal int RetainedBytes => retained.Where(item => submitted.Contains((item.Reference.SkillId, item.Reference.Revision)))
        .Sum(item => Encoding.UTF8.GetByteCount(Render(item.Skill))) + lookupSizes.Values.Sum();
    internal bool DeliveryUnknown => nativeDeliveryUnknown;
    internal IReadOnlySet<SkillRevisionIdentity> KnownRevisions => confirmedLookups.Concat(
        retained.Where(item => presentAutomatic.Contains((item.Reference.SkillId, item.Reference.Revision)))
            .Select(item => Identity(item.Skill))).ToHashSet();
    private static SkillRevisionIdentity Identity(StoredSkill skill) => new(skill.Id, skill.Revision, skill.ContentHash);

    private static string NativeWindowKey(Guid? compaction, ProviderConfig provider, string? accountScope, string thread) =>
        "native:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { compaction, provider.Id, provider.Type, provider.Model, provider.ConfigurationJson, accountScope, thread })));

    // A focused deterministic descriptor, not a generative ranking step or a
    // whole-ledger search query. Progress churn does not displace the operation.
    internal static string FocusQuery(GoalLedger? goals, string? operation)
    {
        if (goals is null) return SkillLookupTool.TaskQuery(operation ?? "");
        var selectedGoal = goals.Goals.FirstOrDefault(goal => goal.Id == goals.PrimaryGoalId)
            ?? goals.Goals.FirstOrDefault(goal => goal.State == "active");
        return SkillLookupTool.TaskQuery(string.Join("\n", new[]
        {
            selectedGoal?.Outcome, goals.Focus, operation
        }.Where(value => !string.IsNullOrWhiteSpace(value))));
    }

    private sealed record Boundary(SkillMode Mode, string CatalogVersion, long Epoch, bool Running,
        Guid? UserId, Guid? MessageId, Guid? ToolId, GoalLedger? Goals, string? Operation, string? Task, string? TaskHash, long? GoalRevision)
    {
        internal Guid? Anchor => ToolId ?? MessageId;
    }
    private async Task<Boundary> ReadBoundaryAsync(CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT settings.mode,COALESCE(catalog.version,'0:0'),scope.evidence_epoch,run.status='running',
                input.id,anchor.message_id,anchor.tool_id,latest.ledger::text,operation.description,input.task,input.hash,
                CASE WHEN latest.ledger IS NOT NULL THEN goals.semantic_revision ELSE NULL END
            FROM runs run JOIN execution_scopes scope ON scope.id=run.execution_scope_id
            JOIN conversations c ON c.id=run.conversation_id AND c.owner_user_id=run.owner_user_id
            LEFT JOIN user_skill_settings settings ON settings.owner_user_id=run.owner_user_id
            -- Sequence allocation is not commit order: MAX can hide a later
            -- commit to another row. Fingerprint the complete visible identity/
            -- revision set in this same snapshot, without locking the catalog or
            -- including use timestamps that would invalidate every selection.
            LEFT JOIN LATERAL (SELECT count(*)::text || ':' || COALESCE(encode(sha256(convert_to(
                    string_agg(id::text || ':' || catalog_revision::text, ',' ORDER BY id),'UTF8')),'hex'),'0') AS version
                FROM skills WHERE owner_user_id=run.owner_user_id AND status='active'
                    AND settings.mode='active') catalog ON TRUE
            LEFT JOIN goal_ledgers goals ON goals.scope_id=scope.id
            LEFT JOIN LATERAL (
                SELECT ledger FROM conversation_goal_ledger_updates WHERE execution_scope_id=scope.id
                  AND owner_user_id=@owner AND status='succeeded' AND evidence_version=scope.evidence_epoch
                  AND goals.accepted_epoch=scope.evidence_epoch AND goals.dirty_generation=goals.observed_generation
                  AND settings.mode='active' ORDER BY revision DESC LIMIT 1
            ) latest ON TRUE
            LEFT JOIN LATERAL (SELECT id,
                    CASE WHEN char_length(content)<=768 THEN content ELSE left(content,256) || E'\n' || right(content,511) END AS task,
                    encode(sha256(convert_to(content,'UTF8')),'hex') AS hash
                FROM messages WHERE run_id=run.id AND role='user' ORDER BY run_sequence DESC,id DESC LIMIT 1) input ON TRUE
            LEFT JOIN LATERAL (
                SELECT message_id,tool_id FROM (
                    SELECT id AS message_id,NULL::uuid AS tool_id,run_sequence,id FROM messages WHERE run_id=run.id AND role IN ('user','assistant')
                    UNION ALL SELECT NULL::uuid,id,run_sequence,id FROM tool_executions WHERE run_id=run.id AND completed_at IS NOT NULL
                ) work ORDER BY run_sequence DESC,id DESC LIMIT 1
            ) anchor ON TRUE
            LEFT JOIN LATERAL (SELECT left(provider_tool_name || E'\n' || COALESCE(command,''),384) AS description
                FROM tool_executions WHERE run_id=run.id AND completed_at IS NOT NULL AND provider_tool_name<>'skill_lookup'
                ORDER BY run_sequence DESC,id DESC LIMIT 1) operation ON TRUE
            WHERE run.id=@run AND run.owner_user_id=@owner AND c.agent_id=@agent
                AND scope.id=@scope AND scope.owner_user_id=@owner AND scope.kind<>'legacy_unknown';
            """, connection);
        command.Parameters.AddWithValue("run", claim.Id); command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("agent", agentId); command.Parameters.AddWithValue("scope", scopeId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Skill delivery scope is no longer available.");
        var result = new Boundary(SkillStore.ParseMode(reader.IsDBNull(0) ? null : reader.GetString(0)), reader.GetString(1),
            reader.GetInt64(2), reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetGuid(6),
            reader.IsDBNull(7) ? null : GoalLedgerContract.ParseStored(reader.GetString(7)),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetInt64(11));
        return result;
    }

    // An offer made only of attached skills depends on the placement alone (SubmitAsync).
    internal async Task<bool> IsCurrentAsync(CancellationToken token)
    {
        var (placement, selection) = await FreshnessAsync(token);
        return placement && (selection || outgoingDispatch.Length > 0 && outgoingDispatch.All(reference => attachedIds.Contains(reference.SkillId)));
    }

    // Placement: the run, its evidence epoch and the boundary are unchanged. Selection: so are the mode, the active
    // catalog, the task and the goal revision automatic selection used.
    private async Task<(bool Placement, bool Selection)> FreshnessAsync(CancellationToken token)
    {
        if (selectionBoundary is not { } snapshot) return (true, true);
        // A freshness read cannot replace the proposal's comparison baseline,
        // including when reading/disposal fails partway through the operation.
        var current = await ReadBoundaryAsync(token);
        return (current.Running && current.Epoch == snapshot.Epoch && current.Anchor == snapshot.Anchor,
            current.Mode == SkillMode.Active && current.CatalogVersion == snapshot.CatalogVersion && current.TaskHash == snapshot.TaskHash && current.GoalRevision == snapshot.GoalRevision);
    }

    internal List<HarnessMessage> RestoreInput(IReadOnlyList<HarnessMessage> messages, bool nativeInputOnly = false)
    {
        if (native && nativeInputOnly)
        {
            var result = messages.Where(message => message.Kind != HarnessMessageKind.SkillGuidance).ToList();
            result.AddRange(retained.Where(item => !nativeDeliveryUnknown && !submitted.Contains((item.Reference.SkillId, item.Reference.Revision)))
                .Select(item => HarnessMessage.SkillGuidance(Render(item.Skill), item.Reference, optional: true)));
            return result;
        }
        return Project(messages, retained, reference => !submitted.Contains((reference.SkillId, reference.Revision)));
    }

    // This is presence evidence for lookup deduplication, never model input.
    // A native request's old canonical bodies cannot prove what its opaque
    // compactor retained. Use acknowledged automatic bodies and explicit new
    // lookup receipts instead of handing those stale bodies to KnownPresent.
    internal IReadOnlyList<HarnessMessage> KnownInput(IReadOnlyList<HarnessMessage> messages) =>
        (native ? Enumerable.Empty<HarnessMessage>() : messages)
            .Concat(retained.Where(item => presentAutomatic.Contains((item.Reference.SkillId, item.Reference.Revision)))
                .Select(item => HarnessMessage.SkillGuidance(Render(item.Skill), item.Reference))).ToArray();

    internal void ObserveKnownContext(IReadOnlyList<HarnessMessage> messages)
    {
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Kind == HarnessMessageKind.Assistant)
                foreach (var call in message.ToolCalls) calls[call.CallId] = call.ToolName;
            if (message.Kind == HarnessMessageKind.ToolResult && message.ToolCallId is { } callId
                && calls.Remove(callId, out var name) && name == SkillLookupTool.Name && message.Content is { } content)
            {
                // A full historical body can be scanned again at many boundaries.
                // Re-reading that row after opaque compaction is not a new proof
                // of its presence. Only an actual new lookup response restores it.
                if (message.SourceMessageId is { } id)
                {
                    if (observedLookupSources.Contains(id)) continue;
                }
                else if (observedUnanchoredLookups.Contains(SkillContract.HashContent(content))) continue;
                if (observedLookupSources.Count + observedUnanchoredLookups.Count >= 4096)
                { knowledgeFull = true; continue; }
                ObserveLookup(content, message.SourceMessageId);
            }
        }
    }
    internal void ObserveLookup(string content, Guid? sourceId = null)
    {
        if (Encoding.UTF8.GetByteCount(content) > SkillLookupTool.MaximumResponseBytes) return;
        if (sourceId is { } source)
        {
            if (observedLookupSources.Contains(source) || observedLookupSources.Count + observedUnanchoredLookups.Count < 4096)
                observedLookupSources.Add(source);
            else knowledgeFull = true;
        }
        else
        {
            var hash = SkillContract.HashContent(content);
            if (observedUnanchoredLookups.Contains(hash) || observedLookupSources.Count + observedUnanchoredLookups.Count < 4096)
                observedUnanchoredLookups.Add(hash);
            else knowledgeFull = true;
        }
        try
        {
            using var parsed = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
            if (!parsed.RootElement.TryGetProperty("skills", out var skills) || skills.ValueKind != JsonValueKind.Array) return;
            foreach (var item in skills.EnumerateArray().Take(3))
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("delivery", out var delivery) || delivery.GetString() != "full"
                    || !item.TryGetProperty("id", out var id) || !id.TryGetGuid(out var skillId)
                    || !item.TryGetProperty("revision", out var rev) || !rev.TryGetInt32(out var revision) || revision < 1
                    || !item.TryGetProperty("contentHash", out var hash) || !item.TryGetProperty("body", out var body)
                    || body.ValueKind != JsonValueKind.String || hash.ValueKind != JsonValueKind.String) continue;
                var text = body.GetString()!;
                if (SkillContract.HashContent(text) != hash.GetString()) continue;
                var identity = new SkillRevisionIdentity(skillId, revision, hash.GetString()!);
                if (knownLookups.Contains(identity)) { confirmedLookups.Add(identity); continue; }
                // Retain bounded proof metadata only, not a second body archive.
                if (knownLookups.Count >= 4096) { knowledgeFull = true; return; }
                knownLookups.Add(identity);
                confirmedLookups.Add(identity);
                lookupSizes[identity] = Encoding.UTF8.GetByteCount(text);
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { }
    }

    internal async Task StartedAsync(string thread, CancellationToken token)
    {
        if (!native || string.IsNullOrWhiteSpace(thread)) return;
        if (threadId is not null && threadId != thread) throw new InvalidOperationException("Skill input crossed native thread identity.");
        threadId = thread;
        // Closed before acceptance, whose own transaction updates these rows and would wait on this one's locks.
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token))
        {
            await using var command = new NpgsqlCommand("""
                UPDATE skill_context_deliveries SET native_thread_id=@thread
                WHERE scope_id=@scope AND window_key=@window AND run_id=@run AND native_thread_id IS NULL;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("thread", thread); command.Parameters.AddWithValue("scope", scopeId);
            command.Parameters.AddWithValue("window", windowKey); command.Parameters.AddWithValue("run", claim.Id);
            await command.ExecuteNonQueryAsync(token);
        }
        await AcceptAsync(token);
    }

    internal async Task NativeCompactedAsync(CancellationToken token)
    {
        // Opaque compaction does not prove procedures disappeared. Suppress their
        // automatic redelivery; explicit lookup can return their full body again.
        nativeRetentionUnknown = true;
        presentAutomatic.Clear();
        outgoingDispatch = [];
        confirmedLookups.Clear();
        await MarkNativeUncertainAsync(token);
    }
    internal async Task UnknownAsync(CancellationToken token)
    {
        if (!native || dispatched.All(reference => confirmed.Contains((reference.SkillId, reference.Revision)))) return;
        nativeDeliveryUnknown = true;
        nativeRetentionUnknown = true;
        presentAutomatic.Clear();
        outgoingDispatch = [];
        dispatched = [];
        await MarkNativeUncertainAsync(token);
        await ReleaseAsync(token);
    }
    private async Task MarkNativeUncertainAsync(CancellationToken token)
    {
        if (!native) return;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("UPDATE skill_context_deliveries SET native_uncertain=true WHERE scope_id=@scope AND window_key=@window", connection);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        await command.ExecuteNonQueryAsync(token);
    }

    // BeforeSend can reject the *combined* goal/skill offer before any provider
    // write. Remove only this run's definitely unsent new audit rows, never an
    // already acknowledged or potentially transmitted procedure.
    internal async Task AbandonPreparedAsync(CancellationToken token)
    {
        var unused = proposedDispatch.Where(reference => !confirmed.Contains((reference.SkillId, reference.Revision))).ToArray();
        dispatched = [];
        outgoingDispatch = [];
        proposedDispatch = [];
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var command = new NpgsqlCommand("""
            DELETE FROM skill_context_deliveries WHERE scope_id=@scope AND window_key=@window
              AND run_id=@run AND status='submitted'
              AND (skill_id,revision) IN (SELECT * FROM unnest(@skills::uuid[],@revisions::integer[]));
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("skills", unused.Select(reference => reference.SkillId).ToArray());
        command.Parameters.AddWithValue("revisions", unused.Select(reference => reference.Revision).ToArray());
        await command.ExecuteNonQueryAsync(token);
        await ReleaseAsync(connection, transaction, token);
        await transaction.CommitAsync(token);
        dispatchProtected = false;
        foreach (var item in unused) submitted.Remove((item.SkillId, item.Revision));
    }
}
