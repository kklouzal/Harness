using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

internal enum SkillMode { Disabled, Shadow, Active }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SkillDocument(string Title, string Summary, string UseWhen,
    string[] Requires, string[] Procedure, string[] Avoid, string[] Verify,
    string[] CapabilityRequirements);

internal sealed record SkillSourceProof(string Kind, Guid Id, string ContentHash);
internal sealed record StoredSkill(Guid Id, int Revision, string ContentHash,
    SkillDocument Document, string Body, string Validation)
{
    public string Status { get; init; } = "active";
    public string? RetirementReason { get; init; }
}

internal static class SkillContract
{
    internal const int MaximumBodyBytes = 8192;
    internal const int MaximumTitleCharacters = 160;
    internal const int MaximumSummaryCharacters = 600;
    internal const int MaximumUseWhenCharacters = 1000;
    internal const int MaximumSectionItems = 24;
    internal const int MaximumItemCharacters = 2000;
    internal const int MaximumQueryScalars = 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal static string Render(SkillDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Text(document.Title, MaximumTitleCharacters, "$.title");
        Text(document.Summary, MaximumSummaryCharacters, "$.summary");
        Text(document.UseWhen, MaximumUseWhenCharacters, "$.useWhen");
        Items(document.Requires, false, "$.requires");
        Items(document.Procedure, true, "$.procedure");
        Items(document.Avoid, false, "$.avoid");
        Items(document.Verify, true, "$.verify");
        Items(document.CapabilityRequirements, false, "$.capabilityRequirements");
        var body = new StringBuilder().Append("# ").AppendLine(document.Title)
            .AppendLine().AppendLine(document.Summary).AppendLine()
            .AppendLine("## Use when").AppendLine(document.UseWhen);
        Section("Prerequisites", document.Requires);
        Section("Procedure", document.Procedure);
        Section("Avoid", document.Avoid);
        Section("Verification", document.Verify);
        Section("Capability requirements", document.CapabilityRequirements);
        var rendered = body.ToString().TrimEnd();
        if (Encoding.UTF8.GetByteCount(rendered) > MaximumBodyBytes)
            throw new ArgumentException("Rendered skill exceeds 8 KiB; do not truncate required steps.");
        return rendered;

        void Section(string heading, string[] items)
        {
            if (items.Length == 0) return;
            body.AppendLine().Append("## ").AppendLine(heading);
            foreach (var item in items) body.Append("- ").AppendLine(item);
        }
    }

    internal static string HashContent(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    internal static string NormalizeQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var normalized = query.Trim();
        Text(normalized, MaximumQueryScalars);
        return normalized;
    }

    private static void Items(string[]? items, bool required, string path)
    {
        if (items is null || items.Length > MaximumSectionItems || required && items.Length == 0)
            throw new ArgumentException("Skill sections require at most 24 items and procedure/verify must be nonempty.", path);
        for (var index = 0; index < items.Length; index++)
        {
            try { Text(items[index], MaximumItemCharacters); }
            catch (ArgumentException exception) { throw new ArgumentException(exception.Message, $"{path}[{index}]", exception); }
        }
    }

    private static void Text(string? text, int maximum, string? path = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim() || text.Contains('\0')
            || text.EnumerateRunes().Count() > maximum)
            throw new ArgumentException($"Skill text must contain 1 to {maximum} Unicode scalar values without outer whitespace.", path);
        for (var index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index])) continue;
            if (!char.IsHighSurrogate(text[index]) || index + 1 == text.Length || !char.IsLowSurrogate(text[++index]))
                throw new ArgumentException("Skill text contains invalid Unicode.", path);
        }
    }
}
