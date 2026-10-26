using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The language_pack_installations table is installation-wide: every case lives in this one
// class (run sequentially) and leaves the table empty, so no other test sees language tools.
public sealed class LanguagePackPostgreSqlTests
{
    private static string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;

    private static async Task<CurrentUser> InitializeAsync() =>
        await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(ConnectionString,
            $"language-packs-{Guid.NewGuid():N}", "Language packs"), CancellationToken.None);

    private static async Task ClearAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM language_pack_installations", connection);
        await command.ExecuteNonQueryAsync();
    }

    [PostgreSqlFact]
    public async Task OperationsAreAdmittedOnceAndStartupReconcilesWithThePublishedIndex()
    {
        var user = await InitializeAsync();
        var store = new LanguagePackStore(ConnectionString);
        var token = TestContext.Current.CancellationToken;
        try
        {
            await ClearAsync();
            Assert.False(await LanguagePackStore.AnyInstalledAsync(ConnectionString, token));
            var first = Guid.NewGuid();
            Assert.True(await store.BeginAsync("alpha", "install", "1", first, user.Id, token));
            Assert.False(await store.BeginAsync("alpha", "uninstall", "1", Guid.NewGuid(), user.Id, token));
            await store.CompleteInstallAsync("alpha", first, "1", new string('a', 64), token);
            Assert.True(await LanguagePackStore.AnyInstalledAsync(ConnectionString, token));
            Assert.Equal(HarnessToolCatalog.ForConversation(false, false, languageTools: true),
                await ConversationToolCatalog.ResolveAsync(false, ConnectionString, user.Id, Guid.NewGuid(), token));

            // A failed upgrade keeps the published version and records the error.
            var upgrade = Guid.NewGuid();
            Assert.True(await store.BeginAsync("alpha", "install", "2", upgrade, user.Id, token));
            await store.FailAsync("alpha", upgrade, "sha256 mismatch", token);
            var row = Assert.Single(await store.ListAsync(token));
            Assert.Equal(("1", null, "sha256 mismatch"), (row.ActiveVersion, row.Operation, row.LastError));

            // Restart: an interrupted operation ends with an error; the index (commit point) wins.
            Assert.True(await store.BeginAsync("alpha", "install", "3", Guid.NewGuid(), user.Id, token));
            Assert.True(await store.BeginAsync("beta", "install", "1", Guid.NewGuid(), user.Id, token));
            await store.ReconcileAsync([new LanguagePackIndexEntry("alpha", "3", new string('b', 64), "3-fixture")], ["gamma 1: published manifest does not match the index"], token);
            var rows = (await store.ListAsync(token)).ToDictionary(item => item.PackId);
            Assert.Equal(("3", null), (rows["alpha"].ActiveVersion, rows["alpha"].Operation));
            Assert.Contains("interrupted by a server restart", rows["beta"].LastError);
            Assert.Null(rows["beta"].ActiveVersion);
            Assert.Contains("failed verification", rows["gamma"].LastError);

            await store.ReconcileAsync([], [], token);
            Assert.False(await LanguagePackStore.AnyInstalledAsync(ConnectionString, token));
        }
        finally
        {
            await ClearAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, user.Id);
        }
    }

    private sealed class ArtifactHandler(byte[] archive, bool corrupt) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(corrupt ? archive.Select(value => (byte)~value).ToArray() : archive)
            });
    }

    private static (LanguagePackManifest Manifest, byte[] Bytes, byte[] Archive) FakePack()
    {
        var archive = LanguagePackInstallTests.Tar(tar => LanguagePackInstallTests.File(tar, "package/fake-lsp-server.mjs", "// fake\n"));
        var manifest = LanguagePackTestKit.Manifest(id: "fake");
        var artifact = manifest["components"]![0]!["artifact"]!;
        artifact["bytes"] = archive.Length;
        artifact["sha256"] = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        artifact["strip_prefix"] = "package/";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        return (LanguagePackManifest.Parse(bytes), bytes, archive);
    }

    private static async Task<JsonObject> WaitAsync(HttpClient client, Func<JsonObject, bool> done)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var list = (await client.GetFromJsonAsync<JsonObject>("/api/language-packs"))!;
            var pack = list["packs"]!.AsArray().Single()!.AsObject();
            if (done(pack)) return list;
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException("Language-pack operation did not settle.");
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheApiInstallsReportsAndUninstallsPacksAndRecordsFailures(bool corrupt)
    {
        var user = await InitializeAsync();
        var tools = Directory.CreateTempSubdirectory("harness-tools-api-");
        var (manifest, bytes, archive) = FakePack();
        var installer = new LanguagePackInstaller(new LanguagePackFiles(tools.FullName),
            new LanguagePackDownloader(new HttpMessageInvoker(new ArtifactHandler(archive, corrupt))));
        try
        {
            await ClearAsync();
            await using var factory = new DatabaseApplicationFactory(ConnectionString, user, configureServices: services =>
            {
                services.RemoveAll<LanguagePackCatalog>();
                services.AddSingleton(new LanguagePackCatalog([(manifest, bytes)]));
                services.RemoveAll<LanguagePackInstaller>();
                services.AddSingleton(installer);
            });
            using var client = factory.CreateClient();
            var manager = factory.Services.GetRequiredService<LanguagePackManager>();
            // The factory removes hosted services; the schema was initialized above.
            factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
            await manager.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                var initial = (await client.GetFromJsonAsync<JsonObject>("/api/language-packs"))!;
                Assert.True(initial["toolsVolume"]!["available"]!.GetValue<bool>());
                var listed = initial["packs"]!.AsArray().Single()!;
                Assert.Null(listed["installed"]);
                Assert.Equal("MIT", listed["components"]![0]!["licence"]!.GetValue<string>());
                Assert.Equal(archive.Length, listed["downloadBytes"]!.GetValue<long>());

                using (var badBody = await client.PostAsync("/api/language-packs/fake/install", new StringContent("{\"version\":\"9\"}",
                           System.Text.Encoding.UTF8, "application/json")))
                    Assert.Equal(HttpStatusCode.BadRequest, badBody.StatusCode);
                using (var unknown = await client.PostAsJsonAsync("/api/language-packs/other/install", new { }))
                    Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
                using (var accepted = await client.PostAsJsonAsync("/api/language-packs/fake/install", new { }))
                {
                    Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
                    var operation = (await accepted.Content.ReadFromJsonAsync<JsonObject>())!["operation"];
                    Assert.True(operation is null || operation["kind"]!.GetValue<string>() == "install");
                }
                var settled = await WaitAsync(client, pack => pack["operation"] is null);
                var pack = settled["packs"]![0]!;
                if (corrupt)
                {
                    Assert.Null(pack["installed"]);
                    Assert.Contains("sha256", pack["lastError"]!["message"]!.GetValue<string>());
                    Assert.False(await LanguagePackStore.AnyInstalledAsync(ConnectionString, TestContext.Current.CancellationToken));
                    Assert.Empty(installer.Files.ReadIndex());
                    using var notInstalled = await client.DeleteAsync("/api/language-packs/fake");
                    Assert.Equal(HttpStatusCode.NotFound, notInstalled.StatusCode);
                    return;
                }
                Assert.Equal((manifest.Version, true), (pack["installed"]!["version"]!.GetValue<string>(), pack["installed"]!["current"]!.GetValue<bool>()));
                Assert.Null(pack["lastError"]);
                Assert.Equal("fake", Assert.Single(manager.Installed).Id);
                Assert.True(await LanguagePackStore.AnyInstalledAsync(ConnectionString, TestContext.Current.CancellationToken));
                using (var again = await client.PostAsJsonAsync("/api/language-packs/fake/install", new { }))
                {
                    Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
                    Assert.Equal("already_installed", (await again.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
                }
                using (var removal = await client.DeleteAsync("/api/language-packs/fake"))
                    Assert.Equal(HttpStatusCode.Accepted, removal.StatusCode);
                await WaitAsync(client, item => item["operation"] is null && item["installed"] is null);
                Assert.Empty(manager.Installed);
                Assert.False(Directory.Exists(Path.Combine(tools.FullName, "packs", "fake")));
                Assert.False(await LanguagePackStore.AnyInstalledAsync(ConnectionString, TestContext.Current.CancellationToken));

                // The runtime endpoint reports an unavailable sidecar instead of failing.
                var runtime = (await client.GetFromJsonAsync<JsonObject>("/api/language-packs/runtime"))!;
                Assert.Equal("unavailable", runtime["status"]!.GetValue<string>());
            }
            finally
            {
                await manager.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            await ClearAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, user.Id);
            LanguagePackFiles.DeleteTree(tools.FullName);
        }
    }

    [PostgreSqlFact]
    public async Task RecoveryRecordsInterruptedOperationsAndRemovesAbandonedStages()
    {
        var user = await InitializeAsync();
        var tools = Directory.CreateTempSubdirectory("harness-tools-recovery-");
        var store = new LanguagePackStore(ConnectionString);
        try
        {
            await ClearAsync();
            var files = new LanguagePackFiles(tools.FullName);
            var published = LanguagePackTestKit.Publish(tools.FullName, LanguagePackTestKit.Manifest(id: "kept"));
            Directory.CreateDirectory(Path.Combine(files.StagingDirectory, "interrupted", "pack"));
            Assert.True(await store.BeginAsync("other", "install", "1", Guid.NewGuid(), user.Id, CancellationToken.None));
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            var manager = new LanguagePackManager(new LanguagePackCatalog([]), new LanguagePackInstaller(files,
                new LanguagePackDownloader(new HttpMessageInvoker(new ArtifactHandler([], false)))), store, readiness,
                NullLogger<LanguagePackManager>.Instance, TimeProvider.System);
            await manager.StartAsync(CancellationToken.None);
            await manager.WaitRecoveredAsync(TestContext.Current.CancellationToken);
            await manager.StopAsync(CancellationToken.None);
            Assert.Equal("kept", Assert.Single(manager.Installed).Id);
            Assert.Empty(Directory.EnumerateFileSystemEntries(files.StagingDirectory));
            var rows = (await store.ListAsync(CancellationToken.None)).ToDictionary(row => row.PackId);
            Assert.Equal(published.Version, rows["kept"].ActiveVersion);
            Assert.Contains("interrupted", rows["other"].LastError);
        }
        finally
        {
            await ClearAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, user.Id);
            LanguagePackFiles.DeleteTree(tools.FullName);
        }
    }
}
