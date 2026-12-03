using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// AC84, AC89: last-known native state in PostgreSQL. Private to its owner under RLS, one row per owner and kind.
public sealed class NativeProviderMetadataPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IConfiguration Configuration(string connectionString) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build();

    // A failed check flags the row and keeps what it knew; a good one clears the flag; an erase leaves only the fact and its generation.
    [PostgreSqlFact]
    public async Task AFailedCheckKeepsTheLastStateAndAnEraseLeavesNothingBehind()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"native-meta-{Guid.NewGuid():N}", "Owner"));
        try
        {
            var store = new NativeProviderMetadataStore(Configuration(cs));
            await store.MarkRefreshFailedAsync(owner.Id, ProviderTypes.Codex, Token);
            var first = await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token);
            Assert.True(first!.RefreshFailed);
            Assert.Null(first.Authenticated);

            var verified = DateTimeOffset.UtcNow;
            await store.SaveAccountAsync(owner.Id, ProviderTypes.Codex, new(true, "chatgpt", "owner@example.test", "plus", 3, false), verified, Token);
            await store.SaveCatalogAsync(owner.Id, ProviderTypes.Codex, [new ProviderModel("kept-model")], 3, "native:1", verified, Token);
            Assert.False((await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token))!.RefreshFailed);

            await store.MarkRefreshFailedAsync(owner.Id, ProviderTypes.Codex, Token);
            var failed = await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token);
            Assert.True(failed!.RefreshFailed);
            Assert.True(failed.Authenticated);
            Assert.Equal("owner@example.test", failed.DisplayIdentifier);
            Assert.Equal("kept-model", Assert.Single(failed.Models!).Id);

            var erasedAt = verified.AddSeconds(1);
            await store.SaveErasedAsync(owner.Id, ProviderTypes.Codex, 4, erasedAt, Token);
            var erased = await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token);
            Assert.False(erased!.Authenticated);
            Assert.Null(erased.AccountType);
            Assert.Null(erased.DisplayIdentifier);
            Assert.Null(erased.PlanType);
            Assert.Equal(4, erased.AuthGeneration);
            Assert.Null(erased.Models);
            Assert.Null(erased.CatalogAuthGeneration);
            Assert.False(erased.RefreshFailed);

            // A check that started before the erase and finishes after it cannot bring the account back.
            await store.SaveAccountAsync(owner.Id, ProviderTypes.Codex, new(true, "chatgpt", "owner@example.test", "plus", 3, false), verified, Token);
            Assert.False((await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token))!.Authenticated);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task LateCatalogsAndFailuresCannotRetagAnAccountOrResurrectItsCatalog()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"native-meta-{Guid.NewGuid():N}", "Owner"));
        try
        {
            var store = new NativeProviderMetadataStore(Configuration(cs));
            var time = DateTimeOffset.UtcNow;
            var old = new NativeAuthStatusReply(true, "chatgpt", "old@example.test", "plus", 3, false);
            var current = old with { DisplayIdentifier = "new@example.test", AuthGeneration = 4 };
            await store.SaveAccountAsync(owner.Id, ProviderTypes.Codex, old, time, Token);
            Assert.True(await store.SaveCatalogAsync(owner.Id, ProviderTypes.Codex, [new("old-model")], 3, "native:1", time, Token));

            var newerGenerationStartedFirst = time.AddSeconds(-1);
            await store.SaveAccountAsync(owner.Id, ProviderTypes.Codex, current, newerGenerationStartedFirst, Token);
            await store.SaveAccountAsync(owner.Id, ProviderTypes.Codex, old, time.AddSeconds(1), Token);
            await store.SaveErasedAsync(owner.Id, ProviderTypes.Codex, 3, time.AddSeconds(1), Token);
            var known = (await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token))!;
            Assert.Equal(4L, known.AuthGeneration);
            Assert.True(known.Authenticated);
            Assert.Null(known.CatalogAuthGeneration);
            Assert.True(await store.SaveCatalogAsync(owner.Id, ProviderTypes.Codex, [new("current-model")], 4, "native:1", newerGenerationStartedFirst, Token));
            Assert.False(await store.SaveCatalogAsync(owner.Id, ProviderTypes.Codex, [new("late-model")], 3, "native:1", time.AddSeconds(2), Token));
            await store.MarkRefreshFailedAsync(owner.Id, ProviderTypes.Codex, Token, time.AddSeconds(2), generation: 3);
            var retained = (await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token))!;
            Assert.Equal("current-model", Assert.Single(retained.Models!).Id);
            Assert.False(retained.RefreshFailed);

            // Even with the same generation, a verified change in account
            // identity or entitlements invalidates the earlier observation.
            await store.SaveAccountAsync(owner.Id, ProviderTypes.Codex, current with { PlanType = "pro" }, time.AddSeconds(3), Token);
            Assert.False(await store.SaveCatalogAsync(owner.Id, ProviderTypes.Codex, [new("old-plan-model")], 4, "native:1", newerGenerationStartedFirst, Token));
            Assert.Null((await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token))!.CatalogAuthGeneration);
            await store.SaveErasedAsync(owner.Id, ProviderTypes.Codex, 5, time.AddSeconds(4), Token);
            Assert.False(await store.SaveCatalogAsync(owner.Id, ProviderTypes.Codex, [new("after-erase")], 4, "native:1", time.AddSeconds(5), Token));
            Assert.Null((await store.ReadAsync(owner.Id, ProviderTypes.Codex, Token))!.Models);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task EachOwnerSeesOnlyTheirOwnAccountAndCatalog()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var alice = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"native-meta-{Guid.NewGuid():N}", "Alice"));
        var bob = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"native-meta-{Guid.NewGuid():N}", "Bob"));
        try
        {
            var store = new NativeProviderMetadataStore(Configuration(cs));
            var verified = DateTimeOffset.UtcNow;
            await store.SaveAccountAsync(alice.Id, ProviderTypes.Codex, new(true, "chatgpt", "alice@example.test", "plus", 3, false), verified, Token);
            await store.SaveCatalogAsync(alice.Id, ProviderTypes.Codex, [new ProviderModel("private-model", SupportedReasoningEfforts: ["high"], DefaultReasoningEffort: "high")], 3, "native:1", verified, Token);

            var mine = await store.ReadAsync(alice.Id, ProviderTypes.Codex, Token);
            Assert.True(mine!.Authenticated);
            Assert.Equal("alice@example.test", mine.DisplayIdentifier);
            Assert.Equal(3, mine.AuthGeneration);
            Assert.Equal("private-model", Assert.Single(mine.Models!).Id);
            Assert.Equal("high", Assert.Single(mine.Models!).DefaultReasoningEffort);
            Assert.Equal(mine.AuthGeneration, mine.CatalogAuthGeneration);
            Assert.Equal("native:1", mine.CatalogImage);

            Assert.Null(await store.ReadAsync(bob.Id, ProviderTypes.Codex, Token));
            Assert.Null(await store.ReadAsync(alice.Id, ProviderTypes.ClaudeCode, Token));

            // RLS is the backstop for a statement that forgets its predicate.
            await using (var scope = await OwnerDb.ScopeAsync(cs, bob.Id, Token))
            {
                await using var all = new NpgsqlCommand("SELECT count(*) FROM native_provider_metadata WHERE owner_user_id=@owner", scope.Connection, scope.Transaction);
                all.Parameters.AddWithValue("owner", alice.Id);
                Assert.Equal(0L, (long)(await all.ExecuteScalarAsync(Token))!);
            }
            await using (var scope = await OwnerDb.ScopeAsync(cs, bob.Id, Token))
            {
                await using var write = new NpgsqlCommand(
                    "INSERT INTO native_provider_metadata (owner_user_id, native_kind, authenticated) VALUES (@owner, 'codex', TRUE)", scope.Connection, scope.Transaction);
                write.Parameters.AddWithValue("owner", alice.Id);
                await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync(Token));
            }

            // A verification finishing after a newer one never replaces it.
            await store.SaveAccountAsync(alice.Id, ProviderTypes.Codex, new(false, null, null, null, 2, false), verified.AddMinutes(-5), Token);
            Assert.True((await store.ReadAsync(alice.Id, ProviderTypes.Codex, Token))!.Authenticated);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, alice.Id, bob.Id); }
    }

    // Removing a preset does not erase the account the owner's other presets use (AC83), and deleting the owner removes the row.
    [PostgreSqlFact]
    public async Task TheRowOutlivesProvidersAndEndsWithItsOwner()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"native-meta-{Guid.NewGuid():N}", "Owner"));
        var store = new NativeProviderMetadataStore(Configuration(cs));
        await store.SaveAccountAsync(owner.Id, ProviderTypes.ClaudeCode, new(true, "claude.ai", null, "max", 1, false), DateTimeOffset.UtcNow, Token);
        await using (var scope = await OwnerDb.ScopeAsync(cs, owner.Id, Token))
        await using (var delete = new NpgsqlCommand("DELETE FROM providers WHERE owner_user_id=@owner AND type='claude-code'", scope.Connection, scope.Transaction))
        {
            delete.Parameters.AddWithValue("owner", owner.Id);
            await delete.ExecuteNonQueryAsync(Token);
        }
        Assert.True((await store.ReadAsync(owner.Id, ProviderTypes.ClaudeCode, Token))!.Authenticated);

        await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        await using var check = new NpgsqlConnection(cs);
        await check.OpenAsync(Token);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM native_provider_metadata WHERE owner_user_id=@owner", check);
        count.Parameters.AddWithValue("owner", owner.Id);
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync(Token))!);
    }
}
