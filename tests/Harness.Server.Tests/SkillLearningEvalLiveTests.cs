using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Reviewed = (bool Approved, string[] Refs);

namespace Harness.Server.Tests;

// Opt-in diagnostic: runs private evidence-window fixtures through the skill-learning stages (discovery, distillation,
// review) against a real TensorFold provider, with the worker's own prompt builders, function schemas, validators,
// correction feedback and admission rules. Only the stage-call loop of SkillLearningWorker.CompleteAsync is mirrored here
// (it is bound to the job store); fixtures and the recorded exchange stay in the caller's private directory.
// Fixture: {"name","label","sources":[{"kind","related","content","origin","spans"}],"related":[stored skill]?}.
public sealed class SkillLearningEvalLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RunFixtureThroughTheLearningStages()
    {
        var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_EVAL_INPUT");
        var outputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_EVAL_OUTPUT");
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath)
            || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_SKILL_EVAL_INPUT/OUTPUT and HARNESS_TEST_TENSORFOLD_BASE_URL/MODEL.");
        var token = TestContext.Current.CancellationToken;
        using var fixture = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, token));
        var root = fixture.RootElement;
        var sources = new List<(SkillLearningSource Source, string Text, string Origin)>();
        var index = 0;
        foreach (var item in root.GetProperty("sources").EnumerateArray())
        {
            var text = item.GetProperty("content").GetString()!;
            var kind = item.GetProperty("kind").GetString()!;
            var origin = item.GetProperty("origin").GetString()!;
            if (kind == "message")
            {
                var spans = item.GetProperty("spans").Deserialize<GoalLedgerInputSpan[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                text = SkillLearningStore.ExcludeInternalAppends(text, spans);
            }
            var id = new Guid(index++, 0, 0, new byte[8]);
            var length = text.EnumerateRunes().Count();
            sources.Add((new SkillLearningSource(kind, id, DateTime.UnixEpoch, "fixture", length, item.GetProperty("related").GetBoolean()), text, origin));
        }
        // ReadSourceAsync projects a message as "<origin>: " + its text from the offset; tools and jobs as their text.
        string Slice(int position, int offset)
        {
            var (source, text, origin) = sources[position];
            var runes = text.EnumerateRunes().Skip(offset).Take(SkillLearningContract.MaxSourceCharacters);
            var builder = new StringBuilder();
            foreach (var rune in runes) builder.Append(rune.ToString());
            return source.Kind == "message" ? origin + ": " + builder : builder.ToString();
        }
        IReadOnlyList<SkillLearningEvidence> Load(SkillLearningState state) => sources.Select((item, position) =>
            SkillLearningStore.ComposeEvidence(item.Source, Slice(position, 0),
                (state.Reads ?? []).Where(read => read.SourceRef == item.Source.Id.ToString("D")).OrderBy(read => read.Offset)
                    .Select(read => (read.Offset, Slice(position, read.Offset))).ToArray(), item.Origin)).ToArray();
        // A related skill exported without its rendered body gets the one Harness would store.
        var related = (root.TryGetProperty("related", out var stored)
            ? stored.Deserialize<StoredSkill[]>(SkillContract.Json)! : [])
            .Select(item => item.Body.Length == 0 ? item with { Body = SkillContract.Render(item.Document) } : item).ToArray();
        // Optional "used": ids of related skills used in the window; a related shadow skill is learning (incubating).
        var used = root.TryGetProperty("used", out var usedIds) ? usedIds.Deserialize<Guid[]>()!.ToHashSet() : [];
        var incubating = related.Where(item => item.Status == "shadow").Select(item => item.Id).ToHashSet();

        Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Skill eval", ProviderTypes.TensorFold,
            baseUrl!, model!, TimeSpan.FromMinutes(20), true, 0, ConfigurationJson: """{"thinkingTopLevel":false}""");
        using var handler = new HttpClientHandler();
        var factory = new Factory(handler);
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory);
        var calls = new JsonArray();
        var maxRunning = int.TryParse(Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_EVAL_MAX_RUNNING"), out var limit) ? limit : 0;

        async Task WaitForIdleAsync()
        {
            using var client = new HttpClient(handler, disposeHandler: false);
            var started = DateTime.UtcNow;
            while (true)
            {
                var stats = await client.GetFromJsonAsync<JsonElement>(new Uri(baseUrl!, "stats"), token);
                var load = stats.GetProperty("load");
                if (load.GetProperty("requests_waiting").GetInt32() == 0 && load.GetProperty("requests_running").GetInt32() <= maxRunning) return;
                if (DateTime.UtcNow - started > TimeSpan.FromMinutes(30)) throw new TimeoutException("TensorFold stayed loaded for 30 minutes.");
                await Task.Delay(TimeSpan.FromSeconds(10), token);
            }
        }

        // Mirrors SkillLearningWorker.CompleteAsync: up to MaxAttempts calls; a cut-off output is asked again with the notice,
        // a correctable rejection gets the worker's paired correction feedback.
        async Task<(bool Ok, T Value, SkillLearningState? Expansion)> StageAsync<T>(string stage, SkillLearningState state, string source,
            HarnessFunctionDefinition function, Func<string, SkillLearningReferences, SkillLearningCorrections, T> validate)
        {
            var references = new SkillLearningReferences(Load(state));
            IReadOnlyList<HarnessMessage> messages = [HarnessMessage.Instruction(SkillLearningContract.SystemPrompt), HarnessMessage.User(source)];
            for (var attempt = 0; ; attempt++)
            {
                await WaitForIdleAsync();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                HarnessTextCompletion? result = null;
                var record = new JsonObject { ["stage"] = stage, ["attempt"] = attempt };
                calls.Add(record);
                try
                {
                    result = await adapter.CompleteNonStreamingAsync(provider, messages, SkillLearningContract.CompletionTokens, 0,
                        SkillLearningContract.MaxResponseBytes, HarnessPromptCaching.PreferReuse,
                        new HarnessTextCompletionOptions(EnableThinking: false, Function: function), token);
                    record["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 1);
                    record["promptTokens"] = result.Usage?.PromptTokens;
                    record["completionTokens"] = result.Usage?.CompletionTokens;
                    record["finish"] = result.FinishReason.ToString();
                    result = SkillLearningWorker.ValidateCompletion(result);
                    record["submission"] = JsonNode.Parse(result.Content);
                    var corrections = new SkillLearningCorrections();
                    var content = SkillLearningCorrections.DefaultReadRequests(result.Content, corrections);
                    var expansion = SkillLearningWorker.ReadExpansion(stage, state, content, references, corrections);
                    if (expansion is not null) { record["expansion"] = true; return (false, default!, expansion); }
                    return (true, validate(content, references, corrections), null);
                }
                catch (SkillLearningResponseException rejected) when (attempt + 1 < SkillLearningContract.MaxAttempts
                    && rejected.Failure == SkillLearningFailure.IncompleteOutputLimit)
                {
                    record["rejected"] = rejected.Reason;
                    messages = [messages[0], HarnessMessage.User(source + SkillLearningWorker.OutputLimitNotice), .. messages.Skip(2)];
                }
                catch (SkillLearningResponseException rejected) when (attempt + 1 < SkillLearningContract.MaxAttempts
                    && SkillLearningWorker.IsCorrectable(rejected) && result?.FunctionCall is not null)
                {
                    record["rejected"] = rejected.Category + " " + rejected.SchemaPath + " " + rejected.Reason;
                    messages = PrivateToolFeedback.Append(messages, [result.FunctionCall],
                        SkillLearningWorker.CorrectionFeedback(function.Name, rejected, SkillLearningContract.ReadsRemaining(state), references));
                }
                catch (SkillLearningResponseException rejected)
                {
                    record["failed"] = rejected.Category + " " + rejected.SchemaPath + " " + rejected.Reason;
                    return (false, default!, null);
                }
            }
        }

        var report = new JsonObject { ["name"] = root.GetProperty("name").GetString(), ["label"] = root.GetProperty("label").GetString() };
        var outcome = new JsonArray();
        report["routines"] = outcome;
        report["calls"] = calls;
        // The evidence gate reads what SkillLearningStore.WindowSignalsAsync reads: role, tool name/status, command and arguments.
        var signals = sources.Select(item =>
        {
            if (item.Source.Kind == "message")
                return new SkillWindowSignal("message", item.Origin == "user_request" ? "user" : "assistant", null, item.Origin == "user_request" ? item.Text : "");
            if (item.Source.Kind == "job") return new SkillWindowSignal("job", null, "succeeded", "");
            using var tool = JsonDocument.Parse(item.Text);
            string? Field(string name) => tool.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new SkillWindowSignal("tool", Field("name"), Field("status"), (Field("command") ?? "") + " " + (Field("arguments") ?? ""));
        }).ToArray();
        // Fixture "flag" (dreaming:<kind>, requested, audit) evaluates the window whatever the error-then-fix trigger says.
        // HARNESS_TEST_SKILL_EVAL_FLAG sets one for every fixture, to measure the evaluation itself.
        var flag = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_EVAL_FLAG") is { Length: > 0 } forced ? forced
            : root.TryGetProperty("flag", out var flagValue) ? flagValue.GetString() : null;
        var gate = flag is null ? SkillSignals.Trigger(signals) : null;
        report["gate"] = gate ?? "admitted";
        report["hints"] = new JsonArray(SkillSignals.Hints(signals).Select(hint => (JsonNode)hint!).ToArray());
        var state = new SkillLearningState(sources.Select(item => item.Source).ToArray(), [], 0, null, [], [], Flag: flag);
        // Fixture "confirm": {"kind":"recurrence","skill":stored} or {"kind":"duplicate","skill":newer,"other":keeper}: one
        // confirmation (SkillConfirmation) with the worker's own input, function and parser instead of the learning stages.
        if (root.TryGetProperty("confirm", out var confirmFixture))
        {
            var skill = confirmFixture.GetProperty("skill").Deserialize<StoredSkill>(SkillContract.Json)!;
            var other = confirmFixture.TryGetProperty("other", out var otherValue) ? otherValue.Deserialize<StoredSkill>(SkillContract.Json) : null;
            var confirm = new SkillConfirmation(confirmFixture.GetProperty("kind").GetString()!, skill.Id, skill.Revision, OtherSkillId: other?.Id, OtherRevision: other?.Revision);
            var confirmState = state with { Confirm = confirm };
            while (true)
            {
                var input = confirm.Kind == SkillConfirmation.Recurrence
                    ? SkillConfirmation.RecurrenceInput(confirmState, skill, new SkillLearningReferences(Load(confirmState)))
                    : SkillConfirmation.DuplicateInput(skill, other!);
                var (ok, value, expansion) = await StageAsync("distill", confirmState, input, confirm.Function,
                    (text, references, corrections) => confirm.Parse(text, references, corrections));
                if (expansion is not null) { confirmState = expansion; continue; }
                report["confirmed"] = ok ? value.Confirmed : null;
                break;
            }
            report["gate"] = "confirm";
            Directory.CreateDirectory(outputPath);
            await File.WriteAllTextAsync(Path.Combine(outputPath, root.GetProperty("name").GetString() + ".json"),
                report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), token);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{calls.Count} calls, confirmed {report["confirmed"]}"));
            return;
        }
        (SkillRoutine[] Routines, SkillUnresolved[] Unresolved)? discovery = null;
        while (gate is null)
        {
            var (ok, value, expansion) = await StageAsync("discovery", state, SkillLearningWorker.DiscoveryInput(state, new SkillLearningReferences(Load(state))),
                SkillLearningContract.DiscoveryFunction, (text, references, corrections) => SkillLearningContract.Discovery(text, references, corrections));
            if (expansion is not null) { state = expansion; continue; }
            if (ok) discovery = value;
            break;
        }
        if (discovery is not null)
        {
            var evidence = Load(state);
            var admitted = SkillLearningWorker.AdmitRoutines(discovery.Value.Routines, evidence);
            state = state with { Routines = admitted.Admitted };
            foreach (var dropped in admitted.Dropped)
                outcome.Add(new JsonObject { ["operation"] = dropped.Routine.Operation, ["dropped"] = dropped.Reason });
            for (var position = 0; position < state.Routines.Length; position++)
            {
                var routine = state.Routines[position];
                var entry = new JsonObject { ["operation"] = routine.Operation, ["kind"] = routine.Kind, ["avoidedDiscovery"] = routine.AvoidedDiscovery };
                outcome.Add(entry);
                var current = state with { RoutineIndex = position };
                (bool Ok, DistilledCandidate Value, SkillLearningState? Expansion) distill;
                while (true)
                {
                    distill = await StageAsync("distill", current, SkillLearningWorker.DistillInput(current, routine, new SkillLearningReferences(Load(current)), related, used, incubating),
                        SkillLearningWorker.DistillationFunction, (text, references, corrections) => SkillLearningWorker.ParseCandidate(text, references, corrections, related));
                    if (distill.Expansion is not null) { current = distill.Expansion; continue; }
                    break;
                }
                if (!distill.Ok) { entry["distill"] = "failed"; continue; }
                var parsed = distill.Value;
                var decision = SkillLearningWorker.Admit(parsed, Load(current));
                entry["candidate"] = parsed.Candidate is null ? null : JsonSerializer.SerializeToNode(parsed.Candidate, SkillContract.Json);
                entry["coveredBy"] = parsed.CoveredBy?.ToString();
                entry["candidateKind"] = parsed.Kind;
                entry["nonObvious"] = parsed.NonObvious;
                var cited = Load(current).Where(item => parsed.Refs.Contains(item.Ref)).ToArray();
                entry["citedExecutions"] = cited.Count(item => item.Kind is "tool" or "job");
                entry["citedMessages"] = cited.Count(item => item.Kind == "message");
                if (parsed.CoveredBy is not null) { entry["distill"] = "covered"; continue; }
                if (decision is not null) { entry["distill"] = decision; continue; }
                var reviewState = current with { Candidate = parsed.Candidate, CandidateEvidence = parsed.Refs };
                (bool Ok, Reviewed Value, SkillLearningState? Expansion) review;
                while (true)
                {
                    review = await StageAsync("review", reviewState, SkillLearningWorker.ReviewInput(reviewState, new SkillLearningReferences(Load(reviewState)), related),
                        SkillLearningContract.ReviewFunction, (text, references, corrections) => SkillLearningContract.Review(text, references, corrections));
                    if (review.Expansion is not null) { reviewState = review.Expansion; continue; }
                    break;
                }
                entry["review"] = !review.Ok ? "failed" : review.Value.Approved ? "approved" : "rejected";
                entry["published"] = review.Ok && review.Value.Approved;
            }
        }
        report["published"] = outcome.Count(item => item?["published"]?.GetValue<bool>() == true);
        Directory.CreateDirectory(outputPath);
        var file = Path.Combine(outputPath, root.GetProperty("name").GetString() + ".json");
        await File.WriteAllTextAsync(file, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), token);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{file}: {calls.Count} calls, {report["published"]} published"));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
