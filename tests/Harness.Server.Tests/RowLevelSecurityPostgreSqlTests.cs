using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The database backstop itself (spec 8.1, AC14-AC18), through the restricted serving role.
public sealed class RowLevelSecurityPostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private const string Role = "harness_test_runtime";

    private string Owner => schema.ConnectionString;
    private string Runtime => schema.RuntimeConnectionString;

    private async Task MigrateAsync()
    {
        await DatabaseInitializer.MigrateAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = Owner,
            [RowLevelSecurity.RuntimeRoleSetting] = Role,
            ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
            ["LlamaCpp:Model"] = "test-model",
            ["Embeddings:BaseUrl"] = "http://provider.invalid/",
            ["Embeddings:Model"] = "test-embedding-model",
            ["Embeddings:Dimensions"] = "3"
        }).Build());
    }

    private async Task<(Guid Alice, Guid Bob, Guid AliceAgent)> TwoOwnersAsync()
    {
        var alice = await TestDatabase.ProvisionAsync(Owner, "rls-" + Guid.NewGuid(), "Alice");
        var bob = await TestDatabase.ProvisionAsync(Owner, "rls-" + Guid.NewGuid(), "Bob");
        var agent = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var insert = new NpgsqlCommand("INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner, 'Private', 'Prompt')", connection);
        insert.Parameters.AddWithValue("id", agent);
        insert.Parameters.AddWithValue("owner", alice.Id);
        await insert.ExecuteNonQueryAsync();
        return (alice.Id, bob.Id, agent);
    }

    // Conversations need a chat default, which a provisioned account gets from the provider import.
    private async Task<(Guid Alice, Guid Bob, Guid AliceAgent)> TwoProvidedOwnersAsync()
    {
        var alice = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Owner, "rls-" + Guid.NewGuid(), "Alice"));
        var bob = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Owner, "rls-" + Guid.NewGuid(), "Bob"));
        var agent = Guid.NewGuid();
        await ExecuteAsOwnerRoleAsync("INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner, 'Private', 'Prompt')",
            ("id", agent), ("owner", alice.Id));
        return (alice.Id, bob.Id, agent);
    }

    private static async Task<long> CountAgentAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid agent)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM agents WHERE id=@id", connection, transaction);
        command.Parameters.AddWithValue("id", agent);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [PostgreSqlFact]
    public async Task TheServingRoleIsNotASuperuserOwnerOrBypass()
    {
        await MigrateAsync();
        await using var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync();
        await using var who = new NpgsqlCommand("""
            SELECT current_user, r.rolsuper, r.rolbypassrls, r.rolcreaterole, r.rolcreatedb,
                   (SELECT count(*) FROM pg_tables WHERE schemaname=current_schema() AND tableowner=current_user)
            FROM pg_roles r WHERE r.rolname=current_user
            """, connection);
        await using var reader = await who.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(Role, reader.GetString(0));
        Assert.False(reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2));
        Assert.False(reader.GetBoolean(3));
        Assert.False(reader.GetBoolean(4));
        Assert.Equal(0L, reader.GetInt64(5));
    }

    [PostgreSqlFact]
    public async Task EveryTableIsClassifiedAndEveryPrivateTableHasItsPolicy()
    {
        await MigrateAsync();
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        var actual = new Dictionary<string, (bool Enabled, bool HasPolicy)>();
        await using (var command = new NpgsqlCommand("""
            SELECT c.relname, c.relrowsecurity, EXISTS (SELECT 1 FROM pg_policy p WHERE p.polrelid=c.oid)
            FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname=current_schema() AND c.relkind IN ('r','p')
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) actual[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetBoolean(2));

        var protectedTables = RowLevelSecurity.OwnerColumnTables
            .Concat(RowLevelSecurity.ParentTables.Select(entry => entry.Table))
            .Concat(RowLevelSecurity.MixedScopeTables).ToHashSet();
        var unprotected = RowLevelSecurity.UnprotectedTables.ToHashSet();
        Assert.Empty(protectedTables.Intersect(unprotected));
        Assert.DoesNotContain(actual.Keys, table => !protectedTables.Contains(table) && !unprotected.Contains(table));
        foreach (var table in protectedTables)
        {
            Assert.True(actual.TryGetValue(table, out var state), table);
            Assert.True(state.Enabled && state.HasPolicy, table);
        }
    }

    [PostgreSqlFact]
    public async Task NoOwnerContextSeesNothingAndAnotherOwnerSeesNothing()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        try
        {
            await using (var system = await SystemDbFor())
                Assert.Equal(0L, await CountAgentAsync(system, null, agent));
            await using (var other = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
                Assert.Equal(0L, await CountAgentAsync(other.Connection, other.Transaction, agent));
            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
                Assert.Equal(1L, await CountAgentAsync(owner.Connection, owner.Transaction, agent));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    private async Task ExecuteAsOwnerRoleAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsOwnerRoleAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // harness_reject_successful_compaction_mutation lets a delete through when the conversation row is absent.
    // Under row-level security absence could also mean hidden, so the owner's own delete must still be refused.
    [PostgreSqlFact]
    public async Task ASuccessfulCompactionIsImmutableForItsOwnerUnreachableForOthersAndFollowsItsConversation()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoProvidedOwnersAsync();
        var conversation = Guid.NewGuid();
        var compaction = Guid.NewGuid();
        try
        {
            await ExecuteAsOwnerRoleAsync("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Compacted');
                INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status, cutoff_kind, cutoff_source_id,
                    cutoff_created_at, source_unit_count, source_rendered_tokens, source_digest, model,
                    provider_id, provider_name, provider_type, provider_base_url, provider_model, provider_request_timeout_seconds)
                VALUES (@compaction, @owner, @conversation, 'pending', 'ordinary_turn', gen_random_uuid(), clock_timestamp(), 2, 100,
                    '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef', 'summary-model',
                    gen_random_uuid(), 'Compaction', 'llama.cpp', 'http://provider.invalid/', 'summary-model', 120);
                UPDATE conversation_compactions SET status = 'succeeded', content = 'summary', recent_content = '',
                    output_rendered_tokens = 10, completed_at = clock_timestamp() WHERE id = @compaction;
                """, ("conversation", conversation), ("owner", alice), ("agent", agent), ("compaction", compaction));

            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM conversation_compactions WHERE id = @id", owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("id", compaction);
                var refused = await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, refused.SqlState);
            }
            await using (var other = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM conversation_compactions WHERE id = @id", other.Connection, other.Transaction);
                delete.Parameters.AddWithValue("id", compaction);
                Assert.Equal(0, await delete.ExecuteNonQueryAsync());
                await other.CommitAsync(CancellationToken.None);
            }
            Assert.Equal(1L, await CountAsOwnerRoleAsync("SELECT count(*) FROM conversation_compactions WHERE id = @id", ("id", compaction)));

            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM conversations WHERE id = @id", owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("id", conversation);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync());
                await owner.CommitAsync(CancellationToken.None);
            }
            Assert.Equal(0L, await CountAsOwnerRoleAsync("SELECT count(*) FROM conversation_compactions WHERE id = @id", ("id", compaction)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    // Attachment ids are global and a pending journal row reserves one, whoever owns it. The journal is private,
    // so a check that ran with the writer's visibility would admit the id for every other account.
    [PostgreSqlFact]
    public async Task AnotherOwnersPendingRetirementStillReservesTheAttachmentIdentity()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoProvidedOwnersAsync();
        var conversation = Guid.NewGuid();
        var bobAgent = Guid.NewGuid();
        var bobConversation = Guid.NewGuid();
        var attachment = Guid.NewGuid();
        var path = $"inbox/{attachment:D}/fixture.txt";
        try
        {
            await ExecuteAsOwnerRoleAsync("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @alice, @agent, 'Retired');
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@bob_agent, @bob, 'Other', 'Prompt');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@bob_conversation, @bob, @bob_agent, 'Other');
                INSERT INTO managed_attachment_retirements (attachment_id, owner_user_id, agent_id, conversation_id,
                    workspace_relative_path, original_file_name, managed_area, byte_length, sha256, reason)
                VALUES (@attachment, @alice, @agent, @conversation, @path, 'fixture.txt', 'inbox', 1, @hash, 'user_deleted');
                """, ("conversation", conversation), ("alice", alice), ("agent", agent), ("bob_agent", bobAgent), ("bob", bob),
                ("bob_conversation", bobConversation), ("attachment", attachment), ("path", path), ("hash", new byte[32]));

            await using var other = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None);
            await using (var hidden = new NpgsqlCommand("SELECT count(*) FROM managed_attachment_retirements WHERE attachment_id = @id", other.Connection, other.Transaction))
            {
                hidden.Parameters.AddWithValue("id", attachment);
                Assert.Equal(0L, (long)(await hidden.ExecuteScalarAsync())!);
            }
            await using var insert = new NpgsqlCommand("""
                INSERT INTO message_attachments (id, owner_user_id, agent_id, conversation_id, original_file_name, kind,
                    media_type, byte_length, sha256, content, workspace_relative_path)
                VALUES (@id, @owner, @agent, @conversation, 'fixture.txt', 'file', 'text/plain', 1, @hash, @content, @path)
                """, other.Connection, other.Transaction);
            insert.Parameters.AddWithValue("id", attachment);
            insert.Parameters.AddWithValue("owner", bob);
            insert.Parameters.AddWithValue("agent", bobAgent);
            insert.Parameters.AddWithValue("conversation", bobConversation);
            insert.Parameters.AddWithValue("hash", System.Security.Cryptography.SHA256.HashData(new byte[] { 1 }));
            insert.Parameters.AddWithValue("content", new byte[] { 1 });
            insert.Parameters.AddWithValue("path", path);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
            Assert.Contains("pending physical retirement", refused.MessageText, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsOwnerRoleAsync("DELETE FROM managed_attachment_retirements WHERE attachment_id = @id", ("id", attachment));
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    // withdraw_skill_contexts tells account deletion from an ordinary skill delete by the owner row, which
    // row-level security does not cover: an owner's delete records tombstones, and the cascade leaves no rows.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkillWithdrawalTellsAnOrdinaryDeleteFromAccountDeletion(bool ownerContext)
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoProvidedOwnersAsync();
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var token = CancellationToken.None;
        const string evidence = "List zebra archive members before extraction; all extracted paths remained beneath the destination.";
        try
        {
            await ExecuteAsOwnerRoleAsync("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Source');
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content) VALUES (@message, @owner, @conversation, 'user', @content);
                """, ("conversation", conversation), ("owner", alice), ("agent", agent), ("message", message), ("content", evidence));
            var store = new SkillStore(Owner);
            await store.SetModeAsync(alice, SkillMode.Active, token);
            var proof = new SkillSourceProof("message", message, SkillContract.HashContent(evidence));
            StoredSkill first;
            await using (var publish = await OwnerDb.BeginAsync(Owner, alice, token))
            {
                first = (await store.PublishAsync(publish.Connection, publish.Transaction, alice, agent, SkillContractTests.Example, [proof], false, token))!;
                await publish.CommitAsync(token);
            }

            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, token))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM skills WHERE id = @id", owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("id", first.Id);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync(token));
                await owner.CommitAsync(token);
            }
            Assert.NotEqual(0L, await CountAsOwnerRoleAsync("SELECT count(*) FROM skill_source_tombstones WHERE owner_user_id = @owner", ("owner", alice)));
            Assert.NotEqual(0L, await CountAsOwnerRoleAsync("SELECT count(*) FROM skill_revision_tombstones WHERE owner_user_id = @owner", ("owner", alice)));

            await using (var connection = new NpgsqlConnection(Runtime))
            {
                await connection.OpenAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                if (ownerContext) await OwnerDb.SetOwnerAsync(connection, transaction, alice, token);
                await using var delete = new NpgsqlCommand("DELETE FROM users WHERE id = @id", connection, transaction);
                delete.Parameters.AddWithValue("id", alice);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync(token));
                await transaction.CommitAsync(token);
            }
            foreach (var table in new[] { "skills", "skill_source_tombstones", "skill_revision_tombstones", "messages", "conversations", "agents" })
                Assert.Equal(0L, await CountAsOwnerRoleAsync($"SELECT count(*) FROM {table} WHERE owner_user_id = @owner", ("owner", alice)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    private async Task<NpgsqlConnection> SystemDbFor()
    {
        var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync();
        return connection;
    }

    [PostgreSqlFact]
    public async Task AnOwnerCannotWriteRowsForAnother()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        try
        {
            await using (var scope = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (gen_random_uuid(), @alice, 'Forged', 'Prompt')",
                    scope.Connection, scope.Transaction);
                insert.Parameters.AddWithValue("alice", alice);
                var refused = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
            }
            await using (var scope = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
            {
                await using var update = new NpgsqlCommand("UPDATE agents SET name='Stolen' WHERE id=@id", scope.Connection, scope.Transaction);
                update.Parameters.AddWithValue("id", agent);
                Assert.Equal(0, await update.ExecuteNonQueryAsync());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    [PostgreSqlFact]
    public async Task APooledConnectionNeverCarriesTheOwnerToTheNextUse()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        var pooled = Runtime + ";Maximum Pool Size=1";
        try
        {
            for (var round = 0; round < 3; round++)
            {
                await using (var scope = await OwnerDb.ScopeAsync(pooled, alice, CancellationToken.None))
                    Assert.Equal(1L, await CountAgentAsync(scope.Connection, scope.Transaction, agent));
                await using (var plain = new NpgsqlConnection(pooled))
                {
                    await plain.OpenAsync();
                    Assert.Equal(0L, await CountAgentAsync(plain, null, agent));
                }
                await using (var failing = await OwnerDb.BeginAsync(pooled, alice, CancellationToken.None))
                {
                    await using var bad = new NpgsqlCommand("SELECT 1/0", failing.Connection, failing.Transaction);
                    await Assert.ThrowsAsync<PostgresException>(() => bad.ExecuteNonQueryAsync());
                }
                await using var other = await OwnerDb.ScopeAsync(pooled, bob, CancellationToken.None);
                Assert.Equal(0L, await CountAgentAsync(other.Connection, other.Transaction, agent));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    [PostgreSqlFact]
    public async Task ASiblingTableFollowsItsParentsOwner()
    {
        await MigrateAsync();
        var (alice, bob, _) = await TwoOwnersAsync();
        try
        {
            await using var scope = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None);
            await using var command = new NpgsqlCommand("SELECT count(*) FROM skill_revisions r JOIN skills s ON s.id=r.skill_id WHERE s.owner_user_id=@alice", scope.Connection, scope.Transaction);
            command.Parameters.AddWithValue("alice", alice);
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    [PostgreSqlFact]
    public async Task TheServingRoleCannotChangeSchemaPoliciesOrTruncate()
    {
        await MigrateAsync();
        await using var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync();
        foreach (var sql in new[]
        {
            "ALTER TABLE agents DISABLE ROW LEVEL SECURITY",
            "DROP POLICY harness_owner ON agents",
            "TRUNCATE agents",
            "CREATE TABLE stolen (id int)",
            "UPDATE harness_schema_version SET version=0"
        })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        }
    }
}
