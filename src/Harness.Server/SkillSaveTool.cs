using System.Text.Json;

// skill_save (round 14 design, "Detection"): the live agent's way to act on "make a skill of that" or "make a skill to do X".
// It marks the run's conversation scope (SkillLearningStore.RequestSkillAsync); skill learning freezes that scope's window at
// once with flag "requested" (FreezeNextAsync) and the skill publishes active (in Active mode), drafted from the user's description when the
// window shows no execution of it. No model call is made here.
internal static class SkillSaveTool
{
    internal const string Name = "skill_save";
    internal const int MaximumNoteCharacters = 2000;
    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "Only when the user asks to make or save a skill: of a procedure done here, or to do X as they describe. " +
        "note: what the skill does and when to use it. Learning drafts it in the background.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { note = new { type = "string", minLength = 1, maxLength = MaximumNoteCharacters } },
            required = new[] { "note" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal sealed record Arguments(string Note);

    internal static bool TryParseArguments(string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        error = "skill_save arguments must be {\"note\":\"<what the skill does and when to use it>\"}.";
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            string? note = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name != "note" || note is not null || property.Value.ValueKind != JsonValueKind.String)
                {
                    error = $"skill_save accepts one string 'note'; remove or fix '{TextBounds.BoundDiagnostic(property.Name, 100)}'.";
                    return false;
                }
                note = property.Value.GetString()!.Trim();
            }
            if (string.IsNullOrEmpty(note) || note.Contains('\0')) return false;
            if (note.EnumerateRunes().Count() > MaximumNoteCharacters)
            {
                error = $"skill_save note must be at most {MaximumNoteCharacters:N0} Unicode characters.";
                return false;
            }
            arguments = new(note); error = null; return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    internal static string Result(bool queued) => JsonSerializer.Serialize(queued
        ? new { status = "queued", note = "Skill learning drafts it from this conversation in the background; it appears in Skill Library → Learned and reaches agents once published." }
        : new { status = "unavailable", note = "Skill learning is off for this account, or this conversation is not learned from. Tell the user: they can turn it on in Settings → Runtime, or write the skill in Skill Library → Mine." });
}
