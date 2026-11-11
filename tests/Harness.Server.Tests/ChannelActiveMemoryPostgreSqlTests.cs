using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Active memory settings through the agent and binding APIs (docs/design/active-memory.md section 2).
public sealed partial class ChannelManagementPostgreSqlTests
{

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelActiveMemoryPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ActiveMemorySettingsDefaultOffAndMultiUserOrNoSearchLocksABindingOff()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("memory-main"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                // Defaults: off, and summarize follows the agent.
                Assert.False(binding.GetProperty("activeMemory").GetBoolean());
                Assert.Equal("agent", binding.GetProperty("activeMemorySummarize").GetString());
                var agent = binding.GetProperty("agentId").GetGuid();

                // The agent: off, summarize on, no past conversations, until changed.
                var view = await Json(await fixture.Client.GetAsync($"/api/agents/{agent}/active-memory"));
                Assert.False(view.GetProperty("enabled").GetBoolean());
                Assert.True(view.GetProperty("summarize").GetBoolean());
                Assert.False(view.GetProperty("pastConversations").GetBoolean());
                using var saved = await fixture.Client.PutAsJsonAsync($"/api/agents/{agent}/active-memory",
                    new { enabled = true, summarize = false, pastConversations = true });
                Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
                var agentView = await Json(saved);
                Assert.True(agentView.GetProperty("enabled").GetBoolean());
                Assert.False(agentView.GetProperty("summarize").GetBoolean());
                Assert.True(agentView.GetProperty("pastConversations").GetBoolean());
                using var missing = await fixture.Client.PutAsJsonAsync($"/api/agents/{agent}/active-memory", new { enabled = true });
                Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
                using var foreign = await fixture.Client.GetAsync($"/api/agents/{Guid.NewGuid()}/active-memory");
                Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

                // The binding opts in and overrides summarize.
                var body = fixture.Binding("memory-main");
                body["activeMemory"] = true;
                body["activeMemorySummarize"] = "on";
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("activeMemory").GetBoolean());
                Assert.Equal("on", binding.GetProperty("activeMemorySummarize").GetString());
                // The agent's report counts the binding while it is enabled: a disabled binding receives no message.
                async Task<int> BindingsEnabledAsync() => (await fixture.Client.GetFromJsonAsync<JsonElement>(
                    $"/api/agents/{agent}/active-memory")).GetProperty("bindingsEnabled").GetInt32();
                async Task SetEnabledAsync(bool enabled)
                {
                    await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("UPDATE channel_bindings SET enabled=@enabled WHERE id=@id", connection);
                    command.Parameters.AddWithValue("enabled", enabled);
                    command.Parameters.AddWithValue("id", binding.GetProperty("id").GetGuid());
                    Assert.Equal(1, await command.ExecuteNonQueryAsync());
                }
                Assert.Equal(1, await BindingsEnabledAsync());
                await SetEnabledAsync(false);
                Assert.Equal(0, await BindingsEnabledAsync());
                await SetEnabledAsync(true);
                body["activeMemorySummarize"] = "sometimes";
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var invalid = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body))
                    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

                // Asking for both multi-user and active memory is refused; turning multi-user on forces it off.
                body = fixture.Binding("memory-main");
                body["multiUser"] = true;
                body["activeMemory"] = true;
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var both = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body))
                {
                    Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
                    Assert.Contains("multi-user", await both.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                }
                body.Remove("activeMemory");
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("multiUser").GetBoolean());
                Assert.False(binding.GetProperty("activeMemory").GetBoolean());
                // The stored binding is multi-user now: asking for active memory alone (no multiUser field) is refused with
                // the reason, not answered 200 and left off.
                body = fixture.Binding("memory-main");
                body["activeMemory"] = true;
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var stored = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body))
                {
                    Assert.Equal(HttpStatusCode.BadRequest, stored.StatusCode);
                    Assert.Contains("multi-user binding unless it allows memory lookups", await stored.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                }

                // The database refuses it too, whatever the writer.
                await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!))
                {
                    await connection.OpenAsync();
                    await using var forced = new NpgsqlCommand("UPDATE channel_bindings SET active_memory=TRUE WHERE id=@id", connection);
                    forced.Parameters.AddWithValue("id", binding.GetProperty("id").GetGuid());
                    var refused = await Assert.ThrowsAsync<PostgresException>(() => forced.ExecuteNonQueryAsync());
                    Assert.Equal("channel_bindings_active_memory_check", refused.ConstraintName);
                }

                // Without memory_search the same holds.
                using var second = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("memory-tools"));
                var tools = await Json(second);
                body = fixture.Binding("memory-tools");
                body["activeMemory"] = true;
                tools = await fixture.SaveAsync(tools, body);
                Assert.True(tools.GetProperty("activeMemory").GetBoolean());
                body.Remove("activeMemory");
                body["disabledTools"] = new[] { MemoryTools.SearchName };
                tools = await fixture.SaveAsync(tools, body);
                Assert.False(tools.GetProperty("activeMemory").GetBoolean());
                body["activeMemory"] = true;
                body["expectedRevision"] = tools.GetProperty("revision").GetInt64();
                using var noSearch = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{tools.GetProperty("id").GetGuid()}", body);
                Assert.Equal(HttpStatusCode.BadRequest, noSearch.StatusCode);
                Assert.Contains("memory_search", await noSearch.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                // The same when the request leaves the stored tool switches alone.
                body.Remove("disabledTools");
                using var storedTools = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{tools.GetProperty("id").GetGuid()}", body);
                Assert.Equal(HttpStatusCode.BadRequest, storedTools.StatusCode);
                Assert.Contains("memory_search", await storedTools.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            });
        }
    }
}
