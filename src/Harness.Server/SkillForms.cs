using System.Text;

/// <summary>
/// How a skill reaches a model. A skill of up to 8 KiB goes whole. A larger one, which only its owner can have written, goes
/// whole when the person attached it and there is room, and otherwise as a card: what it is for, how large it is and how to
/// read it with skill_lookup, whole or part by part.
/// </summary>
internal enum SkillForm
{
    Full,
    /// <summary>Automatic selection chose a large skill.</summary>
    Card,
    /// <summary>The person attached it and it does not fit whole.</summary>
    AttachedCard
}

/// <summary>One delivery's identity in its context window. The same revision can follow whole after its card.</summary>
internal readonly record struct SkillDeliveryKey(Guid SkillId, int Revision, SkillForm Form);

internal static class SkillForms
{
    // One part of a large skill: about 4,000 tokens of English, an eighth of a 32K context.
    internal const int PartBytes = 16 * 1024;

    internal static string Name(SkillForm form) => form switch
    {
        SkillForm.Full => "full",
        SkillForm.Card => "card",
        SkillForm.AttachedCard => "attached_card",
        _ => throw new ArgumentOutOfRangeException(nameof(form))
    };

    internal static SkillForm Parse(string name) => name switch
    {
        "full" => SkillForm.Full,
        "card" => SkillForm.Card,
        "attached_card" => SkillForm.AttachedCard,
        _ => throw new InvalidOperationException("Unknown persisted skill delivery form.")
    };

    internal static string Kilobytes(int bytes) => $"{(bytes + 1023) / 1024} KiB";

    /// <summary>The call that reads a skill by its id, as cards and results write it.</summary>
    internal static string ReadCall(Guid id, int? part = null) =>
        part is null ? $"{SkillLookupTool.Name} {{\"id\":\"{id}\"}}" : $"{SkillLookupTool.Name} {{\"id\":\"{id}\",\"part\":{part}}}";

    /// <summary>
    /// A large skill's text in parts of at most <see cref="PartBytes"/>, cut between lines (a line of a skill is far
    /// shorter than a part). Together they are the text, and a revision's parts never change.
    /// </summary>
    internal static IReadOnlyList<string> Parts(string body)
    {
        var parts = new List<string>();
        var (start, bytes) = (0, 0);
        for (var index = 0; index < body.Length;)
        {
            var newline = body.IndexOf('\n', index);
            var end = newline < 0 ? body.Length : newline + 1;
            var line = Encoding.UTF8.GetByteCount(body.AsSpan(index, end - index));
            if (bytes > 0 && bytes + line > PartBytes)
            {
                parts.Add(body[start..index]);
                (start, bytes) = (index, 0);
            }
            bytes += line;
            index = end;
        }
        parts.Add(body[start..]);
        return parts;
    }

    // Whether a message holds a large skill's whole text: the body follows the two header lines (SkillContextSession.Render).
    internal static bool IsLargeWhole(HarnessMessage message)
    {
        if (message.Kind != HarnessMessageKind.SkillGuidance || message.Skill is { Form: not SkillForm.Full }) return false;
        var body = message.Content.AsSpan();
        for (var line = 0; line < 2; line++) body = body[(body.IndexOf('\n') + 1)..];
        return Encoding.UTF8.GetByteCount(body) > SkillContract.MaximumBodyBytes;
    }

    // New in this request and attached by the person: it can still go as its card.
    private static bool IsAttachedWhole(HarnessMessage message) => message.OptionalSkill && message.SkillCard is not null;

    /// <summary>
    /// Whether the guidance is within both allowances even if every byte were a token, so that no count has to decide it.
    /// </summary>
    internal static bool FitsUncounted(IReadOnlyList<HarnessMessage> messages, long skillAllowance, long attachedAllowance)
    {
        long small = 0, whole = 0;
        bool automatic = false, attached = false;
        foreach (var message in messages.Where(message => message.Kind == HarnessMessageKind.SkillGuidance))
        {
            var (large, isAttached) = (IsLargeWhole(message), IsAttachedWhole(message));
            var bytes = PromptTokenBounds.RenderedBytes(message);
            if (!large) small += bytes;
            if (large || isAttached) whole += bytes;
            attached |= isAttached;
            automatic |= IsAutomatic(message);
        }
        return (!automatic || small <= skillAllowance) && (!attached || whole <= attachedAllowance);
    }

    /// <summary>
    /// The next step that brings new guidance within its limits: the last automatic choice goes while the small guidance takes
    /// more than <paramref name="skillAllowance"/>, and the largest attached skill becomes its card while the attached ones
    /// take more than <paramref name="attachedAllowance"/>. Without room for the reply both apply, and in the end a card goes
    /// too; the conversation is then compacted and the skill offered again. A large skill never brings compaction about
    /// (<paramref name="underPressure"/>). Text already sent is never changed. False when nothing is left to do.
    /// </summary>
    /// <param name="guidanceTokens">The measured tokens of all guidance, shared out here by size.</param>
    internal static bool GiveWay(List<HarnessMessage> messages, long guidanceTokens, long skillAllowance, long attachedAllowance,
        bool noRoom, bool underPressure)
    {
        long all = 0, small = 0, whole = 0;
        var largeAttached = false;
        foreach (var message in messages.Where(message => message.Kind == HarnessMessageKind.SkillGuidance))
        {
            var (large, isAttached) = (IsLargeWhole(message), IsAttachedWhole(message));
            long bytes = Encoding.UTF8.GetByteCount(message.Content!);
            all += bytes;
            if (!large) small += bytes;
            if (large || isAttached) whole += bytes;
            largeAttached |= large && isAttached;
        }
        if (all == 0) return false;
        long Tokens(long bytes) => guidanceTokens * bytes / all;
        if ((noRoom || Tokens(small) > skillAllowance) && DropAutomatic(messages)) return true;
        if ((noRoom || Tokens(whole) > attachedAllowance || underPressure && largeAttached) && UseCard(messages)) return true;
        return noRoom && DropLast(messages);
    }

    /// <summary>The next step that makes a request smaller, in the same order. False when no new guidance is left.</summary>
    internal static bool GiveWay(List<HarnessMessage> messages) => DropAutomatic(messages) || UseCard(messages) || DropLast(messages);

    private static bool IsAutomatic(HarnessMessage message) =>
        message.OptionalSkill && message.SkillCard is null && message.Skill?.Form != SkillForm.AttachedCard;

    private static bool DropAutomatic(List<HarnessMessage> messages) => Remove(messages, messages.FindLastIndex(IsAutomatic));

    private static bool DropLast(List<HarnessMessage> messages) => Remove(messages, messages.FindLastIndex(message => message.OptionalSkill));

    private static bool Remove(List<HarnessMessage> messages, int index)
    {
        if (index < 0) return false;
        messages.RemoveAt(index);
        return true;
    }

    // The largest first: it frees the most, so the fewest skills go as cards.
    private static bool UseCard(List<HarnessMessage> messages)
    {
        var (largest, bytes) = (-1, 0);
        for (var index = 0; index < messages.Count; index++)
            if (IsAttachedWhole(messages[index]) && Encoding.UTF8.GetByteCount(messages[index].Content!) is var size && size > bytes)
                (largest, bytes) = (index, size);
        if (largest < 0) return false;
        messages[largest] = messages[largest].AsSkillCard();
        return true;
    }
}
