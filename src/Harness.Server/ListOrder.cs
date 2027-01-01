using System.Text.Json;
using Npgsql;

/// <summary>
/// A person's own order of a list (schema 76, docs/api.md "List order"): the account's chats, its projects, or the
/// conversations of one project. A list is ordered by latest activity until the person moves a row in it. The first move
/// writes the order it had then into <c>list_position</c>, and activity moves nothing any more. A row that came later has no
/// position and stands at its creation, on the same line of time, so it leads. A list has its own order as long as one of its
/// rows has a position: "Sort by latest activity" clears them.
/// </summary>
internal static class ListOrder
{
    internal const string SchemaSql = """
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS list_position timestamp with time zone;
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS list_position timestamp with time zone;
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS list_position timestamp with time zone;
        """;

    internal const string ChatsName = "chats";
    internal const string ProjectsName = "projects";

    /// <summary>The rows of a list, for <c>@owner</c> (and <c>@project</c>), and what places them.</summary>
    internal sealed record ListRows(
        string Table, string Key, string From, string Where, string Id, string Position, string Created, string Activity)
    {
        internal string OwnSql => $"EXISTS (SELECT 1 FROM {From} WHERE {Where} AND {Position} IS NOT NULL)";

        /// <summary>Where a row stands, the latest first; <paramref name="own"/> is whether the list has its own order.</summary>
        internal string PlaceSql(string own) => $"CASE WHEN {own} THEN COALESCE({Position}, {Created}) ELSE {Activity} END";
    }

    // No coding conversation (its project lists it), no scheduled job's own conversation and no subagent's.
    internal static readonly ListRows Chats = new("conversations", "id", "conversations c", """
        c.owner_user_id=@owner
          AND NOT EXISTS (SELECT 1 FROM coding_conversations coding WHERE coding.conversation_id=c.id)
          AND NOT EXISTS (SELECT 1 FROM cron_jobs job WHERE job.conversation_id=c.id)
          AND NOT EXISTS (SELECT 1 FROM team_members member WHERE member.conversation_id=c.id)
        """, "c.id", "c.list_position", "c.created_at", ConversationDirectory.LastActivitySql);

    // A chat that moved into the project joined its list then, whenever its last turn was.
    internal static readonly ListRows ProjectConversations = new("project_branches", "conversation_id",
        "project_branches b JOIN conversations c ON c.id=b.conversation_id",
        "b.project_id=@project AND b.owner_user_id=@owner AND b.source_conversation_id IS NULL",
        "b.conversation_id", "b.list_position", "b.created_at", $"GREATEST({ConversationDirectory.LastActivitySql}, b.created_at)");

    // A project without a conversation counts with its creation, as in the web's list.
    internal static readonly ListRows Projects = new("projects", "id", "projects p", "p.owner_user_id=@owner",
        "p.id", "p.list_position", "p.created_at", $"""
        COALESCE((SELECT max({ConversationDirectory.LastActivitySql}) FROM project_branches b JOIN conversations c ON c.id=b.conversation_id
            WHERE b.project_id=p.id AND b.owner_user_id=@owner AND b.source_conversation_id IS NULL), p.created_at)
        """);

    /// <summary>A place as the web reads it: microseconds since 1970, which a JavaScript number holds exactly.</summary>
    internal static long Microseconds(DateTime place) => (place.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    internal static void MapListOrder(this WebApplication app)
    {
        app.MapPut("/api/list-orders/{list}", MoveAsync);
        app.MapDelete("/api/list-orders/{list}", SortByActivityAsync);
    }

    /// <summary><c>Id</c> goes directly below <c>After</c>, or to the top when that is null.</summary>
    internal sealed record MoveRequest(Guid Id, Guid? After);

    /// <summary>The new places: the moved row's, and every row's when the whole list was written.</summary>
    internal sealed record MoveResponse(IReadOnlyDictionary<Guid, long> Positions);

    private static (ListRows Rows, Guid? Project)? Find(string list) => list switch
    {
        ChatsName => (Chats, null),
        ProjectsName => (Projects, null),
        _ => Guid.TryParseExact(list, "D", out var project) ? (ProjectConversations, project) : null
    };

    private static async Task<IResult> MoveAsync(string list, MoveRequest request, IConfiguration configuration, CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        if (Find(list) is not var (rows, project)) return Results.NotFound(new { error = "This list does not exist." });
        if (request.Id == request.After) return Results.BadRequest(new { error = "after must name another row of the list." });
        await using var ownerDb = await BeginAsync(configuration, identity, cancellationToken);
        var place = await PlaceAsync();
        if (!place.Listed) return Results.NotFound(new { error = "This entry is no longer in the list." });
        if (request.After is not null && place.Above is null)
            return Results.Conflict(new { error = "The list has changed. Try again." });
        var positions = new Dictionary<Guid, long>();
        var written = !place.Own || !place.HasRoom;
        if (written)
        {
            await WriteOutAsync();
            place = await PlaceAsync();
        }
        var position = place.Between();
        positions[request.Id] = Microseconds(position);
        await using (var move = Command($"UPDATE {rows.Table} SET list_position=@position WHERE {rows.Key}=@id"))
        {
            move.Parameters.AddWithValue("id", request.Id);
            move.Parameters.AddWithValue("position", position);
            await move.ExecuteNonQueryAsync(cancellationToken);
        }
        await NotifyAsync(ownerDb, written ? new { owner = identity.User.Id, change = "reordered", list }
            : new { owner = identity.User.Id, change = "moved", list, item = request.Id, position = positions[request.Id] }, cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
        return Results.Ok(new MoveResponse(positions));

        NpgsqlCommand Command(string sql) => For(ownerDb, identity.User.Id, project, sql);

        // Places in the list as it is without the moved row. One that predates creation times (schema 21) stands at the start of time.
        async Task<Place> PlaceAsync()
        {
            await using var command = Command($"""
                WITH mode AS (SELECT {rows.OwnSql} AS own), listed AS MATERIALIZED (
                    SELECT {rows.Id} AS id, COALESCE({rows.PlaceSql("mode.own")}, 'epoch') AS place FROM mode CROSS JOIN {rows.From} WHERE {rows.Where})
                SELECT mode.own, EXISTS (SELECT 1 FROM listed WHERE id=@id), above.place,
                       (SELECT below.place FROM listed below WHERE below.id<>@id AND (below.place, below.id) < (above.place, above.id)
                        ORDER BY below.place DESC, below.id DESC LIMIT 1),
                       (SELECT max(place) FROM listed WHERE id<>@id), clock_timestamp()
                FROM mode LEFT JOIN listed above ON above.id=@after;
                """);
            command.Parameters.AddWithValue("id", request.Id);
            command.Parameters.Add(new NpgsqlParameter<Guid?>("after", request.After));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return new(reader.GetBoolean(0), reader.GetBoolean(1), Time(reader, 2), Time(reader, 3), Time(reader, 4), reader.GetDateTime(5));
        }

        // The order as it is, a second between two rows, up to where it began: what is created later still leads.
        async Task WriteOutAsync()
        {
            await using var command = Command($"""
                WITH mode AS (SELECT {rows.OwnSql} AS own), listed AS (
                    SELECT {rows.Id} AS id, COALESCE({rows.PlaceSql("mode.own")}, 'epoch') AS place FROM mode CROSS JOIN {rows.From} WHERE {rows.Where}),
                placed AS (SELECT id, max(place) OVER () - (row_number() OVER (ORDER BY place DESC, id DESC) - 1) * interval '1 second' AS position FROM listed)
                UPDATE {rows.Table} target SET list_position=placed.position FROM placed WHERE target.{rows.Key}=placed.id
                RETURNING placed.id, placed.position;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) positions[reader.GetGuid(0)] = Microseconds(reader.GetDateTime(1));
        }
    }

    /// <summary>"Sort by latest activity": the list has no order of its own any more. Again on such a list, it changes nothing.</summary>
    private static async Task<IResult> SortByActivityAsync(string list, IConfiguration configuration, CurrentIdentity identity, CancellationToken cancellationToken)
    {
        if (Find(list) is not var (rows, project)) return Results.NotFound(new { error = "This list does not exist." });
        await using var ownerDb = await BeginAsync(configuration, identity, cancellationToken);
        await using (var clear = For(ownerDb, identity.User.Id, project, $"""
            UPDATE {rows.Table} target SET list_position=NULL
            FROM (SELECT {rows.Id} AS id FROM {rows.From} WHERE {rows.Where} AND {rows.Position} IS NOT NULL) placed WHERE target.{rows.Key}=placed.id;
            """))
            if (await clear.ExecuteNonQueryAsync(cancellationToken) == 0) return Results.NoContent();
        await NotifyAsync(ownerDb, new { owner = identity.User.Id, change = "reordered", list }, cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>The rows around the new place. <c>Top</c> is the first row's place and <c>Now</c> the database's clock.</summary>
    private readonly record struct Place(bool Own, bool Listed, DateTime? Above, DateTime? Below, DateTime? Top, DateTime Now)
    {
        // PostgreSQL's times have microseconds: after some twenty moves into the same gap of a second none is left between.
        internal bool HasRoom => Above is not { } above || Below is not { } below || (above - below).Ticks >= 2 * TimeSpan.TicksPerMicrosecond;

        // At the top: now, as if it had just been created. At the end: a second below the last row.
        internal DateTime Between() => Above is not { } above ? Top is { } top && top >= Now ? top.AddMicroseconds(1) : Now
            : Below is not { } below ? above.AddSeconds(-1)
            : below.AddMicroseconds((above - below).Ticks / TimeSpan.TicksPerMicrosecond / 2);
    }

    // One change of an owner's lists at a time, so each finds the places that the one before it wrote. A conversation that some
    // long transaction holds makes this fail soon rather than wait: the page puts the row back and says so.
    private static async Task<OwnerTransaction> BeginAsync(IConfiguration configuration, CurrentIdentity identity, CancellationToken cancellationToken)
    {
        var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken);
        try
        {
            await using var command = For(ownerDb, identity.User.Id, null,
                "SET LOCAL lock_timeout='5s'; SELECT pg_advisory_xact_lock(hashtextextended('harness-list-order:' || @owner::text, 0));");
            await command.ExecuteNonQueryAsync(cancellationToken);
            return ownerDb;
        }
        catch
        {
            await ownerDb.DisposeAsync();
            throw;
        }
    }

    private static NpgsqlCommand For(OwnerTransaction ownerDb, Guid owner, Guid? project, string sql)
    {
        var command = new NpgsqlCommand(sql, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        if (project is { } id) command.Parameters.AddWithValue("project", id);
        return command;
    }

    // Delivered at the commit, in the order of the commits, to every open page (ConversationDirectoryListener).
    private static async Task NotifyAsync(OwnerTransaction ownerDb, object notice, CancellationToken cancellationToken)
    {
        await using var notify = new NpgsqlCommand("SELECT pg_notify(@channel, @notice)", ownerDb.Connection, ownerDb.Transaction);
        notify.Parameters.AddWithValue("channel", ConversationDirectory.Channel);
        notify.Parameters.AddWithValue("notice", JsonSerializer.Serialize(notice));
        await notify.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DateTime? Time(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
}
