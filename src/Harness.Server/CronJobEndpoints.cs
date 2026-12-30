internal static class CronJobEndpoints
{
    internal static void MapCronJobs(this WebApplication app)
    {
        app.MapGet("/api/agents/{agentId:guid}/cron-jobs", ListAsync);
        app.MapPost("/api/agents/{agentId:guid}/cron-jobs", CreateAsync);
        app.MapPut("/api/cron-jobs/{jobId:guid}", UpdateAsync);
        app.MapDelete("/api/cron-jobs/{jobId:guid}", DeleteAsync);
        app.MapPost("/api/cron-jobs/{jobId:guid}/cancel", CancelAsync);
        app.MapPost("/api/cron-jobs/{jobId:guid}/run", RunNowAsync);
        app.MapPost("/api/cron-jobs/{jobId:guid}/pause", (Guid jobId, CronJobStore store, CurrentIdentity identity, CronJobWakeSignal wake,
            TimeProvider time, CancellationToken token) => SetPausedAsync(jobId, true, store, identity, wake, time, token));
        app.MapPost("/api/cron-jobs/{jobId:guid}/resume", (Guid jobId, CronJobStore store, CurrentIdentity identity, CronJobWakeSignal wake,
            TimeProvider time, CancellationToken token) => SetPausedAsync(jobId, false, store, identity, wake, time, token));
        app.MapGet("/api/cron-jobs/{jobId:guid}/runs", ListRunsAsync);
        app.MapGet("/api/agents/{agentId:guid}/cron-delivery-channels", ListDeliveryChannelsAsync);
    }

    // The agent's channel bindings for the Cron editor's "Deliver results to": each offered, or listed with why it is not.
    private static async Task<IResult> ListDeliveryChannelsAsync(Guid agentId, CronJobStore store, CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var channels = await store.ListDeliveryChannelsAsync(currentIdentity.User.Id, agentId, cancellationToken);
        return channels is null ? ApiErrors.NotFound("agent") : Results.Ok(new { items = channels });
    }

    private static async Task<IResult> ListAsync(
        Guid agentId,
        CronJobStore store,
        CurrentIdentity currentIdentity,
        NodeDirectory nodes,
        CancellationToken cancellationToken)
    {
        var jobs = await store.ListAsync(
            currentIdentity.User.Id, agentId, cancellationToken);
        if (jobs is null) return ApiErrors.NotFound("agent");
        var summaries = await nodes.ReadAsync(currentIdentity.User.Id, cancellationToken);
        return Results.Ok(jobs.Select(job => new CronJobView(job, NodeDirectory.Summary(job.NodeId, summaries))).ToArray());
    }

    // The job's fields, plus its node's current summary, on the web routes only. The record stays free
    // of live state, because cron_list reads it for the model.
    private sealed class CronJobView(CronJobRecord job, NodeSummary node)
    {
        public Guid Id => job.Id;
        public Guid OwnerUserId => job.OwnerUserId;
        public Guid AgentId => job.AgentId;
        public string Prompt => job.Prompt;
        public int IntervalSeconds => job.IntervalSeconds;
        public int MaxRunDurationSeconds => job.MaxRunDurationSeconds;
        public bool Isolated => job.Isolated;
        public bool OneShot => job.OneShot;
        public DateTime NextRunAt => job.NextRunAt;
        public bool Pending => job.Pending;
        public long Revision => job.Revision;
        public DateTime CreatedAt => job.CreatedAt;
        public DateTime UpdatedAt => job.UpdatedAt;
        public Guid ProviderId => job.ProviderId;
        public string ProviderName => job.ProviderName;
        public string SelectedModel => job.SelectedModel;
        public string? ReasoningEffort => job.ReasoningEffort;
        public CronRunRecord? LastRun => job.LastRun;
        public Guid? NodeId => job.NodeId;
        public NodeSummary Node => node;
        public Guid ConversationId => job.ConversationId;
        public string? Held => job.Held;
        public bool OneShotAdmitted => job.OneShotAdmitted;
        // The instance's time zone (the agent's status snapshot and commands use it), named when it has an IANA name, so the
        // Cron view can show a schedule time there too when the browser is in another zone.
        public string? InstanceTimeZone => global::InstanceTimeZone.Current.Id;
        public DateTime? PausedAt => job.PausedAt;
        // "heartbeat": the agent's own check, read-only here; it is changed at /api/agents/{id}/heartbeat.
        public string Kind => job.Heartbeat is null ? "job" : "heartbeat";
        public string? ActiveFrom => AgentHeartbeatEndpoints.Time(job.Heartbeat?.Hours?.From);
        public string? ActiveUntil => AgentHeartbeatEndpoints.Time(job.Heartbeat?.Hours?.Until);
        public int? ActiveDays => job.Heartbeat?.Hours?.Days;
        public bool PausedByFailures => job.Heartbeat?.PauseReason is not null;
        // A calendar schedule: "HH:mm" in the instance zone and the weekday bits (1 Monday .. 64 Sunday); both null for an interval.
        public string? LocalTime => job.LocalTime?.ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture);
        public int? Weekdays => job.Weekdays;
        public bool DeliverToOrigin => job.DeliverToOrigin;
        public CronOrigin? Origin => job.Origin;
        public CronDeliveryBinding? DeliveryBinding => job.DeliveryBinding;
    }

    private static async Task<IResult> CreateAsync(
        Guid agentId,
        CronJobMutationRequest request,
        CronJobStore store,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        ProviderPluginDescriptorCatalog providerPlugins,
        CurrentIdentity currentIdentity,
        CronJobWakeSignal wakeSignal,
        TimeProvider timeProvider,
        NodeDirectory nodes,
        CancellationToken cancellationToken)
    {
        var validation = await ValidateAsync(
            request, providerRegistry, providerAdapters, providerPlugins,
            currentIdentity.User.Id, cancellationToken);
        if (validation.Error is not null) return validation.Error;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (!TryNextRunAt(request.NextRunAt, now, out var nextRunAt, out var nextRunError)) return nextRunError!;
        if (request.NodeId.Set && await nodes.ValidateSelectionAsync(currentIdentity.User.Id, request.NodeId.Id, null, cancellationToken) is { } nodeRefused)
            return Results.BadRequest(new { error = nodeRefused.Message, code = nodeRefused.Code });

        var result = await store.CreateAsync(
            currentIdentity.User.Id, agentId, validation.Input! with { NextRunAt = nextRunAt },
            now, cancellationToken);
        if (result.Status == CronMutationStatus.NotFound) return ApiErrors.NotFound("agent");
        if (result.Status == CronMutationStatus.Invalid) return Results.BadRequest(new { error = result.Error, code = result.Code });
        if (result.Status != CronMutationStatus.Succeeded)
            return Results.Conflict(new
            {
                error = "Provider configuration changed while the scheduled job was being saved. Retry."
            });
        wakeSignal.Signal();
        return Results.Created($"/api/cron-jobs/{result.Job!.Id}",
            new CronJobView(result.Job, NodeDirectory.Summary(result.Job.NodeId, await nodes.ReadAsync(currentIdentity.User.Id, cancellationToken))));
    }

    private static async Task<IResult> UpdateAsync(
        Guid jobId,
        CronJobMutationRequest request,
        CronJobStore store,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        ProviderPluginDescriptorCatalog providerPlugins,
        CurrentIdentity currentIdentity,
        CronJobWakeSignal wakeSignal,
        TimeProvider timeProvider,
        NodeDirectory nodes,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedRevision is null or < 0)
            return Results.BadRequest(new { error = "Expected revision must be non-negative." });
        var validation = await ValidateAsync(
            request, providerRegistry, providerAdapters, providerPlugins,
            currentIdentity.User.Id, cancellationToken);
        if (validation.Error is not null) return validation.Error;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (!TryNextRunAt(request.NextRunAt, now, out var nextRunAt, out var nextRunError)) return nextRunError!;
        var existing = request.NodeId.Set || request.DeliverToOrigin == true
            ? await store.GetAsync(currentIdentity.User.Id, jobId, cancellationToken) : null;
        if (request.DeliverToOrigin == true && existing?.Origin is { Kind: "voice" })
            return Results.BadRequest(new { error = RunWorker.CronVoiceDeliveryError, code = "voice_origin" });
        if (request.NodeId.Set)
        {
            if (await nodes.ValidateSelectionAsync(currentIdentity.User.Id, request.NodeId.Id, existing?.NodeId, cancellationToken) is { } nodeRefused)
                return Results.BadRequest(new { error = nodeRefused.Message, code = nodeRefused.Code });
        }

        var result = await store.UpdateAsync(
            currentIdentity.User.Id, jobId, request.ExpectedRevision.Value,
            validation.Input! with { NextRunAt = nextRunAt }, now,
            cancellationToken);
        if (result.Status == CronMutationStatus.NotFound) return ApiErrors.NotFound("scheduled job");
        if (result.Status == CronMutationStatus.Heartbeat) return IsHeartbeat();
        if (result.Status == CronMutationStatus.Invalid) return Results.BadRequest(new { error = result.Error, code = result.Code });
        if (result.Status == CronMutationStatus.Active)
            return Results.Conflict(new
            {
                error = "A scheduled job cannot be edited while its run is queued or active. Cancel or wait for it to finish."
            });
        if (result.Status == CronMutationStatus.Conflict)
            return Results.Conflict(new
            {
                error = "The scheduled job or provider changed since it was loaded. Refresh and try again."
            });
        wakeSignal.Signal();
        return Results.Ok(new CronJobView(result.Job!, NodeDirectory.Summary(result.Job!.NodeId, await nodes.ReadAsync(currentIdentity.User.Id, cancellationToken))));
    }

    private static async Task<IResult> DeleteAsync(
        Guid jobId,
        CronJobStore store,
        CurrentIdentity currentIdentity,
        CronJobWakeSignal wakeSignal,
        CancellationToken cancellationToken)
    {
        var result = await store.DeleteAsync(
            currentIdentity.User.Id, jobId, cancellationToken);
        if (result == CronMutationStatus.NotFound) return ApiErrors.NotFound("scheduled job");
        if (result == CronMutationStatus.Heartbeat) return IsHeartbeat();
        if (result == CronMutationStatus.Active)
            return Results.Conflict(new
            {
                error = "A scheduled job cannot be deleted while it or its delegated children have active work or process-unsettled background jobs. Wait for execution to settle or confirm stopped processes."
            });
        if (result == CronMutationStatus.Unavailable)
            return Results.Json(new { error = "Cannot delete until browser cleanup is confirmed. Data was retained; recover the execution runtime before retrying." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        if (result == CronMutationStatus.Conflict)
            return Results.Conflict(new { error = "The scheduled job changed before deletion was admitted. Refresh before retrying." });
        wakeSignal.Signal();
        return Results.NoContent();
    }

    private static async Task<IResult> CancelAsync(
        Guid jobId,
        CronJobStore store,
        CurrentIdentity currentIdentity,
        RunCancellationCoordinator cancellationCoordinator,
        AssistantDeltaBroadcaster deltaBroadcaster,
        CronJobWakeSignal wakeSignal,
        CancellationToken cancellationToken)
    {
        var action = await store.CancelActiveAsync(
            currentIdentity.User.Id, jobId, cancellationToken);
        if (action is null) return ApiErrors.NotFound("scheduled job");
        if (!action.Progressed)
            return Results.Conflict(new { error = "This scheduled job has no active run." });
        if (action.CancelledRunId is Guid runId)
            cancellationCoordinator.Cancel(runId);
        if (action.OwnerUserId is Guid ownerUserId
            && action.ConversationId is Guid conversationId)
        {
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        }
        wakeSignal.Signal();
        return Results.NoContent();
    }

    private static async Task<IResult> RunNowAsync(
        Guid jobId,
        CronJobStore store,
        CurrentIdentity currentIdentity,
        CronJobWakeSignal wakeSignal,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var result = await store.RunNowAsync(
            currentIdentity.User.Id, jobId, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        if (result == CronMutationStatus.NotFound) return ApiErrors.NotFound("scheduled job");
        if (result == CronMutationStatus.Heartbeat) return IsHeartbeat();
        if (result == CronMutationStatus.Active)
            return Results.Conflict(new { error = "This scheduled job already has a queued or running run, or its one-shot run was already admitted." });
        if (result == CronMutationStatus.Paused)
            return Results.Conflict(new { error = "This scheduled job is paused. Resume it, then run it." });
        if (result == CronMutationStatus.Unavailable)
            return Results.Conflict(new { error = "This scheduled job's provider is disabled or not used for chat. Enable it or choose another provider, then run the job." });
        wakeSignal.Signal();
        return Results.NoContent();
    }

    private static async Task<IResult> SetPausedAsync(Guid jobId, bool paused, CronJobStore store, CurrentIdentity currentIdentity,
        CronJobWakeSignal wakeSignal, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var result = await store.SetPausedAsync(currentIdentity.User.Id, jobId, paused, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        if (result == CronMutationStatus.NotFound) return ApiErrors.NotFound("scheduled job");
        if (result == CronMutationStatus.Heartbeat) return IsHeartbeat();
        if (result == CronMutationStatus.Conflict)
            return Results.Conflict(new { error = paused ? "This scheduled job is already paused." : "This scheduled job is not paused." });
        wakeSignal.Signal();
        return Results.NoContent();
    }

    // The job's newest runs with what became of each reply (Run history's list): at most 50, newest first.
    private static async Task<IResult> ListRunsAsync(Guid jobId, CronJobStore store, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var runs = await store.ListRunsAsync(currentIdentity.User.Id, jobId, cancellationToken);
        return runs is null ? ApiErrors.NotFound("scheduled job") : Results.Ok(new { items = runs });
    }

    private static IResult IsHeartbeat() => Results.Conflict(new
    {
        error = "This is the agent's heartbeat. Change it in the agent's settings, on the Agents page.",
        code = "heartbeat"
    });

    internal static async Task<CronValidationResult> ValidateAsync(
        CronJobMutationRequest request,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        ProviderPluginDescriptorCatalog providerPlugins,
        Guid ownerUserId,
        CancellationToken cancellationToken,
        string what = "scheduled job")
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)
            || !TextBounds.IsPersistable(request.Prompt)
            || request.Prompt.Length > CronTools.MaxPromptLength)
            return Invalid($"Prompt must contain 1 to {CronTools.MaxPromptLength} characters.");
        if (request.IntervalSeconds is < CronSchedule.MinimumIntervalSeconds
            or > CronSchedule.MaximumIntervalSeconds)
            return Invalid("Cadence must be from 1 minute to 365 days.");
        if (request.MaxRunDurationSeconds is < CronSchedule.MinimumRunDurationSeconds
            or > CronSchedule.MaximumRunDurationSeconds)
            return Invalid("Maximum run duration must be from 1 minute to 30 days.");
        if (request.ProviderId == Guid.Empty)
            return Invalid("Provider ID is required.");
        if (string.IsNullOrWhiteSpace(request.Model)
            || !TextBounds.IsPersistable(request.Model)
            || request.Model.Length > ProviderConfig.MaxModelLength
            || request.Model != request.Model.Trim())
            return Invalid("Model must contain 1 to 500 characters without leading or trailing whitespace.");
        if (request.ReasoningEffort is not null
            && (string.IsNullOrWhiteSpace(request.ReasoningEffort)
                || !TextBounds.IsPersistable(request.ReasoningEffort)
                || request.ReasoningEffort.Length > 100
                || request.ReasoningEffort != request.ReasoningEffort.Trim()))
            return Invalid("Thinking level must be null or contain 1 to 100 characters without surrounding whitespace.");

        var provider = await providerRegistry.GetAsync(
            ownerUserId, request.ProviderId, cancellationToken);
        if (provider is null) return new(null, ApiErrors.ProviderNotFound());
        if (!provider.Enabled)
            return Invalid($"A disabled provider cannot be selected for a {what}.", conflict: true);
        if (!providerPlugins.TryGet(provider.Type, out var descriptor)
            || !descriptor.Supports(ProviderPurpose.Chat, provider.UseFor))
            return Invalid(ProviderUsage.NotForConversations, conflict: true);
        if (request.ReasoningEffort is not null
            && !descriptor.Supports(ProviderCapabilities.ReasoningEffortSelection))
            return Invalid("This provider does not support thinking-level selection.");

        IReadOnlyList<ProviderModel> models;
        try
        {
            models = await providerAdapters.ListModelsAsync(
                provider with { Model = request.Model! }, cancellationToken);
        }
        catch (Exception exception) when (
            exception is UnsupportedProviderCapabilityException
                or UnsupportedProviderTypeException
                or ProviderUnavailableException
                or ProviderProtocolException
                or ProviderModelCatalogException
            || (exception is OperationCanceledException
                && !cancellationToken.IsCancellationRequested))
        {
            return new(null, Results.Json(
                new { error = $"Provider model catalog is unavailable; the {what} was not saved." },
                statusCode: StatusCodes.Status503ServiceUnavailable));
        }
        var model = models.SingleOrDefault(item =>
            string.Equals(item.Id, request.Model, StringComparison.Ordinal));
        if (model is null)
            return Invalid("The selected model is not present in the provider model catalog.");
        var reasoningEffort = model.CanonicalReasoningEffort(request.ReasoningEffort);
        if (reasoningEffort is not null
            && (model.SupportedReasoningEfforts is null
                || !model.SupportedReasoningEfforts.Contains(
                    reasoningEffort, StringComparer.Ordinal)))
            return Invalid("The selected thinking level is not supported by the selected model.");

        TimeOnly? localTime = null;
        int? weekdays = null;
        if (request.Schedule is not (null or "interval" or "calendar"))
            return Invalid("Schedule must be 'interval' or 'calendar'.");
        if (request.Schedule == "calendar")
        {
            if (!CronSchedule.TryParseTime(request.LocalTime, out var time) || request.Weekdays is not (>= 1 and <= CronSchedule.EveryDay))
                return Invalid("A calendar schedule needs a time of day (HH:mm) and at least one weekday.");
            if (request.NextRunAt is not null) return Invalid(CronJobStore.CalendarNextRunError);
            (localTime, weekdays) = (time, request.Weekdays);
        }
        else if (request.LocalTime is not null || request.Weekdays is not null)
            return Invalid("A time of day and weekdays belong to a calendar schedule; send schedule 'calendar' with them.");
        if (request.DeliverToOrigin == true && request.DeliveryBindingId is not null)
            return Invalid("Results go to one place: send deliverToOrigin true or a deliveryBindingId, not both.");

        return new(new CronJobInput(
            request.Prompt, request.IntervalSeconds, request.MaxRunDurationSeconds,
            request.Isolated, request.OneShot,
            provider, request.Model!, reasoningEffort, request.NodeId,
            LocalTime: localTime, Weekdays: weekdays, CalendarSet: request.Schedule is not null,
            DeliverToOrigin: request.DeliverToOrigin, DeliveryBindingId: request.DeliveryBindingId), null);
    }

    // An optional next run names one instant ("Z" or a numeric offset; a time without either is ambiguous), in the
    // future and no further away than the longest cadence.
    private static bool TryNextRunAt(DateTime? requested, DateTime utcNow, out DateTime? nextRunAt, out IResult? error)
    {
        nextRunAt = null;
        error = null;
        if (requested is not { } value) return true;
        if (value.Kind == DateTimeKind.Unspecified)
            error = Results.BadRequest(new { error = "Next run must name its time zone offset, for example 2026-01-31T14:30:00Z." });
        else if ((value = value.ToUniversalTime()) <= utcNow)
            error = Results.BadRequest(new { error = "Next run must be in the future." });
        else if (value > utcNow.AddSeconds(CronSchedule.MaximumIntervalSeconds))
            error = Results.BadRequest(new { error = "Next run must be within 365 days." });
        else nextRunAt = value;
        return error is null;
    }

    private static CronValidationResult Invalid(string error, bool conflict = false) =>
        new(null, conflict
            ? Results.Conflict(new { error })
            : Results.BadRequest(new { error }));

    internal sealed record CronJobMutationRequest(
        string? Prompt,
        int IntervalSeconds,
        int MaxRunDurationSeconds,
        bool Isolated,
        bool OneShot,
        Guid ProviderId,
        string? Model,
        string? ReasoningEffort,
        long? ExpectedRevision,
        NodeSelectionField NodeId = default,
        DateTime? NextRunAt = null,
        // "interval" or "calendar" (with LocalTime "HH:mm" and Weekdays 1..127); omitted keeps the job's schedule kind.
        string? Schedule = null,
        string? LocalTime = null,
        int? Weekdays = null,
        // Where results go; both omitted keep the job's setting. deliveryBindingId: a text channel binding of the job's
        // agent (refused with a code otherwise). Without it, deliverToOrigin true is where the job was created (needs an
        // origin) and false is nowhere (Run history only).
        bool? DeliverToOrigin = null,
        Guid? DeliveryBindingId = null);

    internal sealed record CronValidationResult(CronJobInput? Input, IResult? Error);
}
