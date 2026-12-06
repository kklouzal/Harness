using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class EsphomeVoiceManagementTests
{
    private static EsphomeVoiceStore Store(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Append(("ConnectionStrings:Postgres", "Host=localhost"))
                .ToDictionary(entry => entry.Item1, entry => (string?)entry.Item2))
            .Build();
        return new EsphomeVoiceStore(configuration, new CredentialProtector(new byte[32]));
    }

    [Theory]
    [InlineData("192.168.251.183", 6053, true)]
    [InlineData("192.168.251.183", 22, false)]
    [InlineData("192.168.251.217", 6053, false)]
    [InlineData("192.168.251.0183", 6053, false)]
    [InlineData("::ffff:192.168.251.183", 6053, false)]
    [InlineData("127.0.0.1", 6053, false)]
    [InlineData("169.254.169.254", 6053, false)]
    [InlineData("10.96.0.1", 6053, false)]
    [InlineData("192.168.251.182", 6053, false)]
    public void DeviceConnectionIsRestrictedToOperatorLanAndExcludesCluster(string host, int port, bool allowed)
    {
        var store = Store(("VoiceDevices:AllowedNetworks:0", "192.168.251.160/27"),
            ("VoiceDevices:AllowedNetworks:1", "10.96.0.0/16"), ("ProjectStorage:NodeAddresses", "192.168.251.182"));
        Assert.Equal(allowed, store.IsAddressAllowed(host, port));
    }

    [Fact]
    public void MissingOrNonPrivateOperatorNetworkRefusesConnection()
    {
        Assert.False(Store().IsAddressAllowed("192.168.251.183", 6053));
        Assert.False(Store(("VoiceDevices:AllowedNetworks", "0.0.0.0/0"))
            .IsAddressAllowed("192.168.251.183", 6053));
    }

    [Fact]
    public void PairingKeyMustBeCanonicalAndIsBoundToBothOwnerAndDevice()
    {
        var material = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var text = Convert.ToBase64String(material);
        Assert.Equal(material, EsphomeVoiceStore.ParseKey(text));
        Assert.Throws<EsphomeVoiceSaveException>(() => EsphomeVoiceStore.ParseKey(text[..^1]));
        Assert.Throws<EsphomeVoiceSaveException>(() => EsphomeVoiceStore.ParseKey(Convert.ToBase64String(new byte[32])));
        var key = new CredentialProtector(new byte[32]);
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var cipher = key.Protect(material, EsphomeVoiceStore.AssociatedData(owner, id));
        Assert.Equal(material, key.Unprotect(cipher, EsphomeVoiceStore.AssociatedData(owner, id), 32));
        Assert.Throws<CredentialProtectionException>(() =>
            key.Unprotect(cipher, EsphomeVoiceStore.AssociatedData(Guid.NewGuid(), id), 32));
        Assert.Throws<CredentialProtectionException>(() =>
            key.Unprotect(cipher, EsphomeVoiceStore.AssociatedData(owner, Guid.NewGuid()), 32));
    }

    [PostgreSqlFact]
    public async Task OrdinaryUsersCanPairVoiceDevicesWithoutSharingKeysOrOverwritingNewerEdits()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"voice-owner-{Guid.NewGuid():N}", "Voice owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"voice-other-{Guid.NewGuid():N}", "Other"));
        var material = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var key = new CredentialProtector(new byte[32]);
        using var changes = new EsphomeVoiceChangeSignal();
        var accountId = Guid.NewGuid();
        var store = new EsphomeVoiceStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = cs,
            ["VoiceDevices:AllowedNetworks"] = "192.168.241.201/32",
        }).Build(), key, changes);
        await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
            UPDATE users SET role='User' WHERE id=@owner OR id=@other
            """, ("owner", owner.Id), ("other", other.Id));
        await using (var ownerApp = new DatabaseApplicationFactory(cs, owner with { Role = AccountRoles.User }, configureServices: Configure))
        await using (var otherApp = new DatabaseApplicationFactory(cs, other with { Role = AccountRoles.User }, configureServices: Configure))
        {
            using var ownerClient = ownerApp.CreateClient();
            using var otherClient = otherApp.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(ownerClient);
            var otherConversation = await PostgresTestSupport.CreateConversation(otherClient);
            var create = new EsphomeVoiceEndpoints.SaveEsphomeVoiceDeviceRequest("Echo", "192.168.241.201",
                6053, conversation.AgentId, conversation.Id, true, null, false, "agent", ["stop"], Convert.ToBase64String(material));

            using var invalid = await ownerClient.PostAsJsonAsync("/api/devices/voice", create with { RequireAgentName = true }, token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            foreach (var invalidSilence in new[] { 400, 550, 5100 })
            {
                using var rejected = await ownerClient.PostAsJsonAsync("/api/devices/voice", create with { EndSilenceMs = invalidSilence }, token);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }
            Assert.False(await changes.WaitAsync(TimeSpan.Zero, token));
            var coding = await NewConversation("Coding");
            var cron = await NewConversation("Scheduled");
            var channel = await NewConversation("Direct channel");
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
                INSERT INTO projects(id,owner_user_id,name,default_branch,state,main_commit)
                VALUES (@project,@owner,'Voice project','main','ready',repeat('a',40));
                INSERT INTO project_branches(conversation_id,project_id,owner_user_id,agent_id,branch_name,base_commit,worktree_state)
                VALUES (@coding,@project,@owner,@agent,'harness/voice-fixture',repeat('a',40),'pending');
                INSERT INTO coding_conversations(conversation_id,owner_user_id,project_id) VALUES (@coding,@owner,@project);
                INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,next_run_at)
                VALUES (gen_random_uuid(),@owner,@agent,@cron,'p',3600,60,clock_timestamp()+interval '1 hour');
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Voice fixture','test-managed-channel','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_conversation_id)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@channel,'Direct','direct','contact');
                """, ("owner", owner.Id), ("agent", conversation.AgentId), ("project", Guid.NewGuid()),
                ("account", accountId), ("coding", coding), ("cron", cron), ("channel", channel));
            var choices = $"/api/devices/voice/conversations?agentId={conversation.AgentId}";
            Assert.Equal(conversation.Id, Assert.Single((await ownerClient.GetFromJsonAsync<EsphomeVoiceConversation[]>(choices, token))!).Id);
            Assert.Empty((await otherClient.GetFromJsonAsync<EsphomeVoiceConversation[]>(choices, token))!);
            foreach (var unavailable in new[] { coding, cron, channel })
            {
                using var refused = await ownerClient.PostAsJsonAsync("/api/devices/voice", create with { ConversationId = unavailable }, token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }

            using var created = await ownerClient.PostAsJsonAsync("/api/devices/voice", create, token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.True(await changes.WaitAsync(TimeSpan.Zero, token));
            var device = await created.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.True(device.GetProperty("hasEncryptionKey").GetBoolean());
            Assert.False(device.TryGetProperty("encryptionKey", out _));
            Assert.False(device.GetProperty("continuousListening").GetBoolean());
            Assert.False(device.GetProperty("requireAgentName").GetBoolean());
            Assert.Equal(2000, device.GetProperty("endSilenceMs").GetInt32());
            var id = device.GetProperty("id").GetGuid();
            var revision = device.GetProperty("revision").GetGuid();
            Assert.NotEmpty(device.GetProperty("disabledTools").EnumerateArray());
            Assert.Equal("unavailable", device.GetProperty("status").GetString());
            Assert.Contains("HTTPS playback origin", device.GetProperty("lastError").GetString());
            Assert.Empty((await ownerClient.GetFromJsonAsync<EsphomeVoiceConversation[]>(choices, token))!);
            Assert.Equal(conversation.Id, Assert.Single((await ownerClient.GetFromJsonAsync<EsphomeVoiceConversation[]>(
                $"{choices}&deviceId={id}", token))!).Id);

            // Import genuine schema-53 registrations on both sides of the enabled flag. Their
            // conversation, secret and tool switches survive while the old authority is revoked.
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, EsphomeVoiceSchemaRollback.RestoreSchemaFiftyThreeSql);
            var legacyEnabled = Guid.NewGuid();
            var legacyDisabled = Guid.NewGuid();
            var oldRevision = Guid.NewGuid();
            foreach (var (legacyId, target, enabled) in new[] { (legacyEnabled, coding, true), (legacyDisabled, cron, false) })
                await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
                    INSERT INTO esphome_voice_devices(id,owner_user_id,name,host,port,agent_id,conversation_id,enabled,
                        disabled_tools,active_memory,active_memory_summarize,stop_phrases,encryption_key,revision)
                    VALUES (@id,@owner,'Legacy','192.168.241.202',6053,@agent,@target,@enabled,
                        ARRAY['memory_search'],FALSE,'agent',ARRAY['stop'],@key,@revision)
                    """, ("id", legacyId), ("owner", owner.Id), ("agent", conversation.AgentId), ("target", target),
                    ("enabled", enabled), ("key", key.Protect(material, EsphomeVoiceStore.AssociatedData(owner.Id, legacyId))),
                    ("revision", oldRevision));
            await TestDatabase.EnsureMigratedAsync(configuration, token);
            var migrated = await store.ListAsync(owner.Id, token);
            Assert.Equal(revision, migrated.Single(row => row.Id == id).Revision);
            foreach (var (legacyId, target) in new[] { (legacyEnabled, coding), (legacyDisabled, cron) })
            {
                var legacy = Assert.Single(migrated, row => row.Id == legacyId);
                Assert.False(legacy.Enabled);
                Assert.True(legacy.NeedsPrivateConversation);
                Assert.Equal(target, legacy.ConversationId);
                Assert.NotEqual(oldRevision, legacy.Revision);
                Assert.Equal(material, store.DecryptKey(legacy));
                Assert.Equal(["memory_search"], legacy.DisabledTools);
                await using var scope = await OwnerDb.ScopeAsync(cs, owner.Id, token);
                var tools = await ChannelToolSwitches.ReadSnapshotAsync(scope.Connection, scope.Transaction, owner.Id, target, null, token);
                Assert.DoesNotContain("memory_search", tools);
            }
            var old = migrated.Single(row => row.Id == legacyEnabled);
            var retained = create with
            {
                ConversationId = coding,
                Name = "Still disabled",
                Enabled = false,
                DisabledTools = old.DisabledTools,
                ExpectedRevision = old.Revision,
                EncryptionKey = null
            };
            using var retainedEdit = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{old.Id}", retained, token);
            Assert.Equal(HttpStatusCode.OK, retainedEdit.StatusCode);
            var revised = (await retainedEdit.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("revision").GetGuid();
            using var stillInvalid = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{old.Id}",
                retained with { Enabled = true, ExpectedRevision = revised }, token);
            Assert.Equal(HttpStatusCode.BadRequest, stillInvalid.StatusCode);
            var fresh = await NewConversation("Repaired");
            using var repaired = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{old.Id}",
                retained with { ConversationId = fresh, ExpectedRevision = revised }, token);
            Assert.Equal(HttpStatusCode.OK, repaired.StatusCode);
            Assert.False((await store.ListAsync(owner.Id, token)).Single(row => row.Id == old.Id).NeedsPrivateConversation);
            foreach (var legacyId in new[] { legacyEnabled, legacyDisabled })
            {
                using var removeOld = await ownerClient.DeleteAsync($"/api/devices/voice/{legacyId}", token);
                Assert.Equal(HttpStatusCode.NoContent, removeOld.StatusCode);
            }
            using var removeFresh = await ownerClient.DeleteAsync($"/api/conversations/{fresh}", token);
            Assert.Equal(HttpStatusCode.NoContent, removeFresh.StatusCode);
            Assert.True(await changes.WaitAsync(TimeSpan.Zero, token));

            var stored = Assert.Single(await store.ReadEnabledAsync(owner.Id, token));
            Assert.Equal(id, stored.Id);
            Assert.NotEqual(material, stored.EncryptionKey);
            Assert.Equal(material, store.DecryptKey(stored));
            Assert.Empty(await store.ReadEnabledAsync(other.Id, token));

            using var crossOwner = await otherClient.DeleteAsync($"/api/devices/voice/{id}", token);
            Assert.Equal(HttpStatusCode.NotFound, crossOwner.StatusCode);
            using var foreignConversation = await otherClient.PostAsJsonAsync("/api/devices/voice", create, token);
            Assert.Equal(HttpStatusCode.BadRequest, foreignConversation.StatusCode);
            using var conflictingAddress = await otherClient.PostAsJsonAsync("/api/devices/voice", create with
            {
                AgentId = otherConversation.AgentId,
                ConversationId = otherConversation.Id,
            }, token);
            Assert.Equal(HttpStatusCode.Conflict, conflictingAddress.StatusCode);

            var edit = create with { Name = "Desk Echo", EncryptionKey = null, ExpectedRevision = revision };
            using var updated = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{id}", edit, token);
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.True(await changes.WaitAsync(TimeSpan.Zero, token));
            var changed = await updated.Content.ReadFromJsonAsync<JsonElement>(token);
            var editedRevision = changed.GetProperty("revision").GetGuid();
            Assert.NotEqual(revision, editedRevision);
            using var stale = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{id}", edit, token);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using var staleDelete = await ownerClient.DeleteAsync($"/api/devices/voice/{id}?expectedRevision={revision}", token);
            Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);
            Assert.Equal(material, store.DecryptKey(Assert.Single(await store.ReadEnabledAsync(owner.Id, token))));

            var auditConstraint = $"voice_audit_test_{Guid.NewGuid():N}";
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, $"""
                ALTER TABLE account_audit_events ADD CONSTRAINT {auditConstraint}
                CHECK (target_user_id <> '{owner.Id:D}' OR action <> 'voice_device.update') NOT VALID;
                """);
            try
            {
                var input = EsphomeVoiceEndpoints.Normalize(edit with { Name = "Refused edit" });
                var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
                    store.SaveAsync(owner.Id, id, input, null, create: false, editedRevision, token));
                Assert.Equal(auditConstraint, rejected.ConstraintName);
                Assert.False(await changes.WaitAsync(TimeSpan.Zero, token));
                var unchanged = Assert.Single(await store.ReadEnabledAsync(owner.Id, token));
                Assert.Equal(editedRevision, unchanged.Revision);
                Assert.Equal("Desk Echo", unchanged.Name);
            }
            finally
            {
                await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs,
                    $"ALTER TABLE account_audit_events DROP CONSTRAINT {auditConstraint}");
            }

            using var optedIn = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{id}", edit with
            {
                ExpectedRevision = editedRevision,
                ContinuousListening = true,
                RequireAgentName = true,
                EndSilenceMs = 500,
            }, token);
            Assert.Equal(HttpStatusCode.OK, optedIn.StatusCode);
            Assert.True(await changes.WaitAsync(TimeSpan.Zero, token));
            var optedInRow = await optedIn.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(500, optedInRow.GetProperty("endSilenceMs").GetInt32());
            var listeningRevision = optedInRow.GetProperty("revision").GetGuid();
            Assert.NotEqual(editedRevision, listeningRevision);
            using var staleMode = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{id}", edit with
            {
                ExpectedRevision = editedRevision,
                ContinuousListening = false,
                EndSilenceMs = 5000,
            }, token);
            Assert.Equal(HttpStatusCode.Conflict, staleMode.StatusCode);
            Assert.False(await changes.WaitAsync(TimeSpan.Zero, token));

            using var legacyEdit = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{id}", edit with
            {
                ExpectedRevision = listeningRevision,
            }, token);
            Assert.Equal(HttpStatusCode.OK, legacyEdit.StatusCode);
            var legacyRow = await legacyEdit.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.True(legacyRow.GetProperty("continuousListening").GetBoolean());
            Assert.True(legacyRow.GetProperty("requireAgentName").GetBoolean());
            Assert.Equal(500, legacyRow.GetProperty("endSilenceMs").GetInt32());
            var enabledRegistration = Assert.Single(await store.ReadEnabledAsync(owner.Id, token));
            Assert.True(enabledRegistration.ContinuousListening);
            Assert.True(enabledRegistration.RequireAgentName);
            Assert.Equal(500, enabledRegistration.EndSilenceMs);

            using var optedOut = await ownerClient.PutAsJsonAsync($"/api/devices/voice/{id}", edit with
            {
                ExpectedRevision = legacyRow.GetProperty("revision").GetGuid(),
                ContinuousListening = false,
                EndSilenceMs = 5000,
            }, token);
            Assert.Equal(HttpStatusCode.OK, optedOut.StatusCode);
            var optedOutRow = await optedOut.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.False(optedOutRow.GetProperty("continuousListening").GetBoolean());
            Assert.False(optedOutRow.GetProperty("requireAgentName").GetBoolean());
            Assert.Equal(5000, optedOutRow.GetProperty("endSilenceMs").GetInt32());

            var finalRevision = optedOutRow.GetProperty("revision").GetGuid();
            using var removed = await ownerClient.DeleteAsync($"/api/devices/voice/{id}?expectedRevision={finalRevision}", token);
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            Assert.Equal(conversation.Id, Assert.Single((await ownerClient.GetFromJsonAsync<EsphomeVoiceConversation[]>(choices, token))!).Id);
            using var recreated = await ownerClient.PostAsJsonAsync("/api/devices/voice", create, token);
            Assert.Equal(HttpStatusCode.Created, recreated.StatusCode);
            using var deleted = await ownerClient.DeleteAsync($"/api/conversations/{conversation.Id}", token);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Empty(await store.ListAsync(owner.Id, token));

            async Task<Guid> NewConversation(string title)
            {
                using var response = await ownerClient.PostAsJsonAsync($"/api/agents/{conversation.AgentId}/conversations", new { title }, token);
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetGuid();
            }
        }

        void Configure(IServiceCollection services)
        {
            services.RemoveAll<EsphomeVoiceStore>();
            services.AddSingleton(store);
        }
    }
}
