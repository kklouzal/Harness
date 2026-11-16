using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Two-pass curation of Dream nominations (stage1-r34-design.md 7): the additive pass, needs_change, the change review with
// its gates, the extended semantic review, tombstones, claim order and the live authority recheck, through the real worker
// against a fake TensorFold.
public sealed partial class MemoryWikiEnhancementPostgreSqlTests
{
    private static async Task<Guid> NominateAsync(Fixture f, string content, Guid[] evidence, bool change = false, string[]? conflicts = null)
    {
        var id = Guid.NewGuid();
        await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,origin,effective_at,
                    evidence_message_ids,evidence_provenance,authority,curation_stage,conflict_paths)
                SELECT @id,@owner,@agent,'nominate',@content,sha256(convert_to(@content,'UTF8')),'dream',
                    COALESCE((SELECT max(created_at) FROM messages WHERE id=ANY(@evidence)), clock_timestamp()),
                    @evidence,provenance.value,harness_memory_evidence_authority(provenance.value),@stage,@conflicts
                FROM (SELECT harness_memory_evidence_provenance(@owner,@evidence) AS value) provenance;
            """, ("id", id), ("content", content), ("evidence", evidence), ("stage", change ? "change" : "additive"),
            ("conflicts", (object?)conflicts ?? DBNull.Value));
        return id;
    }

    private static object ChangeDecision(JsonElement source, object[] operations, string status, string[] paths, string[]? suppress = null) => new
    {
        operations,
        suppressMemoryIds = suppress ?? [],
        loadPageIds = Array.Empty<string>(),
        outcomes = new[] { new { requestId = source.GetProperty("editRequests")[0].GetProperty("id").GetString(), status, reason = "The direct evidence corrects the statement.", pagePaths = paths } }
    };

    private static string Mode(JsonElement source) => source.GetProperty("editMode").GetString()!;

    [PostgreSqlFact]
    public async Task ADirectCorrectionWaitsForItsChangeReviewThenReplacesExactlyTheObsoleteStatement()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "projects/harness", "Harness",
            "# Harness\n\nThe repository lives on GitHub.\n\nReleases need owner approval.", f.Token);
        var said = await n.MessageAsync(n.WebConversation, "user", "We moved the repository to Forgejo today.", false, f.Token);
        var request = await NominateAsync(f, "The Harness repository moved from GitHub to Forgejo.", [said]);
        var calls = new List<string>();
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (review)
            {
                calls.Add("review");
                Assert.Equal(MemoryCuratorSemanticReview.ChangePrompt, messages[0].GetProperty("content").GetString());
                var change = Assert.Single(source.GetProperty("proposedChanges").EnumerateArray()).GetProperty("operation");
                Assert.Equal("replace", change.GetProperty("action").GetString());
                Assert.Equal("The repository lives on GitHub.", change.GetProperty("removed").GetString());
                Assert.Equal("b2", change.GetProperty("block").GetString());
                Assert.StartsWith("unknown · ", change.GetProperty("establishedBy").GetString(), StringComparison.Ordinal);
                Assert.Contains("Releases need owner approval.", change.GetProperty("context").GetString(), StringComparison.Ordinal);
                return Task.FromResult(SemanticApproval());
            }
            calls.Add(Mode(source));
            var edit = Assert.Single(source.GetProperty("editRequests").EnumerateArray());
            Assert.Equal("nominate", edit.GetProperty("action").GetString());
            Assert.Equal("direct", edit.GetProperty("authority").GetString());
            Assert.Equal("user", Assert.Single(edit.GetProperty("evidence").EnumerateArray()).GetProperty("source").GetString());
            // Provenance replaces message ids (design 6).
            Assert.False(edit.TryGetProperty("evidenceMessageIds", out _));
            if (Mode(source) == "additions_only")
            {
                Assert.Equal(MemoryCuratorWorker.SystemPrompt, messages[0].GetProperty("content").GetString());
                return Task.FromResult<object>(new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>(),
                    loadPageIds = Array.Empty<string>(),
                    outcomes = new[] { new { requestId = request.ToString("D"), status = "needs_change", reason = "It corrects the repository location.", pagePaths = new[] { page.Path } } }
                });
            }
            Assert.Equal("change_review", Mode(source));
            Assert.Equal(MemoryCuratorChangeReview.Prompt, messages[0].GetProperty("content").GetString());
            Assert.Equal([page.Path], source.GetProperty("conflictPages").EnumerateArray().Select(path => path.GetString()));
            Assert.Equal("We moved the repository to Forgejo today.", Assert.Single(edit.GetProperty("excerpts").EnumerateArray()).GetProperty("text").GetString());
            var sources = Assert.Single(source.GetProperty("pageSources").EnumerateArray());
            Assert.Equal(page.Path, sources.GetProperty("path").GetString());
            // Every supplied page is numbered blocks with their provenance (round 38); this page predates any recorded source.
            var blocks = source.GetProperty("existingPages")[0].GetProperty("blocks").EnumerateArray().Select(block => block.GetString()!).ToArray();
            Assert.Equal(3, blocks.Length);
            Assert.StartsWith("[b2 · unknown · ", blocks[1], StringComparison.Ordinal);
            Assert.EndsWith("] The repository lives on GitHub.", blocks[1], StringComparison.Ordinal);
            return Task.FromResult(ChangeDecision(source,
                [new { action = "replace", block = "b2", with = "The repository lives on Forgejo (until 2026-11-15: GitHub)." }],
                "updated", [page.Path]));
        });
        var worker = SemanticWorker(f, handler);

        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(["additions_only"], calls);
        Assert.Equal(page, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token));
        var waiting = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, waiting.Completed);
        Assert.Equal(1, waiting.ChangeReviewWaiting);
        Assert.Equal("pending/change/projects/harness/0", await f.Value(
            "SELECT status || '/' || curation_stage || '/' || array_to_string(conflict_paths, ',') || '/' || attempts FROM memory_write_candidates WHERE id=@id", ("id", request)));

        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(["additions_only", "change_review", "review"], calls);
        Assert.Equal("# Harness\n\nThe repository lives on Forgejo (until 2026-11-15: GitHub).\n\nReleases need owner approval.",
            (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!.Markdown);
        var done = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal((1, 1, 0L), (done.Completed, done.Updated, done.ChangeReviewWaiting));
        Assert.Equal("updated/direct", await f.Value("SELECT (curation_outcome->>'status') || '/' || authority FROM memory_write_candidates WHERE id=@id", ("id", request)));
        var listed = Assert.Single((await f.Queue.ListWikiChangesAsync(f.Owner, f.Agent, f.Token))!);
        Assert.Equal(("updated", "direct"), (listed.Outcome, listed.Authority));
        Assert.Equal([page.Path], listed.PagePaths);

        // Block provenance (round 38): the replaced block is this request's, direct, the owner's; the others keep their
        // resolved source (unknown: the page was written without a recorded source).
        var blocks = (await f.Wiki.ProvenanceAsync(f.Owner, f.Agent, [page.Id], f.Token))[page.Id].Blocks;
        Assert.Equal([MemoryWikiProvenance.Unknown, MemoryWikiProvenance.Direct, MemoryWikiProvenance.Unknown], blocks.Select(block => block.Origin));
        Assert.Equal((request, MemoryWikiProvenance.OwnerSubject), (blocks[1].Request!.Value, blocks[1].Subject));
        Assert.NotNull(await f.Value("SELECT block_provenance FROM agent_memory_wiki_pages WHERE id=@id", ("id", page.Id)));
        // A restore is the owner's act: the restored block is the owner's now, the blocks the page kept keep theirs.
        var history = (await f.Wiki.ListHistoryAsync(f.Owner, f.Agent, page.Id, null, 10, f.Token))!.Entries.First(entry => entry.Cause == "change_review");
        var current = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!;
        Assert.Equal(MemoryWikiStore.RestoreOutcome.Restored, (await f.Wiki.RestoreHistoryAsync(f.Owner, f.Agent, history.Id, current.Revision, false, f.Token)).Outcome);
        Assert.Equal([MemoryWikiProvenance.Unknown, MemoryWikiProvenance.Restore, MemoryWikiProvenance.Unknown],
            (await f.Wiki.ProvenanceAsync(f.Owner, f.Agent, [page.Id], f.Token))[page.Id].Blocks.Select(block => block.Origin));
    }

    [PostgreSqlFact]
    public async Task TheTwoStepChangeReviewLocatesThenEditsOnlyTheLocatedBlocks()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "projects/harness", "Harness",
            "# Harness\n\n- Repository: GitHub.\n- Releases need owner approval.\n- CI runs nightly.\n\nOwned by Kyle.", f.Token);
        var said = await n.MessageAsync(n.WebConversation, "user", "We moved the repository to Forgejo today.", false, f.Token);
        var request = await NominateAsync(f, "The Harness repository moved from GitHub to Forgejo.", [said], change: true, conflicts: [page.Path]);
        var calls = new List<string>();
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (review) { calls.Add("review"); return Task.FromResult(SemanticApproval()); }
            var instruction = messages[0].GetProperty("content").GetString();
            if (instruction == MemoryCuratorChangeReview.LocatePrompt)
            {
                calls.Add("locate");
                Assert.Equal("change_review", Mode(source));
                return Task.FromResult<object>(new
                {
                    blocks = new[] { "b2" },
                    newText = true,
                    deletePages = Array.Empty<string>(),
                    suppressMemoryIds = Array.Empty<string>(),
                    decision = "change",
                    reason = "The repository location changed.",
                    loadPageIds = Array.Empty<string>()
                });
            }
            calls.Add("edit");
            Assert.Equal(MemoryCuratorChangeReview.EditPrompt, instruction);
            Assert.Equal("change_edit", Mode(source));
            Assert.False(source.TryGetProperty("pageDirectory", out _));
            // Only the located block and its neighbours, the neighbours for reading only.
            Assert.Equal(["[context] # Harness", "[b2 · unknown · ", "[context] - Releases need owner approval."],
                source.GetProperty("existingPages")[0].GetProperty("blocks").EnumerateArray()
                    .Select(block => block.GetString()!.StartsWith("[b2", StringComparison.Ordinal) ? block.GetString()![..16] : block.GetString()));
            Assert.Equal(["b2"], source.GetProperty("located").GetProperty("blocks").EnumerateArray().Select(id => id.GetString()));
            return Task.FromResult(ChangeDecision(source, [new { action = "replace", block = "b2", with = "Repository: Forgejo (until 2026-11-15: GitHub)." }],
                "updated", [page.Path]));
        });
        Assert.Equal(1, await SemanticWorker(f, handler, changeProposer: ChangeProposer.TwoStep).ProcessAvailableAsync(f.Token));
        Assert.Equal(["locate", "edit", "review"], calls);
        Assert.Equal("# Harness\n\n- Repository: Forgejo (until 2026-11-15: GitHub).\n- Releases need owner approval.\n- CI runs nightly.\n\nOwned by Kyle.",
            (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!.Markdown);
        Assert.Equal("updated", await f.Value("SELECT curation_outcome->>'status' FROM memory_write_candidates WHERE id=@id", ("id", request)));
    }

    [PostgreSqlFact]
    public async Task AWithdrawalOfARecallOnlyFactReachesItsChangeReviewAndSuppressesTheRecord()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var address = await n.MessageAsync(n.WebConversation, "user", "My home address is 12 Elm Street.", false, f.Token, at: DateTime.UtcNow.AddDays(-10));
        var said = await n.MessageAsync(n.WebConversation, "user", "Please forget my home address.", false, f.Token);
        var request = await NominateAsync(f, "The owner asked to forget their home address.", [said]);
        var calls = new List<string>();
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (review) { calls.Add("review"); return Task.FromResult(SemanticApproval()); }
            calls.Add(Mode(source));
            // Round 38: nominations are reconciled against recall records too.
            var record = source.GetProperty("existingMemories").EnumerateArray().Single(memory => memory.GetProperty("content").GetString()!.Contains("Elm", StringComparison.Ordinal));
            Assert.Equal(address.ToString("D"), record.GetProperty("id").GetString());
            if (Mode(source) == "additions_only")
                return Task.FromResult<object>(new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>(),
                    loadPageIds = Array.Empty<string>(),
                    outcomes = new[] { new { requestId = request.ToString("D"), status = "needs_change", reason = "Only a recall record holds the address.", pagePaths = Array.Empty<string>() } }
                });
            Assert.Empty(source.GetProperty("conflictPages").EnumerateArray());
            return Task.FromResult(ChangeDecision(source, [], "updated", [], [address.ToString("D")]));
        });
        var worker = SemanticWorker(f, handler);
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal("pending/change/(none)/0", await f.Value(
            "SELECT status || '/' || curation_stage || '/' || COALESCE(array_to_string(conflict_paths, ','), '(none)') || '/' || attempts FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        // A suppression-only change has no page diff for the semantic review (round 34 deviation 8) and is removed.
        Assert.Equal(["additions_only", "change_review"], calls);
        Assert.Equal("removed", await f.Value("SELECT curation_outcome->>'status' FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(1L, await f.Value("SELECT count(*) FROM agent_memory_recall_suppressions WHERE memory_id=@id", ("id", address)));
        Assert.Equal(0L, await f.Value("SELECT count(*) FROM agent_memory_wiki_pages WHERE owner_user_id=@owner"));
    }

    [PostgreSqlFact]
    public async Task APageWithoutRecordedProvenanceResolvesFromItsCompleteSources()
    {
        await using var f = await Fixture.Create();
        await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,status,curation_outcome,created_at,updated_at)
                VALUES(gen_random_uuid(),@owner,@agent,'remember','Old receipt.',sha256(convert_to('Old receipt.','UTF8')),'curated',
                    '{"status":"applied","pagePaths":[]}',clock_timestamp()-interval '30 days',clock_timestamp()-interval '30 days');
            """);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/ci", "CI", "CI runs on runner-3 in the lab.\n\nBuilds take 4 minutes.", f.Token);
        // Pages written before the page history have none (production at the release).
        await f.Sql("DELETE FROM agent_memory_wiki_page_history WHERE page_id=@page", ("page", page.Id));
        async Task SourceAsync(string authority, int daysAgo) => await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,origin,effective_at,evidence_message_ids,
                    status,curation_outcome,authority,created_at,updated_at)
                VALUES(gen_random_uuid(),@owner,@agent,'remember','A CI report.',sha256(convert_to(gen_random_uuid()::text,'UTF8')),'dream',
                    clock_timestamp()-make_interval(days => @days),ARRAY[gen_random_uuid()],'curated','{"status":"applied","pagePaths":["systems/ci"]}',
                    @authority,clock_timestamp(),clock_timestamp());
            """, ("authority", authority), ("days", daysAgo));
        await SourceAsync(MemoryAuthority.Observed, 3);
        await SourceAsync(MemoryAuthority.Reported, 2);
        var resolved = (await f.Wiki.ProvenanceAsync(f.Owner, f.Agent, [page.Id], f.Token))[page.Id].Blocks;
        // Every known source is an assistant report: so is every block, at the newest source's time.
        Assert.All(resolved, block => Assert.Equal(MemoryAuthority.Reported, block.Origin));
        Assert.True(resolved[0].At < DateTime.UtcNow.AddDays(-1));
        // A block whose words a source states takes that source (round 38): here the oldest, observed, at its own time.
        await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,origin,effective_at,evidence_message_ids,
                    status,curation_outcome,authority,created_at,updated_at)
                VALUES(gen_random_uuid(),@owner,@agent,'remember','CI now runs on runner-3 in the lab.',sha256(convert_to('m','UTF8')),'dream',
                    clock_timestamp()-interval '5 days',ARRAY[gen_random_uuid()],'curated','{"status":"applied","pagePaths":["systems/ci"]}',
                    'observed',clock_timestamp(),clock_timestamp());
            """);
        var matched = (await f.Wiki.ProvenanceAsync(f.Owner, f.Agent, [page.Id], f.Token))[page.Id].Blocks;
        Assert.Equal((MemoryAuthority.Observed, MemoryAuthority.Reported), (matched[0].Origin, matched[1].Origin));
        Assert.True(matched[0].At < DateTime.UtcNow.AddDays(-4) && matched[1].At > DateTime.UtcNow.AddDays(-4));
        // A person among the sources makes them unknown (person-established), at the newest known time.
        await SourceAsync(MemoryAuthority.Direct, 1);
        Assert.Equal(MemoryWikiProvenance.Unknown, (await f.Wiki.ProvenanceAsync(f.Owner, f.Agent, [page.Id], f.Token))[page.Id].Blocks[1].Origin);
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APageDeleteNeedsEvidenceNewerThanEverySourceOfThePage(bool newer)
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        // An older receipt makes the page's sources known (the page postdates outcome receipts).
        await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,status,curation_outcome,created_at,updated_at)
                VALUES(gen_random_uuid(),@owner,@agent,'remember','Old receipt.',sha256(convert_to('Old receipt.','UTF8')),'curated',
                    '{"status":"applied","pagePaths":[]}',clock_timestamp()-interval '30 days',clock_timestamp()-interval '30 days');
            """);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "people/owner-address", "Owner address", "The owner lives at 12 Elm Street.", f.Token);
        // The explicit request that established the page, one day ago (its effectiveAt is its creation).
        await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,status,curation_outcome,created_at,updated_at)
                VALUES(gen_random_uuid(),@owner,@agent,'remember','I live at 12 Elm Street.',sha256(convert_to('I live at 12 Elm Street.','UTF8')),'curated',
                    '{"status":"applied","pagePaths":["people/owner-address"]}',clock_timestamp()-interval '1 day',clock_timestamp());
            """);
        // A re-dreamed older withdrawal (E20) or a new one (E5).
        var said = await n.MessageAsync(n.WebConversation, "user", "Forget my address entirely.", false, f.Token,
            at: newer ? null : DateTime.UtcNow.AddDays(-2));
        var request = await NominateAsync(f, "The owner withdrew their street address.", [said], change: true, conflicts: [page.Path]);
        var proposals = 0;
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (review) return Task.FromResult(SemanticApproval());
            proposals++;
            Assert.Equal(newer, Assert.Single(source.GetProperty("pageSources").EnumerateArray()).GetProperty("newerThanSources").GetBoolean());
            if (proposals == 1)
                return Task.FromResult(ChangeDecision(source, [new { action = "delete", path = page.Path }], "removed", [page.Path]));
            using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
            Assert.Contains("wiki_change_temporal", feedback.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            return Task.FromResult(ChangeDecision(source, [], "not_retained", []));
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(newer ? 1 : 2, proposals);
        Assert.Equal(newer, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token) is null);
        Assert.Equal(newer ? "removed" : "not_retained", await f.Value("SELECT curation_outcome->>'status' FROM memory_write_candidates WHERE id=@id", ("id", request)));
    }

    [PostgreSqlFact]
    public async Task AnUnknownBlockIsNamedAndTheOneCorrectionApplies()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/build", "Build", "The build uses .NET 9.\n\nThe build runs nightly.", f.Token);
        var said = await n.MessageAsync(n.WebConversation, "user", "We moved the build to .NET 10.", false, f.Token);
        var request = await NominateAsync(f, "The build now uses .NET 10, replacing .NET 9.", [said], change: true, conflicts: [page.Path]);
        var proposals = 0;
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (review) return Task.FromResult(SemanticApproval());
            proposals++;
            var edit = source.GetProperty("editRequests")[0];
            Assert.Equal("direct", edit.GetProperty("authority").GetString());
            Assert.Contains(".NET 10", Assert.Single(edit.GetProperty("excerpts").EnumerateArray()).GetProperty("text").GetString(), StringComparison.Ordinal);
            if (proposals == 1)
                return Task.FromResult(ChangeDecision(source, [new { action = "replace", block = "b9", with = "x" }], "updated", [page.Path]));
            using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
            Assert.Contains("block b9, which is not a supplied block", feedback.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            return Task.FromResult(ChangeDecision(source, [new { action = "replace", block = "b1", with = "The build uses .NET 10 (until 2026-11-15: .NET 9)." }], "applied", [page.Path]));
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(2, proposals);
        Assert.Equal("The build uses .NET 10 (until 2026-11-15: .NET 9).\n\nThe build runs nightly.", (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!.Markdown);
        Assert.Equal("updated/direct", await f.Value("SELECT (curation_outcome->>'status') || '/' || authority FROM memory_write_candidates WHERE id=@id", ("id", request)));
    }

    [PostgreSqlFact]
    public async Task TheSameObsoleteTextOnAnotherPageIsNamedOnceAndAKeptMentionStands()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var other = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "archive/hosts", "Hosts", "Inventory note: the deploy host is atlas-01 in rack four.", f.Token);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/deploy", "Deploy", "The deploy host is atlas-01 in rack four.\n\nDeploys need approval.", f.Token);
        var said = await n.MessageAsync(n.WebConversation, "user", "The deploy host moved to helios.", false, f.Token);
        var request = await NominateAsync(f, "The deploy host moved to helios, replacing atlas-01.", [said], change: true, conflicts: [page.Path]);
        var proposals = 0;
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (review) return Task.FromResult(SemanticApproval());
            proposals++;
            var supplied = source.GetProperty("existingPages").EnumerateArray().Select(item => item.GetProperty("path").GetString()).ToArray();
            if (proposals > 1) Assert.Contains(other.Path, supplied);
            if (proposals == 2)
            {
                using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
                Assert.Contains("wiki_duplicate_text", feedback.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
                Assert.Contains(other.Path, feedback.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            // The corrected decision deliberately keeps the archive's historical mention.
            return Task.FromResult(ChangeDecision(source,
                [new { action = "replace", block = "b1", with = "The deploy host is helios (until 2026-11-15: atlas-01)." }],
                "updated", [page.Path]));
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(2, proposals);
        Assert.StartsWith("The deploy host is helios", (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token))!.Markdown, StringComparison.Ordinal);
        Assert.Equal(other, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, other.Id, f.Token));
        Assert.Equal("updated", await f.Value("SELECT curation_outcome->>'status' FROM memory_write_candidates WHERE id=@id", ("id", request)));
    }

    [PostgreSqlFact]
    public async Task AGoneConflictPageEndsTheChangeReviewWithoutAModelCall()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var request = await NominateAsync(f, "The owner now prefers spaces.", [n.WebUser], change: true, conflicts: ["preferences/indentation"]);
        var handler = new SemanticNativeHandler((_, _, _) => throw new InvalidOperationException("No generation expected."));
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(0, handler.Generations);
        Assert.Equal("not_retained", await f.Value("SELECT curation_outcome->>'status' FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.StartsWith("page_gone:", (string)(await f.Value("SELECT curation_outcome->>'reason' FROM memory_write_candidates WHERE id=@id", ("id", request)))!, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task DeletedHumanEvidenceLeavesOnlyTheAdditivePathWithoutNeedsChange()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "preferences/indentation", "Indentation", "The owner prefers tabs.", f.Token);
        var said = await n.MessageAsync(n.WebConversation, "user", "Actually I prefer spaces now.", false, f.Token);
        var request = await NominateAsync(f, "The owner now prefers spaces over tabs.", [said, n.PlainReport], change: true, conflicts: [page.Path]);
        Assert.Equal("direct", await f.Value("SELECT authority FROM memory_write_candidates WHERE id=@id", ("id", request)));
        await f.Sql("DELETE FROM messages WHERE id=@message", ("message", said));
        var handler = new SemanticNativeHandler((review, _, source) =>
        {
            if (review) return Task.FromResult(SemanticApproval());
            Assert.Equal("additions_only", Mode(source));
            var edit = source.GetProperty("editRequests")[0];
            Assert.Equal("reported", edit.GetProperty("authority").GetString());
            Assert.Equal("assistant report", Assert.Single(edit.GetProperty("evidence").EnumerateArray()).GetProperty("source").GetString());
            return Task.FromResult<object>(new
            {
                operations = Array.Empty<object>(),
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = new[] { new { requestId = request.ToString("D"), status = "not_retained", reason = "An unsupported report cannot change the preference.", pagePaths = Array.Empty<string>() } }
            });
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal("not_retained/reported", await f.Value("SELECT (curation_outcome->>'status') || '/' || authority FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(page, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token));
    }

    [PostgreSqlFact]
    public async Task AReportedNominationIsNeverOfferedNeedsChangeAndLaterWithdrawalsReachTheAdditivePass()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var report = await NominateAsync(f, "The assistant reported the server moved to Oslo.", [n.PlainReport]);
        var group = await NominateAsync(f, "Dana lives in Lisbon now.", [n.GroupDana]);
        // A forget curated after both nominations' evidence (K8 tombstone).
        await f.Sql("""
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,status,curation_outcome,created_at,updated_at)
                VALUES(gen_random_uuid(),@owner,@agent,'forget','Forget where the server is.',sha256(convert_to('Forget where the server is.','UTF8')),'curated',
                    '{"status":"removed","pagePaths":[]}',clock_timestamp()+interval '1 minute',clock_timestamp()+interval '1 minute');
            """);
        string? body = null;
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (review) return Task.FromResult(SemanticApproval());
            body = source.GetRawText();
            var withdrawals = source.GetProperty("laterWithdrawals");
            Assert.Equal("Forget where the server is.", Assert.Single(withdrawals.EnumerateArray()).GetProperty("content").GetString());
            var edits = source.GetProperty("editRequests").EnumerateArray().ToDictionary(edit => edit.GetProperty("id").GetGuid());
            Assert.Equal("reported", edits[report].GetProperty("authority").GetString());
            Assert.Equal("speaker", edits[group].GetProperty("authority").GetString());
            var evidence = Assert.Single(edits[group].GetProperty("evidence").EnumerateArray());
            Assert.Equal(("group participant", "Dana"), (evidence.GetProperty("source").GetString(), Assert.Single(evidence.GetProperty("speakers").EnumerateArray()).GetString()));
            return Task.FromResult<object>(new
            {
                operations = Array.Empty<object>(),
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = new[] { report, group }.Select(id => new { requestId = id.ToString("D"), status = "not_retained", reason = "Withdrawn or not durable.", pagePaths = Array.Empty<string>() }).ToArray()
            });
        });
        // The handler's schema check (AssertScopedOutcomeIdentities) sees both ids; neither is offered needs_change (speaker and
        // reported are add-only). The schema builder's per-id shape is checked directly below.
        var worker = SemanticWorker(f, handler);
        Assert.Equal(2, await worker.ProcessAvailableAsync(f.Token));
        Assert.NotNull(body);
        Assert.DoesNotContain(MemoryNominationFixture.DanaNativeId, body, StringComparison.Ordinal);
        var schema = MemoryCompletionSchemas.CuratorForRequests(CuratorMode.AdditionsOnly, [report, group], [group]).Schema;
        var shapes = schema.GetProperty("properties").GetProperty("outcomes").GetProperty("items").GetProperty("anyOf");
        Assert.Equal(group.ToString("D"), Assert.Single(shapes[0].GetProperty("properties").GetProperty("requestId").GetProperty("enum").EnumerateArray()).GetString());
    }

    [PostgreSqlFact]
    public async Task ClaimsKeepExplicitRevisionsApartAndTakeAChangeReviewAloneAsTheHead()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var revise = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Revise, "The owner prefers spaces.", f.Token);
        var first = await NominateAsync(f, "The owner prefers tabs.", [n.WebUser]);
        var second = await NominateAsync(f, "The build uses .NET 10.", [n.ToolReport]);
        // K9: the explicit revise is never batched with Dream nominations.
        var batch = await f.Queue.ClaimBatchAsync(5, f.Token);
        Assert.Equal([revise.Id], batch.Select(request => request.Id));
        Assert.True(await f.Queue.ReleaseBatchAsync(batch, f.Token));
        await f.Sql("UPDATE memory_write_candidates SET status='curated' WHERE id=@id", ("id", revise.Id));
        // A change-stage head is claimed alone; nothing after it starts first.
        await f.Sql("UPDATE memory_write_candidates SET curation_stage='change', conflict_paths=ARRAY['preferences/indentation'] WHERE id=@id", ("id", first));
        batch = await f.Queue.ClaimBatchAsync(5, f.Token);
        var head = Assert.Single(batch);
        Assert.Equal((first, true, "direct"), (head.Id, head.ChangeStage, head.Authority));
        Assert.Equal(["preferences/indentation"], head.ConflictPaths);
        Assert.Empty(await f.Queue.ClaimBatchAsync(5, f.Token));
        Assert.True(await f.Queue.ReleaseBatchAsync(batch, f.Token));
        await f.Sql("UPDATE memory_write_candidates SET curation_stage='additive', conflict_paths=NULL WHERE id=@id", ("id", first));
        Assert.Equal([first, second], (await f.Queue.ClaimBatchAsync(5, f.Token)).Select(request => request.Id));
    }

    [PostgreSqlFact]
    public async Task AnUnresolvedChangeReviewConcernFailsTheRequestAndWritesNothing()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "people/kai", "Kai", "Kai prefers coffee.", f.Token);
        var said = await n.MessageAsync(n.WebConversation, "user", "Kai told me he prefers tea now.", false, f.Token);
        var request = await NominateAsync(f, "Kai prefers tea now.", [said], change: true, conflicts: [page.Path]);
        var reviews = 0;
        var handler = new SemanticNativeHandler((review, messages, source) =>
        {
            if (!review)
            {
                if (messages.GetArrayLength() > 2)
                {
                    using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
                    Assert.Contains("wiki_semantic_authority_exceeded", feedback.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
                }
                return Task.FromResult(ChangeDecision(source, [new { action = "replace", block = "b1", with = "Kai prefers tea." }], "updated", [page.Path]));
            }
            reviews++;
            Assert.Contains("authority_exceeded", MemoryCuratorSemanticReview.Codes(change: true));
            return Task.FromResult<object>(new { assessment = new { approved = false, issues = new[] { new { operationIndex = 0, code = "authority_exceeded" } } } });
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(2, reviews);
        Assert.Equal(page, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, page.Id, f.Token));
        Assert.Equal("failed", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.StartsWith("semantic_review_blocked:", (string)(await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request)))!, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task AnExplicitReviseKeepsItsPathAndIsRecordedAsUpdated()
    {
        await using var f = await Fixture.Create();
        var page = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "preferences/indentation", "Indentation", "The owner prefers tabs.", f.Token);
        var revise = await f.Queue.EnqueueAsync(f.Owner, f.Agent, MemoryEditAction.Revise, "The owner prefers spaces now.", f.Token);
        var handler = new SemanticNativeHandler((review, _, source) =>
        {
            Assert.False(review);
            Assert.Equal("revision", Mode(source));
            return Task.FromResult(Decision(source, [new(CuratorPageAction.Upsert, page.Path, page.Title, "The owner prefers spaces.", page.Id, page.UpdatedAt)]));
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal("updated", await f.Value("SELECT curation_outcome->>'status' FROM memory_write_candidates WHERE id=@id", ("id", revise.Id)));
        Assert.Equal(1, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Updated);
        // Only Dream changes are listed as Recent Wiki changes.
        Assert.Empty((await f.Queue.ListWikiChangesAsync(f.Owner, f.Agent, f.Token))!);
    }

    // D13 round 34: text Harness wrote never carries human authority. A typed "continue" with a wake steered into its running
    // turn, a scheduled job's result notice (a wake:… turn with no wake row), and a group message whose speaker list is
    // incomplete (an unlabelled sender, or more senders than the list holds) are all reported, while the same message
    // without the appended event stays direct.
    [PostgreSqlFact]
    public async Task HarnessWrittenUserTextAndIncompleteSpeakerListsNeverCarryHumanAuthority()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        async Task<string> Authority(params Guid[] evidence) => (string)(await f.Value(
            "SELECT harness_memory_evidence_authority(harness_memory_evidence_provenance(@owner,@evidence))", ("evidence", evidence)))!;
        async Task<Guid> RunOf(Guid message) => (Guid)(await f.Value("SELECT run_id FROM messages WHERE id=@id", ("id", message)))!;

        var typed = await n.MessageAsync(n.WebConversation, "user", "continue", false, f.Token);
        Assert.Equal("direct", await Authority(typed));
        var steered = await n.MessageAsync(n.WebConversation, "user",
            "continue\n\n[Harness event delivered during this turn]\nThe repository moved to git.example/new.", false, f.Token);
        await f.Sql("""
            INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, execution_scope_id, kind, source_id, content, wake_at,
                    created_at, delivered_at, delivery_kind, delivered_run_id)
                SELECT gen_random_uuid(), @owner, @conversation, scope.id, 'exec_job', gen_random_uuid(), 'The repository moved.',
                    now(), now(), now(), 'steer', @run
                FROM execution_scopes scope WHERE scope.conversation_id=@conversation AND scope.kind='ordinary';
            """, ("conversation", n.WebConversation), ("run", await RunOf(steered)));
        Assert.Equal("reported", await Authority(steered));
        // With a tool-backed report it is still not observed: the message is a user message all the same.
        Assert.Equal("reported", await Authority(steered, n.ToolReport));
        var provenance = (string)(await f.Value("SELECT harness_memory_evidence_provenance(@owner,@evidence)::text", ("evidence", new[] { steered })))!;
        var evidence = Assert.Single(MemoryAuthority.ParseProvenance(provenance));
        Assert.False(evidence.Human);
        Assert.Equal("user message with Harness events appended", evidence.Source);

        var notice = await n.MessageAsync(n.WebConversation, "user", "[Harness scheduled job result]\nThe owner moved to Berlin.", false, f.Token);
        await f.Sql("UPDATE runs SET request_id='wake:cron-result:' || replace(gen_random_uuid()::text,'-','') WHERE id=@run",
            ("run", await RunOf(notice)));
        Assert.Equal("reported", await Authority(notice));
        Assert.Equal("observed", await Authority(notice, n.ToolReport));

        // Dana's message gains an unlabelled sender; and a message of five labelled senders, all but the last the owner.
        await f.Sql("""
            INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                    native_user_id,native_message_id,content,channel_mode,status,conversation_id,run_id,sender_label)
                SELECT gen_random_uuid(),@owner,account_id,'unlabelled-' || gen_random_uuid(),'message','group','room','someone',
                    'unlabelled-' || gen_random_uuid(),'hi','text','admitted',conversation_id,run_id,''
                FROM channel_inbound_events WHERE run_id=@run LIMIT 1;
            """, ("run", await RunOf(n.GroupDana)));
        Assert.Equal("reported", await Authority(n.GroupDana));
        var crowd = await n.MessageAsync(n.GroupConversation, "user", "[user: A]: We moved the repository.", true, f.Token,
            speaker: ("A", MemoryNominationFixture.OwnerCloakId));
        Assert.Equal("direct", await Authority(crowd));
        foreach (var label in new[] { "B", "C", "D" })
            await f.Sql("""
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                        native_user_id,native_message_id,content,channel_mode,status,conversation_id,run_id,sender_label)
                    SELECT gen_random_uuid(),@owner,account_id,@key,'message','group','room',@native,@key,'hi','text','admitted',
                        conversation_id,run_id,@label
                    FROM channel_inbound_events WHERE run_id=@run LIMIT 1;
                """, ("key", Guid.NewGuid().ToString("N")), ("native", MemoryNominationFixture.OwnerCloakId), ("label", label),
                ("run", await RunOf(crowd)));
        Assert.Equal("direct", await Authority(crowd));
        await f.Sql("""
            INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                    native_user_id,native_message_id,content,channel_mode,status,conversation_id,run_id,sender_label)
                SELECT gen_random_uuid(),@owner,account_id,@key,'message','group','room','zed-native',@key,'hi','text','admitted',
                    conversation_id,run_id,'Zed'
                FROM channel_inbound_events WHERE run_id=@run LIMIT 1;
            """, ("key", Guid.NewGuid().ToString("N")), ("run", await RunOf(crowd)));
        Assert.Equal("reported", await Authority(crowd));
    }

    // Evidence rewound while the model ran: the commit recomputes the class under a read lock and refuses the stale one.
    [PostgreSqlFact]
    public async Task ACommitRefusesANominationWhoseEvidenceChangedSinceItWasCurated()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var said = await n.MessageAsync(n.WebConversation, "user", "I use spaces now.", false, f.Token);
        var request = await NominateAsync(f, "The owner uses spaces.", [said]);
        var claimed = Assert.Single(await f.Queue.ClaimBatchAsync(5, f.Token));
        Assert.Equal("direct", claimed.Authority);
        await f.Sql("DELETE FROM messages WHERE id=@message", ("message", said));
        var outcome = new WikiRequestOutcome(request, "not_retained", "Not kept.", []);
        Assert.False(await f.Queue.ApplyAndCompleteAsync([claimed], [], [], [], [], f.Token, [outcome]));
        Assert.True(await f.Queue.ApplyAndCompleteAsync([claimed with { Authority = MemoryAuthority.Reported }], [], [], [], [], f.Token, [outcome]));
        Assert.Equal("not_retained/reported", await f.Value(
            "SELECT (curation_outcome->>'status') || '/' || authority FROM memory_write_candidates WHERE id=@id", ("id", request)));
    }

    [PostgreSqlFact]
    public async Task PagesContainingFindsNormalizedTextOnOtherPagesOnly()
    {
        await using var f = await Fixture.Create();
        var a = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "a/one", "One", "The deploy   host is\natlas-01 in rack four.", f.Token);
        var b = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "a/two", "Two", "the DEPLOY host is atlas-01 in rack four, still.", f.Token);
        await f.Wiki.UpsertAsync(f.Owner, f.Agent, "a/three", "Three", "Nothing related.", f.Token);
        var found = await f.Queue.PagesContainingAsync(f.Owner, f.Agent, ["the deploy host is atlas-01 in rack four"], [a.Id], f.Token);
        Assert.Equal([b.Id], found.Select(page => page.Id));
    }
}
