using System.Text.Json;

internal static class CronTools
{
    internal const string ListName = "cron_list";
    internal const string EditName = "cron_edit";
    internal const int DefaultLimit = 20;
    internal const int MaxLimit = 50;
    internal const int MaxOffset = 10_000;
    internal const int MaxPromptLength = 20_000;
    internal const int PromptPreviewLength = 240;
    // What cron_list shows of one job's past: its last runs, the newest reply at length and the older ones as a glimpse.
    internal const int ListedRuns = 5;
    internal const int NewestReplyLength = 4_000;
    internal const int OlderReplyLength = 300;
    private const int MaxArgumentsLength = 24_000;

    internal static readonly HarnessToolDefinition ListToolDefinition = new(
        ListName,
        "Inspect schedules/IDs/revisions: call it when asked what is scheduled or how a job went, and before " +
        "edits or removals; the conversation does not show the schedule. job_id alone: full definition and the " +
        "last runs with status, error and reply; else follow next_offset when has_more. limit 1..50 (20 default), " +
        "offset 0..10000.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                job_id = new { type = "string", description = "UUID from cron_list; omit to list jobs." },
                limit = new { type = "integer", minimum = 1, maximum = MaxLimit },
                offset = new { type = "integer", minimum = 0, maximum = MaxOffset }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition EditToolDefinition = new(
        EditName,
        "Schedule requested recurring work (\"remind us every hour\", \"every weekday at 9 post ...\"), or a separate " +
        "one-shot job; nothing is scheduled, changed or cancelled unless you call this. create: prompt + " +
        "interval_seconds (first run after one interval, or at first_run_at) or at (+ days) for a clock time; " +
        "no job_id/revision. Each run's final reply is posted here while this text channel or web conversation " +
        "exists; otherwise it stays in the Cron view. Inherits " +
        "provider/model/thinking. Other actions: copy job_id + revision (as expected_revision) from cron_list, " +
        "re-read conflicts. edit sends changes only; remove, pause, resume, run_now send nothing else.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "create", "edit", "remove", "pause", "resume", "run_now" } },
                job_id = new { type = "string", description = "All but create: UUID from cron_list." },
                expected_revision = new { type = "integer", minimum = 0, description = "All but create: the job's revision from cron_list." },
                prompt = new { type = "string", minLength = 1, maxLength = MaxPromptLength },
                interval_seconds = new { type = "integer", minimum = CronSchedule.MinimumIntervalSeconds, maximum = CronSchedule.MaximumIntervalSeconds, description = "Seconds between runs, e.g. 1800 every 30 minutes, 3600 hourly." },
                at = new { type = "string", description = "Clock time HH:MM (24h, your status snapshot's zone) instead of interval_seconds, e.g. 09:00." },
                days = new { type = "string", description = "With at: daily (default), weekdays, or mon,wed,fri." },
                first_run_at = new { type = "string", description = "With interval_seconds: first run, on your status snapshot's clock: YYYY-MM-DDTHH:MM:SS, no Z." },
                deliver = new { type = "boolean", description = "false keeps replies in the Cron view instead of posting them here." },
                max_run_duration_seconds = new { type = "integer", description = $"Run deadline {CronSchedule.MinimumRunDurationSeconds}..{CronSchedule.MaximumRunDurationSeconds} whole seconds, not the schedule interval. create default 3600; edit omission preserves the current value." },
                isolated = new { type = "boolean", description = "create default false; true gives each occurrence separate context. edit omission preserves the current value." },
                one_shot = new { type = "boolean", description = $"create default false; true runs once, then the finished job stays in cron_list for {CronJobStore.FinishedOneShotDays} days. edit omission preserves the current value." }
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    // Central argument-name aliases (alias -> canonical top-level property); the
    // normalizer applies one only to a tool whose schema declares the canonical name.
    // cron_list reports each job's concurrency token as `revision`; copying that name
    // into cron_edit has exactly one meaning and cannot widen what the guard admits.
    internal static readonly IReadOnlyDictionary<string, string> ArgumentAliases =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["revision"] = "expected_revision" };

    internal static bool IsKnown(string name) => name is ListName or EditName;

    internal static bool TryParseListArguments(
        string json,
        out ListArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (var parsedDocument = document!)
        {
            if (!TryValidateProperties(
                    parsedDocument.RootElement,
                    ["job_id", "limit", "offset"],
                    ListName,
                    out error))
                return false;

            Guid? jobId = null;
            if (parsedDocument.RootElement.TryGetProperty("job_id", out var jobIdValue))
            {
                if (jobIdValue.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(jobIdValue.GetString(), "D", out var parsedJobId)
                    || parsedJobId == Guid.Empty)
                {
                    error = "cron_list job_id must be a canonical non-empty UUID.";
                    return false;
                }
                jobId = parsedJobId;
            }

            var limit = DefaultLimit;
            if (parsedDocument.RootElement.TryGetProperty("limit", out var limitValue)
                && (limitValue.ValueKind != JsonValueKind.Number
                    || !limitValue.TryGetInt32(out limit)
                    || limit is < 1 or > MaxLimit))
            {
                error = $"cron_list limit must be an integer from 1 to {MaxLimit}.";
                return false;
            }

            var offset = 0;
            if (parsedDocument.RootElement.TryGetProperty("offset", out var offsetValue)
                && (offsetValue.ValueKind != JsonValueKind.Number
                    || !offsetValue.TryGetInt32(out offset)
                    || offset is < 0 or > MaxOffset))
            {
                error = $"cron_list offset must be an integer from 0 to {MaxOffset}.";
                return false;
            }
            if (jobId is not null && (offset != 0 || parsedDocument.RootElement.TryGetProperty("limit", out _)))
            {
                error = "cron_list job_id cannot be combined with limit or offset.";
                return false;
            }

            arguments = new(jobId, limit, offset);
            return true;
        }
    }

    internal static bool TryParseEditArguments(
        string json,
        out EditArguments? arguments,
        out string? error,
        InstanceTimeZone.Value? timeZone = null)
    {
        arguments = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (var parsedDocument = document!)
        {
            var root = parsedDocument.RootElement;
            if (!TryValidateProperties(
                    root,
                    ["action", "job_id", "expected_revision", "prompt", "interval_seconds",
                        "max_run_duration_seconds", "isolated", "one_shot", "at", "days", "first_run_at", "deliver"],
                    EditName,
                    out error))
                return false;
            if (!root.TryGetProperty("action", out var actionValue)
                || actionValue.ValueKind != JsonValueKind.String
                || actionValue.GetString() is not ("create" or "edit" or "remove" or "pause" or "resume" or "run_now"))
            {
                error = "cron_edit action must be exactly 'create', 'edit', 'remove', 'pause', 'resume' or 'run_now'.";
                return false;
            }
            var action = actionValue.GetString()!;

            Guid? jobId = null;
            if (root.TryGetProperty("job_id", out var jobIdValue))
            {
                if (jobIdValue.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(jobIdValue.GetString(), "D", out var parsedJobId)
                    || parsedJobId == Guid.Empty)
                {
                    error = "cron_edit job_id must be a canonical non-empty UUID.";
                    return false;
                }
                jobId = parsedJobId;
            }

            long? expectedRevision = null;
            if (root.TryGetProperty("expected_revision", out var revisionValue))
            {
                if (revisionValue.ValueKind != JsonValueKind.Number
                    || !revisionValue.TryGetInt64(out var parsedRevision)
                    || parsedRevision < 0)
                {
                    error = "cron_edit expected_revision must be a nonnegative integer.";
                    return false;
                }
                expectedRevision = parsedRevision;
            }

            string? prompt = null;
            if (root.TryGetProperty("prompt", out var promptValue))
            {
                if (promptValue.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(promptValue.GetString())
                    || !TextBounds.IsPersistable(promptValue.GetString())
                    || promptValue.GetString()!.Length > MaxPromptLength)
                {
                    error = $"cron_edit prompt must contain 1 to {MaxPromptLength} characters.";
                    return false;
                }
                prompt = promptValue.GetString();
            }

            if (!TryOptionalInt32(
                    root, "interval_seconds", CronSchedule.MinimumIntervalSeconds,
                    CronSchedule.MaximumIntervalSeconds, out var intervalSeconds, out error)
                || !TryOptionalInt32(
                    root, "max_run_duration_seconds", CronSchedule.MinimumRunDurationSeconds,
                    CronSchedule.MaximumRunDurationSeconds, out var maxRunDurationSeconds, out error)
                || !TryOptionalBoolean(root, "isolated", out var isolated, out error)
                || !TryOptionalBoolean(root, "one_shot", out var oneShot, out error)
                || !TryOptionalBoolean(root, "deliver", out var deliver, out error))
                return false;

            // A clock-time schedule: at (HH:MM) with days (default daily), in place of interval_seconds.
            TimeOnly? at = null;
            int? days = null;
            if (root.TryGetProperty("at", out var atValue))
            {
                if (atValue.ValueKind != JsonValueKind.String || !CronSchedule.TryParseTime(atValue.GetString(), out var time))
                {
                    error = "cron_edit at must be a 24-hour clock time HH:MM, for example 09:00 or 17:30.";
                    return false;
                }
                at = time;
                days = CronSchedule.EveryDay;
            }
            if (root.TryGetProperty("days", out var daysValue))
            {
                if (at is null)
                {
                    error = "cron_edit days needs at (a clock time HH:MM); for a fixed interval send interval_seconds alone.";
                    return false;
                }
                if (daysValue.ValueKind != JsonValueKind.String || !CronSchedule.TryParseDays(daysValue.GetString(), out var parsedDays))
                {
                    error = "cron_edit days must be daily, weekdays, or day names separated by commas, for example mon,wed,fri.";
                    return false;
                }
                days = parsedDays;
            }
            if (at is not null && intervalSeconds is not null)
            {
                error = "cron_edit takes either interval_seconds (a fixed interval) or at (+ days, a clock time), not both.";
                return false;
            }
            DateTime? firstRunAt = null;
            if (root.TryGetProperty("first_run_at", out var firstValue))
            {
                // Z or an offset names the instant; without either it is a time on the instance's clock (the snapshot's).
                if (firstValue.ValueKind != JsonValueKind.String
                    || !(ChannelTimestamps.TryParseUtc(firstValue.GetString(), out var first)
                        || InstanceTimeZone.TryParseWallClock(firstValue.GetString(), timeZone ?? InstanceTimeZone.Current, out first)))
                {
                    error = "cron_edit first_run_at must be a real time on your status snapshot's clock, for example 2026-01-31T17:00:00 " +
                        "(RFC 3339 with Z or an offset also works).";
                    return false;
                }
                if (at is not null)
                {
                    error = "cron_edit first_run_at belongs to an interval schedule; with at the first run is the next such clock time.";
                    return false;
                }
                firstRunAt = first;
            }

            var definitionFields = new (string Name, bool Present)[]
            {
                ("prompt", prompt is not null),
                ("interval_seconds", intervalSeconds is not null),
                ("max_run_duration_seconds", maxRunDurationSeconds is not null),
                ("isolated", isolated is not null),
                ("one_shot", oneShot is not null),
                ("at", at is not null),
                ("first_run_at", firstRunAt is not null),
                ("deliver", deliver is not null)
            };
            string Missing(params (string Name, bool Present)[] fields) =>
                string.Join(" and ", fields.Where(field => !field.Present).Select(field => field.Name));
            if (action == "create")
            {
                if (jobId is not null || expectedRevision is not null)
                {
                    error = "cron_edit create makes a new job and does not accept job_id or expected_revision; " +
                        "omit them, or use action 'edit' to change an existing job.";
                    return false;
                }
                if (prompt is null || (intervalSeconds is null && at is null))
                {
                    error = $"cron_edit create also requires {Missing(("prompt", prompt is not null), ("interval_seconds or at", intervalSeconds is not null || at is not null))}, " +
                        "for example {\"action\":\"create\",\"prompt\":\"Check the build.\",\"interval_seconds\":3600} " +
                        "or {\"action\":\"create\",\"prompt\":\"Post the summary.\",\"at\":\"09:00\",\"days\":\"weekdays\"}.";
                    return false;
                }
            }
            if (action is not "create" && (jobId is null || expectedRevision is null))
            {
                error = $"cron_edit {action} requires {Missing(("job_id", jobId is not null), ("expected_revision", expectedRevision is not null))}; " +
                    "copy job_id and revision from cron_list.";
                return false;
            }
            if (action == "edit" && !definitionFields.Any(field => field.Present))
            {
                error = "cron_edit edit requires at least one field to change: prompt, interval_seconds, at, days, " +
                    "first_run_at, deliver, max_run_duration_seconds, isolated or one_shot.";
                return false;
            }
            // Removal is destructive, so extra definition fields are not silently
            // dropped: they may mean the caller intended an edit.
            if (action is "remove" or "pause" or "resume" or "run_now" && definitionFields.Any(field => field.Present))
            {
                error = $"cron_edit {action} accepts only action, job_id and expected_revision; drop " +
                    string.Join(", ", definitionFields.Where(field => field.Present).Select(field => field.Name)) +
                    ", or use action 'edit' to change the job instead.";
                return false;
            }

            arguments = new(
                action, jobId, expectedRevision, prompt, intervalSeconds,
                maxRunDurationSeconds, isolated, oneShot, at, days, firstRunAt, deliver);
            return true;
        }
    }

    internal static string PromptPreview(string prompt)
    {
        var compact = CompactPrompt(prompt);
        return compact.Length <= PromptPreviewLength
            ? compact
            : $"{TextBounds.Truncate(compact, PromptPreviewLength - 1)}…";
    }

    internal static bool PromptPreviewIsTruncated(string prompt) =>
        CompactPrompt(prompt).Length > PromptPreviewLength;

    private static string CompactPrompt(string prompt) => string.Join(' ', prompt.Split(
        (char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool TryParseObject(
        string json,
        out JsonDocument? document,
        out string? error)
    {
        document = null;
        error = null;
        try
        {
            if (json.Length > MaxArgumentsLength)
            {
                error = "Cron tool arguments exceed the bounded size.";
                return false;
            }
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 4
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Cron tool arguments must be a JSON object.";
                document.Dispose();
                document = null;
                return false;
            }
            return true;
        }
        catch (JsonException)
        {
            error = "Cron tool arguments were not valid JSON.";
            document?.Dispose();
            document = null;
            return false;
        }
    }

    private static bool TryValidateProperties(
        JsonElement root,
        IReadOnlyCollection<string> allowed,
        string toolName,
        out string? error)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var property in root.EnumerateObject())
            {
                var name = property.Name;
                if (!allowed.Contains(name))
                {
                    error = $"{toolName} arguments contain unsupported property '{TextBounds.BoundDiagnostic(name, 100)}'.";
                    return false;
                }
                if (!seen.Add(name))
                {
                    error = $"{toolName} arguments contain duplicate property '{TextBounds.BoundDiagnostic(name, 100)}'.";
                    return false;
                }
                // JsonDocument defers escaped-surrogate validation until decoding.
                // Decode flat string fields here so later getters cannot escape TryParse.
                if (property.Value.ValueKind == JsonValueKind.String)
                    _ = property.Value.GetString();
            }
        }
        catch (InvalidOperationException)
        {
            error = $"{toolName} arguments must contain valid Unicode.";
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryOptionalInt32(
        JsonElement root,
        string name,
        int minimum,
        int maximum,
        out int? value,
        out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out var parsed)
            || parsed < minimum || parsed > maximum)
        {
            error = name == "interval_seconds"
                ? $"cron_edit interval_seconds must be an integer from {minimum} to {maximum} seconds, for example 3600 for hourly or 86400 for daily."
                : $"cron_edit {name} must be an integer from {minimum} to {maximum}.";
            return false;
        }
        value = parsed;
        return true;
    }

    private static bool TryOptionalBoolean(
        JsonElement root,
        string name,
        out bool? value,
        out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"cron_edit {name} must be a boolean.";
            return false;
        }
        value = element.GetBoolean();
        return true;
    }

    internal sealed record ListArguments(Guid? JobId, int Limit, int Offset);

    internal sealed record EditArguments(
        string Action,
        Guid? JobId,
        long? ExpectedRevision,
        string? Prompt,
        int? IntervalSeconds,
        int? MaxRunDurationSeconds,
        bool? Isolated,
        bool? OneShot,
        // A clock-time schedule (At with Days, 1..127) in place of IntervalSeconds; the first run of an interval schedule;
        // whether each run's reply is posted to the creating conversation.
        TimeOnly? At = null,
        int? Days = null,
        DateTime? FirstRunAt = null,
        bool? Deliver = null);
}
