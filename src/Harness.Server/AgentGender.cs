using System.Text.Json;

/// <summary>
/// An agent's gender (<c>agents.gender</c>, schema 40; docs/api.md "agent gender"): <see cref="Female"/>,
/// <see cref="Male"/> or null (not set). The Audience threshold reads it to tell a voice line that speaks of the agent in
/// the third person (<see cref="ThirdPersonWords"/>); an agent without one has no such gate.
/// </summary>
internal static class AgentGender
{
    internal const string Female = "female";
    internal const string Male = "male";

    internal const string SchemaSql = """
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS gender text;
        DO $agent_gender$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='agents'::regclass AND conname='agents_gender_check') THEN
                ALTER TABLE agents ADD CONSTRAINT agents_gender_check CHECK (gender IN ('female', 'male'));
            END IF;
        END $agent_gender$;
        """;

    internal const string Error = "Gender must be \"female\", \"male\" or null (not set).";

    /// <summary>
    /// A request's gender field: <paramref name="present"/> is false when it was omitted; otherwise
    /// <paramref name="value"/> is null (a JSON null: not set), "female" or "male". False for anything else.
    /// </summary>
    internal static bool TryRead(JsonElement field, out bool present, out string? value)
    {
        (present, value) = (field.ValueKind != JsonValueKind.Undefined, null);
        if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;
        value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return value is Female or Male;
    }

    private static readonly string[] FemaleWords = ["she", "her", "hers", "herself"];
    private static readonly string[] MaleWords = ["he", "him", "his", "himself"];

    /// <summary>The words that speak of the agent in the third person; none when its gender is not set.</summary>
    internal static IReadOnlyList<string> ThirdPersonWords(string? gender) => gender switch
    {
        Female => FemaleWords,
        Male => MaleWords,
        _ => [],
    };

    /// <summary>
    /// Whether the text speaks of the agent in the third person: one of <see cref="ThirdPersonWords"/> as a whole word,
    /// ignoring case (a contraction such as "she's" breaks at its apostrophe).
    /// </summary>
    internal static bool Mentioned(string text, string? gender)
    {
        foreach (var word in ThirdPersonWords(gender))
            if (ChannelAgentNameMatcher.ContainsWord(text, word)) return true;
        return false;
    }
}
