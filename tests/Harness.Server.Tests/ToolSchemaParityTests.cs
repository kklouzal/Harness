using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Harness.Server.Tests;

// Catalog-level schema/parser parity through the real admission path
// (RunWorker.AdmitToolCall: central normalizer + each tool's own parser).
// Every advertised property appears in at least one representative call that
// is valid against the advertised schema and accepted unchanged by the parser;
// undeclared and repeated properties are rejected; exact string literals of
// typed parameters and enum case variants are accepted only via the central
// normalizer. Nothing executes and no provider is called.
public sealed class ToolSchemaParityTests
{
    private const string Id = "11111111-1111-4111-8111-111111111111";
    private static readonly string Hash = new('a', 64);

    // Representative accepted calls per tool; together they use every property.
    private static readonly IReadOnlyDictionary<string, string[]> Coverage = new Dictionary<string, string[]>
    {
        ["exec"] =
        [
            """{"command":"printf ok","timeout_seconds":60,"parallel":true,"max_output_bytes":2048,"max_output_tokens":512}""",
            """{"command":"sleep 1","background":true,"steer_on_complete":true,"timeout_seconds":-1}""",
            """{"command":"sleep 1","background":true,"yield":true}"""
        ],
        ["playwright_page"] =
        [
            """{"action":"open","url":"https://example.org","device":"iPhone 13","idle_minutes":30,"session":"main"}""",
            """{"action":"open","url":"about:blank","mobile":true}""",
            """{"action":"find","pattern":"Sign.*in"}""",
            """{"action":"find","text":"Sign in"}""",
            """{"action":"snapshot","target":"e1","depth":4,"boxes":true}""",
            """{"action":"resize","width":800,"height":600}""",
            """{"action":"tab_select","index":0}""",
            """{"action":"screenshot","path":"shot.png","full_page":true,"high_resolution":true}"""
        ],
        ["playwright_act"] =
        [
            """{"action":"click","target":"e1","button":"left","modifiers":["Shift"],"session":"main"}""",
            """{"action":"fill","target":"e1","text":"query","submit":true}""",
            """{"action":"select","target":"e1","value":"two"}""",
            """{"action":"press","key":"Enter"}""",
            """{"action":"drag","target":"e1","target2":"e2"}""",
            """{"action":"drop","target":"e1","text":"x","content_type":"text/plain"}""",
            """{"action":"upload","paths":["a.txt"]}"""
        ],
        ["playwright_inspect"] =
        [
            """{"action":"console","level":"info","clear":true,"session":"main"}""",
            """{"action":"requests","filter":"api","include_static":true}""",
            """{"action":"request","index":1,"path":"request.json"}""",
            """{"action":"route","pattern":"**/api","status_code":200,"text":"{}","content_type":"application/json"}""",
            """{"action":"network","state":"offline"}""",
            """{"action":"evaluate","code":"el => el.textContent","target":"e1"}""",
            """{"action":"video_start","path":"video.webm","width":800,"height":600}""",
            """{"action":"state_load","path":"auth.json","idle_minutes":30}"""
        ],
        ["web_search"] =
        [
            """{"query":"ASP.NET Core","count":3,"freshness":"week","country":"US","language":"en","page":1,"spellcheck":false,"refresh":true}"""
        ],
        ["web_fetch"] =
        [
            """{"url":"https://example.org/docs/page","start":32768,"refresh":true}"""
        ],
        ["exec_interactive"] =
        [
            """{"action":"start","command":"python3 -i","rows":40,"columns":120,"wait_seconds":5}""",
            $$"""{"action":"interact","session_id":"{{Id}}","input":"q","raw":true}""",
            $$"""{"action":"interact","session_id":"{{Id}}","input_hex":"03"}""",
            $$"""{"action":"interact","session_id":"{{Id}}","input":"git chec","keys":["tab","enter"]}""",
            $$"""{"action":"close","session_id":"{{Id}}"}"""
        ],
        ["exec_status"] = [$$"""{"job_id":"{{Id}}","wait_seconds":30,"wait_until":"started","tail_bytes":1024,"max_output_tokens":256}"""],
        ["exec_history"] = ["""{"limit":10,"since":"2026-10-01T00:00:00Z","status":"failed","contains":"npm","nonzero_exit":true}"""],
        ["exec_cancel"] = [$$"""{"job_id":"{{Id}}"}"""],
        ["context_status"] = ["{}"],
        ["context_compact"] = ["""{"hint":"Keep current restrictions."}"""],
        ["file_list"] = ["""{"path":".","glob":"*.cs","recursive":true,"include_hidden":true,"limit":50}"""],
        ["file_search"] = ["""{"query":"Handle","path":"src","glob":"*.cs","regex":true,"case_sensitive":false,"include_hidden":true,"include_ignored":true,"limit":10}"""],
        ["file_read"] =
        [
            """{"path":"a.txt","encoding":"utf8","start_line":1,"end_line":5,"line_numbers":true}""",
            """{"path":"a.bin","encoding":"hex","start_byte":0,"max_bytes":256,"max_output_tokens":64}""",
            """{"path":"a.log","tail_lines":50}"""
        ],
        ["file_edit"] =
        [
            $$"""{"path":"a.txt","old_text":"a","new_text":"b","replace_all":true,"expected_sha256":"{{Hash}}","require_sha256_match":true}""",
            """{"path":"a.txt","edits":[{"old_text":"a","new_text":"b"},{"old_text":"c","new_text":"","replace_all":true}]}"""
        ],
        ["file_create"] = [$$"""{"path":"a.txt","content":"x","expected_sha256":"{{Hash}}"}"""],
        ["attach_file"] = ["""{"path":"a.txt","media_type":"text/plain"}"""],
        ["tts"] = ["""{"text":"Verified."}"""],
        ["image_generate"] =
        [
            """{"prompt":"A cup","negative_prompt":"blur","size":"portrait","background":true,"yield":true}"""
        ],
        ["image_edit"] =
        [
            """{"source_image":"in.png","prompt":"A cup","negative_prompt":"blur","strength":0.5}""",
            """{"source_image":"in.png","prompt":"A cup","negative_prompt":"blur","areas":[{"left":10,"top":20,"right":45.5,"bottom":60}],"invert_mask":true}""",
            """{"source_image":"in.png","prompt":"A cup","negative_prompt":"blur","mask_image":"mask.png","background":true,"yield":true}"""
        ],
        ["image_upscale"] = ["""{"source_image":"in.png","scale":4,"kind":"drawing","background":true,"yield":true}"""],
        ["video_generate"] =
        [
            """{"start_image":"in.png","prompt":"The cup steams"}""",
            """{"start_image":"in.png","prompt":"The cup steams","sound":"A quiet kitchen","end_image":"end.png","duration_seconds":7.5,"size":"large","quality":"best","model":"ltx-2.5","background":true,"yield":true}"""
        ],
        ["media_view"] = ["""{"path":"a.png"}"""],
        ["skill_lookup"] = ["""{"query":"PostgreSQL migration"}""", """{"id":"5b7c1f7e-6b0f-4a51-9d52-0c5f3a1c7e11","part":2}"""],
        ["skill_save"] = ["""{"note":"Restore a bundle's source and diff it."}"""],
        ["memory_search"] = ["""{"query":"test database","limit":5}"""],
        ["memory_get"] = [$$"""{"id":"memory:{{Id}}"}"""],
        ["memory_list"] = ["""{"limit":5}"""],
        ["memory_edit"] = ["""{"action":"remember","content":"The user prefers isolated test databases."}"""],
        ["cron_list"] = ["""{"limit":10,"offset":0}""", $$"""{"job_id":"{{Id}}"}"""],
        ["cron_edit"] =
        [
            """{"action":"create","prompt":"Daily report.","interval_seconds":86400,"max_run_duration_seconds":600,"isolated":true,"one_shot":false}""",
            $$"""{"action":"edit","job_id":"{{Id}}","expected_revision":1,"prompt":"Weekly report."}""",
            $$"""{"action":"remove","job_id":"{{Id}}","expected_revision":1}""",
            """{"action":"create","prompt":"Stand-up reminder.","at":"09:00","days":"weekdays","deliver":true}""",
            """{"action":"create","prompt":"Run this.","interval_seconds":86400,"one_shot":true,"first_run_at":"2099-01-31T17:00:00"}""",
            $$"""{"action":"pause","job_id":"{{Id}}","expected_revision":1}""",
            $$"""{"action":"resume","job_id":"{{Id}}","expected_revision":1}""",
            $$"""{"action":"run_now","job_id":"{{Id}}","expected_revision":1}"""
        ],
        ["yield_until"] =
        [
            """{"delay_seconds":60,"reason":"Check the remote result."}""",
            """{"wake_at":"2099-01-01T00:00:00","reason":"Check the remote result."}"""
        ],
        ["ask_user"] =
        [
            """{"questions":[{"prompt":"Which scope?","choices":[{"label":"Test","description":"Only tests"},{"label":"None"}],"allow_multiple":true},{"prompt":"What is its name?"}]}""",
            """{"questions":[{"prompt":"The plan is ready. Switch to Build mode?","choices":[{"label":"Switch to Build"},{"label":"Keep planning"}]}],"intent":"request_build_mode"}"""
        ],
        ["subagent"] =
        [
            """{"action":"create","title":"Review parser","prompt":"Report edge cases.","reasoning_effort":"high"}""",
            """{"action":"status","handles":"review-parser-1"}""",
            """{"action":"retire","handles":"review-parser-1"}""",
            """{"action":"send","handles":"children","message":"Stop.","wake":false}""",
            """{"action":"wait","for":"all","timeout":5}"""
        ],
        ["ledger"] =
        [
            """{"parts":[{"id":"book-hotel","title":"Book the hotel in Porto","state":"blocked","message":"m31"}]}""",
            """{"read":"book-hotel"}"""
        ],
        ["team"] =
        [
            """{"action":"send","to":"children","message":"Stop.","wake":false}""",
            """{"action":"wait","for":"all","timeout":5}"""
        ]
    };

    // The root catalogue plus team, which only members are offered.
    private static readonly IReadOnlyList<HarnessToolDefinition> Catalog = [.. HarnessToolCatalog.All, SubagentTools.TeamDefinition];

    public static IEnumerable<object[]> Tools() => Catalog.Select(tool => new object[] { tool.Name });

    [Fact]
    public void CoverageExistsForExactlyTheAdvertisedCatalog() =>
        Assert.Equal(Catalog.Select(tool => tool.Name).Order(StringComparer.Ordinal),
            Coverage.Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Tools))]
    public void ParserAcceptsEveryAdvertisedPropertyForSchemaValidValues(string name)
    {
        var tool = Catalog.Single(item => item.Name == name);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var example in Coverage[name])
        {
            var node = JsonNode.Parse(example)!;
            Assert.Empty(SchemaViolations(tool.InputSchema, node, "$"));
            var admission = Admit(name, example);
            Assert.True(admission.Error is null, $"{name} rejected {example}: {admission.Error}");
            Assert.Null(admission.Correction);
            Assert.Same(example, admission.ExecutedArgumentsJson);
            used.UnionWith(node.AsObject().Select(property => property.Key));
        }
        var advertised = tool.InputSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name);
        Assert.Equal(advertised.Order(StringComparer.Ordinal), used.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public void UndeclaredAndRepeatedPropertiesAreRejectedBeforeAnythingRuns(string name)
    {
        var example = Coverage[name][0];
        var extra = JsonNode.Parse(example)!.AsObject();
        extra["zz_undeclared"] = true;
        var undeclared = Admit(name, extra.ToJsonString());
        Assert.NotNull(undeclared.Error);
        Assert.Contains("zz_undeclared", undeclared.Error, StringComparison.Ordinal);
        Assert.Null(undeclared.Correction);

        var first = JsonNode.Parse(example)!.AsObject().FirstOrDefault();
        var repeated = first.Key is null
            ? "{\"zz\":1,\"zz\":1}"
            : example.TrimEnd()[..^1] + $",\"{first.Key}\":{first.Value!.ToJsonString()}}}";
        var duplicate = Admit(name, repeated);
        Assert.Contains("arguments repeat property", duplicate.Error, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public void TypedParametersAcceptTheirExactStringLiteralsOnlyThroughTheNormalizer(string name)
    {
        foreach (var example in Coverage[name])
        {
            var typed = JsonNode.Parse(example)!.AsObject();
            var stringified = new JsonObject();
            var changed = 0;
            foreach (var (key, value) in typed)
            {
                if (value is JsonValue scalar && scalar.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    stringified[key] = scalar.ToJsonString();
                    changed++;
                }
                else stringified[key] = value?.DeepClone();
            }
            if (changed == 0) continue;
            var text = stringified.ToJsonString();
            var admission = Admit(name, text);
            Assert.True(admission.Error is null, $"{name} rejected normalized {text}: {admission.Error}");
            Assert.True(JsonNode.DeepEquals(typed, JsonNode.Parse(admission.ExecutedArgumentsJson)));
            Assert.Equal(text, admission.Correction!.ReceivedArgumentsJson);
            Assert.Equal(changed, admission.Correction.Note.Split("(not the string", StringSplitOptions.None).Length - 1);
        }
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public void EnumValuesAcceptCaseAndWhitespaceVariantsOnlyThroughTheNormalizer(string name)
    {
        var tool = Catalog.Single(item => item.Name == name);
        var properties = tool.InputSchema.GetProperty("properties");
        foreach (var example in Coverage[name])
        {
            var canonical = JsonNode.Parse(example)!.AsObject();
            var variant = (JsonObject)canonical.DeepClone();
            var changed = false;
            foreach (var (key, value) in canonical)
            {
                if (!properties.TryGetProperty(key, out var schema)) continue;
                if (schema.TryGetProperty("enum", out _) && value is JsonValue { } scalar
                    && scalar.GetValueKind() == JsonValueKind.String)
                {
                    variant[key] = " " + Flip(scalar.GetValue<string>()) + " ";
                    changed = true;
                }
                else if (schema.TryGetProperty("items", out var items) && items.TryGetProperty("enum", out _)
                         && value is JsonArray array)
                {
                    variant[key] = new JsonArray(array.Select(item => (JsonNode?)JsonValue.Create(Flip(item!.GetValue<string>()))).ToArray());
                    changed = true;
                }
            }
            if (!changed) continue;
            var admission = Admit(name, variant.ToJsonString());
            Assert.True(admission.Error is null, $"{name} rejected normalized {variant.ToJsonString()}: {admission.Error}");
            Assert.True(JsonNode.DeepEquals(canonical, JsonNode.Parse(admission.ExecutedArgumentsJson)));
            Assert.NotNull(admission.Correction);
        }

        static string Flip(string value) => string.Concat(value.Select(character =>
            char.IsUpper(character) ? char.ToLowerInvariant(character) : char.ToUpperInvariant(character)));
    }

    private static RunWorker.ToolAdmission Admit(string name, string arguments) =>
        RunWorker.AdmitToolCall(new HarnessToolCall("parity", name, arguments), "Test", Catalog);

    // A small validator for the JSON Schema subset the catalog uses. It is an
    // independent oracle for "the example is what the schema advertises".
    private static List<string> SchemaViolations(JsonElement schema, JsonNode? value, string path)
    {
        var violations = new List<string>();
        if (schema.TryGetProperty("anyOf", out var anyOf)
            && !anyOf.EnumerateArray().Any(branch => SchemaViolations(branch, value, path).Count == 0))
            violations.Add($"{path}: matches no anyOf branch");
        if (schema.TryGetProperty("type", out var type) && !TypeMatches(type.GetString()!, value))
        {
            violations.Add($"{path}: expected {type.GetString()}");
            return violations;
        }
        if (schema.TryGetProperty("const", out var constant) && !JsonNode.DeepEquals(JsonNode.Parse(constant.GetRawText()), value))
            violations.Add($"{path}: expected const {constant.GetRawText()}");
        if (schema.TryGetProperty("enum", out var values)
            && !values.EnumerateArray().Any(item => JsonNode.DeepEquals(JsonNode.Parse(item.GetRawText()), value)))
            violations.Add($"{path}: not in enum");
        if (value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.Number)
        {
            var number = scalar.GetValue<decimal>();
            if (schema.TryGetProperty("minimum", out var minimum) && number < minimum.GetDecimal()) violations.Add($"{path}: below minimum");
            if (schema.TryGetProperty("maximum", out var maximum) && number > maximum.GetDecimal()) violations.Add($"{path}: above maximum");
        }
        if (value is JsonValue text && text.GetValueKind() == JsonValueKind.String)
        {
            var content = text.GetValue<string>();
            var length = content.EnumerateRunes().Count();
            if (schema.TryGetProperty("minLength", out var minLength) && length < minLength.GetInt32()) violations.Add($"{path}: too short");
            if (schema.TryGetProperty("maxLength", out var maxLength) && length > maxLength.GetInt32()) violations.Add($"{path}: too long");
            if (schema.TryGetProperty("pattern", out var pattern) && !Regex.IsMatch(content, pattern.GetString()!)) violations.Add($"{path}: pattern");
            if (schema.TryGetProperty("format", out var format))
            {
                var valid = format.GetString() switch
                {
                    "uuid" => Guid.TryParse(content, out _),
                    "date-time" => DateTimeOffset.TryParse(content, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                    _ => true
                };
                if (!valid) violations.Add($"{path}: format {format.GetString()}");
            }
        }
        if (value is JsonArray array)
        {
            if (schema.TryGetProperty("minItems", out var minItems) && array.Count < minItems.GetInt32()) violations.Add($"{path}: too few items");
            if (schema.TryGetProperty("maxItems", out var maxItems) && array.Count > maxItems.GetInt32()) violations.Add($"{path}: too many items");
            if (schema.TryGetProperty("items", out var items))
                for (var index = 0; index < array.Count; index++)
                    violations.AddRange(SchemaViolations(items, array[index], $"{path}[{index}]"));
        }
        if (value is JsonObject obj)
        {
            var properties = schema.TryGetProperty("properties", out var declared) ? declared : default;
            if (schema.TryGetProperty("required", out var required))
                foreach (var name in required.EnumerateArray())
                    if (!obj.ContainsKey(name.GetString()!)) violations.Add($"{path}: missing {name.GetString()}");
            foreach (var (key, child) in obj)
            {
                if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(key, out var childSchema))
                    violations.AddRange(SchemaViolations(childSchema, child, $"{path}.{key}"));
                else if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False)
                    violations.Add($"{path}: undeclared {key}");
            }
        }
        return violations;
    }

    private static bool TypeMatches(string type, JsonNode? value) => type switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue text && text.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue flag && flag.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "integer" => value is JsonValue number && number.GetValueKind() == JsonValueKind.Number
                     && decimal.IsInteger(number.GetValue<decimal>()),
        "number" => value is JsonValue numeric && numeric.GetValueKind() == JsonValueKind.Number,
        "null" => value is null,
        _ => false
    };
}
