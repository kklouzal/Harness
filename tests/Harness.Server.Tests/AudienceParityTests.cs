using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The C# Audience port against golden vectors from the Python reference runtime (rc2.1, fp16 graphs), written by
/// scripts/generate-audience-goldens.py on synthetic lines: token ids and offsets, name use, the rules' signals and
/// answer, the feature vectors, and the model's probabilities. Checks that need the model files (fetched by
/// scripts/fetch-audience-model) skip without them; the rules and features need nothing.
/// </summary>
public sealed class AudienceParityTests
{
    private static readonly JsonElement Goldens = JsonDocument.Parse(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "audience", "goldens.json"))).RootElement;

    internal static string ModelDirectory => Path.Combine(AppContext.BaseDirectory, "AudienceModel");

    private static readonly Lazy<AudienceModel?> Model = new(() =>
        AudienceModel.IsPresent(ModelDirectory) ? AudienceModel.Load(ModelDirectory, threads: 1) : null);

    private static AudienceModel RequireModel()
    {
        Assert.SkipWhen(Model.Value is null, "Run scripts/fetch-audience-model to check the model against its reference.");
        return Model.Value!;
    }

    internal static AudienceRequest Request(JsonElement scene) => new(
        scene.GetProperty("text").GetString()!,
        [.. scene.GetProperty("present").EnumerateArray().Select(card => new AudienceCard(
            card.GetProperty("id").GetString()!, card.GetProperty("label").GetString()!,
            card.TryGetProperty("aliases", out var aliases) ? [.. aliases.EnumerateArray().Select(alias => alias.GetString()!)] : [],
            card.TryGetProperty("features", out var features)
                ? [.. features.EnumerateArray().Select(f => new AudienceFeature(f.GetProperty("key").GetString()!, f.GetProperty("value").GetString()!))]
                : []))],
        [.. scene.GetProperty("history").EnumerateArray().Select(line => new AudienceHistoryLine(
            line.GetProperty("speaker").GetString()!, [.. line.GetProperty("to").EnumerateArray().Select(to => to.GetString()!)],
            line.GetProperty("text").GetString()!))]);

    private static double[] Doubles(JsonElement array) => [.. array.EnumerateArray().Select(value => value.ValueKind switch
    {
        JsonValueKind.True => 1.0,
        JsonValueKind.False => 0.0,
        _ => value.GetDouble(),
    })];

    // A UTF-16 offset as the reference counts it, in code points.
    private static int CodePoints(string text, int utf16) => PythonText.CodePointLength(text[..utf16]);

    [Fact]
    public async Task LiveAdmissionReportsTheFailedLoadOnceItIsKnown()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"audience-missing-{Guid.NewGuid():N}");
        var host = new AudienceModelHost(missing, 1, TimeProvider.System);
        var live = new AudienceLiveModel(host, Microsoft.Extensions.Logging.Abstractions.NullLogger<AudienceLiveModel>.Instance);
        // The first call starts the load in the background and answers at once.
        Assert.Equal("model_unavailable: the model is not loaded yet", live.Unavailable());
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (host.LastError is null && waited.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(10, TestContext.Current.CancellationToken);
        // Once it failed, every row names the failure rather than a load in progress.
        Assert.Equal(host.LastError, live.Unavailable());
        Assert.StartsWith("model_unavailable: The Audience model files are missing", host.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void TokenIdsAndOffsetsMatchTheReference()
    {
        Assert.SkipWhen(!File.Exists(Path.Combine(ModelDirectory, "tokenizer.json")), "Run scripts/fetch-audience-model for tokenizer.json.");
        var tokenizer = AudienceTokenizer.Load(Path.Combine(ModelDirectory, "tokenizer.json"));
        foreach (var row in Goldens.GetProperty("tokenizer").EnumerateArray())
        {
            var text = row.GetProperty("text").GetString()!;
            foreach (var (name, length) in new[] { ("full", int.MaxValue), ("line", 64), ("card", 96) })
            {
                var expected = row.GetProperty(name);
                var (ids, offsets) = tokenizer.Encode(text, length);
                Assert.True(expected.GetProperty("ids").EnumerateArray().Select(id => id.GetInt64()).SequenceEqual(ids), $"{name} ids of {text}");
                var expectedOffsets = expected.GetProperty("offsets").EnumerateArray().Select(pair => (pair[0].GetInt32(), pair[1].GetInt32()));
                var actualOffsets = offsets.Select(offset => (CodePoints(text, offset.Start), CodePoints(text, offset.End)));
                Assert.True(expectedOffsets.SequenceEqual(actualOffsets), $"{name} offsets of {text}");
            }
        }
    }

    [Fact]
    public void NameUseMatchesTheReference()
    {
        foreach (var row in Goldens.GetProperty("nameUse").EnumerateArray())
        {
            var (name, text) = (row.GetProperty("name").GetString()!, row.GetProperty("text").GetString()!);
            var expected = row.GetProperty("use").ValueKind == JsonValueKind.Null ? null : row.GetProperty("use").GetString();
            Assert.True(expected == AudienceRules.NameUse(name, text), $"name_use({name}, {text}): {expected}");
        }
    }

    [Fact]
    public void RulesAndFeaturesMatchTheReference()
    {
        foreach (var scene in Goldens.GetProperty("scenes").EnumerateArray())
        {
            var name = scene.GetProperty("name").GetString();
            var request = Request(scene);
            Assert.Equal(scene.GetProperty("cardTexts").EnumerateArray().Select(text => text.GetString()), request.Present.Select(AudienceFeatures.CardText));
            var (lineText, currentLength) = AudienceFeatures.LineInput(request);
            Assert.Equal(scene.GetProperty("lineText").GetString(), lineText);
            Assert.Equal(scene.GetProperty("currentLength").GetInt32(), CodePoints(lineText, currentLength));
            var (person, line) = AudienceRules.MatchSignals(request);
            var expectedPerson = scene.GetProperty("matchPerson").EnumerateArray().Select(Doubles).ToArray();
            Assert.Equal(expectedPerson.Length, person.Count);
            for (var index = 0; index < person.Count; index++) Assert.True(expectedPerson[index].SequenceEqual(person[index]), $"{name} match {index}");
            Assert.True(Doubles(scene.GetProperty("matchLine")).SequenceEqual(line), $"{name} match line");
            Assert.Equal(scene.GetProperty("roomWords").GetBoolean(), AudienceRules.RoomWords(request.Text));
            Assert.Equal(scene.GetProperty("simple").GetBoolean(), AudienceRules.IsSimple(request.Text));
            Assert.Equal(scene.GetProperty("opener").GetBoolean(), AudienceRules.IsOpener(request.Text));
            var rules = AudienceRules.Answer(request);
            var expectedRules = scene.GetProperty("rules");
            Assert.True(Doubles(expectedRules.GetProperty("addressed")).SequenceEqual(rules.Probabilities), $"{name} rules");
            Assert.Equal(expectedRules.GetProperty("unclear").GetDouble(), rules.Unclear);
            Assert.Equal(expectedRules.GetProperty("toGroup").GetDouble(), rules.ToGroup);
            var (personFeatures, lineFeatures) = AudienceFeatures.Build(request);
            var expectedFeatures = scene.GetProperty("personFeatures").EnumerateArray().Select(Doubles).ToArray();
            for (var index = 0; index < expectedFeatures.Length; index++)
                for (var column = 0; column < AudienceFeatures.PersonDimensions; column++)
                    Assert.True((float)expectedFeatures[index][column] == personFeatures[index, column], $"{name} person {index} feature {column}");
            Assert.True(Doubles(scene.GetProperty("lineFeatures")).Select(value => (float)value).SequenceEqual(lineFeatures), $"{name} line features");
        }
    }

    [Fact]
    public void ProbabilitiesMatchTheReferenceWithinOneTenThousandth()
    {
        var model = RequireModel();
        foreach (var scene in Goldens.GetProperty("scenes").EnumerateArray())
        {
            var name = scene.GetProperty("name").GetString();
            var expected = scene.GetProperty("model");
            var answer = model.Answer(Request(scene));
            var probabilities = Doubles(expected.GetProperty("probabilities"));
            for (var index = 0; index < probabilities.Length; index++)
                Assert.True(Math.Abs(probabilities[index] - answer.Probabilities[index]) <= 1e-4, $"{name} person {index}: {probabilities[index]} vs {answer.Probabilities[index]}");
            Assert.True(Math.Abs(expected.GetProperty("unclear").GetDouble() - answer.Unclear) <= 1e-4, $"{name} unclear");
            Assert.True(Math.Abs(expected.GetProperty("toGroup").GetDouble() - answer.ToGroup) <= 1e-4, $"{name} group");
        }
    }
}
