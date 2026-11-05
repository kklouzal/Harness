using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelAuthenticationSuspensionPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData("configure")]
    [InlineData("clear")]
    [InlineData("delete")]
    [InlineData("configuration")]
    public async Task EndpointOwnsNativeSuspensionThroughCanonicalCommitWithoutHoldingTheAccountLockAtAdmission(string operation)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
            "authentication-suspension-" + Guid.NewGuid().ToString("N"), "Authentication suspension fixture"));
        var plugin = new Plugin();
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner,
                configureServices: services => services.AddSingleton<IChannelPlugin>(plugin));
            using var client = factory.CreateClient();
            using var created = await client.PostAsJsonAsync("/api/channel-accounts", new
            { name = "Suspension fixture", type = Plugin.Type, configuration = new { endpoint = "https://fixture.invalid/v1/" } });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var account = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            plugin.BeforeAdmission = async context =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync(deadline.Token);
                await using var transaction = await connection.BeginTransactionAsync(deadline.Token);
                await using var locked = new NpgsqlCommand("SELECT id FROM channel_accounts WHERE id=@id FOR UPDATE", connection, transaction);
                locked.Parameters.AddWithValue("id", context.Id);
                Assert.Equal(account, await locked.ExecuteScalarAsync(deadline.Token));
                // Rollback releases this independent lock before native admission.
            };
            plugin.BeforeRelease = async context =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync(deadline.Token);
                await using var query = new NpgsqlCommand("SELECT authentication_state,configuration::text,retired_at IS NOT NULL FROM channel_accounts WHERE id=@id", connection);
                query.Parameters.AddWithValue("id", context.Id);
                await using var reader = await query.ExecuteReaderAsync(deadline.Token);
                if (operation == "delete")
                {
                    // Canonically retired before native state is released: a tombstone with no configuration.
                    Assert.True(await reader.ReadAsync(deadline.Token));
                    Assert.True(reader.GetBoolean(2));
                    Assert.Equal("unconfigured", reader.GetString(0));
                    Assert.Equal("{}", reader.GetString(1));
                }
                else
                {
                    Assert.True(await reader.ReadAsync(deadline.Token));
                    Assert.Equal(operation == "configure" ? "authenticated" : "unconfigured", reader.GetString(0));
                    if (operation == "configuration") Assert.Contains("v2", reader.GetString(1), StringComparison.Ordinal);
                }
                Assert.Equal(1, plugin.NativeMutations);
            };
            var path = $"/api/channel-accounts/{account}";
            using var response = operation switch
            {
                "configure" => await client.PutAsJsonAsync(path + "/authentication", new { credentials = new { token = "fixture-token" } }),
                "clear" => await client.DeleteAsync(path + "/authentication"),
                "delete" => await client.DeleteAsync(path),
                _ => await client.PutAsJsonAsync(path, new { name = "Suspension fixture", configuration = new { endpoint = "https://fixture.invalid/v2/" }, enabled = false, expectedRevision = 0 })
            };
            Assert.Equal(operation is "configure" or "configuration" ? HttpStatusCode.OK : HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(1, plugin.Admissions);
            Assert.Equal(1, plugin.Releases);
            Assert.False(plugin.Held);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ConfigureRechecksRevisionAfterNativeStopAndNeverUsesRacedCredentials()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
            "authentication-suspension-race-" + Guid.NewGuid().ToString("N"), "Authentication race fixture"));
        var plugin = new Plugin();
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner,
                configureServices: services => services.AddSingleton<IChannelPlugin>(plugin));
            using var client = factory.CreateClient();
            using var created = await client.PostAsJsonAsync("/api/channel-accounts", new
            { name = "Suspension fixture", type = Plugin.Type, configuration = new { endpoint = "https://fixture.invalid/v1/" } });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var account = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            plugin.BeforeAdmission = async context =>
            {
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using var update = new NpgsqlCommand("UPDATE channel_accounts SET revision=revision+1 WHERE id=@id", connection);
                update.Parameters.AddWithValue("id", context.Id);
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
            };
            using var response = await client.PutAsJsonAsync($"/api/channel-accounts/{account}/authentication",
                new { credentials = new { token = "fixture-token" } });
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(0, plugin.NativeMutations);
            Assert.Equal(1, plugin.Admissions);
            Assert.Equal(1, plugin.Releases);
            Assert.False(plugin.Held);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task NativeFailureAndRetirementFailureRemainFailClosedAndReturnNoPrivateDiagnostics()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
            "authentication-suspension-failure-" + Guid.NewGuid().ToString("N"), "Authentication failure fixture"));
        var plugin = new Plugin
        {
            NativeFailure = new ChannelAuthenticationUnavailableException("private-native-failure"),
            BeforeRelease = _ => throw new ChannelAuthenticationUnavailableException("private-retirement-failure")
        };
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner,
                configureServices: services => services.AddSingleton<IChannelPlugin>(plugin));
            using var client = factory.CreateClient();
            using var created = await client.PostAsJsonAsync("/api/channel-accounts", new
            { name = "Suspension fixture", type = Plugin.Type, configuration = new { endpoint = "https://fixture.invalid/v1/" } });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var account = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            using var response = await client.DeleteAsync($"/api/channel-accounts/{account}/authentication");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain("private-", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await using var query = new NpgsqlCommand("SELECT authentication_state,enabled FROM channel_accounts WHERE id=@id", connection);
            query.Parameters.AddWithValue("id", account);
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("unconfigured", reader.GetString(0));
            Assert.False(reader.GetBoolean(1));
            Assert.Equal(1, plugin.NativeMutations);
            Assert.True(plugin.Held);
            Assert.Equal(0, plugin.Releases);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class Plugin : IChannelPlugin, IChannelAuthenticationCapability,
        IChannelAuthenticationSuspensionCapability, IChannelAccountDeletionCapability
    {
        internal const string Type = "authentication-suspension-fixture";
        internal Func<ChannelAccountContext, Task>? BeforeAdmission { get; set; }
        internal Func<ChannelAccountContext, Task>? BeforeRelease { get; set; }
        internal Exception? NativeFailure { get; init; }
        internal int Admissions { get; private set; }
        internal int Releases { get; private set; }
        internal int NativeMutations { get; private set; }
        internal bool Held { get; private set; }
        public ChannelPluginDescriptor Descriptor { get; } = new(Type, "Authentication suspension fixture", ChannelCapabilities.Authentication,
            [new("endpoint", "Endpoint", ChannelConfigurationFieldType.HttpUrl, Required: true, MaximumLength: 2048),
             new("token", "Token", ChannelConfigurationFieldType.Secret, Required: true, MaximumLength: 1024)]);
        public async Task<IAsyncDisposable> BeginAuthenticationSuspensionAsync(ChannelAccountContext account, CancellationToken token)
        {
            Assert.False(Held);
            if (BeforeAdmission is not null) await BeforeAdmission(account);
            Held = true; Admissions++;
            return new Lease(this, account);
        }
        public Task<ChannelAuthenticationStatus> GetAuthenticationStatusAsync(ChannelAccountContext account, CancellationToken token) =>
            Task.FromResult(new ChannelAuthenticationStatus(false));
        public Task<ChannelAuthenticationStatus> ConfigureAuthenticationAsync(ChannelAccountContext account,
            IReadOnlyDictionary<string, string> credentials, CancellationToken token)
        {
            Assert.True(Held); Assert.Equal("fixture-token", credentials["token"]); NativeMutations++;
            return Task.FromResult(new ChannelAuthenticationStatus(true, "Fixture bot"));
        }
        public Task ClearAuthenticationAsync(ChannelAccountContext account, CancellationToken token)
        { Assert.True(Held); NativeMutations++; return NativeFailure is null ? Task.CompletedTask : Task.FromException(NativeFailure); }
        public Task DeleteAccountStateAsync(ChannelAccountContext account, CancellationToken token) => ClearAuthenticationAsync(account, token);
        private sealed class Lease(Plugin owner, ChannelAccountContext account) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                Assert.True(owner.Held);
                if (owner.BeforeRelease is not null) await owner.BeforeRelease(account);
                owner.Held = false; owner.Releases++;
            }
        }
    }
}
