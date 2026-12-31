using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// The last exact prompt count of each execution scope, and from it the most tokens a later prompt of that scope can have:
/// that count plus one token per byte of what was added since. No tokenizer Harness is used with makes a token of less than one
/// byte. A check that only asks whether there is plenty of room uses this bound, so a step counts exactly once, on the prompt it
/// sends (docs/context.md#counts-per-step). There is no bound, and the caller counts, when the scope has no earlier
/// count, a counted message changed or is gone, or media is involved.
/// </summary>
internal sealed class PromptTokenBounds(TimeProvider? timeProvider = null)
{
    // The chat template's own text, in bytes: around the prompt's end, a message, a tool call and one argument of a call.
    internal const int PromptMargin = 64;
    internal const int MessageMargin = 128;
    internal const int CallMargin = 128;
    internal const int ArgumentMargin = 80;
    private const int MaximumEntries = 512;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    // Per scope: the last count of a run's own prompt, and the last one made beside runs for the context estimate.
    private readonly Dictionary<(Guid ScopeId, bool Beside), Entry> _entries = [];
    // Per provider and its settings (an identity without a scope): whether what it reported for a counted prompt was the count. True
    // of one conversation's prompts, it is true of another's, and every counted prompt checks it again.
    private readonly Dictionary<Identity, bool> _reports = [];
    // Per run: the prompt of its latest request, for the context estimate.
    private readonly Dictionary<Guid, (SentPrompt Prompt, long SentAt)> _sent = [];

    /// <summary>The size of a run's latest request, and whether it is an estimate.</summary>
    internal readonly record struct SentPrompt(int Tokens, int ContextMaximum, bool Estimated);

    /// <summary>What must be the same for one count to say anything about another.</summary>
    internal sealed record Identity(Guid ScopeId, Guid ProviderId, string ProviderType, string? BaseUrl, string Model, string ConfigurationJson,
        string? ReasoningEffort, ProviderReasoningReplayPolicy ReplayPolicy)
    {
        internal static Identity From(Guid scopeId, ProviderConfig provider, string? reasoningEffort, ProviderReasoningReplayPolicy replayPolicy) =>
            new(scopeId, provider.Id, provider.Type, provider.BaseUrl?.AbsoluteUri, provider.Model, provider.ConfigurationJson,
                reasoningEffort, replayPolicy);
    }

    private sealed record Entry(Identity Identity, IReadOnlyList<HarnessToolDefinition> Tools, SentMessage[] Messages, int Tokens, long CountedAt);

    // One message of a counted prompt: a digest of everything but its reasoning, which a later prompt may leave out.
    private readonly record struct SentMessage(UInt128 Digest, int ReasoningBytes);

    /// <param name="beside">
    /// Made beside a run, for the context estimate. It is kept apart, for the run may send that prompt with a note on its last result.
    /// </param>
    internal void Record(Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages, int tokens,
        bool beside = false)
    {
        var sent = Describe(identity, messages);
        lock (_gate)
        {
            var key = (identity.ScopeId, beside);
            if (!_entries.ContainsKey(key) && _entries.Count >= MaximumEntries)
                _entries.Remove(_entries.MinBy(pair => pair.Value.CountedAt).Key);
            _entries[key] = new(identity, tools, sent, tokens, _clock.GetTimestamp());
        }
    }

    private bool Reports(Identity identity) => _reports.GetValueOrDefault(identity with { ScopeId = Guid.Empty });

    private void SetReports(Identity identity, bool value)
    {
        var provider = identity with { ScopeId = Guid.Empty };
        if (!_reports.ContainsKey(provider) && _reports.Count >= MaximumEntries) _reports.Clear();
        _reports[provider] = value;
    }

    /// <summary>
    /// A call to the provider failed. It may come back with another model, so its reports stand for counts only once they were one again.
    /// </summary>
    internal void Distrust(Identity identity)
    {
        lock (_gate) SetReports(identity, false);
    }

    /// <summary>
    /// What the provider says the prompt of its reply had. After a counted prompt this only tells whether its reports can stand for
    /// counts: they were the same. After one that was sent without a count, such a report is its count, and is returned.
    /// </summary>
    internal int? Reported(Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages, long? tokens)
    {
        var compared = Compare(identity, tools, messages, Lifetime);
        var sent = Describe(identity, messages);
        lock (_gate)
        {
            var key = (identity.ScopeId, false);
            if (_entries.GetValueOrDefault(key) is not { } last || last.Identity != identity) return null;
            if (last.Messages.AsSpan().SequenceEqual(sent) && HarnessToolCatalog.StructurallyEqual(last.Tools, tools))
            {
                SetReports(identity, tokens == last.Tokens);
                return null;
            }
            // More than any tokenizer can make of the prompt, fewer than it had before (the server cut it, or left out what it had
            // cached), or nothing: no count, and the next request makes its own.
            if (!Reports(identity) || compared is not { } added || tokens is not > 0
                || tokens > added.Tokens + PromptMargin + added.Bytes || tokens < added.Tokens - PromptMargin - added.Gone)
            {
                SetReports(identity, false);
                return null;
            }
            _entries[key] = new(identity, tools, sent, (int)tokens, _clock.GetTimestamp());
            return (int)tokens;
        }
    }

    /// <summary>
    /// The most tokens of a prompt whose count can wait for the provider's report, and about how many it has; else null. The
    /// provider's reports must have been its counts, and the bound must leave the reply nine tenths of the most that a count could.
    /// </summary>
    internal (int Most, int About)? Uncounted(Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages,
        int contextMaximum, int reservedTokens)
    {
        lock (_gate)
            if (!Reports(identity) || _entries.GetValueOrDefault((identity.ScopeId, false))?.Identity != identity) return null;
        if (Compare(identity, tools, messages, Lifetime) is not { } added) return null;
        var most = added.Tokens + PromptMargin + added.Bytes;
        var room = (long)contextMaximum - reservedTokens - added.Tokens;
        return room > 0 && most - added.Tokens <= room / 10 ? ((int)most, (int)(added.Tokens + added.Bytes / 3)) : null;
    }

    internal void Sent(Guid runId, SentPrompt prompt)
    {
        lock (_gate)
        {
            if (!_sent.ContainsKey(runId) && _sent.Count >= MaximumEntries) _sent.Remove(_sent.MinBy(pair => pair.Value.SentAt).Key);
            _sent[runId] = (prompt, _clock.GetTimestamp());
        }
    }

    /// <summary>The latest request of a run that works, or null before its first one here.</summary>
    internal SentPrompt? LatestOf(Guid runId)
    {
        lock (_gate) return _sent.TryGetValue(runId, out var sent) ? sent.Prompt : null;
    }

    /// <summary>The most tokens this prompt can have, or null when only a count can tell.</summary>
    internal long? UpperBound(Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages) =>
        Compare(identity, tools, messages, Lifetime) is { } added ? added.Tokens + PromptMargin + added.Bytes : null;

    /// <summary>
    /// The most tokens of a conversation as it is loaded, before its skill guidance is put back into it: what the counted prompt had
    /// besides these messages counts as still there. Null when only a count can tell.
    /// </summary>
    internal long? UpperBoundAsLoaded(Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages)
    {
        Entry? last;
        lock (_gate) last = _entries.GetValueOrDefault((identity.ScopeId, false));
        if (last is null || !Comparable(last, identity, tools, messages, Lifetime)) return null;
        var counted = new Dictionary<UInt128, (int Messages, long ReasoningBytes)>();
        foreach (var message in last.Messages)
        {
            ref var same = ref CollectionsMarshal.GetValueRefOrAddDefault(counted, message.Digest, out _);
            same = (same.Messages + 1, same.ReasoningBytes + message.ReasoningBytes);
        }
        var bytes = 0L;
        var current = Describe(identity, messages);
        for (var index = 0; index < current.Length; index++)
        {
            ref var same = ref CollectionsMarshal.GetValueRefOrAddDefault(counted, current[index].Digest, out _);
            same = (same.Messages - 1, same.ReasoningBytes - current[index].ReasoningBytes);
            if (same.Messages < 0) bytes += RenderedBytes(messages[index]);
        }
        foreach (var (_, more) in counted.Values) bytes += 6L * Math.Max(0, -more);
        return last.Tokens + PromptMargin + bytes;
    }

    private bool Comparable(Entry last, Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages,
        TimeSpan lifetime) => last.Identity == identity && _clock.GetElapsedTime(last.CountedAt) < lifetime
        && !messages.Any(message => message.HasMediaInput) && HarnessToolCatalog.StructurallyEqual(last.Tools, tools);

    /// <summary>About how many tokens this prompt has: the last count and a third of the bytes added since.</summary>
    internal long? Estimate(Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages) =>
        Compare(identity, tools, messages, Lifetime) is { } added ? added.Tokens + added.Bytes / 3 : null;

    /// <summary>This very prompt's count, when it was made a moment ago.</summary>
    internal int? Counted(Identity identity, IReadOnlyList<HarnessToolDefinition> tools, IReadOnlyList<HarnessMessage> messages) =>
        Compare(identity, tools, messages, ProviderMetadataCache.Lifetime) is { Same: true } counted ? counted.Tokens : null;

    // What this prompt has more than the counted one that it differs from least, and the reasoning it no longer has; null when it is no
    // such prompt with something added.
    private (int Tokens, bool Same, long Bytes, long Gone)? Compare(Identity identity, IReadOnlyList<HarnessToolDefinition> tools,
        IReadOnlyList<HarnessMessage> messages, TimeSpan lifetime)
    {
        Entry?[] counted;
        lock (_gate) counted = [_entries.GetValueOrDefault((identity.ScopeId, false)), _entries.GetValueOrDefault((identity.ScopeId, true))];
        SentMessage[]? current = null;
        (int Tokens, bool Same, long Bytes, long Gone)? least = null;
        foreach (var last in counted)
        {
            if (last is null || messages.Count < last.Messages.Length || !Comparable(last, identity, tools, messages, lifetime)) continue;
            current ??= Describe(identity, messages);
            if (Added(last.Messages, current, messages) is var (bytes, gone) && (least is null || bytes < least.Value.Bytes))
                least = (last.Tokens, last.Messages.AsSpan().SequenceEqual(current), bytes, gone);
        }
        return least;
    }

    // The bytes of the messages that came to the counted ones, mostly at the end; a run's status goes before its input. And those of the
    // reasoning that left them, with the text around it. Null when a counted message is missing or changed.
    private static (long Bytes, long Gone)? Added(SentMessage[] counted, SentMessage[] current, IReadOnlyList<HarnessMessage> messages)
    {
        var (bytes, gone, next) = (0L, 0L, 0);
        for (var index = 0; index < current.Length; index++)
            if (next < counted.Length && current[index].Digest == counted[next].Digest)
            {
                // Reasoning only ever leaves an earlier turn; were it to come back, it is added text.
                if (current[index].ReasoningBytes > counted[next].ReasoningBytes) bytes += 6L * current[index].ReasoningBytes;
                else if (current[index].ReasoningBytes < counted[next].ReasoningBytes) gone += MessageMargin + counted[next].ReasoningBytes;
                next++;
            }
            else bytes += RenderedBytes(messages[index]) + 6L * current[index].ReasoningBytes;
        return next == counted.Length ? (bytes, gone) : null;
    }

    private static SentMessage[] Describe(Identity identity, IReadOnlyList<HarnessMessage> messages)
    {
        var boundary = HarnessReasoningReplay.LastUserBoundary(messages);
        var result = new SentMessage[messages.Count];
        for (var index = 0; index < result.Length; index++)
        {
            var message = messages[index];
            result[index] = new(Digests.GetValue(message, Digest).Value,
                HarnessReasoningReplay.Includes(messages, index, identity.ReplayPolicy, boundary)
                    ? message.ReasoningSource?.Utf8Bytes ?? (message.ReasoningContent is { } text ? Encoding.UTF8.GetByteCount(text) : 0) : 0);
        }
        return result;
    }

    // A message never changes, and a run compares the same ones at every step.
    private static readonly ConditionalWeakTable<HarnessMessage, StrongBox<UInt128>> Digests = [];

    private static StrongBox<UInt128> Digest(HarnessMessage message)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[SHA256.HashSizeInBytes];
        buffer[0] = (byte)message.Kind;
        buffer[1] = (byte)((message.SystemRole || message.Skill?.SystemRole == true ? 1 : 0) | (message.HasMediaInput ? 2 : 0));
        hash.AppendData(buffer[..2]);
        void Add(string? text)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, text?.Length ?? -1);
            hash.AppendData(length);
            hash.AppendData(MemoryMarshal.AsBytes(text.AsSpan()));
        }
        Add(message.Content);
        Add(message.ToolCallId);
        foreach (var call in message.ToolCalls)
        {
            Add(call.CallId);
            Add(call.Name);
            Add(call.ArgumentsJson);
        }
        hash.GetHashAndReset(buffer);
        return new(BinaryPrimitives.ReadUInt128LittleEndian(buffer));
    }

    /// <summary>The most bytes a chat template can turn one added message into, its reasoning aside.</summary>
    internal static long RenderedBytes(HarnessMessage message)
    {
        var bytes = MessageMargin + RenderedBytes(message.Content) + RenderedBytes(message.ToolCallId);
        foreach (var call in message.ToolCalls)
            bytes += CallMargin + RenderedBytes(call.CallId) + RenderedBytes(call.Name) + RenderedBytes(call.ArgumentsJson)
                // A template that writes the arguments again as JSON may add a space after each separator.
                + call.ArgumentsJson.AsSpan().Count(',') + call.ArgumentsJson.AsSpan().Count(':')
                + ArgumentMargin * ArgumentCount(call.ArgumentsJson);
        return bytes;
    }

    /// <summary>
    /// The most UTF-8 bytes of a text in any form a template or tokenizer gives it: as it is, composed (NFC), or escaped in JSON with or
    /// without \u escapes. A \uXXXX escape is 6 bytes for each UTF-16 unit, more than a unit's UTF-8 or composed form.
    /// </summary>
    internal static long RenderedBytes(string? text)
    {
        if (text is null) return 0;
        long bytes = text.Length;
        foreach (var unit in text)
            if (unit is '"' or '\\' or '\n' or '\r' or '\t' or '\b' or '\f') bytes++;
            else if (unit is < ' ' or > '~') bytes += 5;
        return bytes;
    }

    /// <summary>About how many tokens a new user message of this text adds.</summary>
    internal static int EstimateMessage(string text) => (int)(RenderedBytes(text) / 4) + 4;

    /// <summary>The most bytes a chat template can turn a new user message of this text into.</summary>
    internal static long RenderedMessageBytes(string text) => MessageMargin + RenderedBytes(text);

    private static long ArgumentCount(string arguments)
    {
        try
        {
            using var json = JsonDocument.Parse(arguments);
            return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.EnumerateObject().LongCount() : 0;
        }
        catch (JsonException) { return 0; } // Sent as text, or as an empty object.
    }
}

/// <summary>A run's view of <see cref="PromptTokenBounds"/>: its scope, provider and tools, and what "plenty of room" means for it.</summary>
internal sealed class RunPromptBounds(PromptTokenBounds bounds, PromptTokenBounds.Identity identity,
    Func<IReadOnlyList<HarnessToolDefinition>> tools, Func<long, long, int, bool>? underPressure, Guid runId = default)
{
    // The room that the latest request was admitted with, when its count waits for the provider's report.
    private (int ContextMaximum, int ReservedTokens)? _awaitsReport;
    private bool _refused;

    /// <summary>Awaits a call to the provider, whose reports stand for counts no longer when it fails (docs/context.md#counts-per-step).</summary>
    internal async Task<T> AnsweredAsync<T>(Task<T> call, CancellationToken stopped)
    {
        try { return await call; }
        catch when (!stopped.IsCancellationRequested)
        {
            bounds.Distrust(identity);
            throw;
        }
    }

    /// <summary>Whether the latest request went without a count, which would have shown a window that is smaller by now.</summary>
    internal bool WentUncounted => _awaitsReport is not null;

    /// <summary>The provider refused such a request: this run's next one is counted, whatever other runs learn meanwhile.</summary>
    internal void Refused()
    {
        _awaitsReport = null;
        _refused = true;
    }

    internal void Record(IReadOnlyList<HarnessMessage> messages, int tokens) => bounds.Record(identity, tools(), messages, tokens);

    /// <summary>The counted prompt is the one that is sent next.</summary>
    internal void Sends(IReadOnlyList<HarnessMessage> messages, int tokens, int contextMaximum)
    {
        _awaitsReport = null;
        Record(messages, tokens);
        bounds.Sent(runId, new(tokens, contextMaximum, Estimated: false));
    }

    /// <summary>
    /// The most tokens of this prompt, when it can be sent without a count of its own (docs/context.md#counts-per-step): there is
    /// plenty of room for it, and the provider will report its size with the reply. Null: it must be counted.
    /// </summary>
    internal int? SendsUncounted(IReadOnlyList<HarnessMessage> messages, int contextMaximum, int reservedTokens)
    {
        if (_refused || bounds.Uncounted(identity, tools(), messages, contextMaximum, reservedTokens) is not var (most, about)
            || !HasRoom(most, contextMaximum, reservedTokens)) return null;
        _awaitsReport = (contextMaximum, reservedTokens);
        bounds.Sent(runId, new(about, contextMaximum, Estimated: true));
        return most;
    }

    /// <summary>The provider's own size of the prompt that was just answered: its count, when it was sent without one.</summary>
    internal (int Tokens, int ContextMaximum, int ReservedTokens)? Reported(IReadOnlyList<HarnessMessage> messages, long? tokens)
    {
        var awaited = _awaitsReport;
        _awaitsReport = null;
        _refused = false;
        if (bounds.Reported(identity, tools(), messages, tokens) is not { } counted || awaited is not var (maximum, reserved)) return null;
        bounds.Sent(runId, new(counted, maximum, Estimated: false));
        return (counted, maximum, reserved);
    }

    /// <summary>
    /// Whether this prompt, with up to <paramref name="added"/> bytes more, is known without a count to stay below the compaction
    /// trigger and to leave the reply its reserve. False means that only a count can tell.
    /// </summary>
    internal bool HasRoom(IReadOnlyList<HarnessMessage> messages, int contextMaximum, int reservedTokens, int added = 0) =>
        bounds.UpperBound(identity, tools(), messages) + added is { } most && HasRoom(most, contextMaximum, reservedTokens);

    /// <summary>The same of a conversation as it is loaded, before its skill guidance is put back into it.</summary>
    internal bool HasRoomAsLoaded(IReadOnlyList<HarnessMessage> messages, int contextMaximum, int reservedTokens) =>
        bounds.UpperBoundAsLoaded(identity, tools(), messages) is { } most && HasRoom(most, contextMaximum, reservedTokens);

    private bool HasRoom(long most, int contextMaximum, int reservedTokens) =>
        ConversationCompactionMaintenance.HasResponseHeadroom(most, contextMaximum, reservedTokens)
        && underPressure?.Invoke(most, contextMaximum, reservedTokens) != true;

    internal int? Estimate(IReadOnlyList<HarnessMessage> messages) => (int?)bounds.Estimate(identity, tools(), messages);

    /// <summary>Whether a counted prompt is at the compaction trigger.</summary>
    internal bool UnderPressure(long promptTokens, int contextMaximum, int reservedTokens) =>
        underPressure?.Invoke(promptTokens, contextMaximum, reservedTokens) == true;

    internal bool Offers(string tool) => tools().Any(definition => definition.Name == tool);

    internal long? UpperBound(IReadOnlyList<HarnessMessage> messages) => bounds.UpperBound(identity, tools(), messages);
}
