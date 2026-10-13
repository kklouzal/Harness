using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerTests
{
    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.TensorFold)]
    public void BootstrapConfigurationAcceptsInstalledHttpGoalProviders(string type)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["GoalLedger:ProviderType"] = type,
                ["GoalLedger:BaseUrl"] = "http://192.168.1.50:8888/v1",
                ["GoalLedger:Model"] = " model ",
                ["GoalLedger:RequestTimeoutSeconds"] = "120"
            }).Build();

        var settings = GoalLedgerProviderBootstrapSettings.TryFromConfiguration(configuration);

        Assert.NotNull(settings);
        Assert.Equal(type, settings.ProviderType);
        Assert.Equal("http://192.168.1.50:8888/v1/", settings.BaseUrl.AbsoluteUri);
        Assert.Equal("model", settings.Model);
        Assert.Equal(TimeSpan.FromSeconds(120), settings.RequestTimeout);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("900", 900)]
    [InlineData("0", null)]
    [InlineData("901", null)]
    public void BootstrapConfigurationBoundsTheRequestTimeout(string value, int? expectedSeconds)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["GoalLedger:BaseUrl"] = "http://192.168.1.50:8888/v1",
                ["GoalLedger:Model"] = "model",
                ["GoalLedger:RequestTimeoutSeconds"] = value
            }).Build();

        if (expectedSeconds is int seconds)
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds),
                GoalLedgerProviderBootstrapSettings.TryFromConfiguration(configuration)!.RequestTimeout);
            return;
        }
        var error = Assert.Throws<InvalidOperationException>(() =>
            GoalLedgerProviderBootstrapSettings.TryFromConfiguration(configuration));
        Assert.Equal("Configuration 'GoalLedger:RequestTimeoutSeconds' must be an integer from 1 to 900.", error.Message);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("TensorFold")]
    [InlineData(ProviderTypes.Codex)]
    public void BootstrapConfigurationRejectsUnsupportedGoalProviderTypes(string type)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["GoalLedger:ProviderType"] = type,
                ["GoalLedger:BaseUrl"] = "http://192.168.1.50:8888/v1",
                ["GoalLedger:Model"] = "model",
                ["GoalLedger:RequestTimeoutSeconds"] = "120"
            }).Build();

        var error = Assert.Throws<InvalidOperationException>(() =>
            GoalLedgerProviderBootstrapSettings.TryFromConfiguration(configuration));

        Assert.Contains("GoalLedger:ProviderType", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("g1", null, "requested_references_already_supplied")]
    [InlineData("d2", null, "requested_references_already_supplied")]
    [InlineData("00000000-0000-0000-0000-000000000001", null, "requested_references_already_supplied")]
    [InlineData("g99", null, "requested_references_unavailable_at_frontier")]
    [InlineData("sensitive-invalid-reference", null, "requested_references_unavailable_at_frontier")]
    [InlineData(null, "sensitive query", "query_returned_no_additional_context")]
    [InlineData("g1", "sensitive query", "query_returned_no_additional_context")]
    [InlineData(null, null, "no_references_or_query")]
    public void UnavailableContextDiagnosticsUseOnlyKnownFactsAndNeverEchoRequestContent(
        string? reference, string? query, string expectedReason)
    {
        var source = new GoalLedgerObservationSource(Guid.NewGuid(), 0, Guid.NewGuid(), default, null,
            [new(Guid.Parse("00000000-0000-0000-0000-000000000001"), "user", "private evidence", default)], false)
        {
            PersistentState = new(0, 3, null, "", [new(Guid.NewGuid(), 1, null, "private goal", "active", 0,
                [new(Guid.NewGuid(), 2, "constraint", "private detail", null, false, 0)], [])])
        };
        Assert.Equal($"Goal context request returned no additional available information: {expectedReason}.",
            GoalLedgerStore.NoAdditionalContextReason(source,
                new PersistentGoalContextRequestException(reference is null ? [] : [reference], query)));
    }

    [Fact]
    public async Task BackgroundStorageOutageRemainsRetryableInsteadOfHoldingTheEvidenceGeneration()
    {
        var failure = new NpgsqlException("Storage connection interrupted.", new IOException("Disconnected."));
        Assert.True(failure.IsTransient);
        var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Shadow, new HashSet<Guid>(), new HashSet<Guid>()),
            null!, new FailingGoalRegistry(failure), null!, null!, NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(4096));
        Assert.Same(failure, await Assert.ThrowsAsync<NpgsqlException>(() => observer.ObserveScopeAsync(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken)));
        // A nonblocking foreground refresh retains its existing error policy.
        Assert.Null(await observer.ObserveAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), false,
            TestContext.Current.CancellationToken, failClosed: false));
    }

    private sealed class FailingGoalRegistry(Exception failure) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetDefaultGoalLedgerAsync(Guid owner, CancellationToken token) => Task.FromException<ProviderConfig?>(failure);
        public Task<ProviderConfig?> GetAsync(Guid owner, Guid provider, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid owner, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid owner, CancellationToken token) => throw new NotSupportedException();
    }

    [Fact]
    public void EvidenceSignalsAreConversationScopedAndOldRunCannotRemoveSuccessor()
    {
        var observer = new GoalLedgerObserver(
            new(GoalLedgerRolloutMode.Disabled, new HashSet<Guid>(), new HashSet<Guid>()),
            null!, null!, null!, null!, null!, null!);
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var first = 0;
        var successor = 0;
        var invalidated = false;
        using var old = observer.Listen(owner, conversation, _ => first++);
        observer.NotifyEvidence(Guid.NewGuid(), conversation);
        observer.NotifyEvidence(owner, Guid.NewGuid());
        Assert.Equal(0, first);
        observer.NotifyEvidence(owner, conversation);
        Assert.Equal(1, first);
        using var current = observer.Listen(owner, conversation, changed =>
        {
            successor++;
            invalidated = changed;
        });
        old.Dispose();
        observer.NotifyEvidence(owner, conversation, invalidatesProjection: true);
        Assert.Equal(1, successor);
        Assert.True(invalidated);
        current.Dispose();
        observer.NotifyEvidence(owner, conversation);
        Assert.Equal(1, successor);
    }

    [Theory]
    [InlineData(8192, 1000, 4096, 3096)]
    [InlineData(8192, 1000, 1, 7191)]
    [InlineData(131072, 1000, 4096, 16384)]
    [InlineData(8192, 4096, 4096, 0)]
    [InlineData(8192, 8000, 4096, 0)]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue, 0)]
    public void ObserverHeadroomMatchesMainAdmissionWithoutArithmeticOverflow(
        int context, int prompt, int headroom, int expected) =>
        Assert.Equal(expected, GoalLedgerObserver.CompletionAllowance(context, prompt, headroom));

    [Theory]
    [InlineData(32768, 8000, 4096, 1024, 17408)]
    [InlineData(10000, 8000, 1000, 1024, 1000)]
    public void ObserverCompletionAllowanceIncludesThinkingInsideTheProviderOutputLimit(
        int context, int prompt, int headroom, int thinking, int expected) =>
        Assert.Equal(expected,
            GoalLedgerObserver.CompletionAllowance(context, prompt, headroom, thinking));

    [Fact]
    public void CompactLedgerCanRetainMoreThanEightDistinctUnresolvedGoals()
    {
        var ledger = new GoalLedger("Finish the first task, then resume deferred work",
            Enumerable.Range(1, 32).Select(n => new GoalLedgerGoal($"Task {n}",
                n == 1 ? "active" : "paused", [])).ToArray());
        Assert.Equal(32, GoalLedgerContract.Parse(GoalLedgerContract.Serialize(ledger)).Goals.Count);
        Assert.Throws<ProviderProtocolException>(() => GoalLedgerContract.Parse(
            "{\"capacityExceeded\":true}"));
        Assert.Contains("Omitted goals and details remain unchanged", GoalLedgerObserver.SystemPrompt,
            StringComparison.Ordinal);
        Assert.Contains("Tool success establishes only the operation actually checked", GoalLedgerObserver.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void LedgerFieldBoundsCountUnicodeScalarsRatherThanUtf16Units()
    {
        var focus = string.Concat(Enumerable.Repeat("\U0001F680", 251));
        var ledger = new GoalLedger(focus, [new("Continue work", "active", [])]);
        Assert.Equal(focus, GoalLedgerContract.Parse(GoalLedgerContract.Serialize(ledger)).Focus);
        Assert.Throws<ProviderProtocolException>(() => GoalLedgerContract.Serialize(
            ledger with { Focus = new string('a', 501) }));
    }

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
        Assert.Contains("[Harness goal ledger]", rendered, StringComparison.Ordinal);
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
    public void ObserverPromptCarriesBoundedStateAndCanonicalEvents()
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
                Assert.Contains("persistent user-authorized goals", system.Content,
                    StringComparison.Ordinal);
                Assert.Contains("Omitted goals and details remain unchanged", system.Content,
                    StringComparison.Ordinal);
                Assert.Contains("Tool success establishes only the operation actually checked", system.Content,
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
    public void StatusFrameProjectionDoesNotMutateDurableInput(bool systemRole)
    {
        var input = Guid.NewGuid();
        IReadOnlyList<HarnessMessage> durable =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current request").WithSource(input)
        ];

        Assert.True(RuntimeStatusFrames.TryProject(
            durable, "ledger\n\nruntime status", systemRole, input, out var projected));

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
