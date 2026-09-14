using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillBoundaryProjectionTests
{
    internal static StoredSkill Skill()
    {
        var document = SkillContractTests.Example;
        var body = SkillContract.Render(document);
        return new(Guid.NewGuid(), 1, SkillContract.HashContent(body), document, body, "evidence_reviewed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundaryProcedureWaitsForTheCompleteToolGroupAndNeverRewritesTheUser(bool systemRole)
    {
        var userId = Guid.NewGuid(); var toolId = Guid.NewGuid(); var skill = Skill();
        var user = HarnessMessage.User("Original request.").WithSource(userId);
        var input = new[] { HarnessMessage.Instruction("instructions"), user,
            HarnessMessage.Assistant(null, [new("a", "file_read", "{}"), new("b", "file_read", "{}")]),
            HarnessMessage.ToolResult("a", "First result").WithSource(toolId),
            HarnessMessage.ToolResult("b", "Second result").WithSource(Guid.NewGuid()) };
        var reference = new SkillGuidanceReference(skill.Id, skill.Revision, userId, toolId, true, systemRole, DateTimeOffset.UtcNow);
        var output = SkillContextSession.Project(input, [(reference, skill)], _ => true);
        Assert.Same(user, output[1]);
        Assert.Equal(HarnessMessageKind.ToolResult, output[^2].Kind);
        Assert.Equal("b", output[^2].ToolCallId);
        var guidance = output[^1];
        Assert.Equal(HarnessMessageKind.SkillGuidance, guidance.Kind);
        Assert.True(guidance.OptionalSkill);
        Assert.Equal(reference, guidance.Skill);
        using var wire = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", output, false, 128, tools: []));
        var messages = wire.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(systemRole ? "system" : "user", messages[^1].GetProperty("role").GetString());
        Assert.Equal(SkillContextSession.Render(skill), messages[^1].GetProperty("content").GetString());
        Assert.Equal("Original request.", user.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReprojectionRetainsImmutableSkillAndGoalOrderAtTheSameSource(bool skillFirst)
    {
        var user = Guid.NewGuid(); var tool = Guid.NewGuid(); var skill = Skill();
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var reference = new SkillGuidanceReference(skill.Id, 1, user, tool, true, false,
            skillFirst ? at : at.AddTicks(10));
        var frame = new GoalGuidanceFrame(Guid.NewGuid(), tool, false, "Current restriction remains in force.", false,
            true, 20, "tokens", 1, skillFirst ? at.AddTicks(10) : at);
        var input = new[] { HarnessMessage.User("Task").WithSource(user),
            HarnessMessage.Assistant(null, [new("tool", "file_read", "{}")]),
            HarnessMessage.ToolResult("tool", "Source result").WithSource(tool) };
        var projected = GoalGuidance.Project(SkillContextSession.Project(input, [(reference, skill)]), [frame]);
        var reloaded = SkillContextSession.Project(GoalGuidance.Project(projected, [frame]), [(reference, skill)]);
        Assert.Equal(projected.Select(message => message.Content), reloaded.Select(message => message.Content));
        var kinds = reloaded.Skip(input.Length).Select(message => message.Kind).ToArray();
        Assert.Equal(skillFirst
            ? new[] { HarnessMessageKind.SkillGuidance, HarnessMessageKind.GoalGuidance }
            : new[] { HarnessMessageKind.GoalGuidance, HarnessMessageKind.SkillGuidance }, kinds);
    }

    [Fact]
    public void MicrosecondTimestampAllocationIsStableAcrossDatabasePrecision()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1);
        var first = GuidancePlacement.NextTimestamp([], [], at);
        var next = GuidancePlacement.NextTimestamp([], [first], at);
        Assert.Equal(0, first.UtcTicks % 10);
        Assert.Equal(0, next.UtcTicks % 10);
        Assert.True(next > first);
        var message = HarnessMessage.GoalGuidance("prior", deliveryId: Guid.NewGuid(), createdAt: next);
        Assert.True(GuidancePlacement.NextTimestamp([message], [], at) > next);
    }

    [Fact]
    public void MixedInitialGuidanceBecomesOneNativeLiveInputRatherThanMultipleTasks()
    {
        var source = Guid.NewGuid(); var skill = Skill();
        var user = HarnessMessage.User("Complete the task.").WithSource(source);
        var inputs = new[] { HarnessMessage.Instruction("policy"),
            HarnessMessage.SkillGuidance(SkillContextSession.Render(skill), new(skill.Id, 1, source)),
            HarnessMessage.GoalGuidance("Current goal state"), user };
        var initial = CodexMessageTranslator.Translate(inputs, resumedThread: false);
        Assert.Equal("policy", initial.DeveloperInstructions);
        var native = CodexMessageTranslator.Translate(inputs.Skip(1).ToArray(), resumedThread: true);
        Assert.Equal(initial.UserText, native.UserText);
        Assert.Empty(native.HistoryItems);
        Assert.Contains(skill.Body, native.UserText);
        Assert.Contains("Current goal state", native.UserText);
        Assert.EndsWith("Complete the task.", native.UserText);
        Assert.Equal("Complete the task.", user.Content);
        Assert.Equal(HarnessMessageKind.SkillGuidance, inputs[1].Kind);
    }

    [Fact]
    public void CountingAndGenerationShareTheExactMixedGuidanceWireProjection()
    {
        var source = Guid.NewGuid(); var skill = Skill();
        var input = new[] { HarnessMessage.Instruction("policy"), HarnessMessage.User("Task").WithSource(source),
            HarnessMessage.GoalGuidance("goal delta"),
            HarnessMessage.SkillGuidance(SkillContextSession.Render(skill), new(skill.Id, 1, source, AfterAnchor: true)) };
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", input, false, 128, tools: []));
        using var counting = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(input, tools: []));
        Assert.Equal(generation.RootElement.GetProperty("messages").GetRawText(), counting.RootElement.GetProperty("messages").GetRawText());
        Assert.Single(generation.RootElement.GetProperty("messages").EnumerateArray(), message => message.GetProperty("role").GetString() == "user");
    }

    [Fact]
    public void SummariesExcludeBothAutomaticBodiesAndFullLookupBodiesBeforeProviderInput()
    {
        var skill = Skill(); var source = Guid.NewGuid();
        var input = new[] { HarnessMessage.User("Actual user requirement").WithSource(source),
            HarnessMessage.SkillGuidance(SkillContextSession.Render(skill), new(skill.Id, 1, source, AfterAnchor: true)),
            HarnessMessage.GoalGuidance("PRIVATE_GOAL_GUIDANCE"),
            HarnessMessage.Assistant(null, [new("lookup", SkillLookupTool.Name, "{\"query\":\"archive\"}")]),
            HarnessMessage.ToolResult("lookup", SkillLookupTool.Result("matched", [skill])),
            HarnessMessage.Assistant("Observed checks passed, but deployment remains pending.") };
        var prompt = ProviderCompactionService.BuildRecentConversationMessages(new RecentConversationSummarySource("", "", input), 8192);
        var text = string.Join("\n", prompt.Select(message => message.Content));
        Assert.DoesNotContain(skill.Body, text);
        Assert.DoesNotContain("PRIVATE_GOAL_GUIDANCE", text);
        Assert.Contains("Observed checks passed", text);
        Assert.Contains("Actual user requirement", text);
    }

    [Fact]
    public void RebuildAccountingReservesCompleteProceduresWithoutCallingASummarizer()
    {
        var skill = Skill(); var source = Guid.NewGuid();
        var reference = new SkillGuidanceReference(skill.Id, 1, source, AfterAnchor: true, SystemRole: true);
        var input = new[] { HarnessMessage.User("Current protected task").WithSource(source) };
        var counted = SkillContextSession.ReserveRebuild(input, [(reference, skill)]);
        var body = Assert.Single(counted, message => message.Skill is not null);
        Assert.Equal(SkillContextSession.Render(skill), body.Content);
        Assert.False(body.Skill!.SystemRole); // next initial-context selection uses the ordinary user carrier
        Assert.True(HarnessTranscript.MeasureUtf8(counted) > HarnessTranscript.MeasureUtf8(input));
        Assert.Same(input[0], counted[0]);
    }

    [Fact]
    public void MissingDeliveryAnchorDoesNotMoveAnOldProcedureToANewTask()
    {
        var skill = Skill(); var source = Guid.NewGuid();
        var reference = new SkillGuidanceReference(skill.Id, 1, source, Guid.NewGuid(), true);
        var input = new[] { HarnessMessage.User("Unrelated later work").WithSource(Guid.NewGuid()) };
        Assert.DoesNotContain(SkillContextSession.Project(input, [(reference, skill)]), message => message.Skill is not null);
    }

    [Fact]
    public void FocusQueryKeepsTheCurrentOutcomeAheadOfVerboseProgress()
    {
        var selected = Guid.NewGuid();
        var ledger = new GoalLedger("Validate migration", [
            new("old unrelated outcome", "satisfied", []) { Id = Guid.NewGuid() },
            new("migrate PostgreSQL schema", "active", [new("progress", new string('x', 5000))]) { Id = selected }])
        { Version = 3, PrimaryGoalId = selected };
        var query = SkillContextSession.FocusQuery(ledger, "file_read schema.sql");
        Assert.StartsWith("migrate PostgreSQL schema", query);
        Assert.Contains("file_read schema.sql", query);
        Assert.DoesNotContain(new string('x', 20), query);
        Assert.True(query.EnumerateRunes().Count() <= SkillContract.MaximumQueryScalars);
    }
}
