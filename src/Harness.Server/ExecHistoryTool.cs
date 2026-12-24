using System.Globalization;
using System.Text.Json;

internal static class ExecHistoryTool
{
    internal const string Name = "exec_history";
    internal const int DefaultLimit = 20;
    internal const int MaxLimit = 100;
    internal const int MaxContainsLength = 500;
    private static readonly HashSet<string> Statuses =
    [
        "queued", "running", "succeeded", "failed", "timed_out", "cancelled",
        "execution_failed", "interrupted"
    ];

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "List background exec jobs of this conversation and scoped children, newest first, to find a job_id. " +
        "Foreground commands are not listed. exec_status reads output.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                limit = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = MaxLimit,
                    description = "Maximum jobs; default 20."
                },
                since = new
                {
                    type = "string",
                    format = "date-time",
                    description = "Inclusive RFC 3339 creation-time lower bound."
                },
                status = new
                {
                    type = "string",
                    @enum = Statuses.Order(StringComparer.Ordinal).ToArray(),
                    description = "Exact lifecycle status."
                },
                contains = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxContainsLength,
                    description = "Case-sensitive literal command substring."
                },
                nonzero_exit = new
                {
                    type = "boolean",
                    description = "Only completed jobs with nonzero exit codes."
                }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static bool TryParseArguments(
        string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 4
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetRawText().Length > 2_000)
            {
                error = "exec_history arguments must be a bounded JSON object.";
                return false;
            }

            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "limit", "since", "status", "contains", "nonzero_exit" };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                {
                    error = $"exec_history arguments contain unsupported property '{TextBounds.BoundDiagnostic(property.Name, 100)}'.";
                    return false;
                }
                if (!seen.Add(property.Name))
                {
                    error = $"exec_history arguments contain duplicate property '{TextBounds.BoundDiagnostic(property.Name, 100)}'.";
                    return false;
                }
            }

            var limit = DefaultLimit;
            if (root.TryGetProperty("limit", out var limitValue)
                && (limitValue.ValueKind != JsonValueKind.Number
                    || !limitValue.TryGetInt32(out limit)
                    || limit is < 1 or > MaxLimit))
            {
                error = $"exec_history limit must be an integer from 1 to {MaxLimit}.";
                return false;
            }

            DateTimeOffset? since = null;
            if (root.TryGetProperty("since", out var sinceValue))
            {
                var sinceText = sinceValue.ValueKind == JsonValueKind.String
                    ? sinceValue.GetString()
                    : null;
                // K also accepts an absent zone, which would use the host's local offset.
                var explicitZone = sinceText is { Length: > 19 }
                    && (sinceText.EndsWith('Z')
                        || sinceText.AsSpan(19).IndexOfAny('+', '-') >= 0);
                if (!explicitZone
                    || !DateTimeOffset.TryParseExact(
                        sinceText, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
                        CultureInfo.InvariantCulture, DateTimeStyles.None,
                        out var parsedSince))
                {
                    error = "exec_history since must be an RFC 3339 date-time string.";
                    return false;
                }
                since = parsedSince;
            }

            string? status = null;
            if (root.TryGetProperty("status", out var statusValue))
            {
                status = statusValue.ValueKind == JsonValueKind.String
                    ? statusValue.GetString()
                    : null;
                if (status is null || !Statuses.Contains(status))
                {
                    error = "exec_history status is not a recognized lifecycle status.";
                    return false;
                }
            }

            string? contains = null;
            if (root.TryGetProperty("contains", out var containsValue))
            {
                contains = containsValue.ValueKind == JsonValueKind.String
                    ? containsValue.GetString()
                    : null;
                if (string.IsNullOrEmpty(contains) || !TextBounds.IsPersistable(contains)
                    || contains.Length > MaxContainsLength)
                {
                    error = $"exec_history contains must have 1 to {MaxContainsLength} characters.";
                    return false;
                }
            }

            var nonzeroExit = false;
            if (root.TryGetProperty("nonzero_exit", out var nonzeroValue)
                && (nonzeroValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            {
                error = "exec_history nonzero_exit must be a boolean.";
                return false;
            }
            if (root.TryGetProperty("nonzero_exit", out nonzeroValue))
                nonzeroExit = nonzeroValue.GetBoolean();

            arguments = new Arguments(limit, since, status, contains, nonzeroExit);
            return true;
        }
        catch (JsonException)
        {
            error = "exec_history arguments were not valid JSON.";
            return false;
        }
        catch (InvalidOperationException)
        {
            error = "exec_history arguments must contain valid Unicode.";
            return false;
        }
    }

    internal sealed record Arguments(
        int Limit,
        DateTimeOffset? Since,
        string? Status,
        string? Contains,
        bool NonzeroExit);
}
