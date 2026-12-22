using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>A refused submission or update: a stable code, the message the user sees, and the field it concerns.</summary>
internal sealed class FeedbackValidationException(string code, string message, string? field = null) : Exception(message)
{
    internal string Code { get; } = code;
    internal string? Field { get; } = field;
}

/// <summary>
/// What feedback accepts (docs/design/feedback.md section 2). The server's checks are authoritative; the web client
/// applies the same limits (web/src/feedback.ts) only to explain a refusal before sending.
/// </summary>
internal static class FeedbackContract
{
    /// <summary>Stable lowercase codes, in the order the form offers them.</summary>
    internal static readonly string[] Categories = ["bug", "enhancement", "other"];

    /// <summary>
    /// The Administrators' workflow (docs/design/feedback.md section 7): a new submission awaits review; an Administrator's
    /// first message opens the discussion; Mark ready freezes the agreed result into the overview; Decline keeps it out.
    /// Only an Administrator's action changes it.
    /// </summary>
    internal static readonly string[] ReviewStates = ["awaiting_review", "in_discussion", "ready", "declined"];

    /// <summary>An overview topic's decision. Set on a topic by an Administrator, it is copied onto every ready member.</summary>
    internal static readonly string[] TopicStatuses = ["open", "planned", "done", "declined"];
    internal static readonly string[] Resolutions = ["planned", "done", "declined"];

    /// <summary>What a submitter sees: Received, then Under review, then Planned, Done or Declined.</summary>
    internal static readonly string[] SubmitterStatuses = ["received", "under_review", "planned", "done", "declined"];

    internal static readonly string[] MessageKinds = ["triage", "administrator", "curator", "ready", "declined", "reopened"];
    internal static readonly string[] JobKinds = ["triage", "reply", "overview", "refresh"];

    /// <summary>The submitter's status, from the review state and the topic's decision (SQL over feedback <paramref name="f"/>).</summary>
    internal static string SubmitterStatusSql(string f) =>
        $"CASE WHEN {f}.review_state = 'declined' THEN 'declined' WHEN {f}.resolution IS NOT NULL THEN {f}.resolution "
        + $"WHEN {f}.review_state = 'awaiting_review' THEN 'received' ELSE 'under_review' END";

    /// <summary>UTF-16 code units after trimming: a long, detailed report with logs pasted in, not a document.</summary>
    internal const int MaximumBodyLength = 20_000;
    internal const int MaximumAdminNoteLength = 4_000;
    /// <summary>An Administrator's message in a review thread: a direction or question, not a document.</summary>
    internal const int MaximumMessageLength = 8_000;
    /// <summary>The direction frozen at Mark ready, carried verbatim onto the topic card.</summary>
    internal const int MaximumDirectionLength = 4_000;
    internal const int MaximumDeclineReasonLength = 2_000;
    /// <summary>A review thread's messages, events included: far beyond any real discussion, a bound on a runaway one.</summary>
    internal const int MaximumThreadMessages = 400;
    /// <summary>
    /// A non-Administrator's stored screenshots across all their feedback (owner decision 2026-11-09). 256 MiB is sixteen
    /// submissions at the 16 MB maximum, or several hundred typical half-megabyte captures: room for every genuine report,
    /// while one account cannot fill the database (the rate limit alone allows 160 MB per ten minutes). Administrators are
    /// exempt; deleting feedback is not possible, so the budget is lifetime unless an account is deleted.
    /// </summary>
    internal const long ScreenshotBudgetBytes = 256L * 1024 * 1024;
    internal const int MaximumScreenshotBytes = 1_048_576;
    internal const int MaximumTotalScreenshotBytes = 16_777_216;
    /// <summary>The total divided by the per-file limit: the count the owner's limits imply.</summary>
    internal const int MaximumScreenshots = MaximumTotalScreenshotBytes / MaximumScreenshotBytes;
    /// <summary>The bound media inputs already use (AttachmentTools source images): a 1 MiB PNG cannot claim a decoding bomb.</summary>
    internal const int MaximumScreenshotSide = 16_384;
    internal const ulong MaximumScreenshotPixels = 64UL * 1024 * 1024;
    /// <summary>The context form field as sent; the stored object adds the server's version.</summary>
    internal const int MaximumContextBytes = 4_096;
    internal const int MaximumStoredContextBytes = 8_192;
    /// <summary>
    /// The multipart request: every screenshot at its limit plus the text fields (a 20,000-character body is at most
    /// 80,000 UTF-8 bytes) and multipart framing. Anything larger is refused before it is read.
    /// </summary>
    internal const long MaximumRequestBytes = MaximumTotalScreenshotBytes + 256 * 1024;

    /// <summary>Submissions per account in <see cref="RateWindow"/>: enough for a burst of genuine reports, not a flood.</summary>
    internal const int RateLimit = 10;
    internal static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(10);

    internal const int DefaultPageSize = 50;
    internal const int MaximumPageSize = 100;

    internal static string SqlList(IEnumerable<string> values) => string.Join(", ", values.Select(value => $"'{value}'"));

    internal static string Category(string? value) =>
        value is not null && Categories.Contains(value, StringComparer.Ordinal) ? value
            : throw new FeedbackValidationException("invalid_category", "Choose a category: Bug, Enhancement or Other.", "category");

    internal static string ReviewState(string? value) =>
        value is not null && ReviewStates.Contains(value, StringComparer.Ordinal) ? value
            : throw new FeedbackValidationException("invalid_state", $"State must be one of: {string.Join(", ", ReviewStates)}.", "state");

    internal static string TopicStatus(string? value) =>
        value is not null && TopicStatuses.Contains(value, StringComparer.Ordinal) ? value
            : throw new FeedbackValidationException("invalid_status", $"Status must be one of: {string.Join(", ", TopicStatuses)}.", "status");

    /// <summary>Required text an Administrator writes (a message or a direction): trimmed, bounded, no NUL.</summary>
    internal static string RequiredText(string? value, int maximum, string field, string code, string what)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0) throw new FeedbackValidationException($"{code}_required", $"Write the {what}.", field);
        return BoundedText(text, maximum, field, code, what);
    }

    /// <summary>Optional text: empty is none.</summary>
    internal static string? OptionalText(string? value, int maximum, string field, string code, string what)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : BoundedText(text, maximum, field, code, what);
    }

    private static string BoundedText(string text, int maximum, string field, string code, string what)
    {
        if (text.Length > maximum)
            throw new FeedbackValidationException($"{code}_too_long", $"The {what} may be at most {maximum:N0} characters.", field);
        if (text.Contains('\0')) throw new FeedbackValidationException($"invalid_{code}", $"The {what} cannot contain NUL characters.", field);
        return text;
    }

    internal static string Body(string? value)
    {
        var body = value?.Trim() ?? "";
        if (body.Length == 0) throw new FeedbackValidationException("body_required", "Describe your feedback.", "body");
        if (body.Length > MaximumBodyLength)
            throw new FeedbackValidationException("body_too_long", $"Feedback may be at most {MaximumBodyLength:N0} characters.", "body");
        if (body.Contains('\0')) throw new FeedbackValidationException("invalid_body", "Feedback cannot contain NUL characters.", "body");
        return body;
    }

    /// <summary>An empty note clears it.</summary>
    internal static string? AdminNote(string? value) => OptionalText(value, MaximumAdminNoteLength, "adminNote", "note", "note");

    /// <summary>
    /// One screenshot as uploaded: a static PNG within the size and dimension limits, returned without its ancillary
    /// chunks. Checked by content, never by the declared type or file name.
    /// </summary>
    internal static (byte[] Content, int Width, int Height) Screenshot(byte[] content, int index)
    {
        var label = $"Screenshot {index + 1}";
        if (content.Length == 0) throw new FeedbackValidationException("invalid_screenshot", $"{label} is empty.", "screenshots");
        if (content.Length > MaximumScreenshotBytes)
            throw new FeedbackValidationException("screenshot_too_large", $"{label} is larger than 1 MB.", "screenshots");
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!content.AsSpan().StartsWith(signature))
            throw new FeedbackValidationException("screenshot_not_png", $"{label} is not a PNG image. Only PNG screenshots are accepted.", "screenshots");
        uint width = 0, height = 0;
        try
        {
            var sanitized = GeneratedImageSanitizer.SanitizeUploadedPng(content, (w, h) =>
            {
                if (w == 0 || h == 0 || w > MaximumScreenshotSide || h > MaximumScreenshotSide || (ulong)w * h > MaximumScreenshotPixels)
                    throw new FeedbackValidationException("screenshot_dimensions",
                        $"{label} is {w}×{h} pixels; screenshots may be at most {MaximumScreenshotSide} pixels per side and 64 megapixels.", "screenshots");
                (width, height) = (w, h);
            });
            return (sanitized, (int)width, (int)height);
        }
        catch (ProviderProtocolException)
        {
            throw new FeedbackValidationException("invalid_screenshot", $"{label} is not a valid static PNG image (damaged, truncated or animated).", "screenshots");
        }
    }

    internal static void ScreenshotSet(IReadOnlyCollection<long> lengths)
    {
        if (lengths.Count > MaximumScreenshots)
            throw new FeedbackValidationException("too_many_screenshots", $"Attach at most {MaximumScreenshots} screenshots.", "screenshots");
        if (lengths.Sum() > MaximumTotalScreenshotBytes)
            throw new FeedbackValidationException("screenshots_too_large", "Screenshots may total at most 16 MB.", "screenshots");
    }

    /// <summary>
    /// The optional diagnostic context the submitter saw and kept: a JSON object with only the known fields, each typed
    /// and bounded, rebuilt here so nothing else is stored. The server adds its own version (configuration
    /// <c>Harness:SourceCommit</c>, the deployed source commit) when it knows it.
    /// </summary>
    internal static string? Context(string? json, string? harnessVersion)
    {
        if (string.IsNullOrEmpty(json)) return null;
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaximumContextBytes) throw InvalidContext("is too large");
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false }); }
        // A name that escapes half a surrogate pair is no JSON this can hold either.
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { throw InvalidContext("is not JSON"); }
        if (parsed is not JsonObject source) throw InvalidContext("is not an object");
        var context = new JsonObject();
        foreach (var (key, value) in source)
        {
            switch (key)
            {
                case "route": context[key] = Text(value, key, 512); break;
                case "view": context[key] = Text(value, key, 64); break;
                case "userAgent": context[key] = Text(value, key, 512); break;
                case "theme": context[key] = Text(value, key, 32); break;
                case "timestamp":
                    if (!DateTimeOffset.TryParse(Text(value, key, 64), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out var stamp)) throw InvalidContext("timestamp is not a date");
                    context[key] = stamp.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "devicePixelRatio":
                    var ratio = Number(value, key);
                    if (ratio is not (> 0 and <= 16)) throw InvalidContext("devicePixelRatio is out of range");
                    context[key] = Math.Round(ratio, 4);
                    break;
                case "viewport":
                    if (value is not JsonObject viewport || viewport.Count != 2) throw InvalidContext("viewport must have a width and a height");
                    context[key] = new JsonObject { ["width"] = Dimension(viewport["width"]), ["height"] = Dimension(viewport["height"]) };
                    break;
                default: throw InvalidContext($"has an unknown field ({(key.Length <= 40 ? key : key[..40])})");
            }
        }
        if (!string.IsNullOrWhiteSpace(harnessVersion))
        {
            var version = harnessVersion.Trim();
            context["harnessVersion"] = version.Length <= 64 ? version : version[..64];
        }
        return context.ToJsonString();
    }

    private static FeedbackValidationException InvalidContext(string reason) => new("invalid_context", $"The diagnostic context {reason}.", "context");

    /// <summary>The node's string, or null when it is no string or escapes half a surrogate pair, which decodes to no text.</summary>
    internal static string? JsonText(JsonNode? node)
    {
        try { return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null; }
        catch (InvalidOperationException) { return null; }
    }

    private static string Text(JsonNode? value, string key, int maximum)
    {
        if (JsonText(value) is not { } result) throw InvalidContext($"{key} is not text");
        if (result.Length > maximum || result.Any(char.IsControl)) throw InvalidContext($"{key} is too long or has control characters");
        return result;
    }

    private static double Number(JsonNode? value, string key) =>
        value is JsonValue number && number.TryGetValue<double>(out var result) && double.IsFinite(result) ? result
            : throw InvalidContext($"{key} is not a number");

    private static int Dimension(JsonNode? value)
    {
        var number = Number(value, "viewport");
        return number is >= 0 and <= 100_000 && number == Math.Floor(number) ? (int)number : throw InvalidContext("viewport is out of range");
    }
}
