using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private static async Task<JsonElement> ReadBindingAccessStateAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT jsonb_build_object('binding',to_jsonb(b)-'revision'-'updated_at','revision',b.revision,
                'conversation',to_jsonb(c),'allowed',COALESCE((SELECT jsonb_agg(to_jsonb(u) ORDER BY native_user_id)
                    FROM channel_allowed_users u WHERE u.binding_id=b.id),'[]'::jsonb))::text
            FROM channel_bindings b JOIN conversations c ON c.id=b.conversation_id AND c.owner_user_id=b.owner_user_id
            WHERE b.id=@id;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        using var json = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        return json.RootElement.Clone();
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelBindingAccessPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task AllowedUserOnlyUpdatePreservesChatSelectionAndAllOtherBindingState()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var initial = fixture.Binding("access-main");
                initial["allowedUsers"] = new[]
                {
                    new { nativeUserId = "allowed-speaker", displayName = "Original label", enabled = true },
                    new { nativeUserId = "retained-user", displayName = "Retained label", enabled = true }
                };
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", initial);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                var id = binding.GetProperty("id").GetGuid();
                using var otherCreated = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("access-other"));
                Assert.Equal(HttpStatusCode.Created, otherCreated.StatusCode);
                var otherId = (await Json(otherCreated)).GetProperty("id").GetGuid();
                var untouched = await ReadBindingAccessStateAsync(otherId);
                var conversation = binding.GetProperty("conversationId").GetGuid();
                await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!))
                {
                    await connection.OpenAsync();
                    await using var rename = new NpgsqlCommand("UPDATE conversations SET title='Title changed in Chat' WHERE id=@id", connection);
                    rename.Parameters.AddWithValue("id", conversation);
                    Assert.Equal(1, await rename.ExecuteNonQueryAsync());
                }
                using var chat = await fixture.Client.PutAsJsonAsync($"/api/conversations/{conversation}/provider-selection", new
                {
                    providerId = binding.GetProperty("providerId").GetGuid(),
                    model = "alternate-model",
                    reasoningEffort = (string?)null
                });
                Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
                var before = await ReadBindingAccessStateAsync(id);
                var expected = binding.GetProperty("revision").GetInt64();
                using var update = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}/allowed-users", new
                {
                    expectedRevision = expected,
                    allowedUsers = new[]
                    {
                        new { nativeUserId = " allowed-speaker ", displayName = " Updated label ", enabled = false },
                        new { nativeUserId = "retained-user", displayName = "Retained label", enabled = true }
                    }
                });
                Assert.Equal(HttpStatusCode.OK, update.StatusCode);
                Assert.True(update.Headers.CacheControl?.NoStore);
                var saved = await Json(update);
                Assert.Equal(id, saved.GetProperty("bindingId").GetGuid());
                Assert.Equal(expected + 1, saved.GetProperty("revision").GetInt64());
                Assert.Equal("allowed-speaker", saved.GetProperty("allowedUsers")[0].GetProperty("nativeUserId").GetString());
                Assert.Equal("Updated label", saved.GetProperty("allowedUsers")[0].GetProperty("displayName").GetString());
                Assert.False(saved.GetProperty("allowedUsers")[0].GetProperty("enabled").GetBoolean());
                Assert.Equal("retained-user", saved.GetProperty("allowedUsers")[1].GetProperty("nativeUserId").GetString());
                Assert.Equal("Retained label", saved.GetProperty("allowedUsers")[1].GetProperty("displayName").GetString());
                Assert.True(saved.GetProperty("allowedUsers")[1].GetProperty("enabled").GetBoolean());
                var after = await ReadBindingAccessStateAsync(id);
                Assert.Equal(before.GetProperty("binding").GetRawText(), after.GetProperty("binding").GetRawText());
                Assert.Equal(before.GetProperty("conversation").GetRawText(), after.GetProperty("conversation").GetRawText());
                Assert.Equal("alternate-model", after.GetProperty("conversation").GetProperty("selected_model").GetString());
                Assert.Equal(untouched.GetRawText(), (await ReadBindingAccessStateAsync(otherId)).GetRawText());

                var committed = after.GetRawText();
                using var stale = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}/allowed-users", new
                { expectedRevision = expected, allowedUsers = Array.Empty<object>() });
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
                Assert.Equal(committed, (await ReadBindingAccessStateAsync(id)).GetRawText());
                using var clear = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}/allowed-users", new
                { expectedRevision = expected + 1, allowedUsers = Array.Empty<object>() });
                Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
                Assert.Empty((await Json(clear)).GetProperty("allowedUsers").EnumerateArray());
            });
        }

        // Native fact writers and routing lock the account, then its bindings. A deletion waiting for the account must not
        // already hold its binding, or the two deadlock.
        [PostgreSqlFact]
        public async Task DeletingABindingWaitsForItsAccountBeforeLockingTheBinding()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var token = TestContext.Current.CancellationToken;
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("delete-order"), token);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var id = (await Json(created)).GetProperty("id").GetGuid();
                var cs = PostgreSqlFactAttribute.ConnectionString!;
                await using var writer = new NpgsqlConnection(cs);
                await writer.OpenAsync(token);
                await using var hold = await writer.BeginTransactionAsync(token);
                await LockOrderAssertions.ScalarAsync(writer,
                    $"SELECT id FROM channel_accounts WHERE id=(SELECT account_id FROM channel_bindings WHERE id='{id}') FOR UPDATE");
                HttpResponseMessage? deleted = null;
                var deletion = await LockOrderAssertions.StartBlockedAsync(cs, writer.ProcessID,
                    async () => deleted = await fixture.Client.DeleteAsync($"/api/channel-bindings/{id}", token));
                await LockOrderAssertions.ScalarAsync(writer, $"SELECT id FROM channel_bindings WHERE id='{id}' FOR UPDATE NOWAIT");
                await hold.CommitAsync(token);
                await deletion.WaitAsync(TimeSpan.FromSeconds(30), token);
                using (deleted) Assert.Equal(HttpStatusCode.NoContent, deleted!.StatusCode);
            });
        }

        [PostgreSqlFact]
        public async Task AllowedUserOnlyUpdateValidatesCanonicalBoundsAndRequiredRevisionWithoutWrites()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("access-validation"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                var id = binding.GetProperty("id").GetGuid();
                var revision = binding.GetProperty("revision").GetInt64();
                var before = (await ReadBindingAccessStateAsync(id)).GetRawText();
                var path = $"/api/channel-bindings/{id}/allowed-users";
                var validUser = new { nativeUserId = "valid", displayName = (string?)null, enabled = true };
                object[] invalid =
                [
                    new { allowedUsers = new[] { validUser } },
                    new { expectedRevision = revision },
                    new { expectedRevision = -1, allowedUsers = new[] { validUser } },
                    new { expectedRevision = revision, allowedUsers = (object?)null },
                    new { expectedRevision = revision, allowedUsers = new object?[] { null } },
                    new { expectedRevision = revision, allowedUsers = new[] { validUser, validUser } },
                    new { expectedRevision = revision, allowedUsers = new[] { new { nativeUserId = new string('x', 501) } } },
                    new { expectedRevision = revision, allowedUsers = new[] { new { nativeUserId = "valid", displayName = new string('x', 501) } } },
                    new { expectedRevision = revision, allowedUsers = Enumerable.Range(0, 1001).Select(i => new { nativeUserId = "user-" + i }).ToArray() }
                ];
                foreach (var request in invalid)
                {
                    using var rejected = await fixture.Client.PutAsJsonAsync(path, request);
                    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                    Assert.Equal(before, (await ReadBindingAccessStateAsync(id)).GetRawText());
                }
                using var maximum = await fixture.Client.PutAsJsonAsync(path, new
                {
                    expectedRevision = revision,
                    allowedUsers = Enumerable.Range(0, 1000).Select(i => new { nativeUserId = "user-" + i }).ToArray()
                });
                Assert.Equal(HttpStatusCode.OK, maximum.StatusCode);
                Assert.Equal(1000, (await Json(maximum)).GetProperty("allowedUsers").GetArrayLength());
                await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await connection.OpenAsync();
                await using (var exhaust = new NpgsqlCommand("UPDATE channel_bindings SET revision=@revision WHERE id=@id", connection))
                {
                    exhaust.Parameters.AddWithValue("revision", long.MaxValue);
                    exhaust.Parameters.AddWithValue("id", id);
                    Assert.Equal(1, await exhaust.ExecuteNonQueryAsync());
                }
                var exhausted = (await ReadBindingAccessStateAsync(id)).GetRawText();
                using var rejectedExhausted = await fixture.Client.PutAsJsonAsync(path, new
                { expectedRevision = long.MaxValue, allowedUsers = Array.Empty<object>() });
                Assert.Equal(HttpStatusCode.Conflict, rejectedExhausted.StatusCode);
                Assert.Equal(exhausted, (await ReadBindingAccessStateAsync(id)).GetRawText());
            });
        }

        [PostgreSqlFact]
        public async Task AllowedUserOnlyReplacementRollsBackAllRowsWhenALaterInsertFails()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("access-atomic"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                var id = binding.GetProperty("id").GetGuid();
                var before = (await ReadBindingAccessStateAsync(id)).GetRawText();
                var name = $"binding_access_failure_{Guid.NewGuid():N}";
                await using var control = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await control.OpenAsync();
                Exception? primary = null;
                try
                {
                    // The DDL identifier and GUID literal are entirely test-owned.
                    await using (var create = new NpgsqlCommand($"""
                        CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $guard$
                        BEGIN
                            IF NEW.binding_id='{id:D}'::uuid AND NEW.native_user_id='reject-this-row' THEN
                                RAISE EXCEPTION 'ACL replacement fixture rejection' USING ERRCODE='23514';
                            END IF;
                            RETURN NEW;
                        END;
                        $guard$;
                        CREATE TRIGGER {name} BEFORE INSERT ON channel_allowed_users
                            FOR EACH ROW EXECUTE FUNCTION {name}();
                        """, control))
                        await create.ExecuteNonQueryAsync();
                    using var rejected = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}/allowed-users", new
                    {
                        expectedRevision = binding.GetProperty("revision").GetInt64(),
                        allowedUsers = new[] { new { nativeUserId = "inserted-before-error" }, new { nativeUserId = "reject-this-row" } }
                    });
                    Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
                    Assert.Equal(before, (await ReadBindingAccessStateAsync(id)).GetRawText());
                }
                catch (Exception failure) { primary = failure; throw; }
                finally
                {
                    try
                    {
                        await using var drop = new NpgsqlCommand($"DROP FUNCTION IF EXISTS {name}() CASCADE", control);
                        await drop.ExecuteNonQueryAsync();
                    }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Access replacement rollback test and trigger cleanup failed.", primary, cleanup); }
                }
            });
        }

        [PostgreSqlFact]
        public async Task AllowedUserOnlyConcurrentUpdatesHaveOneRevisionWinner()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("access-race"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                var id = binding.GetProperty("id").GetGuid();
                var revision = binding.GetProperty("revision").GetInt64();
                var path = $"/api/channel-bindings/{id}/allowed-users";
                var first = fixture.Client.PutAsJsonAsync(path, new
                { expectedRevision = revision, allowedUsers = new[] { new { nativeUserId = "race-one", enabled = true } } });
                var second = fixture.Client.PutAsJsonAsync(path, new
                { expectedRevision = revision, allowedUsers = new[] { new { nativeUserId = "race-two", enabled = false } } });
                var responses = await Task.WhenAll(first, second);
                try
                {
                    var winner = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
                    Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
                    var allowed = Assert.Single((await ReadBindingAccessStateAsync(id)).GetProperty("allowed").EnumerateArray());
                    var saved = Assert.Single((await Json(winner)).GetProperty("allowedUsers").EnumerateArray());
                    Assert.Equal(saved.GetProperty("nativeUserId").GetString(), allowed.GetProperty("native_user_id").GetString());
                    Assert.Equal(saved.GetProperty("enabled").GetBoolean(), allowed.GetProperty("enabled").GetBoolean());
                    Assert.Equal(revision + 1, (await ReadBindingAccessStateAsync(id)).GetProperty("revision").GetInt64());
                }
                finally { foreach (var response in responses) response.Dispose(); }
            });
        }

        [PostgreSqlFact]
        public async Task AllowedUserOnlyUpdateAndRosterReadHideOtherOwnersBindings()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("access-owner"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var binding = await Json(created);
                var id = binding.GetProperty("id").GetGuid();
                var before = (await ReadBindingAccessStateAsync(id)).GetRawText();
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                    connectionString, $"access-other-{Guid.NewGuid():N}", "Other access owner"));
                Exception? primary = null;
                try
                {
                    await using var factory = new DatabaseApplicationFactory(connectionString, other);
                    using var client = factory.CreateClient();
                    foreach (var target in new[] { id, Guid.NewGuid() })
                    {
                        using var rejected = await client.PutAsJsonAsync($"/api/channel-bindings/{target}/allowed-users", new
                        { expectedRevision = binding.GetProperty("revision").GetInt64(), allowedUsers = Array.Empty<object>() });
                        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
                        using var roster = await client.GetAsync($"/api/channel-bindings/{target}/voice/participants");
                        Assert.Equal(HttpStatusCode.NotFound, roster.StatusCode);
                        Assert.True(roster.Headers.CacheControl?.NoStore);
                    }
                    Assert.Equal(before, (await ReadBindingAccessStateAsync(id)).GetRawText());
                }
                catch (Exception failure) { primary = failure; throw; }
                finally
                {
                    try { await PostgresTestSupport.DeleteUsers(connectionString, other.Id); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Binding access owner test and cleanup failed.", primary, cleanup); }
                }
            });
        }

        [PostgreSqlFact]
        public async Task VoiceParticipantsReadProjectsOnlyConnectedRosterAndNeverTranscripts()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("participant-room"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var id = (await Json(created)).GetProperty("id").GetGuid();
                using var otherCreated = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", fixture.Binding("other-participant-room"));
                Assert.Equal(HttpStatusCode.Created, otherCreated.StatusCode);
                var otherId = (await Json(otherCreated)).GetProperty("id").GetGuid();
                var textBody = fixture.Binding("participant-text");
                textBody["channelMode"] = "text";
                using var textCreated = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", textBody);
                Assert.Equal(HttpStatusCode.Created, textCreated.StatusCode);
                using var nonVoice = await fixture.Client.GetAsync(
                    $"/api/channel-bindings/{(await Json(textCreated)).GetProperty("id").GetGuid()}/voice/participants");
                Assert.Equal(HttpStatusCode.BadRequest, nonVoice.StatusCode);
                using var unsupported = await fixture.Client.GetAsync($"/api/channel-bindings/{id}/voice/participants");
                Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
                await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await connection.OpenAsync();
                var account = await UseCloakContextAccountAsync(connection, fixture.AccountId);
                var contexts = fixture.Services.GetRequiredService<ChannelVoiceContextStore>();
                using var absent = await fixture.Client.GetAsync($"/api/channel-bindings/{id}/voice/participants");
                Assert.Equal(JsonValueKind.Null, (await Json(absent)).GetProperty("context").ValueKind);
                var session = Guid.NewGuid();
                var now = DateTime.UtcNow;
                var alice = new ChannelVoiceParticipant("alice", true, false, false, true, true);
                var bob = new ChannelVoiceParticipant("bob", false, true, true, false, false);
                contexts.Observe(account, 1, session, new("connected", "voice-name-scope", "participant-room", now,
                    [alice, bob, new("departed", false, false, false, false, false)], true, "duplexReady", true, true));
                var utterance = new CloakVoiceUtterance("roster-label", "roster-label", "voice-name-scope", "participant-room",
                    "alice", "Actual known Alice", "/unused.wav", "audio/wav", now, session, now, now);
                Assert.True(contexts.TryCapture(account, utterance, out var token));
                await using (var read = new NpgsqlCommand("SELECT route_generation FROM channel_bindings WHERE id=@id", connection))
                {
                    read.Parameters.AddWithValue("id", id);
                    Assert.True(contexts.Append(account, token!, utterance, "private transcript text must never be in this roster response",
                        new(id, (long)(await read.ExecuteScalarAsync())!)));
                }
                contexts.Observe(account, 1, session, new("connected", "voice-name-scope", "participant-room", now,
                    [alice, bob], true, "duplexReady", true, true));
                using var response = await fixture.Client.GetAsync($"/api/channel-bindings/{id}/voice/participants");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var json = (await Json(response)).GetProperty("context");
                Assert.Equal(session, json.GetProperty("sessionId").GetGuid());
                Assert.Equal("voice-name-scope", json.GetProperty("scopeId").GetString());
                Assert.Equal("participant-room", json.GetProperty("conversationId").GetString());
                Assert.True(json.TryGetProperty("observedAt", out _));
                Assert.False(json.TryGetProperty("transcripts", out _));
                var participants = json.GetProperty("participants");
                Assert.Equal(2, participants.GetArrayLength());
                Assert.Equal("Actual known Alice", participants[0].GetProperty("displayName").GetString());
                Assert.True(participants[0].GetProperty("muted").GetBoolean());
                Assert.True(participants[0].GetProperty("serverDeafened").GetBoolean());
                Assert.True(participants[0].GetProperty("reconnecting").GetBoolean());
                Assert.Equal(JsonValueKind.Null, participants[1].GetProperty("displayName").ValueKind);
                Assert.DoesNotContain("private transcript text", json.GetRawText(), StringComparison.Ordinal);
                Assert.DoesNotContain("departed", json.GetRawText(), StringComparison.Ordinal);
                using var mismatched = await fixture.Client.GetAsync($"/api/channel-bindings/{otherId}/voice/participants");
                Assert.Equal(JsonValueKind.Null, (await Json(mismatched)).GetProperty("context").ValueKind);
                await ObserveContextBindingAvailabilityAsync(connection, account, "participant-room", false);
                using var unavailable = await fixture.Client.GetAsync($"/api/channel-bindings/{id}/voice/participants");
                Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
                await ObserveContextBindingAvailabilityAsync(connection, account, "participant-room", true);
                await using (var disable = new NpgsqlCommand("UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", connection))
                {
                    disable.Parameters.AddWithValue("id", id);
                    Assert.Equal(1, await disable.ExecuteNonQueryAsync());
                }
                using var disabled = await fixture.Client.GetAsync($"/api/channel-bindings/{id}/voice/participants");
                Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
                await using (var stop = new NpgsqlCommand("UPDATE channel_accounts SET enabled=FALSE,authentication_state='unconfigured' WHERE id=@id", connection))
                {
                    stop.Parameters.AddWithValue("id", account.Id);
                    Assert.Equal(1, await stop.ExecuteNonQueryAsync());
                }
                using var unready = await fixture.Client.GetAsync($"/api/channel-bindings/{otherId}/voice/participants");
                Assert.Equal(HttpStatusCode.Conflict, unready.StatusCode);
                using var offlineAccess = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{id}/allowed-users", new
                {
                    expectedRevision = (await ReadBindingAccessStateAsync(id)).GetProperty("revision").GetInt64(),
                    allowedUsers = new[] { new { nativeUserId = "offline-configured-user", enabled = false } }
                });
                Assert.Equal(HttpStatusCode.OK, offlineAccess.StatusCode);
            });
        }
    }
}
