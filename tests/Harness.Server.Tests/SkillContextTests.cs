using System.Text;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillContextTests
{
    [Fact]
    public void ImmediateTaskPrecedesLargeGoalContextWithinTheScalarBudget()
    {
        const string task = "Validate the zebra archive";
        var query = SkillContextSession.RetrievalQuery(task, new string('g', 4000));
        Assert.StartsWith(task + "\n", query);
        Assert.Equal(1024, query.EnumerateRunes().Count());
        var fullTask = string.Concat(Enumerable.Repeat("😀", 1024));
        var withGoal = SkillContextSession.RetrievalQuery(fullTask, "current operation");
        Assert.Equal(1024, withGoal.EnumerateRunes().Count());
        Assert.StartsWith("😀", withGoal);
        Assert.EndsWith("\ncurrent operation", withGoal);
        Assert.Equal("older goal", SkillContextSession.RetrievalQuery("", "older goal"));
        Assert.Equal(task, SkillContextSession.RetrievalQuery(task, null));
    }

    [Fact]
    public void AnchoredProjectionIsStableAndDoesNotDuplicateGuidanceOrRewriteUserIdentity()
    {
        var anchor = Guid.NewGuid();
        var skill = ExampleSkill();
        var reference = new SkillGuidanceReference(skill.Id, skill.Revision, anchor);
        var original = HarnessMessage.User("original request").WithSource(anchor);
        var projected = SkillContextSession.Project([HarnessMessage.Instruction("system"), original], [(reference, skill)], _ => true);
        Assert.True(projected[1].OptionalSkill);
        Assert.Same(original, projected[2]);
        var replay = SkillContextSession.Project(projected, [(reference, skill)]);
        Assert.Equal(3, replay.Count);
        Assert.False(replay[1].OptionalSkill);
        var transported = SkillContextProjection.ForProvider(replay);
        Assert.Equal(anchor, transported[1].SourceMessageId);
        Assert.EndsWith("original request", transported[1].Content!);
        Assert.Single(SkillContextSession.Project([original, original], [(reference, skill)]), message => message.Skill is not null);
        Assert.DoesNotContain(SkillContextSession.Project([HarnessMessage.User("new request")], [(reference, skill)]), message => message.Skill is not null);
    }

    [Fact]
    public void ReceiptsRemainBodyFreeAndIdempotentAcrossRepeatedSummaryWrapping()
    {
        var skill = ExampleSkill();
        var receipt = SkillLookupTool.SummaryReceipt(SkillLookupTool.Result("matched", [skill]));
        Assert.Contains(skill.Id.ToString(), receipt);
        Assert.DoesNotContain(skill.Body, receipt);
        Assert.Equal(receipt, SkillLookupTool.SummaryReceipt(receipt));
        Assert.Equal(receipt, SkillLookupTool.SummaryReceipt(HarnessTranscript.SummaryResultContent(receipt)));
        Assert.DoesNotContain("SECRET", SkillLookupTool.SummaryReceipt("{\"skills\":[\"SECRET\"]}"));
        Assert.False(SkillLookupTool.TryParseArguments("{\"query\":\"x\\u0000y\"}", out _, out _));
    }

    // An empty query names no operation, which is exactly the {} current-task request;
    // surrounding whitespace is insignificant. Other rejections name what to change.
    [Theory]
    [InlineData("{\"query\":\"\"}")]
    [InlineData("{\"query\":\"  \"}")]
    [InlineData("{\"query\":null}")]
    public void LookupTreatsAnEmptyQueryAsTheCurrentTaskAndReportsIt(string json)
    {
        Assert.True(SkillLookupTool.TryParseArguments(json, out var arguments, out var error), error);
        Assert.Null(arguments!.Query);
        Assert.Contains("send {}", arguments.Note, StringComparison.Ordinal);
        Assert.Contains(arguments.Note!, SkillLookupTool.Result("no_match", [], note: ToolResultNote.Join(arguments.Note, null)));
        Assert.True(SkillLookupTool.TryParseArguments("{\"query\":\"  PostgreSQL restore \"}", out arguments, out error), error);
        Assert.Equal("PostgreSQL restore", arguments!.Query);
        Assert.Null(arguments.Note);
        Assert.False(SkillLookupTool.TryParseArguments("{\"topic\":\"x\"}", out _, out error));
        Assert.Contains("remove 'topic'", error, StringComparison.Ordinal);
        Assert.False(SkillLookupTool.TryParseArguments("{\"query\":3}", out _, out error));
        Assert.Contains("must be a string", error, StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticAdmissionSkipsOversizeProcedureAndKeepsSmallerCompleteProcedure()
    {
        var small = ExampleSkill();
        var large = small with { Id = Guid.NewGuid(), Body = new string('x', 8192) };
        var exactBudget = Encoding.UTF8.GetByteCount(SkillContextSession.Render(small));
        Assert.Equal(small, Assert.Single(SkillContextSession.SelectAutomatic([large, small], exactBudget, 1)));
        Assert.Empty(SkillContextSession.SelectAutomatic([small], exactBudget - 1, 1));
        Assert.Empty(SkillContextSession.SelectAutomatic([small], exactBudget, 0));
    }

    [Fact]
    public void LookupPresenceRequiresExactTypedOrPairedFullBodiesAndResetsWithContext()
    {
        var skill = ExampleSkill();
        skill = skill with { ContentHash = SkillContract.HashContent(skill.Body) };
        var reference = new SkillGuidanceReference(skill.Id, skill.Revision, Guid.NewGuid());
        var automatic = HarnessMessage.SkillGuidance(SkillContextSession.Render(skill), reference);
        Assert.Contains(skill.Id, SkillLookupTool.KnownPresent([skill], [automatic]));
        Assert.Empty(SkillLookupTool.KnownPresent([skill], [HarnessMessage.SkillGuidance("altered", reference)]));
        var full = SkillLookupTool.Result("matched", [skill]);
        var call = HarnessMessage.Assistant(null, [new HarnessToolCall("reuse", SkillLookupTool.Name, "{}")]);
        Assert.Contains(skill.Id, SkillLookupTool.KnownPresent([skill], [call, HarnessMessage.ToolResult("reuse", full)]));
        Assert.Empty(SkillLookupTool.KnownPresent([skill], null));
        Assert.Empty(SkillLookupTool.KnownPresent([skill], []));
        Assert.Empty(SkillLookupTool.KnownPresent([skill], [HarnessMessage.User(full)]));
        Assert.Empty(SkillLookupTool.KnownPresent([skill], [HarnessMessage.ToolResult("reuse", full)]));
        Assert.Empty(SkillLookupTool.KnownPresent([skill], [call, HarnessMessage.ToolResult("reuse", SkillLookupTool.SummaryReceipt(full))]));
        var receipt = SkillLookupTool.Result("matched", [skill], alreadyAvailable: new HashSet<Guid> { skill.Id });
        Assert.Empty(SkillLookupTool.KnownPresent([skill], [call, HarnessMessage.ToolResult("reuse", receipt)]));
        Assert.Empty(SkillLookupTool.KnownPresent([skill], [call, HarnessMessage.ToolResult("reuse", "{}"),
            HarnessMessage.Assistant(null, [new HarnessToolCall("reuse", "exec", "{}")]), HarnessMessage.ToolResult("reuse", full)]));
        Assert.Empty(SkillLookupTool.KnownPresent([skill with { Revision = 2 }], [call, HarnessMessage.ToolResult("reuse", full)]));
        var changed = skill with { Body = "different", ContentHash = SkillContract.HashContent("different") };
        Assert.Empty(SkillLookupTool.KnownPresent([changed], [call, HarnessMessage.ToolResult("reuse", full)]));
    }

    [Fact]
    public void MaximumSizedLookupKeepsItsReceiptWhenDurableWrappingAddsOverhead()
    {
        var id = Guid.NewGuid();
        var prefix = "{\"status\":\"matched\",\"skills\":[{\"id\":\"" + id + "\",\"revision\":1,\"body\":\"";
        const string suffix = "\"}]}";
        var raw = prefix + new string('x', SkillLookupTool.MaximumResponseBytes - prefix.Length - suffix.Length) + suffix;
        var receipt = SkillLookupTool.SummaryReceipt(raw);
        Assert.Contains(id.ToString(), receipt);
        Assert.Equal(receipt, SkillLookupTool.SummaryReceipt(HarnessTranscript.SummaryResultContent(raw)));
        Assert.DoesNotContain(id.ToString(), SkillLookupTool.SummaryReceipt(raw + "x"));
    }

    [Fact]
    public void ForegroundGatingSharesProviderAuthorityAndReleaseIsIdempotent()
    {
        var activity = new SkillProviderActivity();
        var provider = Provider(new Uri("https://provider.test/one"));
        var sameEndpoint = Provider(new Uri("https://provider.test/two"));
        var separate = Provider(new Uri("https://other.test/one"));
        var first = activity.BeginForeground(provider);
        var second = activity.BeginForeground(sameEndpoint);
        Assert.Null(activity.TryBeginLearning(provider));
        using var other = activity.TryBeginLearning(separate);
        Assert.NotNull(other);
        first.Dispose(); first.Dispose();
        Assert.Null(activity.TryBeginLearning(provider));
        second.Dispose();
        var learning = activity.TryBeginLearning(provider);
        Assert.NotNull(learning);
        Assert.Null(activity.TryBeginLearning(sameEndpoint));
        using (activity.BeginForeground(provider)) Assert.Null(activity.TryBeginLearning(provider));
        learning.Dispose(); learning.Dispose();
        using var next = activity.TryBeginLearning(provider);
        Assert.NotNull(next);
    }

    [PostgreSqlFact]
    public async Task DispatchRechecksEligibilityPreservesHistoricalBytesAndAcceptsUseOnlyOnce()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"skill-context-{Guid.NewGuid():N}", "Skill context"));
        var token = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid(); var anchor = Guid.NewGuid();
        const string evidence = "Validate a zebra archive by listing its members before extracting.";
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'skills','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'context');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(@anchor,@owner,@conversation,@run,0,'user',@content);
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("run", run);
                seed.Parameters.AddWithValue("anchor", anchor); seed.Parameters.AddWithValue("content", evidence);
                await seed.ExecuteNonQueryAsync(token);
            }
            await using var scopeQuery = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run", connection);
            scopeQuery.Parameters.AddWithValue("run", run);
            var scope = Assert.IsType<Guid>(await scopeQuery.ExecuteScalarAsync(token));
            var store = new SkillStore(cs);
            await store.SetModeAsync(owner.Id, SkillMode.Active, token);
            StoredSkill skill;
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                skill = (await store.PublishAsync(connection, transaction, owner.Id, agent, SkillContractTests.Example,
                    [new("message", anchor, SkillContract.HashContent(evidence))], false, token))!;
                Assert.NotNull(skill);
                await transaction.CommitAsync(token);
            }
            var claim = new RunWorker.RunClaim(run, owner.Id, conversation, Guid.NewGuid(), "test", ProviderTypes.Vllm,
                new Uri("https://provider.test/"), "model", null, TimeSpan.FromSeconds(30));
            SkillContextSession Session(string window = "test") => new(cs, store, claim, agent, scope, window, "zebra archive");
            var source = new[] { HarnessMessage.User(evidence).WithSource(anchor) };
            var rejected = Session();
            var proposed = await rejected.PrepareAsync(source, null, token);
            Assert.True(Assert.Single(proposed, message => message.Skill is not null).OptionalSkill);
            await store.SetModeAsync(owner.Id, SkillMode.Shadow, token);
            Assert.DoesNotContain(await rejected.SubmitAsync(proposed, token), message => message.Skill is not null);
            await store.SetModeAsync(owner.Id, SkillMode.Active, token);
            var accepted = Session();
            var outgoing = await accepted.SubmitAsync(await accepted.PrepareAsync(source, null, token), token);
            Assert.False(Assert.Single(outgoing, message => message.Skill is not null).OptionalSkill);
            await accepted.AcceptAsync(token);
            await accepted.AcceptAsync(token);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", connection);
            count.Parameters.AddWithValue("skill", skill.Id);
            Assert.Equal(1L, await count.ExecuteScalarAsync(token));
            // Recreating a session for the same run does not manufacture a use.
            var rebuilt = Session();
            await rebuilt.SubmitAsync(await rebuilt.PrepareAsync(source, null, token), token);
            await rebuilt.AcceptAsync(token);
            Assert.Equal(1L, await count.ExecuteScalarAsync(token));
            await using var protection = new NpgsqlCommand("SELECT needed_run_id FROM skill_context_deliveries WHERE scope_id=@scope AND skill_id=@skill", connection);
            protection.Parameters.AddWithValue("scope", scope); protection.Parameters.AddWithValue("skill", skill.Id);
            Assert.IsType<DBNull>(await protection.ExecuteScalarAsync(token));
            await rebuilt.SubmitAsync(await rebuilt.PrepareAsync(source, null, token), token);
            Assert.IsType<DBNull>(await protection.ExecuteScalarAsync(token));

            var nextRun = Guid.NewGuid();
            await using (var seedNext = new NpgsqlCommand("""
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE conversation_id=@conversation AND status='running';
                INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status,started_at)
                VALUES(@run,@owner,@conversation,@scope,'running',clock_timestamp());
                """, connection))
            {
                seedNext.Parameters.AddWithValue("run", nextRun); seedNext.Parameters.AddWithValue("owner", owner.Id);
                seedNext.Parameters.AddWithValue("conversation", conversation); seedNext.Parameters.AddWithValue("scope", scope);
                await seedNext.ExecuteNonQueryAsync(token);
            }
            var nextClaim = claim with { Id = nextRun };
            claim = nextClaim; // Subsequent dispatch and outage checks belong to the live run.
            var carried = new SkillContextSession(cs, store, nextClaim, agent, scope, "test", "unrelated astronomy telescope");
            await carried.SubmitAsync(await carried.PrepareAsync(source, null, token), token);
            await carried.AcceptAsync(token);
            Assert.Equal(1L, await count.ExecuteScalarAsync(token));
            Assert.IsType<DBNull>(await protection.ExecuteScalarAsync(token));
            var reselected = new SkillContextSession(cs, store, nextClaim, agent, scope, "test", "zebra archive");
            await reselected.SubmitAsync(await reselected.PrepareAsync(source, null, token), token);
            Assert.Equal(nextRun, await protection.ExecuteScalarAsync(token));
            await accepted.ReleaseAsync(token); // A settled older run cannot release a newer dispatch.
            Assert.Equal(nextRun, await protection.ExecuteScalarAsync(token));
            await reselected.AcceptAsync(token);
            Assert.IsType<DBNull>(await protection.ExecuteScalarAsync(token));
            Assert.Equal(2L, await count.ExecuteScalarAsync(token));
            var failedDispatch = new SkillContextSession(cs, store, nextClaim, agent, scope, "test", "zebra archive");
            await failedDispatch.SubmitAsync(await failedDispatch.PrepareAsync(source, null, token), token);
            Assert.Equal(nextRun, await protection.ExecuteScalarAsync(token));
            await failedDispatch.ReleaseAsync(token);
            await failedDispatch.ReleaseAsync(token);
            Assert.IsType<DBNull>(await protection.ExecuteScalarAsync(token));
            Assert.Equal(2L, await count.ExecuteScalarAsync(token));
            var constrained = new NpgsqlConnectionStringBuilder(cs)
            { MaxPoolSize = 1, Timeout = 1, ApplicationName = $"skill-selection-outage-{Guid.NewGuid():N}" }.ConnectionString;
            await using (var occupied = new NpgsqlConnection(OwnerDb.Resolve(constrained)))
            {
                await occupied.OpenAsync(token);
                try
                {
                    var optionalOutage = new SkillContextSession(cs, new SkillStore(constrained), claim, agent, scope, "test", "zebra archive");
                    var failure = await Assert.ThrowsAsync<SkillSelectionUnavailableException>(() => optionalOutage.PrepareAsync(source, null, token));
                    var preserved = Assert.Single(failure.Messages, message => message.Skill is not null);
                    Assert.False(preserved.OptionalSkill);
                    Assert.Equal(outgoing[0].Content, preserved.Content);
                    var replayOutage = new SkillContextSession(constrained, store, claim, agent, scope, "test", "zebra archive");
                    var replayFailure = await Record.ExceptionAsync(() => replayOutage.PrepareAsync(source, null, token));
                    var unavailable = Assert.IsType<ProviderContextUnavailableException>(replayFailure);
                    Assert.True(unavailable.InnerException is NpgsqlException or TimeoutException);
                }
                finally { NpgsqlConnection.ClearPool(occupied); }
            }

            var stalledMode = new NpgsqlConnectionStringBuilder(cs)
            { MaxPoolSize = 1, Timeout = 30, ApplicationName = $"skill-mode-deadline-{Guid.NewGuid():N}" }.ConnectionString;
            await using (var occupied = new NpgsqlConnection(OwnerDb.Resolve(stalledMode)))
            {
                await occupied.OpenAsync(token);
                try
                {
                    var modeOutage = new SkillContextSession(cs, new SkillStore(stalledMode), claim, agent, scope, "test", "zebra archive");
                    var failure = await Assert.ThrowsAsync<SkillSelectionUnavailableException>(() => modeOutage.PrepareAsync(source, null, token));
                    Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
                    Assert.Equal(outgoing[0].Content, Assert.Single(failure.Messages, message => message.Skill is not null).Content);
                }
                finally { NpgsqlConnection.ClearPool(occupied); }
            }

            await store.SetModeAsync(owner.Id, SkillMode.Disabled, token);
            var replay = Session();
            var replayed = await replay.SubmitAsync(await replay.PrepareAsync(source, null, token), token);
            Assert.Equal(outgoing[0].Content, replayed[0].Content);
            Assert.Single(replayed, message => message.Skill is not null);
            await replay.AcceptAsync(token);
            Assert.Equal(2L, await count.ExecuteScalarAsync(token));
            await store.SetModeAsync(owner.Id, SkillMode.Active, token);
            StoredSkill secondSkill;
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                secondSkill = (await store.PublishAsync(connection, transaction, owner.Id, agent,
                    SkillContractTests.Example with { Title = "Review another zebra archive detail" },
                    [new("message", anchor, SkillContract.HashContent(evidence))], false, token))!;
                Assert.NotNull(secondSkill);
                await transaction.CommitAsync(token);
            }
            // Publication changes the catalog version; prepare a fresh selection
            // rather than submitting a proposal captured before that change.
            replay = Session();
            replayed = await replay.SubmitAsync(await replay.PrepareAsync(source, null, token), token);
            await using (var reorderTime = new NpgsqlCommand("""
                UPDATE skill_context_deliveries SET created_at=CASE WHEN skill_id=@first
                    THEN clock_timestamp() ELSE clock_timestamp()-interval '1 day' END WHERE scope_id=@scope;
                """, connection))
            {
                reorderTime.Parameters.AddWithValue("first", skill.Id); reorderTime.Parameters.AddWithValue("scope", scope);
                await reorderTime.ExecuteNonQueryAsync(token);
            }
            var ordered = await SkillContextSession.LoadRetainedAsync(cs, owner.Id, agent, scope, "test", token);
            Assert.Equal(new[] { skill.Id, secondSkill.Id }, ordered.Select(item => item.Skill.Id));
            Assert.Equal(replayed.Select(message => message.Content), SkillContextSession.Project(source, ordered).Select(message => message.Content));

            await using (var correction = new NpgsqlCommand("UPDATE messages SET content='That archive procedure was incorrect.' WHERE id=@anchor", connection))
            {
                correction.Parameters.AddWithValue("anchor", anchor);
                await correction.ExecuteNonQueryAsync(token);
            }
            Assert.DoesNotContain(await replay.SubmitAsync(replayed, token), message => message.Skill is not null);
            Assert.Empty(await SkillContextSession.LoadRetainedAsync(cs, owner.Id, agent, scope, "test", token));
            var nextWindow = Session("after-compaction");
            await nextWindow.AcceptAsync(token);
            await using var remaining = new NpgsqlCommand("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", connection);
            remaining.Parameters.AddWithValue("scope", scope);
            Assert.Equal(0L, await remaining.ExecuteScalarAsync(token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static StoredSkill ExampleSkill() => new(Guid.NewGuid(), 1, "hash", SkillContractTests.Example,
        "MANUAL_SECRET", "evidence_reviewed");
    private static ProviderConfig Provider(Uri endpoint) => new(Guid.NewGuid(), Guid.NewGuid(), "test", ProviderTypes.Vllm,
        endpoint, "model", TimeSpan.FromSeconds(30), true, 0);

    [Theory]
    [InlineData("\r\n")]
    [InlineData("   ")]
    [InlineData("")]
    public void QueryWithoutOneSideUsesTheOtherWithoutWastingTheBudget(string blank)
    {
        Assert.Equal("task", SkillContextSession.RetrievalQuery("task", blank));
        Assert.Equal("operation", SkillContextSession.RetrievalQuery(blank, "operation"));
        Assert.Equal("task", SkillContextSession.RetrievalQuery("task", "task"));
    }

    [Fact]
    public void QueryPreservesBothSidesAndCompleteUnicodeUnderMaximumLoad()
    {
        var query = SkillContextSession.RetrievalQuery(
            string.Concat(Enumerable.Repeat("😀", 1200)), "cursor pagination " + new string('g', 2000));
        Assert.Equal(1024, query.EnumerateRunes().Count());
        Assert.Contains("\ncursor pagination ", query);
        Assert.StartsWith("😀", query);
        _ = new UTF8Encoding(false, true).GetBytes(query);
    }

}
