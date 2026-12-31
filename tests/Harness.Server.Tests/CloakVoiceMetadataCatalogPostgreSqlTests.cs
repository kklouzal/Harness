using System.Collections;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private static Task WithVoiceMetadataCatalogFixtureAsync(Func<VoiceMetadataCatalogFixture, Task> body) =>
        WithVoiceNameFixtureAsync(async routing =>
        {
            using var create = await routing.Client.PostAsJsonAsync("/api/channel-bindings", routing.Binding("voice-metadata"));
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var binding = (await Json(create)).GetProperty("id").GetGuid();
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await connection.OpenAsync();
            var account = await UseCloakContextAccountAsync(connection, routing.AccountId);
            using var fixture = new VoiceMetadataCatalogFixture(routing.Client, routing.Services, account, binding);
            await body(fixture);
        });

    private sealed class VoiceMetadataCatalogFixture : IDisposable
    {
        private readonly CloakRuntimeHost _host;
        private readonly ChannelVoiceContextStore _contexts;
        private readonly IDictionary _running;
        private readonly SemaphoreSlim _gate;
        private readonly Guid _session = Guid.NewGuid();
        internal ChannelAccountContext Account { get; }
        internal Guid Binding { get; }
        internal HttpClient Client { get; }
        internal ChannelVoiceTarget Target { get; } = new("voice-name-scope", "voice-metadata");
        internal ChannelVoiceContextAuthorization Authority { get; }

        internal VoiceMetadataCatalogFixture(HttpClient client, IServiceProvider services, ChannelAccountContext account, Guid binding)
        {
            Client = client;
            Account = account;
            Binding = binding;
            _host = services.GetRequiredService<CloakRuntimeHost>();
            _contexts = services.GetRequiredService<ChannelVoiceContextStore>();
            Authority = services.GetRequiredService<ChannelVoiceContextAuthorization>();
            _running = Assert.IsAssignableFrom<IDictionary>(typeof(CloakRuntimeHost)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_host));
            _gate = Assert.IsType<SemaphoreSlim>(typeof(CloakRuntimeHost)
                .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_host));
        }

        internal void RegisterRuntime()
        {
            var type = typeof(CloakRuntimeHost).GetNestedType("RunningAccount", BindingFlags.NonPublic)!;
            _running.Add(Account.Id, Activator.CreateInstance(type,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, binder: null,
                args: [Account.Id, 1L, null, Account, false, false], culture: null));
        }

        internal async Task InstallAsync(IReadOnlyList<CloakVoiceTargetConfiguration> targets, bool overflowed = false)
        {
            await _gate.WaitAsync();
            try { Invoke("InstallVoiceMetadataLocked", Account, 1L, new CloakVoiceConfiguration(null, targets, overflowed)); }
            finally { _gate.Release(); }
        }

        // These tests read the session and roster, which every route sees; no speech is captured here.
        internal ChannelVoiceContextSnapshot? Read() => _contexts.Read(Account, Target, new(Guid.Empty, 0));

        internal Task SnapshotAsync(long revision = 1, ChannelAccountContext? account = null, Guid? sessionId = null) =>
            HandleAsync(account ?? Account, revision, JsonSerializer.SerializeToElement(new
            {
                type = "voice_context",
                sessionId = sessionId ?? _session,
                session = new
                {
                    status = "connected",
                    scopeId = Target.ScopeId,
                    conversationId = Target.ConversationId,
                    joinedAt = DateTime.UtcNow,
                    participants = new[] { new { nativeUserId = "allowed-speaker", muted = false, deafened = false,
                        serverMuted = false, serverDeafened = false, reconnecting = false } },
                    mediaReady = true,
                    mediaState = "duplexReady",
                    canListen = true,
                    canSpeak = true
                }
            }));

        internal Task PermissionAsync(bool viewText, bool listen, DateTime? observedAt = null) => HandleAsync(Account, 1,
            JsonSerializer.SerializeToElement(new
            {
                type = "permissions",
                serverId = Target.ScopeId,
                viewText,
                messageSend = true,
                embedLink = true,
                uploadFile = true,
                sendInThread = true,
                reactionAdd = true,
                messageReadHistory = true,
                commands = true,
                voiceConnect = true,
                voiceListen = listen,
                voiceSpeak = true,
                observedAt
            }, new JsonSerializerOptions
            { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));

        internal Task VisibilityAsync(bool available, DateTime observedAt) => HandleAsync(Account, 1, JsonSerializer.SerializeToElement(new
        {
            type = "binding_visibility",
            observations = new[]
            {
                new
                {
                    scopeId = Target.ScopeId,
                    conversationId = Target.ConversationId,
                    threadId = (string?)null,
                    available,
                    reason = available ? null : "view_permission_missing"
                }
            },
            observedAt
        }));

        private Task HandleAsync(ChannelAccountContext account, long revision, JsonElement value) =>
            Assert.IsAssignableFrom<Task>(Invoke("HandleEventAsync", account, revision, value));

        private object? Invoke(string name, params object?[] args)
        {
            try { return typeof(CloakRuntimeHost).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_host, args); }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            { ExceptionDispatchInfo.Capture(exception.InnerException).Throw(); throw; }
        }

        public void Dispose()
        {
            _running.Remove(Account.Id); // Inert observation fixture never owns a native process.
            _contexts.RemoveAccount(Account.Id);
        }
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CloakVoiceMetadataCatalogPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceRosterMetadataUsesItsExactRuntimeCatalogWithoutWaitingForBindingDatabaseReads()
        {
            await WithVoiceMetadataCatalogFixtureAsync(async fixture =>
            {
                fixture.RegisterRuntime();
                await fixture.SnapshotAsync();
                Assert.Null(fixture.Read()); // Native connection alone cannot invent an eligible binding.
                await fixture.InstallAsync([new("voice-name-scope", "voice-metadata")]);

                await using (var blocker = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!))
                {
                    await blocker.OpenAsync();
                    await using var transaction = await blocker.BeginTransactionAsync();
                    await using (var command = new NpgsqlCommand(
                        "LOCK channel_bindings IN ACCESS EXCLUSIVE MODE", blocker, transaction))
                        await command.ExecuteNonQueryAsync();
                    await fixture.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Single(Assert.IsType<ChannelVoiceContextSnapshot>(fixture.Read()).Participants);
                    await using (var disable = new NpgsqlCommand(
                        "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", blocker, transaction))
                    {
                        disable.Parameters.AddWithValue("id", fixture.Binding);
                        Assert.Equal(1, await disable.ExecuteNonQueryAsync());
                    }
                    await transaction.CommitAsync();
                }
                using var denied = await fixture.Client.GetAsync($"/api/channel-bindings/{fixture.Binding}/voice/context");
                Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
                Assert.False((await fixture.Authority.ReadAsync(fixture.Account, fixture.Target, "allowed-speaker", default)).CanCollect);

                await fixture.InstallAsync([]);
                Assert.Null(fixture.Read());
                await fixture.SnapshotAsync();
                Assert.Null(fixture.Read());
                await fixture.InstallAsync([new("voice-name-scope", "voice-metadata")], overflowed: true);
                await fixture.SnapshotAsync();
                Assert.Null(fixture.Read());
            });
        }

        [PostgreSqlFact]
        public async Task VoiceMetadataCatalogRetainsKnownNativeDenialsAndRejectsStaleRuntimeOwners()
        {
            await WithVoiceMetadataCatalogFixtureAsync(async fixture =>
            {
                await fixture.InstallAsync([new("voice-name-scope", "voice-metadata")]);
                // Permission loss can precede native process registration/readiness.
                await fixture.PermissionAsync(viewText: false, listen: true);
                fixture.RegisterRuntime();
                await fixture.SnapshotAsync();
                Assert.Null(fixture.Read());
                await fixture.InstallAsync([new("voice-name-scope", "voice-metadata")]);
                await fixture.SnapshotAsync();
                Assert.Null(fixture.Read());

                await fixture.PermissionAsync(viewText: true, listen: true);
                await fixture.SnapshotAsync();
                var current = Assert.IsType<ChannelVoiceContextSnapshot>(fixture.Read());
                await fixture.SnapshotAsync(revision: 0, sessionId: Guid.NewGuid());
                Assert.Equal(current.SessionId, fixture.Read()!.SessionId);
                await fixture.SnapshotAsync(account: fixture.Account with { }, sessionId: Guid.NewGuid());
                Assert.Equal(current.SessionId, fixture.Read()!.SessionId);

                await fixture.PermissionAsync(viewText: true, listen: false);
                Assert.Null(fixture.Read());
                await fixture.SnapshotAsync();
                Assert.Null(fixture.Read());
                await fixture.PermissionAsync(viewText: true, listen: true);
                await fixture.SnapshotAsync();
                Assert.NotNull(fixture.Read());

                // The next control refresh can lag a rebind. API/STT authority still
                // reads the current binding instead of exposing cached metadata.
                await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await connection.OpenAsync();
                await using (var rebind = new NpgsqlCommand(
                    "UPDATE channel_bindings SET native_conversation_id='rebound-room' WHERE id=@id", connection))
                {
                    rebind.Parameters.AddWithValue("id", fixture.Binding);
                    Assert.Equal(1, await rebind.ExecuteNonQueryAsync());
                }
                using var uncertified = await fixture.Client.GetAsync($"/api/channel-bindings/{fixture.Binding}/voice/context");
                Assert.Equal(HttpStatusCode.Conflict, uncertified.StatusCode);
                var old = await fixture.Authority.ReadAsync(fixture.Account, fixture.Target, "allowed-speaker", default);
                Assert.False(old.CanCollect);
                Assert.False(old.CanTrigger);

                await ObserveContextBindingAvailabilityAsync(connection, fixture.Account, "rebound-room", true);
                using var response = await fixture.Client.GetAsync($"/api/channel-bindings/{fixture.Binding}/voice/context");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(JsonValueKind.Null, (await Json(response)).GetProperty("context").ValueKind);
                old = await fixture.Authority.ReadAsync(fixture.Account, fixture.Target, "allowed-speaker", default);
                Assert.False(old.CanCollect);
                Assert.False(old.CanTrigger);
                await fixture.InstallAsync([new("voice-name-scope", "rebound-room")]);
                Assert.Null(fixture.Read());
                await fixture.SnapshotAsync();
                Assert.Null(fixture.Read());
            });
        }

        // The bridge repeats every server's permissions about once a second. Written each time, that rewrote the permission, every
        // text binding of the server and the runtime's warning.
        [PostgreSqlFact]
        public async Task RepeatedPermissionsAreWrittenOnceAndStillOutrankAnOlderDenial()
        {
            await WithVoiceMetadataCatalogFixtureAsync(async fixture =>
            {
                fixture.RegisterRuntime();
                await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await connection.OpenAsync();
                await using (var text = new NpgsqlCommand("UPDATE channel_bindings SET channel_mode='text', voice_coalescing=FALSE WHERE id=@id", connection))
                {
                    text.Parameters.AddWithValue("id", fixture.Binding);
                    Assert.Equal(1, await text.ExecuteNonQueryAsync());
                }
                // Whole microseconds, as PostgreSQL keeps them.
                var start = new DateTime(DateTime.UtcNow.Ticks / 10_000_000 * 10_000_000, DateTimeKind.Utc);
                await fixture.PermissionAsync(viewText: true, listen: false, observedAt: start);
                var written = await RowsAsync();
                Assert.Equal((true, start), await FactAsync());

                for (var second = 1; second <= 5; second++)
                    await fixture.PermissionAsync(viewText: true, listen: false, observedAt: start.AddSeconds(second));
                Assert.Equal(written, await RowsAsync());

                // A denial from before the last repeat arrives late: the repeat wins, although it was not written when it came.
                await fixture.VisibilityAsync(available: false, observedAt: start.AddSeconds(4));
                Assert.Equal((true, start.AddSeconds(5)), await FactAsync());

                // A newer denial counts, and the next line that grants it again is a change.
                await fixture.VisibilityAsync(available: false, observedAt: start.AddSeconds(6));
                Assert.Equal((false, start.AddSeconds(6)), await FactAsync());
                await fixture.PermissionAsync(viewText: true, listen: false, observedAt: start.AddSeconds(7));
                Assert.Equal((true, start.AddSeconds(7)), await FactAsync());
                await fixture.PermissionAsync(viewText: false, listen: false, observedAt: start.AddSeconds(8));
                Assert.Equal((false, start.AddSeconds(8)), await FactAsync());
                // An older line changes nothing.
                await fixture.PermissionAsync(viewText: true, listen: false, observedAt: start.AddSeconds(7));
                Assert.Equal((false, start.AddSeconds(8)), await FactAsync());

                async Task<string> RowsAsync()
                {
                    await using var command = new NpgsqlCommand("""
                        SELECT (SELECT xmin::text FROM channel_native_scope_permissions WHERE account_id=@account)
                            || ',' || (SELECT xmin::text FROM channel_bindings WHERE id=@binding)
                            || ',' || COALESCE((SELECT xmin::text FROM channel_account_runtime WHERE account_id=@account), 'none')
                        """, connection);
                    command.Parameters.AddWithValue("account", fixture.Account.Id);
                    command.Parameters.AddWithValue("binding", fixture.Binding);
                    return (string)(await command.ExecuteScalarAsync())!;
                }

                async Task<(bool ViewText, DateTime ObservedAt)> FactAsync()
                {
                    await using var command = new NpgsqlCommand("SELECT view_text, observed_at FROM channel_native_scope_permissions WHERE account_id=@account", connection);
                    command.Parameters.AddWithValue("account", fixture.Account.Id);
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    return (reader.GetBoolean(0), reader.GetDateTime(1));
                }
            });
        }

        [PostgreSqlFact]
        public async Task TimestampedNativeVoiceDenialRequiresAStrictlyNewerGrantBeforeRosterRevival()
        {
            await WithVoiceMetadataCatalogFixtureAsync(async fixture =>
            {
                await fixture.InstallAsync([new("voice-name-scope", "voice-metadata")]);
                fixture.RegisterRuntime();
                var deniedAt = DateTime.UtcNow;
                foreach (var denyListening in new[] { true, false })
                {
                    await fixture.PermissionAsync(viewText: denyListening, listen: !denyListening, observedAt: deniedAt);
                    await fixture.SnapshotAsync();
                    Assert.Null(fixture.Read());
                    foreach (var grantAt in new DateTime?[] { deniedAt.AddSeconds(-1), deniedAt, null })
                    {
                        await fixture.PermissionAsync(viewText: true, listen: true, observedAt: grantAt);
                        await fixture.SnapshotAsync();
                        Assert.Null(fixture.Read());
                    }
                    await fixture.PermissionAsync(viewText: true, listen: true, observedAt: deniedAt.AddSeconds(1));
                    await fixture.SnapshotAsync();
                    Assert.NotNull(fixture.Read());
                    deniedAt = deniedAt.AddSeconds(2);
                }
            });
        }
    }
}
