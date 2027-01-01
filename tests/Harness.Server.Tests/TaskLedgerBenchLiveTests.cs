using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Drives the invented chats of the task ledger's bench against a live model (docs/development.md#the-task-ledger-bench).
/// Opt-in by HARNESS_TEST_LEDGER_BENCH, the directory of the records; the provider is chosen like that of the other live
/// scenarios (<see cref="LiveProvider"/>). HARNESS_TEST_LEDGER_BENCH_CHATS names experiments or chats, separated by commas;
/// _ARM the name this server goes by in the records; _SET tuning (default), held-out or all; _REPEAT how often;
/// _CONTEXT long puts a long document before every chat; _FILL makes the long documents that many times longer; _MEMORY off takes the
/// memory tools from every chat; _LEDGER off switches the ledger off for whole chats, which is how a server without one for ordinary
/// chats answers; _AGENT everything, nothing, notes or careless has a <see cref="BenchAgent"/> answer and asks no model.
/// A chat whose record is finished is not driven again, so a run that was cut short goes on where it stopped.
/// </summary>
public sealed class TaskLedgerBenchLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task DriveTheChats()
    {
        if (Setting("") is not { } root)
        {
            Assert.Skip("Set HARNESS_TEST_LEDGER_BENCH to a directory for the records to drive the task ledger's bench.");
            return;
        }
        var scripted = Setting("_AGENT") is { } name ? Enum.Parse<BenchBehaviour>(name, ignoreCase: true) : (BenchBehaviour?)null;
        // It keeps the id that its chat's own database gave the provider, so chats beside each other do not share one.
        LiveProvider Provider() => scripted is null ? LiveProvider.Require() : LiveProvider.InProcess(BenchAgent.Address, BenchAgent.Model);
        Provider();
        var token = TestContext.Current.CancellationToken;
        var chosen = (Setting("_CHATS") ?? throw new InvalidOperationException("HARNESS_TEST_LEDGER_BENCH_CHATS names no chats.")).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var set = Setting("_SET") ?? "tuning";
        Assert.Contains(set, new[] { "tuning", "held-out", "all" });
        var longContext = Setting("_CONTEXT") == "long";
        var arm = Path.Combine(root, (Setting("_ARM") ?? "unnamed") + (longContext ? "-long" : ""));
        var chats = (from found in BenchChat.ReadAll()
                     where chosen.Contains(found.Chat.Id, StringComparer.OrdinalIgnoreCase)
                         || chosen.Contains(found.Chat.Experiment, StringComparer.OrdinalIgnoreCase) && (set == "all" || found.Chat.HeldOut == (set == "held-out"))
                     from repeat in Enumerable.Range(1, int.Parse(Setting("_REPEAT") ?? "1"))
                     let directory = Path.Combine(arm, $"{found.Chat.Id}.{repeat}")
                     where !File.Exists(Path.Combine(directory, "finished"))
                     select (found.Chat, found.Source, Directory: directory)).ToArray();
        output.WriteLine($"{chats.Length} chats to drive into {arm}");
        var failures = new List<string>();
        // Two chats at once are two requests at once, unless an agent asks for subagents; LiveTraffic holds the bound in any case.
        await Parallel.ForEachAsync(chats, new ParallelOptions { MaxDegreeOfParallelism = LiveTraffic.MaximumAtOnce, CancellationToken = token }, async (chat, stop) =>
        {
            if (LiveTraffic.Stopped) return;
            if (Directory.Exists(chat.Directory)) Directory.Delete(chat.Directory, recursive: true);
            var driven = Setting("_MEMORY") == "off" ? chat.Chat with { Memory = false } : chat.Chat;
            var bench = new TaskLedgerBench(Provider(), chat.Directory, int.Parse(Setting("_FILL") ?? "1"), longContext, Setting("_LEDGER") == "off",
                scripted is { } behaviour ? new BenchAgent(driven, chat.Source, behaviour) : null);
            try { await bench.RunAsync(driven, chat.Source, stop); }
            catch (Exception failure) when (!stop.IsCancellationRequested)
            {
                Directory.CreateDirectory(chat.Directory);
                await File.WriteAllTextAsync(Path.Combine(chat.Directory, "failure.txt"), failure.ToString(), stop);
                lock (failures) failures.Add($"{chat.Chat.Id}: {failure.Message}");
            }
        });
        Assert.False(LiveTraffic.Stopped, "The server refused several requests in a row, so the bench stopped.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static string? Setting(string name) => Environment.GetEnvironmentVariable("HARNESS_TEST_LEDGER_BENCH" + name) is { Length: > 0 } value ? value : null;
}
