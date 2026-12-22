using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Live run-start projection (skills, then the status at the run input) and the
// next run's reload (status frame, then skills) must produce
// the same wire bytes for the earlier run, in both carrier modes.
public sealed class RuntimeStatusFrameProjectionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReloadRendersTheLiveRunWireWithSkillGuidance(bool systemRole)
    {
        var earlier = Guid.NewGuid();
        var input = Guid.NewGuid();
        var next = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var skill = new StoredSkill(Guid.NewGuid(), 1, "hash", SkillContractTests.Example, "Procedure body.", "evidence_reviewed");
        var created = new DateTimeOffset(2026, 10, 13, 0, 0, 0, TimeSpan.Zero);
        var later = skill with { Id = Guid.NewGuid(), Body = "Procedure found during the work." };
        (SkillGuidanceReference, StoredSkill)[] initial =
            [(new SkillGuidanceReference(skill.Id, skill.Revision, input, CreatedAt: created), skill)];
        (SkillGuidanceReference, StoredSkill)[] skills =
            [.. initial, (new(later.Id, later.Revision, input, tool, true, systemRole, created.AddSeconds(1)), later)];
        const string status = "[Harness context status]\nRuntime: test.\n[/Harness context status]";
        List<HarnessMessage> history =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("earlier request").WithSource(earlier),
            HarnessMessage.Assistant("earlier answer"),
            HarnessMessage.User("current request").WithSource(input)
        ];
        HarnessMessage[] work =
        [
            HarnessMessage.Assistant(null, [new HarnessToolCall("call-1", ExecTool.Name, "{}")]),
            HarnessMessage.ToolResult("call-1", "tool output").WithSource(tool)
        ];

        Assert.True(RuntimeStatusFrames.TryProject(SkillContextSession.Project(history, initial), status, systemRole, input, out var sent));
        sent.AddRange(work);
        sent = SkillContextSession.Project(sent, skills);

        List<HarnessMessage> durable = [.. history, .. work, HarnessMessage.Assistant("final answer"),
            HarnessMessage.User("next request").WithSource(next)];
        IReadOnlyList<HarnessMessage> Reload(IReadOnlyList<RuntimeStatusFrame> frames) =>
            SkillContextSession.Project(RuntimeStatusFrames.Project(durable, frames), skills);

        var before = Wire(sent);
        Assert.Equal(before, Wire(Reload([new(input, systemRole, status)])).Take(before.Length));
        // Sensitivity: rebuilding without the recorded frame (the previous
        // transient behavior) diverges inside the earlier run.
        Assert.NotEqual(before, Wire(Reload([])).Take(before.Length));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StatusFrameProjectionDoesNotMutateDurableInput(bool systemRole)
    {
        var input = Guid.NewGuid();
        IReadOnlyList<HarnessMessage> durable =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current request").WithSource(input)
        ];

        Assert.True(RuntimeStatusFrames.TryProject(
            durable, "runtime notice\n\nruntime status", systemRole, input, out var projected));

        Assert.Equal("current request", durable[^1].Content);
        if (systemRole)
        {
            var envelope = Assert.Single(projected,
                item => item.Kind == HarnessMessageKind.RuntimeInstruction);
            Assert.Equal("runtime notice\n\nruntime status", envelope.Content);
        }
        else
        {
            Assert.DoesNotContain(projected,
                item => item.Kind == HarnessMessageKind.RuntimeInstruction);
            Assert.Equal("runtime notice\n\nruntime status\n\ncurrent request", projected[^1].Content);
        }
    }

    [Fact]
    public void StatusWindowKeepsTheDeployedRetainedSkillWindowBytes()
    {
        // Independent oracle: deployed skill deliveries were keyed by the SHA-256
        // of this JSON shape; the status window overload must reproduce it.
        var provider = new ProviderConfig(Guid.Parse("11111111-1111-4111-8111-111111111111"),
            Guid.Parse("22222222-2222-4222-8222-222222222222"), "Provider", ProviderTypes.TensorFold,
            new Uri("http://provider.invalid/"), "model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: "{}");
        var compaction = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            """{"compactionId":"33333333-3333-4333-8333-333333333333","Id":"11111111-1111-4111-8111-111111111111","Model":"model","ConfigurationJson":"{}","reasoningEffort":"high"}""")));

        Assert.Equal(expected, SkillContextSession.WindowKey(compaction, provider, "high"));
        Assert.Equal(expected, SkillContextSession.WindowKey(compaction, provider.Id, provider.Model,
            provider.ConfigurationJson, "high"));
    }

    private static string[] Wire(IReadOnlyList<HarnessMessage> messages) =>
        OpenAiChatMessageTranslator.Translate(messages).Select(item => JsonSerializer.Serialize(item)).ToArray();
}
