using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ToolCallDetailEndpointTests
{
    [PostgreSqlFact]
    public async Task CallDetailsPreserveBothFormsAndRejectForeignOrMissingRows()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"call-detail-owner-{Guid.NewGuid():N}", "Owner"));
        var other = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"call-detail-other-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = factory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var tool = (await FeatureEndpointTests.InsertToolRows(connectionString, owner.Id, conversation,
                new FeatureEndpointTests.ToolRow("corrected", "succeeded", "", "", 600)))[0];
            const string received = "{\"command\":\"echo café → 😀 <&>\",\"timeout_seconds\":\"2\"}";
            const string used = "{\"command\":\"echo café → 😀 <&>\",\"timeout_seconds\":2}";
            await SetCall(connectionString, tool.Id, used, received);

            using var response = await client.GetAsync($"/api/tool-executions/{tool.Id}/call");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.Private);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var row = detail.RootElement;
            Assert.Equal(tool.Id, row.GetProperty("id").GetGuid());
            Assert.Equal("exec", row.GetProperty("providerToolName").GetString());
            Assert.Equal("Exec", row.GetProperty("providerReceivedToolName").GetString());
            Assert.Equal(used, row.GetProperty("providerArgumentsJson").GetString());
            Assert.Equal(received, row.GetProperty("providerReceivedArgumentsJson").GetString());
            Assert.Equal("Normalized name and timeout.", row.GetProperty("providerCorrectionNote").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("rawPayloadRetiredAt").ValueKind);
            using var hidden = await otherClient.GetAsync($"/api/tool-executions/{tool.Id}/call");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var missing = await client.GetAsync($"/api/tool-executions/{Guid.NewGuid()}/call");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var invalidId = await client.GetAsync("/api/tool-executions/not-a-guid/call");
            Assert.Equal(HttpStatusCode.NotFound, invalidId.StatusCode);
            // Call inspection adds no payload or provenance fields to hot transcript lists.
            using var listed = JsonDocument.Parse(await client.GetStringAsync(
                $"/api/conversations/{conversation.Id}/tool-executions?includeOutput=false"));
            Assert.False(listed.RootElement[0].TryGetProperty("providerArgumentsJson", out _));
            Assert.False(listed.RootElement[0].TryGetProperty("providerReceivedArgumentsJson", out _));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task CallDetailsKeepStorageBoundariesAndExplicitRetirement()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"call-detail-bounds-{Guid.NewGuid():N}", "Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var tool = (await FeatureEndpointTests.InsertToolRows(connectionString, owner.Id, conversation,
                new FeatureEndpointTests.ToolRow("boundary", "succeeded", "", "", 600)))[0];
            var payload = "{\"value\":\"" + new string('x', 1_048_576 - 12) + "\"}";
            await SetCall(connectionString, tool.Id, payload, payload);
            using var full = JsonDocument.Parse(await client.GetStringAsync($"/api/tool-executions/{tool.Id}/call"));
            Assert.Equal(payload, full.RootElement.GetProperty("providerArgumentsJson").GetString());
            Assert.Equal(payload, full.RootElement.GetProperty("providerReceivedArgumentsJson").GetString());

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                UPDATE tool_executions SET raw_payload_retired_at = clock_timestamp(),
                    provider_arguments_json = NULL, provider_received_arguments_json = NULL,
                    provider_received_tool_name = NULL, provider_pair_summary = 'Retained audit summary.',
                    provider_pair_summarized_at = statement_timestamp() - interval '121 days',
                    provider_pair_compacted_at = statement_timestamp() - interval '121 days',
                    requested_at = statement_timestamp() - interval '122 days',
                    started_at = statement_timestamp() - interval '122 days',
                    completed_at = statement_timestamp() - interval '122 days'
                WHERE id = @id;
                """, connection);
            command.Parameters.AddWithValue("id", tool.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            using var retired = JsonDocument.Parse(await client.GetStringAsync($"/api/tool-executions/{tool.Id}/call"));
            Assert.Equal(JsonValueKind.Null, retired.RootElement.GetProperty("providerArgumentsJson").ValueKind);
            Assert.Equal(JsonValueKind.Null, retired.RootElement.GetProperty("providerReceivedArgumentsJson").ValueKind);
            Assert.Equal(JsonValueKind.String, retired.RootElement.GetProperty("rawPayloadRetiredAt").ValueKind);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    private static async Task SetCall(string connectionString, Guid id, string used, string received)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE tool_executions SET provider_turn_id = @turn, provider_tool_name = 'exec',
                provider_arguments_json = @used, provider_received_tool_name = 'Exec',
                provider_received_arguments_json = @received,
                provider_correction_note = 'Normalized name and timeout.'
            WHERE id = @id;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("turn", Guid.NewGuid());
        command.Parameters.AddWithValue("used", used);
        command.Parameters.AddWithValue("received", received);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
}
