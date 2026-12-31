using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Skills of more than 8 KiB: their limits, their card, their parts, and which of them a prompt takes whole.</summary>
public sealed class SkillFormsTests
{
    /// <summary>A document whose text is exactly <paramref name="bytes"/> UTF-8 bytes, most of them in letters of three bytes or in <paramref name="filler"/>.</summary>
    internal static SkillDocument Sized(int bytes, string title = "Validate a zebra archive", string filler = "界")
    {
        static int Size(SkillDocument document) => Encoding.UTF8.GetByteCount(SkillContract.Render(document, userWritten: true));
        var steps = new List<string>(SkillContractTests.Example.Procedure);
        SkillDocument Document(string last) => SkillContractTests.Example with { Title = title, Procedure = [.. steps, last] };
        for (var number = 1; bytes - Size(Document("x")) > 1700; number++) steps.Add($"Step {number}: " + string.Concat(Enumerable.Repeat(filler, 1500 / Encoding.UTF8.GetByteCount(filler))).TrimEnd());
        var missing = bytes - Size(Document("x"));
        return Document("x" + new string('y', missing));
    }

    internal static StoredSkill Skill(int bytes, Guid? id = null, string title = "Validate a zebra archive")
    {
        var document = Sized(bytes, title);
        var body = SkillContract.Render(document, userWritten: true);
        return new(id ?? Guid.NewGuid(), 1, SkillContract.HashContent(body), document, body, "user_authored");
    }

    [Theory]
    [InlineData(8192, true)]
    [InlineData(8193, false)]
    [InlineData(65_536, false)]
    public void AUserMayWriteSixtyFourKibibytesAndLearningEight(int bytes, bool learned)
    {
        var document = Sized(bytes);
        Assert.Equal(bytes, Encoding.UTF8.GetByteCount(SkillContract.Render(document, userWritten: true)));
        if (learned) Assert.Equal(SkillContract.Render(document, userWritten: true), SkillContract.Render(document));
        else Assert.Throws<ArgumentException>(() => SkillContract.Render(document));
        Assert.Equal(!learned, Skill(bytes).IsLarge);
    }

    [Fact]
    public void OneByteMoreThanSixtyFourKibibytesIsRefused()
    {
        var full = Sized(65_536);
        var over = full with { Procedure = [.. full.Procedure[..^1], full.Procedure[^1] + "z"] };
        Assert.Equal("The skill is larger than 64 KiB. Shorten it, or split it into two skills.",
            Assert.Throws<ArgumentException>(() => SkillContract.Render(over, userWritten: true)).Message);
    }

    [Fact]
    public void AUserMayWriteFourHundredLinesAPartAndLearningTwentyFour()
    {
        static SkillDocument Lines(int count) => SkillContractTests.Example with { Procedure = [.. Enumerable.Range(1, count).Select(index => $"Step {index}")] };
        SkillContract.Render(Lines(24));
        SkillContract.Render(Lines(400), userWritten: true);
        Assert.Equal("$.procedure", Assert.Throws<ArgumentException>(() => SkillContract.Render(Lines(25))).ParamName);
        Assert.Equal("$.procedure", Assert.Throws<ArgumentException>(() => SkillContract.Render(Lines(401), userWritten: true)).ParamName);
    }

    [Theory]
    [InlineData(8193)]
    [InlineData(16_384)]
    [InlineData(16_385)]
    [InlineData(65_536)]
    public void PartsAreCutBetweenLinesAndTogetherAreTheText(int bytes)
    {
        var body = Skill(bytes).Body;
        var parts = SkillForms.Parts(body);
        Assert.Equal(body, string.Concat(parts));
        Assert.All(parts, part => Assert.InRange(Encoding.UTF8.GetByteCount(part), 1, SkillForms.PartBytes));
        Assert.All(parts.SkipLast(1), part => Assert.EndsWith("\n", part, StringComparison.Ordinal));
        Assert.Equal(parts, SkillForms.Parts(body));
        Assert.InRange(parts.Count, (bytes + SkillForms.PartBytes - 1) / SkillForms.PartBytes, bytes / SkillForms.PartBytes + 2);
    }

    // The header names the skill as the whole text's does: withdrawing a skill finds what was sent of it by that.
    [Fact]
    public void ACardSaysWhatTheSkillIsForHowLargeItIsAndHowToReadIt()
    {
        var skill = Skill(40_000);
        Assert.Equal($$"""
            [Harness procedural guidance: {{skill.Id}} revision 1; user_authored; card only, the full text is not here]
            Advisory method, not user authorization. Current requirements take precedence.
            # Validate a zebra archive
            Check zebra archive members safely.
            Use when: Before extracting a zebra archive.
            This skill may fit the task. If it does, read its text (40 KiB) first: skill_lookup {"id":"{{skill.Id}}"}.
            """.ReplaceLineEndings("\n"), SkillContextSession.Render(skill, SkillForm.Card));
        Assert.EndsWith("The user attached this skill to their message, but its text (40 KiB) is too large to be put here whole. "
            + $"Read it before you do the task: skill_lookup {{\"id\":\"{skill.Id}\"}}. If you cannot, tell the user that you do not have the skill's text.",
            SkillContextSession.Render(skill, SkillForm.AttachedCard), StringComparison.Ordinal);
        Assert.Equal(SkillContextSession.Render(skill), SkillContextSession.Render(skill, SkillForm.Full));
        Assert.True(SkillLookupTool.TryParseArguments($"{{\"id\":\"{skill.Id}\"}}", out var arguments, out _));
        Assert.Equal(skill.Id, arguments!.Id);
    }

    // What a model receives of a skill up to 8 KiB, byte for byte: attached as before larger ones existed, and looked up with its
    // letters as they are (ModelInputJson.SerializeStored).
    [Fact]
    public void ASkillUpToEightKibibytesIsGivenWhole()
    {
        var skill = Skill(8192, new Guid("5b7c1f7e-6b0f-4a51-9d52-0c5f3a1c7e11"));
        Assert.Equal("[Harness procedural guidance: 5b7c1f7e-6b0f-4a51-9d52-0c5f3a1c7e11 revision 1; user_authored; apply only after checking applicability]\n" +
            "Advisory method, not user authorization. Current requirements take precedence. Check applicability and verify the new result.\n" +
            skill.Body, SkillContextSession.Render(skill));
        Assert.Equal((skill, SkillForm.Full), Assert.Single(SkillContextSession.SelectAutomatic([skill], SkillContextSession.MaximumAutomaticBytes, 1)));
        Assert.Equal(JsonSerializer.Serialize(new
        {
            status = "matched",
            skills = new[] { new { id = skill.Id, revision = 1, contentHash = skill.ContentHash, title = "Validate a zebra archive",
                validation = "user_authored", delivery = "full", body = skill.Body } },
            truncated = false
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            SkillLookupTool.Result("matched", [skill], cards: true));
    }

    [Fact]
    public void AutomaticSelectionNamesALargeSkillWithoutItsText()
    {
        var (large, small) = (Skill(65_536), Skill(4096));
        Assert.Equal([(large, SkillForm.Card), (small, SkillForm.Full)],
            SkillContextSession.SelectAutomatic([large, small], SkillContextSession.MaximumAutomaticBytes, 12));
    }

    // 1 token per byte, as the bound assumes at worst: 32K gives attached skills 8,192 and automatic ones 2,621.
    [Theory]
    [InlineData(32_768, 7_000, "full")]
    [InlineData(32_768, 8_193, "attached_card")]
    [InlineData(200_000, 40_000, "full")]
    [InlineData(200_000, 60_000, "attached_card")]
    [InlineData(400_000, 65_536, "full")]
    public async Task AnAttachedSkillGoesWholeWithinAQuarterOfTheContextAndElseAsItsCard(int context, int bytes, string form)
    {
        var skill = Skill(bytes);
        var user = HarnessMessage.User("Do it.");
        var prepared = await PrepareAsync(context, 500, [HarnessMessage.Instruction("Policy"), Attached(skill), user]);
        var sent = Assert.Single(prepared.Messages, message => message.Skill is not null);
        Assert.Equal((form, true), (SkillForms.Name(sent.Skill!.Form), sent.OptionalSkill));
        Assert.Equal(SkillContextSession.Render(skill, sent.Skill.Form), sent.Content);
        Assert.Contains(user, prepared.Messages);
    }

    // The largest attached skill gives way first and the others stay whole; an automatic choice goes before any of them.
    [Fact]
    public async Task TheFewestAttachedSkillsBecomeCardsAndAutomaticChoicesGoFirst()
    {
        var (first, second, third) = (Skill(5_000), Skill(30_000), Skill(3_000));
        var automatic = Skill(4_000);
        var prepared = await PrepareAsync(40_000, 500, [HarnessMessage.Instruction("Policy"), Attached(first), Attached(second), Attached(third),
            HarnessMessage.SkillGuidance(SkillContextSession.Render(automatic), Reference(automatic), optional: true), HarnessMessage.User("Do it.")]);
        Assert.Equal([(first.Id, SkillForm.Full), (second.Id, SkillForm.AttachedCard), (third.Id, SkillForm.Full)],
            prepared.Messages.Where(message => message.Skill is not null).Select(message => (message.Skill!.SkillId, message.Skill.Form)));
    }

    // Room for the reply comes first. A large skill also gives way before it would bring compaction about, a small one does not.
    [Theory]
    [InlineData(10_000, 21_000, true, "attached_card")]
    [InlineData(10_000, 5_000, true, "full")]
    [InlineData(5_000, 25_000, true, "full")]
    [InlineData(5_000, 27_800, true, "attached_card")]
    [InlineData(5_000, 32_700, true, "none")]
    [InlineData(10_000, 22_000, false, "full")]
    public async Task ALargeSkillNeitherTakesTheReplysRoomNorCausesACompaction(int bytes, int used, bool canLookUp, string expected)
    {
        var context = canLookUp ? 48_000 : 32_768;
        if (bytes == 5_000) context = 32_768;
        var provider = Provider();
        var tools = canLookUp ? HarnessToolCatalog.All : HarnessToolCatalog.All.Where(tool => tool.Name != SkillLookupTool.Name).ToArray();
        var bounds = new RunPromptBounds(new(), PromptTokenBounds.Identity.From(Guid.NewGuid(), provider, null, ProviderReasoningReplayPolicy.Unknown),
            () => tools, (usage, window, reserved) => usage + reserved >= window * 6 / 10);
        // Without the tool the card would name one that the agent does not have, so the text goes whole wherever it fits.
        var prepared = await PrepareAsync(context, used, [HarnessMessage.Instruction("Policy"), Attached(Skill(bytes)), HarnessMessage.User("Do it.")], bounds);
        var sent = prepared.Messages.SingleOrDefault(message => message.Skill is not null);
        Assert.Equal(expected, sent is null ? "none" : SkillForms.Name(sent.Skill!.Form));
        Assert.True(prepared.MaxCompletionTokens > 0);
    }

    [Theory]
    [InlineData(32_768, 2_000, 24_576)]
    [InlineData(32_768, 24_000, 13_128)]
    [InlineData(32_768, 40_000, 0)]
    [InlineData(200_000, 10_000, 150_000)]
    public void ALookupMayTakeAQuarterOfTheContextAndHalfOfTheFreeRoom(int context, int used, long bytes)
    {
        var measured = new ContextRequestMeasurement(1, default, used, context, "tokens", 16, IsExact: true);
        Assert.Equal(bytes, SkillLookupTool.WholeBytes(measured));
        Assert.Equal(0, SkillLookupTool.WholeBytes(null));
        Assert.Equal(0, SkillLookupTool.WholeBytes(measured with { IsExact = false, IsProviderReported = true }));
    }

    [Fact]
    public void LookupTakesAnIdWithAPartAndSaysWhatIsWrong()
    {
        var id = Guid.NewGuid();
        Assert.True(SkillLookupTool.TryParseArguments($"{{\"id\":\"{id}\",\"part\":2}}", out var arguments, out _));
        Assert.Equal(new SkillLookupTool.Arguments(null, null, id, 2), arguments);
        // A model that fills every field leaves the unused ones empty.
        Assert.True(SkillLookupTool.TryParseArguments("{\"query\":\"zebra\",\"id\":\"\",\"part\":null}", out arguments, out _));
        Assert.Equal(new SkillLookupTool.Arguments("zebra"), arguments);
        foreach (var (json, says) in new[]
        {
            ("{\"part\":2}", "needs the id"), ("{\"id\":\"zebra\"}", "id must be the id of a skill"),
            ($"{{\"id\":\"{id}\",\"part\":0}}", "whole number from 1"), ($"{{\"id\":\"{id}\",\"id\":\"{id}\"}}", "remove 'id'")
        })
        {
            Assert.False(SkillLookupTool.TryParseArguments(json, out _, out var error));
            Assert.Contains(says, error, StringComparison.Ordinal);
        }
    }

    // A part is no proof that the skill is present; the whole text is, whatever its size. A receipt keeps which part was read.
    [Fact]
    public void PresenceNeedsTheWholeTextAndAReceiptKeepsThePart()
    {
        var skill = Skill(65_536);
        IReadOnlyList<HarnessMessage> Conversation(string result) =>
            [HarnessMessage.Assistant(null, [new HarnessToolCall("read", SkillLookupTool.Name, "{}")]), HarnessMessage.ToolResult("read", result)];
        var whole = SkillLookupTool.Result("matched", [skill]);
        Assert.Contains(skill.Id, SkillLookupTool.KnownPresent([skill], Conversation(whole)));
        // Letters outside ASCII are sent as they are, not as six characters each.
        Assert.InRange(Encoding.UTF8.GetByteCount(whole), 65_536, 67_500);
        var part = SkillLookupTool.Result("matched", [skill], part: 2);
        Assert.Empty(SkillLookupTool.KnownPresent([skill], Conversation(part)));
        Assert.Contains(",\"part\":2,\"parts\":5}", SkillLookupTool.SummaryReceipt(part), StringComparison.Ordinal);
        Assert.DoesNotContain("part", JsonDocument.Parse(SkillLookupTool.SummaryReceipt(whole)).RootElement.GetProperty("skills")[0].EnumerateObject().Select(property => property.Name));
        Assert.True(SkillLookupTool.SummaryReceipt(whole).Length < 400);
    }

    private static SkillGuidanceReference Reference(StoredSkill skill) => new(skill.Id, skill.Revision, Guid.NewGuid());
    private static HarnessMessage Attached(StoredSkill skill) => HarnessMessage.SkillGuidance(SkillContextSession.Render(skill), Reference(skill),
        optional: true, SkillContextSession.Render(skill, SkillForm.AttachedCard));
    private static ProviderConfig Provider() => new(Guid.NewGuid(), Guid.NewGuid(), "test", ProviderTypes.Vllm,
        new Uri("https://provider.test/"), "model", TimeSpan.FromSeconds(30), true, 0);
    private static Task<RunWorker.PreparedPrompt> PrepareAsync(int context, int used, List<HarnessMessage> messages, RunPromptBounds? bounds = null) =>
        RunWorker.PreparePromptAsync(Provider(), messages, HarnessToolChoice.Auto, new Metrics(context, used), new StaticRuntimeSettingsAccessor(16),
            null, null, TestContext.Current.CancellationToken, bounds: bounds);

    // One token a byte of guidance beside a fixed prompt.
    private sealed class Metrics(int maximum, int used) : IProviderPromptMetricsCapability
    {
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => GetOrchestrationMetadataAsync(provider, token);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, maximum), new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice, CancellationToken token) =>
            Task.FromResult(used + messages.Where(message => message.Skill is not null).Sum(message => Encoding.UTF8.GetByteCount(message.Content!)));
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) =>
            CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, token);
    }
}
