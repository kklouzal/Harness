namespace Harness.Server.Tests;

using Xunit;

public sealed class ProviderCapabilityTests
{
    [Fact]
    public void BuiltInDescriptorsExpressWorkflowEligibilityWithoutTransportChecks()
    {
        Assert.True(ProviderPluginDescriptors.LlamaCpp.Supports(ProviderPurpose.Chat));
        Assert.True(ProviderPluginDescriptors.LlamaCpp.Supports(ProviderPurpose.Compaction));
        Assert.True(ProviderPluginDescriptors.LlamaCpp.Supports(ProviderPurpose.Embedding));

        Assert.True(ProviderPluginDescriptors.Codex.Supports(ProviderPurpose.Chat));
        Assert.False(ProviderPluginDescriptors.Codex.Supports(ProviderPurpose.Compaction));
        Assert.False(ProviderPluginDescriptors.Codex.Supports(ProviderPurpose.Embedding));
        Assert.True(ProviderPluginDescriptors.Codex.Supports(
            ProviderCapabilities.NativeContinuation));
        Assert.True(ProviderPluginDescriptors.Codex.Supports(
            ProviderCapabilities.InlineToolExecution));
        Assert.False(ProviderPluginDescriptors.Codex.Supports(
            ProviderCapabilities.DeferredToolExecution));
        Assert.False(ProviderPluginDescriptors.Codex.Supports(
            ProviderCapabilities.RequiredToolChoice));
        Assert.True(ProviderPluginDescriptors.Codex.Supports(
            ProviderCapabilities.InteractiveAuthentication));
        Assert.True(ProviderPluginDescriptors.LlamaCpp.Supports(
            ProviderCapabilities.DeferredToolExecution));
        Assert.False(ProviderPluginDescriptors.LlamaCpp.Supports(
            ProviderCapabilities.InlineToolExecution));

        var incompleteChat = new ProviderPluginDescriptor(
            "incomplete-chat", "Incomplete chat", ProviderCapabilities.Chat,
            RequiresBaseUrl: false, SupportsEmbeddingDimensions: false);
        Assert.False(incompleteChat.Supports(ProviderPurpose.Chat));
        var textOnly = incompleteChat with
        {
            Capabilities = ProviderCapabilities.TextCompletion
        };
        Assert.True(textOnly.Supports(ProviderPurpose.MemoryCurator));
        Assert.False(textOnly.Supports(ProviderPurpose.Compaction));

        var inlineWithoutContinuation = incompleteChat with
        {
            Type = "inline-chat",
            DisplayName = "Inline chat",
            Capabilities = ProviderCapabilities.Chat | ProviderCapabilities.Tools |
                ProviderCapabilities.InlineToolExecution
        };
        Assert.True(inlineWithoutContinuation.Supports(ProviderPurpose.Chat));
    }

    [Fact]
    public void ProviderValidationUsesTheInstalledPluginDescriptor()
    {
        var descriptor = new ProviderPluginDescriptor(
            "custom-native",
            "Custom Native",
            ProviderCapabilities.Chat,
            RequiresBaseUrl: false,
            SupportsEmbeddingDimensions: false);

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
    public void PluginCatalogAllowsNonChatPluginsAndRejectsDescriptorImplementationDrift()
    {
        var metadataOnly = new DescriptorOnlyPlugin(new ProviderPluginDescriptor(
            "metadata-only", "Metadata only", ProviderCapabilities.None,
            RequiresBaseUrl: false, SupportsEmbeddingDimensions: false));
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
    public void DescriptorCatalogRejectsIncoherentCapabilityFlags()
    {
        var descriptor = new ProviderPluginDescriptor(
            "invalid-required", "Invalid required",
            ProviderCapabilities.Chat | ProviderCapabilities.RequiredToolChoice,
            RequiresBaseUrl: false, SupportsEmbeddingDimensions: false);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([descriptor]));
        Assert.Contains("requires Tools", error.Message, StringComparison.Ordinal);

        var missingExecutionMode = descriptor with
        {
            Type = "missing-tool-mode",
            DisplayName = "Missing tool mode",
            Capabilities = ProviderCapabilities.Chat | ProviderCapabilities.Tools
        };
        Assert.Contains("exactly one tool execution mode", Assert.Throws<InvalidOperationException>(() =>
            new ProviderPluginDescriptorCatalog([missingExecutionMode])).Message,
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
            new ProviderPluginDescriptorCatalog([conflictingExecutionModes])).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeAndPublishedPluginCatalogsMustMatchExactly()
    {
        var plugin = new DescriptorOnlyPlugin(new ProviderPluginDescriptor(
            "runtime-only", "Runtime only", ProviderCapabilities.None,
            RequiresBaseUrl: false, SupportsEmbeddingDimensions: false));
        var published = new ProviderPluginDescriptorCatalog([
            plugin.Descriptor with { Type = "published-only", DisplayName = "Published only" }
        ]);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ProviderAdapterCatalog([plugin], published));
        Assert.Contains("do not match", error.Message, StringComparison.Ordinal);
    }

    private sealed record DescriptorOnlyPlugin(ProviderPluginDescriptor Descriptor) : IProviderPlugin;
}
