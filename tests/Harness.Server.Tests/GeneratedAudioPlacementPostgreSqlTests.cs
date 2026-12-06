using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A generate_audio clip is presented where the agent called the tool: after the text before the call and before the text
// after it (docs/channels.md#generated-audio). The clip is published on the next message, as every tool file is.
public sealed partial class ChannelTransportPostgreSqlTests
{
    private static async Task VerifyVoicePlacementAsync(ClipStep[] steps, string[] expected, string? stopDuring = null,
        string runStatus = "succeeded", string? failSynthesisOf = null)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"voice-clip-order-{Guid.NewGuid():N}", "Voice clip order"));
        var root = Directory.CreateTempSubdirectory("harness-voice-clip-order-").FullName;
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                conversation.AgentId, conversation.Id, channelMode: "voice");
            var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var voice = factory.Services.GetRequiredService<ChannelVoiceOutboxStore>();
            await inbox.ReceiveAsync(account, Envelope($"voice-clip-{Guid.NewGuid():N}", "allowed", "set the scene") with
            { ChannelMode = "voice" }, CancellationToken.None);
            var received = Require(await inbox.ClaimAsync(CancellationToken.None));
            await CreateInboxWorker(factory, inbox).ProcessAsync(received, CancellationToken.None);
            var runId = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", received.Id);
            await SeedRunAsync(connectionString, owner.Id, conversation.AgentId, conversation.Id, runId, steps, runStatus);
            await voice.ProjectTerminalRunsAsync(CancellationToken.None);
            var item = Require(await voice.ClaimAsync(CancellationToken.None));
            Assert.True(item.BindingActive);

            var settings = new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Channels:Cloak:MediaRootPath"] = root }).Build());
            ChannelVoicePlaybackStops? stops = null;
            var player = new RecordingVoicePlayer(new CloakSpoolOwnership(settings), async played =>
            {
                if (played == stopDuring)
                {
                    // The stop word while the clip plays: the bridge ends the playing segment with a failure.
                    Assert.True(await stops!.StopAsync(accountId, CancellationToken.None));
                    throw new ChannelProtocolException("Cloak voice playback was stopped by the voice stop word.");
                }
            });
            stops = new ChannelVoicePlaybackStops((_, _) => Task.CompletedTask);
            var tts = new SpeechTextProvider { FailOn = failSynthesisOf };
            var speechProvider = new ProviderConfig(Guid.NewGuid(), null, "Speech", tts.Descriptor.Type, null, "voice",
                TimeSpan.FromSeconds(10), true, 0);
            var worker = new ChannelVoiceOutboxWorker(voice, new ChannelVoiceOutboxWakeSignal(), player,
                new ProviderSpeechService(new SpeechRegistry(speechProvider), new ProviderAdapterCatalog([tts])), settings,
                new DatabaseInitializationReadiness(), NullLogger<ChannelVoiceOutboxWorker>.Instance, stops: stops)
            // These replies have no pause between their segments, however slowly the test host runs.
            { QuietAgainAfter = TimeSpan.FromHours(1) };

            if (failSynthesisOf is not null)
            {
                // The first segment's synthesis fails: nothing was heard, so the reply is skipped (not unknown) and the
                // account says why. A later segment's failure leaves a partly spoken reply: what was played stays played
                // and the row says the rest was not spoken.
                var first = expected.Length == 0;
                await worker.DeliverAsync(item, CancellationToken.None);
                Assert.Equal(expected, player.Played);
                Assert.Equal(["Speech provider is down."], player.SpeechReports);
                Assert.Equal(first ? "skipped" : "played",
                    await ScalarAsync<string>(connectionString, "SELECT status FROM channel_voice_outbox WHERE id=@id", item.Id));
                Assert.Equal(first ? "Text-to-speech failed before any of this reply was played: Speech provider is down."
                    : $"Text-to-speech failed after {expected.Length} segment(s) of this reply were played; the rest was not spoken: Speech provider is down.",
                    await ScalarAsync<string>(connectionString, "SELECT last_error FROM channel_voice_outbox WHERE id=@id", item.Id));
                return;
            }
            await worker.DeliverAsync(item, CancellationToken.None);

            Assert.Equal(expected, player.Played);
            // A reply that was spoken clears the account's warning; one that only played clips says nothing about speech.
            Assert.Equal(expected.Any(played => played.StartsWith("speech:", StringComparison.Ordinal)) && stopDuring is null
                ? [null] : Array.Empty<string?>(), player.SpeechReports);
            Assert.Equal("played", await ScalarAsync<string>(connectionString, "SELECT status FROM channel_voice_outbox WHERE id=@id", item.Id));
            var error = await ScalarAsync<object>(connectionString, "SELECT last_error FROM channel_voice_outbox WHERE id=@id", item.Id);
            if (stopDuring is null)
            {
                Assert.IsType<DBNull>(error);
                var transcript = new List<string>();
                foreach (var segment in expected)
                {
                    if (segment.StartsWith("speech:", StringComparison.Ordinal)) transcript.Add(segment["speech:".Length..]);
                    else if (transcript.LastOrDefault() != "[audio clip]") transcript.Add("[audio clip]");
                }
                Assert.Equal(string.Join(" ", transcript), await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_voice_outbox WHERE id=@id", item.Id));
            }
            else Assert.Equal("Stopped by the voice stop word; the rest of this reply was not played.", error);
            // At most the one segment prepared ahead of the stop was synthesized after it, and it was never played.
            var spoken = expected.Count(played => played.StartsWith("speech:", StringComparison.Ordinal));
            Assert.InRange(tts.Requests.Count, spoken, spoken + (stopDuring is null ? 0 : 1));
            // Every play but the last says more of the reply may follow.
            Assert.Equal(expected.Select((_, index) => index < expected.Length - 1 || stopDuring is not null), player.Continues);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(root, recursive: true);
        }
    }

    internal sealed record ClipStep(string? Text, string? Clip, string? ToolFile);

    private static ClipStep SpokenText(string text) => new(text, null, null);
    private static ClipStep GeneratedClip(string name) => new(null, name, null);
    private static ClipStep OtherTool(string? file = null) => new(null, null, file);

    /// <summary>
    /// Writes a settled run as RunWorker does: each text an assistant message, each tool call a tool execution between
    /// them, every tool file published on the next message (a clip is generate_audio's, any other file attach_file's).
    /// Returns the message texts.
    /// </summary>
    private static async Task<string[]> SeedRunAsync(string connectionString, Guid owner, Guid agent, Guid conversation, Guid run,
        ClipStep[] steps, string runStatus = "succeeded")
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        async Task Execute(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("run", run);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run");
        var messageIds = new Guid?[steps.Length];
        Guid? next = null;
        for (var index = steps.Length - 1; index >= 0; index--)
            if (steps[index].Text is not null) next = messageIds[index] = Guid.NewGuid();
            else messageIds[index] = next;
        for (var index = 0; index < steps.Length; index++)
            if (steps[index].Text is { } text)
                await Execute("""
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (@id, @owner, @conversation, @run, @sequence, 'assistant', @content)
                    """, ("id", messageIds[index]!.Value), ("sequence", index + 1), ("content", text));
        var ordinals = new Dictionary<Guid, int>();
        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            var sequence = index + 1;
            if (step.Text is not null) continue;
            var tool = Guid.NewGuid();
            await Execute("""
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                    provider_turn_id, provider_tool_name, provider_arguments_json, command, status, provider_result_content, exit_code,
                    requested_at, started_at, completed_at)
                VALUES (@id, @owner, @agent, @conversation, @run, @sequence, @sequence, @call, gen_random_uuid(), @name, '{}', @name,
                    'succeeded', '{"status":"attached"}', 0, clock_timestamp(), clock_timestamp(), clock_timestamp())
                """, ("id", tool), ("sequence", sequence), ("call", $"call-{sequence}"),
                ("name", step.Clip is null ? AttachFileTool.Name : GenerateAudioTool.Name));
            if (step.Clip is null && step.ToolFile is null) continue;
            var message = messageIds[index]!.Value;
            var ordinal = ordinals.GetValueOrDefault(message);
            ordinals[message] = ordinal + 1;
            var fileName = step.Clip is null ? step.ToolFile! : step.Clip + ".ogg";
            var bytes = Encoding.UTF8.GetBytes(step.Clip is null ? "notes" : "clip:" + step.Clip);
            await Execute("""
                INSERT INTO message_attachments (
                    id, owner_user_id, agent_id, conversation_id, message_id, ordinal, original_file_name, kind, media_type,
                    byte_length, sha256, content, workspace_relative_path, attached_at, source_tool_execution_id)
                VALUES (gen_random_uuid(), @owner, @agent, @conversation, @message, @ordinal, @name, @kind, @media,
                    @length, @sha, @content, 'outbox/' || @name, clock_timestamp(), @tool)
                """, ("message", message), ("ordinal", ordinal), ("name", fileName),
                ("kind", step.Clip is null ? "file" : "audio"), ("media", step.Clip is null ? "text/plain" : "audio/ogg"),
                ("length", (long)bytes.Length), ("sha", System.Security.Cryptography.SHA256.HashData(bytes)), ("content", bytes),
                ("tool", tool));
        }
        await Execute("""
            UPDATE runs SET status=@status, completed_at=clock_timestamp(),
                error=CASE WHEN @status='failed' THEN 'Provider failed.' END
            WHERE id=@run
            """, ("status", runStatus));
        await transaction.CommitAsync();
        return steps.Where(step => step.Text is not null).Select(step => step.Text!).ToArray();
    }

    // Records what each play handed to the bridge: a synthesized chunk or a clip's stored bytes.
    private sealed class RecordingVoicePlayer(CloakSpoolOwnership spools, Func<string, Task> onPlay) : IChannelVoicePlayer
    {
        internal List<string> Played { get; } = [];
        internal List<bool> Quiet { get; } = [];
        internal List<bool> Continues { get; } = [];
        internal List<string?> SpeechReports { get; } = [];
        // Off for replies with a pause in them: the segment after a pause waits for quiet again.
        internal bool OnlyFirstWaitsForQuiet { get; init; } = true;
        // When each play (by its index) started and ended, as the bridge reports it; none by default.
        internal Func<int, VoicePlaybackTiming?>? Timing { get; set; }

        public Task ReportVoiceSpeechAsync(Guid accountId, string? failure)
        {
            SpeechReports.Add(failure);
            return Task.CompletedTask;
        }

        public Task<CloakSpoolOwnership.Lease?> ReserveOwnedAudioAsync(Guid accountId, string audioPath, CancellationToken cancellationToken) =>
            Task.FromResult<CloakSpoolOwnership.Lease?>(spools.Reserve(accountId, audioPath, ".audio", "N"));

        public Task<ChannelVoiceSession> ReadPlaybackSessionAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Session);

        public async Task<ChannelVoicePlayback> PlayOwnedAudioAsync(Guid accountId, ChannelVoiceTarget target,
            CloakSpoolOwnership.Lease spool, CancellationToken cancellationToken, bool awaitQuiet = false, bool continues = false, Guid? firstDeliveryId = null)
        {
            try
            {
                // Only the first segment waits for the room to fall quiet.
                if (OnlyFirstWaitsForQuiet) Assert.Equal(Played.Count == 0, awaitQuiet);
                Assert.Equal(Played.Count == 0, firstDeliveryId.HasValue);
                Quiet.Add(awaitQuiet);
                Continues.Add(continues);
                var played = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(spool.Path, cancellationToken));
                Played.Add(played);
                await onPlay(played);
                return new(Session, Timing?.Invoke(Played.Count - 1));
            }
            finally { spool.Finish(); }
        }

        private static readonly ChannelVoiceSession Session = new("connected", "server", "channel", MediaReady: true,
            MediaState: "ready", CanListen: true, CanSpeak: true);
    }

    private sealed class SpeechTextProvider(string? type = null) : IProviderPlugin, IProviderTextToSpeechCapability
    {
        internal List<string> Requests { get; } = [];
        internal List<string?> ContextIds { get; } = [];
        internal List<ProviderZonosExpression?> Expressions { get; } = [];
        internal List<double?> OutputGains { get; } = [];
        internal string? FailOn { get; init; }
        internal Func<string, Task>? OnSynthesize { get; init; }

        public ProviderPluginDescriptor Descriptor { get; } = new(type ?? "test-voice-speech", "Test voice speech", ProviderCapabilities.TextToSpeech, []);

        public async Task<ProviderSpeechAudio> SynthesizeAsync(ProviderConfig provider, ProviderTextToSpeechRequest request,
            Stream destination, CancellationToken cancellationToken)
        {
            if (request.Text == FailOn) throw new ProviderUnavailableException("Speech provider is down.");
            if (OnSynthesize is not null) await OnSynthesize(request.Text);
            Requests.Add(request.Text);
            ContextIds.Add(request.ContextId);
            Expressions.Add(request.Expression);
            OutputGains.Add(request.OutputGain);
            await destination.WriteAsync(Encoding.UTF8.GetBytes("speech:" + request.Text), cancellationToken);
            return new("audio/wav");
        }
    }

    private sealed class SpeechRegistry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid owner, Guid id, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultTextToSpeechAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(provider);
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class GeneratedAudioPlacementPostgreSqlCases
    {
        [PostgreSqlFact]
        public Task VoiceDeliveryPlaysEachClipAtItsCallBetweenTheSpeechBeforeAndAfterIt() => VerifyVoicePlacementAsync(
            // Text before a tool that makes no clip is not part of the spoken reply (as before): speech starts at the lead-in.
            [SpokenText("Let me think about that."), OtherTool(), SpokenText("The bard lifts her lute."), GeneratedClip("lute"), GeneratedClip("cheer"),
                SpokenText("The room falls silent."), GeneratedClip("door"), SpokenText("Someone knocks.")],
            ["speech:The bard lifts her lute.", "clip:lute", "clip:cheer", "speech:The room falls silent.", "clip:door",
                "speech:Someone knocks."]);

        [PostgreSqlFact]
        public Task VoiceDeliveryOfAClipWithNothingBeforeItPlaysTheClipFirst() => VerifyVoicePlacementAsync(
            [GeneratedClip("whale"), SpokenText("They sing for hours.")], ["clip:whale", "speech:They sing for hours."]);

        [PostgreSqlFact]
        public Task VoiceDeliveryWithoutClipsSpeaksOnlyTheFinalReply() => VerifyVoicePlacementAsync(
            [SpokenText("Let me check."), OtherTool(), SpokenText("It is sunny.")], ["speech:It is sunny."]);

        [PostgreSqlFact]
        public Task TheStopWordDuringAClipEndsTheDeliveryBeforeTheSpeechAfterIt() => VerifyVoicePlacementAsync(
            [SpokenText("The bard lifts her lute."), GeneratedClip("lute"), SpokenText("The room falls silent.")],
            ["speech:The bard lifts her lute.", "clip:lute"], stopDuring: "clip:lute");

        // The call's own provider turn wrote nothing: the last text before it leads up to the clip.
        [PostgreSqlFact]
        public Task VoiceDeliveryLeadsUpToAClipWithTheLastTextBeforeItsCall() => VerifyVoicePlacementAsync(
            [SpokenText("Too early."), OtherTool(), SpokenText("Let me check the forecast."), OtherTool(), GeneratedClip("rain"),
                SpokenText("Rain all afternoon.")],
            ["speech:Let me check the forecast.", "clip:rain", "speech:Rain all afternoon."]);

        // A run that failed after its clip was published: what it said and played comes first, its failure notice last.
        [PostgreSqlFact]
        public Task AFailedRunsNoticeComesAfterItsClipsAndText() => VerifyVoicePlacementAsync(
            [SpokenText("The bard lifts her lute."), GeneratedClip("lute"), SpokenText("The song")],
            ["speech:The bard lifts her lute.", "clip:lute", "speech:The song", "speech:Harness could not complete that request."],
            runStatus: "failed");

        // A missing or failing text-to-speech provider: the room hears nothing, so the reply is skipped and the account warns.
        [PostgreSqlFact]
        public Task AReplyWhoseFirstSpeechCannotBeSynthesizedIsSkippedAndReported() => VerifyVoicePlacementAsync(
            [SpokenText("It is sunny.")], [], failSynthesisOf: "It is sunny.");

        [PostgreSqlFact]
        public Task ASynthesisFailureAfterTheReplyStartedIsReportedAndTheRestIsRecordedAsNotSpoken() => VerifyVoicePlacementAsync(
            [SpokenText("The bard lifts her lute."), GeneratedClip("lute"), SpokenText("The room falls silent.")],
            ["speech:The bard lifts her lute.", "clip:lute"], failSynthesisOf: "The room falls silent.");

        // A text channel sends the clip as its own message ahead of the text it is published with; other files stay with the text.
        [PostgreSqlFact]
        public async Task ACloakTextClaimMarksOnlyGeneratedClipsToLeadTheirMessage()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-clip-text-{Guid.NewGuid():N}", "Clip text placement"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                await inbox.ReceiveAsync(account, Envelope("clip-text", "allowed", "play a fanfare"), CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                var messages = await SeedRunAsync(connectionString, owner.Id, conversation.AgentId, conversation.Id, runId,
                    [SpokenText("Trumpets!"), GeneratedClip("fanfare"), OtherTool("notes.txt"), SpokenText("Long live the queen.")]);
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                while (await outbox.PrepareNextPresentationAsync(owner.Id, CancellationToken.None)) { }

                var first = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("Trumpets!", first.Delivery.Content);
                Assert.Empty(first.Delivery.Attachments ?? []);
                await outbox.CompleteAsync(first, new(ChannelSendOutcome.Sent, ExternalMessageId: "one"), CancellationToken.None);
                var second = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(messages[^1], second.Delivery.Content);
                Assert.Equal([("fanfare.ogg", true), ("notes.txt", false)],
                    second.Delivery.Attachments!.Select(file => (file.FileName, file.Leading)));
                await outbox.CompleteAsync(second, new(ChannelSendOutcome.Sent, ExternalMessageId: "two"), CancellationToken.None);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
