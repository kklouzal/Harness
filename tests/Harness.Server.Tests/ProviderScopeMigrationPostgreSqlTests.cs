using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// AC14, AC70, AC97: the one conversion from per-owner rows to the fixed scope, against a schema put back in its
// earlier shape, and the once-per-instance import. Each test has a schema of its own.
public sealed class ProviderScopeMigrationPostgreSqlTests
{
    private static IConfiguration Configuration(string connectionString, params (string Key, string Value)[] extra) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            extra.Select(item => new KeyValuePair<string, string?>(item.Key, item.Value))
                .Append(new("ConnectionStrings:Postgres", connectionString))
                .Append(new(RowLevelSecurity.RuntimeRoleSetting, PrivatePostgresSchema.RuntimeRole))).Build();

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    // What the single-owner schema looked like for everything this conversion touches.
    private const string RestoreLegacyShapeSql = """
        DELETE FROM harness_schema_migrations WHERE name='provider-instance-scope-v1';
        DROP TRIGGER providers_scope_immutable ON providers;
        DROP TRIGGER provider_defaults_validate ON provider_defaults;
        DROP TRIGGER conversations_validate_provider ON conversations;
        DROP TRIGGER projects_validate_provider ON projects;
        DROP POLICY harness_read ON provider_defaults;
        DROP POLICY harness_insert ON provider_defaults;
        DROP POLICY harness_update ON provider_defaults;
        DROP POLICY harness_delete ON provider_defaults;
        DELETE FROM provider_defaults;
        DELETE FROM providers;
        ALTER TABLE provider_defaults
            DROP CONSTRAINT provider_defaults_private_chat_only,
            DROP CONSTRAINT provider_defaults_scope_key,
            DROP COLUMN effective_compaction_provider_id,
            DROP COLUMN effective_memory_curator_provider_id,
            DROP COLUMN unavailable_default_roles,
            DROP CONSTRAINT provider_defaults_chat_fkey,
            DROP CONSTRAINT provider_defaults_goal_ledger_fkey,
            DROP CONSTRAINT provider_defaults_skill_learning_fkey,
            DROP CONSTRAINT provider_defaults_compaction_fkey,
            DROP CONSTRAINT provider_defaults_memory_curator_fkey,
            DROP CONSTRAINT provider_defaults_embedding_fkey,
            DROP CONSTRAINT provider_defaults_speech_to_text_fkey,
            DROP CONSTRAINT provider_defaults_text_to_speech_fkey,
            DROP CONSTRAINT provider_defaults_image_generation_fkey,
            ALTER COLUMN owner_user_id SET NOT NULL,
            ALTER COLUMN default_chat_provider_id SET NOT NULL,
            ADD PRIMARY KEY (owner_user_id);
        ALTER TABLE conversations DROP CONSTRAINT conversations_provider_fkey;
        ALTER TABLE projects DROP CONSTRAINT projects_default_provider_fkey;
        ALTER TABLE providers DROP CONSTRAINT providers_scope_by_kind, ALTER COLUMN owner_user_id SET NOT NULL, ADD UNIQUE (id, owner_user_id);
        ALTER TABLE conversations ADD CONSTRAINT conversations_provider_fkey FOREIGN KEY (provider_id, owner_user_id) REFERENCES providers (id, owner_user_id);
        ALTER TABLE projects ADD CONSTRAINT projects_default_provider_fkey FOREIGN KEY (default_provider_id, owner_user_id) REFERENCES providers (id, owner_user_id) ON DELETE SET NULL (default_provider_id);
        ALTER TABLE provider_defaults
            ADD CONSTRAINT provider_defaults_chat_fkey FOREIGN KEY (default_chat_provider_id, owner_user_id) REFERENCES providers (id, owner_user_id),
            ADD CONSTRAINT provider_defaults_compaction_fkey FOREIGN KEY (default_compaction_provider_id, owner_user_id) REFERENCES providers (id, owner_user_id),
            ADD CONSTRAINT provider_defaults_embedding_fkey FOREIGN KEY (default_embedding_provider_id, owner_user_id) REFERENCES providers (id, owner_user_id);
        DELETE FROM provider_registry_imports;
        ALTER TABLE provider_registry_imports DROP COLUMN singleton, ADD COLUMN owner_user_id uuid PRIMARY KEY REFERENCES users (id) ON DELETE CASCADE;
        DELETE FROM deny_rules WHERE scope='global';
        DELETE FROM deny_rule_seeds;
        ALTER TABLE deny_rules DROP CONSTRAINT deny_rules_scope_owner_check, ALTER COLUMN owner_user_id SET NOT NULL;
        ALTER TABLE deny_rule_seeds DROP CONSTRAINT deny_rule_seeds_scope_owner_check, DROP CONSTRAINT deny_rule_seeds_target_key,
            ALTER COLUMN owner_user_id SET NOT NULL, ADD PRIMARY KEY (owner_user_id, target, default_key);
        DELETE FROM command_templates;
        ALTER TABLE command_templates DROP COLUMN created_by_user_id, DROP CONSTRAINT command_templates_name_key,
            ADD COLUMN owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE, ADD CONSTRAINT command_templates_owner_user_id_name_key UNIQUE (owner_user_id, name);
        """;

    private static async Task<Guid> InsertUserAsync(string connectionString, string name)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(connectionString, """
            INSERT INTO users (id, username, normalized_username, display_name, role, state, concurrency_stamp, origin, activated_at)
            VALUES (@id, @name, @name, @name, 'Administrator', 'active', @id::text, 'invited', clock_timestamp())
            """, ("id", id), ("name", name));
        return id;
    }

    private static async Task<Guid> InsertLegacyProviderAsync(string connectionString, Guid owner, string name, string type, int order, string model = "model")
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(connectionString, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration, embedding_space_generation)
            VALUES (@id, @owner, @name, @type, CASE WHEN @type IN ('codex', 'claude-code') THEN NULL ELSE 'http://service.invalid/' END, @model, 60, TRUE, @order,
                CASE WHEN @type IN ('codex', 'claude-code') THEN '{}'::jsonb ELSE jsonb_build_object('baseUrl', 'http://service.invalid/') END,
                CASE WHEN @name = 'Embeddings' THEN 4 ELSE 0 END)
            """, ("id", id), ("owner", owner), ("name", name), ("type", type), ("model", model), ("order", order));
        return id;
    }

    [PostgreSqlFact]
    public async Task OneOwnerConvertsPreservingIdentifiersGenerationsAttributionAndHistoryAndRepeatsAsANoOp()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = Configuration(cs);
        await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
        await ExecuteAsync(cs, RestoreLegacyShapeSql);
        var owner = await InsertUserAsync(cs, "original");
        var shared = await InsertLegacyProviderAsync(cs, owner, "Local llama", "llama.cpp", 0);
        var embeddings = await InsertLegacyProviderAsync(cs, owner, "Embeddings", "llama.cpp", 1);
        var native = await InsertLegacyProviderAsync(cs, owner, "Codex subscription", "codex", 2);
        // A native Chat default, a shared compaction default, and a native embedding default that can never be valid.
        await ExecuteAsync(cs, """
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id, default_compaction_provider_id, default_embedding_provider_id)
            VALUES (@owner, @native, @shared, @native);
            INSERT INTO provider_registry_imports (owner_user_id, chat_imported, compaction_imported) VALUES (@owner, TRUE, FALSE);
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model) VALUES (@conversation, @owner, @agent, 'History', @shared, 'model');
            INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'succeeded');
            INSERT INTO deny_rules (id, owner_user_id, scope, kind, effect, pattern, position, default_key) VALUES (gen_random_uuid(), @owner, 'global', 'shell', 'deny', 'kept *', 1, NULL);
            INSERT INTO deny_rule_seeds (owner_user_id, target, default_key) VALUES (@owner, 'global', 'force-push');
            INSERT INTO command_templates (id, owner_user_id, name, content) VALUES (gen_random_uuid(), @owner, 'kept', 'Body');
            """, ("owner", owner), ("native", native), ("shared", shared), ("agent", Guid.NewGuid()), ("conversation", Guid.NewGuid()), ("run", Guid.NewGuid()));
        var snapshot = await ScalarAsync<string>(cs, "SELECT provider_name FROM runs WHERE owner_user_id=@owner", ("owner", owner));

        for (var repeat = 0; repeat < 2; repeat++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE id=@id AND owner_user_id IS NULL AND created_by_user_id=@owner", ("id", shared), ("owner", owner)));
            Assert.Equal(4, await ScalarAsync<int>(cs, "SELECT embedding_space_generation FROM providers WHERE id=@id AND owner_user_id IS NULL", ("id", embeddings)));
            Assert.Equal(owner, await ScalarAsync<Guid>(cs, "SELECT owner_user_id FROM providers WHERE id=@id", ("id", native)));
            // Instance row: the shared auxiliary default moved; the native one became explicitly unavailable, not a substitute.
            Assert.Equal(shared, await ScalarAsync<Guid>(cs, "SELECT default_compaction_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));
            Assert.Equal(new[] { "embedding" }, await ScalarAsync<string[]>(cs, "SELECT unavailable_default_roles FROM provider_defaults WHERE owner_user_id IS NULL"));
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM provider_defaults WHERE owner_user_id IS NULL AND default_embedding_provider_id IS NULL AND default_chat_provider_id IS NULL"));
            // A native Chat default becomes its owner's private preference, and nothing else stays on that row.
            Assert.Equal(native, await ScalarAsync<Guid>(cs, "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id=@owner", ("owner", owner)));
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM provider_defaults WHERE owner_user_id=@owner AND default_compaction_provider_id IS NULL AND default_embedding_provider_id IS NULL", ("owner", owner)));
            // References and history are untouched.
            Assert.Equal(shared, await ScalarAsync<Guid>(cs, "SELECT provider_id FROM conversations WHERE owner_user_id=@owner", ("owner", owner)));
            Assert.Equal(snapshot, await ScalarAsync<string>(cs, "SELECT provider_name FROM runs WHERE owner_user_id=@owner", ("owner", owner)));
            // One instance flag row, merging what the account had imported.
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM provider_registry_imports WHERE chat_imported AND NOT compaction_imported"));
            // Rules and templates are the instance's, with the creator only as attribution.
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM deny_rules WHERE scope='global' AND owner_user_id IS NULL AND created_by_user_id=@owner AND pattern='kept *'", ("owner", owner)));
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM deny_rule_seeds WHERE owner_user_id IS NULL AND default_key='force-push'"));
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM command_templates WHERE name='kept' AND created_by_user_id=@owner", ("owner", owner)));
        }

        // Creator removal cascades nothing shared (AC25, AC70), and the shared rows outlive the account.
        await ExecuteAsync(cs, """
            DELETE FROM runs WHERE owner_user_id=@owner;
            DELETE FROM conversations WHERE owner_user_id=@owner;
            DELETE FROM users WHERE id=@owner;
            """, ("owner", owner));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE id=@id", ("id", shared)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE id=@id", ("id", native)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM deny_rules WHERE pattern='kept *'"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM command_templates WHERE name='kept'"));
    }

    [PostgreSqlFact]
    public async Task ConflictingHistoricalOwnersRefuseWithANamedOperatorMessageAndChangeNothing()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = Configuration(cs);
        await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
        await ExecuteAsync(cs, RestoreLegacyShapeSql);
        var alice = await InsertUserAsync(cs, "alice");
        var bob = await InsertUserAsync(cs, "bob");
        var aliceProvider = await InsertLegacyProviderAsync(cs, alice, "Team llama", "llama.cpp", 0, "alice-model");
        var bobProvider = await InsertLegacyProviderAsync(cs, bob, "Team llama", "llama.cpp", 0, "bob-model");
        await ExecuteAsync(cs, """
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id) VALUES (@alice, @a), (@bob, @b);
            """, ("alice", alice), ("bob", bob), ("a", aliceProvider), ("b", bobProvider));

        var refusal = await Assert.ThrowsAsync<InstanceScopeConflictException>(() => DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None));
        Assert.Contains("nothing was changed", refusal.Message);
        Assert.Contains("Team llama", refusal.Message);
        Assert.Contains(alice.ToString(), refusal.Message);
        Assert.Contains(bob.ToString(), refusal.Message);
        Assert.Contains(refusal.Conflicts, conflict => conflict.Contains("\"chat\""));
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE owner_user_id IS NOT NULL"));

        // Resolving it is the operator's: one row removed, and the next run converts what remains.
        await ExecuteAsync(cs, "DELETE FROM provider_defaults WHERE owner_user_id=@bob; DELETE FROM providers WHERE id=@id", ("bob", bob), ("id", bobProvider));
        await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE id=@id AND owner_user_id IS NULL", ("id", aliceProvider)));
        Assert.Equal(aliceProvider, await ScalarAsync<Guid>(cs, "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));
    }

    [PostgreSqlFact]
    public async Task OwnersWithDifferentGlobalRulesOrTemplatesAreRefused()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = Configuration(cs);
        await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
        await ExecuteAsync(cs, RestoreLegacyShapeSql);
        var alice = await InsertUserAsync(cs, "alice");
        var bob = await InsertUserAsync(cs, "bob");
        await ExecuteAsync(cs, """
            INSERT INTO command_templates (id, owner_user_id, name, content) VALUES (gen_random_uuid(), @alice, 'shared', 'One'), (gen_random_uuid(), @bob, 'shared', 'Two');
            """, ("alice", alice), ("bob", bob));
        var templates = await Assert.ThrowsAsync<InstanceScopeConflictException>(() => DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None));
        Assert.Contains("shared", templates.Message);
        await ExecuteAsync(cs, "DELETE FROM command_templates WHERE owner_user_id=@bob", ("bob", bob));
        await ExecuteAsync(cs, """
            INSERT INTO deny_rules (id, owner_user_id, scope, kind, effect, pattern, position) VALUES
                (gen_random_uuid(), @alice, 'global', 'shell', 'deny', 'alice *', 1), (gen_random_uuid(), @bob, 'global', 'shell', 'deny', 'bob *', 1);
            """, ("alice", alice), ("bob", bob));
        var rules = await Assert.ThrowsAsync<InstanceScopeConflictException>(() => DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None));
        Assert.Contains("deny rules", rules.Message);
    }

    [PostgreSqlFact]
    public async Task TheImportRunsOnceForTheInstancePreservingOperatorEditsAndNeverForNewAccounts()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = Configuration(cs,
            ("LlamaCpp:BaseUrl", "http://chat.invalid/"), ("LlamaCpp:Model", "chat-model"), ("LlamaCpp:RequestTimeoutSeconds", "120"),
            ("Embeddings:BaseUrl", "http://embed.invalid/"), ("Embeddings:Model", "embed-model"), ("Embeddings:Dimensions", "3"), ("Embeddings:RequestTimeoutSeconds", "120"));
        await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
        // No account exists until the operator binds one: a migration never provisions a private user (AC97).
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users"));
        var chat = await ScalarAsync<Guid>(cs, "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id IS NULL");
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE id=@id AND owner_user_id IS NULL AND name='Default llama.cpp'", ("id", chat)));
        // Chat doubles as compaction: reused, not copied.
        Assert.Equal(chat, await ScalarAsync<Guid>(cs, "SELECT default_compaction_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));
        var count = await ScalarAsync<long>(cs, "SELECT count(*) FROM providers");
        Assert.Equal(2L, count);

        // An operator edits the model and clears the embedding default, and later accounts appear.
        await ExecuteAsync(cs, """
            UPDATE providers SET model='edited-model' WHERE id=@id;
            UPDATE provider_defaults SET default_embedding_provider_id=NULL WHERE owner_user_id IS NULL;
            """, ("id", chat));
        await InsertUserAsync(cs, "later-user");

        await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
        Assert.Equal(count, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers"));
        Assert.Equal("edited-model", await ScalarAsync<string>(cs, "SELECT model FROM providers WHERE id=@id", ("id", chat)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM provider_defaults WHERE owner_user_id IS NULL AND default_embedding_provider_id IS NULL"));
        // Neither the migration nor the import wrote anything owned for the later account.
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE owner_user_id IS NOT NULL"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM provider_defaults WHERE owner_user_id IS NOT NULL"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM provider_registry_imports WHERE chat_imported AND embedding_imported"));
    }
}
