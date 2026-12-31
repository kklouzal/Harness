internal enum VideoSize { Small, Medium, Large }
internal enum VideoQuality { Fast, Best }

/// <summary>A short video that begins with a picture and has its shape. What is null is left to the server's own default.</summary>
internal sealed record ProviderVideoRequest(string Prompt, string? Sound, SourceImage Start, SourceImage? End, double? Seconds,
    VideoSize Size, VideoQuality Quality, string? Model);

/// <summary>What the server is making, as it accepted it. <see cref="Id"/> is the server's; it forgets it when it restarts.</summary>
internal sealed record ProviderVideoJob(string Id, string Model, string Mode, int Width, int Height, double Seconds, int Fps, long Seed);

/// <param name="Steps">0 while the phase has none to count.</param>
internal sealed record ProviderVideoProgress(string Phase, int Step, int Steps);

/// <summary>
/// A picture provider that can also make videos (docs/media.md#video-generation). It is no capability flag of the plugin: whether
/// a server has the routes only the server knows, and one without them stays a full picture provider.
/// </summary>
internal interface IProviderVideoGenerationCapability
{
    Task<ProviderVideoJob> StartVideoAsync(ProviderConfig provider, ProviderVideoRequest request, CancellationToken cancellationToken);

    /// <summary>Returns when the video is made. Leaving in any other way than by the job's own end cancels it on the server.</summary>
    Task FollowVideoAsync(ProviderConfig provider, ProviderVideoJob job, Action<ProviderVideoProgress>? progress, CancellationToken cancellationToken);

    /// <summary>The finished file. <paramref name="hold"/> is given its size before any of it is kept in memory.</summary>
    Task<byte[]> ReadVideoAsync(ProviderConfig provider, ProviderVideoJob job, Func<long, Task> hold, CancellationToken cancellationToken);
}

internal static class ProviderVideoContract
{
    internal const int MaxPromptCharacters = 4_000;
    internal const int MaxSoundCharacters = 1_000;
    internal const int MaxModelCharacters = 100;
    // The most a model may ask for; the server's own model says what it can do.
    internal const int MaxSeconds = 60;
    /// <summary>Longest time for one video with its wait behind others. What normally ends a call is a server that stands still.</summary>
    internal static readonly TimeSpan MaxDuration = TimeSpan.FromHours(6);

    internal const string Nothing = "No video was made.";
}

/// <summary>Videos by the owner's image-generation default: the same provider as the pictures, without a setting of its own.</summary>
internal sealed class ProviderVideoGenerationService(IProviderRegistryReader registry, ProviderAdapterCatalog adapters)
{
    /// <summary>One accepted video with the server that makes it, whatever the default becomes meanwhile.</summary>
    internal sealed record Run(IProviderVideoGenerationCapability Capability, ProviderConfig Provider, ProviderVideoJob Job)
    {
        internal Task FollowAsync(Action<ProviderVideoProgress>? progress, CancellationToken token) => Capability.FollowVideoAsync(Provider, Job, progress, token);
        internal Task<byte[]> ReadAsync(Func<long, Task> hold, CancellationToken token) => Capability.ReadVideoAsync(Provider, Job, hold, token);
    }

    internal async Task<Run> StartAsync(Guid ownerUserId, ProviderVideoRequest request, CancellationToken cancellationToken)
    {
        var provider = await registry.GetDefaultImageGenerationAsync(ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled)
            throw new ProviderUnavailableException($"{ProviderVideoContract.Nothing} Videos come from the image-generation default, and none is enabled. An Administrator sets one in Settings → Providers; tell the user.");
        if (!adapters.TryResolveCapability<IProviderVideoGenerationCapability>(provider.Type, out var capability))
            throw new ProviderUnavailableException($"{ProviderVideoContract.Nothing} The image-generation default cannot make videos; tell the user.");
        return new(capability!, provider, await capability!.StartVideoAsync(provider, request, cancellationToken));
    }
}
