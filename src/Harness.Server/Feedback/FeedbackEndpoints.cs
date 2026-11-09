using System.Globalization;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// Feedback (docs/design/feedback.md, docs/api.md#feedback). Any account submits and reads its own; an Administrator also
/// lists everyone's and changes status and note. The detail and screenshot routes serve whatever row-level security lets
/// the caller read, so they are the same route for both; anything else answers as absent.
/// </summary>
internal static class FeedbackEndpoints
{
    internal sealed record UpdateRequest(string? Status, Guid? DuplicateOf, string? AdminNote,
        [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);

    internal static void MapFeedback(this WebApplication app)
    {
        app.MapPost("/api/feedback", SubmitAsync).DisableAntiforgery();
        app.MapGet("/api/feedback", ListOwnAsync);
        app.MapGet("/api/feedback/{feedbackId:guid}", GetAsync);
        app.MapGet("/api/feedback/{feedbackId:guid}/screenshots/{screenshotId:guid}", ScreenshotAsync);
        app.MapGet("/api/admin/feedback", ListAllAsync).RequireAdministrator();
        app.MapGet("/api/admin/feedback/summary", SummaryAsync).RequireAdministrator();
        app.MapPut("/api/admin/feedback/{feedbackId:guid}", UpdateAsync).RequireAdministrator();
    }

    private static IResult Refused(int status, string code, string message, string? field = null) =>
        Results.Json(new { error = message, code, field }, statusCode: status);

    private static IResult Invalid(FeedbackValidationException exception) =>
        Refused(exception.Code is "screenshot_too_large" or "screenshots_too_large" ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest,
            exception.Code, exception.Message, exception.Field);

    private static IResult TooLarge() => Refused(StatusCodes.Status413PayloadTooLarge, "screenshots_too_large",
        "Feedback with its screenshots may total at most 16 MB (1 MB per screenshot).", "screenshots");

    private static object SummaryView(FeedbackSummaryRecord item, bool administrator) => new
    {
        id = item.Id,
        category = item.Category,
        excerpt = item.Excerpt,
        status = item.Status,
        screenshotCount = item.ScreenshotCount,
        createdAt = item.CreatedAt,
        updatedAt = item.UpdatedAt,
        // Who sent it and the duplicate link (which may name another account's submission) are an Administrator's.
        submitter = administrator ? new { id = item.OwnerUserId, displayName = item.SubmitterName, username = item.SubmitterUsername } : null,
        duplicateOf = administrator ? item.DuplicateOf : null,
        revision = administrator ? item.Revision : (long?)null,
    };

    /// <summary>The submitter sees what they sent and its status; the note and the status history are the Administrators'.</summary>
    private static object DetailView(FeedbackDetailRecord detail, Guid viewer, bool administrator)
    {
        return new
        {
            summary = SummaryView(detail.Summary, administrator),
            body = detail.Body,
            context = detail.ContextJson is null ? null : System.Text.Json.Nodes.JsonNode.Parse(detail.ContextJson),
            adminNote = administrator ? detail.AdminNote : null,
            statusChangedBy = administrator ? detail.StatusChangedByName : null,
            statusChangedAt = administrator ? detail.StatusChangedAt : null,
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
    }

    private static bool IsAdministrator(CurrentIdentity identity) => identity.User.Role == AccountRoles.Administrator;

    private static async Task<IResult> SubmitAsync(
        HttpRequest request, CurrentIdentity identity, FeedbackStore store, MediaMemoryGate memory, IConfiguration configuration,
        CancellationToken cancellationToken)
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
            var result = await store.SubmitAsync(identity.User.Id, category, body, context, screenshots, cancellationToken);
            switch (result)
            {
                case FeedbackSubmission.Created created:
                    return Results.Created($"/api/feedback/{created.Feedback.Summary.Id}",
                        DetailView(created.Feedback, identity.User.Id, IsAdministrator(identity)));
                case FeedbackSubmission.RateLimited limited:
                    var seconds = (int)Math.Ceiling(limited.RetryAfter.TotalSeconds);
                    request.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                    return Refused(StatusCodes.Status429TooManyRequests, "feedback_rate_limited",
                        $"You have sent {FeedbackContract.RateLimit} feedback submissions in the last {FeedbackContract.RateWindow.TotalMinutes:0} minutes. "
                        + $"Try again in {Math.Max(1, (int)Math.Ceiling(limited.RetryAfter.TotalMinutes))} minute(s); your draft is kept.");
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

    private static IResult PageView(FeedbackPage page, bool administrator, long? newCount = null) => Results.Ok(new
    {
        items = page.Items.Select(item => SummaryView(item, administrator)),
        nextBefore = page.NextBefore,
        newCount,
    });

    private static async Task<IResult> ListOwnAsync(Guid? before, int? limit, CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken)
    {
        if (PageSize(limit) is not { } size)
            return Refused(StatusCodes.Status400BadRequest, "invalid_limit", $"limit must be between 1 and {FeedbackContract.MaximumPageSize}.", "limit");
        // The submitter's own list never carries Administrator fields, even for an Administrator.
        return PageView(await store.ListOwnAsync(identity.User.Id, before, size, cancellationToken), administrator: false);
    }

    private static async Task<IResult> ListAllAsync(
        string? category, string? status, Guid? before, int? limit, CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken)
    {
        if (PageSize(limit) is not { } size)
            return Refused(StatusCodes.Status400BadRequest, "invalid_limit", $"limit must be between 1 and {FeedbackContract.MaximumPageSize}.", "limit");
        try
        {
            var page = await store.ListAllAsync(identity.User.Id,
                string.IsNullOrEmpty(category) ? null : FeedbackContract.Category(category),
                string.IsNullOrEmpty(status) ? null : FeedbackContract.Status(status), before, size, cancellationToken);
            return PageView(page, administrator: true, await store.CountNewAsync(identity.User.Id, cancellationToken));
        }
        catch (FeedbackValidationException exception) { return Invalid(exception); }
    }

    private static async Task<IResult> SummaryAsync(CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken) =>
        Results.Ok(new { newCount = await store.CountNewAsync(identity.User.Id, cancellationToken) });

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

    private static async Task<IResult> UpdateAsync(
        Guid feedbackId, UpdateRequest request, CurrentIdentity identity, FeedbackStore store, CancellationToken cancellationToken)
    {
        try
        {
            var status = FeedbackContract.Status(request.Status);
            var note = FeedbackContract.AdminNote(request.AdminNote);
            return await store.UpdateAsync(identity.User.Id, feedbackId, status, request.DuplicateOf, note, request.ExpectedRevision, cancellationToken) switch
            {
                FeedbackUpdate.Updated updated => Results.Ok(DetailView(updated.Feedback, identity.User.Id, administrator: true)),
                FeedbackUpdate.NotFound => NotFound(),
                FeedbackUpdate.Conflict conflict => Results.Json(new
                {
                    error = "Someone else changed this feedback after you opened it. Reload it and apply your change again.",
                    code = "revision_conflict",
                    currentRevision = conflict.CurrentRevision,
                }, statusCode: StatusCodes.Status409Conflict),
                _ => throw new InvalidOperationException("Unknown feedback update result."),
            };
        }
        catch (FeedbackValidationException exception) { return Invalid(exception); }
    }
}
