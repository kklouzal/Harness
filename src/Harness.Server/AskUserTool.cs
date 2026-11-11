using System.Globalization;
using System.Text.Json;

internal static class AskUserTool
{
    internal const string Name = "ask_user";

    /// <summary>The one <c>intent</c>: a coding conversation in Plan mode asks the user to switch to Build mode.</summary>
    internal const string RequestBuildModeIntent = "request_build_mode";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Call this to give someone choices to pick from (2..12, rendered as controls or numbered replies): " +
        "for a blocking choice, ambiguity or needed approval, or when asked for options to choose; a list or " +
        "markup in your reply text is not a choice control. Enable free-form when needed. Final tool: stop " +
        "for the reply, do not restate the question.",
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
                },
                intent = new
                {
                    type = "string",
                    @enum = new[] { RequestBuildModeIntent },
                    description = "Only in a coding conversation in Plan mode: request_build_mode when the plan is ready and " +
                        "this question asks the user to switch to Build mode (the user gets a Switch to Build control)."
                }
            },
            required = new[] { "prompt", "choices" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    // Central argument-name aliases (alias -> canonical top-level property). Common agent
    // tool conventions (for example AskUserQuestion's question/options/multiSelect) name
    // the same fields; each alias has exactly one meaning here. ProjectQuestion re-parses
    // the persisted provider arguments, so those must be stored after normalization.
    internal static readonly IReadOnlyDictionary<string, string> ArgumentAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["question"] = "prompt",
            ["options"] = "choices",
            ["multiSelect"] = "allow_multiple"
        };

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
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "ask_user arguments must be one JSON object with prompt and choices.";
                return false;
            }
            var rootProperties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!rootProperties.Add(property.Name))
                {
                    error = $"ask_user arguments contain duplicate property '{TextBounds.BoundDiagnostic(property.Name, 100)}'.";
                    return false;
                }
                if (property.Name is not ("prompt" or "choices" or "allow_multiple" or "allow_custom_response" or "intent"))
                {
                    error = $"ask_user arguments contain unsupported property '{TextBounds.BoundDiagnostic(property.Name, 100)}'; " +
                        "use only prompt, choices, allow_multiple, allow_custom_response and intent.";
                    return false;
                }
            }
            if (!TryString(root, "prompt", ChannelPresentationContract.MaxQuestionPromptCharacters, out var prompt))
            {
                error = $"ask_user requires prompt: one nonblank question of at most {ChannelPresentationContract.MaxQuestionPromptCharacters} characters.";
                return false;
            }
            if (!root.TryGetProperty("choices", out var choicesValue)
                || choicesValue.ValueKind != JsonValueKind.Array
                || choicesValue.GetArrayLength() is < 2 or > ChannelPresentationContract.MaxQuestionChoices)
            {
                error = $"ask_user requires choices: an array of 2 to {ChannelPresentationContract.MaxQuestionChoices} objects, " +
                    "for example [{\"label\":\"Yes\"},{\"label\":\"No\",\"description\":\"Stop here.\"}]. " +
                    "Use allow_custom_response for free-form answers.";
                return false;
            }
            if (!TryBoolean(root, "allow_multiple", out var allowMultiple)
                || !TryBoolean(root, "allow_custom_response", out var allowCustom))
            {
                error = "ask_user allow_multiple and allow_custom_response must be booleans (true or false) when present.";
                return false;
            }
            string? intent = null;
            if (root.TryGetProperty("intent", out var intentValue))
            {
                if (intentValue.ValueKind != JsonValueKind.String || intentValue.GetString() != RequestBuildModeIntent)
                {
                    error = $"ask_user intent must be \"{RequestBuildModeIntent}\" (a coding conversation in Plan mode asking to switch to Build mode), or omitted.";
                    return false;
                }
                intent = RequestBuildModeIntent;
            }

            var choices = new List<Choice>();
            var convertedStrings = false;
            var droppedDescriptions = false;
            foreach (var value in choicesValue.EnumerateArray())
            {
                var number = choices.Count + 1;
                string? label;
                string? description = null;
                // A bare string choice is exactly a label with no description.
                if (value.ValueKind == JsonValueKind.String)
                {
                    label = Normalize(value.GetString(), ChannelPresentationContract.MaxChoiceLabelCharacters);
                    convertedStrings = true;
                }
                else
                {
                    var choiceProperties = new HashSet<string>(StringComparer.Ordinal);
                    if (value.ValueKind != JsonValueKind.Object
                        || value.EnumerateObject().Any(property =>
                            !choiceProperties.Add(property.Name)
                            || property.Name is not ("label" or "description")))
                    {
                        error = $"ask_user choice {number} must be an object with label and optional description only.";
                        return false;
                    }
                    TryString(value, "label", ChannelPresentationContract.MaxChoiceLabelCharacters, out label);
                    if (value.TryGetProperty("description", out var descriptionValue))
                    {
                        if (descriptionValue.ValueKind == JsonValueKind.Null
                            || descriptionValue.ValueKind == JsonValueKind.String
                            && string.IsNullOrWhiteSpace(descriptionValue.GetString()))
                            droppedDescriptions = true;
                        else if (!TryString(value, "description",
                                ChannelPresentationContract.MaxChoiceDescriptionCharacters, out description))
                        {
                            error = $"ask_user choice {number} description must be a string of at most {ChannelPresentationContract.MaxChoiceDescriptionCharacters} characters; omit it when there is none.";
                            return false;
                        }
                    }
                }
                if (label is null)
                {
                    error = $"ask_user choice {number} requires a nonblank label of at most {ChannelPresentationContract.MaxChoiceLabelCharacters} characters.";
                    return false;
                }
                choices.Add(new(label, description));
            }
            var duplicate = choices.GroupBy(choice => choice.Label, StringComparer.Ordinal)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate is not null)
            {
                error = $"ask_user choice labels must be unique; '{TextBounds.BoundDiagnostic(duplicate.Key, 100)}' appears more than once.";
                return false;
            }
            arguments = new(prompt!, choices.AsReadOnly(), allowMultiple, allowCustom,
                ToolResultNote.Join(
                    convertedStrings ? "Read string choices as labels; send choices as {\"label\":...} objects." : null,
                    droppedDescriptions ? "Dropped empty choice descriptions; omit description when there is none." : null),
                intent);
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

    /// <summary>
    /// Why this call's intent does not apply here, or null: <c>request_build_mode</c> is valid only
    /// in a coding conversation's own run (not a subagent child) while it is in Plan mode. A refused
    /// call asks nothing, so the model can ask again without the intent.
    /// </summary>
    internal static string? IntentRefusal(Arguments arguments, bool coding, CodingMode mode)
    {
        if (arguments.Intent != RequestBuildModeIntent) return null;
        var reason = !coding ? "this is not a coding conversation"
            : mode != CodingMode.Plan ? "this conversation is already in Build mode, so you may change files now"
            : null;
        return reason is null ? null
            : $"ask_user was not run: intent {RequestBuildModeIntent} asks the user to switch a coding conversation from Plan to Build mode, but {reason}. Ask without intent if you still need an answer.";
    }

    internal static UserQuestion ToQuestion(Guid executionId, Arguments arguments) =>
        new(executionId.ToString("N"), arguments.Prompt,
            arguments.Choices.Select((choice, index) => new UserQuestionChoice(
                (index + 1).ToString(CultureInfo.InvariantCulture),
                choice.Label, choice.Description)).ToArray(),
            arguments.AllowMultiple, arguments.AllowCustomResponse);

    // A channel has no Switch to Build control (the web's card switches the mode and then answers): an answer there is
    // only an answer, and the conversation stays in Plan mode. The channel's card says how to switch.
    internal const string ChannelBuildModeHint = "To switch, send /build here; an answer alone leaves this conversation in Plan mode.";

    /// <summary>The question as a channel shows it: as asked, with the way to switch for a Build-mode request (when it fits).</summary>
    internal static UserQuestion ToChannelQuestion(Guid executionId, Arguments arguments)
    {
        var question = ToQuestion(executionId, arguments);
        var prompt = question.Prompt + "\n\n" + ChannelBuildModeHint;
        return arguments.Intent == RequestBuildModeIntent && prompt.Length <= ChannelPresentationContract.MaxQuestionPromptCharacters
            ? question with { Prompt = prompt } : question;
    }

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

    internal static string ProviderResult(string? note = null) =>
        ToolResultNote.Append(JsonSerializer.Serialize(new
        {
            status = "awaiting_user",
            instruction = "Stop now and wait for the user's next message."
        }), note);

    // Surrounding whitespace carries no meaning in a rendered question or choice.
    private static bool TryString(
        JsonElement value,
        string name,
        int maximum,
        out string? result)
    {
        result = value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? Normalize(property.GetString(), maximum)
            : null;
        return result is not null;
    }

    private static string? Normalize(string? text, int maximum)
    {
        text = text?.Trim();
        return !string.IsNullOrEmpty(text) && TextBounds.IsPersistable(text) && text.Length <= maximum ? text : null;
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
        bool AllowCustomResponse,
        string? Note = null,
        string? Intent = null);
}
