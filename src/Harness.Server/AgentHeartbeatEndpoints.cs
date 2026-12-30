using System.Globalization;

/// <summary>An agent's heartbeat settings (docs/api.md): read, saved whole, and run once now. Apart from the agent's own route,
/// whose save ends the agent's native provider threads when its prompt changes; this one touches the heartbeat only.</summary>
internal static class AgentHeartbeatEndpoints
{
    internal static void MapAgentHeartbeat(this WebApplication app)
    {
        app.MapGet("/api/agents/{agentId:guid}/heartbeat", ReadAsync);
        app.MapPut("/api/agents/{agentId:guid}/heartbeat", SaveAsync);
        app.MapPost("/api/agents/{agentId:guid}/heartbeat/run", RunNowAsync);
    }

    /// <summary>Every field each time. ExpectedRevision is null to create the heartbeat. ConversationId or DeliveryBindingId says
    /// where reports go; neither keeps them in Run history. ActiveFrom and ActiveUntil are "HH:mm" in the instance's time zone.</summary>
    internal sealed record HeartbeatRequest(bool Enabled, string? Prompt, int IntervalSeconds, Guid ProviderId, string? Model, string? ReasoningEffort = null,
        string? ActiveFrom = null, string? ActiveUntil = null, int? ActiveDays = null, Guid? ConversationId = null, Guid? DeliveryBindingId = null,
        long? ExpectedRevision = null);

    private sealed class HeartbeatView(CronJobRecord job, string? lastReply)
    {
        public Guid JobId => job.Id;
        public long Revision => job.Revision;
        public bool Enabled => job.PausedAt is null;
        // Harness switched it off after a series of failed beats.
        public bool PausedByFailures => job.Heartbeat!.PauseReason is not null;
        public string Prompt => job.Prompt;
        public int IntervalSeconds => job.IntervalSeconds;
        public string? ActiveFrom => Time(job.Heartbeat!.Hours?.From);
        public string? ActiveUntil => Time(job.Heartbeat!.Hours?.Until);
        public int? ActiveDays => job.Heartbeat!.Hours?.Days;
        public Guid ProviderId => job.ProviderId;
        public string ProviderName => job.ProviderName;
        public string Model => job.SelectedModel;
        public string? ReasoningEffort => job.ReasoningEffort;
        public Guid? ConversationId => job.Heartbeat!.ConversationId;
        public string? ConversationTitle => job.Origin?.Title;
        // Reports went to a conversation that was deleted; they stay in Run history until another place is chosen.
        public bool ConversationMissing => job.DeliverToOrigin && job.Heartbeat!.ConversationId is null;
        public CronDeliveryBinding? DeliveryBinding => job.DeliveryBinding;
        public DateTime? NextRunAt => job.PausedAt is null ? job.NextRunAt : null;
        // Why a due beat waits: "provider" while its provider is disabled or not for chat, "busy" while it has no free place.
        public string? Waiting => job.PausedAt is not null ? null : job.Held ?? (job.Pending ? "busy" : null);
        public CronRunRecord? LastRun => job.LastRun;
        public string? LastReply => lastReply;
    }

    internal static string? Time(TimeOnly? time) => time?.ToString("HH\\:mm", CultureInfo.InvariantCulture);

    private static object View(HeartbeatStore.View view) => new
    {
        timeZone = InstanceTimeZone.Current.Id,
        conversations = view.Conversations,
        heartbeat = view.Job is null ? null : new HeartbeatView(view.Job, view.LastReply)
    };

    private static async Task<IResult> ReadAsync(Guid agentId, HeartbeatStore store, CurrentIdentity identity, CancellationToken cancellationToken) =>
        await store.ReadAsync(identity.User.Id, agentId, cancellationToken) is { } view ? Results.Ok(View(view)) : ApiErrors.NotFound("agent");

    private static async Task<IResult> SaveAsync(Guid agentId, HeartbeatRequest request, HeartbeatStore store, CronJobStore jobs,
        IProviderRegistryReader providers, ProviderAdapterCatalog adapters, ProviderPluginDescriptorCatalog plugins, CurrentIdentity identity,
        CronJobWakeSignal wake, TimeProvider time, CancellationToken cancellationToken)
    {
        if (request.ExpectedRevision is < 0) return Refused("Expected revision must be non-negative.");
        if (request.IntervalSeconds is < AgentHeartbeat.MinimumIntervalSeconds or > AgentHeartbeat.MaximumIntervalSeconds)
            return Refused("A heartbeat runs every 5 minutes to every 7 days.");
        if (string.IsNullOrWhiteSpace(request.Prompt) || !TextBounds.IsPersistable(request.Prompt) || request.Prompt.Length > CronTools.MaxPromptLength)
            return Refused($"The heartbeat prompt must contain 1 to {CronTools.MaxPromptLength} characters.");
        if (request.ConversationId is not null && request.DeliveryBindingId is not null)
            return Refused("Reports go to one place: send a conversationId or a deliveryBindingId, not both.");
        if (!TryHours(request, out var hours)) return Refused("Active hours need a start and an end that differ (HH:mm), or neither, and at least one weekday.");

        var owner = identity.User.Id;
        ProviderConfig? provider = null;
        var effort = request.ReasoningEffort;
        // Its provider and model are checked when they change. Otherwise saving asks no provider, and works while it is disabled or down.
        if (await jobs.GetHeartbeatAsync(owner, agentId, cancellationToken) is not { } current
            || (current.ProviderId, current.SelectedModel, current.ReasoningEffort) != (request.ProviderId, request.Model, request.ReasoningEffort))
        {
            var (input, error) = await CronJobEndpoints.ValidateAsync(new(request.Prompt, request.IntervalSeconds, AgentHeartbeat.MaximumRunSeconds,
                Isolated: true, OneShot: false, request.ProviderId, request.Model, request.ReasoningEffort, ExpectedRevision: null),
                providers, adapters, plugins, owner, cancellationToken, "heartbeat");
            if (error is not null) return error;
            (provider, effort) = (input!.Provider, input.ReasoningEffort);
        }
        var saved = await store.SaveAsync(owner, agentId, new(request.Enabled, request.Prompt, request.IntervalSeconds, hours, provider, request.Model!, effort,
            request.ConversationId, request.DeliveryBindingId), request.ExpectedRevision, time.GetUtcNow().UtcDateTime, cancellationToken);
        switch (saved.Status)
        {
            case CronMutationStatus.NotFound: return ApiErrors.NotFound("agent");
            case CronMutationStatus.Invalid: return Results.BadRequest(new { error = saved.Error, code = saved.Code });
            case CronMutationStatus.Conflict:
                return Results.Conflict(new { error = "The heartbeat or its provider changed since it was loaded. Reload it and try again." });
        }
        wake.Signal();
        return await store.ReadAsync(owner, agentId, cancellationToken) is { } view ? Results.Ok(View(view)) : ApiErrors.NotFound("agent");

        static IResult Refused(string error) => Results.BadRequest(new { error });
    }

    // False when the hours are not a window. All day on every day is no limit at all.
    private static bool TryHours(HeartbeatRequest request, out ActiveHours? hours)
    {
        hours = null;
        TimeOnly? from = null, until = null;
        if (request.ActiveFrom is not null || request.ActiveUntil is not null)
        {
            if (!CronSchedule.TryParseTime(request.ActiveFrom, out var start) || !CronSchedule.TryParseTime(request.ActiveUntil, out var end) || start == end)
                return false;
            (from, until) = (start, end);
        }
        if (request.ActiveDays is < 1 or > CronSchedule.EveryDay) return false;
        var days = request.ActiveDays is CronSchedule.EveryDay ? null : request.ActiveDays;
        if (from is not null || days is not null) hours = new(from, until, days);
        return true;
    }

    private static async Task<IResult> RunNowAsync(Guid agentId, HeartbeatStore store, CurrentIdentity identity, RunWorkerWakeSignal runs,
        AssistantDeltaBroadcaster broadcaster, TimeProvider time, CancellationToken cancellationToken)
    {
        var (status, conversation) = await store.RunNowAsync(identity.User.Id, agentId, time.GetUtcNow().UtcDateTime, cancellationToken);
        switch (status)
        {
            case CronMutationStatus.NotFound: return ApiErrors.NotFound("heartbeat");
            case CronMutationStatus.Active: return Results.Conflict(new { error = "The heartbeat is already running." });
            case CronMutationStatus.Unavailable:
                return Results.Conflict(new { error = "The heartbeat's provider is disabled or not used for chat. Enable it or choose another provider, then run the heartbeat." });
        }
        runs.Signal();
        broadcaster.NotifyDurableStateChanged(identity.User.Id, conversation);
        return Results.NoContent();
    }
}
