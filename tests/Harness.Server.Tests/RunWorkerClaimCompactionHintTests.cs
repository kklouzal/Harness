using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    // The claim reports whether the run's scope has an active compaction, so the run's first
    // context load can omit compacted-prefix payloads without an extra query.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaimReportsWhetherTheRunScopeHasAnActiveCompaction(bool compacted)
    {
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
                            context_maximum_tokens, context_usage_unit, model, content, recent_content, completed_at)
                        SELECT gen_random_uuid(), @owner, @conversation, 'succeeded', 'ordinary_turn', m.id, m.created_at,
                            1, 20, repeat('b', 64), 100, 180, 120, 200, 'tokens', 'summary-model', 'Summary.', '',
                            clock_timestamp()
                        FROM messages m WHERE m.conversation_id=@conversation AND m.run_id IS NULL AND m.role='assistant'
                        RETURNING id)
                    UPDATE execution_scopes SET active_compaction_id=(SELECT id FROM compaction)
                    WHERE conversation_id=@conversation AND owner_user_id=@owner AND kind='ordinary';
                    """, connection);
                command.Parameters.AddWithValue("owner", fixture.UserId);
                command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            }
            var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
            Assert.Equal(fixture.RunId, claim.Id);
            Assert.Equal(compacted, claim.HasActiveCompaction);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
        }
    }
}
