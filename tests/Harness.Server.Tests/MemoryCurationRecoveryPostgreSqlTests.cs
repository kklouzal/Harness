using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Curation retry classes and explicit recovery of terminal curation failures.
public sealed class MemoryCurationRecoveryPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task ProviderOutageNeverExhaustsTheAttemptBudgetAndTheEditCompletesAfterRecovery()
    {
        await using var f = await Fixture.Create();
        var edit = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Remember,
            "The deploy target is the staging cluster.", f.Token);
        var provider = new FixtureProvider { Metadata = Failure.Refused };
        var worker = f.Worker(provider);

        // Twice the terminal attempt budget: an outage of any length must leave
        // the request pending, with a growing capped backoff and no generation.
        for (var sweep = 1; sweep <= MemoryCuratorWorker.MaxAttempts * 2; sweep++)
        {
            await f.MakeDue(edit.Id);
            Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
            var row = await f.Row(edit.Id);
            Assert.Equal(("pending", 0, sweep, "provider_unavailable"),
                (row.Status, row.Attempts, row.UnavailableAttempts, row.LastError));
            var expected = Math.Min(900, sweep * 30);
            Assert.InRange(row.DelaySeconds, expected - 10, expected + 0.5);
        }
        Assert.Equal(0, provider.Completions);
        var status = await f.Queue.GetQueueStatusAsync(f.Owner.Id, f.Agent, f.Token);
        Assert.Equal(("ordered_head_backoff", "provider_unavailable", 1L, 0L),
            (status.State, status.HeadLastError, status.Delayed, status.Failed));
        Assert.NotNull(status.NextRetryAt);
        Assert.Empty(status.FailedErrors);

        // A long outage settles at one cheap retry per head every 15 minutes.
        await f.Sql("UPDATE memory_write_candidates SET unavailable_attempts=1000 WHERE id=@id", ("id", edit.Id));
        await f.MakeDue(edit.Id);
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        var capped = await f.Row(edit.Id);
        Assert.Equal(("pending", 0, 1001), (capped.Status, capped.Attempts, capped.UnavailableAttempts));
        Assert.InRange(capped.DelaySeconds, 890, 900.5);

        provider.Metadata = Failure.None;
        await f.MakeDue(edit.Id);
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        var completed = await f.Row(edit.Id);
        Assert.Equal(("curated", 0), (completed.Status, completed.Attempts));
        Assert.Equal(1, provider.Completions);
    }

    public static TheoryData<string, string, string, bool> FailureClasses() => new()
    {
        // stage, failure, expected category, environmental (keeps the budget)
        { "metadata", nameof(Failure.Http503), "provider_unavailable", true },
        { "measurement", nameof(Failure.Refused), "provider_unavailable", true },
        { "generation", nameof(Failure.Refused), "provider_unavailable", true },
        { "generation", nameof(Failure.Http429), "provider_unavailable", true },
        { "generation", nameof(Failure.Http503), "provider_unavailable", true },
        { "generation", nameof(Failure.Http500), "provider_failure", false },
        { "generation", nameof(Failure.Timeout), "provider_timeout", false },
        { "measurement", nameof(Failure.Http400), "context_unavailable", false }
    };

    [PostgreSqlTheory]
    [MemberData(nameof(FailureClasses))]
    public async Task OnlyEnvironmentalUnavailabilityBypassesTheTerminalAttemptBudget(
        string stage, string failure, string expectedCategory, bool environmental)
    {
        await using var f = await Fixture.Create();
        var edit = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Remember,
            "The on-call rotation changes on Mondays.", f.Token);
        // One attempt before the terminal threshold: a budgeted failure must fail
        // the request; an environmental one must leave it pending and unconsumed.
        await f.Sql("UPDATE memory_write_candidates SET attempts=@attempts WHERE id=@id",
            ("attempts", MemoryCuratorWorker.MaxAttempts - 1), ("id", edit.Id));
        var mode = Enum.Parse<Failure>(failure);
        var provider = stage switch
        {
            "metadata" => new FixtureProvider { Metadata = mode },
            "measurement" => new FixtureProvider { Measurement = mode },
            _ => new FixtureProvider { Generation = mode }
        };

        Assert.Equal(1, await f.Worker(provider).ProcessAvailableAsync(f.Token));

        var row = await f.Row(edit.Id);
        Assert.Equal(expectedCategory, row.LastError);
        if (environmental)
            Assert.Equal(("pending", MemoryCuratorWorker.MaxAttempts - 1, 1),
                (row.Status, row.Attempts, row.UnavailableAttempts));
        else
            Assert.Equal(("failed", MemoryCuratorWorker.MaxAttempts, 0),
                (row.Status, row.Attempts, row.UnavailableAttempts));
        Assert.Equal(stage == "generation" ? 1 : 0, provider.Completions);
    }

    [PostgreSqlFact]
    public async Task UnavailableDeferralKeepsLeaseAtomicityAndRejectsAStaleLease()
    {
        await using var f = await Fixture.Create();
        var first = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Remember, "first", f.Token);
        var second = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Remember, "second", f.Token);
        var lease = await f.Queue.ClaimBatchAsync(5, f.Token);
        Assert.Equal(2, lease.Count);
        await f.Sql("UPDATE memory_write_candidates SET lease_id=gen_random_uuid() WHERE id=@id", ("id", second.Id));
        Assert.False(await f.Queue.DeferUnavailableBatchAsync(lease, "provider_unavailable", f.Token));
        Assert.Equal(("processing", 0), ((await f.Row(first.Id)).Status, (await f.Row(first.Id)).UnavailableAttempts));

        await f.Sql("UPDATE memory_write_candidates SET status='pending',lease_id=NULL,locked_at=NULL WHERE id=ANY(@ids)",
            ("ids", new[] { first.Id, second.Id }));
        await f.Sql("UPDATE memory_write_candidates SET unavailable_attempts=5 WHERE id=@id", ("id", second.Id));
        lease = await f.Queue.ClaimBatchAsync(5, f.Token);
        Assert.True(await f.Queue.DeferUnavailableBatchAsync(lease, "provider_unavailable", f.Token));
        var a = await f.Row(first.Id);
        var b = await f.Row(second.Id);
        Assert.Equal(("pending", 0, 1), (a.Status, a.Attempts, a.UnavailableAttempts));
        Assert.Equal(("pending", 0, 6), (b.Status, b.Attempts, b.UnavailableAttempts));
        // Each member keeps its own counter-derived backoff.
        Assert.InRange(a.DelaySeconds, 20, 30.5);
        Assert.InRange(b.DelaySeconds, 170, 180.5);
    }

    // What Memory status words as "nothing has failed" (web/src/memoryStatus.ts describeCurationWait): a batch put back
    // for a busy or silent provider waits as the ordered head with no error and no attempt, and holds the requests behind it.
    [PostgreSqlFact]
    public async Task ALoadDeferredBatchWaitsAsTheOrderedHeadWithoutAnErrorOrAnAttempt()
    {
        await using var f = await Fixture.Create();
        var first = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Remember, "first", f.Token);
        var lease = await f.Queue.ClaimBatchAsync(5, f.Token);
        Assert.Single(lease);
        Assert.True(await f.Queue.DeferBatchAsync(lease, BackgroundProviderLoadGate.RecheckDelay, f.Token));
        var later = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Forget, "first", f.Token);

        var row = await f.Row(first.Id);
        Assert.Equal(("pending", 0, 0, (string?)null), (row.Status, row.Attempts, row.UnavailableAttempts, row.LastError));
        Assert.InRange(row.DelaySeconds, 20, 30.5);
        var status = await f.Queue.GetQueueStatusAsync(f.Owner.Id, f.Agent, f.Token);
        Assert.Equal(("ordered_head_backoff", (string?)null, 1L, 1L, 0L),
            (status.State, status.HeadLastError, status.Delayed, status.ReadyExplicit, status.Failed));
        // The later request is ready but may not overtake the waiting head.
        Assert.Empty(await f.Queue.ClaimBatchAsync(5, f.Token));
        Assert.Equal("pending", (await f.Row(later.Id)).Status);
    }

    // One request whose curation is always invalid shares only the first failed attempt with its batch: afterwards
    // every request that has failed is claimed alone, still in queue order, so only the rejected one ends failed.
    [PostgreSqlFact]
    public async Task ARequestTheCuratorKeepsRejectingFailsAloneAndInQueueOrder()
    {
        await using var f = await Fixture.Create();
        var ids = new List<Guid>();
        foreach (var content in new[] { "The first fact.", "The second fact.", "POISON makes every decision invalid.", "The fourth fact." })
            ids.Add((await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Remember, content, f.Token)).Id);
        var provider = new FixtureProvider { Poison = "POISON" };
        var worker = f.Worker(provider);

        // The untried requests form one batch; its invalid decision is one failed attempt for each of them.
        Assert.Equal(4, await worker.ProcessAvailableAsync(f.Token));
        foreach (var id in ids)
        {
            var row = await f.Row(id);
            Assert.Equal(("pending", 1), (row.Status, row.Attempts));
            Assert.StartsWith("invalid_provider_response", row.LastError);
        }

        // A request that has failed is claimed alone, and while it is owned nothing later may start.
        await f.MakeAllDue();
        var head = Assert.Single(await f.Queue.ClaimBatchAsync(MemoryCuratorWorker.BatchSize, f.Token));
        Assert.Equal(ids[0], head.Id);
        Assert.Empty(await f.Queue.ClaimBatchAsync(MemoryCuratorWorker.BatchSize, f.Token));
        Assert.True(await f.Queue.ReleaseBatchAsync([head], f.Token));

        // The finite policy still ends the rejected request, and the queue behind it moves on.
        for (var sweep = 0; sweep < MemoryCuratorWorker.MaxAttempts * 2 && await f.Active() > 0; sweep++)
        {
            await f.MakeAllDue();
            await worker.ProcessAvailableAsync(f.Token);
        }
        var rows = new List<CandidateRow>();
        foreach (var id in ids) rows.Add(await f.Row(id));
        Assert.Equal(["curated", "curated", "failed", "curated"], rows.Select(row => row.Status));
        Assert.Equal(MemoryCuratorWorker.MaxAttempts, rows[2].Attempts);
        Assert.StartsWith("invalid_provider_response", rows[2].LastError);

        // Requests an earlier version failed together keep their last error through a requeue, so they are not
        // put back into one batch with the request that failed them.
        await f.Sql("""
            UPDATE memory_write_candidates SET status='failed',attempts=@attempts,
                last_error='invalid_provider_response: fixture',curation_outcome=NULL
            WHERE owner_user_id=@owner AND agent_id=@agent;
            """, ("attempts", MemoryCuratorWorker.MaxAttempts));
        Assert.Equal(4, (await f.Queue.RequeueFailedAsync(f.Owner.Id, f.Agent, f.Token)).Requeued);
        var requeued = Assert.Single(await f.Queue.ClaimBatchAsync(MemoryCuratorWorker.BatchSize, f.Token));
        Assert.Equal((ids[0], 0), (requeued.Id, requeued.Attempts));
        Assert.True(await f.Queue.ReleaseBatchAsync([requeued], f.Token));
        for (var sweep = 0; sweep < MemoryCuratorWorker.MaxAttempts * 2 && await f.Active() > 0; sweep++)
        {
            await f.MakeAllDue();
            await worker.ProcessAvailableAsync(f.Token);
        }
        rows.Clear();
        foreach (var id in ids) rows.Add(await f.Row(id));
        Assert.Equal(["curated", "curated", "failed", "curated"], rows.Select(row => row.Status));
    }

    [PostgreSqlFact]
    public async Task ExplicitRequeueSchedulesEligibleFailuresAndLeavesSupersededWorkFailed()
    {
        await using var f = await Fixture.Create();
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            f.ConnectionString, $"curation-requeue-other-{Guid.NewGuid():N}", "Curation Other"));
        try
        {
            var retained = await f.Failed(MemoryEditAction.Remember, "Retained remember.");
            var suppressed = await f.Failed(MemoryEditAction.Remember, "Remember later forgotten.");
            await f.Sql("""
                INSERT INTO agent_memory_recall_suppressions(owner_user_id,agent_id,memory_id,request_id)
                VALUES(@owner,@agent,@id,@id);
                """, ("id", suppressed));
            var shadowed = await f.Failed(MemoryEditAction.Forget, "Forget the old endpoint.");
            var active = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Forget,
                "Forget the old endpoint.", f.Token);
            Assert.NotEqual(shadowed, active.Id);
            // A failed forget whose identical later request was curated: requeuing it would forget again whatever was
            // remembered since, so it stays failed and is not offered.
            var replaced = await f.Failed(MemoryEditAction.Forget, "Forget the staging host.");
            var later = await f.Queue.EnqueueAsync(f.Owner.Id, f.Agent, MemoryEditAction.Forget, "Forget the staging host.", f.Token);
            await f.Sql("UPDATE memory_write_candidates SET status='curated' WHERE id=@id", ("id", later.Id));
            var olderDuplicate = await f.Failed(MemoryEditAction.Revise, "The endpoint moved to port 8443.");
            var newerDuplicate = await f.Failed(MemoryEditAction.Revise, "The endpoint moved to port 8443.");
            Assert.NotEqual(olderDuplicate, newerDuplicate);
            var dream = await f.Failed(MemoryEditAction.Remember, "A dreamed durable preference.");
            await f.Sql("UPDATE memory_write_candidates SET origin='dream', action='nominate', authority='direct', evidence_provenance='[]'::jsonb,evidence_message_ids=ARRAY[gen_random_uuid()] WHERE id=@id",
                ("id", dream));

            await using var ownerApp = new DatabaseApplicationFactory(f.ConnectionString, f.Owner);
            await using var otherApp = new DatabaseApplicationFactory(f.ConnectionString, other);
            using var client = ownerApp.CreateClient();
            using var otherClient = otherApp.CreateClient();
            var route = $"/api/agents/{f.Agent}/memory-wiki/curation/retry";

            using (var foreign = await otherClient.PostAsync(route, null, f.Token))
                Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            using (var missing = await client.PostAsync($"/api/agents/{Guid.NewGuid()}/memory-wiki/curation/retry", null, f.Token))
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("failed", (await f.Row(retained)).Status);
            // The status says how many of the failed requests a requeue would schedule: here 3 of 7.
            using (var before = await client.GetFromJsonAsync<JsonDocument>($"/api/agents/{f.Agent}/memory-wiki/maintenance", f.Token))
                Assert.Equal((7, 3), (before!.RootElement.GetProperty("curation").GetProperty("failed").GetInt64(),
                    before.RootElement.GetProperty("curation").GetProperty("requeueableFailed").GetInt64()));

            using (var accepted = await client.PostAsync(route, null, f.Token))
            {
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
                var body = await accepted.Content.ReadFromJsonAsync<RequeueResponse>(f.Token);
                Assert.Equal(new RequeueResponse(3, 4), body);
            }
            foreach (var id in new[] { retained, olderDuplicate, dream })
            {
                var row = await f.Row(id);
                // Fresh budget, immediately due, and the last failure stays auditable.
                Assert.Equal(("pending", 0, 0, "provider_unavailable"),
                    (row.Status, row.Attempts, row.UnavailableAttempts, row.LastError));
                Assert.True(row.DelaySeconds <= 0);
            }
            foreach (var id in new[] { suppressed, shadowed, replaced, newerDuplicate })
                Assert.Equal(("failed", MemoryCuratorWorker.MaxAttempts), ((await f.Row(id)).Status, (await f.Row(id)).Attempts));

            using (var repeated = await client.PostAsync(route, null, f.Token))
                Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);

            using var maintenance = await client.GetFromJsonAsync<JsonDocument>(
                $"/api/agents/{f.Agent}/memory-wiki/maintenance", f.Token);
            var curation = maintenance!.RootElement.GetProperty("curation");
            Assert.Equal(4, curation.GetProperty("failed").GetInt64());
            // What stays failed was superseded: nothing is left for the owner to requeue.
            Assert.Equal(0, curation.GetProperty("requeueableFailed").GetInt64());
            Assert.Equal("provider_unavailable", curation.GetProperty("headLastError").GetString());
            var failedError = Assert.Single(curation.GetProperty("failedErrors").EnumerateArray());
            Assert.Equal("provider_unavailable", failedError.GetProperty("error").GetString());
            Assert.Equal(4, failedError.GetProperty("count").GetInt64());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(f.ConnectionString, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RequeueIsBoundedOrderedAndSignalsOnlyScheduledWork()
    {
        await using var f = await Fixture.Create();
        await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,status,attempts,
                last_error,created_at,updated_at,effective_at)
            SELECT gen_random_uuid(),@owner,@agent,'remember','Failed fact '||n,sha256(convert_to('Failed fact '||n,'UTF8')),
                'failed',5,'wiki_validation_failed: fixture',
                clock_timestamp()-make_interval(secs=>200-n),clock_timestamp(),clock_timestamp()-make_interval(secs=>200-n)
            FROM generate_series(1,@total) n;
            """, ("total", MemoryEditQueue.MaxCurationRequeueBatch + 1));
        while (await f.Wake.WaitAsync(TimeSpan.Zero, f.Token)) { }

        var first = await f.Queue.RequeueFailedAsync(f.Owner.Id, f.Agent, f.Token);
        Assert.Equal(new MemoryEditQueue.CurationRequeueResult(
            MemoryEditQueue.CurationRequeueOutcome.Requeued, MemoryEditQueue.MaxCurationRequeueBatch, 1), first);
        Assert.True(await f.Wake.WaitAsync(TimeSpan.Zero, f.Token));
        // The oldest failures are scheduled first; the newest waits for the next call.
        Assert.Equal($"Failed fact {MemoryEditQueue.MaxCurationRequeueBatch + 1}", await f.Value(
            "SELECT content FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent AND status='failed'"));
        var status = await f.Queue.GetQueueStatusAsync(f.Owner.Id, f.Agent, f.Token);
        Assert.Equal("wiki_validation_failed", status.HeadLastError);
        Assert.Equal(new MemoryEditQueue.FailedCategoryCount("wiki_validation_failed", 1), Assert.Single(status.FailedErrors));

        Assert.Equal(new MemoryEditQueue.CurationRequeueResult(MemoryEditQueue.CurationRequeueOutcome.Requeued, 1, 0),
            await f.Queue.RequeueFailedAsync(f.Owner.Id, f.Agent, f.Token));
        Assert.True(await f.Wake.WaitAsync(TimeSpan.Zero, f.Token));
        Assert.Equal(MemoryEditQueue.CurationRequeueOutcome.Conflict,
            (await f.Queue.RequeueFailedAsync(f.Owner.Id, f.Agent, f.Token)).Outcome);
        Assert.False(await f.Wake.WaitAsync(TimeSpan.Zero, f.Token));
        Assert.Equal(MemoryEditQueue.CurationRequeueOutcome.NotFound,
            (await f.Queue.RequeueFailedAsync(Guid.NewGuid(), f.Agent, f.Token)).Outcome);
    }

    private sealed record RequeueResponse(int Requeued, long RemainingFailed);
    private sealed record CandidateRow(string Status, int Attempts, int UnavailableAttempts, string? LastError, double DelaySeconds);

    internal enum Failure { None, Refused, Http400, Http429, Http500, Http503, Timeout }

    // A vLLM-shaped provider whose metadata, exact measurement and generation
    // stages can each fail independently; generation returns a valid no-op, or an
    // invalid decision whenever the prompt contains the Poison text.
    private sealed class FixtureProvider : HttpMessageHandler
    {
        private int _completions;
        internal string? Poison { get; init; }
        internal Failure Metadata { get; set; }
        internal Failure Measurement { get; init; }
        internal Failure Generation { get; init; }
        internal int Completions => Volatile.Read(ref _completions);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models")
                return Fail(Metadata) ?? Json("{\"data\":[{\"id\":\"test-model\",\"max_model_len\":32768}]}");
            if (path == "/tokenize")
                return Fail(Measurement) ?? Json("{\"count\":100}");
            Interlocked.Increment(ref _completions);
            if (Fail(Generation) is { } failed) return failed;
            var text = await request.Content!.ReadAsStringAsync(token);
            using var body = JsonDocument.Parse(text);
            var poisoned = Poison is not null && text.Contains(Poison, StringComparison.Ordinal);
            using var source = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var decision = JsonSerializer.Serialize(new
            {
                operations = Array.Empty<object>(),
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = source.RootElement.GetProperty("editRequests").EnumerateArray().Select(edit => new
                {
                    requestId = edit.GetProperty("id").GetString(),
                    status = poisoned ? "no_such_status" : "not_retained",
                    reason = "The fixture deliberately retains no new page.",
                    pagePaths = Array.Empty<string>()
                }).ToArray()
            });
            return Json(JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = decision } } }
            }));
        }

        private static HttpResponseMessage? Fail(Failure failure) => failure switch
        {
            Failure.None => null,
            Failure.Refused => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (fixture)."),
            Failure.Timeout => throw new TaskCanceledException("Fixture provider request timed out."),
            Failure.Http400 => new HttpResponseMessage(HttpStatusCode.BadRequest),
            Failure.Http429 => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            Failure.Http500 => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            Failure.Http503 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
        };
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required CurrentUser Owner { get; init; }
        internal required IConfiguration Configuration { get; init; }
        internal Guid Agent { get; } = Guid.NewGuid();
        internal string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal MemoryWikiWakeSignal Wake { get; } = new();
        internal MemoryEditQueue Queue => new(Configuration, Wake);

        internal static async Task<Fixture> Create()
        {
            var config = PostgresTestSupport.Configuration(PostgreSqlFactAttribute.ConnectionString!,
                $"curation-recovery-{Guid.NewGuid():N}", "Curation recovery");
            var owner = await TestDatabase.InitializeAsync(config);
            var fixture = new Fixture { Owner = owner, Configuration = config };
            try
            {
                await fixture.Sql("INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Curated','');");
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        internal MemoryCuratorWorker Worker(FixtureProvider provider) =>
            MemoryWikiStorePostgreSqlTests.CreateWorker(Queue, new MemoryWikiStore(ConnectionString), Owner.Id, provider,
                fixtureAnswersMeasurement: false);

        internal async Task<Guid> Failed(MemoryEditAction action, string content)
        {
            var id = (await Queue.EnqueueAsync(Owner.Id, Agent, action, content, Token)).Id;
            await Sql("""
                UPDATE memory_write_candidates SET status='failed',attempts=@attempts,unavailable_attempts=3,
                    last_error='provider_unavailable',available_at=clock_timestamp()+interval '1 hour'
                WHERE id=@id;
                """, ("attempts", MemoryCuratorWorker.MaxAttempts), ("id", id));
            return id;
        }

        internal Task MakeDue(Guid id) =>
            Sql("UPDATE memory_write_candidates SET available_at=clock_timestamp()-interval '1 second' WHERE id=@id", ("id", id));

        internal Task MakeAllDue() => Sql("""
            UPDATE memory_write_candidates SET available_at=clock_timestamp()-interval '1 second'
            WHERE owner_user_id=@owner AND agent_id=@agent AND status='pending';
            """);

        internal async Task<long> Active() => (long)(await Value("""
            SELECT count(*) FROM memory_write_candidates
            WHERE owner_user_id=@owner AND agent_id=@agent AND status IN ('pending','processing');
            """))!;

        internal async Task<CandidateRow> Row(Guid id)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = Command("""
                SELECT status,attempts,unavailable_attempts,last_error,
                       EXTRACT(EPOCH FROM available_at-clock_timestamp())::double precision
                FROM memory_write_candidates WHERE id=@id;
                """, connection, [("id", id)]);
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            return new(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetDouble(4));
        }

        internal async Task Sql(string sql, params (string Key, object Value)[] values)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = Command(sql, connection, values);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal async Task<object?> Value(string sql, params (string Key, object Value)[] values)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = Command(sql, connection, values);
            return await command.ExecuteScalarAsync(Token);
        }

        private NpgsqlCommand Command(string sql, NpgsqlConnection connection, (string Key, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner.Id);
            command.Parameters.AddWithValue("agent", Agent);
            foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
            return command;
        }

        public async ValueTask DisposeAsync()
        {
            Wake.Dispose();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id);
        }
    }
}
