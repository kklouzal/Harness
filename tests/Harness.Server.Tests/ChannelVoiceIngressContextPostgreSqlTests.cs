using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private sealed class HeldVoiceContextSpeechAdapter(string text) : IProviderPlugin, IProviderSpeechToTextCapability
    {
        internal string Text { get; } = text;
        internal int CallCount { get; private set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderPluginDescriptor Descriptor { get; } = new("test-voice-context-stt", "Voice context test STT",
            ProviderCapabilities.SpeechToText, []);

        public async Task<ProviderSpeechToTextResult> TranscribeAsync(
            ProviderConfig provider, ProviderSpeechToTextRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            await request.Audio.CopyToAsync(Stream.Null, cancellationToken);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(Text);
        }
    }

    private sealed class VoiceContextSpeechRegistry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(ownerUserId == provider.OwnerUserId && providerId == provider.Id ? provider : null);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultSpeechToTextAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(ownerUserId == provider.OwnerUserId ? provider : null);
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceIngressContextPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task AnUtteranceWhoseFailureCannotBeStoredDoesNotEndTheWorker()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                var account = await UseCloakContextAccountAsync(connection, fixture.AccountId);
                var root = Directory.CreateTempSubdirectory("harness-voice-outage-").FullName;
                // Admission reads its authority from a database that is away, and the runtime warning cannot be written either.
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Port=1;Username=none;Database=none;Timeout=2;Pooling=false",
                    ["Channels:Cloak:MediaRootPath"] = root
                }).Build();
                var settings = new CloakAdapterSettings(configuration);
                var spools = new CloakSpoolOwnership(settings);
                var queue = new ChannelVoiceIngressQueue(settings, spools);
                using var contexts = new ChannelVoiceContextStore(configuration);
                var now = DateTime.UtcNow;
                var sessionId = Guid.NewGuid();
                contexts.Observe(account, 1, sessionId, new("connected", "voice-name-scope", "voice-outage", now,
                    [new("speaker", false, false, false, false, false)],
                    MediaReady: true, MediaState: "duplexReady", CanListen: true, CanSpeak: true));
                var host = fixture.Services.GetRequiredService<CloakRuntimeHost>();
                using var registration = new VoiceIngressObservationRegistration(host, account);
                await CloakRuntimeHost.WriteStatusAsync(connectionString, account, "ready", "test-bot", "Test Bot", null, default);
                var trigger = $"reject_warning_{Guid.NewGuid():N}";
                await using (var install = new NpgsqlCommand($"""
                    CREATE FUNCTION "{trigger}"() RETURNS trigger LANGUAGE plpgsql AS $body$
                    BEGIN RAISE EXCEPTION 'Injected voice warning persistence failure'; END;
                    $body$;
                    CREATE TRIGGER "{trigger}" BEFORE UPDATE ON channel_account_runtime
                    FOR EACH ROW WHEN (NEW.account_id='{account.Id:D}'::uuid) EXECUTE FUNCTION "{trigger}"();
                    """, connection))
                    await install.ExecuteNonQueryAsync();
                var readiness = new DatabaseInitializationReadiness();
                readiness.MarkReady();
                var adapter = new HeldVoiceContextSpeechAdapter("Never transcribed.");
                using var worker = new ChannelVoiceIngressWorker(queue,
                    new ProviderSpeechService(new VoiceContextSpeechRegistry(new(Guid.NewGuid(), account.StateNamespace, "Voice outage STT",
                        adapter.Descriptor.Type, null, "fixture", TimeSpan.FromSeconds(20), true, 0)), new ProviderAdapterCatalog([adapter])),
                    host, fixture.Services.GetRequiredService<ChannelInboxStore>(), contexts,
                    new ChannelVoiceContextAuthorization(configuration), readiness,
                    NullLogger<ChannelVoiceIngressWorker>.Instance, configuration: configuration);
                try
                {
                    var directory = Directory.CreateDirectory(Path.Combine(root, account.Id.ToString("N"))).FullName;
                    async Task<string> EnqueueAsync()
                    {
                        var path = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
                        await File.WriteAllBytesAsync(path, WaveAudioValidationTests.Wave());
                        var key = $"voice:{Guid.NewGuid():D}";
                        var utterance = new CloakVoiceUtterance(key, key, "voice-name-scope", "voice-outage", "speaker", "Speaker",
                            path, "audio/wav", now, sessionId, now.AddMilliseconds(-250), now);
                        Assert.True(contexts.TryCapture(account, utterance, out var token));
                        Assert.True(queue.TryEnqueue(account, utterance, token));
                        return path;
                    }
                    async Task ConsumedAsync(string path)
                    {
                        for (var attempt = 0; attempt < 200 && File.Exists(path) && !worker.ExecuteTask!.IsCompleted; attempt++)
                            await Task.Delay(50);
                        Assert.False(File.Exists(path));
                    }
                    await worker.StartAsync(default);
                    await ConsumedAsync(await EnqueueAsync());
                    // The queue stays open: the next utterance is taken too.
                    await ConsumedAsync(await EnqueueAsync());
                    Assert.False(worker.ExecuteTask!.IsCompleted);
                    Assert.Equal(0, adapter.CallCount);
                }
                finally
                {
                    await worker.StopAsync(default);
                    await using var cleanup = new NpgsqlCommand($"""
                        DROP TRIGGER "{trigger}" ON channel_account_runtime;
                        DROP FUNCTION "{trigger}"();
                        """, connection);
                    await cleanup.ExecuteNonQueryAsync();
                    Directory.Delete(root, recursive: true);
                }
            });
        }

        [PostgreSqlTheory]
        [InlineData("context_only")]
        [InlineData("allowed")]
        [InlineData("epoch_changed")]
        [InlineData("binding_disabled")]
        [InlineData("allowlist_revoked")]
        [InlineData("history_rejected")]
        [InlineData("departed_expired")]
        [InlineData("departed_rejoined")]
        [InlineData("empty")]
        [InlineData("empty_context_only")]
        [InlineData("empty_epoch_changed")]
        [InlineData("empty_binding_disabled")]
        [InlineData("stop_word")]
        [InlineData("stop_word_context_only")]
        [InlineData("stop_phrase")]
        [InlineData("stop_phrase_replaces_stop")]
        public async Task VoiceIngressCollectsContextAndRechecksTurnAuthorityAfterTranscription(string scenario)
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                // The binding's own stop words: "cancel" and "be quiet" stop the audio, and "stop" is then ordinary speech.
                var body = fixture.Binding("voice-ingress-context");
                if (scenario.StartsWith("stop_phrase", StringComparison.Ordinal)) body["voiceStopPhrases"] = new[] { "Cancel", "be quiet" };
                using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var bindingId = (await Json(create)).GetProperty("id").GetGuid();
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                var account = await UseCloakContextAccountAsync(connection, fixture.AccountId);
                var root = Directory.CreateTempSubdirectory("harness-voice-context-ingress-").FullName;
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString,
                    ["Channels:Cloak:MediaRootPath"] = root,
                    ["Channels:VoiceContext:DepartedParticipantRetentionMinutes"] =
                        scenario is "departed_expired" or "departed_rejoined" ? "0" : "10",
                    ["Channels:VoiceContext:MaxTranscriptCharactersPerChannel"] = scenario == "history_rejected" ? "1" : "1000000"
                }).Build();
                var settings = new CloakAdapterSettings(configuration);
                var spools = new CloakSpoolOwnership(settings);
                var queue = new ChannelVoiceIngressQueue(settings, spools);
                using var contexts = new ChannelVoiceContextStore(configuration);
                var speaker = scenario is "context_only" or "empty_context_only" or "stop_word_context_only" ? "context-only-speaker" : "allowed-speaker";
                var now = DateTime.UtcNow;
                var sessionId = Guid.NewGuid();
                var session = new ChannelVoiceSession("connected", "voice-name-scope", "voice-ingress-context", now,
                    [new(speaker, false, false, false, false, false)],
                    MediaReady: true, MediaState: "duplexReady", CanListen: true, CanSpeak: true);
                contexts.Observe(account, 1, sessionId, session);
                var target = new ChannelVoiceTarget("voice-name-scope", "voice-ingress-context");
                var noSpeech = scenario.StartsWith("empty", StringComparison.Ordinal);
                var stopWord = scenario.StartsWith("stop_word", StringComparison.Ordinal) || scenario == "stop_phrase_replaces_stop";
                var adapter = new HeldVoiceContextSpeechAdapter(noSpeech ? "" : scenario == "stop_phrase" ? "Hey voice name agent, be quiet."
                    : stopWord ? "Voice name agent, stop." : "Nova, this came from the recorded speaker.");
                var stopRequests = new List<Guid>();
                var stops = new ChannelVoicePlaybackStops((id, _) => { lock (stopRequests) stopRequests.Add(id); return Task.CompletedTask; });
                var provider = new ProviderConfig(Guid.NewGuid(), account.StateNamespace, "Voice context test STT",
                    adapter.Descriptor.Type, null, "fixture", TimeSpan.FromSeconds(20), true, 0);
                var speech = new ProviderSpeechService(new VoiceContextSpeechRegistry(provider),
                    new ProviderAdapterCatalog([adapter]));
                var host = fixture.Services.GetRequiredService<CloakRuntimeHost>();
                using var observation = noSpeech ? new VoiceIngressObservationRegistration(host, account) : null;
                if (noSpeech)
                {
                    await CloakRuntimeHost.WriteStatusAsync(connectionString, account, "ready", "test-bot", "Test Bot", null, default);
                    await host.ReportVoiceIngressAsync(account, succeeded: false);
                    Assert.Contains("could not be transcribed or admitted", (await ReadVoiceRuntimeObservationAsync(connection, account.Id)).Warning);
                }
                using var worker = new ChannelVoiceIngressWorker(queue, speech,
                    host,
                    fixture.Services.GetRequiredService<ChannelInboxStore>(), contexts,
                    new ChannelVoiceContextAuthorization(configuration), new DatabaseInitializationReadiness(),
                    NullLogger<ChannelVoiceIngressWorker>.Instance, stops: stops, configuration: configuration);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                Task? processing = null;
                Exception? primary = null;
                try
                {
                    var directory = Directory.CreateDirectory(Path.Combine(root, account.Id.ToString("N"))).FullName;
                    var path = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
                    await File.WriteAllBytesAsync(path, WaveAudioValidationTests.Wave(), deadline.Token);
                    var eventKey = $"voice:{Guid.NewGuid():D}";
                    bool? overlap = scenario switch { "allowed" => true, "history_rejected" => false, _ => null };
                    int? speechMilliseconds = scenario switch { "allowed" => 12_000, "history_rejected" => 0, _ => null };
                    var utterance = new CloakVoiceUtterance(eventKey, eventKey, target.ScopeId,
                        target.ConversationId, speaker, "Recorded Speaker", path, "audio/wav", now,
                        sessionId, now.AddMilliseconds(scenario == "allowed" ? -13_000 : -250), now,
                        Turn: overlap is not null ? JsonSerializer.SerializeToElement(new { othersSpeaking = overlap, speechMs = speechMilliseconds }) : null);
                    Assert.True(contexts.TryCapture(account, utterance, out var token));
                    Assert.NotNull(token);
                    Assert.True(queue.TryEnqueue(account, utterance, token));
                    var item = await queue.ReadAsync(deadline.Token);
                    processing = worker.ProcessAsync(item, deadline.Token);
                    await adapter.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
                    Assert.True(File.Exists(path));
                    Assert.Equal(1, spools.OwnerCount);

                    if (scenario is "epoch_changed" or "empty_epoch_changed")
                        contexts.Observe(account, 1, Guid.NewGuid(), session);
                    else if (scenario is "binding_disabled" or "empty_binding_disabled")
                    {
                        await using var disable = new NpgsqlCommand(
                            "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", connection);
                        disable.Parameters.AddWithValue("id", bindingId);
                        Assert.Equal(1, await disable.ExecuteNonQueryAsync(deadline.Token));
                    }
                    else if (scenario == "allowlist_revoked")
                    {
                        await using var revoke = new NpgsqlCommand(
                            "UPDATE channel_allowed_users SET enabled=FALSE WHERE binding_id=@id", connection);
                        revoke.Parameters.AddWithValue("id", bindingId);
                        Assert.Equal(1, await revoke.ExecuteNonQueryAsync(deadline.Token));
                    }
                    else if (scenario is "departed_expired" or "departed_rejoined")
                    {
                        contexts.Observe(account, 1, sessionId, session with { Participants = [] });
                        if (scenario == "departed_rejoined")
                            contexts.Observe(account, 1, sessionId, session);
                        Assert.True(contexts.IsSessionCurrent(account, token));
                    }

                    adapter.Release.TrySetResult();
                    await processing.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
                    Assert.Equal(1, adapter.CallCount);
                    Assert.False(File.Exists(path));
                    Assert.Equal(0, spools.OwnerCount);
                    if (noSpeech)
                    {
                        var warning = (await ReadVoiceRuntimeObservationAsync(connection, account.Id)).Warning;
                        if (scenario is "empty" or "empty_context_only") Assert.Null(warning);
                        else Assert.Contains("could not be transcribed or admitted", warning);
                    }
                    var snapshot = Assert.IsType<ChannelVoiceContextSnapshot>(contexts.Read(account, target, await VoiceContextRouteAsync(account, target)));
                    // The stop word of an allowed speaker stops the bot's audio and is never recorded; anyone else's is room context.
                    Assert.Equal(scenario is "stop_word" or "stop_phrase" ? [account.Id] : [], stopRequests);
                    var retainsHistory = scenario is "context_only" or "allowed" or "allowlist_revoked" or "stop_word_context_only"
                        or "stop_phrase_replaces_stop";
                    if (retainsHistory)
                    {
                        var transcript = Assert.Single(snapshot.Transcripts);
                        Assert.Equal(speaker, transcript.NativeUserId);
                        Assert.Equal(adapter.Text, transcript.Text);
                        Assert.Equal(transcript, Assert.Single(Assert.Single(snapshot.Participants).Transcripts));
                    }
                    else Assert.Empty(snapshot.Transcripts);
                    if (scenario == "departed_expired") Assert.Empty(snapshot.Participants);
                    else if (scenario == "departed_rejoined")
                    {
                        var rejoined = Assert.Single(snapshot.Participants);
                        Assert.Equal(speaker, rejoined.NativeUserId);
                        Assert.True(rejoined.Connected);
                        Assert.Empty(rejoined.Transcripts);
                    }
                    Assert.Equal(scenario == "history_rejected" ? 1L : 0L, snapshot.RejectedTranscripts);

                    await using var inbox = new NpgsqlCommand("""
                        SELECT native_user_id,content,channel_mode,voice_others_speaking,voice_speech_milliseconds
                        FROM channel_inbound_events
                        WHERE account_id=@account AND event_key=@event;
                        """, connection);
                    inbox.Parameters.AddWithValue("account", account.Id);
                    inbox.Parameters.AddWithValue("event", eventKey);
                    await using var reader = await inbox.ExecuteReaderAsync(deadline.Token);
                    var shouldTrigger = scenario is "allowed" or "history_rejected" or "departed_expired" or "departed_rejoined"
                        or "stop_phrase_replaces_stop";
                    Assert.Equal(shouldTrigger, await reader.ReadAsync(deadline.Token));
                    if (shouldTrigger)
                    {
                        Assert.Equal(speaker, reader.GetString(0));
                        Assert.Equal(adapter.Text, reader.GetString(1));
                        Assert.Equal("voice", reader.GetString(2));
                        Assert.Equal(overlap, reader.IsDBNull(3) ? null : reader.GetBoolean(3));
                        Assert.Equal(speechMilliseconds, reader.IsDBNull(4) ? null : reader.GetInt32(4));
                        Assert.False(await reader.ReadAsync(deadline.Token));
                    }
                }
                catch (Exception exception)
                {
                    primary = exception;
                    throw;
                }
                finally
                {
                    adapter.Release.TrySetResult();
                    deadline.Cancel();
                    var failures = new List<Exception>();
                    if (processing is not null)
                        try { await processing.WaitAsync(TimeSpan.FromSeconds(10)); }
                        catch (Exception cleanup) { failures.Add(cleanup); }
                    try { queue.CloseAndDiscardPending(); }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                    if ((processing is null || processing.IsCompleted) && spools.OwnerCount == 0)
                        try { Directory.Delete(root, recursive: true); }
                        catch (Exception cleanup) { failures.Add(cleanup); }
                    else failures.Add(new InvalidOperationException(
                        $"Voice fixture still owns consumers; retained media root {root}."));
                    if (failures.Count > 0)
                        throw new AggregateException("Voice context ingress fixture cleanup failed.",
                            primary is null ? failures : new[] { primary }.Concat(failures));
                }
            });
        }
    }
}
