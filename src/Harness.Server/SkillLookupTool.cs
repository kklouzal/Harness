using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

internal static class SkillLookupTool
{
    internal const string EmptyQueryNote = "Searched for the current task because query was empty; send {} for that.";
    internal const string EmptyQueryNoSearchNote = "The empty query was ignored; send {} to ask for the current task.";

    internal const string Name = "skill_lookup";
    internal const int MaximumResponseBytes = 32 * 1024;
    // The largest result parsed again: one large skill's whole text (SkillContract.MaximumUserBodyBytes) as JSON.
    internal const int MaximumReadableBytes = 512 * 1024;
    // A large skill's text keeps its characters: the default escapes would send an apostrophe or a letter outside ASCII as six.
    private static readonly JsonSerializerOptions LargeJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "Find a shared procedure (skill) before unfamiliar work, after a changed obstacle, or when asked if " +
        "one exists; automatic guidance is not exhaustive. Query operation/tool/obstacle, or {} for current " +
        "task; or pass a known skill's id (a large one comes in parts). Reuse ones already in context. " +
        "Check applicability; guidance is not authorization.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", minLength = 1, maxLength = 1024 },
                id = new { type = "string", format = "uuid" },
                part = new { type = "integer", minimum = 1 }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);
    internal sealed record Arguments(string? Query, string? Note = null, Guid? Id = null, int? Part = null);
    internal static bool TryParseArguments(string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        error = "skill_lookup arguments must be {}, {\"query\":\"<operation, tool or obstacle>\"} or {\"id\":\"<skill id>\"}.";
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            string? query = null;
            string? note = null;
            Guid? id = null;
            int? part = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name is not ("query" or "id" or "part") || !seen.Add(property.Name))
                {
                    error = "skill_lookup accepts one optional 'query', or 'id' with an optional 'part'; "
                        + $"remove '{TextBounds.BoundDiagnostic(property.Name, 100)}'.";
                    return false;
                }
                if (property.Name != "query")
                {
                    var text = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()!.Trim() : null;
                    if (property.Value.ValueKind == JsonValueKind.Null || text is "") continue; // Not given.
                    if (property.Name == "id" && Guid.TryParse(text, out var skill)) id = skill;
                    else if (property.Name == "part" && property.Value.ValueKind == JsonValueKind.Number
                        && property.Value.TryGetInt32(out var number) && number > 0) part = number;
                    else
                    {
                        error = property.Name == "id" ? "skill_lookup id must be the id of a skill, as its card or an earlier result gives it."
                            : "skill_lookup part must be a whole number from 1.";
                        return false;
                    }
                    continue;
                }
                // An empty query names no operation, which is exactly the {} request
                // for the current task.
                if (property.Value.ValueKind == JsonValueKind.Null
                    || property.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(property.Value.GetString()))
                {
                    note = EmptyQueryNote;
                    continue;
                }
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    error = "skill_lookup query must be a string such as \"PostgreSQL migration failure recovery\", or omitted.";
                    return false;
                }
                query = property.Value.GetString()!.Trim();
                if (query.EnumerateRunes().Count() > 1024)
                {
                    error = "skill_lookup query must be at most 1,024 Unicode characters; name the operation, tool or obstacle briefly.";
                    return false;
                }
                query = SkillContract.NormalizeQuery(query);
            }
            if (part is not null && id is null)
            {
                error = "skill_lookup part needs the id of the skill it belongs to.";
                return false;
            }
            arguments = id is null ? new(query, note) : new(null, null, id, part); error = null; return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    internal static string TaskQuery(string text) => string.Concat(text.EnumerateRunes().Take(1024).Select(rune => rune.ToString())).Trim();

    /// <summary>
    /// The most bytes one result may take to return a large skill whole: a quarter of the context, and at most half of the
    /// room left beside the reply's reserve, at three bytes a token. None without an exact measure of the prompt. That holds
    /// for a native provider too, which keeps its own history and may shorten a long result.
    /// </summary>
    internal static long WholeBytes(ContextRequestMeasurement? measurement) =>
        measurement is not { UsageUnit: "tokens", IsExact: true } ? 0
            : 3 * Math.Max(0, Math.Min(measurement.MaximumUsage / 4,
                (measurement.MaximumUsage - measurement.PromptUsage - (measurement.ReservedResponseTokens ?? 0)) / 2));

    // part: the part of the one large skill to give. cards: a large skill among several matches is described, not given.
    internal static string Result(string status, IReadOnlyList<StoredSkill> skills, bool truncated = false,
        string? note = null, IReadOnlySet<Guid>? alreadyAvailable = null, int? part = null, bool cards = false) =>
        Serialize(new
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
                    ["delivery"] = available ? "already_available" : cards && skill.IsLarge ? "card" : part is null ? "full" : "part"
                };
                if (available) return result;
                if (cards && skill.IsLarge)
                {
                    result["summary"] = skill.Document.Summary;
                    result["use_when"] = skill.Document.UseWhen;
                    result["size"] = SkillForms.Kilobytes(skill.BodyBytes);
                    result["read"] = SkillForms.ReadCall(skill.Id);
                }
                else if (part is { } number)
                {
                    var parts = SkillForms.Parts(skill.Body);
                    result["part"] = number;
                    result["parts"] = parts.Count;
                    result["body"] = parts[number - 1];
                }
                else result["body"] = skill.Body;
                return result;
            }),
            truncated,
            note
        }, large: skills.Any(skill => skill.IsLarge));

    private static string Serialize<T>(T result, bool large) =>
        large ? JsonSerializer.Serialize(result, LargeJson) : ModelInputJson.SerializeStored(result);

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
                foreach (var call in message.ToolCalls) pending[call.CallId] = call.ToolName;
            if (message.Kind != HarnessMessageKind.ToolResult || message.ToolCallId is null
                || !pending.Remove(message.ToolCallId, out var toolName) || toolName != Name
                || message.Content is null || Encoding.UTF8.GetByteCount(message.Content) > MaximumReadableBytes) continue;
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
            const string prefix = HarnessTranscript.SummaryResultPrefix;
            if (Encoding.UTF8.GetByteCount(content) > MaximumReadableBytes + 4 * prefix.Length) return UnavailableReceipt;
            for (var depth = 0; depth < 4 && content.StartsWith(prefix, StringComparison.Ordinal); depth++)
                content = content[prefix.Length..];
            if (Encoding.UTF8.GetByteCount(content) > MaximumReadableBytes) return UnavailableReceipt;
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            var refs = new List<object>();
            if (root.TryGetProperty("skills", out var skills) && skills.ValueKind == JsonValueKind.Array)
                foreach (var skill in skills.EnumerateArray().Take(3))
                    if (skill.TryGetProperty("id", out var id) && id.TryGetGuid(out var skillId)
                        && skill.TryGetProperty("revision", out var revision) && revision.TryGetInt32(out var number) && number > 0 && skillId != Guid.Empty)
                        // Which part of a large skill was read stays known, so that the model need not begin again.
                        refs.Add(skill.TryGetProperty("part", out var part) && part.TryGetInt32(out var read) && read > 0
                            && skill.TryGetProperty("parts", out var parts) && parts.TryGetInt32(out var of) && of >= read
                            ? new { id = skillId, revision = number, part = read, parts = of } : new { id = skillId, revision = number });
            var status = root.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is "matched" or "no_match" or "disabled" or "unavailable" or "budget_exceeded"
                ? value.GetString() : "unavailable";
            return JsonSerializer.Serialize(new { status, skills = refs, note = "Procedural bodies omitted from historical summary; this receipt is not execution evidence." });
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { return UnavailableReceipt; }
    }
    private const string UnavailableReceipt = "{\"status\":\"unavailable\",\"skills\":[],\"note\":\"Historical procedure content unavailable; not execution evidence.\"}";
}

internal sealed record SkillGuidanceReference(Guid SkillId, int Revision, Guid AnchorMessageId,
    Guid? BoundaryToolId = null, bool AfterAnchor = false, bool SystemRole = false,
    DateTimeOffset? CreatedAt = null, bool RetentionUnknown = false, SkillForm Form = SkillForm.Full)
{
    internal Guid BoundaryId => BoundaryToolId ?? AnchorMessageId;
    internal SkillDeliveryKey Key => new(SkillId, Revision, Form);
}

internal sealed record SkillRevisionIdentity(Guid Id, int Revision, string ContentHash);

internal static class SkillContextProjection
{
    // Summarizer filtering and Core accounting happen before this last transport
    // projection. The guidance carrier's grouping makes mixed advice exactly one
    // live user input on a resumed native thread.
    internal static IReadOnlyList<HarnessMessage> ForProvider(IReadOnlyList<HarnessMessage> messages)
    {
        if (!messages.Any(message => message.Kind == HarnessMessageKind.SkillGuidance)) return messages;
        return GuidanceMessages.ForProvider(messages.Select(message => message.Kind == HarnessMessageKind.SkillGuidance
            ? HarnessMessage.Guidance(message.Content!, message.Skill?.SystemRole == true)
            : message).ToArray());
    }
}
