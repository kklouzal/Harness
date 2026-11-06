using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// SSH keys and hosts in PostgreSQL under the restricted role (docs/design/ssh-implementation.md section 3 and 6).
public sealed class SshPostgreSqlTests
{
    private static string Cs => PostgreSqlFactAttribute.ConnectionString!;

    // The tool catalog's read, in the owner's transaction as a run's catalog refresh makes it.
    private static async Task<bool> HasEnabledHostsAsync(Guid owner)
    {
        await using var scope = await OwnerDb.ScopeAsync(Cs, owner, Token);
        return await SshStore.HasEnabledHostsAsync(scope.Connection, scope.Transaction, owner, Token);
    }
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<CurrentUser> OwnerAsync(string key) =>
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Cs, $"ssh-{key}-{Guid.NewGuid():N}", key));

    private static async Task<SshKeyRecord> KeyAsync(SshStore store, Guid owner, string name)
    {
        var (_, publicKey) = SshKeys.Generate(SshKeys.GenerateEd25519);
        return await store.CreateKeyAsync(owner, Guid.NewGuid(), name, publicKey, RandomNumberGenerator.GetBytes(64), "generated", Token);
    }

    private static SshHostInput Host(string name, Guid key, string address = "172.16.8.1", int port = 22) =>
        new(name, address, port, "admin", key, "routeros", ["Mikrotik", "core", "core"], "Core router.", true);

    [PostgreSqlFact]
    public async Task KeysAndHostsAreEachOwnersOwn()
    {
        var alice = await OwnerAsync("alice");
        var bob = await OwnerAsync("bob");
        var store = new SshStore(Cs);
        try
        {
            var key = await KeyAsync(store, alice.Id, "Fleet");
            var host = await store.CreateHostAsync(alice.Id, Guid.NewGuid(), Host("Core-Router", key.Id), Token);
            Assert.Equal("core-router", host.Name);
            Assert.Equal(["mikrotik", "core"], host.Tags);
            Assert.Equal(SshHostStates.NotPinned, host.State);

            Assert.Empty(await store.ListKeysAsync(bob.Id, Token));
            Assert.Empty(await store.ListHostsAsync(bob.Id, Token));
            Assert.Null(await store.ReadHostAsync(bob.Id, host.Id, Token));
            Assert.Null(await store.ReadKeyCiphertextAsync(bob.Id, key.Id, Token));
            Assert.False(await store.DeleteKeyAsync(bob.Id, key.Id, Token));
            Assert.False(await store.DeleteHostAsync(bob.Id, host.Id, Token));
            Assert.False(await HasEnabledHostsAsync(bob.Id));
            Assert.True(await HasEnabledHostsAsync(alice.Id));
            // Another owner's key cannot be named by ID.
            var stolen = await Assert.ThrowsAsync<SshStoreException>(() => store.CreateHostAsync(bob.Id, Guid.NewGuid(), Host("mine", key.Id), Token));
            Assert.Equal(("invalid_host", "keyId"), (stolen.Code, stolen.Field));
            // The same name is free for another owner.
            var bobKey = await KeyAsync(store, bob.Id, "Fleet");
            await store.CreateHostAsync(bob.Id, Guid.NewGuid(), Host("core-router", bobKey.Id), Token);

            Assert.Equal(["core-router"], (await store.ListKeysAsync(alice.Id, Token)).Single().Hosts);
        }
        finally { await PostgresTestSupport.DeleteUsers(Cs, alice.Id, bob.Id); }
    }

    [PostgreSqlFact]
    public async Task NamesKeyUseRevisionsAndPinsFollowTheirRules()
    {
        var owner = await OwnerAsync("rules");
        var store = new SshStore(Cs);
        try
        {
            var key = await KeyAsync(store, owner.Id, "Fleet");
            Assert.Equal("name_taken", (await Assert.ThrowsAsync<SshStoreException>(() => KeyAsync(store, owner.Id, "FLEET"))).Code);
            var host = await store.CreateHostAsync(owner.Id, Guid.NewGuid(), Host("r1", key.Id), Token);
            Assert.Equal("name_taken", (await Assert.ThrowsAsync<SshStoreException>(() =>
                store.CreateHostAsync(owner.Id, Guid.NewGuid(), Host("r1", key.Id), Token))).Code);
            Assert.Equal(("invalid_host", "address"), await RefusalAsync(() => store.CreateHostAsync(owner.Id, Guid.NewGuid(), Host("r2", key.Id, "bad host"), Token)));
            Assert.Equal(("invalid_host", "port"), await RefusalAsync(() => store.CreateHostAsync(owner.Id, Guid.NewGuid(), Host("r2", key.Id, port: 0), Token)));
            Assert.Equal(("invalid_host", "name"), await RefusalAsync(() => store.CreateHostAsync(owner.Id, Guid.NewGuid(), Host("-r2", key.Id), Token)));

            var inUse = await Assert.ThrowsAsync<SshStoreException>(() => store.DeleteKeyAsync(owner.Id, key.Id, Token));
            Assert.Equal("key_in_use", inUse.Code);
            Assert.Contains("r1", inUse.Message);

            byte[] blob = [1, 2, 3];
            var fingerprint = SshKeys.Fingerprint(blob);
            Assert.True(await store.PinAsync(owner.Id, host.Id, "172.16.8.1", 22, "ssh-ed25519", blob, fingerprint, Token));
            var pinned = (await store.ReadHostAsync(owner.Id, host.Id, Token))!;
            Assert.Equal(SshHostStates.Ready, pinned.State);
            // A pin for an address the host no longer names is refused.
            Assert.False(await store.PinAsync(owner.Id, host.Id, "172.16.8.2", 22, "ssh-ed25519", blob, fingerprint, Token));

            Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<SshStoreException>(() =>
                store.UpdateHostAsync(owner.Id, host.Id, host.Revision, Host("r1", key.Id), Token))).Code);
            // Notes and tags keep the pin; a new address clears it.
            var edited = (await store.UpdateHostAsync(owner.Id, host.Id, pinned.Revision, Host("r1", key.Id) with { Notes = "Edited." }, Token))!;
            Assert.NotNull(edited.Pin);
            var moved = (await store.UpdateHostAsync(owner.Id, host.Id, edited.Revision, Host("r1", key.Id, "172.16.8.9"), Token))!;
            Assert.Null(moved.Pin);
            Assert.Equal(SshHostStates.NotPinned, moved.State);

            // A mismatch is recorded only against the pin it contradicts.
            Assert.True(await store.PinAsync(owner.Id, host.Id, "172.16.8.9", 22, "ssh-ed25519", blob, fingerprint, Token));
            var other = SshKeys.Fingerprint([9]);
            await store.RecordOutcomeAsync(owner.Id, host.Id, SshStatuses.HostKeyChanged, SshKeys.Fingerprint([7]), other, Token);
            Assert.Null((await store.ReadHostAsync(owner.Id, host.Id, Token))!.MismatchFingerprint);
            await store.RecordOutcomeAsync(owner.Id, host.Id, SshStatuses.HostKeyChanged, fingerprint, other, Token);
            Assert.Equal(other, (await store.ReadHostAsync(owner.Id, host.Id, Token))!.MismatchFingerprint);

            Assert.True(await store.DeleteHostAsync(owner.Id, host.Id, Token));
            Assert.True(await store.DeleteKeyAsync(owner.Id, key.Id, Token));
        }
        finally { await PostgresTestSupport.DeleteUsers(Cs, owner.Id); }
    }

    private static async Task<(string, string?)> RefusalAsync(Func<Task> action)
    {
        var refusal = await Assert.ThrowsAsync<SshStoreException>(action);
        return (refusal.Code, refusal.Field);
    }

    [PostgreSqlFact]
    public async Task TheDevicesApiNeverReturnsPrivateKeysAndRunsTheTestFlow()
    {
        Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
        var owner = await OwnerAsync("api");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        try
        {
            await using var factory = new DatabaseApplicationFactory(Cs, owner, configureServices: services =>
            {
                services.RemoveAll<CredentialProtector>();
                services.AddSingleton(new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
            });
            using var client = factory.CreateClient();

            using var created = await client.PostAsJsonAsync("/api/devices/ssh/keys", new { name = "Fleet", generate = new { algorithm = "ed25519" } }, Token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var key = await created.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.False(key.TryGetProperty("privateKey", out _));
            await server.AuthorizeAsync(key.GetProperty("publicKey").GetString()!);

            using var bad = await client.PostAsJsonAsync("/api/devices/ssh/keys", new { name = "Bad", import = new { privateKey = "nope" } }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Equal("key_invalid", (await bad.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("code").GetString());

            using var hostCreated = await client.PostAsJsonAsync("/api/devices/ssh/hosts", new
            {
                name = "lab",
                address = "127.0.0.1",
                port = server.Port,
                username = server.User,
                keyId = key.GetProperty("id").GetGuid(),
                platform = "linux",
                tags = new[] { "lab" },
                notes = "",
                enabled = true
            }, Token);
            Assert.Equal(HttpStatusCode.Created, hostCreated.StatusCode);
            var hostId = (await hostCreated.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();

            // The page's first Test sends no body at all.
            using var first = await client.PostAsync($"/api/devices/ssh/hosts/{hostId}/test", null, Token);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var probe = await first.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal(SshStatuses.HostKeyUnconfirmed, probe.GetProperty("status").GetString());
            var fingerprint = probe.GetProperty("hostKey").GetProperty("fingerprint").GetString();
            Assert.Equal(await server.FingerprintAsync(), fingerprint);

            using var accepted = await client.PostAsJsonAsync($"/api/devices/ssh/hosts/{hostId}/test", new { acceptFingerprint = fingerprint }, Token);
            var result = await accepted.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal("ok", result.GetProperty("auth").GetString());
            Assert.Equal("ready", result.GetProperty("host").GetProperty("state").GetString());

            using var list = await client.GetAsync("/api/devices/ssh", Token);
            var text = await list.Content.ReadAsStringAsync(Token);
            Assert.DoesNotContain("PRIVATE KEY", text);
            var listed = JsonDocument.Parse(text).RootElement;
            Assert.True(listed.GetProperty("available").GetBoolean());
            Assert.Equal(fingerprint, listed.GetProperty("hosts")[0].GetProperty("hostKey").GetProperty("fingerprint").GetString());

            using var inUse = await client.DeleteAsync($"/api/devices/ssh/keys/{key.GetProperty("id").GetGuid()}", Token);
            Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
            Assert.Equal("lab", (await inUse.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("detail").GetProperty("hosts")[0].GetString());

            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var audit = new NpgsqlCommand("SELECT array_agg(action ORDER BY id) FROM account_audit_events WHERE actor_user_id=@owner AND action LIKE 'ssh.%'", connection);
            audit.Parameters.AddWithValue("owner", owner.Id);
            Assert.Equal(["ssh.key.create", "ssh.host.create", "ssh.host.pin"], (string[])(await audit.ExecuteScalarAsync(Token))!);
        }
        finally { await PostgresTestSupport.DeleteUsers(Cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task WithoutTheCredentialKeyKeysAreRefusedAndTheReasonShown()
    {
        var owner = await OwnerAsync("nokey");
        try
        {
            await using var factory = new DatabaseApplicationFactory(Cs, owner);
            using var client = factory.CreateClient();
            using var list = await client.GetAsync("/api/devices/ssh", Token);
            var view = await list.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.False(view.GetProperty("available").GetBoolean());
            Assert.Contains("credential key", view.GetProperty("unavailableReason").GetString());
            using var created = await client.PostAsJsonAsync("/api/devices/ssh/keys", new { name = "Fleet", generate = new { algorithm = "ed25519" } }, Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, created.StatusCode);
            Assert.Equal("credential_storage_unavailable", (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("code").GetString());
        }
        finally { await PostgresTestSupport.DeleteUsers(Cs, owner.Id); }
    }
}
