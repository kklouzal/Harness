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
        Func<VoiceSynthesisControls, CancellationToken, Task<VoiceSynthesisDecision?>>? selectVoice = null)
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

        if (selectVoice is not null && provider.Type == ProviderTypes.OpenAiTextToSpeech)
        {
            var providerConfiguration = provider.Configuration;
            var allowExpression = OpenAiSpeechProviderConfiguration.ZonosExpressionEnabled(provider, providerConfiguration);
            var allowOutputGain = OpenAiSpeechProviderConfiguration.ZonosOutputGainEnabled(provider, providerConfiguration);
            if (allowExpression || allowOutputGain)
            {
                var controls = (allowExpression ? VoiceSynthesisControls.Expression : VoiceSynthesisControls.None)
                    | (allowOutputGain ? VoiceSynthesisControls.OutputGain : VoiceSynthesisControls.None);
                var decision = await selectVoice(controls, cancellationToken);
                request = request with
                {
                    Expression = allowExpression ? decision?.Expression : request.Expression,
                    OutputGain = allowOutputGain ? decision?.OutputGain : request.OutputGain,
                };
            }
        }

        return ProviderSpeechContract.Validate(await capability!.SynthesizeAsync(
            provider, request, destination, cancellationToken));
    }
}
