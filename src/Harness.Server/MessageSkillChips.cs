using System.Data.Common;

/// <summary>A skill attached to a user message or a queued message, as the transcript and the queue show it.</summary>
internal sealed record MessageSkillChip(Guid Id, string Title, string Origin);

internal static class MessageSkillChips
{
    // The title of the skill's latest readable revision.
    private static string TitleSql(string skill) => $"""
        COALESCE((SELECT r.document->>'title' FROM skill_revisions r WHERE r.skill_id={skill}.id AND r.body IS NOT NULL
            ORDER BY r.revision DESC LIMIT 1),'Skill')
        """;

    /// <summary>Rows (message id, skill id, title, origin) of the messages <paramref name="messageFilter"/> selects
    /// (an expression over <c>a.message_id</c>), in each message's order.</summary>
    internal static string MessagesSql(string messageFilter) => $"""
        SELECT a.message_id, k.id, {TitleSql("k")}, k.origin
        FROM message_skill_attachments a JOIN skills k ON k.id=a.skill_id AND k.owner_user_id=a.owner_user_id
        WHERE a.owner_user_id=@owner_user_id AND {messageFilter}
        ORDER BY a.message_id, a.ordinal;
        """;

    /// <summary>Rows (entry id, skill id, title, origin) for queued entries (<paramref name="from"/> names
    /// run_steering_requests as <c>s</c>): the skills each still names that can be attached (one retired or deleted
    /// since is left out, as it is when the entry is sent).</summary>
    internal static string QueuedSql(string from, string where) => $"""
        SELECT s.id, k.id, {TitleSql("k")}, k.origin
        {from} CROSS JOIN LATERAL unnest(s.skill_ids) WITH ORDINALITY listed(id, position)
        JOIN skills k ON k.id=listed.id AND k.owner_user_id=s.owner_user_id AND k.status IN ('active','shadow')
        {where}
        ORDER BY s.id, listed.position;
        """;

    internal static async Task<Dictionary<Guid, List<MessageSkillChip>>> ReadAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, List<MessageSkillChip>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetGuid(0);
            if (!result.TryGetValue(key, out var list)) result[key] = list = [];
            list.Add(new(reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
        }
        return result;
    }
}
