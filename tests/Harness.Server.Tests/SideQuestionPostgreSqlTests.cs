using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// /btw side questions (SideQuestionService): one generation from the next turn's exact projection
// with the conversation's tools and prompt-cache policy, nothing persisted but its accounting row,
// and refusals for busy conversations, native-thread providers and tool calls.
public sealed class SideQuestionPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A native-thread provider (Codex/Claude Code shape): never called by a side question.
    private sealed class NativePlugin : IProviderPlugin, IProviderChatCapability, IProviderTurnExecutor,
        IProviderModelCatalogCapability, IProviderNativeContinuationCapability, IProviderInlineToolExecutionCapability
    {
        internal const string Type = "test-side-native";
        internal int Calls { get; private set; }
        public string ProviderType => Type;
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(Type, "Native fixture",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.ModelCatalog
            | ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, []);

        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderModel>>([new("side-model", IsDefault: true)]);

        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult("native-scope");

        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            throw new NotSupportedException();
        }
    }

    private sealed class SideQuestionPlugin : IProviderPlugin, IProviderChatCapability, IProviderTurnExecutor,
        IProviderModelCatalogCapability, IProviderPromptMetricsCapability, IProviderDeferredToolExecutionCapability
    {
        internal const string Type = "test-side-question";
        internal int ContextMaximum { get; set; } = 50_000;
        internal int CountedTokens { get; private set; }
        internal List<HarnessTurnRequest> Requests { get; } = [];
        internal List<IReadOnlyList<HarnessToolDefinition>> CountedTools { get; } = [];
        internal Func<HarnessTurnRequest, HarnessTurnResult> Reply { get; set; } = _ =>
            new(null, null, "The parser keeps **two** buffers.", null, [], new(1_200, 40, 1_000), HarnessFinishReason.Completed);

        public string ProviderType => Type;
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(Type, "Side question fixture",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.PromptMetrics | ProviderCapabilities.ModelCatalog
            | ProviderCapabilities.DeferredToolExecution, []);

        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderModel>>([new("side-model", IsDefault: true)]);

        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Reply(request));
        }

        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, ContextMaximum),
                new(ProviderCompatibilityState.Compatible, null)));

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetMetadataAsync(provider, cancellationToken);

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken) =>
            Task.FromResult(messages.Sum(message => message.Content?.Length ?? 0) / 4 + 1);

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options,
            CancellationToken cancellationToken)
        {
            Assert.Equal(HarnessToolChoice.Auto, toolChoice);
            CountedTools.Add(tools);
            CountedTokens = messages.Sum(message => message.Content?.Length ?? 0) / 4 + 1;
            return Task.FromResult(CountedTokens);
        }

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CutAnswer(HarnessPartialTurn partial) : Exception("The output limit was reached."), IHarnessCompletionLimitFailure
    {
        public HarnessPartialTurn PartialTurn => partial;
        public HarnessTurnUsage? Usage => new(10, 2, null);
    }

    private static async Task<Guid> ProviderAsync(HttpClient client, string type, string name)
    {
        using var response = await client.PostAsJsonAsync("/api/providers", new
        {
            name,
            type,
            model = "side-model",
            requestTimeoutSeconds = 60,
            enabled = true,
            displayOrder = 0,
            configuration = new { }
        }, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
    }

    private static async Task SelectAsync(HttpClient client, Guid conversation, Guid provider)
    {
        using var response = await client.PutAsJsonAsync($"/api/conversations/{conversation}/provider-selection",
            new { providerId = provider, model = "side-model" }, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<JsonElement> BtwAsync(HttpClient client, Guid conversation, string? question)
    {
        using var response = await client.PostAsJsonAsync($"/api/conversations/{conversation}/commands",
            new { name = "btw", arguments = question }, Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<object?> ScalarAsync(string sql, Guid conversation)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation", conversation);
        return await command.ExecuteScalarAsync(Token);
    }

    [PostgreSqlFact]
    public async Task SideQuestionsAnswerFromTheNextTurnsProjectionWithoutChangingTheConversation()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(cs, $"side-question-{Guid.NewGuid():N}", "Side question owner"));
        var plugin = new SideQuestionPlugin();
        var native = new NativePlugin();
        var workspace = Path.Combine(Path.GetTempPath(), "harness-side-question-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner, workspace, services =>
            {
                services.AddSingleton<IProviderPlugin>(plugin);
                services.AddSingleton<IProviderPlugin>(native);
            });
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var provider = await ProviderAsync(client, plugin.ProviderType, "Side questions");
            await SelectAsync(client, conversation.Id, provider);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var history = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at)
                    VALUES (@run, @owner, @conversation, 'succeeded',
                        clock_timestamp() - interval '2 minutes', clock_timestamp() - interval '2 minutes', clock_timestamp() - interval '1 minute');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at) VALUES
                        (gen_random_uuid(), @owner, @conversation, @run, 0, 'user',
                            'Refactor the parser into two buffers.', clock_timestamp() - interval '2 minutes'),
                        (gen_random_uuid(), @owner, @conversation, @run, 1, 'assistant',
                            'Done: the parser now keeps a token buffer and a line buffer.', clock_timestamp() - interval '90 seconds');
                    """, connection);
                history.Parameters.AddWithValue("run", Guid.NewGuid());
                history.Parameters.AddWithValue("owner", owner.Id);
                history.Parameters.AddWithValue("conversation", conversation.Id);
                await history.ExecuteNonQueryAsync(Token);
            }
            const string transcriptCounts = "SELECT (SELECT count(*) FROM messages WHERE conversation_id=@conversation) * 1000 + (SELECT count(*) FROM runs WHERE conversation_id=@conversation)";
            var before = await ScalarAsync(transcriptCounts, conversation.Id);

            var answered = await BtwAsync(client, conversation.Id, "How many buffers does the parser keep?");
            Assert.Equal("reply", answered.GetProperty("outcome").GetString());
            Assert.Equal("side_answer", answered.GetProperty("disposition").GetString());
            Assert.Equal("The parser keeps **two** buffers.", answered.GetProperty("message").GetString());

            // The next turn's request: system prompt, the transcript, then the question; the same tools and cache policy.
            var request = Assert.Single(plugin.Requests);
            Assert.Equal(HarnessMessageKind.Instruction, request.Messages[0].Kind);
            Assert.Contains("Answer carefully.", request.Messages[0].Content);
            Assert.Contains(request.Messages, message => message.Content == "Refactor the parser into two buffers.");
            Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.Assistant
                && message.Content == "Done: the parser now keeps a token buffer and a line buffer.");
            var question = request.Messages[^1];
            Assert.Equal(HarnessMessageKind.User, question.Kind);
            Assert.Equal(SideQuestionService.Input("How many buffers does the parser keep?", InstanceTimeZone.Day(DateTime.UtcNow, InstanceTimeZone.Current)),
                question.Content);
            Assert.Equal(HarnessToolCatalog.ForConversation(false, false, false).Select(tool => tool.Name),
                request.Tools!.Select(tool => tool.Name));
            Assert.Same(plugin.CountedTools[^1], request.Tools);
            Assert.Equal(HarnessToolChoice.Auto, request.ToolChoice);
            Assert.Equal(HarnessPromptCaching.PreferReuse, request.PromptCaching);
            Assert.Equal(HarnessProviderRequestLane.ForegroundConversation, request.RequestLane);
            Assert.Null(request.OrderedToolCallback);
            Assert.Equal(SideQuestionService.MaximumCompletionTokens, request.MaxCompletionTokens);

            // Nothing entered the conversation; the call and its usage are accounted.
            Assert.Equal(before, await ScalarAsync(transcriptCounts, conversation.Id));
            Assert.Equal("completed|1200|40|1240|1000|web", await ScalarAsync("""
                SELECT status || '|' || prompt_tokens || '|' || completion_tokens || '|' || total_tokens || '|'
                    || cached_prompt_tokens || '|' || surface
                FROM side_question_calls WHERE conversation_id=@conversation;
                """, conversation.Id));

            // A reply that calls a tool is refused (never executed) and still accounted.
            plugin.Reply = _ => new(null, null, null, null, [new("call-1", "exec", "{\"command\":\"ls\"}")],
                new(1_300, 12, null), HarnessFinishReason.ToolCalls);
            var tool = await BtwAsync(client, conversation.Id, "Which files exist?");
            Assert.Equal("side_question_failed", tool.GetProperty("disposition").GetString());
            Assert.Equal("error", tool.GetProperty("tone").GetString());
            Assert.Contains("tried to use a tool", tool.GetProperty("message").GetString());
            Assert.Equal("failed|tool_call|1312", await ScalarAsync("""
                SELECT status || '|' || failure || '|' || total_tokens FROM side_question_calls
                WHERE conversation_id=@conversation ORDER BY created_at DESC LIMIT 1;
                """, conversation.Id));
            Assert.Equal(before, await ScalarAsync(transcriptCounts, conversation.Id));

            // A question is required; a stale started row is swept, a live one refuses a second question.
            Assert.Equal("side_question_rejected", (await BtwAsync(client, conversation.Id, null)).GetProperty("disposition").GetString());
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var started = new NpgsqlCommand("""
                    INSERT INTO side_question_calls (id, owner_user_id, conversation_id, provider_id, provider_model, surface, status, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, @provider, 'side-model', 'web', 'started', clock_timestamp() - interval '10 minutes');
                    """, connection);
                started.Parameters.AddWithValue("owner", owner.Id);
                started.Parameters.AddWithValue("conversation", conversation.Id);
                started.Parameters.AddWithValue("provider", provider);
                await started.ExecuteNonQueryAsync(Token);
            }
            plugin.Reply = _ => new(null, null, "Still two.", null, [], new(10, 2, null), HarnessFinishReason.Completed);
            Assert.Equal("side_answer", (await BtwAsync(client, conversation.Id, "And now?")).GetProperty("disposition").GetString());
            Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM side_question_calls WHERE conversation_id=@conversation AND status='unknown'",
                conversation.Id));
            // In a nearly full context the answer has less room than the ordinary limit; a cut one names the limit it had.
            plugin.ContextMaximum = plugin.CountedTokens + 1_500;
            plugin.Reply = _ => throw new CutAnswer(new("Two, and then", null));
            var cut = await BtwAsync(client, conversation.Id, "And now in detail?");
            Assert.InRange(plugin.Requests[^1].MaxCompletionTokens!.Value, SideQuestionService.MinimumCompletionTokens, 2_000);
            Assert.Equal($"Two, and then\n\n[Cut at the {plugin.Requests[^1].MaxCompletionTokens!.Value:N0}-token side-answer limit.]",
                cut.GetProperty("message").GetString());
            plugin.ContextMaximum = 50_000;
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var started = new NpgsqlCommand("""
                    INSERT INTO side_question_calls (id, owner_user_id, conversation_id, provider_id, provider_model, surface, status)
                    VALUES (gen_random_uuid(), @owner, @conversation, @provider, 'side-model', 'channel', 'started');
                    """, connection);
                started.Parameters.AddWithValue("owner", owner.Id);
                started.Parameters.AddWithValue("conversation", conversation.Id);
                started.Parameters.AddWithValue("provider", provider);
                await started.ExecuteNonQueryAsync(Token);
            }
            var concurrent = await BtwAsync(client, conversation.Id, "Again?");
            Assert.Equal("side_question_busy", concurrent.GetProperty("disposition").GetString());
            Assert.Contains("Another side question", concurrent.GetProperty("message").GetString());

            // A queued or running turn owns the context and the provider lane.
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var queued = new NpgsqlCommand("""
                    UPDATE side_question_calls SET status='unknown', completed_at=clock_timestamp() WHERE status='started' AND conversation_id=@conversation;
                    INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (gen_random_uuid(), @owner, @conversation, 'queued');
                    """, connection);
                queued.Parameters.AddWithValue("owner", owner.Id);
                queued.Parameters.AddWithValue("conversation", conversation.Id);
                await queued.ExecuteNonQueryAsync(Token);
            }
            var requests = plugin.Requests.Count;
            var busy = await BtwAsync(client, conversation.Id, "What are you doing?");
            Assert.Equal("side_question_busy", busy.GetProperty("disposition").GetString());
            Assert.Equal(requests, plugin.Requests.Count);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var cancel = new NpgsqlCommand(
                    "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE conversation_id=@conversation AND status='queued'",
                    connection);
                cancel.Parameters.AddWithValue("conversation", conversation.Id);
                await cancel.ExecuteNonQueryAsync(Token);
            }

            // A pending files-and-conversation rewind changes the next turn's projection: refused.
            const string sha = "0123456789abcdef0123456789abcdef01234567";
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var pending = new NpgsqlCommand($"""
                    INSERT INTO projects(id, owner_user_id, name, default_branch, state, main_commit)
                    VALUES (@project, @owner, 'Side project', 'main', 'ready', '{sha}');
                    INSERT INTO project_branches(conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                    SELECT @conversation, @project, @owner, agent_id, 'harness/side-1a2b3c4d', '{sha}', 'present'
                    FROM conversations WHERE id = @conversation;
                    INSERT INTO coding_checkpoints(id, conversation_id, sequence, kind, commit_sha, tree_sha)
                    VALUES (@checkpoint, @conversation, 1, 'base', '{sha}', '{sha}');
                    INSERT INTO coding_rewinds(id, conversation_id, checkpoint_id, scope, origin, target_run_id, safety_ref,
                        safety_commit, previous_tip, restored_paths, state)
                    VALUES (gen_random_uuid(), @conversation, @checkpoint, 'files_and_conversation', 'user', gen_random_uuid(),
                        'refs/harness/safety/side', '{sha}', '{sha}', 0, 'pending');
                    """, connection);
                pending.Parameters.AddWithValue("project", Guid.NewGuid());
                pending.Parameters.AddWithValue("checkpoint", Guid.NewGuid());
                pending.Parameters.AddWithValue("owner", owner.Id);
                pending.Parameters.AddWithValue("conversation", conversation.Id);
                await pending.ExecuteNonQueryAsync(Token);
            }
            var rewinding = await BtwAsync(client, conversation.Id, "What did we change?");
            Assert.Equal("side_question_busy", rewinding.GetProperty("disposition").GetString());
            Assert.Contains("rewind", rewinding.GetProperty("message").GetString());
            Assert.Equal(requests, plugin.Requests.Count);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var settled = new NpgsqlCommand(
                    "DELETE FROM projects WHERE owner_user_id = @owner AND name = 'Side project';", connection);
                settled.Parameters.AddWithValue("owner", owner.Id);
                await settled.ExecuteNonQueryAsync(Token);
            }

            // A native-thread provider is refused before any provider work.
            await SelectAsync(client, conversation.Id, await ProviderAsync(client, native.ProviderType, "Native"));
            var refused = await BtwAsync(client, conversation.Id, "Anything?");
            Assert.Equal("side_question_unavailable", refused.GetProperty("disposition").GetString());
            Assert.Contains("native thread", refused.GetProperty("message").GetString());
            Assert.Equal(0, native.Calls);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }
}
