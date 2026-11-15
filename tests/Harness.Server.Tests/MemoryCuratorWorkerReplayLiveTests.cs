using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in diagnostic: replays a private fixture (Wiki pages, matched memories and queued requests) through the real
// curator worker, its routing and validators on the test database, against a real TensorFold provider. Inputs and
// the captured provider exchange stay in the caller's private directory.
//
// Round 34 (stage1-r34-design.md 13): a request may be a Dream `nominate` with `evidence` messages (role, content, createdAt,
// group, speaker {label, nativeId, owner}, voice, toolsSucceeded), from which the real SQL computes provenance and authority;
// `sources` are earlier curated requests that established the pages (page sources and later withdrawals). The worker sweeps
// until no request is pending (both passes), at most HARNESS_TEST_CURATOR_REPLAY_ATTEMPTS sweeps (default 6). With
// HARNESS_TEST_CHANGE_REVIEW_PROPOSAL=1 the fixture's single request is put in its change stage and its `proposal` is
// returned for every change-review proposer generation, so only the semantic reviewer runs on TensorFold.
// Evidence may also be Harness-written (origin scheduled_request, internal_continuation, delegated_instruction,
// delegated_assistant_report; "harnessEvent": "steer" or "cron-result"), seeded the way Harness stores it. `memories` are
// recall records: transcript messages offered to the curator as existingMemories (E35); result.json lists suppressions.
// HARNESS_TEST_CURATOR_PROMPT_SUBSTITUTIONS rewrites prompt text in the outgoing requests (tuning/null-rewording probes).
public sealed partial class MemoryWikiStorePostgreSqlTests
{
    public sealed class CuratorWorkerReplay(ITestOutputHelper output)
    {
        [Fact]
        public async Task PrintRoutingQueries()
        {
            var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_INPUT");
            if (string.IsNullOrWhiteSpace(inputPath) || Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_QUERIES") != "1")
                Assert.Skip("Set HARNESS_TEST_CURATOR_REPLAY_INPUT and HARNESS_TEST_CURATOR_REPLAY_QUERIES=1.");
            using var input = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, TestContext.Current.CancellationToken));
            var requests = Requests(input.RootElement, Guid.Empty, Guid.Empty);
            var queries = new
            {
                page = MemoryCuratorWorker.BuildPageQuery(requests),
                perRequest = requests.Select(request => MemoryCuratorWorker.BuildPageQuery([request])).ToArray(),
                reconciliation = MemoryCuratorWorker.BuildReconciliationQuery(requests)
            };
            await File.WriteAllTextAsync(inputPath + ".queries.json", JsonSerializer.Serialize(queries), TestContext.Current.CancellationToken);
            output.WriteLine("Wrote {0}.queries.json", inputPath);
        }

        [PostgreSqlFact]
        public async Task ReplayThroughTheRealWorker()
        {
            var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_INPUT");
            var outputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_OUTPUT");
            var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
            var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
            if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath)
                || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
                Assert.Skip("Set HARNESS_TEST_CURATOR_REPLAY_INPUT/OUTPUT and HARNESS_TEST_TENSORFOLD_BASE_URL/MODEL.");
            var token = TestContext.Current.CancellationToken;
            var directory = Path.Combine(outputPath, DateTime.UtcNow.ToString("yyyyMMddTHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(directory);
            using var input = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, token));
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"curator-replay-{Guid.NewGuid():N}", "Curator Replay"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent, "replay-agent");
                var wiki = new MemoryWikiStore(connectionString);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync(token);
                    foreach (var page in input.RootElement.GetProperty("pages").EnumerateArray())
                    {
                        var stored = await wiki.UpsertAsync(owner.Id, agent, page.GetProperty("path").GetString()!,
                            page.GetProperty("title").GetString()!, page.GetProperty("markdown").GetString()!);
                        await using var stamp = new NpgsqlCommand(
                            "UPDATE agent_memory_wiki_pages SET created_at=@created, updated_at=@at WHERE id=@id;", connection);
                        stamp.Parameters.AddWithValue("at", page.GetProperty("updatedAt").GetDateTime());
                        stamp.Parameters.AddWithValue("created", (page.TryGetProperty("createdAt", out var created) ? created : page.GetProperty("updatedAt")).GetDateTime());
                        stamp.Parameters.AddWithValue("id", stored.Id);
                        await stamp.ExecuteNonQueryAsync(token);
                    }
                    // The fixture's pages were written before the page history existed (as production pages are at the
                    // release); seeding them now is no history, else every page would look written after all evidence.
                    await using (var unrecord = new NpgsqlCommand(
                        "DELETE FROM agent_memory_wiki_page_history WHERE owner_user_id=@owner AND agent_id=@agent;", connection))
                    {
                        unrecord.Parameters.AddWithValue("owner", owner.Id); unrecord.Parameters.AddWithValue("agent", agent);
                        await unrecord.ExecuteNonQueryAsync(token);
                    }
                    var transcript = new[] { "messages", "memories" }
                        .SelectMany(name => input.RootElement.TryGetProperty(name, out var items) ? items.EnumerateArray() : [])
                        .ToArray();
                    if (transcript.Length > 0)
                    {
                        var conversation = Guid.NewGuid();
                        await using (var create = new NpgsqlCommand("""
                            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner, @agent, 'replay');
                            """, connection))
                        {
                            create.Parameters.AddWithValue("id", conversation);
                            create.Parameters.AddWithValue("owner", owner.Id);
                            create.Parameters.AddWithValue("agent", agent);
                            await create.ExecuteNonQueryAsync(token);
                        }
                        foreach (var message in transcript)
                        {
                            await using var insert = new NpgsqlCommand("""
                                INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                                VALUES (gen_random_uuid(), @owner, @conversation, @role, @content, @at);
                                """, connection);
                            insert.Parameters.AddWithValue("owner", owner.Id);
                            insert.Parameters.AddWithValue("conversation", conversation);
                            insert.Parameters.AddWithValue("role", message.TryGetProperty("role", out var role) ? role.GetString()! : "user");
                            insert.Parameters.AddWithValue("content", message.GetProperty("content").GetString()!);
                            insert.Parameters.AddWithValue("at", message.GetProperty("createdAt").GetDateTime());
                            await insert.ExecuteNonQueryAsync(token);
                        }
                    }
                }
                var queue = new MemoryEditQueue(connectionString);
                await SeedSourcesAsync(connectionString, owner.Id, agent, input.RootElement, token);
                MemoryNominationFixture? evidenceFixture = null;
                foreach (var (request, fixture) in Requests(input.RootElement, owner.Id, agent)
                             .Zip(input.RootElement.GetProperty("requests").EnumerateArray()))
                {
                    if (request.Action == MemoryEditAction.Nominate)
                    {
                        evidenceFixture ??= await MemoryNominationFixture.CreateAsync(connectionString, owner.Id, token, createAgent: false, agent: agent);
                        await NominateAsync(connectionString, owner.Id, agent, evidenceFixture, request.Content, fixture, token);
                        continue;
                    }
                    var queued = await queue.EnqueueAsync(owner.Id, agent, request.Action, request.Content, token);
                    // A Dream candidate takes the Dream path (its semantic review included); its evidence ids are opaque.
                    if (!fixture.TryGetProperty("origin", out var origin) || origin.GetString() != "dream") continue;
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(token);
                    await using var dream = new NpgsqlCommand("""
                        UPDATE memory_write_candidates SET origin='dream', action='nominate', authority='direct', evidence_provenance='[]'::jsonb, effective_at=@at, evidence_message_ids=@evidence WHERE id=@id;
                        """, connection);
                    dream.Parameters.AddWithValue("at", fixture.GetProperty("effectiveAt").GetDateTime());
                    dream.Parameters.AddWithValue("evidence", fixture.GetProperty("evidenceMessageIds").EnumerateArray()
                        .Select(id => id.GetGuid()).ToArray());
                    dream.Parameters.AddWithValue("id", queued.Id);
                    await dream.ExecuteNonQueryAsync(token);
                }

                Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
                var provider = new ProviderConfig(Guid.NewGuid(), owner.Id, "Curator replay", ProviderTypes.TensorFold,
                    baseUrl!, model!, TimeSpan.FromMinutes(15), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
                var scripted = Environment.GetEnvironmentVariable("HARNESS_TEST_CHANGE_REVIEW_PROPOSAL") == "1";
                if (scripted)
                {
                    var proposal = input.RootElement.GetProperty("proposal");
                    var paths = proposal.GetProperty("operations").EnumerateArray().Select(operation => operation.GetProperty("path").GetString()!)
                        .Distinct().Take(5).ToArray();
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(token);
                    await using var stage = new NpgsqlCommand(
                        "UPDATE memory_write_candidates SET curation_stage='change', conflict_paths=@paths WHERE owner_user_id=@owner AND action='nominate';", connection);
                    stage.Parameters.AddWithValue("paths", paths); stage.Parameters.AddWithValue("owner", owner.Id);
                    Assert.Equal(1, await stage.ExecuteNonQueryAsync(token));
                }
                // Prompt experiments (bounded tuning, meaning-free rewordings): HARNESS_TEST_CURATOR_PROMPT_SUBSTITUTIONS names a JSON
                // array of {find, replace} applied to the message texts of every provider request; production prompts are unchanged.
                var substitutionsPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_PROMPT_SUBSTITUTIONS");
                var substitutions = string.IsNullOrWhiteSpace(substitutionsPath) ? []
                    : JsonSerializer.Deserialize<PromptSubstitution[]>(await File.ReadAllBytesAsync(substitutionsPath, token))!;
                using var handler = new CaptureHandler(directory, scripted ? input.RootElement.GetProperty("proposal").Clone() : null, substitutions);
                var factory = new HttpClientFactory(handler);
                var adapters = new ProviderAdapterCatalog([TensorFoldProviderAdapterTests.CreateAdapter(factory)]);
                var registry = new StaticProviderRegistryReader(provider);
                var maintenance = new MemoryMaintenanceCoordinator(
                    new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared), registry, adapters,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<MemoryMaintenanceCoordinator>.Instance);
                var logger = new CapturingLogger();
                var worker = new MemoryCuratorWorker(queue, wiki,
                    new MemoryStore(connectionString, registry, adapters), registry, adapters,
                    new DatabaseInitializationReadiness(), maintenance, logger);
                var attempts = int.TryParse(Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_ATTEMPTS"), out var value)
                    ? Math.Clamp(value, 1, 10) : 6;
                for (var attempt = 0; attempt < attempts; attempt++)
                {
                    await worker.ProcessAvailableAsync(token);
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(token);
                    await using var release = new NpgsqlCommand(
                        "UPDATE memory_write_candidates SET available_at=clock_timestamp() WHERE owner_user_id=@owner AND status='pending';", connection);
                    release.Parameters.AddWithValue("owner", owner.Id);
                    await release.ExecuteNonQueryAsync(token);
                }
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync(token);
                    await using var read = new NpgsqlCommand("""
                        SELECT action, status, attempts, last_error, curation_outcome::text, content, authority, curation_stage
                        FROM memory_write_candidates WHERE owner_user_id=@owner AND status<>'curated' OR owner_user_id=@owner
                            AND curation_outcome IS NOT NULL AND NOT (curation_outcome->>'reason' = 'replay source')
                        ORDER BY created_at;
                        """, connection);
                    read.Parameters.AddWithValue("owner", owner.Id);
                    var rows = new List<object>();
                    await using (var reader = await read.ExecuteReaderAsync(token))
                        while (await reader.ReadAsync(token))
                            rows.Add(new
                            {
                                action = reader.GetString(0),
                                status = reader.GetString(1),
                                attempts = reader.GetInt32(2),
                                error = reader.IsDBNull(3) ? null : reader.GetString(3),
                                outcome = reader.IsDBNull(4) ? null : reader.GetString(4),
                                content = reader.GetString(5),
                                authority = reader.IsDBNull(6) ? null : reader.GetString(6),
                                stage = reader.GetString(7)
                            });
                    var suppressed = new List<string>();
                    await using (var suppressions = new NpgsqlCommand("""
                        SELECT message.content FROM agent_memory_recall_suppressions suppression
                        JOIN messages message ON message.id=suppression.memory_id WHERE suppression.owner_user_id=@owner ORDER BY 1;
                        """, connection))
                    {
                        suppressions.Parameters.AddWithValue("owner", owner.Id);
                        await using var found = await suppressions.ExecuteReaderAsync(token);
                        while (await found.ReadAsync(token)) suppressed.Add(found.GetString(0));
                    }
                    var pages = (await wiki.ListRecentAsync(owner.Id, agent, MemoryCuratorWorker.MaxContextPages, token))
                        .Select(page => new { page.Path, page.Title, page.Markdown }).ToArray();
                    await File.WriteAllTextAsync(Path.Combine(directory, "pages.json"), JsonSerializer.Serialize(pages), token);
                    await File.WriteAllTextAsync(Path.Combine(directory, "result.json"),
                        JsonSerializer.Serialize(new { rows, suppressed, logs = logger.Lines }), token);
                }
                output.WriteLine("Artifacts: {0}", directory);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        private static MemoryEditQueue.MemoryEditRequest[] Requests(JsonElement root, Guid owner, Guid agent) =>
            root.GetProperty("requests").EnumerateArray().Select(request => new MemoryEditQueue.MemoryEditRequest(
                Guid.NewGuid(), owner, agent,
                request.GetProperty("action").GetString() switch
                {
                    "remember" => MemoryEditAction.Remember,
                    "revise" => MemoryEditAction.Revise,
                    "forget" => MemoryEditAction.Forget,
                    "nominate" => MemoryEditAction.Nominate,
                    _ => throw new InvalidDataException("Unknown replay edit action.")
                }, request.GetProperty("content").GetString()!, 0, DateTime.UtcNow, DateTime.UtcNow, Guid.Empty,
                MemoryEditOrigin.Explicit, DateTime.UtcNow, [])).ToArray();

        // Earlier curated requests that established the fixture's pages, and one receipt older than every page so their
        // sources are known (MemoryEditQueue.PageSourcesAsync).
        private static async Task SeedSourcesAsync(string connectionString, Guid owner, Guid agent, JsonElement root, CancellationToken token)
        {
            if (!root.TryGetProperty("sources", out var sources)) return;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            var oldest = root.GetProperty("pages").EnumerateArray()
                .Select(page => (page.TryGetProperty("createdAt", out var created) ? created : page.GetProperty("updatedAt")).GetDateTime())
                .DefaultIfEmpty(DateTime.UtcNow).Min().AddDays(-1);
            var rows = sources.EnumerateArray().Select(source => (
                Content: source.GetProperty("content").GetString()!, Origin: source.GetProperty("origin").GetString()!,
                Authority: source.TryGetProperty("authority", out var authority) && authority.GetString() is { } value && value != "explicit" ? value : null,
                At: source.GetProperty("effectiveAt").GetDateTime(), Curated: source.GetProperty("curatedAt").GetDateTime(),
                Outcome: JsonSerializer.Serialize(new
                {
                    status = source.GetProperty("outcome").GetString(),
                    reason = "replay source",
                    pagePaths = source.GetProperty("pagePaths").EnumerateArray().Select(path => path.GetString()).ToArray()
                })))
                .Prepend(("Replay receipt.", "explicit", null, oldest, oldest, """{"status":"applied","reason":"replay source","pagePaths":[]}"""));
            foreach (var row in rows)
            {
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,origin,effective_at,
                            evidence_message_ids,status,curation_outcome,authority,created_at,updated_at)
                        VALUES(gen_random_uuid(),@owner,@agent,'remember',@content,
                            sha256(convert_to(@content,'UTF8')),@origin,@at,
                            CASE WHEN @origin='dream' THEN ARRAY[gen_random_uuid()] ELSE ARRAY[]::uuid[] END,'curated',@outcome::jsonb,@authority,
                            CASE WHEN @origin='dream' THEN @curated ELSE @at END,@curated);
                    """, connection);
                insert.Parameters.AddWithValue("owner", owner); insert.Parameters.AddWithValue("agent", agent);
                insert.Parameters.AddWithValue("origin", row.Origin); insert.Parameters.AddWithValue("content", row.Content);
                insert.Parameters.AddWithValue("at", row.At); insert.Parameters.AddWithValue("curated", row.Curated);
                insert.Parameters.AddWithValue("outcome", row.Outcome);
                insert.Parameters.Add(new NpgsqlParameter("authority", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)row.Authority ?? DBNull.Value });
                await insert.ExecuteNonQueryAsync(token);
            }
        }

        // A Dream nomination whose evidence messages carry the fixture's provenance; the real SQL computes its authority.
        // Harness-written evidence is stored as Harness stores it: a scheduled run (cron_job_runs), a Harness-started turn
        // (a wake:% run; "cron-result" = a scheduled-job result notice), a subagent's child conversation (the first delegated
        // message's run is the task), and a Harness event steered into the user's turn (a delivered steer wake).
        private static async Task NominateAsync(string connectionString, Guid owner, Guid agent, MemoryNominationFixture evidence,
            string content, JsonElement fixture, CancellationToken token)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            async Task Sql(string sql, params (string Key, object Value)[] values)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
                await command.ExecuteNonQueryAsync(token);
            }
            var ids = new List<Guid>();
            Guid? child = null;
            foreach (var message in fixture.GetProperty("evidence").EnumerateArray())
            {
                var group = message.TryGetProperty("group", out var isGroup) && isGroup.GetBoolean();
                var origin = message.TryGetProperty("origin", out var stated) ? stated.GetString() : null;
                var delegated = origin is "delegated_instruction" or "delegated_assistant_report";
                if (origin is not (null or "user_request" or "assistant_report" or "scheduled_request" or "internal_continuation") && !delegated)
                    throw new InvalidDataException($"Unsupported replay evidence origin '{origin}'.");
                var created = child is null && delegated;
                if (created)
                {
                    child = Guid.NewGuid();
                    await Sql("INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Child');",
                        ("child", child.Value), ("owner", owner), ("agent", agent));
                }
                (string, string)? speaker = message.TryGetProperty("speaker", out var who) && who.ValueKind == JsonValueKind.Object
                    ? (who.GetProperty("label").GetString()!, who.TryGetProperty("owner", out var owned) && owned.GetBoolean()
                        ? MemoryNominationFixture.OwnerCloakId : who.GetProperty("nativeId").GetString()!)
                    : null;
                var conversation = delegated ? child!.Value : group ? evidence.GroupConversation : evidence.WebConversation;
                var id = await evidence.MessageAsync(conversation,
                    message.GetProperty("role").GetString()!, message.GetProperty("content").GetString()!, group, token,
                    tool: message.TryGetProperty("toolsSucceeded", out var tools) && tools.GetBoolean(), speaker: speaker,
                    at: message.GetProperty("createdAt").GetDateTime(),
                    voice: message.TryGetProperty("voice", out var voice) && voice.GetBoolean());
                ids.Add(id);
                Guid run;
                await using (var read = new NpgsqlCommand("SELECT run_id FROM messages WHERE id=@id", connection))
                {
                    read.Parameters.AddWithValue("id", id);
                    run = (Guid)(await read.ExecuteScalarAsync(token))!;
                }
                var harnessEvent = message.TryGetProperty("harnessEvent", out var appended) ? appended.GetString() : null;
                if (created)
                    await Sql("""
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at)
                            VALUES (@parent, @owner, @web, 'succeeded', clock_timestamp());
                        INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                                provider_turn_id, provider_tool_name, provider_arguments_json, command, status)
                            VALUES (@tool, @owner, @agent, @web, @parent, 1, 1, 'delegate', gen_random_uuid(), 'subagent_create', '{}', 'subagent_create', 'pending');
                        INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id)
                            VALUES(@run,@owner,@web,@web,@child,'task-1','Child',@tool);
                        INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id, child_conversation_id, member_id)
                            SELECT @run, @owner, @web, @parent, scope.id, @child, @run FROM execution_scopes scope
                            WHERE scope.conversation_id=@web AND scope.kind='ordinary';
                        """, ("parent", Guid.NewGuid()), ("owner", owner), ("web", evidence.WebConversation), ("tool", Guid.NewGuid()),
                        ("agent", agent), ("run", run), ("child", child!.Value));
                if (origin == "scheduled_request")
                    await Sql("""
                        INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, next_run_at)
                            VALUES (@job, @owner, @agent, @conversation, 'Replay job', 3600, 60, clock_timestamp() + interval '1 hour');
                        INSERT INTO cron_job_runs (cron_job_id, run_id, owner_user_id, agent_id, conversation_id, scheduled_for)
                            VALUES (@job, @run, @owner, @agent, @conversation, clock_timestamp());
                        """, ("job", Guid.NewGuid()), ("owner", owner), ("agent", agent), ("conversation", conversation), ("run", run));
                if (origin == "internal_continuation")
                    await Sql("UPDATE runs SET request_id=@prefix || replace(gen_random_uuid()::text,'-','') WHERE id=@run",
                        ("prefix", harnessEvent == "cron-result" ? "wake:cron-result:" : "wake:replay:"), ("run", run));
                else if (harnessEvent == "steer")
                    await Sql("""
                        INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, execution_scope_id, kind, source_id, content, wake_at,
                                created_at, delivered_at, delivery_kind, delivered_run_id)
                            SELECT gen_random_uuid(), @owner, @conversation, scope.id, 'exec_job', gen_random_uuid(), 'Replay event.',
                                now(), now(), now(), 'steer', @run
                            FROM execution_scopes scope WHERE scope.conversation_id=@conversation AND scope.kind='ordinary';
                        """, ("owner", owner), ("conversation", conversation), ("run", run));
                else if (harnessEvent is not null)
                    throw new InvalidDataException($"Unsupported replay harnessEvent '{harnessEvent}'.");
            }
            await using var insert = new NpgsqlCommand("""
                INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,origin,effective_at,
                        evidence_message_ids,evidence_provenance,authority)
                    SELECT gen_random_uuid(),@owner,@agent,'nominate',@content,sha256(convert_to(@content,'UTF8')),'dream',@at,
                        @evidence,provenance.value,harness_memory_evidence_authority(provenance.value)
                    FROM (SELECT harness_memory_evidence_provenance(@owner,@evidence) AS value) provenance;
                """, connection);
            insert.Parameters.AddWithValue("owner", owner); insert.Parameters.AddWithValue("agent", agent);
            insert.Parameters.AddWithValue("content", content); insert.Parameters.AddWithValue("evidence", ids.ToArray());
            insert.Parameters.AddWithValue("at", fixture.GetProperty("effectiveAt").GetDateTime());
            await insert.ExecuteNonQueryAsync(token);
        }

        private sealed record PromptSubstitution(
            [property: System.Text.Json.Serialization.JsonPropertyName("find")] string Find,
            [property: System.Text.Json.Serialization.JsonPropertyName("replace")] string Replace);

        private sealed class CaptureHandler(string directory, JsonElement? proposal = null, PromptSubstitution[]? substitutions = null)
            : DelegatingHandler(new HttpClientHandler())
        {
            private int sequence;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var prefix = Path.Combine(directory, $"{Interlocked.Increment(ref sequence):D3}");
                if (proposal is { } scripted && request.Content is not null
                    && request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    using var body = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(token));
                    var messages = body.RootElement.GetProperty("messages");
                    if (messages[0].GetProperty("content").GetString() == MemoryCuratorChangeReview.Prompt)
                    {
                        // The labelled proposal under review, answered for the change review's proposer in place of TensorFold.
                        using var source = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
                        var outcome = scripted.GetProperty("outcome");
                        var answer = JsonSerializer.Serialize(new
                        {
                            // A fixture names each operation's kind in "op"; the model contract calls it "action".
                            operations = scripted.GetProperty("operations").EnumerateArray().Select(operation =>
                                operation.EnumerateObject().ToDictionary(property => property.Name == "op" ? "action" : property.Name,
                                    property => property.Value)).ToArray(),
                            suppressMemoryIds = Array.Empty<string>(),
                            loadPageIds = Array.Empty<string>(),
                            outcomes = new[] { new { requestId = source.RootElement.GetProperty("editRequests")[0].GetProperty("id").GetString(),
                                status = outcome.GetProperty("status").GetString(), reason = outcome.GetProperty("reason").GetString(),
                                pagePaths = outcome.GetProperty("pagePaths") } }
                        });
                        await File.WriteAllTextAsync(prefix + "-scripted-proposal.json", answer, token);
                        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonSerializer.Serialize(new
                            {
                                choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = answer } } }
                            }), System.Text.Encoding.UTF8, "application/json")
                        };
                    }
                }
                if (substitutions is { Length: > 0 } && request.Content is not null
                    && request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    var body = System.Text.Json.Nodes.JsonNode.Parse(await request.Content.ReadAsByteArrayAsync(token))!;
                    var applied = new int[substitutions.Length];
                    foreach (var message in body["messages"]!.AsArray())
                        if (message!["content"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text))
                        {
                            for (var index = 0; index < substitutions.Length; index++)
                                if (text.Contains(substitutions[index].Find, StringComparison.Ordinal))
                                {
                                    text = text.Replace(substitutions[index].Find, substitutions[index].Replace, StringComparison.Ordinal);
                                    applied[index]++;
                                }
                            message["content"] = text;
                        }
                    await File.WriteAllTextAsync(prefix + "-substitutions.json", JsonSerializer.Serialize(applied), token);
                    request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
                }
                if (request.Content is not null && request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                    await File.WriteAllBytesAsync(prefix + "-request.json", await request.Content.ReadAsByteArrayAsync(token), token);
                var response = await base.SendAsync(request, token);
                if (request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    await response.Content.LoadIntoBufferAsync(HarnessProviderLimits.MaxProviderResponseBytes, token);
                    await File.WriteAllBytesAsync(prefix + "-response.json", await response.Content.ReadAsByteArrayAsync(token), token);
                }
                return response;
            }
        }

        private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<MemoryCuratorWorker>
        {
            internal List<string> Lines { get; } = [];
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (Lines) Lines.Add($"{logLevel}: {formatter(state, exception)}");
            }
        }
    }
}
