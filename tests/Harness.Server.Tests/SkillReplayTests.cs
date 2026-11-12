using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in diagnostic: replays an exported transcript history (runs, user messages, tool calls, skills, deliveries; JSON
// lines in HARNESS_TEST_SKILL_REPLAY_DIR, exported read-only and never committed) through the procedure matcher and
// relevance selection, and writes the candidate pool to label and, when labels.jsonl exists there, the measured
// recurrence recall and delivery precision/recall (review/feature-audit-20261111/skills-delivery-r14.md).
public sealed class SkillReplayTests(ITestOutputHelper output)
{
    private sealed record Run(Guid Id, Guid Conversation, DateTimeOffset Created, string Task, List<SkillToolStep> Steps,
        List<DateTimeOffset> Times, List<string> Summaries);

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
                node["created"]!.GetValue<DateTimeOffset>(), "", [], [], []);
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
            if (!runs.TryGetValue(runId, out var run) || SkillProcedure.IsBookkeeping(step.Tool)) continue;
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
        var candidates = skills.Select(skill => new SkillCandidate(new StoredSkill(skill.Id, 1, "", skill.Document, "", ""), [], skill.Signature)).ToArray();
        var library = new SkillRelevance.Library(candidates.Select(candidate => candidate.Words));
        var deliveries = Lines(Path.Combine(directory, "receipts.jsonl"))
            .Select(node => (Skill: node["skill"]!.GetValue<Guid>(), Run: node["run"]?.GetValue<Guid?>()))
            .Where(item => item.Run is not null).Select(item => (item.Skill, item.Run!.Value)).ToHashSet();

        // Per pair: signature score, relevance, triggers.
        var pairs = new List<JsonObject>();
        foreach (var run in runs.Values.Where(run => run.Steps.Count > 0 || run.Task.Length > 0).OrderBy(run => run.Created))
        {
            var words = SkillRelevance.Words(run.Task);
            foreach (var (skill, candidate) in skills.Zip(candidates))
            {
                if (run.Created < skill.FirstSource.AddMinutes(-1) && !skill.SourceRuns.Contains(run.Id)) continue; // skill did not exist yet
                var match = SkillProcedure.Match(skill.Signature, run.Steps);
                var relevance = SkillRelevance.Score(words, candidate.Words, library);
                int? jit = null, error = null;
                for (var index = 1; index <= run.Steps.Count && (jit is null || error is null); index++)
                {
                    var prefix = run.Steps.GetRange(0, index);
                    if (jit is null && SkillProcedure.PrefixStarted(skill.Signature, prefix)) jit = index;
                    if (error is null && SkillProcedure.ErrorMatches(skill.Signature, run.Steps[index - 1])) error = index;
                }
                var source = skill.SourceRuns.Contains(run.Id);
                // Independent as SkillOutcomeStore.RecordRecurrenceAsync requires: another conversation, six hours on.
                var independent = !source && !skill.SourceConversations.Contains(run.Conversation)
                    && run.Created >= skill.FirstSource + SkillOutcomeStore.RecurrenceGap;
                var laterSameConversation = !source && skill.SourceConversations.Contains(run.Conversation)
                    && run.Created >= skill.FirstSource + SkillOutcomeStore.RecurrenceGap;
                pairs.Add(new JsonObject
                {
                    ["skill"] = skill.Id, ["run"] = run.Id, ["status"] = skill.Status, ["source"] = source, ["independent"] = independent, ["laterSame"] = laterSameConversation,
                    ["score"] = Math.Round(match.Score, 3), ["steps"] = Math.Round(match.StepCoverage, 3), ["keywords"] = Math.Round(match.KeywordCoverage, 3),
                    ["start"] = match.Start, ["relevance"] = Math.Round(relevance.Score, 3), ["terms"] = relevance.Terms,
                    ["relevant"] = SkillRelevance.Relevant(relevance), ["jit"] = jit, ["error"] = error,
                    ["delivered"] = deliveries.Contains((skill.Id, run.Id)), ["calls"] = run.Steps.Count,
                });
            }
        }
        File.WriteAllLines(Path.Combine(directory, "pairs.jsonl"), pairs.Select(pair => pair.ToJsonString()));
        File.WriteAllLines(Path.Combine(directory, "signatures.jsonl"), skills.Select(skill =>
            JsonSerializer.Serialize(new { skill.Id, skill.Document.Title, skill.Signature })));
        // The pool to label: every pair any method flags, and the recorded deliveries.
        var pool = pairs.Where(pair => !(bool)pair["source"]! && ((double)pair["score"]! >= 0.25 || (bool)pair["relevant"]!
            || pair["jit"] is not null || pair["error"] is not null || (bool)pair["delivered"]!)).ToArray();
        var skillById = skills.ToDictionary(skill => skill.Id);
        File.WriteAllLines(Path.Combine(directory, "pool.jsonl"), pool.Select(pair =>
        {
            var skill = skillById[(Guid)pair["skill"]!];
            var run = runs[(Guid)pair["run"]!];
            return new JsonObject
            {
                ["skill"] = skill.Id, ["run"] = run.Id,
                ["skillText"] = $"{skill.Document.Title}\nUse when: {skill.Document.UseWhen}\nProcedure: {string.Join(" | ", skill.Document.Procedure)}",
                ["task"] = run.Task.Length > 700 ? run.Task[..700] : run.Task,
                ["calls"] = new JsonArray(run.Summaries.Take(60).Select(summary => (JsonNode)summary).ToArray()),
            }.ToJsonString();
        }));
        output.WriteLine($"runs {runs.Count} skills {skills.Count} pairs {pairs.Count} pool {pool.Length}");
        var labelsPath = Path.Combine(directory, "labels.jsonl");
        if (File.Exists(labelsPath)) Report(directory, pairs, Lines(labelsPath).ToArray());
    }

    private void Report(string directory, List<JsonObject> pairs, JsonNode[] labels)
    {
        var performed = labels.Where(label => (bool?)label["performed"] == true).Select(Key).ToHashSet();
        var applicable = labels.Where(label => (bool?)label["applicable"] == true).Select(Key).ToHashSet();
        var labelled = labels.Select(Key).ToHashSet();
        var text = new StringBuilder();
        var byKey = pairs.ToDictionary(pair => ((Guid)pair["skill"]!, (Guid)pair["run"]!));
        foreach (var threshold in new[] { 0.3, 0.35, 0.4, 0.45, 0.5, 0.55, 0.6, 0.7 })
        {
            // Recurrence: independent later occurrences of the procedure that register.
            var positives = byKey.Where(item => performed.Contains(item.Key) && (bool)item.Value["independent"]!).ToArray();
            var predicted = byKey.Where(item => (bool)item.Value["independent"]! && (double)item.Value["score"]! >= threshold).ToArray();
            var truePositive = predicted.Count(item => performed.Contains(item.Key));
            var unlabelled = predicted.Count(item => !labelled.Contains(item.Key));
            var skillsWithLater = positives.Select(item => item.Key.Item1).Distinct().ToArray();
            var skillsRegistered = skillsWithLater.Count(skill => predicted.Any(item => item.Key.Item1 == skill && performed.Contains(item.Key)));
            text.AppendLine($"recurrence threshold {threshold}: occurrences {truePositive}/{positives.Length} recall, precision {truePositive}/{predicted.Length} (unlabelled {unlabelled}), skills {skillsRegistered}/{skillsWithLater.Length}");
        }
        foreach (var floor in new[] { 0.06, 0.08, 0.1, 0.12, 0.15, 0.2, 0.25 })
        {
            var relevant = byKey.Where(item => (double)item.Value["relevance"]! >= floor && (int)item.Value["terms"]! >= SkillRelevance.MinimumTerms && !(bool)item.Value["source"]!).ToArray();
            var good = relevant.Count(item => applicable.Contains(item.Key));
            var positives = byKey.Count(item => applicable.Contains(item.Key) && !(bool)item.Value["source"]!);
            text.AppendLine($"task selection floor {floor}: precision {good}/{relevant.Length} (unlabelled {relevant.Count(item => !labelled.Contains(item.Key))}), recall {good}/{positives}");
        }
        foreach (var name in new[] { "jit", "error", "delivered" })
        {
            var fired = byKey.Where(item => !(bool)item.Value["source"]! && (name == "delivered" ? (bool)item.Value[name]! : item.Value[name] is not null)).ToArray();
            text.AppendLine($"{name}: precision {fired.Count(item => applicable.Contains(item.Key))}/{fired.Length} (unlabelled {fired.Count(item => !labelled.Contains(item.Key))})");
        }
        File.WriteAllText(Path.Combine(directory, "report.txt"), text.ToString());
        output.WriteLine(text.ToString());

        static (Guid, Guid) Key(JsonNode label) => (label["skill"]!.GetValue<Guid>(), label["run"]!.GetValue<Guid>());
    }
}
