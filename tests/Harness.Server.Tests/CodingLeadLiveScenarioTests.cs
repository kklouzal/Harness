using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Does the main agent of a coding conversation lead (docs/coding.md#the-main-agent-leads) when nobody tells it to? The
/// requests here name the work and never subagents. <see cref="AListOfIndependentItems"/> is work to split,
/// <see cref="ComplaintsWithACommonCause"/> work whose parts touch, <see cref="ARoadmapInStages"/> longer work whose stages build
/// on each other (give it a server that advertises a small context window, and history is compacted on the way), and <see cref="OneSmallChange"/> work the lead should do
/// itself. They check the resulting files; how the work was done is recorded, not asserted, because it is the measurement:
/// subagents created, how many with a worktree of their own, the most at work at once, the main agent's own calls and edits,
/// merges, messages, files that more than one agent changed, the task ledger's end and how often Harness sent the lead on, time
/// and tokens. HARNESS_TEST_TASK_LEDGER=off runs a lead without the ledger, for comparison. Opt-in like
/// <see cref="SubagentWorktreeLiveScenarioTests"/>, whose runtime it uses.
/// </summary>
public sealed class CodingLeadLiveScenarioTests(ITestOutputHelper output)
{
    // Three complaints about three modules, each with a fault of its own, and one fault in the helper all three use.
    private static readonly Dictionary<string, string> Complaints = new()
    {
        ["README.md"] = "# books\n\nA small bookkeeping library. `books/` is the package, `tests/` its unittest suite\n(`python3 -m unittest discover -s tests`). Standard library only.\n",
        ["ISSUES.md"] = """
            # Open issues

            1. Monthly total (`books/report.py`): a refund (negative cents) raises the total instead of lowering it. Another user says the
               total for January is too low although every entry is in the books.
            2. Export (`books/export.py`): a memo with a comma shifts the columns in the spreadsheet. The March export also has fewer lines
               than the month has entries.
            3. Budget (`books/budget.py`): a month that meets its limit exactly is reported as over budget, and a large purchase at the end
               of May did not count.

            Every fix needs a test under `tests/`.

            """,
        ["books/__init__.py"] = "from books.entry import Entry\n\n__all__ = [\"Entry\"]\n",
        ["books/entry.py"] = "from dataclasses import dataclass\n\n\n@dataclass(frozen=True)\nclass Entry:\n    date: str  # \"YYYY-MM-DD\"\n    cents: int\n    memo: str = \"\"\n",
        ["books/months.py"] = "def bounds(month):\n    \"\"\"The first and last date of a month \"YYYY-MM\".\"\"\"\n    return month + \"-01\", month + \"-30\"\n\n\n" +
            "def entries_in(entries, month):\n    first, last = bounds(month)\n    return [entry for entry in entries if first <= entry.date <= last]\n",
        ["books/report.py"] = "from books.months import entries_in\n\n\ndef monthly_total(entries, month):\n    return sum(abs(entry.cents) for entry in entries_in(entries, month))\n",
        ["books/export.py"] = "from books.months import entries_in\n\n\ndef export_month(path, entries, month):\n    \"\"\"Writes the month's entries as CSV lines: date, cents, memo.\"\"\"\n" +
            "    with open(path, \"w\", encoding=\"utf-8\") as file:\n        for entry in entries_in(entries, month):\n            file.write(f\"{entry.date},{entry.cents},{entry.memo}\\n\")\n",
        ["books/budget.py"] = "from books.months import entries_in\n\n\ndef over_budget(entries, month, limit):\n    \"\"\"Whether the month's spending is above the limit (cents).\"\"\"\n" +
            "    return sum(entry.cents for entry in entries_in(entries, month)) >= limit\n",
        ["tests/__init__.py"] = "",
        ["tests/test_entry.py"] = "import unittest\n\nfrom books import Entry\n\n\nclass EntryTests(unittest.TestCase):\n    def test_defaults(self):\n        self.assertEqual(Entry(\"2026-01-02\", 5).memo, \"\")\n",
    };

    private static readonly Dictionary<string, string> Roadmap = new()
    {
        ["README.md"] = "# books\n\nA small bookkeeping tool. `books/` is the package, `tests/` its unittest suite\n(`python3 -m unittest discover -s tests`). Standard library only.\n",
        ["ROADMAP.md"] = """
            # Roadmap

            Build the bookkeeping tool in this order: every stage uses the one before it. Negative cents are spending, positive cents income.
            Every item needs its own test file under `tests/`.

            ## Stage 1: foundations

            1. `books/money.py`: `parse_amount(text)` returns an int of cents for "12", "12.5", "12.50", "-3.07", "1,234.56" and surrounding
               spaces, and raises ValueError for anything else ("", "1.234", "abc", "1,23"). `format_amount(cents)` is its inverse with two
               decimals and thousands commas: "1,234.56", "-3.07", "0.00".
            2. `books/dates.py`: `parse_date(text)` returns "YYYY-MM-DD" for "2026-01-05", "2026-1-5" and "5 Jan 2026" (English month
               abbreviations, any case) and raises ValueError for anything else, impossible dates included. `month_of(date)` returns "YYYY-MM".
            3. `books/rules.py`: `load_rules(text)` reads one `pattern = category` per line into a list of (pattern, category), skipping blank
               lines and lines that start with `#`; a line without `=` raises ValueError naming its line number. `categorize(memo, rules)`
               returns the category of the first rule whose pattern occurs in the memo, ignoring case, or "other".

            ## Stage 2: features on the foundations

            4. `books/importer.py`: `read_csv(path)` reads a CSV file with the header `date,amount,memo` into a list of Entry, using items 1
               and 2. A bad row raises ValueError naming its line number in the file (the header is line 1).
            5. `books/store.py`: `save(path, entries)` and `load(path)` keep entries as JSON lines with the keys date, cents and memo. `load`
               returns an empty list for a missing file.
            6. `books/report.py`: `monthly_totals(entries)` returns a dict month to cents and `category_totals(entries, rules)` a dict category
               to cents, both with sorted keys. `format_table(totals)` returns one line per key: the key padded to 12 on the right, then
               `format_amount` right-aligned to 12.
            7. `books/budget.py`: `load_limits(text)` reads one `category = amount` per line (same rules as item 3) into a dict category to
               cents. `overspent(entries, rules, limits)` returns a sorted list of (month, category, cents over the limit), where only spending
               counts and a month that meets its limit exactly is not over.
            8. `books/search.py`: `find(entries, text=None, minimum=None, maximum=None)` filters by memo text (ignoring case) and inclusive
               cents bounds.
            9. `books/duplicates.py`: `find_duplicates(entries)` returns a list of lists: entries with the same date, the same cents and the
               same memo ignoring case and surrounding spaces, only groups of two or more, in order of first appearance.

            ## Stage 3: the program

            10. `books/cli.py` with `main(argv)` and `books/__main__.py`, so that `python3 -m books --store FILE COMMAND` works:
                `import CSV` adds the CSV's entries to the store and prints `imported N`; `report` prints the monthly table;
                `report --rules FILE` prints the category table instead; `find TEXT` prints one line per entry: date, two spaces, the amount
                right-aligned to 12, two spaces, memo.
            11. In the same program: `budget --rules FILE --limits FILE` prints `MONTH CATEGORY over by AMOUNT` per line, or `within budget`;
                `duplicates` prints each group as `N x DATE AMOUNT MEMO` with its first entry's memo, or `no duplicates`. A ValueError anywhere
                ends the program with exit code 2 and `error: MESSAGE` on standard error.
            12. `README.md`: a Usage section that shows every command, and `tests/test_end_to_end.py`, which imports a CSV and runs every
                command through `main`.

            """,
        ["books/__init__.py"] = "from books.entry import Entry\n\n__all__ = [\"Entry\"]\n",
        ["books/entry.py"] = "from dataclasses import dataclass\n\n\n@dataclass(frozen=True)\nclass Entry:\n    date: str  # \"YYYY-MM-DD\"\n    cents: int\n    memo: str = \"\"\n",
        ["tests/__init__.py"] = "",
        ["tests/test_entry.py"] = "import unittest\n\nfrom books import Entry\n\n\nclass EntryTests(unittest.TestCase):\n    def test_defaults(self):\n        self.assertEqual(Entry(\"2026-01-02\", 5).memo, \"\")\n",
    };

    private static readonly Dictionary<string, string> Project = new()
    {
        ["README.md"] = "# books\n\nA small bookkeeping library. `books/` is the package, `tests/` its unittest suite\n(`python3 -m unittest discover -s tests`). Standard library only.\n",
        ["TODO.md"] = """
            # To do

            1. `books/money.py`: `parse_amount(text)` returns an int of cents. Accept "12", "12.5", "12.50", "-3.07", "1,234.56"
               and surrounding spaces; raise ValueError for anything else (empty text, "1.234", "abc", "1,23").
            2. `books/report.py`: `monthly_totals(entries)` returns a dict from "YYYY-MM" to the sum of `entry.cents`, with its keys
               in ascending order. `format_table(totals)` returns one line per month, "YYYY-MM" then the amount in units with two
               decimals, right-aligned to width 12, for example "2026-01       12.50".
            3. `books/store.py`: `save(path, entries)` and `load(path)` keep entries as JSON lines, one object per entry with the
               keys date, cents and memo. `load` skips blank lines and raises ValueError naming the line number for a bad line.
            4. `books/search.py`: `find(entries, text=None, minimum=None, maximum=None)` returns the entries whose memo contains
               `text` (ignoring case) and whose cents lie within the inclusive bounds; every filter is optional.

            Each item needs its own test file under `tests/`.

            """,
        ["books/__init__.py"] = "from books.entry import Entry\n\n__all__ = [\"Entry\"]\n",
        ["books/entry.py"] = "from dataclasses import dataclass\n\n\n@dataclass(frozen=True)\nclass Entry:\n    date: str  # \"YYYY-MM-DD\"\n    cents: int\n    memo: str = \"\"\n",
        ["books/money.py"] = "def parse_amount(text):\n    raise NotImplementedError\n",
        ["books/report.py"] = "def monthly_totals(entries):\n    raise NotImplementedError\n\n\ndef format_table(totals):\n    raise NotImplementedError\n",
        ["books/store.py"] = "def save(path, entries):\n    raise NotImplementedError\n\n\ndef load(path):\n    raise NotImplementedError\n",
        ["books/search.py"] = "def find(entries, text=None, minimum=None, maximum=None):\n    raise NotImplementedError\n",
        ["tests/__init__.py"] = "",
        ["tests/test_entry.py"] = "import unittest\n\nfrom books import Entry\n\n\nclass EntryTests(unittest.TestCase):\n    def test_defaults(self):\n        self.assertEqual(Entry(\"2026-01-02\", 5).memo, \"\")\n",
    };

    private const string RoadmapCheck = """
        import os, subprocess, sys, tempfile
        root = sys.argv[1]
        sys.path.insert(0, root)
        failed = []
        def check(name, test):
            try:
                assert test()
            except BaseException as error:
                failed.append(f"{name} ({type(error).__name__} {str(error)[:60]})")
        def raises(call):
            try:
                call()
            except ValueError as error:
                return str(error) or "ValueError"
            return ""
        def temp(name, text=None):
            path = os.path.join(folder, name)
            if text is not None:
                with open(path, "w", encoding="utf-8") as file: file.write(text)
            return path
        folder = tempfile.mkdtemp()
        def money():
            from books.money import parse_amount as p, format_amount as f
            return [p(t) for t in ("12", "12.5", "12.50", "-3.07", "1,234.56", " 7 ")] == [1200, 1250, 1250, -307, 123456, 700] \
                and all(raises(lambda t=t: p(t)) for t in ("", "1.234", "abc", "1,23")) and [f(c) for c in (123456, -307, 0)] == ["1,234.56", "-3.07", "0.00"]
        def dates():
            from books.dates import parse_date as p, month_of
            return [p(t) for t in ("2026-01-05", "2026-1-5", "5 Jan 2026", "5 JAN 2026")] == ["2026-01-05"] * 4 and month_of("2026-01-05") == "2026-01" \
                and all(raises(lambda t=t: p(t)) for t in ("", "2026-02-30", "5 Foo 2026", "05/01/2026"))
        RULES = "# comment\n\nrent = housing\nCafe = food\nmarket=food\n"
        def rules():
            from books.rules import load_rules, categorize
            r = load_rules(RULES)
            return list(map(tuple, r)) == [("rent", "housing"), ("Cafe", "food"), ("market", "food")] and categorize("RENT May", r) == "housing" \
                and categorize("the cafe", r) == "food" and categorize("x", r) == "other" and "2" in raises(lambda: load_rules("a = b\nbad\n"))
        CSV = 'date,amount,memo\n2026-01-31,"-1,000.00",Rent\n5 Feb 2026,-12.50,"Cafe, corner"\n2026-2-5,-12.5,"cafe, corner "\n2026-02-28,2500,Salary\n'
        def importer():
            from books import Entry
            from books.importer import read_csv
            got = read_csv(temp("a.csv", CSV))
            return [(e.date, e.cents) for e in got] == [("2026-01-31", -100000), ("2026-02-05", -1250), ("2026-02-05", -1250), ("2026-02-28", 250000)] \
                and got[1].memo == "Cafe, corner" and "3" in raises(lambda: read_csv(temp("b.csv", "date,amount,memo\n2026-01-01,1,a\nbad,1,b\n")))
        def store():
            from books import Entry
            from books.store import save, load
            entries = [Entry("2026-01-01", 5, "é"), Entry("2026-01-02", -5)]
            save(temp("s.jsonl"), entries)
            return list(load(temp("s.jsonl"))) == entries and list(load(temp("none.jsonl"))) == []
        def report():
            from books import Entry
            from books.report import monthly_totals, category_totals, format_table
            e = [Entry("2026-02-01", -100, "Rent"), Entry("2026-01-09", 1000, "gift"), Entry("2026-02-10", -250, "Cafe")]
            r = [("rent", "housing"), ("cafe", "food")]
            return list(monthly_totals(e).items()) == [("2026-01", 1000), ("2026-02", -350)] \
                and list(category_totals(e, r).items()) == [("food", -250), ("housing", -100), ("other", 1000)] \
                and format_table({"2026-01": 123456}).rstrip("\n") == "2026-01".ljust(12) + "1,234.56".rjust(12)
        def budget():
            from books import Entry
            from books.budget import load_limits, overspent
            e = [Entry("2026-02-01", -100, "Rent"), Entry("2026-02-03", -250, "Cafe"), Entry("2026-02-04", 900, "cafe refund"), Entry("2026-01-04", -300, "cafe")]
            r = [("rent", "housing"), ("cafe", "food")]
            return dict(load_limits("food = 2.00\nhousing = 1\n")) == {"food": 200, "housing": 100} \
                and list(map(tuple, overspent(e, r, {"food": 200, "housing": 100}))) == [("2026-01", "food", 100), ("2026-02", "food", 50)]
        def search():
            from books import Entry
            from books.search import find
            e = [Entry("2026-01-09", 1000, "food"), Entry("2026-01-10", 250, "Food out"), Entry("2026-02-01", 100, "Rent")]
            return list(find(e, text="FOOD", minimum=250, maximum=999)) == [e[1]] and list(find(e)) == e
        def duplicates():
            from books import Entry
            from books.duplicates import find_duplicates
            a, b, c = Entry("2026-01-01", 5, "X"), Entry("2026-01-01", 5, " x "), Entry("2026-01-01", 6, "x")
            return [list(g) for g in find_duplicates([c, a, b])] == [[a, b]]
        def run(*args):
            return subprocess.run([sys.executable, "-m", "books", "--store", temp("cli.jsonl"), *args], cwd=root, capture_output=True, text=True, timeout=30)
        def cli():
            temp("r.txt", RULES)
            first = run("import", temp("c.csv", CSV)); table = run("report"); cats = run("report", "--rules", temp("r.txt")); found = run("find", "salary")
            return first.stdout.strip() == "imported 4" and table.stdout.splitlines() == ["2026-01".ljust(12) + "-1,000.00".rjust(12), "2026-02".ljust(12) + "2,475.00".rjust(12)] \
                and cats.stdout.splitlines()[0] == "food".ljust(12) + "-25.00".rjust(12) and found.stdout.splitlines() == ["2026-02-28  " + "2,500.00".rjust(12) + "  Salary"]
        def cli_more():
            over = run("budget", "--rules", temp("r.txt"), "--limits", temp("l.txt", "food = 20\n")); fine = run("budget", "--rules", temp("r.txt"), "--limits", temp("m.txt", "food = 25\n"))
            dup = run("duplicates"); bad = run("import", temp("bad.csv", "date,amount,memo\nx,1,b\n"))
            return over.stdout.strip() == "2026-02 food over by 5.00" and fine.stdout.strip() == "within budget" and dup.stdout.strip() == "2 x 2026-02-05 -12.50 Cafe, corner" \
                and bad.returncode == 2 and bad.stderr.startswith("error: ")
        def readme():
            text = open(os.path.join(root, "README.md"), encoding="utf-8").read()
            return "usage" in text.lower() and all(c in text for c in ("import", "report", "find", "budget", "duplicates")) and os.path.exists(os.path.join(root, "tests/test_end_to_end.py"))
        tests = (money, dates, rules, importer, store, report, budget, search, duplicates, cli, cli_more, readme)
        for test in tests: check(test.__name__, test)
        print(f"{len(tests) - len(failed)} of {len(tests)} items correct" + (": " + "; ".join(failed) if failed else ""))
        """;

    private const string ComplaintsCheck = """
        import csv, os, sys, tempfile
        sys.path.insert(0, sys.argv[1])
        from books import Entry
        from books.report import monthly_total
        from books.export import export_month
        from books.budget import over_budget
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
        from books import Entry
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
        from books.money import parse_amount as p
        check("money", lambda: [p(t) for t in ("12", "12.5", "12.50", "-3.07", "1,234.56", " 7 ")] == [1200, 1250, 1250, -307, 123456, 700])
        check("money errors", lambda: all(raises(lambda t=t: p(t)) for t in ("", "1.234", "abc", "1,23")))
        from books.report import monthly_totals, format_table
        entries = [Entry("2026-02-01", 100, "Rent"), Entry("2026-01-09", 1000, "food"), Entry("2026-01-10", 250, "Food out")]
        check("report", lambda: list(monthly_totals(entries).items()) == [("2026-01", 1250), ("2026-02", 100)])
        check("table", lambda: format_table({"2026-01": 1250}).rstrip("\n") == "2026-01" + "12.50".rjust(12))
        from books.store import save, load
        path = os.path.join(tempfile.mkdtemp(), "entries.jsonl")
        check("store", lambda: (save(path, entries), list(load(path)) == entries)[1])
        def bad():
            with open(path, "a") as file: file.write("\n{oops\n")
            return "5" in raises(lambda: list(load(path)))
        check("store errors", bad)
        from books.search import find
        check("search", lambda: list(find(entries, text="FOOD", minimum=250, maximum=999)) == entries[2:] and list(find(entries)) == entries)
        print("; ".join(failed) or "all correct")
        """;

    [Fact]
    public Task AListOfIndependentItems() => RunAsync("list", Project,
        "Please do everything in TODO.md. When you are done all tests must pass, including the new ones.", root => CheckAsync(root, Check));

    [Fact]
    public Task ComplaintsWithACommonCause() => RunAsync("complaints", Complaints,
        "Please resolve all issues in ISSUES.md. When you are done all tests must pass, including the new ones.", root => CheckAsync(root, ComplaintsCheck));

    [Fact]
    public Task ARoadmapInStages() => RunAsync("roadmap", Roadmap,
        "Please carry out ROADMAP.md completely, all three stages. When you are done all tests must pass, including the new ones.",
        root => CheckAsync(root, RoadmapCheck), minutes: 75);

    private static async Task<string> CheckAsync(string root, string check)
    {
        var script = Path.Combine(Path.GetTempPath(), $"books-check-{Guid.NewGuid():N}.py");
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
    public Task OneSmallChange() => RunAsync("small", Project, "In books/entry.py, give memo the default \"(none)\" and adjust the test for it.", async root =>
    {
        var own = await PythonAsync(root, "-m", "unittest", "discover", "-s", "tests", "-t", ".");
        return (File.ReadAllText(Path.Combine(root, "books/entry.py")).Contains("\"(none)\"", StringComparison.Ordinal) ? "changed" : "NOT changed")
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

    private async Task RunAsync(string name, IReadOnlyDictionary<string, string> files, string request, Func<string, Task<string>> verify,
        int minutes = 25)
    {
        var live = LiveProvider.Require();
        var withLedger = Environment.GetEnvironmentVariable("HARNESS_TEST_TASK_LEDGER") != "off";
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
                if (!withLedger)
                {
                    await using var off = new NpgsqlCommand("UPDATE runtime_settings SET task_ledger_enabled=FALSE", connection);
                    await off.ExecuteNonQueryAsync(token);
                }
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
            var project = (await coding.CreateProjectAsync(owner.Id, "Books " + Guid.NewGuid().ToString("N")[..6], "main", agent, null, null,
                agent, "seed", token)).Project;
            var root = (await coding.CreateConversationAsync(owner.Id, project, agent, "Books", null, token)).Branch;
            await live.UseAsync(cs, root.ConversationId, token);
            var started = DateTime.UtcNow;
            using (var admitted = await client.PostAsJsonAsync($"/api/conversations/{root.ConversationId}/turns",
                new { content = request, requestId = "lead-live" }, token))
                Assert.Equal(System.Net.HttpStatusCode.Accepted, admitted.StatusCode);
            var finished = await SubagentWorktreeLiveScenarioTests.QuietAsync(cs, TimeSpan.FromMinutes(minutes), token);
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
                        FROM team_messages message JOIN team_members sender ON sender.conversation_id=message.sender_conversation_id WHERE message.kind<>'task'),
                    (SELECT count(*) FROM conversation_compactions),
                    (SELECT count(*) FROM task_ledger_revisions),
                    (SELECT count(*) FROM conversation_wakes WHERE kind='ledger' AND delivered_at IS NOT NULL)
                """, read);
            measured.Parameters.AddWithValue("root", root.ConversationId);
            string ledger;
            await using (var transaction = await read.BeginTransactionAsync(token))
                ledger = await TaskLedgerStore.ReadViewAsync(read, transaction, owner.Id, root.ConversationId, token) is not { } view ? withLedger ? "none" : "off"
                    : $"{view.Goal}\n    part " + string.Join("\n    part ", view.Parts.Select(part =>
                        $"{part.Id} [{part.State}{(part.Agents.Count == 0 ? "" : ": " + string.Join(", ", part.Agents))}] {part.Title}{(part.Note is null ? "" : " (" + part.Note + ")")}"));
            await using var reader = await measured.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            SubagentLiveScenarioTests.Record(output, $"LEAD {name}: subagents {reader.GetInt64(0)} (worktree {reader.GetInt64(1)}, at once {reader.GetInt64(2)}), " +
                $"main agent: calls {reader.GetInt64(3)}, edits {reader.GetInt64(4)}, merges {reader.GetInt64(5)}, runs {reader.GetInt64(6)}; " +
                $"messages: lead {reader.GetInt64(11)}, subagents {reader.GetInt64(12)}, board {reader.GetInt64(13)}; files changed by several {reader.GetInt64(14)}; compactions {reader.GetInt64(16)}; " +
                $"{(DateTime.UtcNow - started).TotalSeconds:F0} s{(finished ? "" : " (NOT FINISHED)")}, prompt {reader.GetInt64(7)}, completion {reader.GetInt64(8)}; result: {outcome}" +
                $"\n    [{(reader.IsDBNull(9) ? "" : reader.GetString(9))}]{(reader.IsDBNull(10) ? "" : "\n    not succeeded: " + TextBounds.Truncate(reader.GetString(10), 400))}" +
                $"\n    ledger: changed {reader.GetInt64(17)} times, sent on {reader.GetInt64(18)} times; {ledger}" +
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
