using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The parity check over private data, run by hand: HARNESS_AUDIENCE_PRIVATE_PARITY names a JSON-lines file in which each
/// line holds a request, the reference's rules outputs, feature vectors and model probabilities (and optionally the
/// reference's name use of "Claudia"; the dump script lives with the data, outside the repository). The C# port must
/// match the rules exactly and the model within 1e-4. Counts, never text, go to the file's ".summary.txt" sibling.
/// </summary>
public sealed class AudiencePrivateParityTests
{
    [Fact]
    public void PrivateCorpusMatchesTheReference()
    {
        var path = Environment.GetEnvironmentVariable("HARNESS_AUDIENCE_PRIVATE_PARITY");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Set HARNESS_AUDIENCE_PRIVATE_PARITY to a private parity dump to run it.");
        var model = AudienceModel.IsPresent(AudienceParityTests.ModelDirectory) ? AudienceModel.Load(AudienceParityTests.ModelDirectory, 1) : null;
        int lines = 0, nameUse = 0, rules = 0, features = 0, modelChecked = 0, modelWithin = 0;
        double worst = 0;
        var mismatched = new List<string>();
        foreach (var text in File.ReadLines(path!))
        {
            using var document = JsonDocument.Parse(text);
            var row = document.RootElement;
            var request = AudienceParityTests.Request(row.GetProperty("request"));
            var id = row.GetProperty("idx").GetInt32();
            lines++;
            if (row.TryGetProperty("nameUse", out var use))
            {
                var expected = use.ValueKind == JsonValueKind.Null ? null : use.GetString();
                if (expected == AudienceRules.NameUse("Claudia", row.GetProperty("raw").GetString()!)) nameUse++;
                else mismatched.Add($"{id} name_use");
            }
            var (person, line) = AudienceRules.MatchSignals(request);
            var answer = AudienceRules.Answer(request);
            var expectedRules = row.GetProperty("rules").EnumerateArray().Select(value => value.GetDouble()).ToArray();
            var sameRules = expectedRules.SequenceEqual([.. answer.Probabilities, answer.Unclear, answer.ToGroup])
                && row.GetProperty("matchLine").EnumerateArray().Select(value => value.GetDouble()).SequenceEqual(line)
                && row.GetProperty("matchPerson").EnumerateArray().Select((value, index) => value.EnumerateArray().Select(x => x.GetDouble()).SequenceEqual(person[index])).All(same => same);
            if (sameRules) rules++; else mismatched.Add($"{id} rules");
            var (personFeatures, lineFeatures) = AudienceFeatures.Build(request);
            var expectedPerson = row.GetProperty("personFeatures").EnumerateArray().Select(value => value.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray()).ToArray();
            var sameFeatures = row.GetProperty("lineFeatures").EnumerateArray().Select(value => (float)value.GetDouble()).SequenceEqual(lineFeatures);
            for (var index = 0; index < expectedPerson.Length && sameFeatures; index++)
                for (var column = 0; column < AudienceFeatures.PersonDimensions; column++)
                    sameFeatures &= expectedPerson[index][column] == personFeatures[index, column];
            if (sameFeatures) features++; else mismatched.Add($"{id} features");
            if (model is null) continue;
            var scored = model.Answer(request);
            var expectedModel = row.GetProperty("model").EnumerateArray().Select(value => value.GetDouble()).ToArray();
            var difference = expectedModel.Zip([.. scored.Probabilities, scored.Unclear, scored.ToGroup], (a, b) => Math.Abs(a - b)).Max();
            modelChecked++;
            worst = Math.Max(worst, difference);
            if (difference <= 1e-4) modelWithin++; else mismatched.Add($"{id} model {difference:G3}");
        }
        File.WriteAllText(path + ".summary.txt",
            $"lines {lines}\nname_use exact {nameUse}\nrules exact {rules}\nfeatures exact {features}\nmodel checked {modelChecked}, within 1e-4 {modelWithin}, largest difference {worst:G3}\n"
            + string.Join('\n', mismatched.Take(200)) + "\n");
        Assert.Empty(mismatched);
    }

    /// <summary>
    /// The evaluation's "T4" decisions, reproduced by shadow scoring's rule (ChannelAddresseeRequests.Decide) on the C#
    /// model's answers: HARNESS_AUDIENCE_PRIVATE_T4 names a JSON-lines file of the evaluated items (idx, seconds since
    /// the agent's last reply and whether it was to this speaker, the evaluation's decision), beside the parity dump.
    /// </summary>
    [Fact]
    public void ShadowDecisionsReproduceTheEvaluation()
    {
        var parity = Environment.GetEnvironmentVariable("HARNESS_AUDIENCE_PRIVATE_PARITY");
        var t4 = Environment.GetEnvironmentVariable("HARNESS_AUDIENCE_PRIVATE_T4");
        Assert.SkipWhen(string.IsNullOrEmpty(parity) || string.IsNullOrEmpty(t4), "Set HARNESS_AUDIENCE_PRIVATE_PARITY and _T4 to run it.");
        Assert.SkipWhen(!AudienceModel.IsPresent(AudienceParityTests.ModelDirectory), "Run scripts/fetch-audience-model.");
        using var model = AudienceModel.Load(AudienceParityTests.ModelDirectory, 1);
        var items = File.ReadLines(t4!).Select(line => JsonDocument.Parse(line).RootElement).ToDictionary(item => item.GetProperty("idx").GetInt32());
        var at = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        int compared = 0, same = 0, respond = 0;
        foreach (var text in File.ReadLines(parity!))
        {
            using var document = JsonDocument.Parse(text);
            var row = document.RootElement;
            if (!items.TryGetValue(row.GetProperty("idx").GetInt32(), out var item)) continue;
            var request = AudienceParityTests.Request(row.GetProperty("request"));
            var seconds = item.GetProperty("dtc").GetDouble();
            var reply = seconds > 1e6 ? null : new ShadowReply(item.GetProperty("toMe").GetBoolean() ? "me" : "someone else", at.AddSeconds(-seconds));
            var scene = new ShadowScene("voice", "Claudia", "me", row.GetProperty("raw").GetString()!, at, [], [], reply);
            var decisions = ChannelAddresseeRequests.Decide(scene, new(false, "none"), model.Answer(request));
            compared++;
            if ((decisions.Shadow == "respond") == item.GetProperty("t4").GetBoolean()) same++;
            if (decisions.Shadow == "respond") respond++;
        }
        File.WriteAllText(t4 + ".summary.txt", $"items {items.Count}\ncompared {compared}\nsame decision {same}\nrespond {respond}\n");
        Assert.Equal(items.Count, compared);
        Assert.Equal(compared, same);
    }

    /// <summary>
    /// Round 35 (review/feature-audit-20261111/audience-r35.md): the threshold rule (ChannelAudienceAdmission.Admits) and the
    /// speech-variant name call reproduce the evaluation's decisions. HARNESS_AUDIENCE_PRIVATE_R35 names its JSON-lines dump
    /// (per line: text, P(agent), whether the agent was top, crowded, the last reply relative to the line, the lines since it
    /// began, the name rule's call with and without speech variants, and the evaluation's admission at thresholds .95 and .99).
    /// The agent is female (she, her, hers, herself: the words round 35 measured; round 36 made them the agent's setting).
    /// </summary>
    [Fact]
    public void ThresholdRuleReproducesTheEvaluation()
    {
        var path = Environment.GetEnvironmentVariable("HARNESS_AUDIENCE_PRIVATE_R35");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Set HARNESS_AUDIENCE_PRIVATE_R35 to run it.");
        var at = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        int compared = 0, admitted95 = 0, admitted99 = 0;
        var mismatched = new List<string>();
        foreach (var text in File.ReadLines(path!))
        {
            using var document = JsonDocument.Parse(text);
            var row = document.RootElement;
            var line = row.GetProperty("text").GetString()!;
            ShadowReply? reply = null;
            if (row.GetProperty("reply") is { ValueKind: JsonValueKind.Object } replied)
                reply = new(replied.GetProperty("toMe").GetBoolean() ? "me" : "someone else",
                    at.AddSeconds(replied.GetProperty("endSeconds").GetDouble()),
                    at.AddSeconds(replied.GetProperty("startSeconds").GetDouble()), replied.GetProperty("asked").GetBoolean());
            var earlier = row.GetProperty("earlier").EnumerateArray()
                .Select(other => new ShadowLine(at.AddSeconds(other.GetProperty("seconds").GetDouble()), other.GetProperty("me").GetBoolean() ? "me" : "other", "."))
                .ToList();
            var scene = new ShadowScene("voice", "Claudia", "me", line, at, [], earlier, reply,
                Crowd: new(null, 0, row.GetProperty("crowded").GetBoolean()), AgentGender: AgentGender.Female);
            var p = row.GetProperty("p").GetDouble();
            var top = row.GetProperty("top").GetBoolean();
            var got95 = ChannelAudienceAdmission.Admits(scene, p, top, 0.95);
            var got99 = ChannelAudienceAdmission.Admits(scene, p, top, 0.99);
            var called = ChannelAgentNameMatcher.Classify(line, "Claudia") == ChannelNameUse.Called;
            var spoken = ChannelAgentNameMatcher.Classify(line, "Claudia", speech: true) == ChannelNameUse.Called;
            compared++;
            if (got95) admitted95++;
            if (got99) admitted99++;
            if (got95 != row.GetProperty("admit95").GetBoolean() || got99 != row.GetProperty("admit99").GetBoolean()
                || called != row.GetProperty("called").GetBoolean() || spoken != (called || row.GetProperty("vcalled").GetBoolean()))
                mismatched.Add($"{compared}: {got95}/{got99}/{called}/{spoken}");
        }
        File.WriteAllText(path + ".summary.txt", $"compared {compared}\nadmitted at .95 {admitted95}\nadmitted at .99 {admitted99}\n"
            + $"mismatched {mismatched.Count}\n" + string.Join('\n', mismatched.Take(200)) + "\n");
        Assert.NotEqual(0, compared);
        Assert.Empty(mismatched);
    }

    /// <summary>
    /// Latency and memory, by hand: HARNESS_AUDIENCE_BENCHMARK names an output file; the requests are the parity dump's
    /// first 1,400 lines, each scored with cards cached, at 1 and 4 intra-op threads in this process.
    /// </summary>
    [Fact]
    public void Benchmark()
    {
        var output = Environment.GetEnvironmentVariable("HARNESS_AUDIENCE_BENCHMARK");
        var parity = Environment.GetEnvironmentVariable("HARNESS_AUDIENCE_PRIVATE_PARITY");
        Assert.SkipWhen(string.IsNullOrEmpty(output) || string.IsNullOrEmpty(parity), "Set HARNESS_AUDIENCE_BENCHMARK and _PRIVATE_PARITY to run it.");
        static double ResidentMegabytes()
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    return double.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], System.Globalization.CultureInfo.InvariantCulture) / 1024;
            return 0;
        }
        var requests = File.ReadLines(parity!).Take(1_400)
            .Select(line => { using var d = JsonDocument.Parse(line); return AudienceParityTests.Request(d.RootElement.GetProperty("request").Clone()); }).ToList();
        var report = new System.Text.StringBuilder();
        foreach (var threads in new[] { 1, 4 })
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = ResidentMegabytes();
            var load = System.Diagnostics.Stopwatch.StartNew();
            using var model = AudienceModel.Load(AudienceParityTests.ModelDirectory, threads);
            load.Stop();
            var loaded = ResidentMegabytes();
            var first = System.Diagnostics.Stopwatch.StartNew();
            model.Answer(requests[0]);
            first.Stop();
            foreach (var request in requests.Take(50)) model.Answer(request);
            var latencies = new List<double>();
            foreach (var request in requests)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                model.Answer(request);
                latencies.Add(watch.Elapsed.TotalMilliseconds);
            }
            latencies.Sort();
            double Q(double q) => latencies[Math.Min(latencies.Count - 1, (int)(q * latencies.Count))];
            report.AppendLine(System.FormattableString.Invariant(
                $"threads {threads}: n {latencies.Count}, people mean {requests.Average(r => r.Present.Count):F2}, load {load.ElapsedMilliseconds} ms, first line {first.Elapsed.TotalMilliseconds:F1} ms, p50 {Q(.5):F2} p95 {Q(.95):F2} p99 {Q(.99):F2} max {latencies[^1]:F2} ms; RSS before {before:F0} MB, loaded {loaded:F0} MB, after {ResidentMegabytes():F0} MB; load average {File.ReadAllText("/proc/loadavg").Split(' ')[0]}"));
        }
        File.WriteAllText(output!, report.ToString());
    }
}
