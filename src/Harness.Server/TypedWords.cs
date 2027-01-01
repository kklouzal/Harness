/// <summary>
/// What a person typed into a search box of the web app, as separate words: a result must have them all, in any order, each
/// as it was written (any part of a word, case ignored). One word finds what the whole text always found.
/// </summary>
internal static class TypedWords
{
    /// <summary>Words searched for; more are left out, as in the search in messages.</summary>
    internal const int Maximum = ConversationMessageSearch.MaxTerms;

    internal static string[] Of(string? text) =>
        [.. (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(Maximum)];

    /// <summary>The same words as ILIKE patterns with the escape character \, so that %, _ and \ match themselves.</summary>
    internal static string[] PatternsOf(string? text) =>
        [.. Of(text).Select(word => "%" + word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%")];
}
