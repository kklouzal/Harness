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
}
