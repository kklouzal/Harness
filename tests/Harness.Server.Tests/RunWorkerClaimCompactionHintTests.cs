using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerClaimCompactionHintCases
    {
        // The claim reports CompactedHistoryPayload.OmitSql for the run's scope, so the run's first
        // context load picks its form without an extra query: no compaction or a stored prefix below
        // the break-even uses the full load; a prefix at the break-even, or a compaction without a
        // stored row (recovery, computed bound), uses the omitting form.
        [PostgreSqlTheory]
        [InlineData("none", false)]
        [InlineData("below", false)]
        [InlineData("at_break_even", true)]
        [InlineData("unstored", true)]
        public async Task ClaimReportsWhetherTheRunScopeHasAnActiveCompaction(string state, bool expected)
        {
            var compacted = state != "none";
            var fixture = await CreateFixture();
            try
            {
                if (compacted)
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var command = new NpgsqlCommand("""
                        WITH compaction AS (
                            INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status,
                                cutoff_kind, cutoff_source_id, cutoff_created_at, source_unit_count, source_rendered_tokens,
                                source_digest, output_rendered_tokens, context_tokens_before, context_tokens_after,
                                context_maximum_tokens, context_usage_unit, model, content, recent_content, completed_at,
                                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                                provider_request_timeout_seconds, provider_configuration)
                            SELECT gen_random_uuid(), @owner, @conversation, 'succeeded', 'ordinary_turn', m.id, m.created_at,
                                1, 20, repeat('b', 64), 100, 180, 120, 200, 'tokens', 'summary-model', 'Summary.', '',
                                clock_timestamp(), p.id, p.name, p.type, p.base_url, 'summary-model',
                                p.request_timeout_seconds, p.configuration
                            FROM messages m JOIN providers p ON p.id=harness_effective_chat_provider(@owner)
                            WHERE m.conversation_id=@conversation AND m.run_id IS NULL AND m.role='assistant'
                            RETURNING id)
                        UPDATE execution_scopes SET active_compaction_id=(SELECT id FROM compaction)
                        WHERE conversation_id=@conversation AND owner_user_id=@owner AND kind='ordinary';
                        """, connection);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                    const string active = """
                        payload_compaction_id=(SELECT active_compaction_id FROM execution_scopes
                            WHERE conversation_id=@conversation AND kind='ordinary')
                        """;
                    await using var stored = new NpgsqlCommand(state switch
                    {
                        "below" => $"SELECT payload_prefix_bytes < @break_even FROM conversation_compaction_payload_floors WHERE {active}",
                        "at_break_even" => $"UPDATE conversation_compaction_payload_floors SET payload_prefix_bytes=@break_even WHERE {active}",
                        _ => $"DELETE FROM conversation_compaction_payload_floors WHERE {active}",
                    }, connection);
                    stored.Parameters.AddWithValue("break_even", CompactedHistoryPayload.OmissionBreakEvenBytes);
                    stored.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    if (state == "below")
                        Assert.True(Assert.IsType<bool>(await stored.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
                    else
                        Assert.Equal(1, await stored.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
                Assert.Equal(fixture.RunId, claim.Id);
                Assert.Equal(expected, claim.OmitCompactedPayloads);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
