using System.Globalization;
using System.Text.Json;

internal static class AskUserTool
{
    internal const string Name = "ask_user";

    internal const string ChildDescription =
        "Report a blocking choice or missing authorization to the parent as one structured question (2..12 " +
        "choices; free-form optional). Final tool: end this child. The parent receives the blocker; do not " +
        "assume direct user interaction or new authority.";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Use for a blocking choice, ambiguity or needed approval: one question, 2..12 choices; enable free-form " +
        "when needed. Final tool: stop for the reply, do not restate the question. Channels render controls or " +
        "numbered replies.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                prompt = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ChannelPresentationContract.MaxQuestionPromptCharacters,
                    description = "Complete question."
                },
                choices = new
                {
                    type = "array",
                    minItems = 2,
                    maxItems = ChannelPresentationContract.MaxQuestionChoices,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            label = new
                            {
                                type = "string",
                                minLength = 1,
                                maxLength = ChannelPresentationContract.MaxChoiceLabelCharacters
                            },
                            description = new
                            {
                                type = "string",
                                minLength = 1,
                                maxLength = ChannelPresentationContract.MaxChoiceDescriptionCharacters
                            }
                        },
                        required = new[] { "label" },
                        additionalProperties = false
                    }
                },
                allow_multiple = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Allow multiple choices."
                },
                allow_custom_response = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Allow free-form text instead of a listed choice."
                }
            },
            required = new[] { "prompt", "choices" },
            additionalProperties = false
        }));

    internal static bool TryParseArguments(
        string argumentsJson,
        out Arguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new()
            {
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
            var root = document.RootElement;
            var rootProperties = new HashSet<string>(StringComparer.Ordinal);
            if (root.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Any(property =>
                    !rootProperties.Add(property.Name)
                    || property.Name is not (
                        "prompt" or "choices" or "allow_multiple" or
                        "allow_custom_response"))
                || !TryString(root, "prompt",
                    ChannelPresentationContract.MaxQuestionPromptCharacters, out var prompt)
                || !root.TryGetProperty("choices", out var choicesValue)
                || choicesValue.ValueKind != JsonValueKind.Array
                || choicesValue.GetArrayLength() is < 2
                    or > ChannelPresentationContract.MaxQuestionChoices
                || !TryBoolean(root, "allow_multiple", out var allowMultiple)
                || !TryBoolean(root, "allow_custom_response", out var allowCustom))
            {
                error = $"ask_user requires a trimmed prompt of 1 to {ChannelPresentationContract.MaxQuestionPromptCharacters} characters and 2 to {ChannelPresentationContract.MaxQuestionChoices} choices. Optional allow_multiple and allow_custom_response must be booleans; omit unknown or duplicate fields.";
                return false;
            }

            var choices = new List<Choice>();
            foreach (var value in choicesValue.EnumerateArray())
            {
                var choiceProperties = new HashSet<string>(StringComparer.Ordinal);
                if (value.ValueKind != JsonValueKind.Object
                    || value.EnumerateObject().Any(property =>
                        !choiceProperties.Add(property.Name)
                        || property.Name is not ("label" or "description"))
                    || !TryString(value, "label",
                        ChannelPresentationContract.MaxChoiceLabelCharacters, out var label)
                    || !TryOptionalString(value, "description",
                        ChannelPresentationContract.MaxChoiceDescriptionCharacters,
                        out var description))
                {
                    error = $"Each ask_user choice requires a trimmed label of 1 to {ChannelPresentationContract.MaxChoiceLabelCharacters} characters. Its optional description must be trimmed and contain 1 to {ChannelPresentationContract.MaxChoiceDescriptionCharacters} characters; omit it when empty. No other or duplicate fields are accepted.";
                    return false;
                }
                choices.Add(new(label!, description));
            }
            if (choices.Select(choice => choice.Label).Distinct(StringComparer.Ordinal).Count()
                != choices.Count)
            {
                error = "Each ask_user choice label must be unique.";
                return false;
            }
            arguments = new(prompt!, choices.AsReadOnly(), allowMultiple, allowCustom);
            return true;
        }
        catch (JsonException)
        {
            error = "ask_user arguments were not valid JSON.";
            return false;
        }
        catch (InvalidOperationException)
        {
            error = "ask_user arguments must contain valid Unicode.";
            return false;
        }
    }

    internal static UserQuestion ToQuestion(Guid executionId, Arguments arguments) =>
        new(executionId.ToString("N"), arguments.Prompt,
            arguments.Choices.Select((choice, index) => new UserQuestionChoice(
                (index + 1).ToString(CultureInfo.InvariantCulture),
                choice.Label, choice.Description)).ToArray(),
            arguments.AllowMultiple, arguments.AllowCustomResponse);

    internal static UserQuestion? ProjectQuestion(
        Guid executionId,
        string? providerToolName,
        string status,
        string? argumentsJson)
    {
        if (!string.Equals(providerToolName, Name, StringComparison.Ordinal)
            || !string.Equals(status, "succeeded", StringComparison.Ordinal)
            || argumentsJson is null
            || !TryParseArguments(argumentsJson, out var arguments, out _))
            return null;
        return ToQuestion(executionId, arguments!);
    }

    internal static string AssistantContent(UserQuestion question) =>
        ChannelPresentationContract.QuestionFallback(question);

    internal static string ProviderResult() =>
        JsonSerializer.Serialize(new
        {
            status = "awaiting_user",
            instruction = "Stop now and wait for the user's next message."
        });

    private static bool TryString(
        JsonElement value,
        string name,
        int maximum,
        out string? result)
    {
        result = null;
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String) return false;
        result = property.GetString();
        return !string.IsNullOrWhiteSpace(result) && TextBounds.IsPersistable(result) && result.Length <= maximum
            && result == result.Trim();
    }

    private static bool TryOptionalString(
        JsonElement value,
        string name,
        int maximum,
        out string? result)
    {
        result = null;
        return !value.TryGetProperty(name, out var property)
            || TryString(value, name, maximum, out result);
    }

    private static bool TryBoolean(JsonElement value, string name, out bool result)
    {
        result = false;
        if (!value.TryGetProperty(name, out var property)) return true;
        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        result = property.GetBoolean();
        return true;
    }

    internal sealed record Choice(string Label, string? Description);
    internal sealed record Arguments(
        string Prompt,
        IReadOnlyList<Choice> Choices,
        bool AllowMultiple,
        bool AllowCustomResponse);
}
