using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CommandRegistryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-command-registry", Guid.NewGuid().ToString("N"));

    public CommandRegistryTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static readonly IConfiguration Configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Database=unused;Username=unused;Password=unused"
        }).Build();

    private static CommandRegistry Registry(params ICommandModule[] modules) =>
        new(Configuration, modules, new CommandTemplateCatalog(null!, null!, null!));

    private static BuiltInCommands BuiltIns() =>
        new(Configuration, null!, null!, null!, null!, null!, null!, null!, null!, TimeProvider.System);

    private sealed class Module(params CommandDefinition[] commands) : ICommandModule
    {
        public IEnumerable<CommandDefinition> Commands => commands;
    }

    private static Task<CommandResult> Reply(CommandInvocation invocation, CancellationToken cancellationToken) =>
        Task.FromResult(CommandResult.Completed("fixture", "ok"));

    [Fact]
    public void NativeChannelRegistrationsKeepTheOriginalCloakDeclarations()
    {
        // The Cloak bridge test pins the same list (bridge.test.mjs NATIVE_COMMANDS).
        var native = Registry(BuiltIns()).NativeChannelCommands.Commands;
        Assert.Equal(
        [
            new("new", "Start a fresh Harness conversation", "control", null, null),
            new("stop", "Stop the active Harness response", "control", "scope", "all also stops the subagents still working"),
            new("cancel", "Cancel the active Harness response", "control", "scope", "all also stops the subagents still working"),
            new("model", "Show or select the Harness model", "control", "model", "Exact provider model ID; omit to show models"),
            new("think", "Show or select the thinking level", "control", "level", "Exact thinking level; use default to reset"),
            new("status", "Show the current Harness conversation status", "control", null, null),
            new("help", "Show available Harness commands", "control", null, null),
            new("compact", "Summarize older conversation history now", "control", null, null),
            new("init", "Create or improve AGENTS.md for this workspace", "turn", "focus", "Optional focus or constraints for AGENTS.md"),
        ], native);
    }

    // Six commands ask whether this is a coding conversation; each answer is a read of the database.
    [Fact]
    public async Task CommandsThatShareAnAvailabilityCheckHaveItAskedOncePerListing()
    {
        var asked = new List<string>();
        ValueTask<bool> Yes(CommandRoute route, CommandSurface surface, CancellationToken token) { asked.Add("yes"); return new(true); }
        ValueTask<bool> No(CommandRoute route, CommandSurface surface, CancellationToken token) { asked.Add("no"); return new(false); }
        var registry = Registry(new Module(
            new("alpha", "A", CommandKind.Control, Reply, Availability: Yes), new("beta", "B", CommandKind.Control, Reply, Availability: No),
            new("gamma", "C", CommandKind.Control, Reply, Availability: Yes), new("delta", "D", CommandKind.Control, Reply, Availability: No),
            new("omega", "E", CommandKind.Control, Reply)));
        // A subagent's conversation has no templates, which would need a workspace.
        var child = new CommandRoute(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Nova", "Garden", null!, "test-model", null, IsSubagentChild: true);
        for (var listing = 1; listing <= 2; listing++)
        {
            var listed = await registry.ListAsync(child, CommandSurface.Web, TestContext.Current.CancellationToken);
            Assert.Equal(["alpha", "gamma", "omega"], listed.Commands.Select(command => command.Name));
            Assert.Equal(2 * listing, asked.Count);
        }
        Assert.Equal(["yes", "no", "yes", "no"], asked);
    }

    // A failure is never shown as plain information, whatever its disposition is called.
    [Fact]
    public void AFailureWithoutANamedToneIsAWarning()
    {
        Assert.Equal(CommandTone.Warning, CommandResult.Failed("mcp_usage", "Usage: /mcp on <server>").Tone);
        Assert.Equal(CommandTone.Warning, CommandResult.Failed("command_template_invalid", "Invalid.").Tone);
        Assert.Equal(CommandTone.Error, CommandResult.Failed("mcp_prompt_failed", "Failed.").Tone);
        Assert.Equal(CommandTone.Warning, CommandResult.Failed("coding_busy", "Busy.").Tone);
        Assert.Equal(CommandTone.Info, CommandResult.Completed("command_status", "Idle.").Tone);
        Assert.Equal(CommandTone.Success, CommandResult.Completed("command_compaction_started", "Started.").Tone);
    }

    [Fact]
    public void HelpKeepsTheOriginalLinesFirstAndAddsLaterCommands()
    {
        var registry = Registry(BuiltIns());
        var template = new CommandTemplate("review", CommandSources.Workspace, ".harness/commands/review.md", null,
            "Review a change", "<pr>", null, null, false, "Review $1");
        var definitions = registry.BuiltIns
            .Append(new CommandTemplateSet([template], [], null!).Definition(template)).ToArray();
        Assert.Equal("""
            Harness commands
            /new — start a fresh conversation
            /stop or /cancel [all] — stop the active response; all also stops its subagents
            /model [exact-model-id] — show or select the model
            /think [level|default] — show or select the thinking level
            /status — show this conversation's status
            /help — show this message
            /compact — summarize older history now
            /init [focus] — create or improve the workspace AGENTS.md
            /review <pr> — Review a change
            """.ReplaceLineEndings("\n"), CommandRegistry.HelpText(new(definitions, [])));
    }

    [Fact]
    public void FeatureModulesRegisterWithoutEditingTheCoreAndCollisionsFailAtStartup()
    {
        var plan = new CommandDefinition("plan", "Switch to plan mode", CommandKind.Control, Reply,
            Availability: (route, _, _) => ValueTask.FromResult(!route.IsSubagentChild));
        var registry = Registry(BuiltIns(), new Module(plan));
        Assert.Same(plan, registry.FindBuiltIn("plan"));
        Assert.True(registry.IsReserved("cancel"));
        Assert.Contains(registry.NativeChannelCommands.Commands, command => command.Name == "plan");

        Assert.Throws<InvalidOperationException>(() => Registry(BuiltIns(),
            new Module(plan with { Name = "status" })));
        Assert.Throws<InvalidOperationException>(() => Registry(BuiltIns(),
            new Module(plan with { Aliases = [new("cancel", "Duplicate alias")] })));
        foreach (var invalid in new[] { "Plan", "-plan", "", new string('p', 33), "plan mode" })
            Assert.Throws<InvalidOperationException>(() => Registry(new Module(plan with { Name = invalid })));
        Assert.Throws<InvalidOperationException>(() => Registry(new Module(plan with { Description = "" })));
        Assert.Throws<InvalidOperationException>(() => Registry(new Module(plan with { Description = new string('d', 101) })));
        Assert.Throws<InvalidOperationException>(() => Registry(new Module(plan with
        {
            Argument = new("Bad Name", "Argument", "[x]")
        })));
        var many = Enumerable.Range(0, ChannelNativeCommandSet.Maximum + 1)
            .Select(index => plan with { Name = $"c{index}" }).ToArray();
        Assert.Throws<InvalidOperationException>(() => Registry(new Module(many)));
    }

    [Fact]
    public void SideQuestionsAreANativeLongRunningControlCommandThatChannelsRunBesideTheirInbox()
    {
        var registry = Registry(BuiltIns(), new SideQuestionCommands(null!));
        var btw = registry.FindBuiltIn("btw")!;
        Assert.Equal((CommandKind.Control, true), (btw.Kind, btw.LongRunning));
        Assert.Contains(new ChannelNativeCommand("btw", "Ask a side question without adding it to the conversation", "control",
            "question", "The question to answer from this conversation"), registry.NativeChannelCommands.Commands);
        var channels = new ChannelCommandService(registry);
        Assert.True(channels.IsLongRunning("btw"));
        Assert.False(channels.IsLongRunning("status"));
        Assert.False(channels.IsLongRunning("unknown"));
        Assert.Throws<InvalidOperationException>(() => Registry(new Module(
            new CommandDefinition("slow", "A slow turn", CommandKind.Turn, Reply, LongRunning: true))));
    }

    [Fact]
    public void CodingCommandsThatRunGitOrWaitForCleanupRunBesideTheChannelInbox()
    {
        var channels = new ChannelCommandService(Registry(BuiltIns(), new CodingCommands(null!)));
        foreach (var name in new[] { "plan", "undo", "redo", "diff" }) Assert.True(channels.IsLongRunning(name), name);
        foreach (var name in new[] { "build", "checkpoints" }) Assert.False(channels.IsLongRunning(name), name);
    }

    [Theory]
    [InlineData("/status", "status", null)]
    [InlineData("  /STATUS  ", "status", null)]
    [InlineData("/model provider/model name", "model", "provider/model name")]
    [InlineData("/review   42\nsecond line  ", "review", "42\nsecond line")]
    [InlineData("/review-pr 7", "review-pr", "7")]
    public void InvocationTextParsesNameAndArguments(string text, string name, string? arguments)
    {
        Assert.True(CommandNames.TryParseInvocation(text, out var parsedName, out var parsedArguments));
        Assert.Equal((name, arguments), (parsedName, parsedArguments));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("/usr/bin/env is missing")]
    [InlineData("/ status")]
    [InlineData("/-x")]
    [InlineData("/thisnameislongerthanthirtytwocharacters")]
    [InlineData("say /status")]
    [InlineData(null)]
    public void OtherTextIsNotAnInvocation(string? text) =>
        Assert.False(CommandNames.TryParseInvocation(text, out _, out _));

    [Theory]
    [InlineData(null, new string[0])]
    [InlineData("  ", new string[0])]
    [InlineData("a b  c", new[] { "a", "b", "c" })]
    [InlineData("a \"b c\" d", new[] { "a", "b c", "d" })]
    [InlineData("'it's here' next", new[] { "it's here", "next" })]
    [InlineData("don't stop", new[] { "don't", "stop" })]
    [InlineData("\"draft remains", new[] { "\"draft", "remains" })]
    [InlineData("x\"y z\"", new[] { "x\"y", "z\"" })]
    [InlineData("\"\" end", new[] { "", "end" })]
    [InlineData("tab\tand\nline", new[] { "tab", "and", "line" })]
    public void ArgumentsSplitOnWhitespaceWithTokenStartQuotes(string? arguments, string[] expected) =>
        Assert.Equal(expected, CommandArguments.Split(arguments));

    [Fact]
    public void TemplateBodiesTokenizePlaceholdersAndInterpolationOnce()
    {
        var segments = CommandTemplateText.Parse("Fix $1 in $ARGUMENTS for $10 at $0 or $100 then !`git status` done", out var error);
        Assert.Null(error);
        Assert.Equal<CommandTemplateText.Segment>(
        [
            new CommandTemplateText.Literal("Fix "),
            new CommandTemplateText.Placeholder(1),
            new CommandTemplateText.Literal(" in "),
            new CommandTemplateText.Placeholder(0),
            new CommandTemplateText.Literal(" for "),
            new CommandTemplateText.Placeholder(10),
            new CommandTemplateText.Literal(" at $0 or $100 then "),
            new CommandTemplateText.Interpolation("git status"),
            new CommandTemplateText.Literal(" done"),
        ], segments);
        Assert.Contains("not closed", CommandTemplateText.Validate("run !`git status\nlater`"), StringComparison.Ordinal);
        Assert.Contains("empty", CommandTemplateText.Validate("run !`  `"), StringComparison.Ordinal);
        Assert.Contains("at most 8", CommandTemplateText.Validate(string.Concat(Enumerable.Repeat("!`true` ", 9))), StringComparison.Ordinal);
        Assert.Contains("2000", CommandTemplateText.Validate($"!`{new string('x', 2_001)}`"), StringComparison.Ordinal);
        Assert.Null(CommandTemplateText.Validate("Plain `code` and a ! mark"));
    }

    [Fact]
    public void FrontmatterIsAStrictSubsetWithImportLeniencyOnlyForForeignKeys()
    {
        var parsed = CommandTemplateParser.Parse("review", CommandSources.Workspace, ".harness/commands/review.md", null,
            "\uFEFF---\r\n# comment\r\ndescription: \"Review \\\"PR\\\" changes\"\r\nargument-hint: '<pr> [focus]' # trailing\r\nagent: Reviewer\r\nmodel: gpt-x # pinned\r\nsubagent: true\r\n---\r\n\r\nReview $1 with focus $2.\r\n");
        Assert.Empty(parsed.Errors);
        var template = Assert.IsType<CommandTemplate>(parsed.Template);
        Assert.Equal(("Review \"PR\" changes", "<pr> [focus]", "Reviewer", "gpt-x", true, "Review $1 with focus $2."),
            (template.Description, template.ArgumentHint, template.Agent, template.Model, template.Subagent, template.Body));

        Assert.Equal("Just a body", CommandTemplateParser.Parse("plain", CommandSources.Global, null, null, "\nJust a body\n").Template!.Body);

        string[] Errors(string content, string source = CommandSources.Workspace, string name = "x") =>
            [.. CommandTemplateParser.Parse(name, source, null, null, content).Errors];
        Assert.Contains("lowercase", Errors("body", name: "Review")[0], StringComparison.Ordinal);
        Assert.Contains("no closing", Errors("---\ndescription: x\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("body is empty", Errors("---\ndescription: x\n---\n  \n")[0], StringComparison.Ordinal);
        Assert.Contains("not supported", Errors("---\nallowed-tools: Bash\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("more than once", Errors("---\nmodel: a\nmodel: b\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("true or false", Errors("---\nsubagent: yes\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("quote the value", Errors("---\ndescription: [a, b]\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("quote the value", Errors("---\ndescription: >\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("not closed", Errors("---\ndescription: \"open\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("escapes", Errors("---\ndescription: \"a\\nb\"\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("empty", Errors("---\ndescription:\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("'agent': the value is empty", Errors("---\nagent: # the usual one\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("'key: value'", Errors("---\ndescription:missing space\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("1 to 100", Errors($"---\ndescription: {new string('d', 101)}\n---\nbody")[0], StringComparison.Ordinal);
        Assert.Contains("exceeds 32768 bytes", Errors(new string('x', 32_769))[0], StringComparison.Ordinal);
        Assert.Contains("NUL", Errors("body\0")[0], StringComparison.Ordinal);
        Assert.Contains("not closed", Errors("Run !`git log")[0], StringComparison.Ordinal);

        // Imports keep loading when their own tool's keys are present.
        var claude = CommandTemplateParser.Parse("deploy", CommandSources.Claude, ".claude/commands/deploy.md", null,
            "---\nallowed-tools: Bash(git:*)\nargument-hint: <env>\ndescription: Deploy\n---\nDeploy to $1");
        Assert.Empty(claude.Errors);
        Assert.Equal("<env>", claude.Template!.ArgumentHint);
        Assert.Contains("ignored", Assert.Single(claude.Warnings), StringComparison.Ordinal);
        var openCode = CommandTemplateParser.Parse("explore", CommandSources.OpenCode, ".opencode/command/explore.md", null,
            "---\nsubtask: true\n---\nExplore");
        Assert.True(openCode.Template!.Subagent);
    }

    // The entry bound keeps the first names by ordinal order (not the file system's enumeration
    // order) and reports the directory's real size.
    [Fact]
    public void ALargeTemplateDirectoryIsReadUpToItsFirstNamesInOrder()
    {
        var directory = Path.Combine(_root, ".harness", "commands");
        Directory.CreateDirectory(directory);
        var total = CommandTemplateCatalog.MaximumDirectoryEntries + 37;
        // Created in descending order so creation (and typical enumeration) order differs from name order.
        foreach (var index in Enumerable.Range(0, total).Reverse())
            File.WriteAllText(Path.Combine(directory, $"t{index:D3}.md"), "Run $ARGUMENTS");
        var diagnostics = new List<CommandDiagnostic>();

        var files = CommandTemplateCatalog.ReadDirectory(_root, CommandSources.Workspace, ".harness/commands",
            diagnostics, TestContext.Current.CancellationToken);

        Assert.Equal(Enumerable.Range(0, CommandTemplateCatalog.MaximumDirectoryEntries).Select(index => $"t{index:D3}"),
            files.Select(file => file.Name));
        Assert.Equal($"Only the first {CommandTemplateCatalog.MaximumDirectoryEntries} of {total} entries (by name) were read.",
            Assert.Single(diagnostics).Message);
    }

    [Fact]
    public void WorkspaceDirectoriesReportEveryUnreadableEntry()
    {
        var directory = Path.Combine(_root, ".harness", "commands");
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        File.WriteAllText(Path.Combine(directory, "review.md"), "Review $ARGUMENTS");
        File.WriteAllText(Path.Combine(directory, "README.txt"), "notes");
        File.WriteAllText(Path.Combine(directory, "big.md"), new string('x', CommandTemplateParser.MaximumBytes + 1));
        File.WriteAllBytes(Path.Combine(directory, "binary.md"), [0xff, 0xfe, 0x00]);
        File.CreateSymbolicLink(Path.Combine(directory, "linked.md"), Path.Combine(directory, "review.md"));
        var diagnostics = new List<CommandDiagnostic>();

        var files = CommandTemplateCatalog.ReadDirectory(_root, CommandSources.Workspace, ".harness/commands",
            diagnostics, TestContext.Current.CancellationToken);

        Assert.Equal(("review", ".harness/commands/review.md", "Review $ARGUMENTS"),
            (Assert.Single(files).Name, files[0].Path, files[0].Content));
        Assert.Equal(
        [
            ("warning", ".harness/commands/README.txt", ".md"),
            ("error", ".harness/commands/big.md", "exceeds"),
            ("error", ".harness/commands/binary.md", "UTF-8"),
            ("error", ".harness/commands/linked.md", "Symbolic links"),
            ("warning", ".harness/commands/nested", "Subdirectories"),
        ], diagnostics.Select(item => (item.Severity, item.Path!, Keyword(item.Message))).OrderBy(item => item.Item2, StringComparer.Ordinal));

        Assert.Empty(CommandTemplateCatalog.ReadDirectory(_root, CommandSources.OpenCode, ".opencode/command",
            diagnostics, TestContext.Current.CancellationToken));
        Directory.CreateDirectory(Path.Combine(_root, "real"));
        Directory.CreateSymbolicLink(Path.Combine(_root, ".claude"), Path.Combine(_root, "real"));
        var linked = new List<CommandDiagnostic>();
        Assert.Empty(CommandTemplateCatalog.ReadDirectory(_root, CommandSources.Claude, ".claude/commands",
            linked, TestContext.Current.CancellationToken));
        Assert.Contains("symbolic link", Assert.Single(linked).Message, StringComparison.Ordinal);

        static string Keyword(string message) => new[] { "exceeds", "UTF-8", "Symbolic links", "Subdirectories", ".md" }
            .First(keyword => message.Contains(keyword, StringComparison.Ordinal));
    }

    [Fact]
    public void InterpolationScriptsPassArgumentsAsShellData()
    {
        Assert.Equal("set -- 'a' 'it'\\''s'\nARGUMENTS='a '\\''it'\\''s'\\'''\necho \"$1\"",
            CommandInterpolationRunner.Script("echo \"$1\"", ["a", "it's"], "a 'it's'"));
        Assert.Equal("set --\nARGUMENTS=''\ntrue", CommandInterpolationRunner.Script("true", [], null));
    }

    [Fact]
    public async Task ManagedInterpolationRecordsOutputFailuresAndNeverExecutesArgumentText()
    {
        var runner = new CommandInterpolationRunner(new TestOwnerRuntimes(new InProcessExecRuntime(_ => _root)), new AllowAllPolicy(),
            NullLogger<CommandInterpolationRunner>.Instance);
        var arguments = "\"$(touch injected)\" `touch injected2`; touch injected3";
        var outcome = await runner.RunAsync(Route(), Root(Guid.NewGuid()), Template(),
            ["printf '%s|' \"$@\"; printf '[%s]' \"$ARGUMENTS\"", "echo out; echo err >&2; exit 3",
             $"head -c {CommandInterpolationRunner.MaximumOutputCharacters + 10} /dev/zero | tr '\\0' x"],
            CommandArguments.Split(arguments), arguments, TestContext.Current.CancellationToken);

        Assert.Null(outcome.Failure);
        Assert.Equal(3, outcome.Records.Count);
        Assert.Equal(("exit 0", "$(touch injected)|`touch|injected2`;|touch|injected3|[" + arguments + "]"),
            (outcome.Records[0].Status, outcome.Records[0].Output));
        Assert.Equal(("exit 3", "out\n[stderr]\nerr"), (outcome.Records[1].Status, outcome.Records[1].Output));
        Assert.StartsWith(new string('x', CommandInterpolationRunner.MaximumOutputCharacters) + "\n[output cut to 8000 characters;",
            outcome.Records[2].Output, StringComparison.Ordinal);
        Assert.Contains("stdout 8010 bytes", outcome.Records[2].Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "injected")));
        Assert.False(File.Exists(Path.Combine(_root, "injected2")));
        Assert.False(File.Exists(Path.Combine(_root, "injected3")));
    }

    [Fact]
    public async Task InterpolationTimesOutPerCommandAndRecordsCommandsBeyondTheBudget()
    {
        var runner = new CommandInterpolationRunner(new TestOwnerRuntimes(new InProcessExecRuntime(_ => _root)), new AllowAllPolicy(),
            NullLogger<CommandInterpolationRunner>.Instance)
        {
            CommandTimeout = TimeSpan.FromSeconds(1),
            TotalBudget = TimeSpan.FromSeconds(1.5)
        };
        var started = DateTime.UtcNow;
        var outcome = await runner.RunAsync(Route(), Root(Guid.NewGuid()), Template(),
            ["sleep 20", "touch late"], [], null, TestContext.Current.CancellationToken);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
        Assert.Equal("timed out after 1 s", outcome.Records[0].Status);
        Assert.StartsWith("not run: the 2 s interpolation budget", outcome.Records[1].Status, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "late")));
    }

    [Fact]
    public async Task PolicyDenialRefusesTheWholeTemplateBeforeAnyCommandRuns()
    {
        var policy = new DenyPolicy("rm");
        var runner = new CommandInterpolationRunner(new TestOwnerRuntimes(new InProcessExecRuntime(_ => _root)), policy, NullLogger<CommandInterpolationRunner>.Instance);
        var outcome = await runner.RunAsync(Route(), Root(Guid.NewGuid()), Template(),
            ["touch first", "rm -rf build"], [], null, TestContext.Current.CancellationToken);
        Assert.Equal("`rm -rf build` is denied: rule forbids rm", outcome.DeniedReason);
        Assert.Empty(outcome.Records);
        Assert.False(File.Exists(Path.Combine(_root, "first")));
        Assert.Equal(["touch first", "rm -rf build"], policy.Seen.Select(request => request.Command));
        Assert.All(policy.Seen, request => Assert.Equal(("review", ".harness/commands/review.md"),
            (request.CommandName, request.TemplateSource)));
    }

    [Fact]
    public async Task RuntimeInterpolationSharesOneScopeAndAlwaysJoinsIt()
    {
        var runtime = new RecordingRuntime { FailSecond = true };
        var runner = new CommandInterpolationRunner(new TestOwnerRuntimes(runtime), new AllowAllPolicy(),
            NullLogger<CommandInterpolationRunner>.Instance);
        var agent = Guid.NewGuid();
        var outcome = await runner.RunAsync(Route(), Root(agent), Template(),
            ["echo one", "echo two", "echo three"], ["x"], "x", TestContext.Current.CancellationToken);
        Assert.Contains("could not be confirmed as settled", outcome.Failure, StringComparison.Ordinal);
        Assert.Equal(2, runtime.Executions.Count);
        Assert.All(runtime.Executions, execution => Assert.Equal(agent, execution.Agent));
        Assert.Single(runtime.Executions.Select(execution => execution.Scope).Distinct());
        Assert.Equal(TimeSpan.FromSeconds(30), runtime.Executions[0].Timeout);
        Assert.StartsWith("set -- 'x'\nARGUMENTS='x'\necho one", runtime.Executions[0].Command, StringComparison.Ordinal);
        Assert.Equal((agent, runtime.Executions[0].Scope), Assert.Single(runtime.Closed));

        var cleanupFails = new RecordingRuntime { FailClose = true };
        var unconfirmed = await new CommandInterpolationRunner(new TestOwnerRuntimes(cleanupFails), new AllowAllPolicy(),
            NullLogger<CommandInterpolationRunner>.Instance).RunAsync(Route(), Root(agent), Template(),
            ["echo one"], [], null, TestContext.Current.CancellationToken);
        Assert.Contains("could not be closed and joined", unconfirmed.Failure, StringComparison.Ordinal);
    }

    private static CommandRoute Route() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Agent", "Conversation",
        new(Guid.NewGuid(), Guid.NewGuid(), "Provider", "llamacpp", null, "model", TimeSpan.FromSeconds(30), true, 0),
        "model", null, false);

    private static CommandTemplate Template() => new("review", CommandSources.Workspace, ".harness/commands/review.md",
        null, null, null, null, null, false, "Review");

    private sealed class DenyPolicy(string word) : ICommandInterpolationPolicy
    {
        internal List<CommandInterpolationRequest> Seen { get; } = [];

        public ValueTask<CommandInterpolationDecision> EvaluateAsync(
            CommandInterpolationRequest request, CancellationToken cancellationToken)
        {
            Seen.Add(request);
            return ValueTask.FromResult(request.Command.StartsWith(word, StringComparison.Ordinal)
                ? new CommandInterpolationDecision(false, $"rule forbids {word}")
                : CommandInterpolationDecision.Allow);
        }
    }

    private CommandExecutionRoot Root(Guid agent) => new(new ExecutionRoot(
        ExecutionRootKind.Agent, TestWorkspaces.Owner, agent, null, null, _root, _root, CodingMode.Build));

    [Fact]
    public async Task InterpolatedCommandsAreDecidedByTheExecDispatchPolicies()
    {
        var seen = new List<(ToolPolicySubject Subject, ToolPolicyOperation Operation)>();
        var services = new ServiceCollection()
            .AddSingleton(new ExecutionRootResolver(TestWorkspaces.Create(_root), NoCodingRootSource.Instance))
            .AddSingleton<IToolCallPolicy>(new RefusingToolPolicy("rm", seen))
            .AddSingleton<ToolCallPolicyChain>()
            .BuildServiceProvider();
        var policy = new ToolPolicyCommandInterpolationPolicy(services);
        var owner = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();

        var allowed = await policy.EvaluateAsync(new(owner, agent, conversation, "t", "global", "git status"),
            TestContext.Current.CancellationToken);
        var denied = await policy.EvaluateAsync(new(owner, agent, conversation, "t", "global", "rm -rf build"),
            TestContext.Current.CancellationToken);

        Assert.True(allowed.Allowed);
        Assert.False(denied.Allowed);
        Assert.Equal("denied by test", denied.Reason);
        Assert.All(seen, call =>
        {
            Assert.Equal(ExecTool.Name, call.Operation.ToolName);
            Assert.Equal(Path.Combine(_root, WorkspaceSettings.UsersDirectory, owner.ToString("D"), agent.ToString("D")), call.Subject.WorkspaceRoot);
            Assert.Null(call.Subject.ProjectId);
        });
        Assert.Equal(["git status", "rm -rf build"], seen.Select(call => call.Operation.ShellCommand));
    }

    private sealed class RefusingToolPolicy(string prefix, List<(ToolPolicySubject, ToolPolicyOperation)> seen)
        : IToolCallPolicy
    {
        public string Name => "test";

        public ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
            CancellationToken cancellationToken)
        {
            seen.Add((subject, operation));
            return ValueTask.FromResult(operation.ShellCommand!.StartsWith(prefix, StringComparison.Ordinal)
                ? new ToolPolicyDecision(new("test", "denied by test", "{}"))
                : new ToolPolicyDecision(null));
        }
    }

    private sealed class AllowAllPolicy : ICommandInterpolationPolicy
    {
        public ValueTask<CommandInterpolationDecision> EvaluateAsync(
            CommandInterpolationRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandInterpolationDecision.Allow);
    }

    private sealed class RecordingRuntime : IExecRuntime
    {
        internal bool FailSecond { get; init; }
        internal bool FailClose { get; init; }
        internal List<(Guid Agent, Guid Scope, string Command, TimeSpan Timeout)> Executions { get; } = [];
        internal List<(Guid Agent, Guid Scope)> Closed { get; } = [];

        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
            Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes)
        {
            Executions.Add((root.AgentId, runId, command, timeout));
            if (FailSecond && Executions.Count == 2)
                throw new ForegroundSettlementException("acknowledgement lost");
            return Task.FromResult(new ExecTool.ExecResult("succeeded", "ok\n", string.Empty, 0, null,
                StdoutByteCount: 3, ProcessSettlementConfirmed: true, ExecutionId: executionId));
        }

        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken)
        {
            Closed.Add((agentId, runId));
            return FailClose ? throw new IOException("sidecar unavailable") : Task.CompletedTask;
        }

        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
            PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset,
            int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
