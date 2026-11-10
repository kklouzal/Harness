using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelRequiredFieldsPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData("account_revision")]
        [InlineData("account_enabled")]
        [InlineData("follow_revision")]
        [InlineData("binding_enabled")]
        [InlineData("rotation_revision")]
        public async Task RequiredChannelMutationFieldsCannotBecomeImplicitZeroOrFalse(string missing)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var config = PostgresTestSupport.Configuration(cs, $"channel-required-{Guid.NewGuid():N}", "Channel required-field fixture");
            var owner = await TestDatabase.InitializeAsync(config);
            try
            {
                var cloak = missing == "follow_revision";
                await using var factory = new DatabaseApplicationFactory(cs, owner,
                    configureServices: services => services.AddSingleton<IChannelPlugin>(new TestChannelPlugin()));
                using var client = factory.CreateClient();
                using var create = await client.PostAsJsonAsync("/api/channel-accounts", new
                {
                    name = "Required field fixture",
                    type = cloak ? CloakChannelAdapter.Type : TestChannelPlugin.Type,
                    configuration = cloak ? (object)new { } : new { endpoint = "https://channels.example/api/" }
                });
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var account = (await Json(create)).GetProperty("id").GetGuid();
                // Synthetic ready account only; no native login/runtime is launched.
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var ready = new NpgsqlCommand("UPDATE channel_accounts SET enabled=TRUE,authentication_state='authenticated' WHERE id=@account", connection);
                    ready.Parameters.AddWithValue("account", account);
                    Assert.Equal(1, await ready.ExecuteNonQueryAsync());
                }
                var body = new Dictionary<string, object?>();
                var uri = $"/api/channel-accounts/{account}";
                var post = false;
                if (missing.StartsWith("account_", StringComparison.Ordinal))
                {
                    body["name"] = "Changed fixture name";
                    body["configuration"] = new { endpoint = "https://channels.example/api/" };
                    if (missing != "account_enabled") body["enabled"] = true;
                    if (missing != "account_revision") body["expectedRevision"] = 0;
                }
                else if (cloak)
                {
                    uri += "/voice-follow-target";
                    body["userId"] = "Synthetic follow target";
                }
                else
                {
                    var agent = await CreateAgent(client, "Required binding fixture");
                    body = new()
                    {
                        ["accountId"] = account,
                        ["agentId"] = agent,
                        ["displayName"] = "Required binding",
                        ["conversationKind"] = "group",
                        ["nativeConversationId"] = "synthetic-room",
                        ["allowedUsers"] = Array.Empty<object>()
                    };
                    uri = "/api/channel-bindings";
                    post = true;
                    if (missing == "rotation_revision")
                    {
                        body["enabled"] = true;
                        using var binding = await client.PostAsJsonAsync(uri, body);
                        Assert.Equal(HttpStatusCode.Created, binding.StatusCode);
                        uri += $"/{(await Json(binding)).GetProperty("id").GetGuid()}/conversation";
                        body = new() { ["requestId"] = "owned rotation request" };
                    }
                }
                var beforeAccounts = await AccountJsonAsync(client, account);
                var beforeBindings = await client.GetStringAsync("/api/channel-bindings");
                using var response = post ? await client.PostAsJsonAsync(uri, body) : await client.PutAsJsonAsync(uri, body);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(beforeAccounts, await AccountJsonAsync(client, account));
                Assert.Equal(beforeBindings, await client.GetStringAsync("/api/channel-bindings"));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
