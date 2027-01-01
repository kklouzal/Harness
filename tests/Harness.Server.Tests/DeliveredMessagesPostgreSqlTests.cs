using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>What the transcript shows of a run besides its first message, its replies and tools: messages that reached the
/// agent while it worked (DeliveredMessages), and the times that its context was summarized (ConversationCompactionResponse).</summary>
public sealed class DeliveredMessagesPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AMessageThatReachedTheAgentDuringItsRunIsAMessageOfItsOwnWhereItWasDelivered()
    {
        await using var fixture = await Fixture.CreateAsync("delivered-messages");
        var run = await fixture.StartRunAsync("Original work 🙂");
        await fixture.AddToolsAsync(run, 1, 2);
        Assert.Equal("pending", await fixture.SteerAsync(run, "Use blue zebras.\n\nNot red.", "steer-1"));
        Assert.Equal("pending", await fixture.SteerAsync(run, "And green.", "steer-2"));
        await fixture.DeliverAsync(run);
        await fixture.AddToolsAsync(run, 3);
        await fixture.WakeAsync(run, "[Harness timer elapsed]\nWake reason: look again");
        await fixture.AddReplyAsync(run, 4, "Done.");

        string[] expected =
        [
            "0 user Original work 🙂", "2 user_steering Use blue zebras.\n\nNot red.", "2 user_steering And green.",
            "3 internal_wake [Harness timer elapsed]\nWake reason: look again", "4 assistant Done."
        ];
        var listed = await fixture.MessagesAsync();
        Assert.Equal(expected, listed.Select(Row));
        // Two at one place keep the order in which they were given.
        Assert.True(listed[1].GetProperty("delivered").GetProperty("offset").GetInt32() < listed[2].GetProperty("delivered").GetProperty("offset").GetInt32());
        Assert.All(listed[1..4], row => Assert.Equal(run, row.GetProperty("runId").GetGuid()));
        // The live state has the same rows.
        Assert.Equal(expected, (await fixture.LiveStateAsync()).GetProperty("messages").EnumerateArray().Select(Row));
        // Two history windows have each row once: a message stands behind the work of its sequence, so it comes with it.
        Assert.Equal(expected[..3], (await fixture.MessagesAsync($"?beforeRunId={run}&beforeRunSequence=3")).Select(Row));
        Assert.Equal(expected[3..], (await fixture.MessagesAsync($"?fromRunId={run}&fromRunSequence=3")).Select(Row));
        // A search hit names the message to go to.
        var hit = Assert.Single(await fixture.GetAsync("/api/conversations/message-search?q=zebras"));
        Assert.Equal(listed[1].GetProperty("id").GetGuid(), hit.GetProperty("messageId").GetGuid());
        Assert.Equal(listed[0].GetProperty("id").GetGuid(),
            Assert.Single(await fixture.GetAsync("/api/conversations/message-search?q=Original")).GetProperty("messageId").GetGuid());
        // So does a related one, which is not offered again beside that hit.
        Assert.Equal(listed[1].GetProperty("id").GetGuid(),
            Assert.Single(await fixture.GetAsync("/api/conversations/message-search/related?q=striped%20zebras")).GetProperty("messageId").GetGuid());
        Assert.Empty(await fixture.GetAsync($"/api/conversations/message-search/related?q=striped%20zebras&shown={listed[1].GetProperty("id").GetGuid()}"));
    }

    [PostgreSqlFact]
    public async Task ARewindToAToolStepAlsoTakesBackWhatReachedTheAgentAfterIt()
    {
        await using var fixture = await Fixture.CreateAsync("delivered-rewind");
        var run = await fixture.StartRunAsync("Original work");
        await fixture.AddToolsAsync(run, 1, 2);
        await fixture.SteerAsync(run, "Early.", "steer-1");
        await fixture.DeliverAsync(run);
        await fixture.AddToolsAsync(run, 3, 4);
        await fixture.SteerAsync(run, "Late.", "steer-2");
        await fixture.DeliverAsync(run);
        await fixture.AddReplyAsync(run, 5, "Done.");
        async Task<string> PromptAsync() => await fixture.ScalarAsync<string>(
            $"SELECT {DeliveredInput.VisibleContentSql} || '|' || COALESCE({DeliveredInput.VisiblePartsSql},'none') FROM messages m WHERE m.run_id=@id AND m.role='user'", run);
        Assert.StartsWith("Original work\n\n[User steering follow-up]\nEarly.\n\n[User steering follow-up]\nLate.|[[2, 13,", await PromptAsync(), StringComparison.Ordinal);

        // Back to the end of step 3 (its sequence stays): what came after step 4 goes, what came before stays.
        await fixture.ExecuteAsync("UPDATE runs SET status='succeeded', completed_at=clock_timestamp(), visible_through_sequence=3 WHERE id=@id", ("id", run));
        Assert.Equal(["0 user Original work", "2 user_steering Early.", "4 user_steering Late. (rewound)", "5 assistant Done. (rewound)"],
            (await fixture.MessagesAsync()).Select(Row));
        var prompt = await PromptAsync();
        Assert.StartsWith("Original work\n\n[User steering follow-up]\nEarly.|[[2, 13,", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Late", prompt, StringComparison.Ordinal);
        // The search finds only what can still be opened.
        async Task<IEnumerable<string>> FoundAsync(string query) =>
            (await fixture.GetAsync("/api/conversations/message-search?q=" + query)).Select(hit => hit.GetProperty("snippet").GetString()!);
        Assert.Empty(await FoundAsync("late"));
        Assert.Empty(await FoundAsync("done"));
        Assert.DoesNotContain("Late", Assert.Single(await FoundAsync("early")), StringComparison.Ordinal);
        Assert.Single(await FoundAsync("original"));
        // Back to the end of step 2: the message that followed that very step had not been sent yet at its end.
        await fixture.ExecuteAsync("UPDATE runs SET visible_through_sequence=2 WHERE id=@id", ("id", run));
        Assert.Equal("Original work|none", await PromptAsync());
    }

    [PostgreSqlFact]
    public async Task AMessageForTheWorkingAgentCanBeTakenBackUntilTheAgentHasIt()
    {
        await using var fixture = await Fixture.CreateAsync("steering-take-back");
        var run = await fixture.StartRunAsync("Original work");
        await fixture.AddToolsAsync(run, 1);
        await fixture.SteerAsync(run, "Changed my mind", "steer-1");
        var waiting = Assert.Single((await fixture.LiveStateAsync()).GetProperty("pendingSteering").GetProperty("requests").EnumerateArray());
        Assert.Equal(("Changed my mind", false), (waiting.GetProperty("preview").GetString(), waiting.GetProperty("shortened").GetBoolean()));
        var path = $"/api/conversations/{fixture.Conversation.Id}/steering/{waiting.GetProperty("id").GetGuid()}/take-back";
        using (var taken = await fixture.Client.PostAsync(path, null))
        {
            Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
            var entry = await taken.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(("steer-1", "Changed my mind", run), (entry.GetProperty("requestId").GetString(), entry.GetProperty("content").GetString(),
                entry.GetProperty("runId").GetGuid()));
        }
        // It waits in the queue again, and the agent's next step does not get it.
        var state = await fixture.LiveStateAsync();
        Assert.False(state.TryGetProperty("pendingSteering", out _));
        Assert.Equal("steer-1", Assert.Single(state.GetProperty("queuedTurns").EnumerateArray()).GetProperty("requestId").GetString());
        await fixture.DeliverAsync(run);
        Assert.Equal(["0 user Original work"], (await fixture.MessagesAsync()).Select(Row));
        // Given again and delivered: too late.
        Assert.Equal("pending", await fixture.SteerAsync(run, "Changed my mind", "steer-1"));
        await fixture.DeliverAsync(run);
        using (var late = await fixture.Client.PostAsync(path, null))
        {
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Equal("steering_delivered", (await late.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        Assert.Equal(["0 user Original work", "1 user_steering Changed my mind"], (await fixture.MessagesAsync()).Select(Row));
    }

    [PostgreSqlFact]
    public async Task EveryPassOverToolResultsIsListedAndOpensToItsSummaries()
    {
        await using var fixture = await Fixture.CreateAsync("tool-result-passes");
        var run = await fixture.StartRunAsync("Original work");
        await fixture.AddToolsAsync(run, 1, 2, 3, 4);
        // Two passes: calls 1 and 2, then call 3. Call 4 is not summarized.
        foreach (var (first, last, at) in new[] { (1, 2, "2026-01-01T00:00:01Z"), (3, 3, "2026-01-01T00:00:02Z") })
            await fixture.ExecuteAsync("""
                UPDATE tool_executions SET provider_result_content=repeat('r',1000),
                    provider_pair_summary='Summary of call ' || run_sequence, provider_pair_summarized_at=@at::timestamptz, provider_pair_compacted_at=@at::timestamptz
                WHERE run_id=@run AND run_sequence BETWEEN @first AND @last;
                """, ("run", run), ("first", first), ("last", last), ("at", at));
        var path = $"/api/conversations/{fixture.Conversation.Id}/compactions";
        var rows = await fixture.GetAsync(path + "?history=true");
        Assert.Equal([("tool_results", 2L, 2030L, 34L, 34), ("tool_results", 1L, 1015L, 17L, 17)], rows.Select(row => (row.GetProperty("cutoffKind").GetString()!,
            row.GetProperty("sourceUnitCount").GetInt64(), row.GetProperty("contextUsageBefore").GetInt64(), row.GetProperty("contextUsageAfter").GetInt64(),
            row.GetProperty("summaryBytes").GetInt32())));
        Assert.Equal(["2026-01-01T00:00:01Z", "2026-01-01T00:00:02Z"], rows.Select(row => row.GetProperty("createdAt").GetString()));
        // Its ID is a cursor like a summary's, and the live state lists the same rows.
        var (older, newer) = (rows[0].GetProperty("id").GetGuid(), rows[1].GetProperty("id").GetGuid());
        Assert.Equal(older, Assert.Single(await fixture.GetAsync(path + $"?succeededOnly=true&beforeId={newer}")).GetProperty("id").GetGuid());
        Assert.Equal([older, newer], (await fixture.LiveStateAsync()).GetProperty("compactions").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()));
        var text = await fixture.Client.GetFromJsonAsync<JsonElement>($"{path}/{older}");
        Assert.Equal(["Summary of call 1", "Summary of call 2"], text.GetProperty("toolResults").EnumerateArray().Select(result => result.GetProperty("summary").GetString()));
        Assert.All(text.GetProperty("toolResults").EnumerateArray(), result => Assert.Equal("exec", result.GetProperty("toolName").GetString()));
        using var missing = await fixture.Client.GetAsync($"{path}/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [PostgreSqlFact]
    public async Task WhatWasDeliveredBeforeThisReleaseGetsItsPlaceToo()
    {
        await using var fixture = await Fixture.CreateAsync("delivered-before");
        var run = await fixture.StartRunAsync("Original work");
        await fixture.AddToolsAsync(run, 1, 2);
        await fixture.SteerAsync(run, "First.", "steer-1");
        await fixture.DeliverAsync(run);
        await fixture.AddToolsAsync(run, 3);
        await fixture.SteerAsync(run, "Second.", "steer-2");
        await fixture.DeliverAsync(run);
        await fixture.AddReplyAsync(run, 4, "Done.");
        string[] expected = ["0 user Original work", "2 user_steering First.", "3 user_steering Second.", "4 assistant Done."];
        Assert.Equal(expected, (await fixture.MessagesAsync()).Select(Row));
        // As schema 63 stored it, and as a release before schema 62 did: then only the delivery times tell the place.
        foreach (var placed in new[] { true, false })
        {
            await fixture.ExecuteAsync("""
                ALTER TABLE conversation_input_appends ALTER COLUMN conversation_id DROP NOT NULL, ALTER COLUMN after_sequence DROP NOT NULL,
                    ALTER COLUMN delivered_at DROP NOT NULL;
                UPDATE conversation_input_appends SET conversation_id=NULL, after_sequence=NULL, delivered_at=NULL;
                """);
            if (!placed) await fixture.ExecuteAsync("UPDATE messages SET delivered_inputs=NULL WHERE run_id=@run", ("run", run));
            await fixture.ExecuteAsync(DeliveredMessages.SchemaSql);
            Assert.Equal(expected, (await fixture.MessagesAsync()).Select(Row));
        }
    }

    // sequence, who (the origin of a delivered one), text and whether a rewind took it back.
    private static string Row(JsonElement row) => $"{row.GetProperty("runSequence").GetInt32()} "
        + (row.TryGetProperty("delivered", out var delivered) ? delivered.GetProperty("origin").GetString() : row.GetProperty("role").GetString())
        + $" {row.GetProperty("content").GetString()}" + (row.TryGetProperty("rewound", out var rewound) && rewound.GetBoolean() ? " (rewound)" : "");

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _connectionString = PostgreSqlFactAttribute.ConnectionString!;
        private readonly DatabaseApplicationFactory _factory;
        private readonly Guid _owner;

        private Fixture(DatabaseApplicationFactory factory, HttpClient client, Guid owner, ConversationResponse conversation) =>
            (_factory, Client, _owner, Conversation) = (factory, client, owner, conversation);

        internal HttpClient Client { get; }
        internal ConversationResponse Conversation { get; }

        internal static async Task<Fixture> CreateAsync(string name)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{name}-{Guid.NewGuid():N}", "Delivered Messages"));
            var factory = new DatabaseApplicationFactory(cs, owner);
            var client = factory.CreateClient();
            return new(factory, client, owner.Id, await PostgresTestSupport.CreateConversation(client));
        }

        internal async Task<Guid> StartRunAsync(string content)
        {
            using var response = await Client.PostAsJsonAsync($"/api/conversations/{Conversation.Id}/turns", new { content });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var run = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run").GetProperty("id").GetGuid();
            await ExecuteAsync("UPDATE runs SET status='running', started_at=clock_timestamp(), provider_type=@type WHERE id=@run",
                ("run", run), ("type", ProviderTypes.LlamaCpp));
            return run;
        }

        internal async Task<string> SteerAsync(Guid run, string content, string requestId)
        {
            using var response = await Client.PostAsJsonAsync($"/api/runs/{run}/steer", new { content, requestId });
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disposition").GetString()!;
        }

        /// <summary>What the run's worker does between two steps.</summary>
        internal Task DeliverAsync(Guid run) => RunSteeringStore.DeliverAtBoundaryAsync(_connectionString,
            new(run, _owner, Conversation.Id, Guid.NewGuid(), "Provider", ProviderTypes.LlamaCpp, null, "model", null, TimeSpan.FromMinutes(1)),
            CancellationToken.None);

        internal Task WakeAsync(Guid run, string text) => ExecuteAsync("""
            SELECT set_config('harness.input_origin','internal_wake',true), set_config('harness.input_receipt',gen_random_uuid()::text,true);
            UPDATE messages SET content=content || E'\n\n[Harness event delivered between provider calls]\n' || @text WHERE run_id=@run AND run_sequence=0;
            """, ("run", run), ("text", text));

        internal async Task AddToolsAsync(Guid run, params int[] sequences)
        {
            foreach (var sequence in sequences)
                await ExecuteAsync("""
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,
                        provider_turn_id,provider_tool_name,provider_arguments_json,requested_at,started_at,completed_at,exit_code)
                    VALUES(gen_random_uuid(),@owner,@agent,@conversation,@run,@sequence,@sequence,'call-' || @sequence,'x','succeeded',
                        gen_random_uuid(),'exec','{"command":"x"}',clock_timestamp(),clock_timestamp(),clock_timestamp(),0);
                    """, ("owner", _owner), ("agent", Conversation.AgentId), ("conversation", Conversation.Id), ("run", run), ("sequence", sequence));
        }

        internal Task AddReplyAsync(Guid run, int sequence, string content) => ExecuteAsync("""
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES(gen_random_uuid(),@owner,@conversation,@run,@sequence,'assistant',@content);
            """, ("owner", _owner), ("conversation", Conversation.Id), ("run", run), ("sequence", sequence), ("content", content));

        internal async Task<JsonElement[]> GetAsync(string path) => (await Client.GetFromJsonAsync<JsonElement[]>(path))!;
        internal Task<JsonElement[]> MessagesAsync(string window = "") => GetAsync($"/api/conversations/{Conversation.Id}/messages{window}");

        internal async Task<JsonElement> LiveStateAsync()
        {
            using var stream = await Client.GetAsync($"/api/conversations/{Conversation.Id}/events?liveWindow=true", HttpCompletionOption.ResponseHeadersRead);
            stream.EnsureSuccessStatusCode();
            await using var body = await stream.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(body);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return (await SseFrames.NextAsync(reader, "conversation-state", limit.Token)).Data;
        }

        // One implicit transaction for all statements, so a transaction-local setting reaches the next one.
        internal async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        internal async Task<T> ScalarAsync<T>(string sql, Guid id)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", id);
            return (T)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(_connectionString, _owner);
        }
    }
}
