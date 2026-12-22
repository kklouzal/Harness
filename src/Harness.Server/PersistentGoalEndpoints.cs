using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal static class PersistentGoalEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxPageBytes = 524_288;

    internal static void MapPersistentGoals(this WebApplication app)
    {
        app.MapGet("/api/conversations/{conversationId:guid}/goals", ListAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/goals/{goalId:guid}/history", HistoryAsync);
    }

    private static async Task<IResult> ListAsync(Guid conversationId, Guid? runId, string? after,
        string? state, int? limit, IConfiguration configuration, CurrentIdentity identity, CancellationToken token)
    {
        if ((limit ?? 25) is < 1 or > 50 || state is not (null or "all" or "active" or "paused" or "satisfied" or "cancelled")
            || !TryCursor(after, out var cursor) || cursor?.GoalId is not null)
            return Results.BadRequest(new { error = "Invalid goal page: limit must be 1–50, with a valid state and cursor." });
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, token);
        var connection = ownerDb.Connection;
        var scope = await ResolveScopeAsync(connection, identity.User.Id, conversationId, runId, token);
        if (scope is null) return Results.NotFound(new { error = "Goal scope not found." });
        if (cursor is not null && cursor.ScopeId != scope)
            return Results.Conflict(new { error = "The selected occurrence changed. Reload goal history." });
        await using var command = new NpgsqlCommand("""
            WITH RECURSIVE page AS MATERIALIZED (
                SELECT id,alias,parent_id,payload FROM goal_nodes
                WHERE scope_id=@scope AND alias>@after AND (@state='all' OR state=@state)
                ORDER BY alias LIMIT @limit
            ), ancestry AS (
                SELECT id AS root_id,id,parent_id,payload,1 AS depth FROM page
                UNION ALL
                SELECT ancestry.root_id,parent.id,parent.parent_id,parent.payload,ancestry.depth+1
                FROM ancestry INNER JOIN goal_nodes parent ON parent.scope_id=@scope AND parent.id=ancestry.parent_id
                WHERE ancestry.depth<@maximum_depth
            ), bindings AS MATERIALIZED (
                SELECT ancestry.root_id,ancestry.id AS owner_id,detail.value AS detail
                FROM ancestry
                CROSS JOIN LATERAL jsonb_array_elements_text(ancestry.payload->'constraintRefs') reference
                CROSS JOIN LATERAL (
                    SELECT payload FROM goal_nodes
                    WHERE scope_id=@scope AND payload @> jsonb_build_object('details',
                        jsonb_build_array(jsonb_build_object('id',reference.value)))
                ) bound
                CROSS JOIN LATERAL jsonb_array_elements(bound.payload->'details') detail
                WHERE detail.value->>'id'=reference.value AND detail.value->>'kind'='constraint'
            )
            SELECT page.alias,page.payload::text,parent.alias,
                COALESCE((SELECT jsonb_object_agg(target.id::text,'g'||target.alias::text)
                    FROM goal_nodes target WHERE target.scope_id=@scope AND target.id IN (
                        SELECT (detail->>'relatedGoalId')::uuid FROM jsonb_array_elements(page.payload->'details') detail
                        WHERE NOT COALESCE((detail->>'retracted')::boolean,false)
                          AND detail->>'relatedGoalId' IS NOT NULL)), '{}'::jsonb)::text,
                COALESCE((SELECT jsonb_agg('d'||(detail->>'alias')) FROM bindings
                    WHERE root_id=page.id AND owner_id=page.id
                      AND NOT COALESCE((detail->>'retracted')::boolean,false)), '[]'::jsonb)::text,
                EXISTS(SELECT 1 FROM ancestry WHERE root_id=page.id
                    AND jsonb_path_exists(payload, '$.details[*] ? (@.kind == "constraint" && @.retracted == false && @.supportPending == true)'))
                OR EXISTS(SELECT 1 FROM bindings WHERE root_id=page.id
                    AND NOT COALESCE((detail->>'retracted')::boolean,false)
                    AND COALESCE((detail->>'supportPending')::boolean,false)) AS inherited_pending
            FROM page LEFT JOIN goal_nodes parent ON parent.scope_id=@scope AND parent.id=page.parent_id
            ORDER BY page.alias;
            """, connection);
        command.Parameters.AddWithValue("scope", scope.Value);
        command.Parameters.AddWithValue("maximum_depth", PersistentGoalLedgerContract.MaximumDepth);
        command.Parameters.AddWithValue("after", cursor?.Position ?? 0);
        command.Parameters.AddWithValue("state", state ?? "all");
        command.Parameters.AddWithValue("limit", (limit ?? 25) + 1);
        await using var reader = await command.ExecuteReaderAsync(token);
        var goals = new List<GoalLedgerGoal>();
        long last = 0;
        var bytes = 0;
        var more = false;
        while (await reader.ReadAsync(token))
        {
            var payload = reader.GetString(1);
            var goal = JsonSerializer.Deserialize<PersistentGoal>(payload, Json)
                ?? throw new InvalidOperationException("Stored goal payload is empty.");
            var projected = Project(goal, reader.IsDBNull(2) ? null : reader.GetInt64(2),
                JsonSerializer.Deserialize<Dictionary<Guid, string>>(reader.GetString(3), Json)!,
                JsonSerializer.Deserialize<string[]>(reader.GetString(4), Json)!, reader.GetBoolean(5));
            var size = JsonSerializer.SerializeToUtf8Bytes(projected, Json).Length;
            if (size > MaxPageBytes)
                return TooLarge("A stored goal is larger than one page of goals can hold.");
            if (goals.Count == (limit ?? 25) || goals.Count > 0 && bytes + size > MaxPageBytes)
            {
                more = true;
                break;
            }
            goals.Add(projected);
            bytes += size;
            last = reader.GetInt64(0);
        }
        return Results.Ok(new
        {
            scopeId = scope,
            goals,
            nextCursor = more ? Encode(new Cursor(scope.Value, last, null)) : null
        });
    }

    private static IResult TooLarge(string error) => Results.Json(new { error }, statusCode: StatusCodes.Status500InternalServerError);

    private static async Task<IResult> HistoryAsync(Guid conversationId, Guid goalId, Guid? runId,
        string? after, int? limit, IConfiguration configuration, CurrentIdentity identity, CancellationToken token)
    {
        if ((limit ?? 10) is < 1 or > 50 || !TryCursor(after, out var cursor)
            || cursor is not null && cursor.GoalId != goalId)
            return Results.BadRequest(new { error = "Invalid goal-history page or cursor." });
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, token);
        var connection = ownerDb.Connection;
        // A node lookup owns its historical scope; it must not silently switch
        // to the latest scheduled occurrence when no run selector was supplied.
        await using var find = new NpgsqlCommand("""
            SELECT CASE WHEN count(*)=1 THEN (array_agg(node.scope_id))[1] END FROM goal_nodes node
            INNER JOIN execution_scopes scope ON scope.id=node.scope_id
            WHERE node.id=@goal AND scope.owner_user_id=@owner AND scope.conversation_id=@conversation
              AND (@run IS NULL OR scope.id=(SELECT execution_scope_id FROM runs
                  WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation));
            """, connection);
        find.Parameters.AddWithValue("goal", goalId);
        find.Parameters.AddWithValue("owner", identity.User.Id);
        find.Parameters.AddWithValue("conversation", conversationId);
        find.Parameters.AddWithValue("run", NpgsqlDbType.Uuid, (object?)runId ?? DBNull.Value);
        if (await find.ExecuteScalarAsync(token) is not Guid scopeId)
            return Results.NotFound(new { error = "Goal not found." });
        if (cursor is not null && cursor.ScopeId != scopeId)
            return Results.BadRequest(new { error = "The history cursor belongs to another goal scope." });
        await using var command = new NpgsqlCommand("""
            SELECT revision,changed_at,observation_id,payload::text FROM goal_history
            WHERE scope_id=@scope AND goal_id=@goal AND revision>@after
            ORDER BY revision LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("scope", scopeId);
        command.Parameters.AddWithValue("goal", goalId);
        command.Parameters.AddWithValue("after", cursor?.Position ?? 0);
        command.Parameters.AddWithValue("limit", (limit ?? 10) + 1);
        await using var reader = await command.ExecuteReaderAsync(token);
        var revisions = new List<object>();
        var bytes = 0;
        long last = 0;
        var more = false;
        while (await reader.ReadAsync(token))
        {
            var payload = reader.GetString(3);
            var revision = reader.GetInt64(0);
            var item = new
            {
                revision = revision.ToString(CultureInfo.InvariantCulture),
                changedAt = reader.GetDateTime(1),
                observationId = reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2),
                goal = JsonSerializer.Deserialize<JsonElement>(payload, Json)
            };
            var size = JsonSerializer.SerializeToUtf8Bytes(item, Json).Length;
            if (size > MaxPageBytes)
                return TooLarge("A stored revision of this goal is larger than one page of its history can hold.");
            if (revisions.Count == (limit ?? 10) || revisions.Count > 0 && bytes + size > MaxPageBytes)
            {
                more = true;
                break;
            }
            last = revision;
            revisions.Add(item);
            bytes += size;
        }
        return Results.Ok(new
        {
            scopeId,
            goalId,
            revisions,
            nextCursor = more ? Encode(new Cursor(scopeId, last, goalId)) : null
        });
    }

    private static GoalLedgerGoal Project(PersistentGoal goal, long? parentAlias,
        IReadOnlyDictionary<Guid, string> relatedGoals, IReadOnlyList<string> constraints, bool inheritedPending) => new(goal.Outcome, goal.State,
        goal.Details.Where(detail => !detail.Retracted)
            .Select(detail => new GoalLedgerDetail(detail.Kind, detail.Text)
            {
                Id = detail.Id,
                SupportPending = detail.SupportPending,
                DetailRef = "d" + detail.Alias.ToString(CultureInfo.InvariantCulture),
                RelatedGoalRef = detail.RelatedGoalId is { } related ? relatedGoals[related] : null
            }).ToArray())
        {
            Id = goal.Id,
            GoalRef = "g" + goal.Alias.ToString(CultureInfo.InvariantCulture),
            ParentId = goal.ParentId,
            ParentRef = parentAlias is { } alias ? "g" + alias.ToString(CultureInfo.InvariantCulture) : null,
            ConstraintRefs = constraints,
            SupportPending = goal.SupportPending || inheritedPending
                || goal.Details.Any(detail => !detail.Retracted && detail.SupportPending)
        };

    private static async Task<Guid?> ResolveScopeAsync(NpgsqlConnection connection, Guid owner,
        Guid conversation, Guid? run, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT id FROM execution_scopes WHERE id={ExecutionScopes.ContextSelectionSql}
              AND kind<>'legacy_unknown';
            """, connection);
        command.Parameters.AddWithValue("owner_user_id", owner);
        command.Parameters.AddWithValue("conversation_id", conversation);
        command.Parameters.AddWithValue("scope_run", NpgsqlDbType.Uuid, (object?)run ?? DBNull.Value);
        return await command.ExecuteScalarAsync(token) is Guid scope ? scope : null;
    }

    private sealed record Cursor(Guid ScopeId, long Position, Guid? GoalId);
    private static string Encode(Cursor cursor) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
        new { cursor.ScopeId, position = cursor.Position.ToString(CultureInfo.InvariantCulture), cursor.GoalId }, Json));

    private static bool TryCursor(string? text, out Cursor? cursor)
    {
        cursor = null;
        if (text is null) return true;
        if (text.Length is 0 or > 512) return false;
        try
        {
            using var json = JsonDocument.Parse(Convert.FromBase64String(text));
            var root = json.RootElement;
            if (!root.TryGetProperty("scopeId", out var scope) || !scope.TryGetGuid(out var scopeId)
                || !root.TryGetProperty("position", out var position) || position.ValueKind != JsonValueKind.String
                || !long.TryParse(position.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value < 1 || !root.TryGetProperty("goalId", out var goal)) return false;
            Guid? goalId = null;
            if (goal.ValueKind != JsonValueKind.Null)
            {
                if (!goal.TryGetGuid(out var parsed)) return false;
                goalId = parsed;
            }
            cursor = new(scopeId, value, goalId);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
