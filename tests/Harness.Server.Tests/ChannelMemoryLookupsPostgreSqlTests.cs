using System.Net;
using System.Net.Http.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The binding's "Allow memory lookups" setting through the Administrator binding API (MultiUserMemoryLookups).
public sealed partial class ChannelManagementPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task MemoryLookupsDefaultOffArePreservedAndOnlyAMultiUserBindingCanAllowThem()
    {
        await WithVoiceNameFixtureAsync(async fixture =>
        {
            var body = fixture.Binding("lookups-main");
            body["multiUser"] = true;
            using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var binding = await Json(created);
            Assert.False(binding.GetProperty("allowMemoryLookups").GetBoolean());
            var id = binding.GetProperty("id").GetGuid();
            Assert.Equal(MultiUserMemoryLookups.RetrievalTools, await ExclusionsAsync(id));

            body["allowMemoryLookups"] = true;
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("allowMemoryLookups").GetBoolean());
            Assert.Empty(await ExclusionsAsync(id));
            // Omitted keeps it.
            body.Remove("allowMemoryLookups");
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("allowMemoryLookups").GetBoolean());

            // Asking for it on a binding that is not multi-user is refused.
            body["multiUser"] = false;
            body["allowMemoryLookups"] = true;
            body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
            using (var refused = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}", body))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("multi-user binding", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            // A binding that stops being multi-user loses it, and turning multi-user on again starts it off.
            body.Remove("allowMemoryLookups");
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("multiUser").GetBoolean());
            Assert.False(binding.GetProperty("allowMemoryLookups").GetBoolean());
            Assert.Empty(await ExclusionsAsync(id));
            body["multiUser"] = true;
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("allowMemoryLookups").GetBoolean());
            Assert.Equal(MultiUserMemoryLookups.RetrievalTools, await ExclusionsAsync(id));

            // A new binding that is not multi-user cannot ask for it.
            var plain = fixture.Binding("lookups-plain");
            plain["allowMemoryLookups"] = true;
            plain["multiUser"] = false;
            using var plainRefused = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", plain);
            Assert.Equal(HttpStatusCode.BadRequest, plainRefused.StatusCode);
        });
    }

    // What a claim of the binding's conversation's run takes now.
    private static async Task<string[]> ExclusionsAsync(Guid binding)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT harness_run_tool_exclusions(owner_user_id,conversation_id) FROM channel_bindings WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", binding);
        return (string[])(await command.ExecuteScalarAsync())!;
    }
}
