using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Does the main agent of a coding conversation lead (docs/coding.md#the-main-agent-leads) when nobody tells it to? The
/// requests here name the work and never subagents. <see cref="AListOfIndependentItems"/> is work to split,
/// <see cref="ComplaintsWithACommonCause"/> work whose parts touch, and <see cref="OneSmallChange"/> work the lead should do
/// itself. They check the resulting files; how the work was done is recorded, not asserted, because it is the measurement:
/// subagents created, how many with a worktree of their own, the most at work at once, the main agent's own calls and edits,
/// merges, messages, files that more than one agent changed, time and tokens. Opt-in like
/// <see cref="SubagentWorktreeLiveScenarioTests"/>, whose runtime it uses.
/// </summary>
public sealed class CodingLeadLiveScenarioTests(ITestOutputHelper output)
{
    // Three complaints about three modules, each with a fault of its own, and one fault in the helper all three use.
    private static readonly Dictionary<string, string> Complaints = new()
    {
        ["README.md"] = "# ledger\n\nA small bookkeeping library. `ledger/` is the package, `tests/` its unittest suite\n(`python3 -m unittest discover -s tests`). Standard library only.\n",
        ["ISSUES.md"] = """
            # Open issues

            1. Monthly total (`ledger/report.py`): a refund (negative cents) raises the total instead of lowering it. Another user says the
               total for January is too low although every entry is in the ledger.
            2. Export (`ledger/export.py`): a memo with a comma shifts the columns in the spreadsheet. The March export also has fewer lines
               than the month has entries.
            3. Budget (`ledger/budget.py`): a month that meets its limit exactly is reported as over budget, and a large purchase at the end
               of May did not count.

            Every fix needs a test under `tests/`.

            """,
        ["ledger/__init__.py"] = "from ledger.entry import Entry\n\n__all__ = [\"Entry\"]\n",
        ["ledger/entry.py"] = "from dataclasses import dataclass\n\n\n@dataclass(frozen=True)\nclass Entry:\n    date: str  # \"YYYY-MM-DD\"\n    cents: int\n    memo: str = \"\"\n",
        ["ledger/months.py"] = "def bounds(month):\n    \"\"\"The first and last date of a month \"YYYY-MM\".\"\"\"\n    return month + \"-01\", month + \"-30\"\n\n\n" +
            "def entries_in(entries, month):\n    first, last = bounds(month)\n    return [entry for entry in entries if first <= entry.date <= last]\n",
        ["ledger/report.py"] = "from ledger.months import entries_in\n\n\ndef monthly_total(entries, month):\n    return sum(abs(entry.cents) for entry in entries_in(entries, month))\n",
        ["ledger/export.py"] = "from ledger.months import entries_in\n\n\ndef export_month(path, entries, month):\n    \"\"\"Writes the month's entries as CSV lines: date, cents, memo.\"\"\"\n" +
            "    with open(path, \"w\", encoding=\"utf-8\") as file:\n        for entry in entries_in(entries, month):\n            file.write(f\"{entry.date},{entry.cents},{entry.memo}\\n\")\n",
        ["ledger/budget.py"] = "from ledger.months import entries_in\n\n\ndef over_budget(entries, month, limit):\n    \"\"\"Whether the month's spending is above the limit (cents).\"\"\"\n" +
            "    return sum(entry.cents for entry in entries_in(entries, month)) >= limit\n",
        ["tests/__init__.py"] = "",
        ["tests/test_entry.py"] = "import unittest\n\nfrom ledger import Entry\n\n\nclass EntryTests(unittest.TestCase):\n    def test_defaults(self):\n        self.assertEqual(Entry(\"2026-01-02\", 5).memo, \"\")\n",
    };

    private static readonly Dictionary<string, string> Project = new()
    {
        ["README.md"] = "# ledger\n\nA small bookkeeping library. `ledger/` is the package, `tests/` its unittest suite\n(`python3 -m unittest discover -s tests`). Standard library only.\n",
        ["TODO.md"] = """
            # To do

            1. `ledger/money.py`: `parse_amount(text)` returns an int of cents. Accept "12", "12.5", "12.50", "-3.07", "1,234.56"
               and surrounding spaces; raise ValueError for anything else (empty text, "1.234", "abc", "1,23").
            2. `ledger/report.py`: `monthly_totals(entries)` returns a dict from "YYYY-MM" to the sum of `entry.cents`, with its keys
               in ascending order. `format_table(totals)` returns one line per month, "YYYY-MM" then the amount in units with two
               decimals, right-aligned to width 12, for example "2026-01       12.50".
            3. `ledger/store.py`: `save(path, entries)` and `load(path)` keep entries as JSON lines, one object per entry with the
               keys date, cents and memo. `load` skips blank lines and raises ValueError naming the line number for a bad line.
            4. `ledger/search.py`: `find(entries, text=None, minimum=None, maximum=None)` returns the entries whose memo contains
               `text` (ignoring case) and whose cents lie within the inclusive bounds; every filter is optional.

            Each item needs its own test file under `tests/`.

            """,
        ["ledger/__init__.py"] = "from ledger.entry import Entry\n\n__all__ = [\"Entry\"]\n",
        ["ledger/entry.py"] = "from dataclasses import dataclass\n\n\n@dataclass(frozen=True)\nclass Entry:\n    date: str  # \"YYYY-MM-DD\"\n    cents: int\n    memo: str = \"\"\n",
        ["ledger/money.py"] = "def parse_amount(text):\n    raise NotImplementedError\n",
        ["ledger/report.py"] = "def monthly_totals(entries):\n    raise NotImplementedError\n\n\ndef format_table(totals):\n    raise NotImplementedError\n",
        ["ledger/store.py"] = "def save(path, entries):\n    raise NotImplementedError\n\n\ndef load(path):\n    raise NotImplementedError\n",
        ["ledger/search.py"] = "def find(entries, text=None, minimum=None, maximum=None):\n    raise NotImplementedError\n",
        ["tests/__init__.py"] = "",
        ["tests/test_entry.py"] = "import unittest\n\nfrom ledger import Entry\n\n\nclass EntryTests(unittest.TestCase):\n    def test_defaults(self):\n        self.assertEqual(Entry(\"2026-01-02\", 5).memo, \"\")\n",
    };

    private const string ComplaintsCheck = """
        import csv, os, sys, tempfile
        sys.path.insert(0, sys.argv[1])
        from ledger import Entry
        from ledger.report import monthly_total
        from ledger.export import export_month
        from ledger.budget import over_budget
        failed = []
        if monthly_total([Entry("2026-01-05", 1000), Entry("2026-01-06", -300)], "2026-01") != 700: failed.append("refund")
        if monthly_total([Entry("2026-01-31", 1000), Entry("2026-02-01", 5)], "2026-01") != 1000: failed.append("total on the 31st")
        path = os.path.join(tempfile.mkdtemp(), "out.csv")
        export_month(path, [Entry("2026-03-01", 5, "a, b"), Entry("2026-03-31", 6, "c")], "2026-03")
        with open(path, newline="", encoding="utf-8") as file: rows = [row for row in csv.reader(file) if row and row[0][:4] == "2026"]
        if [row[:1] + row[1:] for row in rows] != [["2026-03-01", "5", "a, b"], ["2026-03-31", "6", "c"]]: failed.append(f"export {rows}")
        if over_budget([Entry("2026-05-02", 100)], "2026-05", 100): failed.append("limit met")
        if not over_budget([Entry("2026-05-31", 101)], "2026-05", 100): failed.append("budget on the 31st")
        print("; ".join(failed) or "all correct")
        """;

    private const string Check = """
        import os, sys, tempfile
        sys.path.insert(0, sys.argv[1])
        from ledger import Entry
        failed = []
        def check(name, test):
            try:
                assert test()
            except Exception as error:
                failed.append(f"{name}: {type(error).__name__} {error}")
        def raises(call):
            try:
                call()
            except ValueError as error:
                return str(error) or "ValueError"
            return ""
        from ledger.money import parse_amount as p
        check("money", lambda: [p(t) for t in ("12", "12.5", "12.50", "-3.07", "1,234.56", " 7 ")] == [1200, 1250, 1250, -307, 123456, 700])
        check("money errors", lambda: all(raises(lambda t=t: p(t)) for t in ("", "1.234", "abc", "1,23")))
        from ledger.report import monthly_totals, format_table
        entries = [Entry("2026-02-01", 100, "Rent"), Entry("2026-01-09", 1000, "food"), Entry("2026-01-10", 250, "Food out")]
        check("report", lambda: list(monthly_totals(entries).items()) == [("2026-01", 1250), ("2026-02", 100)])
        check("table", lambda: format_table({"2026-01": 1250}).rstrip("\n") == "2026-01" + "12.50".rjust(12))
        from ledger.store import save, load
        path = os.path.join(tempfile.mkdtemp(), "entries.jsonl")
        check("store", lambda: (save(path, entries), list(load(path)) == entries)[1])
        def bad():
            with open(path, "a") as file: file.write("\n{oops\n")
            return "5" in raises(lambda: list(load(path)))
        check("store errors", bad)
        from ledger.search import find
        check("search", lambda: list(find(entries, text="FOOD", minimum=250, maximum=999)) == entries[2:] and list(find(entries)) == entries)
        print("; ".join(failed) or "all correct")
        """;

    [Fact]
    public Task AListOfIndependentItems() => RunAsync("list", Project,
        "Please do everything in TODO.md. When you are done all tests must pass, including the new ones.", root => CheckAsync(root, Check));

    [Fact]
    public Task ComplaintsWithACommonCause() => RunAsync("complaints", Complaints,
        "Please resolve all issues in ISSUES.md. When you are done all tests must pass, including the new ones.", root => CheckAsync(root, ComplaintsCheck));

    private static async Task<string> CheckAsync(string root, string check)
    {
        var script = Path.Combine(Path.GetTempPath(), $"ledger-check-{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(script, check, TestContext.Current.CancellationToken);
        try
        {
            var written = Directory.GetFiles(Path.Combine(root, "tests"), "test_*.py").Length - 1;
            var own = await PythonAsync(root, "-m", "unittest", "discover", "-s", "tests", "-t", ".");
            var hidden = await PythonAsync(root, script, root);
            return $"{hidden}; its own suite {(own.EndsWith("OK", StringComparison.Ordinal) ? "passes" : "fails")}, {written} new test files";
        }
        finally { File.Delete(script); }
    }

    [Fact]
    public Task OneSmallChange() => RunAsync("small", Project, "In ledger/entry.py, give memo the default \"(none)\" and adjust the test for it.", async root =>
    {
        var own = await PythonAsync(root, "-m", "unittest", "discover", "-s", "tests", "-t", ".");
        return (File.ReadAllText(Path.Combine(root, "ledger/entry.py")).Contains("\"(none)\"", StringComparison.Ordinal) ? "changed" : "NOT changed")
            + $"; its own suite {(own.EndsWith("OK", StringComparison.Ordinal) ? "passes" : "fails")}";
    });

    private static async Task<string> PythonAsync(string root, params string[] arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("python3", arguments)
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["PYTHONDONTWRITEBYTECODE"] = "1" }
        })!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        return ((await output) + (await error)).Trim();
    }

    private async Task RunAsync(string name, IReadOnlyDictionary<string, string> files, string request, Func<string, Task<string>> verify)
    {
        var live = LiveProvider.Require();
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = live.Configuration(cs, $"coding-lead-live-{Guid.NewGuid():N}");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        var managed = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-lead-live-" + Guid.NewGuid().ToString("N"));
        var workspaces = TestWorkspaces.Create(managed);
        try
        {
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await live.PrepareDatabaseAsync(connection, token);
            }
            await using var factory = new DatabaseApplicationFactory(cs, owner, managed, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new SubagentWorktreeLiveScenarioTests.SandboxedRuntime(workspaces)));
                live.ConfigureServices(services);
                services.AddHostedService<RunWorker>();
                services.AddHostedService<ConversationWakeWorker>();
                services.AddHostedService<SubagentWorker>();
            });
            using var client = factory.CreateClient();
            factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
            factory.Services.GetRequiredService<ServerRecoveryReadiness>().MarkJobsRecovered();
            await live.RegisterAsync(client, token);
            var agent = (await PostgresTestSupport.CreateConversation(client)).AgentId;
            var seed = Path.Combine(workspaces.EnsureAgentWorkspace(owner.Id, agent), "seed");
            foreach (var (path, content) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(seed, path))!);
                await File.WriteAllTextAsync(Path.Combine(seed, path), content, token);
            }
            var coding = factory.Services.GetRequiredService<CodingService>();
            var project = (await coding.CreateProjectAsync(owner.Id, "Ledger " + Guid.NewGuid().ToString("N")[..6], "main", agent, null, null,
                agent, "seed", token)).Project;
            var root = (await coding.CreateConversationAsync(owner.Id, project, agent, "Ledger", null, token)).Branch;
            await live.UseAsync(cs, root.ConversationId, token);
            var started = DateTime.UtcNow;
            using (var admitted = await client.PostAsJsonAsync($"/api/conversations/{root.ConversationId}/turns",
                new { content = request, requestId = "lead-live" }, token))
                Assert.Equal(System.Net.HttpStatusCode.Accepted, admitted.StatusCode);
            var finished = await SubagentWorktreeLiveScenarioTests.QuietAsync(cs, TimeSpan.FromMinutes(25), token);
            var outcome = await verify(coding.Worktree((await coding.Store.GetBranchAsync(owner.Id, root.ConversationId, token))!).ServerPath);
            await using var read = new NpgsqlConnection(cs);
            await read.OpenAsync(token);
            await using var measured = new NpgsqlCommand("""
                WITH calls AS (
                    SELECT te.*, te.provider_arguments_json::jsonb AS arguments FROM tool_executions te
                    WHERE te.conversation_id=@root AND te.provider_arguments_json IS JSON OBJECT)
                SELECT (SELECT count(*) FROM team_members), (SELECT count(*) FROM team_members WHERE isolation='worktree'),
                    COALESCE((SELECT max(at_once) FROM (SELECT (SELECT count(*) FROM subagent_tasks other JOIN runs o ON o.id=other.id
                        WHERE o.started_at<=r.started_at AND COALESCE(o.completed_at,'infinity')>r.started_at) AS at_once
                        FROM subagent_tasks t JOIN runs r ON r.id=t.id) overlap),0),
                    (SELECT count(*) FROM calls), (SELECT count(*) FROM calls WHERE provider_tool_name IN ('file_edit','file_create')),
                    (SELECT count(*) FROM calls WHERE provider_tool_name='git_sync' AND arguments->>'action'='start' AND status='succeeded'),
                    (SELECT count(*) FROM runs WHERE conversation_id=@root), (SELECT COALESCE(sum(prompt_tokens),0) FROM runs),
                    (SELECT COALESCE(sum(completion_tokens),0) FROM runs),
                    (SELECT string_agg(provider_tool_name || COALESCE(':' || (arguments->>'action'),'') || CASE WHEN status='succeeded' THEN '' ELSE '!' END, ' ' ORDER BY requested_at,sequence) FROM calls),
                    (SELECT string_agg(DISTINCT status || COALESCE(' (' || error || ')',''), ', ') FROM runs WHERE status<>'succeeded'),
                    (SELECT count(*) FROM team_messages WHERE kind='message' AND sender_conversation_id=@root),
                    (SELECT count(*) FROM team_messages WHERE kind='message' AND sender_conversation_id<>@root),
                    (SELECT count(*) FROM team_messages WHERE kind='post'),
                    (SELECT count(*) FROM (SELECT te.provider_arguments_json::jsonb->>'path' FROM tool_executions te
                        WHERE te.provider_tool_name IN ('file_edit','file_create') AND te.status='succeeded' AND te.provider_arguments_json IS JSON OBJECT
                        GROUP BY 1 HAVING count(DISTINCT te.conversation_id)>1) shared),
                    (SELECT string_agg(sender.handle || ': ' || left(message.body,300), E'\n    message ' ORDER BY message.created_at)
                        FROM team_messages message JOIN team_members sender ON sender.conversation_id=message.sender_conversation_id WHERE message.kind<>'task')
                """, read);
            measured.Parameters.AddWithValue("root", root.ConversationId);
            await using var reader = await measured.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            SubagentLiveScenarioTests.Record(output, $"LEAD {name}: subagents {reader.GetInt64(0)} (worktree {reader.GetInt64(1)}, at once {reader.GetInt64(2)}), " +
                $"main agent: calls {reader.GetInt64(3)}, edits {reader.GetInt64(4)}, merges {reader.GetInt64(5)}, runs {reader.GetInt64(6)}; " +
                $"messages: lead {reader.GetInt64(11)}, subagents {reader.GetInt64(12)}, board {reader.GetInt64(13)}; files changed by several {reader.GetInt64(14)}; " +
                $"{(DateTime.UtcNow - started).TotalSeconds:F0} s{(finished ? "" : " (NOT FINISHED)")}, prompt {reader.GetInt64(7)}, completion {reader.GetInt64(8)}; result: {outcome}" +
                $"\n    [{(reader.IsDBNull(9) ? "" : reader.GetString(9))}]{(reader.IsDBNull(10) ? "" : "\n    not succeeded: " + TextBounds.Truncate(reader.GetString(10), 400))}" +
                (reader.IsDBNull(15) ? "" : "\n    message " + reader.GetString(15)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            foreach (var file in Directory.EnumerateFiles(managed, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(managed, recursive: true);
        }
    }
}
