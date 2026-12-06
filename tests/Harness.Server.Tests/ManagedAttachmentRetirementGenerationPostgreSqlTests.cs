using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ManagedAttachmentRetirementGenerationPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task MissingLegacyGenerationUpgradesToUnknownWithoutInferringTheCurrentPayloadAndReplays()
    {
        await using var fixture = await Fixture.CreateAsync();
        var copy = await fixture.InsertAsync("channel_discarded", null);
        await fixture.ExecuteAsync("ALTER TABLE managed_attachment_retirements DROP COLUMN channel_source_mutation_revision CASCADE");
        var before = await fixture.ReceiptAsync(copy);
        await fixture.ApplySchemaAsync();
        Assert.Equal(before, await fixture.ReceiptAsync(copy, omitGeneration: true));
        Assert.True(await fixture.BooleanAsync("SELECT channel_source_mutation_revision IS NULL FROM managed_attachment_retirements WHERE attachment_id=@copy", copy));
        Assert.True(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt, CancellationToken.None));
        var constraint = await fixture.ScalarAsync<uint>("SELECT oid FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass AND conname='managed_attachment_retirements_source_generation_check'");
        var after = await fixture.ReceiptAsync(copy);
        await fixture.ApplySchemaAsync();
        Assert.Equal(after, await fixture.ReceiptAsync(copy));
        Assert.Equal(constraint, await fixture.ScalarAsync<uint>("SELECT oid FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass AND conname='managed_attachment_retirements_source_generation_check'"));
        var immutable = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(
            "UPDATE managed_attachment_retirements SET channel_source_mutation_revision=7 WHERE attachment_id=@copy", copy));
        Assert.Equal(PostgresErrorCodes.CheckViolation, immutable.SqlState);
    }

    [PostgreSqlTheory]
    [InlineData("user_deleted")]
    [InlineData("abandoned")]
    public async Task IndependentUnknownGenerationRetirementDoesNotContainAFlaggedChannelPayload(string reason)
    {
        await using var fixture = await Fixture.CreateAsync();
        var copy = await fixture.InsertAsync(reason, null);
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt, CancellationToken.None));
        Assert.True(await fixture.BooleanAsync("SELECT completed_at IS NULL AND channel_source_mutation_revision IS NULL FROM managed_attachment_retirements WHERE attachment_id=@copy", copy));
    }

    [PostgreSqlFact]
    public async Task CurrentAndUnknownChannelCleanupWaitButOldGenerationAndStaleClaimsDoNot()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.InsertAsync("channel_discarded", 6);
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt, CancellationToken.None));
        var current = await fixture.InsertAsync("channel_discarded", 7);
        Assert.True(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt, CancellationToken.None));
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt with { AttemptCount = 2 }, CancellationToken.None));
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt with { SourceMutationRevision = 6 }, CancellationToken.None));
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt with { AccountId = Guid.NewGuid() }, CancellationToken.None));
        await fixture.CompleteAsync(current);
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt, CancellationToken.None));
        await fixture.InsertAsync("channel_discarded", null);
        Assert.True(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt, CancellationToken.None));
        await fixture.ExecuteAsync("UPDATE channel_inbound_events SET disposition='message_edited'");
        Assert.False(await fixture.Store.HasPendingCurrentAttachmentCleanupAsync(fixture.Receipt, CancellationToken.None));
    }

    [PostgreSqlTheory]
    [InlineData("requeue")]
    [InlineData("finish")]
    [InlineData("finish_response")]
    public async Task StaleSourceActorCannotEraseNewerPendingContainmentOrDiagnostic(string operation)
    {
        await using var fixture = await Fixture.CreateAsync();
        var copy = await fixture.InsertAsync("channel_discarded", 7);
        var before = await fixture.ReceiptAsync(copy);
        await fixture.ExecuteAsync("UPDATE channel_inbound_events SET error='Current-generation cleanup is pending.'");
        // Native editing advances semantic generation independently of this
        // same still-owned attempt. Exercise the actor's previous source proof.
        var stale = fixture.Receipt with { SourceMutationRevision = 6 };
        switch (operation)
        {
            case "requeue":
                await fixture.Store.RequeueAsync(stale, TimeSpan.Zero, "obsolete_retry", CancellationToken.None);
                break;
            case "finish":
                Assert.False(await fixture.Store.FinishAsync(stale, "failed", "obsolete_failure", "Old diagnostic", CancellationToken.None));
                break;
            case "finish_response":
                Assert.False(await fixture.Store.FinishWithResponseAsync(stale, "failed", "obsolete_failure", "Old public reply", CancellationToken.None));
                break;
            default: throw new InvalidOperationException("Unknown owned stale-source operation.");
        }
        Assert.True(await fixture.ScalarAsync<bool>("""
            SELECT status='received' AND disposition='attachment_cleanup_pending'
                AND error='Current-generation cleanup is pending.' AND source_mutation_revision=7
                AND attempt_count=3 FROM channel_inbound_events;
            """));
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox"));
        Assert.Equal(before, await fixture.ReceiptAsync(copy));
    }

    [PostgreSqlTheory]
    [InlineData("channel_discarded", -1L, true)]
    [InlineData("channel_discarded", 0L, false)]
    [InlineData("user_deleted", 0L, true)]
    [InlineData("abandoned", 0L, true)]
    public async Task InvalidOperationGenerationTuplesCannotCreateAReceipt(string reason, long revision, bool channelSource)
    {
        await using var fixture = await Fixture.CreateAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() => fixture.InsertAsync(reason, revision, channelSource));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal("managed_attachment_retirements_source_generation_check", failure.ConstraintName);
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM managed_attachment_retirements"));
    }

    [PostgreSqlTheory]
    [InlineData("type")]
    [InlineData("default")]
    [InlineData("unknown_constraint")]
    [InlineData("reserved_constraint")]
    [InlineData("invalid_retained_value")]
    public async Task IncompatibleRetainedGenerationFailsMigrationAtomicallyWithoutRepair(string defect)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.InsertAsync("channel_discarded", null);
        var mutation = defect switch
        {
            "type" => "ALTER TABLE managed_attachment_retirements ALTER COLUMN channel_source_mutation_revision TYPE integer",
            "default" => "ALTER TABLE managed_attachment_retirements ALTER COLUMN channel_source_mutation_revision SET DEFAULT 0",
            "unknown_constraint" => "ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_source_generation_check; ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_source_generation_check CHECK(TRUE)",
            "reserved_constraint" => "ALTER TABLE managed_attachment_retirements ADD CONSTRAINT __harness_retirement_generation_check CHECK(TRUE)",
            "invalid_retained_value" => "ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_source_generation_check; ALTER TABLE managed_attachment_retirements DISABLE TRIGGER managed_attachment_retirement_identity; UPDATE managed_attachment_retirements SET channel_source_mutation_revision=-1; ALTER TABLE managed_attachment_retirements ENABLE TRIGGER managed_attachment_retirement_identity",
            _ => throw new InvalidOperationException("Unknown private schema corruption.")
        };
        await fixture.ExecuteAsync(mutation);
        var before = await fixture.SnapshotAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(fixture.ApplySchemaAsync);
        Assert.Equal(defect == "invalid_retained_value" ? PostgresErrorCodes.CheckViolation : "P0001", failure.SqlState);
        Assert.Equal(before, await fixture.SnapshotAsync());
    }

    private sealed class Fixture(string rootString, string schema, NpgsqlConnection connection,
        string connectionString, ChannelInboundReceipt receipt) : IAsyncDisposable
    {
        internal ChannelInboundReceipt Receipt => receipt;
        internal ChannelInboxStore Store { get; } = new(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build(),
            new ChannelInboxWakeSignal(), new ChannelTransportWakeSignal());

        internal static async Task<Fixture> CreateAsync()
        {
            var rootString = PostgreSqlFactAttribute.ConnectionString!;
            var schema = "retirement_generation_" + Guid.NewGuid().ToString("N");
            await using (var root = new NpgsqlConnection(rootString))
            {
                await root.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", root);
                await create.ExecuteNonQueryAsync();
            }
            var cs = new NpgsqlConnectionStringBuilder(rootString) { SearchPath = $"{schema},public" }.ConnectionString;
            var connection = new NpgsqlConnection(cs);
            var receipt = new ChannelInboundReceipt(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "generation", "message", "group",
                new("scope", "room", null), "native-user", null, "native-message", null, "Fixture payload", null,
                "active", null, [], [], 3, 4, SourceMutationRevision: 7, AttachmentCleanupPending: true);
            var fixture = new Fixture(rootString, schema, connection, cs, receipt);
            try
            {
                await connection.OpenAsync();
                await fixture.ExecuteAsync("""
                    CREATE TABLE message_attachments(id uuid PRIMARY KEY);
                    CREATE TABLE channel_inbound_events(id uuid PRIMARY KEY,owner_user_id uuid NOT NULL,
                        account_id uuid NOT NULL,conversation_id uuid,status text NOT NULL,attempt_count integer NOT NULL,
                        turn_revision integer NOT NULL,source_mutation_revision bigint NOT NULL,disposition text,disposition_detail text,
                        error text,available_at timestamptz NOT NULL DEFAULT clock_timestamp(),lease_until timestamptz,
                        updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),conversation_kind text NOT NULL DEFAULT 'group',
                        native_scope_id text,native_conversation_id text NOT NULL DEFAULT 'room',native_thread_id text,
                        native_user_id text NOT NULL DEFAULT 'native-user',native_group_id text,
                        steering_run_id uuid,steering_binding_id uuid);
                    CREATE TABLE channel_outbox(id uuid PRIMARY KEY,owner_user_id uuid,account_id uuid,source_event_id uuid,
                        conversation_kind text,native_scope_id text,native_conversation_id text,native_thread_id text,
                        native_target_user_id text,native_group_id text,content text,presentation jsonb,presentation_pending boolean);
                    INSERT INTO channel_inbound_events(id,owner_user_id,account_id,status,attempt_count,turn_revision,
                        source_mutation_revision,disposition)
                    VALUES(@id,@owner,@account,'processing',3,4,7,'attachment_cleanup_pending');
                    """);
                await fixture.ApplySchemaAsync();
                return fixture;
            }
            catch (Exception primary)
            {
                try { await fixture.DisposeAsync(); }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }

        internal async Task ApplySchemaAsync()
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(ManagedAttachmentRetirements.SchemaSql, connection, transaction);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            await TestDatabase.GrantRuntimeAsync(connectionString, schema);
        }
        internal async Task<Guid> InsertAsync(string reason, long? revision, bool channelSource = true)
        {
            var id = Guid.NewGuid();
            await using var command = Command("""
                INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                    workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                    source_channel_event_id,native_source_attachment_id,reason,channel_source_mutation_revision)
                VALUES(@copy,@owner,@agent,@conversation,'inbox/'||@copy::text||'/fixture.txt','fixture.txt','inbox',0,
                    decode(repeat('00',32),'hex'),@source,@native,@reason,@generation);
                """, id);
            command.Parameters.AddWithValue("agent", Guid.NewGuid()); command.Parameters.AddWithValue("conversation", Guid.NewGuid());
            command.Parameters.Add("source", NpgsqlDbType.Uuid).Value = channelSource ? receipt.Id : DBNull.Value;
            command.Parameters.Add("native", NpgsqlDbType.Text).Value = channelSource ? "fixture-native" : DBNull.Value;
            command.Parameters.AddWithValue("reason", reason);
            command.Parameters.Add("generation", NpgsqlDbType.Bigint).Value = (object?)revision ?? DBNull.Value;
            await command.ExecuteNonQueryAsync();
            return id;
        }
        internal Task CompleteAsync(Guid id) => ExecuteAsync("""
            UPDATE managed_attachment_retirements SET capture_attempt_id=gen_random_uuid(),capture_started_at=clock_timestamp(),
                captured_at=clock_timestamp(),completed_at=clock_timestamp() WHERE attachment_id=@copy;
            """, id);
        internal Task<string> ReceiptAsync(Guid copy, bool omitGeneration = false) => ScalarAsync<string>(
            "SELECT (to_jsonb(receipt)" + (omitGeneration ? "-'channel_source_mutation_revision'" : "") + ")::text FROM managed_attachment_retirements receipt WHERE attachment_id=@copy", copy);
        internal Task<bool> BooleanAsync(string sql, Guid copy) => ScalarAsync<bool>(sql, copy);
        internal Task<string> SnapshotAsync() => ScalarAsync<string>("""
            SELECT json_build_object('rows',(SELECT json_agg(row_to_json(receipt) ORDER BY attachment_id) FROM managed_attachment_retirements receipt),
                'constraints',(SELECT json_agg(row_to_json(c) ORDER BY oid) FROM pg_constraint c WHERE conrelid='managed_attachment_retirements'::regclass),
                'column',(SELECT row_to_json(a) FROM pg_attribute a WHERE attrelid='managed_attachment_retirements'::regclass AND attname='channel_source_mutation_revision'),
                'default',(SELECT json_agg(row_to_json(d) ORDER BY oid) FROM pg_attrdef d WHERE adrelid='managed_attachment_retirements'::regclass))::text;
            """);
        internal async Task ExecuteAsync(string sql, Guid? copy = null)
        { await using var command = Command(sql, copy); await command.ExecuteNonQueryAsync(); }
        internal async Task<T> ScalarAsync<T>(string sql, Guid? copy = null)
        { await using var command = Command(sql, copy); return (T)(await command.ExecuteScalarAsync())!; }
        private NpgsqlCommand Command(string sql, Guid? copy)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", receipt.Id); command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
            command.Parameters.AddWithValue("account", receipt.AccountId);
            if (copy is not null) command.Parameters.AddWithValue("copy", copy.Value);
            return command;
        }
        public async ValueTask DisposeAsync()
        {
            Exception? failure = null;
            try { await connection.DisposeAsync(); } catch (Exception error) { failure = error; }
            try
            {
                await using var root = new NpgsqlConnection(rootString); await root.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", root);
                await drop.ExecuteNonQueryAsync();
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
