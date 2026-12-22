using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLearningWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public Task NoCandidateUsesOneMockedCall() => RunLearningAsync(false, 1);

    [PostgreSqlFact]
    public Task PublishedShadowProcedureUsesExactlyThreeMockedCalls() => RunLearningAsync(true, 3);

    [PostgreSqlFact]
    // The candidate distilled and reviewed under the Shadow stamp is discarded at the mode change (it may not be
    // published under a stamp the owner changed), and the same evidence window, which the cursor has already
    // passed, is learned again from discovery under Active: three calls spent, three more, one active skill.
    public Task ModeChangeDiscardsTheShadowCandidateAndRelearnsItsWindowUnderTheNewMode() => RunLearningAsync(true, 6, true);

    [PostgreSqlFact]
    public Task HistoricalLearningDeliversReviewedBytesOnlyAfterExplicitActivation() => RunLearningAsync(true, 3, false, true);

    [PostgreSqlFact]
    public Task ForegroundArrivalDuringCountingDefersWithoutConsumingGenerationRetry() => RunLearningAsync(false, 1, deferDuringCount: true);

    [PostgreSqlFact]
    public Task ForegroundArrivalDuringRuntimePolicyReadDefersWithoutConsumingGenerationRetry() =>
        RunLearningAsync(false, 1, deferDuringSettings: true);

    // A submission cut off at the output limit is asked again with a notice, within the stage's three-call bound.
    [PostgreSqlFact]
    public Task IncompleteOutputIsAskedAgainWithANoticeAndRecovers() => RunLearningAsync(false, 2, incompleteCalls: 1);

    [PostgreSqlFact]
    public Task RepeatedIncompleteOutputPersistsBoundedFailureAndUsageAtTheThreeCallBound() =>
        RunLearningAsync(false, SkillLearningContract.MaxAttempts, incompleteCalls: SkillLearningContract.MaxAttempts);

    [PostgreSqlFact]
    public Task NullJsonOutputIsHeldWithoutCrashingWorkerOrRetrying() => RunLearningAsync(false, 1, nullOutput: true);

    [PostgreSqlFact]
    public Task CapacityDeclinePreservesFrozenWorkAndUsageWithoutRetry() => RunLearningAsync(false, 1, capacityExceeded: true);

    [PostgreSqlFact]
    public Task MissingFunctionCallPersistsUsageAndHoldsWithoutRetry() => RunLearningAsync(false, 1, missingCall: true);

    [PostgreSqlFact]
    public Task DiscoveryValidationUsesPairedToolErrorAndRecovers() => RunLearningAsync(false, 2, repairStage: "submit_skill_discovery");

    [PostgreSqlFact]
    public Task CandidateValidationUsesPairedToolErrorAndRecovers() => RunLearningAsync(true, 4, repairStage: "submit_skill_candidate");

    [PostgreSqlFact]
    public Task ReviewValidationUsesPairedToolErrorAndRecovers() => RunLearningAsync(true, 4, repairStage: "submit_skill_review");

    [PostgreSqlFact]
    public Task RejectedFunctionSubmissionReceivesPairedErrorAndRecovers() => RunLearningAsync(false, 2, repairStage: "submit_skill_discovery", rejectedFunction: true);

    [PostgreSqlFact]
    public Task RepeatedInvalidSubmissionStopsAtExistingThreeCallBound() => RunLearningAsync(false, 3, repairStage: "submit_skill_discovery", exhaustCorrections: true);

    [PostgreSqlFact]
    public Task EmptyArgumentsOnIdentifiedCallReceiveToolError() => RunLearningAsync(false, 2,
        repairStage: "submit_skill_discovery", emptyArguments: true);

    [PostgreSqlFact]
    public Task PreviouslySpentAttemptReducesCorrectionAllowance() => RunLearningAsync(false, 2,
        repairStage: "submit_skill_discovery", exhaustCorrections: true, initialAttempts: 1);

    [PostgreSqlFact]
    public Task ProviderContextFailureRetriesWithinTheAttemptBoundWithoutGeneration() => RunScriptedAsync(
        ["The archive member validation and extraction passed an independent readback."],
        (_, _) => throw new InvalidOperationException("Metadata failure must prevent generation."),
        async (context, ct) =>
        {
            context.Plugin.MetadataFailure = new ProviderContextDiagnosticException("TensorFold v1/tokenize failed (HTTP 503).");
            const string category = "provider_context_unavailable; stage=discovery; reason=provider_response";
            for (var attempt = 1; attempt <= SkillLearningContract.MaxAttempts; attempt++)
            {
                Assert.True(await context.Worker.ProcessOneAsync(ct));
                var (stage, attempts, failure, deferred) = await context.JobAsync(ct);
                Assert.Equal(attempt < SkillLearningContract.MaxAttempts ? "discovery" : "failed", stage);
                Assert.Equal(attempt, attempts);
                Assert.Equal(category, failure);
                if (attempt < SkillLearningContract.MaxAttempts)
                {
                    Assert.True(deferred);
                    await context.MakeAvailableAsync(ct);
                }
            }
            var status = await context.Store.GetStatusAsync(context.Owner, context.Agent, ct);
            Assert.Equal((0L, 1L, 3L, 0L, 0L), (status.Completed, status.Failed, status.Calls, status.PromptTokens, status.UnknownUsageCalls));
            Assert.Equal(category, status.LastFailure);
            Assert.Equal(0, context.Plugin.Calls);
        });

    // A disablement while the learner's call is in flight is the account's state, as a refusal before the job starts: the
    // job waits with no attempt charged and no failure, not a provider timeout. The interrupted call keeps its receipt.
    [PostgreSqlFact]
    public Task AFenceCancellationDuringACallDefersTheJobWithoutChargingAnAttempt()
    {
        var fence = new OwnerWorkFence(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = PostgreSqlFactAttribute.ConnectionString }).Build());
        return RunScriptedAsync(
            ["The archive member validation and extraction passed an independent readback."],
            (_, _) => Discovery(),
            async (context, ct) =>
            {
                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                context.Plugin.Hold = async token =>
                {
                    held.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                };
                var run = context.Worker.ProcessOneAsync(ct);
                await held.Task.WaitAsync(ct);
                fence.Cancel(context.Owner);
                Assert.True(await run);

                Assert.Equal(("discovery", 0, (string?)null, true), await context.JobAsync(ct));
                Assert.Equal(1, context.Plugin.Calls);
                var status = await context.Store.GetStatusAsync(context.Owner, context.Agent, ct);
                Assert.Equal((0L, 0L, 1L, 1L, 1L), (status.Completed, status.Failed, status.Pending, status.Calls, status.UnknownUsageCalls));
                Assert.Null(status.LastFailure);
            },
            fence);
    }

    [PostgreSqlFact]
    public Task ExhaustedReadAllowanceIsCorrectedInsteadOfHeld() => RunScriptedAsync(
        ["The archive member validation and extraction passed an independent readback."],
        (call, messages) =>
        {
            if (call == 1)
            {
                using var input = JsonDocument.Parse(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
                Assert.Equal(0, input.RootElement.GetProperty("sourceReadsRemaining").GetInt32());
                return Discovery(reads: [new { sourceRef = "{source0}", offset = 8192 }]);
            }
            using var feedback = JsonDocument.Parse(messages[^1].Content!);
            Assert.Equal(SkillLearningContract.ReadBudgetReason, feedback.RootElement.GetProperty("reasonCode").GetString());
            Assert.Equal(0, feedback.RootElement.GetProperty("sourceReadsRemaining").GetInt32());
            return Discovery();
        },
        async (context, ct) =>
        {
            await context.ExecuteAsync("UPDATE skill_learning_jobs SET state=jsonb_set(state,'{ReadExpansions}','2') WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct);
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            await context.AssertCompletedAsync(2, ct);
        });

    [PostgreSqlFact]
    public Task SourceReadThatCannotLoadIsCorrectedInsteadOfHeld() => RunScriptedAsync(
        // Default-encoder escaping makes each 8192-character read about 48 KiB; two reads cannot fit.
        [new string('\u00e9', 40000)],
        (call, messages) =>
        {
            if (call == 1) return Discovery(reads: [new { sourceRef = "{source0}", offset = 8192 }, new { sourceRef = "{source0}", offset = 16384 }]);
            using var feedback = JsonDocument.Parse(messages[^1].Content!);
            Assert.Equal("read_capacity_exceeded", feedback.RootElement.GetProperty("reasonCode").GetString());
            return Discovery();
        },
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            await context.AssertCompletedAsync(2, ct);
        });

    // The usage review is the only source of refinements: a batch of learnable uses of one skill revision, one call that
    // returns item operations, then the ordinary review and publication of the applied revision; rewording ends it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UsageReviewRefinesAskillWithItsOperationsOrEndsOnRewording(bool rewording) => RunScriptedAsync(
        ["Always list archive members before extracting."],
        (call, messages) =>
        {
            var user = messages.Single(message => message.Kind == HarnessMessageKind.User).Content!;
            switch (call)
            {
                case 1: return Discovery();
                case 2:
                    using (var input = JsonDocument.Parse(user))
                    {
                        Assert.Equal("failed_step", input.RootElement.GetProperty("uses")[0].GetProperty("kind").GetString());
                        Assert.Equal("e2", input.RootElement.GetProperty("uses")[0].GetProperty("evidenceRefs")[0].GetString());
                    }
                    return JsonSerializer.Serialize(new
                    {
                        operations = new[] { rewording
                            ? new { op = "replace", section = "procedure", index = 0, text = "Before extracting, list the members.", reason = "none" }
                            : new { op = "add", section = "verify", index = 1, text = "Run tar -tvf ./archive.tar with the ./ prefix and check every path is relative.", reason = "none" } },
                        evidenceRefs = new[] { "e2", "e3" },
                        readRequests = Array.Empty<object>()
                    });
                default:
                    using (var input = JsonDocument.Parse(user))
                        Assert.Equal("verify", Assert.Single(input.RootElement.GetProperty("changes").EnumerateArray()).GetProperty("section").GetString());
                    return JsonSerializer.Serialize(new { checks = SkillContractTests.ReviewChecks(), evidenceRefs = new[] { "e3" }, issues = Array.Empty<string>(), readRequests = Array.Empty<object>() });
            }
        },
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal("done", (await context.JobAsync(ct)).Stage);
            var message = await context.ScalarAsync<Guid>("SELECT id FROM messages WHERE conversation_id=@conversation", ct);
            StoredSkill skill;
            await using (var transaction = await context.Connection.BeginTransactionAsync(ct))
            {
                skill = Assert.IsType<StoredSkill>(await context.Catalog.PublishAsync(context.Connection, transaction, context.Owner, context.Agent, SkillContractTests.Example,
                    [new("message", message, SkillContract.HashContent("Always list archive members before extracting."))], true, ct));
                await transaction.CommitAsync(ct);
            }
            var sources = JsonSerializer.Deserialize<SkillLearningSource[]>(await context.ScalarAsync<string>(
                "SELECT j.state->>'Sources' FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id WHERE s.conversation_id=@conversation", ct))!;
            var scope = await context.ScalarAsync<Guid>("SELECT id FROM execution_scopes WHERE conversation_id=@conversation", ct);
            await using (var clear = new NpgsqlCommand("DELETE FROM skill_learning_jobs WHERE scope_id=@scope", context.Connection))
            { clear.Parameters.AddWithValue("scope", scope); await clear.ExecuteNonQueryAsync(ct); }
            var failed = sources[1].Id.ToString("D");
            Assert.Throws<ArgumentException>(() => context.Store.CreateUsageReviewJobAsync(context.Owner, scope, sources,
                new(skill.Id, 1, [new("praise", [failed])]), ct).GetAwaiter().GetResult());
            Assert.NotNull(await context.Store.CreateUsageReviewJobAsync(context.Owner, scope, sources, new(skill.Id, 1, [new("failed_step", [failed])]), ct));
            Assert.Null(await context.Store.CreateUsageReviewJobAsync(context.Owner, scope, sources, new(skill.Id, 1, [new("failed_step", [failed])]), ct));
            // What the conversation's last window left open is the next window's, not the review's.
            await context.ExecuteAsync("UPDATE skill_learning_scopes SET unresolved='[{\"Id\":\"open\"}]' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct);
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(2, context.Plugin.Calls);
            Assert.Equal(1L, await context.ScalarAsync<long>(
                "SELECT count(*) FROM skill_learning_scopes c JOIN execution_scopes s ON s.id=c.scope_id WHERE s.conversation_id=@conversation AND jsonb_array_length(c.unresolved)=1", ct));
            if (rewording)
            {
                Assert.Equal("done", (await context.JobAsync(ct)).Stage);
                Assert.Equal(1, Assert.Single(await context.Catalog.SearchForLearningAsync(context.Owner, context.Agent, "zebra archive", ct)).Revision);
                return;
            }
            Assert.Equal("review", (await context.JobAsync(ct)).Stage);
            for (var stage = 0; stage < 2; stage++) Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(3, context.Plugin.Calls);
            var refined = Assert.Single(await context.Catalog.SearchForLearningAsync(context.Owner, context.Agent, "zebra archive", ct));
            Assert.Equal((skill.Id, 2), (refined.Id, refined.Revision));
            Assert.Equal([.. SkillContractTests.Example.Verify, "Run tar -tvf ./archive.tar with the ./ prefix and check every path is relative."], refined.Document.Verify);
            Assert.Equal(SkillContractTests.Example.Procedure, refined.Document.Procedure);
        });

    // Round 14 evidence gate: production mined every chat and role-play window (309 of 863 windows had no tool error then
    // fix, no user instruction and no checked tool work); such a window now ends without a provider call.
    [PostgreSqlFact]
    public Task ChatOnlyWindowEndsWithoutAProviderCall() => RunScriptedAsync(
        ["*leans closer* Tell me a story about the sea.", "What a lovely evening it is."],
        (call, messages) => throw new Xunit.Sdk.XunitException("A gated window makes no provider call."),
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(0, context.Plugin.Calls);
            Assert.Equal("done", (await context.JobAsync(ct)).Stage);
            // The job keeps the reason it was skipped.
            Assert.Equal("gated:no_tool_execution", await context.ScalarAsync<string>("SELECT j.state->>'Flag' FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id WHERE s.conversation_id=@conversation", ct));
        }, errorThenFix: false);

    // The audit sample mines a window the gate would skip, marked "audit", so the gate's miss rate stays measured.
    [PostgreSqlFact]
    public Task AuditSampleMinesAWindowTheGateWouldSkip() => RunScriptedAsync(
        ["*leans closer* Tell me a story about the sea."],
        (call, _) => Discovery(),
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(1, context.Plugin.Calls);
            Assert.Equal("done", (await context.JobAsync(ct)).Stage);
            Assert.Equal("audit", await context.ScalarAsync<string>("SELECT j.state->>'Flag' FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id WHERE s.conversation_id=@conversation", ct));
        }, errorThenFix: false, auditSampleRate: 1);

    [PostgreSqlFact]
    public Task OverlongDiscoveryFieldsReceiveCountedFeedbackAndRecover() => RunScriptedAsync(
        ["The archive member validation and extraction passed an independent readback."],
        (call, messages) =>
        {
            if (call == 1) return Discovery(routines: [new { operation = new string('x', 1225), avoidedDiscovery = "Probe", evidenceRefs = new[] { "{source0}" }, unknowns = "", kind = "technique" }]);
            using var feedback = JsonDocument.Parse(messages[^1].Content!);
            var violation = Assert.Single(feedback.RootElement.GetProperty("violations").EnumerateArray());
            Assert.Equal("$.routines[0].operation", violation.GetProperty("path").GetString());
            Assert.Equal(1225, violation.GetProperty("actualCharacters").GetInt32());
            Assert.Equal(SkillLearningContract.MaxOperationCharacters, violation.GetProperty("maximumCharacters").GetInt32());
            Assert.DoesNotContain("xxxx", messages[^1].Content!);
            return Discovery();
        },
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            await context.AssertCompletedAsync(2, ct);
        });

    [PostgreSqlFact]
    public Task UnresolvedReferenceOverflowIsCorrectedBeforeTheStoreRejectsIt() => RunScriptedAsync(
        Enumerable.Range(0, 10).Select(index => $"Archive readback observation {index}.").ToArray(),
        (call, messages) =>
        {
            object Need(int first, int count) => new { operation = "Inspect archive", evidenceRefs = Enumerable.Range(first, count).Select(index => $"{{source{index}}}").ToArray(), missingEvidence = "Await independent readback" };
            if (call == 1) return Discovery(unresolved: [Need(0, 5), Need(5, 5)]);
            using var feedback = JsonDocument.Parse(messages[^1].Content!);
            Assert.Equal("open_reference_count", feedback.RootElement.GetProperty("reasonCode").GetString());
            return Discovery(unresolved: [Need(0, 2)]);
        },
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            await context.AssertCompletedAsync(2, ct);
        });

    // Every stage shows and accepts short evidence handles; durable state, carried needs and the
    // published revision's source proofs keep the exact original source identity and hash.
    [PostgreSqlFact]
    public Task HandleCitationsPublishWithExactSourceProvenance() => RunScriptedAsync(
        ["The archive member validation and extraction passed an independent readback."],
        (call, messages) =>
        {
            using var input = JsonDocument.Parse(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
            Assert.Equal(["e1", "e2", "e3"], input.RootElement.GetProperty("evidence").EnumerateArray().Select(item => item.GetProperty("Ref").GetString()));
            switch (call)
            {
                case 1:
                    return Discovery(
                        routines: [new { operation = "Validate zebra archive", avoidedDiscovery = "Unsafe path discovery", evidenceRefs = new[] { "e1", "e2" }, unknowns = "", kind = "technique" }],
                        unresolved: [new { operation = "Inspect archive", evidenceRefs = new[] { "e1" }, missingEvidence = "Await independent readback" }]);
                case 2:
                    Assert.Equal(["e1", "e2"], input.RootElement.GetProperty("routine").GetProperty("EvidenceRefs").EnumerateArray().Select(item => item.GetString()));
                    return JsonSerializer.Serialize(new { candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example) }, evidenceRefs = new[] { "e1", "e2" }, readRequests = Array.Empty<object>() }, SkillContract.Json);
                default:
                    return JsonSerializer.Serialize(new { checks = SkillContractTests.ReviewChecks(), evidenceRefs = new[] { "e1" }, issues = Array.Empty<string>(), readRequests = Array.Empty<object>() });
            }
        },
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal("distill", (await context.JobAsync(ct)).Stage);
            Assert.True(await context.ScalarAsync<bool>("""
                SELECT j.state->'Routines'->0->'EvidenceRefs'=jsonb_build_array(m.id::text,t.id::text)
                  AND j.state->'Unresolved'->0->'EvidenceRefs'=jsonb_build_array(m.id::text)
                  AND c.unresolved->0->'EvidenceRefs'=jsonb_build_array(m.id::text)
                  AND c.open_sources @> jsonb_build_array(jsonb_build_object('Kind','message','Id',m.id))
                FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                JOIN skill_learning_scopes c ON c.scope_id=s.id JOIN messages m ON m.conversation_id=s.conversation_id
                JOIN tool_executions t ON t.conversation_id=s.conversation_id AND t.status='failed'
                WHERE s.conversation_id=@conversation
                """, ct));
            for (var stage = 0; stage < 3; stage++) Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(3, context.Plugin.Calls);
            Assert.Equal("done", (await context.JobAsync(ct)).Stage);
            // Exactly one proof per cited source: the message, with the hash of its original stored content, and the tool.
            Assert.Equal(1L, await context.ScalarAsync<long>("""
                SELECT count(*) FROM skill_revision_sources p JOIN skills k ON k.id=p.skill_id
                JOIN messages m ON m.id=p.source_id AND m.conversation_id=@conversation
                WHERE k.owner_user_id=@owner AND p.kind='message' AND p.available
                  AND p.content_hash=encode(sha256(convert_to(m.content,'UTF8')),'hex')
                """, ct));
            Assert.Equal(2L, await context.ScalarAsync<long>("SELECT count(*) FROM skill_revision_sources p JOIN skills k ON k.id=p.skill_id WHERE k.owner_user_id=@owner", ct));
        });

    // Production failure: a source UUID mis-copied by one character (d05d7025-… cited as 005d7025-…).
    // Near-miss identifiers are never guessed; the correction names the index and the valid handles.
    [PostgreSqlFact]
    public Task MisCopiedSourceIdentifierIsRejectedWithValidHandlesAndRecovers() => RunScriptedAsync(
        ["Archive readback observation one.", "Archive readback observation two."],
        (call, messages) =>
        {
            object Routine(params string[] refs) => new { operation = "Validate zebra archive", avoidedDiscovery = "Unsafe path discovery", evidenceRefs = refs, unknowns = "", kind = "technique" };
            if (call == 1) return Discovery(routines: [Routine("e1", "{miscopy1}")]);
            var feedback = messages[^1].Content!;
            using var parsed = JsonDocument.Parse(feedback);
            Assert.Equal("unknown_reference", parsed.RootElement.GetProperty("reasonCode").GetString());
            Assert.Equal("$.routines[0].evidenceRefs[1]", parsed.RootElement.GetProperty("path").GetString());
            Assert.Equal("e1 to e4", parsed.RootElement.GetProperty("validEvidenceRefs").GetString());
            Assert.Contains("e1 to e4", parsed.RootElement.GetProperty("reason").GetString());
            Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}-", feedback);
            return Discovery(routines: [Routine("e1", "e2", "e3", "e4")]);
        },
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(2, context.Plugin.Calls);
            Assert.Equal("distill", (await context.JobAsync(ct)).Stage);
            Assert.True(await context.ScalarAsync<bool>("""
                SELECT (SELECT array_agg(value ORDER BY value) FROM jsonb_array_elements_text(j.state->'Routines'->0->'EvidenceRefs'))
                  =(SELECT array_agg(id ORDER BY id) FROM (SELECT m.id::text AS id FROM messages m WHERE m.conversation_id=@conversation
                    UNION ALL SELECT t.id::text FROM tool_executions t WHERE t.conversation_id=@conversation) cited)
                FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id WHERE s.conversation_id=@conversation
                """, ct));
        });

    [PostgreSqlFact]
    public Task SourceReadByHandlePersistsTheExactSourceIdentity() => RunScriptedAsync(
        [new string('a', 20000)],
        (call, messages) =>
        {
            using var input = JsonDocument.Parse(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
            var evidence = input.RootElement.GetProperty("evidence")[0];
            Assert.Equal("e1", evidence.GetProperty("Ref").GetString());
            if (call == 1) return Discovery(reads: [new { sourceRef = "e1", offset = 8192 }]);
            Assert.Contains("[Original source fragment at Unicode offset 8192]", evidence.GetProperty("Content").GetString());
            Assert.Equal(1, input.RootElement.GetProperty("sourceReadsRemaining").GetInt32());
            return Discovery();
        },
        async (context, ct) =>
        {
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal("discovery", (await context.JobAsync(ct)).Stage);
            Assert.True(await context.ScalarAsync<bool>("""
                SELECT j.state->'Reads'=jsonb_build_array(jsonb_build_object('SourceRef',m.id::text,'Offset',8192))
                FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                JOIN messages m ON m.conversation_id=s.conversation_id WHERE s.conversation_id=@conversation
                """, ct));
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            await context.AssertCompletedAsync(2, ct);
        });

    // A failed tool call and its successful repeat after the window's messages: the evidence gate admits the window.
    // A learned skill of another conversation ("Learned"), published from one message there, its revision `age` old.
    private static async Task<StoredSkill> LearnedElsewhereAsync(ScriptedContext context, SkillDocument document, TimeSpan age, bool incubate, CancellationToken ct)
    {
        var other = Guid.NewGuid(); var message = Guid.NewGuid();
        const string text = "Measure the bars with getBoundingClientRect.";
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@other,@owner,@agent,'Learned');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@other,'user',@text);
            """, context.Connection))
        {
            seed.Parameters.AddWithValue("other", other); seed.Parameters.AddWithValue("owner", context.Owner);
            seed.Parameters.AddWithValue("agent", context.Agent); seed.Parameters.AddWithValue("message", message); seed.Parameters.AddWithValue("text", text);
            await seed.ExecuteNonQueryAsync(ct);
        }
        StoredSkill skill;
        await using (var transaction = await context.Connection.BeginTransactionAsync(ct))
        {
            skill = Assert.IsType<StoredSkill>(await context.Catalog.PublishAsync(context.Connection, transaction, context.Owner, context.Agent, document,
                [new("message", message, SkillContract.HashContent(text))], false, ct, incubate: incubate));
            await transaction.CommitAsync(ct);
        }
        await using var aged = new NpgsqlCommand("UPDATE skill_revisions SET created_at=clock_timestamp()-@age WHERE skill_id=@skill", context.Connection);
        aged.Parameters.AddWithValue("age", age); aged.Parameters.AddWithValue("skill", skill.Id);
        await aged.ExecuteNonQueryAsync(ct);
        return skill;
    }

    private static async Task ActiveWithoutPendingWindowAsync(ScriptedContext context, CancellationToken ct)
    {
        await context.ExecuteAsync("DELETE FROM skill_learning_jobs WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct);
        await context.Catalog.SetModeAsync(context.Owner, SkillMode.Active, ct);
    }

    // Round 14 wiring: a recurrence candidate of a Learning skill (the post-run pass's weaker match) is confirmed by one
    // call in a learning job of the candidate run's scope. Confirmed: a model recurrence that promotes the skill. Rejected:
    // the candidate is dropped and the skill keeps learning. Either way the question is asked once.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RecurrenceCandidatesAreConfirmedOnceByTheLearningProvider(bool performed) => RunScriptedAsync(
        ["Check why the bars are clipped."],
        (call, messages) =>
        {
            using var input = JsonDocument.Parse(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
            Assert.Equal(SkillContractTests.Example.Title, input.RootElement.GetProperty("skill").GetProperty("title").GetString());
            Assert.Equal(2, input.RootElement.GetProperty("evidence").GetArrayLength());
            return JsonSerializer.Serialize(new { reason = "The run listed the archive members before extracting.", sameTask = true, performed, evidenceRefs = performed ? new[] { "e2" } : [], readRequests = Array.Empty<object>() });
        },
        async (context, ct) =>
        {
            await ActiveWithoutPendingWindowAsync(context, ct);
            var skill = await LearnedElsewhereAsync(context, SkillContractTests.Example, TimeSpan.FromHours(7), incubate: true, ct);
            var run = await context.ScalarAsync<Guid>("SELECT id FROM runs WHERE conversation_id=@conversation", ct);
            Assert.True(await context.Outcomes.RecordRecurrenceAsync(context.Owner, skill.Id, SkillWindow.ForRun(run, context.Conversation, DateTimeOffset.UtcNow),
                "hindsight", 0.4, cancellationToken: ct, pending: true));
            var queue = new SkillCurationQueue(context.ConnectionString, context.Outcomes, context.Store);
            Assert.Equal(1, await queue.RunOwnerAsync(context.Owner, ct));
            Assert.Equal(0, await queue.RunOwnerAsync(context.Owner, ct));
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(1, context.Plugin.Calls);
            Assert.Equal("done", (await context.JobAsync(ct)).Stage);
            Assert.Equal(performed ? 1L : 0L, await context.ScalarAsync<long>(
                $"SELECT count(*) FROM skill_observations WHERE skill_id='{skill.Id}' AND kind='recurrence' AND confirmation='model'", ct));
            Assert.Equal(0L, await context.ScalarAsync<long>($"SELECT count(*) FROM skill_observations WHERE skill_id='{skill.Id}' AND confirmation='pending'", ct));
            Assert.Equal(performed ? "active" : "shadow", await context.ScalarAsync<string>($"SELECT status FROM skills WHERE id='{skill.Id}'", ct));
            Assert.Equal(performed ? 1L : 0L, await context.ScalarAsync<long>($"SELECT count(*) FROM skill_curator_events WHERE skill_id='{skill.Id}' AND action='promoted'", ct));
            Assert.Equal(0, await queue.RunOwnerAsync(context.Owner, ct));
        }, outcomes: true);

    // A candidate that cannot be decided does not hold back the skill's next one: a candidate without a run is dropped, and
    // so is one whose confirmation ended without a decision. Retry failed asks a failed confirmation again as a confirmation
    // (not as discovery of the other conversation's run).
    [PostgreSqlFact]
    public Task UndecidableRecurrenceCandidatesAreDroppedAndAFailedConfirmationRetriesAsOne() => RunScriptedAsync(
        ["Check why the bars are clipped."],
        (call, messages) =>
        {
            using var input = JsonDocument.Parse(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
            Assert.Equal(SkillContractTests.Example.Title, input.RootElement.GetProperty("skill").GetProperty("title").GetString());
            return JsonSerializer.Serialize(new { reason = "The run listed the archive members before extracting.", sameTask = true, performed = true, evidenceRefs = new[] { "e2" }, readRequests = Array.Empty<object>() });
        },
        async (context, ct) =>
        {
            await ActiveWithoutPendingWindowAsync(context, ct);
            var skill = await LearnedElsewhereAsync(context, SkillContractTests.Example, TimeSpan.FromHours(7), incubate: true, ct);
            var run = await context.ScalarAsync<Guid>("SELECT id FROM runs WHERE conversation_id=@conversation", ct);
            Assert.True(await context.Outcomes.RecordRecurrenceAsync(context.Owner, skill.Id, SkillWindow.ForRun(run, context.Conversation, DateTimeOffset.UtcNow),
                "hindsight", 0.4, cancellationToken: ct, pending: true));
            // The best candidate has no run to read.
            Assert.True(await context.Outcomes.RecordRecurrenceAsync(context.Owner, skill.Id, new("job:gone", context.Conversation, null, DateTimeOffset.UtcNow),
                "hindsight", 0.9, cancellationToken: ct, pending: true));
            var queue = new SkillCurationQueue(context.ConnectionString, context.Outcomes, context.Store);
            Assert.Equal(0, await queue.RunOwnerAsync(context.Owner, ct));
            Assert.Equal(1, await queue.RunOwnerAsync(context.Owner, ct));
            Assert.Equal(1L, await context.ScalarAsync<long>($"SELECT count(*) FROM skill_observations WHERE skill_id='{skill.Id}' AND confirmation='pending'", ct));

            // The confirmation fails for good: its candidate is dropped by the next pass, and the question is not asked again.
            await context.ExecuteAsync("UPDATE skill_learning_jobs SET stage='failed',failure_category='provider_unavailable' WHERE state->'Confirm' IS NOT NULL AND jsonb_typeof(state->'Confirm')='object'", ct);
            Assert.Equal(0, await queue.RunOwnerAsync(context.Owner, ct));
            Assert.Equal(0L, await context.ScalarAsync<long>($"SELECT count(*) FROM skill_observations WHERE skill_id='{skill.Id}' AND confirmation='pending'", ct));

            // Retry failed: the same confirmation, one call, and its decision is recorded.
            Assert.Equal(1, await context.Store.RetryAsync(context.Owner, null, ct));
            Assert.Equal("distill", (await context.JobAsync(ct)).Stage);
            Assert.Equal(SkillConfirmation.Recurrence, await context.ScalarAsync<string>("SELECT state->'Confirm'->>'Kind' FROM skill_learning_jobs WHERE stage='distill'", ct));
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(1, context.Plugin.Calls);
            Assert.Equal("active", await context.ScalarAsync<string>($"SELECT status FROM skills WHERE id='{skill.Id}'", ct));
        }, outcomes: true);

    // A near-duplicate pair the post-run pass reported gets one confirmation. A duplicate newer skill is retired as such
    // (Restore brings it back) and its wording becomes the keeper's aliases; a distinct pair is recorded and not asked again.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NearDuplicatePairsAreConfirmedOnceAndTheNewerRetiresRecoverably(bool duplicate) => RunScriptedAsync(
        ["Check why the bars are clipped."],
        (call, messages) =>
        {
            using var input = JsonDocument.Parse(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
            Assert.Equal(SkillContractTests.Example.Title, input.RootElement.GetProperty("kept").GetProperty("title").GetString());
            Assert.Equal("Inspect a zebra tarball before unpacking", input.RootElement.GetProperty("other").GetProperty("title").GetString());
            return JsonSerializer.Serialize(new { reason = "Both list members, then extract.", duplicate, readRequests = Array.Empty<object>() });
        },
        async (context, ct) =>
        {
            await ActiveWithoutPendingWindowAsync(context, ct);
            var keeper = await LearnedElsewhereAsync(context, SkillContractTests.Example, TimeSpan.FromDays(3), incubate: false, ct);
            var newer = await LearnedElsewhereAsync(context, SkillContractTests.Example with { Title = "Inspect a zebra tarball before unpacking" },
                TimeSpan.FromDays(1), incubate: false, ct);
            var (first, second) = keeper.Id.CompareTo(newer.Id) < 0 ? (keeper.Id, newer.Id) : (newer.Id, keeper.Id);
            await using (var reported = new NpgsqlCommand("""
                INSERT INTO skill_curator_events(id,owner_user_id,skill_id,action,reason) VALUES(gen_random_uuid(),@owner,@first,'duplicate',@reason)
                """, context.Connection))
            {
                reported.Parameters.AddWithValue("owner", context.Owner); reported.Parameters.AddWithValue("first", first);
                reported.Parameters.AddWithValue("reason", $"Near-duplicate of {second:D}; merge awaits confirmation.");
                await reported.ExecuteNonQueryAsync(ct);
            }
            var queue = new SkillCurationQueue(context.ConnectionString, context.Outcomes, context.Store);
            Assert.Equal(1, await queue.RunOwnerAsync(context.Owner, ct));
            await context.ExecuteAsync("UPDATE skill_learning_jobs SET available_at=clock_timestamp()", ct);
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            Assert.Equal(1, context.Plugin.Calls);
            Assert.Equal(duplicate ? "retired:duplicate" : "active:", await context.ScalarAsync<string>(
                $"SELECT status || ':' || COALESCE(retirement_reason,'') FROM skills WHERE id='{newer.Id}'", ct));
            Assert.Equal(duplicate ? "merged" : "distinct", await context.ScalarAsync<string>(
                $"SELECT action FROM skill_curator_events WHERE skill_id='{newer.Id}' AND action IN ('merged','distinct')", ct));
            Assert.Equal(duplicate, await context.ScalarAsync<long>($"SELECT count(*) FROM skill_aliases WHERE skill_id='{keeper.Id}'", ct) > 0);
            Assert.Empty(await context.Outcomes.UnresolvedDuplicatesAsync(context.Owner, cancellationToken: ct));
            Assert.Equal(0, await queue.RunOwnerAsync(context.Owner, ct));
            Assert.Equal(duplicate, await context.Catalog.RestoreUserSkillAsync(context.Owner, newer.Id, ct));
        }, outcomes: true);

    // A running turn that was given the newer skill keeps it, so the confirmed pair is asked again once that turn has ended.
    [PostgreSqlFact]
    public Task AConfirmedDuplicateHeldByARunningTurnIsAskedAgain() => RunScriptedAsync(
        ["Check why the bars are clipped."],
        (call, messages) => JsonSerializer.Serialize(new { reason = "Both list members, then extract.", duplicate = true, readRequests = Array.Empty<object>() }),
        async (context, ct) =>
        {
            await ActiveWithoutPendingWindowAsync(context, ct);
            var keeper = await LearnedElsewhereAsync(context, SkillContractTests.Example, TimeSpan.FromDays(3), incubate: false, ct);
            var newer = await LearnedElsewhereAsync(context, SkillContractTests.Example with { Title = "Inspect a zebra tarball before unpacking" },
                TimeSpan.FromDays(1), incubate: false, ct);
            var run = await context.ScalarAsync<Guid>("SELECT id FROM runs WHERE conversation_id=@conversation", ct);
            await using (var held = new NpgsqlCommand("""
                INSERT INTO skill_curator_events(id,owner_user_id,skill_id,action,reason) VALUES(gen_random_uuid(),@owner,@newer,'duplicate',@reason);
                UPDATE runs SET status='running',completed_at=NULL WHERE id=@run;
                INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,needed_run_id,status)
                    SELECT r.execution_scope_id,'held',@newer,1,(SELECT id FROM messages WHERE conversation_id=r.conversation_id LIMIT 1),r.id,r.id,'accepted'
                    FROM runs r WHERE r.id=@run;
                """, context.Connection))
            {
                held.Parameters.AddWithValue("owner", context.Owner); held.Parameters.AddWithValue("newer", newer.Id); held.Parameters.AddWithValue("run", run);
                held.Parameters.AddWithValue("reason", $"Near-duplicate of {keeper.Id:D}; merge awaits confirmation.");
                await held.ExecuteNonQueryAsync(ct);
            }
            var queue = new SkillCurationQueue(context.ConnectionString, context.Outcomes, context.Store);
            async Task AskAsync(string expected)
            {
                Assert.Equal(1, await queue.RunOwnerAsync(context.Owner, ct));
                await context.ExecuteAsync("UPDATE skill_learning_jobs SET available_at=clock_timestamp()", ct);
                Assert.True(await context.Worker.ProcessOneAsync(ct));
                Assert.Equal(expected, await context.ScalarAsync<string>($"SELECT status FROM skills WHERE id='{newer.Id}'", ct));
            }
            await AskAsync("active");
            await context.ExecuteAsync("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE conversation_id=@conversation", ct);
            await AskAsync("retired");
            Assert.Equal(2, context.Plugin.Calls);
            Assert.Equal(0, await queue.RunOwnerAsync(context.Owner, ct));
        }, outcomes: true);

    // The usage-review queue becomes one usage-review job per skill and pass: its queued learnable uses (a correction cites
    // the user's next message) and its unassisted occurrences with a failed step, each queued once.
    [PostgreSqlFact]
    public Task LearnableUsesAndFailedOccurrencesBecomeOneUsageReviewPerSkill() => RunScriptedAsync(
        ["Check why the bars are clipped."],
        (call, messages) => throw new InvalidOperationException("No call is made while queueing."),
        async (context, ct) =>
        {
            await ActiveWithoutPendingWindowAsync(context, ct);
            var skill = await LearnedElsewhereAsync(context, SkillContractTests.Example, TimeSpan.FromDays(2), incubate: false, ct);
            var run = await context.ScalarAsync<Guid>("SELECT id FROM runs WHERE conversation_id=@conversation", ct);
            // The user's next message, in a later run of the same conversation.
            var correction = Guid.NewGuid(); var later = Guid.NewGuid();
            await using (var next = new NpgsqlCommand("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at,completed_at)
                    VALUES(@later,@owner,@conversation,'succeeded',clock_timestamp()+interval '1 minute',clock_timestamp(),clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,role,content,run_sequence)
                    VALUES(@correction,@owner,@conversation,@later,'user','No, list it with the ./ prefix first.',0);
                """, context.Connection))
            {
                next.Parameters.AddWithValue("later", later); next.Parameters.AddWithValue("owner", context.Owner);
                next.Parameters.AddWithValue("conversation", context.Conversation); next.Parameters.AddWithValue("correction", correction);
                await next.ExecuteNonQueryAsync(ct);
            }
            var learnable = new SkillUsage(skill.Id, 1, SkillTrigger.Task, SkillWindow.ForRun(run, context.Conversation, DateTimeOffset.UtcNow), 0)
            { Triage = SkillUseTriage.Learnable, ReviewReason = "correction after use" };
            var use = await context.Outcomes.RecordUsageAsync(context.Owner, learnable, ct);
            Assert.NotNull(use);
            Assert.True(await context.Outcomes.RecordProcedureAsync(context.Owner, skill.Id, 1, SkillWindow.ForRun(later, context.Conversation, DateTimeOffset.UtcNow),
                0.8, false, 2, 1, ct));
            // The oldest one's run was rewound: with nothing to read, it holds back none of the others.
            var rewound = Guid.NewGuid();
            await using (var gone = new NpgsqlCommand("""
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@rewound,@owner,@agent,'Rewound');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at,completed_at)
                    VALUES(@rewound,@owner,@rewound,'succeeded',clock_timestamp()-interval '1 day',clock_timestamp()-interval '1 day',clock_timestamp()-interval '1 day');
                """, context.Connection))
            {
                gone.Parameters.AddWithValue("rewound", rewound); gone.Parameters.AddWithValue("owner", context.Owner); gone.Parameters.AddWithValue("agent", context.Agent);
                await gone.ExecuteNonQueryAsync(ct);
            }
            Assert.NotNull(await context.Outcomes.RecordUsageAsync(context.Owner,
                learnable with { Window = SkillWindow.ForRun(rewound, rewound, DateTimeOffset.UtcNow.AddDays(-1)) }, ct));
            await context.ExecuteAsync($"UPDATE skill_usage_reviews SET enqueued_at=clock_timestamp()-interval '1 day' WHERE use_id<>'{use}'", ct);
            var queue = new SkillCurationQueue(context.ConnectionString, context.Outcomes, context.Store);
            Assert.Equal(1, await queue.RunOwnerAsync(context.Owner, ct));
            var state = JsonSerializer.Deserialize<SkillLearningState>(await context.ScalarAsync<string>(
                "SELECT j.state::text FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id WHERE s.conversation_id=@conversation", ct))!;
            var usage = Assert.IsType<SkillUsageBatch>(state.Usage);
            Assert.Equal((skill.Id, 1), (usage.SkillId, usage.Revision));
            Assert.Equal(["correction", "failed_step"], usage.Uses.Select(item => item.Kind).Order());
            Assert.Contains(correction.ToString("D"), usage.Uses.Single(item => item.Kind == "correction").EvidenceRefs);
            Assert.Equal(new[] { run, later }.Order(), usage.Runs!.Order());
            Assert.All(usage.Uses.SelectMany(item => item.EvidenceRefs), reference => Assert.Contains(state.Sources, source => source.Id.ToString("D") == reference));
            Assert.Equal("reviewed", await context.ScalarAsync<string>($"SELECT status FROM skill_usage_reviews WHERE use_id='{use}'", ct));
            // A mode change ends the review before its call: the same items wait again, and the next pass asks about them.
            await context.Catalog.SetModeAsync(context.Owner, SkillMode.Shadow, ct);
            var ended = Assert.IsType<SkillLearningJob>(await context.Store.NextAsync(ct));
            await context.Store.SaveAsync(ended, "stale", ended.State, ct);
            Assert.Equal("queued", await context.ScalarAsync<string>($"SELECT status FROM skill_usage_reviews WHERE use_id='{use}'", ct));
            Assert.Equal(1, await queue.RunOwnerAsync(context.Owner, ct));
            Assert.Equal(1L, await context.ScalarAsync<long>("SELECT count(*) FROM skill_learning_jobs WHERE stage='distill' AND jsonb_array_length(state->'Usage'->'Uses')=2", ct));
            // Done or not, neither the use nor the occurrence is queued again.
            await context.ExecuteAsync("UPDATE skill_learning_jobs SET stage='done' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct);
            Assert.Equal(0, await queue.RunOwnerAsync(context.Owner, ct));
        }, outcomes: true);

    // skill_save marks the conversation's scope: its next window freezes at once, while the run is still going, with flag
    // "requested" and the note, and carries the last finished window, where the procedure usually was.
    [PostgreSqlFact]
    public Task ASkillRequestFreezesTheWindowAtOnceWithThePreviousWindowCarried() => RunScriptedAsync(
        ["Always list archive members before extracting."],
        (call, messages) => throw new InvalidOperationException("Freezing makes no call."),
        async (context, ct) =>
        {
            var previous = JsonSerializer.Deserialize<SkillLearningSource[]>(await context.ScalarAsync<string>(
                "SELECT j.state->>'Sources' FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id WHERE s.conversation_id=@conversation", ct))!;
            await context.ExecuteAsync("UPDATE skill_learning_jobs SET stage='done' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct);
            var run = Guid.NewGuid(); var request = Guid.NewGuid();
            await using (var running = new NpgsqlCommand("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,role,content,run_sequence)
                    VALUES(@request,@owner,@conversation,@run,'user','Make a skill of that.',0);
                """, context.Connection))
            {
                running.Parameters.AddWithValue("run", run); running.Parameters.AddWithValue("owner", context.Owner);
                running.Parameters.AddWithValue("conversation", context.Conversation); running.Parameters.AddWithValue("request", request);
                await running.ExecuteNonQueryAsync(ct);
            }
            // Without the request the running conversation's window waits.
            Assert.Null((await context.Store.SelectAsync(ct)).Job);
            Assert.True(await SkillLearningStore.RequestSkillAsync(context.ConnectionString, context.Owner, run, "Archive member check before extraction.", ct));
            var job = Assert.IsType<SkillLearningJob>((await context.Store.SelectAsync(ct)).Job);
            Assert.Equal(("requested", "Archive member check before extraction."), (job.State.Flag, job.State.Note));
            Assert.Contains(job.State.Sources, source => source.Id == request);
            Assert.All(previous.Where(source => !source.RelatedContext), source => Assert.Contains(job.State.Sources, item => item.Id == source.Id));
            Assert.Equal(0L, await context.ScalarAsync<long>(
                "SELECT count(*) FROM skill_learning_scopes c JOIN execution_scopes s ON s.id=c.scope_id WHERE s.conversation_id=@conversation AND c.requested_at IS NOT NULL", ct));
            // A subagent child (here a depth-2 member) of a multi-user binding without memory lookups is not learned from
            // either: its request is refused until the binding allows lookups.
            var (child, grandchild, member, childRun) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await using (var team = new NpgsqlCommand("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                    VALUES(@account,@owner,'Room account','test','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                        conversation_kind,native_scope_id,native_conversation_id,multi_user)
                    VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room',TRUE);
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Child'),(@grandchild,@owner,@agent,'Grandchild');
                INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title)
                    VALUES(@member,@owner,@conversation,@conversation,@child,'child-1','Child');
                INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,parent_member_id,depth,conversation_id,handle,title)
                    VALUES(gen_random_uuid(),@owner,@conversation,@child,@member,2,@grandchild,'grandchild-1','Grandchild');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@child_run,@owner,@grandchild,'running',clock_timestamp());
                """, context.Connection))
            {
                team.Parameters.AddWithValue("account", Guid.NewGuid()); team.Parameters.AddWithValue("owner", context.Owner);
                team.Parameters.AddWithValue("agent", context.Agent); team.Parameters.AddWithValue("conversation", context.Conversation);
                team.Parameters.AddWithValue("child", child); team.Parameters.AddWithValue("grandchild", grandchild);
                team.Parameters.AddWithValue("member", member); team.Parameters.AddWithValue("child_run", childRun);
                await team.ExecuteNonQueryAsync(ct);
            }
            Assert.False(await SkillLearningStore.RequestSkillAsync(context.ConnectionString, context.Owner, childRun, "From the child.", ct));
            await context.ExecuteAsync("UPDATE channel_bindings SET allow_memory_lookups=TRUE WHERE conversation_id=@conversation", ct);
            Assert.True(await SkillLearningStore.RequestSkillAsync(context.ConnectionString, context.Owner, childRun, "From the child.", ct));
            // With learning disabled, a request is refused and nothing is marked.
            await context.Catalog.SetModeAsync(context.Owner, SkillMode.Disabled, ct);
            Assert.False(await SkillLearningStore.RequestSkillAsync(context.ConnectionString, context.Owner, run, "Again.", ct));
        });

    private static async Task SeedErrorThenFixAsync(NpgsqlConnection connection, Guid owner, Guid agent, Guid conversation, CancellationToken ct)
    {
        await using var execution = new NpgsqlCommand("""
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at) VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
                provider_result_content,started_at,completed_at)
            VALUES(gen_random_uuid(),@owner,@agent,@conversation,@run,1,1,'archive-check',gen_random_uuid(),'exec','{}','tar -tvf archive.tar','failed',2,
                'tar: archive.tar: Cannot open',clock_timestamp()+interval '1 second',clock_timestamp()+interval '1 second'),
              (gen_random_uuid(),@owner,@agent,@conversation,@run,2,2,'archive-recheck',gen_random_uuid(),'exec','{}','tar -tvf ./archive.tar','succeeded',0,
                'all members beneath the destination',clock_timestamp()+interval '2 seconds',clock_timestamp()+interval '2 seconds');
            """, connection);
        execution.Parameters.AddWithValue("run", Guid.NewGuid()); execution.Parameters.AddWithValue("owner", owner);
        execution.Parameters.AddWithValue("agent", agent); execution.Parameters.AddWithValue("conversation", conversation);
        await execution.ExecuteNonQueryAsync(ct);
    }

    private static string Discovery(object[]? routines = null, object[]? unresolved = null, object[]? reads = null) => JsonSerializer.Serialize(new
    {
        routines = routines ?? [],
        unresolved = unresolved ?? [],
        capacityExceeded = false,
        readRequests = reads ?? []
    });

    private sealed class ScriptedContext(NpgsqlConnection connection, SkillLearningStore store, SkillStore catalog, SkillLearningWorker worker, ScriptedPlugin plugin, Guid owner, Guid agent, Guid conversation,
        string connectionString = "", SkillOutcomeStore? outcomes = null)
    {
        internal NpgsqlConnection Connection => connection;
        internal string ConnectionString => connectionString;
        internal SkillOutcomeStore Outcomes => outcomes!;
        internal Guid Conversation => conversation;
        internal SkillStore Catalog => catalog;
        internal SkillLearningStore Store => store;
        internal SkillLearningWorker Worker => worker;
        internal ScriptedPlugin Plugin => plugin;
        internal Guid Owner => owner;
        internal Guid Agent => agent;

        internal async Task ExecuteAsync(string sql, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            await command.ExecuteNonQueryAsync(ct);
        }

        internal async Task<T> ScalarAsync<T>(string sql, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("owner", owner);
            return Assert.IsType<T>(await command.ExecuteScalarAsync(ct));
        }

        internal Task MakeAvailableAsync(CancellationToken ct) => ExecuteAsync(
            "UPDATE skill_learning_jobs SET available_at=clock_timestamp() WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct);

        internal async Task<(string Stage, int Attempts, string? Failure, bool Deferred)> JobAsync(CancellationToken ct)
        {
            await using var command = new NpgsqlCommand("""
                SELECT stage,attempts,failure_category,available_at>clock_timestamp() FROM skill_learning_jobs
                WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)
                """, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            await using var reader = await command.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            var result = (reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3));
            Assert.False(await reader.ReadAsync(ct));
            return result;
        }

        internal async Task AssertCompletedAsync(int calls, CancellationToken ct)
        {
            var status = await store.GetStatusAsync(owner, agent, ct);
            Assert.Equal((1L, 0L, 0L, (long)calls), (status.Completed, status.Failed, status.Pending, status.Calls));
            Assert.Null(status.LastFailure);
            Assert.Equal(calls, plugin.Calls);
            Assert.Equal("done", (await JobAsync(ct)).Stage);
        }
    }

    // Seeds one conversation, freezes its first learning packet, then runs the scenario. "{sourceN}"
    // in scripted output is replaced with the Nth seeded message ID before validation, and
    // "{miscopyN}" with that ID after a one-character copy error in its first digit.
    private static async Task RunScriptedAsync(string[] messages, Func<int, IReadOnlyList<HarnessMessage>, string> respond,
        Func<ScriptedContext, CancellationToken, Task> scenario, OwnerWorkFence? ownerWork = null, bool errorThenFix = true, int auditSampleRate = 0,
        bool outcomes = false)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-scripted-{Guid.NewGuid():N}", "Skill scripted test");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid();
        var ids = messages.Select(_ => Guid.NewGuid()).ToArray();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill scripted','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill scripted');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                await seed.ExecuteNonQueryAsync(ct);
            }
            for (var index = 0; index < messages.Length; index++)
            {
                await using var insert = new NpgsqlCommand("INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@id,@owner,@conversation,'user',@content)", connection);
                insert.Parameters.AddWithValue("id", ids[index]); insert.Parameters.AddWithValue("owner", owner.Id); insert.Parameters.AddWithValue("conversation", conversation);
                insert.Parameters.AddWithValue("content", messages[index]);
                await insert.ExecuteNonQueryAsync(ct);
            }
            if (errorThenFix) await SeedErrorThenFixAsync(connection, owner.Id, agent, conversation, ct);
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await store.RequestHistoryAsync(owner.Id, agent, ct);
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, ct)) with
            { RequestTimeout = TimeSpan.FromSeconds(5) };
            string Bind(string text)
            {
                for (var index = ids.Length - 1; index >= 0; index--)
                {
                    var id = ids[index].ToString("D");
                    text = text.Replace($"{{source{index}}}", id, StringComparison.Ordinal)
                        .Replace($"{{miscopy{index}}}", (id[0] == '0' ? 'd' : '0') + id[1..], StringComparison.Ordinal);
                }
                return text;
            }
            var plugin = new ScriptedPlugin(provider.Type, (call, sent) => Bind(respond(call, sent)));
            var activity = new SkillProviderActivity();
            var outcomeStore = outcomes ? new SkillOutcomeStore(cs) : null;
            using var worker = new SkillLearningWorker(store, catalog, new Registry(provider), new ProviderAdapterCatalog([plugin]),
                new DatabaseInitializationReadiness(), new ServerRecoveryReadiness(), activity, NullLogger<SkillLearningWorker>.Instance,
                ownerWork: ownerWork, auditSampleRate: auditSampleRate, outcomes: outcomeStore);
            // Freeze the packet without generation, exactly as foreground pressure would defer it.
            using (activity.BeginForeground(provider)) Assert.True(await worker.ProcessOneAsync(ct));
            var context = new ScriptedContext(connection, store, catalog, worker, plugin, owner.Id, agent, conversation, cs, outcomeStore);
            await context.MakeAvailableAsync(ct);
            Assert.Equal(0, plugin.Calls);
            await scenario(context, ct);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class ScriptedPlugin(string providerType, Func<int, IReadOnlyList<HarnessMessage>, string> respond) : IProviderPlugin, IProviderPromptMetricsCapability, IProviderTextCompletionCapability, IProviderFunctionSubmissionCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(providerType, "Scripted learner", ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.FunctionSubmission, []);
        public int Calls { get; private set; }
        public Exception? MetadataFailure { get; set; }
        // Holds the generation request (as a slow provider does) until it returns.
        public Func<CancellationToken, Task>? Hold { get; set; }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => MetadataFailure is { } failure
            ? Task.FromException<ProviderMetadata>(failure)
            : Task.FromResult(new ProviderMetadata(new ProviderContextCapability(ProviderContextState.Available, 262144), new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice, CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Private function parameters must be counted.");
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessTextCompletionOptions options, CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken) => throw new InvalidOperationException("Private function submission is required.");
        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            var text = respond(++Calls, messages);
            if (Hold is { } hold) await hold(cancellationToken);
            return new HarnessTextCompletion(text, HarnessFinishReason.Completed, new(100, 30, 130),
                FunctionCall: new HarnessToolCall($"scripted-call-{Calls}", options.Function!.Name, text));
        }
    }

    private static async Task RunLearningAsync(bool candidate, int expectedCalls, bool switchMode = false, bool deliver = false, bool deferDuringCount = false, int incompleteCalls = 0, bool nullOutput = false, bool missingCall = false, bool capacityExceeded = false, string? repairStage = null, bool exhaustCorrections = false, bool rejectedFunction = false, int initialAttempts = 0, bool emptyArguments = false, bool deferDuringSettings = false)
    {
        var incomplete = incompleteCalls >= SkillLearningContract.MaxAttempts;
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-loop-{Guid.NewGuid():N}", "Skill loop test");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        var run = Guid.NewGuid(); var tool = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            // The window holds a request and the tool execution that shows the method's outcome (execution evidence is
            // required for a skill; SkillLearningWorker.AdmitRoutines).
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill loop','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill loop');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','Always list archive members before extracting; the validation passed an independent readback.');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at) VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp(),clock_timestamp());
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
                    provider_result_content,started_at,completed_at)
                VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'archive-check',gen_random_uuid(),'exec','{}','tar -tvf archive.tar','succeeded',0,
                    'all members beneath the destination',clock_timestamp()+interval '1 second',clock_timestamp()+interval '1 second');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                seed.Parameters.AddWithValue("run", run); seed.Parameters.AddWithValue("tool", tool);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await SeedErrorThenFixAsync(connection, owner.Id, agent, conversation, ct);
            await store.RequestHistoryAsync(owner.Id, agent, ct);
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config)
                .GetDefaultChatAsync(owner.Id, ct)) with
            { RequestTimeout = TimeSpan.FromSeconds(5) };
            var plugin = new LearningPlugin(provider.Type, candidate, message, tool, incompleteCalls, nullOutput, missingCall, capacityExceeded, repairStage, exhaustCorrections, rejectedFunction, emptyArguments);
            var activity = new SkillProviderActivity();
            IDisposable? foregroundDuringPreflight = null;
            var runtime = deferDuringSettings ? new PreflightRuntimeSettings(
                () => foregroundDuringPreflight = activity.BeginForeground(provider)) : null;
            using var worker = new SkillLearningWorker(store, catalog, new Registry(provider), new ProviderAdapterCatalog([plugin]),
                new DatabaseInitializationReadiness(), new ServerRecoveryReadiness(), activity, NullLogger<SkillLearningWorker>.Instance, runtime);
            using (var foreground = activity.BeginForeground(provider))
            {
                Assert.True(await worker.ProcessOneAsync(ct));
                Assert.Equal(0, plugin.Calls);
            }
            await using (var available = new NpgsqlCommand("UPDATE skill_learning_jobs SET available_at=clock_timestamp() WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection))
            { available.Parameters.AddWithValue("conversation", conversation); await available.ExecuteNonQueryAsync(ct); }
            if (deferDuringCount || deferDuringSettings)
            {
                if (deferDuringCount) plugin.OnCount = () => foregroundDuringPreflight = activity.BeginForeground(provider);
                try
                {
                    Assert.True(await worker.ProcessOneAsync(ct));
                    Assert.Equal(0, plugin.Calls);
                    await using var deferred = new NpgsqlCommand("""
                        SELECT j.attempts,j.stage,j.available_at>clock_timestamp(),c.status,c.prompt_tokens,c.completion_tokens,c.id
                        FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                        JOIN skill_learning_calls c ON c.job_id=j.id WHERE s.conversation_id=@conversation;
                        """, connection);
                    deferred.Parameters.AddWithValue("conversation", conversation);
                    Guid receipt;
                    await using (var reader = await deferred.ExecuteReaderAsync(ct))
                    {
                        Assert.True(await reader.ReadAsync(ct));
                        Assert.Equal(0, reader.GetInt32(0)); Assert.Equal("discovery", reader.GetString(1));
                        Assert.True(reader.GetBoolean(2)); Assert.Equal("deferred", reader.GetString(3));
                        Assert.Equal(0, reader.GetInt32(4)); Assert.Equal(0, reader.GetInt32(5));
                        receipt = reader.GetGuid(6);
                    }
                    Assert.False(await worker.ProcessOneAsync(ct));
                    // Lost-ack replay cannot refund a second time or change the deadline.
                    await using var jobRead = new NpgsqlCommand("UPDATE skill_learning_jobs SET available_at=clock_timestamp() WHERE id=(SELECT job_id FROM skill_learning_calls WHERE id=@receipt)", connection);
                    jobRead.Parameters.AddWithValue("receipt", receipt); await jobRead.ExecuteNonQueryAsync(ct);
                    var job = (await store.NextAsync(ct))!;
                    await store.DeferUndispatchedAsync(job, receipt, ct);
                    Assert.NotNull(await store.NextAsync(ct));
                }
                finally { plugin.OnCount = null; runtime?.Disable(); foregroundDuringPreflight?.Dispose(); }
            }
            if (initialAttempts > 0)
            {
                await using var spent = new NpgsqlCommand("UPDATE skill_learning_jobs SET attempts=@attempts WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection);
                spent.Parameters.AddWithValue("attempts", initialAttempts);
                spent.Parameters.AddWithValue("conversation", conversation);
                await spent.ExecuteNonQueryAsync(ct);
            }
            async Task<(long Pending, long Stale)> PendingAndStaleAsync()
            {
                var now = await store.GetStatusAsync(owner.Id, agent, ct);
                return (now.Pending, now.Stale);
            }
            for (var stage = 0; stage < (candidate ? 4 : 1); stage++)
            {
                if (switchMode && stage == 3) await catalog.SetModeAsync(owner.Id, SkillMode.Active, ct);
                Assert.True(await worker.ProcessOneAsync(ct));
            }
            if (switchMode)
            {
                Assert.Equal(3, plugin.Calls);
                Assert.Empty(await catalog.SearchForLearningAsync(owner.Id, agent, "zebra archive", ct));
                var restarted = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
                Assert.Equal(("discovery", "active", 0), (restarted.Stage, restarted.Mode, restarted.Attempts));
                Assert.Null(restarted.State.Candidate);
                Assert.Empty(restarted.State.Routines);
                Assert.Equal(4, restarted.State.Sources.Length); // The request and its three tool executions.
                Assert.Equal((1L, 0L), await PendingAndStaleAsync());
                for (var stage = 0; stage < 4; stage++) Assert.True(await worker.ProcessOneAsync(ct));
                Assert.Null(await store.NextAsync(ct));
            }
            Assert.Equal(expectedCalls, plugin.Calls);
            var status = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal(incomplete || nullOutput || missingCall || capacityExceeded || exhaustCorrections ? 0 : 1, status.Completed);
            Assert.Equal(incomplete || nullOutput || missingCall || capacityExceeded || exhaustCorrections ? 1 : 0, status.Failed);
            Assert.Equal(0, status.Stale);
            if (incomplete || nullOutput || missingCall || capacityExceeded)
            {
                Assert.Equal(capacityExceeded ? "capacity_exceeded; stage=discovery; path=$.capacityExceeded; reason=capacity_exceeded" : missingCall ? "invalid_response:missing_call" : incomplete ? "invalid_response:incomplete:output_limit; stage=discovery; path=$; reason=contract_violation" : "invalid_response:invalid_schema; stage=discovery; path=$; reason=expected_object", status.LastFailure);
                Assert.Equal(30 * expectedCalls, status.CompletionTokens);
                Assert.Equal(0, status.UnknownUsageCalls);
                Assert.False(await worker.ProcessOneAsync(ct));
                Assert.Equal(expectedCalls, plugin.Calls);
            }
            if (exhaustCorrections)
            {
                Assert.StartsWith("invalid_response:invalid_schema", status.LastFailure);
                Assert.False(await worker.ProcessOneAsync(ct));
                Assert.Equal(3 - initialAttempts, plugin.Calls);
            }
            Assert.Equal(0, status.Pending);
            Assert.Equal(expectedCalls, status.Calls);
            Assert.Equal(expectedCalls * 100, status.PromptTokens);
            // Published under the stamp of the mode it was learned in: inert in Shadow; in Active a new skill incubates (shadow,
            // not delivered) until it recurs in an independent window or the owner activates it.
            Assert.Empty(await catalog.LookupAsync(owner.Id, agent, "zebra archive", ct));
            if (switchMode)
            {
                var incubating = Assert.Single(await catalog.SearchForLearningAsync(owner.Id, agent, "zebra archive", ct));
                Assert.Equal("shadow", incubating.Status);
                Assert.Equal(SkillActivationOutcome.Activated, await catalog.ActivateAsync(owner.Id, agent, incubating.Id, incubating.Revision, ct));
                Assert.Equal("active", Assert.Single(await catalog.LookupAsync(owner.Id, agent, "zebra archive", ct)).Status);
            }
            var related = await catalog.SearchForLearningAsync(owner.Id, agent, "zebra archive", ct);
            Assert.Equal(candidate ? 1 : 0, related.Count);
            await using var verify = new NpgsqlCommand("SELECT state->'Candidate',published_count,jsonb_array_length(state->'Sources') FROM skill_learning_jobs WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection);
            verify.Parameters.AddWithValue("conversation", conversation);
            await using (var reader = await verify.ExecuteReaderAsync(ct))
            {
                Assert.True(await reader.ReadAsync(ct));
                Assert.Equal("null", reader.GetString(0));
                Assert.Equal(candidate ? 1 : 0, reader.GetInt32(1));
                if (capacityExceeded) Assert.Equal(4, reader.GetInt32(2)); // The frozen request and its three tool executions.
            }
            if (deliver)
            {
                var learned = Assert.Single(related);
                Assert.Equal("shadow", learned.Status);
                Assert.Equal(plugin.ReviewedBody, learned.Body);
                await catalog.SetModeAsync(owner.Id, SkillMode.Active, ct);
                Assert.Empty(await catalog.LookupAsync(owner.Id, agent, "zebra archive", ct));
                Assert.Equal(SkillActivationOutcome.Activated,
                    await catalog.ActivateAsync(owner.Id, agent, learned.Id, learned.Revision, ct));
                var selected = Assert.Single(await catalog.LookupAsync(owner.Id, agent, "zebra archive", ct));
                Assert.Equal(learned.ContentHash, selected.ContentHash);
                Assert.Equal(plugin.ReviewedBody, selected.Body);
                var nextConversation = Guid.NewGuid(); var nextRun = Guid.NewGuid(); var anchor = Guid.NewGuid();
                const string task = "Validate a different zebra archive";
                await using (var nextTask = new NpgsqlCommand("""
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Subsequent task');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                      VALUES(@anchor,@owner,@conversation,@run,0,'user',@task);
                    """, connection))
                {
                    nextTask.Parameters.AddWithValue("conversation", nextConversation); nextTask.Parameters.AddWithValue("owner", owner.Id);
                    nextTask.Parameters.AddWithValue("agent", agent); nextTask.Parameters.AddWithValue("run", nextRun);
                    nextTask.Parameters.AddWithValue("anchor", anchor); nextTask.Parameters.AddWithValue("task", task);
                    await nextTask.ExecuteNonQueryAsync(ct);
                }
                var claim = new RunWorker.RunClaim(nextRun, owner.Id, nextConversation, provider.Id, provider.Name, provider.Type,
                    provider.BaseUrl, provider.Model, null, provider.RequestTimeout);
                var context = await SkillContextSession.CreateAsync(cs, catalog, claim, provider, agent, null, task, ct);
                var prepared = await context.PrepareAsync([HarnessMessage.User(task).WithSource(anchor)], null, ct);
                var outgoing = await context.SubmitAsync(prepared, ct);
                var guidance = Assert.Single(outgoing, item => item.Skill is not null);
                Assert.Equal(learned.Id, guidance.Skill!.SkillId);
                Assert.Equal(learned.Revision, guidance.Skill.Revision);
                Assert.Equal(SkillContextSession.Render(selected), guidance.Content);
                Assert.EndsWith(plugin.ReviewedBody!, guidance.Content!);
                await context.AcceptAsync(ct);
                Assert.Equal(3, plugin.Calls); // Retrieval/context delivery performed no generation.
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class PreflightRuntimeSettings(Action callback) : IRuntimeSettingsAccessor
    {
        private Action? pending = callback;
        internal void Disable() => pending = null;
        public async Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            // Model the independently awaited store boundary, not just a sync getter.
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            pending?.Invoke();
            return await new StaticRuntimeSettingsAccessor(16).GetAsync(cancellationToken);
        }
    }

    // Without a usable learning provider nothing is frozen and nothing fails: evidence and queued history wait,
    // the status says how much history is queued, and learning starts by itself once a provider is selected.
    [PostgreSqlFact]
    public async Task LearningWaitsForAUsableProviderInsteadOfFailing()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-no-provider-{Guid.NewGuid():N}", "Skill no provider test");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill waiting','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill waiting');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(gen_random_uuid(),@owner,@conversation,'user','Inspect the archive before unpacking it');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                await seed.ExecuteNonQueryAsync(ct);
            }
            await SeedErrorThenFixAsync(connection, owner.Id, agent, conversation, ct);
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            Assert.Equal(1, await store.RequestHistoryAsync(owner.Id, agent, ct));
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, ct));
            var plugin = new ScriptedPlugin(provider.Type, (_, _) => Discovery());
            ProviderConfig? selected = null;
            var activity = new SkillProviderActivity();
            // Removed after selection chose the job, before the job's own read of the provider.
            var removedAfterSelection = false;
            var reads = 0;
            using var worker = new SkillLearningWorker(store, catalog,
                new SwitchableRegistry(() => removedAfterSelection && reads++ > 0 ? null : selected), new ProviderAdapterCatalog([plugin]),
                new DatabaseInitializationReadiness(), new ServerRecoveryReadiness(), activity, NullLogger<SkillLearningWorker>.Instance);
            async Task<long> JobsAsync()
            {
                await using var count = new NpgsqlCommand("SELECT count(*) FROM skill_learning_jobs WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection);
                count.Parameters.AddWithValue("conversation", conversation);
                return (long)(await count.ExecuteScalarAsync(ct))!;
            }

            Assert.False(await worker.ProcessOneAsync(ct));
            Assert.Equal(0, await JobsAsync());
            var waiting = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal((0L, 0L, 1L), (waiting.Pending, waiting.Failed, waiting.Waiting));
            Assert.Null(waiting.LastFailure);

            // A disabled provider is as unusable as none.
            selected = provider with { Enabled = false };
            Assert.False(await worker.ProcessOneAsync(ct));
            Assert.Equal(0, await JobsAsync());

            // Selected: the queued history is frozen (foreground pressure defers its generation here).
            selected = provider;
            using (activity.BeginForeground(provider)) Assert.True(await worker.ProcessOneAsync(ct));
            Assert.Equal(1, await JobsAsync());
            // In progress and waiting are disjoint.
            var frozen = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal((1L, 0L), (frozen.Pending, frozen.Waiting));

            // Removed again while that job waits: it stays pending, uncharged, and runs when a provider returns.
            selected = null;
            await using (var ready = new NpgsqlCommand("UPDATE skill_learning_jobs SET available_at=clock_timestamp()", connection)) await ready.ExecuteNonQueryAsync(ct);
            Assert.False(await worker.ProcessOneAsync(ct));
            var held = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal((1L, 0L, 0L), (held.Pending, held.Failed, held.Calls));
            selected = provider; removedAfterSelection = true;
            Assert.True(await worker.ProcessOneAsync(ct));
            var raced = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal((1L, 0L, 0L), (raced.Pending, raced.Failed, raced.Calls));
            Assert.Null(raced.LastFailure);
            removedAfterSelection = false;
            await using (var ready = new NpgsqlCommand("UPDATE skill_learning_jobs SET available_at=clock_timestamp()", connection)) await ready.ExecuteNonQueryAsync(ct);
            Assert.True(await worker.ProcessOneAsync(ct));
            Assert.Equal(1, plugin.Calls);
            var done = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal((0L, 1L, 0L), (done.Pending, done.Completed, done.Failed));

            // Read to its end: nothing waits until the conversation gains new evidence.
            Assert.Equal(0, done.Waiting);
            await using (var later = new NpgsqlCommand("INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(gen_random_uuid(),@owner,@conversation,'user','Now compare the checksums')", connection))
            {
                later.Parameters.AddWithValue("owner", owner.Id); later.Parameters.AddWithValue("conversation", conversation);
                await later.ExecuteNonQueryAsync(ct);
            }
            Assert.Equal(1, (await store.GetStatusAsync(owner.Id, agent, ct)).Waiting);
            // Disabled, the worker visits nothing, so nothing is waiting to be read; Shadow again, it waits again.
            await catalog.SetModeAsync(owner.Id, SkillMode.Disabled, ct);
            Assert.Equal(0, (await store.GetStatusAsync(owner.Id, agent, ct)).Waiting);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            Assert.Equal(1, (await store.GetStatusAsync(owner.Id, agent, ct)).Waiting);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class SwitchableRegistry(Func<ProviderConfig?> learning) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult(learning());
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult(learning());
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult(learning());
        public Task<ProviderConfig?> GetDefaultEmbeddingAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultSkillLearningAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult(learning());
    }

    // While TensorFold reports load, learning defers like foreground pressure does:
    // no call receipt, no consumed attempt, rechecked after the gate's delay.
    [PostgreSqlFact]
    public async Task TensorFoldLoadDefersLearningWithoutACallAndIdleLoadResumesIt()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-load-{Guid.NewGuid():N}", "Skill load test");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill load','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill load');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','The archive member validation and extraction passed an independent readback.');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                await seed.ExecuteNonQueryAsync(ct);
            }
            await SeedErrorThenFixAsync(connection, owner.Id, agent, conversation, ct);
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await store.RequestHistoryAsync(owner.Id, agent, ct);
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, ct)) with
            { Type = ProviderTypes.TensorFold, BaseUrl = new Uri("http://tensorfold.invalid/v1/"), RequestTimeout = TimeSpan.FromSeconds(5) };
            var plugin = new LearningPlugin(provider.Type, false, message, Guid.Empty, 0, false, false, false, null, false, false, false);
            var snapshot = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_running":1,"requests_waiting":0}}""";
            var clock = new TensorFoldServerStatsTests.ManualClock();
            var stats = new TensorFoldServerStatsTests.Handler(_ => TensorFoldServerStatsTests.Json(snapshot));
            var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(stats,
                NullLogger<TensorFoldServerStatsReader>.Instance, clock), NullLogger<BackgroundProviderLoadGate>.Instance, clock);
            using var worker = new SkillLearningWorker(store, catalog, new Registry(provider), new ProviderAdapterCatalog([plugin]),
                new DatabaseInitializationReadiness(), new ServerRecoveryReadiness(), new SkillProviderActivity(),
                NullLogger<SkillLearningWorker>.Instance, loadGate: gate);

            Assert.True(await worker.ProcessOneAsync(ct));
            Assert.Equal(0, plugin.Calls);
            await using (var deferred = new NpgsqlCommand("""
                SELECT j.attempts,j.available_at>clock_timestamp()+interval '20 seconds',
                    (SELECT count(*) FROM skill_learning_calls c WHERE c.job_id=j.id)
                FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id WHERE s.conversation_id=@conversation;
                """, connection))
            {
                deferred.Parameters.AddWithValue("conversation", conversation);
                await using var reader = await deferred.ExecuteReaderAsync(ct);
                Assert.True(await reader.ReadAsync(ct));
                Assert.Equal(0, reader.GetInt32(0));
                Assert.True(reader.GetBoolean(1));
                Assert.Equal(0, reader.GetInt64(2));
                Assert.False(await reader.ReadAsync(ct));
            }
            Assert.Equal(["/v1/stats"], stats.Paths);

            await using (var available = new NpgsqlCommand("UPDATE skill_learning_jobs SET available_at=clock_timestamp() WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection))
            { available.Parameters.AddWithValue("conversation", conversation); await available.ExecuteNonQueryAsync(ct); }
            snapshot = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_running":0,"requests_waiting":0}}""";
            clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
            Assert.True(await worker.ProcessOneAsync(ct));
            Assert.Equal(1, plugin.Calls);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // Steering and steer wakes lock the run's user message, then take the conversation's key
    // share in its BEFORE UPDATE trigger, while publication holds the conversation fence
    // (FOR UPDATE). Publication must never then wait on that message: the writer here holds the
    // source row before publication starts and updates it afterwards (40P01 if publication waits).
    [PostgreSqlFact]
    public async Task PublicationAndAConcurrentSourceWriterDoNotDeadlock()
    {
        await RunPublishStageAsync(async (context, ct) =>
        {
            await using var writer = new NpgsqlConnection(context.ConnectionString);
            await writer.OpenAsync(ct);
            await using var writerTransaction = await writer.BeginTransactionAsync(ct);
            await using (var hold = new NpgsqlCommand(
                "SELECT 1 FROM messages WHERE id=@message FOR NO KEY UPDATE", writer, writerTransaction))
            {
                hold.Parameters.AddWithValue("message", context.Message);
                Assert.Equal(1, await hold.ExecuteScalarAsync(ct));
            }
            var publication = context.Worker.ProcessOneAsync(ct);
            await using var monitor = new NpgsqlConnection(context.ConnectionString);
            await monitor.OpenAsync(ct);
            await using (var waiting = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name=@application
                    AND wait_event_type='Lock' AND @writer=ANY(pg_blocking_pids(pid)));
                """, monitor))
            {
                waiting.Parameters.AddWithValue("application", context.Application);
                waiting.Parameters.AddWithValue("writer", writer.ProcessID);
                // Either publication returned without waiting, or it waits on the writer's row.
                while (!publication.IsCompleted && await waiting.ExecuteScalarAsync(ct) is not true)
                    await Task.Delay(10, ct);
            }
            await using (var steer = new NpgsqlCommand(
                "UPDATE messages SET content=content || ' Steered.' WHERE id=@message", writer, writerTransaction))
            {
                steer.Parameters.AddWithValue("message", context.Message);
                Assert.Equal(1, await steer.ExecuteNonQueryAsync(ct));
            }
            await writerTransaction.CommitAsync(ct);
            Assert.True(await publication);
            // Nothing was published from evidence a writer held; the edit then made the job stale.
            var (stage, _, failure, _) = await context.JobAsync(ct);
            Assert.Equal(("stale", "source_changed"), (stage, failure));
            Assert.Equal(0, await context.ScalarAsync<int>(
                "SELECT published_count FROM skill_learning_jobs WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct));
            Assert.Empty(await context.Catalog.SearchForLearningAsync(context.Owner, context.Agent, "zebra archive", ct));
        });
    }

    // A job that went stale after it was selected for publication publishes nothing: the stage is
    // checked under the job lock, and the job keeps its stale state.
    [PostgreSqlFact]
    public async Task PublicationChecksTheJobStageUnderItsLock()
    {
        await RunPublishStageAsync(async (context, ct) =>
        {
            var job = Assert.IsType<SkillLearningJob>(await context.Store.NextAsync(ct));
            Assert.Equal("publish", job.Stage);
            await context.ExecuteAsync("""
                UPDATE skill_learning_jobs SET stage='stale',failure_category='source_changed'
                WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)
                """, ct);
            await context.Store.PublishAsync(job, ct);
            Assert.Equal("stale", (await context.JobAsync(ct)).Stage);
            Assert.Empty(await context.Catalog.SearchForLearningAsync(context.Owner, context.Agent, "zebra archive", ct));
        });
    }

    // A held failure whose evidence later changes is still retryable: the source trigger relabels every job that cites
    // the source as source_changed, a failed one included, and Retry failed must not pass those over. The retried job
    // finds its frozen hash outdated and becomes stale as source_changed, so the changed-packet reconciliation reads the
    // window again at its current content instead of the evidence being skipped for good.
    [PostgreSqlFact]
    public async Task ARetriedFailureWhoseSourceChangedIsReadAgainAtItsCurrentContent()
    {
        await RunPublishStageAsync(async (context, ct) =>
        {
            await context.ExecuteAsync("""
                UPDATE skill_learning_jobs SET stage='failed',attempts=3,
                    failure_category='invalid_response:candidate_mismatch; stage=distill; path=$; reason=contract_violation'
                WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)
                """, ct);
            await context.ExecuteAsync("UPDATE messages SET content=content || ' Corrected.' WHERE conversation_id=@conversation", ct);
            Assert.Equal(1, await context.Store.RetryAsync(context.Owner, context.Agent, ct));
            var retried = await context.JobAsync(ct);
            Assert.Equal(("discovery", 0), (retried.Stage, retried.Attempts));
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            var (stage, _, failure, _) = await context.JobAsync(ct);
            Assert.Equal(("stale", "source_changed"), (stage, failure));
            var calls = await context.ScalarAsync<long>("SELECT count(*) FROM skill_learning_calls", ct);
            Assert.True(await context.Worker.ProcessOneAsync(ct));
            (stage, _, failure, _) = await context.JobAsync(ct);
            Assert.Equal(("distill", (string?)null), (stage, failure));
            Assert.Equal(calls + 1, await context.ScalarAsync<long>("SELECT count(*) FROM skill_learning_calls", ct));
        });
    }

    private sealed class PublishContext(string connectionString, string application, NpgsqlConnection connection,
        SkillStore catalog, SkillLearningStore store, SkillLearningWorker worker, Guid owner, Guid agent, Guid conversation, Guid message)
    {
        internal string ConnectionString => connectionString;
        internal string Application => application;
        internal SkillStore Catalog => catalog;
        internal SkillLearningStore Store => store;
        internal SkillLearningWorker Worker => worker;
        internal Guid Owner => owner;
        internal Guid Agent => agent;
        internal Guid Message => message;

        internal async Task ExecuteAsync(string sql, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            await command.ExecuteNonQueryAsync(ct);
        }

        internal async Task<T> ScalarAsync<T>(string sql, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            return Assert.IsType<T>(await command.ExecuteScalarAsync(ct));
        }

        internal async Task<(string Stage, int Attempts, string? Failure, bool Deferred)> JobAsync(CancellationToken ct)
        {
            await using var command = new NpgsqlCommand("""
                SELECT stage,attempts,failure_category,available_at>clock_timestamp() FROM skill_learning_jobs
                WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)
                """, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            await using var reader = await command.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            var result = (reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3));
            Assert.False(await reader.ReadAsync(ct));
            return result;
        }
    }

    // Runs discovery, distillation and review with the mocked learner, leaving one shadow candidate
    // at the publish stage; the store's connections carry a distinct application name.
    private static async Task RunPublishStageAsync(Func<PublishContext, CancellationToken, Task> scenario)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var identity = $"skill-publish-{Guid.NewGuid():N}";
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, identity, "Skill publish test"));
        var application = $"skill-publish-{Guid.NewGuid():N}";
        var config = PostgresTestSupport.Configuration(new NpgsqlConnectionStringBuilder(cs) { ApplicationName = application }.ConnectionString,
            identity, "Skill publish test");
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid(); var tool = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill publish','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill publish');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','Always list archive members before extracting; the validation passed an independent readback.');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at) VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp(),clock_timestamp());
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
                    provider_result_content,started_at,completed_at)
                VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'archive-check',gen_random_uuid(),'exec','{}','tar -tvf archive.tar','succeeded',0,
                    'all members beneath the destination',clock_timestamp()+interval '1 second',clock_timestamp()+interval '1 second');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                seed.Parameters.AddWithValue("run", Guid.NewGuid()); seed.Parameters.AddWithValue("tool", tool);
                await seed.ExecuteNonQueryAsync(ct);
            }
            await SeedErrorThenFixAsync(connection, owner.Id, agent, conversation, ct);
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await store.RequestHistoryAsync(owner.Id, agent, ct);
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, ct)) with
            { RequestTimeout = TimeSpan.FromSeconds(5) };
            var plugin = new LearningPlugin(provider.Type, true, message, tool, 0, false, false, false, null, false, false, false);
            var activity = new SkillProviderActivity();
            using var worker = new SkillLearningWorker(store, catalog, new Registry(provider), new ProviderAdapterCatalog([plugin]),
                new DatabaseInitializationReadiness(), new ServerRecoveryReadiness(), activity, NullLogger<SkillLearningWorker>.Instance);
            using (activity.BeginForeground(provider)) Assert.True(await worker.ProcessOneAsync(ct));
            var context = new PublishContext(cs, application, connection, catalog, store, worker, owner.Id, agent, conversation, message);
            await context.ExecuteAsync("UPDATE skill_learning_jobs SET available_at=clock_timestamp() WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", ct);
            for (var stage = 0; stage < 3; stage++) Assert.True(await worker.ProcessOneAsync(ct));
            Assert.Equal(3, plugin.Calls);
            Assert.Equal("publish", (await context.JobAsync(ct)).Stage);
            await scenario(context, ct);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class Registry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultEmbeddingAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) => throw new InvalidOperationException("Skill learning must use the goal-ledger provider.");
        public Task<ProviderConfig?> GetDefaultSkillLearningAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
    }
    private sealed class LearningPlugin(string providerType, bool candidate, Guid source, Guid tool, int incompleteCalls, bool nullOutput, bool missingCall, bool capacityExceeded, string? repairStage, bool exhaustCorrections, bool rejectedFunction, bool emptyArguments) : IProviderPlugin, IProviderPromptMetricsCapability, IProviderTextCompletionCapability, IProviderFunctionSubmissionCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(providerType, "Mock learner", ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.FunctionSubmission, []);
        public int Calls { get; private set; }
        public Action? OnCount { get; set; }
        public string? ReviewedBody { get; private set; }
        private HarnessFunctionDefinition? countedFunction;
        private IReadOnlyList<HarnessMessage>? countedMessages;
        private int correctionCalls;
        private CancellationToken? correctionDeadline;
        private string InvalidSubmission => emptyArguments ? "" : "{\"readRequests\":[]}";
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(new ProviderMetadata(new ProviderContextCapability(ProviderContextState.Available, 32768), new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice, CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Private function parameters must be counted.");
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Null(options.JsonSchema);
            countedFunction = Assert.IsType<HarnessFunctionDefinition>(options.Function);
            countedMessages = messages;
            OnCount?.Invoke();
            return Task.FromResult(100);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken) => throw new InvalidOperationException("Private function submission is required.");
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Null(options.JsonSchema);
            Assert.NotNull(options.Function);
            Assert.Same(countedFunction, options.Function);
            Assert.Same(countedMessages, messages);
            Assert.False(options.EnableThinking);
            Assert.Equal(SkillLearningContract.CompletionTokens, maxCompletionTokens);
            if (missingCall) throw new ProviderFunctionSubmissionException("Mock learner", "missing_call", new(100, 30, 130));
            if (nullOutput) return Task.FromResult(new HarnessTextCompletion("null", HarnessFinishReason.Completed, new(100, 30, 130)));
            if (incompleteCalls > 0)
            {
                var user = Assert.Single(messages, message => message.Kind == HarnessMessageKind.User).Content!;
                Assert.Equal(Calls > 1, user.EndsWith(SkillLearningWorker.OutputLimitNotice, StringComparison.Ordinal));
                if (Calls <= incompleteCalls) return Task.FromResult(new HarnessTextCompletion("{\"routines\":[]   ", HarnessFinishReason.OutputLimit, new(100, 30, 130)));
            }
            if (options.Function.Name == repairStage)
            {
                if (correctionDeadline is { } previousDeadline) Assert.Equal(previousDeadline, cancellationToken);
                else correctionDeadline = cancellationToken;
                if (correctionCalls++ > 0)
                {
                    Assert.Equal(1, messages.Count(message => message.Kind == HarnessMessageKind.User));
                    var result = messages[^1];
                    Assert.Equal(HarnessMessageKind.ToolResult, result.Kind);
                    var assistant = messages[^2];
                    Assert.Equal(HarnessMessageKind.Assistant, assistant.Kind);
                    var previous = Assert.Single(assistant.ToolCalls);
                    Assert.Equal(previous.CallId, result.ToolCallId);
                    Assert.Equal(repairStage, previous.Name);
                    Assert.Equal(emptyArguments ? "{}" : InvalidSubmission, previous.ArgumentsJson);
                    Assert.Contains(rejectedFunction ? "unexpected_call" : emptyArguments ? "invalid_json" : "invalid_schema", result.Content);
                    Assert.Contains("no learning state was changed", result.Content);
                }
                if (correctionCalls == 1 && rejectedFunction)
                    throw new ProviderFunctionSubmissionException("Mock learner", "unexpected_call", new(100, 30, 130),
                        receivedCalls: [new HarnessToolCall("reused-call-id", options.Function.Name, InvalidSubmission)]);
                if (correctionCalls == 1 || exhaustCorrections)
                    return Task.FromResult(new HarnessTextCompletion(InvalidSubmission, HarnessFinishReason.Completed,
                        new(100, 30, 130), FunctionCall: new HarnessToolCall("reused-call-id", options.Function.Name, InvalidSubmission)));
            }
            string text;
            switch (options.Function.Name)
            {
                case "submit_skill_discovery":
                    text = JsonSerializer.Serialize(new { routines = candidate ? new[] { new { operation = "Validate zebra archive", avoidedDiscovery = "Unsafe path discovery", evidenceRefs = new[] { source.ToString("D"), tool.ToString("D") }, unknowns = "", kind = "technique" } } : [], unresolved = Array.Empty<SkillUnresolved>(), capacityExceeded, readRequests = Array.Empty<SkillLearningRead>() });
                    break;
                case "submit_skill_candidate":
                    text = JsonSerializer.Serialize(new { candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example) }, evidenceRefs = new[] { source.ToString("D"), tool.ToString("D") }, readRequests = Array.Empty<SkillLearningRead>() }, SkillContract.Json);
                    break;
                case "submit_skill_review":
                    var payload = JsonSerializer.Deserialize<JsonElement>(messages.Single(message => message.Kind == HarnessMessageKind.User).Content!);
                    Assert.Equal(JsonValueKind.Null, payload.GetProperty("existingSkillId").ValueKind);
                    Assert.Equal(JsonValueKind.Null, payload.GetProperty("expectedRevision").ValueKind);
                    ReviewedBody = SkillContract.Render(payload.GetProperty("candidate").Deserialize<SkillDocument>(SkillContract.Json)!);
                    text = JsonSerializer.Serialize(new { checks = SkillContractTests.ReviewChecks(sourceFidelity: true, outcomeSupported: true, privacySafe: true, boundedApplicability: true), evidenceRefs = new[] { source.ToString("D") }, issues = Array.Empty<string>(), readRequests = Array.Empty<SkillLearningRead>() });
                    break;
                default: throw new InvalidOperationException("Unexpected model stage.");
            }
            return Task.FromResult(new HarnessTextCompletion(text, HarnessFinishReason.Completed, new(100, 30, 130),
                FunctionCall: new HarnessToolCall("reused-call-id", options.Function.Name, text)));
        }
    }
}
