using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// Feedback (docs/design/feedback.md, docs/api.md#feedback). Any account submits and reads its own, with a status from
/// Received to Planned, Done or Declined; an Administrator also lists everyone's, reviews each with the curator, and works
/// the overview. The detail and screenshot routes serve whatever row-level security lets the caller read, so they are the
/// same route for both; anything else answers as absent.
/// </summary>
internal static class FeedbackEndpoints
{
    internal sealed record NoteRequest(string? AdminNote, [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);
    internal sealed record MessageRequest(string? Text, [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);
    internal sealed record ReadyRequest(string? Direction, [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);
    internal sealed record DeclineRequest(string? Reason, [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);
    internal sealed record ReopenRequest([property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);
    internal sealed record TopicStatusRequest(string? Status, [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);
    internal sealed record MergeRequest(IReadOnlyList<Guid>? TopicIds);
    internal sealed record SplitRequest(IReadOnlyList<Guid>? FeedbackIds);

    internal static void MapFeedback(this WebApplication app)
    {
        app.MapPost("/api/feedback", SubmitAsync).DisableAntiforgery();
        app.MapGet("/api/feedback", ListOwnAsync);
        app.MapGet("/api/feedback/{feedbackId:guid}", GetAsync);
        app.MapGet("/api/feedback/{feedbackId:guid}/screenshots/{screenshotId:guid}", ScreenshotAsync);
        app.MapGet("/api/admin/feedback", ListAllAsync).RequireAdministrator();
        app.MapGet("/api/admin/feedback/summary", SummaryAsync).RequireAdministrator();
        app.MapGet("/api/admin/feedback/{feedbackId:guid}/review", ReviewAsync).RequireAdministrator();
        app.MapPut("/api/admin/feedback/{feedbackId:guid}/note", NoteAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/{feedbackId:guid}/messages", MessageAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/{feedbackId:guid}/ready", ReadyAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/{feedbackId:guid}/decline", DeclineAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/{feedbackId:guid}/reopen", ReopenAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/jobs/{jobId:guid}/retry", RetryAsync).RequireAdministrator();
        app.MapGet("/api/admin/feedback/topics", TopicsAsync).RequireAdministrator();
        app.MapGet("/api/admin/feedback/topics/{topicId:guid}", TopicAsync).RequireAdministrator();
        app.MapPut("/api/admin/feedback/topics/{topicId:guid}/status", TopicStatusAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/topics/{topicId:guid}/merge", MergeAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/topics/{topicId:guid}/split", SplitAsync).RequireAdministrator();
        app.MapPost("/api/admin/feedback/overview/refresh", RefreshAsync).RequireAdministrator();
    }

    private static IResult Refused(int status, string code, string message, string? field = null) =>
        Results.Json(new { error = message, code, field }, statusCode: status);

    private static IResult Invalid(FeedbackValidationException exception) =>
        Refused(exception.Code is "screenshot_too_large" or "screenshots_too_large" ? StatusCodes.Status413PayloadTooLarge
            : exception.Code == "thread_full" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest,
            exception.Code, exception.Message, exception.Field);

    private static IResult TooLarge() => Refused(StatusCodes.Status413PayloadTooLarge, "screenshots_too_large",
        "Feedback with its screenshots may total at most 16 MB (1 MB per screenshot).", "screenshots");

    private static object SummaryView(FeedbackSummaryRecord item, bool administrator) => new
    {
        id = item.Id,
        category = item.Category,
        excerpt = item.Excerpt,
        // What the submitter sees; the review workflow below is the Administrators'.
        status = item.SubmitterStatus,
        screenshotCount = item.ScreenshotCount,
        createdAt = item.CreatedAt,
        updatedAt = item.UpdatedAt,
        submitter = administrator ? new { id = item.OwnerUserId, displayName = item.SubmitterName, username = item.SubmitterUsername } : null,
        reviewState = administrator ? item.ReviewState : null,
        resolution = administrator ? item.Resolution : null,
        revision = administrator ? item.Revision : (long?)null,
        curation = administrator ? new { verdict = item.Verdict, summary = item.CurationSummary, jobKind = item.JobKind, jobState = item.JobState } : null,
        topicId = administrator ? item.TopicId : null,
    };

    /// <summary>The submitter sees what they sent and its status; the note and the review are the Administrators'.</summary>
    private static object DetailView(FeedbackDetailRecord detail, Guid viewer, bool administrator) => new
    {
        summary = SummaryView(detail.Summary, administrator),
        body = detail.Body,
        context = detail.ContextJson is null ? null : JsonNode.Parse(detail.ContextJson),
        adminNote = administrator ? detail.AdminNote : null,
        stateChangedBy = administrator ? detail.StateChangedByName : null,
        stateChangedAt = administrator ? detail.StateChangedAt : null,
        own = detail.Summary.OwnerUserId == viewer,
        screenshots = detail.Screenshots.Select(shot => new
        {
            id = shot.Id,
            ordinal = shot.Ordinal,
            width = shot.Width,
            height = shot.Height,
            byteLength = shot.ByteLength,
            url = $"/api/feedback/{detail.Summary.Id}/screenshots/{shot.Id}",
        }),
    };

    private static bool IsAdministrator(CurrentIdentity identity) => identity.User.Role == AccountRoles.Administrator;

    private static async Task<IResult> SubmitAsync(
        HttpRequest request, CurrentIdentity identity, FeedbackStore store, MediaMemoryGate memory, IConfiguration configuration,
        FeedbackCurationWakeSignal curation, CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType) return Refused(StatusCodes.Status400BadRequest, "invalid_request", "Feedback must be sent as multipart/form-data.");
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = FeedbackContract.MaximumRequestBytes;
        if (request.ContentLength is > FeedbackContract.MaximumRequestBytes) return TooLarge();
        // The form and the screenshots are held in memory together, so they share the media budget.
        var size = request.ContentLength ?? FeedbackContract.MaximumRequestBytes;
        using var lease = await memory.AcquireAsync(size, MediaMemoryGate.RequestWait, cancellationToken);
        if (lease is null)
        {
            request.HttpContext.Response.Headers.RetryAfter = MediaMemoryGate.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return Results.Json(new { error = memory.BusyMessage(size), code = NodeErrors.MediaBusy, retryable = true },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        IFormCollection form;
        try { form = await request.ReadFormAsync(cancellationToken); }
        catch (InvalidDataException) { return TooLarge(); }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge) { return TooLarge(); }
        try
        {
            if (form.Keys.Except(["category", "body", "context"], StringComparer.Ordinal).Any()
                || form.Keys.Any(key => form[key].Count != 1)
                || form.Files.Any(file => file.Name != "screenshots"))
                return Refused(StatusCodes.Status400BadRequest, "invalid_request", "Send one category, one body, an optional context and screenshots.");
            var category = FeedbackContract.Category(form["category"]);
            var body = FeedbackContract.Body(form["body"]);
            FeedbackContract.ScreenshotSet(form.Files.Select(file => file.Length).ToArray());
            var context = FeedbackContract.Context(form.TryGetValue("context", out var raw) ? raw.ToString() : null,
                configuration["Harness:SourceCommit"]);
            var screenshots = new List<FeedbackScreenshotUpload>(form.Files.Count);
            for (var index = 0; index < form.Files.Count; index++)
            {
                var file = form.Files[index];
                if (file.Length > FeedbackContract.MaximumScreenshotBytes)
                    throw new FeedbackValidationException("screenshot_too_large", $"Screenshot {index + 1} is larger than 1 MB.", "screenshots");
                var bytes = new byte[file.Length];
                await using (var stream = file.OpenReadStream())
                    await stream.ReadExactlyAsync(bytes, cancellationToken);
                var (content, width, height) = FeedbackContract.Screenshot(bytes, index);
                screenshots.Add(new(content, width, height));
            }
            var result = await store.SubmitAsync(identity.User.Id, category, body, context, screenshots, IsAdministrator(identity), cancellationToken);
            switch (result)
            {
                case FeedbackSubmission.Created created:
                    curation.Signal();
                    return Results.Created($"/api/feedback/{created.Feedback.Summary.Id}",
                        DetailView(created.Feedback, identity.User.Id, IsAdministrator(identity)));
                case FeedbackSubmission.RateLimited limited:
                    var seconds = (int)Math.Ceiling(limited.RetryAfter.TotalSeconds);
                    request.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                    return Refused(StatusCodes.Status429TooManyRequests, "feedback_rate_limited",
                        $"You have sent {FeedbackContract.RateLimit} feedback submissions in the last {FeedbackContract.RateWindow.TotalMinutes:0} minutes. "
                        + $"Try again in {Math.Max(1, (int)Math.Ceiling(limited.RetryAfter.TotalMinutes))} minute(s); your draft is kept.");
                case FeedbackSubmission.OverBudget over:
                    return Refused(StatusCodes.Status413PayloadTooLarge, "screenshot_storage_full",
                        $"Your feedback screenshots already use {over.StoredBytes / 1_048_576.0:0.#} MB of the {FeedbackContract.ScreenshotBudgetBytes / 1_048_576} MB each account may store. "
                        + "Send this feedback with fewer or no screenshots; your draft is kept.", "screenshots");
                default:
                    throw new InvalidOperationException("Unknown feedback submission result.");
            }
        }
        catch (FeedbackValidationException exception) { return Invalid(exception); }
    }

    private static int? PageSize(int? limit) => limit switch
    {
        null => FeedbackContract.DefaultPageSize,
        >= 1 and <= FeedbackContract.MaximumPageSize => limit,
        _ => null,
    };

    private static IResult PageView(FeedbackPage page, bool administrator) => Results.Ok(new
    {
        items = page.Items.Select(item => SummaryView(item, administrator)),
        nextBefore = page.NextBefore,
    });

    private static IResult InvalidLimit() =>
        Refused(StatusCodes.Status400BadRequest, "invalid_limit", $"limit must be between 1 and {FeedbackContract.MaximumPageSize}.", "limit");

    private static async Task<IResult> ListOwnAsync(Guid? before, int? limit, CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken)
    {
        if (PageSize(limit) is not { } size) return InvalidLimit();
        // The submitter's own list never carries Administrator fields, even for an Administrator.
        return PageView(await store.ListOwnAsync(identity.User.Id, before, size, cancellationToken), administrator: false);
    }

    private static async Task<IResult> ListAllAsync(
        string? category, string? state, Guid? before, int? limit, CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken)
    {
        if (PageSize(limit) is not { } size) return InvalidLimit();
        try
        {
            var page = await store.ListAllAsync(identity.User.Id,
                string.IsNullOrEmpty(category) ? null : FeedbackContract.Category(category),
                string.IsNullOrEmpty(state) ? null : FeedbackContract.ReviewState(state), before, size, cancellationToken);
            return PageView(page, administrator: true);
        }
        catch (FeedbackValidationException exception) { return Invalid(exception); }
    }

    /// <summary>The tab counts (Awaiting review is the badge) and whether curation can run.</summary>
    private static async Task<IResult> SummaryAsync(CurrentIdentity identity, FeedbackCurationStore curation, IProviderRegistryReader registry,
        ProviderAdapterCatalog adapters, ProviderOutageTracker outages, CancellationToken cancellationToken)
    {
        var counts = await curation.CountsAsync(identity.User.Id, cancellationToken);
        var readiness = await FeedbackCurationWorker.ReadinessAsync(registry, adapters, outages, identity.User.Id, cancellationToken);
        return Results.Ok(new
        {
            awaitingReview = counts.AwaitingReview,
            inDiscussion = counts.InDiscussion,
            ready = counts.Ready,
            declined = counts.Declined,
            topics = counts.Topics,
            failedJobs = counts.FailedJobs,
            pendingJobs = counts.PendingJobs,
            curation = new
            {
                configured = readiness.Configured,
                paused = readiness.Paused,
                reason = readiness.Reason,
                provider = readiness.Provider is { } provider ? new
                {
                    id = provider.Id,
                    name = provider.Name,
                    model = provider.Model,
                    leavesNetwork = FeedbackCurationProvider.LeavesNetwork(provider.BaseUrl?.OriginalString),
                } : null,
            },
        });
    }

    private static IResult NotFound() => Refused(StatusCodes.Status404NotFound, "not_found", "That feedback does not exist.");

    private static async Task<IResult> GetAsync(Guid feedbackId, CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken)
    {
        var detail = await store.GetAsync(identity.User.Id, feedbackId, cancellationToken);
        return detail is null ? NotFound() : Results.Ok(DetailView(detail, identity.User.Id, IsAdministrator(identity)));
    }

    private static async Task<IResult> ScreenshotAsync(
        Guid feedbackId, Guid screenshotId, HttpResponse response, CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken)
    {
        var content = await store.ReadScreenshotAsync(identity.User.Id, feedbackId, screenshotId, cancellationToken);
        if (content is null) return NotFound();
        // Another account's screenshot an Administrator opened must not stay in a shared cache, nor be sniffed as anything but PNG.
        response.Headers.CacheControl = "private, no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(content, "image/png", $"feedback-{feedbackId:N}-{screenshotId:N}.png", enableRangeProcessing: false);
    }

    // ---- The review (Administrators) ------------------------------------------------------------------------------

    private static JsonNode? Json(string? json) => json is null ? null : JsonNode.Parse(json);

    private static object JobView(FeedbackCurationJob job) => new
    {
        id = job.Id,
        kind = job.Kind,
        state = job.State,
        attempts = job.Attempts,
        availableAt = job.AvailableAt,
        lastError = job.LastError,
    };

    private static async Task<IResult> ReviewAsync(Guid feedbackId, CurrentIdentity identity, FeedbackCurationStore curation, CancellationToken cancellationToken)
    {
        var review = await curation.ReviewAsync(identity.User.Id, feedbackId, cancellationToken);
        if (review is null) return NotFound();
        return Results.Ok(new
        {
            messages = review.Messages.Select(message => new
            {
                id = message.Id,
                sequence = message.Sequence,
                kind = message.Kind,
                author = message.AuthorUserId is { } author ? new { id = author, displayName = message.AuthorName } : null,
                body = message.Body,
                analysis = Json(message.AnalysisJson),
                provider = message.ProviderName,
                model = message.ProviderModel,
                steps = message.Steps,
                promptTokens = message.PromptTokens,
                completionTokens = message.CompletionTokens,
                createdAt = message.CreatedAt,
            }),
            jobs = review.Jobs.Select(JobView),
            topic = review.TopicId is { } topic ? new { id = topic, title = review.TopicTitle } : null,
            direction = review.Direction,
            declineReason = review.DeclineReason,
            readySequence = review.ReadySequence,
            revision = review.Revision,
        });
    }

    private static IResult ActionResult(FeedbackReviewAction result) => result switch
    {
        FeedbackReviewAction.Done done => Results.Ok(new { revision = done.Revision }),
        FeedbackReviewAction.NotFound => NotFound(),
        FeedbackReviewAction.Conflict conflict => Results.Json(new
        {
            error = "This feedback changed after you opened it (another Administrator or a curator reply). Reload it and try again.",
            code = "revision_conflict",
            currentRevision = conflict.CurrentRevision,
        }, statusCode: StatusCodes.Status409Conflict),
        FeedbackReviewAction.Refused refused => Refused(StatusCodes.Status409Conflict, refused.Code, refused.Message),
        _ => throw new InvalidOperationException("Unknown review result."),
    };

    private static async Task<IResult> ActAsync(Func<Task<FeedbackReviewAction>> action, FeedbackCurationWakeSignal? wake = null)
    {
        try
        {
            var result = await action();
            if (result is FeedbackReviewAction.Done) wake?.Signal();
            return ActionResult(result);
        }
        catch (FeedbackValidationException exception) { return Invalid(exception); }
    }

    private static Task<IResult> NoteAsync(Guid feedbackId, NoteRequest request, CurrentIdentity identity, FeedbackCurationStore curation, CancellationToken cancellationToken) =>
        ActAsync(() => curation.UpdateNoteAsync(identity.User.Id, feedbackId, FeedbackContract.AdminNote(request.AdminNote), request.ExpectedRevision, cancellationToken));

    private static async Task<IResult> MessageAsync(Guid feedbackId, MessageRequest request, CurrentIdentity identity, FeedbackCurationStore curation,
        IProviderRegistryReader registry, ProviderAdapterCatalog adapters, ProviderOutageTracker outages, FeedbackCurationWakeSignal wake,
        CancellationToken cancellationToken)
    {
        // A message asks the curator for a reply: refused while nothing can answer it.
        var readiness = await FeedbackCurationWorker.ReadinessAsync(registry, adapters, outages, identity.User.Id, cancellationToken);
        if (!readiness.Configured) return Refused(StatusCodes.Status409Conflict, "curation_not_configured", readiness.Reason!);
        return await ActAsync(() => curation.PostMessageAsync(identity.User.Id, feedbackId,
            FeedbackContract.RequiredText(request.Text, FeedbackContract.MaximumMessageLength, "text", "message", "message"), request.ExpectedRevision,
            cancellationToken), wake);
    }

    private static Task<IResult> ReadyAsync(Guid feedbackId, ReadyRequest request, CurrentIdentity identity, FeedbackCurationStore curation,
        FeedbackCurationWakeSignal wake, CancellationToken cancellationToken) =>
        ActAsync(() => curation.MarkReadyAsync(identity.User.Id, feedbackId,
            FeedbackContract.RequiredText(request.Direction, FeedbackContract.MaximumDirectionLength, "direction", "direction", "direction"),
            request.ExpectedRevision, cancellationToken), wake);

    private static Task<IResult> DeclineAsync(Guid feedbackId, DeclineRequest request, CurrentIdentity identity, FeedbackCurationStore curation,
        CancellationToken cancellationToken) =>
        ActAsync(() => curation.DeclineAsync(identity.User.Id, feedbackId,
            FeedbackContract.OptionalText(request.Reason, FeedbackContract.MaximumDeclineReasonLength, "reason", "reason", "reason"),
            request.ExpectedRevision, cancellationToken));

    private static Task<IResult> ReopenAsync(Guid feedbackId, ReopenRequest request, CurrentIdentity identity, FeedbackCurationStore curation,
        CancellationToken cancellationToken) =>
        ActAsync(() => curation.ReopenAsync(identity.User.Id, feedbackId, request.ExpectedRevision, cancellationToken));

    private static async Task<IResult> RetryAsync(Guid jobId, CurrentIdentity identity, FeedbackCurationStore curation, FeedbackCurationWakeSignal wake,
        CancellationToken cancellationToken)
    {
        if (!await curation.RetryAsync(identity.User.Id, jobId, cancellationToken))
            return Refused(StatusCodes.Status404NotFound, "not_found", "No failed curation job has that id.");
        wake.Signal();
        return Results.NoContent();
    }

    // ---- The overview (Administrators) ----------------------------------------------------------------------------

    private static object TopicView(FeedbackTopicRecord topic) => new
    {
        id = topic.Id,
        status = topic.Status,
        version = topic.Version,
        revision = topic.Revision,
        content = topic.Content,
        priority = topic.Priority,
        reports = topic.Members.Count,
        firstReport = topic.FirstReport,
        lastReport = topic.LastReport,
        stale = topic.Stale,
        createdAt = topic.CreatedAt,
        updatedAt = topic.UpdatedAt,
        members = topic.Members.Select(member => new
        {
            feedbackId = member.FeedbackId,
            category = member.Category,
            excerpt = member.Excerpt,
            // The Administrator's direction, verbatim from Mark ready: never model output.
            direction = member.Direction,
            contribution = member.Contribution,
            submitter = member.SubmitterName,
            screenshotCount = member.ScreenshotCount,
            createdAt = member.CreatedAt,
            joinedAt = member.JoinedAt,
        }),
    };

    private static async Task<IResult> TopicsAsync(CurrentIdentity identity, FeedbackCurationStore curation, CancellationToken cancellationToken) =>
        Results.Ok(new { topics = (await curation.TopicsAsync(identity.User.Id, cancellationToken)).Select(TopicView) });

    private static async Task<IResult> TopicAsync(Guid topicId, CurrentIdentity identity, FeedbackCurationStore curation, CancellationToken cancellationToken)
    {
        if (await curation.TopicAsync(identity.User.Id, topicId, cancellationToken) is not { } found)
            return Refused(StatusCodes.Status404NotFound, "not_found", "That topic does not exist.");
        return Results.Ok(new
        {
            topic = TopicView(found.Topic),
            retiredAt = found.Topic.RetiredAt,
            mergedInto = found.Topic.MergedInto,
            versions = found.Versions.Select(version => new
            {
                version = version.Version,
                origin = version.Origin,
                content = version.Content,
                memberIds = version.MemberIds,
                feedbackId = version.FeedbackId,
                createdAt = version.CreatedAt,
            }),
        });
    }

    private static IResult TopicResult(FeedbackCurationStore.TopicAction result, object? done = null) => result switch
    {
        FeedbackCurationStore.TopicAction.Done => done is null ? Results.NoContent() : Results.Ok(done),
        FeedbackCurationStore.TopicAction.NotFound => Refused(StatusCodes.Status404NotFound, "not_found", "That topic does not exist or was merged."),
        FeedbackCurationStore.TopicAction.Conflict conflict => Results.Json(new
        {
            error = "This topic changed after you opened it. Reload it and try again.",
            code = "revision_conflict",
            currentRevision = conflict.CurrentRevision,
        }, statusCode: StatusCodes.Status409Conflict),
        FeedbackCurationStore.TopicAction.Refused refused => Refused(StatusCodes.Status409Conflict, refused.Code, refused.Message),
        _ => throw new InvalidOperationException("Unknown topic result."),
    };

    private static async Task<IResult> TopicStatusAsync(Guid topicId, TopicStatusRequest request, CurrentIdentity identity, FeedbackCurationStore curation,
        CancellationToken cancellationToken)
    {
        try
        {
            return TopicResult(await curation.SetTopicStatusAsync(identity.User.Id, topicId, FeedbackContract.TopicStatus(request.Status),
                request.ExpectedRevision, cancellationToken));
        }
        catch (FeedbackValidationException exception) { return Invalid(exception); }
    }

    private static async Task<IResult> MergeAsync(Guid topicId, MergeRequest request, CurrentIdentity identity, FeedbackCurationStore curation,
        FeedbackCurationWakeSignal wake, CancellationToken cancellationToken)
    {
        var result = await curation.MergeTopicsAsync(identity.User.Id, topicId, request.TopicIds ?? [], cancellationToken);
        if (result is FeedbackCurationStore.TopicAction.Done) wake.Signal();
        return TopicResult(result);
    }

    private static async Task<IResult> SplitAsync(Guid topicId, SplitRequest request, CurrentIdentity identity, FeedbackCurationStore curation,
        FeedbackCurationWakeSignal wake, CancellationToken cancellationToken)
    {
        var (result, created) = await curation.SplitTopicAsync(identity.User.Id, topicId, request.FeedbackIds ?? [], cancellationToken);
        if (result is FeedbackCurationStore.TopicAction.Done) wake.Signal();
        return TopicResult(result, new { topicId = created });
    }

    private static async Task<IResult> RefreshAsync(CurrentIdentity identity, FeedbackCurationStore curation, FeedbackCurationWakeSignal wake,
        CancellationToken cancellationToken)
    {
        await curation.RequestRefreshAsync(identity.User.Id, cancellationToken);
        wake.Signal();
        return Results.Accepted();
    }
}
