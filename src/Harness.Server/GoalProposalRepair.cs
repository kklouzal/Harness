using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal sealed record GoalProposalRepairCandidate(
    string Strategy,
    string ArgumentsJson,
    IReadOnlyList<string> RepairedPaths,
    IReadOnlyList<string> SplitBoundaries);

// Pure correction preparation. A candidate is model-facing data and is never
// applied here; the provider must submit it and the normal atomic path validates it again.
internal static partial class GoalProposalRepair
{
    [GeneratedRegex(@"^\$\.operations\[(?<index>[0-9]+)\]\.(?<op>add_detail|revise_detail)\.text$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProgressTextPath();

    internal static string? CanonicalJson(string value)
    {
        if (string.IsNullOrEmpty(value) || !TextBounds.IsPersistable(value))
            return null;
        var bytes = Encoding.UTF8.GetByteCount(value);
        if (bytes > GoalLedgerSettings.MaxProviderResponseBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 16 });
            using var stream = new MemoryStream(Math.Min(bytes, 16_384));
            using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, document.RootElement);
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    internal static GoalProposalRepairCandidate? TryCreateSplitCandidate(
        string proposal,
        PersistentGoalState? state,
        Guid scopeId,
        IReadOnlySet<string> suppliedEvidenceRefs,
        IReadOnlyList<GoalLedgerTextLengthViolation> violations)
    {
        if (state is null || scopeId == Guid.Empty || violations.Count == 0) return null;
        var repairs = new Dictionary<int, (string Operation, GoalLedgerTextLengthViolation Violation)>();
        foreach (var violation in violations)
        {
            var match = ProgressTextPath().Match(violation.Path);
            if (!match.Success || violation.ActualCharacters > 2 * violation.MaximumCharacters
                || !int.TryParse(match.Groups["index"].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index)
                || !repairs.TryAdd(index, (match.Groups["op"].Value, violation)))
                return null;
        }

        try
        {
            var root = JsonNode.Parse(proposal, documentOptions: new() { MaxDepth = 16 })?.AsObject();
            if (root is null || root["decision"]?.GetValue<string>() != "apply"
                || root["operations"] is not JsonArray operations
                || operations.Count + repairs.Count > PersistentGoalLedgerContract.MaximumOperations)
                return null;
            var reserved = operations.OfType<JsonObject>()
                .Select(operation => operation["newRef"] is JsonValue value
                    && value.TryGetValue<string>(out var reference) ? reference : null)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            var repaired = new JsonArray();
            var paths = new List<string>(repairs.Count);
            var boundaries = new List<string>(repairs.Count);
            for (var index = 0; index < operations.Count; index++)
            {
                var operation = operations[index]?.DeepClone().AsObject()
                    ?? throw new InvalidOperationException("Goal operation is not an object.");
                if (!repairs.TryGetValue(index, out var repair))
                {
                    repaired.Add(operation);
                    continue;
                }
                if (operation["op"]?.GetValue<string>() != repair.Operation
                    || operation["text"] is not JsonValue textValue
                    || !textValue.TryGetValue<string>(out var text)
                    || text.EnumerateRunes().Count() != repair.Violation.ActualCharacters
                    || !TrySplit(text, repair.Violation.MaximumCharacters,
                        out var first, out var second, out var boundary))
                    return null;

                string goalRef;
                if (repair.Operation == "add_detail")
                {
                    if (operation["kind"]?.GetValue<string>() != "progress"
                        || operation["goalRef"] is not JsonValue goalValue
                        || !goalValue.TryGetValue<string>(out goalRef!)) return null;
                }
                else
                {
                    if (operation["detailRef"] is not JsonValue detailValue
                        || !detailValue.TryGetValue<string>(out var detailRef)
                        || !TryFindProgressOwner(state, detailRef, out goalRef)) return null;
                }
                if (operation["reason"] is null || operation["evidenceRefs"] is null) return null;

                operation["text"] = first;
                repaired.Add(operation);
                var newRef = NextReference(reserved);
                repaired.Add(new JsonObject
                {
                    ["op"] = "add_detail",
                    ["newRef"] = newRef,
                    ["goalRef"] = goalRef,
                    ["kind"] = "progress",
                    ["text"] = second,
                    ["reason"] = operation["reason"]!.DeepClone(),
                    ["evidenceRefs"] = operation["evidenceRefs"]!.DeepClone()
                });
                paths.Add(repair.Violation.Path);
                boundaries.Add(boundary);
            }
            root["operations"] = repaired;
            var candidate = root.ToJsonString();
            if (Encoding.UTF8.GetByteCount(candidate) > GoalLedgerSettings.MaxProviderResponseBytes)
                return null;
            var validated = PersistentGoalLedgerContract.Apply(candidate, state, suppliedEvidenceRefs);
            _ = PersistentGoalProjection.Create(scopeId, validated, validated.Complete ? 0 : 1);
            return new("split_progress_at_semantic_boundary", candidate, paths, boundaries);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException
            or ArgumentException or OverflowException or GoalLedgerUnavailableException)
        {
            return null;
        }
    }

    private static bool TryFindProgressOwner(PersistentGoalState state, string detailRef,
        out string goalRef)
    {
        goalRef = "";
        if (detailRef.Length < 2 || detailRef[0] != 'd'
            || !long.TryParse(detailRef.AsSpan(1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var alias)) return false;
        foreach (var goal in state.Goals)
        {
            var detail = goal.Details.FirstOrDefault(item => item.Alias == alias);
            if (detail is null) continue;
            if (detail.Kind != "progress" || detail.Retracted) return false;
            goalRef = "g" + goal.Alias.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }

    private static string NextReference(HashSet<string> reserved)
    {
        for (var suffix = 0; suffix < PersistentGoalLedgerContract.MaximumOperations; suffix++)
        {
            var candidate = suffix == 0 ? "new:progress_split" : $"new:progress_split_{suffix}";
            if (reserved.Add(candidate)) return candidate;
        }
        throw new InvalidOperationException("No bounded split reference is available.");
    }

    private static bool TrySplit(string text, int maximum, out string first,
        out string second, out string boundary)
    {
        first = second = boundary = "";
        var total = text.EnumerateRunes().Count();
        if (total <= maximum || total > 2 * maximum) return false;
        var minimumFirst = total - maximum;
        var ideal = total / 2;
        var candidates = new List<(int CharIndex, int RuneIndex, int Priority, string Kind)>();
        var runeIndex = 0;
        for (var charIndex = 0; charIndex < text.Length;)
        {
            var status = Rune.DecodeFromUtf16(text.AsSpan(charIndex), out var rune, out var consumed);
            if (status != OperationStatus.Done) return false;
            var nextIndex = charIndex + consumed;
            runeIndex++;
            if (runeIndex >= minimumFirst && runeIndex <= maximum)
            {
                var nextIsWhitespace = nextIndex >= text.Length
                    || Rune.DecodeFromUtf16(text.AsSpan(nextIndex), out var next, out _) == OperationStatus.Done
                    && Rune.IsWhiteSpace(next);
                if (rune.Value is '\n' or '\r')
                    candidates.Add((nextIndex, runeIndex, 0, "paragraph"));
                else if (nextIsWhitespace && rune.Value is '.' or '!' or '?')
                    candidates.Add((nextIndex, runeIndex, 1, "sentence"));
                else if (nextIsWhitespace && rune.Value is ';' or ':')
                    candidates.Add((nextIndex, runeIndex, 2, "clause"));
            }
            charIndex = nextIndex;
        }
        foreach (var candidate in candidates.OrderBy(item => item.Priority)
                     .ThenBy(item => Math.Abs(item.RuneIndex - ideal)))
        {
            var left = text[..candidate.CharIndex].Trim();
            var right = text[candidate.CharIndex..].Trim();
            if (left.Length == 0 || right.Length == 0
                || left.EnumerateRunes().Count() > maximum
                || right.EnumerateRunes().Count() > maximum) continue;
            first = left;
            second = right;
            boundary = candidate.Kind;
            return true;
        }
        return false;
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var properties = value.EnumerateObject().ToArray();
                if (properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                    throw new JsonException("Duplicate property.");
                foreach (var property in properties.OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(value.GetRawText(), skipInputValidation: false);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new JsonException("Unsupported JSON value.");
        }
    }
}
