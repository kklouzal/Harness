using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Usage statistics read models (docs/usage.md). Every report reads the hourly
/// summaries for its totals and charts and the per-call rows only for its recent calls. A person reads their own
/// usage in their own transaction; an Administrator reads another account's or the whole Harness through the
/// usage tables' Administrator read policy, in the Administrator's own transaction. The reports hold counts, timings,
/// prices and provider names: never conversation content.
/// </summary>
internal static partial class UsageReportEndpoints
{
    internal const int MaximumSpanDays = 400;
    internal const int MaximumHourBucketDays = 7;
    internal const int MaximumRecentCalls = 100;

    internal static void MapUsageReports(this WebApplication app)
    {
        app.MapGet("/api/usage", ReadOwnAsync);
        app.MapGet("/api/admin/usage", ReadAdministratorAsync).RequireAdministrator();
        app.MapGet("/api/admin/usage/users", ReadUsersAsync).RequireAdministrator();
    }

    internal sealed record ReportQuery(DateTime From, DateTime To, string Bucket, string TimeZone);

    [GeneratedRegex("^[A-Za-z0-9_+\\-/]{1,64}\\z")]
    private static partial Regex TimeZoneName();

    /// <summary>The report's range, bucket and zone, or why they are refused.</summary>
    internal static ReportQuery? ParseQuery(string? from, string? to, string? bucket, string? timeZone, bool requireBucket, out string? error)
    {
        error = null;
        if (!TryInstant(from, out var start) || !TryInstant(to, out var end))
        {
            error = "from and to must be ISO-8601 instants.";
            return null;
        }
        if (start >= end || end - start > TimeSpan.FromDays(MaximumSpanDays))
        {
            error = $"from must be before to, at most {MaximumSpanDays} days apart.";
            return null;
        }
        bucket ??= requireBucket ? null : "day";
        if (bucket is not ("hour" or "day" or "week"))
        {
            error = "bucket must be hour, day or week.";
            return null;
        }
        if (bucket == "hour" && end - start > TimeSpan.FromDays(MaximumHourBucketDays))
        {
            error = $"Hour buckets cover at most {MaximumHourBucketDays} days.";
            return null;
        }
        timeZone ??= "UTC";
        if (!TimeZoneName().IsMatch(timeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
        {
            error = "tz must be an IANA time zone name.";
            return null;
        }
        return new(start, end, bucket, timeZone);
    }

    private static bool TryInstant(string? value, out DateTime instant)
    {
        instant = default;
        if (string.IsNullOrWhiteSpace(value) || !DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        instant = parsed.UtcDateTime;
        return true;
    }

    private static string ConnectionString(IConfiguration configuration) => configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    private static async Task<IResult> ReadOwnAsync(HttpContext httpContext, IConfiguration configuration, CurrentIdentity identity,
        ProviderAdapterCatalog adapters, string? from, string? to, string? bucket, string? tz, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        if (ParseQuery(from, to, bucket, tz, requireBucket: true, out var error) is not { } query) return Results.BadRequest(new { error });
        var subject = new { kind = "self", userId = (Guid?)identity.User.Id, displayName = (string?)identity.User.DisplayName };
        return await ReportAsync(ConnectionString(configuration), identity, identity.User.Id, query, subject, adapters, cancellationToken);
    }

    private static async Task<IResult> ReadAdministratorAsync(HttpContext httpContext, IConfiguration configuration, CurrentIdentity identity,
        string? from, string? to, string? bucket, string? tz, Guid? user, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        if (ParseQuery(from, to, bucket, tz, requireBucket: true, out var error) is not { } query) return Results.BadRequest(new { error });
        var connectionString = ConnectionString(configuration);
        object subject;
        if (user is { } userId)
        {
            await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
            await using var command = new NpgsqlCommand("SELECT display_name FROM users WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", userId);
            if (await command.ExecuteScalarAsync(cancellationToken) is not string displayName)
                return Results.NotFound(new { error = "Account not found." });
            subject = new { kind = "user", userId = (Guid?)userId, displayName = (string?)displayName };
        }
        else subject = new { kind = "harness", userId = (Guid?)null, displayName = (string?)null };
        return await ReportAsync(connectionString, identity, user, query, subject, null, cancellationToken);
    }

    private const string TotalsSql = """
        COALESCE(SUM(h.calls), 0)::bigint, COALESCE(SUM(h.failed_calls), 0)::bigint, COALESCE(SUM(h.cancelled_calls), 0)::bigint,
        COALESCE(SUM(h.uncounted_calls), 0)::bigint, COALESCE(SUM(h.input_tokens), 0)::bigint,
        COALESCE(SUM(h.cached_input_tokens), 0)::bigint, COALESCE(SUM(h.cache_write_input_tokens), 0)::bigint,
        COALESCE(SUM(h.output_tokens), 0)::bigint, COALESCE(SUM(h.unpriced_calls), 0)::bigint,
        COALESCE(SUM(h.cost_usd), 0)::double precision
        """;
    private const int TotalsColumns = 10;

    private static string StatSql(string name) =>
        $"COALESCE(SUM(h.{name}_count), 0)::bigint, COALESCE(SUM(h.{name}_sum), 0)::double precision, MIN(h.{name}_min), MAX(h.{name}_max)";
    private const int StatColumns = 4;
    private static readonly string StatsSql = $"{StatSql("prefill_tps")}, {StatSql("decode_tps")}, {StatSql("ttft_ms")}";

    // The summaries of one subject within the range. Hour rows are UTC hours: a range resolves to the hours it touches.
    private const string RowsSql = """
        FROM provider_usage_hourly h
        WHERE h.bucket_start >= date_trunc('hour', @from, 'UTC') AND h.bucket_start < @to
          AND (@owner::uuid IS NULL OR h.owner_user_id = @owner)
        """;

    private static async Task<IResult> ReportAsync(string connectionString, CurrentIdentity identity, Guid? owner, ReportQuery query,
        object subject, ProviderAdapterCatalog? pricingCatalog, CancellationToken cancellationToken)
    {
        // One snapshot, so a call recorded while this reads is in every part of the report or in none.
        await using var scope = await OwnerDb.ScopeAsync(connectionString, identity.User.Id, cancellationToken, System.Data.IsolationLevel.RepeatableRead);
        var systemKind = $"h.purpose IN ({ProviderCallContract.SystemPurposeSqlList})";
        Dictionary<string, object?>? totals = null;
        await using (var command = Command($"SELECT {TotalsSql} {RowsSql}", scope, owner, query))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            totals = Totals(reader, 0);
        }

        var byProvider = new List<Dictionary<string, object?>>();
        await using (var command = Command($"""
            SELECT h.provider_id, h.provider_name, h.provider_type, h.provider_model, {TotalsSql}, {StatsSql}
            {RowsSql}
            GROUP BY h.provider_id, h.provider_name, h.provider_type, h.provider_model
            ORDER BY SUM(h.input_tokens + h.output_tokens) DESC, h.provider_name, h.provider_model
            """, scope, owner, query))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = Totals(reader, 4);
                row["providerId"] = reader.GetGuid(0);
                row["providerName"] = reader.GetString(1);
                row["providerType"] = reader.GetString(2);
                row["model"] = reader.GetString(3);
                AddStats(row, reader, 4 + TotalsColumns);
                byProvider.Add(row);
            }

        var byPurpose = new List<Dictionary<string, object?>>();
        await using (var command = Command($"""
            SELECT h.purpose, {TotalsSql}
            {RowsSql}
            GROUP BY h.purpose
            ORDER BY SUM(h.input_tokens + h.output_tokens) DESC, h.purpose
            """, scope, owner, query))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = Totals(reader, 1);
                var purpose = reader.GetString(0);
                row["purpose"] = purpose;
                row["kind"] = Kind(purpose);
                byPurpose.Add(row);
            }

        // Day and week buckets start at local midnight in the requested zone (weeks on Monday, ISO); hours stay UTC.
        var bucketSql = query.Bucket == "hour"
            ? "h.bucket_start"
            : $"(date_trunc('{query.Bucket}', h.bucket_start AT TIME ZONE @tz) AT TIME ZONE @tz)";
        var series = new List<Dictionary<string, object?>>();
        await using (var command = Command($"""
            SELECT {bucketSql} AS bucket, h.provider_id, {systemKind} AS system, {TotalsSql}, {StatsSql}
            {RowsSql}
            GROUP BY 1, 2, 3
            ORDER BY 1, 2, 3
            """, scope, owner, query))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = Totals(reader, 3);
                row["bucketStart"] = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc);
                row["providerId"] = reader.GetGuid(1);
                row["kind"] = reader.GetBoolean(2) ? "system" : "user";
                AddStats(row, reader, 3 + TotalsColumns);
                series.Add(row);
            }

        var recentCalls = new List<object>();
        await using (var command = Command($"""
            SELECT completed_at, extract(epoch FROM completed_at - started_at)::double precision * 1000, purpose, provider_id,
                   provider_name, provider_model, outcome, input_tokens, cached_input_tokens, cache_write_input_tokens,
                   output_tokens, queue_ms, ttft_ms, prefill_ms, decode_ms, prefill_tps, decode_tps, cost_usd::double precision
            FROM provider_calls
            WHERE completed_at >= @from AND completed_at < @to AND (@owner::uuid IS NULL OR owner_user_id = @owner)
            ORDER BY completed_at DESC, id DESC
            LIMIT {MaximumRecentCalls}
            """, scope, owner, query))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var purpose = reader.GetString(2);
                recentCalls.Add(new
                {
                    completedAt = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                    durationMs = reader.GetDouble(1),
                    purpose,
                    kind = Kind(purpose),
                    providerId = reader.GetGuid(3),
                    providerName = reader.GetString(4),
                    model = reader.GetString(5),
                    outcome = reader.GetString(6),
                    inputTokens = NullableField<long>(reader, 7),
                    cachedInputTokens = NullableField<long>(reader, 8),
                    cacheWriteInputTokens = NullableField<long>(reader, 9),
                    outputTokens = NullableField<long>(reader, 10),
                    queueMs = NullableField<double>(reader, 11),
                    ttftMs = NullableField<double>(reader, 12),
                    prefillMs = NullableField<double>(reader, 13),
                    decodeMs = NullableField<double>(reader, 14),
                    prefillTps = NullableField<double>(reader, 15),
                    decodeTps = NullableField<double>(reader, 16),
                    costUsd = NullableField<double>(reader, 17)
                });
            }

        List<object>? pricing = null;
        if (pricingCatalog is not null)
        {
            pricing = [];
            var administrator = identity.User.Role == AccountRoles.Administrator;
            await using var command = new NpgsqlCommand("""
                SELECT id, name, type, model, owner_user_id IS NULL, price_input_per_million::double precision,
                       price_cached_input_per_million::double precision, price_cache_write_input_per_million::double precision,
                       price_output_per_million::double precision
                FROM providers
                WHERE (owner_user_id IS NULL OR owner_user_id = @owner) AND retiring_at IS NULL
                ORDER BY owner_user_id NULLS FIRST, display_order, id
                """, scope.Connection, scope.Transaction);
            command.Parameters.AddWithValue("owner", identity.User.Id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // Only kinds that generate text are counted, so only those take a price.
                if (!pricingCatalog.TryGetDescriptor(reader.GetString(2), out var descriptor)
                    || (descriptor.Capabilities & (ProviderCapabilities.Chat | ProviderCapabilities.TextCompletion)) == 0) continue;
                var shared = reader.GetBoolean(4);
                pricing.Add(new
                {
                    providerId = reader.GetGuid(0),
                    providerName = reader.GetString(1),
                    providerType = reader.GetString(2),
                    model = reader.GetString(3),
                    shared,
                    canEdit = !shared || administrator,
                    pricing = reader.IsDBNull(5) ? null : new
                    {
                        inputPerMillion = reader.GetDouble(5),
                        cachedInputPerMillion = reader.GetDouble(6),
                        cacheWriteInputPerMillion = reader.GetDouble(7),
                        outputPerMillion = reader.GetDouble(8)
                    }
                });
            }
        }
        await scope.CommitAsync(cancellationToken);
        return Results.Ok(new
        {
            from = query.From,
            to = query.To,
            bucket = query.Bucket,
            timeZone = query.TimeZone,
            rawRetentionDays = ProviderCallContract.RawRetentionDays,
            subject,
            totals,
            byProvider,
            byPurpose,
            series,
            recentCalls,
            pricing
        });
    }

    private static async Task<IResult> ReadUsersAsync(HttpContext httpContext, IConfiguration configuration, CurrentIdentity identity,
        string? from, string? to, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        if (ParseQuery(from, to, null, null, requireBucket: false, out var error) is not { } query) return Results.BadRequest(new { error });
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString(configuration), identity.User.Id, cancellationToken);
        var users = new List<Dictionary<string, object?>>();
        await using (var command = new NpgsqlCommand($"""
            SELECT u.id, u.display_name,
                   COALESCE(SUM(h.calls) FILTER (WHERE h.purpose IN ({ProviderCallContract.SystemPurposeSqlList})), 0)::bigint,
                   MAX(h.last_completed_at), {TotalsSql}
            FROM users u
            LEFT JOIN provider_usage_hourly h ON h.owner_user_id = u.id
                AND h.bucket_start >= date_trunc('hour', @from, 'UTC') AND h.bucket_start < @to
            GROUP BY u.id, u.display_name
            ORDER BY COALESCE(SUM(h.input_tokens + h.output_tokens), 0) DESC, u.display_name, u.id
            """, scope.Connection, scope.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = query.From });
            command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = query.To });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = Totals(reader, 4);
                row["userId"] = reader.GetGuid(0);
                row["displayName"] = reader.GetString(1);
                row["systemCalls"] = reader.GetInt64(2);
                row["lastCallAt"] = reader.IsDBNull(3) ? null : DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc);
                users.Add(row);
            }
        }
        await scope.CommitAsync(cancellationToken);
        return Results.Ok(new { users });
    }

    private static NpgsqlCommand Command(string sql, OwnerTransaction scope, Guid? owner, ReportQuery query)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = query.From });
        command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = query.To });
        command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlDbType.Uuid) { Value = owner is { } id ? id : DBNull.Value });
        if (sql.Contains("@tz", StringComparison.Ordinal)) command.Parameters.AddWithValue("tz", query.TimeZone);
        return command;
    }

    private static string Kind(string purpose) => ProviderCallContract.SystemCodes.Contains(purpose) ? "system" : "user";

    private static Dictionary<string, object?> Totals(NpgsqlDataReader reader, int first) => new()
    {
        ["calls"] = reader.GetInt64(first),
        ["failedCalls"] = reader.GetInt64(first + 1),
        ["cancelledCalls"] = reader.GetInt64(first + 2),
        ["uncountedCalls"] = reader.GetInt64(first + 3),
        ["inputTokens"] = reader.GetInt64(first + 4),
        ["cachedInputTokens"] = reader.GetInt64(first + 5),
        ["cacheWriteInputTokens"] = reader.GetInt64(first + 6),
        ["outputTokens"] = reader.GetInt64(first + 7),
        ["unpricedCalls"] = reader.GetInt64(first + 8),
        ["costUsd"] = reader.GetDouble(first + 9),
    };

    private static void AddStats(Dictionary<string, object?> row, NpgsqlDataReader reader, int first)
    {
        row["prefillTps"] = Stat(reader, first);
        row["decodeTps"] = Stat(reader, first + StatColumns);
        row["ttftMs"] = Stat(reader, first + 2 * StatColumns);
    }

    private static object? Stat(NpgsqlDataReader reader, int first)
    {
        var count = reader.GetInt64(first);
        if (count == 0) return null;
        return new { min = reader.GetDouble(first + 2), max = reader.GetDouble(first + 3), mean = reader.GetDouble(first + 1) / count, count };
    }

    private static T? NullableField<T>(NpgsqlDataReader reader, int ordinal) where T : struct =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<T>(ordinal);
}
