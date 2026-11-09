namespace Harness.Server.Tests;

using Xunit;

public sealed class ProviderCapabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedProbeFailurePolicyPreservesExpectedFailuresAndCancellation(bool cancelled)
    {
        using var source = new CancellationTokenSource();
        if (cancelled) source.Cancel();
        Exception[] expected = [new ProviderUnavailableException("unavailable"),
            new ProviderContextUnavailableException("context"),
            new ProviderPromptMeasurementTooLargeException("size"),
            new ProviderProtocolException("protocol"),
            new UnsupportedProviderCapabilityException("plugin", "metrics"),
            new UnsupportedProviderTypeException("plugin")];
        foreach (var error in expected)
            Assert.True(ProviderCapabilityFailures.IsExpected(error, source.Token));
        Assert.Equal(!cancelled, ProviderCapabilityFailures.IsExpected(new OperationCanceledException(), source.Token));
        Assert.Equal(!cancelled, ProviderCapabilityFailures.IsExpected(new TaskCanceledException(), source.Token));
        Exception[] unexpected = [new InvalidOperationException("bug"), new ArgumentException("invalid argument"),
            new TimeoutException("not translated"), new IOException("not translated"), new Exception("unknown")];
        foreach (var error in unexpected)
            Assert.False(ProviderCapabilityFailures.IsExpected(error, source.Token));
    }

    [Fact]
    public void ImageGenerationIsAnIndependentKnownPurpose()
    {
        var descriptor = new ProviderPluginDescriptor(
            ProviderTypes.Automatic1111, "AUTOMATIC1111", ProviderCapabilities.ImageGeneration, []);
        Assert.True(descriptor.TypeSupports(ProviderPurpose.ImageGeneration));
        Assert.False(descriptor.TypeSupports(ProviderPurpose.Chat));
        Assert.False(descriptor.TypeSupports(ProviderPurpose.TextToSpeech));
        Assert.Contains("imageGeneration", descriptor.CapabilityNames);
        Assert.Equal(["imageGeneration"], descriptor.SupportedPurposes);
        Assert.Equal(ProviderCapabilities.ImageGeneration,
            ProviderPluginDescriptor.KnownCapabilities & ProviderCapabilities.ImageGeneration);
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ProviderAdapterCatalog([new DescriptorOnlyPlugin(descriptor)]));
        Assert.Contains("advertised=True but implemented=False", error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UseForNarrowsAProvidersPurposesToItsFamily_OnlyOnTypesServingBoth()
    {
        ProviderPurpose[] conversation = [ProviderPurpose.Chat, ProviderPurpose.Compaction, ProviderPurpose.MemoryCurator,
            ProviderPurpose.GoalLedger, ProviderPurpose.SkillLearning];
        foreach (var descriptor in new[] { LlamaCppProviderAdapter.PluginDescriptor, VllmProviderAdapter.PluginDescriptor })
        {
            Assert.True(descriptor.OffersUseFor);
            Assert.Single(descriptor.ConfigurationFields, field => field.Projection == ProviderConfigurationProjection.UseFor);
            foreach (var purpose in conversation)
            {
                Assert.True(descriptor.Supports(purpose, ProviderUseFor.Conversations));
                Assert.True(descriptor.Supports(purpose, ProviderUseFor.Both));
                Assert.False(descriptor.Supports(purpose, ProviderUseFor.Embeddings));
            }
            Assert.True(descriptor.Supports(ProviderPurpose.Embedding, ProviderUseFor.Embeddings));
            Assert.True(descriptor.Supports(ProviderPurpose.Embedding, ProviderUseFor.Both));
            Assert.False(descriptor.Supports(ProviderPurpose.Embedding, ProviderUseFor.Conversations));
            Assert.False(descriptor.Supports(ProviderPurpose.SpeechToText, ProviderUseFor.Both));
            // No family but Reranking includes reranking, and Reranking includes nothing else.
            foreach (var useFor in new[] { ProviderUseFor.Conversations, ProviderUseFor.Embeddings, ProviderUseFor.Both })
                Assert.False(descriptor.Supports(ProviderPurpose.Reranking, useFor));
            Assert.All(Enum.GetValues<ProviderPurpose>().Where(purpose => purpose != ProviderPurpose.Reranking),
                purpose => Assert.False(descriptor.Supports(purpose, ProviderUseFor.Reranking)));
            // The type's own purposes are unchanged.
            Assert.Contains("embedding", descriptor.SupportedPurposes);
            Assert.Contains("chat", descriptor.SupportedPurposes);
        }
        foreach (var descriptor in new[] { TensorFoldProviderAdapter.PluginDescriptor, CodexProviderAdapter.PluginDescriptor,
                     OpenAiSpeechToTextProviderAdapter.PluginDescriptor, Automatic1111ProviderAdapter.PluginDescriptor })
        {
            Assert.False(descriptor.OffersUseFor);
            Assert.DoesNotContain(descriptor.ConfigurationFields, field => field.Projection == ProviderConfigurationProjection.UseFor);
        }
        Assert.Equal(["conversations", "embeddings", "both"], ProviderUsage.Field.Options!.Select(option => option.Value));
        Assert.Equal(["Conversations", "Embeddings", "Both"], ProviderUsage.Field.Options!.Select(option => option.Label));
        // Reranking is a choice exactly where the type reranks.
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.Supports(ProviderPurpose.Reranking, ProviderUseFor.Reranking));
        Assert.False(VllmProviderAdapter.PluginDescriptor.Supports(ProviderPurpose.Reranking, ProviderUseFor.Reranking));
        Assert.Same(ProviderUsage.RerankingField, ProviderUsage.FieldFor(LlamaCppProviderAdapter.PluginDescriptor));
        Assert.Same(ProviderUsage.Field, ProviderUsage.FieldFor(VllmProviderAdapter.PluginDescriptor));
        Assert.Equal(["conversations", "embeddings", "both", "reranking"], ProviderUsage.RerankingField.Options!.Select(option => option.Value));

        // The descriptor contract: the setting exactly where both families are served, and well-formed choices.
        var llama = LlamaCppProviderAdapter.PluginDescriptor;
        Assert.Throws<InvalidOperationException>(() => ProviderConfiguration.ValidateDescriptor(llama with
        {
            ConfigurationFields = [.. llama.ConfigurationFields.Where(field => field.Projection != ProviderConfigurationProjection.UseFor)]
        }));
        Assert.Throws<InvalidOperationException>(() => ProviderConfiguration.ValidateDescriptor(TensorFoldProviderAdapter.PluginDescriptor with
        {
            ConfigurationFields = [.. TensorFoldProviderAdapter.PluginDescriptor.ConfigurationFields, ProviderUsage.Field]
        }));
        foreach (var broken in new[]
        {
            ProviderUsage.Field with { Options = null },
            ProviderUsage.Field with { Options = [new("conversations", "Conversations"), new("both", "Both")] },
            ProviderUsage.Field with { Key = "usage" },
            ProviderUsage.Field with { Type = ProviderConfigurationFieldType.String, Options = null },
            // A reranking type must offer Reranking.
            ProviderUsage.Field,
        })
            Assert.Throws<InvalidOperationException>(() => ProviderConfiguration.ValidateDescriptor(llama with
            {
                ConfigurationFields = [.. llama.ConfigurationFields.Select(field => field.Projection == ProviderConfigurationProjection.UseFor ? broken : field)]
            }));
        Assert.Throws<InvalidOperationException>(() => ProviderConfiguration.ValidateDescriptor(llama with
        {
            ConfigurationFields = [.. llama.ConfigurationFields, new("flavour", "Flavour", ProviderConfigurationFieldType.String,
                Options: [new("a", "A")])]
        }));
        ProviderConfiguration.ValidateDescriptor(llama);
        // A type that does not rerank must not offer Reranking.
        var vllm = VllmProviderAdapter.PluginDescriptor;
        Assert.Throws<InvalidOperationException>(() => ProviderConfiguration.ValidateDescriptor(vllm with
        {
            ConfigurationFields = [.. vllm.ConfigurationFields.Select(field => field.Projection == ProviderConfigurationProjection.UseFor ? ProviderUsage.RerankingField : field)]
        }));
        ProviderConfiguration.ValidateDescriptor(vllm);
    }

    [Fact]
    public void BuiltInDescriptorsExpressWorkflowEligibilityWithoutTransportChecks()
    {
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.Chat));
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.Compaction));
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.Embedding));
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.GoalLedger));
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.SkillLearning));

        Assert.True(CodexProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.Chat));
        Assert.False(CodexProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.Compaction));
        Assert.False(CodexProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.Embedding));
        Assert.False(CodexProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.GoalLedger));
        Assert.False(CodexProviderAdapter.PluginDescriptor.TypeSupports(ProviderPurpose.SkillLearning));
        Assert.True(CodexProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.NativeContinuation));
        Assert.True(CodexProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.InlineToolExecution));
        Assert.False(CodexProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.DeferredToolExecution));
        Assert.False(CodexProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.RequiredToolChoice));
        Assert.True(CodexProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.InteractiveAuthentication));
        Assert.True(CodexProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.PromptCaching));
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.PromptCaching));
        Assert.True(VllmProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.PromptCaching));
        Assert.True(VllmProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.ReasoningEffortSelection));
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.ReasoningEffortSelection));
        Assert.True(LlamaCppProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.DeferredToolExecution));
        Assert.False(LlamaCppProviderAdapter.PluginDescriptor.Supports(
            ProviderCapabilities.InlineToolExecution));

        var incompleteChat = new ProviderPluginDescriptor(
            "incomplete-chat", "Incomplete chat", ProviderCapabilities.Chat,
            []);
        Assert.False(incompleteChat.TypeSupports(ProviderPurpose.Chat));
        var textOnly = incompleteChat with
        {
            Capabilities = ProviderCapabilities.TextCompletion
        };
        Assert.False(textOnly.TypeSupports(ProviderPurpose.MemoryCurator));
        Assert.False(textOnly.TypeSupports(ProviderPurpose.Compaction));
        Assert.False(textOnly.TypeSupports(ProviderPurpose.GoalLedger));
        Assert.False(textOnly.TypeSupports(ProviderPurpose.SkillLearning));

        var speech = new ProviderPluginDescriptor(
            "speech", "Speech",
            ProviderCapabilities.SpeechToText | ProviderCapabilities.TextToSpeech,
            []);
        Assert.True(speech.TypeSupports(ProviderPurpose.SpeechToText));
        Assert.True(speech.TypeSupports(ProviderPurpose.TextToSpeech));
        Assert.False(speech.TypeSupports(ProviderPurpose.Chat));
        Assert.Contains("speechToText", speech.CapabilityNames);
        Assert.Contains("textToSpeech", speech.SupportedPurposes);

        var inlineWithoutContinuation = incompleteChat with
        {
            Type = "inline-chat",
            DisplayName = "Inline chat",
            Capabilities = ProviderCapabilities.Chat | ProviderCapabilities.Tools |
                ProviderCapabilities.InlineToolExecution | ProviderCapabilities.ModelCatalog
        };
        Assert.False(inlineWithoutContinuation.TypeSupports(ProviderPurpose.Chat));
        Assert.True((inlineWithoutContinuation with
        {
            Capabilities = inlineWithoutContinuation.Capabilities |
                ProviderCapabilities.PromptMetrics
        }).TypeSupports(ProviderPurpose.Chat));
    }

    [Fact]
    public void GoalPurposeRequiresPrivateFunctionSubmissionRatherThanJsonOutputAlone()
    {
        var descriptor = new ProviderPluginDescriptor("structured", "Structured",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion |
            ProviderCapabilities.StructuredOutput, []);
        Assert.False(descriptor.TypeSupports(ProviderPurpose.GoalLedger));
        descriptor = descriptor with { Capabilities = descriptor.Capabilities | ProviderCapabilities.FunctionSubmission };
        Assert.True(descriptor.TypeSupports(ProviderPurpose.GoalLedger));
        Assert.Contains("functionSubmission", descriptor.CapabilityNames);
        Assert.Equal(ProviderCapabilities.FunctionSubmission,
            ProviderPluginDescriptor.KnownCapabilities & ProviderCapabilities.FunctionSubmission);
    }

    [Fact]
    public void ProviderValidationUsesTheInstalledPluginDescriptor()
    {
        var descriptor = new ProviderPluginDescriptor(
            "custom-native",
            "Custom Native",
            ProviderCapabilities.Chat,
            []);

        Assert.True(ProviderConfig.TryNormalize(
            "Custom", "custom-native", null, "model", 30, true, 0, null,
            descriptor, out var input, out var error));
        Assert.Null(error);
        Assert.Equal("custom-native", input!.Type);
        Assert.Null(input.BaseUrl);

        Assert.False(ProviderConfig.TryNormalize(
            "Custom", "custom-native", "https://provider.invalid", "model", 30,
            true, 0, null, descriptor, out _, out error));
        Assert.NotNull(error);
    }

    [Fact]
    public void CoreAdmissionOwnsHeadroomPolicy()
    {
        Assert.Equal(700, RunWorker.CalculateCompletionAdmission(1_000, 200, 100));
        var error = Assert.Throws<InvalidOperationException>(() =>
            RunWorker.CalculateCompletionAdmission(1_000, 900, 100));
        Assert.Contains("reserved as headroom", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CoreNormalizesAndSnapshotsProviderNeutralModelCatalogs()
    {
        var modalities = new[] { "text" };
        var normalized = ProviderModelCatalogContract.Normalize([
            new ProviderModel(
                "model-a",
                Description: "A model",
                InputModalities: modalities,
                SupportedReasoningEfforts: ["low", "high"],
                DefaultReasoningEffort: "high",
                IsDefault: true)
        ]);

        modalities[0] = "changed";
        Assert.Equal(["text"], normalized[0].InputModalities);
        Assert.Throws<ProviderModelCatalogException>(() =>
            ProviderModelCatalogContract.Normalize([
                new ProviderModel("duplicate", IsDefault: true),
                new ProviderModel("duplicate", IsDefault: false)
            ]));
        Assert.Throws<ProviderModelCatalogException>(() =>
            ProviderModelCatalogContract.Normalize([
                new ProviderModel("model-a", IsDefault: true),
                new ProviderModel("model-b", IsDefault: true)
            ]));
        Assert.Throws<ProviderModelCatalogException>(() =>
            ProviderModelCatalogContract.Normalize([
                new ProviderModel(
                    "model-a",
                    SupportedReasoningEfforts: ["low"],
                    DefaultReasoningEffort: "high")
            ]));
    }

    [Fact]
    public void CoreRejectsInvalidProviderResultContracts()
    {
        Assert.False(new ProviderProtocolException("invalid")
            is IHarnessProviderStreamFailure);
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.Validate(
            new ProviderHealthStatus((ProviderHealthState)999)));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.Validate(
            new ProviderMetadata(
                new ProviderContextCapability(ProviderContextState.Available, null),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null))));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.Validate(
            new ProviderAuthenticationStatus(
                true, new string('a', ProviderResultContract.MaxPresentationFieldLength + 1))));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.Validate(
            new ProviderAuthenticationChallenge(
                "login", "http://provider.invalid/login", "code",
                DateTimeOffset.UtcNow.AddMinutes(1)), DateTimeOffset.UtcNow));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.Validate(
            new ProviderAuthenticationCompletion(
                (ProviderAuthenticationCompletionState)999, DateTimeOffset.UtcNow)));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.Validate(
            new ProviderAuthenticationCompletion(
                ProviderAuthenticationCompletionState.Pending, default)));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidatePromptTokenCount(-1));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidateContinuationScope(" "));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidateEmbeddingDimensions(0));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidateEmbedding([1, float.NaN], 2));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidateTextCompletion(
                new HarnessTextCompletion(
                    "answer", HarnessFinishReason.Completed,
                    new HarnessTextUsage(2, 2, 5)),
                100));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidateToolCall(
                new HarnessToolCall(" call", "tool", "{}")));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidateToolCallStart(
                new HarnessToolCallStart("call", " tool")));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidateOrderedOutput([
                new HarnessOutputItem(false,
                    new string('a', HarnessProviderLimits.MaxAssistantContentBytes + 1))
            ]));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.ValidatePartialTurn(new HarnessPartialTurn(
                null,
                new string('r', HarnessProviderLimits.MaxReasoningContentBytes + 1))));
        var streamedBytes = 0;
        ProviderResultContract.AccumulateStreamingDelta(
            ref streamedBytes, "é", 3, "assistant output");
        Assert.Equal(2, streamedBytes);
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderResultContract.AccumulateStreamingDelta(
                ref streamedBytes, "é", 3, "assistant output"));
    }

    [Fact]
    public void PluginCatalogAllowsNonChatPluginsAndRejectsDescriptorImplementationDrift()
    {
        var metadataOnly = new DescriptorOnlyPlugin(new ProviderPluginDescriptor(
            "metadata-only", "Metadata only", ProviderCapabilities.None,
            []));
        var catalog = new ProviderAdapterCatalog([metadataOnly]);
        Assert.Same(metadataOnly, catalog.ResolvePlugin("metadata-only"));

        var falseEmbeddingClaim = new DescriptorOnlyPlugin(metadataOnly.Descriptor with
        {
            Type = "false-embedding",
            DisplayName = "False embedding",
            Capabilities = ProviderCapabilities.Embeddings
        });
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ProviderAdapterCatalog([falseEmbeddingClaim]));
        Assert.Contains("advertised=True but implemented=False", error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ComposedWorkflowsResolveOnlyTheirIndependentlyAdvertisedPrimitives()
    {
        var plugin = new SeparateCompactionPlugin();
        var catalog = new ProviderAdapterCatalog([plugin]);

        Assert.True(plugin.Descriptor.TypeSupports(ProviderPurpose.Compaction));
        Assert.True(plugin.Descriptor.TypeSupports(ProviderPurpose.MemoryCurator));
        Assert.Same(plugin,
            catalog.ResolveCapability<IProviderPromptMetricsCapability>(plugin.Descriptor.Type));
        Assert.Same(plugin,
            catalog.ResolveCapability<IProviderTextCompletionCapability>(plugin.Descriptor.Type));
    }

    [Fact]
    public void DescriptorCatalogRejectsIncoherentCapabilityFlags()
    {
        var descriptor = new ProviderPluginDescriptor(
            "invalid-required", "Invalid required",
            ProviderCapabilities.Chat | ProviderCapabilities.RequiredToolChoice,
            []);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([new DescriptorOnlyPlugin(descriptor)]));
        Assert.Contains("requires Tools", error.Message, StringComparison.Ordinal);

        var missingExecutionMode = descriptor with
        {
            Type = "missing-tool-mode",
            DisplayName = "Missing tool mode",
            Capabilities = ProviderCapabilities.Chat | ProviderCapabilities.Tools
        };
        Assert.Contains("exactly one tool execution mode", Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([new DescriptorOnlyPlugin(missingExecutionMode)])).Message,
            StringComparison.Ordinal);

        var conflictingExecutionModes = missingExecutionMode with
        {
            Type = "conflicting-tool-mode",
            DisplayName = "Conflicting tool mode",
            Capabilities = missingExecutionMode.Capabilities
                | ProviderCapabilities.DeferredToolExecution
                | ProviderCapabilities.InlineToolExecution
        };
        Assert.Contains("exactly one tool execution mode", Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([new DescriptorOnlyPlugin(conflictingExecutionModes)])).Message,
            StringComparison.Ordinal);

        var nativeDeferred = missingExecutionMode with
        {
            Type = "native-deferred",
            DisplayName = "Native deferred",
            Capabilities = ProviderCapabilities.Chat | ProviderCapabilities.Tools
                | ProviderCapabilities.DeferredToolExecution
                | ProviderCapabilities.NativeContinuation
        };
        Assert.Contains("requires inline tool execution", Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([new DescriptorOnlyPlugin(nativeDeferred)])).Message,
            StringComparison.Ordinal);

        var reasoningWithoutModels = descriptor with
        {
            Type = "reasoning-without-models",
            DisplayName = "Reasoning without models",
            Capabilities = ProviderCapabilities.ReasoningEffortSelection
        };
        Assert.Contains("requires a model catalog", Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([
                new DescriptorOnlyPlugin(reasoningWithoutModels)
            ])).Message, StringComparison.Ordinal);

        var interactiveWithoutStatus = descriptor with
        {
            Type = "interactive-without-status",
            DisplayName = "Interactive without status",
            Capabilities = ProviderCapabilities.InteractiveAuthentication
        };
        Assert.Contains("requires authentication status", Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([
                new DescriptorOnlyPlugin(interactiveWithoutStatus)
            ])).Message, StringComparison.Ordinal);

        var steeringWithoutChat = descriptor with
        {
            Type = "steering-without-chat",
            DisplayName = "Steering without chat",
            Capabilities = ProviderCapabilities.RunSteering
        };
        Assert.Contains("requires Chat", Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([
                new DescriptorOnlyPlugin(steeringWithoutChat)
            ])).Message, StringComparison.Ordinal);

        var invalidProjection = descriptor with
        {
            Type = "invalid-projection",
            DisplayName = "Invalid projection",
            Capabilities = ProviderCapabilities.None,
            ConfigurationFields =
            [
                new("endpoint", "Endpoint", ProviderConfigurationFieldType.Integer,
                    Projection: ProviderConfigurationProjection.BaseUrl)
            ]
        };
        Assert.Contains("incompatible configuration projection",
            Assert.Throws<InvalidOperationException>(() =>
                new ProviderPluginDescriptorCatalog([
                    new DescriptorOnlyPlugin(invalidProjection)
                ])).Message, StringComparison.Ordinal);

        var oversizedUrlBound = descriptor with
        {
            Type = "oversized-url-bound",
            DisplayName = "Oversized URL bound",
            Capabilities = ProviderCapabilities.None,
            ConfigurationFields =
            [
                new("endpoint", "Endpoint", ProviderConfigurationFieldType.HttpUrl,
                    MaximumLength: ProviderConfig.MaxBaseUrlLength + 1)
            ]
        };
        Assert.Contains("invalid URL configuration bounds",
            Assert.Throws<InvalidOperationException>(() =>
                new ProviderPluginDescriptorCatalog([
                    new DescriptorOnlyPlugin(oversizedUrlBound)
                ])).Message, StringComparison.Ordinal);

        var blankHelpText = oversizedUrlBound with
        {
            Type = "blank-help-text",
            DisplayName = "Blank help text",
            ConfigurationFields =
            [
                new("label", "Label", ProviderConfigurationFieldType.String,
                    HelpText: " ")
            ]
        };
        Assert.Contains("invalid configuration presentation metadata",
            Assert.Throws<InvalidOperationException>(() =>
                new ProviderPluginDescriptorCatalog([
                    new DescriptorOnlyPlugin(blankHelpText)
                ])).Message, StringComparison.Ordinal);

        var unsupportedEmbeddingProjection = invalidProjection with
        {
            Type = "unsupported-embedding-projection",
            DisplayName = "Unsupported embedding projection",
            ConfigurationFields =
            [
                new("dimensions", "Dimensions", ProviderConfigurationFieldType.Integer,
                    Projection: ProviderConfigurationProjection.EmbeddingDimensions)
            ]
        };
        Assert.Contains("without Embeddings",
            Assert.Throws<InvalidOperationException>(() =>
                new ProviderPluginDescriptorCatalog([
                    new DescriptorOnlyPlugin(unsupportedEmbeddingProjection)
                ])).Message, StringComparison.Ordinal);

        var unknownCapability = descriptor with
        {
            Type = "unknown-capability",
            DisplayName = "Unknown capability",
            Capabilities = (ProviderCapabilities)(1 << 30)
        };
        Assert.Contains("unknown capability flags",
            Assert.Throws<InvalidOperationException>(() =>
                new ProviderPluginDescriptorCatalog([
                    new DescriptorOnlyPlugin(unknownCapability)
                ])).Message, StringComparison.Ordinal);

        var unknownFieldKind = descriptor with
        {
            Type = "unknown-field-kind",
            DisplayName = "Unknown field kind",
            Capabilities = ProviderCapabilities.None,
            ConfigurationFields =
            [
                new("field", "Field", (ProviderConfigurationFieldType)999)
            ]
        };
        Assert.Contains("unknown configuration field kind",
            Assert.Throws<InvalidOperationException>(() =>
                new ProviderPluginDescriptorCatalog([
                    new DescriptorOnlyPlugin(unknownFieldKind)
                ])).Message, StringComparison.Ordinal);

        var unknownProjection = unknownFieldKind with
        {
            Type = "unknown-projection",
            DisplayName = "Unknown projection",
            ConfigurationFields =
            [
                new("field", "Field", ProviderConfigurationFieldType.String,
                    Projection: (ProviderConfigurationProjection)999)
            ]
        };
        Assert.Contains("unknown configuration field kind",
            Assert.Throws<InvalidOperationException>(() =>
                new ProviderPluginDescriptorCatalog([
                    new DescriptorOnlyPlugin(unknownProjection)
                ])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedPluginCatalogIsDerivedFromRuntimePlugins()
    {
        var mutableFields = new ProviderConfigurationFieldDescriptor[]
        {
            new("label", "Label", ProviderConfigurationFieldType.String,
                MaximumLength: 20)
        };
        var plugin = new DescriptorOnlyPlugin(new ProviderPluginDescriptor(
            "runtime-only", "Runtime only", ProviderCapabilities.None,
            mutableFields));
        var published = new ProviderPluginDescriptorCatalog([plugin]);

        Assert.NotSame(plugin.Descriptor, published.Get("runtime-only"));
        Assert.Equal(plugin.Descriptor.Type, published.Get("runtime-only").Type);
        mutableFields[0] = new(
            "changed", "Changed", ProviderConfigurationFieldType.Boolean);
        Assert.Equal("label", published.Get("runtime-only").ConfigurationFields[0].Key);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<ProviderConfigurationFieldDescriptor>)published
                .Get("runtime-only").ConfigurationFields).Clear());
    }

    [Fact]
    public void AuthenticationReconcilerCatalogRejectsDuplicatesAndTreatsMissingAsOptional()
    {
        var first = new StaticReconciler("custom");
        var plugins = new ProviderPluginDescriptorCatalog([new AuthenticationPlugin(
            new ProviderPluginDescriptor(
                "custom", "Custom",
                ProviderCapabilities.Authentication |
                ProviderCapabilities.InteractiveAuthentication,
                []))]);
        var catalog = new ProviderAuthenticationReconcilerCatalog([first], plugins);

        Assert.Same(Task.CompletedTask,
            catalog.ReconcileAsync("missing", Guid.NewGuid(), CancellationToken.None));
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ProviderAuthenticationReconcilerCatalog([
                first,
                new StaticReconciler("custom")
            ], plugins));
        Assert.Contains("registered more than once", error.Message, StringComparison.Ordinal);

        var unknown = Assert.Throws<UnsupportedProviderTypeException>(() =>
            new ProviderAuthenticationReconcilerCatalog([
                new StaticReconciler("missing")
            ], plugins));
        Assert.Contains("not supported", unknown.Message, StringComparison.Ordinal);
    }

    private sealed record DescriptorOnlyPlugin(ProviderPluginDescriptor Descriptor) : IProviderPlugin;

    private sealed record AuthenticationPlugin(ProviderPluginDescriptor Descriptor) :
        IProviderPlugin,
        IProviderAuthenticationCapability,
        IProviderInteractiveAuthenticationCapability
    {
        public Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
            ProviderAuthenticationActor actor, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(
            ProviderAuthenticationActor actor, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(
            ProviderAuthenticationActor actor, string loginId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(
            ProviderAuthenticationActor actor,
            string loginId,
            TimeSpan wait,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed record StaticReconciler(string ProviderType) : IProviderAuthenticationReconciler
    {
        public Task ReconcileAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SeparateCompactionPlugin :
        IProviderPlugin,
        IProviderPromptMetricsCapability,
        IProviderTextCompletionCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(
            "separate-compaction",
            "Separate compaction",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion,
            []);

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
