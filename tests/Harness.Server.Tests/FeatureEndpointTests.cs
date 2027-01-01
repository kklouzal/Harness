using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class FeatureEndpointTests
{
    [PostgreSqlFact]
    public async Task AttachmentMediaKindsDriveOnlySafeInlinePreviewResponses()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"media-attachments-{Guid.NewGuid():N}", "Media Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"media-attachments-other-{Guid.NewGuid():N}", "Other Media Owner"));
        var workspace = Path.Combine(Path.GetTempPath(), $"harness-media-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user, workspace);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);

            var imageBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0 };
            var image = await UploadAttachment(
                client, conversation.Id, "pixel.png", "application/octet-stream", imageBytes);
            Assert.Equal("image", image.Kind);
            Assert.Equal("image/png", image.MediaType);
            Assert.True(image.Previewable);

            using var previewRequest = new HttpRequestMessage(
                HttpMethod.Get, $"/api/attachments/{image.Id}/preview");
            previewRequest.Headers.Range = new RangeHeaderValue(0, 3);
            using var preview = await client.SendAsync(previewRequest);
            Assert.Equal(HttpStatusCode.PartialContent, preview.StatusCode);
            Assert.Equal("image/png", preview.Content.Headers.ContentType?.MediaType);
            Assert.Equal(imageBytes[..4], await preview.Content.ReadAsByteArrayAsync());
            Assert.Equal("nosniff", Assert.Single(
                preview.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("sandbox; default-src 'none'", Assert.Single(
                preview.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal($"\"{image.Sha256}\"", preview.Headers.ETag?.Tag);
            // Private bytes stay out of every cache, including the one a later account on this browser would read.
            Assert.True(preview.Headers.CacheControl?.NoStore);
            Assert.False(preview.Headers.CacheControl!.Private);
            Assert.DoesNotContain(preview.Headers.CacheControl.Extensions,
                directive => directive.Name == "immutable");
            Assert.Null(preview.Headers.CacheControl.MaxAge);

            await using var otherFactory = new DatabaseApplicationFactory(
                connectionString, other, workspace);
            using var otherClient = otherFactory.CreateClient();
            using var hiddenPreview = await otherClient.GetAsync(
                $"/api/attachments/{image.Id}/preview");
            Assert.Equal(HttpStatusCode.NotFound, hiddenPreview.StatusCode);

            var audio = await UploadAttachment(
                client, conversation.Id, "clip.mp3", "audio/mpeg", "ID3audio"u8.ToArray());
            Assert.Equal("audio", audio.Kind);
            Assert.True(audio.Previewable);
            using var audioPreview = await client.GetAsync($"/api/attachments/{audio.Id}/preview");
            Assert.Equal("audio/mpeg", audioPreview.Content.Headers.ContentType?.MediaType);

            var video = await UploadAttachment(
                client, conversation.Id, "clip.mp4", "video/mp4", "video"u8.ToArray());
            Assert.Equal("video", video.Kind);
            Assert.True(video.Previewable);
            using var videoPreview = await client.GetAsync($"/api/attachments/{video.Id}/preview");
            Assert.Equal(HttpStatusCode.OK, videoPreview.StatusCode);
            Assert.Equal("video/mp4", videoPreview.Content.Headers.ContentType?.MediaType);

            var svg = await UploadAttachment(
                client, conversation.Id, "active.svg", "image/svg+xml",
                "<svg xmlns='http://www.w3.org/2000/svg'><script/></svg>"u8.ToArray());
            Assert.Equal("file", svg.Kind);
            Assert.False(svg.Previewable);
            using var blockedPreview = await client.GetAsync($"/api/attachments/{svg.Id}/preview");
            Assert.Equal(HttpStatusCode.NotFound, blockedPreview.StatusCode);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id, other.Id);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task AttachmentsAreScopedClaimedWithTheTurnAndDownloadedFromCanonicalBytes()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attachments-a-{Guid.NewGuid():N}", "Attachment Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attachments-b-{Guid.NewGuid():N}", "Other Owner"));
        var workspace = Path.Combine(Path.GetTempPath(), $"harness-attachments-{Guid.NewGuid():N}");
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner, workspace);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other, workspace);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var bytes = "canonical attachment bytes"u8.ToArray();

            using var uploadBody = new MultipartFormDataContent();
            using var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new("text/plain");
            uploadBody.Add(file, "file", "notes.txt");
            using var upload = await client.PostAsync(
                $"/api/conversations/{conversation.Id}/attachments", uploadBody);
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
            var attachment = await upload.Content.ReadFromJsonAsync<AttachmentResponse>();
            Assert.NotNull(attachment);
            Assert.Equal("notes.txt", attachment.FileName);
            Assert.Equal(bytes.Length, attachment.ByteLength);
            Assert.Matches("^[0-9a-f]{64}$", attachment.Sha256);

            using var hidden = await otherClient.GetAsync(
                $"/api/conversations/{conversation.Id}/attachments");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var prematureDownload = await client.GetAsync(
                $"/api/attachments/{attachment.Id}/content");
            Assert.Equal(HttpStatusCode.NotFound, prematureDownload.StatusCode);

            using var admitted = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns",
                new { content = "", requestId = "attachment-turn", attachmentIds = new[] { attachment.Id } });
            Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
            var turn = await admitted.Content.ReadFromJsonAsync<TurnResponse>();
            Assert.NotNull(turn);
            Assert.Equal("Attached file(s) for review.", turn.Message.Content);
            Assert.Equal(attachment.Id, Assert.Single(turn.Message.Attachments!).Id);

            using var download = await client.GetAsync($"/api/attachments/{attachment.Id}/content");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
            Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Equal("notes.txt", download.Content.Headers.ContentDisposition?.FileNameStar);

            var history = await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages");
            Assert.Equal(attachment.Id, Assert.Single(Assert.Single(history!).Attachments!).Id);
            using var deleteAttached = await client.DeleteAsync(
                $"/api/conversations/{conversation.Id}/attachments/{attachment.Id}");
            Assert.Equal(HttpStatusCode.NotFound, deleteAttached.StatusCode);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    // The message, reasoning, run and tool lists stay whole without a window. History windows from the newest back to the
    // first run read every row exactly once, each within its item budget unless the rows of one run alone exceed it. A
    // client that ignores run sequences (reading each window from its run's start) also reads every row exactly once.
    [PostgreSqlFact]
    public async Task HistoryWindowsWalkBackThroughTheWholeList()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"history-windows-{Guid.NewGuid():N}", "History Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            Guid queuedRun;
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                // Seven runs with equal timestamps in pairs, so the cursor order needs its id tie-break; each run has a
                // user and an assistant message, a reasoning row and one to three tool rows. The second run's message
                // carries a file, a message without a run sits among the runs, and the oldest run is still queued.
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,completed_at)
                    SELECT md5(@conversation::text||n)::uuid,@owner,@conversation,CASE n WHEN 1 THEN 'queued' ELSE 'succeeded' END,
                        timestamp '2026-01-01'+(n/2)*interval '1 minute',
                        CASE n WHEN 1 THEN NULL ELSE timestamp '2026-01-01'+(n/2)*interval '1 minute' END
                    FROM generate_series(1,7) n;
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,md5(@conversation::text||n)::uuid,k,
                        CASE k WHEN 0 THEN 'user' ELSE 'assistant' END,'message '||n||'.'||k,
                        timestamp '2026-01-01'+(n/2)*interval '1 minute'
                    FROM generate_series(1,7) n, (VALUES (0),(4)) seq(k);
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                    VALUES (gen_random_uuid(),@owner,@conversation,'user','posted without a run',timestamp '2026-01-01'+interval '2 minutes');
                    INSERT INTO reasoning_messages(id,owner_user_id,conversation_id,run_id,run_sequence,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,md5(@conversation::text||n)::uuid,2,'thinking '||n,
                        timestamp '2026-01-01'+(n/2)*interval '1 minute'
                    FROM generate_series(1,7) n;
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,command,status,stdout,stderr,requested_at,started_at,completed_at,exit_code)
                    SELECT gen_random_uuid(),@owner,@agent,@conversation,md5(@conversation::text||n)::uuid,k,k,'call-'||n||'-'||k,
                        'true','succeeded','','',timestamp '2026-01-01',timestamp '2026-01-01',timestamp '2026-01-01',0
                    FROM generate_series(2,7) n, generate_series(1,3) k WHERE k <= 1 + n % 3;
                    INSERT INTO message_attachments(id,owner_user_id,agent_id,conversation_id,message_id,ordinal,original_file_name,
                        kind,media_type,byte_length,sha256,content,workspace_relative_path,attached_at)
                    SELECT gen_random_uuid(),@owner,@agent,@conversation,m.id,0,'note.txt','file','text/plain',2,
                        sha256('hi'::bytea),'hi'::bytea,'inbox/note.txt',clock_timestamp()
                    FROM messages m WHERE m.run_id=md5(@conversation::text||2)::uuid AND m.role='user';
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", conversation.AgentId);
                seed.Parameters.AddWithValue("conversation", conversation.Id);
                await seed.ExecuteNonQueryAsync();
                await using var queued = new NpgsqlCommand("SELECT md5(@conversation::text||1)::uuid", connection);
                queued.Parameters.AddWithValue("conversation", conversation.Id);
                queuedRun = (Guid)(await queued.ExecuteScalarAsync())!;
            }

            string Path(string list, params string?[] query) => HistoryPath(conversation.Id, list, query);
            async Task<JsonElement[]> Read(string list, params string?[] query) =>
                (await client.GetFromJsonAsync<JsonElement[]>(Path(list, query)))!;
            async Task<Guid?> WindowStart(int limit, Guid? before) => (await HistoryWindowStart(client, conversation.Id, limit, (before, null))).RunId;
            var lists = HistoryLists;
            var whole = new Dictionary<string, JsonElement[]>();
            foreach (var (list, extra) in lists) whole[list] = await Read(list, extra);
            Assert.Equal([15, 7, 7, 12], lists.Select(list => whole[list.Item1].Length));

            foreach (var limit in new[] { 1, 5, 9, FeatureEndpoints.MaxHistoryWindow })
                foreach (var sequences in new[] { true, false })
                {
                    var windows = await WalkHistoryWindows(client, conversation.Id, limit, sequences);
                    foreach (var window in windows)
                    {
                        // The newest window also lists the old queued run; it is counted with its own window below.
                        if (window.Before.RunId is null && window.From.RunId is not null)
                            Assert.Contains(window.Lists["runs"], run => run.GetProperty("id").GetGuid() == queuedRun);
                        // Messages without a run come with the window of their time, whatever its budget.
                        var rowRuns = window.Lists["messages"].Concat(window.Lists["tool-executions"])
                            .Select(RunOf).OfType<Guid>().Distinct().Count();
                        // A client that ignores run sequences reads whole runs: the windows still partition the history.
                        Assert.True(!sequences || window.Lists["messages"].Length + window.Lists["tool-executions"].Length <= limit
                            || rowRuns == 1, $"limit {limit}: a window of the rows of {rowRuns} runs holds more items than its budget");
                    }
                    foreach (var (list, _) in lists)
                        Assert.Equal(Rows(whole[list]), Rows(windows.SelectMany(window => list == "runs"
                            ? window.Lists[list].Where(run => window.Before.RunId is not null
                                || run.GetProperty("id").GetGuid() != queuedRun || window.From.RunId is null)
                            : window.Lists[list])));
                }
            // The first window of a generous budget is the whole history.
            Assert.Null(await WindowStart(FeatureEndpoints.MaxHistoryWindow, null));

            foreach (var limit in new[] { "limit=0", $"limit={FeatureEndpoints.MaxHistoryWindow + 1}", null })
                using (var invalid = await client.GetAsync(Path("history-window", limit)))
                    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            // A cursor that is not a run of this conversation (here a message) is not found, for the window and every list.
            var message = whole["messages"][0].GetProperty("id").GetGuid();
            using (var missing = await client.GetAsync(Path("history-window", "limit=3", $"beforeRunId={message}")))
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            foreach (var query in new[] { "limit=0", "limit=3&fromRunId=" + message, "fromRunSequence=3" })
                using (var invalid = await client.GetAsync(Path("history", query)))
                    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (var unknown = await client.GetAsync(HistoryPath(Guid.NewGuid(), "history", "limit=3")))
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            foreach (var (list, extra) in lists.Append(("history", null)))
                foreach (var cursor in new[] { "fromRunId", "beforeRunId" })
                    using (var missing = await client.GetAsync(Path(list, extra, $"{cursor}={message}")))
                        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static readonly (string, string?)[] HistoryLists =
        [("messages", null), ("reasoning-messages", "includeContent=false"), ("runs", null), ("tool-executions", "includeOutput=false")];

    private static string HistoryPath(Guid conversationId, string list, params string?[] query) =>
        $"/api/conversations/{conversationId}/{list}?{string.Join('&', query.OfType<string>())}";

    private static Guid? RunOf(JsonElement row) =>
        row.GetProperty("runId").ValueKind == JsonValueKind.Null ? null : row.GetProperty("runId").GetGuid();

    private static string[] Rows(IEnumerable<JsonElement> rows) => rows.Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray();

    private sealed record HistoryWindowRead((Guid? RunId, int? RunSequence) From, (Guid? RunId, int? RunSequence) Before,
        Dictionary<string, JsonElement[]> Lists);

    private static async Task<(Guid? RunId, int? RunSequence)> HistoryWindowStart(HttpClient client, Guid conversationId, int limit,
        (Guid? RunId, int? RunSequence) before)
    {
        var value = await client.GetFromJsonAsync<JsonElement>(HistoryPath(conversationId, "history-window", $"limit={limit}",
            before.RunId is { } id ? $"beforeRunId={id}" : null, before.RunSequence is { } sequence ? $"beforeRunSequence={sequence}" : null));
        var run = value.GetProperty("fromRunId");
        // A server without run sequences answers whole runs.
        return run.ValueKind == JsonValueKind.Null ? (null, null)
            : (run.GetGuid(), value.TryGetProperty("fromRunSequence", out var runSequence) && runSequence.ValueKind != JsonValueKind.Null
                ? runSequence.GetInt32() : null);
    }

    // Walks the history windows from the newest back to the first, reading each list for each window. Without sequences the
    // walk is an older client's: it reads every window from its run's start, and asks for the next older window before it.
    private static async Task<List<HistoryWindowRead>> WalkHistoryWindows(HttpClient client, Guid conversationId, int limit,
        bool sequences = true)
    {
        var windows = new List<HistoryWindowRead>();
        (Guid? RunId, int? RunSequence) before = (null, null);
        while (true)
        {
            var from = await HistoryWindowStart(client, conversationId, limit, before);
            if (!sequences) from = (from.RunId, null);
            string? Cursor(string name, Guid? run, int? sequence) => run is { } id
                ? $"{name}RunId={id}" + (sequence is { } at ? $"&{name}RunSequence={at}" : "") : null;
            var lists = new Dictionary<string, JsonElement[]>();
            foreach (var (list, extra) in HistoryLists)
                lists[list] = (await client.GetFromJsonAsync<JsonElement[]>(HistoryPath(conversationId, list, extra,
                    Cursor("from", from.RunId, from.RunSequence), Cursor("before", before.RunId, before.RunSequence))))!;
            // The one read the browser makes for a window answers the same rows as the start and the four lists apart.
            var budget = sequences ? $"limit={limit}" : Cursor("from", from.RunId, null);
            var window = await client.GetFromJsonAsync<JsonElement>(HistoryPath(conversationId, "history", budget,
                Cursor("before", before.RunId, before.RunSequence)));
            Assert.Equal(from.RunId, window.GetProperty("fromRunId").Deserialize<Guid?>());
            Assert.Equal(from.RunSequence, window.GetProperty("fromRunSequence").Deserialize<int?>());
            foreach (var (list, property) in new[] { ("messages", "messages"), ("reasoning-messages", "reasoningMessages"),
                ("runs", "runs"), ("tool-executions", "toolExecutions") })
                Assert.Equal(lists[list].Select(row => row.GetRawText()), window.GetProperty(property).EnumerateArray().Select(row => row.GetRawText()));
            windows.Add(new(from, before, lists));
            if (from.RunId is null) return windows;
            Assert.True(windows.Count <= 2000, "the walk back must end");
            before = from;
        }
    }

    // One run longer than a window (the subagent task with thousands of tool calls) is split into windows at provider turns:
    // the windows still partition every list, each holds at most its budget unless one turn alone exceeds it, a window inside
    // the run starts at the oldest turn from which it fits, and a rewind earlier in the run marks the rows of a later window.
    [PostgreSqlFact]
    public async Task HistoryWindowsSplitALongRunAtProviderTurns()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"history-long-run-{Guid.NewGuid():N}", "Long Run Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            const int turns = 120;
            // Every turn's rows, by sequence, and the turn of each (0 is the user message).
            var turnOf = new Dictionary<int, int> { [0] = 0 };
            var itemsOf = new Dictionary<int, int> { [0] = 1 };
            var shape = new List<(int Sequence, string Kind, int Turn)> { (0, "user", 0) };
            var next = 1;
            for (var turn = 1; turn <= turns; turn++)
            {
                // Four shapes in turn: reasoning, reply and two tool calls; a reply and one call; three calls alone; reasoning
                // and a reply without calls.
                string[] kinds = (turn % 4) switch
                {
                    1 => ["reasoning", "assistant", "tool", "tool"],
                    2 => ["assistant", "tool"],
                    3 => ["tool", "tool", "tool"],
                    _ => ["reasoning", "assistant"],
                };
                foreach (var kind in kinds)
                {
                    shape.Add((next, kind, turn));
                    turnOf[next++] = turn;
                    if (kind != "reasoning") itemsOf[turn] = itemsOf.GetValueOrDefault(turn) + 1;
                }
            }

            // Two conversations: the long run between two short runs and a message without a run posted during it, and the
            // long run alone, still running (a subagent's view of its own task).
            async Task<(Guid Conversation, Guid LongRun)> Seed(bool neighbours)
            {
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var longRun = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,completed_at)
                    SELECT CASE n WHEN 2 THEN @long ELSE gen_random_uuid() END,@owner,@conversation,
                        CASE WHEN n=2 AND NOT @neighbours THEN 'running' ELSE 'succeeded' END,
                        timestamp '2026-01-01'+n*interval '1 hour',
                        CASE WHEN n=2 AND NOT @neighbours THEN NULL ELSE timestamp '2026-01-01'+n*interval '1 hour' END
                    FROM generate_series(1,3) n WHERE @neighbours OR n=2;
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,run.id,k,CASE k WHEN 0 THEN 'user' ELSE 'assistant' END,
                        'message '||k,run.created_at+k*interval '1 second'
                    FROM runs run, generate_series(0,1) k WHERE run.conversation_id=@conversation AND run.id<>@long;
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,@long,item.sequence,item.kind,'long '||item.sequence,
                        timestamp '2026-01-01 02:00'+item.sequence*interval '1 second'
                    FROM unnest(@sequences,@kinds,@turns) item(sequence,kind,turn) WHERE item.kind IN ('user','assistant');
                    INSERT INTO reasoning_messages(id,owner_user_id,conversation_id,run_id,run_sequence,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,@long,item.sequence,'thinking '||item.sequence,
                        timestamp '2026-01-01 02:00'+item.sequence*interval '1 second'
                    FROM unnest(@sequences,@kinds,@turns) item(sequence,kind,turn) WHERE item.kind='reasoning';
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,stdout,stderr,
                        requested_at,started_at,completed_at,exit_code)
                    SELECT gen_random_uuid(),@owner,@agent,@conversation,@long,item.sequence,item.sequence,'call-'||item.sequence,
                        md5(@conversation::text||item.turn)::uuid,'exec','{}','true','succeeded','','',
                        timestamp '2026-01-01 02:00'+item.sequence*interval '1 second',
                        timestamp '2026-01-01 02:00'+item.sequence*interval '1 second',
                        timestamp '2026-01-01 02:00'+item.sequence*interval '1 second',0
                    FROM unnest(@sequences,@kinds,@turns) item(sequence,kind,turn) WHERE item.kind='tool';
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,'user','posted during the long run',timestamp '2026-01-01 02:30'
                    WHERE @neighbours;
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", conversation.AgentId);
                seed.Parameters.AddWithValue("conversation", conversation.Id);
                seed.Parameters.AddWithValue("long", longRun);
                seed.Parameters.AddWithValue("neighbours", neighbours);
                seed.Parameters.AddWithValue("sequences", shape.Select(item => item.Sequence).ToArray());
                seed.Parameters.AddWithValue("kinds", shape.Select(item => item.Kind).ToArray());
                seed.Parameters.AddWithValue("turns", shape.Select(item => item.Turn).ToArray());
                await seed.ExecuteNonQueryAsync();
                return (conversation.Id, longRun);
            }

            foreach (var neighbours in new[] { true, false })
            {
                var (conversationId, longRun) = await Seed(neighbours);
                var whole = new Dictionary<string, JsonElement[]>();
                foreach (var (list, extra) in HistoryLists)
                    whole[list] = (await client.GetFromJsonAsync<JsonElement[]>(HistoryPath(conversationId, list, extra)))!;
                var longItems = itemsOf.Values.Sum();
                Assert.Equal(longItems + (neighbours ? 5 : 0), whole["messages"].Length + whole["tool-executions"].Length);

                foreach (var limit in new[] { 1, 7, 50, 200, FeatureEndpoints.MaxHistoryWindow })
                {
                    var windows = await WalkHistoryWindows(client, conversationId, limit);
                    foreach (var (list, _) in HistoryLists)
                        Assert.Equal(Rows(whole[list]), Rows(windows.SelectMany(window => window.Lists[list])));
                    // A window never holds part of a turn: each turn's rows are all in one window.
                    var windowOfTurn = new Dictionary<int, int>();
                    for (var index = 0; index < windows.Count; index++)
                        foreach (var row in windows[index].Lists["messages"].Concat(windows[index].Lists["tool-executions"])
                            .Concat(windows[index].Lists["reasoning-messages"]).Where(row => RunOf(row) == longRun))
                            Assert.Equal(index, windowOfTurn.TryAdd(turnOf[row.GetProperty("runSequence").GetInt32()], index)
                                ? index : windowOfTurn[turnOf[row.GetProperty("runSequence").GetInt32()]]);
                    Assert.Equal(turns + 1, windowOfTurn.Count);
                    foreach (var window in windows)
                    {
                        var rows = window.Lists["messages"].Concat(window.Lists["tool-executions"]).ToArray();
                        var longTurns = rows.Concat(window.Lists["reasoning-messages"]).Where(row => RunOf(row) == longRun)
                            .Select(row => turnOf[row.GetProperty("runSequence").GetInt32()]).ToHashSet();
                        Assert.True(rows.Length <= limit || longTurns.Count == 1 && rows.All(row => RunOf(row) is null || RunOf(row) == longRun),
                            $"limit {limit}: a window of {rows.Length} items is over its budget");
                        // A window that starts inside the long run starts at the oldest turn from which it fits.
                        if (window.From.RunId == longRun && window.From.RunSequence is { } start)
                        {
                            var first = turnOf[start];
                            Assert.Equal(start, shape.First(item => item.Turn == first).Sequence);
                            if (rows.Length <= limit) Assert.True(rows.Length + itemsOf[first - 1] > limit,
                                $"limit {limit}: the window from turn {first} could also hold turn {first - 1}");
                        }
                    }
                    // The runs list of a window inside the long run lists it only in the window holding its end.
                    Assert.Single(windows, window => window.Lists["runs"].Any(run => run.GetProperty("id").GetGuid() == longRun));
                    if (limit < longItems && !neighbours)
                        Assert.NotNull(windows[0].From.RunSequence);
                }

                if (neighbours) continue;
                // A rewind earlier in the run than the held window starts (Edit and resend, or a checkpoint rewind) marks
                // the window's rows: reading the window again sees it.
                var newest = (await WalkHistoryWindows(client, conversationId, 200))[0];
                var from = newest.From.RunSequence!.Value;
                string[] cursor = [$"fromRunId={longRun}", $"fromRunSequence={from}"];
                foreach (var (list, extra) in HistoryLists)
                    Assert.DoesNotContain((await client.GetFromJsonAsync<JsonElement[]>(HistoryPath(conversationId, list, [extra, .. cursor])))!,
                        row => row.TryGetProperty("rewound", out _));
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var rewind = new NpgsqlCommand("UPDATE runs SET visible_through_sequence=@through WHERE id=@run", connection);
                    rewind.Parameters.AddWithValue("through", from / 2);
                    rewind.Parameters.AddWithValue("run", longRun);
                    Assert.Equal(1, await rewind.ExecuteNonQueryAsync());
                }
                var rewound = new Dictionary<string, JsonElement[]>();
                foreach (var (list, extra) in HistoryLists)
                    rewound[list] = (await client.GetFromJsonAsync<JsonElement[]>(HistoryPath(conversationId, list, [extra, .. cursor])))!;
                foreach (var list in new[] { "messages", "reasoning-messages", "tool-executions" })
                {
                    Assert.Equal(Rows(newest.Lists[list]).Length, rewound[list].Length);
                    Assert.All(rewound[list], row => Assert.True(row.GetProperty("rewound").GetBoolean()));
                }

                // A sequence needs its run, and is never negative; a cursor alone is still its run's start.
                foreach (var (list, extra) in HistoryLists.Append(("history-window", "limit=5")))
                    foreach (var query in new[] { "fromRunSequence=3", "beforeRunSequence=3", $"fromRunId={longRun}&fromRunSequence=-1",
                        $"beforeRunId={longRun}&beforeRunSequence=-1" })
                    {
                        if (list == "history-window" && query.StartsWith("from", StringComparison.Ordinal)) continue;
                        using var invalid = await client.GetAsync(HistoryPath(conversationId, list, extra, query));
                        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                    }
                Assert.Equal(whole["tool-executions"].Length, (await client.GetFromJsonAsync<JsonElement[]>(
                    HistoryPath(conversationId, "tool-executions", "includeOutput=false", $"fromRunId={longRun}")))!.Length);
                Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(
                    HistoryPath(conversationId, "tool-executions", "includeOutput=false", $"beforeRunId={longRun}")))!);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // Show Injections pages through a conversation's injections; the Harness-written spans inside user rows come with the
    // last page only, so a long record does not re-read them for every page.
    [PostgreSqlFact]
    public async Task ContextInjectionPagesCarryInputSpansOnTheLastPageOnly()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"injection-pages-{Guid.NewGuid():N}", "Injection Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                // A wake turn's user message is one span; 205 injections make two pages.
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,request_id,created_at,completed_at)
                    VALUES (@run,@owner,@conversation,'succeeded','wake:pages',clock_timestamp(),clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES (@message,@owner,@conversation,@run,0,'user','Wake up.');
                    INSERT INTO context_injections(owner_user_id,conversation_id,run_id,provider_request,kind,label,carrier,
                        anchor_kind,anchor_id,position,content,content_chars,content_sha256,dedupe_key)
                    SELECT @owner,@conversation,@run,1,'prefix','Notice '||n,'user_prefix','message',@message,'before',
                        'notice '||n,length('notice '||n),sha256(('notice '||n)::bytea),sha256(('key '||n)::bytea)
                    FROM generate_series(1,205) n;
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation.Id);
                seed.Parameters.AddWithValue("run", Guid.NewGuid());
                seed.Parameters.AddWithValue("message", Guid.NewGuid());
                await seed.ExecuteNonQueryAsync();
            }

            var first = await client.GetFromJsonAsync<JsonElement>($"/api/conversations/{conversation.Id}/context-injections");
            Assert.Equal(ContextInjectionStore.PageRows, first.GetProperty("injections").GetArrayLength());
            Assert.Equal(JsonValueKind.Number, first.GetProperty("nextSequence").ValueKind);
            Assert.Equal(0, first.GetProperty("inputSpans").GetArrayLength());
            var last = await client.GetFromJsonAsync<JsonElement>(
                $"/api/conversations/{conversation.Id}/context-injections?after={first.GetProperty("nextSequence").GetInt64()}");
            Assert.Equal(5, last.GetProperty("injections").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, last.GetProperty("nextSequence").ValueKind);
            var span = Assert.Single(last.GetProperty("inputSpans").EnumerateArray());
            Assert.Equal("wake_turn", span.GetProperty("origin").GetString());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // A page and its spans are read in one snapshot: injections committed after the page's rows were read cannot make
    // the spans' own last-page test disagree with the page, which would end the record with no spans.
    [PostgreSqlFact]
    public async Task ContextInjectionLastPageCarriesItsSpansWhenInjectionsCommitDuringTheRead()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"injection-snapshot-{Guid.NewGuid():N}", "Injection Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = Guid.NewGuid();
            var message = Guid.NewGuid();
            const string injections = """
                INSERT INTO context_injections(owner_user_id,conversation_id,run_id,provider_request,kind,label,carrier,
                    anchor_kind,anchor_id,position,content,content_chars,content_sha256,dedupe_key)
                SELECT @owner,@conversation,@run,1,'prefix','Notice '||n,'user_prefix','message',@message,'before',
                    'notice '||n,length('notice '||n),sha256(('notice '||n)::bytea),sha256(('key '||n)::bytea)
                FROM generate_series(@first,@last) n;
                """;
            void Bind(NpgsqlCommand command, int first, int last)
            {
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                command.Parameters.AddWithValue("run", run);
                command.Parameters.AddWithValue("message", message);
                command.Parameters.AddWithValue("first", first);
                command.Parameters.AddWithValue("last", last);
            }
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            // A wake turn's user message is one span; five injections are one page.
            await using (var seed = new NpgsqlCommand($"""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,request_id,created_at,completed_at)
                VALUES (@run,@owner,@conversation,'succeeded','wake:snapshot',clock_timestamp(),clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES (@message,@owner,@conversation,@run,0,'user','Wake up.');
                {injections}
                """, connection))
            {
                Bind(seed, 1, 5);
                await seed.ExecuteNonQueryAsync();
            }

            // Hold the read at its spans statement, the only one that reads input appends, after its rows were read.
            await using var writer = await connection.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand("LOCK TABLE conversation_input_appends IN ACCESS EXCLUSIVE MODE;", connection, writer))
                await hold.ExecuteNonQueryAsync();
            var read = client.GetFromJsonAsync<JsonElement>($"/api/conversations/{conversation.Id}/context-injections");
            await using (var waiting = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_locks WHERE relation='conversation_input_appends'::regclass AND NOT granted);
                """, connection, writer))
            {
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (!(bool)(await waiting.ExecuteScalarAsync())!)
                {
                    Assert.False(read.IsCompleted, "The read finished without reading input appends.");
                    Assert.True(DateTime.UtcNow < deadline, "The read never reached its spans statement.");
                    await Task.Delay(20);
                }
            }
            // More than a page commits while the read waits.
            await using (var more = new NpgsqlCommand(injections, connection, writer))
            {
                Bind(more, 6, 6 + ContextInjectionStore.PageRows);
                await more.ExecuteNonQueryAsync();
            }
            await writer.CommitAsync();

            var page = await read;
            Assert.Equal(5, page.GetProperty("injections").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextSequence").ValueKind);
            var span = Assert.Single(page.GetProperty("inputSpans").EnumerateArray());
            Assert.Equal("wake_turn", span.GetProperty("origin").GetString());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // Channel files wait in the same table: one not yet admitted, or detached by a channel edit, keeps its event. It is not
    // the web composer's to list, count against its turn, attach or delete.
    [PostgreSqlFact]
    public async Task StagedFileSurfacesLeaveChannelFilesAlone()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attachments-channel-{Guid.NewGuid():N}", "Attachment Owner"));
        var workspace = Path.Combine(Path.GetTempPath(), $"harness-attachments-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, workspace);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var channelIds = new List<Guid>();
            for (var index = 0; index < AttachmentLimits.MaxFilesPerTurn; index++)
                channelIds.Add((await UploadAttachment(client, conversation.Id, $"channel-{index}.txt", "text/plain",
                    "from a channel"u8.ToArray())).Id);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state)
                        VALUES(@account,@owner,'Staging','fixture','not_required');
                    INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,
                        native_conversation_id,native_user_id,native_message_id,content,status)
                        VALUES(@event,@owner,@account,'staging','message','group','room','user','message','Files','received');
                    UPDATE message_attachments SET source_channel_event_id=@event, native_source_attachment_id='native-'||id
                    WHERE id=ANY(@ids);
                    """, connection);
                command.Parameters.AddWithValue("account", Guid.NewGuid());
                command.Parameters.AddWithValue("event", Guid.NewGuid());
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("ids", channelIds.ToArray());
                await command.ExecuteNonQueryAsync();
            }

            // A full turn of channel files does not count against the composer's own.
            var web = await UploadAttachment(client, conversation.Id, "web.txt", "text/plain", "from the web"u8.ToArray());
            var listed = await client.GetFromJsonAsync<AttachmentResponse[]>($"/api/conversations/{conversation.Id}/attachments");
            Assert.Equal(web.Id, Assert.Single(listed!).Id);
            using (var delete = await client.DeleteAsync($"/api/conversations/{conversation.Id}/attachments/{channelIds[0]}"))
                Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
            using (var attach = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = "", requestId = "channel-file", attachmentIds = new[] { channelIds[0] } }))
                Assert.Equal(HttpStatusCode.Conflict, attach.StatusCode);
            using (var admitted = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = "", requestId = "web-file", attachmentIds = new[] { web.Id } }))
                Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    "SELECT count(*) FROM message_attachments WHERE id=ANY(@ids) AND message_id IS NULL", connection);
                command.Parameters.AddWithValue("ids", channelIds.ToArray());
                Assert.Equal((long)channelIds.Count, await command.ExecuteScalarAsync());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task StagingEnforcesTurnQuotaAndExplicitDeleteRemovesManagedCopy()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attachment-quota-{Guid.NewGuid():N}", "Attachment Quota"));
        var workspace = Path.Combine(Path.GetTempPath(), $"harness-quota-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new DatabaseApplicationFactory(
                connectionString, owner, workspace);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var staged = new List<AttachmentResponse>();
            for (var index = 0; index < AttachmentLimits.MaxFilesPerTurn; index++)
                staged.Add(await UploadAttachment(client, conversation.Id,
                    $"item-{index}.txt", "text/plain", [(byte)index]));

            using (var body = new MultipartFormDataContent())
            {
                body.Add(new ByteArrayContent("overflow"u8.ToArray()), "file", "overflow.txt");
                using var overflow = await client.PostAsync(
                    $"/api/conversations/{conversation.Id}/attachments", body);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overflow.StatusCode);
            }

            var removed = staged[0];
            var managedPath = Path.Combine(
                workspace, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), conversation.AgentId.ToString("D"),
                removed.WorkspacePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(managedPath));
            using var delete = await client.DeleteAsync(
                $"/api/conversations/{conversation.Id}/attachments/{removed.Id}");
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            Assert.False(File.Exists(managedPath));
            await UploadAttachment(client, conversation.Id,
                "replacement.txt", "text/plain", "replacement"u8.ToArray());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task CreateTurn_IsAtomicOwnershipSafeAndSerializesConcurrentSubmissions()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"turn-a-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"turn-b-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);

            using var invalid = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = " \n " });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var hidden = await otherClient.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = "hidden" });
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

            var submissions = new[] { "first", "second" }.Select(content =>
                client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content })).ToArray();
            var responses = await Task.WhenAll(submissions);
            try
            {
                Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Accepted);
                Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
                var accepted = responses.Single(response => response.StatusCode == HttpStatusCode.Accepted);
                var turn = await accepted.Content.ReadFromJsonAsync<TurnResponse>();
                Assert.NotNull(turn);
                Assert.Equal("user", turn.Message.Role);
                Assert.Equal(turn.Run.Id, turn.Message.RunId);
                Assert.Equal("queued", turn.Run.Status);
                Assert.Equal(conversation.Id, turn.Message.ConversationId);
                Assert.Equal(conversation.Id, turn.Run.ConversationId);
            }
            finally { foreach (var response in responses) response.Dispose(); }

            var messages = await client.GetFromJsonAsync<MessageResponse[]>($"/api/conversations/{conversation.Id}/messages");
            var runs = await client.GetFromJsonAsync<RunResponse[]>($"/api/conversations/{conversation.Id}/runs");
            Assert.Single(messages!);
            Assert.Single(runs!);

            using var conflict = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = "orphan" });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Single((await client.GetFromJsonAsync<MessageResponse[]>($"/api/conversations/{conversation.Id}/messages"))!);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task CreateTurn_RequestId_ReplaysActiveAndTerminalRunWithoutAdditionalWrites()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"turn-replay-{Guid.NewGuid():N}", "Replay User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            const string requestId = "queued-turn-stable-replay";

            var created = await CreateTurn(client, conversation.Id, "Replay this exactly", requestId);
            var activeReplay = await CreateTurn(client, conversation.Id, "Replay this exactly", requestId);
            Assert.Equal(created.Message with { Attachments = null },
                activeReplay.Message with { Attachments = null });
            Assert.Equal(created.Run, activeReplay.Run);

            await SetRunStatus(connectionString, created.Run.Id, "succeeded");
            var terminalReplay = await CreateTurn(client, conversation.Id, "Replay this exactly", requestId);
            Assert.Equal(created.Message with { Attachments = null },
                terminalReplay.Message with { Attachments = null });
            Assert.Equal(created.Run.Id, terminalReplay.Run.Id);
            Assert.Equal("succeeded", terminalReplay.Run.Status);

            var messages = await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages");
            var runs = await client.GetFromJsonAsync<RunResponse[]>(
                $"/api/conversations/{conversation.Id}/runs");
            Assert.Single(messages!);
            Assert.Single(runs!);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, user.Id); }
    }

    [PostgreSqlFact]
    public async Task CreateTurn_RequestId_ReplaysOriginalAfterCanonicalContentChanges()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"turn-original-{Guid.NewGuid():N}", "Original Request User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            const string content = "Continue the café task 😀";
            const string requestId = "original-content";
            var created = await CreateTurn(client, conversation.Id, content, requestId);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            foreach (var currentContent in new[] { content + "\nFollow-up steering", "Corrected canonical content" })
            {
                await using var update = new NpgsqlCommand(
                    "UPDATE messages SET content=@content WHERE id=@id", connection);
                update.Parameters.AddWithValue("content", currentContent);
                update.Parameters.AddWithValue("id", created.Message.Id);
                await update.ExecuteNonQueryAsync();
                var replay = await CreateTurn(client, conversation.Id, content, requestId);
                Assert.Equal(created.Run.Id, replay.Run.Id);
                Assert.Equal(created.Message.Id, replay.Message.Id);
                Assert.Equal(currentContent, replay.Message.Content);
                using var conflict = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/turns", new { content = currentContent, requestId });
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            }
            await SetRunStatus(connectionString, created.Run.Id, "succeeded");
            Assert.Equal(created.Run.Id, (await CreateTurn(client, conversation.Id, content, requestId)).Run.Id);
            // Pre-upgrade rows have no recoverable original fingerprint: retain the
            // old exact-current-content comparison rather than guessing a prefix.
            await using (var legacy = new NpgsqlCommand(
                "UPDATE runs SET request_content_sha256=NULL WHERE id=@id", connection))
            {
                legacy.Parameters.AddWithValue("id", created.Run.Id);
                await legacy.ExecuteNonQueryAsync();
            }
            using (var legacyMismatch = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns", new { content, requestId }))
                Assert.Equal(HttpStatusCode.Conflict, legacyMismatch.StatusCode);
            Assert.Equal(created.Run.Id, (await CreateTurn(client, conversation.Id,
                "Corrected canonical content", requestId)).Run.Id);
            Assert.Single((await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages"))!);
            Assert.Single((await client.GetFromJsonAsync<RunResponse[]>(
                $"/api/conversations/{conversation.Id}/runs"))!);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, user.Id); }
    }

    // Title search over every agent of the caller, for the rail's search box and the "Go to" palette; the list also
    // carries each conversation's newest turn time, which the rail orders by.
    [PostgreSqlFact]
    public async Task ConversationSearchFindsTitlesAcrossAgentsAndTheListCarriesLastActivity()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"conversation-search-{Guid.NewGuid():N}", "Search User"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"conversation-search-other-{Guid.NewGuid():N}", "Other User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var first = await PostgresTestSupport.CreateConversation(client);
            using var secondAgent = await client.PostAsJsonAsync("/api/agents", new { name = "Planner", systemPrompt = "Plan." });
            var planner = (await secondAgent.Content.ReadFromJsonAsync<AgentResponse>())!;
            async Task<ConversationResponse> Create(Guid agent, string title)
            {
                using var response = await client.PostAsJsonAsync($"/api/agents/{agent}/conversations", new { title });
                var created = (await response.Content.ReadFromJsonAsync<ConversationResponse>())!;
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal($"/api/conversations/{created.Id}", response.Headers.Location?.OriginalString);
                Assert.Equal(agent, created.AgentId);
                return created;
            }
            var trip = await Create(planner.Id, "Trip to Lisbon");
            var percent = await Create(planner.Id, "100% done_now");
            var run = await CreateTurn(client, trip.Id, "Plan it", "search-turn");
            await SetRunStatus(connectionString, run.Run.Id, "succeeded");
            await using (var factoryOther = new DatabaseApplicationFactory(connectionString, other))
            {
                using var otherClient = factoryOther.CreateClient();
                await PostgresTestSupport.CreateConversation(otherClient);
            }

            async Task<JsonElement> Search(string query)
            {
                using var response = await client.GetAsync("/api/conversations/search?q=" + Uri.EscapeDataString(query));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return document.RootElement.Clone();
            }
            // Case-insensitive, across both agents, the conversation with a turn first; never another account's.
            var found = await Search("CONVERSATION");
            Assert.Equal([first.Id], found.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            var lisbon = await Search("lisbon");
            var hit = Assert.Single(lisbon.EnumerateArray());
            Assert.Equal(trip.Id, hit.GetProperty("id").GetGuid());
            Assert.Equal("Planner", hit.GetProperty("agentName").GetString());
            Assert.Equal(JsonValueKind.String, hit.GetProperty("lastActivityAt").ValueKind);
            var all = await Search("o");
            Assert.Equal(trip.Id, all[0].GetProperty("id").GetGuid());
            Assert.Equal(3, all.GetArrayLength());
            // An agent's name finds its conversations too, after those whose own title matches, however recent.
            Assert.Equal([trip.Id, percent.Id], (await Search("planner")).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            var titled = await Create(first.AgentId, "Ask the planner");
            Assert.Equal([titled.Id, trip.Id, percent.Id], (await Search("PLANNER")).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            using (var removed = await client.DeleteAsync($"/api/conversations/{titled.Id}")) Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            // The text is literal: LIKE wildcards match themselves.
            Assert.Equal([percent.Id], (await Search("100%")).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            Assert.Equal([percent.Id], (await Search("e_n")).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            Assert.DoesNotContain((await Search("%")).EnumerateArray(), item => item.GetProperty("id").GetGuid() != percent.Id);
            Assert.Empty((await Search("\\")).EnumerateArray());
            // Several words: every one, in any order, in the title or the agent's name; at most eight are looked at.
            Assert.Equal([trip.Id], (await Search("lisbon TRIP")).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            Assert.Equal([percent.Id], (await Search("e_n planner 0%")).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            Assert.Empty((await Search("trip porto")).EnumerateArray());
            Assert.Equal([trip.Id], (await Search("t r i p l s b o nowhere")).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            using var empty = await client.GetAsync("/api/conversations/search?q=%20");
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            using var tooMany = await client.GetAsync("/api/conversations/search?q=a&limit=51");
            Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);

            // Message text: every word must occur, each as a prefix; newest first, with the conversation and a snippet;
            // never another account's messages.
            async Task<JsonElement> SearchMessages(string query)
            {
                using var response = await client.GetAsync("/api/conversations/message-search?q=" + Uri.EscapeDataString(query));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return document.RootElement.Clone();
            }
            var words = Assert.Single((await SearchMessages("pla it")).EnumerateArray());
            Assert.Equal(trip.Id, words.GetProperty("conversationId").GetGuid());
            Assert.Equal("Trip to Lisbon", words.GetProperty("title").GetString());
            Assert.Equal("Planner", words.GetProperty("agentName").GetString());
            Assert.Equal("user", words.GetProperty("role").GetString());
            Assert.Contains("Plan it", words.GetProperty("snippet").GetString(), StringComparison.Ordinal);
            Assert.Equal(run.Message.Id, words.GetProperty("messageId").GetGuid());
            // The hit names its run: the history position the page opens the conversation at.
            Assert.Equal(run.Run.Id, words.GetProperty("runId").GetGuid());
            Assert.Empty((await SearchMessages("plan nothing")).EnumerateArray());
            Assert.Empty((await SearchMessages("carefully")).EnumerateArray());
            // Punctuation and query syntax are separators, never operators.
            Assert.Empty((await SearchMessages("!!! & | :*")).EnumerateArray());
            Assert.Single((await SearchMessages("plan:* | 'it'")).EnumerateArray());
            // A file, path, version or address is one lexeme of the index: it is found as written.
            var named = await CreateTurn(client, trip.Id, "Update api.md, /srv/docs/index.html and web-server to 10.0.3 for ops@example.org", "search-names");
            await SetRunStatus(connectionString, named.Run.Id, "succeeded");
            foreach (var name in new[] { "api.md", "API.m", "/srv/docs", "10.0.3", "web-server", "ops@example.org", "update 10.0.3," })
                Assert.Equal(named.Message.Id, Assert.Single((await SearchMessages(name)).EnumerateArray()).GetProperty("messageId").GetGuid());
            foreach (var name in new[] { "api.txt", "10.0.4", "/srv/other" })
                Assert.Empty((await SearchMessages(name)).EnumerateArray());
            using var noText = await client.GetAsync("/api/conversations/message-search?q=");
            Assert.Equal(HttpStatusCode.BadRequest, noText.StatusCode);

            // The list says when each conversation was created and last active: its newest turn, else its
            // creation. Only a conversation from before schema 21 that has no turn has no time at all.
            var legacy = await Create(planner.Id, "Legacy done");
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var undate = new NpgsqlCommand("UPDATE conversations SET created_at=NULL WHERE id=@id", connection);
                undate.Parameters.AddWithValue("id", legacy.Id);
                Assert.Equal(1, await undate.ExecuteNonQueryAsync());
            }
            var listed = (await client.GetFromJsonAsync<ConversationPage<JsonElement>>($"/api/conversations?agentId={planner.Id}"))!.Conversations
                .ToDictionary(item => item.GetProperty("id").GetGuid());
            Assert.DoesNotContain(first.Id, listed.Keys);
            Assert.True(listed[trip.Id].GetProperty("lastActivityAt").GetDateTimeOffset() > listed[trip.Id].GetProperty("createdAt").GetDateTimeOffset());
            Assert.Equal(listed[percent.Id].GetProperty("createdAt").GetDateTimeOffset(), listed[percent.Id].GetProperty("lastActivityAt").GetDateTimeOffset());
            Assert.True(listed[percent.Id].GetProperty("createdAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-10));
            Assert.False(listed[legacy.Id].TryGetProperty("lastActivityAt", out _));
            Assert.False(listed[legacy.Id].TryGetProperty("createdAt", out _));
            // Search orders the same way: newest activity first, a dated conversation without a turn by its creation,
            // an undated one last.
            var done = await Search("done");
            Assert.Equal([percent.Id, legacy.Id], done.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            Assert.Equal(JsonValueKind.String, done[0].GetProperty("createdAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, done[1].GetProperty("lastActivityAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, done[1].GetProperty("createdAt").ValueKind);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, user.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task CreateTurn_RequestId_RejectsDifferentContentWithoutWrites()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"turn-mismatch-{Guid.NewGuid():N}", "Mismatch User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            const string requestId = "queued-turn-content-conflict";
            var original = await CreateTurn(client, conversation.Id, "Original content", requestId);
            await SetRunStatus(connectionString, original.Run.Id, "succeeded");

            using var conflict = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns",
                new { content = "Different content", requestId });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            // The refusal says what happened in the user's terms and carries a code for clients.
            using var conflictBody = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
            Assert.Equal("request_content_conflict", conflictBody.RootElement.GetProperty("code").GetString());
            Assert.StartsWith("An earlier attempt to send this message was already accepted with different text.",
                conflictBody.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            // A turn for a conversation that is gone (deleted from another tab) is refused with a reason, not a bare 404.
            using var gone = await client.PostAsJsonAsync($"/api/conversations/{Guid.NewGuid()}/turns", new { content = "Anyone there?" });
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
            using var goneBody = JsonDocument.Parse(await gone.Content.ReadAsStringAsync());
            Assert.Equal("conversation_not_found", goneBody.RootElement.GetProperty("code").GetString());
            Assert.StartsWith("This conversation no longer exists.", goneBody.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Single((await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages"))!);
            Assert.Single((await client.GetFromJsonAsync<RunResponse[]>(
                $"/api/conversations/{conversation.Id}/runs"))!);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, user.Id); }
    }

    [PostgreSqlFact]
    public async Task CreateTurn_RequestId_IsConversationScopedValidatedAndOptional()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"turn-scope-{Guid.NewGuid():N}", "Scope User"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"turn-scope-other-{Guid.NewGuid():N}", "Other User"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var firstConversation = await PostgresTestSupport.CreateConversation(client);
            var secondConversation = await PostgresTestSupport.CreateConversation(client);
            const string sharedRequestId = "same-id-different-conversations";

            var first = await CreateTurn(client, firstConversation.Id, "First conversation", sharedRequestId);
            var second = await CreateTurn(client, secondConversation.Id, "Second conversation", sharedRequestId);
            Assert.NotEqual(first.Run.Id, second.Run.Id);

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var duplicate = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, request_id, status)
                    VALUES (gen_random_uuid(), @owner_user_id, @conversation_id, @request_id, 'succeeded');
                    """, connection);
                duplicate.Parameters.AddWithValue("owner_user_id", owner.Id);
                duplicate.Parameters.AddWithValue("conversation_id", firstConversation.Id);
                duplicate.Parameters.AddWithValue("request_id", sharedRequestId);
                var exception = await Assert.ThrowsAsync<PostgresException>(
                    () => duplicate.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.UniqueViolation, exception.SqlState);
                Assert.Equal("runs_conversation_request_id_idx", exception.ConstraintName);
            }

            using var hidden = await otherClient.PostAsJsonAsync(
                $"/api/conversations/{firstConversation.Id}/turns",
                new { content = "First conversation", requestId = sharedRequestId });
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

            foreach (var invalidRequestId in new[] { "", " ", " leading", "trailing ", new string('x', 201) })
            {
                using var invalid = await client.PostAsJsonAsync(
                    $"/api/conversations/{Guid.NewGuid()}/turns",
                    new { content = "Invalid ID", requestId = invalidRequestId });
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            }

            var boundedConversation = await PostgresTestSupport.CreateConversation(client);
            var bounded = await CreateTurn(
                client, boundedConversation.Id, "Maximum request ID", new string('x', 200));
            Assert.Equal("Maximum request ID", bounded.Message.Content);

            var omittedConversation = await PostgresTestSupport.CreateConversation(client);
            var omitted = await CreateTurn(client, omittedConversation.Id, "Legacy caller");
            Assert.Equal("Legacy caller", omitted.Message.Content);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task CreateTurn_ConcurrentMatchingRequestId_ReplaysOneAtomicInsert()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"turn-race-replay-{Guid.NewGuid():N}", "Race Replay User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            const string requestId = "concurrent-stable-id";

            var requests = Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns",
                new { content = "One atomic payload", requestId })).ToArray();
            var responses = await Task.WhenAll(requests);
            try
            {
                Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
                var turns = await Task.WhenAll(responses.Select(response =>
                    response.Content.ReadFromJsonAsync<TurnResponse>()));
                Assert.All(turns, turn => Assert.NotNull(turn));
                Assert.Single(turns.Select(turn => turn!.Message.Id).Distinct());
                Assert.Single(turns.Select(turn => turn!.Run.Id).Distinct());
            }
            finally { foreach (var response in responses) response.Dispose(); }

            Assert.Single((await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages"))!);
            Assert.Single((await client.GetFromJsonAsync<RunResponse[]>(
                $"/api/conversations/{conversation.Id}/runs"))!);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, user.Id); }
    }

    [PostgreSqlFact]
    public async Task RemovedConversationUsageEndpoint_IsNotExposed()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"usage-removed-{Guid.NewGuid():N}", "Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);

            using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/usage");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ListMessages_ReturnsRunIdForRunLinkedAssistantMessage()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"message-run-{Guid.NewGuid():N}", "Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var runId = Guid.NewGuid();

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (@run_id, @owner_user_id, @conversation_id, 'succeeded');
                    INSERT INTO messages (
                        id, owner_user_id, conversation_id, run_id, run_sequence, role, content, completion_tokens)
                    VALUES (
                        gen_random_uuid(), @owner_user_id, @conversation_id, @run_id, 1, 'assistant', 'Run result', 215);
                    """, connection);
                command.Parameters.AddWithValue("run_id", runId);
                command.Parameters.AddWithValue("owner_user_id", owner.Id);
                command.Parameters.AddWithValue("conversation_id", conversation.Id);
                await command.ExecuteNonQueryAsync();
            }

            var messages = await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages");

            var message = Assert.Single(messages!);
            Assert.Equal("assistant", message.Role);
            Assert.Equal("Run result", message.Content);
            Assert.Equal(runId, message.RunId);
            Assert.Equal(1, message.RunSequence);
            Assert.Equal(215, message.CompletionTokens);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ListReasoningMessages_IsOwnershipSafeAndPreservesRunSequenceOrder()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"reasoning-owner-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"reasoning-other-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var runId = Guid.NewGuid();

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (@run_id, @owner_user_id, @conversation_id, 'succeeded');
                    INSERT INTO reasoning_messages (
                        id, owner_user_id, conversation_id, run_id, run_sequence, content, created_at)
                    VALUES
                        (gen_random_uuid(), @owner_user_id, @conversation_id, @run_id, 3, 'later', '2026-01-01 00:00:03+00'),
                        (gen_random_uuid(), @owner_user_id, @conversation_id, @run_id, 1, 'earlier', '2026-01-01 00:00:01+00');
                    """, connection);
                command.Parameters.AddWithValue("run_id", runId);
                command.Parameters.AddWithValue("owner_user_id", owner.Id);
                command.Parameters.AddWithValue("conversation_id", conversation.Id);
                await command.ExecuteNonQueryAsync();
            }

            var messages = await client.GetFromJsonAsync<ReasoningMessageResponse[]>(
                $"/api/conversations/{conversation.Id}/reasoning-messages");
            Assert.Equal(["earlier", "later"], messages!.Select(message => message.Content));
            Assert.Equal([1, 3], messages!.Select(message => message.RunSequence));
            Assert.All(messages!, message => Assert.Equal(runId, message.RunId));

            using var hidden = await otherClient.GetAsync(
                $"/api/conversations/{conversation.Id}/reasoning-messages");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var missing = await client.GetAsync(
                $"/api/conversations/{Guid.NewGuid()}/reasoning-messages");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task ListReasoningMessages_MetadataModeOmitsContentAndReportsUtf8Bytes()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"reasoning-meta-owner-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"reasoning-meta-other-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            // ASCII, two-, three- and four-byte UTF-8 sequences: UTF-16 length differs from octets.
            const string multiByte = "e\u0301 caf\u00e9 \u2192 \U0001F600";
            var (earlier, later) = (Guid.NewGuid(), Guid.NewGuid());
            await InsertReasoning(connectionString, owner.Id, conversation.Id,
                (later, 3, multiByte, "2026-01-01 00:00:03+00"), (earlier, 1, "earlier", "2026-01-01 00:00:01+00"));

            using var metadataResponse = await client.GetAsync(
                $"/api/conversations/{conversation.Id}/reasoning-messages?includeContent=false");
            Assert.Equal(HttpStatusCode.OK, metadataResponse.StatusCode);
            using var metadata = JsonDocument.Parse(await metadataResponse.Content.ReadAsStringAsync());
            var rows = metadata.RootElement.EnumerateArray().ToArray();
            Assert.Equal([earlier, later], rows.Select(row => row.GetProperty("id").GetGuid()));
            Assert.Equal([1, 3], rows.Select(row => row.GetProperty("runSequence").GetInt32()));
            Assert.Equal([7, System.Text.Encoding.UTF8.GetByteCount(multiByte)],
                rows.Select(row => row.GetProperty("contentBytes").GetInt32()));
            Assert.Equal(18, rows[1].GetProperty("contentBytes").GetInt32()); // 12 UTF-16 code units
            Assert.All(rows, row =>
            {
                Assert.False(row.TryGetProperty("content", out _));
                Assert.Equal(conversation.Id, row.GetProperty("conversationId").GetGuid());
                Assert.Equal(
                    ["id", "conversationId", "runId", "runSequence", "contentBytes", "createdAt"],
                    row.EnumerateObject().Select(property => property.Name));
            });

            // The default stays the deployed contract: full rows with content.
            foreach (var query in new[] { "", "?includeContent=true" })
            {
                var full = await client.GetFromJsonAsync<ReasoningMessageResponse[]>(
                    $"/api/conversations/{conversation.Id}/reasoning-messages{query}");
                Assert.Equal(["earlier", multiByte], full!.Select(message => message.Content));
                Assert.Equal([earlier, later], full!.Select(message => message.Id));
            }

            foreach (var invalid in new[] { "yes", "", "TRUE", "1", "true&includeContent=false" })
            {
                using var rejected = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/reasoning-messages?includeContent={invalid}");
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
                Assert.Equal("includeContent must be true or false.", error.RootElement.GetProperty("error").GetString());
            }

            using var hidden = await otherClient.GetAsync(
                $"/api/conversations/{conversation.Id}/reasoning-messages?includeContent=false");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var missing = await client.GetAsync(
                $"/api/conversations/{Guid.NewGuid()}/reasoning-messages?includeContent=false");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task ReasoningContent_ReturnsOnlyOwnedRowsOfTheConversationWithinBounds()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"reasoning-content-owner-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"reasoning-content-other-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var sibling = await PostgresTestSupport.CreateConversation(client);
            var foreign = await PostgresTestSupport.CreateConversation(otherClient);
            var (first, second, siblingRow, foreignRow) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await InsertReasoning(connectionString, owner.Id, conversation.Id,
                (second, 2, "second \u2192 thought", "2026-01-01 00:00:02+00"), (first, 1, "first thought", "2026-01-01 00:00:01+00"));
            await InsertReasoning(connectionString, owner.Id, sibling.Id, (siblingRow, 1, "sibling thought", "2026-01-01 00:00:01+00"));
            await InsertReasoning(connectionString, other.Id, foreign.Id, (foreignRow, 1, "foreign thought", "2026-01-01 00:00:01+00"));
            var path = $"/api/conversations/{conversation.Id}/reasoning-messages/content";

            async Task<(Guid Id, string Content)[]> Read(HttpClient reader, string query)
            {
                using var response = await reader.GetAsync(path + query);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.Private);
                Assert.True(response.Headers.CacheControl?.NoStore);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return body.RootElement.EnumerateArray().Select(row =>
                {
                    Assert.Equal(["id", "content"], row.EnumerateObject().Select(property => property.Name));
                    return (row.GetProperty("id").GetGuid(), row.GetProperty("content").GetString()!);
                }).ToArray();
            }

            // Ordered by (created_at, id); duplicates collapse; uppercase hex is the same UUID.
            Assert.Equal([(first, "first thought"), (second, "second \u2192 thought")],
                await Read(client, $"?ids={second},{first},{second.ToString().ToUpperInvariant()}"));
            // Rows of another conversation (same owner), another owner, or no row at all are absent.
            Assert.Equal([(first, "first thought")],
                await Read(client, $"?ids={siblingRow},{foreignRow},{Guid.NewGuid()},{first}"));
            Assert.Empty(await Read(client, $"?ids={siblingRow}"));
            // Exactly 32 distinct IDs (and more entries that collapse to 32) are accepted.
            var filler = Enumerable.Range(0, 31).Select(_ => Guid.NewGuid()).ToArray();
            Assert.Equal([(first, "first thought")], await Read(client, $"?ids={string.Join(',', filler.Append(first))}"));
            Assert.Equal([(first, "first thought")],
                await Read(client, $"?ids={string.Join(',', filler.Append(first).Append(first).Append(filler[0]))}"));

            var invalid = new[]
            {
                "", "?ids=", $"?ids={first},", $"?ids=,{first}", $"?ids={first},,{second}", "?ids=not-a-uuid",
                $"?ids={first:N}", $"?ids={first:B}", $"?ids=%20{first}", $"?ids={first}%20",
                $"?ids={string.Join(',', filler.Append(first).Append(second))}",
            };
            foreach (var query in invalid)
            {
                using var rejected = await client.GetAsync(path + query);
                Assert.True(HttpStatusCode.BadRequest == rejected.StatusCode, $"{query}: {rejected.StatusCode}");
                using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
                Assert.Equal("ids must list 1 to 32 reasoning message UUIDs separated by commas.",
                    error.RootElement.GetProperty("error").GetString());
            }

            using var hidden = await otherClient.GetAsync($"{path}?ids={first}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var missing = await client.GetAsync(
                $"/api/conversations/{Guid.NewGuid()}/reasoning-messages/content?ids={first}");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task ListToolExecutions_OutputlessModeOmitsOnlyOlderSucceededOutput()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"tool-output-owner-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"tool-output-other-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            const string multiByte = "e\u0301 caf\u00e9 \u2192 \U0001F600";
            var tools = await InsertToolRows(connectionString, owner.Id, conversation,
                new ToolRow("old-succeeded", "succeeded", multiByte, "warn \u2192", 600),
                new ToolRow("old-empty", "succeeded", "", "", 600),
                new ToolRow("recent-succeeded", "succeeded", "recent out", "", 5),
                new ToolRow("old-failed", "failed", "failed out", "failed err", 600),
                new ToolRow("old-malformed", "malformed_arguments", "", "bad arguments", 600),
                new ToolRow("running", "running", "partial", "", null));
            var path = $"/api/conversations/{conversation.Id}/tool-executions";

            using var listed = JsonDocument.Parse(await client.GetStringAsync(path + "?includeOutput=false"));
            var rows = listed.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("providerCallId").GetString()!);
            Assert.Equal(tools.Length, rows.Count);
            foreach (var name in new[] { "old-succeeded", "old-empty" })
            {
                Assert.False(rows[name].TryGetProperty("stdout", out _), name);
                Assert.False(rows[name].TryGetProperty("stderr", out _), name);
            }
            Assert.Equal(18, rows["old-succeeded"].GetProperty("stdoutBytes").GetInt32()); // 12 UTF-16 code units
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("warn \u2192"), rows["old-succeeded"].GetProperty("stderrBytes").GetInt32());
            Assert.Equal(0, rows["old-empty"].GetProperty("stdoutBytes").GetInt32());
            Assert.Equal(0, rows["old-empty"].GetProperty("stderrBytes").GetInt32());
            // Every other status, and succeeded rows inside the inline window, keep output inline.
            foreach (var row in tools.Where(row => row.Name is not ("old-succeeded" or "old-empty")))
            {
                Assert.Equal(row.Stdout, rows[row.Name].GetProperty("stdout").GetString());
                Assert.Equal(row.Stderr, rows[row.Name].GetProperty("stderr").GetString());
                Assert.False(rows[row.Name].TryGetProperty("stdoutBytes", out _), row.Name);
            }

            // The default stays the deployed contract: every row with its output, no sizes.
            foreach (var query in new[] { "", "?includeOutput=true" })
            {
                using var full = JsonDocument.Parse(await client.GetStringAsync(path + query));
                Assert.All(full.RootElement.EnumerateArray(), row =>
                {
                    var expected = tools.Single(tool => tool.Name == row.GetProperty("providerCallId").GetString());
                    Assert.Equal(expected.Stdout, row.GetProperty("stdout").GetString());
                    Assert.Equal(expected.Stderr, row.GetProperty("stderr").GetString());
                    Assert.False(row.TryGetProperty("stdoutBytes", out _));
                    Assert.False(row.TryGetProperty("stderrBytes", out _));
                });
            }

            foreach (var invalid in new[] { "no", "", "False", "true&includeOutput=false" })
            {
                using var rejected = await client.GetAsync($"{path}?includeOutput={invalid}");
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
                Assert.Equal("includeOutput must be true or false.", error.RootElement.GetProperty("error").GetString());
            }
            using var hidden = await otherClient.GetAsync(path + "?includeOutput=false");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task ToolOutput_ReturnsOnlyOwnedRowsOfTheConversationWithinBounds()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"tool-read-owner-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"tool-read-other-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var sibling = await PostgresTestSupport.CreateConversation(client);
            var foreign = await PostgresTestSupport.CreateConversation(otherClient);
            var own = await InsertToolRows(connectionString, owner.Id, conversation,
                new ToolRow("first", "succeeded", "first \u2192 out", "first err", 600),
                new ToolRow("second", "failed", "second out", "", 300));
            var siblingRow = (await InsertToolRows(connectionString, owner.Id, sibling, new ToolRow("sibling", "succeeded", "x", "", 600)))[0];
            var foreignRow = (await InsertToolRows(connectionString, other.Id, foreign, new ToolRow("foreign", "succeeded", "y", "", 600)))[0];
            var path = $"/api/conversations/{conversation.Id}/tool-executions/output";

            async Task<(Guid Id, string Stdout, string Stderr)[]> Read(string query)
            {
                using var response = await client.GetAsync(path + query);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.Private);
                Assert.True(response.Headers.CacheControl?.NoStore);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return body.RootElement.EnumerateArray().Select(row =>
                {
                    Assert.Equal(["id", "stdout", "stderr"], row.EnumerateObject().Select(property => property.Name));
                    return (row.GetProperty("id").GetGuid(), row.GetProperty("stdout").GetString()!, row.GetProperty("stderr").GetString()!);
                }).ToArray();
            }

            Assert.Equal([(own[0].Id, own[0].Stdout, own[0].Stderr), (own[1].Id, own[1].Stdout, own[1].Stderr)],
                await Read($"?ids={own[1].Id},{own[0].Id},{own[1].Id}"));
            Assert.Equal([(own[0].Id, own[0].Stdout, own[0].Stderr)],
                await Read($"?ids={siblingRow.Id},{foreignRow.Id},{Guid.NewGuid()},{own[0].Id}"));
            var filler = Enumerable.Range(0, 31).Select(_ => Guid.NewGuid()).ToArray();
            Assert.Single(await Read($"?ids={string.Join(',', filler.Append(own[0].Id))}"));
            foreach (var query in new[] { "", "?ids=", $"?ids={own[0].Id},", "?ids=not-a-uuid", $"?ids={own[0].Id:N}",
                         $"?ids={string.Join(',', filler.Append(own[0].Id).Append(own[1].Id))}" })
            {
                using var rejected = await client.GetAsync(path + query);
                Assert.True(HttpStatusCode.BadRequest == rejected.StatusCode, $"{query}: {rejected.StatusCode}");
                using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
                Assert.Equal("ids must list 1 to 32 tool execution UUIDs separated by commas.",
                    error.RootElement.GetProperty("error").GetString());
            }
            using var hidden = await otherClient.GetAsync($"{path}?ids={own[0].Id}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var missing = await client.GetAsync($"/api/conversations/{Guid.NewGuid()}/tool-executions/output?ids={own[0].Id}");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    internal sealed record ToolRow(string Name, string Status, string Stdout, string Stderr, int? CompletedSecondsAgo)
    {
        internal Guid Id { get; init; }
    }

    /// <summary>One run holding the rows, named by provider call ID; terminal rows completed the given seconds ago.</summary>
    internal static async Task<ToolRow[]> InsertToolRows(
        string connectionString, Guid ownerId, ConversationResponse conversation, params ToolRow[] rows)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var runId = Guid.NewGuid();
        await using (var run = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run_id, @owner_user_id, @conversation_id, 'succeeded');
            """, connection))
        {
            run.Parameters.AddWithValue("run_id", runId);
            run.Parameters.AddWithValue("owner_user_id", ownerId);
            run.Parameters.AddWithValue("conversation_id", conversation.Id);
            await run.ExecuteNonQueryAsync();
        }
        var inserted = new List<ToolRow>();
        foreach (var (row, index) in rows.Select((row, index) => (row, index)))
        {
            var id = Guid.NewGuid();
            await using var command = new NpgsqlCommand("""
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                    command, status, stdout, stderr, error, exit_code, requested_at, started_at, completed_at)
                VALUES (@id, @owner_user_id, @agent_id, @conversation_id, @run_id, @sequence, @sequence, @name,
                    CASE WHEN @status = 'malformed_arguments' THEN NULL ELSE 'true' END, @status, @stdout, @stderr,
                    CASE WHEN @status IN ('malformed_arguments', 'execution_failed') THEN 'fixture error' END,
                    CASE @status WHEN 'succeeded' THEN 0 WHEN 'failed' THEN 1 END,
                    clock_timestamp() - make_interval(secs => COALESCE(@ago, 0) + 60),
                    clock_timestamp() - make_interval(secs => COALESCE(@ago, 0) + 60),
                    CASE WHEN @ago IS NULL THEN NULL ELSE clock_timestamp() - make_interval(secs => @ago) END);
                """, connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("owner_user_id", ownerId);
            command.Parameters.AddWithValue("agent_id", conversation.AgentId);
            command.Parameters.AddWithValue("conversation_id", conversation.Id);
            command.Parameters.AddWithValue("run_id", runId);
            command.Parameters.AddWithValue("sequence", index + 1);
            command.Parameters.AddWithValue("name", row.Name);
            command.Parameters.AddWithValue("status", row.Status);
            command.Parameters.AddWithValue("stdout", row.Stdout);
            command.Parameters.AddWithValue("stderr", row.Stderr);
            command.Parameters.Add("ago", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)row.CompletedSecondsAgo ?? DBNull.Value;
            await command.ExecuteNonQueryAsync();
            inserted.Add(row with { Id = id });
        }
        return [.. inserted];
    }

    private static async Task InsertReasoning(
        string connectionString, Guid ownerId, Guid conversationId,
        params (Guid Id, int RunSequence, string Content, string CreatedAt)[] rows)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var runId = Guid.NewGuid();
        await using (var run = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run_id, @owner_user_id, @conversation_id, 'succeeded');
            """, connection))
        {
            run.Parameters.AddWithValue("run_id", runId);
            run.Parameters.AddWithValue("owner_user_id", ownerId);
            run.Parameters.AddWithValue("conversation_id", conversationId);
            await run.ExecuteNonQueryAsync();
        }
        foreach (var row in rows)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO reasoning_messages (
                    id, owner_user_id, conversation_id, run_id, run_sequence, content, created_at)
                VALUES (@id, @owner_user_id, @conversation_id, @run_id, @run_sequence, @content, @created_at::timestamptz);
                """, connection);
            command.Parameters.AddWithValue("id", row.Id);
            command.Parameters.AddWithValue("owner_user_id", ownerId);
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("run_id", runId);
            command.Parameters.AddWithValue("run_sequence", row.RunSequence);
            command.Parameters.AddWithValue("content", row.Content);
            command.Parameters.AddWithValue("created_at", row.CreatedAt);
            await command.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task CreateAndList_ValidatesParentsAndPreservesMessageOrder()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var identityKey = $"features-{Guid.NewGuid():N}";
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, identityKey, "Feature User"));

        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();

            Assert.Empty((await client.GetFromJsonAsync<AgentResponse[]>("/api/agents"))!);

            using var invalidAgent = await client.PostAsJsonAsync("/api/agents", new { name = "  ", systemPrompt = "Prompt" });
            Assert.Equal(HttpStatusCode.BadRequest, invalidAgent.StatusCode);

            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new
            {
                name = "  Researcher  ",
                systemPrompt = "Be exact."
            });
            Assert.Equal(HttpStatusCode.Created, agentResponse.StatusCode);
            var agent = await agentResponse.Content.ReadFromJsonAsync<AgentResponse>();
            Assert.NotNull(agent);
            Assert.Equal(user.Id, agent.OwnerUserId);
            Assert.Equal("Researcher", agent.Name);
            Assert.Equal("Be exact.", agent.SystemPrompt);

            using var invalidUpdate = await client.PutAsJsonAsync(
                $"/api/agents/{agent.Id}", new { name = "  ", systemPrompt = "Prompt" });
            Assert.Equal(HttpStatusCode.BadRequest, invalidUpdate.StatusCode);
            Assert.Equal(await invalidAgent.Content.ReadAsStringAsync(), await invalidUpdate.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(
                $"/api/agents/{agent.Id}", new { name = new string('a', 101), systemPrompt = "" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(
                $"/api/agents/{agent.Id}", new { name = "Valid", systemPrompt = (string?)null })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(
                $"/api/agents/{agent.Id}", new { name = "Valid", systemPrompt = new string('p', 49_153) })).StatusCode);
            await AssertNotFound(client.PutAsJsonAsync(
                $"/api/agents/{Guid.NewGuid()}", new { name = "Missing", systemPrompt = "" }));

            foreach (var prompt in new[] { new string('p', 49_152), string.Concat(Enumerable.Repeat("😀", 12_288)) })
            {
                using var created = await client.PostAsJsonAsync(
                    "/api/agents", new { name = "Boundary", systemPrompt = prompt });
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var boundaryAgent = (await created.Content.ReadFromJsonAsync<AgentResponse>())!;
                Assert.Equal(prompt, boundaryAgent.SystemPrompt);
                using var deleted = await client.DeleteAsync($"/api/agents/{boundaryAgent.Id}");
                Assert.True(deleted.IsSuccessStatusCode);
                using var accepted = await client.PutAsJsonAsync(
                    $"/api/agents/{agent.Id}", new { name = "Valid", systemPrompt = prompt });
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
                Assert.Equal(prompt, (await accepted.Content.ReadFromJsonAsync<AgentResponse>())!.SystemPrompt);
                using var rejected = await client.PutAsJsonAsync(
                    $"/api/agents/{agent.Id}", new { name = "Valid", systemPrompt = prompt + "a" });
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                using var rejectedCreate = await client.PostAsJsonAsync(
                    "/api/agents", new { name = "Valid", systemPrompt = prompt + "a" });
                Assert.Equal(HttpStatusCode.BadRequest, rejectedCreate.StatusCode);
            }

            using var updateResponse = await client.PutAsJsonAsync(
                $"/api/agents/{agent.Id}", new { name = "  Analyst  ", systemPrompt = "" });
            Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
            agent = await updateResponse.Content.ReadFromJsonAsync<AgentResponse>();
            Assert.NotNull(agent);
            Assert.Equal(user.Id, agent.OwnerUserId);
            Assert.Equal("Analyst", agent.Name);
            Assert.Equal("", agent.SystemPrompt);

            var agents = await client.GetFromJsonAsync<AgentResponse[]>("/api/agents");
            Assert.Collection(agents!, item => Assert.Equal(agent, item));

            using var missingAgentCreate = await client.PostAsJsonAsync(
                $"/api/agents/{Guid.NewGuid()}/conversations",
                new { title = "Missing" });
            Assert.Equal(HttpStatusCode.NotFound, missingAgentCreate.StatusCode);

            using var invalidConversation = await client.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/conversations",
                new { title = "" });
            Assert.Equal(HttpStatusCode.BadRequest, invalidConversation.StatusCode);

            using var conversationResponse = await client.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/conversations",
                new { title = "  First conversation  " });
            Assert.Equal(HttpStatusCode.Created, conversationResponse.StatusCode);
            var conversation = await conversationResponse.Content.ReadFromJsonAsync<ConversationResponse>();
            Assert.NotNull(conversation);
            Assert.Equal(user.Id, conversation.OwnerUserId);
            Assert.Equal(agent.Id, conversation.AgentId);
            Assert.Equal("First conversation", conversation.Title);

            using var invalidConversationUpdate = await client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}", new { title = "  " });
            Assert.Equal(HttpStatusCode.BadRequest, invalidConversationUpdate.StatusCode);
            Assert.Equal(
                await invalidConversation.Content.ReadAsStringAsync(),
                await invalidConversationUpdate.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}", new { title = new string('t', 201) })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}", new { title = (string?)null })).StatusCode);
            await AssertNotFound(client.PutAsJsonAsync(
                $"/api/conversations/{Guid.NewGuid()}", new { title = "Missing" }));

            var conversations = await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>("/api/conversations");
            Assert.Collection(conversations!.Conversations, item => Assert.Equal(conversation, item));

            using var invalidMessage = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/messages",
                new { content = " \n " });
            Assert.Equal(HttpStatusCode.BadRequest, invalidMessage.StatusCode);
            using var missingMessageList = await client.GetAsync($"/api/conversations/{Guid.NewGuid()}/messages");
            Assert.Equal(HttpStatusCode.NotFound, missingMessageList.StatusCode);
            using var missingMessageCreate = await client.PostAsJsonAsync(
                $"/api/conversations/{Guid.NewGuid()}/messages",
                new { content = "Hello" });
            Assert.Equal(HttpStatusCode.NotFound, missingMessageCreate.StatusCode);

            var first = await PostMessage(client, conversation.Id, "First message");
            var second = await PostMessage(client, conversation.Id, "Second message");
            Assert.Equal("user", first.Role);
            Assert.Equal("user", second.Role);
            Assert.Null(first.RunId);
            Assert.Null(second.RunId);
            Assert.True(first.CreatedAt <= second.CreatedAt);

            var messages = await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages");
            Assert.Collection(
                messages!,
                message => Assert.Equal("First message", message.Content),
                message => Assert.Equal("Second message", message.Content));
            Assert.All(messages!, message => Assert.Equal(conversation.Id, message.ConversationId));

            using var renameResponse = await client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}",
                new { title = "  Renamed conversation  ", ownerUserId = Guid.NewGuid(), agentId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.OK, renameResponse.StatusCode);
            var renamed = await renameResponse.Content.ReadFromJsonAsync<ConversationResponse>();
            Assert.NotNull(renamed);
            Assert.Equal(conversation.Id, renamed.Id);
            Assert.Equal(user.Id, renamed.OwnerUserId);
            Assert.Equal(agent.Id, renamed.AgentId);
            Assert.Equal("Renamed conversation", renamed.Title);

            conversations = await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>("/api/conversations");
            Assert.Collection(conversations!.Conversations, item => Assert.Equal(renamed, item));
            var persistedMessages = await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages");
            Assert.Equal(
                messages!.Select(message => message with { Attachments = null }),
                persistedMessages!.Select(message => message with { Attachments = null }));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DeleteAgent_IsOwnershipSafeRejectsActiveRunsAndCascadesAllHistory()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"agent-delete-a-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"agent-delete-b-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient(); using var otherClient = otherFactory.CreateClient();
            using var agentResult = await client.PostAsJsonAsync("/api/agents", new { name = "Disposable", systemPrompt = "Prompt" });
            var agent = (await agentResult.Content.ReadFromJsonAsync<AgentResponse>())!;
            var conversations = new List<ConversationResponse>();
            foreach (var title in new[] { "One", "Two" })
            {
                using var result = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/conversations", new { title });
                var conversation = (await result.Content.ReadFromJsonAsync<ConversationResponse>())!;
                conversations.Add(conversation); await PostMessage(client, conversation.Id, $"history-{title}");
            }
            var activeRun = (await CreateTurn(client, conversations[0].Id, "active work")).Run;
            using var hidden = await otherClient.DeleteAsync($"/api/agents/{agent.Id}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            var hiddenError = (await hidden.Content.ReadFromJsonAsync<ErrorResponse>())?.Error;
            Assert.Equal("This agent no longer exists or is not yours. It may have been deleted elsewhere: reload to see what is there now.", hiddenError);
            using var absent = await otherClient.DeleteAsync($"/api/agents/{Guid.NewGuid()}");
            Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
            Assert.Equal(hiddenError, (await absent.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
            using var conflict = await client.DeleteAsync($"/api/agents/{agent.Id}");
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("Cannot delete an agent while a conversation has an active run or queued, running, or process-unsettled background exec job.", (await conflict.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
            Assert.Equal(2, (await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>($"/api/conversations?agentId={agent.Id}"))!.Conversations.Length);
            await SetRunStatus(connectionString, activeRun.Id, "succeeded");
            await InsertToolExecutions(connectionString, owner.Id, conversations[0], activeRun.Id);
            var terminalRun = (await CreateTurn(client, conversations[1].Id, "terminal work")).Run;
            await SetRunStatus(connectionString, terminalRun.Id, "failed");
            using var deleted = await client.DeleteAsync($"/api/agents/{agent.Id}");
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode); Assert.Empty(await deleted.Content.ReadAsStringAsync());
            await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT (SELECT count(*) FROM agents WHERE id=@id), (SELECT count(*) FROM conversations WHERE agent_id=@id), (SELECT count(*) FROM messages WHERE conversation_id=ANY(@conversations)), (SELECT count(*) FROM runs WHERE conversation_id=ANY(@conversations)), (SELECT count(*) FROM tool_executions WHERE agent_id=@id)", connection);
            command.Parameters.AddWithValue("id", agent.Id); command.Parameters.AddWithValue("conversations", conversations.Select(item => item.Id).ToArray());
            await using var reader = await command.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync());
            for (var index = 0; index < 5; index++) Assert.Equal(0L, reader.GetInt64(index));
            Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/agents/{agent.Id}")).StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task DeleteConversation_IsOwnershipSafeRejectsActiveRunsAndCascadesHistory()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"delete-a-{Guid.NewGuid():N}", "Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"delete-b-{Guid.NewGuid():N}", "Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await PostMessage(client, conversation.Id, "history");
            var run = (await CreateTurn(client, conversation.Id, "active work")).Run;

            using var hidden = await otherClient.DeleteAsync($"/api/conversations/{conversation.Id}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await hidden.Content.ReadFromJsonAsync<ErrorResponse>())?.Error));
            var messages = (await client.GetFromJsonAsync<MessageResponse[]>(
                $"/api/conversations/{conversation.Id}/messages"))!;
            Assert.Collection(
                messages,
                message => Assert.Equal("history", message.Content),
                message => Assert.Equal("active work", message.Content));

            using var conflict = await client.DeleteAsync($"/api/conversations/{conversation.Id}");
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("Cannot delete a conversation while it has an active run or queued, running, or process-unsettled background exec job.",
                (await conflict.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
            await SetRunStatus(connectionString, run.Id, "succeeded");
            await InsertToolExecutions(connectionString, owner.Id, conversation, run.Id);

            using var deleted = await client.DeleteAsync($"/api/conversations/{conversation.Id}");
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Empty(await deleted.Content.ReadAsStringAsync());
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT (SELECT count(*) FROM conversations WHERE id=@id), (SELECT count(*) FROM messages WHERE conversation_id=@id), (SELECT count(*) FROM runs WHERE conversation_id=@id), (SELECT count(*) FROM tool_executions WHERE conversation_id=@id)", connection);
            command.Parameters.AddWithValue("id", conversation.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(0L, reader.GetInt64(0)); Assert.Equal(0L, reader.GetInt64(1));
            Assert.Equal(0L, reader.GetInt64(2)); Assert.Equal(0L, reader.GetInt64(3));
            using var missing = await client.DeleteAsync($"/api/conversations/{conversation.Id}");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task DeleteConversationAndAgentRejectActiveOrUnsettledExecJobsButAllowSettledTerminalJobs()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"delete-exec-{Guid.NewGuid():N}", "Owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = (await CreateTurn(client, conversation.Id, "background owner")).Run;
            await SetRunStatus(connectionString, run.Id, "succeeded");
            var toolId = await InsertExecToolExecution(
                connectionString, owner.Id, conversation, run.Id, 1);
            var jobId = await InsertExecJob(
                connectionString, owner.Id, conversation, run.Id, toolId, "queued");

            using (var conversationConflict = await client.DeleteAsync($"/api/conversations/{conversation.Id}"))
            {
                Assert.Equal(HttpStatusCode.Conflict, conversationConflict.StatusCode);
                Assert.Contains("background exec job",
                    (await conversationConflict.Content.ReadFromJsonAsync<ErrorResponse>())?.Error,
                    StringComparison.Ordinal);
            }

            await SetExecJobStatus(connectionString, jobId, "running");
            using (var agentConflict = await client.DeleteAsync($"/api/agents/{conversation.AgentId}"))
            {
                Assert.Equal(HttpStatusCode.Conflict, agentConflict.StatusCode);
                Assert.Contains("background exec job",
                    (await agentConflict.Content.ReadFromJsonAsync<ErrorResponse>())?.Error,
                    StringComparison.Ordinal);
            }

            await SetExecJobStatus(connectionString, jobId, "cancelled");
            using (var conversationConflict = await client.DeleteAsync($"/api/conversations/{conversation.Id}"))
                Assert.Equal(HttpStatusCode.Conflict, conversationConflict.StatusCode);
            using (var agentConflict = await client.DeleteAsync($"/api/agents/{conversation.AgentId}"))
                Assert.Equal(HttpStatusCode.Conflict, agentConflict.StatusCode);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE id=@id", connection);
                command.Parameters.AddWithValue("id", jobId);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
            using var deleted = await client.DeleteAsync($"/api/agents/{conversation.AgentId}");
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ExecJobDetailsExposeRelativePathsAndReadOnlyTheOwningAgentWorkspace()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"exec-details-{Guid.NewGuid():N}", "Owner"));
        var root = Path.Combine(Path.GetTempPath(), "harness-exec-endpoint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, root);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = (await CreateTurn(client, conversation.Id, "background owner")).Run;
            await SetRunStatus(connectionString, run.Id, "succeeded");
            var toolId = await InsertExecToolExecution(connectionString, owner.Id, conversation, run.Id, 1);
            var jobId = await InsertExecJob(
                connectionString, owner.Id, conversation, run.Id, toolId, "succeeded");
            var relativePath = ExecJobStore.JobOutputPath(conversation.Id, jobId, "stdout.log");
            await SetExecJobOutput(connectionString, jobId, relativePath);

            var ownerRoot = Path.Combine(root, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"));
            var owningPath = Path.Combine(ownerRoot, conversation.AgentId.ToString("D"), relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(owningPath)!);
            await File.WriteAllTextAsync(owningPath, "owning-agent-output");
            var decoyPath = Path.Combine(ownerRoot, Guid.NewGuid().ToString("N"), relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(decoyPath)!);
            await File.WriteAllTextAsync(decoyPath, "wrong-agent-output");

            var detail = await client.GetFromJsonAsync<ExecJobResponse>(
                $"/api/conversations/{conversation.Id}/exec-jobs/{jobId}");
            Assert.NotNull(detail);
            Assert.Equal(relativePath, detail.StdoutPath);
            Assert.Equal("owning-agent-output", detail.StdoutTail);
            Assert.DoesNotContain(root, detail.StdoutPath, StringComparison.Ordinal);

            await SetExecJobOutput(connectionString, jobId, Path.GetFullPath(owningPath));
            detail = await client.GetFromJsonAsync<ExecJobResponse>(
                $"/api/conversations/{conversation.Id}/exec-jobs/{jobId}");
            Assert.NotNull(detail);
            Assert.Null(detail.StdoutPath);
            Assert.Equal("", detail.StdoutTail);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [PostgreSqlFact]
    public async Task CancelExecJobRetainsOnlyRunningRaceTombstonesAndHasOneTerminalWinner()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"cancel-exec-{Guid.NewGuid():N}", "Owner"));
        var root = Path.Combine(Path.GetTempPath(), "harness-exec-cancel-tests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, root);
            using var client = factory.CreateClient();
            var coordinator = factory.Services.GetRequiredService<ExecJobCancellationCoordinator>();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = (await CreateTurn(client, conversation.Id, "background owner")).Run;
            await SetRunStatus(connectionString, run.Id, "succeeded");

            for (var sequence = 1; sequence <= 3; sequence++)
            {
                var queuedToolId = await InsertExecToolExecution(
                    connectionString, owner.Id, conversation, run.Id, sequence);
                var queuedJobId = await InsertExecJob(
                    connectionString, owner.Id, conversation, run.Id, queuedToolId, "queued");
                var queuedUrl = $"/api/conversations/{conversation.Id}/exec-jobs/{queuedJobId}/cancel";

                using (var cancelled = await client.PostAsync(queuedUrl, null))
                    Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
                using (var repeated = await client.PostAsync(queuedUrl, null))
                    Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
                using (var registration = coordinator.Register(queuedJobId, CancellationToken.None))
                    Assert.False(registration.IsCancellationRequested);
                coordinator.Complete(queuedJobId);
            }

            var runningToolId = await InsertExecToolExecution(
                connectionString, owner.Id, conversation, run.Id, 4);
            var runningJobId = await InsertExecJob(
                connectionString, owner.Id, conversation, run.Id, runningToolId, "running");
            var runningUrl = $"/api/conversations/{conversation.Id}/exec-jobs/{runningJobId}/cancel";

            using (var cancelled = await client.PostAsync(runningUrl, null))
                Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
            using (var repeated = await client.PostAsync(runningUrl, null))
                Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
            using (var delayedRegistration = coordinator.Register(runningJobId, CancellationToken.None))
                Assert.True(delayedRegistration.IsCancellationRequested);
            coordinator.Complete(runningJobId);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [PostgreSqlFact]
    public async Task EveryOperationHidesAnotherUsersResources()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var firstUser = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"owner-a-{Guid.NewGuid():N}", "Owner A"));
        var secondUser = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"owner-b-{Guid.NewGuid():N}", "Owner B"));

        try
        {
            await using var firstFactory = new DatabaseApplicationFactory(connectionString, firstUser);
            await using var secondFactory = new DatabaseApplicationFactory(connectionString, secondUser);
            using var firstClient = firstFactory.CreateClient();
            using var secondClient = secondFactory.CreateClient();

            using var agentResult = await firstClient.PostAsJsonAsync("/api/agents", new
            {
                name = "Private agent",
                systemPrompt = "Private prompt",
                ownerUserId = secondUser.Id
            });
            var agent = await agentResult.Content.ReadFromJsonAsync<AgentResponse>();
            Assert.Equal(firstUser.Id, agent!.OwnerUserId);

            using var conversationResult = await firstClient.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/conversations",
                new { title = "Private conversation", ownerUserId = secondUser.Id });
            var conversation = await conversationResult.Content.ReadFromJsonAsync<ConversationResponse>();
            await PostMessage(firstClient, conversation!.Id, "Private message");

            Assert.Empty((await secondClient.GetFromJsonAsync<AgentResponse[]>("/api/agents"))!);
            await AssertNotFound(secondClient.PutAsJsonAsync(
                $"/api/agents/{agent.Id}", new { name = "Intrusion", systemPrompt = "Intrusion" }));
            Assert.Equal("Private agent", (await firstClient.GetFromJsonAsync<AgentResponse[]>("/api/agents"))!.Single().Name);
            foreach (var foreign in new[] { "", $"?agentId={agent.Id}", $"?ids={conversation.Id}" })
                Assert.Empty((await secondClient.GetFromJsonAsync<ConversationPage<ConversationResponse>>("/api/conversations" + foreign))!.Conversations);
            await AssertNotFound(secondClient.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/conversations", new { title = "Intrusion" }));
            await AssertNotFound(secondClient.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}", new { title = "Intrusion" }));
            Assert.Equal("Private conversation", (await firstClient.GetFromJsonAsync<ConversationPage<ConversationResponse>>(
                "/api/conversations"))!.Conversations.Single().Title);
            await AssertNotFound(secondClient.GetAsync($"/api/conversations/{conversation.Id}/messages"));
            await AssertNotFound(secondClient.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/messages", new { content = "Intrusion" }));
            await AssertNotFound(secondClient.GetAsync($"/api/conversations/{conversation.Id}/runs"));
            await AssertNotFound(secondClient.GetAsync($"/api/conversations/{conversation.Id}/tool-executions"));
            await AssertNotFound(secondClient.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns", new { content = "Intrusion" }));

            var run = (await CreateTurn(firstClient, conversation.Id, "Private work")).Run;
            await AssertNotFound(secondClient.GetAsync($"/api/runs/{run.Id}/tool-executions"));
            await AssertNotFound(secondClient.PostAsync($"/api/runs/{run.Id}/cancel", null));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, firstUser.Id, secondUser.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CancelRun_CancelsQueuedExactlyOnceAndReleasesConversation()
    {
        // ClaimAsync takes any queued run in the database. In its own schema it cannot take another test's run, which
        // failed this test, left that run for a restart recovery, and left a due wake that failed others.
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"harness_cancel_run_{Guid.NewGuid():N}";
        await using var administrative = new NpgsqlConnection(administrativeConnectionString);
        await administrative.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", administrative))
            await create.ExecuteNonQueryAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        { SearchPath = $"{schema},public", Pooling = false }.ConnectionString;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"cancel-{Guid.NewGuid():N}", "Cancel User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = (await CreateTurn(client, conversation.Id, "First turn")).Run;

            using var cancel = await client.PostAsync($"/api/runs/{run.Id}/cancel", null);
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            var cancelled = (await cancel.Content.ReadFromJsonAsync<RunResponse>())!;
            Assert.Equal("cancelled", cancelled.Status);
            Assert.Null(cancelled.StartedAt);
            Assert.NotNull(cancelled.CompletedAt);
            Assert.Null(cancelled.Error);
            Assert.Null(await RunWorker.ClaimAsync(connectionString));

            using var again = await client.PostAsync($"/api/runs/{run.Id}/cancel", null);
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            var replacement = await CreateTurn(client, conversation.Id, "Replacement turn");
            Assert.Equal("queued", replacement.Run.Status);
            await AssertNotFound(client.PostAsync($"/api/runs/{Guid.NewGuid()}/cancel", null));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", administrative);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task CancelRun_TerminatesRunningAndNotYetStartedToolsTruthfully()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"cancel-tools-{Guid.NewGuid():N}", "Cancel Tools User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = (await CreateTurn(client, conversation.Id, "Cancel tool batch")).Run;
            await RunWorker.ClaimAsync(connectionString);

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO tool_executions (
                        id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                        provider_call_id, command, status, requested_at, started_at)
                    VALUES
                        (@running, @owner, @agent, @conversation, @run, 1, 1,
                         'running_call', 'sleep 30', 'running', clock_timestamp(), clock_timestamp()),
                        (@pending, @owner, @agent, @conversation, @run, 2, 2,
                         'pending_call', 'true', 'pending', clock_timestamp(), NULL);
                    """, connection);
                command.Parameters.AddWithValue("running", Guid.NewGuid());
                command.Parameters.AddWithValue("pending", Guid.NewGuid());
                command.Parameters.AddWithValue("owner", user.Id);
                command.Parameters.AddWithValue("agent", conversation.AgentId);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                command.Parameters.AddWithValue("run", run.Id);
                await command.ExecuteNonQueryAsync();
            }

            using var cancel = await client.PostAsync($"/api/runs/{run.Id}/cancel", null);
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            var cancelled = (await cancel.Content.ReadFromJsonAsync<RunResponse>())!;
            Assert.Equal("cancelled", cancelled.Status);

            await using var verifyConnection = new NpgsqlConnection(connectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("""
                SELECT status, started_at, error, completed_at >= requested_at
                FROM tool_executions
                WHERE run_id = @run
                ORDER BY sequence;
                """, verifyConnection);
            verify.Parameters.AddWithValue("run", run.Id);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("execution_failed", reader.GetString(0));
            Assert.False(reader.IsDBNull(1));
            Assert.Equal("Run was cancelled while this tool was executing.", reader.GetString(2));
            Assert.True(reader.GetBoolean(3));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("execution_failed", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.Equal("Run was cancelled before this tool began.", reader.GetString(2));
            Assert.True(reader.GetBoolean(3));
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ToolExecutions_AreOrderedVisibleToOwnerAndHiddenForMissingRun()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"tools-{Guid.NewGuid():N}", "Tool User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = (await CreateTurn(client, conversation.Id, "Run tools")).Run;
            await InsertToolExecutions(connectionString, user.Id, conversation, run.Id);

            var rows = await client.GetFromJsonAsync<ToolExecutionResponse[]>(
                $"/api/runs/{run.Id}/tool-executions");
            var executions = Assert.IsType<ToolExecutionResponse[]>(rows);
            Assert.Collection(executions,
                first =>
                {
                    Assert.NotNull(first.ProviderTurnId);
                    Assert.Equal(1, first.Sequence);
                    Assert.Equal("exec", first.ProviderToolName);
                    Assert.Equal("printf hello", first.Command);
                    Assert.Equal("succeeded", first.Status);
                    Assert.Equal("hello", first.Stdout);
                    Assert.Equal(0, first.ExitCode);
                },
                second =>
                {
                    Assert.Equal(executions[0].ProviderTurnId, second.ProviderTurnId);
                    Assert.Equal(2, second.Sequence);
                    Assert.Equal("file_read", second.ProviderToolName);
                    Assert.Equal("failed", second.Status);
                    Assert.Equal(7, second.ExitCode);
                });
            await AssertNotFound(client.GetAsync($"/api/runs/{Guid.NewGuid()}/tool-executions"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ToolExecutions_ProjectAskUserQuestionWithoutRawProviderArguments()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(
                connectionString, $"ask-user-api-{Guid.NewGuid():N}", "Ask User API"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = (await CreateTurn(client, conversation.Id, "Ask me")).Run;
            await SetRunStatus(connectionString, run.Id, "succeeded");
            var executionId = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO tool_executions (
                        id, owner_user_id, agent_id, conversation_id, run_id,
                        sequence, run_sequence, provider_call_id, provider_turn_id,
                        provider_tool_name, provider_arguments_json, command,
                        status, stdout, stderr, exit_code, requested_at, completed_at)
                    VALUES (
                        @id, @owner, @agent, @conversation, @run,
                        1, 1, 'ask-call', @provider_turn, 'ask_user',
                        '{"prompt":"Where should this deploy?","choices":[{"label":"Staging","description":"Verify first."},{"label":"Production"}],"allow_custom_response":true}',
                        'ask_user', 'succeeded', '', '', 0,
                        transaction_timestamp(), transaction_timestamp());
                    """, connection);
                command.Parameters.AddWithValue("id", executionId);
                command.Parameters.AddWithValue("owner", user.Id);
                command.Parameters.AddWithValue("agent", conversation.AgentId);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                command.Parameters.AddWithValue("run", run.Id);
                command.Parameters.AddWithValue("provider_turn", Guid.NewGuid());
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            var response = await client.GetAsync($"/api/runs/{run.Id}/tool-executions");
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("providerArgumentsJson", json, StringComparison.Ordinal);
            var execution = Assert.Single(
                (await response.Content.ReadFromJsonAsync<ToolExecutionResponse[]>())!);
            var question = Assert.Single(execution.Questions!);
            Assert.Equal(executionId.ToString("N"), question.Id);
            Assert.Equal("Where should this deploy?", question.Prompt);
            Assert.Equal(["Staging", "Production"], question.Choices.Select(choice => choice.Label));
            Assert.True(question.AllowCustomResponse);

            var conversationExecutions = await client.GetFromJsonAsync<ToolExecutionResponse[]>(
                $"/api/conversations/{conversation.Id}/tool-executions");
            var conversationQuestion = Assert.Single(Assert.Single(conversationExecutions!).Questions!);
            Assert.Equal(question.Id, conversationQuestion.Id);
            Assert.Equal(question.Prompt, conversationQuestion.Prompt);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ConversationToolExecutions_KeepPriorRunsVisibleInTranscriptOrder()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"conversation-tools-{Guid.NewGuid():N}", "Tool User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var olderRun = (await CreateTurn(client, conversation.Id, "Older run")).Run;
            await SetRunStatus(connectionString, olderRun.Id, "succeeded");
            await InsertToolExecutions(connectionString, user.Id, conversation, olderRun.Id);
            var laterRun = (await CreateTurn(client, conversation.Id, "Later run")).Run;
            await InsertToolExecutions(connectionString, user.Id, conversation, laterRun.Id);

            var rows = await client.GetFromJsonAsync<ToolExecutionResponse[]>(
                $"/api/conversations/{conversation.Id}/tool-executions");

            Assert.Equal(4, rows!.Length);
            Assert.Equal([olderRun.Id, olderRun.Id, laterRun.Id, laterRun.Id], rows.Select(row => row.RunId));
            Assert.Equal([1, 2, 1, 2], rows.Select(row => row.RunSequence));
            await AssertNotFound(client.GetAsync($"/api/conversations/{Guid.NewGuid()}/tool-executions"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Runs_ListGetAndRejectDuplicateActiveTurns_WithoutManualCreation()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"runs-{Guid.NewGuid():N}", "Run User"));

        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);

            using var missingList = await client.GetAsync($"/api/conversations/{Guid.NewGuid()}/runs");
            Assert.Equal(HttpStatusCode.NotFound, missingList.StatusCode);

            using var manualCreate = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/runs", new { });
            Assert.Equal(HttpStatusCode.MethodNotAllowed, manualCreate.StatusCode);

            var created = (await CreateTurn(client, conversation.Id, "Start work")).Run;
            Assert.Equal(user.Id, created.OwnerUserId);
            Assert.Equal(conversation.Id, created.ConversationId);
            Assert.Equal("queued", created.Status);
            Assert.Null(created.StartedAt);
            Assert.Null(created.CompletedAt);
            Assert.Null(created.Error);

            using var duplicate = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns", new { content = "Duplicate work" });
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

            var listed = await client.GetFromJsonAsync<RunResponse[]>(
                $"/api/conversations/{conversation.Id}/runs");
            Assert.Collection(listed!, run => Assert.Equal(created, run));
            Assert.Equal(created, await client.GetFromJsonAsync<RunResponse>($"/api/runs/{created.Id}"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Messages_RejectQueuedAndRunningRuns_AndAcceptAfterTerminalRun()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"message-run-{Guid.NewGuid():N}", "Message Run User"));

        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);

            var run = (await CreateTurn(client, conversation.Id, "Initial work")).Run;

            await AssertActiveRunMessageConflict(client, conversation.Id, "Rejected while queued");

            await SetRunStatus(connectionString, run.Id, "running");
            await AssertActiveRunMessageConflict(client, conversation.Id, "Rejected while running");

            await SetRunStatus(connectionString, run.Id, "succeeded");
            var accepted = await PostMessage(client, conversation.Id, "Accepted after terminal run");
            Assert.Equal("Accepted after terminal run", accepted.Content);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ConcurrentMessageAndTurn_AreSerializedWithoutAcceptingMessageAfterTurnWins()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var applicationName = $"harness-race-{Guid.NewGuid():N}";
        var endpointConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            ApplicationName = applicationName,
            MaxPoolSize = 10
        }.ConnectionString;
        var user = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(endpointConnectionString, $"race-{Guid.NewGuid():N}", "Race User"));

        try
        {
            await using var factory = new DatabaseApplicationFactory(endpointConnectionString, user);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);

            await using var blockerConnection = new NpgsqlConnection(administrativeConnectionString);
            await blockerConnection.OpenAsync();
            await using var blockerTransaction = await blockerConnection.BeginTransactionAsync();
            await using (var blocker = new NpgsqlCommand(
                "SELECT 1 FROM conversations WHERE id = @conversation_id FOR UPDATE",
                blockerConnection,
                blockerTransaction))
            {
                blocker.Parameters.AddWithValue("conversation_id", conversation.Id);
                await blocker.ExecuteScalarAsync();
            }

            var turnRequest = client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns", new { content = "Racing turn" });
            await WaitForLockWaiters(administrativeConnectionString, applicationName, 1);

            var messageRequest = client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/messages", new { content = "Racing message" });
            await WaitForLockWaiters(administrativeConnectionString, applicationName, 2);

            await blockerTransaction.CommitAsync();

            using var turnResponse = await turnRequest.WaitAsync(TimeSpan.FromSeconds(10));
            using var messageResponse = await messageRequest.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.Accepted, turnResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, messageResponse.StatusCode);

            await using var verifyConnection = new NpgsqlConnection(administrativeConnectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE content = 'Racing turn'),
                       count(*) FILTER (WHERE content = 'Racing message')
                FROM messages
                WHERE conversation_id = @conversation_id;

                SELECT count(*)
                FROM runs
                WHERE conversation_id = @conversation_id
                  AND status IN ('queued', 'running');
                """, verifyConnection);
            verify.Parameters.AddWithValue("conversation_id", conversation.Id);
            await using var reader = await verify.ExecuteReaderAsync();
            await reader.ReadAsync();
            Assert.Equal(1, reader.GetInt64(0));
            Assert.Equal(0, reader.GetInt64(1));
            await reader.NextResultAsync();
            await reader.ReadAsync();
            Assert.Equal(1, reader.GetInt64(0));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await PostgresTestSupport.DeleteUsers(administrativeConnectionString, user.Id);
        }
    }

    private static async Task<MessageResponse> PostMessage(HttpClient client, Guid conversationId, string content)
    {
        using var response = await client.PostAsJsonAsync(
            $"/api/conversations/{conversationId}/messages", new { content });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
    }

    private static async Task<TurnResponse> CreateTurn(
        HttpClient client,
        Guid conversationId,
        string content,
        string? requestId = null)
    {
        using var response = await client.PostAsJsonAsync(
            $"/api/conversations/{conversationId}/turns", new { content, requestId });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TurnResponse>())!;
    }

    private static async Task AssertActiveRunMessageConflict(
        HttpClient client,
        Guid conversationId,
        string content)
    {
        using var response = await client.PostAsJsonAsync(
            $"/api/conversations/{conversationId}/messages", new { content });
        var body = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            "Cannot post a message while this conversation has a queued or running run.",
            body?.Error);
    }

    private static async Task SetRunStatus(string connectionString, Guid runId, string status)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE runs
            SET status = @status,
                started_at = CASE WHEN @status = 'running' THEN clock_timestamp() ELSE started_at END,
                completed_at = CASE WHEN @status IN ('succeeded', 'failed') THEN clock_timestamp() ELSE NULL END
            WHERE id = @run_id;
            """, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("status", status);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task InsertToolExecutions(
        string connectionString,
        Guid ownerId,
        ConversationResponse conversation,
        Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json,
                command, status, stdout, stderr, exit_code, completed_at)
            VALUES
                (@first, @owner, @agent, @conversation, @run, 1, 1,
                 'call_a', @provider_turn, 'exec', '{}',
                 'printf hello', 'succeeded', 'hello', '', 0,
                 clock_timestamp() + interval '1 millisecond'),
                (@second, @owner, @agent, @conversation, @run, 2, 2,
                 'call_b', @provider_turn, 'file_read', '{}',
                 'exit 7', 'failed', '', '', 7,
                 clock_timestamp() + interval '1 millisecond');
            """, connection);
        command.Parameters.AddWithValue("first", Guid.NewGuid());
        command.Parameters.AddWithValue("second", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", conversation.AgentId);
        command.Parameters.AddWithValue("conversation", conversation.Id);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("provider_turn", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> InsertExecToolExecution(
        string connectionString, Guid ownerId, ConversationResponse conversation,
        Guid runId, int sequence)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            WITH lifecycle_time AS (SELECT clock_timestamp() AS value)
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                provider_call_id, command, status, stdout, stderr, exit_code, requested_at, completed_at)
            SELECT @id, @owner, @agent, @conversation, @run, @sequence, @sequence,
                   @call, 'sleep 30', 'succeeded', '{}', '', 0, value, value
            FROM lifecycle_time;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", conversation.AgentId);
        command.Parameters.AddWithValue("conversation", conversation.Id);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("call", $"background_{sequence}");
        await command.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<Guid> InsertExecJob(
        string connectionString, Guid ownerId, ConversationResponse conversation,
        Guid runId, Guid toolId, string status)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO exec_jobs (
                id, owner_user_id, agent_id, conversation_id, originating_run_id,
                tool_execution_id, command, status, started_at, completed_at, exit_code)
            VALUES (@id, @owner, @agent, @conversation, @run, @tool, 'sleep 30', @status,
                    CASE WHEN @status = 'running' THEN clock_timestamp() ELSE NULL END,
                    CASE WHEN @status NOT IN ('queued', 'running') THEN clock_timestamp() ELSE NULL END,
                    CASE WHEN @status = 'succeeded' THEN 0 ELSE NULL END);
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", conversation.AgentId);
        command.Parameters.AddWithValue("conversation", conversation.Id);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("tool", toolId);
        command.Parameters.AddWithValue("status", status);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task SetExecJobStatus(string connectionString, Guid jobId, string status)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs
            SET status = @status,
                started_at = CASE
                    WHEN @status = 'running' THEN COALESCE(started_at, clock_timestamp())
                    ELSE started_at END,
                completed_at = CASE
                    WHEN @status NOT IN ('queued', 'running')
                        THEN GREATEST(clock_timestamp(), COALESCE(started_at, created_at))
                    ELSE NULL END,
                exit_code = NULL
            WHERE id = @id;
            """, connection);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("status", status);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task SetExecJobOutput(string connectionString, Guid jobId, string stdoutPath)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs
            SET stdout_path = @path, stdout_bytes = 19
            WHERE id = @id;
            """, connection);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("path", stdoutPath);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task WaitForLockWaiters(
        string connectionString,
        string applicationName,
        long expectedCount)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*)
            FROM pg_stat_activity
            WHERE application_name = @application_name
              AND wait_event_type = 'Lock'
              AND query LIKE '%FOR UPDATE%';
            """, connection);
        command.Parameters.AddWithValue("application_name", applicationName);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!timeout.IsCancellationRequested)
        {
            if ((long)(await command.ExecuteScalarAsync(timeout.Token))! >= expectedCount)
            {
                return;
            }

            await Task.Delay(10, timeout.Token);
        }

        throw new TimeoutException($"Expected {expectedCount} endpoint transaction(s) waiting on the conversation lock.");
    }

    private static async Task AssertNotFound(Task<HttpResponseMessage> responseTask)
    {
        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task<AttachmentResponse> UploadAttachment(
        HttpClient client, Guid conversationId, string fileName, string mediaType, byte[] bytes)
    {
        using var body = new MultipartFormDataContent();
        using var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        body.Add(file, "file", fileName);
        using var response = await client.PostAsync(
            $"/api/conversations/{conversationId}/attachments", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AttachmentResponse>())!;
    }

    private sealed record TurnResponse(MessageResponse Message, RunResponse Run);
    private sealed record ErrorResponse(string Error);
    private sealed record ExecJobResponse(
        Guid Id, string Command, string Status, DateTime CreatedAt, DateTime? StartedAt,
        DateTime? CompletedAt, int? ExitCode, string? Error, long StdoutBytes, long StderrBytes,
        string? StdoutPath, string? StderrPath, string StdoutTail, string StderrTail,
        bool StdoutTruncated, bool StderrTruncated);
}
