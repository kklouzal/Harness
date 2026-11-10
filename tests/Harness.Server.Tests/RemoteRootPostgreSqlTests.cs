using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Harness.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Approved remote roots (spec 12.3, docs/remote-storage.md "Approved roots"): Administrator assignment, disjointness
/// across accounts (also under concurrent assignment), the owner's own read, and the upgrade that approves existing
/// remote projects. Each test names servers of its own, so tests beside it in the shared schema never overlap with it.
/// </summary>
public sealed class RemoteRootPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Cs => PostgreSqlFactAttribute.ConnectionString!;

    private static string UniqueServer(string label) => $"{label}-{Guid.NewGuid().ToString("N")[..16]}.lan";

    private static RemoteStorageLocation Nfs(string server, string export, string subdirectory = "") =>
        new(RemoteStorageKind.Nfs, server, export, subdirectory);

    private static RemoteStorageLocation Smb(string server, string share, string subdirectory = "") =>
        new(RemoteStorageKind.Smb, server, share, subdirectory);

    private static RemoteRootStore Store() =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = Cs }).Build());

    private static async Task<(Guid A, Guid B)> TwoAccountsAsync()
    {
        await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(Cs, $"roots-migrate-{Guid.NewGuid():N}", "Roots"), Token);
        var a = await TestDatabase.ProvisionAsync(Cs, $"roots-a-{Guid.NewGuid():N}", "Roots A", Token);
        var b = await TestDatabase.ProvisionAsync(Cs, $"roots-b-{Guid.NewGuid():N}", "Roots B", Token);
        return (a.Id, b.Id);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    [Fact]
    public void ContainmentIsExactAndOverlapIsOnPathSegmentsOfTheSameKindServerAndExport()
    {
        var server = "nas.lan";
        Assert.True(RemoteRoots.Covers(Nfs(server, "/exports/code"), Nfs(server, "/exports/code")));
        Assert.True(RemoteRoots.Covers(Nfs(server, "/exports/code"), Nfs(server, "/exports/code", "team/app")));
        // NFS names one path: the same place split differently between export and subdirectory.
        Assert.True(RemoteRoots.Covers(Nfs(server, "/exports", "code"), Nfs(server, "/exports/code/team")));
        Assert.True(RemoteRoots.Covers(Nfs(server, "/"), Nfs(server, "/anything")));
        Assert.False(RemoteRoots.Covers(Nfs(server, "/exports/code"), Nfs(server, "/exports/codebase")));
        Assert.False(RemoteRoots.Covers(Nfs(server, "/exports/code"), Nfs(server, "/exports")));
        Assert.False(RemoteRoots.Covers(Nfs(server, "/exports/code"), Nfs(server, "/exports/Code")));
        Assert.False(RemoteRoots.Covers(Nfs(server, "/exports/code"), Nfs("other.lan", "/exports/code")));
        Assert.False(RemoteRoots.Covers(Smb(server, "code"), Nfs(server, "/code")));
        Assert.True(RemoteRoots.Covers(Smb(server, "code", "alice"), Smb(server, "code", "alice/app")));
        Assert.False(RemoteRoots.Covers(Smb(server, "code", "alice"), Smb(server, "code", "alicex")));
        Assert.False(RemoteRoots.Covers(Smb(server, "code", "alice"), Smb(server, "users", "alice")));
        // An IPv4-mapped IPv6 literal is the IPv4 address it maps.
        Assert.True(RemoteRoots.Covers(Nfs("10.9.8.7", "/x"), Nfs("::ffff:10.9.8.7", "/x")));

        Assert.True(RemoteRoots.Overlaps(Nfs(server, "/exports"), Nfs(server, "/exports/code")));
        Assert.True(RemoteRoots.Overlaps(Nfs(server, "/exports/code"), Nfs(server, "/exports", "code")));
        Assert.True(RemoteRoots.Overlaps(Nfs(server, "/exports/code"), Nfs(server, "/EXPORTS/code")));
        Assert.False(RemoteRoots.Overlaps(Nfs(server, "/exports/code"), Nfs(server, "/exports/codebase")));
        Assert.True(RemoteRoots.Overlaps(Smb(server, "code", "alice"), Smb(server, "CODE")));
        Assert.False(RemoteRoots.Overlaps(Smb(server, "code", "alice"), Smb(server, "code", "bob")));
        Assert.False(RemoteRoots.Overlaps(Smb(server, "code"), Nfs(server, "/code")));
        Assert.True(RemoteRoots.Overlaps(Nfs("10.9.8.7", "/x"), Nfs("::ffff:10.9.8.7", "/x/y")));
    }

    [PostgreSqlFact]
    public async Task TwoAccountsCannotBeAssignedOverlappingRoots()
    {
        var (a, b) = await TwoAccountsAsync();
        var store = Store();
        var server = UniqueServer("overlap");
        try
        {
            Assert.Equal(RemoteRootChange.Applied, (await store.SetAsync(a, a, [Nfs(server, "/exports/team"), Smb(server, "code", "alice")], Token)).Change);
            foreach (var overlapping in new[] { Nfs(server, "/exports"), Nfs(server, "/exports/team/b"), Nfs(server, "/exports", "team"),
                         Nfs(server, "/Exports/Team"), Smb(server, "CODE"), Smb(server, "code", "alice/x") })
            {
                var (change, conflict) = await store.SetAsync(a, b, [overlapping], Token);
                Assert.Equal(RemoteRootChange.Overlap, change);
                Assert.Contains("approved for t-", conflict, StringComparison.Ordinal);
            }
            Assert.Empty(await store.RootsAsync(b, Token));
            Assert.Equal(RemoteRootChange.Applied, (await store.SetAsync(a, b,
                [Nfs(server, "/exports/teams"), Smb(server, "code", "bob"), Smb(server, "other"), Nfs(UniqueServer("other"), "/exports/team")], Token)).Change);
            Assert.Equal(4, (await store.RootsAsync(b, Token)).Count);
            // An account's own roots may nest; replacing them is not an overlap with themselves.
            Assert.Equal(RemoteRootChange.Applied, (await store.SetAsync(a, a, [Nfs(server, "/exports/team"), Nfs(server, "/exports/team/x")], Token)).Change);
            Assert.Equal(RemoteRootChange.NotFound, (await store.SetAsync(a, Guid.NewGuid(), [], Token)).Change);
        }
        finally { await PostgresTestSupport.DeleteUsers(Cs, a, b); }
    }

    // Both assignments wait at the assignment lock, held here, then run one after the other: the second sees the first.
    [PostgreSqlFact]
    public async Task ConcurrentOverlappingAssignmentsCannotBothPass()
    {
        var (a, b) = await TwoAccountsAsync();
        var store = Store();
        var server = UniqueServer("race");
        try
        {
            Task<(RemoteRootChange Change, string? Conflict)> first, second;
            await using (var holder = new NpgsqlConnection(Cs))
            {
                await holder.OpenAsync(Token);
                await using var transaction = await holder.BeginTransactionAsync(Token);
                await using (var take = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", holder, transaction))
                {
                    take.Parameters.AddWithValue("key", RemoteRoots.AssignmentLockKey);
                    await take.ExecuteNonQueryAsync(Token);
                }
                first = store.SetAsync(a, a, [Nfs(server, "/exports")], Token);
                second = store.SetAsync(a, b, [Nfs(server, "/exports/b")], Token);
                await using var waiting = new NpgsqlCommand("""
                    SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                      AND classid = (@key >> 32)::oid AND objid = (@key & 4294967295)::oid AND objsubid = 1
                      AND pg_backend_pid() = ANY(pg_blocking_pids(pid))
                    """, holder, transaction);
                waiting.Parameters.AddWithValue("key", RemoteRoots.AssignmentLockKey);
                for (var attempt = 0; Convert.ToInt64(await waiting.ExecuteScalarAsync(Token)) < 2; attempt++)
                {
                    Assert.True(attempt < 500, "Both assignments should be waiting at the assignment lock.");
                    await Task.Delay(10, Token);
                }
                await transaction.CommitAsync(Token);
            }
            var results = await Task.WhenAll(first, second);
            Assert.Equal([RemoteRootChange.Applied, RemoteRootChange.Overlap], results.Select(result => result.Change).Order());
            Assert.Equal(1, (await store.RootsAsync(a, Token)).Count + (await store.RootsAsync(b, Token)).Count);
        }
        finally { await PostgresTestSupport.DeleteUsers(Cs, a, b); }
    }

    [PostgreSqlFact]
    public async Task AnAdministratorAssignsCanonicalRootsAuditedAndAUserReadsOnlyTheirOwn()
    {
        var admin = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Cs, $"roots-admin-{Guid.NewGuid():N}", "Roots admin"));
        var user = await TestDatabase.ProvisionAsync(Cs, $"roots-user-{Guid.NewGuid():N}", "Roots user", Token);
        var server = UniqueServer("api");
        try
        {
            await using (var factory = new DatabaseApplicationFactory(Cs, admin))
            {
                using var client = factory.CreateClient();
                var path = $"/api/admin/accounts/{user.Id}/remote-roots";
                using (var invalid = await client.PutAsJsonAsync(path, new
                {
                    roots = new object[]
                       {
                           new { kind = "nfs", server, export = "/exports/x" },
                           new { kind = "nfs", server, export = "relative" }
                       }
                }, Token))
                {
                    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                    var body = await Json(invalid);
                    Assert.Equal(("export", 1), (body.GetProperty("field").GetString(), body.GetProperty("index").GetInt32()));
                }
                using (var saved = await client.PutAsJsonAsync(path, new
                {
                    roots = new object[]
                       {
                           new { kind = "nfs", server = server.ToUpperInvariant(), export = "/exports/x", subdirectory = "" },
                           new { kind = "smb", server, share = "code", subdirectory = "alice" }
                       }
                }, Token))
                {
                    Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
                    var roots = (await Json(saved)).GetProperty("roots");
                    Assert.Equal(2, roots.GetArrayLength());
                    Assert.Equal(server, roots[0].GetProperty("server").GetString());
                    Assert.Equal(JsonValueKind.Null, roots[0].GetProperty("share").ValueKind);
                    Assert.Equal("alice", roots[1].GetProperty("subdirectory").GetString());
                }
                using (var listed = await client.GetAsync(path, Token))
                    Assert.Equal(2, (await Json(listed)).GetProperty("roots").GetArrayLength());
                using (var missing = await client.PutAsJsonAsync($"/api/admin/accounts/{Guid.NewGuid()}/remote-roots", new { roots = Array.Empty<object>() }, Token))
                    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                using (var tooMany = await client.PutAsJsonAsync(path, new
                {
                    roots = Enumerable.Range(0, RemoteRoots.MaximumPerAccount + 1).Select(index => new { kind = "nfs", server, export = $"/e{index}" })
                }, Token))
                    Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
            }
            await using (var connection = new NpgsqlConnection(Cs))
            {
                await connection.OpenAsync(Token);
                await using var audit = new NpgsqlCommand(
                    "SELECT actor_user_id, metadata->>'count' FROM account_audit_events WHERE action='account.remote_roots' AND target_user_id=@id", connection);
                audit.Parameters.AddWithValue("id", user.Id);
                await using var reader = await audit.ExecuteReaderAsync(Token);
                Assert.True(await reader.ReadAsync(Token));
                Assert.Equal((admin.Id, "2"), (reader.GetGuid(0), reader.GetString(1)));
                Assert.False(await reader.ReadAsync(Token));
            }

            // The owner reads their own roots, for the project form; nothing names another account's.
            await using (var factory = new DatabaseApplicationFactory(Cs, new CurrentUser(user.Id, "Roots user", AccountRoles.User)))
            {
                using var client = factory.CreateClient();
                using var own = await client.GetAsync("/api/account/remote-roots", Token);
                Assert.Equal(HttpStatusCode.OK, own.StatusCode);
                Assert.Equal(2, (await Json(own)).GetProperty("roots").GetArrayLength());
            }
            await using (var factory = new DatabaseApplicationFactory(Cs, new CurrentUser(admin.Id, "Roots admin", AccountRoles.Administrator)))
            {
                using var client = factory.CreateClient();
                using var own = await client.GetAsync("/api/account/remote-roots", Token);
                Assert.Equal(0, (await Json(own)).GetProperty("roots").GetArrayLength());
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(Cs, admin.Id, user.Id); }
    }

    // The upgrade that introduces approvals: every existing remote project's exact location becomes its owner's root,
    // once; overlapping locations of two owners stop it with both projects named.
}
