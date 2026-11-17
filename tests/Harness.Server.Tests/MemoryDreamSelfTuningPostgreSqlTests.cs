using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The self-tuning start budget (DreamSelfTuning) through the real coordinator and store: recorded attempts size the next
// fresh chunk, a day without an attempt above the budget makes the next fresh chunk a probe, and recording keeps the
// retention bound.
public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    private const string SelfTuningModel = "maintenance-model";

    // As SizedAdmission with a 262,144-token context (the production GB10 size), so chunks above the floor exist.
    private static async Task<HttpResponseMessage> LargeContextAdmission(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/props", StringComparison.Ordinal))
            return Json("{\"default_generation_settings\":{\"n_ctx\":262144},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}");
        if (path.EndsWith("/v1/models", StringComparison.Ordinal))
            return Json("{\"data\":[{\"id\":\"maintenance-model\",\"n_ctx\":262144,\"max_model_len\":262144}],\"models\":[{\"name\":\"maintenance-model\",\"capabilities\":[\"completion\"]}]}");
        return await SizedAdmission(request);
    }

    private static async Task<IReadOnlyList<(string Limit, int Source, string Outcome, string? Rejection, int Generations)>>
        DreamAttemptsAsync(Guid owner, Guid? conversation = null)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT attempt.limit_source, attempt.source_tokens, attempt.outcome, attempt.rejection, attempt.generations
            FROM memory_dream_attempts attempt JOIN memory_dream_pages page ON page.id=attempt.page_id
            WHERE attempt.owner_user_id=@owner AND (@conversation::uuid IS NULL OR page.conversation_id=@conversation)
            ORDER BY attempt.id;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", (object?)conversation ?? DBNull.Value);
        var attempts = new List<(string, int, string, string?, int)>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            attempts.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt16(4)));
        return attempts;
    }

    // Two size-related rejections of 90,000 source tokens, each cleared by three accepted 30,000-token chunks, on a
    // seed page of the agent, `age` ago. Filler rows of another model come first (the lowest ids; the first ten 8 days old).
    private static async Task SeedDreamAttemptsAsync(Guid owner, Guid agent, Guid provider, TimeSpan age, int filler = 0)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Seed');
            INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,kind,status,cutoff_at,conversation_id,completed_at,
                    created_at,updated_at)
                VALUES (@run,@owner,@agent,'dream','succeeded',clock_timestamp() - interval '2 days',@conversation,
                    clock_timestamp() - interval '2 days',clock_timestamp() - interval '2 days',clock_timestamp() - interval '2 days');
            INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id) VALUES (@page,@owner,@agent,@conversation);
            INSERT INTO memory_dream_attempts(owner_user_id,agent_id,maintenance_run_id,page_id,stage,item_cursor,end_item,
                provider_id,model,limit_source,source_tokens,prompt_tokens,outcome,rejection,generations,created_at)
            SELECT @owner,@agent,@run,@page,1,0,1,@provider,'other-model','provider',10,110,'accepted',NULL,1,
                clock_timestamp() - make_interval(days => CASE WHEN filler <= 10 THEN 8 ELSE 0 END)
            FROM generate_series(1, @filler) filler;
            INSERT INTO memory_dream_attempts(owner_user_id,agent_id,maintenance_run_id,page_id,stage,item_cursor,end_item,
                provider_id,model,limit_source,source_tokens,prompt_tokens,outcome,rejection,generations,created_at)
            SELECT @owner,@agent,@run,@page,stage,item_cursor,end_item,@provider,@model,limit_source,source_tokens,
                source_tokens + 100,outcome,rejection,generations,clock_timestamp() - @age
            FROM (VALUES
                (1,0,3,'provider',90000,'narrowed','invalid_decision',2),
                (1,0,1,'narrowed',30000,'accepted',NULL,1), (1,1,2,'narrowed',30000,'accepted',NULL,1),
                (1,2,3,'narrowed',30000,'accepted',NULL,1),
                (2,0,3,'provider',90000,'narrowed','output_limit',1),
                (2,0,1,'narrowed',30000,'accepted',NULL,1), (2,1,2,'narrowed',30000,'accepted',NULL,1),
                (2,2,3,'narrowed',30000,'accepted',NULL,1))
                AS seed(stage,item_cursor,end_item,limit_source,source_tokens,outcome,rejection,generations);
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("provider", provider);
        command.Parameters.AddWithValue("model", SelfTuningModel);
        command.Parameters.AddWithValue("conversation", Guid.NewGuid());
        command.Parameters.AddWithValue("run", Guid.NewGuid());
        command.Parameters.AddWithValue("page", Guid.NewGuid());
        command.Parameters.AddWithValue("age", age);
        command.Parameters.AddWithValue("filler", filler);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    // Whether the conversation's Dream run is not yet settled (none yet counts as unsettled); the seed run is another's.
    private static async Task<bool> ConversationDreamActiveAsync(Guid conversation)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT status FROM memory_maintenance_runs
            WHERE conversation_id=@conversation AND kind='dream' ORDER BY created_at DESC LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("conversation", conversation);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) is not ("succeeded" or "failed");
    }

    private static MemoryMaintenanceCoordinator SelfTuningCoordinator(Guid owner, Guid provider, List<int> sizes) =>
        Coordinator(owner, async request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                return await LargeContextAdmission(request);
            var (supplied, correction) = await DreamRequestAsync(request);
            var size = supplied.Sum(content => content.Length);
            if (!correction) sizes.Add(size);
            return Completion(new { memories = new[] { new { content = $"Read {size} characters.", evidenceMessageIds = new[] { "m1" } } } });
        }, providerId: provider);

    // Two size-related rejections at 90,000 source tokens (and none accepted that large) bound the next fresh chunk to the
    // floor: the six 15,000-token messages are read two at a time, never the 90,000-token page whole. Recording the first
    // attempt prunes the owner's attempts older than the window and beyond the row cap.
    [PostgreSqlFact]
    public async Task RecordedSizeRejectionsBoundTheNextFreshChunkAndRecordingKeepsTheRetentionBound()
    {
        var source = await CreateAgedDreamConversationAsync([.. Enumerable.Repeat(new string('x', 15_000), 6)]);
        try
        {
            var provider = Guid.NewGuid();
            await SeedDreamAttemptsAsync(source.Owner, source.Agent, provider, TimeSpan.FromHours(1),
                filler: DreamSelfTuning.RowCap + 10);
            var sizes = new List<int>();
            var coordinator = SelfTuningCoordinator(source.Owner, provider, sizes);
            for (var unit = 0; unit < 30 && await ConversationDreamActiveAsync(source.Conversation); unit++)
                await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

            Assert.Equal([30_000, 30_000, 30_000], sizes);
            Assert.Equal(Enumerable.Repeat((DreamSelfTuning.AdaptiveLimit, 30_000, DreamSelfTuning.Accepted, (string?)null, 1), 3),
                await DreamAttemptsAsync(source.Owner, source.Conversation));
            Assert.Equal(source.Messages.Select(id => (id, "processed")), await StageReceiptsAsync(source.Owner, 1, source.Messages));
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var retained = new NpgsqlCommand("""
                SELECT count(*)::int, count(*) FILTER (WHERE created_at < clock_timestamp() - interval '7 days')::int,
                       count(*) FILTER (WHERE model=@model)::int
                FROM memory_dream_attempts WHERE owner_user_id=@owner;
                """, connection);
            retained.Parameters.AddWithValue("owner", source.Owner);
            retained.Parameters.AddWithValue("model", SelfTuningModel);
            await using var reader = await retained.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            // The cap holds the newest rows: every seeded and new attempt of this model, then the newest filler.
            Assert.Equal((DreamSelfTuning.RowCap, 0, 8 + 3), (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)));
        }
        finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
    }

    // A narrowed budget binds while below the start budget and regrows by doubling; once it doubles past the start budget
    // (60,000 > 32,768), the start budget bounds the chunk instead: two messages, never four.
    [PostgreSqlFact]
    public async Task ARegrownNarrowedBudgetIsBoundedByTheStartBudget()
    {
        var source = await CreateAgedDreamConversationAsync([.. Enumerable.Repeat(new string('x', 15_000), 8)]);
        try
        {
            var provider = Guid.NewGuid();
            await SeedDreamAttemptsAsync(source.Owner, source.Agent, provider, TimeSpan.FromHours(1));
            var sizes = new List<int>();
            var coordinator = Coordinator(source.Owner, async request =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    return await LargeContextAdmission(request);
                var (supplied, correction) = await DreamRequestAsync(request);
                var size = supplied.Sum(content => content.Length);
                if (!correction) sizes.Add(size);
                // The first chunk and its correction are rejected; everything else is accepted.
                return sizes.Count == 1
                    ? Completion(new { memories = new[] { new { content = "Unsupported.", evidenceMessageIds = new[] { "m99" } } } })
                    : Completion(new { memories = new[] { new { content = $"Read {size} characters.", evidenceMessageIds = new[] { "m1" } } } });
            }, providerId: provider);
            for (var unit = 0; unit < 30 && await ConversationDreamActiveAsync(source.Conversation); unit++)
                await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

            Assert.Equal([30_000, 15_000, 15_000, 30_000, 30_000, 30_000], sizes);
            Assert.Equal(
                [(DreamSelfTuning.AdaptiveLimit, 30_000, DreamSelfTuning.Narrowed, DreamSelfTuning.InvalidDecision, 2),
                 (DreamSelfTuning.NarrowedLimit, 15_000, DreamSelfTuning.Accepted, null, 1),
                 (DreamSelfTuning.NarrowedLimit, 15_000, DreamSelfTuning.Accepted, null, 1),
                 (DreamSelfTuning.NarrowedLimit, 30_000, DreamSelfTuning.Accepted, null, 1),
                 (DreamSelfTuning.AdaptiveLimit, 30_000, DreamSelfTuning.Accepted, null, 1),
                 (DreamSelfTuning.AdaptiveLimit, 30_000, DreamSelfTuning.Accepted, (string?)null, 1)],
                await DreamAttemptsAsync(source.Owner, source.Conversation));
            Assert.Equal(source.Messages.Select(id => (id, "processed")), await StageReceiptsAsync(source.Owner, 1, source.Messages));
        }
        finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
    }

    // A day after the last attempt above the budget, the next fresh chunk lifts it (a probe at the provider limit); it
    // is accepted here, and is recorded as a probe.
    [PostgreSqlFact]
    public async Task ADayWithoutAnAttemptAboveTheBudgetMakesTheNextFreshChunkAProbe()
    {
        var source = await CreateAgedDreamConversationAsync([.. Enumerable.Repeat(new string('x', 15_000), 6)]);
        try
        {
            var provider = Guid.NewGuid();
            await SeedDreamAttemptsAsync(source.Owner, source.Agent, provider, TimeSpan.FromHours(25));
            var sizes = new List<int>();
            var coordinator = SelfTuningCoordinator(source.Owner, provider, sizes);
            for (var unit = 0; unit < 30 && await ConversationDreamActiveAsync(source.Conversation); unit++)
                await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

            Assert.Equal([90_000], sizes);
            Assert.Equal([(DreamSelfTuning.ProbeLimit, 90_000, DreamSelfTuning.Accepted, (string?)null, 1)],
                await DreamAttemptsAsync(source.Owner, source.Conversation));
        }
        finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
    }
}
