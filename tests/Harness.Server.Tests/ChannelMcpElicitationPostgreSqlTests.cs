using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// An MCP server's request for input during a channel-originated run is presented where the run's
// turn came from. Answers to a presented question resolve the request without waiting for the
// run that asks, and are never admitted as turns or steering.
public sealed partial class ChannelTransportPostgreSqlTests
{
    private const string EnumSchema = """
        {"type":"object","properties":{"target":{"type":"string","title":"Target","oneOf":[
            {"const":"staging","title":"Staging"},{"const":"production","title":"Production"}]}},"required":["target"]}
        """;

    private sealed record ElicitationFixture(string ConnectionString, Guid OwnerId, Guid ConversationId, Guid RunId, Guid ServerId,
        ChannelAccountContext Account, ChannelInboxStore Inbox, ChannelInboxWorker Worker, McpElicitationService Service,
        ChannelMcpElicitationPresenter Presenter, McpStore Store, AssistantDeltaBroadcaster Broadcaster, RecordingQuestionPlugin Cards,
        ChannelMcpElicitationCardWorker CardWorker, HttpClient Client, IServiceProvider Services);

    private static async Task RunElicitationFixtureAsync(string name, Func<ElicitationFixture, CancellationToken, Task> body)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"channel-mcp-{name}-{Guid.NewGuid():N}", "Channel MCP"));
        using var calls = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        McpElicitationService? service = null;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(cs, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
            var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                JsonSerializer.SerializeToElement(new { }));
            var presenter = new ChannelMcpElicitationPresenter(factory.Services.GetRequiredService<IConfiguration>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelMcpElicitationCardWakeSignal>());
            service = McpTestServices.Elicitations(factory.Services.GetRequiredService<McpStore>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(), TimeSpan.FromMinutes(2), presenter);
            var cards = new RecordingQuestionPlugin();
            var cardWorker = new ChannelMcpElicitationCardWorker(factory.Services.GetRequiredService<IConfiguration>(),
                new ChannelAdapterCatalog([cards]), factory.Services.GetRequiredService<ChannelMcpElicitationCardWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(), TimeProvider.System,
                NullLogger<ChannelMcpElicitationCardWorker>.Instance);
            var worker = new ChannelInboxWorker(
                factory.Services.GetRequiredService<ChannelInboxStore>(),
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
                factory.Services.GetRequiredService<ProviderPluginDescriptorCatalog>(),
                service);
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var token = TestContext.Current.CancellationToken;

            // The run that asks was started from the channel and is still running.
            await inbox.ReceiveAsync(account, Envelope("first", "allowed", "Ship the release"), token);
            await worker.ProcessAsync(Require(await inbox.ClaimAsync(token)), token);
            var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE event_key='message:first' AND owner_user_id=@id", owner.Id);
            await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id", run, owner.Id);
            var serverId = Guid.NewGuid();
            await McpTestServices.RemoveServerAsync(cs, "deploy");
            await ExecuteAsync(cs, "INSERT INTO mcp_servers(id, created_by_user_id, name, url) VALUES (@id, @owner, 'deploy', 'https://deploy.example/mcp')",
                serverId, owner.Id);
            await body(new(cs, owner.Id, conversation.Id, run, serverId, account, inbox, worker, service, presenter,
                factory.Services.GetRequiredService<McpStore>(), factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                cards, cardWorker, client, factory.Services), calls.Token);
        }
        finally
        {
            await calls.CancelAsync();
            if (service is not null) await service.StopAsync(CancellationToken.None);
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    // Starts a request of the fixture's run; it waits for its answer in the background.
    private static Task<McpElicitationResponse> Ask(ElicitationFixture fixture, McpElicitationRequest request, CancellationToken token,
        McpElicitationService? service = null) =>
        Task.Run(() => (service ?? fixture.Service).For(new McpElicitationService.CallContext(fixture.OwnerId, fixture.ConversationId,
            fixture.RunId, Guid.NewGuid(), fixture.ServerId, "deploy", "deploy__ship")).ElicitAsync(request, token), token);

    private static McpElicitationRequest Form(string message, string schema) =>
        new("form", message, JsonDocument.Parse(schema).RootElement.Clone(), null);

    // The request's id once it is pending and, when it is presented in the channel, enqueued there.
    private static async Task<Guid> PendingAsync(ElicitationFixture fixture, string message, bool presented = true)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(deadline.Token);
                await using var command = new NpgsqlCommand("""
                    SELECT e.id FROM mcp_elicitations e
                    WHERE e.conversation_id=@conversation AND e.message=@message AND e.status='pending'
                      AND (NOT @presented OR EXISTS (SELECT 1 FROM channel_outbox o WHERE o.source_elicitation_id=e.id));
                    """, connection);
                command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                command.Parameters.AddWithValue("message", message);
                command.Parameters.AddWithValue("presented", presented);
                if (await command.ExecuteScalarAsync(deadline.Token) is Guid id) return id;
            }
            await Task.Delay(25, deadline.Token);
        }
    }

    private static Task<string> Disposition(ElicitationFixture fixture, Guid eventId) =>
        ScalarAsync<string>(fixture.ConnectionString, "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", eventId);

    private static Task<string> Reply(ElicitationFixture fixture, Guid eventId) =>
        ScalarAsync<string>(fixture.ConnectionString, "SELECT content FROM channel_outbox WHERE source_event_id=@id AND NOT presentation_pending", eventId);

    private static async Task<ChannelInboundReceipt> ReceiveAndProcessAsync(ElicitationFixture fixture, ChannelInboundEnvelope envelope,
        CancellationToken token)
    {
        await fixture.Inbox.ReceiveAsync(fixture.Account, envelope, token);
        var receipt = Require(await fixture.Inbox.ClaimAsync(token));
        Assert.Equal(envelope.EventKey, receipt.EventKey);
        await fixture.Worker.ProcessAsync(receipt, token);
        return receipt;
    }

    private static async Task<IReadOnlyList<McpElicitationService.View>> McpElicitationServicePendingAsync(ElicitationFixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return await McpElicitationService.ListPendingAsync(connection, null, fixture.OwnerId, fixture.ConversationId,
            TestContext.Current.CancellationToken);
    }

    // --- Retiring the question card once its request is no longer pending -------------------

    internal sealed class RecordingQuestionPlugin : IChannelPlugin, IChannelOutboundTextCapability, IChannelOutboundGroupMessagesCapability,
        IChannelQuestionRetirementCapability
    {
        internal List<ChannelQuestionRetirement> Retired { get; } = [];
        internal int FailuresRemaining { get; set; }
        internal bool Gone { get; set; }
        internal bool Disconnected { get; set; }

        public ChannelPluginDescriptor Descriptor { get; } = new(CloakChannelAdapter.Type, "Question card test",
            ChannelCapabilities.OutboundText | ChannelCapabilities.OutboundGroupMessages, []);

        public Task RetireQuestionAsync(ChannelAccountContext account, ChannelQuestionRetirement retirement, CancellationToken cancellationToken)
        {
            if (Gone) throw new ChannelQuestionRetirementNotRecoverableException("Cloak could not find the question card in its conversation.");
            if (Disconnected) throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new ChannelProtocolException("Question card retirement failed for testing.");
            }
            Retired.Add(retirement);
            return Task.CompletedTask;
        }
    }

    // The card was delivered: the outbox reports it sent with its native message id.
    private static Task SentAsync(ElicitationFixture fixture, Guid elicitationId, string messageId) =>
        ExecuteAsync(fixture.ConnectionString, $"""
            UPDATE channel_outbox SET status='sent', external_message_id='{messageId}', dispatched_at=clock_timestamp(),
                updated_at=clock_timestamp()
            WHERE source_elicitation_id=@id
            """, elicitationId, fixture.OwnerId);

    private static Task<bool> RetiredAsync(ElicitationFixture fixture, Guid elicitationId) =>
        ScalarAsync<bool>(fixture.ConnectionString,
            "SELECT elicitation_retired_at IS NOT NULL FROM channel_outbox WHERE source_elicitation_id=@id", elicitationId);

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelMcpElicitationPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ASimpleRequestIsAQuestionWhoseAnswersResolveItWithoutWaitingForTheRun() =>
            await RunElicitationFixtureAsync("question", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                // An earlier message waits for the active run: answers must not queue behind it.
                var waiting = await ReceiveAndProcessAsync(fixture, Envelope("waiting", "allowed", "Also check the logs"), token);
                Assert.StartsWith("received/waiting_for_", await Disposition(fixture, waiting.Id), StringComparison.Ordinal);
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() + interval '1 hour' WHERE id=@id",
                    waiting.Id, fixture.OwnerId);

                // Enum: presented as a question naming the server, answered with its button.
                var answered = Ask(fixture, Form("Where should it go?", EnumSchema), token);
                var id = await PendingAsync(fixture, "Where should it go?");
                var presentation = JsonDocument.Parse(await ScalarAsync<string>(cs,
                    "SELECT presentation::text FROM channel_outbox WHERE source_elicitation_id=@id AND NOT presentation_pending", id)).RootElement;
                Assert.Equal("question", presentation.GetProperty("kind").GetString());
                var question = presentation.GetProperty("question");
                Assert.Equal(id.ToString("D"), question.GetProperty("id").GetString());
                Assert.Equal("MCP server 'deploy' asks: Where should it go?\n\nTarget", question.GetProperty("prompt").GetString());
                Assert.Equal(["Staging", "Production", "Decline request", "Cancel request"],
                    question.GetProperty("choices").EnumerateArray().Select(choice => choice.GetProperty("label").GetString()));
                // It replies to the message that started the run, like the run's own replies.
                Assert.Equal(await ScalarAsync<Guid>(cs, "SELECT channel_origin_event_id FROM runs WHERE id=@id", fixture.RunId),
                    await ScalarAsync<Guid>(cs, "SELECT source_event_id FROM channel_outbox WHERE source_elicitation_id=@id", id));
                Assert.StartsWith("MCP server 'deploy' asks: Where should it go?\n\nTarget\n\n1. Staging\n2. Production\n3. Decline request",
                    await ScalarAsync<string>(cs, "SELECT content FROM channel_outbox WHERE source_elicitation_id=@id", id), StringComparison.Ordinal);

                var press = await ReceiveAndProcessAsync(fixture, Envelope("interaction:1", "allowed", "Production") with { QuestionId = id }, token);
                var response = await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.Equal(("accept", "production"), (response.Action, response.Content!["target"].GetString()));
                Assert.Equal("admitted/mcp_elicitation_answered", await Disposition(fixture, press.Id));
                Assert.True(await ScalarAsync<bool>(cs, "SELECT run_id IS NULL FROM channel_inbound_events WHERE id=@id", press.Id));
                Assert.Equal("Sent “Production” to MCP server 'deploy'.", await Reply(fixture, press.Id));
                Assert.Equal("accepted", await ScalarAsync<string>(cs, "SELECT status FROM mcp_elicitations WHERE id=@id", id));

                // Boolean: a numbered reply.
                answered = Ask(fixture, Form("Proceed with the rollout?",
                    """{"type":"object","properties":{"confirm":{"type":"boolean","title":"Proceed"}}}"""), token);
                id = await PendingAsync(fixture, "Proceed with the rollout?");
                await SentAsync(fixture, id, "card-proceed");
                var numbered = await ReceiveAndProcessAsync(fixture, Envelope("yes", "allowed", "1"), token);
                response = await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.Equal(("accept", JsonValueKind.True), (response.Action, response.Content!["confirm"].ValueKind));
                Assert.Equal("Sent “Yes” to MCP server 'deploy'.", await Reply(fixture, numbered.Id));

                // Decline by its number, cancel by its label (ignoring case).
                answered = Ask(fixture, Form("Which region?", EnumSchema), token);
                id = await PendingAsync(fixture, "Which region?");
                await SentAsync(fixture, id, "card-region");
                var decline = await ReceiveAndProcessAsync(fixture, Envelope("decline", "allowed", "3"), token);
                response = await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.Equal("decline", response.Action);
                Assert.Null(response.Content);
                Assert.Equal("Declined the request from MCP server 'deploy'.", await Reply(fixture, decline.Id));
                answered = Ask(fixture, Form("Which region now?", EnumSchema), token);
                id = await PendingAsync(fixture, "Which region now?");
                await SentAsync(fixture, id, "card-region-now");
                var cancel = await ReceiveAndProcessAsync(fixture, Envelope("cancel", "allowed", "cancel REQUEST"), token);
                Assert.Equal("cancel", (await answered.WaitAsync(TimeSpan.FromSeconds(10), token)).Action);
                Assert.Equal("Cancelled the request from MCP server 'deploy'.", await Reply(fixture, cancel.Id));

                // While a question is pending, other text is not an answer and keeps its FIFO place.
                answered = Ask(fixture, Form("Last question?", EnumSchema), token);
                id = await PendingAsync(fixture, "Last question?");
                var chatter = await ReceiveAndProcessAsync(fixture, Envelope("chatter", "allowed", "What is going on?"), token);
                Assert.Equal("received/waiting_for_earlier_message", await Disposition(fixture, chatter.Id));
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() + interval '1 hour' WHERE id=@id",
                    chatter.Id, fixture.OwnerId);
                // With two questions pending a typed number is ambiguous, so it is not an answer either.
                var second = Ask(fixture, Form("Another question?", EnumSchema), token);
                var secondId = await PendingAsync(fixture, "Another question?");
                var ambiguous = await ReceiveAndProcessAsync(fixture, Envelope("ambiguous", "allowed", "1"), token);
                Assert.Equal("received/waiting_for_earlier_message", await Disposition(fixture, ambiguous.Id));
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() + interval '1 hour' WHERE id=@id",
                    ambiguous.Id, fixture.OwnerId);
                Assert.Equal(2, (await McpElicitationServicePendingAsync(fixture)).Count);

                // A control of a request answered elsewhere (the web UI) is stale.
                Assert.Equal("declined", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, id, "decline", null, token));
                Assert.Equal("decline", (await answered.WaitAsync(TimeSpan.FromSeconds(10), token)).Action);
                var stale = await ReceiveAndProcessAsync(fixture, Envelope("interaction:2", "allowed", "Staging") with { QuestionId = id }, token);
                Assert.Equal("ignored/stale_mcp_elicitation", await Disposition(fixture, stale.Id));
                Assert.Equal("That MCP request for input is no longer pending: it was already answered, or it expired or was cancelled.", await Reply(fixture, stale.Id));
                var cancelPress = await ReceiveAndProcessAsync(fixture, Envelope("interaction:3", "allowed", "cancel") with { QuestionId = secondId }, token);
                Assert.Equal("cancel", (await second.WaitAsync(TimeSpan.FromSeconds(10), token)).Action);
                Assert.Equal("admitted/mcp_elicitation_answered", await Disposition(fixture, cancelPress.Id));

                // Beside an open question of the agent (ask_user) a typed number could mean either, so only a reply to the
                // request's message answers the request.
                await ExecuteAsync(cs, """
                    WITH call AS (
                        INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                            provider_turn_id, provider_tool_name, provider_arguments_json, command, status, provider_result_content, exit_code,
                            requested_at, started_at, completed_at)
                        SELECT gen_random_uuid(), r.owner_user_id, c.agent_id, r.conversation_id, r.id, 900, 900, 'ask', gen_random_uuid(), 'ask_user',
                            '{"questions":[{"prompt":"Which color?","choices":["Red","Blue"]}]}', 'ask_user', 'succeeded', '{"status":"awaiting_user"}', 0,
                            clock_timestamp(), clock_timestamp(), clock_timestamp()
                        FROM runs r JOIN conversations c ON c.id=r.conversation_id WHERE r.id=@id
                        RETURNING conversation_id, owner_user_id, run_id, id)
                    INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                    SELECT conversation_id, owner_user_id, run_id, id FROM call;
                    """, fixture.RunId);
                answered = Ask(fixture, Form("One more question?", EnumSchema), token);
                id = await PendingAsync(fixture, "One more question?");
                var either = await ReceiveAndProcessAsync(fixture, Envelope("either", "allowed", "1"), token);
                Assert.Equal("received/waiting_for_earlier_message", await Disposition(fixture, either.Id));
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() + interval '1 hour' WHERE id=@id",
                    either.Id, fixture.OwnerId);
                await ExecuteAsync(cs, """
                    UPDATE channel_outbox SET status='sent', dispatched_at=clock_timestamp(), external_message_id='request-card' WHERE source_elicitation_id=@id
                    """, id);
                await ReceiveAndProcessAsync(fixture, Envelope("reply", "allowed", "1") with
                {
                    RepliedTo = new("request-card", "bot", DateTime.UtcNow, "Question")
                }, token);
                Assert.Equal("staging", (await answered.WaitAsync(TimeSpan.FromSeconds(10), token)).Content!["target"].GetString());
                Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pending_user_questions WHERE conversation_id=@id", fixture.ConversationId));

                // No answer became a turn or steering: the run's input and the conversation's runs are unchanged.
                Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", fixture.ConversationId));
                Assert.Equal("Ship the release", await ScalarAsync<string>(cs, "SELECT string_agg(content, '|') FROM messages WHERE run_id=@id AND role='user'", fixture.RunId));
                Assert.Equal("received", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id));
            });

        // A "yes" to somebody else, or one written before the request was shown, must not approve a call.
        [PostgreSqlFact]
        public async Task ATypedAnswerIsTheNextMessageAfterTheRequestOrAReplyToIt() =>
            await RunElicitationFixtureAsync("next", async (fixture, token) =>
            {
                async Task OrdinaryAsync(string id, string text)
                {
                    var said = await ReceiveAndProcessAsync(fixture, Envelope(id, "allowed", text), token);
                    Assert.StartsWith("received/waiting_for_", await Disposition(fixture, said.Id), StringComparison.Ordinal);
                    await ExecuteAsync(fixture.ConnectionString, "UPDATE channel_inbound_events SET available_at=clock_timestamp() + interval '1 hour' WHERE id=@id",
                        said.Id, fixture.OwnerId);
                }
                var answered = Ask(fixture, Form("Proceed with the rollout?",
                    """{"type":"object","properties":{"confirm":{"type":"boolean","title":"Proceed"}}}"""), token);
                var request = await PendingAsync(fixture, "Proceed with the rollout?");
                await OrdinaryAsync("before", "Yes");
                await SentAsync(fixture, request, "card");
                await OrdinaryAsync("between", "What does it change?");
                await OrdinaryAsync("after", "yes");
                await OrdinaryAsync("number", "1");
                Assert.False(answered.IsCompleted);
                var reply = await ReceiveAndProcessAsync(fixture, Envelope("reply", "allowed", "yes") with { RepliedTo = new("card", "bot", DateTime.UtcNow, "Question") }, token);
                Assert.Equal(JsonValueKind.True, (await answered.WaitAsync(TimeSpan.FromSeconds(10), token)).Content!["confirm"].ValueKind);
                Assert.Equal("admitted/mcp_elicitation_answered", await Disposition(fixture, reply.Id));
            });

        // A "yes" whose request cannot be known for certain approves nothing and goes on as an ordinary message.
        [PostgreSqlFact]
        public async Task ATypedYesThatCouldMeanSomethingElseIsNoAnswer() =>
            await RunElicitationFixtureAsync("unclear", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                async Task<(Guid Request, Task<McpElicitationResponse> Answered)> AskedAsync(string name)
                {
                    var answered = Ask(fixture, Form(name, """{"type":"object","properties":{"confirm":{"type":"boolean","title":"Proceed"}}}"""), token);
                    return (await PendingAsync(fixture, name), answered);
                }
                async Task DeclineAsync(Guid request, Task<McpElicitationResponse> answered)
                {
                    Assert.False(answered.IsCompleted);
                    await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, request, "decline", null, token);
                    await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
                }
                async Task OrdinaryAsync(ChannelInboundReceipt said)
                {
                    Assert.StartsWith("received/waiting_for_", await Disposition(fixture, said.Id), StringComparison.Ordinal);
                    await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() + interval '1 hour' WHERE id=@id", said.Id, fixture.OwnerId);
                }
                Task SendingAsync(Guid request) => ExecuteAsync(cs, """
                    WITH claimed AS (UPDATE channel_outbox SET status='sending', attempt_count=1, updated_at=clock_timestamp() WHERE source_elicitation_id=@id RETURNING id)
                    INSERT INTO channel_delivery_attempts (id, outbox_id, attempt_number, outcome) SELECT gen_random_uuid(), id, 1, 'sending' FROM claimed
                    """, request);
                // Somebody else's message; who may not talk to the agent counts too, and never becomes work.
                Task StrangerAsync(string id) => fixture.Inbox.ReceiveAsync(fixture.Account, Envelope(id, "stranger", "Shall we order lunch?"), token);
                async Task UnclearAsync(string name, Func<Guid, Task> arrange, Func<ChannelInboundEnvelope, ChannelInboundEnvelope>? change = null)
                {
                    var (request, answered) = await AskedAsync(name);
                    await arrange(request);
                    var said = Envelope(name, "allowed", "yes");
                    await OrdinaryAsync(await ReceiveAndProcessAsync(fixture, change?.Invoke(said) ?? said, token));
                    await DeclineAsync(request, answered);
                }

                await UnclearAsync("reply to another message", request => SentAsync(fixture, request, "card-1"),
                    said => said with { RepliedTo = new("lunch", "ann", DateTime.UtcNow, "Shall we order lunch?") });
                var before = DateTime.UtcNow;
                await UnclearAsync("written before the card, delivered after it", request => SentAsync(fixture, request, "card-2"),
                    said => said with { OccurredAt = before });
                foreach (var status in new[] { "indeterminate", "rejected" })
                    await UnclearAsync("card " + status, request => ExecuteAsync(cs,
                        $"UPDATE channel_outbox SET status='{status}', dispatched_at=clock_timestamp(), updated_at=clock_timestamp() WHERE source_elicitation_id=@id", request));
                await UnclearAsync("a stranger wrote", async request =>
                {
                    await SentAsync(fixture, request, "card-3");
                    await StrangerAsync("lunch-1");
                });
                await UnclearAsync("a stranger wrote while the card was being sent", async request =>
                {
                    await SendingAsync(request);
                    await StrangerAsync("lunch-2");
                    await SentAsync(fixture, request, "card-4");
                });
                await UnclearAsync("a command between", async request =>
                {
                    await SentAsync(fixture, request, "card-5");
                    await fixture.Inbox.ReceiveAsync(fixture.Account, Envelope("status", "allowed", null) with { Kind = "command", CommandName = "status" }, token);
                    await ExecuteAsync(cs, "UPDATE channel_inbound_events SET status='ignored' WHERE owner_user_id=@id AND kind='command'", fixture.OwnerId);
                });
                await UnclearAsync("the agent's next message is being sent", async request =>
                {
                    await SentAsync(fixture, request, "card-6");
                    await PostToChannelAsync(cs, await ScalarAsync<Guid>(cs, "SELECT channel_origin_event_id FROM runs WHERE id=@id", fixture.RunId), new("Shall I tell the others?", null));
                    await ExecuteAsync(cs, """
                        WITH claimed AS (UPDATE channel_outbox SET status='sending', attempt_count=1, dispatched_at=NULL, external_message_id=NULL
                            WHERE owner_user_id=@id AND content='Shall I tell the others?' RETURNING id)
                        INSERT INTO channel_delivery_attempts (id, outbox_id, attempt_number, outcome) SELECT gen_random_uuid(), id, 1, 'sending' FROM claimed
                        """, fixture.OwnerId);
                });
                await ExecuteAsync(cs, "DELETE FROM channel_outbox WHERE owner_user_id=@id AND status='sending'", fixture.OwnerId);
                // Messages that were missed while the connection was down can still be on their way.
                await UnclearAsync("a new connection", async request =>
                {
                    await SentAsync(fixture, request, "card-7");
                    await ExecuteAsync(cs, "INSERT INTO channel_account_runtime (account_id, status, connected_at) VALUES (@id, 'ready', clock_timestamp())", fixture.Account.Id);
                });

                // Two requests: "yes" names neither, also after one of them ended.
                var (first, firstAnswered) = await AskedAsync("first of two");
                await SentAsync(fixture, first, "card-8");
                var (second, secondAnswered) = await AskedAsync("second of two");
                await SentAsync(fixture, second, "card-9");
                async Task AgainAsync(ChannelInboundReceipt said)
                {
                    await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id", said.Id, fixture.OwnerId);
                    var again = Require(await fixture.Inbox.ClaimAsync(token));
                    Assert.Equal(said.Id, again.Id);
                    await fixture.Worker.ProcessAsync(again, token);
                    await OrdinaryAsync(again);
                }
                var both = await ReceiveAndProcessAsync(fixture, Envelope("both", "allowed", "yes"), token);
                await OrdinaryAsync(both);
                await DeclineAsync(first, firstAnswered);
                await AgainAsync(both);
                await DeclineAsync(second, secondAnswered);

                // A message that was something else is not made an answer by an edit, which leaves no trace of when it was made.
                var (edited, editedAnswered) = await AskedAsync("an edit");
                await SentAsync(fixture, edited, "card-10");
                var words = await ReceiveAndProcessAsync(fixture, Envelope("words", "allowed", "Hm, let me look"), token);
                await OrdinaryAsync(words);
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='yes', turn_revision=turn_revision+1, disposition='message_edited' WHERE id=@id", words.Id, fixture.OwnerId);
                await AgainAsync(words);
                await DeclineAsync(edited, editedAnswered);

                // The very next message of anybody who may talk to the agent answers, also when an attempt was recorded.
                var (clear, clearAnswered) = await AskedAsync("clear");
                await SendingAsync(clear);
                await SentAsync(fixture, clear, "card-11");
                var yes = await ReceiveAndProcessAsync(fixture, Envelope("clear", "allowed", "yes"), token);
                Assert.Equal("admitted/mcp_elicitation_answered", await Disposition(fixture, yes.Id));
                Assert.Equal(JsonValueKind.True, (await clearAnswered.WaitAsync(TimeSpan.FromSeconds(10), token)).Content!["confirm"].ValueKind);
            });

        // A per-account MCP server on a multi-user channel (docs/mcp.md#per-account-credentials): the conversation runs as
        // the account that owns the binding, whoever speaks. A speaker's message is a run of that owner, claimed as that
        // owner: the server's tools are in it exactly when the owner has entered its own credential (another account's
        // does not count, and a speaker is no account at all), the call carries the owner's token, and /mcp says who
        // has to sign in without calling the speaker "you".
        [PostgreSqlFact]
        public async Task AMultiUserChannelRunsAsItsBindingsOwnerOnAPerAccountMcpServerNeverAsTheSpeaker() =>
            await RunElicitationFixtureAsync("own", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                async Task<object?> SqlAsync(string sql, params (string Name, object Value)[] parameters)
                {
                    await using var connection = new NpgsqlConnection(cs);
                    await connection.OpenAsync(token);
                    await using var command = new NpgsqlCommand(sql, connection);
                    foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                    return await command.ExecuteScalarAsync(token);
                }
                var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"channel-mcp-other-{Guid.NewGuid():N}", "Other"));
                await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
                reference.Tools = [McpReferenceServer.Tool("echo")];
                await McpTestServices.RemoveServerAsync(cs, "chanown");
                try
                {
                    // The fixture's first run is over; the binding is a shared channel with a second speaker.
                    await SqlAsync("""
                        UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
                        UPDATE channel_bindings SET multi_user=TRUE WHERE owner_user_id=@owner;
                        INSERT INTO channel_allowed_users(id, owner_user_id, binding_id, native_user_id, display_name, enabled)
                        SELECT gen_random_uuid(), @owner, id, 'guest', 'Guest', TRUE FROM channel_bindings WHERE owner_user_id=@owner;
                        """, ("run", fixture.RunId), ("owner", fixture.OwnerId));
                    // A store with a credential key (the fixture's host has none) over the same database.
                    var mcp = new McpStore(PostgresTestSupport.Configuration(cs, "unused", "unused"),
                        new CredentialProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
                    var connections = McpTestServices.Connections(mcp, new McpSdkClientFactory(McpHttp.AddressPolicy.Production));
                    var server = (await mcp.CreateServerAsync(other.Id, new("chanown", reference.Url.AbsoluteUri, null, McpAuthKinds.Bearer, true, false, false,
                        null, null, null, null, CredentialMode: McpCredentialModes.PerAccount), token)).Config;
                    // Another account has a credential and lists the server's tools with it; the binding's owner has none yet.
                    await mcp.SaveAccountCredentialAsync(other.Id, server.Id, (await mcp.GetConfigAsync(server.Id, token))!.Revision, null, "other-token-0001", token);
                    await connections.TestAsync(server, other.Id, token);
                    await SqlAsync("""
                        INSERT INTO mcp_conversation_servers(conversation_id, owner_user_id, server_id, enabled)
                        VALUES(@conversation, @owner, @server, TRUE) ON CONFLICT (conversation_id, server_id) DO UPDATE SET enabled=TRUE;
                        INSERT INTO mcp_conversation_tools(conversation_id, owner_user_id, server_id, tool_name, enabled)
                        VALUES(@conversation, @owner, @server, 'echo', TRUE) ON CONFLICT (conversation_id, server_id, tool_name) DO UPDATE SET enabled=TRUE;
                        """, ("conversation", fixture.ConversationId), ("owner", fixture.OwnerId), ("server", server.Id));

                    async Task<Guid> SayAsync(string key, string text, string? command = null)
                    {
                        var envelope = Envelope(key, "guest", text);
                        await ReceiveAndProcessAsync(fixture, command is null ? envelope : envelope with { Kind = "command", CommandName = command }, token);
                        return (Guid)(await SqlAsync("SELECT id FROM channel_inbound_events WHERE event_key=@key AND owner_user_id=@owner",
                            ("key", "message:" + key), ("owner", fixture.OwnerId)))!;
                    }
                    async Task<(Guid Run, string Tools)> RunOfAsync(string key)
                    {
                        var inbound = await SayAsync(key, "What is open?");
                        var run = (Guid)(await SqlAsync("SELECT run_id FROM channel_inbound_events WHERE id=@id", ("id", inbound)))!;
                        Assert.Equal(fixture.OwnerId, (Guid)(await SqlAsync("SELECT owner_user_id FROM runs WHERE id=@id", ("id", run)))!);
                        var claim = (await RunWorker.ClaimForOwnerAsync(cs, fixture.OwnerId, token, null, null, null))!;
                        Assert.Equal(run, claim.Id);
                        return (run, (string)(await SqlAsync("SELECT mcp_tools::text FROM runs WHERE id=@id", ("id", run)))!);
                    }

                    // The speaker asks: the answer names the binding's owner and where that account enters it.
                    var asked = await SayAsync("status", "status chanown", command: "mcp");
                    var reply = (string?)await SqlAsync("SELECT content FROM channel_outbox WHERE source_event_id=@id", ("id", asked))
                        ?? "no reply; event " + (string)(await SqlAsync("SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", ("id", asked)))!;
                    Assert.Contains("sign-in required", reply, StringComparison.Ordinal);
                    Assert.Contains("the account that owns its binding", reply, StringComparison.Ordinal);
                    Assert.Contains("Account → MCP servers", reply, StringComparison.Ordinal);
                    Assert.DoesNotContain("your", reply, StringComparison.OrdinalIgnoreCase);

                    var without = await RunOfAsync("first-own");
                    Assert.Equal("[]", without.Tools);
                    await SqlAsync("UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", ("id", without.Run));

                    await mcp.SaveAccountCredentialAsync(fixture.OwnerId, server.Id, (await mcp.GetConfigAsync(server.Id, token))!.Revision, null, "owner-token-0001", token);
                    // The owner's own session lists what its credential is offered.
                    await connections.ReconnectAsync(server, fixture.OwnerId, token);
                    var with = await RunOfAsync("second-own");
                    Assert.Contains("chanown__echo", with.Tools, StringComparison.Ordinal);
                    // The run's call, as RunWorker makes it: with the run's owner.
                    while (reference.RequestHeaders.TryDequeue(out _)) { }
                    var executor = McpTestServices.Executor(mcp, connections);
                    var request = new McpToolExecutor.Request(fixture.OwnerId, fixture.ConversationId, with.Run, Guid.NewGuid(), "/nonexistent",
                        new(server.Id, "chanown", "echo", new string('a', 64)), """{"text":"x"}""", false, false);
                    await executor.ExecuteAsync(request, await executor.TargetAsync(fixture.OwnerId, request.ConversationId, request.Binding, token), token);
                    var carried = new List<string>();
                    while (reference.RequestHeaders.TryDequeue(out var headers)) carried.Add(headers.Authorization.ToString());
                    Assert.NotEmpty(carried);
                    Assert.All(carried, header => Assert.Equal("Bearer owner-token-0001", header));
                    await SqlAsync("UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", ("id", with.Run));
                }
                finally
                {
                    await McpTestServices.RemoveServerAsync(cs, "chanown");
                    await PostgresTestSupport.DeleteUsers(cs, other.Id);
                }
            });

        [PostgreSqlFact]
        public async Task OtherRequestsAreAWebUiNoticeAndWebRunsPresentNothing() =>
            await RunElicitationFixtureAsync("notice", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                var form = Ask(fixture, Form("Tell me about the release", """
                    {"type":"object","properties":{"version":{"type":"string","title":"Version"},"notes":{"type":"string"}}}
                    """), token);
                var formId = await PendingAsync(fixture, "Tell me about the release");
                Assert.Equal("notice", await ScalarAsync<string>(cs,
                    "SELECT presentation->>'kind' FROM channel_outbox WHERE source_elicitation_id=@id AND NOT presentation_pending", formId));
                var content = await ScalarAsync<string>(cs, "SELECT content FROM channel_outbox WHERE source_elicitation_id=@id", formId);
                Assert.StartsWith("MCP server 'deploy' asks: Tell me about the release\n\nIts form has 2 fields (Version, notes)", content, StringComparison.Ordinal);
                Assert.Contains("Open this conversation in the Harness web UI to answer it.", content, StringComparison.Ordinal);
                // Text is not an answer to a notice: it stays an ordinary message (here: waiting for the run).
                var text = await ReceiveAndProcessAsync(fixture, Envelope("text", "allowed", "1"), token);
                Assert.StartsWith("received/waiting_for_", await Disposition(fixture, text.Id), StringComparison.Ordinal);
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() + interval '1 hour' WHERE id=@id",
                    text.Id, fixture.OwnerId);
                Assert.Equal("declined", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, formId, "decline", null, token));
                await form.WaitAsync(TimeSpan.FromSeconds(10), token);

                // A URL request never puts its link into the channel.
                const string url = "https://auth.example.com/consent?state=SECRET-STATE";
                var link = Ask(fixture, new McpElicitationRequest("url", $"Open {url} to connect your account", null, url), token);
                var linkId = await PendingAsync(fixture, $"Open {url} to connect your account");
                var delivery = await ScalarAsync<string>(cs, "SELECT content || presentation::text FROM channel_outbox WHERE source_elicitation_id=@id", linkId);
                Assert.DoesNotContain("auth.example.com", delivery, StringComparison.Ordinal);
                Assert.DoesNotContain("SECRET-STATE", delivery, StringComparison.Ordinal);
                Assert.Contains("The link is shown only in the Harness web UI", delivery, StringComparison.Ordinal);
                Assert.Equal("cancelled", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, linkId, "cancel", null, token));
                await link.WaitAsync(TimeSpan.FromSeconds(10), token);

                // A run started elsewhere (the Web: no channel origin) presents nothing in the channel.
                await ExecuteAsync(cs, "UPDATE runs SET channel_origin_event_id=NULL WHERE id=@id", fixture.RunId, fixture.OwnerId);
                var web = Ask(fixture, Form("Asked from the web?", EnumSchema), token);
                var webId = await PendingAsync(fixture, "Asked from the web?", presented: false);
                Assert.Equal("declined", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, webId, "decline", null, token));
                // The answer completes only after every observer has run.
                await web.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_outbox WHERE source_elicitation_id=@id", webId));
            });

        [PostgreSqlFact]
        public async Task TheWebAnswerRouteValidatesItsBodyAndRepliesWithTheSettledStatus() =>
            await RunElicitationFixtureAsync("route", async (fixture, token) =>
            {
                // The route answers through the application's service, which holds the waiting call.
                var service = fixture.Services.GetRequiredService<McpElicitationService>();
                var asked = Ask(fixture, Form("Which target?", EnumSchema), token, service);
                var id = await PendingAsync(fixture, "Which target?", presented: false);
                var path = $"/api/conversations/{fixture.ConversationId}/mcp/elicitations/{id}";
                async Task<JsonElement> PostAsync(object body, HttpStatusCode expected) =>
                    await McpTestServices.JsonAsync(await fixture.Client.PostAsJsonAsync(path, body, token), expected);

                McpWireContract.BadRequest(await PostAsync(new { action = "accept", content = new { target = "staging" }, extra = 1 }, HttpStatusCode.BadRequest), "extra");
                McpWireContract.BadRequest(await PostAsync(new { action = "approve" }, HttpStatusCode.BadRequest), "action");
                McpWireContract.BadRequest(await PostAsync(new { action = "accept", content = new { target = "moon" } }, HttpStatusCode.BadRequest), "content.target");
                var unknown = await McpTestServices.JsonAsync(await fixture.Client.PostAsJsonAsync(
                    $"/api/conversations/{fixture.ConversationId}/mcp/elicitations/{Guid.NewGuid()}", new { action = "decline" }, token), HttpStatusCode.NotFound);
                Assert.Equal(["error", "code"], unknown.EnumerateObject().Select(property => property.Name));
                Assert.Equal("elicitation_not_found", unknown.GetProperty("code").GetString());
                var answered = await PostAsync(new { action = "accept", content = new { target = "staging" } }, HttpStatusCode.OK);
                Assert.Equal((id, "accepted"), (answered.GetProperty("id").GetGuid(), answered.GetProperty("status").GetString()));
                Assert.Equal(["id", "status"], answered.EnumerateObject().Select(property => property.Name));
                Assert.Equal("accept", (await asked).Action);
                McpWireContract.Conflict(await PostAsync(new { action = "decline" }, HttpStatusCode.Conflict));
            });

        [PostgreSqlFact]
        public async Task AQuestionCardIsRetiredWithItsOutcomeOnceItsRequestIsAnsweredAnywhere() =>
            await RunElicitationFixtureAsync("retire-answer", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                // Answered in the web UI: the card is retired with the outcome, once.
                var answered = Ask(fixture, Form("Where should it go?", EnumSchema), token);
                var id = await PendingAsync(fixture, "Where should it go?");
                await SentAsync(fixture, id, "card-1");
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Empty(fixture.Cards.Retired);
                Assert.False(await RetiredAsync(fixture, id), "a pending request keeps its card");
                Assert.Equal("accepted", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, id, "accept",
                    JsonSerializer.SerializeToElement(new { target = "staging" }), token));
                Assert.Equal("accept", (await answered.WaitAsync(TimeSpan.FromSeconds(10), token)).Action);
                await fixture.CardWorker.ReconcileOnceAsync(token);
                var retired = Assert.Single(fixture.Cards.Retired);
                Assert.Equal(("group", "server", "channel", null), (retired.ConversationKind, retired.Address.ScopeId, retired.Address.ConversationId,
                    retired.Address.ThreadId));
                Assert.Equal(("card-1", id.ToString("D"), "Request answered"), (retired.NativeMessageId, retired.QuestionId, retired.Outcome));
                Assert.NotNull(retired.SentAt);
                Assert.True(await RetiredAsync(fixture, id));
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Single(fixture.Cards.Retired);

                // Answered with the card's own control: retired too (Cloak already removed the controls), and
                // the confirmation is the only message posted for the answer.
                fixture.Cards.Retired.Clear();
                answered = Ask(fixture, Form("Which region?", EnumSchema), token);
                id = await PendingAsync(fixture, "Which region?");
                await SentAsync(fixture, id, "card-2");
                var press = await ReceiveAndProcessAsync(fixture, Envelope("interaction:retire", "allowed", "Production") with { QuestionId = id }, token);
                Assert.Equal("accept", (await answered.WaitAsync(TimeSpan.FromSeconds(10), token)).Action);
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Equal(("card-2", "Request answered"), (Assert.Single(fixture.Cards.Retired).NativeMessageId, fixture.Cards.Retired[0].Outcome));
                Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_outbox WHERE source_event_id=@id", press.Id));
                Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_outbox WHERE source_elicitation_id=@id", id));

                // Declined in the web UI; a channel that has lost the card settles it without retrying.
                fixture.Cards.Retired.Clear();
                answered = Ask(fixture, Form("Which zone?", EnumSchema), token);
                id = await PendingAsync(fixture, "Which zone?");
                await SentAsync(fixture, id, "card-3");
                Assert.Equal("declined", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, id, "decline", null, token));
                await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
                fixture.Cards.Gone = true;
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.True(await RetiredAsync(fixture, id));
                Assert.Equal("Cloak could not find the question card in its conversation.", await ScalarAsync<string>(cs,
                    "SELECT elicitation_retirement_error FROM channel_outbox WHERE source_elicitation_id=@id", id));
                fixture.Cards.Gone = false;

                // A card still queued when its request is answered is retired once it has been sent.
                answered = Ask(fixture, Form("Which rack?", EnumSchema), token);
                id = await PendingAsync(fixture, "Which rack?");
                Assert.Equal("cancelled", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, id, "cancel", null, token));
                await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Empty(fixture.Cards.Retired);
                await SentAsync(fixture, id, "card-4");
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Equal(("card-4", "Request cancelled"), (Assert.Single(fixture.Cards.Retired).NativeMessageId, fixture.Cards.Retired[0].Outcome));

                // Notices have no controls and are left as posted.
                var form = Ask(fixture, Form("Tell me more", """{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"string"}}}"""), token);
                var noticeId = await PendingAsync(fixture, "Tell me more");
                await SentAsync(fixture, noticeId, "notice-1");
                Assert.Equal("declined", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, noticeId, "decline", null, token));
                await form.WaitAsync(TimeSpan.FromSeconds(10), token);
                fixture.Cards.Retired.Clear();
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Empty(fixture.Cards.Retired);
                Assert.False(await RetiredAsync(fixture, noticeId));
            });

        [PostgreSqlFact]
        public async Task QuestionCardsOfExpiredAndRestartClosedRequestsAreRetiredAndFailuresAreBounded() =>
            await RunElicitationFixtureAsync("retire-expiry", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                var wake = new ChannelMcpElicitationCardWakeSignal();
                var presenter = new ChannelMcpElicitationPresenter(new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = cs }).Build(),
                    new ChannelTransportWakeSignal(), wake);
                // Expired by the service: its resolution wakes the card worker, which retires the card as expired.
                var quick = McpTestServices.Elicitations(fixture.Store, fixture.Broadcaster, TimeSpan.FromSeconds(3), presenter);
                var expiring = Ask(fixture, Form("Ship now?", EnumSchema), token, quick);
                var id = await PendingAsync(fixture, "Ship now?");
                await SentAsync(fixture, id, "card-expired");
                Assert.Equal("decline", (await expiring.WaitAsync(TimeSpan.FromSeconds(15), token)).Action);
                Assert.Equal("expired", await ScalarAsync<string>(cs, "SELECT status FROM mcp_elicitations WHERE id=@id", id));
                Assert.True(await wake.WaitAsync(TimeSpan.Zero, token), "the resolution woke the card worker");
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.StartsWith("Request expired: Not answered within", Assert.Single(fixture.Cards.Retired).Outcome, StringComparison.Ordinal);

                // Past its expiry with its row still pending (nobody closed it): it can no longer be answered,
                // so its card is retired as expired too.
                fixture.Cards.Retired.Clear();
                _ = Ask(fixture, Form("Ship later?", EnumSchema), token);
                id = await PendingAsync(fixture, "Ship later?");
                await SentAsync(fixture, id, "card-stuck");
                await ExecuteAsync(cs, "UPDATE mcp_elicitations SET expires_at=clock_timestamp() - interval '1 second' WHERE id=@id", id, fixture.OwnerId);
                var refused = await Assert.ThrowsAsync<McpException>(() => fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, id,
                    "decline", null, token));
                Assert.Equal("elicitation_closed", refused.Code);
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Equal(("card-stuck", "Request expired"), (Assert.Single(fixture.Cards.Retired).NativeMessageId, fixture.Cards.Retired[0].Outcome));

                // Closed at startup (requests live in the process): retired after the restart, with why.
                fixture.Cards.Retired.Clear();
                _ = Ask(fixture, Form("Ship tomorrow?", EnumSchema), token);
                id = await PendingAsync(fixture, "Ship tomorrow?");
                await SentAsync(fixture, id, "card-restart");
                var restarted = McpTestServices.Elicitations(fixture.Store, fixture.Broadcaster, TimeSpan.FromMinutes(2), presenter);
                await restarted.StartAsync(token);
                Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM mcp_elicitations WHERE id=@id", id));
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Equal(("card-restart", "Request cancelled: Harness restarted before an answer."),
                    (Assert.Single(fixture.Cards.Retired).NativeMessageId, fixture.Cards.Retired[0].Outcome));
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Single(fixture.Cards.Retired);

                // A failing channel is retried with backoff and settled after the attempt bound.
                fixture.Cards.Retired.Clear();
                var failing = Ask(fixture, Form("Ship never?", EnumSchema), token);
                id = await PendingAsync(fixture, "Ship never?");
                await SentAsync(fixture, id, "card-failing");
                Assert.Equal("declined", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, id, "decline", null, token));
                await failing.WaitAsync(TimeSpan.FromSeconds(10), token);
                fixture.Cards.FailuresRemaining = 1;
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Equal((1, false), (await ScalarAsync<int>(cs, "SELECT elicitation_retirement_attempts FROM channel_outbox WHERE source_elicitation_id=@id", id),
                    await RetiredAsync(fixture, id)));
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Empty(fixture.Cards.Retired); // backing off
                await ExecuteAsync(cs, $"UPDATE channel_outbox SET elicitation_retirement_attempts={ChannelMcpElicitationCardWorker.MaxAttempts - 1} WHERE source_elicitation_id=@id",
                    id, fixture.OwnerId);
                var fresh = new ChannelMcpElicitationCardWorker(new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = cs }).Build(),
                    new ChannelAdapterCatalog([fixture.Cards]), wake, new DatabaseInitializationReadiness(), TimeProvider.System,
                    NullLogger<ChannelMcpElicitationCardWorker>.Instance);
                fixture.Cards.FailuresRemaining = 1;
                await fresh.ReconcileOnceAsync(token);
                Assert.True(await RetiredAsync(fixture, id), "settled after the last attempt");
                Assert.Equal(ChannelMcpElicitationCardWorker.MaxAttempts, await ScalarAsync<int>(cs,
                    "SELECT elicitation_retirement_attempts FROM channel_outbox WHERE source_elicitation_id=@id", id));
                Assert.Empty(fixture.Cards.Retired);
                await restarted.StopAsync(CancellationToken.None);
                await quick.StopAsync(CancellationToken.None);
            });

        // A card whose account is not connected waits without using an attempt. It is retired as soon as that account connects
        // again (CloakRuntimeHost reports it where it releases the account's deferred sends), not a minute later.
        [PostgreSqlFact]
        public async Task AQuestionCardWaitingForItsAccountIsRetiredWhenTheAccountConnects() =>
            await RunElicitationFixtureAsync("retire-reconnect", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                var wake = fixture.Services.GetRequiredService<ChannelMcpElicitationCardWakeSignal>();
                var asked = Ask(fixture, Form("Ship it?", EnumSchema), token);
                var id = await PendingAsync(fixture, "Ship it?");
                await SentAsync(fixture, id, "card-offline");
                Assert.Equal("declined", await fixture.Service.AnswerAsync(fixture.OwnerId, fixture.ConversationId, id, "decline", null, token));
                await asked.WaitAsync(TimeSpan.FromSeconds(10), token);

                fixture.Cards.Disconnected = true;
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Empty(fixture.Cards.Retired);
                Assert.Equal(0, await ScalarAsync<int>(cs,
                    "SELECT elicitation_retirement_attempts FROM channel_outbox WHERE source_elicitation_id=@id", id));
                // The account is back, but nothing said so: the card still waits.
                fixture.Cards.Disconnected = false;
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Empty(fixture.Cards.Retired);
                // Another account connecting does not end its wait.
                wake.AccountConnected(Guid.NewGuid());
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Empty(fixture.Cards.Retired);

                while (await wake.WaitAsync(TimeSpan.Zero, token)) { }
                wake.AccountConnected(fixture.Account.Id);
                Assert.True(await wake.WaitAsync(TimeSpan.Zero, token), "the reconnection woke the card worker");
                await fixture.CardWorker.ReconcileOnceAsync(token);
                Assert.Equal("card-offline", Assert.Single(fixture.Cards.Retired).NativeMessageId);
                Assert.StartsWith("Request declined", fixture.Cards.Retired[0].Outcome, StringComparison.Ordinal);
                Assert.True(await RetiredAsync(fixture, id));
            });

        [PostgreSqlFact]
        public async Task AChannelAnswerCommitsWithItsInboundEventOrNotAtAll() =>
            await RunElicitationFixtureAsync("answer-atomic", async (fixture, token) =>
            {
                var cs = fixture.ConnectionString;
                var answered = Ask(fixture, Form("Where to?", EnumSchema), token);
                var id = await PendingAsync(fixture, "Where to?");
                // The inbox's claim on the answer is lost before it is processed (its lease was taken over):
                // nothing is answered, nothing is replied, and the request stays pending.
                await fixture.Inbox.ReceiveAsync(fixture.Account, Envelope("interaction:lost", "allowed", "Staging") with { QuestionId = id }, token);
                var lost = Require(await fixture.Inbox.ClaimAsync(token));
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET attempt_count=attempt_count + 1 WHERE id=@id", lost.Id, fixture.OwnerId);
                await fixture.Worker.ProcessAsync(lost, token);
                Assert.Equal("pending", await ScalarAsync<string>(cs, "SELECT status FROM mcp_elicitations WHERE id=@id", id));
                Assert.False(answered.IsCompleted);
                Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_outbox WHERE source_event_id=@id", lost.Id));
                Assert.Equal("processing", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", lost.Id));

                // The claim that holds it answers, finishes the event and enqueues the confirmation together.
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET lease_until=clock_timestamp() - interval '1 second' WHERE id=@id",
                    lost.Id, fixture.OwnerId);
                var retried = Require(await fixture.Inbox.ClaimAsync(token));
                Assert.Equal(lost.Id, retried.Id);
                await fixture.Worker.ProcessAsync(retried, token);
                Assert.Equal(("accept", "staging"), ((await answered.WaitAsync(TimeSpan.FromSeconds(10), token)).Action,
                    (await answered).Content!["target"].GetString()));
                Assert.Equal("admitted/mcp_elicitation_answered", await Disposition(fixture, lost.Id));
                Assert.Equal("Sent “Staging” to MCP server 'deploy'.", await Reply(fixture, lost.Id));
                Assert.Equal("accepted", await ScalarAsync<string>(cs, "SELECT status FROM mcp_elicitations WHERE id=@id", id));
            });
    }
}
