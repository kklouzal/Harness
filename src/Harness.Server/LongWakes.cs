using System.Text;

/// <summary>A due event that a delivery left out for want of room: it stays due.</summary>
/// <param name="Text">What its delivery alone would add to the run's input, for a count of the prompt with it.</param>
/// <param name="Remaining">The part of its content that no delivery has taken yet.</param>
internal sealed record WithheldWake(Guid Id, string Text, string Remaining);

/// <summary>
/// How much of the long events (a subagent's report, an agent's message, a moved command's result) one delivery may take. An ordinary event is short and
/// always goes. A long one goes whole, in order, while its size fits what is free, or when a count of the prompt showed that it
/// does. One that does not fit stays due; shorter ones after it may still go.
/// </summary>
/// <param name="Free">What is free, in Size's unit. Read once, and only when a long event is due.</param>
/// <param name="Size">A text's size; its UTF-8 bytes when null.</param>
/// <param name="Counted">Long events known to fit.</param>
/// <param name="PartOf">The long event of which only the next part goes, of at most PartCharacters.</param>
internal sealed record WakeRoom(Func<long> Free, Func<string, long>? Size = null, IReadOnlySet<Guid>? Counted = null,
    Guid? PartOf = null, int PartCharacters = 0)
{
    internal static readonly WakeRoom Unlimited = new(() => long.MaxValue);
    internal static readonly WakeRoom None = new(() => 0);
}

/// <summary>
/// Long events are stored and delivered whole. Only one that is larger than the free room of a compacted context, or than one
/// message may be, is delivered in numbered parts, one per turn, which together are its exact text. The part ends are kept with
/// the event, so a restart goes on with the next part and `subagent status` can show a part again (docs/execution.md, Reports).
/// </summary>
internal static class LongWakes
{
    // What a turn's own message may hold before its prompt was ever counted: a member's longest task prompt with its heading.
    internal const int UncountedCharacters = SubagentTools.MaxPromptCharacters + 1_000;
    // For the events header and footer, and a lead's team lines, that the batch adds to its events.
    private const int HeadingBytes = 8_192;
    // A stored report that status shows in pages of this size.
    internal const int PageCharacters = 32_000;

    // A goal's event holds the goal the user wrote: longer than other events, but bounded like a message and always delivered.
    internal static bool IsLong(ConversationWakeRecord wake) => wake.Kind != ConversationGoals.WakeKind
        && (wake.PartEnds is not null || wake.Content.Length > ConversationWakeStore.MaximumContentCharacters);

    /// <summary>What a delivery into a message of messageBytes takes, as it is written there, and what it leaves due.</summary>
    internal static (List<ConversationWakeRecord> Taken, List<ConversationWakeRecord> Withheld, int? PartEnd) Take(
        IReadOnlyList<ConversationWakeRecord> due, long messageBytes, WakeRoom room)
    {
        var (taken, withheld) = (new List<ConversationWakeRecord>(), new List<ConversationWakeRecord>());
        int? partEnd = null;
        var capacity = ConversationWakeStore.MaximumMessageBytes - HeadingBytes - messageBytes;
        long? free = null;
        foreach (var wake in due)
        {
            var end = wake.Id == room.PartOf ? CutEnd(wake.Content, Start(wake), room.PartCharacters) : wake.Content.Length;
            var text = Render(wake, end);
            var bytes = Encoding.UTF8.GetByteCount(text);
            var fits = bytes <= capacity;
            if (fits && IsLong(wake) && wake.Id != room.PartOf && room.Counted?.Contains(wake.Id) != true)
            {
                var size = room.Size?.Invoke(text) ?? bytes;
                free ??= room.Free();
                fits = size <= free;
                if (fits) free -= size;
            }
            if (!fits)
            {
                withheld.Add(wake);
                continue;
            }
            capacity -= bytes;
            taken.Add(wake with { Content = text });
            if (end < wake.Content.Length) partEnd = end;
        }
        return (taken, withheld, partEnd);
    }

    internal static string Remaining(ConversationWakeRecord wake) => wake.Content[Start(wake)..];

    /// <summary>The event as a delivery up to end writes it: its content, or a numbered part of it under a heading.</summary>
    internal static string Render(ConversationWakeRecord wake, int end)
    {
        var start = Start(wake);
        if (start == 0 && end == wake.Content.Length) return wake.Content;
        var number = (wake.PartEnds?.Length ?? 0) + 1;
        var rest = wake.Content.Length - end;
        var parts = number + (rest + (end - start) - 1) / (end - start);
        var firstLine = wake.Content[..Math.Max(0, wake.Content.IndexOf('\n'))];
        // "Subagent: name" is a report's second line, "Job ID: id" a command's, and "From: name" ends an agent message's first.
        var source = wake.Kind is "subagent" or "exec_job" ? wake.Content[(firstLine.Length + 1)..].Split('\n', 2)[0]
            : firstLine[(firstLine.IndexOf(']') + 1)..].Trim();
        return $"[Harness event part {number} of {parts}]\n{source}\nCharacters {start + 1} to {end} of {wake.Content.Length}. "
            + (rest == 0 ? "This is the last part."
                : "All of it does not fit the free context, so it comes in parts: note what you need from this one. The next part arrives by itself after your turn.")
            + (wake.Kind == "subagent" ? $" subagent status with handles {source[(source.IndexOf(' ') + 1)..]}#{number} shows this part again." : "")
            + "\n\n" + wake.Content[start..end];
    }

    /// <summary>The input of a turn whose events are all too long to join it before its prompt is counted.</summary>
    internal const string Announcement = "[Harness reports]\nLong reports or messages are ready. They follow as far as the free context allows; " +
        "the rest arrives by itself in later turns. Nothing is cut.";

    /// <summary>Added when a delivery that knew the free room left events due.</summary>
    internal static string StillWaiting(int count) =>
        $"\n{(count == 1 ? "1 more long report or message waits" : $"{count} more long reports or messages wait")} for free context and will arrive without being asked for.";

    /// <summary>
    /// The pages in which status shows a long report again: its delivered parts, or even pages of one that was not delivered in parts.
    /// </summary>
    internal static IReadOnlyList<Range> Pages(string content, int[]? partEnds, bool delivered)
    {
        var pages = new List<Range>();
        var start = 0;
        foreach (var end in partEnds ?? [])
        {
            pages.Add(start..end);
            start = end;
        }
        if (partEnds is not null)
        {
            if (delivered) pages.Add(start..content.Length);
            return pages;
        }
        while (start < content.Length)
        {
            var end = CutEnd(content, start, PageCharacters);
            pages.Add(start..end);
            start = end;
        }
        return pages;
    }

    private static int Start(ConversationWakeRecord wake) => wake.PartEnds is [.., var end] ? end : 0;

    // After a line when one ends in the last quarter, and never inside a surrogate pair.
    internal static int CutEnd(string content, int start, int maximum)
    {
        if (content.Length - start <= maximum) return content.Length;
        var end = start + Math.Max(2, maximum);
        var line = content.LastIndexOf('\n', end - 1, (end - start) / 4);
        return line >= 0 ? line + 1 : char.IsHighSurrogate(content[end - 1]) ? end - 1 : end;
    }
}

/// <summary>
/// Exact counts of a run's prompt with the long events that wait (LongWakes). An event fits when the prompt with it leaves the
/// reply its reserve and the turn some room to work in. A size that did not fit is kept, so an event that waits through many
/// steps is not counted again at each.
/// </summary>
internal sealed class LongEventAdmission(ProviderConfig provider, IProviderPromptMetricsCapability metrics,
    IRuntimeSettingsAccessor settings, string? reasoningEffort, Func<List<HarnessMessage>, CancellationToken, Task> prepareReasoning)
{
    // In a message of its own a part must also stay below the message's byte limit, at three bytes a character.
    private const int MaximumPartCharacters = 250_000;
    private const int MinimumPartCharacters = 500;
    private readonly Dictionary<Guid, long> _refused = [];

    /// <param name="PromptTokens">The prompt without the events.</param>
    /// <param name="CompactedTokens">What the prompt could shrink to; PromptTokens when that is not needed or it has no history.</param>
    /// <param name="OldestTokens">What the oldest event adds to it.</param>
    /// <param name="WithOldest">The prompt with that event and the room the turn keeps free.</param>
    internal sealed record Count(IReadOnlySet<Guid> Fitting, long PromptTokens, long CompactedTokens, long OldestTokens, long Limit,
        ContextRequestMeasurement WithOldest)
    {
        private bool FitsCompacted => CompactedTokens + OldestTokens <= Limit;

        /// <summary>
        /// Whether the history should be compacted for the oldest event: it does not fit now, and it then fits, or the part of it
        /// that fits now would be small.
        /// </summary>
        internal bool Compact => CompactedTokens < PromptTokens && (FitsCompacted || Limit - PromptTokens < Limit / 4);

        /// <summary>What the compacted history must leave: the event with the turn's free room and reply, or half the context for a part of it.</summary>
        internal long RoomNeeded => FitsCompacted ? OldestTokens + WithOldest.MaximumUsage - Limit : WithOldest.MaximumUsage / 2;
    }

    /// <summary>About what the two summaries of a compacted history take, at four characters to a token.</summary>
    internal static long SummaryTokens(RuntimeSettings settings) =>
        (settings.ArchiveSummaryTargetCharacters + settings.RecentSummaryTargetCharacters) / 4;

    /// <summary>The most tokens a prompt may have after a long event joined it.</summary>
    internal static long Limit(long contextMaximum, int reservedTokens) =>
        contextMaximum - reservedTokens - Math.Min(8_192, contextMaximum / 8);

    /// <summary>Before a run's first request: which of the events fit, or none when the oldest does not.</summary>
    internal async Task<Count> CountAsync(IReadOnlyList<HarnessMessage> messages, IReadOnlyList<WithheldWake> events, CancellationToken token)
    {
        // The window is read after a count, which can name a newer one than was known (PreparePromptAsync does the same).
        var counted = await CountAsync(messages, token);
        var (maximum, reserved) = await ReadWindowAsync(token);
        var limit = Limit(maximum, reserved);
        var used = counted ?? limit;
        var fitting = new HashSet<Guid>();
        var prompt = messages.ToList();
        var (total, oldest) = (used, 0L);
        foreach (var item in events)
        {
            prompt.Add(HarnessMessage.User(item.Text));
            var tokens = await CountAsync(prompt, token);
            var added = tokens - total ?? Uncountable(item, limit);
            if (item == events[0]) oldest = added;
            if (tokens <= limit)
            {
                fitting.Add(item.Id);
                total = tokens.Value;
                continue;
            }
            _refused[item.Id] = added;
            if (fitting.Count == 0) break;
            prompt.RemoveAt(prompt.Count - 1);
        }
        // Compacted, the prompt keeps the system prompt and this run's own input, and has the summaries.
        var compacted = used;
        var start = messages.TakeWhile(message => message.Kind is HarnessMessageKind.Instruction or HarnessMessageKind.RuntimeInstruction or HarnessMessageKind.SkillGuidance).Count();
        var end = messages.ToList().FindLastIndex(message => message.Kind is HarnessMessageKind.Assistant or HarnessMessageKind.ToolResult) + 1;
        if (fitting.Count == 0 && end > start && await CountAsync([.. messages.Take(start), .. messages.Skip(end)], token) is { } kept)
            compacted = kept + SummaryTokens(await settings.GetAsync(token));
        return new(fitting, used, compacted, oldest, limit, new(0, default, used + oldest + (maximum - reserved - limit), maximum, "tokens", reserved, true));
    }

    /// <summary>How much of an event that does not fit goes as its next part: about half of what is free; 0 when nothing does.</summary>
    internal async Task<int> PartCharactersAsync(IReadOnlyList<HarnessMessage> messages, WithheldWake item, Count count, CancellationToken token)
    {
        var free = count.Limit - count.PromptTokens;
        if (free <= 0) return 0;
        for (var characters = (int)Math.Min(MaximumPartCharacters, item.Remaining.Length * (free / 2) / Math.Max(1, count.OldestTokens));
             characters >= MinimumPartCharacters; characters /= 2)
        {
            var part = item.Remaining[..LongWakes.CutEnd(item.Remaining, 0, characters)];
            if (await CountAsync([.. messages, HarnessMessage.User(part)], token) <= count.Limit) return characters;
        }
        return 0;
    }

    /// <summary>At a boundary of a running turn: which of the events fit after the prompt so far.</summary>
    /// <param name="estimate">About how many tokens the prompt so far has; null when it was never counted.</param>
    internal async Task<IReadOnlySet<Guid>> FittingAsync(IReadOnlyList<HarnessMessage> messages, IReadOnlyList<WithheldWake> events,
        long? estimate, CancellationToken token)
    {
        var (maximum, reserved) = await ReadWindowAsync(token);
        var limit = Limit(maximum, reserved);
        var fitting = new HashSet<Guid>();
        var prompt = messages.ToList();
        foreach (var item in events)
        {
            if (estimate is { } about && _refused.TryGetValue(item.Id, out var size) && about + size > limit) continue;
            prompt.Add(HarnessMessage.User(item.Text));
            var tokens = await CountAsync(prompt, token);
            if (tokens <= limit)
            {
                fitting.Add(item.Id);
                estimate = tokens;
                continue;
            }
            prompt.RemoveAt(prompt.Count - 1);
            if (estimate is { } before) _refused[item.Id] = tokens - before ?? Uncountable(item, limit);
        }
        return fitting;
    }

    private async Task<(int Maximum, int Reserved)> ReadWindowAsync(CancellationToken token) =>
        (await RunWorker.ReadContextMaximumAsync(metrics, provider, token), (await settings.GetAsync(token)).ReservedCompletionTokens);

    // Null: more text than the provider counts in one request, which no context holds either.
    private async Task<long?> CountAsync(IReadOnlyList<HarnessMessage> messages, CancellationToken token)
    {
        var prompt = messages.ToList();
        await prepareReasoning(prompt, token);
        try
        {
            return ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPromptTokensAsync(provider, prompt, HarnessToolChoice.Auto,
                HarnessToolCatalog.All, new HarnessPromptMeasurementOptions(reasoningEffort), token));
        }
        catch (ProviderPromptMeasurementTooLargeException) { return null; }
    }

    // What an event adds to a prompt that could not be counted with it: at least more than fits, and roughly its size.
    private static long Uncountable(WithheldWake item, long limit) => Math.Max(limit + 1, Encoding.UTF8.GetByteCount(item.Text) / 4);
}
