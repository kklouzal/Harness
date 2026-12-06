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
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var token = TestContext.Current.CancellationToken;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"voice-owner-{Guid.NewGuid():N}", "Voice owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"voice-other-{Guid.NewGuid():N}", "Other"));
        var material = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var key = new CredentialProtector(new byte[32]);
        using var changes = new EsphomeVoiceChangeSignal();
        var store = new EsphomeVoiceStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = cs,
            ["VoiceDevices:AllowedNetworks"] = "192.168.241.201/32",
        }).Build(), key, changes);
        try
        {
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
                UPDATE users SET role='User' WHERE id=@owner OR id=@other
                """, ("owner", owner.Id), ("other", other.Id));
            await using var ownerApp = new DatabaseApplicationFactory(cs, owner with { Role = AccountRoles.User }, configureServices: Configure);
            await using var otherApp = new DatabaseApplicationFactory(cs, other with { Role = AccountRoles.User }, configureServices: Configure);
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

            using var deleted = await ownerClient.DeleteAsync($"/api/conversations/{conversation.Id}", token);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Empty(await store.ListAsync(owner.Id, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id, other.Id); }

        void Configure(IServiceCollection services)
        {
            services.RemoveAll<EsphomeVoiceStore>();
            services.AddSingleton(store);
        }
    }
}
