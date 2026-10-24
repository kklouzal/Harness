using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelAttachmentCleanupPlanPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(0)]
    [InlineData(10000)]
    public async Task CurrentGenerationRecoveryUsesActualQueryAcrossRetainedHistoryWithAnIsolatedIndexCandidate(int completedHistory)
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("HARNESS_AUDIT_CHANNEL_CLEANUP_PLAN") != "1",
            "Set HARNESS_AUDIT_CHANNEL_CLEANUP_PLAN=1 to run this isolated, opt-in recovery plan comparison.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        await using var fixture = await Fixture.CreateAsync(completedHistory, token);
        var output = TestContext.Current.TestOutputHelper!;
        var measured = fixture.Cases.Take(2).ToArray();
        foreach (var item in fixture.Cases)
            Assert.Equal(item.Expected, await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(item.Receipt, token));
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Cases[0].Receipt with
        { AccountId = Guid.NewGuid() }, token));
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Cases[0].Receipt with
        { AttemptCount = 4 }, token));
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Cases[0].Receipt with
        { TurnRevision = 5 }, token));
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Cases[0].Receipt with
        { SourceMutationRevision = 3 }, token));

        output.WriteLine("postgres={0}; runtime={1}; arch={2}; completed_history={3}; sparse_journals=7; " +
            "actual_store_method; actual_journal_schema; isolated_minimal_source_projection; warmups=20/variant_preparation; " +
            "samples=7/variant/case; alternating_variant_order; warm_caches; pool_limit=2; auto_prepare=0; DDL_cost_excluded; " +
            "all_reads_before_maintenance; isolated_journal_vacuum_between_variants; database_background_load_uncontrolled; query_sha256={4}", fixture.PostgresVersion,
            RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture, completedHistory,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ChannelInboxStore.PendingAttachmentCleanupSql))));
        var timings = new Dictionary<(bool Indexed, string Case), List<double>>();
        var planShapes = new Dictionary<(bool Indexed, string Case), string>();
        var maintenanceTimes = new Dictionary<bool, List<double>> { [false] = [], [true] = [] };
        async Task PrepareReadVariantAsync(bool indexed)
        {
            await fixture.SetCandidateAsync(indexed, token);
            await fixture.VacuumJournalAsync(token);
            for (var warmup = 0; warmup < 20; warmup++)
                foreach (var item in measured)
                    Assert.Equal(item.Expected, await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(item.Receipt, token));
        }
        foreach (var indexed in new[] { false, true })
        {
            await PrepareReadVariantAsync(indexed);
            output.WriteLine("indexed={0}; candidate_index_bytes={1}", indexed, await fixture.CandidateBytesAsync(token));
            foreach (var item in measured)
            {
                timings[(indexed, item.Name)] = [];
                var raw = await fixture.ExplainAsync(item.Receipt, token);
                using var parsed = JsonDocument.Parse(raw);
                Assert.Equal(1, parsed.RootElement[0].GetProperty("Plan").GetProperty("Actual Rows").GetInt32());
                Assert.Contains(Walk(parsed.RootElement[0].GetProperty("Plan")), node =>
                    node.TryGetProperty("Relation Name", out var relation)
                    && relation.GetString() == "managed_attachment_retirements");
                planShapes[(indexed, item.Name)] = PlanShape(parsed.RootElement[0].GetProperty("Plan"));
                output.WriteLine("indexed={0}; case={1}; explain={2}", indexed, item.Name, raw);
                output.WriteLine("indexed={0}; case={1}; plan_shape={2}", indexed, item.Name, planShapes[(indexed, item.Name)]);
            }
        }
        foreach (var item in measured)
            output.WriteLine("case={0}; identical_plan_shape={1}", item.Name,
                planShapes[(false, item.Name)] == planShapes[(true, item.Name)]);
        for (var sample = 0; sample < 7; sample++)
        {
            foreach (var indexed in sample % 2 == 0 ? new[] { false, true } : new[] { true, false })
            {
                await PrepareReadVariantAsync(indexed);
                foreach (var item in measured)
                {
                    var started = Stopwatch.GetTimestamp();
                    var actual = await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(item.Receipt, token);
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Assert.Equal(item.Expected, actual);
                    timings[(indexed, item.Name)].Add(elapsed);
                }
            }
        }
        foreach (var indexed in new[] { false, true })
            foreach (var item in measured)
            {
                var samples = timings[(indexed, item.Name)];
                var sorted = samples.Order().ToArray();
                output.WriteLine("indexed={0}; case={1}; raw_ms={2}; median_ms={3}; min_ms={4}; max_ms={5}",
                    indexed, item.Name, string.Join(",", samples.Select(Format)), Format(sorted[3]),
                    Format(sorted[0]), Format(sorted[^1]));
            }
        // All read evidence is captured before any aborted maintenance tuples.
        // Warm write statements separately, then vacuum their rollback artifacts
        // before each timed DB-only maintenance operation.
        for (var sample = 0; sample < 7; sample++)
            foreach (var indexed in sample % 2 == 0 ? new[] { false, true } : new[] { true, false })
            {
                await fixture.SetCandidateAsync(indexed, token);
                await fixture.VacuumJournalAsync(token);
                for (var warmup = 0; warmup < 20; warmup++)
                    _ = await fixture.InsertCompleteAndRollbackAsync(token);
                await fixture.VacuumJournalAsync(token);
                maintenanceTimes[indexed].Add(await fixture.InsertCompleteAndRollbackAsync(token));
            }
        foreach (var indexed in new[] { false, true })
        {
            var samples = maintenanceTimes[indexed];
            var sorted = samples.Order().ToArray();
            output.WriteLine("indexed={0}; maintenance=insert-complete-rollback; raw_ms={1}; median_ms={2}; min_ms={3}; max_ms={4}; " +
                "includes_begin_insert_update_rollback_dispose; excludes_physical_IO_real_phase_commits; " +
                "20_write_warmups_then_isolated_vacuum_before_sample; vacuum_replanning_background_effects_remain",
                indexed, string.Join(",", samples.Select(Format)), Format(sorted[3]), Format(sorted[0]), Format(sorted[^1]));
        }
        Assert.Equal(completedHistory + 7L, await fixture.CountAsync(token));
        // This fixture records evidence, not a permanent index choice or a
        // throughput claim. DDL and all rows live only in its private schema.
    }

    private static string Format(double value) => value.ToString("F4", CultureInfo.InvariantCulture);
    private static string PlanShape(JsonElement plan) => JsonSerializer.Serialize(Walk(plan).Select(node => new
    {
        NodeType = PlanField(node, "Node Type"),
        Relation = PlanField(node, "Relation Name"),
        Index = PlanField(node, "Index Name"),
        IndexCondition = PlanField(node, "Index Cond"),
        Filter = PlanField(node, "Filter")
    }));
    private static string? PlanField(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static IEnumerable<JsonElement> Walk(JsonElement node)
    {
        yield return node;
        if (!node.TryGetProperty("Plans", out var plans)) yield break;
        foreach (var child in plans.EnumerateArray())
            foreach (var descendant in Walk(child)) yield return descendant;
    }

    private sealed record ProbeCase(string Name, ChannelInboundReceipt Receipt, bool Expected);

    private sealed class Fixture(string baseConnectionString, string schema, NpgsqlConnection connection,
        ChannelInboxStore store, IReadOnlyList<ProbeCase> cases) : IAsyncDisposable
    {
        internal ChannelInboxStore Store => store;
        internal IReadOnlyList<ProbeCase> Cases => cases;
        internal Version PostgresVersion => connection.PostgreSqlVersion;

        internal static async Task<Fixture> CreateAsync(int completedHistory, CancellationToken token)
        {
            if (completedHistory is not (0 or 10000))
                throw new ArgumentOutOfRangeException(nameof(completedHistory));
            var baseString = PostgreSqlFactAttribute.ConnectionString!;
            var ownedSchema = "cleanup_plan_" + Guid.NewGuid().ToString("N");
            await using (var root = new NpgsqlConnection(baseString))
            {
                await root.OpenAsync(token);
                await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{ownedSchema}\"", root);
                await create.ExecuteNonQueryAsync(token);
            }
            var cs = new NpgsqlConnectionStringBuilder(baseString)
            { SearchPath = $"{ownedSchema},public", MaxAutoPrepare = 0, MaxPoolSize = 2, MinPoolSize = 0 }.ConnectionString;
            var connection = new NpgsqlConnection(cs);
            var owner = Guid.NewGuid(); var account = Guid.NewGuid();
            var sourceIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
            ChannelInboundReceipt Receipt(Guid id) => new(id, owner, account, "plan", "message", "group",
                new("scope", "room", null), "native-user", null, "native-message", null,
                "Synthetic query-plan source", null, "active", null, [], [], 3, 4,
                SourceMutationRevision: 2, AttachmentCleanupPending: true);
            var probeCases = new[]
            {
                new ProbeCase("current-pending", Receipt(sourceIds[0]), true),
                new ProbeCase("current-settled-old-pending", Receipt(sourceIds[1]), false),
                new ProbeCase("legacy-channel-pending", Receipt(sourceIds[2]), true),
                new ProbeCase("independent-user-retirement", Receipt(sourceIds[3]), false)
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Postgres"] = cs }).Build();
            var fixture = new Fixture(baseString, ownedSchema, connection,
                new ChannelInboxStore(configuration, new ChannelInboxWakeSignal(), new ChannelTransportWakeSignal()), probeCases);
            try
            {
                await connection.OpenAsync(token);
                await using (var tables = new NpgsqlCommand("""
                    CREATE TABLE message_attachments(id uuid PRIMARY KEY);
                    CREATE TABLE channel_inbound_events(id uuid PRIMARY KEY,owner_user_id uuid NOT NULL,
                        account_id uuid NOT NULL,status text NOT NULL,attempt_count integer NOT NULL,
                        turn_revision integer NOT NULL,source_mutation_revision bigint NOT NULL,disposition text);
                    """ + ManagedAttachmentRetirements.SchemaSql, connection))
                    await tables.ExecuteNonQueryAsync(token);
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO channel_inbound_events(id,owner_user_id,account_id,status,attempt_count,
                        turn_revision,source_mutation_revision,disposition)
                    SELECT id,@owner,@account,'processing',3,4,2,'attachment_cleanup_pending'
                    FROM unnest(@sources::uuid[]) id;
                    WITH history AS (SELECT gen_random_uuid() id FROM generate_series(1,@history))
                    INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                        workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                        source_channel_event_id,native_source_attachment_id,reason,channel_source_mutation_revision,
                        capture_attempt_id,capture_started_at,captured_at,completed_at)
                    SELECT id,@owner,@agent,@conversation,'inbox/'||id::text||'/fixture.txt','fixture.txt','inbox',0,
                        decode(repeat('00',32),'hex'),@settled,'native-history','channel_discarded',2,
                        gen_random_uuid(),clock_timestamp(),clock_timestamp(),clock_timestamp() FROM history;
                    WITH sparse(owner,source,revision,reason,done) AS (VALUES
                        (@owner,@pending,1::bigint,'channel_discarded',FALSE),
                        (@owner,@pending,2::bigint,'channel_discarded',FALSE),
                        (@owner,@settled,1::bigint,'channel_discarded',FALSE),
                        (@owner,@settled,2::bigint,'channel_discarded',TRUE),
                        (@owner,@legacy,NULL::bigint,'channel_discarded',FALSE),
                        (@owner,@independent,NULL::bigint,'user_deleted',FALSE),
                        (@foreign,@settled,2::bigint,'channel_discarded',FALSE)),
                    identities AS (SELECT *,gen_random_uuid() id FROM sparse)
                    INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                        workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                        source_channel_event_id,native_source_attachment_id,reason,channel_source_mutation_revision,
                        capture_attempt_id,capture_started_at,captured_at,completed_at)
                    SELECT id,owner,@agent,@conversation,'inbox/'||id::text||'/fixture.txt','fixture.txt','inbox',0,
                        decode(repeat('00',32),'hex'),source,'native-sparse',reason,revision,
                        CASE WHEN done THEN gen_random_uuid() END,CASE WHEN done THEN clock_timestamp() END,
                        CASE WHEN done THEN clock_timestamp() END,CASE WHEN done THEN clock_timestamp() END
                    FROM identities;
                    ANALYZE managed_attachment_retirements; ANALYZE channel_inbound_events;
                    """, connection) { CommandTimeout = 30 };
                seed.Parameters.AddWithValue("owner", owner); seed.Parameters.AddWithValue("account", account);
                seed.Parameters.AddWithValue("history", completedHistory);
                seed.Parameters.AddWithValue("agent", Guid.NewGuid()); seed.Parameters.AddWithValue("conversation", Guid.NewGuid());
                seed.Parameters.AddWithValue("sources", sourceIds); seed.Parameters.AddWithValue("pending", sourceIds[0]);
                seed.Parameters.AddWithValue("settled", sourceIds[1]); seed.Parameters.AddWithValue("legacy", sourceIds[2]);
                seed.Parameters.AddWithValue("independent", sourceIds[3]); seed.Parameters.AddWithValue("foreign", Guid.NewGuid());
                await seed.ExecuteNonQueryAsync(token);
                return fixture;
            }
            catch (Exception primary)
            {
                try { await fixture.DisposeAsync(); }
                catch (Exception cleanup)
                { throw new AggregateException("Recovery plan fixture setup and owned teardown both failed.", primary, cleanup); }
                throw;
            }
        }

        internal async Task SetCandidateAsync(bool indexed, CancellationToken token)
        {
            await using var command = new NpgsqlCommand(indexed ? """
                CREATE INDEX IF NOT EXISTS cleanup_plan_pending_source_idx
                    ON managed_attachment_retirements(owner_user_id,source_channel_event_id,channel_source_mutation_revision)
                    WHERE completed_at IS NULL AND reason='channel_discarded';
                """ : "DROP INDEX IF EXISTS cleanup_plan_pending_source_idx;", connection);
            await command.ExecuteNonQueryAsync(token);
        }

        internal async Task VacuumJournalAsync(CancellationToken token)
        {
            // Never resolve a production table through public/search_path.
            await using var command = new NpgsqlCommand($"VACUUM (ANALYZE) \"{schema}\".managed_attachment_retirements", connection)
            { CommandTimeout = 30 };
            await command.ExecuteNonQueryAsync(token);
        }

        internal async Task<string> ExplainAsync(ChannelInboundReceipt receipt, CancellationToken token)
        {
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) "
                + ChannelInboxStore.PendingAttachmentCleanupSql, connection)
            { CommandTimeout = 30 };
            command.Parameters.AddWithValue("id", receipt.Id); command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
            command.Parameters.AddWithValue("account", receipt.AccountId); command.Parameters.AddWithValue("attempt", receipt.AttemptCount);
            command.Parameters.AddWithValue("revision", receipt.TurnRevision); command.Parameters.AddWithValue("source_revision", receipt.SourceMutationRevision);
            return Assert.IsType<string>(await command.ExecuteScalarAsync(token));
        }

        internal async Task<long> CandidateBytesAsync(CancellationToken token)
        {
            await using var command = new NpgsqlCommand("SELECT COALESCE(pg_relation_size(to_regclass('cleanup_plan_pending_source_idx')),0)", connection);
            return (long)(await command.ExecuteScalarAsync(token))!;
        }

        internal async Task<double> InsertCompleteAndRollbackAsync(CancellationToken token)
        {
            // Exercise real table checks, immutable-lifecycle trigger and index
            // writes without retaining another source or resetting history.
            // This is DB-only maintenance cost, not full filesystem cleanup.
            var id = Guid.NewGuid();
            var source = cases[0].Receipt;
            var started = Stopwatch.GetTimestamp();
            var transaction = await connection.BeginTransactionAsync(token);
            var failures = new List<Exception>();
            try
            {
                await using var command = new NpgsqlCommand("""
                    INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                        workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                        source_channel_event_id,native_source_attachment_id,reason,channel_source_mutation_revision)
                    SELECT @id,owner_user_id,agent_id,conversation_id,'inbox/'||@id::text||'/write.txt','write.txt','inbox',
                        0,decode(repeat('00',32),'hex'),@source,'native-write','channel_discarded',@revision
                    FROM managed_attachment_retirements WHERE source_channel_event_id=@source
                        AND owner_user_id=@owner LIMIT 1;
                    UPDATE managed_attachment_retirements SET capture_attempt_id=@id,capture_started_at=clock_timestamp(),
                        captured_at=clock_timestamp(),completed_at=clock_timestamp() WHERE attachment_id=@id;
                    """, connection, transaction);
                command.Parameters.AddWithValue("id", id); command.Parameters.AddWithValue("source", source.Id);
                command.Parameters.AddWithValue("owner", source.OwnerUserId); command.Parameters.AddWithValue("revision", source.SourceMutationRevision);
                Assert.Equal(2, await command.ExecuteNonQueryAsync(token));
            }
            catch (Exception failure) { failures.Add(failure); }
            try
            {
                using var rollback = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await transaction.RollbackAsync(rollback.Token);
            }
            catch (Exception failure) { failures.Add(failure); }
            try { await transaction.DisposeAsync(); }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1)
                throw new AggregateException("Recovery-index maintenance probe, rollback or transaction close failed.", failures);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        internal async Task<long> CountAsync(CancellationToken token)
        {
            await using var command = new NpgsqlCommand("SELECT count(*) FROM managed_attachment_retirements", connection);
            return (long)(await command.ExecuteScalarAsync(token))!;
        }

        public async ValueTask DisposeAsync()
        {
            var failures = new List<Exception>();
            try { await connection.DisposeAsync(); }
            catch (Exception failure) { failures.Add(failure); }
            // The unique private-schema pool belongs only to this fixture.
            try { NpgsqlConnection.ClearPool(connection); }
            catch (Exception failure) { failures.Add(failure); }
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var root = new NpgsqlConnection(baseConnectionString);
                await root.OpenAsync(cleanup.Token);
                await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", root);
                await drop.ExecuteNonQueryAsync(cleanup.Token);
            }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1)
                throw new AggregateException("Recovery plan fixture resource close and owned-schema teardown failed.", failures);
        }
    }
}
