using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// An account's own Cloak user id (docs/accounts.md "Cloak user id"): validated, normalized, unique per instance, clearable,
// and behind a fresh password check.
public sealed partial class AccountSessionPostgreSqlTests
{
    public sealed class AccountCloakIdentityCases
    {
        private const string Dashed = "0F8FAD5B-D9CB-469F-A165-70867728950E";
        private const string Normalized = "0f8fad5bd9cb469fa16570867728950e";

        [Fact]
        public void TheEnteredIdIsTrimmedAndNormalizedAndAnythingElseIsRefused()
        {
            Assert.True(AccountCloakIdentity.TryNormalize($"  {Dashed} ", out var dashed));
            Assert.Equal(Normalized, dashed);
            Assert.True(AccountCloakIdentity.TryNormalize(Normalized.ToUpperInvariant(), out var plain));
            Assert.Equal(Normalized, plain);
            Assert.True(AccountCloakIdentity.TryNormalize("   ", out var cleared));
            Assert.Null(cleared);
            Assert.True(AccountCloakIdentity.TryNormalize(null, out cleared));
            Assert.Null(cleared);
            foreach (var invalid in new[] { "alice", Normalized[..31], Normalized + "0", "0f8fad5b-d9cb469f-a165-70867728950e", "0f8fad5bd9cb469fa16570867728950g",
                         "0f8fad5b d9cb469fa16570867728950e", "<@0f8fad5bd9cb469fa16570867728950e>" })
                Assert.False(AccountCloakIdentity.TryNormalize(invalid, out _), invalid);
        }

        [PostgreSqlFact]
        public async Task EachAccountSetsItsOwnUniqueIdAfterAFreshPasswordCheckAndCanClearIt()
        {
            await using var fixture = await StartAsync();
            var (firstId, first) = await fixture.AccountAsync();
            var (_, second) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(first);
            using var other = await fixture.LoggedInAsync(second);

            async Task<JsonElement> MeAsync(Browser who)
            {
                using var me = await who.SendAsync(HttpMethod.Get, "/api/me");
                Assert.Equal(HttpStatusCode.OK, me.StatusCode);
                return await me.Content.ReadFromJsonAsync<JsonElement>();
            }
            Assert.Equal(JsonValueKind.Null, (await MeAsync(browser)).GetProperty("cloakUserId").ValueKind);

            using (var invalid = await browser.SendAsync(HttpMethod.Put, "/api/account/cloak-user-id", new { cloakUserId = "alice" }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                Assert.Contains("cloak_user_id_invalid", await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using (var saved = await browser.SendAsync(HttpMethod.Put, "/api/account/cloak-user-id", new { cloakUserId = $" {Dashed} " }))
            {
                Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
                Assert.Equal(Normalized, (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cloakUserId").GetString());
            }
            Assert.Equal(Normalized, (await MeAsync(browser)).GetProperty("cloakUserId").GetString());
            // Saving the same id again is not a change and not a conflict with itself.
            using (var again = await browser.SendAsync(HttpMethod.Put, "/api/account/cloak-user-id", new { cloakUserId = Normalized }))
                Assert.Equal(HttpStatusCode.OK, again.StatusCode);

            // Another account of the instance cannot take it, in either spelling.
            using (var taken = await other.SendAsync(HttpMethod.Put, "/api/account/cloak-user-id", new { cloakUserId = Dashed.ToLowerInvariant() }))
            {
                Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
                Assert.Contains("cloak_user_id_taken", await taken.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            Assert.Equal(JsonValueKind.Null, (await MeAsync(other)).GetProperty("cloakUserId").ValueKind);

            // Cleared with an empty value; the other account can then use it. The audit says it changed, never the id.
            using (var clear = await browser.SendAsync(HttpMethod.Put, "/api/account/cloak-user-id", new { cloakUserId = "" }))
                Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
            Assert.Equal(JsonValueKind.Null, (await MeAsync(browser)).GetProperty("cloakUserId").ValueKind);
            using (var now = await other.SendAsync(HttpMethod.Put, "/api/account/cloak-user-id", new { cloakUserId = Dashed }))
                Assert.Equal(HttpStatusCode.OK, now.StatusCode);
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var audit = new NpgsqlCommand("""
                    SELECT string_agg(metadata::text, ',' ORDER BY id) FROM account_audit_events
                    WHERE action='account.cloak_user_id' AND target_user_id=@user
                    """, connection);
                audit.Parameters.AddWithValue("user", firstId);
                var recorded = (string)(await audit.ExecuteScalarAsync())!;
                Assert.Equal("""{"set": true},{"set": false}""", recorded);
            }

            // The write asks for the password again once the sign-in is no longer fresh.
            fixture.Factory.Time.Advance(TimeSpan.FromMinutes(4));
            using (var poll = await browser.SendAsync(HttpMethod.Post, "/api/auth/activity"))
                Assert.Equal(HttpStatusCode.NoContent, poll.StatusCode);
            fixture.Factory.Time.Advance(TimeSpan.FromMinutes(2));
            using (var stale = await browser.SendAsync(HttpMethod.Put, "/api/account/cloak-user-id", new { cloakUserId = (string?)null }))
            {
                Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
                Assert.Contains("fresh_authentication_required", await stale.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
        }
    }
}
