using System.Text.Json;

internal sealed partial class OpenAiEmbeddingTransport
{
    private const int MaxTokenResponseBytes = 16 * 1024 * 1024;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object profilesLock = new();
    private readonly Dictionary<string, ContextEntry> profiles = new(StringComparer.Ordinal);
    private sealed class ContextEntry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Users;
        internal int Limit;
        internal long RefreshedAt;
    }

    internal async Task<IReadOnlyList<float[]>> EmbedChunksAsync(ProviderConfig provider, string text,
        Func<string, string> format, int dimensions, CancellationToken cancellationToken)
    {
        var input = format(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ProviderResultContract.ValidateEmbeddingDimensions(dimensions);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(provider.RequestTimeout);
        int? nativeLimit = null;
        var forceMetadata = false;
        if (provider.Type != ProviderTypes.LlamaCpp || !HasCurrentProfile(provider))
        {
            try { return [await EmbedAsync(provider, input, dimensions, operation.Token)]; }
            catch (EmbeddingProviderFailure failure) when (failure.SplitAsText)
            { return await EmbedTextPartsAsync(provider, text, format, dimensions, failure, operation.Token); }
            catch (EmbeddingProviderFailure failure) when (provider.Type == ProviderTypes.LlamaCpp
                && failure.ErrorCode == "context_exceeded")
            { nativeLimit = failure.ContextLimit; forceMetadata = true; }
        }
        return await EmbedTokenChunksAsync(provider, input, dimensions, nativeLimit, operation.Token, forceMetadata);
    }

    internal async Task<IReadOnlyList<IReadOnlyList<float[]>>> EmbedBatchChunksAsync(ProviderConfig provider,
        IReadOnlyList<string> texts, Func<string, string> format, int dimensions, CancellationToken cancellationToken)
    {
        var inputs = texts.Select(format).ToArray();
        if (inputs.Length is < 1 or > 32 || inputs.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Embedding batches require 1 to 32 nonblank inputs.", nameof(texts));
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(provider.RequestTimeout);
        try
        {
            return (await EmbedBatchAsync(provider, inputs, dimensions, operation.Token))
                .Select(vector => (IReadOnlyList<float[]>)new[] { vector }).ToArray();
        }
        catch (EmbeddingProviderFailure failure) when (failure.SplitAsText)
        {
            // Each text once more by itself: the ones that fit stay whole, the others say how long they are.
            var result = new List<IReadOnlyList<float[]>>(texts.Count);
            foreach (var text in texts)
                result.Add(await EmbedChunksAsync(provider, text, format, dimensions, operation.Token));
            return result;
        }
        catch (EmbeddingProviderFailure failure) when (provider.Type == ProviderTypes.LlamaCpp
            && failure.ErrorCode == "context_exceeded")
        {
            await ResolveContextAsync(provider, failure.ContextLimit, operation.Token, force: true);
            var result = new List<IReadOnlyList<float[]>>(inputs.Length);
            foreach (var input in inputs)
                result.Add(await EmbedTokenChunksAsync(provider, input, dimensions, null, operation.Token));
            return result;
        }
    }

    // The plain text is split and every part gets the format, as a text of its own would. Equal lengths are not equal numbers
    // of tokens: one part more than the count asks for leaves room, for the repeated format too, and while a part is still
    // refused the whole text is split into twice as many. No incomplete vectors escape.
    private async Task<IReadOnlyList<float[]>> EmbedTextPartsAsync(ProviderConfig provider, string text,
        Func<string, string> format, int dimensions, EmbeddingProviderFailure refusal, CancellationToken token)
    {
        var count = refusal is { RequestedTokens: long tokens, ContextLimit: int limit }
            ? (int)Math.Min(tokens / limit + 2, HarnessProviderLimits.MaxEmbeddingChunks) : 2;
        while (true)
        {
            try
            {
                var result = new List<float[]>(count);
                foreach (var batch in TextParts(text, count).Select(format).Chunk(BatchSize(dimensions)))
                    result.AddRange(await SendAsync(provider, batch, dimensions, batch.Length, token));
                return result;
            }
            catch (EmbeddingProviderFailure failure) when (failure.SplitAsText)
            {
                // The refusal of the whole text says how long it is; that of a part does not.
                if (count == HarnessProviderLimits.MaxEmbeddingChunks) throw refusal;
                count = Math.Min(count * 2, HarnessProviderLimits.MaxEmbeddingChunks);
            }
        }
    }

    /// <summary>
    /// The whole text in at most <paramref name="count"/> contiguous parts of similar length. A part ends after a line, or
    /// else a word, that ends in its last eighth, and never inside a surrogate pair. Parts of white space alone are left out.
    /// </summary>
    internal static IReadOnlyList<string> TextParts(string text, int count)
    {
        var parts = new List<string>(count);
        for (var (start, left) = (0, count); start < text.Length; left--)
        {
            var end = text.Length;
            if (left > 1 && (text.Length - start) / left is > 0 and var size)
            {
                end = start + size;
                var near = text.AsSpan(end - size / 8, size / 8);
                var last = near.LastIndexOf('\n');
                if (last < 0) last = near.LastIndexOfAny(' ', '\t');
                if (last >= 0) end -= near.Length - last - 1;
                else if (char.IsLowSurrogate(text[end]) && char.IsHighSurrogate(text[end - 1])) end++;
            }
            if (text[start..end] is var part && !string.IsNullOrWhiteSpace(part)) parts.Add(part);
            start = end;
        }
        return parts;
    }

    // As many vectors as one bounded response holds.
    private static int BatchSize(int dimensions) => Math.Clamp((MemoryTools.MaxProviderResponseBytes - 8192) / (dimensions * 24), 1, 32);

    private bool HasCurrentProfile(ProviderConfig provider)
    {
        lock (profilesLock)
            return profiles.TryGetValue(ProfileKey(provider), out var entry)
                && IsCurrent(entry);
    }

    private bool IsCurrent(ContextEntry entry)
    {
        var age = clock.GetElapsedTime(entry.RefreshedAt);
        return entry.Limit > 1 && age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(1);
    }

    private static string ProfileKey(ProviderConfig provider) =>
        Convert.ToHexString(EmbeddingIndexProfile.Fingerprint(provider));

    private async Task<int> ResolveContextAsync(ProviderConfig provider, int? observedLimit, CancellationToken token,
        bool force = false)
    {
        var key = ProfileKey(provider);
        ContextEntry entry;
        lock (profilesLock)
        {
            if (!profiles.TryGetValue(key, out entry!))
            {
                if (profiles.Count >= 128)
                {
                    var oldest = profiles.Where(item => item.Value.Users == 0)
                        .OrderBy(item => item.Value.RefreshedAt).FirstOrDefault();
                    if (oldest.Value is null)
                        throw new ProviderUnavailableException("Embedding context discovery capacity is busy.");
                    profiles.Remove(oldest.Key);
                    oldest.Value.Gate.Dispose();
                }
                entry = new ContextEntry();
                profiles.Add(key, entry);
            }
            entry.Users++;
        }
        var held = false;
        try
        {
            await entry.Gate.WaitAsync(token);
            held = true;
            lock (profilesLock)
                if (!force && observedLimit is null && IsCurrent(entry))
                    return entry.Limit;
            using var metadata = await NativeJsonAsync(provider, "props", null, 262_144, token);
            if (metadata.RootElement.ValueKind != JsonValueKind.Object
                || !metadata.RootElement.TryGetProperty("default_generation_settings", out var settings)
                || settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty("n_ctx", out var context)
                || context.ValueKind != JsonValueKind.Number || !context.TryGetInt32(out var maximum)
                || maximum is <= 1 or > HarnessProviderLimits.MaxEmbeddingInputTokens)
                throw new ProviderProtocolException("Embedding backend has no valid native context capacity.");
            if (observedLimit is > 1) maximum = Math.Min(maximum, observedLimit.Value);
            lock (profilesLock)
            {
                entry.Limit = maximum;
                entry.RefreshedAt = clock.GetTimestamp();
            }
            return maximum;
        }
        finally
        {
            if (held) entry.Gate.Release();
            lock (profilesLock) entry.Users--;
        }
    }

    private async Task<IReadOnlyList<float[]>> EmbedTokenChunksAsync(ProviderConfig provider, string input,
        int dimensions, int? observedLimit, CancellationToken token, bool forceMetadata = false)
    {
        var capacity = await ResolveContextAsync(provider, observedLimit, token, forceMetadata);
        for (var refresh = 0; ; refresh++)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { content = input, add_special = true, parse_special = true });
            if (bytes.Length > HarnessProviderLimits.MaxProviderRequestBytes)
                throw new ArgumentException("Embedding input exceeds the tokenization request bound.", nameof(input));
            using var tokenized = await NativeJsonAsync(provider, "tokenize", bytes, MaxTokenResponseBytes, token);
            if (tokenized.RootElement.ValueKind != JsonValueKind.Object
                || !tokenized.RootElement.TryGetProperty("tokens", out var ids) || ids.ValueKind != JsonValueKind.Array
                || ids.GetArrayLength() is < 1 or > HarnessProviderLimits.MaxEmbeddingInputTokens)
                throw new ProviderProtocolException("Embedding tokenizer returned invalid token IDs.");
            var tokens = new int[ids.GetArrayLength()];
            var offset = 0;
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var value) || value < 0)
                    throw new ProviderProtocolException("Embedding tokenizer returned invalid token IDs.");
                tokens[offset++] = value;
            }
            var windows = TokenWindows(tokens, capacity);
            try
            {
                var result = new List<float[]>(windows.Count);
                var batchSize = BatchSize(dimensions);
                var batch = new List<int[]>();
                var batchTokens = 0;
                foreach (var window in windows)
                {
                    if (batch.Count == batchSize || (batch.Count > 0
                        && 8192L + (batchTokens + window.Length) * 11L > HarnessProviderLimits.MaxProviderRequestBytes))
                    {
                        result.AddRange(await SendAsync(provider, batch.ToArray(), dimensions, batch.Count, token));
                        batch.Clear(); batchTokens = 0;
                    }
                    batch.Add(window); batchTokens += window.Length;
                }
                if (batch.Count > 0)
                    result.AddRange(await SendAsync(provider, batch.ToArray(), dimensions, batch.Count, token));
                if (result.Count != windows.Count)
                    throw new ProviderProtocolException("Embedding chunk response count was inconsistent.");
                return result;
            }
            catch (EmbeddingProviderFailure failure) when (refresh == 0 && failure.ErrorCode == "context_exceeded")
            {
                // Independent server capacity changes get one bounded refresh,
                // whole-input re-tokenization and replan; no incomplete vectors escape.
                capacity = await ResolveContextAsync(provider, failure.ContextLimit, token, force: true);
            }
        }
    }

    internal static IReadOnlyList<int[]> TokenWindows(IReadOnlyList<int> tokens, int context)
    {
        if (context is <= 1 or > HarnessProviderLimits.MaxEmbeddingInputTokens || tokens.Count is < 1 or > HarnessProviderLimits.MaxEmbeddingInputTokens
            || tokens.Any(value => value < 0)) throw new ArgumentException("Invalid embedding token window input.");
        // Native llama.cpp rejects equality with n_ctx. The wire bound accounts
        // for the maximum decimal width of int32 IDs plus commas and model envelope.
        var size = Math.Min(context - 1, (HarnessProviderLimits.MaxProviderRequestBytes - 8192) / 11);
        if ((tokens.Count + size - 1) / size > HarnessProviderLimits.MaxEmbeddingChunks)
            throw new ArgumentException("Embedding input exceeds the 32-window resource bound.");
        var result = new List<int[]>();
        for (var start = 0; start < tokens.Count; start += size)
        {
            var window = new int[Math.Min(size, tokens.Count - start)];
            for (var index = 0; index < window.Length; index++) window[index] = tokens[start + index];
            result.Add(window);
        }
        return result;
    }

    private async Task<JsonDocument> NativeJsonAsync(ProviderConfig provider, string path, byte[]? bytes,
        int maxBytes, CancellationToken token)
    {
        var builder = new UriBuilder(provider.RequireBaseUrl());
        var basePath = builder.Path.TrimEnd('/');
        if (basePath.EndsWith("/v1", StringComparison.Ordinal)) basePath = basePath[..^3];
        builder.Path = basePath + "/";
        using var request = ProviderHttp.Request(provider, bytes is null ? HttpMethod.Get : HttpMethod.Post, new Uri(builder.Uri, path));
        if (bytes is not null)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new("application/json");
        }
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw EmbeddingProviderFailure.FromBody(response.StatusCode, []);
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new ProviderProtocolException("Embedding metadata response exceeded its bounded response limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await ReadBoundedJsonAsync(stream, token, maxBytes);
    }
}
