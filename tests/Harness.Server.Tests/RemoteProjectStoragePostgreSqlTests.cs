using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using Harness.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Remote (NFS/SMB) projects through the server code path against the test database and real
/// git: the storage helper is replaced by a fake whose "share" is a backing directory moved onto
/// the project path when mounted and back when unmounted, so content demonstrably lives on the
/// share. Real mounts are covered by scripts/test-storage-helper.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class RemoteProjectStoragePostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly GitCompatibilityReport SmbLike = new(true, null, true, false, false, true, true, true,
        new Dictionary<string, string> { ["core.symlinks"] = "true", ["core.filemode"] = "false", ["core.ignorecase"] = "true" },
        ["Executable bits are not stored: git ignores mode changes (core.filemode=false)."]);

    private sealed class ShareHelper(string workspaceRoot, string shares) : IStorageHelper
    {
        public Task<StorageOwnerRetirement> RetireOwnerAsync(Guid ownerId, CancellationToken cancellationToken) => Task.FromResult(new StorageOwnerRetirement(ownerId, 0));
        private readonly HashSet<Guid> _mounted = [];
        private readonly Dictionary<Guid, string> _sources = [];
        internal GitCompatibilityReport Report = SmbLike;
        internal bool Responsive = true;
        internal bool PrepopulateShare;
        // Projects with the same mount source share one backing directory (a retry on the same
        // share); otherwise every project has its own.
        internal bool ShareBySource;
        internal readonly HashSet<Guid> FailUnmount = [];
        internal List<string> Calls { get; } = [];
        internal SmbCredential? LastCredential;

        // The owner a project was last mounted for: the mount target is derived from both.
        private readonly Dictionary<Guid, Guid> _owners = [];
        internal string Target(Guid id) => Path.Combine(workspaceRoot, WorkspaceSettings.UsersDirectory, _owners[id].ToString("D"), ExecutionRootLayout.ProjectsDirectory, id.ToString("D"));
        internal string Share(Guid id) => Path.Combine(shares, _sources.TryGetValue(id, out var source)
            ? Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(source)) : id.ToString("D"));

        public Task<StorageMountStatus> MountAsync(Guid ownerId, Guid projectId, RemoteStorageSettings settings, SmbCredential? credential,
            CancellationToken cancellationToken)
        {
            var storage = RemoteStorageValidation.Validate(settings, credential);
            Calls.Add($"mount {storage.Source}");
            _owners[projectId] = ownerId;
            LastCredential = credential;
            if (ShareBySource) _sources[projectId] = storage.Source;
            if (!_mounted.Contains(projectId))
            {
                Directory.CreateDirectory(Share(projectId));
                if (PrepopulateShare) File.WriteAllText(Path.Combine(Share(projectId), "existing.txt"), "user data");
                Directory.CreateDirectory(Path.GetDirectoryName(Target(projectId))!);
                if (Directory.Exists(Target(projectId))) Directory.Delete(Target(projectId));
                Directory.Move(Share(projectId), Target(projectId));
                _mounted.Add(projectId);
            }
            return Task.FromResult(Status(projectId, true, storage.Source));
        }

        /// <summary>Set: every status read fails as an unreachable helper does.</summary>
        internal StorageHelperException? StatusFailure;

        public Task<StorageMountStatus> GetStatusAsync(Guid ownerId, Guid projectId, bool probe, CancellationToken cancellationToken) =>
            StatusFailure is { } failure ? Task.FromException<StorageMountStatus>(failure)
                : Task.FromResult(_mounted.Contains(projectId) ? Status(projectId, probe, null) : new(projectId, false, null, null, null, null, null));


        public Task<StorageUnmountResult> UnmountAsync(Guid ownerId, Guid projectId, bool force, bool removeMountPoint, CancellationToken cancellationToken)
        {
            Calls.Add($"unmount force={force} removeMountPoint={removeMountPoint}");
            if (FailUnmount.Contains(projectId)) throw new StorageHelperException("busy", "The share is busy.");
            var was = _mounted.Remove(projectId);
            if (was) Directory.Move(Target(projectId), Share(projectId));
            return Task.FromResult(new StorageUnmountResult(projectId, was, force, removeMountPoint, null));
        }

        public Task<GitCompatibilityReport> CheckGitCompatibilityAsync(Guid ownerId, Guid projectId, CancellationToken cancellationToken)
        {
            Calls.Add("compatibility");
            return Task.FromResult(Report);
        }

        private StorageMountStatus Status(Guid projectId, bool probe, string? source) =>
            new(projectId, true, "nfs4", source ?? "nas.lan:/exports/code", probe ? Responsive : null, 2,
                Responsive ? null : "The share did not answer a filesystem query within 5 s.");
    }

    private sealed class Harness : IAsyncDisposable
    {
        internal required CurrentUser Owner { get; init; }
        internal required DatabaseApplicationFactory Factory { get; init; }
        internal required HttpClient Client { get; init; }
        internal required string Root { get; init; }
        internal required ControlledClock Clock { get; init; }
        internal required ShareHelper Helper { get; init; }
        internal required string Credentials { get; init; }
        internal T Get<T>() where T : notnull => Factory.Services.GetRequiredService<T>();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(PostgreSqlFactAttribute.ConnectionString!, Owner.Id);
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

    private static async Task<Harness> StartAsync(string prefix)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{prefix}-{Guid.NewGuid():N}", "Remote storage fixture"));
        await ApproveAsync(owner.Id, ("nfs", "nas.lan", "/exports/code", ""), ("smb", "files.lan", "code", ""), ("smb", "files.lan", "users", ""));
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-remote-" + Guid.NewGuid().ToString("N"));
        var workspaces = Path.Combine(root, "workspaces");
        var credentials = Path.Combine(root, "credentials");
        Directory.CreateDirectory(workspaces);
        var clock = new ControlledClock(DateTimeOffset.UtcNow);
        var helper = new ShareHelper(workspaces, Path.Combine(root, "shares"));
        var factory = new DatabaseApplicationFactory(cs, owner, workspaces, services =>
        {
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(workspaces))));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.RemoveAll<IStorageHelper>();
            services.AddSingleton<IStorageHelper>(helper);
            services.RemoveAll<ProjectStorageCredentialStore>();
            services.AddSingleton(new ProjectStorageCredentialStore(credentials));
        });
        return new()
        {
            Owner = owner,
            Factory = factory,
            Client = factory.CreateClient(),
            Root = root,
            Clock = clock,
            Helper = helper,
            Credentials = credentials
        };
    }

    // The fixture's approved roots, seeded as rows: test owners of this class reuse the same share names one after another,
    // and the disjointness of assignments is RemoteRootPostgreSqlTests' subject.
    private static async Task ApproveAsync(Guid owner, params (string Kind, string Server, string Location, string Subdirectory)[] roots)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync(Token);
        await using var clear = new NpgsqlCommand("DELETE FROM account_remote_roots WHERE user_id = @owner;", connection);
        clear.Parameters.AddWithValue("owner", owner);
        await clear.ExecuteNonQueryAsync(Token);
        foreach (var (kind, server, location, subdirectory) in roots)
        {
            await using var insert = new NpgsqlCommand(
                "INSERT INTO account_remote_roots (user_id, kind, server, location, subdirectory) VALUES (@owner, @kind, @server, @location, @subdirectory);",
                connection);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.AddWithValue("kind", kind);
            insert.Parameters.AddWithValue("server", server);
            insert.Parameters.AddWithValue("location", location);
            insert.Parameters.AddWithValue("subdirectory", subdirectory);
            await insert.ExecuteNonQueryAsync(Token);
        }
    }

    private static void SkipWithoutGit() =>
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    private static async Task<Guid> CreateAgentAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/agents", new { name = "Coder", systemPrompt = "Write careful code." }, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetGuid();
    }

    private static object Nfs(string name, Guid agent, string[]? options = null) => new
    {
        name,
        defaultAgentId = agent,
        storage = new { kind = "nfs", server = "nas.lan", export = "/exports/code", options = options ?? [] }
    };

    private static async Task<string> RepositoryConfigAsync(Harness harness, Guid agent, Guid project, string key)
    {
        var result = await harness.Get<CodingService>().Engine.RunAsync(ExecRootDescriptor.Project(harness.Owner.Id, agent, project),
            ["config", "--get", key], token: Token);
        return System.Text.Encoding.UTF8.GetString(result.Stdout).Trim();
    }

    [PostgreSqlFact]
    public async Task RemoteProjectIsMountedProbedAndConfiguredBeforeGitAndReportsItsLocation()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-create");
        var agent = await CreateAgentAsync(harness.Client);

        using (var invalid = await harness.Client.PostAsJsonAsync("/api/projects", Nfs("Bad", agent, ["soft"]), Token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("storage.options", (await Json(invalid)).GetProperty("field").GetString());
        }
        Assert.Empty(harness.Helper.Calls);

        using var created = await harness.Client.PostAsJsonAsync("/api/projects", Nfs("Remote", agent), Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = (await Json(created)).GetProperty("project");
        var id = project.GetProperty("id").GetGuid();
        Assert.Equal("nfs", project.GetProperty("storageKind").GetString());
        Assert.Equal("/exports/code", project.GetProperty("storage").GetProperty("export").GetString());
        // Mount and compatibility strictly before any git ran; the repository is on the share.
        Assert.Equal(["mount nas.lan:/exports/code", "compatibility"], harness.Helper.Calls.Take(2));
        Assert.True(Directory.Exists(Path.Combine(harness.Helper.Target(id), "repo.git")));
        Assert.Equal("false", await RepositoryConfigAsync(harness, agent, id, "core.filemode"));
        Assert.Equal("true", await RepositoryConfigAsync(harness, agent, id, "core.ignorecase"));
        Assert.Equal("true", await RepositoryConfigAsync(harness, agent, id, "core.symlinks"));

        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var check = new NpgsqlCommand(
                "SELECT storage_kind, storage_settings->>'server', storage_compatibility->'gitConfig'->>'core.filemode' FROM projects WHERE id = @id;", connection);
            check.Parameters.AddWithValue("id", id);
            await using var reader = await check.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(("nfs", "nas.lan", "false"), (reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            await reader.DisposeAsync();
            await using var local = new NpgsqlCommand(
                "UPDATE projects SET storage_kind = 'local' WHERE id = @id;", connection);
            local.Parameters.AddWithValue("id", id);
            await Assert.ThrowsAsync<PostgresException>(() => local.ExecuteNonQueryAsync(Token));
        }
        var remote = await harness.Get<CodingStore>().ListAsync(Token);
        Assert.Contains(remote, item => item.ProjectId == id && item.Settings?.Export == "/exports/code");

        using var storage = await harness.Client.GetAsync($"/api/projects/{id}/storage", Token);
        Assert.Equal(HttpStatusCode.OK, storage.StatusCode);
        var location = (await Json(storage)).GetProperty("location");
        Assert.Equal("nfs", location.GetProperty("kind").GetString());
        Assert.Equal("online", location.GetProperty("state").GetString());
        Assert.Equal("false", location.GetProperty("gitConfig").GetProperty("core.filemode").GetString());
        var differences = location.GetProperty("differences").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Contains(differences, text => text.Contains("Hard links", StringComparison.Ordinal));
        Assert.Contains(differences, text => text.Contains("core.filemode=false", StringComparison.Ordinal));

        // Storage is fixed at creation; repeating the current settings is accepted.
        var revision = project.GetProperty("revision").GetInt64();
        using (var change = await harness.Client.PutAsJsonAsync($"/api/projects/{id}", new
        {
            revision,
            name = "Remote",
            storage = new { kind = "nfs", server = "other.lan", export = "/exports/code" }
        }, Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
            Assert.Equal("storage_change_unsupported", (await Json(change)).GetProperty("code").GetString());
        }
        using (var same = await harness.Client.PutAsJsonAsync($"/api/projects/{id}", new
        {
            revision,
            name = "Remote",
            storage = new { kind = "nfs", server = "nas.lan", export = "/exports/code", options = Array.Empty<string>() }
        }, Token))
            Assert.Equal(HttpStatusCode.OK, same.StatusCode);
    }

    // Spec 12.3: NFS authorizes the node, so a project outside the owner's approved roots would put another account's
    // files in this owner's execution container. It is refused when the row would be stored, before any helper call.
    [PostgreSqlFact]
    public async Task AProjectOutsideTheOwnersApprovedRootsIsRefusedBeforeAnyHelperCallAndAnApprovedOneWorks()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-unapproved");
        var agent = await CreateAgentAsync(harness.Client);

        async Task RefusedAsync(object storage, string field, string text)
        {
            using var refused = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Foreign", defaultAgentId = agent, storage }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var body = await Json(refused);
            Assert.Equal($"storage.{field}", body.GetProperty("field").GetString());
            Assert.Contains(text, body.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        await RefusedAsync(new { kind = "nfs", server = "nas.lan", export = "/exports/alice" }, "export", "Approved: nas.lan:/exports/code");
        await RefusedAsync(new { kind = "nfs", server = "nas.lan", export = "/exports/codebase" }, "export", "not within a remote root");
        await RefusedAsync(new { kind = "nfs", server = "10.20.30.40", export = "/exports/code" }, "server", "not within a remote root");
        await RefusedAsync(new { kind = "smb", server = "files.lan", share = "private", credential = new { username = "harness", password = "pw" } },
            "share", "not within a remote root");
        Assert.Empty(harness.Helper.Calls);
        Assert.Empty(await harness.Get<CodingStore>().ListProjectsAsync(harness.Owner.Id, Token));
        Assert.True(!Directory.Exists(harness.Credentials) || !Directory.EnumerateFiles(harness.Credentials, "*", SearchOption.AllDirectories).Any());

        // Within an approved root: created as before.
        using (var created = await harness.Client.PostAsJsonAsync("/api/projects", new
        {
            name = "Team",
            defaultAgentId = agent,
            storage = new { kind = "nfs", server = "nas.lan", export = "/exports/code", subdirectory = "team" }
        }, Token))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("mount nas.lan:/exports/code/team", harness.Helper.Calls[0]);

        // With no root at all, the refusal says who can fix it.
        await ApproveAsync(harness.Owner.Id);
        harness.Helper.Calls.Clear();
        await RefusedAsync(new { kind = "nfs", server = "nas.lan", export = "/exports/code" }, "server", "An Administrator must assign you a remote root");
        Assert.Empty(harness.Helper.Calls);
    }

    // Withdrawing a root stops every future mount: a credential change is refused before anything is saved, and the
    // monitor unmounts the share at its next pass (without probing it) and leaves it unmounted.
    [PostgreSqlFact]
    public async Task AWithdrawnRootRefusesCredentialChangesAndTheMonitorUnmountsTheShare()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-withdrawn");
        var agent = await CreateAgentAsync(harness.Client);
        using var created = await harness.Client.PostAsJsonAsync("/api/projects", new
        {
            name = "Smb",
            defaultAgentId = agent,
            storage = new { kind = "smb", server = "files.lan", share = "code", credential = new { username = "harness", password = "pw" } }
        }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = (await Json(created)).GetProperty("project");
        var id = project.GetProperty("id").GetGuid();

        await ApproveAsync(harness.Owner.Id, ("nfs", "nas.lan", "/exports/code", ""));
        harness.Helper.Calls.Clear();
        using (var refused = await harness.Client.PutAsJsonAsync($"/api/projects/{id}", new
        {
            revision = project.GetProperty("revision").GetInt64(),
            name = "Renamed",
            storageCredential = new { action = "replace", username = "harness", password = "next" }
        }, Token))
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(new SmbCredential("harness", "pw"), await harness.Get<ProjectStorageCredentialStore>().ReadAsync(id, Token));
        Assert.Equal("Smb", (await harness.Get<CodingStore>().GetProjectAsync(harness.Owner.Id, id, Token))!.Name);

        var storage = harness.Get<ProjectStorage>();
        var listed = (await harness.Get<CodingStore>().ListAsync(Token)).Where(remote => remote.ProjectId == id).ToArray();
        await storage.MonitorAsync(listed, Token);
        Assert.Equal(["unmount force=False removeMountPoint=False"], harness.Helper.Calls);
        Assert.False(Directory.Exists(Path.Combine(harness.Helper.Target(id), "repo.git")));
        Assert.Equal(RemoteRoots.NotApprovedReason, storage.GetStatus(id).Reason);
        harness.Clock.Now += TimeSpan.FromMinutes(10);
        await storage.MonitorAsync(listed, Token);
        Assert.DoesNotContain(harness.Helper.Calls, call => call.StartsWith("mount", StringComparison.Ordinal));
        await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            harness.Get<CodingService>().Engine.RequireProjectTreeAsync(harness.Owner.Id, id, Token));
        // The repository is still on the share, untouched.
        Assert.True(Directory.Exists(Path.Combine(harness.Helper.Share(id), "repo.git")));
    }

    [PostgreSqlFact]
    public async Task IncompatibleOrNonEmptySharesAreRefusedAndExistingContentIsKept()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-refuse");
        var agent = await CreateAgentAsync(harness.Client);

        harness.Helper.Report = global::Harness.StorageHelper.GitCompatibilityProbe.Decide(new(null, false, true, true, true, true, true, true, null));
        using (var refused = await harness.Client.PostAsJsonAsync("/api/projects", Nfs("No locks", agent), Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("O_EXCL", (await Json(refused)).GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        Assert.Contains("unmount force=False removeMountPoint=True", harness.Helper.Calls);

        harness.Helper.Report = SmbLike;
        harness.Helper.PrepopulateShare = true;
        harness.Helper.Calls.Clear();
        using (var occupied = await harness.Client.PostAsJsonAsync("/api/projects", Nfs("Occupied", agent), Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, occupied.StatusCode);
            Assert.Contains("not empty", (await Json(occupied)).GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        // Emptiness is checked before the probe, which would otherwise write its directory beside the user's files.
        Assert.DoesNotContain("compatibility", harness.Helper.Calls);
        Assert.Empty(await harness.Get<CodingStore>().ListProjectsAsync(harness.Owner.Id, Token));
        // The user's file is still on the share, untouched by the failed creation.
        var share = Assert.Single(Directory.GetDirectories(Path.Combine(harness.Root, "shares"),
            "*", SearchOption.TopDirectoryOnly), directory => File.Exists(Path.Combine(directory, "existing.txt")));
        Assert.Equal(["existing.txt"], Directory.EnumerateFileSystemEntries(share).Select(Path.GetFileName));
    }

    [PostgreSqlFact]
    public async Task SmbCredentialIsWriteOnlyAndDeletionUnmountsWithoutTouchingTheShare()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-smb");
        var agent = await CreateAgentAsync(harness.Client);
        const string password = "p,a=ss w0rd;secret";

        using (var missing = await harness.Client.PostAsJsonAsync("/api/projects", new
        {
            name = "Smb",
            defaultAgentId = agent,
            storage = new { kind = "smb", server = "files.lan", share = "code" }
        }, Token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("storage.credential", (await Json(missing)).GetProperty("field").GetString());
        }
        using var created = await harness.Client.PostAsJsonAsync("/api/projects", new
        {
            name = "Smb",
            defaultAgentId = agent,
            storage = new { kind = "smb", server = "files.lan", share = "code", credential = new { username = "harness", password } }
        }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var text = await created.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("w0rd", text, StringComparison.Ordinal);
        var project = JsonDocument.Parse(text).RootElement.GetProperty("project");
        var id = project.GetProperty("id").GetGuid();
        Assert.Equal(new SmbCredential("harness", password), harness.Helper.LastCredential);

        using (var storage = await harness.Client.GetAsync($"/api/projects/{id}/storage", Token))
        {
            var body = await storage.Content.ReadAsStringAsync(Token);
            Assert.DoesNotContain("w0rd", body, StringComparison.Ordinal);
            var credential = JsonDocument.Parse(body).RootElement.GetProperty("location").GetProperty("credential");
            Assert.True(credential.GetProperty("configured").GetBoolean());
            Assert.Equal("harness", credential.GetProperty("username").GetString());
        }
        // A refused credential leaves the whole update unsaved (the name and the revision too).
        using (var refused = await harness.Client.PutAsJsonAsync($"/api/projects/{id}", new
        {
            revision = project.GetProperty("revision").GetInt64(),
            name = "Renamed",
            storageCredential = new { action = "replace", username = "harness" }
        }, Token))
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using (var unchanged = await harness.Client.GetAsync($"/api/projects/{id}", Token))
        {
            var body = await Json(unchanged);
            Assert.Equal(("Smb", project.GetProperty("revision").GetInt64()),
                (body.GetProperty("name").GetString(), body.GetProperty("revision").GetInt64()));
        }
        using (var rotate = await harness.Client.PutAsJsonAsync($"/api/projects/{id}", new
        {
            revision = project.GetProperty("revision").GetInt64(),
            name = "Smb",
            storageCredential = new { action = "replace", username = "harness", password = "next" }
        }, Token))
            Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);
        Assert.Equal(new SmbCredential("harness", "next"), await harness.Get<ProjectStorageCredentialStore>().ReadAsync(id, Token));

        harness.Helper.Calls.Clear();
        using (var deleted = await harness.Client.DeleteAsync($"/api/projects/{id}", Token))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(["unmount force=False removeMountPoint=True"], harness.Helper.Calls);
        Assert.Null(await harness.Get<ProjectStorageCredentialStore>().ReadAsync(id, Token));
        // The repository stays on the user's share; only the Harness project is gone.
        Assert.True(Directory.Exists(Path.Combine(harness.Helper.Share(id), "repo.git")));
        Assert.False(Directory.Exists(harness.Helper.Target(id)));
    }

    // A stale creation whose share does not unmount is retried later and never blocks the others;
    // credential files whose project row is gone are swept, those of existing projects kept.
    [PostgreSqlFact]
    public async Task StaleCreationsAreDiscardedOneByOneAndOrphanedCredentialsAreSwept()
    {
        await using var harness = await StartAsync("remote-stale");
        var store = harness.Get<CodingStore>();
        var credentials = harness.Get<ProjectStorageCredentialStore>();
        var smb = new RemoteStorageSettings("smb", "files.lan", Share: "code");
        var stuck = (await store.InsertProjectAsync(harness.Owner.Id, "Stuck", "main", null, null, null, Token, smb)).Id;
        var stale = (await store.InsertProjectAsync(harness.Owner.Id, "Stale", "main", null, null, null, Token, smb)).Id;
        foreach (var id in new[] { stuck, stale })
            await credentials.UpdateAsync(id, new("replace", "harness", "pw"), Token);
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var age = new NpgsqlCommand(
                "UPDATE projects SET created_at = created_at - interval '2 hours' WHERE id = ANY(@ids);", connection);
            age.Parameters.AddWithValue("ids", new[] { stuck, stale });
            await age.ExecuteNonQueryAsync(Token);
        }
        // Before a client deletes conversations for a project's deletion it asks what would keep the project: a helper that
        // does not answer (the deletion ends with the unmount) is named while nothing is deleted yet.
        using (var clear = await harness.Client.GetAsync($"/api/projects/{stuck}/deletion", Token))
            Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(await clear.Content.ReadAsStringAsync(Token)).RootElement.GetProperty("blocker").ValueKind);
        harness.Helper.StatusFailure = new StorageHelperException(StorageHelperException.Unavailable, "The storage-mount helper is unavailable: connection refused");
        using (var blocked = await harness.Client.GetAsync($"/api/projects/{stuck}/deletion", Token))
        {
            var blocker = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync(Token)).RootElement.GetProperty("blocker").GetString();
            Assert.Contains("cannot be unmounted right now", blocker, StringComparison.Ordinal);
            Assert.Contains("connection refused", blocker, StringComparison.Ordinal);
        }
        harness.Helper.StatusFailure = null;
        harness.Helper.FailUnmount.Add(stuck);

        // The pass sweeps the whole (shared) test database, so its count may include other
        // fixtures' leftovers: this project's rows carry the contract.
        var maintenance = harness.Get<CodingMaintenance>();
        Assert.True(await maintenance.DiscardStaleCreationsAsync(Token) >= 1);
        Assert.NotNull(await store.GetProjectAsync(harness.Owner.Id, stuck, Token));
        Assert.Null(await store.GetProjectAsync(harness.Owner.Id, stale, Token));
        Assert.NotNull(await credentials.ReadAsync(stuck, Token));
        Assert.Null(await credentials.ReadAsync(stale, Token));
        // The failure repeats on the next pass without throwing.
        await maintenance.DiscardStaleCreationsAsync(Token);
        Assert.NotNull(await store.GetProjectAsync(harness.Owner.Id, stuck, Token));

        var orphan = Guid.NewGuid();
        await credentials.UpdateAsync(orphan, new("replace", "harness", "pw"), Token);
        Assert.Equal(1, await harness.Get<CodingService>().RemoveOrphanedStorageCredentialsAsync(Token));
        Assert.Null(await credentials.ReadAsync(orphan, Token));
        Assert.NotNull(await credentials.ReadAsync(stuck, Token));
        Assert.Equal(0, await harness.Get<CodingService>().RemoveOrphanedStorageCredentialsAsync(Token));

        harness.Helper.FailUnmount.Clear();
        Assert.True(await maintenance.DiscardStaleCreationsAsync(Token) >= 1);
        Assert.Null(await store.GetProjectAsync(harness.Owner.Id, stuck, Token));
        Assert.Null(await credentials.ReadAsync(stuck, Token));
    }

    // A restart during setup leaves a `creating` project whose share it verified empty (the recorded
    // compatibility report) and started writing to, now unmounted. The maintenance pass mounts it
    // with the stored credential and removes exactly what the creation put there, so creating the
    // project again on the same share succeeds. A share that was never verified empty (here: user
    // content, even named like the layout) is left as it is.
    [PostgreSqlFact]
    public async Task AnInterruptedCreationIsDiscardedWithWhatItPutOnTheShareAndARetryOnTheSameShareSucceeds()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-interrupted");
        harness.Helper.ShareBySource = true;
        var agent = await CreateAgentAsync(harness.Client);
        var store = harness.Get<CodingStore>();
        var storage = harness.Get<ProjectStorage>();
        var credentials = harness.Get<ProjectStorageCredentialStore>();
        var smb = new RemoteStorageSettings("smb", "files.lan", Share: "code");
        var foreignShare = new RemoteStorageSettings("smb", "files.lan", Share: "users");

        var interrupted = (await store.InsertProjectAsync(harness.Owner.Id, "Interrupted", "main", agent, null, null, Token, smb)).Id;
        await credentials.UpdateAsync(interrupted, new("replace", "harness", "pw"), Token);
        await storage.EnsureMountedAsync(harness.Owner.Id, interrupted, smb, Token);
        await store.SetStorageCompatibilityAsync(harness.Owner.Id, interrupted, SmbLike, Token);
        var partial = harness.Helper.Target(interrupted);
        Directory.CreateDirectory(Path.Combine(partial, "repo.git", "objects"));
        Directory.CreateDirectory(Path.Combine(partial, "worktrees", Guid.NewGuid().ToString("D")));
        Directory.CreateDirectory(Path.Combine(partial, "caches", "npm"));
        await storage.UnmountAsync(harness.Owner.Id, interrupted, removeMountPoint: false, Token);

        var foreign = (await store.InsertProjectAsync(harness.Owner.Id, "Foreign", "main", agent, null, null, Token, foreignShare)).Id;
        await credentials.UpdateAsync(foreign, new("replace", "harness", "pw"), Token);
        await storage.EnsureMountedAsync(harness.Owner.Id, foreign, foreignShare, Token);
        Directory.CreateDirectory(Path.Combine(harness.Helper.Target(foreign), "repo.git"));
        await File.WriteAllTextAsync(Path.Combine(harness.Helper.Target(foreign), "repo.git", "mine.txt"), "user data", Token);
        await File.WriteAllTextAsync(Path.Combine(harness.Helper.Target(foreign), "notes.txt"), "user data", Token);
        await storage.UnmountAsync(harness.Owner.Id, foreign, removeMountPoint: false, Token);

        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var age = new NpgsqlCommand(
                "UPDATE projects SET created_at = created_at - interval '2 hours' WHERE id = ANY(@ids);", connection);
            age.Parameters.AddWithValue("ids", new[] { interrupted, foreign });
            await age.ExecuteNonQueryAsync(Token);
        }
        harness.Helper.LastCredential = null;
        Assert.True(await harness.Get<CodingMaintenance>().DiscardStaleCreationsAsync(Token) >= 2);

        Assert.Null(await store.GetProjectAsync(harness.Owner.Id, interrupted, Token));
        Assert.Null(await store.GetProjectAsync(harness.Owner.Id, foreign, Token));
        Assert.Null(await credentials.ReadAsync(interrupted, Token));
        Assert.Equal(new SmbCredential("harness", "pw"), harness.Helper.LastCredential);
        Assert.False(Directory.Exists(harness.Helper.Target(interrupted)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(harness.Helper.Share(interrupted)));
        Assert.Equal(["notes.txt", "repo.git"],
            Directory.EnumerateFileSystemEntries(harness.Helper.Share(foreign)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(harness.Helper.Share(foreign), "repo.git", "mine.txt")));

        using var retry = await harness.Client.PostAsJsonAsync("/api/projects", new
        {
            name = "Interrupted",
            defaultAgentId = agent,
            storage = new { kind = "smb", server = "files.lan", share = "code", credential = new { username = "harness", password = "pw" } }
        }, Token);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var id = (await Json(retry)).GetProperty("project").GetProperty("id").GetGuid();
        Assert.Equal(harness.Helper.Share(interrupted), harness.Helper.Share(id));
        Assert.True(Directory.Exists(Path.Combine(harness.Helper.Target(id), "repo.git")));
    }

    // A creation that fails after git started (here an import whose source is missing) removes what
    // it created on the share before unmounting, so the same share takes the next creation.
    [PostgreSqlFact]
    public async Task AFailedCreationRemovesWhatItPutOnTheShareAndTheSameShareTakesTheRetry()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-failed-setup");
        harness.Helper.ShareBySource = true;
        var agent = await CreateAgentAsync(harness.Client);
        var storage = new { kind = "nfs", server = "nas.lan", export = "/exports/code", options = Array.Empty<string>() };

        var failing = new { name = "Imported", defaultAgentId = agent, import = new { agentId = agent, path = "missing" }, storage };
        using (var failed = await harness.Client.PostAsJsonAsync("/api/projects", failing, Token))
            Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.Contains("compatibility", harness.Helper.Calls);
        Assert.Empty(await harness.Get<CodingStore>().ListProjectsAsync(harness.Owner.Id, Token));
        var share = Assert.Single(Directory.GetDirectories(Path.Combine(harness.Root, "shares")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(share));

        using var retry = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Imported", defaultAgentId = agent, storage }, Token);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var id = (await Json(retry)).GetProperty("project").GetProperty("id").GetGuid();
        Assert.Equal(share, harness.Helper.Share(id));
    }

    [PostgreSqlFact]
    public async Task ARefusedDeletionLeavesTheShareMountedAndItsCredentialInPlace()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-refused-delete");
        var agent = await CreateAgentAsync(harness.Client);
        using var created = await harness.Client.PostAsJsonAsync("/api/projects", new
        {
            name = "Kept",
            defaultAgentId = agent,
            storage = new { kind = "smb", server = "files.lan", share = "code", credential = new { username = "harness", password = "pw" } }
        }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await Json(created)).GetProperty("project").GetProperty("id").GetGuid();
        using (var conversation = await harness.Client.PostAsJsonAsync($"/api/projects/{id}/conversations",
                   new { title = "Blocks deletion" }, Token))
            Assert.Equal(HttpStatusCode.Created, conversation.StatusCode);

        // Blockers are checked under the project lock before the unmount runs.
        harness.Helper.Calls.Clear();
        using (var refused = await harness.Client.DeleteAsync($"/api/projects/{id}", Token))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Empty(harness.Helper.Calls);
        Assert.NotNull(await harness.Get<ProjectStorageCredentialStore>().ReadAsync(id, Token));
        Assert.True(Directory.Exists(Path.Combine(harness.Helper.Target(id), "repo.git")));
    }

    [PostgreSqlFact]
    public async Task AnOfflineShareRefusesEveryTreeAccessWithAnActionableReason()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-offline");
        var agent = await CreateAgentAsync(harness.Client);
        using var created = await harness.Client.PostAsJsonAsync("/api/projects", Nfs("Offline", agent), Token);
        var id = (await Json(created)).GetProperty("project").GetProperty("id").GetGuid();
        using var conversation = await harness.Client.PostAsJsonAsync($"/api/projects/{id}/conversations", new { title = "Work" }, Token);
        Assert.Equal(HttpStatusCode.Created, conversation.StatusCode);
        var conversationId = (await Json(conversation)).GetProperty("conversation").GetProperty("conversationId").GetGuid();

        harness.Helper.Responsive = false;
        harness.Clock.Now += TimeSpan.FromMinutes(1); // The cached online state is stale; the next check probes.

        async Task AssertOfflineAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var body = await Json(response);
            Assert.Equal(ProjectStorageOfflineException.Code, body.GetProperty("code").GetString());
            Assert.Contains("never falls back to local storage", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        using (var second = await harness.Client.PostAsJsonAsync($"/api/projects/{id}/conversations", new { title = "More" }, Token))
            await AssertOfflineAsync(second);
        using (var files = await harness.Client.GetAsync($"/api/projects/{id}/files", Token))
            await AssertOfflineAsync(files);
        using (var diff = await harness.Client.GetAsync($"/api/conversations/{conversationId}/diff", Token))
            await AssertOfflineAsync(diff);
        using (var worktree = await harness.Client.GetAsync($"/api/projects/{id}/files?ref=worktree&conversationId={conversationId}", Token))
            await AssertOfflineAsync(worktree);
        using (var rename = await harness.Client.PutAsJsonAsync($"/api/projects/{id}/default-branch", new { revision = 1, name = "trunk" }, Token))
            await AssertOfflineAsync(rename);
        // The rail keeps listing the conversations (database state); their counts are unknown.
        using (var rows = await harness.Client.GetAsync($"/api/projects/{id}/conversations", Token))
        {
            Assert.Equal(HttpStatusCode.OK, rows.StatusCode);
            Assert.Equal(JsonValueKind.Null, Assert.Single((await Json(rows)).EnumerateArray()).GetProperty("ahead").ValueKind);
        }
        using (var state = await harness.Client.GetAsync($"/api/conversations/{conversationId}/coding", Token))
        {
            Assert.Equal(HttpStatusCode.OK, state.StatusCode);
            Assert.Contains("offline", (await Json(state)).GetProperty("gitError").GetString(), StringComparison.Ordinal);
        }
        using (var storage = await harness.Client.GetAsync($"/api/projects/{id}/storage", Token))
        {
            var location = (await Json(storage)).GetProperty("location");
            Assert.Equal("offline", location.GetProperty("state").GetString());
            Assert.Contains("did not answer", location.GetProperty("reason").GetString(), StringComparison.Ordinal);
        }

        // Run start: the root resolver refuses the worktree before anything touches it.
        var resolver = harness.Get<ExecutionRootResolver>();
        var offline = await Assert.ThrowsAsync<ProjectStorageOfflineException>(() => resolver.ResolveAsync(harness.Owner.Id, agent, conversationId, Token));
        Assert.Equal(id, offline.ProjectId);

        // Tool dispatch: the storage policy refuses before deny rules read the tree; ask_user stays.
        var chain = harness.Get<ToolCallPolicyChain>();
        var subject = new ToolPolicySubject(harness.Owner.Id, agent, conversationId, harness.Helper.Target(id), id);
        var refused = await chain.EvaluateAsync(subject, new(FileTools.ReadName, null, []), Token);
        Assert.Equal(ProjectStorageToolPolicy.PolicyName, refused.Refusal?.Policy);
        Assert.Null((await chain.EvaluateAsync(subject, new(AskUserTool.Name, null, []), Token)).Refusal);

        // Maintenance waits for the share instead of failing.
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var due = new NpgsqlCommand("UPDATE coding_maintenance SET due_at = @now WHERE project_id = @id AND task = 'pack';", connection);
            due.Parameters.AddWithValue("id", id);
            due.Parameters.AddWithValue("now", harness.Clock.Now.UtcDateTime.AddMinutes(-1));
            await due.ExecuteNonQueryAsync(Token);
        }
        Assert.True(await harness.Get<CodingMaintenance>().RunOneAsync(Token, id));
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var read = new NpgsqlCommand("""
                SELECT m.due_at > @now, m.last_error IS NULL, m.lease_id IS NULL,
                    NOT EXISTS(SELECT 1 FROM coding_diagnostics d WHERE d.project_id = @id AND d.kind = 'maintenance_failed')
                FROM coding_maintenance m WHERE m.project_id = @id AND m.task = 'pack';
                """, connection);
            read.Parameters.AddWithValue("id", id);
            read.Parameters.AddWithValue("now", harness.Clock.Now.UtcDateTime);
            await using var reader = await read.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal((true, true, true, true), (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3)));
        }

        // Back online: the same access works again.
        harness.Helper.Responsive = true;
        harness.Clock.Now += TimeSpan.FromMinutes(1);
        using (var files = await harness.Client.GetAsync($"/api/projects/{id}/files", Token))
            Assert.Equal(HttpStatusCode.OK, files.StatusCode);
        Assert.Equal(CodingMode.Build, (await resolver.ResolveAsync(harness.Owner.Id, agent, conversationId, Token)).Mode);
    }
    [PostgreSqlFact]
    public async Task OneUnreadableStoredSettingsRowDoesNotFailTheRemoteProjectListing()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("remote-damaged");
        var agent = await CreateAgentAsync(harness.Client);
        var ids = new List<Guid>();
        foreach (var name in new[] { "Damaged", "Healthy" })
        {
            using var created = await harness.Client.PostAsJsonAsync("/api/projects", Nfs(name, agent), Token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            ids.Add((await Json(created)).GetProperty("project").GetProperty("id").GetGuid());
        }
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(Token);
            // Valid JSON object, wrong shape (kind is a number): deserialization fails for this row only.
            await using var damage = new NpgsqlCommand(
                "UPDATE projects SET storage_settings = '{\"kind\":5,\"server\":\"nas.lan\"}'::jsonb WHERE id = @id;", connection);
            damage.Parameters.AddWithValue("id", ids[0]);
            Assert.Equal(1, await damage.ExecuteNonQueryAsync(Token));
        }

        var store = harness.Get<CodingStore>();
        var listed = (await store.ListAsync(Token)).Where(project => ids.Contains(project.ProjectId)).ToDictionary(p => p.ProjectId);
        Assert.Equal(2, listed.Count);
        Assert.Null(listed[ids[0]].Settings);
        Assert.False(string.IsNullOrEmpty(listed[ids[0]].SettingsError));
        Assert.NotNull(listed[ids[1]].Settings);
        Assert.Null(listed[ids[1]].SettingsError);
        // The tree gate still knows the damaged project is remote (and so never treats it as local).
        var found = await store.FindAsync(harness.Owner.Id, ids[0], Token);
        Assert.NotNull(found);
        Assert.NotNull(found.SettingsError);
    }
}
