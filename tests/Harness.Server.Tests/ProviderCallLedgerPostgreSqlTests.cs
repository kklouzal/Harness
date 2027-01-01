using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Usage statistics through the database and the API (docs/usage.md): one call row and its hourly summary per call, costs
// fixed by the price at the time, owner-only writes and reads with an Administrator's read of everyone's, the reports and
// the price endpoint's authority, and raw retention that keeps the summaries. Each test has its own schema, because an
// Administrator reads every account's usage.
public sealed class ProviderCallLedgerPostgreSqlTests
{
    private sealed record Accounts(string Cs, CurrentUser Alice, CurrentUser Bob, CurrentUser Admin, Guid SharedProvider);

    private static async Task<Accounts> AccountsAsync(PrivatePostgresSchema schema)
    {
        var cs = schema.ConnectionString;
        var admin = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"usage-admin-{Guid.NewGuid():N}", "Ada Admin"));
        var alice = await TestDatabase.ProvisionAsync(cs, $"usage-alice-{Guid.NewGuid():N}", "Alice");
        var bob = await TestDatabase.ProvisionAsync(cs, $"usage-bob-{Guid.NewGuid():N}", "Bob");
        await ExecuteAsync(cs, "UPDATE users SET role='User' WHERE id IN (@alice, @bob)", ("alice", alice.Id), ("bob", bob.Id));
        var provider = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order,
                price_input_per_million, price_cached_input_per_million, price_cache_write_input_per_million, price_output_per_million)
            VALUES (@id, NULL, 'Priced vLLM', 'vllm', 'http://provider.invalid/priced/', 'priced-model', 30, TRUE,
                (SELECT COALESCE(max(display_order), -1) + 1 FROM providers WHERE owner_user_id IS NULL), 1, 0.1, 1.25, 2)
            """, ("id", provider));
        return new(cs, alice with { Role = AccountRoles.User }, bob with { Role = AccountRoles.User }, admin, provider);
    }

    private static ProviderConfig Provider(Guid id, string name = "Priced vLLM", string model = "priced-model") =>
        new(id, null, name, ProviderTypes.Vllm, new Uri("http://provider.invalid/priced/"), model,
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

    private static ProviderCallObservation Call(Guid owner, ProviderCallPurpose purpose, ProviderConfig provider, DateTimeOffset at,
        ProviderCallOutcome outcome, ProviderCallTokens? tokens, HarnessProviderMetrics? metrics = null) =>
        new(ProviderCallAttribution.For(owner, purpose), provider, at.AddSeconds(-11), at, outcome, tokens, metrics);

    private static Task<T> AsOwnerAsync<T>(string cs, Guid owner, string sql, params (string Name, object Value)[] values) =>
        AsOwnerAsync(cs, owner, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync())!;
        });

    private static async Task<T> AsOwnerAsync<T>(string cs, Guid owner, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work)
    {
        await using var scope = await OwnerDb.BeginAsync(cs, owner, CancellationToken.None);
        var result = await work(scope.Connection, scope.Transaction);
        await scope.CommitAsync(CancellationToken.None);
        return result;
    }

    private static string Range(DateTimeOffset from, DateTimeOffset to, string bucket = "hour") =>
        $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}&bucket={bucket}&tz=UTC";

    [PostgreSqlFact]
    public async Task CallsFoldIntoHourlySummariesWithCostsFixedWhenRecordedAndOwnerScopedReads()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, bob, admin, providerId) = await AccountsAsync(schema);
        var provider = Provider(providerId);
        var hour = new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, 0, 0, TimeSpan.Zero)
            .AddHours(-1);

        // 600k uncached input at $1, 400k cached at $0.10 and 500k output at $2 per million: $1.64.
        await ProviderCallRecorder.WriteAsync(cs, Call(alice.Id, ProviderCallPurpose.Chat, provider, hour.AddMinutes(5),
            ProviderCallOutcome.Succeeded, new(1_000_000, 500_000, 400_000, null),
            new HarnessProviderMetrics(InputProcessingMilliseconds: 1_000, GenerationMilliseconds: 10_000, TimeToFirstTokenMilliseconds: 1_200)), token);
        // A failed call with no usage: counted, uncounted and unpriced.
        await ProviderCallRecorder.WriteAsync(cs, Call(alice.Id, ProviderCallPurpose.Chat, provider, hour.AddMinutes(6),
            ProviderCallOutcome.Failed, null), token);
        // A later price applies to later calls only.
        await ExecuteAsync(cs, "UPDATE providers SET price_output_per_million=4 WHERE id=@id", ("id", providerId));
        await ProviderCallRecorder.WriteAsync(cs, Call(alice.Id, ProviderCallPurpose.Chat, provider, hour.AddMinutes(7),
            ProviderCallOutcome.Succeeded, new(100, 1_000_000, null, null),
            new HarnessProviderMetrics(OutputTokensPerSecond: 20, GenerationMilliseconds: 1)), token);
        // Background work for Alice, and Bob's own chat.
        await ProviderCallRecorder.WriteAsync(cs, Call(alice.Id, ProviderCallPurpose.Dreaming, provider, hour.AddMinutes(8),
            ProviderCallOutcome.Succeeded, new(10, 10, null, null)), token);
        await ProviderCallRecorder.WriteAsync(cs, Call(bob.Id, ProviderCallPurpose.Chat, provider, hour.AddMinutes(9),
            ProviderCallOutcome.Succeeded, new(1, 1, null, null)), token);

        Assert.Equal(1.64m, await AsOwnerAsync<decimal>(cs, alice.Id,
            "SELECT cost_usd FROM provider_calls WHERE input_tokens=1000000"));
        Assert.Equal(4.0001m, await AsOwnerAsync<decimal>(cs, alice.Id,
            "SELECT cost_usd FROM provider_calls WHERE input_tokens=100"));
        await AsOwnerAsync(cs, alice.Id, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand("""
                SELECT calls, failed_calls, uncounted_calls, unpriced_calls, input_tokens, cached_input_tokens, output_tokens,
                       cost_usd, decode_tps_count, decode_tps_min, decode_tps_max, prefill_tps_max, ttft_ms_max, bucket_start
                FROM provider_usage_hourly WHERE purpose='chat'
                """, connection, transaction);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(3L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
            Assert.Equal(1L, reader.GetInt64(2));
            Assert.Equal(1L, reader.GetInt64(3));
            Assert.Equal(1_000_100L, reader.GetInt64(4));
            Assert.Equal(400_000L, reader.GetInt64(5));
            Assert.Equal(1_500_000L, reader.GetInt64(6));
            Assert.Equal(5.6401m, reader.GetDecimal(7));
            Assert.Equal(2, reader.GetInt32(8));
            Assert.Equal(20d, reader.GetDouble(9));          // the provider's own rate wins over the phase average
            Assert.Equal(50_000d, reader.GetDouble(10));     // 500k tokens over 10 s
            Assert.Equal(600_000d, reader.GetDouble(11));    // uncached input only, over 1 s
            Assert.Equal(1_200d, reader.GetDouble(12));
            Assert.Equal(hour.UtcDateTime, reader.GetDateTime(13));
            Assert.False(await reader.ReadAsync());
            return 0;
        });

        // Owners see their own rows only and cannot write another's; an Administrator reads everyone's.
        Assert.Equal(1L, await AsOwnerAsync<long>(cs, bob.Id, "SELECT count(*) FROM provider_calls"));
        Assert.Equal(1L, await AsOwnerAsync<long>(cs, bob.Id, "SELECT count(*) FROM provider_usage_hourly"));
        Assert.Equal(5L, await AsOwnerAsync<long>(cs, admin.Id, "SELECT count(*) FROM provider_calls"));
        Assert.Equal(0L, await AsOwnerAsync<long>(cs, admin.Id,
            "WITH changed AS (UPDATE provider_usage_hourly SET calls=calls+1 WHERE owner_user_id<>@admin RETURNING 1) SELECT count(*) FROM changed",
            ("admin", admin.Id)));
        await Assert.ThrowsAsync<PostgresException>(() => AsOwnerAsync<long>(cs, bob.Id, """
            INSERT INTO provider_calls (owner_user_id, started_at, completed_at, purpose, provider_id, provider_name, provider_type,
                provider_model, outcome) VALUES (@alice, now(), now(), 'chat', @provider, 'x', 'vllm', 'm', 'succeeded') RETURNING 1::bigint
            """, ("alice", alice.Id), ("provider", providerId)));

        await using var aliceApp = new DatabaseApplicationFactory(cs, alice);
        await using var bobApp = new DatabaseApplicationFactory(cs, bob);
        await using var adminApp = new DatabaseApplicationFactory(cs, admin);
        using var aliceClient = aliceApp.CreateClient();
        using var bobClient = bobApp.CreateClient();
        using var adminClient = adminApp.CreateClient();
        var range = Range(hour.AddHours(-1), hour.AddHours(2));

        var own = await aliceClient.GetFromJsonAsync<JsonElement>($"/api/usage?{range}", token);
        Assert.Equal("self", own.GetProperty("subject").GetProperty("kind").GetString());
        Assert.Equal(5L - 1, own.GetProperty("totals").GetProperty("calls").GetInt64());
        Assert.Equal(5.64015, own.GetProperty("totals").GetProperty("costUsd").GetDouble(), 6);
        var purposes = own.GetProperty("byPurpose").EnumerateArray()
            .ToDictionary(row => row.GetProperty("purpose").GetString()!, row => row.GetProperty("kind").GetString());
        Assert.Equal(new Dictionary<string, string?> { ["chat"] = "user", ["dreaming"] = "system" }, purposes);
        var series = own.GetProperty("series").EnumerateArray().ToArray();
        Assert.Equal(2, series.Length);
        Assert.All(series, row => Assert.Equal(hour.UtcDateTime, row.GetProperty("bucketStart").GetDateTime().ToUniversalTime()));
        // Day buckets start at local midnight in the requested zone.
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var localMidnight = TimeZoneInfo.ConvertTimeToUtc(TimeZoneInfo.ConvertTime(hour, chicago).Date, chicago);
        var daily = await aliceClient.GetFromJsonAsync<JsonElement>(
            $"/api/usage?{Range(hour.AddHours(-1), hour.AddHours(2), "day")[..^6]}tz=America%2FChicago", token);
        Assert.NotEmpty(daily.GetProperty("series").EnumerateArray());
        Assert.All(daily.GetProperty("series").EnumerateArray(),
            row => Assert.Equal(localMidnight, row.GetProperty("bucketStart").GetDateTime().ToUniversalTime()));
        var byProvider = Assert.Single(own.GetProperty("byProvider").EnumerateArray());
        Assert.Equal(20d, byProvider.GetProperty("decodeTps").GetProperty("min").GetDouble());
        Assert.Equal(4, own.GetProperty("recentCalls").GetArrayLength());

        // A call recorded while a report is read is in all of it or none: here its totals are read before the call, its recent calls after.
        await using (var recorder = new NpgsqlConnection(cs))
        {
            await recorder.OpenAsync(token);
            await using var recording = await recorder.BeginTransactionAsync(token);
            async Task<object?> RecorderAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, recorder, recording);
                command.Parameters.AddWithValue("alice", alice.Id);
                command.Parameters.AddWithValue("provider", providerId);
                command.Parameters.AddWithValue("at", hour.UtcDateTime);
                return await command.ExecuteScalarAsync(token);
            }
            await RecorderAsync("LOCK TABLE provider_calls IN ACCESS EXCLUSIVE MODE");
            var reading = aliceClient.GetFromJsonAsync<JsonElement>($"/api/usage?{range}", token);
            // On its own connection: a transaction sees pg_stat_activity as it was at its first look.
            await using (var monitor = new NpgsqlConnection(cs))
            {
                await monitor.OpenAsync(token);
                await using var blocked = new NpgsqlCommand(
                    "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @recorder=ANY(pg_blocking_pids(pid)) AND query LIKE '%ORDER BY completed_at DESC%')", monitor);
                blocked.Parameters.AddWithValue("recorder", recorder.ProcessID);
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (await blocked.ExecuteScalarAsync(token) is not true)
                {
                    Assert.True(DateTime.UtcNow < deadline, "The report never waited for the calls.");
                    await Task.Delay(10, token);
                }
            }
            var late = (long)(await RecorderAsync("""
                INSERT INTO provider_calls (owner_user_id, started_at, completed_at, purpose, provider_id, provider_name, provider_type,
                    provider_model, outcome) VALUES (@alice, @at, @at, 'chat', @provider, 'x', 'vllm', 'm', 'succeeded') RETURNING id
                """))!;
            await recording.CommitAsync(token);
            var during = await reading;
            Assert.Equal(4L, during.GetProperty("totals").GetProperty("calls").GetInt64());
            Assert.Equal(4, during.GetProperty("recentCalls").GetArrayLength());
            await using var remove = new NpgsqlCommand($"DELETE FROM provider_calls WHERE id={late}", recorder);
            Assert.Equal(1, await remove.ExecuteNonQueryAsync(token));
        }
        var priced = Assert.Single(own.GetProperty("pricing").EnumerateArray(), row => row.GetProperty("providerId").GetGuid() == providerId);
        Assert.False(priced.GetProperty("canEdit").GetBoolean());
        Assert.Equal(4d, priced.GetProperty("pricing").GetProperty("outputPerMillion").GetDouble());

        // Administrator reports: one account, the whole Harness and every account; never for a User.
        using (var refused = await bobClient.GetAsync($"/api/admin/usage?{range}", token)) Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var refused = await bobClient.GetAsync($"/api/admin/usage/users?{range}", token)) Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var harness = await adminClient.GetFromJsonAsync<JsonElement>($"/api/admin/usage?{range}", token);
        Assert.Equal(5L, harness.GetProperty("totals").GetProperty("calls").GetInt64());
        Assert.Equal(JsonValueKind.Null, harness.GetProperty("pricing").ValueKind);
        var aliceReport = await adminClient.GetFromJsonAsync<JsonElement>($"/api/admin/usage?{range}&user={alice.Id}", token);
        Assert.Equal("Alice", aliceReport.GetProperty("subject").GetProperty("displayName").GetString());
        Assert.Equal(4L, aliceReport.GetProperty("totals").GetProperty("calls").GetInt64());
        var users = (await adminClient.GetFromJsonAsync<JsonElement>($"/api/admin/usage/users?{range}", token)).GetProperty("users")
            .EnumerateArray().ToArray();
        Assert.Equal(alice.Id, users[0].GetProperty("userId").GetGuid());
        Assert.Equal(1L, users[0].GetProperty("systemCalls").GetInt64());
        Assert.Contains(users, row => row.GetProperty("userId").GetGuid() == admin.Id && row.GetProperty("calls").GetInt64() == 0);

        // Query validation.
        using (var invalid = await aliceClient.GetAsync($"/api/usage?{Range(hour, hour.AddDays(8))}", token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var invalid = await aliceClient.GetAsync($"/api/usage?{Range(hour, hour.AddDays(1))[..^6]}tz=Not/AZone", token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // Prices: an Administrator prices a shared provider, a User cannot; values are bounded.
        using (var refused = await aliceClient.PutAsJsonAsync($"/api/providers/{providerId}/pricing", new { pricing = (object?)null }, token))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var invalid = await adminClient.PutAsJsonAsync($"/api/providers/{providerId}/pricing",
                   new { pricing = new { inputPerMillion = -1, cachedInputPerMillion = 0, cacheWriteInputPerMillion = 0, outputPerMillion = 0 } }, token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var updated = await adminClient.PutAsJsonAsync($"/api/providers/{providerId}/pricing",
                   new { pricing = new { inputPerMillion = 3, cachedInputPerMillion = 0.3, cacheWriteInputPerMillion = 3.75, outputPerMillion = 15 } }, token))
            Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        Assert.Equal(15m, await ScalarAsync<decimal>(cs, "SELECT price_output_per_million FROM providers WHERE id=@id", ("id", providerId)));
        using (var cleared = await adminClient.PutAsJsonAsync($"/api/providers/{providerId}/pricing", new { pricing = (object?)null }, token))
            Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        Assert.True(await ScalarAsync<bool>(cs, "SELECT price_input_per_million IS NULL FROM providers WHERE id=@id", ("id", providerId)));
        // Recorded costs did not change with the prices.
        Assert.Equal(1.64m, await AsOwnerAsync<decimal>(cs, alice.Id, "SELECT cost_usd FROM provider_calls WHERE input_tokens=1000000"));
    }

    [PostgreSqlFact]
    public async Task TheAdapterCountsSucceededAndFailedCallsAgainstTheirAttribution()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, _, _, providerId) = await AccountsAsync(schema);
        var fail = false;
        CancellationTokenSource? cancel = null;
        var factory = new StubFactory(_ =>
        {
            if (cancel is not null)
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            }
            return Task.FromResult(fail
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":2,\"total_tokens\":9,\"prompt_tokens_details\":{\"cached_tokens\":4}},\"metrics\":{\"time_to_first_token_ms\":85,\"generation_time_ms\":20,\"tokens_per_second\":10.5}}\n\n"
                    + "data: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            });
        });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = cs
        }).Build();
        var adapter = new VllmProviderAdapter(
            new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata()),
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory),
            new ProviderCallRecorder(configuration, NullLogger<ProviderCallRecorder>.Instance));
        var provider = Provider(providerId);
        HarnessTurnRequest Request() => new([HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 64,
            Attribution: ProviderCallAttribution.For(alice.Id, ProviderCallPurpose.Subagent));

        var turn = await adapter.CompleteChatAsync(provider, Request(), token);
        Assert.Equal("answer", turn.AssistantContent);
        fail = true;
        await Assert.ThrowsAnyAsync<Exception>(() => adapter.CompleteChatAsync(provider, Request(), token));
        // A call its caller cancels is counted as cancelled, not failed.
        fail = false;
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            cancel = cancellation;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.CompleteChatAsync(provider, Request(), cancellation.Token));
            cancel = null;
        }
        // Without an attribution the call still runs, uncounted.
        fail = false;
        await adapter.CompleteChatAsync(provider, Request() with { Attribution = null }, token);

        await AsOwnerAsync(cs, alice.Id, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand("""
                SELECT purpose, outcome, input_tokens, cached_input_tokens, output_tokens, ttft_ms, decode_tps
                FROM provider_calls ORDER BY id
                """, connection, transaction);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("subagent", "succeeded", 7L, 4L, 2L, 85d, 100d), (reader.GetString(0), reader.GetString(1),
                reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetDouble(5), reader.GetDouble(6)));
            // Two tokens over the 20 ms generation phase: the decode rate, not vLLM's overall rate (10.5).
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("subagent", "failed", true), (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2)));
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("subagent", "cancelled", true), (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2)));
            Assert.False(await reader.ReadAsync());
            return 0;
        });
    }

    [PostgreSqlFact]
    public async Task RetentionRemovesOldCallRowsAndKeepsTheirSummaries()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, _, _, providerId) = await AccountsAsync(schema);
        var provider = Provider(providerId);
        var now = DateTimeOffset.UtcNow;
        await ProviderCallRecorder.WriteAsync(cs, Call(alice.Id, ProviderCallPurpose.Compaction, provider,
            now.AddDays(-ProviderCallContract.RawRetentionDays - 1), ProviderCallOutcome.Succeeded, new(5, 5, null, null)), token);
        await ProviderCallRecorder.WriteAsync(cs, Call(alice.Id, ProviderCallPurpose.Compaction, provider,
            now.AddDays(-1), ProviderCallOutcome.Succeeded, new(5, 5, null, null)), token);

        var removed = await new StorageGovernanceStore(cs, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), TimeProvider.System)
            .RemoveExpiredProviderCallsAsync(token);

        Assert.Equal(1, removed);
        Assert.Equal(1L, await AsOwnerAsync<long>(cs, alice.Id, "SELECT count(*) FROM provider_calls"));
        Assert.Equal(2L, await AsOwnerAsync<long>(cs, alice.Id, "SELECT sum(calls)::bigint FROM provider_usage_hourly"));
    }

    private sealed class StubFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(responder)) { Timeout = Timeout.InfiniteTimeSpan };

        private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                responder(request);
        }
    }
}
