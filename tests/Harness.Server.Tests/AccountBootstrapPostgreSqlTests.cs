using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The operator's first Administrator (spec 5.2). Found in staging: a new installation had no row to bootstrap, so --bootstrap-admin
// could never succeed on one. A schema of its own, since it needs a database with no accounts.
public sealed class AccountBootstrapPostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<AccountStore> ReadyAsync()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = schema.ConnectionString,
            ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
            ["LlamaCpp:Model"] = "test-model",
            ["Embeddings:BaseUrl"] = "http://provider.invalid/",
            ["Embeddings:Model"] = "test-embedding-model",
            ["Embeddings:Dimensions"] = "3"
        };
        await TestDatabase.EnsureMigratedAsync(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), Token);
        await schema.GrantRuntimeAsync();
        settings["ConnectionStrings:Postgres"] = schema.RuntimeConnectionString;
        return new AccountStore(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            new PasswordHasher<HarnessAccount>(), TimeProvider.System, new AccountAuthorityRegistry());
    }

    private async Task<T?> ScalarAsync<T>(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(schema.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T?)await command.ExecuteScalarAsync(Token);
    }

    [PostgreSqlFact]
    public async Task ANewInstallationGetsItsFirstAdministratorAndOnlyTheFirst()
    {
        var store = await ReadyAsync();
        var first = Guid.NewGuid();

        var issued = await store.OperatorBootstrapAsync(first, "first-admin", "First", Token);
        Assert.NotNull(issued);
        Assert.Equal("Administrator", await ScalarAsync<string>("SELECT role FROM users WHERE id=@id", first));
        Assert.Equal("pending", await ScalarAsync<string>("SELECT state FROM users WHERE id=@id", first));
        Assert.Equal("bootstrap", await ScalarAsync<string>("SELECT origin FROM users WHERE id=@id", first));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM user_credentials WHERE user_id=@id", first));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM agents WHERE owner_user_id=@id", first));

        // Repeating for the pending account reissues; a new link replaces the old one.
        Assert.NotNull(await store.OperatorBootstrapAsync(first, "first-admin", "First", Token));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM account_invitations WHERE user_id=@id AND revoked_at IS NULL AND consumed_at IS NULL", first));

        // Any other id is refused now that an account exists: no second Administrator can appear this way.
        var second = Guid.NewGuid();
        Assert.Null(await store.OperatorBootstrapAsync(second, "second-admin", "Second", Token));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM users WHERE id=@id", second));
    }
}
