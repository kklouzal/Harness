using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The voice binding option "Combine rapid voice messages" (docs/channels.md#voice-turn-coalescing).
public sealed partial class ChannelManagementPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task VoiceCoalescingIsOnForVoiceBindingsPreservedWhenOmittedAndVoiceOnly()
    {
        await WithVoiceNameFixtureAsync(async fixture =>
        {
            var body = fixture.Binding("coalescing-default");
            using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var binding = await Json(create);
            Assert.True(binding.GetProperty("voiceCoalescing").GetBoolean());
            var bindingId = binding.GetProperty("id").GetGuid();
            foreach (var value in new bool?[] { true, false, null })
            {
                var other = fixture.Binding($"coalescing-create-{value?.ToString() ?? "null"}");
                other["voiceCoalescing"] = value;
                using var response = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", other);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal(value ?? true, (await Json(response)).GetProperty("voiceCoalescing").GetBoolean());
            }

            body["voiceCoalescing"] = false;
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
            // Omitted and explicit-null values keep the owner's choice.
            body.Remove("voiceCoalescing");
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
            body["voiceCoalescing"] = null;
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
            var listed = (await fixture.Client.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings"))!
                .Single(row => row.GetProperty("id").GetGuid() == bindingId);
            Assert.False(listed.GetProperty("voiceCoalescing").GetBoolean());
            body["voiceCoalescing"] = true;
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("voiceCoalescing").GetBoolean());

            // A text binding never has it; becoming voice again turns it on unless said otherwise.
            body["channelMode"] = "text";
            body.Remove("voiceCoalescing");
            binding = await fixture.SaveAsync(binding, body);
            Assert.False(binding.GetProperty("voiceCoalescing").GetBoolean());
            body["voiceCoalescing"] = true;
            body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
            using var textEnable = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body);
            Assert.Equal(HttpStatusCode.BadRequest, textEnable.StatusCode);
            Assert.Contains("only for voice", await textEnable.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            var text = fixture.Binding("coalescing-text");
            text["channelMode"] = "text";
            using (var textDefault = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", text))
            {
                Assert.Equal(HttpStatusCode.Created, textDefault.StatusCode);
                Assert.False((await Json(textDefault)).GetProperty("voiceCoalescing").GetBoolean());
            }
            text = fixture.Binding("coalescing-text-on");
            text["channelMode"] = "text";
            text["voiceCoalescing"] = true;
            using (var textCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", text))
                Assert.Equal(HttpStatusCode.BadRequest, textCreate.StatusCode);
            body["voiceCoalescing"] = "true";
            using (var malformed = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
                Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            body["channelMode"] = "voice";
            body.Remove("voiceCoalescing");
            binding = await fixture.SaveAsync(binding, body);
            Assert.True(binding.GetProperty("voiceCoalescing").GetBoolean());
        });
    }

    [PostgreSqlFact]
    public async Task VoiceCoalescingUpgradeTurnsExistingVoiceBindingsOnOnceAndKeepsTheOwnersChoice()
    {
        var baseConnection = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"voice_coalescing_schema_{Guid.NewGuid():N}";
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
                $"voice-coalescing-schema-{Guid.NewGuid():N}", "Voice coalescing schema fixture");
            var owner = await DatabaseInitializer.InitializeAsync(configuration);
            var provider = await new ProviderRegistryStore(configuration).GetDefaultChatAsync(
                owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);
            var voiceId = Guid.NewGuid();
            var textId = Guid.NewGuid();
            var accountId = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(scoped.ConnectionString);
            await connection.OpenAsync();
            async Task<string> ExecuteAsync(string sql, Guid? id = null)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                if (id is { } value) command.Parameters.AddWithValue("id", value);
                return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
            }
            async Task<string> StoredAsync() => await ExecuteAsync($"""
                SELECT string_agg(channel_mode || '=' || voice_coalescing, ' ' ORDER BY channel_mode)
                FROM channel_bindings WHERE id IN ('{voiceId}', '{textId}')
                """);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt)
                    VALUES(@agent,@owner,'Coalescing schema agent','Answer carefully.');
                INSERT INTO channel_accounts(id,owner_user_id,name,type,configuration,authentication_state,enabled)
                    VALUES(@account,@owner,'Schema account','test-managed-channel','{}','not_required',TRUE);
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                    VALUES(@voice_conversation,@owner,@agent,'Schema voice',@provider,@model),
                          (@text_conversation,@owner,@agent,'Schema text',@provider,@model);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,
                    display_name,conversation_kind,native_scope_id,native_conversation_id,channel_mode)
                    VALUES(@voice,@owner,@account,@agent,@voice_conversation,'Schema voice',
                           'group','schema-scope','voice','voice'),
                          (@text,@owner,@account,@agent,@text_conversation,'Schema text',
                           'group','schema-scope','text','text');
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", Guid.NewGuid());
                seed.Parameters.AddWithValue("account", accountId);
                seed.Parameters.AddWithValue("voice_conversation", Guid.NewGuid());
                seed.Parameters.AddWithValue("text_conversation", Guid.NewGuid());
                seed.Parameters.AddWithValue("voice", voiceId);
                seed.Parameters.AddWithValue("text", textId);
                seed.Parameters.AddWithValue("provider", provider.Id);
                seed.Parameters.AddWithValue("model", provider.Model);
                await seed.ExecuteNonQueryAsync();
            }
            // Raw rows take the column default (off); the API decides on for a new voice binding.
            Assert.Equal("text=false voice=false", await StoredAsync());
            Assert.Equal("", await ExecuteAsync(
                "SELECT conname FROM pg_constraint WHERE conrelid='channel_inbound_events'::regclass AND conname='channel_inbound_events_run_id_key'"));
            await ExecuteAsync("ALTER TABLE channel_bindings DROP COLUMN voice_coalescing CASCADE");
            await DatabaseInitializer.InitializeAsync(configuration);
            Assert.Equal("text=false voice=true", await StoredAsync());
            await ExecuteAsync("UPDATE channel_bindings SET voice_coalescing=FALSE WHERE id=@id", voiceId);
            await DatabaseInitializer.InitializeAsync(configuration);
            Assert.Equal("text=false voice=false", await StoredAsync());
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteAsync("UPDATE channel_bindings SET voice_coalescing=TRUE WHERE id=@id", textId));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal("channel_bindings_voice_coalescing_voice_check", error.ConstraintName);
            // An upgraded database loses the one-event-per-run constraint; a fresh one never had it.
            await ExecuteAsync("ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_run_id_key UNIQUE (run_id)");
            await DatabaseInitializer.InitializeAsync(configuration);
            Assert.Equal("", await ExecuteAsync(
                "SELECT conname FROM pg_constraint WHERE conrelid='channel_inbound_events'::regclass AND conname='channel_inbound_events_run_id_key'"));

            // A delivery already playing when the first-audio marker is added may have been heard:
            // it is marked (at its claim), so recovery records it indeterminate and no supersede skips
            // it. A queued one is not.
            await using (var deliveries = new NpgsqlCommand("""
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,
                    native_scope_id,native_conversation_id,native_user_id,native_message_id,content,channel_mode,status)
                SELECT event.id,@owner,@account,'message:' || event.id,'message','group','schema-scope','voice',
                       'speaker','native-' || event.id,'hello','voice','admitted'
                FROM (VALUES (@playing), (@queued)) event(id);
                INSERT INTO channel_voice_outbox(id,owner_user_id,account_id,binding_id,source_event_id,
                    native_scope_id,native_conversation_id,content,status,attempt_count,lease_until)
                VALUES (@playing,@owner,@account,@binding,@playing,'schema-scope','voice','reply','playing',1,
                        clock_timestamp() + interval '30 minutes'),
                       (@queued,@owner,@account,@binding,@queued,'schema-scope','voice','reply','queued',0,NULL);
                ALTER TABLE channel_voice_outbox DROP COLUMN first_audio_at CASCADE;
                """, connection))
            {
                deliveries.Parameters.AddWithValue("owner", owner.Id);
                deliveries.Parameters.AddWithValue("account", accountId);
                deliveries.Parameters.AddWithValue("binding", voiceId);
                deliveries.Parameters.AddWithValue("playing", Guid.NewGuid());
                deliveries.Parameters.AddWithValue("queued", Guid.NewGuid());
                await deliveries.ExecuteNonQueryAsync();
            }
            await DatabaseInitializer.InitializeAsync(configuration);
            Assert.Equal("playing=true queued=false", await ExecuteAsync("""
                SELECT string_agg(status || '=' || (first_audio_at IS NOT DISTINCT FROM updated_at)::text, ' '
                    ORDER BY status)
                FROM channel_voice_outbox WHERE binding_id=@id
                """, voiceId));
            Assert.Equal("channel_voice_outbox_first_audio_check", await ExecuteAsync(
                "SELECT conname FROM pg_constraint WHERE conrelid='channel_voice_outbox'::regclass AND conname='channel_voice_outbox_first_audio_check'"));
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
                throw new AggregateException("Voice coalescing schema test and cleanup both failed.", primary, cleanup);
            }
        }
    }
}
