using System.Text;
using System.Text.Json;

/// <summary>
/// A part of a run's input message that reached the model after the message itself: user steering, a wake or a Harness
/// notice delivered while the run worked. It is stored at the end of that message (conversation_input_appends), but it was
/// sent as a user message of its own, after the work done until then. A prompt rebuilt from the database puts it back
/// there, so the rebuilt prompt has the bytes that were sent and the provider can reuse its cached prefix.
/// </summary>
/// <param name="AfterSequence">The run's greatest stored sequence at its delivery: it follows that work.</param>
/// <param name="Start">Where it starts in the stored message (UTF-16), its leading line breaks included.</param>
/// <param name="End">Where it ends.</param>
internal sealed record DeliveredInput(int AfterSequence, int Start, int End)
{
    // Filled by the trigger that records an append (invalidate_edited_goal_ledger_evidence): [[the run's greatest stored
    // sequence then, start, end, is user steering], …], offsets as in conversation_input_appends. On the message itself, so
    // that loading a history costs no lookup per row. What was appended before the run's first request is part of the message
    // as first sent and is not listed; neither is anything from before schema 62.
    internal const string SchemaSql = "ALTER TABLE messages ADD COLUMN IF NOT EXISTS delivered_inputs jsonb;";

    internal bool Contains(int offset) => offset >= Start && offset < End;

    /// <summary>The message <paramref name="content"/> as its run's first request carried it: without these parts, which are in order.</summary>
    internal static string Without(string content, IEnumerable<DeliveredInput> parts)
    {
        StringBuilder? text = null;
        var from = 0;
        foreach (var part in parts)
        {
            (text ??= new(content.Length)).Append(content, from, part.Start - from);
            from = part.End;
        }
        // An attachment list can follow the stored text (AttachmentSql.MessageContent).
        return text is null ? content : text.Append(content, from, content.Length - from).ToString();
    }

    /// <summary>
    /// The parts in <paramref name="json"/> (messages.delivered_inputs): [[after sequence, start, end, is user steering], …]
    /// in order, with offsets in code points, as PostgreSQL counts characters. Null: none, or a message stored before
    /// schema 62, whose later parts stay in its text as they were replayed until then.
    /// </summary>
    internal static IReadOnlyList<DeliveredInput> Read(string? json, string content)
    {
        if (json is null) return [];
        using var document = JsonDocument.Parse(json);
        var result = new List<DeliveredInput>();
        var (utf16, codePoints, steering) = (0, 0, false);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var after = item[0].GetInt32();
            var start = Utf16(item[1].GetInt32());
            var end = Utf16(item[2].GetInt32());
            if (after < 0 || end <= start) throw new InvalidOperationException("A delivered input's range is invalid.");
            // Follow-ups delivered at one boundary were sent as one message (RunSteeringStore.DeliverAtBoundaryAsync).
            if (item[3].GetBoolean() && steering && result[^1].AfterSequence == after && result[^1].End == start)
                result[^1] = result[^1] with { End = end };
            else result.Add(new(after, start, end));
            steering = item[3].GetBoolean();
        }
        return result;

        int Utf16(int target)
        {
            if (target < codePoints) throw new InvalidOperationException("Delivered inputs are out of order.");
            for (; codePoints < target; codePoints++)
            {
                if (utf16 >= content.Length) throw new InvalidOperationException("A delivered input ends beyond its message.");
                utf16 += char.IsSurrogatePair(content, utf16) ? 2 : 1;
            }
            return utf16;
        }
    }
}

/// <summary>Where a rebuilt user message comes from that was delivered during a run: a part of that run's input message.
/// <c>Text</c> is the message as it was sent, without an active memory note.</summary>
internal sealed record DeliveredInputSource(Guid MessageId, DeliveredInput Part, string Text)
{
    /// <summary>An offset in the stored message as one in <see cref="Text"/>; the line breaks before the text count as its start.</summary>
    internal int TextOffset(int offset) => Math.Max(0, offset - (Part.End - Text.Length));
}
