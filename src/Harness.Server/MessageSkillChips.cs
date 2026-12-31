using System.Data.Common;
using Npgsql;

/// <summary>A skill attached to a user message or a queued message, as the transcript and the queue show it.</summary>
// Attachable: the skill can still be attached (active or shadow); false once it was retired. A deleted skill has no chip.
internal sealed record MessageSkillChip(Guid Id, string Title, string Origin, bool Attachable);

internal static class MessageSkillChips
{
    // The title of the skill's latest readable revision.
    internal static string TitleSql(string skill) => $"""
        COALESCE((SELECT r.document->>'title' FROM skill_revisions r WHERE r.skill_id={skill}.id AND r.body IS NOT NULL
            ORDER BY r.revision DESC LIMIT 1),'Skill')
        """;

    /// <summary>Rows (message id, skill id, title, origin, attachable) of the messages in <c>@messages</c>, in each message's
    /// order. A message delivered during a run
    /// (<see cref="DeliveredMessages"/>) has the skills it was sent with. They are attached to the run's input message, which
    /// shows only its own.</summary>
    private static readonly string MessagesSql = $"""
        SELECT a.message_id, k.id, {TitleSql("k")}, k.origin, k.status IN ('active','shadow'), a.ordinal AS position
        FROM message_skill_attachments a JOIN skills k ON k.id=a.skill_id AND k.owner_user_id=a.owner_user_id
        WHERE a.owner_user_id=@owner_user_id AND a.message_id=ANY(@messages)
          AND NOT EXISTS (
            SELECT 1 FROM conversation_input_appends part JOIN messages input ON input.id=part.message_id
            JOIN runs run ON run.id=input.run_id
            JOIN run_steering_requests request ON {DeliveredRequestSql} AND a.skill_id=ANY(request.skill_ids)
            WHERE part.message_id=a.message_id AND a.skill_id<>ALL(COALESCE(run.request_skill_ids,ARRAY[]::uuid[]))
              -- The queued message that became this turn has its skills on its own entry.
              AND NOT EXISTS (SELECT 1 FROM run_steering_requests own
                  WHERE own.conversation_id=input.conversation_id AND own.promoted_run_id=run.id AND a.skill_id=ANY(own.skill_ids)
                    AND NOT EXISTS (SELECT 1 FROM conversation_input_appends other
                        WHERE other.message_id=a.message_id AND other.receipt=own.request_id)))
        UNION ALL
        SELECT part.id, k.id, {TitleSql("k")}, k.origin, k.status IN ('active','shadow'), listed.position
        FROM conversation_input_appends part JOIN messages input ON input.id=part.message_id
        JOIN run_steering_requests request ON {DeliveredRequestSql}
        CROSS JOIN LATERAL unnest(request.skill_ids) WITH ORDINALITY listed(id, position)
        JOIN skills k ON k.id=listed.id AND k.owner_user_id=request.owner_user_id
        WHERE input.owner_user_id=@owner_user_id AND part.id=ANY(@messages)
        ORDER BY 1, position;
        """;

    /// <summary>
    /// Whether <see cref="MessagesSql"/> can find anything for the messages in <c>@messages</c> of <c>@conversation_id</c>. Most
    /// conversations have no skill on any message, and planning that statement costs more than reading the messages does.
    /// </summary>
    internal const string AnySql = """
        (EXISTS (SELECT 1 FROM message_skill_attachments WHERE message_id=ANY(@messages))
            OR EXISTS (SELECT 1 FROM run_steering_requests WHERE conversation_id=@conversation_id AND skill_ids<>'{}'))
        """;

    // The steering request a delivered part came from: of the part's run, or of the run before when it became this turn.
    private const string DeliveredRequestSql = """
        part.origin='user_steering' AND request.conversation_id=input.conversation_id AND request.request_id=part.receipt
            AND COALESCE(request.promoted_run_id,request.run_id)=input.run_id
        """;

    /// <summary>Rows (entry id, skill id, title, origin, attachable) for queued entries (<paramref name="from"/> names
    /// run_steering_requests as <c>s</c>): the skills each still names that can be attached (one retired or deleted
    /// since is left out, as it is when the entry is sent).</summary>
    internal static string QueuedSql(string from, string where) => $"""
        SELECT s.id, k.id, {TitleSql("k")}, k.origin, TRUE
        {from} CROSS JOIN LATERAL unnest(s.skill_ids) WITH ORDINALITY listed(id, position)
        JOIN skills k ON k.id=listed.id AND k.owner_user_id=s.owner_user_id AND k.status IN ('active','shadow')
        {where}
        ORDER BY s.id, listed.position;
        """;

    /// <summary>The chips of the given messages of one conversation; null when none has any (<see cref="AnySql"/>).</summary>
    internal static async Task<Dictionary<Guid, List<MessageSkillChip>>?> ReadForMessagesAsync(NpgsqlConnection connection, Guid owner,
        Guid conversation, Guid[] messages, CancellationToken cancellationToken)
    {
        await using (var any = new NpgsqlCommand($"SELECT {AnySql}", connection))
        {
            any.Parameters.AddWithValue("conversation_id", conversation);
            any.Parameters.AddWithValue("messages", messages);
            if (await any.ExecuteScalarAsync(cancellationToken) is not true) return null;
        }
        return await ReadPresentAsync(connection, owner, messages, cancellationToken);
    }

    /// <summary>The same, once <see cref="AnySql"/> said that there are some.</summary>
    internal static async Task<Dictionary<Guid, List<MessageSkillChip>>> ReadPresentAsync(NpgsqlConnection connection, Guid owner,
        Guid[] messages, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(MessagesSql, connection);
        command.Parameters.AddWithValue("owner_user_id", owner);
        command.Parameters.AddWithValue("messages", messages);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadAsync(reader, cancellationToken);
    }

    internal static async Task<Dictionary<Guid, List<MessageSkillChip>>> ReadAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, List<MessageSkillChip>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetGuid(0);
            if (!result.TryGetValue(key, out var list)) result[key] = list = [];
            list.Add(new(reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4)));
        }
        return result;
    }
}
