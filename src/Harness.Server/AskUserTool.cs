using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class AskUserTool
{
    internal const string Name = "ask_user";
    internal const int MaxQuestions = 96;

    /// <summary>The one <c>intent</c>: a coding conversation in Plan mode asks the user to switch to Build mode.</summary>
    internal const string RequestBuildModeIntent = "request_build_mode";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Call this to give someone choices to pick from (rendered as controls or numbered replies), or to ask what " +
        "only they know: for a blocking choice, ambiguity or needed approval, or when asked for options to choose; a list or " +
        "markup in your reply text is not a choice control. Put everything you need to know now in one call. The user " +
        "can always type an answer, so add no choice for \"other\". Final tool: it ends your turn, do not restate the questions.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                questions = new
                {
                    type = "array",
                    minItems = 1,
                    maxItems = MaxQuestions,
                    items = new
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
                                description = "Omit when only a typed answer makes sense.",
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
                            }
                        },
                        required = new[] { "prompt" },
                        additionalProperties = false
                    }
                },
                intent = new
                {
                    type = "string",
                    @enum = new[] { RequestBuildModeIntent },
                    description = "Only in a coding conversation in Plan mode, with one question: request_build_mode when the plan is ready and " +
                        "the question asks the user to switch to Build mode (the user gets a Switch to Build control)."
                }
            },
            required = new[] { "questions" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    /// <summary>
    /// Reads a call: <c>questions</c>, or one question's own fields at the top level, the form before several questions could be
    /// asked. That form stays: calls in histories and stored rows have it, and models write it from habit. In both, a question
    /// may use the names other agents' tools give the same fields (question, options, multiSelect, header); the last two of
    /// the earlier form, allow_custom_response, and header say nothing here and are ignored. The stored provider arguments are
    /// read again with this (<see cref="ProjectQuestions"/>), so whatever is accepted once stays accepted.
    /// </summary>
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
                error = "ask_user arguments must be one JSON object with questions.";
                return false;
            }
            string? intent = null;
            if (root.TryGetProperty("intent", out var intentValue) && intentValue.ValueKind != JsonValueKind.Null)
            {
                if (intentValue.ValueKind != JsonValueKind.String || intentValue.GetString() != RequestBuildModeIntent)
                {
                    error = $"ask_user intent must be \"{RequestBuildModeIntent}\" (a coding conversation in Plan mode asking to switch to Build mode), or omitted.";
                    return false;
                }
                intent = RequestBuildModeIntent;
            }

            var notes = new Notes();
            var questions = new List<Question>();
            if (root.TryGetProperty("questions", out var asked))
            {
                if (UnsupportedProperty(root, static name => name is "questions" or "intent" or "allow_custom_response") is { } unsupported)
                {
                    error = unsupported + "; use only questions and intent. A question's prompt, choices and allow_multiple go inside its entry in questions.";
                    return false;
                }
                if (asked.ValueKind != JsonValueKind.Array || asked.GetArrayLength() is < 1 or > MaxQuestions)
                {
                    error = $"ask_user questions must be an array of 1 to {MaxQuestions} objects, for example " +
                        "[{\"prompt\":\"Which one?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]},{\"prompt\":\"What is its name?\"}].";
                    return false;
                }
                foreach (var value in asked.EnumerateArray())
                {
                    if (!TryQuestion(value, $"ask_user question {questions.Count + 1}: ", notes, out var question, out error)) return false;
                    questions.Add(question!);
                }
            }
            else
            {
                if (!TryQuestion(root, "ask_user ", notes, out var question, out error, topLevel: true)) return false;
                questions.Add(question!);
            }
            if (intent is not null && questions.Count != 1)
            {
                error = $"ask_user intent {RequestBuildModeIntent} takes exactly one question. Ask the others in a call without intent.";
                return false;
            }
            arguments = new(questions.AsReadOnly(), notes.Text, intent);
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

    private sealed class Notes
    {
        internal bool ConvertedStrings, DroppedDescriptions;

        internal string? Text => ToolResultNote.Join(
            ConvertedStrings ? "Read string choices as labels; send choices as {\"label\":...} objects." : null,
            DroppedDescriptions ? "Dropped empty choice descriptions; omit description when there is none." : null);
    }

    // at names the question in an error: "ask_user question 3: ", or "ask_user " for a question at the top level.
    private static bool TryQuestion(JsonElement value, string at, Notes notes, out Question? question, out string? error,
        bool topLevel = false)
    {
        question = null;
        error = null;
        if (value.ValueKind != JsonValueKind.Object)
        {
            error = at + "must be an object with prompt and optional choices and allow_multiple.";
            return false;
        }
        if (UnsupportedProperty(value, name => name is "prompt" or "question" or "choices" or "options" or "allow_multiple"
                or "multiSelect" or "allow_custom_response" or "header" || topLevel && name == "intent") is { } unsupported)
        {
            error = (topLevel ? unsupported : at + unsupported["ask_user ".Length..]) + (topLevel
                ? "; send questions, an array of objects with prompt, choices and allow_multiple."
                : "; use only prompt, choices and allow_multiple.");
            return false;
        }
        if (!TryField(value, "prompt", "question", out var promptValue, out error)
            || !TryField(value, "choices", "options", out var choicesValue, out error)
            || !TryField(value, "allow_multiple", "multiSelect", out var multipleValue, out error))
        {
            error = at + error;
            return false;
        }
        if (Text(promptValue, ChannelPresentationContract.MaxQuestionPromptCharacters) is not { } prompt)
        {
            error = at + $"requires prompt: one nonblank question of at most {ChannelPresentationContract.MaxQuestionPromptCharacters} characters.";
            return false;
        }
        if (Boolean(multipleValue) is not { } allowMultiple)
        {
            error = at + "allow_multiple must be a boolean (true or false) when present.";
            return false;
        }
        var choices = new List<Choice>();
        // No choices, or none in the list: a question for a typed answer.
        if (choicesValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && !(choicesValue.ValueKind == JsonValueKind.Array && choicesValue.GetArrayLength() == 0))
        {
            if (choicesValue.ValueKind != JsonValueKind.Array
                || choicesValue.GetArrayLength() is < 2 or > ChannelPresentationContract.MaxQuestionChoices)
            {
                error = at + $"choices must be an array of 2 to {ChannelPresentationContract.MaxQuestionChoices} objects, " +
                    "for example [{\"label\":\"Yes\"},{\"label\":\"No\",\"description\":\"Stop here.\"}]. " +
                    "Omit choices when only a typed answer makes sense.";
                return false;
            }
            foreach (var item in choicesValue.EnumerateArray())
            {
                if (!TryChoice(item, at + $"choice {choices.Count + 1} ", notes, out var choice, out error)) return false;
                choices.Add(choice!);
            }
            var duplicate = choices.GroupBy(choice => choice.Label, StringComparer.Ordinal)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate is not null)
            {
                error = at + $"choice labels must be unique; '{TextBounds.BoundDiagnostic(duplicate.Key, 100)}' appears more than once.";
                return false;
            }
        }
        question = new(prompt, choices.AsReadOnly(), allowMultiple && choices.Count > 0);
        return true;
    }

    private static bool TryChoice(JsonElement value, string at, Notes notes, out Choice? choice, out string? error)
    {
        choice = null;
        error = null;
        string? label;
        string? description = null;
        // A bare string choice is exactly a label with no description.
        if (value.ValueKind == JsonValueKind.String)
        {
            label = Text(value, ChannelPresentationContract.MaxChoiceLabelCharacters);
            notes.ConvertedStrings = true;
        }
        else
        {
            if (value.ValueKind != JsonValueKind.Object
                || UnsupportedProperty(value, static name => name is "label" or "description") is not null)
            {
                error = at + "must be an object with label and optional description only.";
                return false;
            }
            label = value.TryGetProperty("label", out var labelValue)
                ? Text(labelValue, ChannelPresentationContract.MaxChoiceLabelCharacters) : null;
            if (value.TryGetProperty("description", out var descriptionValue))
            {
                if (descriptionValue.ValueKind == JsonValueKind.Null
                    || descriptionValue.ValueKind == JsonValueKind.String
                    && string.IsNullOrWhiteSpace(descriptionValue.GetString()))
                    notes.DroppedDescriptions = true;
                else if ((description = Text(descriptionValue, ChannelPresentationContract.MaxChoiceDescriptionCharacters)) is null)
                {
                    error = at + $"description must be a string of at most {ChannelPresentationContract.MaxChoiceDescriptionCharacters} characters; omit it when there is none.";
                    return false;
                }
            }
        }
        if (label is null)
        {
            error = at + $"requires a nonblank label of at most {ChannelPresentationContract.MaxChoiceLabelCharacters} characters.";
            return false;
        }
        choice = new(label, description);
        return true;
    }

    private static string? UnsupportedProperty(JsonElement value, Func<string, bool> supported)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Add(property.Name))
                return $"ask_user arguments contain duplicate property '{TextBounds.BoundDiagnostic(property.Name, 100)}'";
            if (!supported(property.Name))
                return $"ask_user arguments contain unsupported property '{TextBounds.BoundDiagnostic(property.Name, 100)}'";
        }
        return null;
    }

    // Two names of one field are never resolved silently (ToolArgumentAliases).
    private static bool TryField(JsonElement value, string name, string alias, out JsonElement field, out string? error)
    {
        var named = value.TryGetProperty(name, out field);
        var aliased = value.TryGetProperty(alias, out var other);
        error = named && aliased ? $"has both '{alias}' and '{name}' for the same field. Send only '{name}'." : null;
        if (!named) field = other;
        return error is null;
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

    /// <summary>
    /// The identity of one question of a call: the call's tool execution for the first, a name-based GUID of the call and the
    /// position for each later one. A channel's card names its question by it, so an answer to an earlier card is never taken
    /// for the question that is open now.
    /// </summary>
    internal static Guid QuestionId(Guid executionId, int index)
    {
        if (index == 0) return executionId;
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.ASCII.GetBytes($"harness:ask_user:{executionId:N}:{index.ToString(CultureInfo.InvariantCulture)}"), hash);
        // RFC 9562 layout with version 5 (name-based), the form channel controls accept.
        hash[6] = (byte)(hash[6] & 0x0F | 0x50);
        hash[8] = (byte)(hash[8] & 0x3F | 0x80);
        return new Guid(hash[..16], bigEndian: true);
    }

    /// <summary>The call's questions as the web and the channels show them. A typed answer is always possible.</summary>
    internal static IReadOnlyList<UserQuestion> ToQuestions(Guid executionId, Arguments arguments) =>
        [.. arguments.Questions.Select((question, index) => new UserQuestion(
            QuestionId(executionId, index).ToString("N"), question.Prompt,
            [.. question.Choices.Select((choice, number) => new UserQuestionChoice(
                (number + 1).ToString(CultureInfo.InvariantCulture),
                choice.Label, choice.Description))],
            question.AllowMultiple, AllowCustomResponse: true))];

    // A channel has no Switch to Build control (the web's card switches the mode and then answers): an answer there is
    // only an answer, and the conversation stays in Plan mode. The channel's card says how to switch.
    internal const string ChannelBuildModeHint = "To switch, send /build here; an answer alone leaves this conversation in Plan mode.";

    /// <summary>The questions as a channel shows them: as asked, with the way to switch for a Build-mode request (when it fits).</summary>
    internal static IReadOnlyList<UserQuestion> ToChannelQuestions(Guid executionId, Arguments arguments)
    {
        var questions = ToQuestions(executionId, arguments);
        if (arguments.Intent != RequestBuildModeIntent) return questions;
        var prompt = questions[0].Prompt + "\n\n" + ChannelBuildModeHint;
        return prompt.Length <= ChannelPresentationContract.MaxQuestionPromptCharacters
            ? [questions[0] with { Prompt = prompt }] : questions;
    }

    internal static IReadOnlyList<UserQuestion>? ProjectQuestions(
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
        return ToQuestions(executionId, arguments!);
    }

    /// <summary>
    /// The reply text the asking run ends with, which the model reads again, a voice channel speaks and an export shows: one
    /// question in full, or several as a numbered list with their choices in brackets.
    /// </summary>
    internal static string AssistantContent(IReadOnlyList<UserQuestion> questions)
    {
        if (questions.Count == 1) return ChannelPresentationContract.QuestionFallback(questions[0]);
        var text = new StringBuilder($"I have {questions.Count} questions:");
        for (var index = 0; index < questions.Count; index++)
        {
            var question = questions[index];
            text.Append(CultureInfo.InvariantCulture, $"\n\n{index + 1}. {question.Prompt}");
            if (question.Choices.Count > 0)
                text.Append(question.AllowMultiple ? " (one or more of: " : " (").AppendJoin(" / ", question.Choices.Select(choice => choice.Label)).Append(')');
        }
        return text.ToString();
    }

    internal static string ProviderResult(string? note = null) =>
        ToolResultNote.Append(JsonSerializer.Serialize(new
        {
            status = "awaiting_user",
            instruction = "Stop now. The answer comes as a user message; until then this stays open."
        }), note);

    // Surrounding whitespace carries no meaning in a rendered question or choice.
    private static string? Text(JsonElement value, int maximum)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        return !string.IsNullOrEmpty(text) && TextBounds.IsPersistable(text) && text.Length <= maximum ? text : null;
    }

    // "true" and "false" as strings are read as the central normalizer reads them for a top-level property.
    private static bool? Boolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.True => true,
        JsonValueKind.String when value.GetString() is "true" or "false" => value.GetString() == "true",
        _ => null
    };

    internal sealed record Choice(string Label, string? Description);
    internal sealed record Question(string Prompt, IReadOnlyList<Choice> Choices, bool AllowMultiple);
    internal sealed record Arguments(
        IReadOnlyList<Question> Questions,
        string? Note = null,
        string? Intent = null);
}
