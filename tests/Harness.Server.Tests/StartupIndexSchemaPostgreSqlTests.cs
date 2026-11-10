using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class AccountingTupleSchemaPostgreSqlTests
{

    /// <summary>One of AccountingTupleSchemaPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class StartupIndexSchemaPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task CurrentStartupIndexesRetainIdentityAndPhysicalTuningAcrossInitialization()
        {
            await using var fixture = await Fixture.CreateAsync();
            await fixture.ExecuteAsync("ALTER INDEX reasoning_messages_conversation_order_idx SET (fillfactor=80)");
            var before = await fixture.ReadIndexOidsAsync();
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.Equal(before.OrderBy(pair => pair.Key), (await fixture.ReadIndexOidsAsync()).OrderBy(pair => pair.Key));
            Assert.True(await fixture.ScalarAsync<bool>("SELECT reloptions=ARRAY['fillfactor=80'] FROM pg_class WHERE oid='reasoning_messages_conversation_order_idx'::regclass"));
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.Equal(before.OrderBy(pair => pair.Key), (await fixture.ReadIndexOidsAsync()).OrderBy(pair => pair.Key));
        }

        [PostgreSqlTheory]
        [InlineData("reasoning_messages_conversation_order_idx", "reasoning_messages", "(conversation_id, created_at DESC, id)")]
        [InlineData("reasoning_messages_conversation_order_idx", "reasoning_messages", "(conversation_id, created_at NULLS FIRST, id)")]
        [InlineData("reasoning_messages_conversation_order_idx", "reasoning_messages", "(conversation_id, created_at, id) INCLUDE (run_sequence)")]
        [InlineData("reasoning_messages_conversation_order_idx", "reasoning_messages", "(conversation_id, created_at, id) WHERE run_id IS NOT NULL")]
        [InlineData("reasoning_messages_conversation_order_idx", "reasoning_messages", "(conversation_id, id, created_at)")]
        [InlineData("agent_memories_scope_model_idx", "agent_memories", "(owner_user_id,agent_id,embedding_provider text_pattern_ops,embedding_model,embedding_dimensions,created_at DESC,memory_id)")]
        [InlineData("agent_memories_scope_model_idx", "agent_memories", "(owner_user_id,agent_id,embedding_provider COLLATE \"C\",embedding_model,embedding_dimensions,created_at DESC,memory_id)")]
        [InlineData("agent_memories_scope_model_idx", "agent_memories", "(owner_user_id,agent_id,embedding_provider,embedding_model,embedding_dimensions,created_at,memory_id)")]
        [InlineData("channel_outbox_route_work_idx", "channel_outbox", "(owner_user_id,account_id,conversation_kind,native_scope_id,native_conversation_id,native_thread_id,native_target_user_id,native_group_id,created_at,source_run_sequence,id)")]
        [InlineData("channel_outbox_route_work_idx", "channel_outbox", "(owner_user_id,account_id,conversation_kind,native_scope_id,native_conversation_id,native_thread_id,native_target_user_id,native_group_id,created_at,source_run_sequence,id) WHERE status='queued'")]
        [InlineData("conversation_compactions_owner_success_order_idx", "conversation_compactions", "(owner_user_id,conversation_id,created_at,id)")]
        [InlineData("conversation_compactions_owner_success_order_idx", "conversation_compactions", "(owner_user_id,conversation_id,id,created_at) WHERE status='succeeded'")]
        [InlineData("managed_attachment_retirements_pending_source_idx", "managed_attachment_retirements", "(owner_user_id,source_channel_event_id,channel_source_mutation_revision)")]
        [InlineData("managed_attachment_retirements_pending_source_idx", "managed_attachment_retirements", "(owner_user_id,channel_source_mutation_revision,source_channel_event_id) WHERE completed_at IS NULL AND reason='channel_discarded'")]
        [InlineData("managed_attachment_retirements_pending_source_idx", "managed_attachment_retirements", "(owner_user_id,source_channel_event_id,channel_source_mutation_revision) WHERE completed_at IS NULL")]
        public async Task OwnedStartupIndexesRepairNoncanonicalOrderingShapeAndSemantics(string name, string table, string suffix)
        {
            await using var fixture = await Fixture.CreateAsync();
            var canonical = await fixture.ScalarAsync<string>("SELECT pg_get_indexdef(to_regclass(@name))", ("name", name));
            await fixture.ExecuteAsync($"DROP INDEX {name}; CREATE INDEX {name} ON {table} {suffix}");
            var before = await fixture.ReadIndexOidsAsync();
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.NotEqual(before[name], (await fixture.ReadIndexOidsAsync())[name]);
            Assert.Equal(canonical, await fixture.ScalarAsync<string>("SELECT pg_get_indexdef(to_regclass(@name))", ("name", name)));
            var repaired = await fixture.ReadIndexOidsAsync();
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.Equal(repaired.OrderBy(pair => pair.Key), (await fixture.ReadIndexOidsAsync()).OrderBy(pair => pair.Key));
        }

        [PostgreSqlTheory]
        [InlineData("agent_memories_scope_model_idx", true)]
        [InlineData("reasoning_messages_conversation_order_idx", true)]
        [InlineData("channel_outbox_route_work_idx", true)]
        [InlineData("conversation_compactions_owner_success_order_idx", true)]
        [InlineData("managed_attachment_retirements_pending_source_idx", true)]
        [InlineData("reasoning_messages_conversation_order_idx", false)]
        public async Task ForeignReservedIndexNamesFailAtomicallyWithoutRemovingTheObject(string name, bool index)
        {
            await using var fixture = await Fixture.CreateAsync();
            await fixture.ExecuteAsync($"DROP INDEX {name}; CREATE TABLE owned_operator_table (id integer NOT NULL)");
            await fixture.ExecuteAsync(index
                ? $"CREATE INDEX {name} ON owned_operator_table(id)"
                : $"CREATE TABLE {name} (id integer NOT NULL)");
            var before = await fixture.ScalarAsync<uint>("SELECT to_regclass(@name)::oid", ("name", name));
            var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(fixture.Configuration));
            Assert.Contains("reserved startup index name", failure.MessageText, StringComparison.Ordinal);
            Assert.Equal(before, await fixture.ScalarAsync<uint>("SELECT to_regclass(@name)::oid", ("name", name)));
            Assert.True(await fixture.ScalarAsync<bool>("SELECT to_regclass('owned_operator_table') IS NOT NULL"));
        }

        [PostgreSqlFact]
        public async Task ConstraintBackedReservedIndexIsNotRemovedToRepairItsDefinition()
        {
            await using var fixture = await Fixture.CreateAsync();
            await fixture.ExecuteAsync("""
                DROP INDEX reasoning_messages_conversation_order_idx;
                ALTER TABLE reasoning_messages ADD CONSTRAINT reasoning_messages_conversation_order_idx UNIQUE(conversation_id,id);
                """);
            var before = await fixture.ReadIndexOidsAsync();
            var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(fixture.Configuration));
            Assert.Contains("backs a constraint", failure.MessageText, StringComparison.Ordinal);
            Assert.Equal(before["reasoning_messages_conversation_order_idx"], (await fixture.ReadIndexOidsAsync())["reasoning_messages_conversation_order_idx"]);
            Assert.True(await fixture.ScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='reasoning_messages'::regclass AND conname='reasoning_messages_conversation_order_idx')"));
        }
    }
}
