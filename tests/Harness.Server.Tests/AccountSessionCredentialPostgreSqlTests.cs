using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Credential writes racing logins, lockout counting, reset completion and the session store's own fences (spec 5.3, 6.1, 20.3,
// AC06, AC77). Races are held at a barrier, never timed.
public sealed partial class AccountSessionPostgreSqlTests
{
    private const string WrongPassword = "the wrong horse battery";
    private const string NextPassword = "a different horse battery staple";

    /// <summary>Holds the next verifications until released, so a test can change an account between a login's read and its write.</summary>
    private sealed class GatedHasher : IPasswordHasher<HarnessAccount>
    {
        private readonly PasswordHasher<HarnessAccount> _real = new();
        private readonly ManualResetEventSlim _release = new(true);
        private CountdownEvent _arrived = new(0);
        private int _held;

        internal void Hold(int count)
        {
            _release.Reset();
            _arrived = new CountdownEvent(count);
            Volatile.Write(ref _held, count);
        }

        internal Task ArrivedAsync() =>
            Task.Run(() => Assert.True(_arrived.Wait(TimeSpan.FromSeconds(30)), "The held verifications never arrived."));

        internal void Release() => _release.Set();

        public string HashPassword(HarnessAccount user, string password) => _real.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(HarnessAccount user, string hashedPassword, string providedPassword)
        {
            if (Interlocked.Decrement(ref _held) >= 0)
            {
                _arrived.Signal();
                if (!_release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("A held verification was never released.");
            }
            return _real.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    private static Action<IServiceCollection> With(GatedHasher hasher) => services =>
    {
        services.RemoveAll<IPasswordHasher<HarnessAccount>>();
        services.AddSingleton<IPasswordHasher<HarnessAccount>>(hasher);
    };

    private static async Task<object?> ScalarAsync(string connectionString, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync();
    }

    // Self-service recovery exists only with mail saved, which is once per database, so these get a schema of their own.
    private static async Task<(PrivatePostgresSchema Schema, Fixture Fixture)> StartWithMailAsync(Action<IServiceCollection>? configureServices = null)
    {
        var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "unused", "unused"));
        var fixture = new Fixture { ConnectionString = schema.ConnectionString, Factory = new RealSessionFactory(schema.ConnectionString, configureServices) };
        var (admin, _) = await fixture.AccountAsync(AccountRoles.Administrator);
        await fixture.Factory.Services.GetRequiredService<AccountMailService>()
            .SaveSettingsAsync(admin, "mail.invalid", 25, null, null, "from@example.test", CancellationToken.None);
        return (schema, fixture);
    }

    private static async Task VerifyRecoveryAddressAsync(string connectionString, Guid id) =>
        await ScalarAsync(connectionString, """
            UPDATE users SET recovery_email='owner@example.test', normalized_recovery_email='owner@example.test', recovery_email_confirmed=TRUE
            WHERE id=@id
            """, id);

    // The link a reset mail carries, made the way RequestResetAsync makes it.
    private static async Task<string> ResetCapabilityAsync(RealSessionFactory factory, Guid id)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<HarnessAccount>>();
        var token = await users.GeneratePasswordResetTokenAsync((await users.FindByIdAsync(id.ToString("D")))!);
        return $"{id:D}.{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(token)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    /// <summary>Time that moves only when a test moves it, firing whatever timers fall due on the way.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        internal SemaphoreSlim Created { get; } = new(0);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            Created.Release();
            return timer;
        }

        internal void Advance(TimeSpan by)
        {
            DateTimeOffset end;
            lock (_gate) end = _now + by;
            while (true)
            {
                ManualTimer? due;
                lock (_gate)
                {
                    due = _timers.Where(timer => timer.Due <= end).MinBy(timer => timer.Due);
                    if (due is null)
                    {
                        _now = end;
                        return;
                    }
                    _now = due.Due;
                    if (due.Period > TimeSpan.Zero) due.Due += due.Period;
                    else _timers.Remove(due);
                }
                due.Callback(due.State);
            }
        }

        private sealed class ManualTimer(ManualTime time, TimerCallback callback, object? state) : ITimer
        {
            internal DateTimeOffset Due { get; set; }
            internal TimeSpan Period { get; private set; }
            internal TimerCallback Callback => callback;
            internal object? State => state;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (time._gate)
                {
                    time._timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = time._now + dueTime;
                    Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
                    time._timers.Add(this);
                }
                return true;
            }

            public void Dispose()
            {
                lock (time._gate) time._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>One of AccountSessionPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class AccountSessionCredentialPostgreSqlCases
    {
        // Spec 5.3: a password change ends every other session at once, not only through a stamp a later write could carry forward.
        // A recovery-address change carries forward only the sessions that were current, so it revives none that a change fenced.
        [PostgreSqlFact]
        public async Task APasswordChangeEndsOtherSessionsAndAnAddressChangeRevivesNoFencedOne()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            using var owner = await fixture.LoggedInAsync(username);
            using var stolen = await fixture.LoggedInAsync(username);
            using (var changed = await owner.SendAsync(HttpMethod.Post, "/api/account/password", new { currentPassword = Password, newPassword = NextPassword }))
                Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
            Assert.Equal(true, await ScalarAsync(fixture.ConnectionString, "SELECT revoked_at IS NOT NULL FROM user_sessions WHERE id=@id", Guid.Parse(stolen.Context!)));
            using (var ended = await stolen.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);

            // A stamp moved outside this process fences a session without revoking its row.
            using var fenced = await fixture.LoggedInAsync(username, NextPassword);
            await ScalarAsync(fixture.ConnectionString, "UPDATE user_credentials SET security_stamp=md5(random()::text) WHERE user_id=@id", id);
            using var current = await fixture.LoggedInAsync(username, NextPassword);
            using (var list = await current.SendAsync(HttpMethod.Get, "/api/account/sessions"))
            {
                var listed = (await list.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Select(session => session.GetProperty("id").GetString()).ToArray();
                Assert.Equal([current.Context], listed);
            }
            var resets = fixture.Factory.Services.GetRequiredService<AccountResetStore>();
            var capability = Assert.IsType<string>(await resets.BeginEmailChangeAsync(id, "new@example.test", CancellationToken.None));
            Assert.True(await resets.CompleteEmailChangeAsync(capability, CancellationToken.None));
            using (var still = await fenced.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal(HttpStatusCode.Unauthorized, still.StatusCode);
            using var kept = await current.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        }

        // AC77: a session is created only for the credential and authorization the password was checked against. A reset or role
        // change committing while a login verifies the old password leaves that login with nothing.
        [PostgreSqlFact]
        public async Task ALoginRacingACredentialOrRoleChangeGetsNoSession()
        {
            var hasher = new GatedHasher();
            await using var fixture = await StartAsync(With(hasher));
            var (id, username) = await fixture.AccountAsync();
            foreach (var change in new[]
            {
                "UPDATE user_credentials SET security_stamp=md5(random()::text) WHERE user_id=@id",
                "UPDATE users SET authorization_revision=authorization_revision+1 WHERE id=@id"
            })
            {
                using var browser = fixture.Factory.NewBrowser();
                await browser.StateAsync();
                hasher.Hold(1);
                var login = browser.SendAsync(HttpMethod.Post, "/api/auth/login", new { username, password = Password });
                await hasher.ArrivedAsync();
                await ScalarAsync(fixture.ConnectionString, change, id);
                hasher.Release();
                using var response = await login;
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.Equal("invalid_credentials", await CodeAsync(response));
                Assert.Equal(0L, await ScalarAsync(fixture.ConnectionString, "SELECT count(*) FROM user_sessions WHERE user_id=@id AND revoked_at IS NULL", id));
            }
            using var undisturbed = await fixture.LoggedInAsync(username);
            using var me = await undisturbed.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        // Spec 20.3: ten failures lock login. Every failure here reads the account before any of them writes, which is when a count
        // kept on each request's copy came out as one.
        [PostgreSqlFact]
        public async Task ConcurrentFailuresAllCountTowardTheLockout()
        {
            var hasher = new GatedHasher();
            await using var fixture = await StartAsync(With(hasher));
            var (id, username) = await fixture.AccountAsync();
            var browsers = Enumerable.Range(0, 10).Select(_ => fixture.Factory.NewBrowser()).ToArray();
            try
            {
                foreach (var browser in browsers) await browser.StateAsync();
                hasher.Hold(browsers.Length);
                var attempts = browsers.Select(browser => browser.SendAsync(HttpMethod.Post, "/api/auth/login", new { username, password = WrongPassword })).ToArray();
                await hasher.ArrivedAsync();
                hasher.Release();
                foreach (var attempt in await Task.WhenAll(attempts))
                    using (attempt) Assert.Equal(HttpStatusCode.Unauthorized, attempt.StatusCode);
            }
            finally
            {
                foreach (var browser in browsers) browser.Dispose();
            }
            var end = Assert.IsType<DateTime>(await ScalarAsync(fixture.ConnectionString, "SELECT lockout_end FROM user_credentials WHERE user_id=@id", id));
            Assert.True(end > DateTime.UtcNow);
            using var locked = await fixture.Factory.NewBrowser().LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        }

        // A password change verifies the current password, so it counts failures and honours the lockout as login does.
        [PostgreSqlFact]
        public async Task APasswordChangeCountsWrongPasswordsTowardTheLockout()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(username);
            for (var attempt = 0; attempt < 10; attempt++)
            {
                using var wrong = await browser.SendAsync(HttpMethod.Post, "/api/account/password", new { currentPassword = WrongPassword, newPassword = NextPassword });
                Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            }
            using (var locked = await browser.SendAsync(HttpMethod.Post, "/api/account/password", new { currentPassword = Password, newPassword = NextPassword }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
                Assert.Equal("locked_out", await CodeAsync(locked));
            }
            // The confirmation before a sensitive change says so too, rather than that the right password is wrong.
            using (var locked = await browser.SendAsync(HttpMethod.Post, "/api/auth/reauthenticate", new { password = Password }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
                Assert.Equal("locked_out", await CodeAsync(locked));
            }
            Assert.IsType<DateTime>(await ScalarAsync(fixture.ConnectionString, "SELECT lockout_end FROM user_credentials WHERE user_id=@id", id));
            // Unchanged, and locked like any login.
            using var login = await fixture.Factory.NewBrowser().LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }

        // A request stopped by the end of its session is answered as every later one will be, not as a server error. A recheck that
        // could not reach the database stops requests too; that session goes on, so its page must not be told to sign in again,
        // also while the database still refuses to say.
        [PostgreSqlTheory]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task ARequestStoppedByItsSessionsAuthoritySaysWhetherTheSessionEnded(bool ended, bool readable)
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "unused", "unused"));
            await using var fixture = new Fixture { ConnectionString = schema.ConnectionString, Factory = new RealSessionFactory(schema.ConnectionString) };
            var (id, username) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(username);
            var session = Guid.Parse(browser.Context!);
            await using var holder = new NpgsqlConnection(fixture.ConnectionString);
            await holder.OpenAsync();
            await using var transaction = await holder.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand("SELECT 1 FROM user_sessions WHERE id=@id FOR UPDATE", holder, transaction))
            {
                hold.Parameters.AddWithValue("id", session);
                Assert.Equal(1, await hold.ExecuteScalarAsync());
            }
            var request = browser.SendAsync(HttpMethod.Post, "/api/auth/activity");
            await using (var blocked = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", holder, transaction))
                for (var attempt = 0; attempt < 500 && !(bool)(await blocked.ExecuteScalarAsync())!; attempt++) await Task.Delay(10);
            if (ended)
                await ScalarAsync(fixture.ConnectionString, "UPDATE users SET authorization_revision=authorization_revision+1 WHERE id=@id RETURNING id", id);
            if (!readable) await ExecuteAsync($"REVOKE SELECT ON user_sessions FROM {PrivatePostgresSchema.RuntimeRole}");
            fixture.Factory.Services.GetRequiredService<AccountAuthorityRegistry>().InvalidateSession(session);
            using (var stopped = await request)
            {
                Assert.Equal(ended ? HttpStatusCode.Unauthorized : HttpStatusCode.ServiceUnavailable, stopped.StatusCode);
                Assert.NotEmpty((await stopped.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!);
            }
            await transaction.RollbackAsync();
            if (!readable) await ExecuteAsync($"GRANT SELECT ON user_sessions TO {PrivatePostgresSchema.RuntimeRole}");
            using var next = await browser.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(ended ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, next.StatusCode);

            async Task ExecuteAsync(string sql)
            {
                await using var connection = new NpgsqlConnection(schema.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync();
            }
        }

        // A failed login's update must not write back what it read: an operator recovery or an address change committing while it
        // verified would otherwise be undone, and the old password would work again.
        [PostgreSqlFact]
        public async Task AFailedLoginCannotWriteBackCredentialsOrAnAddressChangedWhileItRan()
        {
            var hasher = new GatedHasher();
            await using var fixture = await StartAsync(With(hasher));
            var (id, username) = await fixture.AccountAsync();
            async Task FailWhileAsync(Func<Task> change)
            {
                using var browser = fixture.Factory.NewBrowser();
                await browser.StateAsync();
                hasher.Hold(1);
                var login = browser.SendAsync(HttpMethod.Post, "/api/auth/login", new { username, password = WrongPassword });
                await hasher.ArrivedAsync();
                await change();
                hasher.Release();
                using var response = await login;
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            var resets = fixture.Factory.Services.GetRequiredService<AccountResetStore>();
            await FailWhileAsync(async () =>
                Assert.True(await resets.CompleteEmailChangeAsync(
                    Assert.IsType<string>(await resets.BeginEmailChangeAsync(id, "new@example.test", CancellationToken.None)), CancellationToken.None)));
            Assert.Equal(true, await ScalarAsync(fixture.ConnectionString,
                "SELECT recovery_email_confirmed AND recovery_email='new@example.test' FROM users WHERE id=@id", id));

            var store = fixture.Factory.Services.GetRequiredService<AccountStore>();
            await FailWhileAsync(async () => Assert.NotNull(await store.OperatorRecoverAsync(id, CancellationToken.None)));
            Assert.Equal(true, await ScalarAsync(fixture.ConnectionString, "SELECT password_hash IS NULL FROM user_credentials WHERE user_id=@id", id));
            using var old = await fixture.Factory.NewBrowser().LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        }

        // The operator command builds its link from Accounts:PublicOrigin. Without one it must refuse before it changes anything: a
        // recovery that revoked the password and then could not print its link would lock the person out with no way back in.
        [PostgreSqlFact]
        public async Task OperatorRecoveryWithoutAPublicOriginChangesNothing()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = fixture.ConnectionString
            }).Build();

            Assert.Equal(78, await AccountOperatorCommand.RunAsync([AccountOperatorCommand.Recover, "--target", id.ToString("D")], configuration));

            Assert.Equal(false, await ScalarAsync(fixture.ConnectionString, "SELECT password_hash IS NULL FROM user_credentials WHERE user_id=@id", id));
            Assert.Equal(0L, await ScalarAsync(fixture.ConnectionString, "SELECT count(*) FROM account_invitations WHERE user_id=@id", id));
            using var login = await fixture.Factory.NewBrowser().LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        // AC02: redemption takes the account row before the invitation, as every administrative writer does. A reissue holding the
        // account and revoking its links then makes the redemption wait and find its link gone, instead of deadlocking with it.
        [PostgreSqlFact]
        public async Task ARedemptionWaitingOnAnAccountWriterFindsItsLinkRevokedInsteadOfDeadlocking()
        {
            await using var fixture = await StartAsync();
            var (admin, _) = await fixture.AccountAsync(AccountRoles.Administrator);
            var store = fixture.Factory.Services.GetRequiredService<AccountStore>();
            var issued = await store.CreatePendingAsync(admin, "n-" + Guid.NewGuid().ToString("N")[..16], "New", AccountRoles.User, CancellationToken.None);
            fixture.Users.Add(issued!.UserId);

            await using var writer = new NpgsqlConnection(fixture.ConnectionString);
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@id FOR UPDATE", writer, transaction))
            {
                hold.Parameters.AddWithValue("id", issued.UserId);
                await hold.ExecuteNonQueryAsync();
            }
            using var scope = fixture.Factory.Services.CreateScope();
            var redeem = store.RedeemAsync(issued.Capability, Password, scope.ServiceProvider.GetRequiredService<UserManager<HarnessAccount>>(), CancellationToken.None);
            await using (var blocked = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", writer, transaction))
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (await blocked.ExecuteScalarAsync() is not true)
                {
                    Assert.True(DateTime.UtcNow < deadline, "The redemption never waited on the account row.");
                    Assert.False(redeem.IsCompleted);
                    await Task.Delay(20);
                }
            }
            await using (var revoke = new NpgsqlCommand(
                "UPDATE account_invitations SET revoked_at=clock_timestamp() WHERE user_id=@id AND consumed_at IS NULL AND revoked_at IS NULL", writer, transaction))
            {
                revoke.Parameters.AddWithValue("id", issued.UserId);
                Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
            }
            await transaction.CommitAsync();
            var result = await redeem;
            Assert.False(result.Succeeded);
            Assert.Equal("capability_invalid", Assert.Single(result.Errors).Code);
            Assert.Equal(AccountStates.Pending, await ScalarAsync(fixture.ConnectionString, "SELECT state FROM users WHERE id=@id", issued.UserId));
        }

        // Reset tokens come only from self-service recovery. Without saved mail or a verified address that route is absent, so a token
        // reaching it anyway is refused like a forged one, and spends nothing.
        [PostgreSqlFact]
        public async Task AResetNeedsSavedMailAndAVerifiedAddress()
        {
            await using (var unmailed = await StartAsync())
            {
                var (id, username) = await unmailed.AccountAsync();
                await VerifyRecoveryAddressAsync(unmailed.ConnectionString, id);
                using var browser = unmailed.Factory.NewBrowser();
                await browser.StateAsync();
                using (var refused = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete",
                    new { capability = await ResetCapabilityAsync(unmailed.Factory, id), password = NextPassword }))
                    Assert.Equal("capability_invalid", await CodeAsync(refused));
                using var unchanged = await unmailed.Factory.NewBrowser().LoginAsync(username, Password);
                Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
            }

            var (schema, fixture) = await StartWithMailAsync();
            await using var schemaScope = schema;
            await using var fixtureScope = fixture;
            var (accountId, accountName) = await fixture.AccountAsync();
            using var page = fixture.Factory.NewBrowser();
            await page.StateAsync();
            var capability = await ResetCapabilityAsync(fixture.Factory, accountId);
            using (var unverified = await page.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = NextPassword }))
                Assert.Equal("capability_invalid", await CodeAsync(unverified));
            await VerifyRecoveryAddressAsync(fixture.ConnectionString, accountId);
            using (var completed = await page.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = NextPassword }))
                Assert.Equal(HttpStatusCode.NoContent, completed.StatusCode);
            using var signedIn = await fixture.Factory.NewBrowser().LoginAsync(accountName, NextPassword);
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        // Spec 20.1 audits service changes; and a recovery address costs a verification mail, so its route is limited per account
        // before it can crowd reset mail out of the bounded queue.
        [PostgreSqlFact]
        public async Task MailSettingChangesAreAuditedAndRecoveryAddressMailIsLimitedPerAccount()
        {
            var (schema, fixture) = await StartWithMailAsync();
            await using var schemaScope = schema;
            await using var fixtureScope = fixture;
            var (adminId, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var admin = await fixture.LoggedInAsync(adminName);
            var settings = new { host = "mail.invalid", port = 587, fromAddress = "from@example.test" };
            using (var saved = await admin.SendAsync(HttpMethod.Put, "/api/admin/mail-settings", settings))
                Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
            using (var cleared = await admin.SendAsync(HttpMethod.Delete, "/api/admin/mail-settings"))
                Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
            Assert.Equal(new[] { "mail.settings.save", "mail.settings.clear" }, (string[])(await ScalarAsync(fixture.ConnectionString,
                "SELECT array_agg(action ORDER BY id) FROM account_audit_events WHERE actor_user_id=@id AND action LIKE 'mail.%'", adminId))!);
            using (var again = await admin.SendAsync(HttpMethod.Put, "/api/admin/mail-settings", settings))
                Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);

            var (_, userName) = await fixture.AccountAsync();
            using var user = await fixture.LoggedInAsync(userName);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                using var accepted = await user.SendAsync(HttpMethod.Put, "/api/account/recovery-email", new { email = $"owner{attempt}@example.test" });
                Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            }
            using var limited = await user.SendAsync(HttpMethod.Put, "/api/account/recovery-email", new { email = "one-more@example.test" });
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }

        // Recovery mail is sent after its response and a failure is only logged, so the test route is how an Administrator learns
        // whether the saved settings deliver: it waits for the mail server and says at which stage it failed.
        [PostgreSqlFact]
        public async Task AMailTestReportsWhyDeliveryFailedAndIsAudited()
        {
            var (schema, fixture) = await StartWithMailAsync();
            await using var schemaScope = schema;
            await using var fixtureScope = fixture;
            var (adminId, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var admin = await fixture.LoggedInAsync(adminName);
            // The fixture starts with mail settings saved; without any there is nothing to test.
            using (var cleared = await admin.SendAsync(HttpMethod.Delete, "/api/admin/mail-settings"))
                Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
            using (var unconfigured = await admin.SendAsync(HttpMethod.Post, "/api/admin/mail-settings/test", new { to = "someone@example.test" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, unconfigured.StatusCode);
                Assert.Equal("email_recovery_unavailable", await CodeAsync(unconfigured));
            }
            // A port nothing listens on: bound, then released.
            int closedPort;
            using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                probe.Start();
                closedPort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            }
            using (var saved = await admin.SendAsync(HttpMethod.Put, "/api/admin/mail-settings", new { host = "127.0.0.1", port = closedPort, fromAddress = "from@example.test" }))
                Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
            using (var invalid = await admin.SendAsync(HttpMethod.Post, "/api/admin/mail-settings/test", new { to = "not an address" }))
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (var failed = await admin.SendAsync(HttpMethod.Post, "/api/admin/mail-settings/test", new { to = "someone@example.test" }))
            {
                Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
                var body = await failed.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("mail_delivery_failed", body.GetProperty("code").GetString());
                Assert.StartsWith("The mail server could not be reached", body.GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            Assert.Equal("failed", await ScalarAsync(fixture.ConnectionString,
                "SELECT outcome FROM account_audit_events WHERE actor_user_id=@id AND action='mail.settings.test'", adminId));

            var (_, userName) = await fixture.AccountAsync();
            using var user = await fixture.LoggedInAsync(userName);
            using var denied = await user.SendAsync(HttpMethod.Post, "/api/admin/mail-settings/test", new { to = "someone@example.test" });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        [Fact]
        public void AMailFailureNamesItsStageAndBoundsTheServersText()
        {
            Assert.Equal("The mail server refused the username and password: 535 bad credentials.",
                AccountMailService.DescribeFailure(new MailKit.Security.AuthenticationException("535 bad credentials.")));
            Assert.StartsWith("The mail server could not be reached: ",
                AccountMailService.DescribeFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)), StringComparison.Ordinal);
            var bounded = AccountMailService.DescribeFailure(new InvalidOperationException(new string('x', 5000) + "\r\nsecond line"));
            Assert.StartsWith("The message could not be sent: xxx", bounded, StringComparison.Ordinal);
            Assert.True(bounded.Length < 460);
            Assert.EndsWith("x second line.", AccountMailService.DescribeFailure(new InvalidOperationException("x\r\n  second line")), StringComparison.Ordinal);
            Assert.DoesNotContain('\n', bounded);
            Assert.Equal("The message could not be sent.", AccountMailService.DescribeFailure(new InvalidOperationException("")));
            // MailKit's text for a trusted private CA whose certificate names no revocation list, from a real STARTTLS server.
            var revocation = AccountMailService.DescribeFailure(new MailKit.Security.SslHandshakeException(
                "An error occurred while attempting to establish an SSL or TLS connection.\n\nThe server's SSL certificate could not be validated for the following reasons:\n" +
                "\u2022 The server certificate has the following errors:\n  \u2022 unable to get certificate CRL\n  \u2022 unable to get certificate CRL\n"));
            Assert.Equal("A secure connection could not be established (the port must offer TLS on 465 or STARTTLS otherwise, and the server's certificate must be " +
                "trusted here and name a revocation list or OCSP responder this server can reach): An error occurred while attempting to establish an SSL or TLS " +
                "connection. The server's SSL certificate could not be validated for the following reasons: \u2022 The server certificate has the following errors: " +
                "\u2022 unable to get certificate CRL.", revocation);
        }

        // The account's own routes say what the person needs: the confirmed recovery address is the account's to read (and no
        // Administrator's), and a refused password confirmation names only the password it asked for.
        [PostgreSqlFact]
        public async Task RecoveryEmailChangesRetireOlderPendingLinksBeforeTheyCanBeConfirmed()
        {
            await using var fixture = await StartAsync();
            var (owner, _) = await fixture.AccountAsync();
            var token = TestContext.Current.CancellationToken;
            var resets = fixture.Factory.Services.GetRequiredService<AccountResetStore>();

            // Reproduce rows left by overlapping issuances on older builds.
            var older = AccountCapability.Create();
            var newer = AccountCapability.Create();
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(fixture.ConnectionString, """
                INSERT INTO account_email_verifications (token_hash, user_id, normalized_email, expires_at) VALUES
                    (@older, @id, 'older@example.test', clock_timestamp() + interval '20 minutes'),
                    (@newer, @id, 'newer@example.test', clock_timestamp() + interval '25 minutes');
                """, ("older", AccountCapability.Hash(older)), ("newer", AccountCapability.Hash(newer)), ("id", owner));
            Assert.False(await resets.CompleteEmailChangeAsync(older, token));
            Assert.True(await resets.CompleteEmailChangeAsync(newer, token));
            Assert.False(await resets.CompleteEmailChangeAsync(older, token));
            Assert.Equal("newer@example.test", await ScalarAsync(fixture.ConnectionString, "SELECT recovery_email FROM users WHERE id=@id", owner));

            var issued = await Task.WhenAll(
                resets.BeginEmailChangeAsync(owner, "next@example.test", token),
                resets.BeginEmailChangeAsync(owner, "other@example.test", token));
            Assert.All(issued, link => Assert.NotNull(link));
            Assert.Equal(1L, await ScalarAsync(fixture.ConnectionString,
                "SELECT count(*) FROM account_email_verifications WHERE user_id=@id AND consumed_at IS NULL", owner));
        }

        [PostgreSqlFact]
        public async Task TheOwnProfileShowsTheConfirmedRecoveryAddressAndAdministratorsNeverSeeIt()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var owner = await fixture.LoggedInAsync(username);
            using (var before = await owner.SendAsync(HttpMethod.Get, "/api/me"))
            {
                var body = await before.Content.ReadFromJsonAsync<JsonElement>();
                Assert.False(body.GetProperty("recoveryEmailConfirmed").GetBoolean());
                Assert.Equal(JsonValueKind.Null, body.GetProperty("recoveryEmail").ValueKind);
            }
            await VerifyRecoveryAddressAsync(fixture.ConnectionString, id);
            using (var after = await owner.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal("owner@example.test", (await after.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryEmail").GetString());
            using var admin = await fixture.LoggedInAsync(adminName);
            using (var listed = await admin.SendAsync(HttpMethod.Get, "/api/admin/accounts"))
                Assert.DoesNotContain("owner@example.test", await listed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            using var wrong = await owner.SendAsync(HttpMethod.Post, "/api/auth/reauthenticate", new { password = "not the password at all" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            var refusal = await wrong.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("invalid_credentials", refusal.GetProperty("code").GetString());
            Assert.Equal("That password did not work.", refusal.GetProperty("error").GetString());
        }

        // Settings → Accounts shows when each account last signed in, from the audit's sign-in events (session rows go with
        // their deadline), and the audit list narrows to one area and one account.
        [PostgreSqlFact]
        public async Task AdministratorsSeeTheLastSignInAndCanFilterTheAudit()
        {
            await using var fixture = await StartAsync();
            var (adminId, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (userId, userName) = await fixture.AccountAsync();
            var (idleId, _) = await fixture.AccountAsync();
            using var admin = await fixture.LoggedInAsync(adminName);
            using (await fixture.LoggedInAsync(userName)) { }
            using (var listed = await admin.SendAsync(HttpMethod.Get, "/api/admin/accounts"))
            {
                var accounts = (await listed.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToDictionary(row => row.GetProperty("id").GetGuid());
                Assert.Equal(JsonValueKind.String, accounts[userId].GetProperty("lastSignInAt").ValueKind);
                Assert.True(accounts[userId].GetProperty("lastSignInAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));
                Assert.Equal(JsonValueKind.Null, accounts[idleId].GetProperty("lastSignInAt").ValueKind);
            }
            using (var disabled = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{userId}/disable"))
                Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);

            async Task<JsonElement[]> AuditAsync(string query)
            {
                using var response = await admin.SendAsync(HttpMethod.Get, $"/api/admin/audit?limit=500{query}");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToArray();
            }
            bool Involves(JsonElement row, Guid id) =>
                row.GetProperty("actorUserId").ValueKind == JsonValueKind.String && row.GetProperty("actorUserId").GetGuid() == id
                || row.GetProperty("targetUserId").ValueKind == JsonValueKind.String && row.GetProperty("targetUserId").GetGuid() == id;
            var signIns = await AuditAsync($"&area=session&account={userId}");
            Assert.NotEmpty(signIns);
            Assert.All(signIns, row => { Assert.StartsWith("session.", row.GetProperty("action").GetString(), StringComparison.Ordinal); Assert.True(Involves(row, userId)); });
            var changes = await AuditAsync($"&area=account&account={userId}");
            Assert.Contains(changes, row => row.GetProperty("action").GetString()!.StartsWith("account.", StringComparison.Ordinal) && Involves(row, adminId));
            Assert.All(changes, row => { Assert.StartsWith("account.", row.GetProperty("action").GetString(), StringComparison.Ordinal); Assert.True(Involves(row, userId)); });
            Assert.Empty(await AuditAsync($"&area=mail&account={userId}"));
            // An area is a whole first part, never a prefix of one.
            Assert.Empty(await AuditAsync("&area=sess"));
            using var malformed = await admin.SendAsync(HttpMethod.Get, "/api/admin/audit?area=Account%27");
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        }

        // An operator's recovery link also works for a disabled account. Its holder is told so, since the password is set
        // and sign-in is still refused: the link came from the operator, so this tells no stranger anything.
        [PostgreSqlFact]
        public async Task AnOperatorRecoveryLinkForADisabledAccountSaysItIsDisabled()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            await ScalarAsync(fixture.ConnectionString, "UPDATE users SET state='disabled' WHERE id=@id", id);
            var issued = await fixture.Factory.Services.GetRequiredService<AccountStore>().OperatorRecoverAsync(id, CancellationToken.None);
            using var anonymous = fixture.Factory.NewBrowser();
            await anonymous.StateAsync();
            using (var activated = await anonymous.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = issued!.Capability, password = NextPassword }))
            {
                Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
                var body = await activated.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(username, body.GetProperty("username").GetString());
                Assert.True(body.GetProperty("disabled").GetBoolean());
            }
            using var refused = await fixture.Factory.NewBrowser().LoginAsync(username, NextPassword);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        // Without a credential key an SMTP password cannot be stored: the Administrator is told why, and nothing is saved. A password
        // longer than delivery can decrypt again is refused before it is stored.
        [PostgreSqlFact]
        public async Task AnSmtpPasswordThatCannotBeStoredIsRefusedPlainly()
        {
            await using var fixture = await StartAsync();
            var (adminId, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var admin = await fixture.LoggedInAsync(adminName);
            using (var tooLong = await admin.SendAsync(HttpMethod.Put, "/api/admin/mail-settings",
                new { host = "mail.invalid", port = 587, fromAddress = "from@example.test", password = new string('p', AccountMailService.MaximumPasswordBytes + 1) }))
                Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
            using (var unavailable = await admin.SendAsync(HttpMethod.Put, "/api/admin/mail-settings",
                new { host = "mail.invalid", port = 587, fromAddress = "from@example.test", password = "smtp password" }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
                Assert.Equal("credential_storage_unavailable", await CodeAsync(unavailable));
            }
            Assert.Equal(0L, await ScalarAsync(fixture.ConnectionString,
                "SELECT count(*) FROM account_audit_events WHERE actor_user_id=@id AND action='mail.settings.save'", adminId));
        }

        // Setting the role an account already has changes nothing: no revision, and not reported as applied, so the endpoint runs
        // none of a role change's consequences (a demotion suspends the account's channel bindings).
        [PostgreSqlFact]
        public async Task SettingTheRoleAnAccountAlreadyHasIsNotAChange()
        {
            await using var fixture = await StartAsync();
            var (admin, _) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (user, _) = await fixture.AccountAsync();
            var store = fixture.Factory.Services.GetRequiredService<AccountStore>();
            var revision = await ScalarAsync(fixture.ConnectionString, "SELECT authorization_revision FROM users WHERE id=@id", user);
            Assert.Equal(AccountChange.Unchanged, await store.ChangeRoleAsync(admin, user, AccountRoles.User, CancellationToken.None));
            Assert.Equal(revision, await ScalarAsync(fixture.ConnectionString, "SELECT authorization_revision FROM users WHERE id=@id", user));
            Assert.Equal(AccountChange.Applied, await store.ChangeRoleAsync(admin, user, AccountRoles.Administrator, CancellationToken.None));
        }

        // A User on an administrative route is told it needs an Administrator, not asked to confirm a password first.
        [PostgreSqlFact]
        public async Task AUserOnAFreshGatedAdministrativeRouteLearnsTheRoleFirst()
        {
            await using var fixture = await StartAsync();
            var (_, userName) = await fixture.AccountAsync();
            using var user = await fixture.LoggedInAsync(userName);
            fixture.Factory.Time.Advance(AccountSessionLimits.FreshAuthenticationWindow + TimeSpan.FromMinutes(1));
            using var refused = await user.SendAsync(HttpMethod.Post, "/api/admin/accounts", new { username = "n-" + Guid.NewGuid().ToString("N")[..16], role = AccountRoles.User });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("administrator_required", await CodeAsync(refused));
        }

        // Spec 16.2, 20.3: a check that never answers fences what is live within five seconds of the last one, its wait included.
        [Fact]
        public async Task AC74_AnOverdueRecheckClosesLiveStreamsWithinFiveSeconds()
        {
            var token = TestContext.Current.CancellationToken;
            Assert.True(AccountAuthorityMonitor.RecheckInterval + AccountAuthorityMonitor.RecheckDeadline <= TimeSpan.FromSeconds(5));
            // A database that takes the connection and never answers: the check is overdue, not refused.
            using var silent = new TcpListener(IPAddress.Loopback, 0);
            silent.Start();
            var accepted = silent.AcceptTcpClientAsync(token).AsTask();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = $"Host=127.0.0.1;Port={((IPEndPoint)silent.LocalEndpoint).Port};Database=none;Username=none;Password=none;Timeout=60;Pooling=false"
            }).Build();
            var time = new ManualTime();
            var registry = new AccountAuthorityRegistry();
            var stream = registry.Register(Guid.NewGuid(), Guid.NewGuid());
            using var monitor = new AccountAuthorityMonitor(configuration, registry, time, Microsoft.Extensions.Logging.Abstractions.NullLogger<AccountAuthorityMonitor>.Instance);
            await monitor.StartAsync(token);
            try
            {
                Assert.True(await time.Created.WaitAsync(TimeSpan.FromSeconds(30), token), "The monitor never started its timer.");
                time.Advance(AccountAuthorityMonitor.RecheckInterval);
                using var connection = await accepted.WaitAsync(TimeSpan.FromSeconds(30), token);
                Assert.False(stream.Cancellation.IsCancellationRequested);
                time.Advance(TimeSpan.FromSeconds(5) - AccountAuthorityMonitor.RecheckInterval);
                var closed = new TaskCompletionSource();
                using var registration = stream.Cancellation.Token.Register(() => closed.TrySetResult());
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            }
            finally { await monitor.StopAsync(CancellationToken.None); }
        }
    }
}
