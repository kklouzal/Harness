using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Branch (docs/context.md, docs/api.md): what a new conversation made from an earlier point has, what it does not
/// have, and that neither of the two can change the other. The requests a branch sends are compared in RunWorkerBranchTests.</summary>
public sealed class ConversationBranchPostgreSqlTests
{
    // Every column of every copied table is either set, copied or deliberately left out: a new column must be decided on.
    [PostgreSqlFact]
    public async Task EveryColumnOfACopiedTableIsDecidedOn()
    {
        await using var fixture = await Fixture.CreateAsync("branch-columns");
        foreach (var tables in ConversationBranchCopy.All.GroupBy(table => table.Name))
        {
            var real = await fixture.ScalarAsync<string[]>("""
                SELECT array_agg(attname::text ORDER BY attname) FROM pg_attribute
                WHERE attrelid=@table::regclass AND attnum>0 AND NOT attisdropped AND attgenerated='';
                """, ("table", tables.Key));
            foreach (var table in tables)
            {
                string[] named = [.. table.Set.Select(column => column.Column), .. table.Same, .. table.Left];
                Assert.Equal(named.Length, named.Distinct().Count());
                Assert.True(real.ToHashSet().SetEquals(named),
                    $"{table.Name}: ConversationBranchCopy does not say what a branch's copy has in {string.Join(", ", real.Except(named))} (Set: its own value, Same: the original's, "
                    + $"Left: its default, with the reason); no longer in the table: {string.Join(", ", named.Except(real))}.");
            }
        }
    }

    // A database from before summaries had this column never got it, and then no conversation could be branched.
    [PostgreSqlFact]
    public async Task AnUpgradedDatabaseHasEveryCopiedColumn()
    {
        await using var fixture = await Fixture.CreateAsync("branch-upgraded");
        var turn = await fixture.TurnAsync("Plan a trip", "Where to?");
        await fixture.ExecuteAsync("ALTER TABLE conversation_compactions DROP COLUMN payload_pruned_at;");
        await DatabaseInitializer.MigrateAsync(PostgresTestSupport.Configuration(PostgreSqlFactAttribute.ConnectionString!, "branch-upgraded", "Branches"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, (await fixture.BranchAsync(fixture.Conversation, turn.Reply)).Status);
    }

    [PostgreSqlFact]
    public async Task ABranchHasWhatCameBeforeItsPointAndTheOriginalStaysAsItIs()
    {
        await using var fixture = await Fixture.CreateAsync("branch-points");
        var first = await fixture.TurnAsync("Plan a trip", "Where to?");
        var hidden = await fixture.TurnAsync("Forget this", "Forgotten.");
        await fixture.ExecuteAsync("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run", ("run", hidden.Run));
        var second = await fixture.TurnAsync("To the sea", "Then pack light.", tools: 2);
        var third = await fixture.TurnAsync("And the mountains?", "Take boots.");
        // Tool outputs that the original sends as summaries: one since that turn, one only later.
        await fixture.ExecuteAsync("""
            UPDATE tool_executions SET provider_pair_summary='Short ' || sequence, provider_pair_summarized_at=made.at, provider_pair_compacted_at=made.at
            FROM (SELECT id, CASE sequence WHEN 1 THEN completed_at ELSE clock_timestamp() END AS at FROM tool_executions WHERE run_id=@run) made
            WHERE made.id=tool_executions.id;
            """, ("run", second.Run));
        var before = await fixture.TranscriptAsync(fixture.Conversation);

        // At a reply: everything up to the end of its turn.
        var (status, reply) = await fixture.BranchAsync(fixture.Conversation, second.Reply);
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(JsonValueKind.Null, reply.GetProperty("draft").ValueKind);
        var made = reply.GetProperty("conversation");
        Assert.Equal("Run conversation (branch)", made.GetProperty("title").GetString());
        Assert.Equal(fixture.Conversation, made.GetProperty("branchedFrom").GetProperty("id").GetGuid());
        Assert.Equal("Run conversation", made.GetProperty("branchedFrom").GetProperty("title").GetString());
        var branch = made.GetProperty("id").GetGuid();
        Assert.Equal(["user Plan a trip", "assistant Where to?", "user To the sea", "assistant Then pack light."], await fixture.TextsAsync(branch));
        Assert.Equal(2, (await fixture.GetAsync($"/api/conversations/{branch}/tool-executions")).Length);
        Assert.Equal("Short 1", await fixture.ScalarAsync<string>("SELECT string_agg(provider_pair_summary, ', ') FROM tool_executions WHERE conversation_id=@branch", ("branch", branch)));
        Assert.All(await fixture.GetAsync($"/api/conversations/{branch}/runs"), run => Assert.Equal("succeeded", run.GetProperty("status").GetString()));

        // At a person's message: everything before it, and the message itself as a draft that is not sent.
        (status, reply) = await fixture.BranchAsync(fixture.Conversation, second.Input);
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("To the sea", reply.GetProperty("draft").GetProperty("content").GetString());
        Assert.Equal("Run conversation (branch 2)", reply.GetProperty("conversation").GetProperty("title").GetString());
        Assert.Equal(["user Plan a trip", "assistant Where to?"], await fixture.TextsAsync(reply.GetProperty("conversation").GetProperty("id").GetGuid()));

        // At the first message: an empty conversation with that draft. A branch of a branch is numbered with the others.
        var firstOfBranch = (await fixture.GetAsync($"/api/conversations/{branch}/messages"))[0].GetProperty("id").GetGuid();
        (_, reply) = await fixture.BranchAsync(branch, firstOfBranch);
        Assert.Equal("Run conversation (branch 3)", reply.GetProperty("conversation").GetProperty("title").GetString());
        Assert.Empty(await fixture.TextsAsync(reply.GetProperty("conversation").GetProperty("id").GetGuid()));

        Assert.Equal(before, await fixture.TranscriptAsync(fixture.Conversation));
        // The list and the ID read carry the link too, and lose it with the original.
        Assert.All([$"/api/conversations?ids={branch}", "/api/conversations?limit=100"], path => Assert.Equal(fixture.Conversation,
            fixture.Client.GetFromJsonAsync<JsonElement>(path).Result.GetProperty("conversations").EnumerateArray()
                .Single(row => row.GetProperty("id").GetGuid() == branch).GetProperty("branchedFrom").GetProperty("id").GetGuid()));
        Assert.Equal(first.Run, (await fixture.GetAsync($"/api/conversations/{fixture.Conversation}/runs")).Select(run => run.GetProperty("id").GetGuid())
            .Single(run => run == first.Run));
        Assert.NotEqual(Guid.Empty, third.Run);
    }

    [PostgreSqlFact]
    public async Task TheSameRequestMakesOneBranchAndRefusalsSayWhy()
    {
        await using var fixture = await Fixture.CreateAsync("branch-requests");
        var turn = await fixture.TurnAsync("Hello", "Hi.");
        var hidden = await fixture.TurnAsync("Forget this", "Forgotten.");
        await fixture.ExecuteAsync("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run", ("run", hidden.Run));

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => fixture.BranchAsync(fixture.Conversation, turn.Input, "tap-1")));
        Assert.Single(answers, answer => answer.Status == HttpStatusCode.Created);
        Assert.Equal(3, answers.Count(answer => answer.Status == HttpStatusCode.OK));
        Assert.Single(answers.Select(answer => answer.Body.GetProperty("conversation").GetProperty("id").GetGuid()).Distinct());
        Assert.All(answers, answer => Assert.Equal("Hello", answer.Body.GetProperty("draft").GetProperty("content").GetString()));
        await RefusedAsync(turn.Reply, HttpStatusCode.Conflict, "request_conflict", "tap-1");

        await RefusedAsync(hidden.Reply, HttpStatusCode.Conflict, "message_not_branchable");
        await RefusedAsync(Guid.NewGuid(), HttpStatusCode.NotFound, null);
        var running = await fixture.StartRunAsync("Still at it");
        await RefusedAsync(running.Input, HttpStatusCode.Conflict, "conversation_busy");
        // An earlier point is settled while a later turn runs.
        Assert.Equal(HttpStatusCode.Created, (await fixture.BranchAsync(fixture.Conversation, turn.Reply)).Status);

        // Another account's conversation is not there.
        await using var other = await Fixture.CreateAsync("branch-stranger");
        Assert.Equal(HttpStatusCode.NotFound, (await other.BranchAsync(fixture.Conversation, turn.Reply)).Status);
        Assert.Equal(0L, await other.CountAsync("SELECT count(*) FROM conversations WHERE owner_user_id=@owner AND branched_from_message_id IS NOT NULL"));

        async Task RefusedAsync(Guid message, HttpStatusCode expected, string? code, string? requestId = null)
        {
            var (status, body) = await fixture.BranchAsync(fixture.Conversation, message, requestId);
            Assert.Equal(expected, status);
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
            if (code is not null) Assert.Equal(code, body.GetProperty("code").GetString());
        }
    }

    // Nothing that runs, waits or is bound to the original goes along, and a copy is not evidence, usage or a second hit.
    [PostgreSqlFact]
    public async Task ACopyIsNotNewEvidenceAndNothingThatRunsIsTakenOver()
    {
        await using var fixture = await Fixture.CreateAsync("branch-evidence");
        var turn = await fixture.TurnAsync("The kettle is teal", "Noted, teal.", tools: 1);
        await fixture.ExecuteAsync("""
            INSERT INTO conversation_goals(conversation_id,owner_user_id,goal,status,set_run_id,set_at) VALUES(@conversation,@owner,'Finish it','active',@run,clock_timestamp());
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
            VALUES(gen_random_uuid(),@owner,@conversation,'runtime',gen_random_uuid(),'Look again',clock_timestamp()+interval '1 hour');
            """, ("run", turn.Run));
        var indexed = await fixture.CountAsync("SELECT count(*) FROM memory_index_jobs WHERE owner_user_id=@owner");
        var calls = await fixture.CountAsync("SELECT count(*) FROM provider_calls WHERE owner_user_id=@owner");
        var branch = (await fixture.BranchAsync(fixture.Conversation, turn.Reply)).Body.GetProperty("conversation").GetProperty("id").GetGuid();

        Assert.True(indexed > 0);
        Assert.Equal(indexed, await fixture.CountAsync("SELECT count(*) FROM memory_index_jobs WHERE owner_user_id=@owner"));
        Assert.Equal(calls, await fixture.CountAsync("SELECT count(*) FROM provider_calls WHERE owner_user_id=@owner"));
        foreach (var table in new[] { "conversation_goals", "conversation_wakes", "exec_jobs", "team_members", "channel_bindings" })
            Assert.Equal(0L, await fixture.CountAsync($"SELECT count(*) FROM {table} WHERE conversation_id=@branch", ("branch", branch)));
        var eligible = MemoryMaintenanceStore.DreamMessageEligibleSql("message", "run", "'infinity'::timestamptz");
        Assert.Equal([fixture.Conversation], await fixture.ScalarAsync<Guid[]>($"""
            SELECT array_agg(DISTINCT message.conversation_id) FROM messages message JOIN runs run ON run.id=message.run_id
            WHERE message.owner_user_id=@owner AND {eligible};
            """));

        // Found once: in the original, and in the branch when the original is gone.
        var hit = Assert.Single(await fixture.GetAsync("/api/conversations/message-search?q=kettle"));
        Assert.Equal(fixture.Conversation, hit.GetProperty("conversationId").GetGuid());
        // Nor does a scheduled job's chat, which the search leaves out, hide what a branch of it has.
        await fixture.ExecuteAsync("""
            INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,next_run_at)
            VALUES(gen_random_uuid(),@owner,@agent,@conversation,'Boil it',3600,60,clock_timestamp()+interval '1 hour');
            """, ("agent", fixture.Agent));
        hit = Assert.Single(await fixture.GetAsync("/api/conversations/message-search?q=kettle"));
        Assert.Equal(branch, hit.GetProperty("conversationId").GetGuid());
        await fixture.ExecuteAsync("DELETE FROM cron_jobs WHERE conversation_id=@conversation");
        await fixture.DeleteAsync(fixture.Conversation);
        hit = Assert.Single(await fixture.GetAsync("/api/conversations/message-search?q=kettle"));
        Assert.Equal(branch, hit.GetProperty("conversationId").GetGuid());
        Assert.Equal(["user The kettle is teal", "assistant Noted, teal."], await fixture.TextsAsync(branch));
        var row = (await fixture.Client.GetFromJsonAsync<JsonElement>($"/api/conversations?ids={branch}")).GetProperty("conversations")[0];
        Assert.False(row.TryGetProperty("branchedFrom", out var origin) && origin.ValueKind != JsonValueKind.Null);
    }

    // One of the two is rewound, continued or cleared: the other keeps all of its own.
    [PostgreSqlFact]
    public async Task NeitherOfTheTwoChangesTheOther()
    {
        await using var fixture = await Fixture.CreateAsync("branch-apart");
        await fixture.TurnAsync("One", "First.");
        var second = await fixture.TurnAsync("Two", "Second.");
        var branch = (await fixture.BranchAsync(fixture.Conversation, second.Reply)).Body.GetProperty("conversation").GetProperty("id").GetGuid();
        var copied = await fixture.TranscriptAsync(branch);
        await EditAsync(fixture.Conversation, second.Run, "Two, but different");
        Assert.Equal(copied, await fixture.TranscriptAsync(branch));

        var original = await fixture.TranscriptAsync(fixture.Conversation);
        var copy = (await fixture.GetAsync($"/api/conversations/{branch}/runs")).Select(run => run.GetProperty("id").GetGuid())
            .Single(run => run != Guid.Empty && fixture.ScalarAsync<bool>("SELECT copied_from_id=@source FROM runs WHERE id=@run", ("source", second.Run), ("run", run)).Result);
        await EditAsync(branch, copy, "Two in the branch");
        using (var reset = await fixture.Client.PostAsJsonAsync($"/api/conversations/{branch}/context-reset", new { }))
            Assert.True(reset.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Conflict, await reset.Content.ReadAsStringAsync());
        Assert.Equal(original, await fixture.TranscriptAsync(fixture.Conversation));
        await fixture.DeleteAsync(branch);
        Assert.Equal(original, await fixture.TranscriptAsync(fixture.Conversation));

        async Task EditAsync(Guid conversation, Guid run, string content)
        {
            using var edit = await fixture.Client.PostAsJsonAsync($"/api/conversations/{conversation}/edit-turn", new { runId = run, content });
            Assert.True(edit.StatusCode == HttpStatusCode.Accepted, await edit.Content.ReadAsStringAsync());
            await fixture.ExecuteAsync("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE conversation_id=@id AND status='queued'", ("id", conversation));
        }
    }

    // Bytes are stored once, and stay as long as a conversation shows them.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileIsSharedAndOutlivesWhicheverConversationIsDeletedFirst(bool originalFirst)
    {
        await using var fixture = await Fixture.CreateAsync("branch-files");
        var bytes = "teal kettle, 1.7 l"u8.ToArray();
        var file = await fixture.UploadAsync(fixture.Conversation, bytes);
        var turn = await fixture.TurnAsync("What is this?", "A kettle.", attachment: file, tools: 1, preview: true);
        var first = (await fixture.BranchAsync(fixture.Conversation, turn.Reply)).Body.GetProperty("conversation").GetProperty("id").GetGuid();
        var second = (await fixture.BranchAsync(first, await fixture.LastMessageAsync(first))).Body.GetProperty("conversation").GetProperty("id").GetGuid();
        Assert.Equal((long)bytes.Length, await fixture.CountAsync("SELECT sum(octet_length(content)) FROM message_attachments WHERE owner_user_id=@owner"));
        Assert.Equal(1L, await fixture.CountAsync("SELECT count(preview.content) FROM tool_media_previews preview JOIN tool_executions tool ON tool.id=preview.tool_execution_id WHERE tool.owner_user_id=@owner"));

        Guid[] order = originalFirst ? [fixture.Conversation, first, second] : [second, first, fixture.Conversation];
        for (var gone = 0; gone < order.Length; gone++)
        {
            foreach (var conversation in order[gone..])
            {
                var attachment = (await fixture.GetAsync($"/api/conversations/{conversation}/messages"))[0].GetProperty("attachments")[0].GetProperty("id").GetGuid();
                Assert.Equal(bytes, await fixture.Client.GetByteArrayAsync($"/api/attachments/{attachment}/content"));
                var tool = (await fixture.GetAsync($"/api/conversations/{conversation}/tool-executions"))[0].GetProperty("id").GetGuid();
                Assert.Equal("preview"u8.ToArray(), await fixture.Client.GetByteArrayAsync($"/api/tool-executions/{tool}/media/content"));
            }
            await fixture.DeleteAsync(order[gone]);
        }
        Assert.Equal(0L, await fixture.CountAsync("SELECT count(*) FROM message_attachments WHERE owner_user_id=@owner"));
    }

    // One statement deletes several of them with the files they share; one that stays keeps its own.
    [PostgreSqlFact]
    public async Task AnAgentIsDeletedWithItsBranches()
    {
        await using var fixture = await Fixture.CreateAsync("branch-agent");
        var file = await fixture.UploadAsync(fixture.Conversation, "a map"u8.ToArray());
        var turn = await fixture.TurnAsync("Look at the map", "I see.", attachment: file, tools: 1, preview: true);
        var branches = new List<Guid>();
        foreach (var point in new[] { turn.Reply, turn.Input, turn.Reply, turn.Reply })
            branches.Add((await fixture.BranchAsync(fixture.Conversation, point)).Body.GetProperty("conversation").GetProperty("id").GetGuid());
        await fixture.ExecuteAsync("DELETE FROM conversations WHERE id=ANY(@gone)", ("gone", new[] { fixture.Conversation, branches[0], branches[1] }));
        var kept = (await fixture.GetAsync($"/api/conversations/{branches[2]}/messages"))[0].GetProperty("attachments")[0].GetProperty("id").GetGuid();
        Assert.Equal("a map"u8.ToArray(), await fixture.Client.GetByteArrayAsync($"/api/attachments/{kept}/content"));
        var tool = (await fixture.GetAsync($"/api/conversations/{branches[2]}/tool-executions"))[0].GetProperty("id").GetGuid();
        Assert.Equal("preview"u8.ToArray(), await fixture.Client.GetByteArrayAsync($"/api/tool-executions/{tool}/media/content"));
        Assert.Equal((long)"a map".Length, await fixture.CountAsync("SELECT sum(octet_length(content)) FROM message_attachments WHERE owner_user_id=@owner"));
        using (var delete = await fixture.Client.DeleteAsync($"/api/agents/{fixture.Agent}"))
            Assert.True(delete.IsSuccessStatusCode, await delete.Content.ReadAsStringAsync());
        Assert.Equal(0L, await fixture.CountAsync("SELECT (SELECT count(*) FROM conversations WHERE owner_user_id=@owner)+(SELECT count(*) FROM message_attachments WHERE owner_user_id=@owner)"));
    }

    // The files of a message that becomes the draft are staged in the branch: removed there, or sent there, they stay the original's.
    [PostgreSqlFact]
    public async Task ADraftsFilesAreStagedAgain()
    {
        await using var fixture = await Fixture.CreateAsync("branch-draft-files");
        var bytes = "a map"u8.ToArray();
        var file = await fixture.UploadAsync(fixture.Conversation, bytes);
        var turn = await fixture.TurnAsync("Look at the map", "I see.", attachment: file);
        var removed = await BranchAsync();
        using (var delete = await fixture.Client.DeleteAsync($"/api/conversations/{removed.Conversation}/attachments/{removed.File}"))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Empty(await fixture.GetAsync($"/api/conversations/{removed.Conversation}/attachments"));
        Assert.Equal(bytes, await fixture.Client.GetByteArrayAsync($"/api/attachments/{file}/content"));

        var sent = await BranchAsync();
        using (var admission = await fixture.Client.PostAsJsonAsync($"/api/conversations/{sent.Conversation}/turns",
                   new { content = "Look at the map again", requestId = "again", attachmentIds = new[] { sent.File } }))
            Assert.Equal(HttpStatusCode.Accepted, admission.StatusCode);
        await fixture.ExecuteAsync("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE conversation_id=@id AND status='queued'", ("id", sent.Conversation));
        // It takes the bytes over from the original without being new to the memory index.
        await fixture.ExecuteAsync("DELETE FROM memory_index_jobs WHERE source_message_id IN (SELECT id FROM messages WHERE conversation_id=@id)", ("id", sent.Conversation));
        await fixture.DeleteAsync(fixture.Conversation);
        Assert.Equal(bytes, await fixture.Client.GetByteArrayAsync($"/api/attachments/{sent.File}/content"));
        Assert.Equal(0L, await fixture.CountAsync("SELECT count(*) FROM memory_index_jobs WHERE source_message_id IN (SELECT id FROM messages WHERE conversation_id=@id)", ("id", sent.Conversation)));

        async Task<(Guid Conversation, Guid File)> BranchAsync()
        {
            var branch = (await fixture.BranchAsync(fixture.Conversation, turn.Input)).Body.GetProperty("conversation").GetProperty("id").GetGuid();
            var staged = Assert.Single(await fixture.GetAsync($"/api/conversations/{branch}/attachments"));
            Assert.Equal(bytes.Length, staged.GetProperty("byteLength").GetInt32());
            return (branch, staged.GetProperty("id").GetGuid());
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _connectionString = PostgreSqlFactAttribute.ConnectionString!;
        private readonly DatabaseApplicationFactory _factory;
        private readonly string _workspace;

        private Fixture(DatabaseApplicationFactory factory, HttpClient client, Guid owner, ConversationResponse conversation, string workspace) =>
            (_factory, Client, Owner, Conversation, Agent, _workspace) = (factory, client, owner, conversation.Id, conversation.AgentId, workspace);

        internal HttpClient Client { get; }
        internal Guid Agent { get; }
        internal Guid Conversation { get; }
        internal Guid Owner { get; }

        internal static async Task<Fixture> CreateAsync(string name)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{name}-{Guid.NewGuid():N}", "Branches"));
            var root = Directory.CreateTempSubdirectory("harness-branch-").FullName;
            var factory = new DatabaseApplicationFactory(cs, owner, root);
            var client = factory.CreateClient();
            return new(factory, client, owner.Id, await PostgresTestSupport.CreateConversation(client), root);
        }

        internal async Task<(HttpStatusCode Status, JsonElement Body)> BranchAsync(Guid conversation, Guid message, string? requestId = null)
        {
            using var response = await Client.PostAsJsonAsync($"/api/conversations/{conversation}/branch", new { messageId = message, requestId });
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        internal async Task<(Guid Run, Guid Input)> StartRunAsync(string content, Guid? attachment = null)
        {
            using var response = await Client.PostAsJsonAsync($"/api/conversations/{Conversation}/turns",
                new { content, requestId = Guid.NewGuid().ToString("N"), attachmentIds = attachment is { } file ? new[] { file } : [] });
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
            var run = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run").GetProperty("id").GetGuid();
            await ExecuteAsync("UPDATE runs SET status='running', started_at=clock_timestamp(), provider_type='llama.cpp' WHERE id=@run", ("run", run));
            return (run, await ScalarAsync<Guid>("SELECT id FROM messages WHERE run_id=@run AND run_sequence=0", ("run", run)));
        }

        internal async Task<(Guid Run, Guid Input, Guid Reply)> TurnAsync(string content, string reply, int tools = 0, Guid? attachment = null, bool preview = false)
        {
            var (run, input) = await StartRunAsync(content, attachment);
            var answer = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,
                    provider_turn_id,provider_tool_name,provider_arguments_json,requested_at,started_at,completed_at,exit_code)
                SELECT gen_random_uuid(),@owner,@agent,@conversation,@run,n,n,'call-' || n,'x','succeeded',
                    gen_random_uuid(),'exec','{"command":"x"}',clock_timestamp(),clock_timestamp(),clock_timestamp(),0 FROM generate_series(1,@tools) n;
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@answer,@owner,@conversation,@run,@tools+1,'assistant',@reply);
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                """, ("agent", Agent), ("run", run), ("tools", tools), ("answer", answer), ("reply", reply));
            if (preview)
                await ExecuteAsync("INSERT INTO tool_media_previews(tool_execution_id,media_type,content,sha256) SELECT id,'image/webp',@bytes,sha256(@bytes) FROM tool_executions WHERE run_id=@run",
                    ("run", run), ("bytes", "preview"u8.ToArray()));
            return (run, input, answer);
        }

        internal async Task<Guid> UploadAsync(Guid conversation, byte[] bytes)
        {
            using var body = new MultipartFormDataContent();
            using var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            body.Add(file, "file", "note.txt");
            using var response = await Client.PostAsync($"/api/conversations/{conversation}/attachments", body);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        internal async Task DeleteAsync(Guid conversation)
        {
            using var response = await Client.DeleteAsync($"/api/conversations/{conversation}");
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        internal async Task<JsonElement[]> GetAsync(string path) => (await Client.GetFromJsonAsync<JsonElement[]>(path))!;
        internal async Task<string[]> TextsAsync(Guid conversation) => [.. (await GetAsync($"/api/conversations/{conversation}/messages"))
            .Select(message => $"{message.GetProperty("role").GetString()} {message.GetProperty("content").GetString()}")];
        internal async Task<Guid> LastMessageAsync(Guid conversation) => (await GetAsync($"/api/conversations/{conversation}/messages"))[^1].GetProperty("id").GetGuid();
        internal async Task<string> TranscriptAsync(Guid conversation) => string.Join('\n',
            await Client.GetStringAsync($"/api/conversations/{conversation}/messages"), await Client.GetStringAsync($"/api/conversations/{conversation}/runs"),
            await Client.GetStringAsync($"/api/conversations/{conversation}/tool-executions"));

        internal Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) => RunAsync(sql, parameters, command => command.ExecuteNonQueryAsync());
        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters) =>
            (T)(await RunAsync(sql, parameters, command => command.ExecuteScalarAsync()))!;
        internal Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters) => ScalarAsync<long>(sql, parameters);

        private async Task<T> RunAsync<T>(string sql, (string Name, object Value)[] parameters, Func<NpgsqlCommand, Task<T>> run)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner);
            command.Parameters.AddWithValue("conversation", Conversation);
            foreach (var (name, value) in parameters)
            {
                if (command.Parameters.Contains(name)) command.Parameters[name].Value = value;
                else command.Parameters.AddWithValue(name, value);
            }
            return await run(command);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(_connectionString, Owner);
            Directory.Delete(_workspace, recursive: true);
        }
    }
}
