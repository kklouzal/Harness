using Npgsql;
using NpgsqlTypes;

/// <summary>What a model call was for. The stored code and its kind are fixed by <see cref="ProviderCallContract"/>.</summary>
internal enum ProviderCallPurpose
{
    Chat,
    Subagent,
    Cron,
    SideQuestion,
    Compaction,
    ToolCompaction,
    // Stored rows only: no call has these purposes any more.
    GoalLedger,
    GoalSummary,
    SkillLearning,
    Dreaming,
    MemoryConsolidation,
    MemoryCurator,
    ActiveMemory,
    ActiveMemoryCalibration,
    FeedbackCuration
}

/// <summary>
/// The account a model call is counted against and what it was for. Background work carries the account it ran for
/// (its "system" usage), never the shared provider's owner, which is null for shared providers.
/// </summary>
internal sealed record ProviderCallAttribution(Guid OwnerUserId, ProviderCallPurpose Purpose)
{
    internal static ProviderCallAttribution For(Guid ownerUserId, ProviderCallPurpose purpose) =>
        ownerUserId == Guid.Empty || !Enum.IsDefined(purpose)
            ? throw new ArgumentException("A provider call attribution needs an account and a defined purpose.")
            : new(ownerUserId, purpose);
}

internal enum ProviderCallOutcome { Succeeded, Failed, Cancelled }

/// <summary>Token counts as the provider reported them; input includes the cached and cache-write parts.</summary>
internal sealed record ProviderCallTokens(long Input, long Output, long? CachedInput, long? CacheWriteInput)
{
    internal static ProviderCallTokens? From(HarnessTurnUsage? usage) =>
        usage is { PromptTokens: long input, CompletionTokens: long output }
            ? new(input, output, usage.CachedPromptTokens, usage.CacheWritePromptTokens)
            : null;

    internal static ProviderCallTokens? From(HarnessTextUsage? usage) =>
        usage is null ? null : new(usage.PromptTokens, usage.CompletionTokens, usage.CachedPromptTokens, usage.CacheWritePromptTokens);
}

internal sealed record ProviderCallObservation(
    ProviderCallAttribution Attribution,
    ProviderConfig Provider,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    ProviderCallOutcome Outcome,
    ProviderCallTokens? Tokens,
    HarnessProviderMetrics? Metrics);

internal static class ProviderCallContract
{
    internal const int RawRetentionDays = 90;
    internal const int MaximumPricePerMillion = 1_000_000;

    internal static readonly IReadOnlyDictionary<ProviderCallPurpose, (string Code, bool System)> Purposes =
        new Dictionary<ProviderCallPurpose, (string, bool)>
        {
            [ProviderCallPurpose.Chat] = ("chat", false),
            [ProviderCallPurpose.Subagent] = ("subagent", false),
            [ProviderCallPurpose.Cron] = ("cron", false),
            [ProviderCallPurpose.SideQuestion] = ("side_question", false),
            [ProviderCallPurpose.Compaction] = ("compaction", true),
            [ProviderCallPurpose.ToolCompaction] = ("tool_compaction", true),
            [ProviderCallPurpose.GoalLedger] = ("goal_ledger", true),
            [ProviderCallPurpose.GoalSummary] = ("goal_summary", true),
            [ProviderCallPurpose.SkillLearning] = ("skill_learning", true),
            [ProviderCallPurpose.Dreaming] = ("dreaming", true),
            [ProviderCallPurpose.MemoryConsolidation] = ("memory_consolidation", true),
            [ProviderCallPurpose.MemoryCurator] = ("memory_curator", true),
            [ProviderCallPurpose.ActiveMemory] = ("active_memory", true),
            [ProviderCallPurpose.ActiveMemoryCalibration] = ("active_memory_calibration", true),
            [ProviderCallPurpose.FeedbackCuration] = ("feedback_curation", true),
        };

    internal static string Code(ProviderCallPurpose purpose) => Purposes[purpose].Code;

    internal static readonly IReadOnlySet<string> SystemCodes =
        Purposes.Values.Where(value => value.System).Select(value => value.Code).ToHashSet(StringComparer.Ordinal);

    internal static string PurposeSqlList => string.Join(", ", Purposes.Values.Select(value => $"'{value.Code}'"));
    internal static string SystemPurposeSqlList => string.Join(", ", SystemCodes.Order(StringComparer.Ordinal).Select(code => $"'{code}'"));

    internal static string Code(ProviderCallOutcome outcome) => outcome switch
    {
        ProviderCallOutcome.Succeeded => "succeeded",
        ProviderCallOutcome.Failed => "failed",
        ProviderCallOutcome.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    /// <summary>
    /// The phase rates one call is charted by. A provider's own rate wins over the same call's phase average; prefill
    /// counts only the input it processed (not cached), so a fully cached prompt has no prefill rate.
    /// </summary>
    internal static (double? Prefill, double? Decode, double? FirstToken) Rates(ProviderCallTokens? tokens, HarnessProviderMetrics? metrics)
    {
        if (metrics is null) return (null, null, null);
        long? uncached = tokens is null ? null : tokens.Input - (tokens.CachedInput ?? 0) - (tokens.CacheWriteInput ?? 0);
        var prefill = uncached is > 0
            ? metrics.InputTokensPerSecond ?? metrics.DerivedInputTokensPerSecond
                ?? ProviderTelemetryContract.PhaseAverage(uncached.Value, metrics.InputProcessingMilliseconds)
            : null;
        var decode = tokens is { Output: > 0 } || tokens is null
            ? metrics.OutputTokensPerSecond ?? metrics.DerivedOutputTokensPerSecond
                ?? (tokens is null ? null : ProviderTelemetryContract.PhaseAverage(tokens.Output, metrics.GenerationMilliseconds))
                ?? metrics.OverallOutputTokensPerSecond
            : null;
        return (Finite(prefill), Finite(decode), Finite(metrics.TimeToFirstTokenMilliseconds ?? metrics.ClientTimeToFirstTokenMilliseconds));
    }

    private static double? Finite(double? value) => value is double number && double.IsFinite(number) && number >= 0 ? number : null;
}

/// <summary>
/// Writes one <c>provider_calls</c> row and folds it into its <c>provider_usage_hourly</c> summary, in the owner's own
/// transaction and one statement (docs/usage.md). Usage statistics are diagnostics beside the call, not part of its
/// outcome: a failed write is logged with the call's identity and never changes what the caller sees. The write runs
/// after the call, without the call's cancellation, so a cancelled call is counted too; it is bounded by its own timeout.
/// </summary>
internal sealed class ProviderCallRecorder(IConfiguration configuration, ILogger<ProviderCallRecorder> logger, TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    internal DateTimeOffset Now() => _clock.GetUtcNow();

    // Rows the database refuses (a bad count, a stale purpose list) are as visible as a lost connection: both are logged.
    internal async Task RecordAsync(ProviderCallObservation call)
    {
        try
        {
            using var timeout = new CancellationTokenSource(WriteTimeout, _clock);
            // Read per write: a host without the database (some test hosts) still builds the adapters, and logs here.
            var connectionString = configuration.GetConnectionString("Postgres")
                ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
            await WriteAsync(connectionString, call, timeout.Token);
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception,
                "Usage statistics could not record a {Purpose} call to provider {ProviderId} for account {OwnerUserId}",
                ProviderCallContract.Code(call.Attribution.Purpose), call.Provider.Id, call.Attribution.OwnerUserId);
        }
    }

    /// <summary>
    /// Runs one provider call and counts it against <paramref name="attribution"/>: the provider's own usage and timings
    /// on success (<paramref name="read"/>), and on failure the usage the failure carries (a cut-off stream, a refused
    /// reply or submission, a native turn's last reported usage). A call without an attribution still runs; that it was
    /// not counted is logged. The caller's result and exception are returned unchanged. The write of a succeeded call goes to
    /// <paramref name="beside"/>, when given, instead of being waited for; it never fails.
    /// </summary>
    internal async Task<T> ObserveAsync<T>(ProviderConfig provider, ProviderCallAttribution? attribution, string operation,
        Func<Task<T>> call, Func<T, (ProviderCallTokens?, HarnessProviderMetrics?)> read, CancellationToken cancellationToken,
        Func<ProviderCallTokens?>? lastReported = null, Action<Task>? beside = null)
    {
        if (attribution is null)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                "Usage statistics did not count a {Operation} call to provider {ProviderId}: the caller gave no attribution",
                operation, provider.Id);
            return await call();
        }
        var started = Now();
        T result;
        try
        {
            result = await call();
        }
        catch (Exception exception)
        {
            var (tokens, metrics) = exception switch
            {
                IHarnessCompletionLimitFailure limit => (ProviderCallTokens.From(limit.Usage), limit.ProviderMetrics),
                ProviderTextCompletionException rejected => (ProviderCallTokens.From(rejected.Usage), null),
                ProviderFunctionSubmissionException submission => (ProviderCallTokens.From(submission.Usage), null),
                _ => ((ProviderCallTokens?)null, (HarnessProviderMetrics?)null)
            };
            tokens ??= lastReported?.Invoke();
            var outcome = exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? ProviderCallOutcome.Cancelled : ProviderCallOutcome.Failed;
            await RecordAsync(new(attribution, provider, started, Now(), outcome, tokens, metrics));
            throw;
        }
        var (resultTokens, resultMetrics) = read(result);
        var write = RecordAsync(new(attribution, provider, started, Now(), ProviderCallOutcome.Succeeded, resultTokens, resultMetrics));
        if (beside is null) await write;
        else beside(write);
        return result;
    }

    internal const string WriteSql = $"""
        WITH price AS (
            SELECT price_input_per_million AS input, price_cached_input_per_million AS cached,
                   price_cache_write_input_per_million AS cache_write, price_output_per_million AS output
            FROM providers WHERE id = @provider_id AND price_input_per_million IS NOT NULL
        ), call AS (
            INSERT INTO provider_calls (owner_user_id, started_at, completed_at, purpose, provider_id, provider_name,
                provider_type, provider_model, outcome, input_tokens, cached_input_tokens, cache_write_input_tokens,
                output_tokens, queue_ms, ttft_ms, prefill_ms, decode_ms, prefill_tps, decode_tps, cost_usd)
            SELECT @owner, @started_at, @completed_at, @purpose, @provider_id, @provider_name, @provider_type, @provider_model,
                @outcome, @input, @cached, @cache_write, @output, @queue_ms, @ttft_ms, @prefill_ms, @decode_ms,
                @prefill_tps, @decode_tps,
                CASE WHEN @input IS NULL OR price.input IS NULL THEN NULL
                    ELSE ((@input - COALESCE(@cached, 0) - COALESCE(@cache_write, 0)) * price.input
                        + COALESCE(@cached, 0) * price.cached + COALESCE(@cache_write, 0) * price.cache_write
                        + @output * price.output) / 1000000 END
            FROM (SELECT) one LEFT JOIN price ON TRUE
            RETURNING *
        )
        INSERT INTO provider_usage_hourly AS h (owner_user_id, bucket_start, purpose, provider_id, provider_name, provider_type,
            provider_model, calls, failed_calls, cancelled_calls, uncounted_calls, input_tokens, cached_input_tokens,
            cache_write_input_tokens, output_tokens, unpriced_calls, cost_usd,
            prefill_tps_count, prefill_tps_sum, prefill_tps_min, prefill_tps_max,
            decode_tps_count, decode_tps_sum, decode_tps_min, decode_tps_max,
            ttft_ms_count, ttft_ms_sum, ttft_ms_min, ttft_ms_max, last_completed_at)
        SELECT owner_user_id, date_trunc('hour', completed_at, 'UTC'), purpose, provider_id, provider_name, provider_type,
            provider_model, 1, (outcome = 'failed')::int, (outcome = 'cancelled')::int, (input_tokens IS NULL)::int,
            COALESCE(input_tokens, 0), COALESCE(cached_input_tokens, 0), COALESCE(cache_write_input_tokens, 0),
            COALESCE(output_tokens, 0), (cost_usd IS NULL)::int, COALESCE(cost_usd, 0),
            (prefill_tps IS NOT NULL)::int, COALESCE(prefill_tps, 0), prefill_tps, prefill_tps,
            (decode_tps IS NOT NULL)::int, COALESCE(decode_tps, 0), decode_tps, decode_tps,
            (ttft_ms IS NOT NULL)::int, COALESCE(ttft_ms, 0), ttft_ms, ttft_ms, completed_at
        FROM call
        ON CONFLICT (owner_user_id, bucket_start, purpose, provider_id, provider_name, provider_type, provider_model) DO UPDATE SET
            calls = h.calls + 1, failed_calls = h.failed_calls + EXCLUDED.failed_calls,
            cancelled_calls = h.cancelled_calls + EXCLUDED.cancelled_calls,
            uncounted_calls = h.uncounted_calls + EXCLUDED.uncounted_calls,
            input_tokens = h.input_tokens + EXCLUDED.input_tokens,
            cached_input_tokens = h.cached_input_tokens + EXCLUDED.cached_input_tokens,
            cache_write_input_tokens = h.cache_write_input_tokens + EXCLUDED.cache_write_input_tokens,
            output_tokens = h.output_tokens + EXCLUDED.output_tokens,
            unpriced_calls = h.unpriced_calls + EXCLUDED.unpriced_calls, cost_usd = h.cost_usd + EXCLUDED.cost_usd,
            prefill_tps_count = h.prefill_tps_count + EXCLUDED.prefill_tps_count,
            prefill_tps_sum = h.prefill_tps_sum + EXCLUDED.prefill_tps_sum,
            prefill_tps_min = LEAST(h.prefill_tps_min, EXCLUDED.prefill_tps_min),
            prefill_tps_max = GREATEST(h.prefill_tps_max, EXCLUDED.prefill_tps_max),
            decode_tps_count = h.decode_tps_count + EXCLUDED.decode_tps_count,
            decode_tps_sum = h.decode_tps_sum + EXCLUDED.decode_tps_sum,
            decode_tps_min = LEAST(h.decode_tps_min, EXCLUDED.decode_tps_min),
            decode_tps_max = GREATEST(h.decode_tps_max, EXCLUDED.decode_tps_max),
            ttft_ms_count = h.ttft_ms_count + EXCLUDED.ttft_ms_count,
            ttft_ms_sum = h.ttft_ms_sum + EXCLUDED.ttft_ms_sum,
            ttft_ms_min = LEAST(h.ttft_ms_min, EXCLUDED.ttft_ms_min),
            ttft_ms_max = GREATEST(h.ttft_ms_max, EXCLUDED.ttft_ms_max),
            last_completed_at = GREATEST(h.last_completed_at, EXCLUDED.last_completed_at);
        """;

    internal static async Task WriteAsync(string connectionString, ProviderCallObservation call, CancellationToken cancellationToken)
    {
        var tokens = call.Tokens;
        var metrics = call.Metrics;
        var (prefill, decode, firstToken) = ProviderCallContract.Rates(tokens, metrics);
        var completed = call.CompletedAt < call.StartedAt ? call.StartedAt : call.CompletedAt;
        await using var scope = await OwnerDb.ScopeAsync(connectionString, call.Attribution.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(WriteSql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", call.Attribution.OwnerUserId);
        command.Parameters.AddWithValue("started_at", call.StartedAt.UtcDateTime);
        command.Parameters.AddWithValue("completed_at", completed.UtcDateTime);
        command.Parameters.AddWithValue("purpose", ProviderCallContract.Code(call.Attribution.Purpose));
        command.Parameters.AddWithValue("provider_id", call.Provider.Id);
        command.Parameters.AddWithValue("provider_name", call.Provider.Name);
        command.Parameters.AddWithValue("provider_type", call.Provider.Type);
        command.Parameters.AddWithValue("provider_model", call.Provider.Model);
        command.Parameters.AddWithValue("outcome", ProviderCallContract.Code(call.Outcome));
        Add(command, "input", NpgsqlDbType.Bigint, tokens?.Input);
        Add(command, "output", NpgsqlDbType.Bigint, tokens?.Output);
        Add(command, "cached", NpgsqlDbType.Bigint, tokens?.CachedInput);
        Add(command, "cache_write", NpgsqlDbType.Bigint, tokens?.CacheWriteInput);
        Add(command, "queue_ms", NpgsqlDbType.Double, metrics?.QueueTimeMilliseconds);
        Add(command, "ttft_ms", NpgsqlDbType.Double, firstToken);
        Add(command, "prefill_ms", NpgsqlDbType.Double, metrics?.InputProcessingMilliseconds);
        Add(command, "decode_ms", NpgsqlDbType.Double, metrics?.GenerationMilliseconds);
        Add(command, "prefill_tps", NpgsqlDbType.Double, prefill);
        Add(command, "decode_tps", NpgsqlDbType.Double, decode);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);
    }

    private static void Add<T>(NpgsqlCommand command, string name, NpgsqlDbType type, T? value) where T : struct =>
        command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value is T known ? known : DBNull.Value });
}
