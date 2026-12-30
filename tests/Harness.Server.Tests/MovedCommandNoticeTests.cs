using Xunit;
using Tail = ExecJobStore.TailResult;

namespace Harness.Server.Tests;

/// <summary>The result that the notice about a moved command's end carries.</summary>
public sealed class MovedCommandNoticeTests
{
    private static readonly Guid Conversation = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Job = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private const string Stdout = ".harness/exec-jobs/22222222-2222-4222-8222-222222222222/33333333-3333-4333-8333-333333333333/stdout.log";
    private const string Stderr = ".harness/exec-jobs/22222222-2222-4222-8222-222222222222/33333333-3333-4333-8333-333333333333/stderr.log";

    private static Tail Log(string text, bool truncated = false, long? bytes = null) => new(text, truncated, bytes ?? text.Length);
    private static string Describe(Tail? stdout, Tail? stderr, string status = "failed") =>
        new MovedCommandNotice(stdout, stderr).Describe(Conversation, Job, status);

    [Fact]
    public void ShortOutputComesWholeWithItsLogs()
    {
        var text = Describe(Log("built 3 files\n"), Log(""));
        Assert.Contains($"stdout, complete (14 bytes in {Stdout}):\nbuilt 3 files\n", text, StringComparison.Ordinal);
        Assert.Contains("stderr: empty\n", text, StringComparison.Ordinal);
        Assert.Contains("exec_status is not needed", text, StringComparison.Ordinal);
        Assert.EndsWith("do not merely acknowledge this event.", text, StringComparison.Ordinal);
    }

    // Both streams get half, and one that needs less leaves the rest to the other.
    [Theory]
    [InlineData(40_000, 40_000, 3_000, 3_000)]
    [InlineData(40_000, 1_000, 5_000, 1_000)]
    [InlineData(500, 40_000, 500, 5_500)]
    [InlineData(40_000, 0, 6_000, 0)]
    public void LongOutputKeepsItsEnd(int stdout, int stderr, int keptStdout, int keptStderr)
    {
        static string Ending(char letter, int length) => length == 0 ? "" : new string(letter, length - 1) + char.ToUpperInvariant(letter);
        var text = Describe(Log(Ending('a', stdout), stdout > 32_000, 5_000_000), Log(Ending('b', stderr)));
        Assert.Contains(Ending('a', keptStdout) + "\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Ending('a', keptStdout + 1), text, StringComparison.Ordinal);
        if (stderr > 0) Assert.Contains(Ending('b', keptStderr) + "\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Ending('b', keptStderr + 2), text, StringComparison.Ordinal);
        Assert.Contains($"stdout, {(stdout > keptStdout ? "its end" : "complete")} (5,000,000 bytes in {Stdout}):", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnyOutputCanBeStoredAndIsNotCutInsideACharacter()
    {
        var text = Describe(Log("x" + string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F600), 4_000))), Log($"nul{(char)0}nul"));
        Assert.True(TextBounds.IsPersistable(text));
        Assert.Contains($"nul{(char)0xFFFD}nul", text, StringComparison.Ordinal);
    }

    [Fact]
    public void OutputThatCannotBeReadIsNotCalledEmpty()
    {
        var text = Describe(new Tail("", false, 0, Available: false, Error: "gone"), Log("why"));
        Assert.Contains($"stdout could not be read ({Stdout}).", text, StringComparison.Ordinal);
        Assert.Contains($"stderr, complete (3 bytes in {Stderr}):\nwhy\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInterruptedCommandNamesItsLogsAndIsNotCalledAResult()
    {
        var text = Describe(null, null, "interrupted");
        Assert.Contains($"{Stdout} and {Stderr}", text, StringComparison.Ordinal);
        Assert.Contains("it was not run again", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the result", text, StringComparison.Ordinal);
    }

    // Only when a compacted context has no room for the whole notice.
    [Fact]
    public void APartOfTheNoticeNamesItsJob()
    {
        var content = $"[Harness background job completed]\nJob ID: {Job:D}\n" + new string('x', 5_000);
        var wake = new ConversationWakeRecord(Guid.NewGuid(), "exec_job", content, DateTime.UnixEpoch);
        Assert.True(LongWakes.IsLong(wake));
        Assert.StartsWith($"[Harness event part 1 of 3]\nJob ID: {Job:D}\nCharacters 1 to 2000 of ", LongWakes.Render(wake, 2_000), StringComparison.Ordinal);
    }
}
