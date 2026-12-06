internal sealed class ProviderSpeechService(
    IProviderRegistryReader providerRegistry,
    ProviderAdapterCatalog providerAdapters)
{
    internal async Task<ProviderSpeechToTextResult> TranscribeAsync(
        Guid ownerUserId,
        ProviderSpeechToTextRequest request,
        CancellationToken cancellationToken)
    {
        if (ownerUserId == Guid.Empty)
            throw new ArgumentException("Owner user ID is required.", nameof(ownerUserId));
        ProviderSpeechContract.Validate(request);
        var provider = await providerRegistry.GetDefaultSpeechToTextAsync(
            ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled
            || !providerAdapters.TryResolveCapability<IProviderSpeechToTextCapability>(
                provider.Type, out var capability))
            throw new ProviderUnavailableException(
                $"No enabled speech-to-text default provider is configured. An Administrator can set one in {GenerationProviderFailures.Settings}.");

        return ProviderSpeechContract.Validate(await capability!.TranscribeAsync(
            provider, request, cancellationToken));
    }

    internal async Task<ProviderSpeechAudio> SynthesizeAsync(
        Guid ownerUserId,
        ProviderTextToSpeechRequest request,
        Stream destination,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ProviderZonosExpression?>>? selectExpression = null)
    {
        if (ownerUserId == Guid.Empty)
            throw new ArgumentException("Owner user ID is required.", nameof(ownerUserId));
        ProviderSpeechContract.Validate(request);
        if (destination is null || !destination.CanWrite)
            throw new ArgumentException(
                "Text-to-speech destination must be writable.", nameof(destination));
        var provider = await providerRegistry.GetDefaultTextToSpeechAsync(
            ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled
            || !providerAdapters.TryResolveCapability<IProviderTextToSpeechCapability>(
                provider.Type, out var capability))
            throw new ProviderUnavailableException(
                $"No enabled text-to-speech default provider is configured; no speech was synthesized. An Administrator can set one in {GenerationProviderFailures.Settings}.");

        if (selectExpression is not null && provider.Type == ProviderTypes.OpenAiTextToSpeech
            && OpenAiSpeechProviderConfiguration.ZonosExpressionEnabled(provider))
            request = request with { Expression = await selectExpression(cancellationToken) };

        return ProviderSpeechContract.Validate(await capability!.SynthesizeAsync(
            provider, request, destination, cancellationToken));
    }
}
