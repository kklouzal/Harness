using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Reuse the existing real schema/owner/run fixture. These tests cover a method
// learned outside the consuming agent, not simulated cross-agent SQL strings.
public sealed partial class SkillEvidenceRegressionTests
{
    [PostgreSqlFact]
    public async Task SharedCatalogReusesProceduresButDoesNotShareSourceAuthorization()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        Assert.Equal(skill.Id, Assert.Single(await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra archive", f.Token)).Id);
        Assert.Equal(skill.Id, Assert.Single(await f.Store.SearchForLearningAsync(f.Owner, f.Claim.AgentId, "zebra archive", f.Token)).Id);
        Assert.Equal(skill.Body, (await f.Store.GetRevisionAsync(f.Owner, f.Claim.AgentId, skill.Id, 1, f.Token))!.Body);
        Assert.Empty(await f.Store.LookupAsync(Guid.NewGuid(), f.Claim.AgentId, "zebra archive", f.Token));
        Assert.Empty(await f.Store.LookupAsync(f.Owner, Guid.NewGuid(), "zebra archive", f.Token));
        await using var tx = await f.Connection.BeginTransactionAsync(f.Token);
        // A consumer cannot claim another agent's evidence as its own publication job.
        Assert.Null(await f.Store.PublishAsync(f.Connection, tx, f.Owner, f.Claim.AgentId,
            SkillContractTests.Example with { Title = "Unauthorized source copy" }, [origin.Proof], false, f.Token));
        await tx.RollbackAsync(f.Token);
    }

    [PostgreSqlFact]
    public async Task SharedPublicationSuppressesExactDuplicatesAcrossIndependentAgentSources()
    {
        await using var f = await Fixture.Create();
        var first = await LibraryOrigin(f); var second = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, first));
        Assert.Null(await PublishOrigin(f, second));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skills WHERE owner_user_id=@owner"));
        Assert.Equal(first.Agent, await f.Scalar("SELECT agent_id FROM skills WHERE id=@id", ("id", skill.Id)));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_revision_sources WHERE skill_id=@id", ("id", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task ConcurrentAgentPublicationsSerializeTheSharedBodyDecision()
    {
        await using var f = await Fixture.Create();
        var first = await LibraryOrigin(f); var second = await LibraryOrigin(f);
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync(f.Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await using var tx = await f.Connection.BeginTransactionAsync(deadline.Token);
        var inserted = await f.Store.PublishAsync(f.Connection, tx, f.Owner, first.Agent, SkillContractTests.Example, [first.Proof], false, deadline.Token);
        Assert.NotNull(inserted);
        async Task<StoredSkill?> Competitor()
        {
            await using var other = await connection.BeginTransactionAsync(deadline.Token);
            var result = await f.Store.PublishAsync(connection, other, f.Owner, second.Agent,
                SkillContractTests.Example, [second.Proof], false, deadline.Token);
            await other.CommitAsync(deadline.Token);
            return result;
        }
        var pending = Competitor();
        try
        {
            await using var monitor = new NpgsqlConnection(f.ConnectionString);
            await monitor.OpenAsync(deadline.Token);
            await using var wait = new NpgsqlCommand("SELECT @holder=ANY(pg_blocking_pids(@waiter))", monitor);
            wait.Parameters.AddWithValue("holder", f.Connection.ProcessID);
            wait.Parameters.AddWithValue("waiter", connection.ProcessID);
            while (await wait.ExecuteScalarAsync(deadline.Token) is not true)
                await Task.Delay(10, deadline.Token);
            Assert.False(pending.IsCompleted);
            await tx.CommitAsync(deadline.Token);
            Assert.Null(await pending);
        }
        finally
        {
            await deadline.CancelAsync();
            try { await pending; } catch (OperationCanceledException) { }
        }
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skills WHERE owner_user_id=@owner"));
    }

    [PostgreSqlFact]
    public async Task AnotherAgentCanRefineSharedIdentityUsingOnlyItsOwnNewEvidence()
    {
        await using var f = await Fixture.Create();
        var first = await LibraryOrigin(f); var second = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, first));
        await using var tx = await f.Connection.BeginTransactionAsync(f.Token);
        var revised = await f.Store.PublishAsync(f.Connection, tx, f.Owner, second.Agent,
            SkillContractTests.Example with { Summary = "Inspect archive membership and test the intended destination." },
            [second.Proof], false, f.Token, skill.Id, 1);
        Assert.NotNull(revised);
        Assert.Equal(skill.Id, revised.Id); Assert.Equal(2, revised.Revision);
        await tx.CommitAsync(f.Token);
        Assert.Equal(2, Assert.Single(await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra", f.Token)).Revision);
        Assert.Equal(first.Agent, await f.Scalar("SELECT agent_id FROM skills WHERE id=@id", ("id", skill.Id)));
        Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM skill_revision_sources WHERE skill_id=@id", ("id", skill.Id)));
        Assert.Equal(skill.Body, (await f.Store.GetRevisionAsync(f.Owner, second.Agent, skill.Id, 1, f.Token))!.Body);
    }

    [PostgreSqlFact]
    public async Task OriginDeletionPreservesSharedSkillAndOwnerRetirementProofs()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        await f.Execute("DELETE FROM agents WHERE id=@origin AND owner_user_id=@owner", ("origin", origin.Agent));
        Assert.IsType<DBNull>(await f.Scalar("SELECT agent_id FROM skills WHERE id=@id", ("id", skill.Id)));
        Assert.Equal(skill.Id, Assert.Single(await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra", f.Token)).Id);
        Assert.Equal(false, await f.Scalar("SELECT available FROM skill_revision_sources WHERE skill_id=@id", ("id", skill.Id)));
        Assert.True(await f.Store.RecordUseAsync(f.Owner, f.Claim.AgentId, skill.Id, "shared-origin-removed", f.Token, f.Claim.Id));
        await f.Execute("DELETE FROM skills WHERE id=@id", ("id", skill.Id));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_source_tombstones WHERE owner_user_id=@owner"));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_revision_tombstones WHERE skill_id=@id", ("id", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task NewOriginPublicationInvalidatesAnotherAgentsBoundarySelection()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var session = f.Session("shared-publication");
        Assert.DoesNotContain(await session.PrepareAsync(f.Input, f.Token), message => message.Skill is not null);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var boundary = await Boundary(f, 1);
        var input = AddBoundary(f.Input, boundary, 1);
        var prepared = await session.PrepareAsync(input, f.Token, atBoundary: true);
        var added = Assert.Single(prepared, message => message.OptionalSkill);
        Assert.Equal(skill.Id, added.Skill!.SkillId);
        Assert.Equal(boundary, added.Skill.BoundaryToolId);
        await session.SubmitAsync(prepared, f.Token);
        await session.AcceptAsync(f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@id", ("id", skill.Id)));
        var retained = await SkillContextSession.LoadRetainedAsync(f.ConnectionString, f.Owner, f.Claim.AgentId, f.Scope, "shared-publication", f.Token);
        Assert.Equal(skill.Body, Assert.Single(retained).Skill.Body);
        Assert.Empty(await SkillContextSession.LoadRetainedAsync(f.ConnectionString, f.Owner, origin.Agent, f.Scope, "shared-publication", f.Token));
        Assert.DoesNotContain(await session.PrepareAsync(prepared, f.Token, atBoundary: true), message => message.OptionalSkill);
    }

    [PostgreSqlFact]
    public async Task SharedExplicitLookupCommitsConsumerReceiptAndAvoidsAutomaticDuplication()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var tool = await RunningSharedLookup(f, f.Claim.AgentId, f.Claim.ConversationId, f.Claim.Id);
        var result = await SkillLookupDelivery.CompleteAsync(f.ConnectionString, f.Claim, f.Claim.AgentId, tool, f.Store, [skill], f.Token);
        using var payload = JsonDocument.Parse(result);
        Assert.Equal("matched", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(skill.Body, payload.RootElement.GetProperty("skills")[0].GetProperty("body").GetString());
        var session = f.Session("shared-explicit");
        var input = AddBoundary(f.Input, tool, 1, SkillLookupTool.Name, result);
        Assert.DoesNotContain(await session.PrepareAsync(input, f.Token, atBoundary: true), message => message.Skill is not null);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@id AND run_id=@run", ("id", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task SharedNativePresenceAndCompactionRemainConsumerScoped()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var native = NativeSession(f, "shared-native");
        await native.SubmitAsync(await native.PrepareAsync(f.Input, f.Token), f.Token);
        await native.StartedAsync("shared-consumer-thread", f.Token);
        Assert.Equal(new SkillRevisionIdentity(skill.Id, skill.Revision, skill.ContentHash), Assert.Single(native.KnownRevisions));
        await native.NativeCompactedAsync(f.Token);
        Assert.Empty(native.KnownRevisions);
        Assert.DoesNotContain(await native.PrepareAsync(f.Input, f.Token, nativeInputOnly: true), message => message.OptionalSkill);
        var nextWindow = f.Session("after-adopted-compaction");
        Assert.Single(await nextWindow.PrepareAsync(f.Input, f.Token), message => message.OptionalSkill);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@id", ("id", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task SharedSourceCorrectionWithdrawsEveryConsumerButNotUnrelatedWork()
    {
        await VerifySharedWithdrawal(correction: true);
    }

    [PostgreSqlFact]
    public async Task SharedLibraryDeleteWithdrawsAutomaticAndExplicitConsumersAcrossAgents()
    {
        await VerifySharedWithdrawal(correction: false);
    }

    private static async Task VerifySharedWithdrawal(bool correction)
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f); var other = await LibraryOrigin(f); var unrelated = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var session = f.Session("shared-withdrawal");
        await session.SubmitAsync(await session.PrepareAsync(f.Input, f.Token), f.Token);
        await session.AcceptAsync(f.Token);
        var lookup = await RunningSharedLookup(f, other.Agent, other.Conversation, other.Run);
        var claim = f.Claim with { Id = other.Run, AgentId = other.Agent, ConversationId = other.Conversation };
        await SkillLookupDelivery.CompleteAsync(f.ConnectionString, claim, other.Agent, lookup, f.Store, [skill], f.Token);
        await using (var recording = new NpgsqlConnection(f.ConnectionString))
        {
            await recording.OpenAsync(f.Token);
            await ContextInjectionStore.RecordAsync(recording, f.Owner, f.Claim.ConversationId, f.Claim.Id, 1, [
                new("skill", "withdrawn body", "guidance", ContextInjectionAnchor.None, null, "before", $"[Harness procedural guidance: {skill.Id} revision 1]\n{skill.Body}"),
                new("skill", "other body", "guidance", ContextInjectionAnchor.None, null, "before", $"[Harness procedural guidance: {Guid.NewGuid()} revision 1]\nOther"),
            ], f.Token);
        }
        await f.Execute("UPDATE execution_scopes SET provider_continuation_id='before-withdrawal',provider_continuation_fingerprint=repeat('a',64) WHERE id=ANY(@scopes)", ("scopes", new[] { f.Scope, other.Scope }));
        if (correction)
            await f.Execute("UPDATE messages SET content='Correction: archive technique did not establish the claimed result.' WHERE id=@evidence", ("evidence", origin.Evidence));
        else
        {
            var owner = new CurrentUser(f.Owner, "Shared library");
            await using var factory = new DatabaseApplicationFactory(f.ConnectionString, owner);
            using var client = factory.CreateClient();
            using var response = await client.DeleteAsync($"/api/skills/{skill.Id}", f.Token);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        // The injection record keeps no copy of a withdrawn procedure, and only of that one.
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM context_injections WHERE label='withdrawn body'"));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM context_injections WHERE label='other body'"));
        foreach (var run in new[] { f.Claim.Id, other.Run })
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@target", ("target", run)));
        Assert.Equal("running", await f.Scalar("SELECT status FROM runs WHERE id=@target", ("target", unrelated.Run)));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM execution_scopes WHERE id=ANY(@scopes) AND provider_continuation_id IS NOT NULL", ("scopes", new[] { f.Scope, other.Scope })));
        var redacted = Assert.IsType<string>(await f.Scalar("SELECT provider_result_content FROM tool_executions WHERE id=@lookup", ("lookup", lookup)));
        Assert.DoesNotContain(skill.Body, redacted);
        using var result = JsonDocument.Parse(redacted);
        Assert.Equal("unavailable", result.RootElement.GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task RetentionRedactsExpiredSharedRevisionsInEveryConsumersLookup()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var tool = await RunningSharedLookup(f, f.Claim.AgentId, f.Claim.ConversationId, f.Claim.Id);
        await SkillLookupDelivery.CompleteAsync(f.ConnectionString, f.Claim, f.Claim.AgentId, tool, f.Store, [skill], f.Token);
        await f.Execute("UPDATE skills SET activated_at=clock_timestamp()-interval '121 days',last_used_at=clock_timestamp()-interval '121 days' WHERE id=@id", ("id", skill.Id));
        await f.Store.RetireInactiveAsync(f.Token);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skills WHERE id=@id", ("id", skill.Id)));
        var result = Assert.IsType<string>(await f.Scalar("SELECT provider_result_content FROM tool_executions WHERE id=@tool", ("tool", tool)));
        using var document = JsonDocument.Parse(result);
        Assert.Equal("expired", document.RootElement.GetProperty("skills")[0].GetProperty("delivery").GetString());
        Assert.DoesNotContain("body", document.RootElement.GetProperty("skills")[0].EnumerateObject().Select(value => value.Name));
    }

    [PostgreSqlFact]
    public async Task GlobalHistoryEnrollmentKeepsDistinctAgentScopesAndRequiresExplicitMode()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var config = PostgresTestSupport.Configuration(f.ConnectionString, $"library-history-{Guid.NewGuid():N}", "History test");
        var learning = new SkillLearningStore(config, f.Store);
        await f.Store.SetModeAsync(f.Owner, SkillMode.Disabled, f.Token);
        Assert.Equal(0, await learning.RequestHistoryAsync(f.Owner, null, f.Token));
        await f.Store.SetModeAsync(f.Owner, SkillMode.Shadow, f.Token);
        Assert.Equal(2, await learning.RequestHistoryAsync(f.Owner, null, f.Token));
        Assert.Equal(0, await learning.RequestHistoryAsync(f.Owner, null, f.Token));
        Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM skill_learning_scopes WHERE scope_id=ANY(@scopes)", ("scopes", new[] { f.Scope, origin.Scope })));
        Assert.Equal(0, await learning.RequestHistoryAsync(Guid.NewGuid(), null, f.Token));
        Assert.Equal(0, (await learning.GetStatusAsync(Guid.NewGuid(), null, f.Token)).Calls);
    }

    [PostgreSqlFact]
    public async Task LibraryApiRequiresNoAgentAndRetainsExplicitShadowActivation()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        await f.Store.SetModeAsync(f.Owner, SkillMode.Shadow, f.Token);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin, shadow: true));
        await using var factory = new DatabaseApplicationFactory(f.ConnectionString, new CurrentUser(f.Owner, "Library API"));
        using var client = factory.CreateClient();
        using var list = await client.GetFromJsonAsync<JsonDocument>("/api/skills", f.Token);
        var entry = Assert.Single(list!.RootElement.GetProperty("skills").EnumerateArray());
        Assert.Equal(skill.Id, entry.GetProperty("id").GetGuid());
        Assert.Equal(origin.Agent, entry.GetProperty("originAgentId").GetGuid());
        using var alias = await client.GetFromJsonAsync<JsonDocument>($"/api/agents/{f.Claim.AgentId}/skills", f.Token);
        Assert.Equal(entry.GetRawText(), Assert.Single(alias!.RootElement.GetProperty("skills").EnumerateArray()).GetRawText());
        using var body = await client.GetFromJsonAsync<JsonDocument>($"/api/skills/{skill.Id}", f.Token);
        Assert.Equal(skill.Body, body!.RootElement.GetProperty("body").GetString());
        await f.Store.SetModeAsync(f.Owner, SkillMode.Active, f.Token);
        Assert.Empty(await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra", f.Token));
        using (var stale = await client.PostAsJsonAsync($"/api/skills/{skill.Id}/activate", new { expectedRevision = 2 }, f.Token))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var activated = await client.PostAsJsonAsync($"/api/skills/{skill.Id}/activate", new { expectedRevision = 1 }, f.Token))
            Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
        Assert.Equal(skill.Id, Assert.Single(await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra", f.Token)).Id);
        await f.Execute("DELETE FROM agents WHERE id=@origin", ("origin", origin.Agent));
        using var orphan = await client.GetFromJsonAsync<JsonDocument>($"/api/skills/{skill.Id}", f.Token);
        Assert.Equal(JsonValueKind.Null, orphan!.RootElement.GetProperty("originAgentId").ValueKind);
        using (var retired = await client.PostAsync($"/api/skills/{skill.Id}/retire", null, f.Token))
            Assert.Equal(HttpStatusCode.NoContent, retired.StatusCode);
        Assert.Equal("running", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
        Assert.Empty(await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra", f.Token));
    }

    // The Library lists by title, filters by status and text, counts the whole library and says when each
    // skill was last used and when the inactivity sweep may remove it.
    [PostgreSqlFact]
    public async Task LibraryListIsOrderedByTitleFilteredAndDescribesLifecycle()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        await f.Store.SetModeAsync(f.Owner, SkillMode.Active, f.Token);
        var sequence = 10;
        async Task<Guid> Publish(string title, string summary, bool shadow)
        {
            var evidence = Guid.NewGuid(); var text = $"Evidence for {title}.";
            await f.Execute("""
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@evidence,@owner,@origin_conversation,@origin_run,@sequence,'assistant',@content);
                """, ("evidence", evidence), ("origin_conversation", origin.Conversation), ("origin_run", origin.Run),
                ("sequence", sequence++), ("content", text));
            // A skill is published shadow only in Shadow mode and active only in Active mode.
            await f.Store.SetModeAsync(f.Owner, shadow ? SkillMode.Shadow : SkillMode.Active, f.Token);
            await using var transaction = await f.Connection.BeginTransactionAsync(f.Token);
            var skill = await f.Store.PublishAsync(f.Connection, transaction, f.Owner, origin.Agent,
                SkillContractTests.Example with { Title = title, Summary = summary },
                [new("message", evidence, SkillContract.HashContent(text))], shadow, f.Token);
            await transaction.CommitAsync(f.Token);
            return Assert.IsType<StoredSkill>(skill).Id;
        }
        var gamma = await Publish("Gamma restore", "Restore a volume from a snapshot.", shadow: false);
        var beta = await Publish("beta rollout", "Roll a deployment and watch it.", shadow: true);
        var percent = await Publish("Delta reaches 100% coverage", "Measure line coverage.", shadow: false);
        var alpha = await Publish("Alpha archive", "Pack a ROLLOUT bundle.", shadow: false);
        await using var factory = new DatabaseApplicationFactory(f.ConnectionString, new CurrentUser(f.Owner, "Library list"));
        using var client = factory.CreateClient();
        using (var retire = await client.PostAsync($"/api/skills/{gamma}/retire", null, f.Token))
            Assert.Equal(HttpStatusCode.NoContent, retire.StatusCode);
        async Task<(Guid[] Ids, JsonElement Root)> List(string suffix)
        {
            var document = await client.GetFromJsonAsync<JsonElement>("/api/skills" + suffix, f.Token);
            return ([.. document.GetProperty("skills").EnumerateArray().Select(entry => entry.GetProperty("id").GetGuid())], document);
        }

        var (all, root) = await List("");
        Assert.Equal([alpha, beta, percent, gamma], all);
        var counts = root.GetProperty("counts");
        Assert.Equal((2, 1, 1), (counts.GetProperty("active").GetInt32(), counts.GetProperty("shadow").GetInt32(), counts.GetProperty("retired").GetInt32()));
        var first = root.GetProperty("skills")[0];
        Assert.Equal("Pack a ROLLOUT bundle.", first.GetProperty("summary").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("lastUsedAt").ValueKind);
        var remaining = first.GetProperty("expiresAt").GetDateTime().ToUniversalTime() - DateTime.UtcNow;
        Assert.InRange(remaining.TotalDays, StorageGovernanceStore.MinimumAgeDays - 1, StorageGovernanceStore.MinimumAgeDays);
        Assert.InRange((DateTime.UtcNow - first.GetProperty("revisedAt").GetDateTime().ToUniversalTime()).TotalMinutes, -1, 10);

        Assert.Equal([beta], (await List("?status=shadow")).Ids);
        Assert.Equal([gamma], (await List("?status=retired")).Ids);
        Assert.Equal([alpha, percent], (await List("?status=active")).Ids);
        // Text matches title or summary without regard to case; wildcard characters are literal.
        Assert.Equal([alpha, beta], (await List("?query=rollout")).Ids);
        Assert.Equal([percent], (await List("?query=" + Uri.EscapeDataString("100%"))).Ids);
        Assert.Equal([percent], (await List("?query=" + Uri.EscapeDataString("%"))).Ids);
        Assert.Empty((await List("?query=_")).Ids);
        Assert.Equal([alpha], (await List("?status=active&query=ROLLOUT")).Ids);
        // Several words: every one, in any order, in the title or the summary, with the same cursor.
        Assert.Equal([alpha], (await List("?query=" + Uri.EscapeDataString("bundle  alpha"))).Ids);
        Assert.Equal([percent], (await List("?query=" + Uri.EscapeDataString("line % delta"))).Ids);
        Assert.Empty((await List("?query=" + Uri.EscapeDataString("alpha snapshot"))).Ids);
        Assert.Equal([beta], (await List($"?after={alpha}&query=" + Uri.EscapeDataString("a rollout"))).Ids);
        // The filtered counts still describe the whole library.
        Assert.Equal(2, (await List("?status=shadow")).Root.GetProperty("counts").GetProperty("active").GetInt32());
        // A cursor continues in title order; one whose skill is gone ends the listing.
        Assert.Equal([beta, percent, gamma], (await List($"?after={alpha}")).Ids);
        Assert.Equal([gamma], (await List($"?after={percent}")).Ids);
        Assert.Equal([percent], (await List($"?status=active&after={alpha}")).Ids);
        var (gone, goneRoot) = await List($"?after={Guid.NewGuid()}");
        Assert.Empty(gone);
        Assert.False(goneRoot.GetProperty("hasMore").GetBoolean());
        using (var alias = await client.GetAsync($"/api/agents/{origin.Agent}/skills?status=shadow", f.Token))
            Assert.Equal([beta], (await alias.Content.ReadFromJsonAsync<JsonElement>(f.Token)).GetProperty("skills").EnumerateArray().Select(entry => entry.GetProperty("id").GetGuid()));
        using (var invalid = await client.GetAsync("/api/skills?status=unknown", f.Token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var tooLong = await client.GetAsync("/api/skills?query=" + new string('a', 161), f.Token))
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        // Mining status says whether the learner has a provider it can use, by the worker's own test.
        var mining = await client.GetFromJsonAsync<JsonElement>("/api/skills/mining", f.Token);
        var selected = await factory.Services.GetRequiredService<IProviderRegistryReader>().GetDefaultSkillLearningAsync(f.Owner, f.Token);
        Assert.Equal(selected is not null && SkillLearningWorker.CanLearnWith(selected, factory.Services.GetRequiredService<ProviderAdapterCatalog>()),
            mining.GetProperty("learningProviderReady").GetBoolean());
    }

    [PostgreSqlFact]
    public async Task SharedLibraryNeverSharesAcrossOwnersOrAcceptsAForeignAgentAlias()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(f.ConnectionString,
            $"other-library-{Guid.NewGuid():N}", "Other owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(f.ConnectionString, other);
            using var client = factory.CreateClient();
            using var all = await client.GetFromJsonAsync<JsonDocument>("/api/skills", f.Token);
            Assert.Empty(all!.RootElement.GetProperty("skills").EnumerateArray());
            using (var denied = await client.GetAsync($"/api/skills/{skill.Id}", f.Token))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using (var denied = await client.DeleteAsync($"/api/skills/{skill.Id}", f.Token))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using (var denied = await client.PostAsync($"/api/skills/{skill.Id}/retire", null, f.Token))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using (var denied = await client.PostAsJsonAsync($"/api/skills/{skill.Id}/activate", new { expectedRevision = 1 }, f.Token))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using (var denied = await client.GetAsync($"/api/agents/{origin.Agent}/skills", f.Token))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skills WHERE id=@id", ("id", skill.Id)));
        }
        finally { await PostgresTestSupport.DeleteUsers(f.ConnectionString, other.Id); }
    }

    private sealed record LibraryOriginData(Guid Agent, Guid Conversation, Guid Run, Guid Evidence, Guid Scope, SkillSourceProof Proof);

    private static async Task<LibraryOriginData> LibraryOrigin(Fixture f)
    {
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid(); var evidence = Guid.NewGuid();
        const string text = "Inspect zebra archive members, confine extracted paths, and verify source and destination membership.";
        await f.Execute("""
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@origin,@owner,'Other skill origin','Independent context.');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@origin_conversation,@owner,@origin,'Other evidence');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@origin_run,@owner,@origin_conversation,'running',clock_timestamp());
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES(@evidence,@owner,@origin_conversation,@origin_run,0,'user',@content);
            """, ("origin", agent), ("origin_conversation", conversation), ("origin_run", run), ("evidence", evidence), ("content", text));
        var scope = Assert.IsType<Guid>(await f.Scalar("SELECT execution_scope_id FROM runs WHERE id=@origin_run", ("origin_run", run)));
        return new(agent, conversation, run, evidence, scope, new("message", evidence, SkillContract.HashContent(text)));
    }

    private static async Task<StoredSkill?> PublishOrigin(Fixture f, LibraryOriginData origin, bool shadow = false)
    {
        await using var transaction = await f.Connection.BeginTransactionAsync(f.Token);
        var result = await f.Store.PublishAsync(f.Connection, transaction, f.Owner, origin.Agent, SkillContractTests.Example,
            [origin.Proof], shadow, f.Token);
        await transaction.CommitAsync(f.Token);
        return result;
    }

    private static async Task<Guid> RunningSharedLookup(Fixture f, Guid agent, Guid conversation, Guid run)
    {
        var tool = Guid.NewGuid();
        await f.Execute("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,started_at)
            VALUES(@lookup,@owner,@consumer_agent,@consumer_conversation,@consumer_run,1,1,'shared-lookup',gen_random_uuid(),
                'skill_lookup','{}','skill_lookup','running',clock_timestamp());
            """, ("lookup", tool), ("consumer_agent", agent), ("consumer_conversation", conversation), ("consumer_run", run));
        return tool;
    }
}
