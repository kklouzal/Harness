using System.Text;
using Npgsql;

// One foreground run owns this session. It makes no generation calls and owns no
// timer, background task, continuation restart or compaction coordinator.
internal sealed class GoalGuidanceSession
{
    private readonly GoalGuidanceStore store;
    private readonly Guid owner;
    private readonly Guid run;
    private readonly Guid scope;
    private readonly ProviderConfig provider;
    private readonly IProviderPromptMetricsCapability? metrics;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly HarnessPromptMeasurementOptions measurementOptions;
    private readonly ProviderReasoningReplayPolicy replayPolicy;
    private GoalGuidanceState state;
    private long version;
    private bool stopped;
    private (string Content, InputFootprint Input)? admissionBlocked;
    private GoalGuidancePending? candidate;
    // An audited proposal is not necessarily transport input. Set only after
    // submission's final freshness check returns; if receipt persistence then
    // fails, keep the potentially received bytes without confirming its ledger.
    private Guid? potentiallySubmitted;
    private readonly Dictionary<bool, int> baselineCosts = [];
    private (string Content, bool Before, bool System, int Cost)? counted;
    private (string Content, DateTimeOffset At)? failedCount;

    internal GoalGuidanceStatus Status => GoalGuidanceStore.Status(state);
    internal Guid? CandidateId => candidate?.Frame.Id;
    internal string? CandidateContent => candidate?.Frame.Content;

    private GoalGuidanceSession(GoalGuidanceStore store, Guid owner, Guid run, ProviderConfig provider,
        IProviderPromptMetricsCapability? metrics, TimeProvider time, ILogger logger,
        GoalGuidanceLoad loaded, string key, string projectionKey, bool native, string? continuationId, bool reset,
        string? reasoningEffort, ProviderReasoningReplayPolicy replayPolicy)
    {
        this.store = store; this.owner = owner; this.run = run; this.provider = provider;
        this.metrics = metrics; this.time = time; this.logger = logger;
        measurementOptions = new(reasoningEffort);
        this.replayPolicy = replayPolicy;
        scope = loaded.ScopeId; version = loaded.Version;
        state = !reset && loaded.State is { } retained && retained.Key == key && retained.Epoch == loaded.Epoch
            && (!native || retained.NativeThreadId == continuationId && continuationId is not null)
            ? retained : new(Guid.NewGuid(), key, loaded.Epoch) { ProjectionKey = projectionKey, Native = native, Unit = metrics is null ? "utf8_bytes" : "tokens" };
        if (state.Pending is { } pending)
        {
            state = IncludePending(state, pending) with { NeedsSnapshot = true, RetentionUnknown = true, Status = "delivery_unknown" };
        }
    }

    internal static async Task<GoalGuidanceSession> CreateAsync(string connectionString, Guid owner, Guid run,
        ProviderConfig provider, IProviderPromptMetricsCapability? metrics, string instructions,
        string? reasoningEffort, Guid? compaction, bool native, string? continuationId,
        string? continuationScope, bool reset, ILogger logger, CancellationToken token, TimeProvider? time = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Unknown)
    {
        var store = new GoalGuidanceStore(connectionString);
        var loaded = await store.LoadAsync(owner, run, token);
        // Native threads intentionally allow thinking-effort changes. That
        // selection does not erase old guidance or restore its cumulative quota.
        var effectiveEffort = native ? null : reasoningEffort;
        var key = GoalGuidance.Key(provider, effectiveEffort, instructions, compaction, continuationScope);
        return new(store, owner, run, provider, metrics, time ?? TimeProvider.System, logger,
            loaded, key, GoalGuidance.Key(provider, effectiveEffort, instructions, compaction, null), native, continuationId, reset,
            effectiveEffort, replayPolicy);
    }

    internal async Task<List<HarnessMessage>> PrepareAsync(IReadOnlyList<HarnessMessage> messages,
        bool systemRole, bool nativeInputOnly, bool enabled, CancellationToken token, bool midTurn = false)
    {
        candidate = null;
        var output = RestoreRetainedInput(messages, nativeInputOnly);
        if (stopped) return output;
        if (!enabled) { await SetStatusAsync("guidance_disabled", token); return output; }
        var loaded = await store.LoadAsync(owner, run, token);
        if (loaded.ScopeId != scope || loaded.Epoch != state.Epoch || loaded.Version != version)
            throw Stop();
        if (loaded.Current is not { } source)
        { await SetStatusAsync("pending_evidence", token); return output; }
        if (!state.Native && state.Frames.Length > 0)
        {
            // Normal retention may remove an old canonical anchor between runs.
            // A stateless request cannot rely on guidance no longer in its input.
            // Reconcile at this existing request boundary, without restarting,
            // reviving deleted history or resetting the progress allowance.
            var availableAnchors = messages.Where(message => message.SourceMessageId is not null)
                .Select(message => message.SourceMessageId!.Value).ToHashSet();
            var available = state.Frames.Where(frame => availableAnchors.Contains(frame.AnchorId)).ToArray();
            if (available.Length != state.Frames.Length)
                state = state with { Frames = available, NeedsSnapshot = true };
        }
        state = state with { ObservedRevision = source.SemanticRevision };
        var change = GoalGuidance.Compare(state.Delivered, source.Ledger, source.TerminalStates,
            state.NeedsSnapshot, state.DeliveredViewGoalIds);
        if (change is null) { await SetStatusAsync("current", token); return output; }
        if (admissionBlocked is { } blocked && change.Content == blocked.Content
            && !InputFootprint.Measure(output).HasMoreRoomThan(blocked.Input))
        { await SetStatusAsync("admission_deferred", token); return output; }
        if (loaded.AnchorId is not { } anchor) { await SetStatusAsync("boundary_unavailable", token); return output; }
        var bytes = Encoding.UTF8.GetByteCount(change.Content);
        if (state.Frames.Length >= GoalGuidance.MaximumFrames || bytes > GoalGuidance.MaximumFrameBytes
            || bytes + state.Frames.Sum(f => Encoding.UTF8.GetByteCount(f.Content)) > GoalGuidance.MaximumRetainedBytes)
        { await SetStatusAsync("retained_budget", token); return output; }
        var now = time.GetUtcNow();
        if (!GoalGuidance.Eligible(change, state.LastProgressAt, state.RoutineUsed, 0, now, out var reason))
        { await SetStatusAsync(reason, token); return output; }
        if (failedCount is { } failure && failure.Content == change.Content && now - failure.At < GoalGuidance.FailureInterval)
        { await SetStatusAsync("counting_unavailable", token); return output; }
        var before = !midTurn && loaded.AnchorIsUser;
        // The lifetime is only optional preparation, not mandatory receipt writes.
        using var countDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        countDeadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(5, provider.RequestTimeout.TotalSeconds)));
        int cost;
        try { cost = await CountAsync(change.Content, before, systemRole, countDeadline.Token); }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, token)
            || exception is OperationCanceledException && !token.IsCancellationRequested && countDeadline.IsCancellationRequested)
        {
            failedCount = (change.Content, now);
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Goal guidance count unavailable for run {RunId}: {FailureType}", run, exception.GetType().Name);
            await SetStatusAsync("counting_unavailable", token);
            return output;
        }
        if (!GoalGuidance.Eligible(change, state.LastProgressAt, state.RoutineUsed, cost, now, out reason))
        { await SetStatusAsync(reason, token); return output; }
        var frame = new GoalGuidanceFrame(Guid.NewGuid(), anchor, before, change.Content, systemRole,
            change.Critical, cost, metrics is null ? "utf8_bytes" : "tokens", source.SemanticRevision,
            GuidancePlacement.NextTimestamp(messages, state.Frames.Select(frame => (DateTimeOffset?)frame.CreatedAt), now));
        candidate = new(frame, GoalGuidance.AfterDelivery(state.Delivered, source.Ledger, source.TerminalStates))
        {
            ViewGoalIds = source.Ledger.Goals.Where(goal => goal.Id is not null)
                .Select(goal => goal.Id!.Value).ToArray()
        };
        if (midTurn)
        {
            // This return is for the native offer, not a reconstructed provider
            // request; its actual source anchor is persisted only upon admission.
            output.Add(GoalGuidance.Message(frame, pending: true));
        }
        else
        {
            output = GoalGuidance.Project(messages, state.Frames.Append(frame).ToArray());
            var index = output.FindIndex(message => message.GoalDeliveryId == frame.Id);
            if (index < 0) { candidate = null; await SetStatusAsync("boundary_unavailable", token); return output; }
            output[index] = GoalGuidance.Message(frame, pending: true);
        }
        if ((long)HarnessTranscript.MeasureUtf8(output, replayPolicy)
            + 2L * output.Count(message => message.Kind is HarnessMessageKind.GoalGuidance or HarnessMessageKind.SkillGuidance)
            > HarnessProviderLimits.ConversationContextContentBytes(state.Native))
        {
            candidate = null;
            output.RemoveAll(m => m.PendingGoalGuidance);
            await SetStatusAsync("admission_deferred", token);
            return output;
        }
        HarnessTranscript.Validate(output);
        await SetStatusAsync("pending", token);
        return output;
    }

    private async Task<int> CountAsync(string text, bool before, bool systemRole, CancellationToken token)
    {
        if (metrics is null) return Encoding.UTF8.GetByteCount(text);
        if (counted is { } old && old.Content == text && old.Before == before && old.System == systemRole) return old.Cost;
        IReadOnlyList<HarnessMessage> basis = before ? [HarnessMessage.User("Continue the current task.")]
            : [HarnessMessage.User("Continue the current task."),
               HarnessMessage.Assistant(null, [new("goal_count", "context_status", "{}")]),
               HarnessMessage.ToolResult("goal_count", "Current tool group is complete.")];
        if (!baselineCosts.TryGetValue(before, out var baseline))
        {
            baseline = ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPromptTokensAsync(
                provider, basis, HarnessToolChoice.Auto, [], measurementOptions, token));
            baselineCosts[before] = baseline;
        }
        var withNotice = basis.ToList();
        withNotice.Insert(before ? 0 : withNotice.Count, HarnessMessage.GoalGuidance(text, systemRole));
        var full = ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPromptTokensAsync(
            provider, withNotice, HarnessToolChoice.Auto, [], measurementOptions, token));
        if (full < baseline) throw new ProviderProtocolException("Goal-guidance token delta was negative.");
        counted = (text, before, systemRole, full - baseline);
        return full - baseline;
    }

    internal async Task SubmitAsync(IReadOnlyList<HarnessMessage> actualInput, CancellationToken token)
    {
        if (candidate is not { } proposed) return;
        if (!actualInput.Any(message => message.GoalDeliveryId == proposed.Frame.Id))
        {
            // Final exact admission can drop optional guidance. Do not recount
            // the same rejected notice at every subsequent tool boundary.
            admissionBlocked = (proposed.Frame.Content, InputFootprint.Measure(actualInput));
            candidate = null;
            await SetStatusAsync("admission_deferred", token);
            return;
        }
        await SaveAsync(state with { Pending = proposed, Status = "submitted" }, proposed.Frame.Revision, token);
        // Save and transport are not a distributed transaction. Recheck after
        // the audit write and immediately before the adapter can send input.
        try
        {
            if (!await store.IsCurrentAsync(owner, run, scope, state.Epoch, proposed.Frame.Revision, token))
                throw new GoalGuidanceChangedException();
            potentiallySubmitted = proposed.Frame.Id;
        }
        catch
        {
            // Even a failed final read occurs before the caller may send. Its
            // persisted pending audit cannot be acknowledged by a subsequent
            // request from which this unsent notice has been removed.
            stopped = true;
            candidate = null;
            throw;
        }
    }

    internal async Task AcceptAsync(CancellationToken token, string? nativeThreadId = null)
    {
        if (stopped) return;
        var next = nativeThreadId is null ? state : state with { NativeThreadId = nativeThreadId };
        if (state.Pending is { } sent)
        {
            if (potentiallySubmitted != sent.Frame.Id) return;
            next = IncludePending(next, sent) with
            {
                Delivered = sent.Ledger,
                DeliveredViewGoalIds = sent.ViewGoalIds ?? sent.Ledger.Goals.Where(goal => goal.Id is not null)
                    .Select(goal => goal.Id!.Value).ToArray(),
                DeliveredRevision = sent.Frame.Revision,
                DeliveredAt = time.GetUtcNow(),
                NeedsSnapshot = false,
                Status = "delivered"
            };
        }
        if (next != state) await SaveAsync(next, null, token);
        potentiallySubmitted = null;
        candidate = null;
    }

    internal async Task UnknownAsync(CancellationToken token)
    {
        if (stopped || state.Pending is not { } pending) return;
        await SaveAsync(IncludePending(state, pending) with
        { NeedsSnapshot = true, RetentionUnknown = true, Status = "delivery_unknown" }, null, token);
        potentiallySubmitted = null;
        candidate = null;
        stopped = true; // no repeated uncertain steer within this invocation
    }

    internal async Task NativeCompactedAsync(CancellationToken token)
    {
        if (stopped || state.Frames.Length == 0 && state.Pending is null) return;
        var next = state.Pending is { } pending ? IncludePending(state, pending) : state;
        await SaveAsync(next with { NeedsSnapshot = true, RetentionUnknown = true, Status = "retention_unknown" }, null, token);
        admissionBlocked = null;
        potentiallySubmitted = null;
        // Do not reset bytes/allowances or claim physical erasure by an opaque
        // compactor. The next genuine boundary may reconcile one full snapshot.
        candidate = null;
    }

    private IReadOnlyList<GoalGuidanceFrame> RetainedInMemory =>
        state.Pending is { } pending && pending.Frame.Id == potentiallySubmitted
            ? state.Frames.Append(pending.Frame).ToArray() : state.Frames;

    // Local restoration has no database/model call. Preparation can fail while
    // its incoming immutable request still marks an earlier accepted fragment
    // PendingGoalGuidance. That flag alone is not authority to erase the bytes.
    internal List<HarnessMessage> RestoreRetainedInput(IReadOnlyList<HarnessMessage> messages, bool nativeInputOnly) =>
        nativeInputOnly ? messages.Where(message => message.Kind != HarnessMessageKind.GoalGuidance).ToList()
            : GoalGuidance.Project(messages, RetainedInMemory);

    // At the final send gate retain only guidance known before this failed
    // admission. Do not restore a just-audited proposal whose freshness recheck
    // failed, and do not replay historical native frames into a turn/steer call.
    internal List<HarnessMessage> WithoutUnsubmittedInput(IReadOnlyList<HarnessMessage> messages)
    {
        var retained = RetainedInMemory.ToDictionary(frame => frame.Id);
        return messages.Where(message => message.Kind != HarnessMessageKind.GoalGuidance
                || message.GoalDeliveryId is { } id && retained.ContainsKey(id))
            .Select(message => message.Kind == HarnessMessageKind.GoalGuidance
                ? GoalGuidance.Message(retained[message.GoalDeliveryId!.Value]) : message).ToList();
    }

    // The combined guidance coordinator can reject a skill after the goal audit
    // was prepared, but before any native write. Do not let an unrelated later
    // provider response acknowledge that definitely unsent goal fragment.
    internal async Task AbandonUnsentAsync(CancellationToken token)
    {
        potentiallySubmitted = null;
        candidate = null;
        if (stopped || state.Pending is null) return;
        await SaveAsync(state with { Pending = null, Status = "admission_deferred" }, null, token);
    }

    internal Task DeferAsync(CancellationToken token)
    { candidate = null; return SetStatusAsync("admission_deferred", token); }

    // Deterministic eligibility hint only. Exact request admission remains the
    // authority. Growing history does not trigger another identical attempt;
    // released visual input or a smaller base request can. No full transcript
    // or model response is retained just to identify this opportunity.
    private readonly record struct InputFootprint(long TextBytes, long VisualBytes)
    {
        internal static InputFootprint Measure(IReadOnlyList<HarnessMessage> messages)
        {
            var required = messages.Where(message => !message.PendingGoalGuidance
                && message.Kind != HarnessMessageKind.RuntimeInstruction).ToArray();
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
        internal bool HasMoreRoomThan(InputFootprint previous) =>
            TextBytes < previous.TextBytes || VisualBytes < previous.VisualBytes;
    }

    private GoalGuidanceState IncludePending(GoalGuidanceState current, GoalGuidancePending pending) => current with
    {
        Frames = current.Frames.Append(pending.Frame).ToArray(),
        Pending = null,
        RoutineUsed = pending.Frame.Critical ? current.RoutineUsed : checked(current.RoutineUsed + pending.Frame.Cost),
        // CreatedAt is a monotonic insertion-order stamp and can be slightly in
        // the future. Cooldown measures elapsed time, not ordering allocation.
        LastProgressAt = pending.Frame.Critical ? current.LastProgressAt
            : pending.Frame.CreatedAt < time.GetUtcNow() ? pending.Frame.CreatedAt : time.GetUtcNow()
    };

    private async Task SetStatusAsync(string status, CancellationToken token)
    {
        var next = state with { Status = status };
        // The semantic revision can change without requiring delivery; update its
        // visible pending state, but do not count identical updates repeatedly.
        if (next == savedState) return;
        await SaveAsync(next, null, token);
    }
    private GoalGuidanceState? savedState;
    private async Task SaveAsync(GoalGuidanceState next, long? requiredRevision, CancellationToken token)
    {
        if (stopped) return;
        try
        {
            var nextVersion = await store.SaveAsync(owner, run, scope, next.Epoch, version, next, requiredRevision, token);
            state = next; savedState = next; version = nextVersion;
        }
        catch { stopped = true; candidate = null; throw; }
    }
    private GoalGuidanceChangedException Stop() { stopped = true; candidate = null; return new(); }
}
