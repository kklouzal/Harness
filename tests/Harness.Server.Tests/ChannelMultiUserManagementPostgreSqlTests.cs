using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    // Bindings stay bound to their node, and only this route changes it (companion specification 17.2).
    [PostgreSqlFact]
    public async Task ABindingsNodeDefaultsToHarnessPreservesWhenOmittedAndRefusesARemovedDevice()
    {
        await WithVoiceNameFixtureAsync(async fixture =>
        {
            var body = fixture.Binding("node-binding");
            body["channelMode"] = "text";
            using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var binding = await Json(create);
            Assert.Equal(JsonValueKind.Null, binding.GetProperty("nodeId").ValueKind);
            Assert.Equal("harness", binding.GetProperty("node").GetProperty("kind").GetString());
            Assert.True(binding.GetProperty("nodeRestricted").GetBoolean());

            var device = Guid.NewGuid();
            var revoked = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at, revoked_at)
                    SELECT item.id, b.owner_user_id, item.state, item.hostname, '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(),
                           CASE WHEN item.state='revoked' THEN clock_timestamp() END
                    FROM channel_bindings b CROSS JOIN (VALUES (@device, 'active', 'dev-01'), (@revoked, 'revoked', 'old-pc')) AS item(id, state, hostname)
                    WHERE b.id=@binding;
                    """, connection);
                insert.Parameters.AddWithValue("device", device);
                insert.Parameters.AddWithValue("revoked", revoked);
                insert.Parameters.AddWithValue("binding", binding.GetProperty("id").GetGuid());
                await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            body["nodeId"] = device;
            binding = await fixture.SaveAsync(binding, body);
            Assert.Equal(device, binding.GetProperty("nodeId").GetGuid());
            Assert.Equal("dev-01", binding.GetProperty("node").GetProperty("label").GetString());

            // Omitted keeps it, so an older page cannot silently move a binding to Harness.
            body.Remove("nodeId");
            binding = await fixture.SaveAsync(binding, body);
            Assert.Equal(device, binding.GetProperty("nodeId").GetGuid());

            // A device that is gone cannot be newly selected.
            body["nodeId"] = revoked;
            body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
            using (var refused = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Equal("node_removed", (await Json(refused)).GetProperty("code").GetString());
            }
            body["nodeId"] = Guid.NewGuid();
            using (var unknown = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body))
                Assert.Equal("node_unknown", (await Json(unknown)).GetProperty("code").GetString());

            // Explicit null is Harness.
            body["nodeId"] = null;
            binding = await fixture.SaveAsync(binding, body);
            Assert.Equal(JsonValueKind.Null, binding.GetProperty("nodeId").ValueKind);

            // The restriction is the owner's to lift, kept when omitted, and independent of the node.
            body["nodeRestricted"] = false;
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("nodeRestricted").GetBoolean());
            var conversation = binding.GetProperty("conversationId").GetGuid();
            using (var selection = await fixture.Client.GetAsync($"/api/conversations/{conversation}/node-selection"))
            {
                var view = await Json(selection);
                Assert.Equal("any_device", view.GetProperty("scope").GetString());
                Assert.Equal("binding", view.GetProperty("source").GetString());
                Assert.False(view.GetProperty("editable").GetBoolean());
            }
            body.Remove("nodeRestricted");
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("nodeRestricted").GetBoolean());
            body["nodeRestricted"] = true;
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("nodeRestricted").GetBoolean());
            using (var selection = await fixture.Client.GetAsync($"/api/conversations/{conversation}/node-selection"))
                Assert.Equal("fixed", (await Json(selection)).GetProperty("scope").GetString());

            // Created unrestricted when asked; a new binding's default stays restricted above.
            var open = fixture.Binding("open-binding");
            open["channelMode"] = "text";
            open["nodeRestricted"] = false;
            using var openCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", open);
            Assert.Equal(HttpStatusCode.Created, openCreate.StatusCode);
            Assert.False((await Json(openCreate)).GetProperty("nodeRestricted").GetBoolean());
        });
    }

    [PostgreSqlFact]
    public async Task MultiUserOptionDefaultsPreservesClearsAndIsGroupOnly()
    {
        var plugin = new MultiUserDirectPlugin();
        await WithVoiceNameFixtureAsync(async fixture =>
        {
            var body = fixture.Binding("multi-user-text");
            body["channelMode"] = "text";
            using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var binding = await Json(create);
            Assert.False(binding.GetProperty("multiUser").GetBoolean());
            var bindingId = binding.GetProperty("id").GetGuid();
            Assert.False(await StoredMultiUserAsync(bindingId));

            // Created explicitly, in text and voice modes alike.
            foreach (var (mode, value) in new (string, bool?)[] { ("text", true), ("voice", true), ("text", false), ("voice", null) })
            {
                var other = fixture.Binding($"multi-user-create-{mode}-{value?.ToString() ?? "null"}");
                other["channelMode"] = mode;
                other["multiUser"] = value;
                using var response = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", other);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal(value ?? false, (await Json(response)).GetProperty("multiUser").GetBoolean());
            }

            body["multiUser"] = true;
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("multiUser").GetBoolean());
            Assert.True(await StoredMultiUserAsync(bindingId));

            // Omitted and explicit-null values preserve it, also across a text/voice switch.
            body.Remove("multiUser");
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("multiUser").GetBoolean());
            body["multiUser"] = null;
            body["channelMode"] = "voice";
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("multiUser").GetBoolean());
            body["channelMode"] = "text";
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("multiUser").GetBoolean());
            var listed = (await fixture.Client.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings"))!
                .Single(row => row.GetProperty("id").GetGuid() == bindingId);
            Assert.True(listed.GetProperty("multiUser").GetBoolean());

            // A stale revision changes nothing; an explicit false clears it.
            var revision = binding.GetProperty("revision").GetInt64();
            body["multiUser"] = false;
            body["expectedRevision"] = revision - 1;
            using (var stale = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.True(await StoredMultiUserAsync(bindingId));
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("multiUser").GetBoolean());
            body["multiUser"] = true;
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("multiUser").GetBoolean());

            // Changing to a direct binding clears it, and true is refused for direct bindings.
            body["conversationKind"] = "direct";
            body["nativeScopeId"] = null;
            body.Remove("multiUser");
            binding = await fixture.SaveAsync(binding, body);
            Assert.Equal("direct", binding.GetProperty("conversationKind").GetString());
            Assert.False(binding.GetProperty("multiUser").GetBoolean());
            Assert.False(await StoredMultiUserAsync(bindingId));
            var before = await fixture.Client.GetStringAsync("/api/channel-bindings");
            body["multiUser"] = true;
            body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
            using (var directEnable = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
            {
                Assert.Equal(HttpStatusCode.BadRequest, directEnable.StatusCode);
                Assert.Contains("only for group bindings", await directEnable.Content.ReadAsStringAsync(),
                    StringComparison.Ordinal);
            }
            var direct = fixture.Binding("multi-user-direct-create");
            direct["channelMode"] = "text";
            direct["conversationKind"] = "direct";
            direct["nativeScopeId"] = null;
            direct["multiUser"] = true;
            using (var directCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", direct))
                Assert.Equal(HttpStatusCode.BadRequest, directCreate.StatusCode);
            Assert.Equal(before, await fixture.Client.GetStringAsync("/api/channel-bindings"));
            direct["multiUser"] = false;
            using (var directCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", direct))
            {
                Assert.Equal(HttpStatusCode.Created, directCreate.StatusCode);
                Assert.False((await Json(directCreate)).GetProperty("multiUser").GetBoolean());
            }
            body["multiUser"] = "true";
            body["conversationKind"] = "group";
            body["nativeScopeId"] = "voice-name-scope";
            using (var malformed = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
                Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.False(await StoredMultiUserAsync(bindingId));
        }, plugin, plugin.Inner);
    }

    [PostgreSqlFact]
    public async Task MultiUserSchemaFreshAndLegacyUpgradeKeepFalseDefaultAndGroupOnlyInvariant()
    {
        var baseConnection = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"multi_user_schema_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(baseConnection))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection);
            await command.ExecuteNonQueryAsync();
        }
        Exception? primary = null;
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = $"{schema},public" };
            var configuration = PostgresTestSupport.Configuration(scoped.ConnectionString,
                $"multi-user-schema-{Guid.NewGuid():N}", "Multi-user schema fixture");
            var owner = await DatabaseInitializer.InitializeAsync(configuration);
            var provider = await new ProviderRegistryStore(configuration).GetDefaultChatAsync(
                owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);
            var groupId = Guid.NewGuid();
            var directId = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(scoped.ConnectionString);
            await connection.OpenAsync();
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt)
                    VALUES(@agent,@owner,'Multi-user schema agent','Answer carefully.');
                INSERT INTO channel_accounts(id,owner_user_id,name,type,configuration,
                    authentication_state,enabled)
                    VALUES(@account,@owner,'Schema account','test-managed-channel','{}',
                           'not_required',TRUE);
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                    VALUES(@group_conversation,@owner,@agent,'Schema group',@provider,@model),
                          (@direct_conversation,@owner,@agent,'Schema direct',@provider,@model);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,
                    display_name,conversation_kind,native_scope_id,native_conversation_id,channel_mode)
                    VALUES(@group,@owner,@account,@agent,@group_conversation,'Schema group',
                           'group','schema-scope','text','text'),
                          (@direct,@owner,@account,@agent,@direct_conversation,'Schema direct',
                           'direct',NULL,'dm','text');
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", Guid.NewGuid());
                seed.Parameters.AddWithValue("account", Guid.NewGuid());
                seed.Parameters.AddWithValue("group_conversation", Guid.NewGuid());
                seed.Parameters.AddWithValue("direct_conversation", Guid.NewGuid());
                seed.Parameters.AddWithValue("group", groupId);
                seed.Parameters.AddWithValue("direct", directId);
                seed.Parameters.AddWithValue("provider", provider.Id);
                seed.Parameters.AddWithValue("model", provider.Model);
                await seed.ExecuteNonQueryAsync();
            }
            await AssertMultiUserColumnsAsync(connection);
            Assert.False(await ReadStoredMultiUserAsync(connection, groupId));
            Assert.False(await ReadStoredMultiUserAsync(connection, directId));
            // A legacy database: none of the multi-user columns exist yet.
            await using (var legacy = new NpgsqlCommand("""
                ALTER TABLE channel_bindings DROP COLUMN multi_user CASCADE;
                ALTER TABLE channel_inbound_events DROP COLUMN sender_label CASCADE;
                ALTER TABLE runs DROP COLUMN multi_user_channel CASCADE;
                DROP FUNCTION harness_multi_user_conversation(uuid, uuid);
                """, connection))
                await legacy.ExecuteNonQueryAsync();
            await DatabaseInitializer.InitializeAsync(configuration);
            await AssertMultiUserColumnsAsync(connection);
            // A database from before usernames in labels: the 64-character bound widens once.
            await using (var earlier = new NpgsqlCommand("""
                ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_sender_label_check;
                ALTER TABLE channel_inbound_events DROP COLUMN native_user_name;
                ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_sender_label_check
                    CHECK (sender_label IS NULL OR char_length(sender_label) <= 64);
                """, connection))
                await earlier.ExecuteNonQueryAsync();
            await DatabaseInitializer.InitializeAsync(configuration);
            await DatabaseInitializer.InitializeAsync(configuration);
            await using (var definitions = new NpgsqlCommand("""
                SELECT string_agg(pg_get_constraintdef(oid), ' | ' ORDER BY conname) FROM pg_constraint
                WHERE conrelid='channel_inbound_events'::regclass
                  AND conname IN ('channel_inbound_events_sender_label_check', 'channel_inbound_events_native_user_name_check')
                """, connection))
                Assert.Equal(
                    "CHECK (((native_user_name IS NULL) OR ((char_length(native_user_name) >= 1) AND (char_length(native_user_name) <= 500))))"
                    + " | CHECK (((sender_label IS NULL) OR (char_length(sender_label) <= 131)))",
                    await definitions.ExecuteScalarAsync());
            Assert.Equal(131, ChannelSenderLabel.MaximumLabelLength);
            Assert.False(await ReadStoredMultiUserAsync(connection, groupId));
            Assert.False(await ReadStoredMultiUserAsync(connection, directId));
            await using (var enable = new NpgsqlCommand(
                "UPDATE channel_bindings SET multi_user=TRUE WHERE id=@id", connection))
            {
                enable.Parameters.AddWithValue("id", groupId);
                Assert.Equal(1, await enable.ExecuteNonQueryAsync());
            }
            await DatabaseInitializer.InitializeAsync(configuration);
            await DatabaseInitializer.InitializeAsync(configuration);
            Assert.True(await ReadStoredMultiUserAsync(connection, groupId));
            await using (var invalid = new NpgsqlCommand(
                "UPDATE channel_bindings SET multi_user=TRUE WHERE id=@id", connection))
            {
                invalid.Parameters.AddWithValue("id", directId);
                var error = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("channel_bindings_multi_user_group_check", error.ConstraintName);
            }
            await using (var invalid = new NpgsqlCommand(
                "UPDATE channel_bindings SET conversation_kind='direct', native_scope_id=NULL WHERE id=@id", connection))
            {
                invalid.Parameters.AddWithValue("id", groupId);
                var error = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
                Assert.Equal("channel_bindings_multi_user_group_check", error.ConstraintName);
            }
            await using (var invalid = new NpgsqlCommand(
                "UPDATE channel_bindings SET multi_user=NULL WHERE id=@id", connection))
            {
                invalid.Parameters.AddWithValue("id", groupId);
                var error = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.NotNullViolation, error.SqlState);
            }
        }
        catch (Exception exception)
        {
            primary = exception;
            throw;
        }
        finally
        {
            try
            {
                await using var connection = new NpgsqlConnection(baseConnection);
                await connection.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection);
                await drop.ExecuteNonQueryAsync();
            }
            catch (Exception cleanup) when (primary is not null)
            {
                throw new AggregateException("Multi-user schema test and cleanup both failed.", primary, cleanup);
            }
        }
    }

    private static async Task<bool> StoredMultiUserAsync(Guid binding)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await connection.OpenAsync();
        return await ReadStoredMultiUserAsync(connection, binding);
    }

    private static async Task<bool> ReadStoredMultiUserAsync(NpgsqlConnection connection, Guid binding)
    {
        await using var command = new NpgsqlCommand(
            "SELECT multi_user FROM channel_bindings WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", binding);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task AssertMultiUserColumnsAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT a.attrelid::regclass::text, a.attname, a.attnotnull, pg_get_expr(d.adbin,d.adrelid)
            FROM pg_attribute a
            LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
            WHERE (a.attrelid, a.attname) IN (('channel_bindings'::regclass, 'multi_user'),
                ('channel_inbound_events'::regclass, 'sender_label'), ('runs'::regclass, 'multi_user_channel'))
              AND NOT a.attisdropped
            ORDER BY a.attname;
            """, connection);
        var columns = new List<(string Table, string Column, bool NotNull, string? Default)>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
        Assert.Equal([
            ("channel_bindings", "multi_user", true, "false"),
            ("runs", "multi_user_channel", false, null),
            ("channel_inbound_events", "sender_label", false, null)], columns);
        await using var function = new NpgsqlCommand(
            "SELECT harness_multi_user_conversation(gen_random_uuid(), gen_random_uuid())", connection);
        Assert.Equal(false, await function.ExecuteScalarAsync());
    }

    private sealed class MultiUserDirectPlugin : IChannelPlugin,
        IChannelAuthenticationCapability, IChannelInboundTextCapability,
        IChannelInboundDirectMessagesCapability, IChannelInboundGroupMessagesCapability,
        IChannelInboundThreadsCapability, IChannelVoiceControlCapability
    {
        internal TestChannelPlugin Inner { get; } = new();
        public ChannelPluginDescriptor Descriptor => Inner.Descriptor with
        {
            Type = "test-multi-user-direct",
            Capabilities = Inner.Descriptor.Capabilities | ChannelCapabilities.InboundDirectMessages
        };

        public Task<ChannelAuthenticationStatus> GetAuthenticationStatusAsync(ChannelAccountContext account,
            CancellationToken cancellationToken) => Inner.GetAuthenticationStatusAsync(account, cancellationToken);
        public Task<ChannelAuthenticationStatus> ConfigureAuthenticationAsync(ChannelAccountContext account,
            IReadOnlyDictionary<string, string> credentials, CancellationToken cancellationToken) =>
            Inner.ConfigureAuthenticationAsync(account, credentials, cancellationToken);
        public Task ClearAuthenticationAsync(ChannelAccountContext account, CancellationToken cancellationToken) =>
            Inner.ClearAuthenticationAsync(account, cancellationToken);
        public Task<ChannelVoiceSession> ReadVoiceSessionAsync(ChannelAccountContext account,
            CancellationToken cancellationToken) => Inner.ReadVoiceSessionAsync(account, cancellationToken);
        public Task<ChannelVoiceSession> JoinVoiceAsync(ChannelAccountContext account, ChannelVoiceTarget target,
            CancellationToken cancellationToken) => Inner.JoinVoiceAsync(account, target, cancellationToken);
        public Task<ChannelVoiceSession> LeaveVoiceAsync(ChannelAccountContext account,
            CancellationToken cancellationToken) => Inner.LeaveVoiceAsync(account, cancellationToken);
    }
}
