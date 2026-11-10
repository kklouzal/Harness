using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Voice turn coalescing (docs/channels.md#voice-turn-coalescing): supersede while generating,
// supersede before the reply is heard (the first-audio compare-and-set), batching, eligibility,
// bounds, the legacy option, replay identity and retention.
public sealed partial class ChannelTransportPostgreSqlTests
{
    private sealed record VoiceFixture(
        string Cs, Guid Owner, ConversationResponse Conversation, Guid BindingId, ChannelInboxStore Inbox,
        ChannelInboxWorker Worker, ChannelAccountContext Account, ChannelVoiceOutboxStore Outbox,
        RunCancellationCoordinator Cancellation, string ProviderType, IServiceProvider Services, HttpClient Client)
    {
        internal Task ReceiveAsync(string key, string user, string? name, string content) =>
            Inbox.ReceiveAsync(Account, Envelope(key, user, content) with
            { ChannelMode = "voice", NativeUserDisplayName = name }, CancellationToken.None);

        // Claims the inbox head (whatever its requeue delay) and processes it.
        internal async Task<ChannelInboundReceipt> ProcessHeadAsync()
        {
            await ExecuteAsync(Cs, """
                UPDATE channel_inbound_events SET available_at=clock_timestamp()
                WHERE owner_user_id=@id AND status='received'
                """, Owner);
            var receipt = Require(await Inbox.ClaimAsync(CancellationToken.None));
            await Worker.ProcessAsync(receipt, CancellationToken.None);
            return receipt;
        }

        internal async Task<Guid> SayAsync(string key, string user, string? name, string content)
        {
            await ReceiveAsync(key, user, name, content);
            return (await ProcessHeadAsync()).Id;
        }

        internal Task<Guid> RunOfAsync(Guid eventId) => ScalarAsync<Guid>(Cs,
            "SELECT run_id FROM channel_inbound_events WHERE id=@id", eventId);

        internal Task<string> EventAsync(Guid eventId) => ScalarAsync<string>(Cs,
            "SELECT status || ':' || COALESCE(disposition, '') FROM channel_inbound_events WHERE id=@id", eventId);

        internal Task<string> InputAsync(Guid runId) => ScalarAsync<string>(Cs,
            "SELECT content FROM messages WHERE run_id=@id AND role='user' AND run_sequence=0", runId);

        internal Task<string> RunStateAsync(Guid runId) => ScalarAsync<string>(Cs,
            "SELECT status || CASE WHEN transcript_hidden_by IS NULL THEN '' ELSE ':hidden' END FROM runs WHERE id=@id", runId);

        internal Task<long> RunCountAsync() => ScalarAsync<long>(Cs,
            "SELECT count(*) FROM runs WHERE conversation_id=@id", Conversation.Id);

        internal Task StartAsync(Guid runId, string? providerType = null) => ExecuteAsync(Cs, $"""
            UPDATE runs SET status='running', started_at=clock_timestamp(),
                provider_type='{providerType ?? ProviderType}' WHERE id=@id
            """, runId);

        internal Task CompleteAsync(Guid runId, string reply) =>
            CompleteRunAsync(Cs, runId, Owner, Conversation.Id, reply);

        internal Task ToolAsync(Guid runId, string tool, int sequence, bool finished = true) =>
            InsertStartedToolAsync(Cs, runId, Owner, Conversation.AgentId, Conversation.Id, tool, sequence, finished);

        internal Task<long> SupersedesAsync() => ScalarAsync<long>(Cs,
            "SELECT count(*) FROM channel_voice_supersedes WHERE conversation_id=@id", Conversation.Id);
    }

    private static async Task WithVoiceFixtureAsync(string name, Func<VoiceFixture, Task> body,
        bool coalescing = true, bool multiUser = true, bool requireAgentName = false)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"voice-coalescing-{name}-{Guid.NewGuid():N}", "Voice coalescing"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            var bindingId = Guid.NewGuid();
            await InsertRoutingAsync(cs, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                channelMode: "voice", requireAgentName: requireAgentName, multiUser: multiUser,
                voiceCoalescing: coalescing);
            await ExecuteAsync(cs, """
                INSERT INTO channel_allowed_users (id, owner_user_id, binding_id, native_user_id, display_name, enabled)
                VALUES (gen_random_uuid(), @owner, @id, 'ann', 'Ann', TRUE);
                """, bindingId, owner.Id);
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var plugins = factory.Services.GetRequiredService<ProviderPluginDescriptorCatalog>();
            var cancellation = factory.Services.GetRequiredService<RunCancellationCoordinator>();
            var worker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance,
                plugins,
                runCancellation: cancellation);
            var providerType = await ScalarAsync<string>(cs, """
                SELECT p.type FROM conversations c JOIN providers p ON p.id=c.provider_id WHERE c.id=@id
                """, conversation.Id);
            // The fixture's provider runs tools through Harness: its turns may be superseded once claimed.
            Assert.True(plugins.TryGet(providerType, out var descriptor)
                && descriptor.Supports(ProviderCapabilities.DeferredToolExecution)
                && !descriptor.Supports(ProviderCapabilities.InlineToolExecution));
            await body(new(cs, owner.Id, conversation, bindingId, inbox, worker,
                new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { })),
                factory.Services.GetRequiredService<ChannelVoiceOutboxStore>(), cancellation, providerType, factory.Services,
                client));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    private static async Task InsertStartedToolAsync(string connectionString, Guid runId, Guid ownerId, Guid agentId,
        Guid conversationId, string tool, int sequence, bool finished)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                provider_turn_id, provider_tool_name, provider_arguments_json, command, status,
                provider_result_content, exit_code, started_at, completed_at)
            VALUES (gen_random_uuid(), @owner, @agent, @conversation, @run, @sequence, @sequence + 10, 'call-' || @sequence,
                    gen_random_uuid(), @tool, '{}', @tool, CASE WHEN @finished THEN 'succeeded' ELSE 'running' END,
                    CASE WHEN @finished THEN '{}' END, CASE WHEN @finished THEN 0 END, clock_timestamp(),
                    CASE WHEN @finished THEN clock_timestamp() END);
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("tool", tool);
        command.Parameters.AddWithValue("finished", finished);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceCoalescingPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task SupersedeWhileGeneratingCancelsHidesAndCarriesEveryUtteranceIntoOneSpokenTurn()
        {
            await WithVoiceFixtureAsync("generating", async voice =>
            {
                var first = await voice.SayAsync("a1", "allowed", "james", "Nova, what's the weather?");
                var superseded = await voice.RunOfAsync(first);
                await voice.StartAsync(superseded);
                // A read-only tool does not make the turn final.
                await voice.ToolAsync(superseded, WebSearchTool.Name, 1);
                using var registration = voice.Cancellation.Register(superseded, CancellationToken.None);
                var scope = await ScalarAsync<Guid>(voice.Cs, "SELECT execution_scope_id FROM runs WHERE id=@id", superseded);
                await ExecuteAsync(voice.Cs, """
                    INSERT INTO goal_ledgers(scope_id) VALUES (@id) ON CONFLICT DO NOTHING;
                    UPDATE goal_ledgers SET focus='Plan the trip.', semantic_revision=7 WHERE scope_id=@id;
                    """, scope);
                var epochs = await ScalarAsync<string>(voice.Cs,
                    "SELECT evidence_epoch || ':' || autonomous_epoch FROM execution_scopes WHERE id=@id", scope);
                // An owner note written while the turn generates is not part of that turn.
                var note = Guid.NewGuid();
                await ExecuteAsync(voice.Cs, """
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                    SELECT @id, owner_user_id, id, 'user', 'owner note' FROM conversations WHERE id=@owner
                    """, note, voice.Conversation.Id);

                var second = await voice.SayAsync("b1", "ann", null, "and in Berlin?");

                var combined = await voice.RunOfAsync(second);
                Assert.NotEqual(superseded, combined);
                Assert.Equal(combined, await voice.RunOfAsync(first));
                Assert.Equal("cancelled:hidden", await voice.RunStateAsync(superseded));
                Assert.Equal("queued", await voice.RunStateAsync(combined));
                Assert.Equal("[user: james]: Nova, what's the weather?\n\n[user: Ann]: and in Berlin?",
                    await voice.InputAsync(combined));
                Assert.Equal(("admitted:turn_admitted", "admitted:turn_admitted"),
                    (await voice.EventAsync(first), await voice.EventAsync(second)));
                Assert.Equal("Ann", await SenderLabelAsync(voice.Cs, second));
                Assert.Equal(second, await ScalarAsync<Guid>(voice.Cs, "SELECT channel_origin_event_id FROM runs WHERE id=@id", combined));
                Assert.StartsWith("channel-voice:", await ScalarAsync<string>(voice.Cs, "SELECT request_id FROM runs WHERE id=@id", combined),
                    StringComparison.Ordinal);
                Assert.Equal("1:generating:" + combined, await ScalarAsync<string>(voice.Cs, """
                    SELECT s.generation || ':' || s.reason || ':' || s.combined_run_id FROM channel_voice_supersedes s
                    JOIN runs r ON r.transcript_hidden_by=s.id WHERE s.superseded_run_id=@id AND r.id=@id
                    """, superseded));
                // The worker still executing the cancelled turn is told to stop; its rows stay, hidden.
                Assert.True(registration.Token.IsCancellationRequested);
                Assert.Equal("succeeded", await ScalarAsync<string>(voice.Cs, "SELECT status FROM tool_executions WHERE run_id=@id", superseded));
                Assert.False(await ScalarAsync<bool>(voice.Cs,
                    $"SELECT {TranscriptVisibility.MessageSql("m")} FROM messages m WHERE m.run_id=@id AND m.role='user'", superseded));
                // Only that turn is hidden: the note, the goal ledger and the autonomous epoch stay; the
                // evidence epoch advances.
                Assert.True(await ScalarAsync<bool>(voice.Cs,
                    $"SELECT {TranscriptVisibility.MessageSql("m")} FROM messages m WHERE m.id=@id", note));
                Assert.Equal("7:Plan the trip.", await ScalarAsync<string>(voice.Cs,
                    "SELECT semantic_revision || ':' || focus FROM goal_ledgers WHERE scope_id=@id", scope));
                var parts = epochs.Split(':');
                Assert.Equal($"{long.Parse(parts[0]) + 1}:{parts[1]}", await ScalarAsync<string>(voice.Cs,
                    "SELECT evidence_epoch || ':' || autonomous_epoch FROM execution_scopes WHERE id=@id", scope));

                // One reply is spoken: the combined turn's.
                await voice.CompleteAsync(combined, "Sunny in both.");
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.Equal(1L, await ScalarAsync<long>(voice.Cs,
                    "SELECT count(*) FROM channel_voice_outbox WHERE owner_user_id=@id", voice.Owner));
                var delivery = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("Sunny in both.", delivery.Content);
                Assert.True(await voice.Outbox.MarkFirstAudioAsync(delivery, CancellationToken.None));
                Assert.Equal(2L, await voice.RunCountAsync());

                // Retention prunes every carried event, the superseded turn's included.
                await ExecuteAsync(voice.Cs, """
                    UPDATE channel_inbound_events SET created_at=clock_timestamp() - interval '200 days',
                        updated_at=clock_timestamp() WHERE owner_user_id=@id
                    """, voice.Owner);
                await new StorageGovernanceStore(voice.Cs, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), TimeProvider.System)
                    .PruneDuplicateChannelPayloadsAsync(CancellationToken.None);
                foreach (var id in new[] { first, second })
                {
                    Assert.True(await ScalarAsync<bool>(voice.Cs,
                        "SELECT content IS NULL AND payload_pruned_at IS NOT NULL FROM channel_inbound_events WHERE id=@id", id));
                    Assert.Null(await SenderLabelAsync(voice.Cs, id));
                }
            });
        }

        [PostgreSqlFact]
        public async Task AnExplicitContextResetAfterAVoiceTurnIsNeverUndoneByASupersede()
        {
            await WithVoiceFixtureAsync("after-reset", async voice =>
            {
                // The user clears the context after a voice turn whose reply is still unheard.
                var first = await voice.SayAsync("a1", "allowed", "james", "Nova, what's the weather?");
                var r1 = await voice.RunOfAsync(first);
                await voice.CompleteAsync(r1, "It is sunny.");
                using (var reset = await voice.Client.PostAsync(
                           $"/api/conversations/{voice.Conversation.Id}/context-reset", null))
                    Assert.Equal(System.Net.HttpStatusCode.OK, reset.StatusCode);
                const string ScopeState = """
                    SELECT scope.active_compaction_id::text || ':' || COALESCE(scope.context_reset_at::text, 'null')
                    FROM execution_scopes scope WHERE scope.conversation_id=@id AND scope.kind='ordinary'
                    """;
                var afterReset = await ScalarAsync<string>(voice.Cs, ScopeState, voice.Conversation.Id);

                // The next utterance in the window starts after the reset: its own turn, the earlier
                // one stays visible behind the reset, and the reset stays in effect.
                var second = await voice.SayAsync("b1", "ann", null, "and Berlin?");
                var r2 = await voice.RunOfAsync(second);
                Assert.NotEqual(r1, r2);
                Assert.Equal("succeeded", await voice.RunStateAsync(r1));
                Assert.Equal(r1, await voice.RunOfAsync(first));
                Assert.Equal("[user: Ann]: and Berlin?", await voice.InputAsync(r2));
                Assert.Equal(0L, await voice.SupersedesAsync());
                Assert.Equal(afterReset, await ScalarAsync<string>(voice.Cs, ScopeState, voice.Conversation.Id));
                Assert.Equal(0L, await ScalarAsync<long>(voice.Cs,
                    "SELECT count(*) FROM channel_voice_outbox WHERE source_run_id=@id AND status='skipped'", r1));
            });
        }

        [PostgreSqlFact]
        public async Task AFinishedReplyIsNeverSupersededItIsSpokenAndTheNextUtteranceIsItsOwnTurn()
        {
            await WithVoiceFixtureAsync("finished-reply", async voice =>
            {
                // Generated, not projected yet: the reply is kept, and the next utterance is its own turn.
                var first = await voice.SayAsync("a1", "allowed", "james", "Nova, what's the weather?");
                var r1 = await voice.RunOfAsync(first);
                await voice.CompleteAsync(r1, "It is sunny.");
                var second = await voice.SayAsync("b1", "ann", null, "and Berlin?");
                var r2 = await voice.RunOfAsync(second);
                Assert.NotEqual(r1, r2);
                Assert.Equal("succeeded", await voice.RunStateAsync(r1));
                Assert.Equal(r1, await voice.RunOfAsync(first));
                Assert.Equal("[user: Ann]: and Berlin?", await voice.InputAsync(r2));

                // Claimed and waiting to be spoken (synthesizing, or holding for dead air): it still
                // plays, and a third utterance is again its own turn.
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                var waiting = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("It is sunny.", waiting.Content);
                await voice.CompleteAsync(r2, "Sunny in Berlin too.");
                var third = await voice.SayAsync("c1", "allowed", "james", "and Rome?");
                var r3 = await voice.RunOfAsync(third);
                Assert.Equal("succeeded", await voice.RunStateAsync(r2));
                Assert.Equal("[user: james]: and Rome?", await voice.InputAsync(r3));
                Assert.True(await voice.Outbox.MarkFirstAudioAsync(waiting, CancellationToken.None));
                Assert.False(await voice.Outbox.MarkFirstAudioAsync(waiting, CancellationToken.None));
                await voice.Outbox.CompleteAsync(waiting, "played", null, CancellationToken.None);

                // The replies are spoken in order; nothing was skipped or superseded.
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                var next = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("Sunny in Berlin too.", next.Content);
                Assert.Equal(0L, await voice.SupersedesAsync());
                foreach (var run in new[] { r1, r2 })
                    Assert.Equal(0L, await ScalarAsync<long>(voice.Cs,
                        "SELECT count(*) FROM channel_voice_outbox WHERE source_run_id=@id AND status='skipped'", run));
            });
        }

        [PostgreSqlFact]
        public async Task ARouteFencedWhileTheReplyIsSynthesizedIsNeverPlayed()
        {
            await WithVoiceFixtureAsync("fenced-synthesis", async voice =>
            {
                foreach (var (key, fence) in new[] {
                    ("closed", "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id"),
                    ("demoted", "UPDATE users SET role='User' WHERE id=@id") })
                {
                    var spoken = await voice.SayAsync(key, "ann", "Ann", "what time is it?");
                    await voice.CompleteAsync(await voice.RunOfAsync(spoken), "It is noon.");
                    await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                    // Claimed while current; the fence lands while the reply is being synthesized.
                    var delivery = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                    Assert.True(delivery.BindingActive);
                    await ExecuteAsync(voice.Cs, fence, key == "closed" ? voice.BindingId : voice.Owner);

                    Assert.False(await voice.Outbox.MarkFirstAudioAsync(delivery, CancellationToken.None));
                    Assert.Equal("skipped:none", await ScalarAsync<string>(voice.Cs, """
                        SELECT status || ':' || COALESCE(first_audio_at::text, 'none') FROM channel_voice_outbox WHERE id=@id
                        """, delivery.Id));
                    await ExecuteAsync(voice.Cs, """
                        UPDATE channel_bindings SET enabled=TRUE WHERE id=@id;
                        UPDATE users SET role='Administrator' WHERE id=(SELECT owner_user_id FROM channel_bindings WHERE id=@id);
                        """, voice.BindingId);
                }
            });
        }

        [PostgreSqlFact]
        public async Task ATurnThatMayHaveHadSideEffectsFinishesAndTheWaitingUtterancesBatch()
        {
            await WithVoiceFixtureAsync("ineligible", async voice =>
            {
                var first = await voice.SayAsync("a1", "allowed", "james", "Runner, run the backup");
                var r1 = await voice.RunOfAsync(first);
                await voice.StartAsync(r1);
                await voice.ToolAsync(r1, ExecTool.Name, 1, finished: false);

                var second = await voice.SayAsync("b1", "ann", null, "Runner, and the logs?");
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(second));
                Assert.Equal("running", await voice.RunStateAsync(r1));
                await voice.ReceiveAsync("c1", "ann", null, "Runner, also the cache");
                await voice.ReceiveAsync("d1", "allowed", "james", "just chatting");
                await voice.ReceiveAsync("e1", "stranger", "stranger", "Runner, hi");
                await voice.ReceiveAsync("f1", "allowed", "james", "Runner, thanks");

                await ExecuteAsync(voice.Cs, """
                    UPDATE tool_executions SET status='succeeded', exit_code=0, completed_at=clock_timestamp(),
                        provider_result_content='{}' WHERE run_id=@id
                    """, r1);
                await voice.CompleteAsync(r1, "Backup done.");
                // Generated but unheard, and still final: it is spoken; the waiting utterances batch.
                Assert.Equal(second, (await voice.ProcessHeadAsync()).Id);
                var r2 = await voice.RunOfAsync(second);
                Assert.Equal("succeeded", await voice.RunStateAsync(r1));
                Assert.Equal("[user: Ann]: Runner, and the logs?\n\nRunner, also the cache\n\n[user: james]: Runner, thanks",
                    await voice.InputAsync(r2));
                var events = await ScalarAsync<string>(voice.Cs, """
                    SELECT string_agg(event_key || '=' || status || ':' || COALESCE(disposition, '')
                        || CASE WHEN run_id IS NULL THEN '' ELSE ':' || (run_id=@id)::text END, ' ' ORDER BY created_at, id)
                    FROM channel_inbound_events WHERE event_key IN ('message:c1','message:d1','message:e1','message:f1')
                    """, r2);
                Assert.Equal("message:c1=admitted:turn_admitted:true message:d1=ignored:agent_name_not_present "
                    + "message:e1=ignored:not_authorized message:f1=admitted:turn_admitted:true", events);
                await HeardAsync(r1, "Backup done.");
                Assert.Equal(0L, await voice.SupersedesAsync());

                // A started MCP tool counts by its owner flag in the run's catalogue; resource tools read only.
                var server = Guid.NewGuid();
                await McpTestServices.RemoveServerAsync(voice.Cs, "docs");
                await ExecuteAsync(voice.Cs, """
                    INSERT INTO mcp_servers(id, created_by_user_id, name, url) VALUES (@id, @owner, 'docs', 'https://docs.example/mcp');
                    INSERT INTO mcp_server_tools(server_id, tool_name, harness_name, input_schema,
                        definition_sha256, pinned_definition, read_only, kind)
                    VALUES (@id, 'lookup', 'docs__lookup', '{}', repeat('a', 64), '{"name":"lookup","inputSchema":{}}', TRUE, 'tool'),
                           (@id, 'deploy', 'docs__deploy', '{}', repeat('b', 64), '{"name":"deploy","inputSchema":{}}', FALSE, 'tool'),
                           (@id, 'harness:read_resource', 'docs__harness_read_resource', '{}', repeat('c', 64),
                            '{"name":"harness:read_resource","inputSchema":{}}', FALSE, 'resource_read');
                    """, server, voice.Owner);
                async Task HeardAsync(Guid run, string reply)
                {
                    await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                    var delivery = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                    Assert.Equal(reply, delivery.Content);
                    Assert.Equal(run, await ScalarAsync<Guid>(voice.Cs, "SELECT source_run_id FROM channel_voice_outbox WHERE id=@id", delivery.Id));
                    Assert.True(await voice.Outbox.MarkFirstAudioAsync(delivery, CancellationToken.None));
                    await voice.Outbox.CompleteAsync(delivery, "played", null, CancellationToken.None);
                }
                async Task<Guid> McpTurnAsync(string key, params string[] tools)
                {
                    var run = await voice.RunOfAsync(await voice.SayAsync(key, "allowed", "james", "Runner, " + key));
                    await voice.StartAsync(run);
                    await ExecuteAsync(voice.Cs, """
                        UPDATE runs SET mcp_tools=(SELECT jsonb_agg(jsonb_build_object('server_id', server_id,
                            'tool_name', tool_name, 'harness_name', harness_name)) FROM mcp_server_tools WHERE server_id=@owner)
                        WHERE id=@id
                        """, run, server);
                    for (var index = 0; index < tools.Length; index++) await voice.ToolAsync(run, tools[index], index + 1);
                    return run;
                }
                await voice.CompleteAsync(r2, "Logs fine.");
                await HeardAsync(r2, "Logs fine.");
                var readOnly = await McpTurnAsync("g1", "docs__lookup", "docs__harness_read_resource");
                await voice.SayAsync("h1", "ann", null, "Runner, more");
                Assert.Equal("cancelled:hidden", await voice.RunStateAsync(readOnly));
                var combined = await ScalarAsync<Guid>(voice.Cs, "SELECT combined_run_id FROM channel_voice_supersedes WHERE superseded_run_id=@id", readOnly);
                await voice.CompleteAsync(combined, "ok");
                await HeardAsync(combined, "ok");
                var effect = await McpTurnAsync("i1", "docs__lookup", "docs__deploy");
                var waiting = await voice.SayAsync("j1", "ann", null, "Runner, more");
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(waiting));
                Assert.Equal("running", await voice.RunStateAsync(effect));
                // A tool the run's catalogue does not name is never assumed read-only.
                await ExecuteAsync(voice.Cs, "UPDATE runs SET mcp_tools='[]'::jsonb WHERE id=@id", effect);
                await ExecuteAsync(voice.Cs, "DELETE FROM tool_executions WHERE run_id=@id AND provider_tool_name='docs__deploy'", effect);
                await ExecuteAsync(voice.Cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id", waiting);
                await voice.ProcessHeadAsync();
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(waiting));
                // The registry is instance-wide: every conversation on this schema lists this server until it goes.
                await McpTestServices.RemoveServerAsync(voice.Cs, "docs");
            }, requireAgentName: true);
        }

        [PostgreSqlFact]
        public async Task RowsOtherWorkHoldsDeferTheDecisionAndTheReplacedTurnCannotStartItsTool()
        {
            await WithVoiceFixtureAsync("contended", async voice =>
            {
                var first = await voice.SayAsync("a1", "allowed", "james", "Nova, back up the files");
                var r1 = await voice.RunOfAsync(first);
                await voice.StartAsync(r1);
                // Requested but not started: nothing has run, so the turn can still be replaced.
                await voice.ToolAsync(r1, ExecTool.Name, 1, finished: false);
                var tool = await ScalarAsync<Guid>(voice.Cs, "SELECT id FROM tool_executions WHERE run_id=@id", r1);
                await ExecuteAsync(voice.Cs, "UPDATE tool_executions SET status='pending', started_at=NULL WHERE id=@id", tool);
                await voice.ReceiveAsync("b1", "ann", null, "and the photos");

                // While other work holds the run or one of its tools (the run worker saving or starting
                // a tool), nothing is decided: the utterance waits and the turn is untouched.
                foreach (var (table, id) in new[] { ("runs", r1), ("tool_executions", tool) })
                {
                    await using var connection = new NpgsqlConnection(voice.Cs);
                    await connection.OpenAsync();
                    await using var hold = await connection.BeginTransactionAsync();
                    await using (var command = new NpgsqlCommand($"SELECT 1 FROM {table} WHERE id=@id FOR UPDATE", connection, hold))
                    {
                        command.Parameters.AddWithValue("id", id);
                        Assert.NotNull(await command.ExecuteScalarAsync());
                    }
                    var waiting = await voice.ProcessHeadAsync();
                    Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(waiting.Id));
                    Assert.Equal("running", await voice.RunStateAsync(r1));
                    Assert.Equal(0L, await voice.SupersedesAsync());
                    await hold.RollbackAsync();
                }

                var second = (await voice.ProcessHeadAsync()).Id;
                Assert.Equal("cancelled:hidden", await voice.RunStateAsync(r1));
                Assert.Equal("[user: james]: Nova, back up the files\n\n[user: Ann]: and the photos",
                    await voice.InputAsync(await voice.RunOfAsync(second)));
                // The replaced turn's worker can no longer start the tool it had requested.
                var claim = new RunWorker.RunClaim(r1, voice.Owner, voice.Conversation.Id, Guid.NewGuid(), "Local",
                    voice.ProviderType, null, "m", null, TimeSpan.FromMinutes(1));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    RunWorker.PersistToolStartedAsync(voice.Cs, claim, tool, CancellationToken.None));
                Assert.Equal("execution_failed:true", await ScalarAsync<string>(voice.Cs,
                    "SELECT status || ':' || (started_at IS NULL)::text FROM tool_executions WHERE id=@id", tool));
                // Output its worker was saving without the run lock when the supersede committed still
                // belongs to the hidden run: the model never sees it.
                var late = Guid.NewGuid();
                await ExecuteAsync(voice.Cs, """
                    INSERT INTO reasoning_messages (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                    SELECT @id, owner_user_id, conversation_id, id, 20, 'late thought' FROM runs WHERE id=@owner
                    """, late, r1);
                Assert.False(await ScalarAsync<bool>(voice.Cs,
                    $"SELECT {TranscriptVisibility.ToolSql("r")} FROM reasoning_messages r WHERE r.id=@id", late));
            });
        }

        [PostgreSqlFact]
        public async Task ProvidersRunningTheirOwnToolsAndUnclaimedTurnsAreJudgedByWhatTheyMayHaveRun()
        {
            await WithVoiceFixtureAsync("providers", async voice =>
            {
                // Claimed by a provider that runs tools in its own process: final, even without a recorded tool.
                var first = await voice.SayAsync("a1", "allowed", "james", "first");
                var r1 = await voice.RunOfAsync(first);
                await voice.StartAsync(r1, ProviderTypes.ClaudeCode);
                var second = await voice.SayAsync("b1", "ann", null, "second");
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(second));
                // Generated but unheard, it still stands.
                await voice.CompleteAsync(r1, "done");
                Assert.Equal(second, (await voice.ProcessHeadAsync()).Id);
                Assert.Equal("succeeded", await voice.RunStateAsync(r1));
                var r2 = await voice.RunOfAsync(second);
                Assert.Equal("[user: Ann]: second", await voice.InputAsync(r2));

                // Queued and never claimed: nothing ran, so it is replaced, whatever its provider.
                Assert.Equal("queued", await voice.RunStateAsync(r2));
                await ExecuteAsync(voice.Cs, $"UPDATE runs SET provider_type='{ProviderTypes.ClaudeCode}' WHERE id=@id", r2);
                var third = await voice.SayAsync("c1", "allowed", "james", "third");
                Assert.Equal("cancelled:hidden", await voice.RunStateAsync(r2));
                Assert.Equal("[user: Ann]: second\n\n[user: james]: third", await voice.InputAsync(await voice.RunOfAsync(third)));
            });
        }

        [PostgreSqlFact]
        public async Task SupersedeStopsAtItsBoundsSoTheAgentAlwaysAnswers()
        {
            await WithVoiceFixtureAsync("bounds", async voice =>
            {
                var events = new List<Guid> { await voice.SayAsync("u0", "allowed", "james", "u0") };
                for (var index = 1; index <= ChannelVoiceCoalescing.MaximumSupersedes; index++)
                {
                    await voice.StartAsync(await voice.RunOfAsync(events[^1]));
                    events.Add(await voice.SayAsync($"u{index}", index % 2 == 0 ? "allowed" : "ann", null, $"u{index}"));
                }
                var last = await voice.RunOfAsync(events[^1]);
                foreach (var id in events) Assert.Equal(last, await voice.RunOfAsync(id));
                Assert.Equal(ChannelVoiceCoalescing.MaximumSupersedes, await ScalarAsync<int>(voice.Cs,
                    "SELECT generation FROM channel_voice_supersedes WHERE combined_run_id=@id", last));
                // A fourth supersede is refused: the turn finishes, and the next utterance is its own turn.
                await voice.StartAsync(last);
                var over = await voice.SayAsync("u4", "ann", null, "u4");
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(over));
                await voice.CompleteAsync(last, "answered");
                await voice.ProcessHeadAsync();
                Assert.Equal("succeeded", await voice.RunStateAsync(last));
                Assert.Equal("[user: Ann]: u4", await voice.InputAsync(await voice.RunOfAsync(over)));

                // Twenty seconds after a batch's first utterance, supersede stops too.
                var next = await voice.RunOfAsync(over);
                await voice.StartAsync(next);
                await ExecuteAsync(voice.Cs, """
                    UPDATE channel_inbound_events SET created_at=clock_timestamp() - interval '21 seconds' WHERE id=@id
                    """, over);
                var late = await voice.SayAsync("u5", "allowed", "james", "u5");
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(late));
                Assert.Equal("running", await voice.RunStateAsync(next));
                await ExecuteAsync(voice.Cs, """
                    UPDATE channel_inbound_events SET created_at=clock_timestamp() - interval '15 seconds' WHERE id=@id
                    """, over);
                await voice.ProcessHeadAsync();
                Assert.Equal("cancelled:hidden", await voice.RunStateAsync(next));

                // A batch over the size bound waits whole: the superseded utterances are never dropped.
                var big = await voice.RunOfAsync(late);
                await voice.StartAsync(big);
                await ExecuteAsync(voice.Cs, """
                    UPDATE channel_inbound_events SET content=repeat('é', 20000), created_at=now(), updated_at=now() WHERE run_id=@id
                    """, big);
                var tooBig = await voice.SayAsync("u6", "ann", null, "u6");
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(tooBig));
            });
        }

        [PostgreSqlFact]
        public async Task WithTheOptionOffEveryUtteranceIsItsOwnTurnAsBefore()
        {
            await WithVoiceFixtureAsync("off", async voice =>
            {
                var first = await voice.SayAsync("a1", "allowed", "james", "Nova, hi");
                var r1 = await voice.RunOfAsync(first);
                await voice.StartAsync(r1);
                var second = await voice.SayAsync("b1", "ann", null, "and me");
                Assert.Equal("received:waiting_for_active_run", await voice.EventAsync(second));
                await voice.ReceiveAsync("c1", "allowed", "james", "and again");
                await voice.CompleteAsync(r1, "hello");
                await voice.ProcessHeadAsync();
                var r2 = await voice.RunOfAsync(second);
                Assert.Equal("[user: Ann]: and me", await voice.InputAsync(r2));
                Assert.Equal($"channel:{second:N}:0", await ScalarAsync<string>(voice.Cs, "SELECT request_id FROM runs WHERE id=@id", r2));
                Assert.Equal("received:", await voice.EventAsync(
                    await ScalarAsync<Guid>(voice.Cs, "SELECT id FROM channel_inbound_events WHERE event_key='message:c1' AND owner_user_id=@id", voice.Owner)));
                await voice.CompleteAsync(r2, "hi Ann");
                var third = (await voice.ProcessHeadAsync()).Id;
                Assert.Equal("[user: james]: and again", await voice.InputAsync(await voice.RunOfAsync(third)));
                Assert.Equal(("succeeded", "succeeded"), (await voice.RunStateAsync(r1), await voice.RunStateAsync(r2)));
                Assert.Equal(0L, await voice.SupersedesAsync());
                Assert.Equal(3L, await voice.RunCountAsync());
            }, coalescing: false);
        }

        [PostgreSqlFact]
        public async Task AReplyThatLosesItsVoiceChannelEndsSkippedBeforeAudioAndIndeterminateAfter()
        {
            await WithVoiceFixtureAsync("media-lost", async voice =>
            {
                foreach (var (key, heard) in new[] { ("a1", false), ("b1", true) })
                {
                    var run = await voice.RunOfAsync(await voice.SayAsync(key, "allowed", "james", "hello"));
                    await voice.CompleteAsync(run, "a long reply");
                    await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                    var delivery = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                    // A later chunk finds the bot gone after the first chunk was handed over (and heard).
                    if (heard) Assert.True(await voice.Outbox.MarkFirstAudioAsync(delivery, CancellationToken.None));
                    var (status, _, error) = ChannelVoiceOutboxWorker.MediaLost(firstChunk: !heard);
                    await voice.Outbox.CompleteAsync(delivery, status, error, CancellationToken.None);
                    Assert.Equal(heard ? "indeterminate" : "skipped", await ScalarAsync<string>(voice.Cs,
                        "SELECT status FROM channel_voice_outbox WHERE id=@id", delivery.Id));
                }
            }, coalescing: false);
        }

        [PostgreSqlFact]
        public async Task ACombinedTurnReplaysByItsEventsWithoutAnotherRun()
        {
            await WithVoiceFixtureAsync("replay", async voice =>
            {
                var first = await voice.SayAsync("a1", "allowed", "james", "first");
                var r1 = await voice.RunOfAsync(first);
                await voice.CompleteAsync(r1, "one");
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.True(await voice.Outbox.MarkFirstAudioAsync(Require(await voice.Outbox.ClaimAsync(CancellationToken.None)),
                    CancellationToken.None));
                await voice.ReceiveAsync("b1", "ann", null, "second");
                await voice.ReceiveAsync("c1", "allowed", "james", "third");
                var second = (await voice.ProcessHeadAsync()).Id;
                var combined = await voice.RunOfAsync(second);
                var third = await ScalarAsync<Guid>(voice.Cs,
                    "SELECT id FROM channel_inbound_events WHERE event_key='message:c1' AND owner_user_id=@id", voice.Owner);
                Assert.Equal(combined, await voice.RunOfAsync(third));
                Assert.Equal("[user: Ann]: second\n\n[user: james]: third", await voice.InputAsync(combined));
                await voice.CompleteAsync(combined, "two");
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.True(await voice.Outbox.MarkFirstAudioAsync(Require(await voice.Outbox.ClaimAsync(CancellationToken.None)),
                    CancellationToken.None));

                // The same events again (an at-least-once redelivery of the same revisions) replay that turn.
                await ExecuteAsync(voice.Cs, """
                    UPDATE channel_inbound_events SET status='received', disposition=NULL, run_id=NULL, available_at=clock_timestamp()
                    WHERE event_key IN ('message:b1', 'message:c1') AND owner_user_id=@id
                    """, voice.Owner);
                Assert.Equal(second, (await voice.ProcessHeadAsync()).Id);
                Assert.Equal((combined, combined), (await voice.RunOfAsync(second), await voice.RunOfAsync(third)));
                Assert.Equal(("admitted:turn_admitted", "admitted:turn_admitted"),
                    (await voice.EventAsync(second), await voice.EventAsync(third)));
                Assert.Equal(2L, await voice.RunCountAsync());
            });
        }

        [PostgreSqlFact]
        public async Task AnUtteranceCarriedByACombinedTurnIsNeitherEditedNorDeletedAlone()
        {
            await WithVoiceFixtureAsync("mutation", async voice =>
            {
                var first = await voice.SayAsync("a1", "allowed", "james", "Nova, book a table");
                var second = await voice.SayAsync("b1", "ann", null, "for four");
                var combined = await voice.RunOfAsync(second);
                Assert.Equal(combined, await voice.RunOfAsync(first));
                var input = await voice.InputAsync(combined);
                var mutations = voice.Services.GetRequiredService<ChannelMessageMutationService>();
                await mutations.ReceiveAsync(voice.Account, new("a1:edit", "edit", "a1", "server", "channel", "Nova, cancel"),
                    CancellationToken.None);
                await mutations.ReceiveAsync(voice.Account, new("b1:delete", "delete", "b1", "server", "channel"),
                    CancellationToken.None);
                Assert.Equal("ignored:combined_voice_turn ignored:combined_voice_turn", await ScalarAsync<string>(voice.Cs, """
                    SELECT string_agg(status || ':' || disposition, ' ' ORDER BY event_key)
                    FROM channel_message_mutations WHERE owner_user_id=@id
                    """, voice.Owner));
                // The combined turn, and every utterance it carries, is unchanged.
                Assert.Equal(input, await voice.InputAsync(combined));
                Assert.Equal("queued", await voice.RunStateAsync(combined));
                Assert.Equal(("admitted:turn_admitted", "admitted:turn_admitted"),
                    (await voice.EventAsync(first), await voice.EventAsync(second)));
                Assert.Equal("Nova, book a table", await ScalarAsync<string>(voice.Cs,
                    "SELECT content FROM channel_inbound_events WHERE id=@id", first));
            });
        }
    }
}
