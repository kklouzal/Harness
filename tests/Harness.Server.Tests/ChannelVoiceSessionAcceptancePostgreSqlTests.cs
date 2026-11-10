using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private static Task WithSessionAcceptanceFixtureAsync(Func<SessionAcceptanceFixture, Task> body) =>
        WithVoiceNameFixtureAsync(async routing =>
        {
            foreach (var room in new[] { "voice-session-A", "voice-session-B" })
            {
                using var create = await routing.Client.PostAsJsonAsync("/api/channel-bindings", routing.Binding(room));
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            }
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await connection.OpenAsync();
            var account = await UseCloakContextAccountAsync(connection, routing.AccountId);
            var fixture = new SessionAcceptanceFixture(account, routing.Services);
            Exception? primary = null;
            try { await body(fixture); }
            catch (Exception exception) { primary = exception; throw; }
            finally
            {
                try { await fixture.DisposeAsync(); }
                catch (Exception cleanup) when (primary is not null)
                { throw new AggregateException("Voice session acceptance test and owned cleanup failed.", primary, cleanup); }
            }
        });

    private sealed record SessionAcceptedInput(string ScopeId, string ConversationId,
        string NativeUserId, string Content, string ChannelMode);

    private static async Task WaitForBlockedVoiceInsertAsync(int blocker, string? application = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await monitor.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                WHERE datname=current_database() AND (@application IS NULL OR application_name=@application)
                  AND wait_event_type='Lock' AND @blocker=ANY(pg_blocking_pids(pid))
                  AND query LIKE '%INSERT INTO channel_inbound_events%');
            """, monitor);
        command.Parameters.Add("application", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)application ?? DBNull.Value;
        command.Parameters.AddWithValue("blocker", blocker);
        while (await command.ExecuteScalarAsync(deadline.Token) is not true)
            await Task.Delay(5, deadline.Token);
    }

    private sealed class SessionAcceptanceFixture : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("harness-voice-session-acceptance-").FullName;
        private readonly string _application = $"voice-session-acceptance-{Guid.NewGuid():N}";
        private readonly ChannelVoiceIngressQueue _queue;
        private readonly ChannelVoiceIngressWorker _worker;
        private readonly ChannelInboxWakeSignal _inboxWake = new();
        private readonly ChannelTransportWakeSignal _outboxWake = new();
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));
        private readonly Guid _session = Guid.NewGuid();
        internal ChannelAccountContext Account { get; }
        internal ChannelVoiceTarget OriginalTarget { get; } = new("voice-name-scope", "voice-session-A");
        internal ChannelVoiceTarget ReplacementTarget { get; } = new("voice-name-scope", "voice-session-B");
        internal ChannelVoiceContextStore Contexts { get; }
        internal CloakSpoolOwnership Spools { get; }
        internal SessionAcceptanceSpeechProvider Provider { get; } = new();
        internal Task? Processing { get; private set; }
        internal string AudioPath { get; private set; } = "";

        internal SessionAcceptanceFixture(ChannelAccountContext account, IServiceProvider services)
        {
            Account = account;
            var scopedConnection = new NpgsqlConnectionStringBuilder(PostgreSqlFactAttribute.ConnectionString!)
            { ApplicationName = _application }.ConnectionString;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = scopedConnection,
                ["Channels:Cloak:MediaRootPath"] = _root
            }).Build();
            var settings = new CloakAdapterSettings(configuration);
            Spools = new(settings);
            _queue = new(settings, Spools);
            Contexts = new(configuration);
            Contexts.Observe(Account, 1, _session, Session(OriginalTarget));
            var provider = new ProviderConfig(Guid.NewGuid(), account.StateNamespace, "Session acceptance STT",
                Provider.Descriptor.Type, null, "fixture", TimeSpan.FromSeconds(20), true, 0);
            var speech = new ProviderSpeechService(new VoiceContextSpeechRegistry(provider), new ProviderAdapterCatalog([Provider]));
            _worker = new(_queue, speech, services.GetRequiredService<CloakRuntimeHost>(),
                new ChannelInboxStore(configuration, _inboxWake, _outboxWake),
                Contexts, new(configuration), new DatabaseInitializationReadiness(), NullLogger<ChannelVoiceIngressWorker>.Instance);
        }

        internal async Task ProcessAsync(bool held)
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, Account.Id.ToString("N"))).FullName;
            AudioPath = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
            await File.WriteAllBytesAsync(AudioPath, WaveAudioValidationTests.Wave(), _deadline.Token);
            if (!held) Provider.Release.TrySetResult();
            var now = DateTime.UtcNow;
            var eventKey = $"voice-session-acceptance:{Guid.NewGuid():N}";
            var utterance = new CloakVoiceUtterance(eventKey, eventKey, OriginalTarget.ScopeId,
                OriginalTarget.ConversationId, "allowed-speaker", "Recorded Speaker", AudioPath,
                "audio/wav", now, _session, now.AddMilliseconds(-250), now);
            Assert.True(Contexts.TryCapture(Account, utterance, out var token));
            Assert.True(_queue.TryEnqueue(Account, utterance, token));
            Processing = _worker.ProcessAsync(await _queue.ReadAsync(_deadline.Token), _deadline.Token);
        }

        internal void MoveToReplacementRoom() => Contexts.Observe(Account, 1, Guid.NewGuid(), Session(ReplacementTarget));

        private static ChannelVoiceSession Session(ChannelVoiceTarget target) => new("connected", target.ScopeId,
            target.ConversationId, DateTime.UtcNow, [new("allowed-speaker", false, false, false, false, false)],
            MediaReady: true, MediaState: "duplexReady", CanListen: true, CanSpeak: true);

        internal Task WaitForBlockedInsertAsync(int blocker) => WaitForBlockedVoiceInsertAsync(blocker, _application);

        internal async Task<SessionAcceptedInput[]> ReadPublishedAsync()
        {
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await connection.OpenAsync(_deadline.Token);
            await using var command = new NpgsqlCommand("""
                SELECT native_scope_id,native_conversation_id,native_user_id,content,channel_mode
                FROM channel_inbound_events WHERE owner_user_id=@owner AND account_id=@account;
                """, connection);
            command.Parameters.AddWithValue("owner", Account.StateNamespace);
            command.Parameters.AddWithValue("account", Account.Id);
            var inputs = new List<SessionAcceptedInput>();
            await using var reader = await command.ExecuteReaderAsync(_deadline.Token);
            while (await reader.ReadAsync(_deadline.Token))
                inputs.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
            return inputs.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            Provider.Release.TrySetResult();
            Provider.Settle.TrySetResult();
            _deadline.Cancel();
            var failures = new List<Exception>();
            if (Processing is not null)
                try { await Processing.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) when (_deadline.IsCancellationRequested) { }
                catch (Exception cleanup) { failures.Add(cleanup); }
            try { _queue.CloseAndDiscardPending(); }
            catch (Exception cleanup) { failures.Add(cleanup); }
            if ((Processing is null || Processing.IsCompleted) && Spools.OwnerCount == 0)
            {
                try { Directory.Delete(_root, recursive: true); }
                catch (Exception cleanup) { failures.Add(cleanup); }
                try { Contexts.Dispose(); }
                catch (Exception cleanup) { failures.Add(cleanup); }
                _worker.Dispose();
                _inboxWake.Dispose();
                _outboxWake.Dispose();
                _deadline.Dispose();
            }
            else failures.Add(new InvalidOperationException($"Session acceptance fixture retains live consumers at {_root}."));
            if (failures.Count > 0) throw new AggregateException("Voice session acceptance cleanup failed.", failures);
        }
    }

    private sealed class SessionAcceptanceSpeechProvider : IProviderPlugin, IProviderSpeechToTextCapability
    {
        internal string Text => "Nova, retain the accepted original voice request.";
        internal CancellationToken RequestToken { get; private set; }
        internal Stream? Input { get; private set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Settle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderPluginDescriptor Descriptor { get; } = new("test-session-acceptance-stt", "Session acceptance STT",
            ProviderCapabilities.SpeechToText, []);

        public async Task<ProviderSpeechToTextResult> TranscribeAsync(ProviderConfig provider,
            ProviderSpeechToTextRequest request, CancellationToken cancellationToken)
        {
            RequestToken = cancellationToken;
            Input = request.Audio;
            try
            {
                await request.Audio.CopyToAsync(Stream.Null, cancellationToken);
                Started.TrySetResult();
                try { await Release.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    CancellationObserved.TrySetResult();
                    // Cancellation is observed, but the provider still owns the
                    // stream until its separately controlled completion settles.
                    await Settle.Task;
                    throw;
                }
                return new(Text);
            }
            finally { Finished.TrySetResult(); }
        }
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceSessionAcceptancePostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task AcceptedVoiceInputKeepsItsOriginalRouteWhileInsertWaitsAcrossRoomRetirement()
        {
            await WithSessionAcceptanceFixtureAsync(async fixture =>
            {
                await using var blocker = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await blocker.OpenAsync();
                await using var transaction = await blocker.BeginTransactionAsync();
                await using (var command = new NpgsqlCommand(
                    "LOCK channel_inbound_events IN ACCESS EXCLUSIVE MODE", blocker, transaction))
                    await command.ExecuteNonQueryAsync();

                await fixture.ProcessAsync(held: false);
                await fixture.Provider.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.WaitForBlockedInsertAsync(blocker.ProcessID);
                Assert.Single(fixture.Contexts.Read(fixture.Account, fixture.OriginalTarget, await VoiceContextRouteAsync(fixture.Account, fixture.OriginalTarget))!.Transcripts);
                fixture.MoveToReplacementRoom();
                Assert.False(fixture.Provider.RequestToken.IsCancellationRequested);
                Assert.False(fixture.Processing!.IsCompleted);
                Assert.True(File.Exists(fixture.AudioPath));
                Assert.Equal(1, fixture.Spools.OwnerCount);

                await transaction.CommitAsync();
                await fixture.Processing.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(fixture.Provider.RequestToken.IsCancellationRequested);
                Assert.Null(fixture.Contexts.Read(fixture.Account, fixture.OriginalTarget, await VoiceContextRouteAsync(fixture.Account, fixture.OriginalTarget)));
                Assert.Empty(fixture.Contexts.Read(fixture.Account, fixture.ReplacementTarget, await VoiceContextRouteAsync(fixture.Account, fixture.OriginalTarget))!.Transcripts);
                var published = Assert.Single(await fixture.ReadPublishedAsync());
                Assert.Equal(fixture.OriginalTarget.ScopeId, published.ScopeId);
                Assert.Equal(fixture.OriginalTarget.ConversationId, published.ConversationId);
                Assert.Equal("allowed-speaker", published.NativeUserId);
                Assert.Equal(fixture.Provider.Text, published.Content);
                Assert.Equal("voice", published.ChannelMode);
                Assert.False(File.Exists(fixture.AudioPath));
                Assert.Equal(0, fixture.Spools.OwnerCount);
            });
        }

        [PostgreSqlFact]
        public async Task UnacceptedVoiceRequestObservesRetirementButKeepsItsSpoolUntilProviderSettlement()
        {
            await WithSessionAcceptanceFixtureAsync(async fixture =>
            {
                await fixture.ProcessAsync(held: true);
                await fixture.Provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.MoveToReplacementRoom();
                await fixture.Provider.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(fixture.Provider.RequestToken.IsCancellationRequested);
                Assert.False(fixture.Provider.Finished.Task.IsCompleted);
                Assert.False(fixture.Processing!.IsCompleted);
                Assert.True(fixture.Provider.Input!.CanRead);
                Assert.True(File.Exists(fixture.AudioPath));
                Assert.Equal(1, fixture.Spools.OwnerCount);

                fixture.Provider.Settle.TrySetResult();
                await fixture.Processing.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(fixture.Provider.Finished.Task.IsCompletedSuccessfully);
                Assert.False(fixture.Provider.Input.CanRead);
                Assert.False(File.Exists(fixture.AudioPath));
                Assert.Equal(0, fixture.Spools.OwnerCount);
                Assert.Empty(await fixture.ReadPublishedAsync());
                Assert.Null(fixture.Contexts.Read(fixture.Account, fixture.OriginalTarget, await VoiceContextRouteAsync(fixture.Account, fixture.OriginalTarget)));
                Assert.Empty(fixture.Contexts.Read(fixture.Account, fixture.ReplacementTarget, await VoiceContextRouteAsync(fixture.Account, fixture.OriginalTarget))!.Transcripts);
            });
        }
    }
}
