using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// The curator's structured results (docs/design/feedback.md section 7.4). The model ends every call by calling one
/// submit tool whose arguments are validated here; anything else is refused back to the model with the reasons, so it can
/// correct itself within its step budget, and a call that never submits a valid result fails. Every field is required by
/// the schema (absent values have an explicit "none" or an empty list). The submit tools opt out of decoder enforcement
/// (RequiresStrictArguments: false), like the web tools: on GB10 (TensorFold, gemma4-26b-a4b) the schema-constrained submit
/// call ran into the 10-minute request timeout in three live triages (research steps took seconds), and without the constraint
/// the triage completed (review/feedback/implementation.md section 7.5). The server validates every field anyway. Identifiers are accepted only when the curator was given or looked up
/// that submission or topic in this call, so a result cannot point at something it never saw.
/// </summary>
internal static class FeedbackCurationOutput
{
    internal const string AnalysisTool = "submit_analysis";
    internal const string OverviewTool = "submit_overview";
    internal const string TopicTool = "submit_topic";

    internal const int MaximumReplyLength = 12_000;
    internal const int MaximumSummaryLength = 1_000;
    internal const int MaximumAnalysisLength = 6_000;
    internal const int MaximumContributionLength = 1_000;
    internal const int MaximumTitleLength = 160;
    internal const int MaximumDescriptionLength = 4_000;
    internal const int MaximumFindingLength = 1_500;
    internal const int MaximumFindings = 30;
    internal const int MaximumSources = 20;
    internal const int MaximumLinks = 10;
    internal const int MaximumAreas = 5;
    internal const int MaximumRelated = 10;
    /// <summary>A stored analysis or topic version: the bounds above with JSON overhead, and a check in the database.</summary>
    internal const int MaximumStoredBytes = 131_072;

    internal static readonly string[] Verdicts = ["actionable", "needs_information", "not_actionable", "likely_spam"];
    internal static readonly string[] Severities = ["none", "low", "medium", "high", "critical"];
    internal static readonly string[] Sizes = ["S", "M", "L"];
    internal static readonly string[] AnalysisSizes = ["S", "M", "L", "unknown"];
    internal static readonly string[] Impacts = ["low", "medium", "high"];
    internal static readonly string[] TopicCategories = ["bug", "enhancement", "other", "mixed"];

    /// <summary>What the call may cite: the source snapshot, and the submissions and topics it was given or looked up.</summary>
    internal sealed class Knowledge(Func<string, bool> sourceExists)
    {
        internal Func<string, bool> SourceExists { get; } = sourceExists;
        internal HashSet<Guid> Feedback { get; } = [];
        internal HashSet<Guid> Topics { get; } = [];
    }

    private static object StringSchema(int maximum, int minimum = 1, string? description = null) =>
        description is null ? new { type = "string", minLength = minimum, maxLength = maximum }
            : new { type = "string", minLength = minimum, maxLength = maximum, description };

    private static object Enum(string[] values, string? description = null) =>
        description is null ? new { type = "string", @enum = values } : new { type = "string", @enum = values, description };

    private static readonly object SourceSchema = new
    {
        type = "array",
        maxItems = MaximumSources,
        description = "Source files that matter, from search_source/read_source only.",
        items = new
        {
            type = "object",
            properties = new
            {
                path = StringSchema(300, description: "Path exactly as search_source/read_source gave it."),
                startLine = new { type = "integer", minimum = 0, description = "First relevant line; 0 for the whole file." },
                endLine = new { type = "integer", minimum = 0, description = "Last relevant line; 0 for the whole file." },
                note = StringSchema(300, 0, "Why this file matters."),
            },
            required = new[] { "path", "startLine", "endLine", "note" },
            additionalProperties = false,
        },
    };

    private static readonly object LinkSchema = new
    {
        type = "array",
        maxItems = MaximumLinks,
        description = "Web pages that support the analysis (http or https).",
        items = new
        {
            type = "object",
            properties = new { url = StringSchema(WebFetchTool.MaximumUrlLength), title = StringSchema(200, 0) },
            required = new[] { "url", "title" },
            additionalProperties = false,
        },
    };

    private static readonly object AreasSchema = new
    {
        type = "array",
        maxItems = MaximumAreas,
        description = "Product areas, short names such as Chat, Settings, Providers, Memory, Channels, Coding, Feedback.",
        items = StringSchema(60),
    };

    internal static readonly HarnessToolDefinition AnalysisDefinition = new(AnalysisTool,
        "Submit your analysis of this feedback and your message to the Administrators. Call it exactly once, when your " +
        "research is done; it ends your turn. Refused results come back with the reasons: fix them and call it again.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                reply = StringSchema(MaximumReplyLength, description: "Your message in the review thread, plain text with short paragraphs or lists."),
                summary = StringSchema(MaximumSummaryLength, description: "What the submitter reports or asks for, in one paragraph."),
                verdict = Enum(Verdicts, "Vetting: actionable, needs_information, not_actionable or likely_spam."),
                verdictReason = StringSchema(MaximumSummaryLength, description: "Why that verdict."),
                severity = Enum(Severities, "Bugs only: how badly it hurts users; none for other categories."),
                size = Enum(AnalysisSizes, "Implementation size: S (hours), M (days), L (weeks), or unknown."),
                areas = AreasSchema,
                analysis = StringSchema(MaximumAnalysisLength, 0, "Bug: the suspected cause with file paths. Enhancement: an implementation sketch with file paths."),
                sources = SourceSchema,
                links = LinkSchema,
                related = new
                {
                    type = "array",
                    maxItems = MaximumRelated,
                    description = "Other submissions that overlap, only ids you were given or looked up.",
                    items = new
                    {
                        type = "object",
                        properties = new { feedbackId = StringSchema(36, 36), reason = StringSchema(300) },
                        required = new[] { "feedbackId", "reason" },
                        additionalProperties = false,
                    },
                },
                relatedTopics = new
                {
                    type = "array",
                    maxItems = MaximumRelated,
                    description = "Overview topics this belongs with, only ids you were given or looked up.",
                    items = new
                    {
                        type = "object",
                        properties = new { topicId = StringSchema(36, 36), reason = StringSchema(300) },
                        required = new[] { "topicId", "reason" },
                        additionalProperties = false,
                    },
                },
            },
            required = new[] { "reply", "summary", "verdict", "verdictReason", "severity", "size", "areas", "analysis", "sources", "links", "related", "relatedTopics" },
            additionalProperties = false,
        }), RequiresStrictArguments: false);

    private static readonly object TopicSchema = new
    {
        type = "object",
        properties = new
        {
            title = StringSchema(MaximumTitleLength, description: "A short, specific title."),
            description = StringSchema(MaximumDescriptionLength, description: "What the submissions together report or ask for."),
            category = Enum(TopicCategories),
            areas = AreasSchema,
            severity = Enum(Severities, "The worst user impact of a reported bug; none if no bug."),
            impact = Enum(Impacts, "How many users and how much it matters."),
            size = Enum(Sizes, "Implementation size: S (hours), M (days), L (weeks)."),
            findings = new
            {
                type = "array",
                minItems = 1,
                maxItems = MaximumFindings,
                description = "Every distinct detail, research finding or proposal, each with the submissions it came from.",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        text = StringSchema(MaximumFindingLength),
                        feedbackIds = new { type = "array", minItems = 1, maxItems = 50, items = StringSchema(36, 36) },
                        sources = SourceSchema,
                        links = LinkSchema,
                    },
                    required = new[] { "text", "feedbackIds", "sources", "links" },
                    additionalProperties = false,
                },
            },
        },
        required = new[] { "title", "description", "category", "areas", "severity", "impact", "size", "findings" },
        additionalProperties = false,
    };

    internal static readonly HarnessToolDefinition OverviewDefinition = new(OverviewTool,
        "Submit where this ready submission goes in the overview: join an existing topic (rewriting it to include every new " +
        "detail) or create a new one. Call it exactly once; refused results come back with the reasons.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                decision = Enum(["join", "create"]),
                topicId = StringSchema(36, 0, "The topic joined; empty when creating."),
                contribution = StringSchema(MaximumContributionLength, description: "What this submission adds to the topic."),
                topic = TopicSchema,
            },
            required = new[] { "decision", "topicId", "contribution", "topic" },
            additionalProperties = false,
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition TopicDefinition = new(TopicTool,
        "Submit the rewritten topic. Call it exactly once; refused results come back with the reasons.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { topic = TopicSchema },
            required = new[] { "topic" },
            additionalProperties = false,
        }), RequiresStrictArguments: false);

    internal sealed record Analysis(JsonObject Value, string Reply);
    internal sealed record Overview(bool Join, Guid? TopicId, string Contribution, JsonObject Topic);

    /// <summary>Thrown with every problem found, for the model to correct.</summary>
    internal sealed class Rejected(IReadOnlyList<string> problems) : Exception(string.Join(" ", problems))
    {
        internal IReadOnlyList<string> Problems { get; } = problems;
    }

    private sealed class Reader(List<string> problems)
    {
        internal List<string> Problems { get; } = problems;

        internal string Text(JsonObject source, string name, int maximum, int minimum = 1)
        {
            if (source[name] is not JsonValue value || !value.TryGetValue<string>(out var text))
            {
                Problems.Add($"{name} must be a string.");
                return "";
            }
            text = text.Trim();
            if (text.Length < minimum || text.Length > maximum || !TextBounds.IsPersistable(text) || text.Contains('\0'))
                Problems.Add($"{name} must be {minimum}–{maximum} characters of text.");
            return text;
        }

        internal string Choice(JsonObject source, string name, string[] values)
        {
            var text = source[name] is JsonValue value && value.TryGetValue<string>(out var raw) ? raw : null;
            if (text is null || !values.Contains(text, StringComparer.Ordinal))
            {
                Problems.Add($"{name} must be one of: {string.Join(", ", values)}.");
                return values[0];
            }
            return text;
        }

        internal JsonArray Array(JsonObject source, string name, int maximum, int minimum = 0)
        {
            if (source[name] is not JsonArray array)
            {
                Problems.Add($"{name} must be an array.");
                return [];
            }
            if (array.Count < minimum || array.Count > maximum) Problems.Add($"{name} must have {minimum}–{maximum} items.");
            return array;
        }

        internal JsonObject? Object(JsonNode? node, string what)
        {
            if (node is JsonObject value) return value;
            Problems.Add($"{what} must be an object.");
            return null;
        }

        internal void Exactly(JsonObject source, string what, params string[] names)
        {
            foreach (var (key, _) in source)
                if (!names.Contains(key, StringComparer.Ordinal)) Problems.Add($"{what} has an unknown field ({(key.Length <= 40 ? key : key[..40])}).");
        }

        internal Guid? Id(string text, string what)
        {
            if (Guid.TryParseExact(text, "D", out var id)) return id;
            Problems.Add($"{what} is not an id ({(text.Length <= 40 ? text : text[..40])}).");
            return null;
        }
    }

    private static JsonObject Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 8 }) as JsonObject
                ?? throw new Rejected(["The arguments must be one JSON object."]);
        }
        catch (JsonException) { throw new Rejected(["The arguments are not valid JSON."]); }
    }

    private static JsonArray Sources(Reader reader, JsonObject source, Knowledge knowledge)
    {
        var result = new JsonArray();
        foreach (var node in reader.Array(source, "sources", MaximumSources))
        {
            if (reader.Object(node, "Each source") is not { } item) continue;
            reader.Exactly(item, "A source", "path", "startLine", "endLine", "note");
            var path = reader.Text(item, "path", 300);
            var start = Line(reader, item, "startLine");
            var end = Line(reader, item, "endLine");
            if (path.Length > 0 && !knowledge.SourceExists(path)) reader.Problems.Add($"Source path {Shorten(path)} is not in the source snapshot; cite paths exactly as search_source returned them.");
            if (end != 0 && end < start) reader.Problems.Add($"Source {Shorten(path)}: endLine is before startLine.");
            result.Add(new JsonObject { ["path"] = path, ["startLine"] = start, ["endLine"] = end, ["note"] = reader.Text(item, "note", 300, 0) });
        }
        return result;
    }

    private static int Line(Reader reader, JsonObject item, string name)
    {
        if (item[name] is JsonValue value && value.TryGetValue<int>(out var line) && line >= 0) return line;
        reader.Problems.Add($"{name} must be a non-negative integer.");
        return 0;
    }

    private static JsonArray Links(Reader reader, JsonObject source)
    {
        var result = new JsonArray();
        foreach (var node in reader.Array(source, "links", MaximumLinks))
        {
            if (reader.Object(node, "Each link") is not { } item) continue;
            reader.Exactly(item, "A link", "url", "title");
            var url = reader.Text(item, "url", WebFetchTool.MaximumUrlLength);
            if (url.Length > 0 && !WebFetchTool.TryParseUrl(url, out _, out var reason)) reader.Problems.Add($"Link {Shorten(url)}: {reason}.");
            result.Add(new JsonObject { ["url"] = url, ["title"] = reader.Text(item, "title", 200, 0) });
        }
        return result;
    }

    private static JsonArray Areas(Reader reader, JsonObject source)
    {
        var result = new JsonArray();
        foreach (var node in reader.Array(source, "areas", MaximumAreas))
        {
            var area = node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : null;
            if (area is null || area.Length is < 1 or > 60 || !TextBounds.IsPersistable(area)) reader.Problems.Add("Each area must be 1–60 characters.");
            else if (!result.Any(existing => string.Equals(existing!.GetValue<string>(), area, StringComparison.OrdinalIgnoreCase))) result.Add(area);
        }
        return result;
    }

    private static string Shorten(string text) => text.Length <= 80 ? text : text[..80] + "…";

    internal static Analysis ParseAnalysis(string json, Knowledge knowledge)
    {
        var source = Parse(json);
        var reader = new Reader([]);
        reader.Exactly(source, "The analysis", "reply", "summary", "verdict", "verdictReason", "severity", "size", "areas", "analysis",
            "sources", "links", "related", "relatedTopics");
        var reply = reader.Text(source, "reply", MaximumReplyLength);
        var related = new JsonArray();
        foreach (var node in reader.Array(source, "related", MaximumRelated))
        {
            if (reader.Object(node, "Each related item") is not { } item) continue;
            reader.Exactly(item, "A related item", "feedbackId", "reason");
            var id = reader.Id(reader.Text(item, "feedbackId", 36, 36), "related feedbackId");
            if (id is { } known && !knowledge.Feedback.Contains(known))
                reader.Problems.Add($"related feedbackId {known} was neither given to you nor looked up; cite only submissions you saw.");
            related.Add(new JsonObject { ["feedbackId"] = id?.ToString("D"), ["reason"] = reader.Text(item, "reason", 300) });
        }
        var topics = new JsonArray();
        foreach (var node in reader.Array(source, "relatedTopics", MaximumRelated))
        {
            if (reader.Object(node, "Each related topic") is not { } item) continue;
            reader.Exactly(item, "A related topic", "topicId", "reason");
            var id = reader.Id(reader.Text(item, "topicId", 36, 36), "relatedTopics topicId");
            if (id is { } known && !knowledge.Topics.Contains(known))
                reader.Problems.Add($"topicId {known} was neither given to you nor looked up; cite only topics you saw.");
            topics.Add(new JsonObject { ["topicId"] = id?.ToString("D"), ["reason"] = reader.Text(item, "reason", 300) });
        }
        var value = new JsonObject
        {
            ["summary"] = reader.Text(source, "summary", MaximumSummaryLength),
            ["verdict"] = reader.Choice(source, "verdict", Verdicts),
            ["verdictReason"] = reader.Text(source, "verdictReason", MaximumSummaryLength),
            ["severity"] = reader.Choice(source, "severity", Severities),
            ["size"] = reader.Choice(source, "size", AnalysisSizes),
            ["areas"] = Areas(reader, source),
            ["analysis"] = reader.Text(source, "analysis", MaximumAnalysisLength, 0),
            ["sources"] = Sources(reader, source, knowledge),
            ["links"] = Links(reader, source),
            ["related"] = related,
            ["relatedTopics"] = topics,
        };
        if (reader.Problems.Count > 0) throw new Rejected(reader.Problems);
        return new(value, reply);
    }

    /// <summary>A topic as written by the curator; every finding names submissions among <paramref name="members"/>.</summary>
    private static JsonObject Topic(Reader reader, JsonObject source, Knowledge knowledge, IReadOnlySet<Guid> members)
    {
        reader.Exactly(source, "The topic", "title", "description", "category", "areas", "severity", "impact", "size", "findings");
        var findings = new JsonArray();
        foreach (var node in reader.Array(source, "findings", MaximumFindings, 1))
        {
            if (reader.Object(node, "Each finding") is not { } item) continue;
            reader.Exactly(item, "A finding", "text", "feedbackIds", "sources", "links");
            var ids = new JsonArray();
            foreach (var idNode in reader.Array(item, "feedbackIds", 50, 1))
            {
                var text = idNode is JsonValue value && value.TryGetValue<string>(out var raw) ? raw : "";
                if (reader.Id(text, "A finding's feedbackId") is not { } id) continue;
                if (!members.Contains(id)) reader.Problems.Add($"Finding cites {id}, which is not a submission of this topic.");
                else if (!ids.Any(existing => existing!.GetValue<string>() == id.ToString("D"))) ids.Add(id.ToString("D"));
            }
            findings.Add(new JsonObject
            {
                ["text"] = reader.Text(item, "text", MaximumFindingLength),
                ["feedbackIds"] = ids,
                ["sources"] = Sources(reader, item, knowledge),
                ["links"] = Links(reader, item),
            });
        }
        return new JsonObject
        {
            ["title"] = reader.Text(source, "title", MaximumTitleLength),
            ["description"] = reader.Text(source, "description", MaximumDescriptionLength),
            ["category"] = reader.Choice(source, "category", TopicCategories),
            ["areas"] = Areas(reader, source),
            ["severity"] = reader.Choice(source, "severity", Severities),
            ["impact"] = reader.Choice(source, "impact", Impacts),
            ["size"] = reader.Choice(source, "size", Sizes),
            ["findings"] = findings,
        };
    }

    /// <param name="activeTopics">Each topic the submission may join, with its current members.</param>
    internal static Overview ParseOverview(string json, Guid feedbackId, Knowledge knowledge, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> activeTopics)
    {
        var source = Parse(json);
        var reader = new Reader([]);
        reader.Exactly(source, "The result", "decision", "topicId", "contribution", "topic");
        var join = reader.Choice(source, "decision", ["join", "create"]) == "join";
        var topicText = reader.Text(source, "topicId", 36, 0);
        Guid? topicId = null;
        HashSet<Guid> members = [feedbackId];
        if (join)
        {
            topicId = reader.Id(topicText, "topicId");
            if (topicId is { } id)
            {
                if (!activeTopics.TryGetValue(id, out var current) || !knowledge.Topics.Contains(id))
                    reader.Problems.Add($"topicId {id} is not an open overview topic you were given or looked up.");
                else members.UnionWith(current);
            }
        }
        else if (topicText.Length > 0) reader.Problems.Add("topicId must be empty when creating a topic.");
        var contribution = reader.Text(source, "contribution", MaximumContributionLength);
        var topic = reader.Object(source["topic"], "topic") is { } topicSource ? Topic(reader, topicSource, knowledge, members) : [];
        if (reader.Problems.Count == 0 && !CitesSubmission(topic, feedbackId))
            reader.Problems.Add($"No finding cites this submission ({feedbackId}); attribute what it contributed.");
        if (reader.Problems.Count > 0) throw new Rejected(reader.Problems);
        return new(join, topicId, contribution, topic);
    }

    internal static JsonObject ParseTopic(string json, Knowledge knowledge, IReadOnlySet<Guid> members)
    {
        var source = Parse(json);
        var reader = new Reader([]);
        reader.Exactly(source, "The result", "topic");
        var topic = reader.Object(source["topic"], "topic") is { } topicSource ? Topic(reader, topicSource, knowledge, members) : [];
        if (reader.Problems.Count > 0) throw new Rejected(reader.Problems);
        return topic;
    }

    private static bool CitesSubmission(JsonObject topic, Guid feedbackId) =>
        topic["findings"] is JsonArray findings && findings.Any(finding => finding?["feedbackIds"] is JsonArray ids
            && ids.Any(id => id?.GetValue<string>() == feedbackId.ToString("D")));

    /// <summary>
    /// The overview's ranking, computed by the server from the topic's own fields and its report count, so it is the same
    /// rule for every topic and needs no model call to update: (severity + impact) × (1 + ln reports) ÷ size, × 10.
    /// </summary>
    internal static int Priority(JsonObject topic, int reports)
    {
        var severity = (topic["severity"]?.GetValue<string>()) switch { "critical" => 4, "high" => 3, "medium" => 2, _ => 1 };
        var impact = (topic["impact"]?.GetValue<string>()) switch { "high" => 3, "medium" => 2, _ => 1 };
        var size = (topic["size"]?.GetValue<string>()) switch { "L" => 3, "M" => 2, _ => 1 };
        return (int)Math.Round((severity + impact) * (1 + Math.Log(Math.Max(1, reports))) / size * 10);
    }
}
