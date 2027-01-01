using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

/// <summary>
/// A position in the conversation list's order (the latest place first: the newest activity, or the person's own order,
/// <see cref="ListOrder"/>; conversations without a time last; then the ID), not a capability: every read stays owner-scoped,
/// and the position of a deleted conversation stays a valid one.
/// </summary>
internal readonly partial record struct ConversationListCursor(DateTime? Place, Guid ConversationId)
{
    internal const int MaxLength = 64;

    [GeneratedRegex("^(n|0|-?[1-9][0-9]{0,18})\\.([0-9a-f]{32})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    internal string Format() => string.Create(CultureInfo.InvariantCulture,
        $"{(Place is { } at ? ListOrder.Microseconds(at).ToString(CultureInfo.InvariantCulture) : "n")}.{ConversationId:N}");

    internal static bool TryParse(string? value, out ConversationListCursor cursor)
    {
        cursor = default;
        if (value is null || value.Length > MaxLength) return false;
        var match = Shape().Match(value);
        if (!match.Success) return false;
        var id = Guid.ParseExact(match.Groups[2].ValueSpan, "N");
        if (match.Groups[1].ValueSpan is "n")
        {
            cursor = new(null, id);
            return true;
        }
        // PostgreSQL timestamps have microsecond resolution; positions DateTime cannot hold are refused.
        if (!long.TryParse(match.Groups[1].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var microseconds)
            || microseconds > (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / 10
            || microseconds < (DateTime.MinValue.Ticks - DateTime.UnixEpoch.Ticks) / 10) return false;
        cursor = new(new DateTime(DateTime.UnixEpoch.Ticks + microseconds * 10, DateTimeKind.Utc), id);
        return true;
    }
}

/// <summary>
/// <c>GET /api/conversations</c>: the conversation list the web shows for all of the caller's agents. It has two forms.
/// A page (<c>limit</c>, <c>before</c>, <c>agentId</c>) lists chats, newest activity first or in the person's own order
/// (<see cref="ListOrder.Chats"/>): no coding conversations (their project lists them), no scheduled job's own conversation
/// and no subagent's. A read by ID (<c>ids</c>) returns any of the
/// caller's conversations, whatever their kind, so a page can follow a link or one live change without reading the list
/// again; an ID it does not return no longer exists for this caller.
/// </summary>
internal static class ConversationListEndpoints
{
    internal const int DefaultPageSize = 50;
    internal const int MaxPageSize = 100;
    internal const int MaxIds = 50;

    internal sealed record ConversationList(IReadOnlyList<FeatureEndpoints.ConversationResponse> Conversations, string? NextCursor);

    // What both forms read of a conversation before the rest is joined to it, for those rows only. Joining conversations
    // to their own IDs instead made PostgreSQL scan the owner's conversations once per listed row (row-level security
    // hides how few match): 81 ms instead of 34 for 100 of 5,000.
    private const string ConversationColumns =
        "c.id, c.owner_user_id, c.agent_id, c.title, c.provider_id, c.selected_model, c.reasoning_effort, c.created_at, c.branched_from_conversation_id";

    // The ten columns of ReadConversationResponse, then the list's own.
    private static string ListSql(string conversations) => $"""
        SELECT c.id, c.owner_user_id, c.agent_id, c.title, c.provider_id, p.name,
               c.selected_model, c.reasoning_effort, cc.project_id, t.parent_conversation_id,
               CASE WHEN c.own_order THEN {ConversationDirectory.LastActivitySql} ELSE c.place END,
               c.created_at, {ChannelChatterEndpoints.ChatterConversationSql}, c.cron_job_id,
               CASE WHEN c.own_order AND cc.project_id IS NULL AND t.parent_conversation_id IS NULL AND c.cron_job_id IS NULL THEN c.place END,
               {ConversationOrigin.ColumnsSql("c")}
        FROM ({conversations}) c
        INNER JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
        LEFT JOIN coding_conversations cc ON cc.conversation_id=c.id
        LEFT JOIN team_members t ON t.conversation_id=c.id
        ORDER BY c.place DESC NULLS LAST, c.id DESC;
        """;

    // Where a chat stands in the list, from here: the list's own order is one lookup, before the rows. OFFSET 0 keeps the
    // probe of a conversation's newest run from being repeated for each comparison with the position.
    private static readonly string PlacedConversationsSql = $"""
        FROM (SELECT {ListOrder.Chats.OwnSql} AS own_order OFFSET 0) mode
        CROSS JOIN conversations c
        CROSS JOIN LATERAL (SELECT {ListOrder.Chats.PlaceSql("mode.own_order")} AS place OFFSET 0) placed
        """;

    internal static void MapConversationList(this WebApplication app) => app.MapGet("/api/conversations", ListAsync);

    private static async Task<IResult> ListAsync(int? limit, string? before, Guid? agentId, string? ids,
        IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("Postgres")!;
        if (ids is not null)
        {
            if (limit is not null || before is not null || agentId is not null)
                return Results.BadRequest(new { error = "ids is read on its own, without limit, before or agentId." });
            return ParseIds(ids) is { } wanted
                ? Results.Ok(new ConversationList(await ReadAsync(connectionString, currentIdentity.User.Id, wanted, cancellationToken), null))
                : Results.BadRequest(new { error = $"ids must name 1 to {MaxIds} conversation IDs, separated by commas." });
        }
        if (limit is < 1 or > MaxPageSize)
            return Results.BadRequest(new { error = $"limit must be between 1 and {MaxPageSize}." });
        ConversationListCursor? position = null;
        if (before is not null)
        {
            if (!ConversationListCursor.TryParse(before, out var parsed))
                return Results.BadRequest(new { error = "before is not a position of this list." });
            position = parsed;
        }
        return Results.Ok(await PageAsync(connectionString, currentIdentity.User.Id, agentId, position, limit ?? DefaultPageSize, cancellationToken));
    }

    private static Guid[]? ParseIds(string value)
    {
        // 36 characters each and a comma between: a longer text cannot be a valid list.
        if (value.Length is 0 or > MaxIds * 37) return null;
        var ids = new HashSet<Guid>();
        foreach (var part in value.Split(','))
        {
            if (!Guid.TryParseExact(part, "D", out var id)) return null;
            ids.Add(id);
        }
        return ids.Count <= MaxIds ? [.. ids] : null;
    }

    internal static async Task<ConversationList> PageAsync(string connectionString, Guid owner, Guid? agentId,
        ConversationListCursor? before, int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(PageSql(agentId is not null, before), ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("limit", limit + 1);
        if (agentId is { } agent) command.Parameters.AddWithValue("agent", agent);
        if (before is { } position)
        {
            command.Parameters.AddWithValue("id", position.ConversationId);
            if (position.Place is { } at) command.Parameters.AddWithValue("at", at);
        }
        var conversations = await ReadRowsAsync(command, cancellationToken);
        if (conversations.Count <= limit) return new(conversations, null);
        // The extra row only proves that there are more.
        conversations.RemoveAt(limit);
        var last = conversations[^1];
        return new(conversations, new ConversationListCursor(last.Position is { } own ? DateTime.UnixEpoch.AddMicroseconds(own) : last.LastActivityAt, last.Id).Format());
    }

    // The page comes first, from the owner's conversations and each one's newest run: one index probe each, 34 ms for
    // 5,000 conversations with 50,000 runs, so the list needs no stored time. In the person's own order it needs no run.
    internal static string PageSql(bool oneAgent, ConversationListCursor? before) => ListSql($"""
        SELECT {ConversationColumns}, placed.place, mode.own_order, NULL::uuid AS cron_job_id
        {PlacedConversationsSql}
        WHERE {ListOrder.Chats.Where}{(oneAgent ? " AND c.agent_id=@agent" : "")}
          {before switch
    {
        null => "",
        { Place: null } => "AND placed.place IS NULL AND c.id < @id",
        _ => "AND (placed.place IS NULL OR (placed.place, c.id) < (@at, @id))"
    }}
        ORDER BY placed.place DESC NULLS LAST, c.id DESC
        LIMIT @limit
        """);

    internal static async Task<List<FeatureEndpoints.ConversationResponse>> ReadAsync(string connectionString, Guid owner, Guid[] ids,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(ListSql($"""
            SELECT {ConversationColumns}, placed.place, mode.own_order,
                   (SELECT job.id FROM cron_jobs job WHERE job.conversation_id=c.id) AS cron_job_id
            {PlacedConversationsSql}
            WHERE c.owner_user_id=@owner AND c.id=ANY(@ids)
            """), ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("ids", ids);
        return await ReadRowsAsync(command, cancellationToken);
    }

    private static async Task<List<FeatureEndpoints.ConversationResponse>> ReadRowsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var conversations = new List<FeatureEndpoints.ConversationResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            conversations.Add(FeatureEndpoints.ReadConversationResponse(reader) with
            {
                LastActivityAt = reader.IsDBNull(10) ? null : reader.GetDateTime(10),
                CreatedAt = reader.IsDBNull(11) ? null : reader.GetDateTime(11),
                ChannelChatter = reader.GetBoolean(12),
                CronJobId = reader.IsDBNull(13) ? null : reader.GetGuid(13),
                Position = reader.IsDBNull(14) ? null : ListOrder.Microseconds(reader.GetDateTime(14)),
                BranchedFrom = ConversationOrigin.Read(reader, 15),
            });
        return conversations;
    }
}
