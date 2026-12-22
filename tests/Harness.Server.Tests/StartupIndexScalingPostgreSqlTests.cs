using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class AccountingTupleSchemaPostgreSqlTests
{
    private static async Task<double> MeasureAsync(Func<Task> operation)
    {
        var started = Stopwatch.GetTimestamp();
        await operation();
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    /// <summary>One of AccountingTupleSchemaPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class StartupIndexScalingPostgreSqlCases
    {
        // Explicit opt-in: use a preserved real pre-change build, never a mock
        // initializer or a faster benchmark-only production path.
        [PostgreSqlTheory]
        [InlineData(0)]
        [InlineData(10000)]
        public async Task RetainedDataStartupComparisonUsesBothRealInitializersAndIdenticalRows(int rows)
        {
            var baselinePath = Environment.GetEnvironmentVariable("HARNESS_AUDIT_INDEX_BASELINE");
            Assert.SkipWhen(string.IsNullOrEmpty(baselinePath), "Set HARNESS_AUDIT_INDEX_BASELINE to a preserved pre-change Harness.Server.dll to run this isolated startup comparison.");
            var loadContext = new AssemblyLoadContext("harness-index-baseline", isCollectible: true);
            try
            {
                var baselineAssembly = loadContext.LoadFromAssemblyPath(Path.GetFullPath(baselinePath!));
                var baseline = baselineAssembly.GetType("DatabaseInitializer", throwOnError: true)!
                    .GetMethod("InitializeAsync", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
                await using var fixture = await Fixture.CreateAsync();
                await fixture.ExecuteAsync("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                    SELECT gen_random_uuid(),@owner,@conversation,'user','Retained startup source '||value
                    FROM generate_series(1,@rows) value;
                    INSERT INTO agent_memories(memory_id,owner_user_id,agent_id,conversation_id,source_message_id,
                        role,content,embedding,embedding_provider,embedding_model,embedding_dimensions,created_at)
                    SELECT gen_random_uuid(),@owner,@agent,@conversation,id,role,content,'[1,2,3]'::public.vector,
                        'startup-fixture','fixture-model',3,created_at FROM messages WHERE id<>@message;
                    INSERT INTO reasoning_messages(id,owner_user_id,conversation_id,run_id,run_sequence,content)
                    SELECT gen_random_uuid(),@owner,@conversation,@run,value,'Retained reasoning '||value
                    FROM generate_series(1,@rows) value;
                    INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state)
                    VALUES(@account,@owner,'Startup fixture','fixture','not_required');
                    INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,
                        conversation_kind,native_conversation_id,native_user_id,native_message_id,content,status)
                    SELECT gen_random_uuid(),@owner,@account,'startup-'||value,'message',
                        'group','room-'||(value%10),'user','native-'||value,'Retained source '||value,'ignored'
                    FROM generate_series(1,@rows) value;
                    INSERT INTO channel_outbox(id,owner_user_id,account_id,source_event_id,conversation_kind,
                        native_conversation_id,content)
                    SELECT gen_random_uuid(),@owner,@account,id,'group',native_conversation_id,'Retained delivery'
                    FROM channel_inbound_events WHERE account_id=@account;
                    ANALYZE agent_memories; ANALYZE reasoning_messages; ANALYZE channel_outbox;
                    """, ("rows", rows), ("account", Guid.NewGuid()));

                async Task RunBaselineAsync() => await (Task)baseline.Invoke(null, [fixture.Configuration, CancellationToken.None])!;
                async Task RunCurrentAsync() => _ = await TestDatabase.InitializeAsync(fixture.Configuration);
                for (var warmup = 0; warmup < 2; warmup++)
                {
                    await RunBaselineAsync();
                    await RunCurrentAsync();
                }
                var oldTimes = new List<double>();
                var newTimes = new List<double>();
                for (var sample = 0; sample < 7; sample++)
                {
                    // Alternate order on the same authoritative dataset, with no
                    // other test process, production queries or model generation.
                    if (sample % 2 == 0)
                    {
                        oldTimes.Add(await MeasureAsync(RunBaselineAsync));
                        newTimes.Add(await MeasureAsync(RunCurrentAsync));
                    }
                    else
                    {
                        newTimes.Add(await MeasureAsync(RunCurrentAsync));
                        oldTimes.Add(await MeasureAsync(RunBaselineAsync));
                    }
                }
                var output = TestContext.Current.TestOutputHelper!;
                output.WriteLine($"runtime={RuntimeInformation.FrameworkDescription}; arch={RuntimeInformation.ProcessArchitecture}; real-initializers; same-isolated-schema; {rows} rows each memory/reasoning/queued-outbox; warmups=2 each; samples=7 each; alternating-order; warm caches; database background load uncontrolled");
                output.WriteLine("baseline_ms=" + string.Join(",", oldTimes.Select(value => value.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))));
                output.WriteLine("current_ms=" + string.Join(",", newTimes.Select(value => value.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))));
                Assert.Equal(rows, await fixture.ScalarAsync<int>("SELECT count(*)::integer FROM agent_memories"));
                Assert.Equal(rows, await fixture.ScalarAsync<int>("SELECT count(*)::integer FROM reasoning_messages"));
                Assert.Equal(rows, await fixture.ScalarAsync<int>("SELECT count(*)::integer FROM channel_outbox WHERE status='queued'"));
                var before = await fixture.ReadIndexOidsAsync();
                await RunCurrentAsync();
                Assert.Equal(before.OrderBy(pair => pair.Key), (await fixture.ReadIndexOidsAsync()).OrderBy(pair => pair.Key));
            }
            finally { loadContext.Unload(); }
        }
    }
}
