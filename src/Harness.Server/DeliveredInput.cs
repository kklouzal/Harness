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

    /// <summary>
    /// The text of the messages row <c>m</c> that the model still has, and its delivered parts. A rewind to a tool group of a run
    /// (runs.visible_through_sequence) also takes back what reached the agent after that group: those parts are the last ones
    /// of the message, since a later part never follows earlier work. What joined the message before its first request
    /// (sequence 0) belongs to the message.
    /// </summary>
    internal const string VisibleContentSql = """
        CASE WHEN m.delivered_inputs IS NULL THEN m.content ELSE COALESCE((
            SELECT left(m.content, min((part->>1)::integer)) FROM runs rewound, jsonb_array_elements(m.delivered_inputs) part
            WHERE rewound.id=m.run_id AND (part->>0)::integer>0 AND (part->>0)::integer>=rewound.visible_through_sequence
        ), m.content) END
        """;

    internal const string VisiblePartsSql = """
        CASE WHEN m.delivered_inputs IS NULL THEN NULL ELSE (
            SELECT jsonb_agg(listed.part ORDER BY listed.position)
            FROM jsonb_array_elements(m.delivered_inputs) WITH ORDINALITY listed(part, position)
            WHERE NOT EXISTS (SELECT 1 FROM runs rewound WHERE rewound.id=m.run_id
                AND (listed.part->>0)::integer>0 AND (listed.part->>0)::integer>=rewound.visible_through_sequence)
        )::text END
        """;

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
            // Follow-ups delivered at one boundary were sent as one message (RunSteeringStore.BoundaryDelivery.Joins).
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

/// <summary>
/// What marks a transcript message that is a part of its run's input message (<see cref="DeliveredInput"/>): who wrote it
/// (<c>user_steering</c>: a person's message for the running turn; <c>internal_wake</c>: Harness itself) and its place among the
/// parts of the same run.
/// </summary>
internal sealed record DeliveredMessage(string Origin, int Offset);

/// <summary>
/// The transcript shows every later part of a run's input message as a message of its own, where the agent got it: after the
/// work done until then (run sequence <c>after_sequence</c>, behind that sequence's rows). The stored message keeps the whole
/// text, which prompts are rebuilt from, so a reader of the transcript selects the message without its parts
/// (<see cref="OpeningContentSql"/>) and the parts themselves (<see cref="RowsSql"/>).
/// </summary>
internal static class DeliveredMessages
{
    // Schema 64. Filled by the trigger that records an append (invalidate_edited_goal_ledger_evidence). An append from before
    // this step gets the place it was sent at (messages.delivered_inputs), or, from before schema 62, the place that its
    // delivery time gives; one whose time is no longer known follows the message itself.
    internal const string SchemaSql = """
        ALTER TABLE conversation_input_appends ADD COLUMN IF NOT EXISTS conversation_id uuid;
        ALTER TABLE conversation_input_appends ADD COLUMN IF NOT EXISTS after_sequence integer;
        ALTER TABLE conversation_input_appends ADD COLUMN IF NOT EXISTS delivered_at timestamptz;
        DO $delivered_messages$ BEGIN
            IF (SELECT attnotnull FROM pg_attribute WHERE attrelid='conversation_input_appends'::regclass AND attname='after_sequence') THEN
                RETURN;
            END IF;
            UPDATE conversation_input_appends append
            SET conversation_id=placed.conversation_id, after_sequence=placed.after_sequence, delivered_at=placed.delivered_at
            FROM (
                SELECT known.id, known.conversation_id,
                       COALESCE(known.listed, stored.latest, 0) AS after_sequence,
                       COALESCE(known.delivered_at, stored.listed_at, known.created_at) AS delivered_at
                FROM (
                    SELECT part.id, message.run_id, message.conversation_id, message.created_at,
                        (SELECT (item->>0)::integer FROM jsonb_array_elements(message.delivered_inputs) item
                            WHERE (item->>1)::integer=part.start_offset LIMIT 1) AS listed,
                        COALESCE(
                            (SELECT request.delivered_at FROM run_steering_requests request
                                WHERE part.origin='user_steering' AND request.conversation_id=message.conversation_id
                                  AND request.request_id=part.receipt
                                  AND COALESCE(request.promoted_run_id,request.run_id)=message.run_id LIMIT 1),
                            (SELECT event.updated_at FROM channel_inbound_events event
                                WHERE event.id=CASE WHEN part.receipt ~ '^channel:[0-9a-f]{32}:'
                                    THEN split_part(part.receipt,':',2)::uuid END),
                            (SELECT wake.delivered_at FROM conversation_wakes wake
                                WHERE wake.id=CASE WHEN part.origin='internal_wake' AND part.receipt ~ '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}(,|$)'
                                    THEN left(part.receipt,36)::uuid END)) AS delivered_at
                    FROM conversation_input_appends part JOIN messages message ON message.id=part.message_id
                ) known
                CROSS JOIN LATERAL (
                    SELECT max(item.run_sequence) FILTER (WHERE item.at<=known.delivered_at) AS latest,
                           max(item.at) FILTER (WHERE item.run_sequence<=known.listed) AS listed_at
                    FROM (
                        SELECT reply.run_sequence, reply.created_at AS at FROM messages reply WHERE reply.run_id=known.run_id
                        UNION ALL
                        SELECT tool.run_sequence, tool.requested_at FROM tool_executions tool WHERE tool.run_id=known.run_id
                    ) item
                ) stored
            ) placed
            WHERE placed.id=append.id;
            ALTER TABLE conversation_input_appends ALTER COLUMN conversation_id SET NOT NULL,
                ALTER COLUMN after_sequence SET NOT NULL, ALTER COLUMN delivered_at SET NOT NULL;
        END $delivered_messages$;
        CREATE INDEX IF NOT EXISTS conversation_input_appends_conversation_idx
            ON conversation_input_appends (conversation_id, delivered_at DESC, id DESC);
        """;

    /// <summary>The text of the <c>messages</c> row aliased <paramref name="alias"/> without the parts that joined it later:
    /// parts are only ever added at the end, so it ends where the first starts.</summary>
    internal static string OpeningContentSql(string alias) => $"""
        CASE WHEN {alias}.role='user' THEN COALESCE((SELECT left({alias}.content, opening.start_offset)
            FROM conversation_input_appends opening WHERE opening.message_id={alias}.id ORDER BY opening.start_offset LIMIT 1),
            {alias}.content) ELSE {alias}.content END
        """;

    /// <summary>
    /// The parts of a conversation's messages in the columns of a transcript message: id, conversation_id, run_id, run_sequence,
    /// role, content, created_at, completion_tokens, rewound, delivered_origin, delivered_offset. The caller adds conditions on
    /// <c>part</c> (conversation_input_appends) and <c>input</c> (its message).
    /// </summary>
    internal static readonly string RowsSql = $"""
        SELECT part.id, input.conversation_id, input.run_id, part.after_sequence AS run_sequence, input.role,
               substring(input.content FROM part.start_offset + 1 FOR part.end_offset - part.start_offset) AS content,
               part.delivered_at AS created_at, NULL::bigint AS completion_tokens,
               NOT ({TranscriptVisibility.MessageSql("input")} AND NOT EXISTS (SELECT 1 FROM runs rewound WHERE rewound.id=input.run_id
                   AND part.after_sequence>0 AND part.after_sequence>=rewound.visible_through_sequence)) AS rewound,
               part.origin AS delivered_origin, part.start_offset AS delivered_offset
        FROM conversation_input_appends part JOIN messages input ON input.id=part.message_id
        WHERE part.conversation_id=@conversation_id AND input.owner_user_id=@owner_user_id
        """;

    /// <summary>A part's text as a person reads it: without the line breaks and the label that set it apart for the model.</summary>
    internal static string Text(string origin, string content) => origin == "user_steering"
        ? RunSteeringStore.WithoutAddition(content) : ConversationWakeStore.WithoutAddition(content);
}
