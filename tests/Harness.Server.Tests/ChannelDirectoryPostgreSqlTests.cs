using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private static async Task WithDirectoryEndpointFixtureAsync(Func<DirectoryEndpointFixture, Task> body)
    {
        var fixture = await DirectoryEndpointFixture.CreateAsync();
        Exception? primary = null;
        try { await body(fixture); }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try { await fixture.DisposeAsync(); }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Directory API test and owned fixture cleanup failed.", primary, cleanup); }
        }
    }

    private sealed class DirectoryEndpointFixture : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly DatabaseApplicationFactory _factory;
        private HttpClient? _client;
        internal Guid OwnerId { get; }
        internal Guid AccountId { get; private set; }
        internal ControlledDirectoryPlugin Plugin { get; }
        internal HttpClient Client => _client ?? throw new InvalidOperationException("Directory client has not started.");
        internal IServiceProvider Services => _factory.Services;

        private DirectoryEndpointFixture(string connectionString, CurrentUser owner, ControlledDirectoryPlugin plugin)
        {
            _connectionString = connectionString;
            OwnerId = owner.Id;
            Plugin = plugin;
            _factory = Factory(connectionString, owner, plugin);
        }

        internal static DatabaseApplicationFactory Factory(string connectionString, CurrentUser owner, ControlledDirectoryPlugin plugin) =>
            new(connectionString, owner, configureServices: services =>
            {
                services.AddSingleton<IChannelPlugin>(plugin.Inner);
                services.AddSingleton<IChannelPlugin>(plugin);
            });

        internal static async Task<DirectoryEndpointFixture> CreateAsync()
        {
            var connection = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connection, $"directory-owner-{Guid.NewGuid():N}", "Directory API fixture"));
            var fixture = new DirectoryEndpointFixture(connection, owner, new());
            try
            {
                fixture._client = fixture._factory.CreateClient();
                using var create = await fixture.Client.PostAsJsonAsync("/api/channel-accounts", new
                {
                    name = "Directory fixture",
                    type = ControlledDirectoryPlugin.Type,
                    configuration = new { endpoint = "https://channels.example/api/" }
                });
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                fixture.AccountId = (await Json(create)).GetProperty("id").GetGuid();
                await fixture.UpdateAccountAsync("enabled=TRUE,authentication_state='authenticated'");
                return fixture;
            }
            catch (Exception failure)
            {
                try { await fixture.DisposeAsync(); }
                catch (Exception cleanup) { throw new AggregateException("Directory fixture setup and cleanup failed.", failure, cleanup); }
                throw;
            }
        }

        internal string Path(bool members, Guid? account = null, string scope = "scope-one", string query = "Ac") =>
            $"/api/channel-accounts/{account ?? AccountId}/directory" + (members ? "/users" : "")
            + $"?scopeId={Uri.EscapeDataString(scope)}" + (members ? $"&query={Uri.EscapeDataString(query)}" : "");

        internal async Task UpdateAccountAsync(string assignment)
        {
            // The assignment is selected solely from fixed test-owned literals.
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"UPDATE channel_accounts SET {assignment} WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", AccountId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        // A group binding of the fixture owner (or another) in scope-one, written directly: these tests need its row, not a save.
        internal async Task<Guid> InsertBindingAsync(string channel, string? scope = "scope-one", Guid? owner = null, Guid? account = null)
        {
            var (agent, conversation, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(_connectionString, """
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Namer','Namer');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Named');
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                        native_scope_id,native_conversation_id)
                    VALUES(@binding,@owner,@account,@agent,@conversation,'Harness name',
                        CASE WHEN @scope::text IS NULL THEN 'direct' ELSE 'group' END,@scope,@channel);
                """, ("agent", agent), ("conversation", conversation), ("binding", binding), ("owner", owner ?? OwnerId),
                ("account", account ?? AccountId), ("scope", (object?)scope ?? DBNull.Value), ("channel", channel));
            return binding;
        }

        internal Task ExecuteAsync(string sql, Guid binding) =>
            SchemaVersionFivePostgreSqlTests.ExecuteAsync(_connectionString, sql, ("binding", binding));

        internal async Task<(string? Name, bool Observed)> StoredNameAsync(Guid binding)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT native_conversation_name, native_conversation_name_observed_at IS NOT NULL FROM channel_bindings WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", binding);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetBoolean(1));
        }

        internal async Task DeleteAccountAsync()
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE channel_accounts SET retired_at=clock_timestamp(), enabled=FALSE WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", AccountId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async ValueTask DisposeAsync()
        {
            Plugin.Release.TrySetResult();
            var failures = new List<Exception>();
            try { _client?.Dispose(); }
            catch (Exception cleanup) { failures.Add(cleanup); }
            var retired = false;
            try { await _factory.DisposeAsync(); retired = true; }
            catch (Exception cleanup) { failures.Add(cleanup); }
            if (retired)
                try { await PostgresTestSupport.DeleteUsers(_connectionString, OwnerId); }
                catch (Exception cleanup) { failures.Add(cleanup); }
            else failures.Add(new InvalidOperationException($"Directory host remains unsettled; retained owner {OwnerId}."));
            if (failures.Count > 0) throw new AggregateException("Directory API fixture cleanup failed.", failures);
        }
    }

    private sealed record DirectoryEndpointCall(ChannelAccountContext Account, string ScopeId, string? Query,
        string? ChannelId, bool Members);

    private sealed class DirectoryWithoutAuthenticationPlugin : IChannelPlugin, IChannelDirectoryDiscoveryCapability
    {
        internal const string Type = "directory-without-authentication";
        internal int Calls;
        public ChannelPluginDescriptor Descriptor { get; } = new(Type, "Directory without authentication", ChannelCapabilities.None, []);
        public Task<ChannelDirectorySnapshot> ReadDirectoryAsync(ChannelAccountContext account, string scopeId, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ChannelDirectorySnapshot(scopeId, ControlledDirectoryPlugin.ObservedAt, []));
        }
        public Task<ChannelDirectoryUsers> SearchDirectoryUsersAsync(ChannelAccountContext account, string scopeId,
            string query, string? channelId, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ChannelDirectoryUsers(scopeId, query, ControlledDirectoryPlugin.ObservedAt, "fixture-prefix", []));
        }
    }

    private sealed class ControlledDirectoryPlugin : IChannelPlugin, IChannelAuthenticationCapability,
        IChannelInboundTextCapability, IChannelInboundGroupMessagesCapability, IChannelInboundThreadsCapability,
        IChannelVoiceControlCapability, IChannelDirectoryDiscoveryCapability
    {
        internal const string Type = "test-directory-channel";
        internal static readonly DateTime ObservedAt = new(2026, 10, 25, 0, 0, 0, DateTimeKind.Utc);
        internal TestChannelPlugin Inner { get; } = new();
        internal ConcurrentQueue<DirectoryEndpointCall> Calls { get; } = new();
        internal bool Held { get; set; }
        internal Exception? Failure { get; set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChannelPluginDescriptor Descriptor => Inner.Descriptor with { Type = Type };

        public async Task<ChannelDirectorySnapshot> ReadDirectoryAsync(ChannelAccountContext account, string scopeId, CancellationToken token)
        {
            await BeginAsync(new(account, scopeId, null, null, false), token);
            return new(scopeId, ObservedAt, [new("voice-room", "Known fixture channel", "voice", 1, "group-id", true, null)]);
        }

        public async Task<ChannelDirectoryUsers> SearchDirectoryUsersAsync(ChannelAccountContext account,
            string scopeId, string query, string? channelId, CancellationToken token)
        {
            await BeginAsync(new(account, scopeId, query, channelId, true), token);
            return new(scopeId, query, ObservedAt, "fixture-prefix",
                [new("actual-user", "actual", "Actual fixture user", null, false, null)]);
        }

        private async Task BeginAsync(DirectoryEndpointCall call, CancellationToken token)
        {
            Calls.Enqueue(call);
            Started.TrySetResult();
            if (Held) await Release.Task.WaitAsync(token);
            if (Failure is { } failure) throw failure;
        }

        public Task<ChannelAuthenticationStatus> GetAuthenticationStatusAsync(ChannelAccountContext account, CancellationToken token) =>
            Inner.GetAuthenticationStatusAsync(account, token);
        public Task<ChannelAuthenticationStatus> ConfigureAuthenticationAsync(ChannelAccountContext account,
            IReadOnlyDictionary<string, string> credentials, CancellationToken token) => Inner.ConfigureAuthenticationAsync(account, credentials, token);
        public Task ClearAuthenticationAsync(ChannelAccountContext account, CancellationToken token) => Inner.ClearAuthenticationAsync(account, token);
        public Task<ChannelVoiceSession> ReadVoiceSessionAsync(ChannelAccountContext account, CancellationToken token) => Inner.ReadVoiceSessionAsync(account, token);
        public Task<ChannelVoiceSession> JoinVoiceAsync(ChannelAccountContext account, ChannelVoiceTarget target, CancellationToken token) => Inner.JoinVoiceAsync(account, target, token);
        public Task<ChannelVoiceLeave> LeaveVoiceAsync(ChannelAccountContext account, ChannelVoiceTarget room, CancellationToken token) => Inner.LeaveVoiceAsync(account, room, token);
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelDirectoryPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task DirectoryCapabilityWithoutAuthenticationWorksAfterCanonicalAccountEnable()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"directory-no-auth-{Guid.NewGuid():N}", "Directory without authentication"));
            var plugin = new DirectoryWithoutAuthenticationPlugin();
            Exception? primary = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner,
                    configureServices: services => services.AddSingleton<IChannelPlugin>(plugin));
                using var client = factory.CreateClient();
                using var create = await client.PostAsJsonAsync("/api/channel-accounts", new
                { name = "Metadata only", type = DirectoryWithoutAuthenticationPlugin.Type, configuration = new { } });
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var account = await Json(create);
                var id = account.GetProperty("id").GetGuid();
                Assert.Equal("notRequired", account.GetProperty("authenticationState").GetString());
                using var enable = await client.PutAsJsonAsync($"/api/channel-accounts/{id}", new
                { name = "Metadata only", configuration = new { }, enabled = true, expectedRevision = account.GetProperty("revision").GetInt64() });
                Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
                foreach (var suffix in new[] { "?scopeId=scope-one", "/users?scopeId=scope-one&query=Ac" })
                {
                    using var response = await client.GetAsync($"/api/channel-accounts/{id}/directory{suffix}");
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore);
                }
                Assert.Equal(2, plugin.Calls);
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                try { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
                catch (Exception cleanup) when (primary is not null)
                { throw new AggregateException("Directory no-auth capability test and cleanup failed.", primary, cleanup); }
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DirectoryRoutesReturnOwnedNoStoreMetadataAndPropagateNormalizedInputs(bool members)
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                var scope = Uri.EscapeDataString(" \ufeff scope-one \ufeff ");
                var suffix = members ? $"/users?scopeId={scope}&query=%20%EF%BB%BFAc%EF%BB%BF%20&channelId=%20room-one%20"
                    : $"?scopeId={scope}";
                using var response = await fixture.Client.GetAsync($"/api/channel-accounts/{fixture.AccountId}/directory{suffix}");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var json = await Json(response);
                Assert.Equal("scope-one", json.GetProperty("scopeId").GetString());
                Assert.Equal(ControlledDirectoryPlugin.ObservedAt, json.GetProperty("observedAt").GetDateTime());
                var call = Assert.Single(fixture.Plugin.Calls);
                Assert.Equal(fixture.AccountId, call.Account.Id);
                Assert.NotEqual(fixture.OwnerId, call.Account.StateNamespace); // A connection's state names no owner.
                Assert.Equal("scope-one", call.ScopeId);
                Assert.Equal(members, call.Members);
                if (members)
                {
                    Assert.Equal("Ac", call.Query);
                    Assert.Equal("room-one", call.ChannelId);
                    var user = Assert.Single(json.GetProperty("users").EnumerateArray());
                    Assert.Equal("actual-user", user.GetProperty("nativeUserId").GetString());
                    Assert.Equal("Actual fixture user", user.GetProperty("displayName").GetString());
                    Assert.Equal(JsonValueKind.Null, user.GetProperty("nickname").ValueKind);
                    Assert.False(user.GetProperty("isBot").GetBoolean());
                    Assert.Equal("fixture-prefix", json.GetProperty("matchPolicy").GetString());
                    using var noChannel = await fixture.Client.GetAsync(fixture.Path(true, query: "Act"));
                    Assert.Equal(HttpStatusCode.OK, noChannel.StatusCode);
                    Assert.Null(fixture.Plugin.Calls.Last().ChannelId);
                    Assert.Equal("Act", fixture.Plugin.Calls.Last().Query);
                }
                else
                {
                    Assert.Null(call.Query);
                    Assert.Null(call.ChannelId);
                    var channel = Assert.Single(json.GetProperty("channels").EnumerateArray());
                    Assert.Equal("voice-room", channel.GetProperty("nativeConversationId").GetString());
                    Assert.Equal("Known fixture channel", channel.GetProperty("name").GetString());
                    Assert.Equal("voice", channel.GetProperty("kind").GetString());
                    Assert.True(channel.GetProperty("canBind").GetBoolean());
                }
                using var preserved = await fixture.Client.GetAsync(fixture.Path(members, scope: "\u0085scope-one"));
                Assert.Equal(HttpStatusCode.OK, preserved.StatusCode);
                Assert.Equal("\u0085scope-one", fixture.Plugin.Calls.Last().ScopeId);
            });
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DirectoryRoutesRequireOwnedReadyAccountAndOptionalCapabilityBeforeDiscovery(bool members)
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                using var missing = await fixture.Client.GetAsync(fixture.Path(members, account: Guid.NewGuid()));
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                await fixture.UpdateAccountAsync("enabled=FALSE");
                using var disabled = await fixture.Client.GetAsync(fixture.Path(members));
                Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
                await fixture.UpdateAccountAsync("enabled=FALSE,authentication_state='unconfigured'");
                using var unready = await fixture.Client.GetAsync(fixture.Path(members));
                Assert.Equal(HttpStatusCode.Conflict, unready.StatusCode);
                await fixture.UpdateAccountAsync("enabled=TRUE,authentication_state='authenticated',type='test-managed-channel'");
                using var unsupported = await fixture.Client.GetAsync(fixture.Path(members));
                Assert.Equal(HttpStatusCode.Conflict, unsupported.StatusCode);
                Assert.Empty(fixture.Plugin.Calls);
                await fixture.UpdateAccountAsync("type='test-directory-channel'");

                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                    connectionString, $"directory-other-{Guid.NewGuid():N}", "Other directory owner"));
                Exception? primary = null;
                try
                {
                    await using var factory = DirectoryEndpointFixture.Factory(connectionString, other, fixture.Plugin);
                    using var client = factory.CreateClient();
                    // Directory discovery is connection management, for any Administrator (spec 10.1).
                    using var shared = await client.GetAsync(fixture.Path(members));
                    Assert.Equal(HttpStatusCode.OK, shared.StatusCode);
                    Assert.True(shared.Headers.CacheControl?.NoStore);
                    Assert.Single(fixture.Plugin.Calls);
                    fixture.Plugin.Calls.Clear();
                }
                catch (Exception failure) { primary = failure; throw; }
                finally
                {
                    try { await PostgresTestSupport.DeleteUsers(connectionString, other.Id); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Directory owner isolation test and cleanup failed.", primary, cleanup); }
                }
            });
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DirectoryRoutesRejectMalformedInputBeforeInvokingDiscovery(bool members)
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                var invalid = new List<string>
                {
                    fixture.Path(members, scope: ""), fixture.Path(members, scope: " \ufeff "),
                    fixture.Path(members, scope: new string('s', 501)), fixture.Path(members, scope: "bad\0scope")
                };
                if (members)
                {
                    invalid.Add(fixture.Path(true, query: ""));
                    invalid.Add(fixture.Path(true, query: new string('q', 257)));
                    invalid.Add(fixture.Path(true) + "&channelId=" + Uri.EscapeDataString(" \ufeff "));
                    invalid.Add(fixture.Path(true) + "&channelId=" + new string('c', 501));
                }
                foreach (var path in invalid)
                {
                    using var response = await fixture.Client.GetAsync(path);
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                }
                Assert.Empty(fixture.Plugin.Calls);
            });
        }

        [PostgreSqlTheory]
        [InlineData(false, "validation")]
        [InlineData(true, "validation")]
        [InlineData(false, "authentication")]
        [InlineData(true, "authentication")]
        [InlineData(false, "protocol")]
        [InlineData(true, "protocol")]
        [InlineData(false, "deadline")]
        [InlineData(true, "deadline")]
        public async Task DirectoryRoutesMapControlledDiscoveryFailuresWithoutMetadata(bool members, string kind)
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                fixture.Plugin.Failure = kind switch
                {
                    "validation" => new ChannelManagementValidationException("fixture validation rejection"),
                    "authentication" => new ChannelAuthenticationUnavailableException("hidden native transport marker"),
                    "protocol" => new ChannelProtocolException("hidden native transport marker"),
                    _ => new OperationCanceledException("hidden native transport marker")
                };
                using var response = await fixture.Client.GetAsync(fixture.Path(members));
                Assert.Equal(kind == "validation" ? HttpStatusCode.BadRequest : HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var json = await Json(response);
                Assert.False(json.TryGetProperty("channels", out _));
                Assert.False(json.TryGetProperty("users", out _));
                Assert.DoesNotContain("hidden native transport marker", json.GetRawText(), StringComparison.Ordinal);
                Assert.Single(fixture.Plugin.Calls);
            });
        }

        [PostgreSqlFact]
        public async Task BindingChannelNameIsReadOncePerHourAndSaysWhyWhenItIsNotCurrent()
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                var binding = await fixture.InsertBindingAsync("voice-room");
                var direct = await fixture.InsertBindingAsync("direct-room", scope: null);
                async Task<(string State, string? Name)> ReadAsync(Guid id, HttpClient? client = null)
                {
                    using var response = await (client ?? fixture.Client).GetAsync($"/api/channel-bindings/{id}/channel-name");
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore);
                    var json = await Json(response);
                    var name = json.GetProperty("name");
                    Assert.Equal(name.ValueKind == JsonValueKind.Null, json.GetProperty("observedAt").ValueKind == JsonValueKind.Null);
                    return (json.GetProperty("state").GetString()!, name.ValueKind == JsonValueKind.Null ? null : name.GetString());
                }

                // Unknown: one directory read names it; within the hour it is answered from the binding alone.
                Assert.Equal(("current", "Known fixture channel"), await ReadAsync(binding));
                Assert.Equal(("current", "Known fixture channel"), await ReadAsync(binding));
                Assert.Equal("scope-one", Assert.Single(fixture.Plugin.Calls).ScopeId);
                // A direct-message binding has no server channel to name, and asks nothing.
                Assert.Equal(("none", (string?)null), await ReadAsync(direct));

                // Older than an hour while the account cannot be asked: the last known name, said to be offline.
                const string Age = "UPDATE channel_bindings SET native_conversation_name_observed_at=clock_timestamp()-interval '2 hours' WHERE id=@binding";
                await fixture.ExecuteAsync(Age, binding);
                await fixture.UpdateAccountAsync("enabled=FALSE");
                Assert.Equal(("offline", "Known fixture channel"), await ReadAsync(binding));
                Assert.Single(fixture.Plugin.Calls);
                await fixture.UpdateAccountAsync("enabled=TRUE");
                // Within a minute of a read that gave no current name, an opening gives that answer without asking again,
                // so repeated opens cannot keep reading the directory; after it, the next opening reads once more.
                Assert.Equal(("offline", "Known fixture channel"), await ReadAsync(binding));
                Assert.Single(fixture.Plugin.Calls);
                const string AgeMiss = "UPDATE channel_bindings SET native_conversation_name_missed_at=clock_timestamp()-interval '61 seconds' WHERE id=@binding";
                await fixture.ExecuteAsync(AgeMiss, binding);
                fixture.Plugin.Failure = new ChannelAuthenticationUnavailableException("bridge down");
                Assert.Equal(("offline", "Known fixture channel"), await ReadAsync(binding));
                Assert.Equal(2, fixture.Plugin.Calls.Count);
                for (var open = 0; open < 3; open++)
                    Assert.Equal(("offline", "Known fixture channel"), await ReadAsync(binding));
                Assert.Equal(2, fixture.Plugin.Calls.Count);
                // A refusal from the channel (no directory visibility) is not "offline": the channel is not listed.
                await fixture.ExecuteAsync(AgeMiss, binding);
                fixture.Plugin.Failure = new ChannelManagementValidationException("not visible");
                Assert.Equal(("unlisted", "Known fixture channel"), await ReadAsync(binding));
                Assert.Equal(("unlisted", "Known fixture channel"), await ReadAsync(binding));
                Assert.Equal(3, fixture.Plugin.Calls.Count);
                Assert.Equal((Name: "Known fixture channel", Observed: true), await fixture.StoredNameAsync(binding));
                fixture.Plugin.Failure = null;
                await fixture.ExecuteAsync(AgeMiss, binding);
                Assert.Equal(("current", "Known fixture channel"), await ReadAsync(binding));
                Assert.Equal(4, fixture.Plugin.Calls.Count);

                // A channel the directory does not list keeps no name it never had; nothing is invented.
                await fixture.ExecuteAsync("UPDATE channel_bindings SET native_conversation_id='gone-room', native_conversation_name=NULL, "
                    + "native_conversation_name_observed_at=NULL WHERE id=@binding", binding);
                Assert.Equal(("unlisted", (string?)null), await ReadAsync(binding));
                Assert.Equal(("unlisted", (string?)null), await ReadAsync(binding));
                Assert.Equal(5, fixture.Plugin.Calls.Count);

                // The binding form's directory read names the caller's bindings in that server, without an open.
                await fixture.ExecuteAsync("UPDATE channel_bindings SET native_conversation_id='voice-room' WHERE id=@binding", binding);
                using (var directory = await fixture.Client.GetAsync(fixture.Path(false)))
                    Assert.Equal(HttpStatusCode.OK, directory.StatusCode);
                Assert.Equal((Name: "Known fixture channel", Observed: true), await fixture.StoredNameAsync(binding));
                // ...in that server only.
                await fixture.ExecuteAsync("UPDATE channel_bindings SET native_conversation_name=NULL, native_conversation_name_observed_at=NULL WHERE id=@binding", binding);
                using (var elsewhere = await fixture.Client.GetAsync(fixture.Path(false, scope: "scope-two")))
                    Assert.Equal(HttpStatusCode.OK, elsewhere.StatusCode);
                Assert.Equal((Name: null, Observed: false), await fixture.StoredNameAsync(binding));

                // Another Administrator reads the same directory: this owner's binding is not theirs to name or read.
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                    connectionString, $"names-other-{Guid.NewGuid():N}", "Other names owner"));
                Exception? primary = null;
                try
                {
                    await using var factory = DirectoryEndpointFixture.Factory(connectionString, other, fixture.Plugin);
                    using var client = factory.CreateClient();
                    using (var shared = await client.GetAsync(fixture.Path(false)))
                        Assert.Equal(HttpStatusCode.OK, shared.StatusCode);
                    Assert.Equal((Name: null, Observed: false), await fixture.StoredNameAsync(binding));
                    using var foreign = await client.GetAsync($"/api/channel-bindings/{binding}/channel-name");
                    Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
                }
                catch (Exception failure) { primary = failure; throw; }
                finally
                {
                    try { await PostgresTestSupport.DeleteUsers(connectionString, other.Id); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Channel name owner isolation test and cleanup failed.", primary, cleanup); }
                }
            });
        }

        // After a connection becomes ready, the names opening would read are filled in with one directory read per
        // server, for every owner's bindings on that account and no other's; a fresh name, a binding within its miss
        // hold, and a direct binding cause no read. A second backfill finds nothing due.
        [PostgreSqlFact]
        public async Task AReadyConnectionFillsInItsAccountsMissingAndStaleNamesOncePerServer()
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                    connectionString, $"backfill-other-{Guid.NewGuid():N}", "Other backfill owner"));
                Exception? primary = null;
                try
                {
                    using var create = await fixture.Client.PostAsJsonAsync("/api/channel-accounts", new
                    {
                        name = "Other connection",
                        type = ControlledDirectoryPlugin.Type,
                        configuration = new { endpoint = "https://channels.example/other/" }
                    });
                    Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                    var otherAccount = (await Json(create)).GetProperty("id").GetGuid();
                    await SchemaVersionFivePostgreSqlTests.ExecuteAsync(connectionString,
                        "UPDATE channel_accounts SET enabled=TRUE, authentication_state='authenticated' WHERE id=@id", ("id", otherAccount));

                    var missing = await fixture.InsertBindingAsync("voice-room");
                    // One server with two owners' bindings: one read serves both, each owner's written under their own scope.
                    var unlisted = await fixture.InsertBindingAsync("gone-room", scope: "scope-two");
                    var othersMissing = await fixture.InsertBindingAsync("voice-room", scope: "scope-two", owner: other.Id);
                    var stale = await fixture.InsertBindingAsync("voice-room", scope: "scope-five");
                    var fresh = await fixture.InsertBindingAsync("voice-room", scope: "scope-three");
                    var held = await fixture.InsertBindingAsync("voice-room", scope: "scope-four");
                    var direct = await fixture.InsertBindingAsync("direct-room", scope: null);
                    var otherConnection = await fixture.InsertBindingAsync("voice-room", account: otherAccount);
                    await fixture.ExecuteAsync("UPDATE channel_bindings SET native_conversation_name='Old name', "
                        + "native_conversation_name_observed_at=clock_timestamp()-interval '2 hours' WHERE id=@binding", stale);
                    await fixture.ExecuteAsync("UPDATE channel_bindings SET native_conversation_name='Fresh name', "
                        + "native_conversation_name_observed_at=clock_timestamp()-interval '10 minutes' WHERE id=@binding", fresh);
                    await fixture.ExecuteAsync("UPDATE channel_bindings SET native_conversation_name_miss='offline', "
                        + "native_conversation_name_missed_at=clock_timestamp() WHERE id=@binding", held);
                    var freshObservedAt = await ObservedAtAsync(connectionString, fresh);

                    Assert.Equal(new ChannelBindingNames.BackfillOutcome(Filled: 3, Unchanged: 1, Failed: 0), await BackfillAsync(fixture));
                    Assert.Equal(["scope-five", "scope-one", "scope-two"], fixture.Plugin.Calls.Select(call => call.ScopeId).Order(StringComparer.Ordinal));
                    Assert.All(fixture.Plugin.Calls, call => Assert.Equal(fixture.AccountId, call.Account.Id));
                    foreach (var named in new[] { missing, othersMissing, stale })
                        Assert.Equal((Name: "Known fixture channel", Observed: true), await fixture.StoredNameAsync(named));
                    Assert.Equal((Name: "Fresh name", Observed: true), await fixture.StoredNameAsync(fresh));
                    Assert.Equal(freshObservedAt, await ObservedAtAsync(connectionString, fresh));
                    foreach (var untouched in new[] { held, direct, otherConnection, unlisted })
                        Assert.Equal((Name: null, Observed: false), await fixture.StoredNameAsync(untouched));
                    // The channel the directory did not list is held as an opening's miss is.
                    Assert.Equal("unlisted", await MissAsync(connectionString, unlisted));
                    Assert.Null(await MissAsync(connectionString, missing));
                    Assert.Null(await MissAsync(connectionString, otherConnection));

                    // Nothing is due any more: no read, nothing to log.
                    Assert.Equal(new ChannelBindingNames.BackfillOutcome(0, 0, 0), await BackfillAsync(fixture));
                    Assert.Equal(3, fixture.Plugin.Calls.Count);
                }
                catch (Exception failure) { primary = failure; throw; }
                finally
                {
                    try { await PostgresTestSupport.DeleteUsers(connectionString, other.Id); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Channel name backfill test and cleanup failed.", primary, cleanup); }
                }
            });
        }

        // A read that fails changes no name. The account being unreachable ends the backfill after one read and holds
        // every due binding as offline; a refusal is per server, so each server is read once and held as unlisted.
        [PostgreSqlFact]
        public async Task AFailedBackfillChangesNoNameAndHoldsTheBindingsAsAnOpeningWould()
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                var missing = await fixture.InsertBindingAsync("voice-room");
                var stale = await fixture.InsertBindingAsync("voice-room", scope: "scope-two");
                await fixture.ExecuteAsync("UPDATE channel_bindings SET native_conversation_name='Old name', "
                    + "native_conversation_name_observed_at=clock_timestamp()-interval '2 hours' WHERE id=@binding", stale);
                var staleObservedAt = await ObservedAtAsync(connectionString, stale);

                fixture.Plugin.Failure = new ChannelAuthenticationUnavailableException("bridge down");
                Assert.Equal(new ChannelBindingNames.BackfillOutcome(0, 0, 2), await BackfillAsync(fixture));
                Assert.Single(fixture.Plugin.Calls);
                Assert.Equal((Name: null, Observed: false), await fixture.StoredNameAsync(missing));
                Assert.Equal((Name: "Old name", Observed: true), await fixture.StoredNameAsync(stale));
                Assert.Equal(staleObservedAt, await ObservedAtAsync(connectionString, stale));
                Assert.Equal("offline", await MissAsync(connectionString, missing));
                Assert.Equal("offline", await MissAsync(connectionString, stale));
                // Within the hold nothing is due.
                Assert.Equal(new ChannelBindingNames.BackfillOutcome(0, 0, 0), await BackfillAsync(fixture));
                Assert.Single(fixture.Plugin.Calls);

                const string AgeMiss = "UPDATE channel_bindings SET native_conversation_name_missed_at=clock_timestamp()-interval '61 seconds' WHERE id=@binding";
                await fixture.ExecuteAsync(AgeMiss, missing);
                await fixture.ExecuteAsync(AgeMiss, stale);
                fixture.Plugin.Failure = new ChannelManagementValidationException("not visible");
                Assert.Equal(new ChannelBindingNames.BackfillOutcome(0, 0, 2), await BackfillAsync(fixture));
                Assert.Equal(3, fixture.Plugin.Calls.Count);
                Assert.Equal((Name: null, Observed: false), await fixture.StoredNameAsync(missing));
                Assert.Equal((Name: "Old name", Observed: true), await fixture.StoredNameAsync(stale));
                Assert.Equal(staleObservedAt, await ObservedAtAsync(connectionString, stale));
                Assert.Equal("unlisted", await MissAsync(connectionString, missing));
                Assert.Equal("unlisted", await MissAsync(connectionString, stale));
            });
        }

        private static Task<ChannelBindingNames.BackfillOutcome> BackfillAsync(DirectoryEndpointFixture fixture) =>
            ChannelBindingNames.BackfillAsync(fixture.Services.GetRequiredService<IConfiguration>(),
                fixture.Services.GetRequiredService<ChannelAdapterCatalog>(), fixture.AccountId, CancellationToken.None);

        private static async Task<DateTime?> ObservedAtAsync(string connectionString, Guid binding) =>
            await BindingScalarAsync(connectionString, "SELECT native_conversation_name_observed_at FROM channel_bindings WHERE id=@id", binding) as DateTime?;

        private static async Task<string?> MissAsync(string connectionString, Guid binding) =>
            await BindingScalarAsync(connectionString, "SELECT native_conversation_name_miss FROM channel_bindings WHERE id=@id", binding) as string;

        private static async Task<object?> BindingScalarAsync(string connectionString, string sql, Guid binding)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", binding);
            return await command.ExecuteScalarAsync();
        }

        [PostgreSqlTheory]
        [InlineData(false, "revision")]
        [InlineData(true, "revision")]
        [InlineData(false, "disable")]
        [InlineData(true, "disable")]
        [InlineData(false, "delete")]
        [InlineData(true, "delete")]
        public async Task HeldDirectoryResultIsDiscardedAfterAccountChanges(bool members, string mutation)
        {
            await WithDirectoryEndpointFixtureAsync(async fixture =>
            {
                fixture.Plugin.Held = true;
                var pending = fixture.Client.GetAsync(fixture.Path(members));
                Exception? primary = null;
                try
                {
                    await fixture.Plugin.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (mutation == "delete") await fixture.DeleteAccountAsync();
                    else await fixture.UpdateAccountAsync(mutation == "disable" ? "enabled=FALSE" : "revision=revision+1");
                    fixture.Plugin.Release.TrySetResult();
                    using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore);
                    var json = await Json(response);
                    Assert.False(json.TryGetProperty("channels", out _));
                    Assert.False(json.TryGetProperty("users", out _));
                    Assert.DoesNotContain("fixture channel", json.GetRawText(), StringComparison.Ordinal);
                    Assert.DoesNotContain("fixture user", json.GetRawText(), StringComparison.Ordinal);
                    Assert.Single(fixture.Plugin.Calls);
                }
                catch (Exception failure) { primary = failure; throw; }
                finally
                {
                    fixture.Plugin.Release.TrySetResult();
                    try { using var joined = await pending.WaitAsync(TimeSpan.FromSeconds(10)); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Held directory request and physical request join failed.", primary, cleanup); }
                }
            });
        }
    }
}
