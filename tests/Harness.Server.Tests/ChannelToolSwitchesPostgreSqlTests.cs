using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Per-binding tool switches through the Administrator binding API (docs/design/ssh-implementation.md section 7).
public sealed partial class ChannelManagementPostgreSqlTests
{

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelToolSwitchesPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task BindingToolSwitchesRoundTripAndAreWhatTheConversationsRunsTake()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var catalog = await fixture.Client.GetAsync("/api/channel-bindings/tools");
                var tools = (await Json(catalog)).GetProperty("tools").EnumerateArray().ToArray();
                Assert.Contains(tools, tool => tool.GetProperty("name").GetString() == "exec" && tool.GetProperty("group").GetString() == "Commands");
                Assert.Contains(tools, tool => tool.GetProperty("name").GetString() == SshTool.Name);

                var request = fixture.Binding("tools-main");
                request["disabledTools"] = new[] { SshTool.Name, "exec", SshTool.Name };
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", request);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                Assert.Equal(["exec", SshTool.Name], binding.GetProperty("disabledTools").EnumerateArray().Select(item => item.GetString()));
                var id = binding.GetProperty("id").GetGuid();

                // What a claim of this conversation's run takes.
                await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!))
                {
                    await connection.OpenAsync();
                    await using var snapshot = new NpgsqlCommand("SELECT harness_run_disabled_tools(owner_user_id,conversation_id) FROM channel_bindings WHERE id=@id", connection);
                    snapshot.Parameters.AddWithValue("id", id);
                    Assert.Equal(["exec", SshTool.Name], (string[])(await snapshot.ExecuteScalarAsync())!);
                }

                // Omitted keeps the set; an empty list switches everything back on; an unknown name is refused.
                var update = fixture.Binding("tools-main");
                update["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using var kept = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", update);
                Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
                var keptBinding = await Json(kept);
                Assert.Equal(2, keptBinding.GetProperty("disabledTools").GetArrayLength());

                update["expectedRevision"] = keptBinding.GetProperty("revision").GetInt64();
                update["disabledTools"] = new[] { "not_a_tool" };
                using var unknown = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", update);
                Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
                Assert.Contains("'not_a_tool' is not a tool", await unknown.Content.ReadAsStringAsync());

                update["disabledTools"] = Array.Empty<string>();
                using var cleared = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", update);
                Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
                Assert.Equal(0, (await Json(cleared)).GetProperty("disabledTools").GetArrayLength());

                // A binding created without the field has every tool on.
                using var plain = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("tools-plain"));
                Assert.Equal(0, (await Json(plain)).GetProperty("disabledTools").GetArrayLength());
            });
        }
    }
}
