using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.AccountSessionPostgreSqlTests;

namespace Harness.Server.Tests;

// A new installation before anyone has configured a service. A schema of its own, since it needs a database with no accounts or providers.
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

    // Found in staging: with no provider yet, the first conversation was an unhandled 500 (AC21).
    [PostgreSqlFact]
    public async Task NoChatServiceYetIsSaidPlainlyWhenStartingAConversation()
    {
        var store = await ReadyAsync();
        Assert.NotNull(await store.OperatorBootstrapNewInstanceAsync("first-admin", "First", Token));
        var owner = await ScalarAsync<Guid?>("SELECT id FROM users WHERE username='first-admin' AND @id IS NOT NULL", Guid.NewGuid());
        const string password = "correct horse battery staple";
        await using (var connection = new NpgsqlConnection(schema.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var update = new NpgsqlCommand("""
                UPDATE users SET state='active', activated_at=clock_timestamp() WHERE id=@id;
                UPDATE user_credentials SET password_hash=@hash WHERE user_id=@id;
                """, connection);
            update.Parameters.AddWithValue("id", owner!.Value);
            update.Parameters.AddWithValue("hash", new PasswordHasher<HarnessAccount>().HashPassword(new HarnessAccount { Id = owner.Value, Username = "first-admin" }, password));
            await update.ExecuteNonQueryAsync(Token);
        }
        await using var factory = new RealSessionFactory(schema.RuntimeConnectionString);
        using var browser = factory.NewBrowser();
        using (var login = await browser.LoginAsync("first-admin", password)) Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var agents = await browser.SendAsync(HttpMethod.Get, "/api/agents");
        var agent = (await agents.Content.ReadFromJsonAsync<JsonElement>(Token))[0].GetProperty("id").GetString();
        using var created = await browser.SendAsync(HttpMethod.Post, $"/api/agents/{agent}/conversations", new { title = "first" });
        Assert.Equal(HttpStatusCode.Conflict, created.StatusCode);
        var refusal = await created.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("no_chat_provider", refusal.GetProperty("code").GetString());
        // The first Administrator is told where the missing step is, not to ask an Administrator.
        Assert.Contains("Settings → Connections", refusal.GetProperty("error").GetString(), StringComparison.Ordinal);
        // A coding conversation gives the same answer, before a branch or anything else is made for it.
        var project = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(schema.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var insert = new NpgsqlCommand("INSERT INTO projects(id,owner_user_id,name,default_branch,state,main_commit) VALUES(@id,@owner,'First','main','ready',repeat('a',40))", connection);
            insert.Parameters.AddWithValue("id", project);
            insert.Parameters.AddWithValue("owner", owner!.Value);
            await insert.ExecuteNonQueryAsync(Token);
        }
        using var coding = await browser.SendAsync(HttpMethod.Post, $"/api/projects/{project}/conversations", new { agentId = agent, title = "first" });
        Assert.Equal(HttpStatusCode.Conflict, coding.StatusCode);
        Assert.Equal(refusal.ToString(), (await coding.Content.ReadFromJsonAsync<JsonElement>(Token)).ToString());
        Assert.Equal(0L, await ScalarAsync<long>("SELECT (SELECT count(*) FROM conversations WHERE owner_user_id=@id)+(SELECT count(*) FROM project_branches WHERE owner_user_id=@id)", owner.Value));
        // The status read says the same state by code, so the web shows a setup hint instead of an outage.
        using var status = await browser.SendAsync(HttpMethod.Get, "/api/provider/status");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status.StatusCode);
        Assert.Equal("no_chat_provider", (await status.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("code").GetString());
    }
}
