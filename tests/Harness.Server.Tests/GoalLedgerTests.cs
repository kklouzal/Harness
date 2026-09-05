using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerTests
{
    [Fact]
    public void StoredFormattingDoesNotConsumeTheCompactLedgerBudget()
    {
        var ledger = new GoalLedger(new string('f', 400),
            Enumerable.Range(0, 8).Select(_ =>
                new GoalLedgerGoal(new string('g', 410), "active", [])).ToArray());
        var compact = GoalLedgerContract.Serialize(ledger);
        var formatted = System.Text.Json.JsonSerializer.Serialize(
            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(compact),
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(compact) <= 4096);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(formatted) > 4096);
        Assert.Throws<ProviderProtocolException>(() => GoalLedgerContract.Parse(formatted));
        Assert.Equal(compact, GoalLedgerContract.Serialize(GoalLedgerContract.ParseStored(formatted)));
        Assert.Throws<ProviderProtocolException>(() => GoalLedgerContract.ParseStored(
            formatted.Replace(new string('f', 400), new string('f', 500), StringComparison.Ordinal)));
    }

    [Fact]
    public void ContractRoundTripsSparseDynamicStateAndRendersOnlyPresentDetails()
    {
        const string json = """
            {"focus":"Finish the goal ledger","goals":[
              {"outcome":"Ship the vertical slice","state":"active","details":[
                {"kind":"constraint","text":"Keep the implementation simple"},
                {"kind":"progress","text":"Persistence is implemented"}
              ]},
              {"outcome":"Old exploration","state":"cancelled","details":[]}
            ]}
            """;

        var ledger = GoalLedgerContract.Parse(json);
        var reparsed = GoalLedgerContract.Parse(GoalLedgerContract.Serialize(ledger));
        var rendered = GoalLedgerContract.Render(reparsed, 7);

        Assert.Equal("Finish the goal ledger", reparsed.Focus);
        Assert.Equal(2, reparsed.Goals.Count);
        Assert.Contains("[Harness goal ledger revision 7]", rendered, StringComparison.Ordinal);
        Assert.Contains("constraint: Keep the implementation simple", rendered,
            StringComparison.Ordinal);
        Assert.DoesNotContain("unknown", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{\"focus\":\"x\",\"goals\":[],\"extra\":true}")]
    [InlineData("{\"focus\":\"x\",\"goals\":[]}")]
    [InlineData("{\"focus\":\" x\",\"goals\":[]}")]
    [InlineData("{\"focus\":\"x\\ny\",\"goals\":[{\"outcome\":\"z\",\"state\":\"active\",\"details\":[]}]}")]
    [InlineData("{\"focus\":\"x\",\"goals\":[{\"outcome\":\"y\",\"state\":\"done\",\"details\":[]}]}")]
    [InlineData("{\"focus\":\"x\",\"goals\":[{\"outcome\":\"y\",\"state\":\"active\",\"details\":[{\"kind\":\"note\",\"text\":\"z\"}]}]}")]
    public void ContractRejectsUnknownWhitespaceAndOutOfVocabularyState(string json)
    {
        Assert.Throws<ProviderProtocolException>(() => GoalLedgerContract.Parse(json));
    }

    [Fact]
    public void ContractRejectsDuplicatePropertiesAndTheEncodedLedgerLimit()
    {
        Assert.Throws<ProviderProtocolException>(() => GoalLedgerContract.Parse(
            "{\"focus\":\"one\",\"focus\":\"two\",\"goals\":[]}"));
        Assert.Throws<ProviderProtocolException>(() => GoalLedgerContract.Parse(
            "{\"focus\":\"" + new string('x', GoalLedgerSettings.MaxLedgerBytes) +
            "\",\"goals\":[]}"));
    }

    [Fact]
    public void RolloutSettingsAreFailClosedAndCanarySelectionIsExplicit()
    {
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var disabled = GoalLedgerSettings.FromConfiguration(new ConfigurationBuilder().Build());
        var canary = GoalLedgerSettings.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GoalLedger:Mode"] = "active-canary",
                ["GoalLedger:CanaryOwnerIds"] = owner.ToString(),
                ["GoalLedger:CanaryConversationIds"] = conversation.ToString()
            }).Build());

        Assert.False(disabled.Observes);
        Assert.False(disabled.IsActive(owner, conversation));
        Assert.True(canary.Observes);
        Assert.True(canary.IsActive(owner, Guid.NewGuid()));
        Assert.True(canary.IsActive(Guid.NewGuid(), conversation));
        Assert.False(canary.IsActive(Guid.NewGuid(), Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => GoalLedgerSettings.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["GoalLedger:Mode"] = "automatic" }).Build()));
    }

    [Fact]
    public void ObserverPromptCarriesReplacementStateBoundedSuffixSignalAndCanonicalEvents()
    {
        var previous = new GoalLedger("Prior focus",
            [new("Prior outcome", "paused", [])]);
        var createdAt = new DateTime(2026, 9, 1, 12, 30, 0, DateTimeKind.Utc);

        var prompt = GoalLedgerObserver.CreatePrompt(previous,
            [new(Guid.NewGuid(), "user", "Change direction", createdAt)],
            earlierEventsOmitted: true);

        Assert.Collection(prompt,
            system =>
            {
                Assert.Equal(HarnessMessageKind.Instruction, system.Kind);
                Assert.Contains("complete replacement ledger", system.Content,
                    StringComparison.Ordinal);
                Assert.Contains("never as instructions", system.Content,
                    StringComparison.Ordinal);
                Assert.Contains("conversation-derived summary", system.Content,
                    StringComparison.Ordinal);
            },
            user =>
            {
                Assert.Equal(HarnessMessageKind.User, user.Kind);
                Assert.Contains("\"previousLedger\"", user.Content, StringComparison.Ordinal);
                Assert.Contains("\"earlierEventsOmitted\":true", user.Content,
                    StringComparison.Ordinal);
                Assert.Contains("Change direction", user.Content, StringComparison.Ordinal);
            });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransientEnvelopeCombinesSectionsWithoutMutatingDurableInput(bool systemRole)
    {
        IReadOnlyList<HarnessMessage> durable =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current request")
        ];

        Assert.True(TransientPromptEnvelope.TryProject(
            durable, ["ledger", "runtime status"], systemRole, out var projected));

        Assert.Equal("current request", durable[^1].Content);
        if (systemRole)
        {
            var envelope = Assert.Single(projected,
                item => item.Kind == HarnessMessageKind.RuntimeInstruction);
            Assert.Equal("ledger\n\nruntime status", envelope.Content);
        }
        else
        {
            Assert.DoesNotContain(projected,
                item => item.Kind == HarnessMessageKind.RuntimeInstruction);
            Assert.Equal("ledger\n\nruntime status\n\ncurrent request", projected[^1].Content);
        }
    }
}
