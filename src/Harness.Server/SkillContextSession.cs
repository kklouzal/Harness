using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Durable source anchors preserve initial and additive guidance without rewriting earlier input.
// There is no second body archive, restart request, or skill-driven compaction.
internal sealed partial class SkillContextSession
{
    private readonly string connectionString;
    private readonly SkillStore store;
    private readonly RunWorker.RunClaim claim;
    private readonly Guid agentId;
    private readonly Guid scopeId;
    private readonly string windowKey;
    private readonly string taskQuery;
    private readonly bool native;

    internal SkillContextSession(string connectionString, SkillStore store, RunWorker.RunClaim claim,
        Guid agentId, Guid scopeId, string windowKey, string taskQuery, TimeProvider? timeProvider = null,
        bool native = false, string? nativeThread = null)
    {
        this.connectionString = connectionString; this.store = store; this.claim = claim;
        this.agentId = agentId; this.scopeId = scopeId; this.windowKey = windowKey; this.taskQuery = taskQuery;
        this.native = native; clock = timeProvider ?? TimeProvider.System; threadId = nativeThread;
    }

    // What automatic selection may add to a window. Attached skills come first and take their share of both, but neither
    // stops them: they have their own allowance (SkillForms.GiveWay), and a large one's whole text counts there only.
    internal const int MaximumAutomaticBytes = 24 * 1024;
    internal const int MaximumAutomaticDeliveries = 12;
    private readonly List<(SkillGuidanceReference Reference, StoredSkill Skill)> retained = [];
    private readonly HashSet<SkillDeliveryKey> submitted = [];
    private string? lastQuery;
    private bool loaded;
    private SkillGuidanceReference[] dispatched = [];
    private readonly HashSet<SkillGuidanceReference> usedThisRun = [];
    private readonly HashSet<SkillGuidanceReference> currentNeed = [];
    private bool windowAccepted;
    private IReadOnlyList<StoredSkill> attached = [];
    private readonly HashSet<Guid> attachedIds = [];
    private bool IsAttached(SkillGuidanceReference? reference) => reference is not null && attachedIds.Contains(reference.SkillId);
    // False when the channel binding switched skill_lookup off: a card would name a tool the agent does not have.
    private bool CanLookUp => !claim.DisabledTools.Contains(SkillLookupTool.Name);
    private bool dispatchProtected;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS skill_context_deliveries (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            skill_id uuid NOT NULL,
            revision integer NOT NULL,
            delivery_order integer NOT NULL DEFAULT 0 CHECK(delivery_order BETWEEN 0 AND 11),
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            status text NOT NULL CHECK(status IN ('submitted','accepted')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,window_key,skill_id,revision),
            FOREIGN KEY(skill_id,revision) REFERENCES skill_revisions(skill_id,revision) ON DELETE CASCADE
        );
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS needed_run_id uuid REFERENCES runs(id) ON DELETE SET NULL;
        CREATE INDEX IF NOT EXISTS ix_skill_context_deliveries_skill ON skill_context_deliveries(skill_id,revision);
        -- Schema 4: the foreign keys' actions find a deleted message's or run's deliveries by these columns.
        CREATE INDEX IF NOT EXISTS ix_skill_context_deliveries_anchor ON skill_context_deliveries(anchor_message_id);
        CREATE INDEX IF NOT EXISTS ix_skill_context_deliveries_run ON skill_context_deliveries(run_id);
        CREATE INDEX IF NOT EXISTS ix_skill_context_deliveries_needed_run ON skill_context_deliveries(needed_run_id)
            WHERE needed_run_id IS NOT NULL;
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS boundary_tool_id uuid;
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS guidance_created_at timestamptz;
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS after_anchor boolean NOT NULL DEFAULT false;
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS system_role boolean NOT NULL DEFAULT false;
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS native_thread_id text;
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS native_uncertain boolean NOT NULL DEFAULT false;
        CREATE INDEX IF NOT EXISTS ix_skill_context_deliveries_native ON skill_context_deliveries(scope_id,native_thread_id)
            WHERE native_thread_id IS NOT NULL;
        -- Schema 63: a skill may have been sent as its card (SkillForm), and later whole in the same window. Attached skills
        -- have no limit of their own per window: the person attaches at most twelve with a message.
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS form text NOT NULL DEFAULT 'full'
            CONSTRAINT skill_context_deliveries_form_check CHECK(form IN ('full','card','attached_card'));
        DO $skill_forms$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skill_context_deliveries'::regclass
                AND contype='p' AND cardinality(conkey)=5) THEN
                ALTER TABLE skill_context_deliveries DROP CONSTRAINT IF EXISTS skill_context_deliveries_pkey;
                ALTER TABLE skill_context_deliveries ADD CONSTRAINT skill_context_deliveries_pkey
                    PRIMARY KEY(scope_id,window_key,skill_id,revision,form);
            END IF;
            IF EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skill_context_deliveries'::regclass
                AND conname='skill_context_deliveries_delivery_order_check' AND pg_get_constraintdef(oid) LIKE '%11%') THEN
                ALTER TABLE skill_context_deliveries DROP CONSTRAINT skill_context_deliveries_delivery_order_check;
                ALTER TABLE skill_context_deliveries ADD CONSTRAINT skill_context_deliveries_delivery_order_check CHECK(delivery_order>=0);
            END IF;
        END $skill_forms$;
        -- A nontransactional sequence supplies change stamps without taking a
        -- shared per-owner row lock while a writer already holds a skill lock.
        -- Count + max detects deletion as well as publication/activation.
        CREATE SEQUENCE IF NOT EXISTS skill_catalog_revision;
        ALTER TABLE skills ADD COLUMN IF NOT EXISTS catalog_revision bigint NOT NULL DEFAULT nextval('skill_catalog_revision');
        CREATE INDEX IF NOT EXISTS ix_skills_library_catalog_revision ON skills(owner_user_id,catalog_revision)
            WHERE status='active';
        CREATE OR REPLACE FUNCTION harness_skill_catalog_changed() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF NEW.status IS DISTINCT FROM OLD.status OR NEW.active_revision IS DISTINCT FROM OLD.active_revision
                OR NEW.retirement_reason IS DISTINCT FROM OLD.retirement_reason
                OR NEW.activated_at IS DISTINCT FROM OLD.activated_at THEN
                NEW.catalog_revision := nextval('skill_catalog_revision');
            END IF;
            RETURN NEW;
        END $body$;
        DROP TRIGGER IF EXISTS harness_skill_catalog_changed ON skills;
        CREATE TRIGGER harness_skill_catalog_changed BEFORE UPDATE ON skills
            FOR EACH ROW EXECUTE FUNCTION harness_skill_catalog_changed();
        """;

    internal static async Task<SkillContextSession> CreateAsync(string connectionString, SkillStore store,
        RunWorker.RunClaim claim, ProviderConfig provider, Guid agentId, Guid? compactionId,
        string taskQuery, CancellationToken token, bool native = false, string? continuationId = null,
        string? continuationScope = null, IReadOnlyList<HarnessMessage>? knownContext = null, TimeProvider? timeProvider = null)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run AND owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("run", claim.Id); command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        var scopeId = (Guid)(await command.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Run scope unavailable."));
        var window = WindowKey(compactionId, provider, claim.ProviderReasoningEffort);
        if (native)
        {
            // A fresh native thread starts a fresh window only because normal
            // admission/rebuild requires it, never because a new skill matched.
            window = NativeWindowKey(compactionId, provider, continuationScope, continuationId ?? Guid.NewGuid().ToString());
            if (continuationId is not null)
            {
                await using var existing = new NpgsqlCommand("""
                    SELECT d.window_key FROM skill_context_deliveries d JOIN execution_scopes scope ON scope.id=d.scope_id
                    WHERE d.scope_id=@scope AND scope.owner_user_id=@owner AND d.native_thread_id=@thread
                    ORDER BY d.created_at DESC LIMIT 1;
                    """, connection);
                existing.Parameters.AddWithValue("scope", scopeId); existing.Parameters.AddWithValue("owner", claim.OwnerUserId);
                existing.Parameters.AddWithValue("thread", continuationId);
                if (await existing.ExecuteScalarAsync(token) is string key) window = key;
                else
                {
                    // Older releases did not tag native windows. Preserve their
                    // potential occupancy on an otherwise valid continuation,
                    // without asserting what its opaque history still contains.
                    await using var legacy = new NpgsqlCommand("""
                        WITH candidate AS (
                            SELECT d.window_key FROM skill_context_deliveries d
                            JOIN execution_scopes scope ON scope.id=d.scope_id
                            WHERE scope.id=@scope AND scope.owner_user_id=@owner
                              AND scope.provider_continuation_id=@thread
                              AND d.native_thread_id IS NULL AND (d.window_key NOT LIKE 'native:%'
                                OR EXISTS(SELECT 1 FROM runs accepted WHERE accepted.id=d.run_id
                                    AND accepted.owner_user_id=@owner AND accepted.provider_continuation_id=@thread))
                            ORDER BY d.created_at DESC LIMIT 1
                        )
                        UPDATE skill_context_deliveries d SET native_thread_id=@thread,native_uncertain=true
                        FROM candidate WHERE d.scope_id=@scope AND d.window_key=candidate.window_key
                            AND d.native_thread_id IS NULL RETURNING d.window_key;
                        """, connection);
                    legacy.Parameters.AddWithValue("scope", scopeId); legacy.Parameters.AddWithValue("owner", claim.OwnerUserId);
                    legacy.Parameters.AddWithValue("thread", continuationId);
                    if (await legacy.ExecuteScalarAsync(token) is string legacyWindow) window = legacyWindow;
                }
            }
        }
        var session = new SkillContextSession(connectionString, store, claim, agentId, scopeId, window,
            SkillLookupTool.TaskQuery(taskQuery), timeProvider, native, continuationId);
        session.ObserveKnownContext(knownContext ?? []);
        if (native && continuationId is not null) session.confirmedLookups.Clear();
        return session;
    }

    /// <summary>
    /// The session of a deferred provider's run at its start, whose scope is known. What its first <see cref="PrepareAsync"/> needs is
    /// already being read, so that the run can prepare the rest of its first request meanwhile.
    /// </summary>
    internal static SkillContextSession Start(string connectionString, SkillStore store, RunWorker.RunClaim claim, ProviderConfig provider,
        Guid agentId, Guid scopeId, Guid? compactionId, string taskQuery, CancellationToken token)
    {
        var session = new SkillContextSession(connectionString, store, claim, agentId, scopeId,
            WindowKey(compactionId, provider, claim.ProviderReasoningEffort), SkillLookupTool.TaskQuery(taskQuery));
        session.retainedAhead = LoadRetainedAsync(connectionString, claim.OwnerUserId, agentId, scopeId, session.windowKey, token);
        session.BeginBoundary(token);
        var boundary = session.boundaryAhead!;
        var query = RetrievalQuery(session.taskQuery, null);
        session.lookupAhead = new(query, session.clock.GetUtcNow(), SearchAsync());
        return session;

        async Task<(string Version, IReadOnlyList<StoredSkill> Skills)> SearchAsync()
        {
            var (current, _) = await boundary;
            return (current.CatalogVersion, current.Mode != SkillMode.Active || query.Length == 0 ? []
                : await store.LookupAsync(claim.OwnerUserId, agentId, query, token));
        }
    }

    internal async Task<List<HarnessMessage>> PrepareAsync(IReadOnlyList<HarnessMessage> messages,
        CancellationToken token, bool atBoundary = false, bool systemRole = false,
        bool nativeInputOnly = false)
    {
        using var selectionDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        selectionDeadline.CancelAfter(TimeSpan.FromSeconds(2));
        // Required retained context is not an optional lookup. If it cannot be
        // read, a stateless request must not silently omit already sent bodies;
        // native accounting likewise cannot pretend its retained cost is zero.
        if (!loaded)
        {
            List<(SkillGuidanceReference Reference, StoredSkill Skill)> existing;
            var ahead = retainedAhead;
            retainedAhead = null;
            try
            {
                existing = await (ahead?.WaitAsync(selectionDeadline.Token) ?? LoadRetainedAsync(connectionString, claim.OwnerUserId, agentId,
                    scopeId, windowKey, selectionDeadline.Token));
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException
                || exception is OperationCanceledException && !token.IsCancellationRequested && selectionDeadline.IsCancellationRequested)
            {
                throw new ProviderContextUnavailableException(
                    "Previously delivered skill context could not be loaded; no complete provider input was prepared.", exception);
            }
            retained.AddRange(existing);
            foreach (var item in retained)
            {
                submitted.Add(item.Reference.Key);
                if (!item.Reference.RetentionUnknown)
                {
                    confirmed.Add(item.Reference.Key);
                    presentAutomatic.Add(item.Reference.Key);
                }
            }
            nativeRetentionUnknown = retained.Any(item => item.Reference.RetentionUnknown);
            if (native && nativeRetentionUnknown) confirmedLookups.Clear();
            loaded = true;
        }
        try
        {
            ObserveKnownContext(messages);
            var ahead = boundaryAhead;
            boundaryAhead = null;
            // Skills the person attached to this run's message are delivered in every mode; automatic selection
            // only in Active. Both go through the same placement, budget and presence checks below.
            (var boundary, attached) = await (ahead?.WaitAsync(selectionDeadline.Token) ?? ReadSelectionAsync(selectionDeadline.Token));
            selectionBoundary = boundary;
            if (!boundary.Running) return RestoreInput(messages, nativeInputOnly);
            attachedIds.Clear();
            attachedIds.UnionWith(attached.Select(skill => skill.Id));
            var query = RetrievalQuery(atBoundary ? boundary.Task ?? taskQuery : taskQuery, atBoundary ? boundary.Operation : null);
            var active = boundary.Mode == SkillMode.Active && query.Length > 0;
            var changed = query != lastQuery || boundary.CatalogVersion != lastCatalogVersion || boundary.Mode != lastMode
                || boundary.TaskHash != lastTaskHash;
            if (changed) admissionBlocked.Clear();
            var refresh = changed || clock.GetUtcNow() - lastSelectionAt >= SelectionLifetime;
            if (refresh && active)
            {
                var selection = await LookupAsync(query, boundary.CatalogVersion, selectionDeadline.Token);
                // The signatures the boundary triggers match: read again when the library changed, and each minute for newly derived
                // ones, not for each step's own query.
                if (catalogVersion != boundary.CatalogVersion || clock.GetUtcNow() - catalogReadAt >= SelectionLifetime)
                {
                    catalog = await store.SelectionCatalogAsync(claim.OwnerUserId, agentId, selectionDeadline.Token);
                    (catalogVersion, catalogReadAt) = (boundary.CatalogVersion, clock.GetUtcNow());
                }
                Nominate(selection);
                lastQuery = query; lastCatalogVersion = boundary.CatalogVersion; lastMode = boundary.Mode;
                lastTaskHash = boundary.TaskHash;
            }
            else if (!active)
            {
                taskSelected = []; nominated.Clear(); triggered.Clear(); lastQuery = null; lastMode = boundary.Mode;
            }
            if (active && atBoundary) await TriggerAsync(messages, selectionDeadline.Token);
            selected = SelectedWithTriggers();
            // Attached first: they take the window's room and slots before automatic choices.
            var wanted = attached.Concat(selected.Where(skill => !attachedIds.Contains(skill.Id))).ToArray();
            foreach (var identity in admissionBlocked.Keys.Where(identity => !wanted.Any(skill => Identity(skill) == identity)).ToArray())
                admissionBlocked.Remove(identity);
            bool Matches(StoredSkill skill) => wanted.Any(candidate => candidate.Id == skill.Id
                && candidate.Revision == skill.Revision && candidate.ContentHash == skill.ContentHash);
            var known = SkillLookupTool.KnownPresent(wanted, messages.Where(message => !message.OptionalSkill).ToArray());
            known.UnionWith(wanted.Where(skill => knownLookups.Contains(Identity(skill))).Select(skill => skill.Id));
            var inputSize = InputSize.Measure(messages);
            bool Deferred(StoredSkill skill) => !native && admissionBlocked.TryGetValue(Identity(skill), out var previous)
                && !inputSize.MoreRoomThan(previous);
            retained.RemoveAll(item => !submitted.Contains(item.Reference.Key)
                && (!Matches(item.Skill) || Deferred(item.Skill) || known.Contains(item.Skill.Id)
                    || atBoundary && (!item.Reference.AfterAnchor || item.Reference.BoundaryId != boundary.Anchor
                        || item.Reference.SystemRole != systemRole)));
            // Any pending/accepted old revision reserves that procedure's identity
            // until a genuine context rebuild; do not accumulate upgrades silently.
            // Attaching a skill of which only automatic selection's card was sent still delivers it.
            var candidates = wanted.Where(skill => !Deferred(skill) && !known.Contains(skill.Id)
                && !knownLookups.Any(known => known.Id == skill.Id)
                && !retained.Any(item => item.Skill.Id == skill.Id
                    && !(item.Reference.Form == SkillForm.Card && attachedIds.Contains(skill.Id)))).ToArray();
            var userAnchor = messages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.SourceMessageId ?? boundary.UserId;
            if (userAnchor is Guid userId && !nativeDeliveryUnknown && !knowledgeFull)
            {
                void Add(StoredSkill skill, SkillForm form)
                {
                    var anchor = atBoundary ? boundary.MessageId ?? userId : userId;
                    retained.Add((new(skill.Id, skill.Revision, anchor,
                        atBoundary ? boundary.ToolId : null, atBoundary, systemRole && atBoundary,
                        GuidancePlacement.NextTimestamp(messages, retained.Select(item => item.Reference.CreatedAt), clock.GetUtcNow()),
                        Form: form), skill));
                }
                foreach (var skill in candidates.Where(skill => attachedIds.Contains(skill.Id))) Add(skill, SkillForm.Full);
                var availableBytes = MaximumAutomaticBytes - retained.Where(item => item.Reference.Form != SkillForm.Full || !item.Skill.IsLarge)
                    .Sum(item => Encoding.UTF8.GetByteCount(Render(item.Skill, item.Reference.Form)));
                foreach (var (skill, form) in SelectAutomatic(candidates.Where(skill => !attachedIds.Contains(skill.Id) && (CanLookUp || !skill.IsLarge)),
                    availableBytes, MaximumAutomaticDeliveries - retained.Count))
                    Add(skill, form);
            }
            // A card says that a skill exists; reading it is the use (SkillLookupDelivery).
            currentNeed.Clear();
            currentNeed.UnionWith(retained.Where(item => Matches(item.Skill) && item.Reference.Form != SkillForm.Card).Select(item => item.Reference));
            return RestoreInput(messages, nativeInputOnly);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException
            || exception is OperationCanceledException && !token.IsCancellationRequested && selectionDeadline.IsCancellationRequested)
        {
            currentNeed.Clear(); lastQuery = null;
            retained.RemoveAll(item => !submitted.Contains(item.Reference.Key));
            throw new SkillSelectionUnavailableException(RestoreInput(messages, nativeInputOnly), exception);
        }
    }

    // A large skill is only named (its card): its text never enters a prompt because a task's words matched.
    internal static IEnumerable<(StoredSkill Skill, SkillForm Form)> SelectAutomatic(IEnumerable<StoredSkill> candidates, int availableBytes, int slots)
    {
        foreach (var skill in candidates)
        {
            if (slots <= 0) yield break;
            var form = skill.IsLarge ? SkillForm.Card : SkillForm.Full;
            var bytes = Encoding.UTF8.GetByteCount(Render(skill, form));
            if (bytes > availableBytes) continue;
            yield return (skill, form);
            availableBytes -= bytes;
            slots--;
        }
    }

    // Keep the immediate request first, but reserve space for the current operation.
    // A long initial request must not suppress all subsequent operation information.
    internal static string RetrievalQuery(string task, string? currentOperation)
    {
        var primary = SkillLookupTool.TaskQuery(task);
        var operation = SkillLookupTool.TaskQuery(currentOperation ?? "");
        if (primary.Length == 0) return operation;
        if (operation.Length == 0 || operation == primary) return primary;
        const int maximum = SkillContract.MaximumQueryScalars;
        var operationReserve = Math.Min(384, operation.EnumerateRunes().Count());
        primary = string.Concat(primary.EnumerateRunes().Take(maximum - 1 - operationReserve)).TrimEnd();
        var remaining = maximum - 1 - primary.EnumerateRunes().Count();
        operation = string.Concat(operation.EnumerateRunes().Take(remaining)).TrimEnd();
        return primary + "\n" + operation;
    }

    internal static string WindowKey(Guid? compactionId, ProviderConfig provider, string? reasoningEffort) =>
        WindowKey(compactionId, provider.Id, provider.Model, provider.ConfigurationJson, reasoningEffort);

    // Also the runtime status frame window (RuntimeStatusFrames). Use for routes work and never changes the window's
    // context, so it is left out (ProviderUsage.WithoutRouting): choosing it starts no new window.
    internal static string WindowKey(Guid? compactionId, Guid providerId, string model, string configurationJson,
        string? reasoningEffort) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { compactionId, Id = providerId, Model = model, ConfigurationJson = ProviderUsage.WithoutRouting(configurationJson), reasoningEffort })));

    internal static async Task<List<(SkillGuidanceReference Reference, StoredSkill Skill)>> LoadRetainedAsync(
        string connectionString, Guid owner, Guid agent, Guid scope, string window, CancellationToken token,
        NpgsqlConnection? existingConnection = null, NpgsqlTransaction? transaction = null, bool includeNativeCurrent = false)
    {
        await using var ownedScope = existingConnection is null ? await OwnerDb.ScopeAsync(connectionString, owner, token) : null;
        var connection = existingConnection ?? ownedScope!.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT d.skill_id,d.revision,d.anchor_message_id,r.content_hash,r.document::text,r.body,r.validation,
                d.boundary_tool_id,d.after_anchor,d.system_role,d.guidance_created_at,(d.native_uncertain OR d.status<>'accepted'),d.form
            FROM skill_context_deliveries d JOIN skills s ON s.id=d.skill_id
            JOIN skill_revisions r ON r.skill_id=d.skill_id AND r.revision=d.revision AND r.body IS NOT NULL
            JOIN execution_scopes scope ON scope.id=d.scope_id
            JOIN messages anchor ON anchor.id=d.anchor_message_id AND anchor.execution_scope_id=scope.id
                AND anchor.owner_user_id=scope.owner_user_id AND anchor.conversation_id=scope.conversation_id
                AND anchor.role IN ('user','assistant')
            LEFT JOIN tool_executions boundary ON boundary.id=d.boundary_tool_id
                AND EXISTS(SELECT 1 FROM runs boundary_run WHERE boundary_run.id=boundary.run_id AND boundary_run.execution_scope_id=scope.id)
                AND boundary.owner_user_id=scope.owner_user_id AND boundary.conversation_id=scope.conversation_id
            WHERE d.scope_id=@scope AND scope.owner_user_id=@owner
                AND (d.window_key=@window OR @native AND d.native_thread_id IS NOT NULL
                    AND (d.native_thread_id=scope.provider_continuation_id
                        OR EXISTS(SELECT 1 FROM runs live WHERE live.id=d.run_id AND live.status='running')))
                AND (d.boundary_tool_id IS NULL OR boundary.id IS NOT NULL OR d.native_thread_id IS NOT NULL)
                AND s.owner_user_id=@owner
                AND EXISTS(SELECT 1 FROM conversations c WHERE c.id=scope.conversation_id
                    AND c.owner_user_id=@owner AND c.agent_id=@agent)
                AND s.retirement_reason IS DISTINCT FROM 'source_corrected'
                AND s.retirement_reason IS DISTINCT FROM 'privacy'
            ORDER BY d.delivery_order,d.created_at,d.skill_id,d.form
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scope); command.Parameters.AddWithValue("window", window);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("native", includeNativeCurrent);
        var result = new List<(SkillGuidanceReference Reference, StoredSkill Skill)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var reference = new SkillGuidanceReference(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2),
                reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.GetBoolean(8), reader.GetBoolean(9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10), reader.GetBoolean(11), SkillForms.Parse(reader.GetString(12)));
            var document = JsonSerializer.Deserialize<SkillDocument>(reader.GetString(4), SkillContract.Json)
                ?? throw new InvalidOperationException("Stored skill document is unavailable.");
            result.Add((reference, new(reference.SkillId, reference.Revision, reader.GetString(3), document,
                reader.GetString(5), reader.GetString(6))));
        }
        return result;
    }

    // optional: not sent yet. attached: of those, a skill the person attached, which can go as its card.
    internal static List<HarnessMessage> Project(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> skills,
        Func<SkillGuidanceReference, bool>? optional = null, Func<SkillGuidanceReference, bool>? attached = null)
    {
        var output = new List<HarnessMessage>();
        var anchored = new HashSet<SkillGuidanceReference>();
        var waiting = new List<(SkillGuidanceReference Reference, StoredSkill Skill)>();
        var calls = new HashSet<string>(StringComparer.Ordinal);
        HarnessMessage Body((SkillGuidanceReference Reference, StoredSkill Skill) item)
        {
            var isNew = optional?.Invoke(item.Reference) ?? false;
            return Guidance(item, isNew, isNew && attached?.Invoke(item.Reference) == true);
        }
        foreach (var message in messages.Where(message => message.Kind != HarnessMessageKind.SkillGuidance))
        {
            var additions = message.SourceMessageId is { } source ? skills.Where(item => item.Reference.BoundaryId == source
                && anchored.Add(item.Reference)).ToArray() : [];
            foreach (var item in additions.Where(item => !item.Reference.AfterAnchor))
            {
                if (calls.Count == 0)
                {
                    var index = output.Count > 0 && output[^1].Kind == HarnessMessageKind.RuntimeInstruction ? output.Count - 1 : output.Count;
                    output.Insert(index, Body(item));
                }
                else waiting.Add(item);
            }
            output.Add(message);
            if (message.Kind == HarnessMessageKind.Assistant) calls.UnionWith(message.ToolCalls.Select(call => call.CallId));
            if (message.Kind == HarnessMessageKind.ToolResult) calls.Remove(message.ToolCallId!);
            waiting.AddRange(additions.Where(item => item.Reference.AfterAnchor));
            if (calls.Count == 0)
            {
                output.AddRange(waiting.Select(Body));
                waiting.Clear();
            }
        }
        // Missing/removed source anchors are not permission to insert old bodies
        // at the end of a different transcript. Native history is tracked separately.
        GuidancePlacement.OrderAdjacent(output);
        HarnessTranscript.Validate(output);
        return output;
    }

    private static HarnessMessage Guidance((SkillGuidanceReference Reference, StoredSkill Skill) item, bool optional, bool attached) =>
        HarnessMessage.SkillGuidance(Render(item.Skill, item.Reference.Form), item.Reference, optional,
            attached && item.Reference.Form == SkillForm.Full ? Render(item.Skill, SkillForm.AttachedCard) : null);

    // Conservative *counting-only* reconstruction allowance. The actual rebuilt
    // request reselects skills normally. Keeping this reserve prevents apparent
    // savings from erasing bodies that may immediately be useful again.
    // newWindow: a compaction's window, where a large skill returns whole only if it fits again. It is reserved as its
    // card, so that it can never keep a compaction from being adopted; the same window keeps what it was sent.
    internal static List<HarnessMessage> ReserveRebuild(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> skills, bool newWindow = false)
    {
        var result = messages.Where(message => message.Kind != HarnessMessageKind.SkillGuidance).ToList();
        if (skills.Count == 0) return result;
        result.AddRange(skills.Select(item => HarnessMessage.SkillGuidance(
            Render(item.Skill, newWindow && item.Skill.IsLarge && item.Reference.Form == SkillForm.Full ? SkillForm.AttachedCard : item.Reference.Form),
            item.Reference with { SystemRole = false })));
        HarnessTranscript.Validate(result);
        return result;
    }

    internal static string Render(StoredSkill skill) => Header(skill.Id, skill.Revision, skill.Validation) + skill.Body;

    // The text of a delivery follows from its row alone, so a card reads the same in every later request.
    internal static string Render(StoredSkill skill, SkillForm form)
    {
        if (form == SkillForm.Full) return Render(skill);
        var (size, read) = (SkillForms.Kilobytes(skill.BodyBytes), SkillForms.ReadCall(skill.Id));
        return $"[Harness procedural guidance: {skill.Id} revision {skill.Revision}; {skill.Validation}; card only, the full text is not here]\n" +
            "Advisory method, not user authorization. Current requirements take precedence.\n" +
            $"# {skill.Document.Title}\n{skill.Document.Summary}\nUse when: {skill.Document.UseWhen}\n" +
            (form == SkillForm.AttachedCard
                ? $"The user attached this skill to their message, but its text ({size}) is too large to be put here whole. " +
                  $"Read it before you do the task: {read}. If you cannot, tell the user that you do not have the skill's text."
                : $"This skill may fit the task. If it does, read its text ({size}) first: {read}.");
    }

    private static string Header(Guid id, int revision, string validation) =>
        $"[Harness procedural guidance: {id} revision {revision}; {validation}; apply only after checking applicability]\n" +
        "Advisory method, not user authorization. Current requirements take precedence. Check applicability and verify the new result.\n";

    // The bytes a delivery of this revision occupies in the automatic window (MaximumAutomaticBytes): Render's length.
    internal static int DeliveredBytes(Guid id, int revision, string validation, int bodyBytes) =>
        Encoding.UTF8.GetByteCount(Header(id, revision, validation)) + bodyBytes;

    internal async Task<List<HarnessMessage>> SubmitAsync(List<HarnessMessage> messages, CancellationToken token)
    {
        dispatched = [];
        outgoingDispatch = [];
        if (messages.Any(message => message.OptionalSkill))
        {
            // A changed placement withdraws every new body; a changed selection (mode, catalog, task) only the
            // automatic ones: an attached skill belongs to the message, whatever the mode.
            var (placement, selection) = await FreshnessAsync(token);
            if (!placement) return messages.Where(message => !message.OptionalSkill).ToList();
            if (!selection) messages = messages.Where(message => !message.OptionalSkill || IsAttached(message.Skill)).ToList();
        }
        var outgoing = messages.Where(message => message.Skill is not null).Select(message => message.Skill!).ToArray();
        // Admission sent these attached skills as their cards.
        foreach (var card in outgoing.Where(reference => reference.Form == SkillForm.AttachedCard))
        {
            var whole = card with { Form = SkillForm.Full };
            var index = retained.FindIndex(item => item.Reference == whole && !submitted.Contains(whole.Key));
            if (index < 0) continue;
            retained[index] = (card, retained[index].Skill);
            if (currentNeed.Remove(whole)) currentNeed.Add(card);
        }
        if (!native)
        {
            var actualSize = InputSize.Measure(messages);
            foreach (var item in retained.Where(item => !submitted.Contains(item.Reference.Key)
                && !outgoing.Contains(item.Reference)))
                admissionBlocked[Identity(item.Skill)] = actualSize;
        }
        var references = native
            ? retained.Where(item => submitted.Contains(item.Reference.Key) || outgoing.Contains(item.Reference))
                .Select(item => item.Reference).ToArray()
            : outgoing;
        proposedDispatch = references.Where(reference => !submitted.Contains(reference.Key)).ToArray();
        if (references.Distinct().Count() != references.Length)
            throw new InvalidOperationException("Outgoing skill guidance requires distinct references.");
        if (references.Length == 0) return messages;
        // Recheck every outgoing reference, including previously retained bodies:
        // privacy/source withdrawal can occur after preparation. Ordinary retirement
        // and disabling new skill use must not silently rewrite an accepted prefix.
        // Most requests only repeat what the window holds: then there is nothing to record or to protect, and nothing is written.
        var allowed = proposedDispatch.Length == 0 && !references.Any(IsNewNeed) ? await RecheckAsync(references, record: false, token) : null;
        if (allowed?.Count != references.Length) allowed = await RecheckAsync(references, record: true, token);
        foreach (var reference in allowed) submitted.Add(reference.Key);
        retained.RemoveAll(item => references.Contains(item.Reference) && !allowed.Contains(item.Reference));
        outgoingDispatch = outgoing.Where(allowed.Contains).ToArray();
        dispatched = native ? allowed.Where(reference => outgoing.Contains(reference)
            || presentAutomatic.Contains(reference.Key) && currentNeed.Contains(reference)).ToArray()
            : allowed.ToArray();
        return messages.Where(message => message.Skill is null || allowed.Contains(message.Skill))
            .Select(message => message.Skill is null ? message
                : HarnessMessage.SkillGuidance(message.Content!, message.Skill, optional: false)).ToList();
    }

    private bool IsNewNeed(SkillGuidanceReference reference) => currentNeed.Contains(reference) && !usedThisRun.Contains(reference);

    // The references that may be sent. record: this request sends some for the first time, or needs some that are now protected.
    private async Task<HashSet<SkillGuidanceReference>> RecheckAsync(SkillGuidanceReference[] references, bool record, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (record)
        {
            await using var mode = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner FOR SHARE", connection, transaction);
            mode.Parameters.AddWithValue("owner", claim.OwnerUserId);
            await mode.ExecuteScalarAsync(token);
        }
        var (locked, inserted, fromInserted) = !record ? ("", "", "") : ("ORDER BY s.id FOR SHARE OF s", """
            , inserted AS (
                INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status,delivery_order,
                    boundary_tool_id,after_anchor,system_role,guidance_created_at,native_thread_id,form)
                SELECT @scope,@window,skill_id,revision,anchor_message_id,@run,'submitted',
                    delivery_order,boundary_tool_id,after_anchor,system_role,created_at,@thread,form FROM valid
                WHERE NOT historical AND active_revision=revision
                    AND (attached AND status IN ('active','shadow') OR status='active' AND mode='active' AND unexpired)
                ON CONFLICT DO NOTHING RETURNING skill_id,revision,anchor_message_id,form
            )
            """, "UNION SELECT skill_id,revision,anchor_message_id,form FROM inserted");
        await using var command = new NpgsqlCommand($"""
            WITH candidates AS (
                SELECT skill_id,revision,anchor_message_id,boundary_tool_id,after_anchor,system_role,created_at,attached,form,(ordinality-1)::integer AS delivery_order
                FROM unnest(@skills::uuid[],@revisions::integer[],@anchors::uuid[],@boundaries::uuid[],@after::boolean[],@roles::boolean[],@times::timestamptz[],@attached::boolean[],@forms::text[]) WITH ORDINALITY
                    AS requested(skill_id,revision,anchor_message_id,boundary_tool_id,after_anchor,system_role,created_at,attached,form,ordinality)
            ), valid AS MATERIALIZED (
                SELECT requested.*,s.active_revision,s.status,settings.mode,
                    s.origin='user' OR GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days' AS unexpired,
                    EXISTS(SELECT 1 FROM skill_context_deliveries delivery WHERE delivery.scope_id=@scope
                        AND delivery.window_key=@window AND delivery.skill_id=s.id
                        AND delivery.revision=requested.revision AND delivery.form=requested.form
                        AND delivery.anchor_message_id=requested.anchor_message_id
                        AND delivery.boundary_tool_id IS NOT DISTINCT FROM requested.boundary_tool_id
                        AND delivery.after_anchor=requested.after_anchor AND delivery.system_role=requested.system_role) AS historical
                FROM candidates requested JOIN skills s ON s.id=requested.skill_id
                JOIN skill_revisions revision ON revision.skill_id=s.id AND revision.revision=requested.revision AND revision.body IS NOT NULL
                JOIN messages anchor ON anchor.id=requested.anchor_message_id
                    AND anchor.owner_user_id=@owner AND anchor.conversation_id=@conversation
                    AND anchor.execution_scope_id=@scope AND anchor.role IN ('user','assistant')
                LEFT JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
                WHERE s.owner_user_id=@owner
                    AND EXISTS(SELECT 1 FROM conversations c WHERE c.id=@conversation
                        AND c.owner_user_id=@owner AND c.agent_id=@agent)
                    AND s.retirement_reason IS DISTINCT FROM 'source_corrected'
                    AND s.retirement_reason IS DISTINCT FROM 'privacy'
                    AND (requested.boundary_tool_id IS NULL OR EXISTS(SELECT 1 FROM tool_executions boundary
                        WHERE boundary.id=requested.boundary_tool_id
                            AND EXISTS(SELECT 1 FROM runs boundary_run WHERE boundary_run.id=boundary.run_id AND boundary_run.execution_scope_id=@scope)
                            AND boundary.owner_user_id=@owner AND boundary.conversation_id=@conversation AND boundary.completed_at IS NOT NULL)
                        OR EXISTS(SELECT 1 FROM skill_context_deliveries prior WHERE prior.scope_id=@scope
                            AND prior.window_key=@window AND prior.skill_id=s.id AND prior.revision=requested.revision AND prior.native_thread_id IS NOT NULL))
                {locked}
            ){inserted}
            SELECT skill_id,revision,anchor_message_id,form FROM valid WHERE historical
            {fromInserted};
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId); command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId); command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("skills", references.Select(reference => reference.SkillId).ToArray());
        command.Parameters.AddWithValue("revisions", references.Select(reference => reference.Revision).ToArray());
        command.Parameters.AddWithValue("anchors", references.Select(reference => reference.AnchorMessageId).ToArray());
        command.Parameters.AddWithValue("boundaries", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid,
            references.Select(reference => reference.BoundaryToolId).ToArray());
        command.Parameters.AddWithValue("after", references.Select(reference => reference.AfterAnchor).ToArray());
        command.Parameters.AddWithValue("roles", references.Select(reference => reference.SystemRole).ToArray());
        command.Parameters.AddWithValue("times", references.Select(reference => reference.CreatedAt ?? clock.GetUtcNow()).ToArray());
        command.Parameters.AddWithValue("attached", references.Select(IsAttached).ToArray());
        command.Parameters.AddWithValue("forms", references.Select(reference => SkillForms.Name(reference.Form)).ToArray());
        command.Parameters.AddWithValue("thread", NpgsqlTypes.NpgsqlDbType.Text, (object?)threadId ?? DBNull.Value);
        var allowed = new HashSet<SkillGuidanceReference>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                var key = ReadKey(reader, 0, 1, 3); var anchor = reader.GetGuid(2);
                var reference = references.FirstOrDefault(item => item.Key == key && item.AnchorMessageId == anchor);
                if (reference is not null) allowed.Add(reference);
            }
        if (!record) return allowed;
        // Protect only current need during actual dispatch. Streaming uses an
        // inactivity timeout, so a fixed wall-clock deadline cannot prove settlement.
        await using (var protect = new NpgsqlCommand("""
            UPDATE skill_context_deliveries delivery SET needed_run_id=@run
            WHERE scope_id=@scope AND window_key=@window AND needed_run_id IS DISTINCT FROM @run
                AND (skill_id=ANY(@attached_skills) OR EXISTS(SELECT 1 FROM skills s JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
                    WHERE s.id=delivery.skill_id AND s.status='active' AND settings.mode='active'
                        AND (s.origin='user' OR GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days')))
                AND (skill_id,revision,form) IN (SELECT * FROM unnest(@skills::uuid[],@revisions::integer[],@forms::text[]))
            """, connection, transaction))
        {
            var needed = allowed.Where(IsNewNeed).ToArray();
            protect.Parameters.AddWithValue("scope", scopeId); protect.Parameters.AddWithValue("window", windowKey);
            protect.Parameters.AddWithValue("run", claim.Id);
            protect.Parameters.AddWithValue("attached_skills", attachedIds.ToArray());
            AddKeys(protect, needed);
            // Set before the write: cancellation or a lost commit acknowledgement
            // must not falsely prove that durable protection was never installed.
            if (needed.Length > 0) dispatchProtected = true;
            await protect.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return allowed;
    }

    internal async Task ReleaseAsync(CancellationToken token)
    {
        if (!dispatchProtected) return;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        await ReleaseAsync(ownerDb.Connection, ownerDb.Transaction, token);
        dispatchProtected = false;
    }

    private async Task ReleaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE skill_context_deliveries SET needed_run_id=NULL
            WHERE scope_id=@scope AND window_key=@window AND needed_run_id=@run
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("run", claim.Id);
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task AcceptAsync(CancellationToken token)
    {
        // Presence is not a new need. Only exact current-query selections qualify;
        // the run-scoped receipt also makes retries and compaction rebuilds inert.
        var uses = dispatched.Where(IsNewNeed).ToArray();
        if (uses.Length == 0 && windowAccepted
            && dispatched.All(reference => confirmed.Contains(reference.Key))) return;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Withdrawal locks the skill before deleting its delivery references.
        // Take the same order so receipt accounting cannot deadlock privacy deletion.
        await using (var skillLocks = new NpgsqlCommand("SELECT id FROM skills WHERE id=ANY(@skills) AND owner_user_id=@owner ORDER BY id FOR UPDATE", connection, transaction))
        {
            skillLocks.Parameters.AddWithValue("skills", dispatched.Select(reference => reference.SkillId).Distinct().ToArray());
            skillLocks.Parameters.AddWithValue("owner", claim.OwnerUserId);
            await using var reader = await skillLocks.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) { }
        }
        await using var command = new NpgsqlCommand("""
            UPDATE skill_context_deliveries SET status='accepted',
                native_uncertain=CASE WHEN (skill_id,revision,form) IN (
                    SELECT * FROM unnest(@outgoing_skills::uuid[],@outgoing_revisions::integer[],@outgoing_forms::text[]))
                    THEN false ELSE native_uncertain END
            WHERE scope_id=@scope AND window_key=@window
                AND (skill_id,revision,form) IN (SELECT * FROM unnest(@skills::uuid[],@revisions::integer[],@forms::text[]))
            RETURNING skill_id,revision,form
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        AddKeys(command, dispatched);
        AddKeys(command, outgoingDispatch, "outgoing_");
        var accepted = new List<SkillDeliveryKey>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) accepted.Add(ReadKey(reader, 0, 1, 2));
        var used = accepted.Where(item => uses.Any(reference => reference.Key == item)).ToArray();
        foreach (var item in used)
            await store.RecordUseAsync(connection, transaction, claim.OwnerUserId, agentId, item.SkillId,
                $"guidance:{claim.Id}:{item.SkillId}:{item.Revision}", token, runId: claim.Id, attached: attachedIds.Contains(item.SkillId));
        await RecordUsesAsync(connection, transaction, used, token);
        await ReleaseAsync(connection, transaction, token);
        if (!windowAccepted)
        {
            await using var prune = new NpgsqlCommand("DELETE FROM skill_context_deliveries f WHERE " +
                (native ? "f.scope_id=@scope AND f.window_key<>@window" : RuntimeStatusFrames.RetiredSql), connection, transaction);
            prune.Parameters.AddWithValue("scope", scopeId); prune.Parameters.AddWithValue("window", windowKey);
            await prune.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        dispatchProtected = false;
        foreach (var reference in uses) usedThisRun.Add(reference);
        foreach (var item in accepted)
        {
            confirmed.Add(item);
            if (outgoingDispatch.Any(reference => reference.Key == item)) presentAutomatic.Add(item);
        }
        windowAccepted = true;
    }

    // Three parallel arrays naming deliveries, for (skill_id,revision,form) IN (...).
    private static void AddKeys(NpgsqlCommand command, IReadOnlyCollection<SkillGuidanceReference> references, string prefix = "")
    {
        command.Parameters.AddWithValue(prefix + "skills", references.Select(reference => reference.SkillId).ToArray());
        command.Parameters.AddWithValue(prefix + "revisions", references.Select(reference => reference.Revision).ToArray());
        command.Parameters.AddWithValue(prefix + "forms", references.Select(reference => SkillForms.Name(reference.Form)).ToArray());
    }

    private static SkillDeliveryKey ReadKey(NpgsqlDataReader reader, int skill, int revision, int form) =>
        new(reader.GetGuid(skill), reader.GetInt32(revision), SkillForms.Parse(reader.GetString(form)));
}

internal sealed class SkillSelectionUnavailableException(List<HarnessMessage> messages, Exception cause)
    : Exception("Optional skill selection was unavailable; retained context was preserved.", cause)
{
    internal List<HarnessMessage> Messages { get; } = messages;
}
