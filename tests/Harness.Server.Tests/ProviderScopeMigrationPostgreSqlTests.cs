using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// AC97: the once-per-instance provider import. Each test has a schema of its own. (The conversion from per-owner rows
// and its tests went with schema 4: every deployed database had converted.)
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

    private static async Task<Guid> InsertUserAsync(string connectionString, string name)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(connectionString, """
            INSERT INTO users (id, username, normalized_username, display_name, role, state, concurrency_stamp, origin, activated_at)
            VALUES (@id, @name, @name, @name, 'Administrator', 'active', @id::text, 'invited', clock_timestamp())
            """, ("id", id), ("name", name));
        return id;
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
