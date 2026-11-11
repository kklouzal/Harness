using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelRuntimeCountsPostgreSqlCases
    {
        // The Channels page polls these counts; they cover only the unsettled and failed rows of
        // this account (docs/channels.md), through partial indexes that leave settled history out.
        [PostgreSqlFact]
        public async Task RuntimeCountsTheAccountsUnsettledAndFailedWorkOnly()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-runtime-counts-{Guid.NewGuid():N}", "Channel runtime counts"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner,
                    configureServices: services => services.AddSingleton<IChannelPlugin>(new TestChannelPlugin()));
                using var client = factory.CreateClient();
                async Task<Guid> CreateAccountAsync(string name)
                {
                    using var create = await client.PostAsJsonAsync("/api/channel-accounts", new
                    {
                        name,
                        type = TestChannelPlugin.Type,
                        configuration = new { endpoint = "https://channels.example/api/" }
                    });
                    Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                    return (await Json(create)).GetProperty("id").GetGuid();
                }
                var account = await CreateAccountAsync("Counted");
                var other = await CreateAccountAsync("Other");
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        WITH events AS (
                            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind,
                                conversation_kind, native_scope_id, native_conversation_id, native_user_id,
                                native_message_id, content, status)
                            SELECT gen_random_uuid(), @owner, acct, 'message:' || acct || ':' || n, 'message', 'group',
                                   'server', 'channel', 'user', 'm' || n, 'text', status
                            FROM unnest(ARRAY[@account, @other]) acct,
                                 unnest(ARRAY['received','processing','failed','failed','admitted','ignored'])
                                     WITH ORDINALITY s(status, n)
                            RETURNING id, account_id, native_message_id
                        ), outbox AS (
                            INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id,
                                conversation_kind, native_scope_id, native_conversation_id, content, status)
                            SELECT gen_random_uuid(), @owner, e.account_id, e.id, 'group', 'server', 'channel', 'reply',
                                   (ARRAY['queued','sending','indeterminate','rejected','failed','sent'])[substr(e.native_message_id, 2)::integer]
                            FROM events e
                            RETURNING 1
                        )
                        INSERT INTO channel_topology_events (id, account_id, event_key, kind,
                            native_scope_id, status, occurred_at)
                        SELECT gen_random_uuid(), acct, 'topology:' || n, 'scope_available', 'server', status,
                               clock_timestamp()
                        FROM unnest(ARRAY[@account, @other]) acct,
                             unnest(ARRAY['received','processing','failed','applied']) WITH ORDINALITY s(status, n);
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("account", account);
                    seed.Parameters.AddWithValue("other", other);
                    await seed.ExecuteNonQueryAsync();
                }
                using var runtime = await client.GetAsync($"/api/channel-accounts/{account}/runtime");
                Assert.Equal(HttpStatusCode.OK, runtime.StatusCode);
                var body = await Json(runtime);
                Assert.Equal("stopped", body.GetProperty("status").GetString());
                Assert.Equal(
                    (2, 2, 2, 2, 1, 2, 1),
                    (body.GetProperty("pendingInbound").GetInt32(), body.GetProperty("failedInbound").GetInt32(),
                     body.GetProperty("queuedOutbound").GetInt32(), body.GetProperty("failedOutbound").GetInt32(),
                     body.GetProperty("indeterminateOutbound").GetInt32(), body.GetProperty("pendingMaintenance").GetInt32(),
                     body.GetProperty("failedMaintenance").GetInt32()));
                using (var missing = await client.GetAsync($"/api/channel-accounts/{Guid.NewGuid()}/runtime"))
                    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

                // The failures behind those counts are listed (no message text), and dismissing them empties the list and
                // the counts without touching the other connection or the rows' status.
                Guid[] listedIds;
                using (var listed = await client.GetAsync($"/api/channel-accounts/{account}/failures"))
                {
                    var listedBody = await Json(listed);
                    Assert.Equal(5, listedBody.GetProperty("total").GetInt64());
                    var failures = listedBody.GetProperty("failures").EnumerateArray().ToArray();
                    listedIds = [.. failures.Select(failure => failure.GetProperty("id").GetGuid())];
                    Assert.Equal(["failed", "failed", "failed", "indeterminate", "rejected"],
                        failures.Select(failure => failure.GetProperty("status").GetString()).Order(StringComparer.Ordinal));
                    Assert.Equal(2, failures.Count(failure => failure.GetProperty("direction").GetString() == "inbound"));
                    Assert.DoesNotContain("reply", listed.Content.ReadAsStringAsync().Result, StringComparison.Ordinal);
                }
                // Only what is named is dismissed: four of the five listed leave one, and an empty or foreign list is refused or does nothing.
                using (var none = await client.PostAsJsonAsync($"/api/channel-accounts/{account}/failures/dismiss", new { ids = Array.Empty<Guid>() }))
                    Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
                using (var foreign = await client.PostAsJsonAsync($"/api/channel-accounts/{other}/failures/dismiss", new { ids = listedIds }))
                    Assert.Equal(0, (await Json(foreign)).GetProperty("dismissed").GetInt64());
                using (var some = await client.PostAsJsonAsync($"/api/channel-accounts/{account}/failures/dismiss", new { ids = listedIds[..4] }))
                {
                    var dismissedSome = await Json(some);
                    Assert.Equal((4, 1), (dismissedSome.GetProperty("dismissed").GetInt64(), dismissedSome.GetProperty("remaining").GetInt64()));
                }
                using (var listed = await client.GetAsync($"/api/channel-accounts/{account}/failures"))
                    Assert.Equal(listedIds[4], Assert.Single((await Json(listed)).GetProperty("failures").EnumerateArray()).GetProperty("id").GetGuid());
                // A dismissed row that changes again (fails again) counts again.
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var again = new NpgsqlCommand(
                        "UPDATE channel_inbound_events SET updated_at=clock_timestamp() WHERE id = ANY(@ids) AND status='failed'", connection);
                    again.Parameters.AddWithValue("ids", listedIds[..4]);
                    await again.ExecuteNonQueryAsync();
                }
                using (var listed = await client.GetAsync($"/api/channel-accounts/{account}/failures"))
                    listedIds = [.. (await Json(listed)).GetProperty("failures").EnumerateArray().Select(failure => failure.GetProperty("id").GetGuid())];
                Assert.InRange(listedIds.Length, 2, 5);
                using (var dismiss = await client.PostAsJsonAsync($"/api/channel-accounts/{account}/failures/dismiss", new { ids = listedIds }))
                    Assert.Equal((long)listedIds.Length, (await Json(dismiss)).GetProperty("dismissed").GetInt64());
                using (var listed = await client.GetAsync($"/api/channel-accounts/{account}/failures"))
                    Assert.Empty((await Json(listed)).GetProperty("failures").EnumerateArray());
                using (var after = await client.GetAsync($"/api/channel-accounts/{account}/runtime"))
                {
                    var counts = await Json(after);
                    Assert.Equal((2, 0, 2, 0, 0), (counts.GetProperty("pendingInbound").GetInt32(), counts.GetProperty("failedInbound").GetInt32(),
                        counts.GetProperty("queuedOutbound").GetInt32(), counts.GetProperty("failedOutbound").GetInt32(),
                        counts.GetProperty("indeterminateOutbound").GetInt32()));
                }
                using (var untouched = await client.GetAsync($"/api/channel-accounts/{other}/runtime"))
                    Assert.Equal(2, (await Json(untouched)).GetProperty("failedInbound").GetInt32());

                // The bounding partial indexes exist as declared.
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var indexes = new NpgsqlCommand("""
                        SELECT string_agg(indexname || ':' || substr(indexdef, strpos(indexdef, ' USING ')), E'\n' ORDER BY indexname)
                        FROM pg_indexes WHERE schemaname = current_schema() AND indexname IN ('channel_inbound_events_account_attention_idx',
                            'channel_outbox_account_attention_idx', 'channel_topology_events_account_failed_idx');
                        """, connection);
                    Assert.Equal(
                        "channel_inbound_events_account_attention_idx: USING btree (owner_user_id, account_id, status) WHERE (status = ANY (ARRAY['received'::text, 'processing'::text, 'failed'::text]))\n"
                        + "channel_outbox_account_attention_idx: USING btree (owner_user_id, account_id, status) WHERE (status = ANY (ARRAY['indeterminate'::text, 'rejected'::text, 'failed'::text]))\n"
                        + "channel_topology_events_account_failed_idx: USING btree (account_id) WHERE (status = 'failed'::text)",
                        await indexes.ExecuteScalarAsync() as string);
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            }
        }
    }
}
