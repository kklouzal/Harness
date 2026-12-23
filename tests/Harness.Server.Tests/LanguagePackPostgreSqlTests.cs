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
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(ConnectionString,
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
            await store.CompleteInstallAsync("alpha", first, Manifest("alpha", "1"), token);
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
            await store.ReconcileAsync([new InstalledLanguagePack(Manifest("alpha", "3"), "/unused")], ["gamma 1: published manifest does not match the index"], token);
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

    private static LanguagePackManifest Manifest(string id, string version) =>
        LanguagePackManifest.Parse(JsonSerializer.SerializeToUtf8Bytes(LanguagePackTestKit.Manifest(id: id, version: version)));

    private sealed class ArtifactHandler(byte[] archive, bool corrupt) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(corrupt ? archive.Select(value => (byte)~value).ToArray() : archive)
            });
    }

    private static (LanguagePackManifest Manifest, byte[] Bytes, byte[] Archive) FakePack(int? idleMinutes = null)
    {
        var archive = LanguagePackInstallTests.Tar(tar => LanguagePackInstallTests.File(tar, "package/fake-lsp-server.mjs", "// fake\n"));
        var manifest = LanguagePackTestKit.Manifest(id: "fake");
        if (idleMinutes is not null) manifest["language_server"]!["idle_timeout_minutes"] = idleMinutes;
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
        // The idle grace is reported per pack: the manifest's, or null for the runtime default.
        var (manifest, bytes, archive) = FakePack(idleMinutes: corrupt ? null : 90);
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
                Assert.Equal(corrupt ? null : 5_400, listed["idleSeconds"]?.GetValue<int>());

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
                Assert.Equal(5_400, pack["idleSeconds"]!.GetValue<int>());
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

    /// <summary>Fails the install (corrupt bytes) after damaging the index, as a failing tools volume would, while <c>Damage</c> is set.</summary>
    private sealed class DamagingHandler(byte[] archive, string indexPath) : HttpMessageHandler
    {
        internal volatile bool Damage = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var damage = Damage;
            if (damage) File.WriteAllText(indexPath, "{");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(damage ? archive.Select(value => (byte)~value).ToArray() : archive)
            });
        }
    }

    [PostgreSqlFact]
    public async Task AnIndexUnreadableAfterAFailedOperationIsReadAgainByTheNextInstall()
    {
        var user = await InitializeAsync();
        var tools = Directory.CreateTempSubdirectory("harness-tools-index-");
        var store = new LanguagePackStore(ConnectionString);
        var token = TestContext.Current.CancellationToken;
        try
        {
            await ClearAsync();
            var files = new LanguagePackFiles(tools.FullName);
            var (manifest, bytes, archive) = FakePack();
            var handler = new DamagingHandler(archive, files.IndexPath);
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            var manager = new LanguagePackManager(new LanguagePackCatalog([(manifest, bytes)]),
                new LanguagePackInstaller(files, new LanguagePackDownloader(new HttpMessageInvoker(handler))), store, readiness,
                NullLogger<LanguagePackManager>.Instance, TimeProvider.System);
            await manager.StartAsync(CancellationToken.None);
            try
            {
                await manager.WaitRecoveredAsync(token);
                Assert.Null(manager.VolumeError);
                async Task SettleAsync()
                {
                    for (var attempt = 0; attempt < 200 && manager.Progress("fake") is not null; attempt++) await Task.Delay(50, token);
                    Assert.Null(manager.Progress("fake"));
                }
                Assert.Equal("accepted", await manager.RequestInstallAsync("fake", user.Id, token));
                await SettleAsync();
                Assert.Contains("could not be read after a failed operation", manager.VolumeError);
                // Still unreadable: refused with the reason.
                Assert.Equal("tools_volume_unavailable", await manager.RequestInstallAsync("fake", user.Id, token));
                // Repaired (without a restart): the next request reads it again and proceeds.
                files.ReplaceIndex([]);
                handler.Damage = false;
                Assert.Equal("accepted", await manager.RequestInstallAsync("fake", user.Id, token));
                Assert.Null(manager.VolumeError);
                await SettleAsync();
                Assert.Equal("fake", Assert.Single(manager.Installed).Id);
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

    // Project language settings end to end: creation with a pack selection, format switch and the
    // packs' default ignores in the initial commit; updates; and the coding overlay's toolchain notes.
    [PostgreSqlFact]
    public async Task ProjectsCarryLanguageSettingsDefaultIgnoresAndOverlayNotes()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        var user = await InitializeAsync();
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-language-projects-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var tools = Directory.CreateTempSubdirectory("harness-tools-projects-");
        var manifest = LanguagePackTestKit.Manifest(id: "fake");
        manifest["default_ignores"] = new JsonArray("build/", "*.o");
        manifest["notes"] = "Run the fake build with make.";
        LanguagePackTestKit.Publish(tools.FullName, manifest);
        var token = TestContext.Current.CancellationToken;
        try
        {
            await ClearAsync();
            await using var factory = new DatabaseApplicationFactory(ConnectionString, user, root, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(root))));
                services.RemoveAll<LanguagePackInstaller>();
                services.AddSingleton(new LanguagePackInstaller(new LanguagePackFiles(tools.FullName),
                    new LanguagePackDownloader(new HttpMessageInvoker(new ArtifactHandler([], false)))));
            });
            using var client = factory.CreateClient();
            factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
            var manager = factory.Services.GetRequiredService<LanguagePackManager>();
            await manager.StartAsync(token);
            await manager.WaitRecoveredAsync(token);
            Assert.Equal("fake", Assert.Single(manager.Installed).Id);
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Coder", systemPrompt = "Code." }, token);
            var agent = (await agentResponse.Content.ReadFromJsonAsync<JsonObject>(token))!["id"]!.GetValue<Guid>();

            using (var unknown = await client.PostAsJsonAsync("/api/projects", new
            {
                name = "Bad",
                defaultAgentId = agent,
                language = new { packs = new[] { "nope" }, formatOnEdit = (bool?)null }
            }, token))
                Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
            using (var clone = await client.PostAsJsonAsync("/api/projects", new
            {
                name = "Clone",
                defaultAgentId = agent,
                addDefaultIgnores = true,
                clone = new { url = "https://github.com/example/example" }
            }, token))
                Assert.Equal(HttpStatusCode.BadRequest, clone.StatusCode);

            using var created = await client.PostAsJsonAsync("/api/projects", new
            {
                name = "Languages",
                defaultAgentId = agent,
                addDefaultIgnores = true,
                language = new { packs = new[] { "fake" }, formatOnEdit = true }
            }, token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var project = (await created.Content.ReadFromJsonAsync<JsonObject>(token))!["project"]!;
            var projectId = project["id"]!.GetValue<Guid>();
            Assert.Equal(["fake"], project["language"]!["packs"]!.AsArray().Select(item => item!.GetValue<string>()));
            Assert.True(project["language"]!["formatOnEdit"]!.GetValue<bool>());
            using (var ignore = await client.GetAsync($"/api/projects/{projectId}/file?path=.gitignore&ref=main", token))
            {
                Assert.Equal(HttpStatusCode.OK, ignore.StatusCode);
                var text = await ignore.Content.ReadAsStringAsync(token);
                Assert.Contains("build/", text);
                Assert.Contains("*.o", text);
            }
            var stored = await factory.Services.GetRequiredService<CodingStore>().GetLanguageSettingsAsync(user.Id, projectId, token);
            Assert.Equal(["fake"], stored!.Packs);
            Assert.True(stored.FormatOnEdit);

            // Imports extend the imported .gitignore, adding only the missing patterns.
            var source = Path.Combine(root, WorkspaceSettings.UsersDirectory, user.Id.ToString("D"), agent.ToString("D"), "app");
            Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, ".gitignore"), "*.o", token);
            using (var imported = await client.PostAsJsonAsync("/api/projects", new
            {
                name = "Imported",
                defaultAgentId = agent,
                addDefaultIgnores = true,
                import = new { agentId = agent, path = "app" }
            }, token))
            {
                Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
                var importedId = (await imported.Content.ReadFromJsonAsync<JsonObject>(token))!["project"]!["id"]!.GetValue<Guid>();
                var file = (await client.GetFromJsonAsync<JsonObject>($"/api/projects/{importedId}/file?path=.gitignore&ref=main", token))!;
                Assert.Equal("*.o\n# Language packs (fake)\nbuild/\n", file["content"]!.GetValue<string>());
                Assert.Equal("*.o", await File.ReadAllTextAsync(Path.Combine(source, ".gitignore"), token)); // the source is untouched
            }

            // The overlay of a conversation in the project carries the pack's notes.
            using var conversation = await client.PostAsJsonAsync($"/api/projects/{projectId}/conversations", new { title = "Build" }, token);
            Assert.Equal(HttpStatusCode.Created, conversation.StatusCode);
            var conversationId = (await conversation.Content.ReadFromJsonAsync<JsonObject>(token))!["conversation"]!["conversationId"]!.GetValue<Guid>();
            await using (var connection = new NpgsqlConnection(ConnectionString))
            {
                await connection.OpenAsync(token);
                var overlay = await CodingOverlay.LoadAsync(connection, null, conversationId, null, token);
                Assert.Contains("- Fake: Run the fake build with make.", CodingOverlay.Block(overlay!));
            }

            // Updating to "no packs" removes the notes; absent language leaves the settings unchanged.
            var revision = project["revision"]!.GetValue<long>();
            using (var update = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
            {
                revision,
                name = "Languages",
                defaultAgentId = agent,
                language = new { packs = Array.Empty<string>(), formatOnEdit = false }
            }, token))
            {
                Assert.Equal(HttpStatusCode.OK, update.StatusCode);
                var updated = (await update.Content.ReadFromJsonAsync<JsonObject>(token))!;
                Assert.Empty(updated["language"]!["packs"]!.AsArray());
                Assert.False(updated["language"]!["formatOnEdit"]!.GetValue<bool>());
                revision = updated["revision"]!.GetValue<long>();
            }
            using (var keep = await client.PutAsJsonAsync($"/api/projects/{projectId}", new { revision, name = "Languages", defaultAgentId = agent }, token))
            {
                var kept = (await keep.Content.ReadFromJsonAsync<JsonObject>(token))!;
                Assert.False(kept["language"]!["formatOnEdit"]!.GetValue<bool>());
                revision = kept["revision"]!.GetValue<long>();
            }

            // A saved pack this server no longer offers does not block unrelated saves that send the
            // selection back unchanged (as the web's settings and SMB credential forms do); a newly
            // selected unknown pack is still refused, and the stale one can be deselected.
            await using (var connection = new NpgsqlConnection(ConnectionString))
            {
                await connection.OpenAsync(token);
                await using var stale = new NpgsqlCommand(
                    "UPDATE projects SET language_packs = ARRAY['fake','retired'] WHERE id = @id;", connection);
                stale.Parameters.AddWithValue("id", projectId);
                Assert.Equal(1, await stale.ExecuteNonQueryAsync(token));
            }
            async Task<(HttpStatusCode Status, JsonObject? Body)> SaveAsync(string name, string[] selection)
            {
                using var response = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
                {
                    revision,
                    name,
                    defaultAgentId = agent,
                    language = new { packs = selection, formatOnEdit = false }
                }, token);
                var body = await response.Content.ReadFromJsonAsync<JsonObject>(token);
                if (response.IsSuccessStatusCode) revision = body!["revision"]!.GetValue<long>();
                return (response.StatusCode, body);
            }
            var renamed = await SaveAsync("Languages renamed", ["fake", "retired"]);
            Assert.Equal(HttpStatusCode.OK, renamed.Status);
            Assert.Equal(["fake", "retired"], renamed.Body!["language"]!["packs"]!.AsArray().Select(item => item!.GetValue<string>()));
            Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync("Languages renamed", ["fake", "retired", "nope"])).Status);
            var deselected = await SaveAsync("Languages renamed", ["fake"]);
            Assert.Equal(HttpStatusCode.OK, deselected.Status);
            Assert.Equal(["fake"], deselected.Body!["language"]!["packs"]!.AsArray().Select(item => item!.GetValue<string>()));
            Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync("Languages renamed", ["fake", "retired"])).Status);
            Assert.Equal(HttpStatusCode.OK, (await SaveAsync("Languages renamed", [])).Status);
            await using (var connection = new NpgsqlConnection(ConnectionString))
            {
                await connection.OpenAsync(token);
                var overlay = await CodingOverlay.LoadAsync(connection, null, conversationId, null, token);
                Assert.DoesNotContain("Language packs here", CodingOverlay.Block(overlay!));
            }
            await manager.StopAsync(CancellationToken.None);
        }
        finally
        {
            await ClearAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, user.Id);
            LanguagePackFiles.DeleteTree(tools.FullName);
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
