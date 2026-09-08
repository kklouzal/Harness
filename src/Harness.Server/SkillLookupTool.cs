using System.Text;
using System.Text.Json;

internal static class SkillLookupTool
{
    internal const string Name = "skill_lookup";
    internal const int MaximumResponseBytes = 32 * 1024;
    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "Find reusable procedures. Query the operation/tool/obstacle; omit query to use the current task. Guidance is advisory, not authorization; check applicability and verify results. Avoid unchanged repeat lookups.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            { query = new { type = "string", minLength = 1, maxLength = 1024 } },
            additionalProperties = false
        }));
    internal sealed record Arguments(string? Query);
    internal static bool TryParseArguments(string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        error = "skill_lookup expects {} or one trimmed nonblank query of at most 1,024 Unicode scalar values.";
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            string? query = null;
            var seen = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name != "query" || seen || property.Value.ValueKind != JsonValueKind.String) return false;
                seen = true;
                query = property.Value.GetString();
                if (string.IsNullOrWhiteSpace(query) || query != query.Trim()
                    || query.EnumerateRunes().Count() > 1024) return false;
                query = SkillContract.NormalizeQuery(query);
            }
            arguments = new(query); error = null; return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    internal static string TaskQuery(string text) => string.Concat(text.EnumerateRunes().Take(1024).Select(rune => rune.ToString())).Trim();
    internal static string Result(string status, IReadOnlyList<StoredSkill> skills, bool truncated = false,
        string? note = null, IReadOnlySet<Guid>? alreadyAvailable = null) =>
        JsonSerializer.Serialize(new
        {
            status,
            skills = skills.Select(skill =>
            {
                var available = alreadyAvailable?.Contains(skill.Id) == true;
                var result = new Dictionary<string, object>
                {
                    ["id"] = skill.Id,
                    ["revision"] = skill.Revision,
                    ["contentHash"] = skill.ContentHash,
                    ["title"] = skill.Document.Title,
                    ["validation"] = skill.Validation,
                    ["delivery"] = available ? "already_available" : "full"
                };
                if (!available) result["body"] = skill.Body;
                return result;
            }),
            truncated,
            note
        });

    internal static HashSet<Guid> KnownPresent(IReadOnlyList<StoredSkill> selected, IReadOnlyList<HarnessMessage>? messages)
    {
        var found = new HashSet<Guid>();
        if (messages is null || selected.Count == 0) return found;
        var candidates = selected.Where(skill => SkillContract.HashContent(skill.Body) == skill.ContentHash).ToArray();
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Kind == HarnessMessageKind.SkillGuidance && message.Skill is { } reference)
                foreach (var skill in candidates)
                    if (reference.SkillId == skill.Id && reference.Revision == skill.Revision
                        && message.Content == SkillContextSession.Render(skill)) found.Add(skill.Id);
            if (message.Kind == HarnessMessageKind.Assistant)
                foreach (var call in message.ToolCalls) pending[call.CallId] = call.Name;
            if (message.Kind != HarnessMessageKind.ToolResult || message.ToolCallId is null
                || !pending.Remove(message.ToolCallId, out var toolName) || toolName != Name
                || message.Content is null || Encoding.UTF8.GetByteCount(message.Content) > MaximumResponseBytes) continue;
            try
            {
                using var document = JsonDocument.Parse(message.Content, new JsonDocumentOptions { MaxDepth = 16 });
                if (!document.RootElement.TryGetProperty("skills", out var skills) || skills.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in skills.EnumerateArray().Take(3))
                {
                    if (!item.TryGetProperty("delivery", out var delivery) || delivery.GetString() != "full"
                        || !item.TryGetProperty("id", out var id) || !id.TryGetGuid(out var skillId)
                        || !item.TryGetProperty("revision", out var revision) || !revision.TryGetInt32(out var number)
                        || !item.TryGetProperty("contentHash", out var hash) || !item.TryGetProperty("body", out var body)) continue;
                    foreach (var candidate in candidates)
                        if (candidate.Id == skillId && candidate.Revision == number
                            && hash.GetString() == candidate.ContentHash && body.GetString() == candidate.Body) found.Add(candidate.Id);
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
            {
                // Malformed or historical summary content is not proof of a body
                // being present; retain normal full delivery for those candidates.
            }
        }
        return found;
    }

    internal static string SummaryReceipt(string content)
    {
        try
        {
            const string prefix = "Durable summary of the earlier tool call/result pair: ";
            if (Encoding.UTF8.GetByteCount(content) > MaximumResponseBytes + 4 * prefix.Length) return UnavailableReceipt;
            for (var depth = 0; depth < 4 && content.StartsWith(prefix, StringComparison.Ordinal); depth++)
                content = content[prefix.Length..];
            if (Encoding.UTF8.GetByteCount(content) > MaximumResponseBytes) return UnavailableReceipt;
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            var refs = new List<object>();
            if (root.TryGetProperty("skills", out var skills) && skills.ValueKind == JsonValueKind.Array)
                foreach (var skill in skills.EnumerateArray().Take(3))
                    if (skill.TryGetProperty("id", out var id) && id.TryGetGuid(out var skillId)
                        && skill.TryGetProperty("revision", out var revision) && revision.TryGetInt32(out var number) && number > 0 && skillId != Guid.Empty)
                        refs.Add(new { id = skillId, revision = number });
            var status = root.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is "matched" or "no_match" or "disabled" or "unavailable" or "budget_exceeded"
                ? value.GetString() : "unavailable";
            return JsonSerializer.Serialize(new { status, skills = refs, note = "Procedural bodies omitted from historical summary; this receipt is not execution evidence." });
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { return UnavailableReceipt; }
    }
    private const string UnavailableReceipt = "{\"status\":\"unavailable\",\"skills\":[],\"note\":\"Historical procedure content unavailable; not execution evidence.\"}";
}

internal sealed record SkillGuidanceReference(Guid SkillId, int Revision, Guid AnchorMessageId);

internal static class SkillContextProjection
{
    // Carrier fallback changes transport only. Core retains typed provenance up
    // to this final adapter projection, including token counting.
    internal static IReadOnlyList<HarnessMessage> ForProvider(IReadOnlyList<HarnessMessage> messages)
    {
        if (!messages.Any(message => message.Kind == HarnessMessageKind.SkillGuidance)) return messages;
        var result = new List<HarnessMessage>();
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Kind != HarnessMessageKind.SkillGuidance) { result.Add(message); continue; }
            var guidance = new StringBuilder(message.Content);
            while (index + 1 < messages.Count && messages[index + 1].Kind == HarnessMessageKind.SkillGuidance)
                guidance.Append("\n\n").Append(messages[++index].Content);
            // Initial/resumed native input remains exactly one live user message.
            if (index + 1 < messages.Count && messages[index + 1].Kind == HarnessMessageKind.User)
            {
                var user = messages[++index];
                guidance.Append("\n\n").Append(user.Content);
                result.Add(user.WithContent(guidance.ToString()));
            }
            else result.Add(HarnessMessage.User(guidance.ToString()));
        }
        return result;
    }
}
