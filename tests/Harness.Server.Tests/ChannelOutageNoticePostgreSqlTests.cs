using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Cloak notices for runs paused on a provider outage (docs/channels.md#provider-outages): one bot message per paused
// channel run, posted once, recorded in runs.provider_wait_notice, deleted when the run resumes or ends (also after a
// restart), never a transcript message or outbox row.
public sealed class ChannelOutageNoticePostgreSqlTests
{
    private static readonly DateTime Since = new(2026, 11, 8, 14, 3, 0, DateTimeKind.Utc);

    internal sealed class RecordingNoticePlugin : IChannelPlugin, IChannelOutboundTextCapability, IChannelOutboundGroupMessagesCapability,
        IChannelOutageNoticeCapability
    {
        internal List<(Guid Account, ChannelOutageNoticeTarget Target, string Content, string MessageId)> Posted { get; } = [];
        internal List<(Guid Account, ChannelOutageNoticeTarget Target, string MessageId, DateTime? SentAt)> Deleted { get; } = [];
        internal int DeleteFailuresRemaining { get; set; }

        public ChannelPluginDescriptor Descriptor { get; } = new(CloakChannelAdapter.Type, "Outage notice test",
            ChannelCapabilities.OutboundText | ChannelCapabilities.OutboundGroupMessages, []);

        public Task<ChannelOutageNoticePost> PostOutageNoticeAsync(ChannelAccountContext account, ChannelOutageNoticeTarget target,
            string content, CancellationToken cancellationToken)
        {
            var id = $"notice-{Posted.Count + 1}";
            Posted.Add((account.Id, target, content, id));
            return Task.FromResult(new ChannelOutageNoticePost(id, Since.AddMinutes(1)));
        }

        public Task DeleteOutageNoticeAsync(ChannelAccountContext account, ChannelOutageNoticeTarget target, string nativeMessageId,
            DateTime? sentAt, CancellationToken cancellationToken)
        {
            if (DeleteFailuresRemaining > 0)
            {
                DeleteFailuresRemaining--;
                throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
            }
            Deleted.Add((account.Id, target, nativeMessageId, sentAt));
            return Task.CompletedTask;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        internal Harness(string connectionString, RecordingNoticePlugin plugin, ManualTimeProvider clock)
        {
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build();
            Tracker = new ProviderOutageTracker(new ProviderOutageTests.ScriptedProbe(), new ProviderOutageStore(Configuration),
                NullLogger<ProviderOutageTracker>.Instance, clock);
            Pauses = new RunProviderPauses(Configuration, Tracker, new RunWorkerWakeSignal(), Broadcaster, Cancellations,
                NullLogger<RunProviderPauses>.Instance);
            Notices = new ChannelOutageNotices(Configuration, new ChannelAdapterCatalog([plugin]), Pauses,
                new DatabaseInitializationReadiness(), clock, NullLogger<ChannelOutageNotices>.Instance);
        }

        internal IConfiguration Configuration { get; }
        internal ProviderOutageTracker Tracker { get; }
        internal RunProviderPauses Pauses { get; }
        internal ChannelOutageNotices Notices { get; }
        private AssistantDeltaBroadcaster Broadcaster { get; } = new();
        private RunCancellationCoordinator Cancellations { get; } = new();

        public async ValueTask DisposeAsync()
        {
            Notices.Dispose();
            await Tracker.DisposeAsync();
            Broadcaster.Dispose();
            Cancellations.Dispose();
        }
    }

    private sealed record Fixture(string ConnectionString, Guid OwnerId, Guid AccountId, Guid RunId, Guid WebRunId, Guid ProviderId);

    // A running run that a Cloak group message started (thread and channel group included), paused for its provider, and
    // a paused run started from the web in another conversation.
    private static async Task<Fixture> CreateAsync(string channelMode = "text")
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"outage-notice-{Guid.NewGuid():N}",
            "Outage Notice"))).Id;
        var account = Guid.NewGuid();
        var run = Guid.NewGuid();
        var webRun = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Channel'),
                (@web_conversation, @owner, @agent, 'Web');
            INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state,
                authentication_display_name, enabled)
            VALUES (@account, @owner, 'Cloak', 'cloak', '{}'::jsonb, 'authenticated', 'bot', TRUE);
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_scope_id,
                native_conversation_id, native_thread_id, native_user_id, native_message_id, native_group_id, content, channel_mode,
                status, conversation_id)
            VALUES (@event, @owner, @account, 'message:origin', 'message', 'group', 'server', 'channel',
                CASE WHEN @mode='text' THEN 'thread' END, 'person', 'origin', 'group', 'Hello', @mode, 'received', @conversation);
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, channel_origin_event_id)
            VALUES (@run, @owner, @conversation, 'running', clock_timestamp(), @event),
                   (@web_run, @owner, @web_conversation, 'running', clock_timestamp(), NULL);
            UPDATE runs SET provider_wait_since=@since, provider_wait_state='{"v":1}'::jsonb WHERE id IN (@run, @web_run);
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", Guid.NewGuid());
        command.Parameters.AddWithValue("conversation", Guid.NewGuid());
        command.Parameters.AddWithValue("web_conversation", Guid.NewGuid());
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("event", Guid.NewGuid());
        command.Parameters.AddWithValue("mode", channelMode);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("web_run", webRun);
        command.Parameters.AddWithValue("since", Since);
        await command.ExecuteNonQueryAsync();
        await using var provider = new NpgsqlCommand("SELECT provider_id FROM runs WHERE id=@run", connection);
        provider.Parameters.AddWithValue("run", run);
        return new(cs, owner, account, run, webRun, (Guid)(await provider.ExecuteScalarAsync())!);
    }

    private static async Task<T> ScalarAsync<T>(Fixture fixture, string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run", fixture.RunId);
        command.Parameters.AddWithValue("owner", fixture.OwnerId);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static Task ExecuteAsync(Fixture fixture, string sql) => ScalarAsync<object>(fixture, sql + " SELECT 1;");

    private static Task<string?> NoticeAsync(Fixture fixture) =>
        ScalarAsync<object>(fixture, "SELECT provider_wait_notice::text FROM runs WHERE id=@run")
            .ContinueWith(task => task.Result is string text ? text : null, TaskScheduler.Default);

    // Messages and outbox rows of the owner: a notice is neither.
    private static Task<long> TranscriptRowsAsync(Fixture fixture) => ScalarAsync<long>(fixture, """
        SELECT (SELECT count(*) FROM messages WHERE owner_user_id=@owner) + (SELECT count(*) FROM channel_outbox WHERE owner_user_id=@owner)
        """);

    private static async Task<ProviderConfig> LiveAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT provider_name, provider_type, provider_base_url, provider_model, provider_request_timeout_seconds,
                   provider_configuration::text
            FROM runs WHERE id=@run
            """, connection);
        command.Parameters.AddWithValue("run", fixture.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new(fixture.ProviderId, null, reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : new Uri(reader.GetString(2)), reader.GetString(3), TimeSpan.FromSeconds(reader.GetInt32(4)), true, 0,
            ConfigurationJson: reader.IsDBNull(5) ? "{}" : reader.GetString(5));
    }

    private static ManualTimeProvider Clock() => new(new DateTimeOffset(Since.AddMinutes(5)));

    [Fact]
    public void TheNoticeNamesTheProviderAndAnAbsoluteTimeAndNeverAControlCharacter()
    {
        Assert.Equal("TensorFold is not responding (since 14:03 UTC). Harness tries again every 90 seconds; "
            + "the reply continues automatically when it is back.", ChannelOutageNotices.Content("TensorFold", Since, Since.AddHours(2)));
        Assert.StartsWith("Tensor Fold is not responding (since 8 Nov 14:03 UTC).",
            ChannelOutageNotices.Content("Tensor\nFold", Since, Since.AddDays(1)), StringComparison.Ordinal);
        var longName = ChannelOutageNotices.Content(new string('x', 300), Since, Since);
        Assert.StartsWith(new string('x', 99) + "… is not responding", longName, StringComparison.Ordinal);
        Assert.True(longName.Length <= 500);
    }

    [PostgreSqlFact]
    public async Task APausedChannelRunGetsOneNoticeThatIsRemovedWhenItResumes()
    {
        var fixture = await CreateAsync();
        var plugin = new RecordingNoticePlugin();
        await using var harness = new Harness(fixture.ConnectionString, plugin, Clock());
        var token = TestContext.Current.CancellationToken;
        try
        {
            var transcript = await TranscriptRowsAsync(fixture);
            await harness.Notices.ReconcileAsync(token);

            // One plain notice where the run's message came from; the web run gets none.
            var posted = Assert.Single(plugin.Posted);
            Assert.Equal(fixture.AccountId, posted.Account);
            Assert.Equal(new ChannelOutageNoticeTarget("group", new("server", "channel", "thread"), null, "group"), posted.Target);
            Assert.Equal(ChannelOutageNotices.Content((await LiveAsync(fixture)).Name, Since, Since.AddMinutes(5)), posted.Content);
            Assert.Contains("is not responding (since 14:03 UTC)", posted.Content, StringComparison.Ordinal);
            var record = ChannelOutageNoticeRecord.Parse((await NoticeAsync(fixture))!);
            Assert.Equal((fixture.AccountId, "notice-1", Since.AddMinutes(1), "server", "channel", "thread", "group"),
                (record.AccountId, record.MessageId, record.SentAt, record.ScopeId, record.ConversationId, record.ThreadId, record.GroupId));
            Assert.Equal(0L, await ScalarAsync<long>(fixture, "SELECT count(*) FROM runs WHERE owner_user_id=@owner AND id<>@run AND provider_wait_notice IS NOT NULL"));

            // Later outage events (each failed probe) post nothing more.
            var outage = new ProviderOutageSnapshot(fixture.ProviderId, "Test", Since, Since.AddMinutes(10), 3, "HTTP 503");
            await harness.Pauses.OutageChangedAsync(outage, token);
            await harness.Notices.ReconcileAsync(token);
            await harness.Notices.ReconcileAsync(token);
            Assert.Single(plugin.Posted);
            Assert.Empty(plugin.Deleted);

            // The provider answers: the run becomes claimable again and its notice is deleted and cleared.
            await harness.Pauses.ProviderRecoveredAsync(fixture.ProviderId, await LiveAsync(fixture), token);
            await harness.Notices.ReconcileAsync(token);
            var deleted = Assert.Single(plugin.Deleted);
            Assert.Equal((fixture.AccountId, "notice-1", (DateTime?)Since.AddMinutes(1)), (deleted.Account, deleted.MessageId, deleted.SentAt));
            Assert.Equal(posted.Target, deleted.Target);
            Assert.Null(await NoticeAsync(fixture));
            Assert.True(await ScalarAsync<bool>(fixture, "SELECT provider_wait_resume_at IS NOT NULL FROM runs WHERE id=@run"));
            await harness.Notices.ReconcileAsync(token);
            Assert.Single(plugin.Posted);
            Assert.Single(plugin.Deleted);
            Assert.Equal(transcript, await TranscriptRowsAsync(fixture));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.OwnerId);
        }
    }

    [PostgreSqlFact]
    public async Task ARunThatEndsWhilePausedLosesItsNoticeAfterARestartAndAFailedDeleteIsRetried()
    {
        var fixture = await CreateAsync(channelMode: "voice");
        var plugin = new RecordingNoticePlugin();
        var clock = Clock();
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using (var before = new Harness(fixture.ConnectionString, plugin, clock))
                await before.Notices.ReconcileAsync(token);
            // A voice turn's notice goes to its voice channel's text chat: the address it came from.
            Assert.Equal(new ChannelOutageNoticeTarget("group", new("server", "channel", null), null, "group"),
                Assert.Single(plugin.Posted).Target);

            // Cancelled while paused (no worker): leaving 'running' ends the pause but keeps the notice record.
            await ExecuteAsync(fixture, "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@run;");
            Assert.False(await ScalarAsync<bool>(fixture, "SELECT provider_wait_since IS NOT NULL FROM runs WHERE id=@run"));
            Assert.NotNull(await NoticeAsync(fixture));

            // A new process (restart) deletes it from the record; the account is not connected at first, so it waits.
            plugin.DeleteFailuresRemaining = 1;
            await using var after = new Harness(fixture.ConnectionString, plugin, clock);
            await after.Notices.ReconcileAsync(token);
            Assert.Empty(plugin.Deleted);
            Assert.NotNull(await NoticeAsync(fixture));
            await after.Notices.ReconcileAsync(token);
            Assert.Empty(plugin.Deleted);
            clock.Advance(TimeSpan.FromSeconds(16));
            await after.Notices.ReconcileAsync(token);
            Assert.Equal("notice-1", Assert.Single(plugin.Deleted).MessageId);
            Assert.Null(await NoticeAsync(fixture));
            Assert.Single(plugin.Posted);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.OwnerId);
        }
    }

    [PostgreSqlFact]
    public async Task ANoticeWhoseRunRowIsDeletedIsStillRemoved()
    {
        var fixture = await CreateAsync();
        var plugin = new RecordingNoticePlugin();
        await using var harness = new Harness(fixture.ConnectionString, plugin, Clock());
        var token = TestContext.Current.CancellationToken;
        try
        {
            await harness.Notices.ReconcileAsync(token);
            Assert.Single(plugin.Posted);
            // The run ends and its conversation is deleted before the next pass.
            await ExecuteAsync(fixture, """
                UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@run;
                DELETE FROM conversations WHERE id=(SELECT conversation_id FROM runs WHERE id=@run);
                """);
            Assert.Equal(0L, await ScalarAsync<long>(fixture, "SELECT count(*) FROM runs WHERE id=@run"));
            await harness.Notices.ReconcileAsync(token);
            Assert.Equal("notice-1", Assert.Single(plugin.Deleted).MessageId);
            await harness.Notices.ReconcileAsync(token);
            Assert.Single(plugin.Deleted);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.OwnerId);
        }
    }

    [PostgreSqlFact]
    public async Task ANoticeThatCouldNotBeRecordedIsRecordedLaterAndNeverPostedTwice()
    {
        const string refuse = """
            CREATE FUNCTION test_refuse_notice_record() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'storage is unavailable for testing'; END $$;
            CREATE TRIGGER test_refuse_notice_record BEFORE UPDATE OF provider_wait_notice ON runs
            FOR EACH ROW EXECUTE FUNCTION test_refuse_notice_record();
            """;
        const string accept = """
            DROP TRIGGER IF EXISTS test_refuse_notice_record ON runs;
            DROP FUNCTION IF EXISTS test_refuse_notice_record();
            """;
        var fixture = await CreateAsync();
        var plugin = new RecordingNoticePlugin();
        await using var harness = new Harness(fixture.ConnectionString, plugin, Clock());
        var token = TestContext.Current.CancellationToken;
        try
        {
            await ExecuteAsync(fixture, refuse);
            await Assert.ThrowsAsync<PostgresException>(() => harness.Notices.ReconcileAsync(token));
            Assert.Equal("notice-1", Assert.Single(plugin.Posted).MessageId);
            Assert.Null(await NoticeAsync(fixture));

            // The next pass records the message that is already there; its removal then works as always.
            await ExecuteAsync(fixture, accept);
            await harness.Notices.ReconcileAsync(token);
            Assert.Single(plugin.Posted);
            Assert.Equal("notice-1", ChannelOutageNoticeRecord.Parse((await NoticeAsync(fixture))!).MessageId);
            await harness.Pauses.ProviderRecoveredAsync(fixture.ProviderId, await LiveAsync(fixture), token);
            await harness.Notices.ReconcileAsync(token);
            Assert.Equal("notice-1", Assert.Single(plugin.Deleted).MessageId);
            Assert.Null(await NoticeAsync(fixture));
        }
        finally
        {
            await ExecuteAsync(fixture, accept);
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.OwnerId);
        }
    }

    [Fact]
    public void CloakNoticeResultsCarryTheirMessageOnlyWhenWellFormed()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadNoticeResult(JsonSerializer.SerializeToElement(new
        {
            type = "notice_result",
            operationId = id,
            succeeded = true,
            retryable = false,
            messageId = "message",
            sentAt = "2026-11-08T14:04:00.000Z"
        }), out var read, out var result));
        Assert.Equal(id, read);
        Assert.Equal(new CloakBridgeProcess.CloakNoticeResult(true, false, null, "message",
            new DateTime(2026, 11, 8, 14, 4, 0, DateTimeKind.Utc)), result);
        Assert.Equal(DateTimeKind.Utc, result.SentAt!.Value.Kind);
        // A delete's result has no message.
        Assert.True(CloakBridgeProcess.TryReadNoticeResult(JsonSerializer.SerializeToElement(new
        { operationId = id, succeeded = true, retryable = false }), out _, out result));
        Assert.Null(result.MessageId);
        Assert.True(CloakBridgeProcess.TryReadNoticeResult(JsonSerializer.SerializeToElement(new
        { operationId = id, succeeded = false, retryable = false, error = "denied" }), out _, out result));
        Assert.Equal((false, false, "denied"), (result.Succeeded, result.Retryable, result.Error));
        foreach (var invalid in new object[]
        {
            new { operationId = id, succeeded = true, retryable = false, messageId = "message" },
            new { operationId = id, succeeded = true, retryable = false, messageId = "", sentAt = "2026-11-08T14:04:00Z" },
            new { operationId = id, succeeded = true, retryable = false, messageId = "message", sentAt = "yesterday" },
            new { operationId = "not-a-guid", succeeded = true, retryable = false },
            new { operationId = id, succeeded = true }
        })
            Assert.False(CloakBridgeProcess.TryReadNoticeResult(JsonSerializer.SerializeToElement(invalid), out _, out _));
    }
}
