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
        ChannelAccountContext Account, ChannelInboxStore Inbox, ChannelInboxWorker Worker, McpElicitationService Service);

    private static async Task RunElicitationFixtureAsync(string name, Func<ElicitationFixture, CancellationToken, Task> body)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
            service = McpTestServices.Elicitations(factory.Services.GetRequiredService<McpStore>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(), TimeSpan.FromMinutes(2),
                new ChannelMcpElicitationPresenter(factory.Services.GetRequiredService<IConfiguration>(),
                    factory.Services.GetRequiredService<ChannelTransportWakeSignal>()));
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
            await ExecuteAsync(cs, "INSERT INTO mcp_servers(id, owner_user_id, name, url) VALUES (@id, @owner, 'deploy', 'https://deploy.example/mcp')",
                serverId, owner.Id);
            await body(new(cs, owner.Id, conversation.Id, run, serverId, account, inbox, worker, service), calls.Token);
        }
        finally
        {
            await calls.CancelAsync();
            if (service is not null) await service.StopAsync(CancellationToken.None);
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    // Starts a request of the fixture's run; it waits for its answer in the background.
    private static Task<McpElicitationResponse> Ask(ElicitationFixture fixture, McpElicitationRequest request, CancellationToken token) =>
        Task.Run(() => fixture.Service.For(new McpElicitationService.CallContext(fixture.OwnerId, fixture.ConversationId, fixture.RunId,
            Guid.NewGuid(), fixture.ServerId, "deploy", "deploy__ship")).ElicitAsync(request, token), token);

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
            var numbered = await ReceiveAndProcessAsync(fixture, Envelope("yes", "allowed", "1"), token);
            response = await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal(("accept", JsonValueKind.True), (response.Action, response.Content!["confirm"].ValueKind));
            Assert.Equal("Sent “Yes” to MCP server 'deploy'.", await Reply(fixture, numbered.Id));

            // Decline by its number, cancel by its label (ignoring case).
            answered = Ask(fixture, Form("Which region?", EnumSchema), token);
            id = await PendingAsync(fixture, "Which region?");
            var decline = await ReceiveAndProcessAsync(fixture, Envelope("decline", "allowed", "3"), token);
            response = await answered.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal("decline", response.Action);
            Assert.Null(response.Content);
            Assert.Equal("Declined the request from MCP server 'deploy'.", await Reply(fixture, decline.Id));
            answered = Ask(fixture, Form("Which region now?", EnumSchema), token);
            id = await PendingAsync(fixture, "Which region now?");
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
            Assert.Equal("That MCP request for input is no longer pending. Please use the current conversation instead.", await Reply(fixture, stale.Id));
            var cancelPress = await ReceiveAndProcessAsync(fixture, Envelope("interaction:3", "allowed", "cancel") with { QuestionId = secondId }, token);
            Assert.Equal("cancel", (await second.WaitAsync(TimeSpan.FromSeconds(10), token)).Action);
            Assert.Equal("admitted/mcp_elicitation_answered", await Disposition(fixture, cancelPress.Id));

            // No answer became a turn or steering: the run's input and the conversation's runs are unchanged.
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", fixture.ConversationId));
            Assert.Equal("Ship the release", await ScalarAsync<string>(cs, "SELECT string_agg(content, '|') FROM messages WHERE run_id=@id AND role='user'", fixture.RunId));
            Assert.Equal("received", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id));
        });

    private static async Task<IReadOnlyList<McpElicitationService.View>> McpElicitationServicePendingAsync(ElicitationFixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return await McpElicitationService.ListPendingAsync(connection, null, fixture.OwnerId, fixture.ConversationId,
            TestContext.Current.CancellationToken);
    }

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
}
