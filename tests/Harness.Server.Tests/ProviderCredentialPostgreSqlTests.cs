using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The write-only provider credential API over the real schema (docs/providers.md#credentials).
[Collection(InstanceScope.Name)]
public sealed class ProviderCredentialPostgreSqlTests
{
    private const string Password = "pa55-Secret-Value";
    private const string Token = "tok-Secret-Value-123";
    private const string HeaderValue = "hdr-Secret-Value-456";

    private static Task<CurrentUser> InitializeAsync(string connectionString, string prefix) =>
        TestDatabase.InitializeAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["TestDatabase:IdentityKey"] = $"{prefix}-{Guid.NewGuid():N}",
            ["TestDatabase:DisplayName"] = prefix
        }).Build());

    private static DatabaseApplicationFactory Factory(string connectionString, CurrentUser owner, CredentialProtector protector) =>
        new(connectionString, owner, configureServices: services =>
        {
            services.RemoveAll<CredentialProtector>();
            services.AddSingleton(protector);
        });

    private static object Body(string baseUrl, object? credential, string type = ProviderTypes.Vllm) => new
    {
        name = "Friend vLLM",
        type,
        model = "deepseek-v4.1-flash",
        requestTimeoutSeconds = 60,
        enabled = true,
        displayOrder = 0,
        configuration = new { baseUrl },
        credential
    };

    private static async Task<JsonElement> SharedAsync(HttpClient client, Guid id)
    {
        var text = await client.GetStringAsync("/api/admin/providers");
        foreach (var secret in new[] { Password, Token, HeaderValue }) Assert.DoesNotContain(secret, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("providers").EnumerateArray()
            .Single(provider => provider.GetProperty("id").GetGuid() == id).GetProperty("credential").Clone();
    }

    private static async Task<(string Kind, byte[]? Ciphertext)> RowAsync(string connectionString, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT credential_kind, credential_ciphertext FROM providers WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1));
    }

    [PostgreSqlFact]
    public async Task CredentialIsStoredEncryptedResolvedForItsOriginAndNeverReturned()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeAsync(connectionString, "provider-credential");
        try
        {
            await using var factory = Factory(connectionString, owner, new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
            using var client = factory.CreateClient();
            var store = factory.Services.GetRequiredService<ProviderCredentialStore>();

            using var created = await client.PostAsJsonAsync("/api/providers", Body("https://api.friend.test",
                new { action = "replace", kind = "basic", username = "friend", password = Password }));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var createdText = await created.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Password, createdText);
            using var createdJson = JsonDocument.Parse(createdText);
            var id = createdJson.RootElement.GetProperty("id").GetGuid();
            Assert.Equal("""{"configured":true,"kind":"basic","username":"friend"}""",
                createdJson.RootElement.GetProperty("credential").GetRawText());
            Assert.Equal("""{"configured":true,"kind":"basic","username":"friend"}""", (await SharedAsync(client, id)).GetRawText());
            Assert.DoesNotContain(Password, await client.GetStringAsync("/api/providers"));

            var (kind, ciphertext) = await RowAsync(connectionString, id);
            Assert.Equal("basic", kind);
            Assert.Equal(-1, ciphertext!.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Password)));
            var binding = (await store.ResolveAsync(id, CancellationToken.None))!;
            Assert.Equal(new Uri("https://api.friend.test/"), binding.Origin);
            Assert.Equal(Password, binding.Credential.Password);

            // Keeping the credential while moving to another origin is refused; the row is unchanged.
            using (var moved = await client.PutAsJsonAsync($"/api/providers/{id}", Body("https://elsewhere.test", null)))
                Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
            Assert.Equal("basic", (await RowAsync(connectionString, id)).Kind);
            Assert.Equal(new Uri("https://api.friend.test/"), (await store.ResolveAsync(id, CancellationToken.None))!.Origin);
            // Same origin, another path: kept.
            using (var kept = await client.PutAsJsonAsync($"/api/providers/{id}", Body("https://api.friend.test/proxy", new { action = "keep" })))
                Assert.Equal(HttpStatusCode.NoContent, kept.StatusCode);
            Assert.Equal("basic", (await SharedAsync(client, id)).GetProperty("kind").GetString());

            using (var bearer = await client.PutAsJsonAsync($"/api/providers/{id}", Body("https://elsewhere.test",
                new { action = "replace", kind = "bearer", token = Token })))
                Assert.Equal(HttpStatusCode.NoContent, bearer.StatusCode);
            Assert.Equal("""{"configured":true,"kind":"bearer","username":null}""", (await SharedAsync(client, id)).GetRawText());
            var replaced = (await store.ResolveAsync(id, CancellationToken.None))!;
            Assert.Equal((new Uri("https://elsewhere.test/"), Token), (replaced.Origin, replaced.Credential.Token));

            using (var headers = await client.PutAsJsonAsync($"/api/providers/{id}", Body("https://elsewhere.test",
                new { action = "replace", kind = "headers", headers = new Dictionary<string, string> { ["X-Api-Key"] = HeaderValue } })))
                Assert.Equal(HttpStatusCode.NoContent, headers.StatusCode);
            Assert.Equal("headers", (await SharedAsync(client, id)).GetProperty("kind").GetString());
            Assert.Equal(-1, (await RowAsync(connectionString, id)).Ciphertext!.AsSpan().IndexOf(Encoding.UTF8.GetBytes(HeaderValue)));

            using (var invalid = await client.PutAsJsonAsync($"/api/providers/{id}", Body("https://elsewhere.test",
                new { action = "replace", kind = "headers", headers = new Dictionary<string, string> { ["Host"] = "x" } })))
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (var nullValue = await client.PutAsJsonAsync($"/api/providers/{id}", Body("https://elsewhere.test",
                new { action = "replace", kind = "headers", headers = new Dictionary<string, string?> { ["X-Api-Key"] = null } })))
                Assert.Equal(HttpStatusCode.BadRequest, nullValue.StatusCode);
            Assert.Equal("headers", (await RowAsync(connectionString, id)).Kind);

            using (var removed = await client.PutAsJsonAsync($"/api/providers/{id}", Body("https://elsewhere.test", new { action = "remove" })))
                Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            Assert.Equal(("none", (byte[]?)null), await RowAsync(connectionString, id));
            Assert.Equal("""{"configured":false,"kind":"none","username":null}""", (await SharedAsync(client, id)).GetRawText());
            Assert.Null(await store.ResolveAsync(id, CancellationToken.None));

            // A base ending in /v1 is refused for vLLM (Harness adds /v1 itself).
            using var v1 = await client.PostAsJsonAsync("/api/providers", Body("https://api.friend.test/v1", null));
            Assert.Equal(HttpStatusCode.BadRequest, v1.StatusCode);
            Assert.Contains("without /v1", await v1.Content.ReadAsStringAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    // An Administrator editing a provider whose stored credential cannot be read (the key is gone or another) and asking
    // for its models is told why, not given a server error, and nothing is sent.
    [PostgreSqlFact]
    public async Task DiscoveryWithAnUnreadableStoredCredentialReportsItUnavailable()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeAsync(connectionString, "provider-credential-unreadable");
        try
        {
            Guid id;
            await using (var keyed = Factory(connectionString, owner, new CredentialProtector(RandomNumberGenerator.GetBytes(32))))
            {
                using var client = keyed.CreateClient();
                using var created = await client.PostAsJsonAsync("/api/providers", Body("https://api.friend.test",
                    new { action = "replace", kind = "basic", username = "friend", password = Password }));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
                id = json.RootElement.GetProperty("id").GetGuid();
            }
            await using var keyless = Factory(connectionString, owner, new CredentialProtector(new ConfigurationBuilder().Build()));
            using var admin = keyless.CreateClient();
            // The catalog still lists it: configured, the username unreadable.
            Assert.Equal("""{"configured":true,"kind":"basic","username":null}""", (await SharedAsync(admin, id)).GetRawText());
            using var discovery = await admin.PostAsJsonAsync("/api/providers/model-catalog", new
            {
                name = "Friend vLLM",
                type = ProviderTypes.Vllm,
                model = "deepseek-v4.1-flash",
                requestTimeoutSeconds = 60,
                enabled = true,
                displayOrder = 0,
                configuration = new { baseUrl = "https://api.friend.test/" },
                credential = new { action = "keep" },
                providerId = id
            });
            var text = await discovery.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
            Assert.DoesNotContain(Password, text);
            using var result = JsonDocument.Parse(text);
            Assert.Equal("unavailable", result.RootElement.GetProperty("availability").GetString());
            Assert.Contains("credential", result.RootElement.GetProperty("error").GetString());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task WithoutTheCredentialKeyACredentialIsRefusedAsUnavailable()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeAsync(connectionString, "provider-credential-nokey");
        try
        {
            await using var factory = Factory(connectionString, owner, new CredentialProtector(new ConfigurationBuilder().Build()));
            using var client = factory.CreateClient();
            var before = await client.GetStringAsync("/api/admin/providers");
            using var refused = await client.PostAsJsonAsync("/api/providers", Body("https://api.friend.test",
                new { action = "replace", kind = "bearer", token = Token }));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            var body = await refused.Content.ReadAsStringAsync();
            Assert.Contains("credential_storage_unavailable", body);
            Assert.DoesNotContain(Token, body);
            Assert.Equal(before, await client.GetStringAsync("/api/admin/providers"));
            // Without a credential the provider is still saved.
            using var plain = await client.PostAsJsonAsync("/api/providers", Body("https://api.friend.test", null));
            Assert.Equal(HttpStatusCode.Created, plain.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
}
