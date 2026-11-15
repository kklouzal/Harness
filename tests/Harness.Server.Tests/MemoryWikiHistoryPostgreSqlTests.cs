using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Wiki page history (docs/memory.md "Page history"): the trigger records every write kind with what wrote it, the owner alone
// reads it, retention and the withdrawal purge prune it, and Restore writes a version back under the page's revision guard.
public sealed class MemoryWikiHistoryPostgreSqlTests
{
    private sealed class Scene : IAsyncDisposable
    {
        internal required string Cs { get; init; }
        internal required CurrentUser Owner { get; init; }
        internal required CurrentUser Other { get; init; }
        internal required Guid Agent { get; init; }
        internal MemoryWikiStore Wiki => new(Cs);
        internal CancellationToken Token => TestContext.Current.CancellationToken;

        internal static async Task<Scene> CreateAsync()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"wiki-history-{Guid.NewGuid():N}", "History Owner"));
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"wiki-history-other-{Guid.NewGuid():N}", "History Other"));
            var agent = Guid.NewGuid();
            var scene = new Scene { Cs = cs, Owner = owner, Other = other, Agent = agent };
            await scene.SqlAsync("INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova')");
            return scene;
        }

        internal async Task SqlAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("owner", Owner.Id);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("owner", Owner.Id);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync(Token))!;
        }

        internal async Task<IReadOnlyList<MemoryWikiStore.HistoryEntry>> HistoryAsync(Guid? page = null) =>
            (await Wiki.ListHistoryAsync(Owner.Id, Agent, page, null, MemoryWikiHistory.MaxListLimit, Token))!.Entries;

        public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(Cs, Owner.Id, Other.Id);
    }

    [PostgreSqlFact]
    public async Task EveryWriteKindIsRecordedWithWhatWroteItAndOnlyTheOwnerReadsIt()
    {
        await using var s = await Scene.CreateAsync();
        // A write that names no cause (this store method is the tests' and calibration's direct writer).
        var page = await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "pets", "Pets", "Neo is a beagle.", s.Token);
        var created = Assert.Single(await s.HistoryAsync());
        Assert.Equal(("created", "pets", "Pets", (long?)null, "unrecorded", (int?)null), (created.Change, created.Path, created.Title,
            created.Revision, created.Cause, created.Bytes));

        // A consolidation update: the replaced version, its revision and the run.
        var run = Guid.NewGuid();
        await using (var ownerDb = await OwnerDb.BeginAsync(s.Cs, s.Owner.Id, s.Token))
        {
            await MemoryWikiHistory.SetWriteContextAsync(ownerDb.Connection, ownerDb.Transaction, WikiWriteCause.Consolidation, s.Token,
                maintenanceRunId: run);
            await using var update = new NpgsqlCommand("UPDATE agent_memory_wiki_pages SET markdown='Neo is a beagle born in 2019.' WHERE id=@id",
                ownerDb.Connection, ownerDb.Transaction);
            update.Parameters.AddWithValue("id", page.Id);
            Assert.Equal(1, await update.ExecuteNonQueryAsync(s.Token));
            // A write that changes no path, title or body records nothing.
            await using var touch = new NpgsqlCommand("UPDATE agent_memory_wiki_pages SET updated_at=updated_at+interval '1 second' WHERE id=@id",
                ownerDb.Connection, ownerDb.Transaction);
            touch.Parameters.AddWithValue("id", page.Id);
            Assert.Equal(1, await touch.ExecuteNonQueryAsync(s.Token));
            await ownerDb.CommitAsync(s.Token);
        }
        var consolidated = (await s.HistoryAsync())[0];
        Assert.Equal(("updated", page.Revision, "consolidation", run, 16), (consolidated.Change, consolidated.Revision.GetValueOrDefault(),
            consolidated.Cause, consolidated.MaintenanceRunId.GetValueOrDefault(), consolidated.Bytes.GetValueOrDefault()));
        Assert.Equal(2, (await s.HistoryAsync()).Count);

        // An explicit forget applied by the curator: its update names the request, and every earlier stored version of the
        // page is marked withdrawn (the creation stores no body, so it is not).
        var queue = new MemoryEditQueue(s.Cs);
        var forget = await queue.EnqueueAsync(s.Owner.Id, s.Agent, MemoryEditAction.Forget, "Forget when Neo was born.", s.Token);
        var claimed = await queue.ClaimBatchAsync(10, s.Token);
        Assert.Equal(forget.Id, Assert.Single(claimed).Id);
        var current = (await s.Wiki.GetByIdAsync(s.Owner.Id, s.Agent, page.Id, s.Token))!;
        Assert.True(await queue.ApplyAndCompleteAsync(claimed,
            [new(CuratorPageAction.Upsert, "pets", "Pets", "Neo is a beagle.", current.Id, current.UpdatedAt)],
            [new("pets", current.Id, current.UpdatedAt)], [], [], s.Token));
        var history = await s.HistoryAsync();
        Assert.Equal(["updated", "updated", "created"], history.Select(entry => entry.Change));
        Assert.Equal(("curation", forget.Id), (history[0].Cause, Assert.Single(history[0].RequestIds)));
        Assert.NotNull(history[0].WithdrawnAt);
        Assert.NotNull(history[1].WithdrawnAt);
        Assert.Null(history[2].WithdrawnAt);
        Assert.True(history[0].KeptUntil < history[0].ChangedAt.AddDays(8));
        // A second withdrawal keeps the first mark.
        var firstMark = history[1].WithdrawnAt;
        await using (var ownerDb = await OwnerDb.BeginAsync(s.Cs, s.Owner.Id, s.Token))
        {
            Assert.Equal(0, await MemoryWikiHistory.MarkWithdrawnAsync(ownerDb.Connection, ownerDb.Transaction, s.Owner.Id, s.Agent, [page.Id], s.Token));
            await ownerDb.CommitAsync(s.Token);
        }
        Assert.Equal(firstMark, (await s.HistoryAsync())[1].WithdrawnAt);

        // A delete keeps the deleted version, and the page's history stays listable by its id.
        await s.SqlAsync("DELETE FROM agent_memory_wiki_pages WHERE id=@page", ("page", page.Id));
        var deleted = (await s.HistoryAsync(page.Id))[0];
        Assert.Equal(("deleted", "Neo is a beagle."), (deleted.Change, (await s.Wiki.GetHistoryAsync(s.Owner.Id, s.Agent, deleted.Id, s.Token))!.Markdown));

        // Row-level security: another account reads none of it, through the store or directly.
        Assert.Null(await s.Wiki.ListHistoryAsync(s.Other.Id, s.Agent, null, null, 10, s.Token));
        Assert.Null(await s.Wiki.GetHistoryAsync(s.Other.Id, s.Agent, deleted.Id, s.Token));
        await using (var otherDb = await OwnerDb.ScopeAsync(s.Cs, s.Other.Id, s.Token))
        {
            await using var count = new NpgsqlCommand("SELECT count(*) FROM agent_memory_wiki_page_history", otherDb.Connection);
            Assert.Equal(0L, await count.ExecuteScalarAsync(s.Token));
            await using var insert = new NpgsqlCommand("""
                INSERT INTO agent_memory_wiki_page_history(owner_user_id,agent_id,page_id,change,path,title)
                VALUES(@owner,@agent,gen_random_uuid(),'created','x','X')
                """, otherDb.Connection);
            insert.Parameters.AddWithValue("owner", s.Owner.Id);
            insert.Parameters.AddWithValue("agent", s.Agent);
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync(s.Token))).SqlState);
        }

        // Paging: newest first, a cursor that belongs to its list only.
        var first = (await s.Wiki.ListHistoryAsync(s.Owner.Id, s.Agent, null, null, 2, s.Token))!;
        Assert.Equal(2, first.Entries.Count);
        var rest = (await s.Wiki.ListHistoryAsync(s.Owner.Id, s.Agent, null, first.NextCursor, 2, s.Token))!;
        Assert.Equal(2, rest.Entries.Count);
        Assert.Null(rest.NextCursor);
        Assert.Equal((await s.HistoryAsync()).Select(entry => entry.Id), first.Entries.Concat(rest.Entries).Select(entry => entry.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => s.Wiki.ListHistoryAsync(s.Owner.Id, s.Agent, page.Id, first.NextCursor, 2, s.Token));

        // Deleting the agent removes its pages without history rows and its history with it.
        await s.SqlAsync("DELETE FROM agents WHERE id=@agent");
        Assert.Equal(0L, await s.ScalarAsync<long>("SELECT count(*) FROM agent_memory_wiki_page_history WHERE owner_user_id=@owner"));
    }

    [PostgreSqlFact]
    public async Task RetentionPrunesOldAndWithdrawnVersionsAndCapsEachPage()
    {
        await using var s = await Scene.CreateAsync();
        var kept = await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "kept", "Kept", "v0", s.Token);
        var aged = await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "aged", "Aged", "v0", s.Token);
        var withdrawnOld = await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "withdrawn-old", "Withdrawn old", "v0", s.Token);
        var withdrawnNew = await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "withdrawn-new", "Withdrawn new", "v0", s.Token);
        foreach (var page in new[] { kept, aged, withdrawnOld, withdrawnNew })
            await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, page.Path, page.Title, "v1", s.Token);
        await s.SqlAsync("""
            UPDATE agent_memory_wiki_page_history SET changed_at=clock_timestamp()-interval '31 days' WHERE page_id=@aged;
            UPDATE agent_memory_wiki_page_history SET changed_at=clock_timestamp()-interval '29 days' WHERE page_id=@kept;
            UPDATE agent_memory_wiki_page_history SET withdrawn_at=clock_timestamp()-interval '8 days' WHERE page_id=@old AND markdown IS NOT NULL;
            UPDATE agent_memory_wiki_page_history SET withdrawn_at=clock_timestamp()-interval '6 days' WHERE page_id=@new AND markdown IS NOT NULL;
            """, ("aged", aged.Id), ("kept", kept.Id), ("old", withdrawnOld.Id), ("new", withdrawnNew.Id));

        var governance = new StorageGovernanceStore(s.Cs, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), TimeProvider.System);
        // The aged page's two rows and the withdrawn version past seven days; its creation row is not withdrawn and stays.
        Assert.Equal(3, await governance.RemoveExpiredWikiHistoryAsync(s.Token));
        Assert.Equal(0, await governance.RemoveExpiredWikiHistoryAsync(s.Token));
        string Changes(IReadOnlyList<MemoryWikiStore.HistoryEntry> entries) => string.Join(",", entries.Select(entry => entry.Change));
        Assert.Equal("updated,created", Changes(await s.HistoryAsync(kept.Id)));
        Assert.Equal("", Changes(await s.HistoryAsync(aged.Id)));
        Assert.Equal("created", Changes(await s.HistoryAsync(withdrawnOld.Id)));
        Assert.Equal("updated,created", Changes(await s.HistoryAsync(withdrawnNew.Id)));

        // At most 100 rows per page: the oldest go as new ones arrive.
        await s.SqlAsync("""
            DO $writes$ BEGIN
                FOR i IN 1..105 LOOP UPDATE agent_memory_wiki_pages SET markdown='w' || i WHERE id=@page; END LOOP;
            END $writes$;
            """.Replace("@page", $"'{kept.Id}'", StringComparison.Ordinal));
        Assert.Equal((long)MemoryWikiHistory.MaxVersionsPerPage,
            await s.ScalarAsync<long>("SELECT count(*) FROM agent_memory_wiki_page_history WHERE page_id=@page", ("page", kept.Id)));
        Assert.Equal("w104", await s.ScalarAsync<string>("""
            SELECT markdown FROM agent_memory_wiki_page_history WHERE page_id=@page ORDER BY changed_at DESC, id DESC LIMIT 1
            """, ("page", kept.Id)));
    }

    [PostgreSqlFact]
    public async Task RestoreWritesAVersionBackUnderTheRevisionGuardForTheOwnerOnly()
    {
        await using var s = await Scene.CreateAsync();
        var page = await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "pets", "Pets", "Neo is a beagle.", s.Token);
        await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "pets", "Pets", "Neo is a poodle.", s.Token);
        var wrong = (await s.HistoryAsync())[0];
        await using var ownerApp = new DatabaseApplicationFactory(s.Cs, s.Owner);
        await using var otherApp = new DatabaseApplicationFactory(s.Cs, s.Other);
        using var client = ownerApp.CreateClient();
        using var otherClient = otherApp.CreateClient();
        var root = $"/api/agents/{s.Agent}/memory-wiki";

        // The change's detail: the stored version, the version after it (the page) and the revision to send back.
        var detail = (await client.GetFromJsonAsync<JsonElement>($"{root}/history/{wrong.Id}", s.Token));
        Assert.Equal(("Neo is a beagle.", "page", "Neo is a poodle."), (detail.GetProperty("markdown").GetString(),
            detail.GetProperty("after").GetString(), detail.GetProperty("afterMarkdown").GetString()));
        var revision = detail.GetProperty("currentRevision").GetInt64();
        using (var list = await client.GetAsync($"{root}/pages/{page.Id}/history?limit=1", s.Token))
        {
            var body = await list.Content.ReadFromJsonAsync<JsonElement>(s.Token);
            Assert.Equal(wrong.Id, body.GetProperty("entries")[0].GetProperty("id").GetGuid());
            Assert.Equal(JsonValueKind.String, body.GetProperty("nextCursor").ValueKind);
            Assert.Equal(30, body.GetProperty("retentionDays").GetInt32());
        }
        using (var badLimit = await client.GetAsync($"{root}/history?limit=51", s.Token))
            Assert.Equal(HttpStatusCode.BadRequest, badLimit.StatusCode);

        // Another account sees and restores nothing.
        using (var foreign = await otherClient.GetAsync($"{root}/history", s.Token)) Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using (var foreign = await otherClient.PostAsJsonAsync($"{root}/history/{wrong.Id}/restore", new { expectedRevision = revision }, s.Token))
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        // A stale revision is a conflict and writes nothing.
        using (var stale = await client.PostAsJsonAsync($"{root}/history/{wrong.Id}/restore", new { expectedRevision = revision - 1 }, s.Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Contains("revision_conflict", await stale.Content.ReadAsStringAsync(s.Token), StringComparison.Ordinal);
        }
        // A creation has no earlier version.
        var creation = (await s.HistoryAsync())[^1];
        using (var nothing = await client.PostAsJsonAsync($"{root}/history/{creation.Id}/restore", new { expectedRevision = revision }, s.Token))
            Assert.Equal(HttpStatusCode.BadRequest, nothing.StatusCode);

        using (var restored = await client.PostAsJsonAsync($"{root}/history/{wrong.Id}/restore", new { expectedRevision = revision }, s.Token))
        {
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            var body = await restored.Content.ReadFromJsonAsync<JsonElement>(s.Token);
            Assert.True(body.GetProperty("restored").GetBoolean());
            Assert.True(body.GetProperty("page").GetProperty("revision").GetInt64() > revision);
        }
        Assert.Equal("Neo is a beagle.", (await s.Wiki.GetByIdAsync(s.Owner.Id, s.Agent, page.Id, s.Token))!.Markdown);
        var restore = (await s.HistoryAsync())[0];
        Assert.Equal(("restore", wrong.Id, "Neo is a poodle."), (restore.Cause, restore.RestoredFrom.GetValueOrDefault(),
            (await s.Wiki.GetHistoryAsync(s.Owner.Id, s.Agent, restore.Id, s.Token))!.Markdown));
        // The same version again: nothing to write.
        var now = (await s.Wiki.GetByIdAsync(s.Owner.Id, s.Agent, page.Id, s.Token))!.Revision;
        using (var same = await client.PostAsJsonAsync($"{root}/history/{wrong.Id}/restore", new { expectedRevision = now }, s.Token))
            Assert.False((await same.Content.ReadFromJsonAsync<JsonElement>(s.Token)).GetProperty("restored").GetBoolean());

        // A deleted page comes back under its id and path; a withdrawn version needs confirmation; an occupied path refuses.
        await s.SqlAsync("DELETE FROM agent_memory_wiki_pages WHERE id=@page", ("page", page.Id));
        var deletion = (await s.HistoryAsync())[0];
        await s.SqlAsync("UPDATE agent_memory_wiki_page_history SET withdrawn_at=clock_timestamp() WHERE id=@id", ("id", deletion.Id));
        using (var unconfirmed = await client.PostAsJsonAsync($"{root}/history/{deletion.Id}/restore", new { expectedRevision = (long?)null }, s.Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
            Assert.Contains("withdrawn_confirmation_required", await unconfirmed.Content.ReadAsStringAsync(s.Token), StringComparison.Ordinal);
        }
        var squatter = await s.Wiki.UpsertAsync(s.Owner.Id, s.Agent, "pets", "Pets", "Someone else.", s.Token);
        using (var taken = await client.PostAsJsonAsync($"{root}/history/{deletion.Id}/restore",
                   new { expectedRevision = (long?)null, confirmWithdrawn = true }, s.Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
            Assert.Contains("path_taken", await taken.Content.ReadAsStringAsync(s.Token), StringComparison.Ordinal);
        }
        await s.SqlAsync("DELETE FROM agent_memory_wiki_pages WHERE id=@page", ("page", squatter.Id));
        using (var back = await client.PostAsJsonAsync($"{root}/history/{deletion.Id}/restore",
                   new { expectedRevision = (long?)null, confirmWithdrawn = true }, s.Token))
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        var returned = (await s.Wiki.GetByIdAsync(s.Owner.Id, s.Agent, page.Id, s.Token))!;
        Assert.Equal(("pets", "Neo is a beagle."), (returned.Path, returned.Markdown));
        Assert.Equal("created", (await s.HistoryAsync(page.Id))[0].Change);
    }
}
