using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A device confirmation of a channel-originated run is presented where the run's turn came from and answered like an MCP
// request for input; a multi-user channel only hears that the owner answers it in the Harness web UI.
public sealed partial class ChannelTransportPostgreSqlTests
{
    private const string DeviceDelete = "rm /srv/data/old.log";

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelDeviceConfirmationPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ADeviceConfirmationIsAQuestionInItsChannelAndOnlyTheWebUiAnswersItOnAMultiUserChannel()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"channel-device-{Guid.NewGuid():N}", "Channel device"));
            var token = TestContext.Current.CancellationToken;
            using var calls = CancellationTokenSource.CreateLinkedTokenSource(token);
            DeviceConfirmationService? service = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var device = Guid.NewGuid();
                await ExecuteAsync(cs, """
                    INSERT INTO companion_devices (id, owner_user_id, state, hostname, platform, public_key_spki, spki_sha256, registered_at, capability_summary)
                    VALUES (@id, @owner, 'active', 'dev-01', 'linux', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), '{"home":"/home/me"}'::jsonb)
                    """, device, owner.Id);
                // The application's service holds the waiting calls, so the web route answers them; its observer is the channel presenter.
                service = factory.Services.GetRequiredService<DeviceConfirmationService>();
                var cards = new RecordingQuestionPlugin();
                var cardWorker = new ChannelMcpElicitationCardWorker(factory.Services.GetRequiredService<IConfiguration>(),
                    new ChannelAdapterCatalog([cards]), factory.Services.GetRequiredService<ChannelMcpElicitationCardWakeSignal>(),
                    factory.Services.GetRequiredService<DatabaseInitializationReadiness>(), TimeProvider.System,
                    NullLogger<ChannelMcpElicitationCardWorker>.Instance);
                var worker = new ChannelInboxWorker(
                    factory.Services.GetRequiredService<ChannelInboxStore>(), factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                    factory.Services.GetRequiredService<ChannelCommandService>(), factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(), factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(), factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelTypingWakeSignal>(), factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                    factory.Services.GetRequiredService<DatabaseInitializationReadiness>(), NullLogger<ChannelInboxWorker>.Instance,
                    factory.Services.GetRequiredService<ProviderPluginDescriptorCatalog>(), deviceConfirmations: service);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                async Task<ChannelInboundReceipt> ProcessAsync(ChannelInboundEnvelope envelope)
                {
                    await inbox.ReceiveAsync(account, envelope, token);
                    var receipt = Require(await inbox.ClaimAsync(token));
                    await worker.ProcessAsync(receipt, token);
                    return receipt;
                }
                Task<string> Disposition(Guid id) => ScalarAsync<string>(cs, "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", id);
                Task<string> Answered(Guid id) => ScalarAsync<string>(cs, "SELECT content FROM channel_outbox WHERE source_event_id=@id AND NOT presentation_pending", id);

                await ProcessAsync(Envelope("first", "allowed", "Clean up the old logs"));
                var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE event_key='message:first' AND owner_user_id=@id", owner.Id);
                await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id", run, owner.Id);
                var findings = DeviceActionPolicy.Classify(new(ExecTool.Name, "linux", "bash", DeviceDelete, "/home/me", [], "/home/me", [])).Findings;
                Task<DeviceConfirmationService.Outcome> Ask() => Task.Run(() => service.RequestAsync(new(owner.Id, conversation.Id, run, Guid.NewGuid(), device,
                    "dev-01", ExecTool.Name), DeviceDelete, new(findings), calls.Token), token);
                async Task<Guid> PendingAsync(bool presented = true)
                {
                    Guid? found = null;
                    await TestWait.UntilAsync(async () =>
                    {
                        await using var connection = new NpgsqlConnection(cs);
                        await connection.OpenAsync(token);
                        await using var command = new NpgsqlCommand("""
                            SELECT c.id FROM device_action_confirmations c
                            WHERE c.conversation_id=@conversation AND c.status='pending'
                              AND (NOT @presented OR EXISTS (SELECT 1 FROM channel_outbox o WHERE o.source_elicitation_id=c.id))
                            """, connection);
                        command.Parameters.AddWithValue("conversation", conversation.Id);
                        command.Parameters.AddWithValue("presented", presented);
                        found = await command.ExecuteScalarAsync(token) as Guid?;
                        return found is not null;
                    });
                    return found!.Value;
                }

                // A question naming the device and what it would do, answered with a folder's control.
                var asked = Ask();
                var id = await PendingAsync();
                var presentation = JsonDocument.Parse(await ScalarAsync<string>(cs,
                    "SELECT presentation::text FROM channel_outbox WHERE source_elicitation_id=@id", id)).RootElement;
                Assert.Equal(("question", "Confirm on dev-01"), (presentation.GetProperty("kind").GetString(), presentation.GetProperty("title").GetString()));
                var question = presentation.GetProperty("question");
                Assert.Equal(id.ToString("D"), question.GetProperty("id").GetString());
                Assert.StartsWith($"Harness needs your confirmation before this runs on dev-01:\n{DeviceDelete}", question.GetProperty("prompt").GetString(), StringComparison.Ordinal);
                Assert.Equal(["Approve once", "Approve for this conversation", "Add folder /srv", "Add folder /srv/data", "Deny"],
                    question.GetProperty("choices").EnumerateArray().Select(choice => choice.GetProperty("label").GetString()));
                Task SentAsync(Guid request, string messageId) => ExecuteAsync(cs, $"""
                    UPDATE channel_outbox SET status='sent', external_message_id='{messageId}', dispatched_at=clock_timestamp(), updated_at=clock_timestamp()
                    WHERE source_elicitation_id=@id
                    """, request, owner.Id);
                await SentAsync(id, "card-1");
                var press = await ProcessAsync(Envelope("interaction:1", "allowed", "Add folder /srv/data") with { QuestionId = id });
                Assert.Equal("approved_folder", (await asked.WaitAsync(TimeSpan.FromSeconds(10), token)).Status);
                Assert.Equal("admitted/device_confirmation_answered", await Disposition(press.Id));
                Assert.Equal("Added /srv/data to the approved folders of dev-01, and running it.", await Answered(press.Id));
                Assert.Equal("approved_folder/channel", await ScalarAsync<string>(cs,
                    "SELECT status || '/' || answered_by FROM device_action_confirmations WHERE id=@id", id));
                Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM device_approved_folders WHERE device_id=@id AND path='/srv/data'", device));
                await cardWorker.ReconcileOnceAsync(token);
                Assert.Equal(("card-1", "Approved, and the folder added"), (Assert.Single(cards.Retired).NativeMessageId, cards.Retired[0].Outcome));

                // Typed words as the next message after its card: a label, and "yes" and "no", which mean this call alone. A press
                // on its retired card is stale.
                var second = Guid.Empty;
                foreach (var (text, status, answer) in new[]
                {
                    ("Yes", "approved_once", "Approved once: running it on dev-01."), ("no", "declined", "Denied: nothing is run on dev-01."),
                    ("deny", "declined", "Denied: nothing is run on dev-01.")
                })
                {
                    asked = Ask();
                    second = await PendingAsync();
                    await SentAsync(second, "card-" + text);
                    var typed = await ProcessAsync(Envelope(text, "allowed", text));
                    Assert.Equal(status, (await asked.WaitAsync(TimeSpan.FromSeconds(10), token)).Status);
                    Assert.Equal(answer, await Answered(typed.Id));
                }
                var stale = await ProcessAsync(Envelope("interaction:2", "allowed", "Approve once") with { QuestionId = second });
                Assert.Equal("ignored/stale_device_confirmation", await Disposition(stale.Id));

                // A multi-user channel: a notice with no controls, so a typed "1" is an ordinary message; the web route answers.
                await ExecuteAsync(cs, "UPDATE runs SET multi_user_channel=TRUE WHERE id=@id", run, owner.Id);
                asked = Ask();
                var third = await PendingAsync();
                Assert.Equal("notice", JsonDocument.Parse(await ScalarAsync<string>(cs,
                    "SELECT presentation::text FROM channel_outbox WHERE source_elicitation_id=@id", third)).RootElement.GetProperty("kind").GetString());
                var one = await ProcessAsync(Envelope("one", "allowed", "1"));
                Assert.DoesNotContain("device_confirmation", await Disposition(one.Id), StringComparison.Ordinal);
                // Nor does a control that names the notice's card (it has none to press).
                var forged = await ProcessAsync(Envelope("interaction:3", "allowed", "Approve once") with { QuestionId = third });
                Assert.DoesNotContain("device_confirmation", await Disposition(forged.Id), StringComparison.Ordinal);
                Assert.Equal("pending", await ScalarAsync<string>(cs, "SELECT status FROM device_action_confirmations WHERE id=@id", third));
                var path = $"/api/conversations/{conversation.Id}/device-confirmations/{third}";
                async Task<JsonElement> PostAsync(string route, object body, HttpStatusCode expected)
                {
                    using var response = await client.PostAsJsonAsync(route, body, token);
                    Assert.Equal(expected, response.StatusCode);
                    return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token)).RootElement.Clone();
                }
                Assert.Equal("decision", (await PostAsync(path, new { decision = "always" }, HttpStatusCode.BadRequest)).GetProperty("field").GetString());
                Assert.Equal("folder", (await PostAsync(path, new { decision = "folder", folder = "/etc" }, HttpStatusCode.BadRequest)).GetProperty("field").GetString());
                Assert.Equal("not_found", (await PostAsync($"/api/conversations/{conversation.Id}/device-confirmations/{Guid.NewGuid()}",
                    new { decision = "decline" }, HttpStatusCode.NotFound)).GetProperty("code").GetString());
                var answered = await PostAsync(path, new { decision = "conversation" }, HttpStatusCode.OK);
                Assert.Equal((third, "approved_conversation"), (answered.GetProperty("id").GetGuid(), answered.GetProperty("status").GetString()));
                Assert.Equal("approved_conversation", (await asked.WaitAsync(TimeSpan.FromSeconds(10), token)).Status);
                Assert.Equal("confirmation_closed", (await PostAsync(path, new { decision = "decline" }, HttpStatusCode.Conflict)).GetProperty("code").GetString());

                // The approved folders route reads and replaces the owner's list.
                var folders = await client.GetFromJsonAsync<JsonElement>($"/api/devices/{device}/approved-folders", token);
                Assert.Equal(("linux", "/home/me", 64), (folders.GetProperty("os").GetString(), folders.GetProperty("home").GetString(),
                    folders.GetProperty("maxFolders").GetInt32()));
                Assert.Equal(["/srv/data"], folders.GetProperty("folders").EnumerateArray().Select(folder => folder.GetProperty("path").GetString()));
                var revision = folders.GetProperty("revision").GetInt64();
                async Task<string?> RefusedAsync(object body, HttpStatusCode expected, string property)
                {
                    using var put = await client.PutAsJsonAsync($"/api/devices/{device}/approved-folders", body, token);
                    Assert.Equal(expected, put.StatusCode);
                    return (await put.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty(property).GetString();
                }
                Assert.Equal("folders[1]", await RefusedAsync(new { expectedRevision = revision, folders = new[] { "/srv/data", "/" } }, HttpStatusCode.BadRequest, "field"));
                Assert.Equal("expectedRevision", await RefusedAsync(new { folders = new[] { "/srv/data" } }, HttpStatusCode.BadRequest, "field"));
                Assert.Equal("revision_conflict", await RefusedAsync(new { expectedRevision = revision - 1, folders = Array.Empty<string>() }, HttpStatusCode.Conflict, "code"));
                using (var put = await client.PutAsJsonAsync($"/api/devices/{device}/approved-folders", new { expectedRevision = revision, folders = new[] { "/srv/work/" } }, token))
                {
                    Assert.Equal(HttpStatusCode.OK, put.StatusCode);
                    var replaced = await put.Content.ReadFromJsonAsync<JsonElement>(token);
                    Assert.Equal([("/srv/work", "user")], replaced.GetProperty("folders").EnumerateArray()
                        .Select(folder => (folder.GetProperty("path").GetString(), folder.GetProperty("createdBy").GetString())));
                    Assert.Equal(revision + 1, replaced.GetProperty("revision").GetInt64());
                }
                using (var missing = await client.GetAsync($"/api/devices/{Guid.NewGuid()}/approved-folders", token))
                    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }
            finally
            {
                await calls.CancelAsync();
                if (service is not null) await service.StopAsync(CancellationToken.None);
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            }
        }
    }
}
