using System.Diagnostics;
using System.Text.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using Npgsql;
using Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Server.Tests;

public sealed partial class ConversationEventsTests
{

    /// <summary>One of ConversationEventsTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationLiveSnapshotMeasurementsCases
    {
        // Integrated read-path measurements use only generated disposable data. The
        // same optimized server/TestServer/PostgreSQL path serves each paired mode.
        [PostgreSqlFact]
        public async Task MeasureLiveSnapshotReadPathsOnSyntheticSmallAndLargeHistories()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-measure-{Guid.NewGuid():N}", "SSE measurement owner"));
            try
            {
                // These endpoints only read; an existing absolute test-artifact root
                // satisfies the real workspace dependency without creating live files.
                await using var factory = new DatabaseApplicationFactory(cs, owner, AppContext.BaseDirectory);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var repetitions = Environment.GetEnvironmentVariable("HARNESS_LIVE_SNAPSHOT_REPETITIONS") is { Length: > 0 } countText
                    ? int.Parse(countText, System.Globalization.CultureInfo.InvariantCulture) : 6;
                Assert.InRange(repetitions, 6, 60);
                var probeOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var snapshotType = typeof(ConversationEvents).GetNestedType("ConversationStateSnapshot", BindingFlags.NonPublic)!;
                using var process = Process.GetCurrentProcess();
                foreach (var large in new[] { false, true })
                {
                    var conversation = await PostgresTestSupport.CreateConversation(client);
                    var run = Guid.NewGuid();
                    await using (var connection = new NpgsqlConnection(cs))
                    {
                        await connection.OpenAsync();
                        await using var seed = new NpgsqlCommand("""
                            INSERT INTO runs(id,owner_user_id,conversation_id,status,completed_at)
                            VALUES(@run,@owner,@conversation,'succeeded',statement_timestamp());
                            INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                            SELECT gen_random_uuid(),@owner,@conversation,'user','fixture '||n||repeat('m',1024),
                                statement_timestamp()+n*interval '1 microsecond'
                            FROM generate_series(1,@messages) n;
                            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                                sequence,run_sequence,provider_call_id,command,status,stdout,stderr,exit_code,
                                requested_at,started_at,completed_at)
                            SELECT gen_random_uuid(),@owner,@agent,@conversation,@run,n,n,'call-'||n,
                                'true','succeeded',repeat('o',@output),repeat('e',@output),0,
                                statement_timestamp(),statement_timestamp(),statement_timestamp()
                            FROM generate_series(1,@tools) n;
                            INSERT INTO reasoning_messages(id,owner_user_id,conversation_id,run_id,run_sequence,content)
                            SELECT gen_random_uuid(),@owner,@conversation,@run,1000+n,repeat('r',@reasoning_bytes)
                            FROM generate_series(1,@reasoning) n;
                            """, connection);
                        seed.Parameters.AddWithValue("run", run); seed.Parameters.AddWithValue("owner", owner.Id);
                        seed.Parameters.AddWithValue("agent", conversation.AgentId); seed.Parameters.AddWithValue("conversation", conversation.Id);
                        seed.Parameters.AddWithValue("messages", large ? 80 : 4); seed.Parameters.AddWithValue("tools", large ? 160 : 4);
                        seed.Parameters.AddWithValue("output", large ? 8192 : 128); seed.Parameters.AddWithValue("reasoning", large ? 24 : 2);
                        seed.Parameters.AddWithValue("reasoning_bytes", large ? 262144 : 1024);
                        await seed.ExecuteNonQueryAsync();
                    }
                    // Three discarded warmups per mode, then predeclared interleaved paired samples.
                    for (var repetition = -3; repetition < repetitions; repetition++)
                        foreach (var live in repetition % 2 == 0 ? new[] { false, true } : new[] { true, false })
                        {
                            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                            var watch = Stopwatch.StartNew();
                            using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?includeOutput=false{(live ? "&liveWindow=true" : "")}",
                                HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
                            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                            var frame = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                            var initialMs = watch.Elapsed.TotalMilliseconds;
                            var snapshotBytes = System.Text.Encoding.UTF8.GetByteCount(frame.GetRawText());
                            Assert.True(snapshotBytes <= ConversationEvents.MaxSnapshotBytes);
                            var initialAllocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                            // All canonical read results are consumed; history repair is included
                            // rather than claiming a small SSE window eliminates REST work.
                            async Task<(double Milliseconds, long Bytes)> ReadHistory()
                            {
                                var historyWatch = Stopwatch.StartNew();
                                var paths = new[] { "messages", "reasoning-messages?includeContent=false", "runs", "tool-executions?includeOutput=false",
                                "exec-jobs", "compactions?history=true", "compactions?succeededOnly=true&limit=1", "attachments" };
                                var lengths = await Task.WhenAll(paths.Select(async endpoint =>
                                {
                                    using var history = await client.GetAsync($"/api/conversations/{conversation.Id}/{endpoint}", cancellation.Token);
                                    history.EnsureSuccessStatusCode();
                                    var body = await history.Content.ReadAsByteArrayAsync(cancellation.Token);
                                    using var parsed = JsonDocument.Parse(body);
                                    Assert.Equal(JsonValueKind.Array, parsed.RootElement.ValueKind);
                                    return body.LongLength;
                                }));
                                return (historyWatch.Elapsed.TotalMilliseconds, lengths.Sum());
                            }
                            var (historyMs, historyBytes) = await ReadHistory();
                            watch.Restart();
                            var durableAllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                            await using (var mutationConnection = new NpgsqlConnection(cs))
                            {
                                await mutationConnection.OpenAsync(cancellation.Token);
                                await using var mutate = new NpgsqlCommand("""
                                UPDATE messages SET content='fixture update '||@marker||repeat('m',1024)
                                WHERE id=(SELECT id FROM messages WHERE conversation_id=@conversation
                                    ORDER BY created_at DESC,id DESC LIMIT 1);
                                """, mutationConnection);
                                mutate.Parameters.AddWithValue("marker", Guid.NewGuid().ToString("N"));
                                mutate.Parameters.AddWithValue("conversation", conversation.Id);
                                await mutate.ExecuteNonQueryAsync(cancellation.Token);
                            }
                            factory.Services.GetRequiredService<AssistantDeltaBroadcaster>().NotifyDurableStateChanged(owner.Id, conversation.Id);
                            var durable = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                            Assert.Contains(durable.GetProperty("messages").EnumerateArray(), message =>
                                message.GetProperty("content").GetString()!.StartsWith("fixture update ", StringComparison.Ordinal));
                            var durableStateMs = watch.Elapsed.TotalMilliseconds;
                            var durableSnapshotBytes = System.Text.Encoding.UTF8.GetByteCount(durable.GetRawText());
                            var repair = live && !durable.GetProperty("coverage").GetProperty("historyComplete").GetBoolean();
                            long repairBytes = 0;
                            if (repair)
                            {
                                await ReadNamedFrame(reader, "conversation-history-invalidated", cancellation.Token);
                                var repairResult = await ReadHistory();
                                repairBytes = repairResult.Bytes;
                            }
                            var durableConvergedMs = watch.Elapsed.TotalMilliseconds;
                            var durableAllocated = GC.GetTotalAllocatedBytes(precise: true) - durableAllocatedBefore;
                            // Reconstruct this exact owned row DTO graph for an isolated
                            // idle-cache ownership probe. Reflection is test-only, outside
                            // timing/allocation intervals; exact wire bytes verify the graph.
                            var probeModel = JsonSerializer.Deserialize(frame.GetRawText(), snapshotType, probeOptions)!;
                            var reasoningProperty = snapshotType.GetProperty("ReasoningMessages")!;
                            var reasoningRows = ((IReadOnlyList<object>)reasoningProperty.GetValue(probeModel)!).Cast<JsonElement>()
                                .Select(row => row.TryGetProperty("content", out _)
                                    ? (object)JsonSerializer.Deserialize<ReasoningMessageResponse>(row.GetRawText(), probeOptions)!
                                    : JsonSerializer.Deserialize<ReasoningMessageMetadataResponse>(row.GetRawText(), probeOptions)!).ToArray();
                            reasoningProperty.SetValue(probeModel, reasoningRows);
                            var warmProbe = ConversationEvents.SerializeBounded(probeModel);
                            Assert.True(warmProbe.Span.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(frame.GetRawText())));
                            warmProbe = default;
                            var idleBefore = GC.GetTotalMemory(forceFullCollection: true);
                            var idlePayload = ConversationEvents.SerializeBounded(probeModel);
                            Assert.True(MemoryMarshal.TryGetArray(idlePayload, out var owned));
                            var retainedCapacity = owned.Array!.LongLength;
                            var idleRetainedHeap = GC.GetTotalMemory(forceFullCollection: true) - idleBefore;
                            GC.KeepAlive(idlePayload);
                            GC.KeepAlive(probeModel);
                            process.Refresh();
                            if (repetition >= 0)
                            {
                                var measurement = JsonSerializer.Serialize(new
                                {
                                    region = large ? "large-valid-baseline" : "small-complete",
                                    live,
                                    repetition,
                                    initialMs,
                                    snapshotBytes,
                                    initialAllocated,
                                    historyMs,
                                    historyBytes,
                                    durableStateMs,
                                    durableConvergedMs,
                                    durableSnapshotBytes,
                                    repairBytes,
                                    durableAllocated,
                                    initialConvergedMs = initialMs + historyMs,
                                    initialTotalPayloadBytes = snapshotBytes + historyBytes,
                                    durableTotalPayloadBytes = durableSnapshotBytes + repairBytes,
                                    retainedCapacity,
                                    idleRetainedHeap,
                                    // Normal partial invalidation follows state publication and needs one
                                    // history read; complete windows need none. These are separate measured
                                    // operations, not an invented combined concurrency/tail distribution.
                                    durableRepairRequired = repair,
                                    processWorkingSet = process.WorkingSet64
                                });
                                Console.WriteLine("LIVE_SNAPSHOT_MEASUREMENT " + measurement);
                                if (Environment.GetEnvironmentVariable("HARNESS_LIVE_SNAPSHOT_REPORT") is { Length: > 0 } report)
                                    await File.AppendAllTextAsync(report, measurement + "\n");
                            }
                        }
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
