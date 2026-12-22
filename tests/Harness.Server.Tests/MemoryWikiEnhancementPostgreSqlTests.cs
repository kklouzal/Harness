using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryWikiEnhancementPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task CommittedEditWakesTheConsumerButDoesNotBypassAnOlderBackoff()
    {
        await using var f = await Fixture.Create();
        Assert.False(await f.Wake.WaitAsync(TimeSpan.Zero, f.Token));
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The database is PostgreSQL.", f.Token);
        Assert.True(await f.Wake.WaitAsync(TimeSpan.Zero, f.Token));
        var batch = await f.Queue.ClaimBatchAsync(5, f.Token);
        Assert.True(await f.Queue.RetryOrFailBatchAsync(batch, "provider unavailable", 5, f.Token));
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Forget, "Forget the database choice.", f.Token);
        Assert.True(await f.Wake.WaitAsync(TimeSpan.Zero, f.Token));
        Assert.Empty(await f.Queue.ClaimBatchAsync(5, f.Token));
        var status = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal("ordered_head_backoff", status.State);
        Assert.Equal(1, status.ReadyExplicit);
        Assert.Equal(1, status.Delayed);
        Assert.NotNull(status.NextRetryAt);
        Assert.True(await f.Queue.NextWakeDelayAsync(TimeSpan.FromSeconds(30), f.Token) > TimeSpan.Zero);
    }

    [PostgreSqlFact]
    public async Task FinalViewAllowsNewLinkedPagesAndRejectsForeignOrMissingTargetsAtomically()
    {
        await using var f = await Fixture.Create();
        var batch = await f.Claim(MemoryEditAction.Remember, "The reporting service uses the database.");
        var a = New("systems/reporting", "Reporting", "# Reporting\nUses [Database](wiki:systems/database).");
        var b = New("systems/database", "Database", "# Database\nPostgreSQL is selected; migration is not deployed.");
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [a, b], [], [], [], f.Token,
            [new(batch[0].Id, "applied", "Recorded the supported reporting/database relationship.", [a.Path, b.Path])]));
        var report = (await f.Wiki.GetAsync(f.Owner, f.Agent, a.Path, f.Token))!;
        var database = (await f.Wiki.GetAsync(f.Owner, f.Agent, b.Path, f.Token))!;
        var inspection = (await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, database.Id, f.Token))!;
        Assert.Equal(report.Id.ToString("D"), Assert.Single(inspection.Backlinks).Id);
        Assert.Empty((await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, report.Id, f.Token))!.MissingTargets);
        await f.Wiki.UpsertAsync(f.Owner, f.OtherAgent, "systems/private", "Private", "Other agent's fact.", f.Token);
        batch = await f.Claim(MemoryEditAction.Remember, "A new relationship.");
        await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [New("systems/invalid", "Invalid", "[Private](wiki:systems/private)")], [], [], [], f.Token,
            [new(batch[0].Id, "applied", "Supposed relation.", ["systems/invalid"])]));
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/invalid", f.Token));
        Assert.Equal("processing", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", batch[0].Id)));
        Assert.IsType<DBNull>(await f.Value("SELECT curation_outcome FROM memory_write_candidates WHERE id=@id", ("id", batch[0].Id)));
    }

    [PostgreSqlFact]
    public async Task OrdinaryDeletionPreservesInboundReferencesButPrivacyDoesNotPreserveForgottenContent()
    {
        await using var f = await Fixture.Create();
        var target = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/value", "Value", "Old personal fact.", f.Token);
        await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/reference", "Reference", "[Related topic](w&#105;ki:facts/value)", f.Token);
        var batch = await f.Claim(MemoryEditAction.Revise, "Reorganize this topic without dropping references.");
        var deletion = new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Delete, target.Path, null, null, target.Id, target.UpdatedAt);
        var context = new[] { new MemoryEditQueue.ContextPage(target.Path, target.Id, target.UpdatedAt) };
        await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch, [deletion], context, [], [], f.Token,
            [new(batch[0].Id, "applied", "Remove an allegedly obsolete identity.", [])]));
        Assert.NotNull(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, target.Id, f.Token));
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [], context, [], [], f.Token,
            [new(batch[0].Id, "not_retained", "No supported reorganization could remove this linked identity safely.", [])]));
        batch = await f.Claim(MemoryEditAction.Forget, "Forget the old personal fact.");
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [deletion], context, [], [], f.Token,
            [new(batch[0].Id, "applied", "Forgot the identified fact; no archival content was retained.", [])]));
        Assert.Null(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, target.Id, f.Token));
        var reference = (await f.Wiki.GetAsync(f.Owner, f.Agent, "facts/reference", f.Token))!;
        Assert.Contains(target.Path, (await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, reference.Id, f.Token))!.MissingTargets);
    }

    [PostgreSqlFact]
    public async Task DirectoryPaginationIsScopedOrderedAndTiedToTheQuery()
    {
        await using var f = await Fixture.Create();
        await f.Sql("""
            INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown)
            SELECT gen_random_uuid(),@owner,@agent,'systems/'||lpad(n::text,3,'0'),'Topic '||n,'Established fact.'
            FROM generate_series(0,104) n;
            """);
        var first = await f.Wiki.DirectoryAsync(f.Owner, f.Agent, null, null, 50, f.Token);
        Assert.True(first.HasMore);
        Assert.Equal(50, first.Pages.Count);
        var second = await f.Wiki.DirectoryAsync(f.Owner, f.Agent, null, first.NextCursor, 50, f.Token);
        var third = await f.Wiki.DirectoryAsync(f.Owner, f.Agent, null, second.NextCursor, 50, f.Token);
        Assert.False(third.HasMore);
        Assert.Null(third.NextCursor);
        Assert.Equal(105, first.Pages.Concat(second.Pages).Concat(third.Pages).Select(page => page.Id).Distinct().Count());
        Assert.Throws<ArgumentException>(() => MemoryWikiStore.DecodeCursor(first.NextCursor, f.OtherAgent, ""));
        Assert.Throws<ArgumentException>(() => MemoryWikiStore.DecodeCursor(first.NextCursor, f.Agent, "different"));
        Assert.Empty((await f.Wiki.DirectoryAsync(Guid.NewGuid(), f.Agent, null, null, 50, f.Token)).Pages);
        Assert.Empty((await f.Wiki.DirectoryAsync(f.Owner, f.Agent, "%", null, 50, f.Token)).Pages);
    }

    [PostgreSqlFact]
    public async Task TopicCollisionReturnsExistingIdentityRatherThanCreatingAnotherCopy()
    {
        await using var f = await Fixture.Create();
        var existing = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "database", "Database", "Current fact.", f.Token);
        var batch = await f.Claim(MemoryEditAction.Remember, "Database fact.");
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [New("database-copy", "Database", "Duplicate topic.")], [], [], [], f.Token,
            [new(batch[0].Id, "applied", "Copy", ["database-copy"])]));
        Assert.Contains(existing.Id.ToString("D"), error.Message);
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "database-copy", f.Token));
    }

    [PostgreSqlFact]
    public async Task CuratorGetsTheRejectedProposalAndRepairsItWithoutPartialMutation()
    {
        await using var f = await Fixture.Create();
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The project uses PostgreSQL; production migration is pending.", f.Token);
        var calls = 0;
        var worker = f.Worker(async (messages, source) =>
        {
            calls++;
            if (calls == 1)
                return Decision(source, [New("systems/database", "Database", "[Host](wiki:systems/missing)")]);
            Assert.Equal(4, messages.GetArrayLength());
            Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
            Assert.Contains("wiki:systems/missing", messages[2].GetProperty("content").GetString());
            using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
            Assert.False(feedback.RootElement.GetProperty("applied").GetBoolean());
            Assert.Contains("wiki_link_missing", feedback.RootElement.GetProperty("error").GetString());
            Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token));
            return Decision(source, [New("systems/database", "Database", "# Database\n\n## Current state\nPostgreSQL is selected. Production migration remains pending.")]);
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        Assert.Contains("remains pending", (await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token))!.Markdown);
        var status = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(1, status.Applied);
        Assert.Equal(0, status.Failed);
    }

    [PostgreSqlFact]
    public async Task MissingBodyCanBeLoadedFromTheDirectoryWithoutGivingMetadataWriteAuthority()
    {
        await using var f = await Fixture.Create();
        var old = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "old/canonical", "Legacy subject", "A preserved established restriction.", f.Token);
        for (var i = 0; i < 22; i++) await f.Wiki.UpsertAsync(f.Owner, f.Agent, $"recent/{i}", $"Recent {i}", "Unrelated information.", f.Token);
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "Remember another durable preference.", f.Token);
        var calls = 0;
        var worker = f.Worker((messages, source) =>
        {
            calls++;
            if (calls == 1)
            {
                Assert.Contains(source.GetProperty("pageDirectory").EnumerateArray(), page => page.GetProperty("id").GetGuid() == old.Id);
                Assert.DoesNotContain(source.GetProperty("existingPages").EnumerateArray(), page => page.GetProperty("id").GetGuid() == old.Id);
                return Task.FromResult<object>(new { operations = Array.Empty<object>(), suppressMemoryIds = Array.Empty<string>(), outcomes = Array.Empty<object>(), loadPageIds = new[] { old.Id.ToString("D") } });
            }
            Assert.Equal(0, source.GetProperty("remainingContextRequests").GetInt32());
            var body = Assert.Single(source.GetProperty("existingPages").EnumerateArray(), page => page.GetProperty("id").GetGuid() == old.Id);
            Assert.Equal(old.Markdown, body.GetProperty("markdown").GetString());
            return Task.FromResult(Decision(source, [New(old.Path, old.Title,
                "The additional preference is recorded without erasing the restriction.")], append: true));
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        var updated = (await f.Wiki.GetAsync(f.Owner, f.Agent, old.Path, f.Token))!;
        Assert.Equal(old.Id, updated.Id);
        Assert.Contains(old.Markdown, updated.Markdown);
    }

    [PostgreSqlFact]
    public async Task FiveOrderedRememberAppendsToTwoPagesPreserveBothSnapshotsAndCompleteTheBatchAtomically()
    {
        await using var f = await Fixture.Create();
        var alpha = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/alpha", "Alpha 中文",
            "Keep the 640-token limit and the independent deployment guard. 😀", f.Token);
        var beta = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/beta", "Beta",
            "The 0.25 s interval and 262144-token context remain qualified.", f.Token);
        var privatePage = await f.Wiki.UpsertAsync(f.Owner, f.OtherAgent, alpha.Path, "Private",
            "Other-agent knowledge must remain untouched.", f.Token);
        for (var index = 0; index < 5; index++)
            await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, $"Supported new fact {index}.", f.Token);
        var paths = new[] { alpha.Path, beta.Path, alpha.Path, beta.Path, alpha.Path };
        string[] additions = [];
        var calls = 0;
        var worker = f.Worker(async (_, source) =>
        {
            calls++;
            Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
            Assert.Equal(alpha, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, alpha.Id, f.Token));
            Assert.Equal(beta, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, beta.Id, f.Token));
            var requests = source.GetProperty("editRequests").EnumerateArray().ToArray();
            Assert.Equal(5, requests.Length);
            Assert.Equal(2, source.GetProperty("existingPages").GetArrayLength());
            Assert.DoesNotContain(source.GetProperty("existingPages").EnumerateArray(), page => page.GetProperty("id").GetGuid() == privatePage.Id);
            additions = requests.Select(request => request.GetProperty("content").GetString()!).ToArray();
            return new
            {
                operations = additions.Select((addition, index) => new
                { action = "append", path = paths[index], markdown = addition }).ToArray(),
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = requests.Select((request, index) => new
                {
                    requestId = request.GetProperty("id").GetString(),
                    status = "applied",
                    reason = "The supported addition was retained beside the exact prior knowledge.",
                    pagePaths = new[] { paths[index] }
                }).ToArray()
            };
        });
        Assert.Equal(5, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(1, calls);
        var storedAlpha = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, alpha.Id, f.Token))!;
        var storedBeta = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, beta.Id, f.Token))!;
        Assert.Equal(alpha.Markdown + "\n\n" + string.Join("\n\n", additions.Where((_, index) => index % 2 == 0)), storedAlpha.Markdown);
        Assert.Equal(beta.Markdown + "\n\n" + string.Join("\n\n", additions.Where((_, index) => index % 2 != 0)), storedBeta.Markdown);
        Assert.Equal(alpha.Title, storedAlpha.Title);
        Assert.Equal(beta.Title, storedBeta.Title);
        Assert.Equal(alpha.CreatedAt, storedAlpha.CreatedAt);
        Assert.Equal(beta.CreatedAt, storedBeta.CreatedAt);
        Assert.Equal(privatePage, await f.Wiki.GetByIdAsync(f.Owner, f.OtherAgent, privatePage.Id, f.Token));
        var queue = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(5, queue.Completed);
        Assert.Equal(5, queue.Applied);
        Assert.Equal(0, queue.Failed);
        Assert.Equal(0, queue.Delayed);
        Assert.Equal(2, (await f.Wiki.DirectoryAsync(f.Owner, f.Agent, null, null, 100, f.Token)).Pages.Count);
    }

    [PostgreSqlFact]
    public async Task AdmissionReleasesOnlyTheOrderedTailBeforeSpendingInference()
    {
        await using var f = await Fixture.Create();
        for (var i = 0; i < 5; i++) await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, $"Fact {i}.", f.Token);
        var seen = new List<Guid>(); var sizes = new List<int>();
        var worker = f.Worker((messages, source) =>
        {
            var requests = source.GetProperty("editRequests").EnumerateArray().ToArray();
            sizes.Add(requests.Length); seen.AddRange(requests.Select(item => item.GetProperty("id").GetGuid()));
            return Task.FromResult(Decision(source, requests.Select(item => New("facts/" + item.GetProperty("id").GetGuid().ToString("N"),
                item.GetProperty("content").GetString()!, item.GetProperty("content").GetString()!)).ToArray()));
        }, maxAdmitted: 2);
        Assert.Equal(5, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(5, seen.Distinct().Count());
        Assert.All(sizes, size => Assert.InRange(size, 1, 2));
        Assert.Equal(5, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Applied);
        Assert.Equal(5, (await f.Wiki.DirectoryAsync(f.Owner, f.Agent, null, null, 100, f.Token)).Pages.Count);
    }

    [PostgreSqlFact]
    public async Task UnaccountedRequestsAreNotAcknowledgedAfterTheOneRepairIsExhausted()
    {
        await using var f = await Fixture.Create();
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "A durable fact that must not silently disappear.", f.Token);
        var calls = 0;
        var worker = f.Worker((_, _) => { calls++; return Task.FromResult<object>(new { operations = Array.Empty<object>(), suppressMemoryIds = Array.Empty<string>() }); });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        var status = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, status.Completed);
        Assert.Equal(1, status.Delayed);
        Assert.Equal(0L, await f.Value("SELECT count(*) FROM agent_memory_wiki_pages WHERE agent_id=@agent"));
    }

    [PostgreSqlFact]
    public async Task AProviderIgnoringTheAdmittedIdentityEnumCannotPublishAWrongRequestOutcome()
    {
        await using var f = await Fixture.Create();
        var admitted = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember,
            "A durable database preference remains pending until this request is accounted for.", f.Token);
        var wrongId = Guid.NewGuid();
        Assert.NotEqual(admitted.Id, wrongId);
        var calls = 0;
        var worker = f.Worker(async (messages, source) =>
        {
            calls++;
            Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token));
            Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
            Assert.Equal(admitted.Id, Assert.Single(source.GetProperty("editRequests").EnumerateArray()).GetProperty("id").GetGuid());
            if (calls == 2)
            {
                using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
                Assert.False(feedback.RootElement.GetProperty("applied").GetBoolean());
                Assert.Contains("wiki_request_coverage", feedback.RootElement.GetProperty("error").GetString());
            }
            return new
            {
                operations = new[] { new { action = "create", path = "systems/database", title = "Database", markdown = "A valid page proposal with an unaccounted request must not publish." } },
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = new[] { new { requestId = wrongId.ToString("D"), status = "applied", reason = "The provider ignored its identity constraint.", pagePaths = new[] { "systems/database" } } }
            };
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token));
        var status = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, status.Completed);
        Assert.Equal(1, status.Delayed);
        Assert.Contains("wiki_request_coverage", Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", admitted.Id))));
        Assert.IsType<DBNull>(await f.Value("SELECT curation_outcome FROM memory_write_candidates WHERE id=@id", ("id", admitted.Id)));
    }

    // Production 2026-11-11/12: one request asked to load pages whose complete bodies were already supplied. The
    // expansion loaded nothing, so the next prompt was the same and so was the reply, until every retry ran out with
    // "One context expansion is allowed; it must contain no edits or outcomes". The fixture model answers the same
    // prompt the same way and finishes only when told the pages are already supplied.
    [PostgreSqlFact]
    public async Task ALoadRequestForAlreadySuppliedPagesIsAnsweredWithAPreciseCorrection()
    {
        await using var f = await Fixture.Create();
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Keep the deployment guard.", f.Token);
        var request = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The runtime pacing interval is 0.25 s.", f.Token);
        var calls = 0;
        var worker = f.Worker((messages, source) =>
        {
            calls++;
            Assert.Contains(source.GetProperty("existingPages").EnumerateArray(), item => item.GetProperty("id").GetGuid() == page.Id);
            var told = messages.GetArrayLength() == 4 && messages[3].GetProperty("content").GetString()!.Contains("wiki_context_supplied", StringComparison.Ordinal);
            if (told)
                Assert.Contains("Every requested page (systems/runtime) is already supplied in full", messages[3].GetProperty("content").GetString());
            return Task.FromResult(told
                ? Decision(source, [New(page.Path, page.Title, "The runtime pacing interval is 0.25 s.")], append: true)
                : new { operations = Array.Empty<object>(), suppressMemoryIds = Array.Empty<string>(), outcomes = Array.Empty<object>(), loadPageIds = new[] { page.Id.ToString("D") } });
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        Assert.Equal("curated", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Equal(page.Markdown + "\n\nThe runtime pacing interval is 0.25 s.", (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!.Markdown);
    }

    // Production 2026-11-13 (replayed): gemma4 returned a complete decision that also named an already-supplied page in
    // loadPageIds. Loading it would add nothing, so the id is dropped and the decision is published in one generation.
    [PostgreSqlFact]
    public async Task ADecisionThatAlsoAsksForAnAlreadySuppliedPageIsPublished()
    {
        await using var f = await Fixture.Create();
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Keep the deployment guard.", f.Token);
        var request = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The runtime pacing interval is 0.25 s.", f.Token);
        var calls = 0;
        var worker = f.Worker((_, source) =>
        {
            calls++;
            var decision = JsonSerializer.SerializeToNode(Decision(source, [New(page.Path, page.Title, "The runtime pacing interval is 0.25 s.")], append: true))!;
            decision["loadPageIds"] = new System.Text.Json.Nodes.JsonArray(page.Id.ToString("D"));
            return Task.FromResult<object>(decision);
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(1, calls);
        Assert.Equal("curated", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Equal(page.Markdown + "\n\nThe runtime pacing interval is 0.25 s.", (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!.Markdown);
    }

    // A failed explicit request appeared only inside Memory Wiki → Memory status. The attention summary (the Chat badge
    // and rail) now lists the ones a requeue would schedule, across agents, and a requeue removes them.
    [PostgreSqlFact]
    public async Task FailedExplicitMemoryRequestsAreInTheAttentionSummaryUntilRequeued()
    {
        await using var f = await Fixture.Create();
        var remember = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The user prefers tea. " + new string('x', 200), f.Token);
        var revise = await f.Queue.EnqueueAsync(f.Owner, f.OtherAgent, MemoryEditAction.Revise, "The deploy window moved to Friday.", f.Token);
        var dream = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "A Dreaming finding.", f.Token);
        var curated = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "Already curated.", f.Token);
        await f.Sql("""
            UPDATE memory_write_candidates SET origin='dream', action='nominate', authority='direct', evidence_provenance='[]'::jsonb, evidence_message_ids=ARRAY[gen_random_uuid()] WHERE id=@dream;
            UPDATE memory_write_candidates SET status='failed', attempts=5, last_error='invalid_provider_response'
                WHERE id IN (@remember, @revise, @dream);
            UPDATE memory_write_candidates SET status='curated' WHERE id=@curated;
            """, ("remember", remember.Id), ("revise", revise.Id), ("dream", dream.Id), ("curated", curated.Id));

        var page = await AttentionPages.ReadAsync(f.ConnectionString, f.Owner, null, null, null, f.Token);
        Assert.Equal(2, page.MemoryRequests.TotalCount);
        Assert.Equal(new[] { remember.Id, revise.Id }.Order(), page.MemoryRequests.Requests.Select(item => item.Id).Order());
        var first = page.MemoryRequests.Requests.Single(item => item.Id == remember.Id);
        Assert.Equal((f.Agent, "A", "remember", true), (first.AgentId, first.AgentName, first.Action, first.Truncated));
        Assert.Equal(AttentionPages.MemoryRequestSnippetLength, first.Snippet.Length);
        var second = page.MemoryRequests.Requests.Single(item => item.Id == revise.Id);
        Assert.Equal((f.OtherAgent, "B", "revise", "The deploy window moved to Friday.", false),
            (second.AgentId, second.AgentName, second.Action, second.Snippet, second.Truncated));

        // The wire names the web decodes (notifications.ts MemoryRequestAttention).
        using (var wire = JsonDocument.Parse(JsonSerializer.Serialize(page, JsonSerializerOptions.Web)))
        {
            var section = wire.RootElement.GetProperty("memoryRequests");
            Assert.Equal(2, section.GetProperty("totalCount").GetInt64());
            Assert.Equal(["id", "agentId", "agentName", "action", "snippet", "truncated", "failedAt"],
                section.GetProperty("requests")[0].EnumerateObject().Select(property => property.Name));
        }

        Assert.Equal(MemoryEditQueue.CurationRequeueOutcome.Requeued, (await f.Queue.RequeueFailedAsync(f.Owner, f.Agent, f.Token)).Outcome);
        page = await AttentionPages.ReadAsync(f.ConnectionString, f.Owner, null, null, null, f.Token);
        Assert.Equal(revise.Id, Assert.Single(page.MemoryRequests.Requests).Id);
        Assert.Equal(1, page.MemoryRequests.TotalCount);

        // A new identical request supersedes the failed one while it waits, and still once it is curated: the failure no
        // longer needs the owner (it used to come back as soon as the new request finished). The queue tells the owner's
        // pages, so the badge refreshes whether the owner or the agent's memory_edit queued it.
        using var attention = new UserNotificationBroadcaster();
        using var subscription = attention.Subscribe(f.Owner)!;
        var again = await new MemoryEditQueue(f.Configuration, f.Wake, attention)
            .EnqueueAsync(f.Owner, f.OtherAgent, MemoryEditAction.Revise, "The deploy window moved to Friday.", f.Token);
        Assert.True(subscription.Reader.TryRead(out var changed) && changed.AttentionChanged);
        page = await AttentionPages.ReadAsync(f.ConnectionString, f.Owner, null, null, null, f.Token);
        Assert.Equal(0, page.MemoryRequests.TotalCount);
        await f.Sql("UPDATE memory_write_candidates SET status='curated' WHERE id=@again", ("again", again.Id));
        page = await AttentionPages.ReadAsync(f.ConnectionString, f.Owner, null, null, null, f.Token);
        Assert.Equal(0, page.MemoryRequests.TotalCount);
        Assert.Empty(page.MemoryRequests.Requests);
    }

    [PostgreSqlFact]
    public async Task ReorganizationKeepsPageIdentityAndMarksItsProducedRevisionReviewed()
    {
        await using var f = await Fixture.Create();
        // This single-agent scheduler scenario has no cross-agent lookup work.
        await f.Sql("DELETE FROM agents WHERE id=@other AND owner_user_id=@owner;");
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/database", "Database", "We selected PostgreSQL. We created a migration. Production verification is pending.", f.Token);
        var store = new MemoryMaintenanceStore(f.ConnectionString, MaintenanceTestClock.Shared);
        await store.EnsureDueRunsAsync(f.Token);
        var run = (await store.ClaimAsync(f.Token))!;
        Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Consolidate, run.Kind);
        Assert.Equal(f.Owner, run.OwnerUserId);
        Assert.Equal(f.Agent, run.AgentId);
        Assert.True(await store.RefreshConsolidationIndexAsync(run, f.Token) > 0);
        run = (await store.ClaimAsync(f.Token))!;
        run = (await store.RegisterProviderCallAsync(run, f.Token))!;
        Assert.Equal(f.Owner, run.OwnerUserId);
        Assert.Equal(f.Agent, run.AgentId);
        Assert.True(page.Revision > 0 && page.Revision <= run.TargetRevision);
        var replacement = "# Database\n## Current state\nPostgreSQL is selected. The migration exists; production verification remains pending.";
        Assert.True(await store.ApplyConsolidationReviewAsync(run, [page], [], [page.Id], 0, true, f.Token,
            [new(page.Id, page.Title, replacement)]));
        var updated = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!;
        Assert.Equal(page.CreatedAt, updated.CreatedAt);
        Assert.Equal(page.Path, updated.Path);
        Assert.Equal(replacement, updated.Markdown);
        Assert.True(updated.Revision > page.Revision);
        Assert.Equal(updated.Revision, await f.Value("SELECT last_reviewed_revision FROM memory_consolidation_page_state WHERE page_id=@id", ("id", page.Id)));
    }

    [PostgreSqlFact]
    public async Task ExactSubjectWinsOverARecentlyEditedCatchall()
    {
        await using var f = await Fixture.Create();
        var canonical = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/postgres", "PostgreSQL", "Production verification is pending.", f.Token);
        await f.Wiki.UpsertAsync(f.Owner, f.Agent, "events/recent", "Recent activity", string.Concat(Enumerable.Repeat("PostgreSQL activity. ", 50)), f.Token);
        Assert.Equal(canonical.Id, Assert.Single(await MemoryRecallTestSupport.RecallAsync(f.ConnectionString, f.Owner, f.Agent, "PostgreSQL", 1, f.Token)).Id);
    }

    [PostgreSqlFact]
    public async Task ExplicitDeferralLeavesEveryAdmittedRequestUnfinishedWithoutAnotherRepairCall()
    {
        await using var f = await Fixture.Create();
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "A fact needing unavailable authoritative context.", f.Token);
        var calls = 0;
        var worker = f.Worker((_, source) =>
        {
            calls++;
            return Task.FromResult<object>(new
            {
                operations = Array.Empty<object>(),
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = source.GetProperty("editRequests").EnumerateArray().Select(request => new
                { requestId = request.GetProperty("id").GetString(), status = "deferred", reason = "Required complete topic does not fit the current bounded context.", pagePaths = Array.Empty<string>() }).ToArray()
            });
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(1, calls);
        var status = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, status.Completed);
        Assert.Equal(1, status.Delayed);
        Assert.Equal(0, status.NotRetained);
        Assert.Contains("curation_deferred", Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent")));
    }

    [PostgreSqlFact]
    public async Task DreamBackpressureDoesNotProduceAheadOfAnUncuratedAgentBacklog()
    {
        await using var f = await Fixture.Create();
        // This single-agent scheduler scenario has no cross-agent lookup work.
        await f.Sql("DELETE FROM agents WHERE id=@other AND owner_user_id=@owner;");
        var conversation = Guid.NewGuid();
        await f.Sql("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Old source');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                VALUES(gen_random_uuid(),@owner,@conversation,'user','Established source fact.',clock_timestamp()-interval '8 days');
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash)
                SELECT gen_random_uuid(),@owner,@agent,'remember','Queued fact '||n,
                    sha256(convert_to('Queued fact '||n,'UTF8')) FROM generate_series(1,100) n;
            """, ("conversation", conversation));
        var store = new MemoryMaintenanceStore(f.ConnectionString, MaintenanceTestClock.Shared);
        await store.EnsureDueRunsAsync(f.Token);
        Assert.Null(await store.ClaimAsync(f.Token));
        Assert.Equal(100, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).ReadyExplicit);
        // A completed fixture candidate creates capacity without dropping or
        // dequeuing pending work; eligibility remains source-driven.
        await f.Sql("UPDATE memory_write_candidates SET status='curated' WHERE id=(SELECT id FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent ORDER BY created_at,id LIMIT 1);");
        var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync(f.Token));
        Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Dream, run.Kind);
        Assert.Equal(f.Agent, run.AgentId);
        Assert.Equal(conversation, run.ConversationId);
        Assert.True(await store.ReleaseAsync(run, f.Token));
    }

    [PostgreSqlFact]
    public async Task EnhancementInitializationIsRepeatableWithoutRewritingExistingKnowledge()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        await using var f = await Fixture.Create(schema.ConnectionString);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/database", "Database", "A preserved fact, not a new observation.", f.Token);
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "Queued original request.", f.Token);
        await TestDatabase.InitializeAsync(f.Configuration);
        await TestDatabase.InitializeAsync(f.Configuration);
        var current = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!;
        Assert.Equal(page, current);
        Assert.Equal(1, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).ReadyExplicit);
        Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
    }

    [PostgreSqlFact]
    public async Task CanonicalPathAppendPreservesTheSuppliedPageWithoutAnIdentityCorrection()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/database", "Database",
            "PostgreSQL is selected. Do not deploy without approval.", f.Token);
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember,
            "Database tests pass; deployment is still unapproved.", f.Token);
        var calls = 0;
        var worker = f.Worker(async (messages, source) =>
        {
            calls++;
            Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
            Assert.Equal(2, messages.GetArrayLength());
            Assert.Contains(source.GetProperty("existingPages").EnumerateArray(),
                page => page.GetProperty("path").GetString() == original.Path);
            return Decision(source, [New(original.Path, original.Title,
                "Tests now pass; production authorization remains pending.")], append: true);
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(1, calls);
        Assert.Equal(0, await f.Value("SELECT attempts FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent"));
        Assert.Equal(1, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Applied);
        var stored = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token))!;
        Assert.Equal(original.Id, stored.Id);
        Assert.Equal(original.CreatedAt, stored.CreatedAt);
        Assert.Equal(original.Markdown + "\n\nTests now pass; production authorization remains pending.", stored.Markdown);
    }

    [PostgreSqlFact]
    public async Task RememberReplacementRejectionPublishesOnlyTheCorrectedAppendAndItsSiblingCreateAtomically()
    {
        await using var f = await Fixture.Create();
        const string originalBody = "# Runtime\n\nNever deploy without human approval. Preserve the independent rollback oracle.\nThe ticker is 0.25 s, the context is 262144 tokens and the tool budget is 640 tokens. 中文 café 😀";
        const string addition = "A supported new preference is to use UTC for reports.";
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime 中文 😀", originalBody, f.Token);
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember,
            "Use UTC for reports and retain the independent deployment guard.", f.Token);
        var calls = 0;
        var worker = f.Worker(async (messages, source) =>
        {
            calls++;
            Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
            Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "facts/reporting", f.Token));
            Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
            var proposed = JsonSerializer.SerializeToElement(Decision(source,
                [New("facts/reporting", "Reporting", "Reports use UTC."),
                    New(original.Path, "A lossy rewritten title", "The newest preference is UTC; unrelated engineering restrictions are omitted.")]));
            if (calls == 1) return proposed;
            Assert.Equal(2, calls);
            Assert.Equal(4, messages.GetArrayLength());
            using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
            Assert.Equal("harness_curator_validation", feedback.RootElement.GetProperty("origin").GetString());
            Assert.False(feedback.RootElement.GetProperty("applied").GetBoolean());
            Assert.Contains("wiki_remember_preservation", feedback.RootElement.GetProperty("error").GetString());
            return new
            {
                operations = new object[]
                {
                    new { action = "create", path = "facts/reporting", title = "Reporting", markdown = "Reports use UTC." },
                    new { action = "append", path = original.Path, markdown = addition }
                },
                suppressMemoryIds = proposed.GetProperty("suppressMemoryIds"),
                outcomes = proposed.GetProperty("outcomes"),
                loadPageIds = proposed.GetProperty("loadPageIds")
            };
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        var stored = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token))!;
        Assert.Equal(original.Id, stored.Id);
        Assert.Equal(original.Title, stored.Title);
        Assert.Equal(original.CreatedAt, stored.CreatedAt);
        Assert.Equal(originalBody + "\n\n" + addition, stored.Markdown);
        Assert.Equal("Reports use UTC.", (await f.Wiki.GetAsync(f.Owner, f.Agent, "facts/reporting", f.Token))!.Markdown);
        var queue = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(1, queue.Applied);
        Assert.Equal(1, queue.Completed);
        Assert.Equal(0, queue.Failed);
        Assert.Equal(0, await f.Value("SELECT attempts FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent"));
    }

    [PostgreSqlFact]
    public async Task OccupiedPathFeedbackCanLoadAnUnseenBodyInsteadOfSpendingBackoffRetries()
    {
        await using var f = await Fixture.Create();
        var existing = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "old/canonical", "Established subject",
            "Keep the established restriction.", f.Token);
        for (var i = 0; i < 22; i++) await f.Wiki.UpsertAsync(f.Owner, f.Agent, $"recent/{i}", $"Recent {i}", "Other facts.", f.Token);
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "Remember a durable preference.", f.Token);
        var calls = 0;
        var worker = f.Worker(async (messages, source) =>
        {
            calls++;
            Assert.Equal(existing, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, existing.Id, f.Token));
            if (calls == 1)
            {
                Assert.DoesNotContain(source.GetProperty("existingPages").EnumerateArray(), page => page.GetProperty("id").GetGuid() == existing.Id);
                return Decision(source, [New(existing.Path, "An invented replacement title", "An incomplete excerpt is not authority.")]);
            }
            if (calls == 2)
            {
                using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
                Assert.Contains("wiki_page_context", feedback.RootElement.GetProperty("error").GetString());
                Assert.Contains(existing.Id.ToString("D"), feedback.RootElement.GetProperty("error").GetString());
                return new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>(),
                    outcomes = Array.Empty<object>(),
                    loadPageIds = new[] { existing.Id.ToString("D") }
                };
            }
            Assert.Equal(3, calls);
            Assert.Equal(4, messages.GetArrayLength());
            Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
            using var rejected = JsonDocument.Parse(messages[2].GetProperty("content").GetString()!);
            Assert.Equal("An incomplete excerpt is not authority.", rejected.RootElement.GetProperty("operations")[0].GetProperty("markdown").GetString());
            using var retainedFeedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
            Assert.False(retainedFeedback.RootElement.GetProperty("applied").GetBoolean());
            Assert.Contains("wiki_page_context", retainedFeedback.RootElement.GetProperty("error").GetString());
            Assert.Equal(0, source.GetProperty("remainingRepairs").GetInt32());
            Assert.Equal(0, source.GetProperty("remainingContextRequests").GetInt32());
            Assert.Contains(source.GetProperty("existingPages").EnumerateArray(), page => page.GetProperty("id").GetGuid() == existing.Id);
            return Decision(source, [New(existing.Path, existing.Title,
                "The durable preference is now recorded.")], append: true);
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(3, calls);
        Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Delayed);
        Assert.Contains(existing.Markdown, (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, existing.Id, f.Token))!.Markdown);
    }

    [PostgreSqlFact]
    public async Task NewTopicCollisionChecksUseTheFinalTitlesOfOtherWrittenPages()
    {
        await using var f = await Fixture.Create();
        var existing = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/legacy", "Database", "Legacy compatible facts.", f.Token);
        var batch = await f.Claim(MemoryEditAction.Remember, "Keep legacy and current database facts separate.");
        var rewrite = new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, existing.Path,
            "Legacy platform", existing.Markdown, existing.Id, existing.UpdatedAt);
        var added = New("systems/current", "Database", "The current database has different facts.");
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [rewrite, added],
            [new(existing.Path, existing.Id, existing.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "Assigned distinct canonical topics without losing original facts.", [added.Path])]));
        Assert.Equal(existing.Id, (await f.Wiki.GetAsync(f.Owner, f.Agent, existing.Path, f.Token))!.Id);
        Assert.Equal("Legacy platform", (await f.Wiki.GetAsync(f.Owner, f.Agent, existing.Path, f.Token))!.Title);
    }

    [PostgreSqlFact]
    public async Task NewPageCannotCollideWithAnotherPagesProposedTitle()
    {
        await using var f = await Fixture.Create();
        var existing = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/existing", "Other topic", "Preserved information.", f.Token);
        var batch = await f.Claim(MemoryEditAction.Remember, "A new database detail.");
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Upsert, existing.Path, "Database", existing.Markdown, existing.Id, existing.UpdatedAt),
                New("systems/new", "Database", "Would become a duplicate topic.")],
            [new(existing.Path, existing.Id, existing.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "Proposed changes.", ["systems/new"])]));
        Assert.Contains("wiki_topic_collision", error.Message);
        Assert.Equal(existing, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, existing.Id, f.Token));
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/new", f.Token));
    }

    [PostgreSqlFact]
    public async Task RemovingOneMigratedDuplicateDoesNotHideAnotherRetainedCollision()
    {
        await using var f = await Fixture.Create();
        var old = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/a", "Database", "Migrated duplicate.", f.Token);
        var retained = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/b", "Database", "Distinct retained knowledge.", f.Token);
        var batch = await f.Claim(MemoryEditAction.Remember, "Keep a single canonical database topic.");
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Delete, old.Path, null, null, old.Id, old.UpdatedAt),
                New("systems/c", "Database", "Another duplicate must not pass.")],
            [new(old.Path, old.Id, old.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "Proposed changes.", ["systems/c"])]));
        Assert.Contains(retained.Id.ToString("D"), error.Message);
        Assert.NotNull(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, old.Id, f.Token));
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/c", f.Token));
    }

    [PostgreSqlFact]
    public async Task LinkScanEnforcesTheByteBudgetBeforeReturningBodiesAndKeepsOverflowExplicit()
    {
        await using var f = await Fixture.Create();
        await f.Sql("""
            INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown)
            SELECT gen_random_uuid(),@owner,@agent,'large/'||lpad(n::text,3,'0'),'Large '||n,
                CASE WHEN n=2 THEN '[target](wiki:topic)' ELSE repeat('x',1048576) END
            FROM generate_series(0,3) n;
            """);
        var target = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "topic", "Topic", "Retain this identity.", f.Token);
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync(f.Token);
        await using (var command = MemoryWikiEditorial.LinkScanCommand(connection, null, f.Owner, f.Agent, [target.Path]))
        await using (var reader = await command.ExecuteReaderAsync(f.Token))
        {
            var returnedBytes = 0; var rows = 0; var sentinels = 0;
            while (await reader.ReadAsync(f.Token))
            {
                rows++;
                if (reader.IsDBNull(3)) sentinels++;
                else returnedBytes += Encoding.UTF8.GetByteCount(reader.GetString(3));
            }
            Assert.Equal(MemoryWikiEditorial.MaxLinkScanBytes, returnedBytes);
            Assert.Equal(3, rows);
            Assert.Equal(1, sentinels);
        }
        var links = (await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, target.Id, f.Token))!;
        Assert.True(links.Incomplete);
        Assert.Empty(links.Backlinks); // the unread overflow is not asserted absent
        // Deletion reads the next batch too, and finds the link behind the overflow.
        var batch = await f.Claim(MemoryEditAction.Revise, "A normal consolidation cannot assume no links.");
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Delete, target.Path, null, null, target.Id, target.UpdatedAt)],
            [new(target.Path, target.Id, target.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "Would remove a referenced identity.", [])]));
        Assert.Contains("wiki_inbound_link (topic): Retained page large/002 links here", error.Message);
        Assert.NotNull(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, target.Id, f.Token));
    }

    [PostgreSqlFact]
    public async Task DeletionReadsEveryBatchOfALargeWiki()
    {
        await using var f = await Fixture.Create();
        // 600 retained pages: more than two full batches of 256.
        await f.Sql("""
            INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown)
            SELECT gen_random_uuid(),@owner,@agent,'p/'||lpad(n::text,3,'0'),'Page '||n,'Known information '||n||'.'
            FROM generate_series(0,599) n;
            """);
        var unlinked = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "topic/unlinked", "Unlinked", "Nothing links here.", f.Token);
        var linked = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "topic/linked", "Linked", "Retain this identity.", f.Token);
        await f.Sql("UPDATE agent_memory_wiki_pages SET markdown='See [it](wiki:topic/linked).' WHERE owner_user_id=@owner AND agent_id=@agent AND path='p/577';");

        var batch = await f.Claim(MemoryEditAction.Revise, "Remove the page that nothing references.");
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Delete, unlinked.Path, null, null, unlinked.Id, unlinked.UpdatedAt)],
            [new(unlinked.Path, unlinked.Id, unlinked.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "No retained page links here.", [])]));
        Assert.Null(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, unlinked.Id, f.Token));

        batch = await f.Claim(MemoryEditAction.Revise, "Remove the page that a late page references.");
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Delete, linked.Path, null, null, linked.Id, linked.UpdatedAt)],
            [new(linked.Path, linked.Id, linked.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "Would remove a referenced identity.", [])]));
        Assert.Contains("wiki_inbound_link (topic/linked): Retained page p/577 links here", error.Message);
        Assert.DoesNotContain("wiki_link_scan_bound", error.Message);
        Assert.NotNull(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, linked.Id, f.Token));
    }

    [PostgreSqlFact]
    public async Task LinkScanEnforcesItsRowLimitAndPreservesOwnerAndAgentIsolation()
    {
        await using var f = await Fixture.Create();
        await f.Sql("""
            INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown)
            SELECT gen_random_uuid(),@owner,@agent,'p/'||lpad(n::text,3,'0'),'Page '||n,'Known information.'
            FROM generate_series(0,256) n;
            """);
        await f.Wiki.UpsertAsync(f.Owner, f.OtherAgent, "foreign", "Private", "Must not appear.", f.Token);
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync(f.Token);
        await using (var command = MemoryWikiEditorial.LinkScanCommand(connection, null, f.Owner, f.Agent, []))
        await using (var reader = await command.ExecuteReaderAsync(f.Token))
        {
            var rows = 0; var bodies = 0;
            while (await reader.ReadAsync(f.Token))
            {
                rows++;
                Assert.StartsWith("p/", reader.GetString(1));
                if (!reader.IsDBNull(3)) bodies++;
                else Assert.Equal(257, rows);
            }
            Assert.Equal(257, rows);
            Assert.Equal(256, bodies);
        }
        await using var other = MemoryWikiEditorial.LinkScanCommand(connection, null, Guid.NewGuid(), f.Agent, []);
        await using var none = await other.ExecuteReaderAsync(f.Token);
        Assert.False(await none.ReadAsync(f.Token));
    }

    [PostgreSqlFact]
    public async Task RealSourcePageChangesStillDeferRatherThanRepairAgainstObsoleteKnowledge()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/current", "Current state",
            "Old location; this must not override a correction.", f.Token);
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember,
            "The system has a new verified setting.", f.Token);
        var calls = 0;
        var worker = f.Worker(async (_, source) =>
        {
            calls++;
            Assert.Contains(source.GetProperty("existingPages").EnumerateArray(), page => page.GetProperty("id").GetGuid() == original.Id);
            await f.Wiki.UpsertAsync(f.Owner, f.Agent, original.Path, original.Title,
                "Human correction: the location is now different.", f.Token);
            return Decision(source, [New(original.Path, original.Title,
                "This stale proposal must remain unapplied.")], append: true);
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(1, calls);
        Assert.Equal("Human correction: the location is now different.",
            (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token))!.Markdown);
        var queue = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, queue.Completed);
        Assert.Equal(1, queue.Delayed);
        Assert.Equal("edit_conflict", await f.Value("SELECT last_error FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent"));
    }

    [PostgreSqlFact]
    public async Task RecreatedPageAtTheSamePathAndTimestampCannotReceiveAnAppendFromTheOldIdentity()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/current", "Current",
            "The observed original restriction.", f.Token);
        await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember,
            "Remember a supported addition to the current system.", f.Token);
        Guid replacementId = default;
        var calls = 0;
        var worker = f.Worker(async (_, source) =>
        {
            calls++;
            Assert.Equal(original.Id, Assert.Single(source.GetProperty("existingPages").EnumerateArray()).GetProperty("id").GetGuid());
            await f.Sql("DELETE FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent AND id=@id", ("id", original.Id));
            var replacement = await f.Wiki.UpsertAsync(f.Owner, f.Agent, original.Path, original.Title,
                "An independently recreated page must remain unchanged.", f.Token);
            replacementId = replacement.Id;
            Assert.NotEqual(original.Id, replacementId);
            // Equal timestamps make identity, independently of version time,
            // the proof that this is a different authoritative page.
            await f.Sql("UPDATE agent_memory_wiki_pages SET created_at=@created,updated_at=@updated WHERE owner_user_id=@owner AND agent_id=@agent AND id=@id",
                ("created", original.CreatedAt), ("updated", original.UpdatedAt), ("id", replacementId));
            return Decision(source, [New(original.Path, original.Title, "A stale append must not be published.")], append: true);
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(1, calls);
        var current = (await f.Wiki.GetAsync(f.Owner, f.Agent, original.Path, f.Token))!;
        Assert.Equal(replacementId, current.Id);
        Assert.Equal(original.UpdatedAt, current.UpdatedAt);
        Assert.Equal("An independently recreated page must remain unchanged.", current.Markdown);
        Assert.Null(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
        var queue = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, queue.Completed);
        Assert.Equal(1, queue.Delayed);
        Assert.Equal("edit_conflict", await f.Value("SELECT last_error FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent"));
    }

    [PostgreSqlFact]
    public async Task SuppressionOfAnUnknownIdCanBeRepairedBeforeAnyPageOrReceiptCommits()
    {
        await using var f = await Fixture.Create();
        var old = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The reporting database is SQLite.", f.Token);
        Assert.True(await f.Queue.FailBatchAsync(await f.Queue.ClaimBatchAsync(5, f.Token), "fixture only", f.Token));
        var request = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Revise, "The reporting database is PostgreSQL, not SQLite.", f.Token);
        var calls = 0;
        var worker = f.Worker(async (messages, source) =>
        {
            calls++;
            Assert.Contains(source.GetProperty("existingMemories").EnumerateArray(), memory => memory.GetProperty("id").GetGuid() == old.Id);
            Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token));
            Assert.Equal("processing", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
            Assert.Equal(0L, await f.Value("SELECT count(*) FROM agent_memory_recall_suppressions WHERE owner_user_id=@owner AND agent_id=@agent"));
            if (calls == 2)
            {
                Assert.Equal(4, messages.GetArrayLength());
                using var failure = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
                Assert.False(failure.RootElement.GetProperty("applied").GetBoolean());
                Assert.Contains("wiki_suppression_identity", failure.RootElement.GetProperty("error").GetString());
                Assert.Contains(old.Id.ToString("D"), failure.RootElement.GetProperty("error").GetString());
                Assert.Equal(0, source.GetProperty("remainingRepairs").GetInt32());
            }
            var result = JsonSerializer.SerializeToElement(Decision(source, [New("systems/database", "Database", "PostgreSQL is selected; deployment remains pending.")]));
            return new
            {
                operations = result.GetProperty("operations"),
                outcomes = result.GetProperty("outcomes"),
                loadPageIds = Array.Empty<string>(),
                suppressMemoryIds = new[] { (calls == 1 ? Guid.NewGuid() : old.Id).ToString("D") }
            };
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        Assert.Equal("curated", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Equal(0, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Equal(1L, await f.Value("SELECT count(*) FROM agent_memory_recall_suppressions WHERE owner_user_id=@owner AND agent_id=@agent AND memory_id=@id", ("id", old.Id)));
        Assert.Contains("deployment remains pending", (await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token))!.Markdown);
    }

    [PostgreSqlFact]
    public async Task RememberOnlySuppressionIsCorrectedWithoutGrantingWithdrawalAuthority()
    {
        await using var f = await Fixture.Create();
        var request = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The office uses a weekly maintenance window.", f.Token);
        var calls = 0;
        var worker = f.Worker((messages, source) =>
        {
            calls++;
            if (calls == 2)
            {
                using var failure = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
                Assert.Contains("wiki_suppression_action", failure.RootElement.GetProperty("error").GetString());
            }
            var result = JsonSerializer.SerializeToElement(Decision(source, [New("systems/maintenance", "Maintenance", "The office has a weekly maintenance window.")]));
            return Task.FromResult<object>(new
            {
                operations = result.GetProperty("operations"),
                outcomes = result.GetProperty("outcomes"),
                loadPageIds = Array.Empty<string>(),
                suppressMemoryIds = calls == 1 ? new[] { request.Id.ToString("D") } : Array.Empty<string>()
            });
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        Assert.Equal("curated", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Equal(0L, await f.Value("SELECT count(*) FROM agent_memory_recall_suppressions WHERE owner_user_id=@owner AND agent_id=@agent"));
    }

    [PostgreSqlFact]
    public async Task ExhaustedSuppressionRepairRemainsUnappliedAndUsesTheExistingRetryGate()
    {
        await using var f = await Fixture.Create();
        var request = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "Keep a verified database constraint.", f.Token);
        var calls = 0;
        var worker = f.Worker((messages, source) =>
        {
            calls++;
            var result = JsonSerializer.SerializeToElement(Decision(source, [New("systems/database", "Database", "A proposed new constraint.")]));
            return Task.FromResult<object>(new
            {
                operations = result.GetProperty("operations"),
                outcomes = result.GetProperty("outcomes"),
                loadPageIds = Array.Empty<string>(),
                suppressMemoryIds = new[] { request.Id.ToString("D") }
            });
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, calls);
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token));
        Assert.Equal("pending", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Equal(1, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Contains("wiki_suppression_action", Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request.Id))));
        Assert.IsType<DBNull>(await f.Value("SELECT curation_outcome FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Empty(await f.Queue.ClaimBatchAsync(5, f.Token));
    }

    [PostgreSqlFact]
    public async Task ARealSuppliedMemoryChangeStillRejectsTheEntireOtherwiseValidProposal()
    {
        await using var f = await Fixture.Create();
        var old = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Remember, "The reporting database is SQLite.", f.Token);
        Assert.True(await f.Queue.FailBatchAsync(await f.Queue.ClaimBatchAsync(5, f.Token), "fixture only", f.Token));
        var request = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Revise, "The reporting database is PostgreSQL, not SQLite.", f.Token);
        var calls = 0;
        var worker = f.Worker(async (_, source) =>
        {
            calls++;
            Assert.Contains(source.GetProperty("existingMemories").EnumerateArray(), memory => memory.GetProperty("id").GetGuid() == old.Id);
            await f.Sql("UPDATE memory_write_candidates SET content='The source was corrected independently.' WHERE id=@id", ("id", old.Id));
            var result = JsonSerializer.SerializeToElement(Decision(source, [New("systems/database", "Database", "This stale rewrite must not commit.")]));
            return new
            {
                operations = result.GetProperty("operations"),
                outcomes = result.GetProperty("outcomes"),
                loadPageIds = Array.Empty<string>(),
                suppressMemoryIds = new[] { old.Id.ToString("D") }
            };
        });
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(1, calls);
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/database", f.Token));
        Assert.Equal("edit_conflict", await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
        Assert.Equal(0L, await f.Value("SELECT count(*) FROM agent_memory_recall_suppressions WHERE owner_user_id=@owner AND agent_id=@agent"));
        Assert.Equal("pending", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request.Id)));
    }

    [PostgreSqlFact]
    public async Task AutolinkTargetsAreResolvedAgainstTheSameFinalScopedWikiAsLabeledLinks()
    {
        await using var f = await Fixture.Create();
        var batch = await f.Claim(MemoryEditAction.Remember, "The reporting service uses PostgreSQL.");
        var report = New("systems/reporting", "Reporting", "# Reporting\n\nThe database is <wiki:systems/database>.");
        var database = New("systems/database", "Database", "# Database\n\nPostgreSQL is selected. Production verification remains pending.");
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [report, database], [], [], [], f.Token,
            [new(batch[0].Id, "applied", "Recorded related current knowledge with its limitation.", [report.Path, database.Path])]));
        var stored = (await f.Wiki.GetAsync(f.Owner, f.Agent, report.Path, f.Token))!;
        var target = (await f.Wiki.GetAsync(f.Owner, f.Agent, database.Path, f.Token))!;
        Assert.Equal(stored.Id.ToString("D"), Assert.Single((await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, target.Id, f.Token))!.Backlinks).Id);
        Assert.Empty((await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, stored.Id, f.Token))!.MissingTargets);
        await f.Wiki.UpsertAsync(f.Owner, f.OtherAgent, "private/database", "Private", "A foreign fact.", f.Token);
        batch = await f.Claim(MemoryEditAction.Remember, "Additional scoped database information.");
        var rejected = New("systems/additional", "Additional", "<wiki:private/database> <wiki:systems/absent>");
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [rejected], [], [], [], f.Token, [new(batch[0].Id, "applied", "Must be rejected.", [rejected.Path])]));
        Assert.Contains("wiki_link_missing", error.Message);
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, rejected.Path, f.Token));
        Assert.Equal("processing", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", batch[0].Id)));
    }

    [PostgreSqlFact]
    public async Task AutolinkBacklinksBlockOrdinaryDeletionButNotExplicitForgetting()
    {
        await using var f = await Fixture.Create();
        var target = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/value", "Value", "A personal fact to forget.", f.Token);
        var inbound = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/reference", "Reference", "Related: <wiki:facts/value>.", f.Token);
        var batch = await f.Claim(MemoryEditAction.Revise, "Reorganize this topic without breaking references.");
        var deletion = new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Delete, target.Path, null, null, target.Id, target.UpdatedAt);
        var context = new[] { new MemoryEditQueue.ContextPage(target.Path, target.Id, target.UpdatedAt) };
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [deletion], context, [], [], f.Token, [new(batch[0].Id, "applied", "Proposed ordinary deletion.", [])]));
        Assert.Contains("wiki_inbound_link", error.Message);
        Assert.Equal(target, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, target.Id, f.Token));
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [], context, [], [], f.Token,
            [new(batch[0].Id, "not_retained", "No safe identity deletion is justified.", [])]));
        batch = await f.Claim(MemoryEditAction.Forget, "Forget the personal fact completely.");
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [deletion], context, [], [], f.Token,
            [new(batch[0].Id, "applied", "Explicit forgetting takes precedence over navigation.", [])]));
        Assert.Null(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, target.Id, f.Token));
        Assert.Contains(target.Path, (await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, inbound.Id, f.Token))!.MissingTargets);
    }

    [PostgreSqlFact]
    public async Task AutolinkOverflowCannotSupplyAFalseCompleteInboundProof()
    {
        await using var f = await Fixture.Create();
        var target = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/value", "Value", "Preserved target.", f.Token);
        var index = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/index", "Index",
            string.Join('\n', Enumerable.Range(0, 65).Select(index => $"<wiki:topics/{index}>")) + "\n<wiki:facts/value>", f.Token);
        // The 66th link of an older page beyond the editorial cap is still a link.
        var inspection = (await f.Wiki.InspectLinksAsync(f.Owner, f.Agent, target.Id, f.Token))!;
        Assert.False(inspection.Incomplete);
        Assert.Equal(index.Path, Assert.Single(inspection.Backlinks).Path);
        var batch = await f.Claim(MemoryEditAction.Revise, "Reorganize the topic safely.");
        var error = await Assert.ThrowsAsync<WikiEditorialException>(() => f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Delete, target.Path, null, null, target.Id, target.UpdatedAt)],
            [new(target.Path, target.Id, target.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "Cannot assume a missing backlink is absent.", [])]));
        Assert.Contains("wiki_inbound_link (facts/value): Retained page facts/index links here", error.Message);
        Assert.Equal(target, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, target.Id, f.Token));
    }

    [PostgreSqlFact]
    public async Task AMissingLinkAnOlderPageAlreadyHadBeyondTheLinkLimitDoesNotBlockItsCorrection()
    {
        await using var f = await Fixture.Create();
        var index = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/index", "Index",
            string.Join('\n', Enumerable.Range(0, 65).Select(topic => $"<wiki:topics/{topic}>")), f.Token);
        var batch = await f.Claim(MemoryEditAction.Revise, "Only the last topic of the index is still planned.");
        const string corrected = "Planned: <wiki:topics/64>.";
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Upsert, index.Path, index.Title, corrected, index.Id, index.UpdatedAt)],
            [new(index.Path, index.Id, index.UpdatedAt)], [], [], f.Token,
            [new(batch[0].Id, "applied", "Reduced the index to the planned topic.", [index.Path])]));
        Assert.Equal(corrected, (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, index.Id, f.Token))!.Markdown);
    }

    private static MemoryEditQueue.CuratorPageOperation New(string path, string title, string body) =>
        new(CuratorPageAction.Upsert, path, title, body, null, null);
    private static object Decision(JsonElement source, IReadOnlyList<MemoryEditQueue.CuratorPageOperation> operations, bool append = false) => new
    {
        operations = operations.Select(op => append
            ? (object)new { action = "append", path = op.Path, markdown = op.Markdown }
            : op.Action == CuratorPageAction.Upsert
            ? (object)new
            {
                action = source.GetProperty("editRequests").EnumerateArray().All(request => request.GetProperty("action").GetString() is "remember" or "nominate")
                    && !source.GetProperty("existingPages").EnumerateArray().Any(page => page.GetProperty("path").GetString() == op.Path)
                    ? "create" : "upsert",
                path = op.Path,
                title = op.Title,
                markdown = op.Markdown
            }
            : new { action = "delete", path = op.Path }).ToArray(),
        suppressMemoryIds = Array.Empty<string>(),
        loadPageIds = Array.Empty<string>(),
        outcomes = source.GetProperty("editRequests").EnumerateArray().Select((request, index) => new
        {
            requestId = request.GetProperty("id").GetString(),
            status = "applied",
            reason = "Supported knowledge was applied without weakening qualifications.",
            pagePaths = operations.Where(op => op.Action == CuratorPageAction.Upsert).Select(op => op.Path).Take(5).ToArray()
        }).ToArray()
    };

    private sealed class Fixture : IAsyncDisposable
    {
        internal required Guid Owner { get; init; }
        internal required IConfiguration Configuration { get; init; }
        internal Guid Agent { get; } = Guid.NewGuid();
        internal Guid OtherAgent { get; } = Guid.NewGuid();
        internal string ConnectionString => Configuration.GetConnectionString("Postgres")!;
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal MemoryWikiWakeSignal Wake { get; } = new();
        internal MemoryEditQueue Queue => new(Configuration, Wake);
        internal MemoryWikiStore Wiki => new(ConnectionString);
        internal static async Task<Fixture> Create(string? ownConnectionString = null)
        {
            var config = PostgresTestSupport.Configuration(ownConnectionString ?? PostgreSqlFactAttribute.ConnectionString!, $"wiki-enhancement-{Guid.NewGuid():N}", "Wiki enhancement");
            var owner = await TestDatabase.InitializeAsync(config);
            var fixture = new Fixture { Owner = owner.Id, Configuration = config };
            try
            {
                await fixture.Sql("INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'A',''),(@other,@owner,'B','');");
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }
        internal async Task<IReadOnlyList<MemoryEditQueue.MemoryEditRequest>> Claim(MemoryEditAction action, string text)
        { await Queue.EnqueueAsync(Owner, Agent, action, text, Token); return await Queue.ClaimBatchAsync(5, Token); }
        internal MemoryCuratorWorker Worker(Func<JsonElement, JsonElement, Task<object>> response, int maxAdmitted = 5) =>
            MemoryWikiStorePostgreSqlTests.CreateWorker(Queue, Wiki, Owner, new Handler(response), maxAdmitted);
        internal async Task Sql(string sql, params (string Key, object Value)[] values)
        { await using var connection = new NpgsqlConnection(ConnectionString); await connection.OpenAsync(Token); await using var command = Command(sql, connection, values); await command.ExecuteNonQueryAsync(Token); }
        internal async Task<object?> Value(string sql, params (string Key, object Value)[] values)
        { await using var connection = new NpgsqlConnection(ConnectionString); await connection.OpenAsync(Token); await using var command = Command(sql, connection, values); return await command.ExecuteScalarAsync(Token); }
        private NpgsqlCommand Command(string sql, NpgsqlConnection connection, (string Key, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection); command.Parameters.AddWithValue("owner", Owner);
            command.Parameters.AddWithValue("agent", Agent); command.Parameters.AddWithValue("other", OtherAgent);
            foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
            return command;
        }
        public async ValueTask DisposeAsync() { Wake.Dispose(); await PostgresTestSupport.DeleteUsers(ConnectionString, Owner); }
    }
    private sealed class Handler(Func<JsonElement, JsonElement, Task<object>> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var messages = body.RootElement.GetProperty("messages");
            Assert.False(body.RootElement.TryGetProperty("tools", out _));
            using var source = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
            var additionsOnly = source.RootElement.GetProperty("editRequests").EnumerateArray().All(edit => edit.GetProperty("action").GetString() is "remember" or "nominate");
            Assert.Equal(additionsOnly ? "additions_only" : "revision", source.RootElement.GetProperty("editMode").GetString());
            Assert.Equal((additionsOnly ? MemoryCompletionSchemas.AdditiveCurator : MemoryCompletionSchemas.Curator).Name,
                body.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("name").GetString());
            MemoryCuratorWorkerTests.AssertScopedOutcomeIdentities(body.RootElement, source.RootElement);
            var content = JsonSerializer.Serialize(await response(messages, source.RootElement));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                { choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content } } } }))
                { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
            };
        }
    }
}
