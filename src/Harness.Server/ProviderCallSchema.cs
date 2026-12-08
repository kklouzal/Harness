/// <summary>
/// Schema 56: provider usage statistics (docs/usage.md). One <c>provider_calls</c> row per model call, kept
/// <see cref="ProviderCallContract.RawRetentionDays"/> days, and <c>provider_usage_hourly</c>, the same calls summed per
/// owner, UTC hour, purpose and provider snapshot, kept for as long as the account exists. Both are written in one
/// statement (<see cref="ProviderCallRecorder"/>), so a summary never counts a call its raw row does not hold. A
/// provider's optional prices (USD per million tokens) fix each call's cost when it is recorded.
/// </summary>
internal static class ProviderCallSchema
{
    private const string RateColumns = """
        prefill_tps_count integer NOT NULL DEFAULT 0 CHECK (prefill_tps_count >= 0),
        prefill_tps_sum double precision NOT NULL DEFAULT 0 CHECK (prefill_tps_sum >= 0),
        prefill_tps_min double precision CHECK (prefill_tps_min >= 0),
        prefill_tps_max double precision CHECK (prefill_tps_max >= 0),
        decode_tps_count integer NOT NULL DEFAULT 0 CHECK (decode_tps_count >= 0),
        decode_tps_sum double precision NOT NULL DEFAULT 0 CHECK (decode_tps_sum >= 0),
        decode_tps_min double precision CHECK (decode_tps_min >= 0),
        decode_tps_max double precision CHECK (decode_tps_max >= 0),
        ttft_ms_count integer NOT NULL DEFAULT 0 CHECK (ttft_ms_count >= 0),
        ttft_ms_sum double precision NOT NULL DEFAULT 0 CHECK (ttft_ms_sum >= 0),
        ttft_ms_min double precision CHECK (ttft_ms_min >= 0),
        ttft_ms_max double precision CHECK (ttft_ms_max >= 0),
        """;

    internal static readonly string Sql = $$"""
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS price_input_per_million numeric;
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS price_cached_input_per_million numeric;
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS price_cache_write_input_per_million numeric;
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS price_output_per_million numeric;
        DO $usage_pricing$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'providers'::regclass
                AND conname = 'providers_pricing_check') THEN
                ALTER TABLE providers ADD CONSTRAINT providers_pricing_check CHECK (
                    (price_input_per_million IS NULL AND price_cached_input_per_million IS NULL
                        AND price_cache_write_input_per_million IS NULL AND price_output_per_million IS NULL)
                    OR (price_input_per_million BETWEEN 0 AND {{ProviderCallContract.MaximumPricePerMillion}}
                        AND price_cached_input_per_million BETWEEN 0 AND {{ProviderCallContract.MaximumPricePerMillion}}
                        AND price_cache_write_input_per_million BETWEEN 0 AND {{ProviderCallContract.MaximumPricePerMillion}}
                        AND price_output_per_million BETWEEN 0 AND {{ProviderCallContract.MaximumPricePerMillion}}));
            END IF;
        END $usage_pricing$;

        -- No foreign key to providers: a call keeps the provider it used after that provider is renamed or deleted.
        CREATE TABLE IF NOT EXISTS provider_calls (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            started_at timestamptz NOT NULL,
            completed_at timestamptz NOT NULL,
            purpose text NOT NULL CONSTRAINT provider_calls_purpose_check
                CHECK (purpose IN ({{ProviderCallContract.PurposeSqlList}})),
            provider_id uuid NOT NULL,
            provider_name text NOT NULL CHECK (char_length(provider_name) BETWEEN 1 AND 100),
            provider_type text NOT NULL CHECK (char_length(provider_type) BETWEEN 1 AND 100),
            provider_model text NOT NULL CHECK (char_length(provider_model) BETWEEN 1 AND 500),
            outcome text NOT NULL CHECK (outcome IN ('succeeded', 'failed', 'cancelled')),
            input_tokens bigint CHECK (input_tokens >= 0),
            cached_input_tokens bigint CHECK (cached_input_tokens >= 0),
            cache_write_input_tokens bigint CHECK (cache_write_input_tokens >= 0),
            output_tokens bigint CHECK (output_tokens >= 0),
            queue_ms double precision CHECK (queue_ms >= 0),
            ttft_ms double precision CHECK (ttft_ms >= 0),
            prefill_ms double precision CHECK (prefill_ms >= 0),
            decode_ms double precision CHECK (decode_ms >= 0),
            prefill_tps double precision CHECK (prefill_tps >= 0),
            decode_tps double precision CHECK (decode_tps >= 0),
            cost_usd numeric CHECK (cost_usd >= 0),
            CONSTRAINT provider_calls_time_check CHECK (completed_at >= started_at),
            -- Counts are known together (input and output) or not at all; the cache parts are within input.
            CONSTRAINT provider_calls_tokens_check CHECK (
                (input_tokens IS NULL AND output_tokens IS NULL AND cached_input_tokens IS NULL
                    AND cache_write_input_tokens IS NULL AND cost_usd IS NULL)
                OR (input_tokens IS NOT NULL AND output_tokens IS NOT NULL
                    AND COALESCE(cached_input_tokens, 0) + COALESCE(cache_write_input_tokens, 0) <= input_tokens))
        );
        CREATE INDEX IF NOT EXISTS provider_calls_owner_completed_idx ON provider_calls (owner_user_id, completed_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS provider_calls_completed_idx ON provider_calls (completed_at DESC, id DESC);

        CREATE TABLE IF NOT EXISTS provider_usage_hourly (
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            bucket_start timestamptz NOT NULL CONSTRAINT provider_usage_hourly_bucket_check
                CHECK (extract(epoch FROM bucket_start) % 3600 = 0),
            purpose text NOT NULL CONSTRAINT provider_usage_hourly_purpose_check
                CHECK (purpose IN ({{ProviderCallContract.PurposeSqlList}})),
            provider_id uuid NOT NULL,
            provider_name text NOT NULL,
            provider_type text NOT NULL,
            provider_model text NOT NULL,
            calls bigint NOT NULL CHECK (calls >= 1),
            failed_calls bigint NOT NULL CHECK (failed_calls >= 0),
            cancelled_calls bigint NOT NULL CHECK (cancelled_calls >= 0),
            uncounted_calls bigint NOT NULL CHECK (uncounted_calls >= 0),
            input_tokens bigint NOT NULL CHECK (input_tokens >= 0),
            cached_input_tokens bigint NOT NULL CHECK (cached_input_tokens >= 0),
            cache_write_input_tokens bigint NOT NULL CHECK (cache_write_input_tokens >= 0),
            output_tokens bigint NOT NULL CHECK (output_tokens >= 0),
            unpriced_calls bigint NOT NULL CHECK (unpriced_calls >= 0),
            cost_usd numeric NOT NULL CHECK (cost_usd >= 0),
            {{RateColumns}}
            last_completed_at timestamptz NOT NULL,
            CONSTRAINT provider_usage_hourly_counts_check CHECK (
                failed_calls + cancelled_calls <= calls AND uncounted_calls <= calls AND unpriced_calls <= calls),
            PRIMARY KEY (owner_user_id, bucket_start, purpose, provider_id, provider_name, provider_type, provider_model)
        );
        CREATE INDEX IF NOT EXISTS provider_usage_hourly_bucket_idx ON provider_usage_hourly (bucket_start);
        """;
}
