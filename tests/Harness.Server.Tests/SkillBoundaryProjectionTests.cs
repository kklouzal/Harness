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
    public void ReprojectionRetainsImmutableDeliveryOrderAtTheSameSource(bool firstIsOlder)
    {
        var user = Guid.NewGuid(); var tool = Guid.NewGuid(); var first = Skill(); var second = Skill();
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        (SkillGuidanceReference, StoredSkill)[] skills = [
            (new(first.Id, 1, user, tool, true, false, firstIsOlder ? at : at.AddTicks(10)), first),
            (new(second.Id, 1, user, tool, true, false, firstIsOlder ? at.AddTicks(10) : at), second)];
        var input = new[] { HarnessMessage.User("Task").WithSource(user),
            HarnessMessage.Assistant(null, [new("tool", "file_read", "{}")]),
            HarnessMessage.ToolResult("tool", "Source result").WithSource(tool) };
        var projected = SkillContextSession.Project(input, skills);
        var reloaded = SkillContextSession.Project(projected, skills);
        Assert.Equal(projected.Select(message => message.Content), reloaded.Select(message => message.Content));
        Assert.Equal(firstIsOlder ? new[] { first.Id, second.Id } : new[] { second.Id, first.Id },
            reloaded.Skip(input.Length).Select(message => message.Skill!.SkillId));
    }

    [Fact]
    public void AddedProceduresKeepEveryOriginalMessageAndFollowTheSourceRatherThanEqualText()
    {
        var skill = Skill();
        var unrelated = HarnessMessage.User("Continue the implementation.").WithSource(Guid.NewGuid());
        var runtime = HarnessMessage.RuntimeInstruction("Existing immutable runtime status");
        var anchored = HarnessMessage.User(unrelated.Content!).WithSource(Guid.NewGuid());
        var assistant = HarnessMessage.Assistant("Verified the change.").WithSource(Guid.NewGuid());
        var steering = HarnessMessage.User("Preserve the API contract too.").WithSource(Guid.NewGuid());
        var input = new[] { HarnessMessage.Instruction("System"), unrelated, assistant, runtime, anchored, assistant, steering };
        var output = SkillContextSession.Project(input,
            [(new(skill.Id, 1, anchored.SourceMessageId!.Value), skill)]);
        HarnessTranscript.Validate(output);
        var ordinary = output.Where(message => message.Skill is null).ToArray();
        Assert.Equal(input.Length, ordinary.Length);
        for (var index = 0; index < input.Length; index++) Assert.Same(input[index], ordinary[index]);
        // Before the anchored request and its runtime status, not at the earlier request with the same text.
        Assert.Equal(3, output.FindIndex(message => message.Skill is not null));
        Assert.Equal("Continue the implementation.", anchored.Content);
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
        var message = HarnessMessage.SkillGuidance("prior", new(Guid.NewGuid(), 1, Guid.NewGuid(), CreatedAt: next));
        Assert.True(GuidancePlacement.NextTimestamp([message], [], at) > next);
    }

    [Fact]
    public void MixedInitialGuidanceBecomesOneNativeLiveInputRatherThanMultipleTasks()
    {
        var source = Guid.NewGuid(); var skill = Skill();
        var user = HarnessMessage.User("Complete the task.").WithSource(source);
        var inputs = new[] { HarnessMessage.Instruction("policy"),
            HarnessMessage.SkillGuidance(SkillContextSession.Render(skill), new(skill.Id, 1, source)),
            HarnessMessage.Guidance("Current runtime notice"), user };
        var initial = CodexMessageTranslator.Translate(inputs, resumedThread: false);
        Assert.Equal("policy", initial.DeveloperInstructions);
        var native = CodexMessageTranslator.Translate(inputs.Skip(1).ToArray(), resumedThread: true);
        Assert.Equal(initial.UserText, native.UserText);
        Assert.Empty(native.HistoryItems);
        Assert.Contains(skill.Body, native.UserText);
        Assert.Contains("Current runtime notice", native.UserText);
        Assert.EndsWith("Complete the task.", native.UserText);
        Assert.Equal("Complete the task.", user.Content);
        Assert.Equal(HarnessMessageKind.SkillGuidance, inputs[1].Kind);
    }

    [Fact]
    public void CountingAndGenerationShareTheExactMixedGuidanceWireProjection()
    {
        var source = Guid.NewGuid(); var skill = Skill();
        var input = new[] { HarnessMessage.Instruction("policy"), HarnessMessage.User("Task").WithSource(source),
            HarnessMessage.Guidance("runtime notice"),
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
            HarnessMessage.Guidance("PRIVATE_RUNTIME_GUIDANCE"),
            HarnessMessage.Assistant(null, [new("lookup", SkillLookupTool.Name, "{\"query\":\"archive\"}")]),
            HarnessMessage.ToolResult("lookup", SkillLookupTool.Result("matched", [skill])),
            HarnessMessage.Assistant("Observed checks passed, but deployment remains pending.") };
        var prompt = ProviderCompactionService.BuildRecentConversationMessages(new RecentConversationSummarySource(input), 8192);
        var text = string.Join("\n", prompt.Select(message => message.Content));
        Assert.DoesNotContain(skill.Body, text);
        Assert.DoesNotContain("PRIVATE_RUNTIME_GUIDANCE", text);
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
}
