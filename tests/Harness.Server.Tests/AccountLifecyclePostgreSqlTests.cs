using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.AccountSessionPostgreSqlTests;

namespace Harness.Server.Tests;

// Disable, role change, reactivation, deletion and restore (spec 5.4, 15.4, 16, 20.2; AC09, AC12, AC24, AC30, AC54, AC64-AC67,
// AC78, AC90, AC94, AC96). Real logins, real PostgreSQL through the serving role, real files. The owner Pod is a test double:
// the coordinator's half is in OwnerRuntimeCoordinatorPostgreSqlTests. A schema of its own, since a pass visits every account.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class AccountLifecyclePostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private const string Password = "correct horse battery staple";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        internal required string Cs { get; init; }
        internal required string Root { get; init; }
        internal required RealSessionFactory Factory { get; init; }
        internal required TestOwnerRuntimes Runtimes { get; init; }
        internal required Guid SharedProvider { get; init; }
        private readonly List<Guid> _accounts = [];
        internal WorkspaceSettings Workspaces => Factory.Services.GetRequiredService<WorkspaceSettings>();
        internal AccountLifecycle Lifecycle => Factory.Services.GetRequiredService<AccountLifecycle>();
        internal string NativeRoot => Path.Combine(Root, "native");
        internal string ControlRoot => Path.Combine(Root, "control");

        internal async Task<(Guid Id, string Username)> AccountAsync(string role = AccountRoles.User)
        {
            var username = "a-" + Guid.NewGuid().ToString("N")[..16];
            var user = await TestDatabase.ProvisionAsync(Cs, username, username);
            var hash = new PasswordHasher<HarnessAccount>().HashPassword(new HarnessAccount { Id = user.Id, Username = username }, Password);
            await ExecAsync("""
                UPDATE users SET role=@role, username=@username, normalized_username=@username WHERE id=@id;
                UPDATE user_credentials SET password_hash=@hash WHERE user_id=@id;
                """, ("role", role), ("username", username), ("id", user.Id), ("hash", hash));
            _accounts.Add(user.Id);
            return (user.Id, username);
        }

        internal async Task<Browser> LoggedInAsync(string username)
        {
            var browser = Factory.NewBrowser();
            using var response = await browser.LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return browser;
        }

        internal async Task ExecAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            var result = await command.ExecuteScalarAsync(Token);
            return result is null or DBNull ? default : (T)result;
        }

        /// <summary>A settlement row's backoff is real time; a test moves past it instead of waiting.</summary>
        internal Task DueNowAsync(Guid owner) =>
            ExecAsync("UPDATE account_lifecycle_settlements SET retry_at=NULL WHERE user_id=@id", ("id", owner));

        internal async Task<int> PassAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            return await Lifecycle.RunPassAsync(deadline.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            await ExecAsync("""
                DELETE FROM managed_attachment_retirements; DELETE FROM account_lifecycle_settlements; DELETE FROM user_execution_runtimes;
                DELETE FROM channel_connection_maintenance;
                """);
            await PostgresTestSupport.DeleteUsers(Cs, _accounts.ToArray());
            await ExecAsync("UPDATE channel_accounts SET created_by_user_id=NULL; DELETE FROM providers WHERE id=@id", ("id", SharedProvider));
            RestoreModes(Root);
            Directory.Delete(Root, recursive: true);
        }

        private static void RestoreModes(string path)
        {
            File.SetUnixFileMode(path, (UnixFileMode)0b111_000_000);
            foreach (var directory in Directory.EnumerateDirectories(path)) RestoreModes(directory);
        }
    }

    private async Task<Rig> StartAsync(Action<IServiceCollection>? configure = null)
    {
        var cs = schema.ConnectionString;
        await TestDatabase.EnsureMigratedAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = cs,
            ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
            ["LlamaCpp:Model"] = "test-model",
            ["Embeddings:BaseUrl"] = "http://provider.invalid/",
            ["Embeddings:Model"] = "test-embedding-model",
            ["Embeddings:Dimensions"] = "3"
        }).Build(), Token);
        var root = Path.Combine(Path.GetTempPath(), "harness-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var workspaces = TestWorkspaces.Create(Path.Combine(root, "workspaces"));
        var native = Path.Combine(root, "native");
        var control = Path.Combine(root, "control");
        Directory.CreateDirectory(native);
        Directory.CreateDirectory(control);
        File.WriteAllText(Path.Combine(native, WorkspaceSettings.BackingMarkerName), "");
        var runtimes = new TestOwnerRuntimes(new NoopExecRuntime()) { Stopped = true };
        var settings = new OwnerRuntimeSettings("harness-execution", "node", "exec", "native", "/h/workspaces", "/h/native", "/h/control", "/h/tools",
            workspaces.ManagedRootPath, native, control, 2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        runtimes.OnNativeRetired = new OwnerRuntimeFiles(settings).EraseNativeHome;
        var factory = new RealSessionFactory(cs, services =>
        {
            services.RemoveAll<WorkspaceSettings>();
            services.AddSingleton(workspaces);
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(runtimes);
            services.AddSingleton(settings);
            services.RemoveAll<IOwnerNativeStateRetirement>();
            services.AddSingleton<IOwnerNativeStateRetirement>(runtimes);
            configure?.Invoke(services);
        });
        _ = factory.Services;
        var shared = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(Token);
            await using var provider = new NpgsqlCommand("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order)
                VALUES (@id, NULL, @name, 'llama.cpp', 'http://provider.invalid/', 'm', 60, TRUE,
                    (SELECT COALESCE(max(display_order), 0) + 1 FROM providers WHERE owner_user_id IS NULL))
                """, connection);
            provider.Parameters.AddWithValue("id", shared);
            provider.Parameters.AddWithValue("name", "Shared " + shared.ToString("N")[..8]);
            await provider.ExecuteNonQueryAsync(Token);
        }
        return new Rig { Cs = cs, Root = root, Factory = factory, Runtimes = runtimes, SharedProvider = shared };
    }

    // Everything one owner's conversation can have live, seeded as the schema owner. Returns what a test asserts on.
    private sealed record OwnerWork(Guid Agent, Guid Conversation, Guid Scope, Guid QueuedRun, Guid RunningRun, Guid Tool, Guid QueuedJob, Guid RunningJob);

    private static async Task<OwnerWork> SeedWorkAsync(Rig rig, Guid owner)
    {
        var work = new OwnerWork(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await rig.ExecAsync("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model)
                VALUES (@conversation, @owner, @agent, 'Private title', @provider, 'm'), (@waiting, @owner, @agent, 'Private waiting', @provider, 'm');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, provider_id, provider_name, provider_type, provider_model,
                    provider_request_timeout_seconds, execution_scope_id, started_at)
                SELECT r.id, @owner, r.conversation, r.status, p.id, p.name, p.type, p.model, 60,
                    (SELECT id FROM execution_scopes WHERE conversation_id=r.conversation), r.started
                FROM (VALUES (@queued::uuid, @waiting::uuid, 'queued', NULL::timestamptz), (@running::uuid, @conversation::uuid, 'running', clock_timestamp())) r(id, conversation, status, started)
                JOIN providers p ON p.id = @provider;
            INSERT INTO messages (id, conversation_id, role, content, owner_user_id, execution_scope_id, run_id, run_sequence)
                SELECT gen_random_uuid(), @conversation, 'user', 'Private prompt', @owner, id, @running, 1 FROM execution_scopes WHERE conversation_id=@conversation;
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id, status, started_at, command)
                VALUES (@tool, @owner, @agent, @conversation, @running, 1, 1, 'call', 'running', clock_timestamp(), 'sleep 100'),
                       (@second_tool, @owner, @agent, @conversation, @running, 2, 2, 'call2', 'running', clock_timestamp(), 'sleep 200');
            INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command, status, started_at)
                VALUES (@queued_job, @owner, @agent, @conversation, @running, @second_tool, 'sleep 1', 'queued', NULL),
                       (@running_job, @owner, @agent, @conversation, @running, @tool, 'sleep 2', 'running', clock_timestamp());
            """, ("agent", work.Agent), ("owner", owner), ("conversation", work.Conversation), ("waiting", Guid.NewGuid()), ("second_tool", Guid.NewGuid()), ("queued", work.QueuedRun),
            ("running", work.RunningRun), ("tool", work.Tool), ("queued_job", work.QueuedJob), ("running_job", work.RunningJob), ("provider", rig.SharedProvider));
        return work with { Scope = await rig.ScalarAsync<Guid>("SELECT id FROM execution_scopes WHERE conversation_id=@id", ("id", work.Conversation)) };
    }

    private static Task ConfirmProcessesEndedAsync(Rig rig, Guid owner) =>
        rig.ExecAsync("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE owner_user_id=@owner AND started_at IS NOT NULL", ("owner", owner));

    private static void SeedFiles(Rig rig, Guid owner, Guid agent)
    {
        foreach (var relative in new[] { $"{agent}/notes.txt", ".harness-media/derived/copy.webp", "projects/local/worktrees/w/file.c" })
        {
            var path = rig.Workspaces.OwnerPath(owner, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "private");
        }
        var home = Path.Combine(rig.NativeRoot, owner.ToString("D"), "codex");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "auth.json"), "credential");
        var control = Path.Combine(rig.ControlRoot, owner.ToString("D"), Guid.NewGuid().ToString("D"), "execution");
        Directory.CreateDirectory(control);
        File.WriteAllText(Path.Combine(control, "token"), "token");
    }

    private static void AssertFilesGone(Rig rig, Guid owner)
    {
        Assert.False(Directory.Exists(rig.Workspaces.OwnerRoot(owner)));
        Assert.False(Directory.Exists(Path.Combine(rig.NativeRoot, owner.ToString("D"))));
        Assert.False(Directory.Exists(Path.Combine(rig.ControlRoot, owner.ToString("D"))));
    }

    private static async Task<JsonElement> ListedAsync(Browser admin, Guid account)
    {
        using var response = await admin.SendAsync(HttpMethod.Get, "/api/admin/accounts");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        return rows.EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == account);
    }

    [PostgreSqlFact]
    public async Task AC64_DisablingCancelsEveryKindOfWorkStopsThePodAndLeavesOtherOwnersAlone()
    {
        await using var rig = await StartAsync();
        var (adminId, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync();
        var (otherId, _) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        using var target = await rig.LoggedInAsync(targetName);
        var work = await SeedWorkAsync(rig, targetId);
        var otherWork = await SeedWorkAsync(rig, otherId);
        await rig.ExecAsync("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE id=@job", ("job", work.RunningJob));

        // A run this process is executing, a job its worker holds, a background provider call, and a terminal's worth of fence.
        using var live = rig.Factory.Services.GetRequiredService<RunCancellationCoordinator>().Register(work.RunningRun, Token);
        using var otherLive = rig.Factory.Services.GetRequiredService<RunCancellationCoordinator>().Register(otherWork.RunningRun, Token);
        using var job = rig.Factory.Services.GetRequiredService<ExecJobCancellationCoordinator>().Register(work.RunningJob, Token);
        var fence = rig.Factory.Services.GetRequiredService<OwnerWorkFence>();
        using var background = await fence.EnterActiveAsync(targetId, Token);
        using var otherBackground = await fence.EnterActiveAsync(otherId, Token);
        // As real background work does, it leaves once cancelled; settlement waits for that.
        var backgroundLeft = Task.Run(async () =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, background.Token); }
            catch (OperationCanceledException) { background.Dispose(); }
        }, Token);

        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/disable"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.QueuedRun)));
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));
        Assert.Equal("execution_failed", await rig.ScalarAsync<string>("SELECT status FROM tool_executions WHERE id=@id", ("id", work.Tool)));
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", work.QueuedJob)));
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", work.RunningJob)));
        Assert.True(live.Token.IsCancellationRequested);
        Assert.True(job.Token.IsCancellationRequested);
        Assert.True(background.Token.IsCancellationRequested);
        Assert.True(backgroundLeft.IsCompleted);
        Assert.Contains(targetId, rig.Runtimes.AccountStops);

        // Unrelated owners keep running; that includes their in-process tokens.
        Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", otherWork.RunningRun)));
        Assert.Equal("queued", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", otherWork.QueuedJob)));
        Assert.False(otherLive.Token.IsCancellationRequested);
        Assert.False(otherBackground.Token.IsCancellationRequested);
        Assert.DoesNotContain(otherId, rig.Runtimes.AccountStops);

        // Settled, visible to an Administrator as a phase with no private detail, and the data is preserved.
        var listed = await ListedAsync(admin, targetId);
        Assert.Equal("disabled", listed.GetProperty("state").GetString());
        Assert.Equal("settled", listed.GetProperty("settlement").GetProperty("phase").GetString());
        Assert.DoesNotContain("Private", listed.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversations WHERE id=@id", ("id", work.Conversation)));

        // Denied everywhere: the session, a new login, and every claim path.
        using (var stale = await target.SendAsync(HttpMethod.Get, "/api/me")) Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        using var retry = rig.Factory.NewBrowser();
        using (var login = await retry.LoginAsync(targetName, Password)) Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.Null(await RunWorker.ClaimForOwnerAsync(rig.Cs, targetId, Token, [], [], []));
        _ = adminId;
    }

    // What waits behind a run (the message queue, steering not yet delivered) would each become the next turn when the
    // run before it is cancelled. A disabled account's waiting messages are discarded with the cancellation instead:
    // no turn is made of them, and nothing is left that would be sent after a reactivation.
    [PostgreSqlFact]
    public async Task AC64_DisablingDiscardsQueuedMessagesAndPendingSteeringInsteadOfTurningEachIntoACancelledTurn()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, _) = await rig.AccountAsync();
        var (otherId, _) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        var work = await SeedWorkAsync(rig, targetId);
        var otherWork = await SeedWorkAsync(rig, otherId);
        const string seed = """
            INSERT INTO run_steering_requests (id, owner_user_id, conversation_id, run_id, request_id, content, disposition, delivery_status)
            SELECT gen_random_uuid(), r.owner_user_id, r.conversation_id, r.id, 'queued-' || n, 'Queued message ' || n, 'queued', 'pending'
            FROM runs r, generate_series(1, 20) n WHERE r.id=@run
            UNION ALL
            SELECT gen_random_uuid(), r.owner_user_id, r.conversation_id, r.id, 'steer-1', 'Steering not delivered', 'boundary', 'pending'
            FROM runs r WHERE r.id=@run;
            """;
        await rig.ExecAsync(seed, ("run", work.RunningRun));
        await rig.ExecAsync(seed, ("run", otherWork.RunningRun));
        await rig.ExecAsync("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE id=@job", ("job", work.RunningJob));

        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/disable"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // The one run is cancelled and nothing followed it.
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM runs WHERE conversation_id=@id", ("id", work.Conversation)));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM run_steering_requests WHERE owner_user_id=@id", ("id", targetId)));
        Assert.Equal("settled", (await ListedAsync(admin, targetId)).GetProperty("settlement").GetProperty("phase").GetString());

        // Reactivated: still nothing waits, so nothing is sent.
        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/reactivate"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM runs WHERE conversation_id=@id", ("id", work.Conversation)));

        // Another owner's queue is untouched.
        Assert.Equal(21L, await rig.ScalarAsync<long>(
            "SELECT count(*) FROM run_steering_requests WHERE owner_user_id=@id AND delivery_status='pending'", ("id", otherId)));
        Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", otherWork.RunningRun)));
    }

    [PostgreSqlFact]
    public async Task AC12_AnOpenStreamEndsBeforeTheDisableIsAcknowledged()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        using var target = await rig.LoggedInAsync(targetName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/notifications/events/v2");
        request.Headers.Add(AccountAuthentication.SessionContextHeaderName, target.Context);
        using var stream = await target.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        var body = await stream.Content.ReadAsStreamAsync(Token);
        var drained = Task.Run(async () =>
        {
            var buffer = new byte[1024];
            try { while (await body.ReadAsync(buffer, Token) > 0) { } }
            catch (IOException) { /* An aborted response is a closed stream too. */ }
        }, Token);
        Assert.False(drained.IsCompleted);

        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/disable"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await drained.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [PostgreSqlFact]
    public async Task AC12_ARevokeBetweenAuthenticationAndRegistrationIsNotMissed()
    {
        await using var rig = await StartAsync();
        var (targetId, targetName) = await rig.AccountAsync();
        using var browser = await rig.LoggedInAsync(targetName);
        var session = Guid.Parse(browser.Context!);
        var registry = rig.Factory.Services.GetRequiredService<AccountAuthorityRegistry>();

        // The authentication read saw a live session; only then does the revoke commit and find no handle to cancel.
        var authority = new SessionAuthority(session, targetId, targetName, targetName, AccountRoles.User, 1, DateTimeOffset.UtcNow, registry.InvalidationSequence);
        await rig.ExecAsync("UPDATE user_sessions SET revoked_at=clock_timestamp() WHERE id=@id", ("id", session));
        registry.InvalidateSession(session);

        // A client's request is told in the API's JSON; a person's navigation (a link, a redirect back from another site) gets a page.
        async Task<(HttpResponse Response, string Body)> RefusedAsync(bool navigation)
        {
            using var scope = rig.Factory.Services.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Method = "GET";
            context.Request.Path = "/api/me";
            context.Request.QueryString = new QueryString("?probe=zzprobe");
            context.Request.Headers[AccountAuthentication.SessionContextHeaderName] = session.ToString("D");
            context.Request.Headers.Host = "harness.example.test";
            if (navigation) context.Request.Headers["Sec-Fetch-Mode"] = "navigate";
            context.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test"));
            context.Items[SessionTicketStore.AuthorityItem] = authority;
            using var body = new MemoryStream();
            context.Response.Body = body;
            var reached = false;
            await AccountRequestGate.InvokeAsync(context, _ => { reached = true; return Task.CompletedTask; });
            Assert.False(reached);
            return (context.Response, System.Text.Encoding.UTF8.GetString(body.ToArray()));
        }
        var (api, json) = await RefusedAsync(navigation: false);
        Assert.Equal(StatusCodes.Status401Unauthorized, api.StatusCode);
        Assert.Equal("application/json; charset=utf-8", api.ContentType);
        Assert.Equal("""{"error":"Sign in to continue.","code":"authentication_required"}""", json);
        var (page, html) = await RefusedAsync(navigation: true);
        AccountSessionPostgreSqlTests.AssertPage(page.StatusCode, page.ContentType, page.Headers.CacheControl, page.Headers.ContentSecurityPolicy, html,
            StatusCodes.Status401Unauthorized, "Your Harness session ended. Sign in again to continue.", "Sign in to Harness");

        // With nothing having changed, the ordinary request costs a comparison and goes through.
        var (_, otherName) = await rig.AccountAsync();
        using var other = await rig.LoggedInAsync(otherName);
        using var ok = await other.SendAsync(HttpMethod.Get, "/api/me");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [PostgreSqlFact]
    public async Task AC64_EveryDispatchBoundaryReadsTheAccountLiveEvenForAClaimAlreadyHeld()
    {
        await using var rig = await StartAsync();
        var (owner, _) = await rig.AccountAsync();
        var work = await SeedWorkAsync(rig, owner);
        await RunWorker.EnsureClaimExecutionEligibleAsync(rig.Cs, owner, work.RunningRun, Token);
        await rig.ExecAsync("UPDATE users SET state='disabled' WHERE id=@id", ("id", owner));
        // The row still says running: nothing has settled yet, and the next provider request or tool start is refused anyway.
        Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunWorker.EnsureClaimExecutionEligibleAsync(rig.Cs, owner, work.RunningRun, Token));
        Assert.Null(await RunWorker.ClaimForOwnerAsync(rig.Cs, owner, Token, [], [], []));
        Assert.Null(await ClaimJobAsync(rig, owner));
        await rig.ExecAsync("UPDATE users SET state='active' WHERE id=@id", ("id", owner));
        Assert.NotNull(await RunWorker.ClaimForOwnerAsync(rig.Cs, owner, Token, [], [], []));
        Assert.Equal(work.QueuedJob, await ClaimJobAsync(rig, owner));
    }

    // A foreign-key check (an insert that names a queued run, such as a steering message) holds a key share on the run's
    // row until it commits. The claim changes no key column, so that share is no reason to skip the run until a later poll.
    [PostgreSqlFact]
    public async Task AClaimTakesAQueuedRunThatAForeignKeyCheckIsHolding()
    {
        await using var rig = await StartAsync();
        var (owner, _) = await rig.AccountAsync();
        var work = await SeedWorkAsync(rig, owner);
        await using var holder = new NpgsqlConnection(rig.Cs);
        await holder.OpenAsync(Token);
        await using var held = await holder.BeginTransactionAsync(Token);
        await using (var share = new NpgsqlCommand("SELECT 1 FROM runs WHERE id=@run FOR KEY SHARE", holder, held))
        {
            share.Parameters.AddWithValue("run", work.QueuedRun);
            Assert.Equal(1, await share.ExecuteScalarAsync(Token));
        }
        Assert.Equal(work.QueuedRun, (await RunWorker.ClaimForOwnerAsync(rig.Cs, owner, Token, [], [], []))?.Id);
        await held.RollbackAsync(Token);
        Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.QueuedRun)));
    }

    // Turn admission's owner row lock is a mutex among the owner's writers, not a barrier against the key shares that the
    // owner's claims and every foreign-key insert take: it neither waits for those nor holds them up, and it still holds a
    // disable (FOR UPDATE) off until the admitted run is there to cancel.
    [PostgreSqlFact]
    public async Task AC64_TurnAdmissionPassesTheOwnersClaimsAndInsertsButADisableStillWaitsForIt()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (owner, _) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        var work = await SeedWorkAsync(rig, owner);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.ExecAsync("""
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model)
            VALUES (@first, @owner, @agent, 'Idle', @provider, 'm'), (@second, @owner, @agent, 'Idle', @provider, 'm')
            """, ("first", first), ("second", second), ("owner", owner), ("agent", work.Agent), ("provider", rig.SharedProvider));
        var admission = rig.Factory.Services.GetRequiredService<ConversationTurnAdmissionService>();

        // In flight for the same owner and left open: the job worker's claim and a foreign-key insert.
        await using var claim = await OwnerDb.BeginAsync(rig.Cs, owner, Token);
        await using (var command = new NpgsqlCommand(ExecJobWorker.ClaimSql, claim.Connection, claim.Transaction))
        {
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("queue_limit", 8);
            command.Parameters.AddWithValue("finite_limit", 1000);
            command.Parameters.AddWithValue("service_limit", 1000);
            Assert.Equal(work.QueuedJob, await command.ExecuteScalarAsync(Token) as Guid?);
        }
        await using var inserting = new NpgsqlConnection(rig.Cs);
        await inserting.OpenAsync(Token);
        await using var insert = await inserting.BeginTransactionAsync(Token);
        await using (var command = new NpgsqlCommand(
            "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (gen_random_uuid(), @owner, 'Beside', 'Prompt')", inserting, insert))
        {
            command.Parameters.AddWithValue("owner", owner);
            await command.ExecuteNonQueryAsync(Token);
        }

        using (var watching = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            var admitting = admission.AdmitAsync(owner, first, "Beside the claim", null, null, Token);
            var blocked = WaitUntilBlockedByAsync(rig.Cs, [claim.Connection.ProcessID, inserting.ProcessID], watching.Token);
            Assert.Same(admitting, await Task.WhenAny(admitting, blocked));
            await watching.CancelAsync();
            Assert.Equal(ConversationTurnAdmissionStatus.Admitted, (await admitting).Status);
        }
        await insert.CommitAsync(Token);
        await claim.CommitAsync(Token);

        // An admission not yet committed holds the disable off; the disable then finds its run and cancels it.
        await using var pending = await OwnerDb.BeginAsync(rig.Cs, owner, Token);
        var admitted = await admission.AdmitInTransactionAsync(pending.Connection, pending.Transaction, owner, second, "Before the disable", null, null, Token);
        Assert.Equal(ConversationTurnAdmissionStatus.Admitted, admitted.Status);
        var disabling = admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{owner}/disable");
        await WaitUntilBlockedByAsync(rig.Cs, [pending.Connection.ProcessID], Token);
        Assert.False(disabling.IsCompleted);
        await pending.CommitAsync(Token);
        using (var response = await disabling) Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(0L, await rig.ScalarAsync<long>(
            "SELECT count(*) FROM runs WHERE conversation_id=ANY(@ids) AND status<>'cancelled'", ("ids", new[] { first, second })));
        Assert.Equal(2L, await rig.ScalarAsync<long>("SELECT count(*) FROM runs WHERE conversation_id=ANY(@ids)", ("ids", new[] { first, second })));
    }

    // Returns once that many backends wait on one of these, never sooner; a lock nobody waits on leaves it polling.
    private static async Task WaitUntilBlockedByAsync(string connectionString, int[] holders, CancellationToken cancellationToken, int waiters = 1)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var monitor = new NpgsqlConnection(connectionString);
        await monitor.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) >= @waiters FROM pg_stat_activity WHERE pg_blocking_pids(pid) && @holders", monitor);
        command.Parameters.AddWithValue("holders", holders);
        command.Parameters.AddWithValue("waiters", waiters);
        while (await command.ExecuteScalarAsync(deadline.Token) is not true)
            await Task.Delay(10, deadline.Token);
    }

    // The worker's own statement, in the owner's transaction, as the serving role.
    private static async Task<Guid?> ClaimJobAsync(Rig rig, Guid owner)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(rig.Cs, owner, Token);
        await using var command = new NpgsqlCommand(ExecJobWorker.ClaimSql, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("queue_limit", 8);
        command.Parameters.AddWithValue("finite_limit", 1000);
        command.Parameters.AddWithValue("service_limit", 1000);
        var claimed = await command.ExecuteScalarAsync(Token) as Guid?;
        await ownerDb.CommitAsync(Token);
        return claimed;
    }

    [PostgreSqlFact]
    public async Task AC64_SettlementThatCannotFinishLeavesTheAccountDeniedThenResumes()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        await SeedWorkAsync(rig, targetId);
        rig.Runtimes.StopResult = new(OwnerRuntimeStates.Quarantined, Guid.NewGuid(), null, "termination_unproved", true);

        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/disable"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var settlement = (await ListedAsync(admin, targetId)).GetProperty("settlement");
        Assert.Equal("settling", settlement.GetProperty("phase").GetString());
        Assert.Equal("runtime_quarantined", settlement.GetProperty("blocker").GetString());
        using var retry = rig.Factory.NewBrowser();
        using (var login = await retry.LoginAsync(targetName, Password)) Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        // Backing off: a pass does not spin on it.
        Assert.Equal(0, await rig.PassAsync());

        // A process restart: a new server finds the row, and the Pod's end is now proved, but one job's process is not.
        rig.Runtimes.StopResult = new(OwnerRuntimeStates.Stopped, null, null, null, false);
        await rig.DueNowAsync(targetId);
        Assert.Equal(1, await rig.PassAsync());
        settlement = (await ListedAsync(admin, targetId)).GetProperty("settlement");
        Assert.Equal("settling", settlement.GetProperty("phase").GetString());
        Assert.Equal("job_process_unsettled", settlement.GetProperty("blocker").GetString());

        await ConfirmProcessesEndedAsync(rig, targetId);
        await rig.DueNowAsync(targetId);
        Assert.Equal(1, await rig.PassAsync());
        settlement = (await ListedAsync(admin, targetId)).GetProperty("settlement");
        Assert.Equal("settled", settlement.GetProperty("phase").GetString());
        Assert.Equal(JsonValueKind.Null, settlement.GetProperty("blocker").ValueKind);

        // Work a late admission slipped in reopens it, and it is cancelled.
        var late = await SeedWorkAsync(rig, targetId);
        await rig.PassAsync();
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", late.QueuedRun)));
    }

    [PostgreSqlFact]
    public async Task AC64_AStateChangedOutsideTheServerIsAdoptedAndALiveLeaseIsNotTakenOver()
    {
        await using var rig = await StartAsync();
        var (owner, _) = await rig.AccountAsync();
        var work = await SeedWorkAsync(rig, owner);
        await ConfirmProcessesEndedAsync(rig, owner);
        // No row: an operator's direct update, or a crash before this code existed.
        await rig.ExecAsync("UPDATE users SET state='disabled' WHERE id=@id", ("id", owner));
        // Another worker holds a fresh lease.
        await rig.ExecAsync("""
            INSERT INTO account_lifecycle_settlements (user_id, kind, phase, retry_at, attempts) VALUES (@id, 'disable', 'settling', clock_timestamp()+interval '1 minute', 1)
            """, ("id", owner));
        Assert.Equal(0, await rig.PassAsync());
        Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));
        // That worker died: its lease runs out and this one resumes.
        await rig.ExecAsync("UPDATE account_lifecycle_settlements SET retry_at=clock_timestamp()-interval '1 second' WHERE user_id=@id", ("id", owner));
        Assert.Equal(1, await rig.PassAsync());
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));

        // And an adopted row with no earlier lease at all.
        var (other, _) = await rig.AccountAsync();
        var otherWork = await SeedWorkAsync(rig, other);
        await rig.ExecAsync("UPDATE users SET state='disabled' WHERE id=@id", ("id", other));
        await rig.PassAsync();
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", otherWork.RunningRun)));
    }

    [PostgreSqlFact]
    public async Task AC65_DemotionEndsSessionsAndChannelWorkButLeavesPrivateWorkRunning()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync(AccountRoles.Administrator);
        using var admin = await rig.LoggedInAsync(adminName);
        using var target = await rig.LoggedInAsync(targetName);
        var work = await SeedWorkAsync(rig, targetId);
        var (account, binding) = await SeedBindingAsync(rig, targetId, work);
        // A reply and a wake that the route admitted: fenced with it, unlike the private run.
        var (origin, wake) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.ExecAsync("""
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_conversation_id, native_user_id, native_message_id,
                    content, status, binding_id, route_generation, connection_generation, conversation_id)
                SELECT @event, @owner, b.account_id, 'k-' || @event::text, 'message', 'group', b.native_conversation_id, 'u', 'm', 'Private', 'admitted', b.id, b.route_generation, 1, b.conversation_id
                FROM channel_bindings b WHERE b.id=@binding;
            INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, conversation_kind, native_conversation_id, content, status, binding_id, route_generation, connection_generation)
                SELECT gen_random_uuid(), @owner, b.account_id, @event, 'group', b.native_conversation_id, 'Private', 'queued', b.id, b.route_generation, 1 FROM channel_bindings b WHERE b.id=@binding;
            INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, kind, source_id, content, wake_at, channel_origin_event_id, execution_scope_id)
                VALUES (@wake, @owner, @conversation, 'runtime', @running, 'Private', clock_timestamp(), @event, @scope);
            """, ("event", origin), ("owner", targetId), ("binding", binding), ("wake", wake), ("conversation", work.Conversation),
            ("running", work.RunningRun), ("scope", work.Scope));

        using (var response = await admin.SendAsync(HttpMethod.Put, $"/api/admin/accounts/{targetId}/role", new { role = AccountRoles.User }))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // Old session gone; a fresh login is an ordinary User's.
        using (var stale = await target.SendAsync(HttpMethod.Get, "/api/me")) Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        using var fresh = await rig.LoggedInAsync(targetName);
        using (var me = await fresh.SendAsync(HttpMethod.Get, "/api/me"))
            Assert.Equal(AccountRoles.User, (await me.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("role").GetString());
        using (var denied = await fresh.SendAsync(HttpMethod.Get, "/api/admin/accounts")) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // Channel suspended; private work untouched; no Pod stopped, since private Chat stays permitted.
        Assert.Equal("owner_ineligible", await rig.ScalarAsync<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
        Assert.Equal("failed", await rig.ScalarAsync<string>("SELECT status FROM channel_outbox WHERE source_event_id=@id", ("id", origin)));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE id=@id", ("id", wake)));
        Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));
        Assert.Equal("queued", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.QueuedRun)));
        Assert.DoesNotContain(targetId, rig.Runtimes.AccountStops);
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));

        // Promotion replays nothing and reopens nothing.
        using (var response = await admin.SendAsync(HttpMethod.Put, $"/api/admin/accounts/{targetId}/role", new { role = AccountRoles.Administrator }))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(await rig.ScalarAsync<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding)));
        _ = account;
    }

    private static async Task<(Guid Account, Guid Binding)> SeedBindingAsync(Rig rig, Guid owner, OwnerWork work)
    {
        var account = Guid.NewGuid();
        var binding = Guid.NewGuid();
        await rig.ExecAsync("""
            INSERT INTO channel_accounts (id, name, type, authentication_state, created_by_user_id, state_namespace, connection_generation, enabled)
                VALUES (@account, @name, 'cloak', 'authenticated', @owner, gen_random_uuid(), 1, TRUE);
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name, conversation_kind, native_conversation_id)
                VALUES (@binding, @owner, @account, @agent, @conversation, 'Room', 'group', @native);
            """, ("account", account), ("name", "Bot " + account.ToString("N")[..8]), ("owner", owner), ("binding", binding),
            ("agent", work.Agent), ("conversation", work.Conversation), ("native", "room-" + binding.ToString("N")));
        return (account, binding);
    }

    [PostgreSqlFact]
    public async Task AC64_ReactivationNeedsAFreshLoginAndResurrectsNothing()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        using var target = await rig.LoggedInAsync(targetName);
        var work = await SeedWorkAsync(rig, targetId);
        var (_, binding) = await SeedBindingAsync(rig, targetId, work);
        await rig.ExecAsync("UPDATE users SET role='Administrator' WHERE id=@id", ("id", targetId));
        await ConfirmProcessesEndedAsync(rig, targetId);
        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/disable"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var router = rig.Factory.Services.GetRequiredService<ICompanionDeviceRouter>();
        var epoch = await rig.ScalarAsync<long>("SELECT autonomous_epoch FROM execution_scopes WHERE id=@id", ("id", work.Scope));

        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/reactivate"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using (var stale = await target.SendAsync(HttpMethod.Get, "/api/me")) Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        using var fresh = await rig.LoggedInAsync(targetName);
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", work.RunningJob)));
        Assert.Equal(epoch, await rig.ScalarAsync<long>("SELECT autonomous_epoch FROM execution_scopes WHERE id=@id", ("id", work.Scope)));
        Assert.False(await rig.ScalarAsync<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding)));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        Assert.Null(await RunWorker.ClaimForOwnerAsync(rig.Cs, targetId, Token, [], [], []));
        // A pass with nothing owed cancels nothing the account starts next.
        var next = await SeedWorkAsync(rig, targetId);
        Assert.Equal(0, await rig.PassAsync());
        Assert.Equal("queued", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", next.QueuedRun)));
        _ = router;
    }

    [PostgreSqlFact]
    public async Task AC78_AC09_DeletionNeedsFreshAuthenticationAdministratorRoleAndAnotherUsableAdministrator()
    {
        await using var rig = await StartAsync();
        var (firstId, firstName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync();
        using var first = await rig.LoggedInAsync(firstName);
        using var user = await rig.LoggedInAsync(targetName);

        using (var refused = await user.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{firstId}"))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var unknown = await first.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{Guid.NewGuid()}"))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var last = await first.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{firstId}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, last.StatusCode);
            Assert.Contains("last_administrator", await last.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        }

        rig.Factory.Time.Advance(TimeSpan.FromMinutes(6));
        using (var stale = await first.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{targetId}"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
            Assert.Contains("fresh_authentication_required", await stale.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        }
        Assert.Equal("active", await rig.ScalarAsync<string>("SELECT state FROM users WHERE id=@id", ("id", targetId)));
        using (var again = await first.SendAsync(HttpMethod.Post, "/api/auth/reauthenticate", new { password = Password }))
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        using (var accepted = await first.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{targetId}"))
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using (var repeat = await first.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{targetId}"))
            Assert.Equal(HttpStatusCode.Accepted, repeat.StatusCode);
        Assert.Equal("deleting", await rig.ScalarAsync<string>("SELECT state FROM users WHERE id=@id", ("id", targetId)));

        // A deleting account has no way back, and no authority at any step.
        using (var back = await first.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/reactivate"))
            Assert.Equal(HttpStatusCode.Conflict, back.StatusCode);
        using (var role = await first.SendAsync(HttpMethod.Put, $"/api/admin/accounts/{targetId}/role", new { role = AccountRoles.Administrator }))
            Assert.Equal(HttpStatusCode.Conflict, role.StatusCode);
        using (var stream = await user.SendAsync(HttpMethod.Get, "/api/me")) Assert.Equal(HttpStatusCode.Unauthorized, stream.StatusCode);
        using var retry = rig.Factory.NewBrowser();
        using (var login = await retry.LoginAsync(targetName, Password)) Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    [PostgreSqlFact]
    public async Task AC09_TwoAdministratorsDeletingEachOtherCannotBothSucceed()
    {
        await using var rig = await StartAsync();
        var (a, _) = await rig.AccountAsync(AccountRoles.Administrator);
        var (b, _) = await rig.AccountAsync(AccountRoles.Administrator);
        var store = rig.Factory.Services.GetRequiredService<AccountStore>();
        var results = await Task.WhenAll(store.RequestDeletionAsync(a, b, Token), store.RequestDeletionAsync(b, a, Token));
        Assert.Single(results, change => change == AccountChange.Applied);
        Assert.Single(results, change => change == AccountChange.LastAdministrator);
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM users WHERE id=ANY(@ids) AND state='active'", ("ids", new[] { a, b })));
    }

    [PostgreSqlFact]
    public async Task AC66_AC90_DeletionPurgesOnlyThatOwnerAndLeavesAGloballyUnusableTombstone()
    {
        await using var rig = await StartAsync();
        var (adminId, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync();
        var (otherId, _) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        var work = await SeedWorkAsync(rig, targetId);
        var (sharedConnection, binding) = await SeedBindingAsync(rig, targetId, work);
        var otherWork = await SeedWorkAsync(rig, otherId);
        SeedFiles(rig, targetId, work.Agent);
        SeedFiles(rig, otherId, otherWork.Agent);
        await ConfirmProcessesEndedAsync(rig, targetId);
        var (device, otherDevice) = await SeedRichPrivateStateAsync(rig, targetId, otherId, work, otherWork, adminId);

        using (var accepted = await admin.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{targetId}"))
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(1, await rig.PassAsync());

        // Every table that can name an owner, from the catalog, so a table added later is covered without this test changing.
        // Kept on purpose: open retirement receipts (none here) and channel receipts that stop a replay.
        foreach (var (table, column) in await OwnerColumnsAsync(rig))
        {
            if (table is "account_audit_events" or "account_lifecycle_settlements" or "channel_event_receipts") continue;
            Assert.True(0L == await rig.ScalarAsync<long>($"SELECT count(*) FROM {table} WHERE {column}=@id", ("id", targetId)), $"{table}.{column} still names the purged owner");
        }
        AssertFilesGone(rig, targetId);

        // The other owner's state, devices and files; and shared configuration the owner created.
        Assert.Equal("running", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", otherWork.RunningRun)));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM companion_devices WHERE id=@id AND state='active'", ("id", otherDevice)));
        Assert.True(File.Exists(rig.Workspaces.OwnerPath(otherId, $"{otherWork.Agent}/notes.txt")));
        Assert.True(File.Exists(Path.Combine(rig.NativeRoot, otherId.ToString("D"), "codex", "auth.json")));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM channel_accounts WHERE id=@id AND created_by_user_id IS NULL AND retired_at IS NULL", ("id", sharedConnection)));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM channel_route_tombstones WHERE binding_id=@id", ("id", binding)));

        // Redacted: identifiers, timestamps, a count.
        Assert.Equal("completed", await rig.ScalarAsync<string>("SELECT phase FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        var audit = await rig.ScalarAsync<string>("SELECT string_agg(action || metadata::text, ' ') FROM account_audit_events WHERE target_user_id=@id", ("id", targetId));
        Assert.Contains("account.delete.request", audit, StringComparison.Ordinal);
        Assert.Contains("account.delete.complete", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(targetName, audit, StringComparison.Ordinal);
        Assert.DoesNotContain("Private", audit, StringComparison.Ordinal);

        // The name can be used again, by a new identity, and the old one has no device or session to come back through.
        var store = rig.Factory.Services.GetRequiredService<AccountStore>();
        var again = await store.CreatePendingAsync(adminId, targetName, targetName, AccountRoles.User, Token);
        Assert.NotNull(again);
        Assert.NotEqual(targetId, again.UserId);
        _ = device;

        // Purging again finds nothing to do; the tombstone is final.
        Assert.Equal(0, await rig.PassAsync());
    }

    // What purge order depends on: non-cascading references between an owner's own rows (devices, providers, projects), triggers
    // on the way out (subagent children, immutable compactions, route tombstones), and rows in several stores' tables.
    private static async Task<(Guid Device, Guid OtherDevice)> SeedRichPrivateStateAsync(
        Rig rig, Guid owner, Guid other, OwnerWork work, OwnerWork otherWork, Guid admin)
    {
        var device = Guid.NewGuid();
        var otherDevice = Guid.NewGuid();
        var nativeProvider = Guid.NewGuid();
        var project = Guid.NewGuid();
        var childConversation = Guid.NewGuid();
        var childRun = Guid.NewGuid();
        await rig.ExecAsync("""
            INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at) VALUES
                (@device, @owner, 'active', 'pc', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp()),
                (@other_device, @other, 'active', 'pc', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp());
            INSERT INTO companion_enrollments (id, owner_user_id, device_id, platform, architecture, delivery, state, expires_at)
                VALUES (gen_random_uuid(), @owner, @device, 'linux', 'x86_64', 'registration', 'pending', clock_timestamp()+interval '1 day');
            INSERT INTO companion_device_calls (call_id, owner_user_id, device_id, method, request_sha256, state, admission_expires_at)
                VALUES (gen_random_uuid(), @owner, @device, 'file.read', sha256('x'::bytea), 'completed', clock_timestamp());
            UPDATE conversations SET default_node_id=@device WHERE id=@conversation;
            INSERT INTO conversation_node_state (conversation_id, owner_user_id, device_id, working_directory) VALUES (@conversation, @owner, @device, '/home');
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, next_run_at, node_id)
                VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'Private prompt', 3600, 60, clock_timestamp()+interval '1 hour', @device);
            INSERT INTO providers (id, owner_user_id, name, type, model, request_timeout_seconds, enabled, display_order)
                VALUES (@native, @owner, 'My Codex', 'codex', 'm', 60, TRUE, 0);
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id) VALUES (@owner, @native);
            UPDATE conversations SET provider_id=@native WHERE id=@conversation;
            INSERT INTO native_provider_metadata (owner_user_id, native_kind) VALUES (@owner, 'codex');
            INSERT INTO web_push_subscriptions (id, owner_user_id, endpoint, p256dh, auth) VALUES (gen_random_uuid(), @owner, 'https://push.example/' || @owner, repeat('k', 87), repeat('a', 22));
            INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit) VALUES (@project, @owner, 'Private project', 'main', 'ready', repeat('a', 40));
            UPDATE channel_bindings SET project_id=@project WHERE owner_user_id=@owner;
            INSERT INTO agent_memory_wiki_pages (id, owner_user_id, agent_id, path, title, markdown)
                VALUES (gen_random_uuid(), @owner, @agent, 'index.md', 'Private', '# Private');
            INSERT INTO message_attachments (id, owner_user_id, agent_id, conversation_id, original_file_name, byte_length, sha256, content, workspace_relative_path)
                VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'a.txt', 1, decode(repeat('00', 32), 'hex'), 'x'::bytea, 'inbox/a/a.txt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model) VALUES (@child, @owner, @agent, 'Child', @native, 'm');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, provider_id, provider_name, provider_type, provider_model,
                    provider_request_timeout_seconds, execution_scope_id, started_at, completed_at)
                SELECT @child_run, @owner, @child, 'succeeded', @native, 'My Codex', 'codex', 'm', 60, id, clock_timestamp(), clock_timestamp()
                FROM execution_scopes WHERE conversation_id=@child;
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@child_run,@owner,@conversation,@conversation,@child,'task-1','Child',@tool);
            INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id, child_conversation_id, member_id, settled_at, reported_at)
                VALUES (@child_run, @owner, @conversation, @running, @scope, @child, @child_run, clock_timestamp(), clock_timestamp());
            INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status, is_context_reset, cutoff_kind, cutoff_source_id, cutoff_created_at,
                    source_unit_count, source_rendered_tokens, source_digest, output_rendered_tokens, context_tokens_before, context_tokens_after, context_maximum_tokens,
                    context_usage_unit, model, content, recent_content, completed_at, provider_id, provider_name, provider_type, provider_model, provider_request_timeout_seconds, trigger_run_id)
                VALUES (gen_random_uuid(), @owner, @conversation, 'succeeded', FALSE, 'run', @running, clock_timestamp(), 1, 20, repeat('b', 64), 100, 180, 120, 200,
                    'tokens', 'm', 'Private summary', '', clock_timestamp(), @native, 'My Codex', 'codex', 'm', 60, @running);
            """, ("device", device), ("other_device", otherDevice), ("owner", owner), ("other", other), ("conversation", work.Conversation),
            ("agent", work.Agent), ("native", nativeProvider), ("project", project), ("child", childConversation),
            ("child_run", childRun), ("running", work.RunningRun), ("scope", work.Scope), ("tool", work.Tool));
        _ = otherWork;
        _ = admin;
        return (device, otherDevice);
    }

    private static async Task<IReadOnlyList<(string Table, string Column)>> OwnerColumnsAsync(Rig rig)
    {
        await using var connection = new NpgsqlConnection(rig.Cs);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand("""
            SELECT c.table_name, c.column_name FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema=c.table_schema AND t.table_name=c.table_name AND t.table_type='BASE TABLE'
            WHERE c.table_schema=current_schema() AND c.column_name IN ('owner_user_id', 'user_id') AND c.udt_name='uuid'
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var columns = new List<(string, string)>();
        while (await reader.ReadAsync(Token)) columns.Add((reader.GetString(0), reader.GetString(1)));
        Assert.Contains(columns, column => column.Item1 == "messages");
        return columns;
    }

    [PostgreSqlFact]
    public async Task AC67_PurgeWaitsForTerminationProofAndKeepsDataUntilThen()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, targetName) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        var work = await SeedWorkAsync(rig, targetId);
        SeedFiles(rig, targetId, work.Agent);
        await ConfirmProcessesEndedAsync(rig, targetId);
        rig.Runtimes.StopResult = new(OwnerRuntimeStates.Quarantined, Guid.NewGuid(), null, "termination_unproved", true);

        using (var accepted = await admin.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{targetId}"))
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(1, await rig.PassAsync());

        // Still denied and still there: nothing was reassigned, nothing purged around a process that may be writing.
        Assert.Equal("deleting", await rig.ScalarAsync<string>("SELECT state FROM users WHERE id=@id", ("id", targetId)));
        Assert.Equal("runtime_quarantined", (await ListedAsync(admin, targetId)).GetProperty("settlement").GetProperty("blocker").GetString());
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversations WHERE id=@id", ("id", work.Conversation)));
        Assert.True(File.Exists(rig.Workspaces.OwnerPath(targetId, $"{work.Agent}/notes.txt")));
        using var retry = rig.Factory.NewBrowser();
        using (var login = await retry.LoginAsync(targetName, Password)) Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        rig.Runtimes.StopResult = new(OwnerRuntimeStates.Stopped, null, null, null, false);
        await rig.DueNowAsync(targetId);
        Assert.Equal(1, await rig.PassAsync());
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM users WHERE id=@id", ("id", targetId)));
        AssertFilesGone(rig, targetId);
    }

    [PostgreSqlFact]
    public async Task AC67_ACrashAfterTheRowsWentResumesWithTheFiles()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, _) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        var work = await SeedWorkAsync(rig, targetId);
        SeedFiles(rig, targetId, work.Agent);
        await ConfirmProcessesEndedAsync(rig, targetId);

        // The storage refuses the removal, as a read-only parent does; everything before that has committed.
        var usersDirectory = Path.Combine(rig.Workspaces.ManagedRootPath, WorkspaceSettings.UsersDirectory);
        var mode = File.GetUnixFileMode(usersDirectory);
        File.SetUnixFileMode(usersDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using (var accepted = await admin.SendAsync(HttpMethod.Delete, $"/api/admin/accounts/{targetId}"))
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(1, await rig.PassAsync());
        Assert.Equal("files", await rig.ScalarAsync<string>("SELECT phase FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        Assert.Equal("storage_unavailable", await rig.ScalarAsync<string>("SELECT blocker FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM users WHERE id=@id", ("id", targetId)));
        // Its account row is gone, and an Administrator still sees what it waits for: the tombstone, with no name.
        var removed = await ListedAsync(admin, targetId);
        Assert.True(removed.GetProperty("removed").GetBoolean());
        Assert.Equal("deleting", removed.GetProperty("state").GetString());
        Assert.Equal("files", removed.GetProperty("settlement").GetProperty("phase").GetString());
        Assert.Equal("storage_unavailable", removed.GetProperty("settlement").GetProperty("blocker").GetString());
        Assert.Equal(["id", "removed", "settlement", "state"], removed.EnumerateObject().Select(field => field.Name).Order());

        // A new server: only the row says what is owed. It resumes at the files and cannot run the database half again.
        File.SetUnixFileMode(usersDirectory, mode);
        await rig.DueNowAsync(targetId);
        await using (var restarted = new AccountSessionPostgreSqlTests.RealSessionFactory(rig.Cs, services =>
        {
            services.RemoveAll<WorkspaceSettings>();
            services.AddSingleton(rig.Workspaces);
            services.AddSingleton(rig.Factory.Services.GetRequiredService<OwnerRuntimeSettings>());
            services.RemoveAll<IOwnerNativeStateRetirement>();
            services.AddSingleton<IOwnerNativeStateRetirement>(rig.Runtimes);
        }))
        {
            Assert.Equal(1, await restarted.Services.GetRequiredService<AccountLifecycle>().RunPassAsync(Token));
        }
        AssertFilesGone(rig, targetId);
        Assert.Equal("completed", await rig.ScalarAsync<string>("SELECT phase FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        using (var listed = await admin.SendAsync(HttpMethod.Get, "/api/admin/accounts"))
            Assert.DoesNotContain((await listed.Content.ReadFromJsonAsync<JsonElement>(Token)).EnumerateArray(), row => row.GetProperty("id").GetGuid() == targetId);
    }

    [PostgreSqlFact]
    public async Task AC67_ACrashBetweenAgentsResumesWithWhatIsLeft()
    {
        await using var rig = await StartAsync();
        var (targetId, _) = await rig.AccountAsync();
        var work = await SeedWorkAsync(rig, targetId);
        var second = await SeedWorkAsync(rig, targetId);
        await ConfirmProcessesEndedAsync(rig, targetId);
        await rig.ExecAsync("""
            UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE owner_user_id=@id;
            UPDATE tool_executions SET status='succeeded', exit_code=0, completed_at=clock_timestamp() WHERE owner_user_id=@id;
            UPDATE exec_jobs SET status='succeeded', exit_code=0, started_at=COALESCE(started_at, clock_timestamp()), completed_at=clock_timestamp(), process_settled_at=clock_timestamp() WHERE owner_user_id=@id;
            UPDATE users SET state='deleting' WHERE id=@id;
            INSERT INTO account_lifecycle_settlements (user_id, kind, phase, settled_at) VALUES (@id, 'delete', 'purging', clock_timestamp());
            """, ("id", targetId));
        // The purge removed one agent and died before the next.
        await rig.ExecAsync("SELECT set_config('harness.owner_user_id', @id, FALSE); DELETE FROM agents WHERE id=@agent",
            ("id", targetId.ToString("D")), ("agent", work.Agent));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM agents WHERE owner_user_id=@id AND id=@agent", ("id", targetId), ("agent", second.Agent)));

        Assert.Equal(1, await rig.PassAsync());
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM users WHERE id=@id", ("id", targetId)));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversations WHERE owner_user_id=@id", ("id", targetId)));
        Assert.Equal("completed", await rig.ScalarAsync<string>("SELECT phase FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
    }

    // A purge reaches a subagent team whose members are still live: a shared member, a nested one below it, an isolated one
    // with unmerged work on its branch, and a retired isolated one whose branch is parked. The retirement and reminder sweeps
    // run for a deleting account (they settle what is left); each batch of the purge locks the teams it reaches before the
    // account row (AccountPurge.DeleteConversationBatchAsync, SubagentStore.LockTeamsAsync). Here a sweep's transaction holds
    // the team lock and its row (the member, or the member's branch) while the purge starts, then writes what that sweep
    // writes: a retirement parks the branch and inserts its notice, a reminder inserts its wake, both key-sharing the account
    // row. A purge that locked the account row first and cascaded into the member row would deadlock with the retirement
    // (40P01); one that never waited would delete the team under the reminder, whose insert then fails. The real retirement
    // and reminder sweep (SubagentStore.ReconcileAsync) queue behind them, and the scheduler, which holds the account active
    // before it takes a team lock (ConversationWakeStore.TryQueueDueRunAsync), never queues: the account is deleting.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC67_APurgeLocksItsLiveTeamsBeforeTheAccountRowSoNoSweepDeadlocksWithIt(bool reminder)
    {
        await using var rig = await StartAsync();
        var (targetId, _) = await rig.AccountAsync();
        var (agent, root, shared, nested, isolated, parked, project) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (rootRun, sharedRun, nestedRun, isolatedRun, parkedRun) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var delivery = Guid.NewGuid();
        // Members idle for 61 minutes: the real sweep below finds them due for retirement.
        await rig.ExecAsync("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Lead', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model) VALUES
                (@root, @owner, @agent, 'Lead', @provider, 'm'), (@shared, @owner, @agent, '[Subagent] Shared', @provider, 'm'),
                (@nested, @owner, @agent, '[Subagent] Nested', @provider, 'm'), (@isolated, @owner, @agent, '[Subagent] Isolated', @provider, 'm'),
                (@parked, @owner, @agent, '[Subagent] Parked', @provider, 'm');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at)
                SELECT r.id, @owner, r.conversation, 'succeeded', clock_timestamp()-interval '62 minutes', clock_timestamp()-interval '61 minutes'
                FROM (VALUES (@root_run::uuid, @root::uuid), (@shared_run, @shared), (@nested_run, @nested), (@isolated_run, @isolated),
                    (@parked_run, @parked)) r(id, conversation);
            INSERT INTO team_members (id, owner_user_id, team_conversation_id, parent_conversation_id, parent_member_id, depth, conversation_id,
                    handle, title, isolation, delegates, created_at, retired_at)
                SELECT m.id, @owner, @root, m.parent, m.parent_member, m.depth, m.conversation, m.handle, m.title, m.isolation, m.delegates,
                    clock_timestamp()-interval '62 minutes', CASE WHEN m.retired THEN clock_timestamp()-interval '30 minutes' END
                FROM (VALUES (@shared_run::uuid, @root::uuid, NULL::uuid, 1, @shared::uuid, 'shared-1', 'Shared', 'shared', TRUE, FALSE),
                    (@nested_run, @shared, @shared_run, 2, @nested, 'nested-2', 'Nested', 'shared', FALSE, FALSE),
                    (@isolated_run, @root, NULL, 1, @isolated, 'isolated-3', 'Isolated', 'worktree', FALSE, FALSE),
                    (@parked_run, @root, NULL, 1, @parked, 'parked-4', 'Parked', 'worktree', FALSE, TRUE))
                    m(id, parent, parent_member, depth, conversation, handle, title, isolation, delegates, retired);
            INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id, child_conversation_id,
                    member_id, created_at, settled_at, reported_at)
                SELECT t.id, @owner, t.parent, t.parent_run, parent_run.execution_scope_id, t.child, t.id, clock_timestamp()-interval '62 minutes',
                    clock_timestamp()-interval '61 minutes', clock_timestamp()-interval '61 minutes'
                FROM (VALUES (@shared_run::uuid, @root::uuid, @root_run::uuid, @shared::uuid), (@nested_run, @shared, @shared_run, @nested),
                    (@isolated_run, @root, @root_run, @isolated), (@parked_run, @root, @root_run, @parked)) t(id, parent, parent_run, child)
                JOIN runs parent_run ON parent_run.id=t.parent_run;
            -- A message from the lead to its shared member, not delivered yet.
            INSERT INTO team_messages (id, owner_user_id, team_conversation_id, sender_conversation_id, body) VALUES (@message, @owner, @root, @root, 'Keep going.');
            INSERT INTO team_message_deliveries (id, owner_user_id, message_id, recipient_conversation_id, authority_run_id, wake)
                VALUES (@delivery, @owner, @message, @shared, @root_run, TRUE);
            INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, execution_scope_id, kind, source_id, content, wake_at)
                SELECT gen_random_uuid(), @owner, @shared, id, 'agent_message', @delivery, '[Team message] Keep going.', clock_timestamp()
                FROM execution_scopes WHERE conversation_id=@shared;
            -- The lead's coding branch, the isolated member's branch with unmerged work and the retired member's parked branch.
            INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit) VALUES (@project, @owner, 'Team project', 'main', 'ready', @commit);
            INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                VALUES (@root, @project, @owner, @agent, 'harness/lead-12345678', @commit, 'present');
            INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state, status,
                    source_conversation_id, squashed_commit, unmerged) VALUES
                (@isolated, @project, @owner, @agent, 'harness/sub/lead-12345678/isolated-3', @commit, 'present', 'active', @root, @commit, @work::jsonb),
                (@parked, @project, @owner, @agent, 'harness/sub/lead-12345678/parked-4', @commit, 'removed', 'parked', @root, @commit, @work::jsonb);
            INSERT INTO coding_conversations (conversation_id, owner_user_id, project_id) VALUES (@root, @owner, @project), (@isolated, @owner, @project),
                (@parked, @owner, @project);
            UPDATE users SET state='deleting' WHERE id=@owner;
            INSERT INTO account_lifecycle_settlements (user_id, kind, phase, settled_at) VALUES (@owner, 'delete', 'purging', clock_timestamp());
            """, ("owner", targetId), ("agent", agent), ("provider", rig.SharedProvider), ("root", root), ("shared", shared), ("nested", nested),
            ("isolated", isolated), ("parked", parked), ("root_run", rootRun), ("shared_run", sharedRun), ("nested_run", nestedRun),
            ("isolated_run", isolatedRun), ("parked_run", parkedRun), ("message", Guid.NewGuid()), ("delivery", delivery), ("project", project),
            ("commit", new string('a', 40)), ("work", """{"commits":1,"files":1,"insertions":2,"deletions":0}"""));
        Assert.Equal(3L, await rig.ScalarAsync<long>("SELECT count(*) FROM team_members WHERE team_conversation_id=@root AND retired_at IS NULL", ("root", root)));
        var subagents = rig.Factory.Services.GetRequiredService<SubagentStore>();
        var wakes = rig.Factory.Services.GetRequiredService<ConversationWakeStore>();

        await using (var sweep = new NpgsqlConnection(rig.Cs))
        {
            await sweep.OpenAsync(Token);
            await using var transaction = await sweep.BeginTransactionAsync(Token);
            // The sweep's own order: the team lock, then its row (RetireDueAsync: the member; RemindDueAsync: its branch).
            await SubagentStore.LockTeamAsync(sweep, transaction, root, Token);
            await using (var row = new NpgsqlCommand(reminder
                ? "SELECT 1 FROM team_members m JOIN project_branches b ON b.conversation_id=m.conversation_id WHERE m.id=@member FOR NO KEY UPDATE OF b"
                : "SELECT 1 FROM team_members WHERE id=@member FOR NO KEY UPDATE", sweep, transaction))
            {
                row.Parameters.AddWithValue("member", isolatedRun);
                Assert.Equal(1, await row.ExecuteScalarAsync(Token));
            }
            var purging = Task.Run(rig.PassAsync, Token);
            await WaitUntilBlockedByAsync(rig.Cs, [sweep.ProcessID], Token);
            // The scheduler does not queue behind the team lock: a deleting account admits no new activation.
            Assert.Null(await wakes.TryQueueDueRunAsync(targetId, shared, "llama.cpp", null, DateTime.UtcNow, Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
            // The real retirement and reminder sweep: its members are due, so it waits for the team lock too.
            var reconciling = Task.Run(() => subagents.ReconcileAsync(Token), Token);
            await WaitUntilBlockedByAsync(rig.Cs, [sweep.ProcessID], Token, waiters: 2);
            Assert.False(purging.IsCompleted);
            if (reminder)
            {
                Assert.True(await SubagentWorktrees.NotifyAsync(sweep, transaction, targetId, root, [isolatedRun], wake: true,
                    "[Harness worktree reminder] isolated-3 has unmerged work.", Token));
                await using var mark = new NpgsqlCommand("UPDATE project_branches SET reminded_at=clock_timestamp() WHERE conversation_id=@member", sweep, transaction);
                mark.Parameters.AddWithValue("member", isolated);
                await mark.ExecuteNonQueryAsync(Token);
            }
            else
            {
                await using (var retire = new NpgsqlCommand("UPDATE team_members SET retired_at=clock_timestamp() WHERE id=@member", sweep, transaction))
                {
                    retire.Parameters.AddWithValue("member", isolatedRun);
                    await retire.ExecuteNonQueryAsync(Token);
                }
                await SubagentWorktrees.SettleRetiredAsync(sweep, transaction, isolatedRun, Token);
                await using var notices = new NpgsqlCommand("SELECT count(*) FROM team_notices WHERE conversation_id=@root AND NOT wake", sweep, transaction);
                notices.Parameters.AddWithValue("root", root);
                Assert.Equal(1L, await notices.ExecuteScalarAsync(Token));
            }
            await transaction.CommitAsync(Token);
            Assert.Equal(1, await purging.WaitAsync(TimeSpan.FromSeconds(60), Token));
            await reconciling.WaitAsync(TimeSpan.FromSeconds(60), Token);
        }

        // Neither side was a deadlock victim: the purge finished in this pass, and every row of the team went with the account,
        // the ones the sweep wrote while the purge waited included.
        Assert.Equal("completed", await rig.ScalarAsync<string>("SELECT phase FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        Assert.Null(await rig.ScalarAsync<string>("SELECT blocker FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        var columns = await OwnerColumnsAsync(rig);
        foreach (var table in new[] { "team_members", "subagent_tasks", "runs", "conversation_wakes", "team_messages", "team_message_deliveries",
                     "team_notices", "project_branches", "coding_conversations" })
            Assert.Contains(columns, column => column.Table == table);
        foreach (var (table, column) in columns)
        {
            if (table is "account_audit_events" or "account_lifecycle_settlements" or "channel_event_receipts") continue;
            Assert.True(0L == await rig.ScalarAsync<long>($"SELECT count(*) FROM {table} WHERE {column}=@id", ("id", targetId)), $"{table}.{column} still names the purged owner");
        }
    }

    // An Administrator's topic change writes the topic, then its submissions; the purge deletes the submissions, then writes
    // their topics. The purge waits for the change before it holds any row, or one of them is a deadlock victim.
    [PostgreSqlFact]
    public async Task APurgeWaitsForAFeedbackTopicChangeBeforeItHoldsARow()
    {
        await using var rig = await StartAsync();
        var (targetId, _) = await rig.AccountAsync();
        var (feedback, topic) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.ExecAsync("""
            INSERT INTO feedback (id, owner_user_id, category, body, review_state, admin_direction) VALUES (@feedback, @id, 'bug', 'A report.', 'ready', 'Go');
            INSERT INTO feedback_topics (id) VALUES (@topic);
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin)
                VALUES (@topic, 1, '{"title":"A topic","description":"A report.","findings":[]}', ARRAY[@feedback], 'created');
            INSERT INTO feedback_topic_members (feedback_id, topic_id) VALUES (@feedback, @topic);
            UPDATE users SET state='deleting' WHERE id=@id;
            INSERT INTO account_lifecycle_settlements (user_id, kind, phase, settled_at) VALUES (@id, 'delete', 'purging', clock_timestamp());
            """, ("id", targetId), ("feedback", feedback), ("topic", topic));
        await using (var change = new NpgsqlConnection(rig.Cs))
        {
            await change.OpenAsync(Token);
            await using var transaction = await change.BeginTransactionAsync(Token);
            async Task ChangeAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, change, transaction);
                command.Parameters.AddWithValue("key", FeedbackCurationStore.TopicLockKey);
                command.Parameters.AddWithValue("topic", topic);
                command.Parameters.AddWithValue("feedback", feedback);
                await command.ExecuteNonQueryAsync(Token);
            }
            await ChangeAsync("SELECT pg_advisory_xact_lock(@key)");
            await ChangeAsync("UPDATE feedback_topics SET status='planned', revision=revision+1 WHERE id=@topic");
            var purging = Task.Run(rig.PassAsync, Token);
            await WaitUntilBlockedByAsync(rig.Cs, [change.ProcessID], Token);
            await ChangeAsync("UPDATE feedback SET resolution='planned', revision=revision+1 WHERE id=@feedback");
            await transaction.CommitAsync(Token);
            Assert.Equal(1, await purging.WaitAsync(TimeSpan.FromSeconds(60), Token));
        }
        Assert.Equal("completed", await rig.ScalarAsync<string>("SELECT phase FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        Assert.True(await rig.ScalarAsync<bool>("SELECT retired_at IS NOT NULL FROM feedback_topics WHERE id=@topic", ("topic", topic)));
        await rig.ExecAsync("DELETE FROM feedback_topics WHERE id=@topic", ("topic", topic));
    }

    [PostgreSqlFact]
    public async Task AC67_MissingBackingStoreOrALiveMountNeverCountsAsDeleted()
    {
        await using var rig = await StartAsync();
        var (targetId, _) = await rig.AccountAsync();
        await rig.ExecAsync("""
            UPDATE users SET state='deleting' WHERE id=@id;
            INSERT INTO account_lifecycle_settlements (user_id, kind, phase, settled_at) VALUES (@id, 'delete', 'files', clock_timestamp());
            """, ("id", targetId));
        var marker = Path.Combine(rig.Workspaces.ManagedRootPath, WorkspaceSettings.BackingMarkerName);
        File.Delete(marker);
        Assert.Equal(1, await rig.PassAsync());
        Assert.Equal("storage_unavailable", await rig.ScalarAsync<string>("SELECT blocker FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        File.WriteAllText(marker, "");

        var lines = new[]
        {
            @"36 35 98:0 / /srv rw,noatime master:1 - ext4 /dev/sda1 rw",
            @"37 36 0:40 / /srv/w/users/abc/projects/p1 rw - nfs4 host:/x rw",
            @"38 36 0:41 / /srv/w/users/abcd/projects/p2 rw - nfs4 host:/y rw",
            @"39 36 0:42 / /srv/w/users/abc/with\040space rw - cifs //h/s rw",
        };
        Assert.Equal(["/srv/w/users/abc/projects/p1", "/srv/w/users/abc/with space"], WorkspaceFileSystem.MountPointsBeneath("/srv/w/users/abc", lines));
        Assert.Empty(WorkspaceFileSystem.MountPointsBeneath("/srv/w/users/none", lines));
    }

    /// <summary>An MCP connection that only records that it was made.</summary>
    private sealed class RecordingMcpFactory : IMcpClientFactory
    {
        internal System.Collections.Concurrent.ConcurrentQueue<RecordingMcpSession> Sessions { get; } = new();

        public Task<IMcpSession> ConnectAsync(McpConnectRequest request, CancellationToken token)
        {
            var session = new RecordingMcpSession();
            Sessions.Enqueue(session);
            return Task.FromResult<IMcpSession>(session);
        }
    }

    private sealed class RecordingMcpSession : IMcpSession
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ProtocolVersion => "2025-06-18";
        public JsonElement? ServerInfo => null;
        public string? Instructions => null;
        public Task Completion => _completion.Task;
        public McpServerFeatures Features => new(false, false, false);
        public Task<IReadOnlyList<McpAdvertisedTool>> ListToolsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<McpAdvertisedTool>>([]);
        public Task<McpCallResult> CallToolAsync(string name, JsonElement arguments, IProgress<McpProgress>? progress, IMcpElicitor? elicitor, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<McpPage<McpAdvertisedPrompt>> ListPromptsAsync(string? cursor, CancellationToken token) => throw new NotSupportedException();
        public Task<McpPromptResult> GetPromptAsync(string name, IReadOnlyDictionary<string, string> arguments, CancellationToken token) => throw new NotSupportedException();
        public Task<McpPage<McpResource>> ListResourcesAsync(string? cursor, CancellationToken token) => throw new NotSupportedException();
        public Task<McpPage<McpResourceTemplate>> ListResourceTemplatesAsync(string? cursor, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpContentItem>> ReadResourceAsync(string uri, CancellationToken token) => throw new NotSupportedException();
        public Task<McpCompletion> CompleteAsync(McpCompletionReference reference, string argument, string value, IReadOnlyDictionary<string, string>? context,
            CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync()
        {
            _completion.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    // A tool call admitted before the denial could otherwise open the account's MCP session after settlement's close took its
    // snapshot, and nothing would close it. The connection manager reads the account's state inside the session's gate.
    [PostgreSqlFact]
    public async Task NoMcpSessionOpensForAnAccountWhileItIsSettled()
    {
        var factory = new RecordingMcpFactory();
        await using var rig = await StartAsync(services =>
        {
            services.RemoveAll<IMcpClientFactory>();
            services.AddSingleton<IMcpClientFactory>(factory);
        });
        var (adminId, _) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, _) = await rig.AccountAsync();
        var serverId = Guid.NewGuid();
        var name = "settle-" + serverId.ToString("N")[..8];
        await rig.ExecAsync("INSERT INTO mcp_servers (id, created_by_user_id, name, url) VALUES (@id, @admin, @name, 'https://mcp.example.test/mcp')",
            ("id", serverId), ("admin", adminId), ("name", name));
        try
        {
            var server = (await rig.Factory.Services.GetRequiredService<McpStore>().GetConfigAsync(serverId, Token))!;
            var connections = rig.Factory.Services.GetRequiredService<McpConnectionManager>();
            Assert.Equal(AccountChange.Applied,
                await rig.Factory.Services.GetRequiredService<AccountStore>().SetDisabledAsync(adminId, targetId, disabled: true, Token));
            string? outcome = null;
            rig.Runtimes.BeforeStop = async owner =>
            {
                if (owner != targetId) return;
                try
                {
                    await connections.ReconnectAsync(server, owner, Token);
                    outcome = "opened";
                }
                catch (McpException refusal) { outcome = refusal.Code; }
            };

            Assert.Null(await rig.Lifecycle.SettleOnceAsync(targetId, deleting: false, Token));

            Assert.Equal("account_inactive", outcome);
            Assert.True(factory.Sessions.IsEmpty, "an MCP session opened for an account that is not active");
        }
        finally
        {
            await McpTestServices.RemoveServerAsync(rig.Cs, name);
        }
    }

    [PostgreSqlFact]
    public async Task AC94_RetirementReceiptsSurviveThePurgeAndExactCopiesRetire()
    {
        await using var rig = await StartAsync();
        var (targetId, _) = await rig.AccountAsync();
        var work = await SeedWorkAsync(rig, targetId);
        await ConfirmProcessesEndedAsync(rig, targetId);
        var bytes = "exact bytes"u8.ToArray();
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        var exact = Guid.NewGuid();
        var changed = Guid.NewGuid();
        // A journal row cleanup will not trust is one more unresolved receipt, never a purge blocked for good. The schema accepts
        // this name (it trims spaces only); cleanup's own check trims every white space, so it is not an exact managed copy.
        var untrusted = Guid.NewGuid();
        await rig.ExecAsync("""
            INSERT INTO managed_attachment_retirements (attachment_id, owner_user_id, agent_id, conversation_id, workspace_relative_path, original_file_name, managed_area, byte_length, sha256, reason)
            VALUES (@id, @owner, @agent, @conversation, @path, @name, 'inbox', 1, @hash, 'user_deleted')
            """, ("id", untrusted), ("owner", targetId), ("agent", work.Agent), ("conversation", work.Conversation),
            ("path", $"inbox/{untrusted:D}/a.txt\u00A0"), ("name", "a.txt\u00A0"), ("hash", hash));
        foreach (var (id, content) in new[] { (exact, bytes), (changed, "something else"u8.ToArray()) })
        {
            var path = rig.Workspaces.OwnerPath(targetId, work.Agent.ToString("D"), "inbox", id.ToString("D"), "a.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
            await rig.ExecAsync("""
                INSERT INTO managed_attachment_retirements (attachment_id, owner_user_id, agent_id, conversation_id, workspace_relative_path, original_file_name, managed_area, byte_length, sha256, reason)
                VALUES (@id, @owner, @agent, @conversation, @path, 'a.txt', 'inbox', @length, @hash, 'user_deleted')
                """, ("id", id), ("owner", targetId), ("agent", work.Agent), ("conversation", work.Conversation),
                ("path", $"inbox/{id:D}/a.txt"), ("length", (long)bytes.Length), ("hash", hash));
        }
        await rig.ExecAsync("""
            UPDATE users SET state='deleting' WHERE id=@id;
            UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE owner_user_id=@id;
            UPDATE tool_executions SET status='execution_failed', error='x', completed_at=clock_timestamp() WHERE owner_user_id=@id;
            UPDATE exec_jobs SET status='cancelled', completed_at=clock_timestamp(), started_at=COALESCE(started_at, clock_timestamp()), process_settled_at=clock_timestamp() WHERE owner_user_id=@id;
            """, ("id", targetId));

        Assert.Equal(1, await rig.PassAsync());

        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM users WHERE id=@id", ("id", targetId)));
        // The exact copy is settled; the altered one stays an open receipt with its private quarantine, reported on the tombstone.
        Assert.NotEqual(default, await rig.ScalarAsync<DateTime>("SELECT completed_at FROM managed_attachment_retirements WHERE attachment_id=@id", ("id", exact)));
        Assert.Equal("copy_changed", await rig.ScalarAsync<string>("SELECT last_error_code FROM managed_attachment_retirements WHERE attachment_id=@id", ("id", changed)));
        Assert.True(File.Exists(Path.Combine(rig.Workspaces.ManagedRootPath, ".harness-retirements", changed.ToString("D"), "a.txt")));
        Assert.False(File.Exists(Path.Combine(rig.Workspaces.ManagedRootPath, ".harness-retirements", exact.ToString("D"), "a.txt")));
        Assert.Equal(2, await rig.ScalarAsync<int>("SELECT unresolved_retirements FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM managed_attachment_retirements WHERE attachment_id=@id AND completed_at IS NOT NULL", ("id", untrusted)));
        AssertFilesGone(rig, targetId);

        // The journal's owner is still reachable for cleanup with no account row (spec 11.3).
        await using var connection = await SystemDb.OpenAsync(rig.Cs, Token);
        await using var owners = new NpgsqlCommand("SELECT harness_retirement_journal_owners()", connection);
        await using var reader = await owners.ExecuteReaderAsync(Token);
        var listed = new List<Guid>();
        while (await reader.ReadAsync(Token)) listed.Add(reader.GetGuid(0));
        Assert.Contains(targetId, listed);
    }

    [PostgreSqlFact]
    public async Task AC24_APurgeAndASharedProviderRemovalSerializeOnTheOwnerInEitherOrder()
    {
        await using var rig = await StartAsync();
        var replacement = rig.SharedProvider;
        var processor = rig.Factory.Services.GetRequiredService<ProviderRetirementProcessor>();

        // A provider retiring with two owners on it: one being purged, one kept. Both code paths are real; a lock this test holds on
        // the purged owner's row makes them both wait, and PostgreSQL then grants it in whichever order it does. A second pass of
        // either finds the other's work done.
        for (var round = 0; round < 4; round++)
        {
            var retiring = Guid.NewGuid();
            await rig.ExecAsync("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order)
                VALUES (@retiring, NULL, @name, 'llama.cpp', 'http://r/', 'm', 60, TRUE, (SELECT max(display_order) + 1 FROM providers WHERE owner_user_id IS NULL))
                """, ("retiring", retiring), ("name", "T" + retiring.ToString("N")[..8]));
            var (purged, _) = await rig.AccountAsync();
            var (kept, _) = await rig.AccountAsync();
            var purgedWork = await SeedWorkAsync(rig, purged);
            var keptWork = await SeedWorkAsync(rig, kept);
            await rig.ExecAsync("""
                UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE owner_user_id=ANY(@ids);
                UPDATE tool_executions SET status='succeeded', exit_code=0, completed_at=clock_timestamp() WHERE owner_user_id=ANY(@ids);
                UPDATE exec_jobs SET status='succeeded', exit_code=0, started_at=COALESCE(started_at, clock_timestamp()), completed_at=clock_timestamp(), process_settled_at=clock_timestamp() WHERE owner_user_id=ANY(@ids);
                UPDATE conversations SET provider_id=@retiring WHERE owner_user_id=ANY(@ids);
                UPDATE providers SET enabled=FALSE, retiring_at=clock_timestamp() WHERE id=@retiring;
                INSERT INTO provider_retirements (provider_id, replacement_provider_id, replacement_model) VALUES (@retiring, @replacement, 'm');
                UPDATE users SET state='deleting' WHERE id=@purged;
                INSERT INTO account_lifecycle_settlements (user_id, kind, phase) VALUES (@purged, 'delete', 'settling');
                """, ("ids", new[] { purged, kept }), ("retiring", retiring), ("replacement", replacement), ("purged", purged));

            await using var holder = new NpgsqlConnection(rig.Cs);
            await holder.OpenAsync(Token);
            await using var hold = await holder.BeginTransactionAsync(Token);
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@id FOR UPDATE", holder, hold))
            {
                lockRow.Parameters.AddWithValue("id", purged);
                await lockRow.ExecuteScalarAsync(Token);
            }
            // Alternating who starts first varies the order they queue on the row.
            Task<ProviderRetirementOutcome> processing;
            Task<int> purging;
            if (round % 2 == 0)
            {
                processing = Task.Run(() => processor.ProcessAsync(retiring, Token), Token);
                await Task.Delay(100, Token);
                purging = Task.Run(rig.PassAsync, Token);
            }
            else
            {
                purging = Task.Run(rig.PassAsync, Token);
                await Task.Delay(100, Token);
                processing = Task.Run(() => processor.ProcessAsync(retiring, Token), Token);
            }
            await Task.Delay(200, Token);
            Assert.False(processing.IsCompleted, "The retirement must wait for the owner's row.");
            Assert.False(purging.IsCompleted, "The purge must wait for the owner's row.");
            await hold.RollbackAsync(Token);
            await purging.WaitAsync(TimeSpan.FromSeconds(60), Token);
            await processing.WaitAsync(TimeSpan.FromSeconds(60), Token);

            // Whichever went second: no deadlock, no surviving row for the purged owner, no lost migration for the kept one.
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM users WHERE id=@id", ("id", purged)));
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM conversations WHERE owner_user_id=@id", ("id", purged)));
            Assert.Equal(replacement, await rig.ScalarAsync<Guid>("SELECT provider_id FROM conversations WHERE id=@id", ("id", keptWork.Conversation)));
            Assert.Equal("active", await rig.ScalarAsync<string>("SELECT state FROM users WHERE id=@id", ("id", kept)));
            // The provider is gone, at the latest on the pass after whichever finished last: nothing references it now.
            await processor.ProcessAsync(retiring, Token);
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM providers WHERE id=@id", ("id", retiring)));
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM provider_retirements WHERE provider_id=@id", ("id", retiring)));
            _ = purgedWork;
        }
    }

    [PostgreSqlFact]
    public async Task Retention_ExpiredAuthenticationRecordsGoAndLiveOnesStay()
    {
        await using var rig = await StartAsync();
        var (owner, username) = await rig.AccountAsync();
        using var browser = await rig.LoggedInAsync(username);
        var live = Guid.Parse(browser.Context!);
        var (expiredSession, oldInvite, liveInvite) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await rig.ExecAsync("""
            INSERT INTO user_sessions (id, key_hash, user_id, ticket, security_stamp, authorization_revision, created_at, absolute_expires_at, last_interactive_at, last_authenticated_at)
                VALUES (@expired, sha256(gen_random_uuid()::text::bytea), @owner, '\x00', 's', 1, clock_timestamp()-interval '9 days', clock_timestamp()-interval '2 days', clock_timestamp()-interval '9 days', clock_timestamp()-interval '9 days');
            INSERT INTO account_invitations (id, user_id, secret_hash, purpose, expires_at, revoked_at) VALUES
                (@old, @owner, sha256(gen_random_uuid()::text::bytea), 'invitation', clock_timestamp()-interval '1 hour', clock_timestamp()),
                (@current, @owner, sha256(gen_random_uuid()::text::bytea), 'invitation', clock_timestamp()+interval '1 hour', NULL);
            INSERT INTO password_reset_consumptions (token_hash, user_id, consumed_at) VALUES
                (sha256(gen_random_uuid()::text::bytea), @owner, clock_timestamp()-interval '2 hours'), ('\x01', @owner, clock_timestamp());
            INSERT INTO account_email_verifications (token_hash, user_id, normalized_email, expires_at) VALUES
                (sha256(gen_random_uuid()::text::bytea), @owner, 'a@b.c', clock_timestamp()-interval '1 hour'), ('\x02', @owner, 'a@b.c', clock_timestamp()+interval '1 hour');
            """, ("expired", expiredSession), ("owner", owner), ("old", oldInvite), ("current", liveInvite));

        await rig.Factory.Services.GetRequiredService<AccountStore>().SweepExpiredCredentialStateAsync(Token);

        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM user_sessions WHERE id=@id", ("id", expiredSession)));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM user_sessions WHERE id=@id", ("id", live)));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM account_invitations WHERE id=@id", ("id", oldInvite)));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM account_invitations WHERE id=@id", ("id", liveInvite)));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM password_reset_consumptions WHERE user_id=@id", ("id", owner)));
        Assert.Equal(1L, await rig.ScalarAsync<long>("SELECT count(*) FROM account_email_verifications WHERE user_id=@id", ("id", owner)));
        using var stillIn = await browser.SendAsync(HttpMethod.Get, "/api/me");
        Assert.Equal(HttpStatusCode.OK, stillIn.StatusCode);
    }

    private static string ScriptPath(string name) => Path.Combine(AppContext.BaseDirectory, "../../../../../scripts", name);

    [PostgreSqlFact]
    public async Task AC96_TheRestoreFenceEndsRestoredAuthorityAndReplaysNoQueueAcrossOwners()
    {
        await using var rig = await StartAsync();
        var (alice, aliceName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (bob, bobName) = await rig.AccountAsync();
        using var aliceBrowser = await rig.LoggedInAsync(aliceName);
        using var bobBrowser = await rig.LoggedInAsync(bobName);
        var aliceWork = await SeedWorkAsync(rig, alice);
        var bobWork = await SeedWorkAsync(rig, bob);
        var (_, binding) = await SeedBindingAsync(rig, alice, aliceWork);
        // A suspended binding, which may not be enabled even for an instant: the real upgrade data has them.
        var (_, suspendedBinding) = await SeedBindingAsync(rig, bob, bobWork);
        await rig.ExecAsync("UPDATE channel_bindings SET enabled=FALSE, suspended_reason='owner_ineligible' WHERE id=@id", ("id", suspendedBinding));
        var suspendedGeneration = await rig.ScalarAsync<long>("SELECT generation FROM channel_routes WHERE binding_id=@id", ("id", suspendedBinding));
        var due = Guid.NewGuid();
        var oneShot = Guid.NewGuid();
        var future = Guid.NewGuid();
        var (device, enrollment, generation, wake) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await rig.ExecAsync("""
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, next_run_at, one_shot) VALUES
                (@due, @bob, @bob_agent, @bob_conversation, 'p', 3600, 60, clock_timestamp()-interval '90 minutes', FALSE),
                (@one, @bob, @bob_agent, (SELECT conversation_id FROM runs WHERE id=@bob_queued), 'p', 3600, 60, clock_timestamp()-interval '5 minutes', TRUE),
                (@future, @alice, @alice_agent, @alice_conversation, 'p', 3600, 60, clock_timestamp()+interval '30 minutes', FALSE);
            INSERT INTO account_invitations (id, user_id, secret_hash, purpose, expires_at) VALUES (gen_random_uuid(), @bob, sha256(gen_random_uuid()::text::bytea), 'operator_recovery', clock_timestamp()+interval '1 hour');
            INSERT INTO user_execution_runtimes (owner_user_id, state, generation, pod_name, pod_uid, last_activity_at, revision)
                VALUES (@alice, 'ready', @generation, 'harness-owner-x', 'uid', clock_timestamp(), 1);
            INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at)
                VALUES (@device, @bob, 'active', 'pc', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp());
            INSERT INTO companion_devices (id, owner_user_id, state) VALUES (@pending, @alice, 'pending');
            INSERT INTO companion_enrollments (id, owner_user_id, device_id, platform, architecture, delivery, state, expires_at)
                VALUES (@enrollment, @alice, @pending, 'linux', 'x86_64', 'registration', 'pending', clock_timestamp()+interval '1 day');
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_conversation_id, native_user_id, native_message_id,
                    content, status, binding_id, route_generation, connection_generation, conversation_id)
                SELECT @event, @alice, b.account_id, 'k-' || @event::text, 'message', 'group', b.native_conversation_id, 'u', 'm', 'Private', 'received', b.id, b.route_generation, 1, b.conversation_id
                FROM channel_bindings b WHERE b.id=@binding;
            INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, conversation_kind, native_conversation_id, content, status, binding_id, route_generation, connection_generation)
                SELECT gen_random_uuid(), @alice, b.account_id, @event, 'group', b.native_conversation_id, 'Private', 'queued', b.id, b.route_generation, 1 FROM channel_bindings b WHERE b.id=@binding;
            """, ("due", due), ("one", oneShot), ("future", future), ("bob_queued", bobWork.QueuedRun), ("bob", bob), ("alice", alice), ("bob_agent", bobWork.Agent),
            ("bob_conversation", bobWork.Conversation), ("alice_agent", aliceWork.Agent), ("alice_conversation", aliceWork.Conversation),
            ("generation", generation), ("device", device), ("enrollment", enrollment), ("binding", binding), ("event", wake), ("pending", Guid.NewGuid()));
        // What came after the first fence: messages waiting behind a running turn or held by an open question, a schedule on
        // chosen weekdays (here the day after tomorrow, three days overdue), an occurrence whose result had no delivery
        // decision, and a question to a device's owner.
        var calendar = Guid.NewGuid();
        await rig.ExecAsync("""
            INSERT INTO run_steering_requests (id, owner_user_id, conversation_id, run_id, request_id, content, disposition, delivery_status)
                SELECT gen_random_uuid(), @alice, @alice_conversation, @alice_running, 'waiting-' || n, 'Waiting ' || n, 'queued', 'pending' FROM generate_series(1, 2) n;
            INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id) VALUES (@bob_conversation, @bob, @bob_running, @bob_tool);
            INSERT INTO run_steering_requests (id, owner_user_id, conversation_id, run_id, request_id, content, disposition, delivery_status)
                VALUES (gen_random_uuid(), @bob, @bob_conversation, @bob_running, 'held', 'Waiting for the answer', 'queued', 'pending');
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, next_run_at, local_time, weekdays)
                SELECT @calendar, @alice, @alice_agent, conversation_id, 'p', 86400, 60, (current_date - 3 + time '11:00')::timestamptz, time '11:00',
                    1 << (extract(isodow FROM current_date + 2)::int - 1) FROM runs WHERE id=@alice_queued;
            UPDATE cron_jobs SET deliver_to_origin=TRUE WHERE id=@due;
            INSERT INTO cron_job_runs (cron_job_id, run_id, owner_user_id, agent_id, conversation_id, scheduled_for)
                VALUES (@due, @bob_running, @bob, @bob_agent, @bob_conversation, clock_timestamp());
            INSERT INTO device_action_confirmations (id, owner_user_id, conversation_id, run_conversation_id, run_id, tool_execution_id, device_id, node, tool_name, summary, findings, once_only, expires_at)
                VALUES (gen_random_uuid(), @bob, @bob_conversation, @bob_conversation, @bob_running, @bob_tool, @device, 'pc', 'exec', 'Run it?', '[]', FALSE, clock_timestamp()+interval '1 hour');
            """, ("alice", alice), ("alice_conversation", aliceWork.Conversation), ("alice_running", aliceWork.RunningRun), ("calendar", calendar), ("alice_agent", aliceWork.Agent),
            ("alice_queued", aliceWork.QueuedRun), ("due", due), ("bob_running", bobWork.RunningRun), ("bob", bob), ("bob_agent", bobWork.Agent), ("bob_conversation", bobWork.Conversation),
            ("bob_tool", bobWork.Tool), ("device", device));
        var epochBefore = await rig.ScalarAsync<long>("SELECT restore_epoch FROM harness_instance");
        var stampBefore = await rig.ScalarAsync<string>("SELECT security_stamp FROM user_credentials WHERE user_id=@id", ("id", bob));
        var routeBefore = await rig.ScalarAsync<long>("SELECT generation FROM channel_routes WHERE binding_id=@id", ("id", binding));
        var scopeEpochBefore = await rig.ScalarAsync<long>("SELECT autonomous_epoch FROM execution_scopes WHERE id=@id", ("id", bobWork.Scope));

        // The serving role would silently see no rows, so it is refused, leaving nothing half done.
        var fence = await File.ReadAllTextAsync(ScriptPath("restore-fence.sql"), Token);
        var reset = await File.ReadAllTextAsync(ScriptPath("companion-restore-reset.sql"), Token);
        foreach (var script in new[] { fence, reset })
        {
            await using var restricted = new NpgsqlConnection($"{rig.Cs};Options=-c role={PrivatePostgresSchema.RuntimeRole}");
            await restricted.OpenAsync(Token);
            await using var refuse = new NpgsqlCommand(script, restricted);
            await Assert.ThrowsAsync<PostgresException>(() => refuse.ExecuteNonQueryAsync(Token));
        }
        Assert.Equal(epochBefore, await rig.ScalarAsync<long>("SELECT restore_epoch FROM harness_instance"));

        foreach (var script in new[] { fence, reset, fence, reset }) // Repeating is safe.
            await rig.ExecAsync(script);

        Assert.Equal(epochBefore + 2, await rig.ScalarAsync<long>("SELECT restore_epoch FROM harness_instance"));
        var cutoff = await rig.ScalarAsync<DateTime>("SELECT recovery_cutoff FROM harness_instance");
        Assert.True(cutoff > DateTime.UtcNow.AddMinutes(-5));

        // Browser and capabilities, for both owners.
        foreach (var browser in new[] { aliceBrowser, bobBrowser })
        {
            using var refused = await browser.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM account_invitations WHERE consumed_at IS NULL AND revoked_at IS NULL"));
        Assert.NotEqual(stampBefore, await rig.ScalarAsync<string>("SELECT security_stamp FROM user_credentials WHERE user_id=@id", ("id", bob)));

        // A restored Ready claim is no authority over a Pod.
        Assert.Equal("unavailable", await rig.ScalarAsync<string>("SELECT state FROM user_execution_runtimes WHERE owner_user_id=@id", ("id", alice)));

        // Every effect-capable queue, for both owners; nothing runs on the next claim.
        foreach (var work in new[] { aliceWork, bobWork })
        {
            Assert.Equal("failed", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.QueuedRun)));
            Assert.Equal("failed", await rig.ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", work.RunningRun)));
            Assert.Equal("execution_failed", await rig.ScalarAsync<string>("SELECT status FROM tool_executions WHERE id=@id", ("id", work.Tool)));
            Assert.Equal("interrupted", await rig.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", work.RunningJob)));
        }
        Assert.Null(await RunWorker.ClaimForOwnerAsync(rig.Cs, bob, Token, [], [], []));
        Assert.Equal(scopeEpochBefore + 2, await rig.ScalarAsync<long>("SELECT autonomous_epoch FROM execution_scopes WHERE id=@id", ("id", bobWork.Scope)));
        Assert.Equal("failed", await rig.ScalarAsync<string>("SELECT status FROM channel_outbox WHERE binding_id=@id", ("id", binding)));

        // The missed-run decision: a recurring job is due after the cutoff and on its phase; a one-shot does not fire; a future one is untouched.
        Assert.True(await rig.ScalarAsync<bool>("SELECT next_run_at > clock_timestamp() AND pending_due_at IS NULL FROM cron_jobs WHERE id=@id", ("id", due)));
        Assert.True(await rig.ScalarAsync<bool>("SELECT next_run_at > clock_timestamp() + interval '300 days' FROM cron_jobs WHERE id=@id", ("id", oneShot)));
        Assert.True(await rig.ScalarAsync<bool>("SELECT next_run_at < clock_timestamp() + interval '31 minutes' FROM cron_jobs WHERE id=@id", ("id", future)));

        // On its own weekday at its own time, never merely some number of days later.
        Assert.True(await rig.ScalarAsync<bool>("SELECT next_run_at = (current_date + 2 + local_time)::timestamptz FROM cron_jobs WHERE id=@id", ("id", calendar)));
        Assert.Equal("unavailable", await rig.ScalarAsync<string>("SELECT delivery FROM cron_job_runs WHERE run_id=@id", ("id", bobWork.RunningRun)));
        Assert.Equal("cancelled", await rig.ScalarAsync<string>("SELECT status FROM device_action_confirmations WHERE device_id=@id", ("id", device)));

        // A waiting message becomes a turn, so the conversation still shows it, but one that does not run, now or once a question is answered.
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM run_steering_requests WHERE delivery_status='pending' AND content LIKE 'Waiting %'"));
        Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM runs WHERE status IN ('queued', 'running')"));
        Assert.Equal(3L, await rig.ScalarAsync<long>("SELECT count(*) FROM messages m JOIN runs r ON r.id=m.run_id WHERE m.content LIKE 'Waiting %' AND r.status='failed'"));

        // Ingress: the route's generation began at the fence, so an older or undated redelivery is refused even with its receipt lost.
        var startedAt = await rig.ScalarAsync<DateTime>("SELECT generation_started_at FROM channel_routes WHERE binding_id=@id", ("id", binding));
        Assert.True(await rig.ScalarAsync<long>("SELECT generation FROM channel_routes WHERE binding_id=@id", ("id", binding)) > routeBefore);
        var enabled = await rig.ScalarAsync<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding));
        Assert.True(enabled);
        Assert.Equal("owner_ineligible", await rig.ScalarAsync<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id AND NOT enabled", ("id", suspendedBinding)));
        Assert.Equal(suspendedGeneration, await rig.ScalarAsync<long>("SELECT generation FROM channel_routes WHERE binding_id=@id", ("id", suspendedBinding)));
        var route = new ChannelRoute(binding, alice, 1, startedAt, true);
        Assert.Equal("provenance_too_old", ChannelRoutingProvenance(route, startedAt.AddSeconds(-1)));
        Assert.Equal("provenance_ambiguous", ChannelRoutingProvenance(route, null));
        Assert.Null(ChannelRoutingProvenance(route, startedAt.AddSeconds(1)));

        // Companion: both owners' registrations and setups, across owners, with fresh enrollment required.
        Assert.Equal("revoked", await rig.ScalarAsync<string>("SELECT state FROM companion_devices WHERE id=@id", ("id", device)));
        Assert.Equal("revoked", await rig.ScalarAsync<string>("SELECT state FROM companion_enrollments WHERE id=@id", ("id", enrollment)));

        // Authority comes back only through a fresh login.
        using var fresh = await rig.LoggedInAsync(bobName);
        using var me = await fresh.SendAsync(HttpMethod.Get, "/api/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        // A backup from before heartbeats (schema 62) knows no kind of scheduled job, and is fenced by this script as well.
        await rig.ExecAsync("ALTER TABLE cron_jobs DROP COLUMN kind CASCADE");
        await rig.ExecAsync(fence);
        Assert.Equal(epochBefore + 3, await rig.ScalarAsync<long>("SELECT restore_epoch FROM harness_instance"));
    }

    private static string? ChannelRoutingProvenance(ChannelRoute route, DateTime? occurredAt) =>
        ChannelRouteAdmission.ProvenanceRefusal(route, occurredAt, DateTime.UtcNow);

    [Fact]
    public void Retention_NativeSessionFilesAreBoundedAndNothingElseInTheHomeIsTouched()
    {
        var root = Directory.CreateTempSubdirectory("harness-native-retention-").FullName;
        try
        {
            var owner = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var settings = new OwnerRuntimeSettings("harness-execution", "node", "exec", "native", "/h/w", "/h/n", "/h/c", "/h/t", root, root, Path.Combine(root, "control"), 2,
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
            var files = new OwnerRuntimeFiles(settings);
            var home = settings.ServerNativeHome(owner);
            string Write(string relative, TimeSpan age, long length = 1)
            {
                var path = Path.Combine(home, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var stream = File.Create(path)) stream.SetLength(length); // Sparse: a budget test needs no real gigabytes.
                File.SetLastWriteTimeUtc(path, (now - age).UtcDateTime);
                return path;
            }
            var old = TimeSpan.FromDays(31);
            var recent = TimeSpan.FromDays(1);
            var expired = new[]
            {
                Write("codex/sessions/2026/01/01/rollout-old.jsonl", old), Write("claude/config/projects/-work/old.jsonl", old),
                Write("codex/archived_sessions/rollout-old.jsonl", old), Write("claude/config/history.jsonl", old)
            };
            var kept = new[]
            {
                Write("codex/sessions/2026/11/01/rollout-new.jsonl", recent), Write("claude/config/projects/-work/new.jsonl", recent),
                // As old as anything, and none of it session state.
                Write("codex/auth.json", old), Write("claude/config/.credentials.json", old), Write("codex/.harness/authentication-scope", old),
                Write("claude/.harness/authentication-scope", old), Write("codex/config.toml", old), Write("codex/work/file", old)
            };

            // Without a backing store this is another disk: nothing to reclaim, and no claim that it did.
            Assert.Equal(0, files.SweepNativeSessions(owner, now));
            File.WriteAllText(Path.Combine(root, WorkspaceSettings.BackingMarkerName), "");

            Assert.Equal(expired.Length, files.SweepNativeSessions(owner, now));
            foreach (var path in expired) Assert.False(File.Exists(path), path);
            foreach (var path in kept) Assert.True(File.Exists(path), path);
            Assert.False(Directory.Exists(Path.Combine(home, "codex/sessions/2026/01")), "An emptied directory goes with its files.");
            Assert.True(Directory.Exists(Path.Combine(home, "codex/sessions")));

            // Past the budget, oldest first, even inside the age window.
            var older = Write("codex/sessions/2026/11/02/big-older.jsonl", TimeSpan.FromDays(3), OwnerRuntimeFiles.NativeSessionBudgetBytes);
            var newer = Write("codex/sessions/2026/11/03/big-newer.jsonl", TimeSpan.FromHours(1), OwnerRuntimeFiles.NativeSessionBudgetBytes - 1024);
            Assert.Equal(1, files.SweepNativeSessions(owner, now));
            Assert.False(File.Exists(older));
            Assert.True(File.Exists(newer));

            // A link in the home is not followed, whichever step of the path it is.
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            var target = Path.Combine(outside, "precious.jsonl");
            File.WriteAllText(target, "x");
            File.SetLastWriteTimeUtc(target, (now - old).UtcDateTime);
            Directory.Delete(Path.Combine(home, "codex/archived_sessions"), recursive: true);
            Directory.CreateSymbolicLink(Path.Combine(home, "codex/archived_sessions"), outside);
            Directory.CreateSymbolicLink(Path.Combine(home, "claude/config/sessions"), outside);
            File.CreateSymbolicLink(Path.Combine(home, "codex/history.jsonl"), target);
            files.SweepNativeSessions(owner, now);
            Assert.True(File.Exists(target));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AC64_AWorkFenceCancelsOnlyItsOwnersLiveWorkAndCanBeLeftAtAnyTime()
    {
        var fence = new OwnerWorkFence(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = "Host=unused.invalid" }).Build());
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var first = fence.Enter(alice, CancellationToken.None);
        var second = fence.Enter(alice, CancellationToken.None);
        using var other = fence.Enter(bob, CancellationToken.None);
        var idle = fence.WhenIdle(alice);
        second.Dispose();
        Assert.False(idle.IsCompleted);
        fence.Cancel(alice);
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(other.Token.IsCancellationRequested);
        first.Dispose();
        first.Dispose();
        await idle.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(fence.WhenIdle(alice).IsCompleted);
        Assert.False(fence.WhenIdle(bob).IsCompleted);
        fence.Cancel(alice); // Nothing live, and nothing remembered: new work is refused by account state, not by this.
        using var later = fence.Enter(alice, CancellationToken.None);
        Assert.False(later.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task AWorkFenceSignalsEveryScopeEvenIfCancellationCallbacksThrow()
    {
        var fence = new OwnerWorkFence(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = "Host=unused.invalid" }).Build());
        var owner = Guid.NewGuid();
        using var first = fence.Enter(owner, CancellationToken.None);
        using var second = fence.Enter(owner, CancellationToken.None);
        using var throwingFirst = first.Token.Register(() => throw new InvalidOperationException("First callback failed."));
        using var throwingSecond = second.Token.Register(() => throw new InvalidOperationException("Second callback failed."));
        var idle = fence.WhenIdle(owner);

        Assert.Equal(2, fence.Cancel(owner));
        Assert.True(first.Token.IsCancellationRequested);
        Assert.True(second.Token.IsCancellationRequested);
        Assert.False(idle.IsCompleted);
        first.Dispose();
        second.Dispose();
        await idle.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    // Background work is chosen from a read of who is active, then enters its fence. A disablement in between cancels nothing,
    // so the work rechecks the account after entering; and work already live holds settlement back until it has left.
    [PostgreSqlFact]
    public async Task AC64_BackgroundWorkChosenBeforeADisablementIsRefusedAndLiveWorkHoldsSettlement()
    {
        await using var rig = await StartAsync();
        var (_, adminName) = await rig.AccountAsync(AccountRoles.Administrator);
        var (targetId, _) = await rig.AccountAsync();
        using var admin = await rig.LoggedInAsync(adminName);
        var fence = rig.Factory.Services.GetRequiredService<OwnerWorkFence>();
        // Live when the account is disabled, and slow to leave: a provider call that has not seen its cancellation yet.
        var held = await fence.EnterActiveAsync(targetId, Token);

        using (var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{targetId}/disable"))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(held.Token.IsCancellationRequested);
        var settling = (await ListedAsync(admin, targetId)).GetProperty("settlement");
        Assert.Equal("settling", settling.GetProperty("phase").GetString());
        Assert.Equal("background_work_live", settling.GetProperty("blocker").GetString());

        // Work picked before the disablement enters after it: refused before it starts, and nothing of it stays live.
        await Assert.ThrowsAsync<OwnerWorkRefusedException>(() => fence.EnterActiveAsync(targetId, Token));
        var idle = fence.WhenIdle(targetId);
        Assert.False(idle.IsCompleted);
        held.Dispose();
        await idle.WaitAsync(TimeSpan.FromSeconds(5), Token);

        await rig.DueNowAsync(targetId);
        await rig.PassAsync();
        Assert.Equal("settled", (await ListedAsync(admin, targetId)).GetProperty("settlement").GetProperty("phase").GetString());
    }

    // A fenced manual compaction ends as an outcome, not as a fault of its supervisor, which would stop the host.
    [PostgreSqlFact]
    public async Task AC64_AFencedManualCompactionIsDeferredAndTheServiceKeepsRunning()
    {
        await using var rig = await StartAsync();
        var (targetId, _) = await rig.AccountAsync();
        var fence = rig.Factory.Services.GetRequiredService<OwnerWorkFence>();
        var provider = new ProviderConfig(Guid.NewGuid(), targetId, "Manual fixture", ProviderTypes.Vllm,
            new Uri("http://unused.invalid/"), "fixture", TimeSpan.FromSeconds(30), true, 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compactions = 0;
        using var service = new ManualConversationCompactionService(async (_, _, _, token) =>
        {
            Interlocked.Increment(ref compactions);
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new("no_eligible_history", "Unreachable.");
        }, NullLogger.Instance, fence);
        await service.StartAsync(Token);
        try
        {
            var (running, refused) = (Guid.NewGuid(), Guid.NewGuid());
            Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(targetId, running, provider));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            fence.Cancel(targetId);
            // Disabled before the next one enters: it never reaches the compaction.
            await rig.ExecAsync("UPDATE users SET state='disabled' WHERE id=@id", ("id", targetId));
            Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(targetId, refused, provider));
            // Each identity is admitted again once its outcome was observed, which a faulted supervisor never does.
            foreach (var conversation in new[] { running, refused })
                await TestWait.UntilAsync(() => Task.FromResult(service.TrySchedule(targetId, conversation, provider) == ManualCompactionAdmission.Accepted));
            Assert.False(service.ExecuteTask!.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref compactions));
        }
        finally { await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), Token); }
    }

    // A settlement step failing in a way nobody anticipated, and the database refusing even the record of it, still leave the
    // worker's pass standing: each account keeps its own row and backoff.
    [PostgreSqlFact]
    public async Task AC64_AnUnexpectedFailureAndAStalledBlockerRecordNeverStopThePass()
    {
        await using var rig = await StartAsync();
        var (targetId, _) = await rig.AccountAsync();
        await rig.ExecAsync("UPDATE users SET state='disabled' WHERE id=@id", ("id", targetId));
        await using var holder = new NpgsqlConnection(rig.Cs);
        await holder.OpenAsync(Token);
        await using var held = await holder.BeginTransactionAsync(Token);
        rig.Runtimes.BeforeStop = async owner =>
        {
            // The row is locked as the failure is recorded, so its five-second write times out.
            await using var lockRow = new NpgsqlCommand("SELECT 1 FROM account_lifecycle_settlements WHERE user_id=@id FOR UPDATE", holder, held);
            lockRow.Parameters.AddWithValue("id", owner);
            await lockRow.ExecuteScalarAsync(Token);
            throw new NotSupportedException("A defect in a settlement step.");
        };
        Assert.Equal(1, await rig.PassAsync());
        await held.RollbackAsync(Token);
        // Nothing could be recorded: the claim's lease holds the row back, and it comes due again after it.
        Assert.Null(await rig.ScalarAsync<string>("SELECT blocker FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
        Assert.True(await rig.ScalarAsync<bool>("SELECT retry_at > clock_timestamp() FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));

        rig.Runtimes.BeforeStop = _ => throw new NotSupportedException("A defect in a settlement step.");
        await rig.DueNowAsync(targetId);
        Assert.Equal(1, await rig.PassAsync());
        Assert.Equal("settlement_failed", await rig.ScalarAsync<string>("SELECT blocker FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));

        rig.Runtimes.BeforeStop = null;
        await rig.DueNowAsync(targetId);
        Assert.Equal(1, await rig.PassAsync());
        Assert.Equal("settled", await rig.ScalarAsync<string>("SELECT phase FROM account_lifecycle_settlements WHERE user_id=@id", ("id", targetId)));
    }
}
