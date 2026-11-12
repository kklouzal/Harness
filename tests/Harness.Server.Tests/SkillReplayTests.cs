using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in diagnostic: replays an exported transcript history (runs, user messages, tool calls, skills, deliveries; JSON
// lines in HARNESS_TEST_SKILL_REPLAY_DIR, exported read-only and never committed) through the procedure matcher and
// relevance selection, and writes the candidate pool to label and, when labels.jsonl exists there, the measured
// recurrence recall and delivery precision/recall (review/feature-audit-20261111/skills-delivery-r14.md), the per-pair
// candidate features and the current delivery policy's firings and boundary cost
// (review/feature-audit-20261111/skills-precision-r14.md).
public sealed class SkillReplayTests(ITestOutputHelper output)
{
    private sealed record Run(Guid Id, Guid Conversation, DateTimeOffset Created, string Task, List<SkillToolStep> Steps,
        List<DateTimeOffset> Times, List<string> Summaries, List<HarnessMessage> Messages);

    private sealed record Skill(Guid Id, string Status, string Origin, SkillDocument Document, SkillSignature Signature,
        HashSet<Guid> SourceRuns, DateTimeOffset FirstSource, HashSet<Guid> SourceConversations, List<(Guid Conversation, DateTimeOffset At)> SourceTimes);

    private static IEnumerable<JsonNode> Lines(string path) =>
        File.ReadLines(path).Where(line => line.Length > 0).Select(line => JsonNode.Parse(line)!);

    [Fact]
    public void ReplayHistory()
    {
        var directory = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_REPLAY_DIR");
        if (string.IsNullOrWhiteSpace(directory)) Assert.Skip("Set HARNESS_TEST_SKILL_REPLAY_DIR to an exported history.");
        var runs = new Dictionary<Guid, Run>();
        foreach (var node in Lines(Path.Combine(directory, "runs.jsonl")))
            runs[node["id"]!.GetValue<Guid>()] = new(node["id"]!.GetValue<Guid>(), node["conversation"]!.GetValue<Guid>(),
                node["created"]!.GetValue<DateTimeOffset>(), "", [], [], [], []);
        foreach (var node in Lines(Path.Combine(directory, "messages.jsonl")).Where(node => (string?)node["role"] == "user"))
            if (node["run"] is { } run && runs.TryGetValue(run.GetValue<Guid>(), out var owning) && owning.Task.Length < 4000)
                runs[owning.Id] = owning with { Task = (owning.Task + "\n" + (string?)node["content"]).Trim() };
        var stepsById = new Dictionary<Guid, (Guid Run, SkillToolStep Step, DateTimeOffset At)>();
        var weights = new SkillTermWeights();
        foreach (var node in Lines(Path.Combine(directory, "tools.jsonl")))
        {
            var step = SkillProcedure.Step((string?)node["name"] ?? "unknown", (string?)node["args"], (string?)node["command"],
                (string?)node["status"], (string?)node["error"], (string?)node["stderr"], (string?)node["result"]);
            var runId = node["run"]!.GetValue<Guid>();
            var at = node["completed"]?.GetValue<DateTimeOffset>() ?? runs[runId].Created;
            stepsById[node["id"]!.GetValue<Guid>()] = (runId, step, at);
            weights.Add(step);
            if (!runs.TryGetValue(runId, out var run)) continue;
            // The run's transcript as SkillContextSession.RunSteps reads it, for the boundary cost.
            if (run.Messages.Count == 0) run.Messages.Add(HarnessMessage.User("task"));
            var callId = node["id"]!.GetValue<Guid>().ToString("N");
            run.Messages.Add(HarnessMessage.Assistant(null, [new HarnessToolCall(callId, step.Tool, (string?)node["args"] ?? "{}")]));
            run.Messages.Add(HarnessMessage.ToolResult(callId, (string?)node["result"] ?? "{}"));
            if (SkillProcedure.IsBookkeeping(step.Tool)) continue;
            run.Steps.Add(step); run.Times.Add(at);
            var args = ((string?)node["command"] ?? (string?)node["args"] ?? "").ReplaceLineEndings(" ");
            run.Summaries.Add($"{step.Core}{(step.Failed ? " FAILED" : "")}: {(args.Length > 160 ? args[..160] : args)}");
        }
        var knownTools = stepsById.Values.Select(item => item.Step.Tool).Distinct().ToArray();
        var skills = new List<Skill>();
        foreach (var node in Lines(Path.Combine(directory, "skills.jsonl")))
        {
            var revisions = node["revisions"]!.AsArray();
            var latest = revisions.Last(revision => revision!["document"] is not null)!;
            var document = latest["document"].Deserialize<SkillDocument>(SkillContract.Json)!;
            var sourceIds = revisions.SelectMany(revision => revision!["sources"]?.AsArray() ?? [])
                .Where(source => (string?)source!["kind"] == "tool").Select(source => source!["id"]!.GetValue<Guid>()).ToHashSet();
            var latestSources = (latest["sources"]?.AsArray() ?? []).Where(source => (string?)source!["kind"] == "tool")
                .Select(source => source!["id"]!.GetValue<Guid>()).Where(stepsById.ContainsKey)
                .Select(id => stepsById[id]).OrderBy(item => item.At).Select(item => item.Step).ToArray();
            var sources = sourceIds.Where(stepsById.ContainsKey).Select(id => stepsById[id]).ToArray();
            var signature = SkillProcedure.Derive(document, latestSources, weights, knownTools);
            skills.Add(new(node["id"]!.GetValue<Guid>(), (string)node["status"]!, (string)node["origin"]!, document, signature,
                sources.Select(item => item.Run).ToHashSet(), sources.Length > 0 ? sources.Min(item => item.At) : node["activated"]!.GetValue<DateTimeOffset>(),
                sources.Select(item => runs[item.Run].Conversation).ToHashSet(),
                sources.Select(item => (runs[item.Run].Conversation, item.At)).ToList()));
        }
        var deliveries = Lines(Path.Combine(directory, "receipts.jsonl"))
            .Select(node => (Skill: node["skill"]!.GetValue<Guid>(), Run: node["run"]?.GetValue<Guid?>()))
            .Where(item => item.Run is not null).Select(item => (item.Skill, item.Run!.Value)).ToHashSet();

        // Per pair: signature score, relevance, triggers.
        var pairs = new List<JsonObject>();
        var features = new List<JsonObject>();
        foreach (var run in runs.Values.Where(run => run.Steps.Count > 0 || run.Task.Length > 0).OrderBy(run => run.Created))
        {
            foreach (var skill in skills)
            {
                if (run.Created < skill.FirstSource.AddMinutes(-1) && !skill.SourceRuns.Contains(run.Id)) continue; // skill did not exist yet
                var match = SkillProcedure.Match(skill.Signature, run.Steps);
                int? jit = null, error = null;
                for (var index = 1; index <= run.Steps.Count && (jit is null || error is null); index++)
                {
                    var prefix = run.Steps.GetRange(0, index);
                    if (jit is null && SkillProcedure.PrefixStarted(skill.Signature, prefix)) jit = index;
                    if (error is null && SkillProcedure.ErrorMatches(skill.Signature, run.Steps[index - 1])) error = index;
                }
                var source = skill.SourceRuns.Contains(run.Id);
                if (!source) features.Add(Features(skill, run, match));
                // Independent as SkillOutcomeStore.RecordRecurrenceAsync requires: another conversation, six hours on.
                var independent = !source && !skill.SourceConversations.Contains(run.Conversation)
                    && run.Created >= skill.FirstSource + SkillOutcomeStore.RecurrenceGap;
                var laterSameConversation = !source && skill.SourceConversations.Contains(run.Conversation)
                    && run.Created >= skill.FirstSource + SkillOutcomeStore.RecurrenceGap;
                pairs.Add(new JsonObject
                {
                    ["skill"] = skill.Id,
                    ["run"] = run.Id,
                    ["status"] = skill.Status,
                    ["source"] = source,
                    ["independent"] = independent,
                    ["laterSame"] = laterSameConversation,
                    ["score"] = Math.Round(match.Score, 3),
                    ["steps"] = Math.Round(match.StepCoverage, 3),
                    ["keywords"] = Math.Round(match.KeywordCoverage, 3),
                    ["start"] = match.Start,
                    ["confirmed"] = SkillProcedure.ConfirmedMatch(skill.Signature, match),
                    ["jit"] = jit,
                    ["error"] = error,
                    ["delivered"] = deliveries.Contains((skill.Id, run.Id)),
                    ["calls"] = run.Steps.Count,
                });
            }
        }
        var deliveredPairs = pairs.Where(pair => (bool)pair["delivered"]!).Select(pair => ((Guid)pair["skill"]!, (Guid)pair["run"]!)).ToHashSet();
        var policy = Policy(runs.Values, skills, deliveredPairs);
        // Hot-path cost of a tool boundary (SkillContextSession.Trigger): reading the run's calls (RunSteps, without and
        // with the session's parsed-call cache) and every signature's Recent and PrefixStarted checks, measured on every
        // boundary of every replayed run after a warm-up pass.
        var signatures = skills.Select(skill => skill.Signature).Where(signature => !signature.Empty).ToArray();
        var (read, cached, matching) = (new List<double>(), new List<double>(), new List<double>());
        for (var pass = 0; pass < 2; pass++)
            foreach (var run in runs.Values.Where(run => run.Messages.Count > 0))
            {
                var cache = new List<SkillContextSession.RunStep>();
                for (var count = 3; count <= run.Messages.Count; count += 2)
                {
                    var messages = run.Messages.GetRange(0, count);
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    var uncached = SkillContextSession.RunSteps(messages);
                    var readTime = timer.Elapsed.TotalMicroseconds;
                    timer.Restart();
                    var steps = SkillContextSession.RunSteps(messages, cache);
                    var cachedTime = timer.Elapsed.TotalMicroseconds;
                    timer.Restart();
                    var hits = 0;
                    foreach (var signature in signatures)
                        if (SkillProcedure.Recent(signature, steps) >= SkillProcedure.DeliveryFloor || SkillProcedure.PrefixStarted(signature, steps)) hits++;
                    var matchTime = timer.Elapsed.TotalMicroseconds;
                    if (pass == 0 && count == run.Messages.Count)
                        Assert.Equal(uncached.Select(Describe), steps.Select(Describe));
                    if (pass == 1) { read.Add(readTime); cached.Add(cachedTime); matching.Add(matchTime); }
                    GC.KeepAlive(hits);
                }
            }
        var latency = new StringBuilder();
        foreach (var (name, timings) in new[] { ("read uncached", read), ("read cached", cached), ("matching", matching) })
        {
            timings.Sort();
            latency.AppendLine($"{name}: boundaries {timings.Count} median_us {timings[timings.Count / 2]:F1} p99_us {timings[(int)(timings.Count * 0.99)]:F1} max_us {timings[^1]:F1}");
        }
        output.WriteLine($"{signatures.Length} signatures\n{latency}");
        File.WriteAllText(Path.Combine(directory, "latency.txt"), latency.ToString());
        File.WriteAllLines(Path.Combine(directory, "policy.jsonl"), policy.Select(item => item.ToJsonString()));
        File.WriteAllLines(Path.Combine(directory, "pairs.jsonl"), pairs.Select(pair => pair.ToJsonString()));
        File.WriteAllLines(Path.Combine(directory, "features.jsonl"), features.Select(pair => pair.ToJsonString()));
        File.WriteAllLines(Path.Combine(directory, "signatures.jsonl"), skills.Select(skill =>
            JsonSerializer.Serialize(new { skill.Id, skill.Document.Title, skill.Signature })));
        // The pool to label: every pair any method flags, and the recorded deliveries.
        var pool = pairs.Where(pair => !(bool)pair["source"]! && ((double)pair["score"]! >= 0.25
            || pair["jit"] is not null || pair["error"] is not null || (bool)pair["delivered"]!)).ToArray();
        var skillById = skills.ToDictionary(skill => skill.Id);
        File.WriteAllLines(Path.Combine(directory, "pool.jsonl"), pool.Select(pair =>
        {
            var skill = skillById[(Guid)pair["skill"]!];
            var run = runs[(Guid)pair["run"]!];
            return new JsonObject
            {
                ["skill"] = skill.Id,
                ["run"] = run.Id,
                ["skillText"] = $"{skill.Document.Title}\nUse when: {skill.Document.UseWhen}\nProcedure: {string.Join(" | ", skill.Document.Procedure)}",
                ["task"] = run.Task.Length > 700 ? run.Task[..700] : run.Task,
                ["calls"] = new JsonArray(run.Summaries.Take(60).Select(summary => (JsonNode)summary).ToArray()),
            }.ToJsonString();
        }));
        output.WriteLine($"runs {runs.Count} skills {skills.Count} pairs {pairs.Count} pool {pool.Length}");
        var labelsPath = Path.Combine(directory, "labels.jsonl");
        if (File.Exists(labelsPath)) Report(directory, pairs, policy, Lines(labelsPath).ToArray());
    }

    // Candidate-evaluation features per (skill, run) pair (review/feature-audit-20261111/skills-precision-r14.md): where
    // the full run's match ends, how the match of the calls so far grows boundary by boundary, where the just-in-time
    // prefix holds and with what evidence, and how each failed call matches the skill's error terms.
    private static JsonObject Features(Skill skill, Run run, SkillProcedureMatch full)
    {
        var signature = skill.Signature;
        var prefix = new JsonArray();
        var jit = new JsonArray();
        var errors = new JsonArray();
        var best = 0.0;
        for (var index = 1; index <= run.Steps.Count; index++)
        {
            var calls = run.Steps.GetRange(0, index);
            if (full.Score > 0.05)
            {
                var score = SkillProcedure.Match(signature, calls).Score;
                if (score > best + 1e-9) { best = score; prefix.Add(new JsonArray(index, Math.Round(score, 3))); }
            }
            if (SkillProcedure.PrefixStarted(signature, calls))
            {
                var window = Math.Max(6, 2 * signature.Steps.Length);
                var start = Math.Max(0, calls.Count - window);
                var next = 0;
                for (var at = start; at < calls.Count && next < signature.Steps.Length; at++)
                    if (calls[at].Core == signature.Steps[next].Core) next++;
                var cores = signature.Steps.Select(step => step.Core).ToHashSet();
                var keywordsOnSteps = signature.Keywords.Count(keyword => calls.Skip(start).Any(call => cores.Contains(call.Core) && call.Identifiers.Contains(keyword.Term)));
                var keywordsAny = signature.Keywords.Count(keyword => calls.Skip(start).Any(call => call.Identifiers.Contains(keyword.Term)));
                jit.Add(new JsonArray(index, next, keywordsOnSteps, keywordsAny));
            }
            var step = run.Steps[index - 1];
            if (step.Failed && signature.ErrorTerms.Length > 0)
            {
                var matched = signature.ErrorTerms.Where(term => step.ErrorTerms.Contains(term.Term) || step.Identifiers.Contains(term.Term)).ToArray();
                if (matched.Length > 0)
                    errors.Add(new JsonArray(index, matched.Length, Math.Round(matched.Sum(term => term.Weight) / signature.ErrorTerms.Sum(term => term.Weight), 3),
                        Math.Round(matched.Max(term => term.Weight), 2),
                        signature.Steps.Length == 0 || signature.Steps.Any(item => item.Core == step.Core || item.Core.Split(':')[0] == step.Tool),
                        SkillProcedure.ErrorMatches(signature, step)));
            }
        }
        return new JsonObject
        {
            ["skill"] = skill.Id,
            ["run"] = run.Id,
            ["end"] = full.End,
            ["start"] = full.Start,
            ["steps"] = signature.Steps.Length,
            ["keywords"] = signature.Keywords.Length,
            ["prefix"] = prefix,
            ["jit"] = jit,
            ["errors"] = errors,
        };
    }

    private static string Describe(SkillToolStep step) => $"{step.Core}|{step.Failed}|{string.Join(',', step.Identifiers.Order())}|{string.Join(',', step.ErrorTerms.Order())}";

    // The delivery policy of SkillContextSession (SkillDeliveryTiming) replayed boundary by boundary over each run: the
    // task's words nominate what the run's recorded deliveries contain (lexical selection with the operation at the
    // time); a nominated skill the owner wrote without steps or keywords is delivered at the start, a learned one never;
    // otherwise Recent at NominatedFloor for a nominated skill and Recent at DeliveryFloor or PrefixStarted for any other
    // active skill, each at most MaximumTriggeredSkills per run.
    private static List<JsonObject> Policy(IEnumerable<Run> runs, List<Skill> skills, HashSet<(Guid, Guid)> nominated)
    {
        var fired = new List<JsonObject>();
        JsonObject Fire(Skill skill, Run run, int index, string trigger) =>
            new() { ["skill"] = skill.Id, ["run"] = run.Id, ["index"] = index, ["trigger"] = trigger };
        foreach (var run in runs)
        {
            var eligible = skills.Where(skill => skill.Status != "shadow" && !skill.SourceRuns.Contains(run.Id)
                && run.Created >= skill.FirstSource.AddMinutes(-1)).ToArray();
            foreach (var skill in eligible.Where(skill => skill.Signature.Empty && skill.Origin != "learned" && nominated.Contains((skill.Id, run.Id))))
                fired.Add(Fire(skill, run, 0, "task"));
            var triggered = new Dictionary<Guid, string>();
            for (var index = 1; index <= run.Steps.Count; index++)
            {
                var calls = run.Steps.GetRange(0, index);
                foreach (var skill in eligible)
                {
                    if (skill.Signature.Empty || triggered.ContainsKey(skill.Id)) continue;
                    var trigger = nominated.Contains((skill.Id, run.Id)) ? "task" : "just_in_time";
                    if (triggered.Values.Count(value => value == trigger) >= SkillContextSession.MaximumTriggeredSkills) continue;
                    var recent = SkillProcedure.Recent(skill.Signature, calls);
                    if (trigger == "task" ? recent >= SkillProcedure.NominatedFloor
                        : recent >= SkillProcedure.DeliveryFloor || SkillProcedure.PrefixStarted(skill.Signature, calls))
                    {
                        triggered[skill.Id] = trigger;
                        fired.Add(Fire(skill, run, index, trigger));
                    }
                }
            }
        }
        return fired;
    }

    private void Report(string directory, List<JsonObject> pairs, List<JsonObject> policy, JsonNode[] labels)
    {
        var performed = labels.Where(label => (bool?)label["performed"] == true).Select(Key).ToHashSet();
        var applicable = labels.Where(label => (bool?)label["applicable"] == true).Select(Key).ToHashSet();
        var labelled = labels.Select(Key).ToHashSet();
        var text = new StringBuilder();
        var byKey = pairs.ToDictionary(pair => ((Guid)pair["skill"]!, (Guid)pair["run"]!));
        // The pass's own decision: confirmed (counts at once) or a candidate (score >= Candidate, needs confirmation).
        foreach (var (name, decide) in new (string, Func<JsonObject, bool>)[] {
            ("confirmed", pair => (bool)pair["confirmed"]!), ("candidate", pair => (double)pair["score"]! >= SkillProcedure.Candidate) })
        {
            // Recurrence: independent later occurrences of the procedure that register.
            var positives = byKey.Where(item => performed.Contains(item.Key) && (bool)item.Value["independent"]!).ToArray();
            var predicted = byKey.Where(item => (bool)item.Value["independent"]! && decide(item.Value)).ToArray();
            var truePositive = predicted.Count(item => performed.Contains(item.Key));
            var unlabelled = predicted.Count(item => !labelled.Contains(item.Key));
            var skillsWithLater = positives.Select(item => item.Key.Item1).Distinct().ToArray();
            var skillsRegistered = skillsWithLater.Count(skill => predicted.Any(item => item.Key.Item1 == skill && performed.Contains(item.Key)));
            text.AppendLine($"recurrence {name}: occurrences {truePositive}/{positives.Length} recall, precision {truePositive}/{predicted.Length} (unlabelled {unlabelled}), skills {skillsRegistered}/{skillsWithLater.Length}");
        }
        var applicablePairs = byKey.Count(item => applicable.Contains(item.Key) && !(bool)item.Value["source"]!);
        foreach (var name in new[] { "jit", "error", "delivered", "any" })
        {
            bool Fired(JsonObject pair, string trigger) => trigger == "delivered" ? (bool)pair[trigger]! : pair[trigger] is not null;
            var fired = byKey.Where(item => !(bool)item.Value["source"]! && (name == "any"
                ? Fired(item.Value, "jit") || Fired(item.Value, "error") || Fired(item.Value, "delivered") : Fired(item.Value, name))).ToArray();
            var labelledFired = fired.Where(item => labelled.Contains(item.Key)).ToArray();
            text.AppendLine($"{name}: fired {fired.Length}, precision {labelledFired.Count(item => applicable.Contains(item.Key))}/{labelledFired.Length} labelled, recall {fired.Count(item => applicable.Contains(item.Key))}/{applicablePairs}");
        }
        // The current delivery policy (SkillDeliveryTiming), over deliverable (not Learning) skills.
        var deliverable = byKey.Where(item => (string)item.Value["status"]! != "shadow" && !(bool)item.Value["source"]!).ToArray();
        var policyFired = policy.Select(item => ((Guid)item["skill"]!, (Guid)item["run"]!)).ToHashSet();
        var policyLabelled = policyFired.Where(labelled.Contains).ToArray();
        text.AppendLine($"policy: fired {policyFired.Count}, precision {policyLabelled.Count(applicable.Contains)}/{policyLabelled.Length} labelled, recall {policyFired.Count(applicable.Contains)}/{deliverable.Count(item => applicable.Contains(item.Key))} deliverable");
        File.WriteAllText(Path.Combine(directory, "report.txt"), text.ToString());
        output.WriteLine(text.ToString());

        static (Guid, Guid) Key(JsonNode label) => (label["skill"]!.GetValue<Guid>(), label["run"]!.GetValue<Guid>());
    }
}
