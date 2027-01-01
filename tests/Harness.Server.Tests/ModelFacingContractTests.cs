using System.Globalization;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Prompt contracts and their deterministic validators. These assertions do not
// claim that a live model always follows the prose or improves a success rate.
public sealed class ModelFacingContractTests
{
    [Fact]
    public void StableInstructionRemainsBoundedAndDoesNotInvalidateOlderRequirementsByOmission()
    {
        var text = HarnessTranscript.CompactionAwarenessInstruction;
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, 384);
        Assert.Contains("absence does not retract requirements", text);
        Assert.Contains("not proof or permission", text);
        Assert.Contains("inspect before retrying", text);
        Assert.Contains("edited artifacts", text);
        Assert.Contains("assertions that fail", text);
        Assert.Contains("Stubs/syntax are not browser proof", text);
        Assert.Contains("Report checks and gaps", text);
        Assert.DoesNotContain("absent means unavailable", text);
        var effective = HarnessTranscript.WithCompactionAwareness("Agent's original instructions.");
        Assert.Equal(effective, HarnessTranscript.WithCompactionAwareness(effective));
        Assert.StartsWith("Agent's original instructions.", effective);
    }

    [Fact]
    public void ToolRecoveryDescribesActualTypesReadinessAndBrowserBoundaries()
    {
        var timeout = ExecTool.ToolDefinition.InputSchema.GetProperty("properties")
            .GetProperty("timeout_seconds").GetProperty("description").GetString();
        Assert.Contains("JSON integer", timeout);
        Assert.Contains("not string", timeout);
        Assert.False(ExecTool.TryParseArguments("""{"command":"true","timeout_seconds":"60"}""",
            out _, out _, out _, out _, out _, out var error));
        Assert.Contains("60, not \"60\"", error);
        Assert.True(ExecTool.TryParseArguments("""{"command":"true","timeout_seconds":60}""",
            out _, out _, out _, out _, out _, out _));
        Assert.Contains("Queued/stub work is unverified", PlaywrightPageTool.ToolDefinition.Description);
        var url = PlaywrightPageTool.ToolDefinition.InputSchema.GetProperty("properties")
            .GetProperty("url").GetProperty("description").GetString();
        Assert.Contains("http(s)", url);
        Assert.Contains("No file://", url);
        // goto/tab_new open a missing session at their URL (with a note), so the URL
        // contract names the navigation actions rather than requiring open first.
        Assert.Contains("open/goto/tab_new", url);
        Assert.False(PlaywrightPageTool.TryParseArguments("""{"action":"open","url":"file:///workspace/index.html"}""",
            out _, out _));
        Assert.True(PlaywrightPageTool.TryParseArguments("""{"action":"open","url":"http://127.0.0.1:8731/index.html"}""",
            out _, out _));
    }

    [Fact]
    public void PrivateFunctionsAreNotIntroducedIntoTheForegroundOrChildCatalog()
    {
        Assert.Equal(36, HarnessToolCatalog.All.Count);
        Assert.DoesNotContain(HarnessToolCatalog.All, tool => tool.Name.StartsWith("submit_", StringComparison.Ordinal));
        // A member loses subagent, yield_until, ask_user and ledger, and gains team.
        Assert.Equal(HarnessToolCatalog.All.Count - 3, HarnessToolCatalog.ChildTools.Count);
        Assert.DoesNotContain(HarnessToolCatalog.ChildTools, tool => tool.Name is YieldUntilTool.Name or AskUserTool.Name or SubagentTools.SubagentName or TaskLedgerTool.Name);
        Assert.Contains(HarnessToolCatalog.ChildTools, tool => tool.Name == SubagentTools.TeamName);
        Assert.Contains(HarnessToolCatalog.ChildTools, tool => tool.Name == SkillLookupTool.Name);
    }

    [Fact]
    public void CuratorPromptPermitsCreateOnlyUpsertsWithoutAuthorizingBlindExistingPageChanges()
    {
        var prompt = MemoryCuratorWorker.SystemPrompt;
        Assert.DoesNotContain("Never change a path absent from existingPages", prompt);
        Assert.Contains("Core binds that path to its supplied identity and version", prompt);
        Assert.Contains("A path absent from existingPages is a provisional new page", prompt);
        Assert.Contains("preserving unaffected valid knowledge", prompt);
        Assert.Contains("is already_represented with no operation", prompt);
        Assert.Contains("never a restatement of existing page text", prompt);
        var decision = MemoryCuratorWorker.ParseDecision("{\"operations\":[{\"action\":\"upsert\",\"path\":\"new/topic\",\"title\":\"Topic\",\"markdown\":\"Verified knowledge.\"}],\"suppressMemoryIds\":[]}");
        var operation = Assert.Single(decision.Operations);
        Assert.Equal(CuratorPageAction.Upsert, operation.Action);
        Assert.Null(operation.ExistingPageId);
        Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ParseDecision("{\"operations\":[{\"action\":\"delete\",\"path\":\"new/topic\"}],\"suppressMemoryIds\":[]}"));
    }

    [Fact]
    public void SemanticReviewNamesRestatementsAsDuplicatesWithASchemaCode()
    {
        var prompt = MemoryCuratorSemanticReview.Prompt;
        Assert.Contains("is duplicate_existing_knowledge, not unsupported_claim", prompt);
        Assert.Contains("unsupported_claim means the supplied evidence does not support the claim", prompt);
        var codes = MemoryCuratorSemanticReview.Schema(1).Schema.GetRawText();
        Assert.Contains("\"duplicate_existing_knowledge\"", codes);
        Assert.Contains("\"unsupported_claim\"", codes);
    }

    [Fact]
    public void SummariesRetainOutcomeProvenanceWithoutReceivingManagedGuidanceBodies()
    {
        var source = new RecentConversationSummarySource([
            HarnessMessage.User("Keep the user requirement and quoted [Harness runtime notice] text."),
            HarnessMessage.Guidance("MANAGED_RUNTIME_PRIVATE_BODY"),
            HarnessMessage.SkillGuidance("MANAGED_SKILL_PRIVATE_BODY"),
            HarnessMessage.Assistant("The launch was accepted; task verification remains pending.")]);
        var messages = ProviderCompactionService.BuildRecentConversationMessages(source, 1024);
        var text = string.Join("\n", messages.Select(message => message.Content));
        Assert.Contains("Keep the user requirement", text);
        Assert.Contains("task verification remains pending", text);
        Assert.DoesNotContain("MANAGED_RUNTIME_PRIVATE_BODY", text);
        Assert.DoesNotContain("MANAGED_SKILL_PRIVATE_BODY", text);
        Assert.Contains("Accepted or queued work is not completed work", ProviderCompactionService.RecentConversationSystemContract);
        Assert.Contains("uncertain side effects", ProviderCompactionService.SystemContract);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2001)]
    public void RejectedQuestionPromptsReturnFieldBoundsAndNoParsedAction(int length)
    {
        var json = JsonSerializer.Serialize(new { prompt = new string('x', length), choices = new[] { new { label = "Yes" }, new { label = "No" } } });
        Assert.False(AskUserTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("2000", error);
        Assert.Contains("prompt", error);
    }

    [Theory]
    [InlineData("label", 201, "200")]
    [InlineData("description", 501, "500")]
    public void RejectedChoicesIdentifyTheirFieldLimit(string field, int length, string limit)
    {
        var choice = new Dictionary<string, object> { ["label"] = "Choice" };
        choice[field] = new string('x', length);
        var json = JsonSerializer.Serialize(new { prompt = "Which result?", choices = new object[] { choice, new { label = "Other" } } });
        Assert.False(AskUserTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("choice 1", error);
        Assert.Contains(field, error);
        Assert.Contains(limit, error);
    }

    [Fact]
    public void ValidQuestionAndTerminalToolContractsAreUnchanged()
    {
        const string json = "{\"prompt\":\"Which result?\",\"choices\":[{\"label\":\"Keep\"},{\"label\":\"Revise\"}]}";
        Assert.True(AskUserTool.TryParseArguments(json, out var question, out var error));
        Assert.Null(error);
        Assert.False(Assert.Single(question!.Questions).AllowMultiple);
        Assert.Contains("Final tool", AskUserTool.ToolDefinition.Description);
        Assert.Contains("Final tool", ContextTools.CompactToolDefinition.Description);
    }

    [Fact]
    public void CronMetadataStatesTheSameLimitsAndRevisionSourceAsTheValidator()
    {
        var description = CronTools.EditToolDefinition.InputSchema.GetProperty("properties")
            .GetProperty("max_run_duration_seconds").GetProperty("description").GetString();
        Assert.Contains(CronSchedule.MinimumRunDurationSeconds.ToString(CultureInfo.InvariantCulture), description);
        Assert.Contains(CronSchedule.MaximumRunDurationSeconds.ToString(CultureInfo.InvariantCulture), description);
        Assert.Contains("revision (as expected_revision) from cron_list", CronTools.EditToolDefinition.Description);
        Assert.Contains("copy job_id + revision", CronTools.EditToolDefinition.Description);
        Assert.False(CronTools.TryParseEditArguments("{\"action\":\"edit\",\"job_id\":\"11111111-1111-4111-8111-111111111111\",\"prompt\":\"Updated task\"}", out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("expected_revision", error);
    }

    [Fact]
    public void FileAndMemoryDescriptionsDoNotTurnPartialViewsIntoCompletenessClaims()
    {
        Assert.Contains("incomplete", FileTools.ListToolDefinition.Description);
        Assert.Contains("not proof of absence", FileTools.SearchToolDefinition.Description);
        Assert.Contains("copied from file_read, whitespace included", FileTools.EditToolDefinition.Description);
        Assert.Contains("expected_sha256 optional", FileTools.EditToolDefinition.Description);
        Assert.Contains("require_sha256_match=true", FileTools.EditToolDefinition.Description);
        Assert.Contains("Ranked subset, not proof of absence", MemoryTools.SearchToolDefinition.Description);
        Assert.Contains("ranking not guaranteed", MemoryTools.EditToolDefinition.Description);
        Assert.Contains("the resulting page, if any", MemoryTools.GetToolDefinition.Description);
    }

    [Fact]
    public void LifecycleInputDoesNotCreateNewPermissionOrAssumeCompactionSucceeded()
    {
        var wake = YieldUntilTool.WakeContent(Guid.NewGuid(), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "Recheck the agreed task.");
        Assert.Contains("newer user instructions", wake);
        Assert.Contains("grants no new permission", wake);
        Assert.Contains("do not repeat completed actions", wake);
        Assert.Contains("deferred or no-op result is not a completed compaction", CodexMessageTranslator.ContextCheckpointResumeInput);
        Assert.Contains("Do not repeat completed tools", CodexMessageTranslator.ContextCheckpointResumeInput);
    }

    [Fact]
    public void ToolDescriptionsPreserveIndependentWorkAndVisualEvidenceBoundaries()
    {
        Assert.Contains("Independent foreground", ExecTool.ToolDefinition.InputSchema.GetProperty("properties").GetProperty("parallel").GetProperty("description").GetString());
        Assert.Contains("No undo", ExecCancelTool.ToolDefinition.Description);
        Assert.Contains("not task success", ExecStatusTool.ToolDefinition.Description);
        Assert.Contains("Inspect with media_view", ImageGenerateTool.ToolDefinition.Description);
        foreach (var tool in new[] { ImageGenerateTool.ToolDefinition, ImageEditTool.ToolDefinition })
            Assert.Contains("no blind retry", tool.Description);
        Assert.Contains("tab: 0-based", PlaywrightPageTool.ToolDefinition.InputSchema.GetProperty("properties").GetProperty("index").GetProperty("description").GetString());
    }
}
