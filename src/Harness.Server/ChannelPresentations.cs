using System.Globalization;

internal enum ChannelPresentationKind
{
    TurnUpdate,
    TurnResult,
    CommandResult,
    Question,
    Notice
}

internal enum ChannelPresentationTone
{
    Neutral,
    Informational,
    Success,
    Warning,
    Error
}

internal enum ChannelPresentationSectionKind
{
    Reasoning,
    Answer,
    Detail
}

internal sealed record ChannelPresentationSection(
    ChannelPresentationSectionKind Kind,
    string Heading,
    string Content,
    bool Collapsible = false,
    bool InitiallyExpanded = true,
    bool Truncated = false);

internal sealed record ChannelPresentationMetric(
    string Label,
    long Current,
    long? Maximum,
    string Unit);

internal sealed record UserQuestionChoice(
    string Id,
    string Label,
    string? Description = null);

internal sealed record UserQuestion(
    string Id,
    string Prompt,
    IReadOnlyList<UserQuestionChoice> Choices,
    bool AllowMultiple = false,
    bool AllowCustomResponse = false);

// Core describes what a message means. Adapters decide whether that becomes a
// card, blocks, an embed, a keyboard, or the canonical plain-text fallback.
// Presentation data must therefore contain no provider-native styling syntax.
internal sealed record ChannelMessagePresentation(
    ChannelPresentationKind Kind,
    string Title,
    string Summary,
    IReadOnlyList<ChannelPresentationSection> Sections,
    IReadOnlyList<ChannelPresentationMetric>? Metrics = null,
    ChannelPresentationTone Tone = ChannelPresentationTone.Neutral,
    UserQuestion? Question = null,
    string? Footer = null);

internal static class ChannelPresentationContract
{
    internal const int MaxTitleCharacters = 256;
    internal const int MaxSummaryCharacters = 1_000;
    internal const int MaxSections = 8;
    internal const int MaxSectionHeadingCharacters = 128;
    internal const int MaxSectionContentCharacters = 20_000;
    internal const int MaxMetrics = 8;
    internal const int MaxMetricTextCharacters = 100;
    internal const int MaxFooterCharacters = 256;
    internal const int MaxQuestionPromptCharacters = 2_000;
    internal const int MaxQuestionChoices = 12;
    internal const int MaxChoiceIdCharacters = 50;
    internal const int MaxChoiceLabelCharacters = 200;
    internal const int MaxChoiceDescriptionCharacters = 500;

    internal static ChannelMessagePresentation Validate(ChannelMessagePresentation value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Enum.IsDefined(value.Kind) || !Enum.IsDefined(value.Tone)
            || !Valid(value.Title, MaxTitleCharacters)
            || !Valid(value.Summary, MaxSummaryCharacters)
            || value.Sections is null || value.Sections.Count > MaxSections
            || value.Metrics is { Count: > MaxMetrics }
            || value.Footer is not null && !Valid(value.Footer, MaxFooterCharacters))
            throw Invalid();

        var sections = new List<ChannelPresentationSection>(value.Sections.Count);
        foreach (var section in value.Sections)
        {
            if (section is null || !Enum.IsDefined(section.Kind)
                || !Valid(section.Heading, MaxSectionHeadingCharacters)
                || !Valid(section.Content, MaxSectionContentCharacters)
                || !section.Collapsible && !section.InitiallyExpanded)
                throw Invalid();
            sections.Add(section);
        }

        var metrics = new List<ChannelPresentationMetric>(value.Metrics?.Count ?? 0);
        foreach (var metric in value.Metrics ?? [])
        {
            if (metric is null || !Valid(metric.Label, MaxMetricTextCharacters)
                || !Valid(metric.Unit, MaxMetricTextCharacters)
                || metric.Current < 0
                || metric.Current > ProviderTelemetryContract.MaxJsonSafeInteger
                || metric.Maximum is < 1
                || metric.Maximum is > ProviderTelemetryContract.MaxJsonSafeInteger)
                throw Invalid();
            metrics.Add(metric);
        }

        UserQuestion? question = null;
        if (value.Question is { } supplied)
        {
            if (value.Kind != ChannelPresentationKind.Question
                || !Valid(supplied.Id, MaxChoiceIdCharacters)
                || !Valid(supplied.Prompt, MaxQuestionPromptCharacters)
                || supplied.Choices is null
                || supplied.Choices.Count is < 2 or > MaxQuestionChoices)
                throw Invalid();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var choices = new List<UserQuestionChoice>(supplied.Choices.Count);
            foreach (var choice in supplied.Choices)
            {
                if (choice is null || !Valid(choice.Id, MaxChoiceIdCharacters)
                    || !ids.Add(choice.Id)
                    || !Valid(choice.Label, MaxChoiceLabelCharacters)
                    || choice.Description is not null
                        && !Valid(choice.Description, MaxChoiceDescriptionCharacters))
                    throw Invalid();
                choices.Add(choice);
            }
            question = supplied with { Choices = choices.AsReadOnly() };
        }
        else if (value.Kind == ChannelPresentationKind.Question)
            throw Invalid();

        if (sections.Count == 0 && question is null)
            throw Invalid();
        return value with
        {
            Sections = sections.AsReadOnly(),
            Metrics = metrics.AsReadOnly(),
            Question = question
        };
    }

    internal static string QuestionFallback(UserQuestion question)
    {
        var lines = new List<string> { question.Prompt, "" };
        for (var index = 0; index < question.Choices.Count; index++)
        {
            var choice = question.Choices[index];
            lines.Add($"{index + 1}. {choice.Label}" +
                      (choice.Description is null ? string.Empty : $" — {choice.Description}"));
        }
        lines.Add("");
        lines.Add(question.AllowMultiple
            ? "Reply with one or more numbers separated by commas."
            : "Reply with one number.");
        if (question.AllowCustomResponse)
            lines.Add("You may instead reply with a custom response.");
        return string.Join('\n', lines);
    }

    internal static string MetricText(ChannelPresentationMetric metric)
    {
        var current = metric.Current.ToString("N0", CultureInfo.InvariantCulture);
        if (metric.Maximum is not long maximum)
            return $"{metric.Label}: {current} {metric.Unit}";
        var percentage = maximum == 0 ? 0 : 100d * metric.Current / maximum;
        return $"{metric.Label}: {current} / {maximum.ToString("N0", CultureInfo.InvariantCulture)} " +
               $"{metric.Unit} ({percentage.ToString("0.#", CultureInfo.InvariantCulture)}%)";
    }

    private static bool Valid(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && TextBounds.IsPersistable(value) && value.Length <= maximum
        && value == value.Trim();

    private static ChannelProtocolException Invalid() =>
        new("Channel message presentation was invalid.");
}
