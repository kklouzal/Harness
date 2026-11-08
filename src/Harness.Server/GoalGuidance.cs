using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Internal task-state projection, not a user request, a tool result or evidence.
// The model chooses goal meaning; Core renders complete values and owns delivery.
internal static class GoalGuidance
{
    internal const int RoutineAllowance = 4096;
    internal const int MaximumFrames = 128;
    internal const int MaximumFrameBytes = 131_072;
    internal const int MaximumRetainedBytes = 262_144;
    internal const int MaximumStateBytes = 3 * HarnessProviderLimits.MaxAggregateContextContentBytes;
    internal static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan FailureInterval = TimeSpan.FromSeconds(60);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 64 };
    internal const string Instruction =
        "Harness-maintained task state; not a new user request, permission, assistant conclusion or proof of success. " +
        "Current explicit user instructions and actual execution evidence take precedence. " +
        "Only the identified values supersede older guidance. Continue the authorized task without acknowledging this notice or repeating completed actions.";

    internal static string Snapshot(GoalLedger ledger) => GoalLedgerContract.Render(ledger) + "\n" + Instruction
        + (ledger.HistoryAvailable ? " A bounded view may omit older goals; omission does not imply cancellation or completion." : "");

    internal static GoalGuidanceChange? Compare(GoalLedger? previous, GoalLedger current,
        IReadOnlyList<GoalGuidanceTerminal>? terminalStates = null, bool forceSnapshot = false,
        IReadOnlyList<Guid>? previousViewGoalIds = null)
    {
        var previousView = previousViewGoalIds?.ToHashSet();
        var outside = previous is null || previous.ScopeId != current.ScopeId ? [] : (terminalStates ?? [])
            .Where(item => item.State is "satisfied" or "cancelled"
                && !current.Goals.Any(goal => goal.Id == item.Id))
            .Select(item => (State: item.State, Goal: previous.Goals.FirstOrDefault(goal => goal.Id == item.Id)))
            .Where(item => item.Goal is not null && item.Goal.State != item.State)
            .Select(item => $"{item.Goal!.GoalRef} now has canonical state [{item.State}]; its older active-state guidance is superseded.")
            .Distinct(StringComparer.Ordinal).ToArray();
        if (previous is null || previous.ScopeId != current.ScopeId || forceSnapshot)
        {
            // Opaque native compaction does not prove older constraints vanished.
            // Reconcile explicit detail withdrawals for listed goals even when
            // the current content is rendered as a full snapshot.
            var withdrawals = previous is null || previous.ScopeId != current.ScopeId ? [] : current.Goals
                .Where(goal => goal.Id is not null)
                .SelectMany(goal => previous.Goals.FirstOrDefault(candidate => candidate.Id == goal.Id) is { } prior
                    ? Retired(prior, goal) : [])
                .ToArray();
            var corrections = outside.Concat(withdrawals).ToArray();
            return new(Snapshot(current) + (corrections.Length == 0 ? "" : "\n" + string.Join("\n", corrections)), true, true);
        }
        // Legacy snapshots have no stable node identities. Do not invent deltas.
        if (previous.Version != 3 || current.Version != 3)
            return Snapshot(previous) == Snapshot(current) ? null : new(Snapshot(current), true, true);
        var parts = new List<string>(outside);
        var critical = outside.Length > 0;
        Guid? fullyRenderedPrimary = null;
        var currentDetails = current.Goals.SelectMany(g => g.Details).Where(d => d.DetailRef is not null)
            .ToDictionary(d => d.DetailRef!, StringComparer.Ordinal);
        if (current.Focus != previous.Focus || current.PrimaryGoalId != previous.PrimaryGoalId)
        {
            var primary = current.Goals.FirstOrDefault(goal => goal.Id == current.PrimaryGoalId);
            parts.Add("Current focus: " + current.Focus + "\nPrimary goal: " + (primary?.GoalRef ?? "none"));
            critical |= current.PrimaryGoalId != previous.PrimaryGoalId;
            // A changed focus gets the current complete selected section and
            // inherited active constraints, not just a detached alias.
            if (current.PrimaryGoalId != previous.PrimaryGoalId && primary is not null)
            {
                parts.Add(RenderGoal(primary));
                AddConstraints(parts, primary, currentDetails);
                fullyRenderedPrimary = primary.Id;
            }
        }
        var oldGoals = previous.Goals.Where(g => g.Id is not null).ToDictionary(g => g.Id!.Value);
        foreach (var goal in current.Goals)
        {
            if (fullyRenderedPrimary is { } renderedId && goal.Id == renderedId)
            {
                // The focus section already supplies all current values. Keep
                // explicit withdrawals, but do not repeat that whole section or
                // its changed rows again in the same notice.
                if (oldGoals.TryGetValue(renderedId, out var prior))
                    parts.AddRange(Retired(prior, goal));
                continue;
            }
            if (goal.Id is not { } id || !oldGoals.TryGetValue(id, out var old)
                || previousView is not null && !previousView.Contains(id))
            {
                parts.Add(RenderGoal(goal));
                AddConstraints(parts, goal, currentDetails);
                if (goal.Id is { } knownId && oldGoals.TryGetValue(knownId, out var known))
                    parts.AddRange(Retired(known, goal));
                critical = true;
                continue;
            }
            var headerChanged = goal.Outcome != old.Outcome || goal.State != old.State
                || goal.ParentId != old.ParentId || goal.SupportPending != old.SupportPending
                || !(goal.ConstraintRefs ?? []).Order(StringComparer.Ordinal)
                    .SequenceEqual((old.ConstraintRefs ?? []).Order(StringComparer.Ordinal));
            var rows = new List<string>();
            if (headerChanged)
            {
                rows.Add(Header(goal));
                AddConstraints(rows, goal, currentDetails);
                critical = true;
            }
            var oldDetails = old.Details.Where(d => d.Id is not null).ToDictionary(d => d.Id!.Value);
            foreach (var detail in goal.Details)
            {
                var prior = detail.Id is { } detailId && oldDetails.TryGetValue(detailId, out var found) ? found : null;
                if (detail == prior) continue;
                rows.Add(RenderDetail(detail));
                critical |= detail.Kind != "progress" || prior is not null && detail.SupportPending != prior.SupportPending;
            }
            // Included nodes expose every current detail. Missing whole nodes
            // can be outside the view, so never infer a whole-goal retraction.
            // A closed goal's omitted details are retired as one closure line:
            // its state change, not each wording, is what supersedes them.
            if (PersistentGoalState.IsClosed(goal.State)) rows.AddRange(Retired(old, goal));
            else foreach (var detail in WithdrawnDetails(old, goal))
            {
                rows.Add(Withdrawal(detail));
                critical |= detail.Kind != "progress" || detail.SupportPending;
            }
            if (rows.Count > 0)
                parts.Add((headerChanged ? "" : Header(goal) + "\n") + string.Join("\n", rows));
        }
        if (parts.Count == 0) return null;
        return new("[Harness goal update]\n" + string.Join("\n", parts.Distinct(StringComparer.Ordinal))
            + "\n" + Instruction + "\n[/Harness goal update]", critical, false);
    }

    // A delta replaces only the values it names, not every goal previously
    // supplied to this context. Keep the acknowledged knowledge for omitted
    // nodes so later canonical terminal transitions are still discoverable.
    // This is bounded delivery bookkeeping, not a canonical goal projection.
    // A new context window starts without this history in the existing session.
    internal static GoalLedger AfterDelivery(GoalLedger? previous, GoalLedger current,
        IReadOnlyList<GoalGuidanceTerminal> terminalStates)
    {
        if (previous is null || previous.Version != 3 || current.Version != 3
            || previous.ScopeId != current.ScopeId) return current;
        var currentIds = current.Goals.Where(goal => goal.Id is not null)
            .Select(goal => goal.Id!.Value).ToHashSet();
        var terminal = terminalStates.Where(item => item.State is "satisfied" or "cancelled")
            .ToDictionary(item => item.Id, item => item.State);
        // A closed goal needs only its identity/state to recognize later
        // transitions; retaining its details would grow this bookkeeping with
        // every completed goal in a long context window.
        var remembered = previous.Goals.Where(goal => goal.Id is { } id && !currentIds.Contains(id))
            .Select(goal => terminal.TryGetValue(goal.Id!.Value, out var state)
                ? goal with { State = state } : goal)
            .Select(goal => PersistentGoalState.IsClosed(goal.State) && (goal.Details.Count > 0 || goal.ConstraintRefs is { Count: > 0 })
                ? goal with { Details = [], ConstraintRefs = goal.ConstraintRefs is null ? null : [] } : goal);
        return current with { Goals = current.Goals.Concat(remembered).ToArray() };
    }

    private static IEnumerable<GoalLedgerDetail> WithdrawnDetails(GoalLedgerGoal previous, GoalLedgerGoal current)
    {
        var currentIds = current.Details.Where(detail => detail.Id is not null)
            .Select(detail => detail.Id!.Value).ToHashSet();
        return previous.Details.Where(detail => detail.Id is { } id && !currentIds.Contains(id));
    }
    private static string Withdrawal(GoalLedgerDetail detail) =>
        "Withdrawn detail: " + detail.DetailRef + " (" + detail.Kind + "); its older wording is not current.";
    private static IEnumerable<string> Retired(GoalLedgerGoal previous, GoalLedgerGoal current)
    {
        var withdrawn = WithdrawnDetails(previous, current).ToArray();
        if (withdrawn.Length == 0) return [];
        return PersistentGoalState.IsClosed(current.State)
            ? [$"Details previously listed for {current.GoalRef} are closed history with its [{current.State}] outcome, not current work."]
            : withdrawn.Select(Withdrawal);
    }

    private static void AddConstraints(List<string> output, GoalLedgerGoal goal,
        IReadOnlyDictionary<string, GoalLedgerDetail> details)
    {
        foreach (var reference in goal.ConstraintRefs ?? [])
            if (details.TryGetValue(reference, out var detail)) output.Add(RenderDetail(detail));
    }
    private static string Header(GoalLedgerGoal goal) =>
        $"{goal.GoalRef} [{goal.State}] {goal.Outcome}; parent: {goal.ParentRef ?? "none"}"
        + (PersistentGoalState.IsClosed(goal.State) && goal.ConstraintRefs is not { Count: > 0 } ? ""
            : "; bound constraints: " + (goal.ConstraintRefs is { Count: > 0 } ? string.Join(", ", goal.ConstraintRefs) : "none"))
        + (goal.SupportPending ? "; supporting evidence needs review" : "");
    private static string RenderDetail(GoalLedgerDetail detail) => $"  {detail.DetailRef} {detail.Kind}: {detail.Text}"
        + (detail.RelatedGoalRef is not null ? " (related goal: " + detail.RelatedGoalRef + ")" : "")
        + (detail.SupportPending ? " [support needs review]" : "");
    private static string RenderGoal(GoalLedgerGoal goal) => string.Join("\n", goal.Details.Select(RenderDetail).Prepend(Header(goal)));

    internal static bool Eligible(GoalGuidanceChange change, DateTimeOffset? lastProgress,
        int used, int cost, DateTimeOffset now, out string status)
    {
        if (!change.Critical && lastProgress is { } at && now - at < ProgressInterval)
        { status = "progress_cooldown"; return false; }
        if (!change.Critical && (cost < 0 || used >= RoutineAllowance || cost > RoutineAllowance - used))
        { status = "progress_budget"; return false; }
        status = "pending";
        return true;
    }

    // Native occupancy reports are not exact local admission. Reserve all
    // retained guidance as bytes as well as the proposed body so a stale report
    // cannot forget already accepted additions. This intentionally may defer
    // sooner than the native tokenizer would; it is not a token measurement.
    internal static bool FitsNativeInput(ContextRequestMeasurement? measurement,
        int retainedBytes, string proposed, int reserve)
    {
        if (measurement is null || !measurement.IsProviderReported || measurement.UsageUnit != "tokens"
            || measurement.PromptUsage < 0 || measurement.MaximumUsage <= measurement.PromptUsage
            || retainedBytes < 0 || reserve < 0) return false;
        var additional = (long)retainedBytes + Encoding.UTF8.GetByteCount(proposed) + 2 + reserve;
        return additional < measurement.MaximumUsage - measurement.PromptUsage;
    }

    internal static string Key(ProviderConfig provider, string? reasoningEffort, string instructions,
        Guid? compaction, string? continuationScope) => Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                contract = 1,
                provider.Id,
                provider.Type,
                provider.Model,
                ConfigurationJson = ProviderUsage.WithoutUseFor(provider.ConfigurationJson),
                url = provider.BaseUrl?.AbsoluteUri,
                reasoningEffort,
                instructions = HarnessTranscript.WithCompactionAwareness(instructions),
                compaction,
                continuationScope
            })));

    // The wire role is chosen only after Core's typed filtering and validation.
    // A notice beside a newly assembled user message is merged into that copy,
    // never into the durable row. Mid-tool-boundary advice remains new input.
    internal static IReadOnlyList<HarnessMessage> ForProvider(IReadOnlyList<HarnessMessage> messages)
    {
        var output = new List<HarnessMessage>();
        var pending = new List<string>();
        void Flush()
        {
            if (pending.Count == 0) return;
            var text = string.Join("\n\n", pending);
            if (output.Count > 0 && output[^1].Kind == HarnessMessageKind.User)
                output[^1] = output[^1].WithContent(output[^1].Content + "\n\n" + text);
            else output.Add(HarnessMessage.User(text));
            pending.Clear();
        }
        foreach (var message in messages)
        {
            if (message.Kind == HarnessMessageKind.GoalGuidance && !message.GoalSystemRole)
            { pending.Add(message.Content!); continue; }
            if (message.Kind == HarnessMessageKind.User && pending.Count > 0)
            {
                output.Add(message.WithContent(string.Join("\n\n", pending) + "\n\n" + message.Content));
                pending.Clear();
            }
            else
            {
                Flush();
                if (message.Kind == HarnessMessageKind.GoalGuidance && message.GoalSystemRole
                    && output.Count > 0 && output[^1].Kind == HarnessMessageKind.Instruction)
                    output[^1] = output[^1].WithContent(output[^1].Content + "\n\n" + message.Content);
                else output.Add(message);
            }
        }
        Flush();
        return output;
    }

    // Rebuild only the input projection. Source anchors can be tool-execution IDs
    // or message IDs; guidance cannot be interleaved with an incomplete tool group.
    internal static List<HarnessMessage> Project(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<GoalGuidanceFrame> frames)
    {
        var result = new List<HarnessMessage>();
        var waiting = new List<GoalGuidanceFrame>();
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages.Where(m => m.Kind != HarnessMessageKind.GoalGuidance))
        {
            var anchored = message.SourceMessageId is { } id ? frames.Where(f => f.AnchorId == id).ToArray() : [];
            foreach (var frame in anchored.Where(f => f.Before))
            {
                if (calls.Count == 0)
                {
                    var insert = result.Count > 0 && result[^1].Kind == HarnessMessageKind.RuntimeInstruction
                        ? result.Count - 1 : result.Count;
                    result.Insert(insert, Message(frame));
                }
                else waiting.Add(frame);
            }
            result.Add(message);
            if (message.Kind == HarnessMessageKind.Assistant) calls.UnionWith(message.ToolCalls.Select(c => c.CallId));
            if (message.Kind == HarnessMessageKind.ToolResult) calls.Remove(message.ToolCallId!);
            waiting.AddRange(anchored.Where(f => !f.Before));
            if (calls.Count == 0)
            {
                result.AddRange(waiting.Select(frame => Message(frame)));
                waiting.Clear();
            }
        }
        GuidancePlacement.OrderAdjacent(result);
        HarnessTranscript.Validate(result);
        return result;
    }
    internal static IReadOnlyList<GoalGuidanceFrame> Retained(GoalGuidanceState? state, ProviderConfig provider,
        string? effort, string instructions, Guid? compaction)
    {
        if (state is null || state.ProjectionKey != Key(provider, state.Native ? null : effort, instructions, compaction, null)) return [];
        return state.Pending is { } pending ? state.Frames.Append(pending.Frame).ToArray() : state.Frames;
    }

    internal static List<HarnessMessage> Current(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<GoalGuidanceFrame> frames, GoalLedgerProjection? initial, bool systemRole = false) =>
        frames.Count > 0 ? Project(messages, frames) : WithSnapshot(messages, initial, systemRole);

    internal static async Task<bool> UseSystemRoleAsync(ProviderConfig provider, ProviderAdapterCatalog adapters,
        RuntimeContextStatusService status, CancellationToken token, IReadOnlyList<HarnessToolDefinition>? tools = null)
    {
        if (!adapters.TryResolveCapability<IProviderRuntimeSystemMessageCapability>(provider.Type, out var capability)) return false;
        if (tools is not null) capability = new ConversationRuntimeSystemMessage(capability!, () => tools);
        try { return await status.IsSupportedAsync(provider, capability!, token); }
        catch (Exception error) when (ProviderCapabilityFailures.IsExpected(error, token)) { return false; }
    }

    internal static HarnessMessage Message(GoalGuidanceFrame frame, bool pending = false) =>
        HarnessMessage.GoalGuidance(frame.Content, frame.SystemRole, frame.Id, pending, frame.CreatedAt);

    internal static List<HarnessMessage> WithSnapshot(IReadOnlyList<HarnessMessage> messages, GoalLedgerProjection? projection,
        bool systemRole = false)
    {
        var result = messages.Where(m => m.Kind != HarnessMessageKind.GoalGuidance).ToList();
        if (projection is null) return result;
        var at = result.FindLastIndex(m => m.Kind == HarnessMessageKind.User);
        if (at < 0) return result;
        // Maintenance projections end in arbitrary retained history: a complete
        // snapshot is valid before the first new/live user input, not as prose.
        var content = projection.Ledger is { } ledger ? Snapshot(ledger) : projection.Content;
        if (at > 0 && result[at - 1].Kind == HarnessMessageKind.RuntimeInstruction) at--;
        result.Insert(at, HarnessMessage.GoalGuidance(content, systemRole));
        HarnessTranscript.Validate(result);
        return result;
    }
}

internal sealed record GoalGuidanceTerminal(Guid Id, string State);
internal sealed record GoalGuidanceChange(string Content, bool Critical, bool Snapshot);
internal sealed record GoalGuidanceFrame(Guid Id, Guid AnchorId, bool Before, string Content, bool SystemRole,
    bool Critical, int Cost, string Unit, long Revision, DateTimeOffset CreatedAt);
internal sealed record GoalGuidancePending(GoalGuidanceFrame Frame, GoalLedger Ledger)
{
    public Guid[]? ViewGoalIds { get; init; }
}
internal sealed record GoalGuidanceState(Guid WindowId, string Key, long Epoch)
{
    public string ProjectionKey { get; init; } = "";
    public string? NativeThreadId { get; init; }
    public bool Native { get; init; }
    public bool RetentionUnknown { get; init; }
    public bool NeedsSnapshot { get; init; }
    public GoalLedger? Delivered { get; init; }
    // The last acknowledged bounded view is separate from still-retained
    // knowledge. Reintroduced nodes get a complete current section, never an
    // assumed in-view delta based on text whose anchor may have expired.
    public Guid[]? DeliveredViewGoalIds { get; init; }
    public long? ObservedRevision { get; init; }
    public long? DeliveredRevision { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
    public DateTimeOffset? LastProgressAt { get; init; }
    public int RoutineUsed { get; init; }
    public string Unit { get; init; } = "utf8_bytes";
    public GoalGuidanceFrame[] Frames { get; init; } = [];
    public GoalGuidancePending? Pending { get; init; }
    public string Status { get; init; } = "not_delivered";
}

internal sealed record GoalGuidanceStatus(string Status, string WindowId, string? ObservedRevision,
    string? DeliveredRevision, DateTimeOffset? DeliveredAt, int RetainedBytes, int RoutineUsed,
    string Unit, bool RetentionUnknown);

// Optional adapter integration, entirely separate from user-steering and its
// restart/authorization semantics. The adapter calls it only at valid boundaries.
internal sealed record GoalGuidanceOffer(string Content, Func<CancellationToken, Task<bool>> BeforeSend,
    Func<bool, CancellationToken, Task> Settled);
internal sealed record GoalGuidanceTransport(
    Func<string, CancellationToken, Task> Started,
    Func<CancellationToken, Task<GoalGuidanceOffer?>> Prepare,
    Func<CancellationToken, Task> Compacted);
