using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Project-wide diagnostics through real git and the real run loop (ledger §B1–§B4): the analysis
// identity and its skips, scoped merges, failures that keep earlier results, the language servers'
// known diagnostics, the per-turn frame and the stable prompt prefix, the tool's project scope and
// the cache's retention.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>A project-check runner returning whatever the test sets, recording each request.</summary>
    private sealed class FakeProjectChecks : IProjectCheckRunner
    {
        internal readonly ConcurrentQueue<(ExecRootDescriptor Root, IReadOnlyList<string>? Packs, IReadOnlyList<string>? Changed)> Calls = new();
        internal Func<IReadOnlyList<string>?, ProjectCheckReply> Reply { get; set; } = _ => new([]);

        public Task<ProjectCheckReply> RunAsync(ExecRootDescriptor root, IReadOnlyList<string>? packIds, IReadOnlyList<string>? changedPaths,
            CancellationToken cancellationToken)
        {
            Calls.Enqueue((root, packIds, changedPaths));
            return Task.FromResult(Reply(changedPaths));
        }
    }

    /// <summary>The sidecar's diagnostics listing only (the analyzer's single language-runtime call).</summary>
    private sealed class ListingRuntime : IExecRuntime
    {
        internal readonly ConcurrentQueue<LanguageDiagnosticsRequest> Requests = new();
        internal Func<LanguageDiagnosticsReply> Reply { get; set; } = () => new(LanguageStatus.Ok, null, [], 0, false);

        public Task<T> PostLanguageRuntimeAsync<T>(string path, object request, TimeSpan budget, CancellationToken cancellationToken)
        {
            Assert.Equal("v1/language/diagnostics", path);
            Requests.Enqueue((LanguageDiagnosticsRequest)request);
            return Task.FromResult((T)(object)Reply());
        }

        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed record DiagnosticsRig(CodingRig Coding, FakeProjectChecks Checks, ListingRuntime Listing, ProjectDiagnosticsStore Store,
        ProjectAnalysisExecutor Executor, ProjectDiagnosticsScheduler Scheduler, ProjectDiagnosticsService Service);

    private static DiagnosticsRig DiagnosticsRigFor(CodingRig rig, string connectionString)
    {
        var packs = new TestPackSource(ProjectDiagnosticsTests.Pack("rust", "1"));
        var listing = new ListingRuntime();
        var tools = new LanguageToolService(packs, new TestOwnerRuntimes(listing), rig.Store.GetLanguageSettingsAsync);
        var checks = new FakeProjectChecks();
        var store = new ProjectDiagnosticsStore(connectionString);
        var executor = new ProjectAnalysisExecutor(rig.Service, tools, new TestOwnerRuntimes(listing), checks, store, NullLogger<ProjectAnalysisExecutor>.Instance);
        // Not started: the tests run analyses themselves, so every step is deterministic.
        var scheduler = new ProjectDiagnosticsScheduler(executor, NullLogger<ProjectDiagnosticsScheduler>.Instance);
        var service = new ProjectDiagnosticsService(store, scheduler, tools, NullLogger<ProjectDiagnosticsService>.Instance);
        var hooks = new CodingRunHooks(rig.Service, NullLogger<CodingRunHooks>.Instance, diagnostics: service);
        return new(rig with { Hooks = hooks }, checks, listing, store, executor, scheduler, service);
    }

    private static ProjectCheckResult Clippy(IReadOnlyList<string>? checkedPaths, params ProjectCheckItem[] items) =>
        new("rust", "clippy", "ok", 40, 2, false,
            new(items.Count(item => item.Severity == "error"), items.Count(item => item.Severity == "warning"),
                items.Count(item => item.Severity == "info"), items.Count(item => item.Severity == "hint")),
            items, ScopedPaths: checkedPaths);

    private static async Task<long> CountAsync(string connectionString, string sql, Guid conversation)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("c", conversation);
        return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private static string LastUserContent(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

    /// <summary>Running when the analysis first looks, stopped (an idle drain) from then on.</summary>
    private sealed class StopsAfterFirstLook(TestOwnerRuntimes inner) : IOwnerRuntimes
    {
        private int _looks;
        public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken) =>
            inner.AcquireAsync(owner, purpose, cancellationToken);
        public IExecRuntime? TryRunning(Guid owner) => Interlocked.Increment(ref _looks) == 1 ? inner.TryRunning(owner) : null;
        public INativeWorkerClient? TryRunningNative(Guid owner) => null;
        public IReadOnlyCollection<Guid> RunningOwners => [];
        public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) => inner.GetStatusAsync(owner, cancellationToken);
        public void MarkActivity(Guid owner) { }
        public Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken) =>
            inner.StopForAccountAsync(owner, cancellationToken);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerProjectDiagnosticsCases
    {
        [PostgreSqlFact]
        public async Task ProjectDiagnosticsFrameFollowsTheAnalysisAcrossTurnsWithoutTouchingThePromptPrefix()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var diagnostics = DiagnosticsRigFor(rig, fixture.ConnectionString);
                diagnostics.Checks.Reply = _ => new([Clippy(null,
                    new ProjectCheckItem("src/main.rs", 3, 5, "error", "mismatched types", "rustc", "E0308"),
                    new("src/main.rs", 7, 1, "warning", "unused variable: `x`", "clippy", "unused_variables"))]);

                // Turn 1: nothing analysed yet, so no frame; the never-analysed worktree is queued at once.
                var first = await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "create", FileTools.CreateName, new { path = "src/main.rs", content = "fn main() {}\n" }));
                Assert.Equal("Second user", LastUserContent(first[0]));
                Assert.Equal(ProjectAnalysisActivity.Queued, diagnostics.Scheduler.Activity(fixture.ConversationId));

                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, fixture.ConversationId, false, false, token));
                var (root, packs, changed) = Assert.Single(diagnostics.Checks.Calls);
                // An automatic analysis's checks never start the Pod.
                Assert.Equal(ExecRootDescriptor.Worktree(fixture.UserId, fixture.AgentId, rig.ProjectId, fixture.ConversationId, CodingMode.Plan).IfRunning(), root);
                Assert.True(root.RunningOnly);
                Assert.Equal(["rust"], packs);
                Assert.Null(changed); // the first analysis covers the whole root
                // The language servers are asked for what they already know, under the conversation's own descriptor.
                var listing = Assert.Single(diagnostics.Listing.Requests);
                Assert.True(listing.Directory);
                Assert.Equal(0, listing.WaitMilliseconds);
                Assert.Equal(CodingMode.Build, CodingModes.Parse(listing.Root.Mode!));

                // Unchanged source: nothing runs again, and the cheap path does not touch git.
                var gitCalls = rig.Runtime.Calls.Count;
                Assert.Equal(ProjectAnalysisOutcome.Skipped, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, fixture.ConversationId, false, false, token));
                Assert.Equal(gitCalls, rig.Runtime.Calls.Count);
                // An explicit request captures the tree, finds the complete analysis current, and skips too.
                Assert.Equal(ProjectAnalysisOutcome.Skipped, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, fixture.ConversationId, true, false, token));
                Assert.Single(diagnostics.Checks.Calls);
                // The owner's Re-run analyses again all the same, over the whole root: installed dependencies and the
                // toolchain are not part of the identity, and a person asked for it.
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, fixture.ConversationId, false, true, token));
                Assert.Equal(2, diagnostics.Checks.Calls.Count);
                Assert.Null(diagnostics.Checks.Calls.Last().Changed);

                // Turn 2: the summary frame at the input, after the coding notice's place; the system prompt is unchanged.
                await QueueRunAsync(fixture, "Fix the errors");
                var second = await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "status", GitTools.InspectName, new { action = "status" }));
                var input = LastUserContent(second[0]);
                Assert.StartsWith(ProjectDiagnosticsFrames.BlockOpen + "\nProject analysis of commit ", input);
                Assert.Contains(": 1 error, 1 warning in 1 file.\n", input);
                Assert.Contains("Top files: src/main.rs (1 error, 1 warning).\n", input);
                Assert.Contains("- src/main.rs:3:5 error [rustc E0308]: mismatched types\n", input);
                Assert.Contains(ProjectDiagnosticsFrames.DetailsLine, input);
                Assert.EndsWith(ProjectDiagnosticsFrames.BlockClose + "\n\nFix the errors", input);
                var system = first[0].GetProperty("messages")[0].GetProperty("content").GetString();
                Assert.Equal(system, second[0].GetProperty("messages")[0].GetProperty("content").GetString());
                Assert.DoesNotContain(ProjectDiagnosticsFrames.BlockOpen, system);

                // Turn 3, nothing changed: no new frame, and turn 2's input replays byte for byte (the cached prefix holds).
                await QueueRunAsync(fixture, "Anything else?");
                var third = await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "status", GitTools.InspectName, new { action = "status" }));
                Assert.Equal("Anything else?", LastUserContent(third[0]));
                var previous = second[0].GetProperty("messages").EnumerateArray().Select(message => message.GetRawText()).ToArray();
                var replayed = third[0].GetProperty("messages").EnumerateArray().Take(previous.Length).Select(message => message.GetRawText()).ToArray();
                Assert.Equal(previous, replayed);
                Assert.Equal(1L, await CountAsync(fixture.ConnectionString,
                    "SELECT count(*) FROM project_diagnostic_frames f JOIN runs r ON r.id = f.run_id WHERE r.conversation_id = @c", fixture.ConversationId));

                // New problems after a file change: the next turn is told again.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "src", "main.rs"), "fn main() { let y = 1; }\n", token);
                diagnostics.Checks.Reply = changedPaths => new([Clippy(changedPaths, new ProjectCheckItem("src/main.rs", 1, 17, "warning", "unused variable: `y`", "clippy", null))]);
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, fixture.ConversationId, true, false, token));
                Assert.Equal(["src/main.rs"], diagnostics.Checks.Calls.Last().Changed);
                await QueueRunAsync(fixture, "And now?");
                var fourth = await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "status", GitTools.InspectName, new { action = "status" }));
                var fourthInput = LastUserContent(fourth[0]);
                Assert.Contains(" with uncommitted changes, ", fourthInput); // analysed before the turn commit
                Assert.Contains(": 1 warning in 1 file.\n", fourthInput);
                Assert.DoesNotContain("Files changed after this analysis", fourthInput);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ProjectDiagnosticsMergesKeepTheItemBoundAndTheSummaryHoldsWhatTheFrameShows()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var diagnostics = DiagnosticsRigFor(rig, fixture.ConnectionString);
                await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "a", FileTools.CreateName, new { path = "a.rs", content = "a\n" }),
                    FunctionCall(1, "b", FileTools.CreateName, new { path = "b.rs", content = "b\n" }));
                var conversation = fixture.ConversationId;
                var longPath = string.Join('/', Enumerable.Repeat(new string('p', 200), 4)) + ".rs";
                diagnostics.Checks.Reply = _ => new([Clippy(null, [
                    new ProjectCheckItem(longPath, 1, 1, "error", "first line\n" + new string('m', 400), "rustc", null),
                    .. Enumerable.Range(1, 1_500).Select(line => new ProjectCheckItem("a.rs", line, 1, "warning", "a", "clippy", null))])]);
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, false, false, token));
                var first = (await diagnostics.Store.LoadSummaryAsync(fixture.UserId, conversation, token))!;
                // Stored as the frame shows them: paths at 100 and messages at 160 characters, on one line.
                var sample = first.Summary.Samples[0];
                Assert.Equal((ProjectDiagnosticsFrames.MaximumPath, ProjectDiagnosticsFrames.MaximumSampleMessage), (sample.Path.Length, sample.Message.Length));
                Assert.StartsWith("first line m", sample.Message);
                Assert.All(first.Summary.TopFiles, file => Assert.True(file.Path.Length <= ProjectDiagnosticsFrames.MaximumPath));

                // A scoped result merged into it would exceed 2,000 items: the lowest-ranked go, totals count every finding.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "b.rs"), "b changed\n", token);
                diagnostics.Checks.Reply = changed => new([Clippy(changed,
                    [.. Enumerable.Range(1, 1_000).Select(line => new ProjectCheckItem("b.rs", line, 1, "warning", "b", "clippy", null))])]);
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token));
                Assert.Equal(["b.rs"], diagnostics.Checks.Calls.Last().Changed);
                var merged = (await diagnostics.Store.LoadSummaryAsync(fixture.UserId, conversation, token))!;
                Assert.Equal(new LanguageDiagnosticTotals(1, 2_500, 0, 0), merged.Summary.Totals);
                Assert.True(Assert.Single(merged.Summary.Checks).Truncated);
                Assert.Equal(ProjectDiagnostics.MaximumItemsPerCheck, await CountAsync(fixture.ConnectionString,
                    "SELECT count(*) FROM project_diagnostic_items WHERE conversation_id = @c", conversation));
                Assert.Equal(1L, await CountAsync(fixture.ConnectionString,
                    "SELECT count(*) FROM project_diagnostic_items WHERE conversation_id = @c AND severity = 0", conversation));

                // A truncated result cannot take a merge: the next analysis covers the whole root.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "a.rs"), "a changed\n", token);
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token));
                Assert.Null(diagnostics.Checks.Calls.Last().Changed);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ProjectDiagnosticsScopedRunsMergeFailuresKeepEarlierResultsAndAbsentChecksGo()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var diagnostics = DiagnosticsRigFor(rig, fixture.ConnectionString);
                await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "a", FileTools.CreateName, new { path = "a.rs", content = "a\n" }),
                    FunctionCall(1, "b", FileTools.CreateName, new { path = "b.rs", content = "b\n" }));
                var conversation = fixture.ConversationId;
                diagnostics.Checks.Reply = _ => new([Clippy(null, new ProjectCheckItem("a.rs", 1, 1, "error", "a1", "", null), new("b.rs", 1, 1, "warning", "b1", "", null),
                    new("b.rs", 2, 1, "warning", "b2", "", null))]);
                diagnostics.Listing.Reply = () => new(LanguageStatus.Ok, null, [new("a.rs", [new("hint", 1, 1, "lsp hint", "rust-analyzer", null)], true)], 1, false);
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, false, false, token);
                var first = (await diagnostics.Store.LoadSummaryAsync(fixture.UserId, conversation, token))!;
                Assert.Equal(new LanguageDiagnosticTotals(1, 2, 0, 1), first.Summary.Totals);
                Assert.Equal(2, first.Summary.Files);
                Assert.All(first.Summary.Checks, check => Assert.True(check.Current));
                Assert.Equal([ProjectDiagnosticCoverage.Root, ProjectDiagnosticCoverage.OpenFiles],
                    first.Summary.Checks.OrderBy(check => check.Check == "clippy" ? 0 : 1).Select(check => check.Coverage));

                // b.rs changes: the run is scoped to it, its items are replaced, a.rs's are kept, totals merge.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "b.rs"), "b changed\n", token);
                diagnostics.Checks.Reply = changed => new([Clippy(changed, new ProjectCheckItem("b.rs", 5, 1, "error", "b3", "", null))]);
                diagnostics.Listing.Reply = () => new(LanguageStatus.Ok, null, [], 0, false); // the server idled out
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token));
                Assert.Equal(["b.rs"], diagnostics.Checks.Calls.Last().Changed);
                var merged = (await diagnostics.Store.LoadSummaryAsync(fixture.UserId, conversation, token))!;
                Assert.Equal(first.Revision + 1, merged.Revision);
                Assert.Equal(new LanguageDiagnosticTotals(2, 0, 0, 1), merged.Summary.Totals);
                var clippy = Assert.Single(merged.Summary.Checks, check => check.Check == "clippy");
                Assert.Equal((ProjectDiagnosticCoverage.Root, true), (clippy.Coverage, clippy.Current));
                // The language server knew nothing this time: its earlier results stay, labelled as not current.
                var server = Assert.Single(merged.Summary.Checks, check => check.Check == ProjectDiagnostics.LanguageServerCheck);
                Assert.False(server.Current);
                var page = (await diagnostics.Store.PageAsync(fixture.UserId, conversation, new(null, 3, 50, null), token))!;
                Assert.Equal(["a.rs:lsp hint", "a.rs:a1", "b.rs:b3"], page.Items.Select(item => $"{item.Path}:{item.Message}"));

                // The runner fails: every stored check keeps its items, now with an older identity, and the attempt is incomplete.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "a.rs"), "a changed\n", token);
                diagnostics.Checks.Reply = _ => throw new HttpRequestException("sidecar down");
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token);
                var failed = (await diagnostics.Store.LoadSummaryAsync(fixture.UserId, conversation, token))!;
                Assert.Equal(merged.Summary.Totals, failed.Summary.Totals);
                clippy = Assert.Single(failed.Summary.Checks, check => check.Check == "clippy");
                Assert.Equal(("unavailable", false), (clippy.Status, clippy.Current));
                Assert.Contains("Not current: rust/clippy (unavailable, earlier results)", ProjectDiagnosticsFrames.Content(failed, merged.Key));
                var state = await diagnostics.Store.LoadStateAsync(fixture.UserId, conversation, token);
                Assert.False(state.Complete);
                // Incomplete: an explicit request at the same source runs again (scoped runs need complete results: whole root).
                diagnostics.Checks.Reply = changed => new([new("rust", "fmt", "ok", 1, null, false, new(0, 0, 0, 0), [], ScopedPaths: changed)]);
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token));
                Assert.Null(diagnostics.Checks.Calls.Last().Changed);
                // A whole-root answer that no longer reports clippy removes it; the language server's row is kept.
                var whole = (await diagnostics.Store.LoadSummaryAsync(fixture.UserId, conversation, token))!;
                Assert.Equal(["fmt", ProjectDiagnostics.LanguageServerCheck], whole.Summary.Checks.Select(check => check.Check).OrderBy(name => name, StringComparer.Ordinal));
                Assert.Equal(new LanguageDiagnosticTotals(0, 0, 0, 1), whole.Summary.Totals);

                // A check whose marker file is missing does not apply: it has no results and does not make the cache out of date.
                ProjectCheckResult Unmarked(string check) => new("rust", check, "skipped", 0, 0, false, ProjectCheckTotals.Zero, [],
                    "No Cargo.toml at the root of the worktree.");
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "a.rs"), "a once more\n", token);
                diagnostics.Checks.Reply = changed => new([Unmarked("clippy"), new("rust", "fmt", "ok", 1, null, false, new(1, 0, 0, 0),
                    [new ProjectCheckItem("a.rs", 1, 1, "error", "f1", "", null)], ScopedPaths: changed)]);
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token);
                Assert.Equal(["a.rs"], diagnostics.Checks.Calls.Last().Changed);
                async Task<IReadOnlyList<string>> CurrentCheckMessagesAsync()
                {
                    var stored = (await diagnostics.Store.PageAsync(fixture.UserId, conversation, new(null, 3, 50, null), token))!;
                    var summarized = stored.Summary.Summary.Checks.ToDictionary(check => check.Check);
                    foreach (var check in stored.Checks.Where(check => check.Check != ProjectDiagnostics.LanguageServerCheck))
                        Assert.Equal((true, true), (stored.IsCurrent(check), summarized[check.Check].Current));
                    return stored.Items.Select(item => item.Message).ToArray();
                }
                Assert.Equal(["lsp hint", "f1"], await CurrentCheckMessagesAsync());
                // Once the other marker goes too, that check's earlier results go. A changed name the runtime would refuse as a
                // path makes this a whole-root run.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "back\\slash.rs"), "x\n", token);
                diagnostics.Checks.Reply = _ => new([Unmarked("clippy"), Unmarked("fmt")]);
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token);
                Assert.Null(diagnostics.Checks.Calls.Last().Changed);
                Assert.Equal(["lsp hint"], await CurrentCheckMessagesAsync());

                // A reply that breaks the contract (an unrequested pack) is refused whole; stored checks are kept.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "a.rs"), "a again\n", token);
                diagnostics.Checks.Reply = _ => new([new("go", "vet", "ok", 1, null, false, new(0, 0, 0, 0), [])]);
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token);
                var refused = (await diagnostics.Store.PageAsync(fixture.UserId, conversation, new(null, 3, 50, null), token))!;
                var fmt = Assert.Single(refused.Checks, check => check.Check == "fmt");
                Assert.Equal("unavailable", fmt.Status);
                Assert.Contains("which was not requested", fmt.Message);

                // A whole pack that could not run (empty check id) keeps every stored check's results, labelled with its reason.
                diagnostics.Checks.Reply = _ => new([new("rust", "", "unavailable", 0, null, false, ProjectCheckTotals.Zero, [],
                    "The language pack is not installed.")]);
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token);
                var packDown = (await diagnostics.Store.PageAsync(fixture.UserId, conversation, new(null, 3, 50, null), token))!;
                fmt = Assert.Single(packDown.Checks, check => check.Check == "fmt");
                Assert.Equal(("unavailable", "The language pack is not installed."), (fmt.Status, fmt.Message));
                Assert.DoesNotContain(packDown.Checks, check => check.Check.Length == 0);
                Assert.False((await diagnostics.Store.LoadStateAsync(fixture.UserId, conversation, token)).Complete);
                // An empty reason from the runtime is not stored as one (the cache refuses empty messages).
                diagnostics.Checks.Reply = _ => new([new("rust", "", "failed", 0, null, false, ProjectCheckTotals.Zero, [], "")]);
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token));
                fmt = Assert.Single((await diagnostics.Store.PageAsync(fixture.UserId, conversation, new(null, 3, 50, null), token))!.Checks, check => check.Check == "fmt");
                Assert.Equal(("failed", "The pack's project checks could not run."), (fmt.Status, fmt.Message));

                // The project selects no pack: the cache goes, and nothing is analysed.
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var none = new NpgsqlCommand("UPDATE projects SET language_packs = '{}' WHERE id = @p", connection);
                    none.Parameters.AddWithValue("p", rig.ProjectId);
                    await none.ExecuteNonQueryAsync(token);
                }
                var calls = diagnostics.Checks.Calls.Count;
                Assert.Equal(ProjectAnalysisOutcome.NotApplicable, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token));
                Assert.Equal(calls, diagnostics.Checks.Calls.Count);
                Assert.Null(await diagnostics.Store.LoadSummaryAsync(fixture.UserId, conversation, token));

                // A turn of a project without an applicable pack queues no analysis (its frame read is the only work);
                // once the project selects packs again the next turn queues the first analysis.
                diagnostics.Scheduler.Forget(conversation);
                Assert.Null(await diagnostics.Service.FrameAsync(fixture.UserId, conversation, null, token));
                Assert.Equal(ProjectAnalysisActivity.Idle, diagnostics.Scheduler.Activity(conversation));
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var all = new NpgsqlCommand("UPDATE projects SET language_packs = NULL WHERE id = @p", connection);
                    all.Parameters.AddWithValue("p", rig.ProjectId);
                    await all.ExecuteNonQueryAsync(token);
                }
                Assert.Null(await diagnostics.Service.FrameAsync(fixture.UserId, conversation, null, token));
                Assert.Equal(ProjectAnalysisActivity.Queued, diagnostics.Scheduler.Activity(conversation));
                var stranger = Guid.NewGuid(); // No branch record: nothing queued.
                Assert.Null(await diagnostics.Service.FrameAsync(fixture.UserId, stranger, null, token));
                Assert.Equal(ProjectAnalysisActivity.Idle, diagnostics.Scheduler.Activity(stranger));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ProjectDiagnosticsToolScopePagesFiltersReportsFreshnessAndStartsAnalyses()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var diagnostics = DiagnosticsRigFor(rig, fixture.ConnectionString);
                await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "a", FileTools.CreateName, new { path = "src/a.rs", content = "a\n" }));
                var conversation = fixture.ConversationId;
                var root = ExecRootDescriptor.Worktree(fixture.UserId, fixture.AgentId, rig.ProjectId, conversation, CodingMode.Build);
                async Task<JsonObject> ToolAsync(string json)
                {
                    Assert.True(LanguageTools.TryParseDiagnosticsArguments(json, out var arguments, out var error), error);
                    var (content, success) = await diagnostics.Service.ToolAsync(root, rig.Worktree, arguments!, token);
                    var result = JsonNode.Parse(content)!.AsObject();
                    Assert.Equal(success, result["status"]!.GetValue<string>() == "ok");
                    return result;
                }

                // Nothing analysed: the call answers at once and starts the analysis.
                var none = await ToolAsync("{\"scope\":\"project\"}");
                Assert.Equal("none", none["analysis"]!["state"]!.GetValue<string>());
                Assert.True(none["analysis"]!["running"]!.GetValue<bool>());
                Assert.Equal(ProjectAnalysisActivity.Queued, diagnostics.Scheduler.Activity(conversation));

                diagnostics.Checks.Reply = _ => new([Clippy(null,
                    new ProjectCheckItem("src/a.rs", 2, 1, "warning", "w-a2", "clippy", null), new("src/a.rs", 1, 1, "error", "e-a1", "rustc", "E1"),
                    new("src/b/c.rs", 4, 2, "hint", "h-c4", "", null), new("tests/t.rs", 9, 9, "error", "e-t9", "", null))]);
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token);
                diagnostics.Scheduler.Forget(conversation);

                var page = await ToolAsync("{\"scope\":\"project\",\"limit\":2}");
                Assert.Equal("current", page["analysis"]!["state"]!.GetValue<string>());
                Assert.False(page["analysis"]!["files_changed_since"]!.GetValue<bool>());
                Assert.False(page["analysis"]!["running"]!.GetValue<bool>()); // a current cache starts nothing
                Assert.Equal(2, page["totals"]!["error"]!.GetValue<int>());
                Assert.Equal(["src/a.rs"], page["files"]!.AsArray().Select(file => file!["path"]!.GetValue<string>()));
                Assert.Equal(["e-a1", "w-a2"], page["files"]![0]!["problems"]!.AsArray().Select(item => item!["message"]!.GetValue<string>()));
                Assert.Equal("rust/clippy", page["files"]![0]!["problems"]![0]!["check"]!.GetValue<string>());
                var cursor = page["next_cursor"]!.GetValue<string>();
                var rest = await ToolAsync($"{{\"scope\":\"project\",\"limit\":5,\"cursor\":\"{cursor}\"}}");
                Assert.Equal(["src/b/c.rs", "tests/t.rs"], rest["files"]!.AsArray().Select(file => file!["path"]!.GetValue<string>()));
                Assert.Null(rest["next_cursor"]);

                var errors = await ToolAsync("{\"scope\":\"project\",\"severity\":\"error\"}");
                Assert.Equal(["e-a1", "e-t9"], errors["files"]!.AsArray().SelectMany(file => file!["problems"]!.AsArray())
                    .Select(item => item!["message"]!.GetValue<string>()));
                var directory = await ToolAsync("{\"scope\":\"project\",\"path\":\"./src/\"}");
                Assert.Equal(["src/a.rs", "src/b/c.rs"], directory["files"]!.AsArray().Select(file => file!["path"]!.GetValue<string>()));
                var absolute = await ToolAsync($"{{\"scope\":\"project\",\"path\":{JsonSerializer.Serialize(Path.Combine(rig.Worktree, "src"))}}}");
                Assert.Equal(2, absolute["files"]!.AsArray().Count);
                Assert.Contains("workspace-relative path 'src'", absolute["path_note"]!.GetValue<string>());
                var file = await ToolAsync("{\"scope\":\"project\",\"path\":\"src/b\"}");
                Assert.Equal(["src/b/c.rs"], file["files"]!.AsArray().Select(entry => entry!["path"]!.GetValue<string>()));
                Assert.Empty((await ToolAsync("{\"scope\":\"project\",\"path\":\"src/a\"}"))["files"]!.AsArray()); // a prefix is not a directory

                // A refresh of a complete, current analysis says so and runs nothing new.
                var refreshed = await ToolAsync("{\"scope\":\"project\",\"refresh\":true}");
                Assert.Contains("The results are current", refreshed["note"]!.GetValue<string>());
                Assert.Equal(ProjectAnalysisOutcome.Skipped, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token));
                diagnostics.Scheduler.Forget(conversation);

                // Files change (a checkpoint records the new tree): the cache is labelled stale and an analysis starts.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "src", "a.rs"), "changed\n", token);
                var branch = (await rig.Store.GetBranchAsync(fixture.UserId, conversation, token))!;
                Assert.NotNull(await rig.Service.SnapshotAsync(rig.Service.Worktree(branch), fixture.UserId, fixture.RunId, null, token));
                var stale = await ToolAsync("{\"scope\":\"project\",\"limit\":1}");
                Assert.Equal("stale", stale["analysis"]!["state"]!.GetValue<string>());
                Assert.True(stale["analysis"]!["files_changed_since"]!.GetValue<bool>());
                Assert.True(stale["analysis"]!["running"]!.GetValue<bool>());
                Assert.Contains("a new analysis has started", stale["note"]!.GetValue<string>());

                // A cursor from before a newer analysis is refused rather than skipping or repeating problems.
                var oldCursor = stale["next_cursor"]!.GetValue<string>();
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, conversation, true, false, token);
                var refusedCursor = await ToolAsync($"{{\"scope\":\"project\",\"cursor\":\"{oldCursor}\"}}");
                Assert.Contains("call again without cursor", refusedCursor["error"]!.GetValue<string>());
                Assert.Contains("not one this tool issued", (await ToolAsync("{\"scope\":\"project\",\"cursor\":\"bogus\"}"))["error"]!.GetValue<string>());
                Assert.Contains("without '..'", (await ToolAsync("{\"scope\":\"project\",\"path\":\"../x\"}"))["error"]!.GetValue<string>());

                // Agent roots have no project scope.
                Assert.True(LanguageTools.TryParseDiagnosticsArguments("{\"scope\":\"project\"}", out var arguments, out _));
                var (agentContent, agentSuccess) = await diagnostics.Service.ToolAsync(ExecRootDescriptor.Agent(fixture.UserId, fixture.AgentId), rig.Worktree, arguments!, token);
                Assert.False(agentSuccess);
                Assert.Contains("coding conversations only", agentContent);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ProjectDiagnosticsCacheIsRemovedWithItsWorktreeAndTheSchemaReapplies()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var diagnostics = DiagnosticsRigFor(rig, fixture.ConnectionString);
                await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "a", FileTools.CreateName, new { path = "a.rs", content = "a\n" }));
                diagnostics.Checks.Reply = _ => new([Clippy(null, new ProjectCheckItem("a.rs", 1, 1, "error", "a1", "", null))]);
                await diagnostics.Executor.AnalyzeAsync(fixture.UserId, fixture.ConversationId, false, false, token);

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(token);
                // The conversation state stream carries the analysis revision, so the Problems view re-reads on change.
                await using (var transaction = await connection.BeginTransactionAsync(token))
                {
                    var snapshot = await CodingStateSnapshot.ReadAsync(connection, transaction, fixture.UserId, fixture.ConversationId, token);
                    Assert.Equal(1L, snapshot!.ProjectDiagnosticsRevision);
                }
                // Fresh install and upgrade both apply the same idempotent statements.
                await using (var schema = new NpgsqlCommand(ProjectDiagnosticsStore.SchemaSql, connection))
                    await schema.ExecuteNonQueryAsync(token);
                Assert.Equal(1L, await CountAsync(fixture.ConnectionString,
                    "SELECT count(*) FROM project_diagnostic_items WHERE conversation_id = @c", fixture.ConversationId));

                // Removing the worktree (maintenance's reconcile) deletes the cache in the same statement.
                await rig.Store.SetWorktreeStateAsync(fixture.UserId, fixture.ConversationId, "removed", null, token);
                foreach (var table in new[] { "project_diagnostic_analyses", "project_diagnostic_checks", "project_diagnostic_items" })
                    Assert.Equal(0L, await CountAsync(fixture.ConnectionString, $"SELECT count(*) FROM {table} WHERE conversation_id = @c", fixture.ConversationId));
                // A removed worktree is never analysed (and nothing is written for it).
                Assert.Equal(ProjectAnalysisOutcome.NotApplicable, await diagnostics.Executor.AnalyzeAsync(fixture.UserId, fixture.ConversationId, true, false, token));
                Assert.Null(await diagnostics.Store.LoadSummaryAsync(fixture.UserId, fixture.ConversationId, token));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Only a person's request starts a Pod for an analysis. An automatic one that found the Pod running must not start it again
        // when it idle-stops before the analysis's git, language listing or project checks reach it.
        [PostgreSqlFact]
        public async Task AnAutomaticAnalysisNeverStartsAPodThatStoppedWhileItRan()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var diagnostics = DiagnosticsRigFor(rig, fixture.ConnectionString);
                await RunCodingTurnAsync(fixture, diagnostics.Coding, null,
                    FunctionCall(0, "create", FileTools.CreateName, new { path = "src/main.rs", content = "fn main() {}\n" }));
                var tools = new LanguageToolService(new TestPackSource(ProjectDiagnosticsTests.Pack("rust", "1")),
                    new TestOwnerRuntimes(diagnostics.Listing), rig.Store.GetLanguageSettingsAsync);
                ProjectAnalysisExecutor Executor(TestOwnerRuntimes git, IOwnerRuntimes language) => new(
                    new CodingService(rig.Store, new GitEngine(new GitRunnerClient(git), TimeProvider.System), rig.Workspaces,
                        new CodingConversationGates(), NullLogger<CodingService>.Instance),
                    tools, language, diagnostics.Checks, diagnostics.Store, NullLogger<ProjectAnalysisExecutor>.Instance);

                // Stopped before the analysis's first git call.
                var stoppedGit = new TestOwnerRuntimes(rig.Runtime) { Stopped = true };
                var language = new TestOwnerRuntimes(diagnostics.Listing);
                Assert.Equal(ProjectAnalysisOutcome.Skipped, await Executor(stoppedGit, language).AnalyzeAsync(fixture.UserId, fixture.ConversationId, false, false, token));
                Assert.Equal(0, stoppedGit.AcquireAttempts);
                Assert.Equal(0, language.AcquireAttempts);

                // Stopped after git, before the language servers' listing.
                var git = new TestOwnerRuntimes(rig.Runtime);
                var languageInner = new TestOwnerRuntimes(diagnostics.Listing);
                Assert.Equal(ProjectAnalysisOutcome.Skipped, await Executor(git, new StopsAfterFirstLook(languageInner))
                    .AnalyzeAsync(fixture.UserId, fixture.ConversationId, false, false, token));
                Assert.Equal(0, git.AcquireAttempts);
                Assert.Equal(0, languageInner.AcquireAttempts);
                Assert.Empty(diagnostics.Listing.Requests);
                Assert.Empty(diagnostics.Checks.Calls);
                Assert.Null(await diagnostics.Store.LoadSummaryAsync(fixture.UserId, fixture.ConversationId, token)); // Nothing stored.

                // A person's request does start it.
                var requested = new TestOwnerRuntimes(rig.Runtime) { Stopped = true };
                Assert.Equal(ProjectAnalysisOutcome.Analyzed, await Executor(requested, new TestOwnerRuntimes(diagnostics.Listing) { Stopped = true })
                    .AnalyzeAsync(fixture.UserId, fixture.ConversationId, true, false, token));
                Assert.True(requested.AcquireAttempts > 0);
                Assert.False(Assert.Single(diagnostics.Checks.Calls).Root.RunningOnly);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
