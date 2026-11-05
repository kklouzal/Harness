using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelNativeAvailabilitySchemaPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData("scope")]
    [InlineData("parent")]
    [InlineData("fixed_thread")]
    [InlineData("type")]
    [InlineData("other_blocker")]
    [InlineData("scope_permission")]
    [InlineData("exact_child")]
    [InlineData("child_blocker")]
    public async Task StartupFloorIncludesEveryCurrentIndependentFactAndPreservesFutureMicroseconds(string dimension)
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.MigrateAsync();
        const string future = "'2050-07-17T12:00:00.123456Z'::timestamptz";
        await fixture.ExecuteAsync(dimension switch
        {
            "scope" => $"UPDATE channel_bindings SET native_scope_observed_at={future} WHERE id=@binding",
            "parent" => $"UPDATE channel_bindings SET native_conversation_observed_at={future} WHERE id=@binding",
            "fixed_thread" => $"UPDATE channel_bindings SET native_subconversation_observed_at={future} WHERE id=@binding",
            "type" => $"UPDATE channel_bindings SET native_type_observed_at={future} WHERE id=@binding",
            "other_blocker" => $"UPDATE channel_bindings SET native_other_observed_at={future} WHERE id=@binding",
            "scope_permission" => $"INSERT INTO channel_native_scope_permissions VALUES(@account,'scope',FALSE,{future})",
            "exact_child" => $"INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,native_available,native_observed_at) VALUES(@owner,@binding,'child',FALSE,{future})",
            "child_blocker" => $"INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,native_blocker_reason,native_blocker_observed_at) VALUES(@owner,@binding,'child','view_permission_missing',{future})",
            _ => throw new InvalidOperationException("Unsupported owned observation dimension.")
        });
        Assert.Equal(new DateTime(2050, 7, 17, 12, 0, 0, DateTimeKind.Utc).AddTicks(1_234_560), await fixture.ObservedFloorAsync());
        await fixture.MigrateAsync();
        Assert.Equal(new DateTime(2050, 7, 17, 12, 0, 0, DateTimeKind.Utc).AddTicks(1_234_560), await fixture.ObservedFloorAsync());
    }

    [PostgreSqlFact]
    public async Task StartupFloorIsConnectionScopedAcrossItsOwnersAndRetryReadsNewAuthorityWithoutCacheOrReset()
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.MigrateAsync();
        await fixture.ExecuteAsync("""
            INSERT INTO channel_accounts VALUES(@other_account);
            INSERT INTO channel_routes VALUES(@owner,@other_account);
            INSERT INTO channel_bindings(id,owner_user_id,account_id,native_conversation_id,native_scope_observed_at)
                VALUES(@other_binding,@owner,@other_account,'other-account','infinity');
            INSERT INTO channel_native_scope_permissions VALUES(@other_account,'scope',FALSE,'infinity');
            INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,native_observed_at)
                VALUES(@owner,@other_binding,'other-child','infinity');
            """);
        Assert.Equal(new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc), await fixture.ObservedFloorAsync());
        // The bridge serves the whole connection, so another owner's observation there raises its floor.
        await fixture.ExecuteAsync("""
            INSERT INTO channel_routes VALUES(@other_owner,@account);
            INSERT INTO channel_bindings(id,owner_user_id,account_id,native_conversation_id,native_scope_observed_at)
                VALUES(@negative,@other_owner,@account,'other-owner','2028-01-01');
            """);
        Assert.Equal(new DateTime(2028, 1, 1, 0, 0, 0, DateTimeKind.Utc), (await fixture.ObservedFloorAsync())!.Value.ToUniversalTime());
        await fixture.ExecuteAsync("UPDATE channel_bindings SET native_type_observed_at='2050-01-01T00:00:00.000001Z'::timestamptz WHERE id=@binding");
        Assert.Equal(new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(10), await fixture.ObservedFloorAsync());
        await fixture.ExecuteAsync("UPDATE channel_bindings SET native_scope_observed_at='2027-01-01'::timestamptz WHERE id=@binding");
        Assert.Equal(new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(10), await fixture.ObservedFloorAsync());
    }

    [PostgreSqlFact]
    public async Task FirstStartWithNoObservationHasAnExplicitNullFloor()
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.ExecuteAsync("UPDATE channel_bindings SET native_observed_at=NULL WHERE id=@binding");
        await fixture.MigrateAsync();
        Assert.Null(await fixture.ObservedFloorAsync());
    }

    [PostgreSqlFact]
    public async Task ValidPreEpochFactsRemainExactAndAreNotCoercedToAnUnsignedStartupClock()
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.ExecuteAsync("UPDATE channel_bindings SET native_observed_at='1960-01-01T00:00:00.123456Z'::timestamptz WHERE id=@binding");
        await fixture.MigrateAsync();
        var expected = new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1_234_560);
        Assert.Equal(expected, await fixture.ObservedFloorAsync());
        Assert.Equal(-315_619_199_877L, new DateTimeOffset(expected).ToUnixTimeMilliseconds());
        await fixture.MigrateAsync();
        Assert.Equal(expected, await fixture.ObservedFloorAsync());
    }

    [PostgreSqlTheory]
    [InlineData("infinity")]
    [InlineData("-infinity")]
    public async Task NonfiniteOwnedObservationBlocksStartupWithoutCoercingOrMutatingAuthority(string value)
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.MigrateAsync();
        await fixture.ExecuteAsync($"UPDATE channel_bindings SET native_type_observed_at='{value}'::timestamptz WHERE id=@binding");
        var before = await fixture.SnapshotAsync();
        var failure = await Assert.ThrowsAsync<ChannelProtocolException>(() => fixture.ObservedFloorAsync());
        Assert.Contains("not finite", failure.Message, StringComparison.Ordinal);
        Assert.Equal(before, await fixture.SnapshotAsync());
    }

    [PostgreSqlFact]
    public async Task VisibleFallbackAuthorityTablesAreNeitherCurrentMigrationStateNorMutationTargets()
    {
        await using var fixture = await SchemaFixture.CreateAsync(withFallbackAuthority: true);
        await fixture.MigrateAsync();
        Assert.True(await fixture.ScalarAsync<bool>("SELECT c.relnamespace=current_schema()::regnamespace FROM pg_class c WHERE c.oid='channel_native_scope_permissions'::regclass"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT c.relnamespace=current_schema()::regnamespace FROM pg_class c WHERE c.oid='channel_native_child_facts'::regclass"));
        Assert.Equal(2L, await fixture.FallbackMarkersAsync());
        await fixture.MigrateAsync();
        Assert.Equal(2L, await fixture.FallbackMarkersAsync());
        await fixture.ExecuteAsync("DROP TABLE channel_native_child_facts CASCADE");
        await Assert.ThrowsAsync<PostgresException>(() => fixture.MigrateAsync());
        Assert.Equal(2L, await fixture.FallbackMarkersAsync());
    }

    [PostgreSqlFact]
    public async Task LegacyMigrationPreservesAvailabilityAndUnknownNegativeFloorsWithoutInventingRecovery()
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.ExecuteAsync("""
            INSERT INTO channel_bindings(id,owner_user_id,account_id,native_conversation_id,native_available,native_availability_reason,native_observed_at)
                VALUES(@negative,@owner,@account,'missing-parent',FALSE,'conversation_unavailable',@at);
            INSERT INTO channel_binding_subconversations(owner_user_id,binding_id,native_subconversation_id,native_available,native_availability_reason,native_observed_at)
                VALUES(@owner,@binding,'missing-child',FALSE,'subconversation_unavailable',@at);
            """);
        await fixture.MigrateAsync();
        Assert.True(await fixture.ScalarAsync<bool>("SELECT native_available AND native_scope_available IS TRUE AND native_conversation_available IS TRUE FROM channel_bindings WHERE id=@binding"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT NOT native_available AND native_conversation_available IS NULL AND native_scope_available IS NULL AND native_conversation_observed_at=@at AND native_availability_reason='conversation_unavailable' FROM channel_bindings WHERE id=@negative"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT native_available IS NULL AND native_observed_at=@at AND native_legacy_reason='subconversation_unavailable' FROM channel_native_child_facts WHERE binding_id=@binding"));
        Assert.False(await fixture.ScalarAsync<bool>("SELECT native_available FROM channel_binding_subconversations WHERE binding_id=@binding"));
        var before = await fixture.SnapshotAsync();
        await fixture.MigrateAsync();
        await fixture.MigrateAsync();
        Assert.Equal(before, await fixture.SnapshotAsync());
    }

    [PostgreSqlFact]
    public async Task LegacyScopeDenialBecomesCanonicalAndDominatesAnUnknownGrantOnAnotherRoute()
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.ExecuteAsync("""
            INSERT INTO channel_bindings(id,owner_user_id,account_id,native_conversation_id,native_available,native_availability_reason,native_observed_at)
                VALUES(@negative,@owner,@account,'denied-parent',FALSE,'view_permission_missing',@at);
            """);
        await fixture.MigrateAsync();
        Assert.True(await fixture.ScalarAsync<bool>("SELECT NOT view_text AND observed_at=@at FROM channel_native_scope_permissions WHERE account_id=@account AND native_scope_id='scope'"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT NOT native_available AND native_availability_reason='view_permission_missing' AND native_observed_at=@at FROM channel_bindings WHERE id=@binding"));
        var before = await fixture.SnapshotAsync();
        await fixture.MigrateAsync();
        Assert.Equal(before, await fixture.SnapshotAsync());
    }

    [PostgreSqlTheory]
    [InlineData("one_binding_fact")]
    [InlineData("orphan_scope_authority")]
    [InlineData("orphan_child_authority")]
    [InlineData("nullable_legacy_child")]
    public async Task PartialOrIncompatibleLegacyShapeRejectsMigrationAtomically(string shape)
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.ExecuteAsync(shape switch
        {
            "one_binding_fact" => "ALTER TABLE channel_bindings ADD COLUMN native_scope_available boolean",
            "orphan_scope_authority" => "CREATE TABLE channel_native_scope_permissions(marker integer)",
            "orphan_child_authority" => "CREATE TABLE channel_native_child_facts(marker integer)",
            "nullable_legacy_child" => "ALTER TABLE channel_binding_subconversations ALTER COLUMN native_available DROP NOT NULL",
            _ => throw new InvalidOperationException("Unsupported owned fixture shape.")
        });
        var before = await fixture.SnapshotAsync();
        await Assert.ThrowsAsync<PostgresException>(() => fixture.MigrateAsync());
        Assert.Equal(before, await fixture.SnapshotAsync());
        Assert.Equal(shape == "one_binding_fact" ? 1L : 0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_attribute WHERE attrelid='channel_bindings'::regclass AND NOT attisdropped AND attname='native_scope_available'"));
        Assert.Null(await fixture.NullableScalarAsync("SELECT to_regprocedure('harness_project_native_binding(channel_bindings)')::text"));
    }

    [PostgreSqlTheory]
    [InlineData("projection_disagreement")]
    [InlineData("missing_authority")]
    [InlineData("wrong_permission_type")]
    [InlineData("wrong_child_foreign_key")]
    [InlineData("invalid_reason")]
    public async Task RepeatMigrationFailsClosedOnInvalidAuthorityAndDoesNotRepairRows(string defect)
    {
        await using var fixture = await SchemaFixture.CreateAsync();
        await fixture.MigrateAsync();
        await fixture.ExecuteAsync(defect switch
        {
            "projection_disagreement" => "DROP TRIGGER channel_native_binding_projection ON channel_bindings; UPDATE channel_bindings SET native_available=FALSE,native_availability_reason='corrupt' WHERE id=@binding",
            "missing_authority" => "DROP TABLE channel_native_child_facts CASCADE",
            "wrong_permission_type" => "ALTER TABLE channel_native_scope_permissions ALTER COLUMN view_text TYPE integer USING CASE WHEN view_text THEN 1 ELSE 0 END",
            "wrong_child_foreign_key" => "ALTER TABLE channel_native_child_facts DROP CONSTRAINT channel_native_child_facts_binding_fkey; ALTER TABLE channel_native_child_facts ADD CONSTRAINT channel_native_child_facts_binding_fkey FOREIGN KEY(binding_id,owner_user_id) REFERENCES channel_bindings(id,owner_user_id) ON DELETE NO ACTION",
            "invalid_reason" => "ALTER TABLE channel_bindings DROP CONSTRAINT channel_bindings_native_fact_reason_check; UPDATE channel_bindings SET native_other_blocker=repeat('x',101) WHERE id=@binding",
            _ => throw new InvalidOperationException("Unsupported owned fixture defect.")
        });
        var before = await fixture.SnapshotAsync();
        await Assert.ThrowsAsync<PostgresException>(() => fixture.MigrateAsync());
        Assert.Equal(before, await fixture.SnapshotAsync());
    }

    private sealed class SchemaFixture(string root, string cs, string schema, string? fallbackSchema) : IAsyncDisposable
    {
        private readonly Guid owner = Guid.NewGuid();
        private readonly Guid account = Guid.NewGuid();
        private readonly Guid binding = Guid.NewGuid();
        private readonly Guid negative = Guid.NewGuid();
        private readonly Guid otherOwner = Guid.NewGuid();
        private readonly Guid otherAccount = Guid.NewGuid();
        private readonly Guid otherBinding = Guid.NewGuid();
        private readonly DateTime at = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

        internal static async Task<SchemaFixture> CreateAsync(bool withFallbackAuthority = false)
        {
            var root = PostgreSqlFactAttribute.ConnectionString!;
            var schema = "native_authority_" + Guid.NewGuid().ToString("N");
            var fallback = withFallbackAuthority ? "native_fallback_" + Guid.NewGuid().ToString("N") : null;
            await using (var connection = new NpgsqlConnection(root))
            {
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
                await create.ExecuteNonQueryAsync();
                if (fallback is not null)
                {
                    await using var createFallback = new NpgsqlCommand($"""
                        CREATE SCHEMA {fallback};
                        CREATE TABLE {fallback}.channel_native_scope_permissions(marker integer NOT NULL);
                        INSERT INTO {fallback}.channel_native_scope_permissions VALUES(1);
                        CREATE TABLE {fallback}.channel_native_child_facts(marker integer NOT NULL);
                        INSERT INTO {fallback}.channel_native_child_facts VALUES(1);
                        """, connection);
                    await createFallback.ExecuteNonQueryAsync();
                }
            }
            var fixture = new SchemaFixture(root, new NpgsqlConnectionStringBuilder(root)
            { SearchPath = fallback is null ? schema : $"{schema},{fallback}" }.ConnectionString, schema, fallback);
            try
            {
                await fixture.ExecuteAsync("""
                    CREATE TABLE channel_accounts(id uuid PRIMARY KEY,retired_at timestamptz);
                    CREATE TABLE channel_routes(owner_user_id uuid NOT NULL,account_id uuid NOT NULL);
                    CREATE TABLE channel_bindings(id uuid NOT NULL,owner_user_id uuid NOT NULL,account_id uuid NOT NULL,
                        native_scope_id text DEFAULT 'scope',native_conversation_id text NOT NULL,native_thread_id text,
                        conversation_kind text NOT NULL DEFAULT 'group',routing_mode text NOT NULL DEFAULT 'single',channel_mode text NOT NULL DEFAULT 'text',
                        native_available boolean NOT NULL DEFAULT TRUE,native_availability_reason text,native_observed_at timestamptz,
                        PRIMARY KEY(id,owner_user_id),FOREIGN KEY(account_id) REFERENCES channel_accounts(id));
                    CREATE TABLE channel_binding_subconversations(owner_user_id uuid NOT NULL,binding_id uuid NOT NULL,native_subconversation_id text NOT NULL,
                        native_available boolean NOT NULL DEFAULT TRUE,native_availability_reason text,native_observed_at timestamptz,
                        PRIMARY KEY(owner_user_id,binding_id,native_subconversation_id),
                        FOREIGN KEY(binding_id,owner_user_id) REFERENCES channel_bindings(id,owner_user_id) ON DELETE CASCADE);
                    INSERT INTO channel_accounts VALUES(@account);
                    INSERT INTO channel_routes VALUES(@owner,@account);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,native_conversation_id,native_observed_at)
                        VALUES(@binding,@owner,@account,'parent',@at);
                    """);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        internal async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            Add(command);
            await command.ExecuteNonQueryAsync();
        }

        internal async Task MigrateAsync()
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(ChannelNativeAvailabilitySchema.Sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
            // This fixture's own schema: the serving role reads it the way it reads the migrated one.
            await using var grants = new NpgsqlCommand($"""
                GRANT USAGE ON SCHEMA "{schema}" TO {TestDatabase.RuntimeRole};
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA "{schema}" TO {TestDatabase.RuntimeRole};
                """, connection, transaction);
            await grants.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            await TestDatabase.GrantRuntimeAsync(cs, schema);
        }

        internal Task<string> SnapshotAsync() => ScalarAsync<string>("SELECT COALESCE(jsonb_agg(to_jsonb(binding) ORDER BY id)::text,'[]') FROM channel_bindings binding");
        internal Task<DateTime?> ObservedFloorAsync() => ChannelNativeAvailability.ReadObservedAtFloorAsync(cs, account, CancellationToken.None);
        internal Task<long> FallbackMarkersAsync() => ScalarAsync<long>($"SELECT (SELECT sum(marker) FROM {fallbackSchema}.channel_native_scope_permissions)+(SELECT sum(marker) FROM {fallbackSchema}.channel_native_child_facts)");
        internal async Task<T> ScalarAsync<T>(string sql) => (T)(await NullableScalarAsync(sql)
            ?? throw new InvalidOperationException("Missing owned native migration fixture value."));
        internal async Task<object?> NullableScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            Add(command);
            var value = await command.ExecuteScalarAsync();
            return value is DBNull ? null : value;
        }

        private void Add(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("account", account);
            command.Parameters.AddWithValue("binding", binding);
            command.Parameters.AddWithValue("negative", negative);
            command.Parameters.AddWithValue("other_owner", otherOwner);
            command.Parameters.AddWithValue("other_account", otherAccount);
            command.Parameters.AddWithValue("other_binding", otherBinding);
            command.Parameters.AddWithValue("at", at);
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(root);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
            if (fallbackSchema is not null)
            {
                await using var dropFallback = new NpgsqlCommand($"DROP SCHEMA {fallbackSchema} CASCADE", connection);
                await dropFallback.ExecuteNonQueryAsync();
            }
        }
    }
}
