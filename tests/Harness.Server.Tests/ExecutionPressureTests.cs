using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecutionPressureTests
{
    [Fact]
    public void SamplesWorkingSetAndSeparatelyTracksThrottlingWithHysteresis()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var files = new Dictionary<string, string>
        {
            ["memory.current"] = "95",
            ["memory.max"] = "100",
            ["memory.stat"] = "inactive_file 30\n",
            ["cpu.stat"] = "nr_periods 10\nnr_throttled 0\n"
        };
        using var sampler = new ExecutionPressureSampler(files.GetValueOrDefault, clock);
        Assert.Equal(new ExecutionPressure(65, 100, 0, 0, 0), sampler.Read());
        files["memory.stat"] = "inactive_file 5\n";
        files["cpu.stat"] = "nr_periods 15\nnr_throttled 4\n";
        Assert.Equal(0, sampler.Read().MemoryEpisode);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new ExecutionPressure(90, 100, 1, 0, 0), sampler.Read());
        files["memory.current"] = "80";
        files["cpu.stat"] = "nr_periods 20\nnr_throttled 6\n";
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new ExecutionPressure(75, 100, 1, 60, 1), sampler.Read());
        files["memory.current"] = "65";
        files["cpu.stat"] = "nr_periods 30\nnr_throttled 7\n";
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new ExecutionPressure(60, 100, 0, 10, 0), sampler.Read());
        files["memory.current"] = "90";
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, sampler.Read().MemoryEpisode);
        files["memory.stat"] = "inactive_file 101\n";
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, sampler.Read().MemoryEpisode);
    }

    [Fact]
    public void StructuredPressureNoticePreservesTheToolResultAndItsCorrection()
    {
        const string content = """{"status":"succeeded","harness_note":"Tool name corrected.","value":3}""";
        var noted = ToolResultNotes.Render(content, ToolResultNoteKind.CpuPressure, "Pressure notice", 1024);
        using var json = JsonDocument.Parse(noted);
        Assert.Equal("Tool name corrected.", json.RootElement.GetProperty("harness_note").GetString());
        Assert.Equal("Pressure notice", json.RootElement.GetProperty("harness_execution_pressure").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("value").GetInt32());
        Assert.Same(content, ToolResultNotes.Render(content, ToolResultNoteKind.CpuPressure, "Pressure notice", 20));
        Assert.Same(noted, ToolResultNotes.Render(noted, ToolResultNoteKind.MemoryPressure, "Other notice", 1024));
        // A summarized pair replaced the result the note was about.
        var summary = HarnessTranscript.SummaryResultContent("Listed the files.");
        Assert.Same(summary, ToolResultNotes.Render(summary, ToolResultNoteKind.CpuPressure, "Pressure notice"));
        Assert.Equal("plain\n\n[Reminder]", ToolResultNotes.Render("plain", ToolResultNoteKind.LeadReminder, "Reminder"));
    }
}
