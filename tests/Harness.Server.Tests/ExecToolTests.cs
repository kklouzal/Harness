using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WorkspaceSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-workspaces", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ConfigurationRequiresSafeAbsoluteNonRootDirectory()
    {
        Assert.Contains("missing or empty", Assert.Throws<InvalidOperationException>(() =>
            WorkspaceSettings.FromConfiguration(new ConfigurationBuilder().Build())).Message);
        Assert.Contains("absolute path", Assert.Throws<InvalidOperationException>(() =>
            Settings("relative/path")).Message);
        Assert.Contains("filesystem root", Assert.Throws<InvalidOperationException>(() =>
            Settings(Path.GetPathRoot(Path.GetFullPath(_root))!)).Message);
    }

    [Fact]
    public void AgentWorkspaceIsStableAndUuidDerived()
    {
        var settings = Settings(_root);
        var agentId = Guid.NewGuid();
        var first = settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agentId);
        var second = settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agentId);

        Assert.Equal(first, second);
        Assert.Equal(agentId.ToString("D"), Path.GetFileName(first));
        Assert.True(Directory.Exists(first));
        Assert.True(Directory.Exists(Path.Combine(first, ".home")));
        Assert.True(Directory.Exists(Path.Combine(first, ".tmp")));
        Assert.True(Directory.Exists(Path.Combine(first, ".tools", "bin")));
    }

    [Fact]
    public void WorkspaceShipsRuntimeIgnoresWithoutChangingUserRules()
    {
        var settings = Settings(_root);
        var agent = Guid.NewGuid();
        var workspace = settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent);
        var ignore = Path.Combine(workspace, ".gitignore");
        var template = File.ReadAllText(ignore);
        foreach (var pattern in new[] { "/.harness/", "/.tools/", "/.home/", "/.tmp/", "/.playwright*/" })
            Assert.Contains(pattern + "\n", template, StringComparison.Ordinal);
        File.WriteAllText(ignore, "# user rules\nkeep-me\n");
        settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent);
        Assert.Equal("# user rules\nkeep-me\n", File.ReadAllText(ignore));
        Assert.Empty(Directory.GetFiles(workspace, ".harness-*.tmp"));
    }

    [Fact]
    public void WorkspacePreservesDanglingIgnoreSymlinkWithoutCreatingItsTarget()
    {
        var settings = Settings(_root);
        var agent = Guid.NewGuid();
        var workspace = settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent);
        var ignore = Path.Combine(workspace, ".gitignore");
        File.Delete(ignore);
        var target = Path.Combine(_root, "absent-user-ignore");
        File.CreateSymbolicLink(ignore, target);
        settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent);
        Assert.Equal(target, new FileInfo(ignore).LinkTarget);
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(workspace, ".harness-*.tmp"));
    }

    [Fact]
    public void SymlinkedWorkspaceRootIsAcceptedButAgentDirectoryIsRejected()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "harness-workspace-links", Guid.NewGuid().ToString("N"));
        var realRoot = Path.Combine(testRoot, "real-root");
        var linkedRoot = Path.Combine(testRoot, "linked-root");
        Directory.CreateDirectory(realRoot);
        Directory.CreateSymbolicLink(linkedRoot, realRoot);

        try
        {
            var settings = Settings(linkedRoot);
            var ordinaryAgent = Guid.NewGuid();
            Assert.True(Directory.Exists(settings.EnsureAgentWorkspace(TestWorkspaces.Owner, ordinaryAgent)));

            var linkedAgent = Guid.NewGuid();
            var agentTarget = Path.Combine(testRoot, "agent-target");
            Directory.CreateDirectory(agentTarget);
            Directory.CreateSymbolicLink(Path.Combine(realRoot, WorkspaceSettings.UsersDirectory, TestWorkspaces.Owner.ToString("D"), linkedAgent.ToString("D")), agentTarget);

            Assert.Contains("must not be a symbolic link", Assert.Throws<InvalidOperationException>(() =>
                settings.EnsureAgentWorkspace(TestWorkspaces.Owner, linkedAgent)).Message);
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void AgentWorkspaceMakesWorkspaceLocalToolLinksPortableAcrossMountsAndCopies()
    {
        var settings = Settings(_root);
        var agentId = Guid.NewGuid();
        var workspace = settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agentId);
        var toolsBin = Path.Combine(workspace, ".tools", "bin");
        var nodeDirectory = Path.Combine(workspace, ".tools", "node", "bin");
        Directory.CreateDirectory(nodeDirectory);
        File.WriteAllText(Path.Combine(nodeDirectory, "node"), "portable");

        var remounted = Path.Combine(toolsBin, "remounted-node");
        var copied = Path.Combine(toolsBin, "copied-node");
        var relative = Path.Combine(toolsBin, "relative-node");
        var system = Path.Combine(toolsBin, "system-env");
        File.CreateSymbolicLink(remounted,
            Path.Combine("/old-mount", agentId.ToString("D"), ".tools", "node", "bin", "node"));
        File.CreateSymbolicLink(copied,
            Path.Combine("/old-mount", Guid.NewGuid().ToString("D"), ".tools", "node", "bin", "node"));
        File.CreateSymbolicLink(relative, Path.Combine("..", "node", "bin", "node"));
        File.CreateSymbolicLink(system, "/usr/bin/env");

        settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agentId);

        var expected = Path.Combine("..", "node", "bin", "node");
        Assert.Equal(expected, new FileInfo(remounted).LinkTarget);
        Assert.Equal(expected, new FileInfo(copied).LinkTarget);
        Assert.Equal(expected, new FileInfo(relative).LinkTarget);
        Assert.Equal("/usr/bin/env", new FileInfo(system).LinkTarget);
        Assert.Equal("portable", File.ReadAllText(remounted));
        Assert.Equal("portable", File.ReadAllText(copied));
    }

    [Theory]
    [InlineData(".home")]
    [InlineData(".tmp")]
    [InlineData(".tools")]
    [InlineData(".tools/bin")]
    public void AgentWorkspaceRejectsSymlinkedReservedDirectories(string relativePath)
    {
        var settings = Settings(_root);
        var workspace = settings.EnsureAgentWorkspace(TestWorkspaces.Owner, Guid.NewGuid());
        var reservedPath = Path.Combine(workspace, relativePath);
        var target = Path.Combine(_root, $"reserved-target-{Guid.NewGuid():N}");
        Directory.Delete(reservedPath, recursive: true);
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(reservedPath, target);

        Assert.Contains("must not be a symbolic link", Assert.Throws<InvalidOperationException>(() =>
            settings.EnsureAgentWorkspace(TestWorkspaces.Owner, Guid.Parse(Path.GetFileName(workspace)))).Message);
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData(".tools")]
    public void WorkspaceSetupKeepsItsPinnedDirectoryWhenThePublicNameBecomesAnOutsideSymlink(string swapped)
    {
        var settings = Settings(_root);
        var agent = Guid.NewGuid();
        settings.EnsureOwner(TestWorkspaces.Owner);
        var workspace = Path.Combine(settings.OwnerRoot(TestWorkspaces.Owner), agent.ToString("D"));
        var outside = Path.Combine(_root, "outside-setup");
        Directory.CreateDirectory(outside);
        var publicPath = swapped == "workspace" ? workspace : Path.Combine(workspace, ".tools");
        var heldPath = publicPath + "-held";
        var swappedOnce = false;

        settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent, opened =>
        {
            if (opened != swapped) return;
            Directory.Move(publicPath, heldPath);
            Directory.CreateSymbolicLink(publicPath, outside);
            swappedOnce = true;
        });

        Assert.True(swappedOnce);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        Assert.Equal(outside, new DirectoryInfo(publicPath).LinkTarget);
        var pinnedWorkspace = swapped == "workspace" ? heldPath : workspace;
        var pinnedTools = swapped == "workspace" ? Path.Combine(heldPath, ".tools") : heldPath;
        Assert.True(Directory.Exists(Path.Combine(pinnedWorkspace, ".home")));
        Assert.True(Directory.Exists(Path.Combine(pinnedWorkspace, ".tmp")));
        Assert.True(Directory.Exists(Path.Combine(pinnedTools, "bin")));
        Assert.Contains("Harness-managed", File.ReadAllText(Path.Combine(pinnedWorkspace, ".gitignore")));
        Assert.Contains("must not be a symbolic link", Assert.Throws<InvalidOperationException>(() =>
            settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent)).Message);
    }

    [Fact]
    public void PortableToolLinkRepairUsesThePinnedBinAfterItsPublicNameBecomesAnOutsideSymlink()
    {
        var settings = Settings(_root);
        var agent = Guid.NewGuid();
        var workspace = settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent);
        var toolsBin = Path.Combine(workspace, ".tools", "bin");
        var heldBin = toolsBin + "-held";
        var outside = Path.Combine(_root, "outside-bin");
        Directory.CreateDirectory(outside);
        var oldTarget = Path.Combine("/old-mount", agent.ToString("D"), ".tools", "node", "bin", "node");
        var outsideTarget = Path.Combine("/other-mount", agent.ToString("D"), ".tools", "untouched");
        File.CreateSymbolicLink(Path.Combine(toolsBin, "node"), oldTarget);
        File.CreateSymbolicLink(Path.Combine(outside, "node"), outsideTarget);
        File.WriteAllText(Path.Combine(outside, "sentinel"), "outside bytes");

        settings.EnsureAgentWorkspace(TestWorkspaces.Owner, agent, opened =>
        {
            if (opened != ".tools/bin") return;
            Directory.Move(toolsBin, heldBin);
            Directory.CreateSymbolicLink(toolsBin, outside);
        });

        Assert.Equal(Path.Combine("..", "node", "bin", "node"), new FileInfo(Path.Combine(heldBin, "node")).LinkTarget);
        Assert.Equal(outsideTarget, new FileInfo(Path.Combine(outside, "node")).LinkTarget);
        Assert.Equal("outside bytes", File.ReadAllText(Path.Combine(outside, "sentinel")));
        Assert.Equal(new[] { "node", "sentinel" }, Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal(new[] { "node" }, Directory.GetFileSystemEntries(heldBin).Select(Path.GetFileName).ToArray());
    }

    private static WorkspaceSettings Settings(string root)
    {
        var settings = WorkspaceSettings.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workspaces:RootPath"] = root
            }).Build());
        TestWorkspaces.Provision(root);
        return settings;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

[Collection("Process environment tests")]
public sealed class ExecToolTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "harness-exec", Guid.NewGuid().ToString("N"));
    private readonly string? _previousLocale;
    private readonly string? _previousTimeZone;

    public ExecToolTests()
    {
        _previousLocale = Environment.GetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable);
        _previousTimeZone = Environment.GetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable);
        Environment.SetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable, "C");
        Environment.SetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable, "Etc/UTC");
        Directory.CreateDirectory(_workspace);
    }

    [Fact]
    public async Task OrdinaryCallsResetCwdAndVariablesButShareNativeWorkspacePaths()
    {
        var first = await ExecTool.ExecuteAsync(
            "mkdir -p app; cd app; export LOCAL_TEST_STATE=changed; printf retained > main.ts", _workspace);
        Assert.Equal("succeeded", first.Status);
        var second = await ExecTool.ExecuteAsync(
            "printf '%s\\n' \"$PWD\" \"$HOME\" \"${LOCAL_TEST_STATE-unset}\"; cat app/main.ts", _workspace);
        Assert.Equal("succeeded", second.Status);
        Assert.Equal($"{_workspace}\n{Path.Combine(_workspace, ".home")}\nunset\nretained", second.Stdout);
        Assert.Equal("retained", await File.ReadAllTextAsync(Path.Combine(_workspace, "app", "main.ts")));
    }

    [Theory]
    [InlineData("cp absent-source destination")]
    [InlineData("python3 -c 'raise AssertionError(123)'")]
    [InlineData("bash -c 'exit 9' | cat")]
    public async Task ExplicitCheckedScriptsStopBeforeDependentMutation(string failingStep)
    {
        var target = Path.Combine(_workspace, "source.txt");
        await File.WriteAllTextAsync(target, "retained");
        var result = await ExecTool.ExecuteAsync(
            "set -e -o pipefail\n" + failingStep + "\nprintf damaged > source.txt\nprintf OK", _workspace);
        Assert.Equal("failed", result.Status);
        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("OK", result.Stdout);
        Assert.Equal("retained", await File.ReadAllTextAsync(target));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"background\":false}")]
    [InlineData("{\"command\":\"   \",\"background\":false}")]
    [InlineData("{\"command\":1,\"background\":false}")]
    [InlineData("{\"command\":\"pwd\",\"background\":false,\"extra\":true}")]
    [InlineData("{\"command\":\"pwd\",\"command\":\"ls\",\"background\":false}")]
    [InlineData("{\"command\":\"pwd\",\"background\":false,\"background\":true}")]
    [InlineData("{\"command\":\"pwd\",\"parallel\":false,\"parallel\":true}")]
    [InlineData("{\"command\":\"pwd\",\"parallel\":1}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":0}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":-2}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":1.5}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":\"1\"}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":2147483648}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":999999999999999999999999999999999999}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":1,\"timeout_seconds\":2}")]
    [InlineData("{\"command\":\"pwd\",\"timeout_seconds\":-1}")]
    [InlineData("{\"command\":\"pwd\",\"background\":false,\"timeout_seconds\":-1}")]
    [InlineData("not-json")]
    public void ArgumentsRejectMalformedOrNonStrictObjects(string json)
    {
        Assert.False(ExecTool.TryParseArguments(json, out var command, out var error));
        Assert.Null(command);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ArgumentsAcceptOneNonblankCommandAndDefaultBackgroundFalse()
    {
        Assert.True(ExecTool.TryParseArguments(
            "{\"command\":\"printf hello\"}", out var command, out var background, out var error));
        Assert.Equal("printf hello", command);
        Assert.False(background);
        Assert.Null(error);
    }

    [Fact]
    public async Task ConversationBrowserSessionIsStableAndAvailableToCommands()
    {
        var conversationId = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var command = ExecTool.WithConversationBrowserSession(
            "printf '%s' \"$PLAYWRIGHT_CLI_SESSION\"", conversationId);

        Assert.StartsWith(
            "export PLAYWRIGHT_CLI_SESSION=conversation-11111111222243338444555555555555\n",
            command,
            StringComparison.Ordinal);
        Assert.Equal(
            "conversation-11111111222243338444555555555555",
            (await ExecTool.ExecuteAsync(command, _workspace)).Stdout);
        Assert.Throws<ArgumentException>(() =>
            ExecTool.WithConversationBrowserSession("true", Guid.Empty));
        Assert.Throws<ArgumentException>(() => ExecTool.WithConversationBrowserSession(
            new string('x', ExecTool.MaxCommandLength + 1), conversationId));
    }

    [Fact]
    public void RuntimeCommandValidationAllowsOnlyBoundedCommandsAndInternalSessionPrefix()
    {
        var conversationId = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var maximumCommand = new string('x', ExecTool.MaxCommandLength);
        var wrapped = ExecTool.WithConversationBrowserSession(maximumCommand, conversationId);

        Assert.True(ExecTool.IsValidRuntimeCommand(maximumCommand));
        Assert.True(ExecTool.IsValidRuntimeCommand(wrapped));
        Assert.False(ExecTool.IsValidRuntimeCommand(null));
        Assert.False(ExecTool.IsValidRuntimeCommand("  "));
        Assert.False(ExecTool.IsValidRuntimeCommand(new string('x', ExecTool.MaxCommandLength + 1)));
        Assert.False(ExecTool.IsValidRuntimeCommand(
            "export PLAYWRIGHT_CLI_SESSION=conversation-not-a-guid\n" + maximumCommand));
        Assert.False(ExecTool.IsValidRuntimeCommand(wrapped + "x"));
    }

    [Fact]
    public void ArgumentsAcceptStrictOptionalParallelFlag()
    {
        Assert.True(ExecTool.TryParseArguments(
            "{\"command\":\"printf hello\"}",
            out _, out var defaultBackground, out var defaultParallel, out var error));
        Assert.False(defaultBackground);
        Assert.False(defaultParallel);
        Assert.Null(error);

        Assert.True(ExecTool.TryParseArguments(
            "{\"command\":\"printf hello\",\"parallel\":true}",
            out var command, out var background, out var parallel, out error));
        Assert.Equal("printf hello", command);
        Assert.False(background);
        Assert.True(parallel);
        Assert.Null(error);
    }

    [Fact]
    public void ArgumentsAcceptStrictOptionalBackgroundFlag()
    {
        Assert.True(ExecTool.TryParseArguments(
            "{\"command\":\"printf hello\",\"background\":true}",
            out var command, out var background, out var error));
        Assert.Equal("printf hello", command);
        Assert.True(background);
        Assert.Null(error);

        Assert.False(ExecTool.TryParseArguments(
            "{\"command\":\"printf hello\",\"background\":1}",
            out _, out _, out error));
        Assert.Contains("boolean", error, StringComparison.Ordinal);
    }

    [Fact]
    public void CompletionSteeringIsExplicitBackgroundOnlyAndDefaultsOff()
    {
        Assert.True(ExecTool.TryParseArguments(
            "{\"command\":\"printf hello\",\"background\":true}",
            out _, out var background, out _, out var steerOnComplete,
            out _, out var error));
        Assert.True(background);
        Assert.False(steerOnComplete);
        Assert.Null(error);

        Assert.True(ExecTool.TryParseArguments(
            "{\"steer_on_complete\":true,\"background\":true,\"command\":\"printf hello\"}",
            out _, out background, out _, out steerOnComplete,
            out _, out error));
        Assert.True(background);
        Assert.True(steerOnComplete);
        Assert.Null(error);

        Assert.True(ExecTool.TryParseArguments(
            "{\"command\":\"pwd\",\"steer_on_complete\":false}",
            out _, out background, out _, out steerOnComplete,
            out _, out error));
        Assert.False(background);
        Assert.False(steerOnComplete);
        Assert.Null(error);

        Assert.False(ExecTool.TryParseArguments(
            "{\"command\":\"pwd\",\"background\":false,\"steer_on_complete\":true}",
            out _, out _, out _, out _, out _, out error));
        Assert.Contains("background", error, StringComparison.OrdinalIgnoreCase);

        Assert.False(ExecTool.TryParseArguments(
            "{\"command\":\"pwd\",\"background\":true,\"steer_on_complete\":1}",
            out _, out _, out _, out _, out _, out error));
        Assert.Contains("boolean", error, StringComparison.OrdinalIgnoreCase);
        Assert.False(ExecTool.TryParseArguments(
            "{\"command\":\"pwd\",\"background\":true,\"steer_on_complete\":true,\"steer_on_complete\":false}",
            out _, out _, out _, out _, out _, out error));
        Assert.Contains("duplicate", error, StringComparison.OrdinalIgnoreCase);

        var property = ExecTool.ToolDefinition.InputSchema
            .GetProperty("properties").GetProperty("steer_on_complete");
        Assert.False(property.GetProperty("default").GetBoolean());
        Assert.Contains("request native steering", property.GetProperty("description").GetString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("safe boundary", property.GetProperty("description").GetString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$TMPDIR", ExecTool.ToolDefinition.Description,
            StringComparison.Ordinal);
        Assert.Contains("/tmp is shared volatile 1 GiB tmpfs", ExecTool.ToolDefinition.Description,
            StringComparison.Ordinal);
        Assert.Contains("/sys/fs/cgroup", ExecTool.ToolDefinition.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentsEnforceForegroundAndBackgroundTimeoutBoundsAfterParsingAllProperties()
    {
        Assert.True(ExecTool.TryParseArguments(
            "{\"timeout_seconds\":86400,\"command\":\"printf hello\",\"background\":false}",
            out var command, out var background, out var parallel, out var timeout, out var error));
        Assert.Equal("printf hello", command);
        Assert.False(background);
        Assert.False(parallel);
        Assert.Equal(86400, timeout);
        Assert.Null(error);

        Assert.True(ExecTool.TryParseArguments(
            "{\"timeout_seconds\":604800,\"command\":\"printf hello\",\"background\":true}",
            out command, out background, out parallel, out timeout, out error));
        Assert.Equal("printf hello", command);
        Assert.True(background);
        Assert.False(parallel);
        Assert.Equal(604800, timeout);
        Assert.Null(error);

        Assert.True(ExecTool.TryParseArguments(
            "{\"timeout_seconds\":-1,\"command\":\"printf hello\",\"background\":true}",
            out _, out background, out _, out timeout, out error));
        Assert.True(background);
        Assert.Equal(-1, timeout);
        Assert.Null(error);

        Assert.False(ExecTool.TryParseArguments(
            "{\"background\":false,\"timeout_seconds\":86401,\"command\":\"pwd\"}",
            out command, out _, out _, out _, out error));
        Assert.Null(command);
        Assert.Equal(
            "Exec argument 'timeout_seconds' must be from 1 to 86400 for foreground execution.",
            error);

        Assert.False(ExecTool.TryParseArguments(
            "{\"timeout_seconds\":604801,\"command\":\"pwd\",\"background\":true}",
            out command, out _, out _, out _, out error));
        Assert.Null(command);
        Assert.Equal(
            "Exec argument 'timeout_seconds' must be -1 or from 1 to 604800 for background execution.",
            error);
    }

    [Fact]
    public void DefinitionNeverAdvertisesTimeoutsAboveTheBackgroundMaximum()
    {
        var timeout = ExecTool.ToolDefinition.InputSchema
            .GetProperty("properties").GetProperty("timeout_seconds");
        Assert.Equal("integer", timeout.GetProperty("type").GetString());
        var alternatives = timeout.GetProperty("anyOf").EnumerateArray().ToArray();
        Assert.Equal(-1, alternatives[0].GetProperty("const").GetInt32());
        Assert.Equal(1, alternatives[1].GetProperty("minimum").GetInt32());
        Assert.Equal(RuntimeSettingsDefaults.MaximumBackgroundExecTimeoutSeconds,
            alternatives[1].GetProperty("maximum").GetInt32());
        Assert.Contains("1..86400", timeout.GetProperty("description").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("1..604800", timeout.GetProperty("description").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentsAcceptContractBoundaryAndRejectAnythingLonger()
    {
        var boundary = new string('x', ExecTool.MaxCommandLength);
        var excessive = boundary + "x";

        Assert.True(ExecTool.TryParseArguments(
            JsonSerializer.Serialize(new { command = boundary, background = false }), out var command, out var error));
        Assert.Equal(boundary, command);
        Assert.Null(error);

        Assert.False(ExecTool.TryParseArguments(
            JsonSerializer.Serialize(new { command = excessive, background = false }), out command, out error));
        Assert.Null(command);
        Assert.Contains(ExecTool.MaxCommandLength.ToString(), error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteUsesWorkspaceAndPreservesFilesAcrossCalls()
    {
        var first = await ExecTool.ExecuteAsync("printf persistent > state.txt; pwd", _workspace);
        var second = await ExecTool.ExecuteAsync("cat state.txt", _workspace);

        Assert.Equal("succeeded", first.Status);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(_workspace, first.Stdout.Trim());
        Assert.Equal("succeeded", second.Status);
        Assert.Equal("persistent", second.Stdout);
    }

    [Fact]
    public void TrustedLauncherExecutionRejectsMissingAndUntrustedLaunchers()
    {
        var launcher = Path.Combine(_workspace, "launcher");
        File.WriteAllText(launcher, "placeholder");
        var previous = Environment.GetEnvironmentVariable("HARNESS_EXEC_LAUNCHER");
        try
        {
            Environment.SetEnvironmentVariable("HARNESS_EXEC_LAUNCHER", null);
            Assert.Throws<InvalidOperationException>(() =>
                ExecSandbox.BuildStartInfo(_workspace, "printf blocked", useTrustedLauncher: true));

            Environment.SetEnvironmentVariable("HARNESS_EXEC_LAUNCHER", launcher);
            Assert.Throws<InvalidOperationException>(() =>
                ExecSandbox.BuildStartInfo(_workspace, "printf blocked", useTrustedLauncher: true));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_EXEC_LAUNCHER", previous);
        }
    }

    [Fact]
    public async Task ExecuteUsesExactControlledBashEnvironmentWithoutSourcingFiles()
    {
        var toolsBin = Path.Combine(_workspace, ".tools", "bin");
        Directory.CreateDirectory(toolsBin);
        var tool = Path.Combine(toolsBin, "workspace-tool");
        await File.WriteAllTextAsync(tool, "#!/bin/bash\nprintf tool-ok");
#pragma warning disable CA1416
        File.SetUnixFileMode(tool,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
#pragma warning restore CA1416
        var bashEnv = Path.Combine(_workspace, "bash-env");
        var env = Path.Combine(_workspace, "env");
        await File.WriteAllTextAsync(bashEnv, "export SOURCED_BASH_ENV=yes\n");
        await File.WriteAllTextAsync(env, "export SOURCED_ENV=yes\n");
        var oldBashEnv = Environment.GetEnvironmentVariable("BASH_ENV");
        var oldEnv = Environment.GetEnvironmentVariable("ENV");
        var oldUnexpected = Environment.GetEnvironmentVariable("HARNESS_EXEC_UNEXPECTED");
        var oldLocale = Environment.GetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable);
        var oldTimeZone = Environment.GetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("BASH_ENV", bashEnv);
            Environment.SetEnvironmentVariable("ENV", env);
            Environment.SetEnvironmentVariable("HARNESS_EXEC_UNEXPECTED", "inherited");
            Environment.SetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable, "C");
            Environment.SetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable, "Etc/GMT+5");
            var result = await ExecTool.ExecuteAsync(
                "printf '%s\\n' \"$SHELL\" \"$PATH\" \"$HOME\" \"$LANG\" \"$LC_ALL\" \"$TZ\" \"$DEBIAN_FRONTEND\" \"$TMPDIR\" \"$TMUX_TMPDIR\"; " +
                "umask; printf '%s\\n' \"${SOURCED_BASH_ENV-unset}\" \"${SOURCED_ENV-unset}\" \"${HARNESS_EXEC_UNEXPECTED-unset}\"; " +
                "shopt -q login_shell; printf 'login=%s interactive=%s tool=' \"$?\" \"$([[ $- == *i* ]]; echo $?)\"; workspace-tool",
                _workspace);

            Assert.Equal("succeeded", result.Status);
            Assert.Equal(
                string.Join('\n', new[]
                {
                    "/bin/bash",
                    $"{toolsBin}:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
                    Path.Combine(_workspace, ".home"),
                    "C",
                    "C",
                    "Etc/GMT+5",
                    "noninteractive",
                    Path.Combine(_workspace, ".tmp"),
                    Path.Combine(_workspace, ".tmp"),
                    "0002",
                    "unset",
                    "unset",
                    "unset",
                    "login=1 interactive=1 tool=tool-ok"
                }),
                result.Stdout);

            var transportOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var transported = JsonSerializer.Deserialize<ExecTool.ExecResult>(
                JsonSerializer.Serialize(result, transportOptions), transportOptions)!;
            Assert.Equal(result.Environment, transported.Environment);
            // A command that ran carries only its own output: the environment is the same for every command.
            using var ran = JsonDocument.Parse(ExecTool.ProviderContent(transported));
            Assert.Equal(["status", "process_settlement_confirmed", "exit_code", "stdout", "stderr"],
                ran.RootElement.EnumerateObject().Select(property => property.Name));
            // One that could not be run (not found, not executable, execution_failed) says where it looked.
            using var payload = JsonDocument.Parse(
                ExecTool.ProviderContent(transported with { Status = "failed", ExitCode = 127 }));
            var reportedEnvironment = payload.RootElement.GetProperty("environment");
            Assert.Equal("/bin/bash", reportedEnvironment.GetProperty("shell").GetString());
            Assert.Equal($"{toolsBin}:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
                reportedEnvironment.GetProperty("path").GetString());
            Assert.Equal(Path.Combine(_workspace, ".home"),
                reportedEnvironment.GetProperty("home").GetString());
            Assert.Equal("C", reportedEnvironment.GetProperty("lang").GetString());
            Assert.Equal("C", reportedEnvironment.GetProperty("lc_all").GetString());
            Assert.Equal("Etc/GMT+5", reportedEnvironment.GetProperty("tz").GetString());
            Assert.Equal(Path.Combine(_workspace, ".tmp"),
                reportedEnvironment.GetProperty("tmpdir").GetString());
            Assert.Equal(Path.Combine(_workspace, ".tmp"),
                reportedEnvironment.GetProperty("tmux_tmpdir").GetString());
            Assert.DoesNotContain("$WORKSPACE", payload.RootElement.GetRawText(),
                StringComparison.Ordinal);
            var execution = payload.RootElement.GetProperty("execution");
            Assert.Equal(_workspace, execution.GetProperty("initial_cwd").GetString());
            Assert.Equal("/bin/bash --noprofile --norc -c",
                execution.GetProperty("shell").GetString());
            Assert.Equal("002", execution.GetProperty("umask").GetString());
            Assert.False(execution.GetProperty("sourced_files").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable("BASH_ENV", oldBashEnv);
            Environment.SetEnvironmentVariable("ENV", oldEnv);
            Environment.SetEnvironmentVariable("HARNESS_EXEC_UNEXPECTED", oldUnexpected);
            Environment.SetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable, oldLocale);
            Environment.SetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable, oldTimeZone);
        }
    }

    [Fact]
    public void ExecutionLocaleAndTimeZoneConfigurationFailsClosed()
    {
        var oldLocale = Environment.GetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable);
        var oldTimeZone = Environment.GetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable, "bad locale");
            Assert.Contains("locale", Assert.Throws<InvalidOperationException>(
                ExecTool.ValidateConfiguredEnvironment).Message, StringComparison.OrdinalIgnoreCase);

            Environment.SetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable, ExecTool.DefaultLocale);
            Environment.SetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable, "../UTC");
            Assert.Contains("time zone", Assert.Throws<InvalidOperationException>(
                ExecTool.ValidateConfiguredEnvironment).Message, StringComparison.OrdinalIgnoreCase);

            Environment.SetEnvironmentVariable(
                ExecTool.TimeZoneEnvironmentVariable, "Etc/DefinitelyMissing");
            Assert.Contains("unavailable", Assert.Throws<InvalidOperationException>(
                ExecTool.ValidateConfiguredEnvironment).Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable, oldLocale);
            Environment.SetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable, oldTimeZone);
        }
    }

    [Fact]
    public async Task ExecuteHomePersistsAcrossCalls()
    {
        var first = await ExecTool.ExecuteAsync(
            "test -w \"$HOME\"; printf stable > \"$HOME/state.txt\"", _workspace);
        var second = await ExecTool.ExecuteAsync(
            "test \"$HOME\" = \"$PWD/.home\"; cat \"$HOME/state.txt\"", _workspace);

        Assert.Equal("succeeded", first.Status);
        Assert.Equal("succeeded", second.Status);
        Assert.Equal("stable", second.Stdout);
    }

    [Fact]
    public async Task ExecuteCannotReadOutsideWorkspaceDirectlyOrThroughSymbolicLink()
    {
        var outside = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".harness-exec-private",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var secretPath = Path.Combine(outside, "secret.txt");
        const string secret = "must-not-cross-sandbox";
        await File.WriteAllTextAsync(secretPath, secret);
        try
        {
            var quotedPath = "'" + secretPath.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            var direct = await ExecTool.ExecuteAsync($"cat -- {quotedPath}", _workspace);
            var linked = await ExecTool.ExecuteAsync(
                $"ln -s -- {quotedPath} escaped-secret; cat escaped-secret", _workspace);

            Assert.Equal("failed", direct.Status);
            Assert.Equal("failed", linked.Status);
            Assert.DoesNotContain(secret, direct.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, linked.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteCanUseSharedTemporaryDirectory()
    {
        var path = $"/tmp/harness-exec-test-{Guid.NewGuid():N}";
        var quotedPath = "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        var result = await ExecTool.ExecuteAsync(
            $"printf temporary > {quotedPath}; cat -- {quotedPath}; rm -- {quotedPath}",
            _workspace);

        Assert.Equal("succeeded", result.Status);
        Assert.Equal("temporary", result.Stdout);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task ExecuteDistinguishesNonzeroAndTimeout()
    {
        var nonzero = await ExecTool.ExecuteAsync("printf problem >&2; exit 7", _workspace);
        Assert.Equal("failed", nonzero.Status);
        Assert.Equal(7, nonzero.ExitCode);
        Assert.Equal("problem", nonzero.Stderr);

        var timedOut = await ExecTool.ExecuteAsync(
            "sleep 30 & wait",
            _workspace,
            TimeSpan.FromMilliseconds(100));
        Assert.Equal("timed_out", timedOut.Status);
        Assert.Null(timedOut.ExitCode);
        Assert.Equal(ExecTool.ForegroundTimeoutMessage(TimeSpan.FromSeconds(1)), timedOut.Error);
        Assert.StartsWith("Foreground command exceeded the configured 1 second timeout", timedOut.Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExactInlineBoundaryDoesNotSpill()
    {
        var result = await ExecTool.ExecuteAsync(
            $"head -c {ExecTool.MaxOutputBytes} /dev/zero | tr '\\0' x",
            _workspace);

        Assert.Equal("succeeded", result.Status);
        Assert.Equal(ExecTool.MaxOutputBytes, result.StdoutByteCount);
        Assert.Equal(new string('x', ExecTool.MaxOutputBytes), result.Stdout);
        Assert.Equal(ExecTool.MaxOutputBytes, Encoding.UTF8.GetByteCount(result.Stdout));
        Assert.False(result.StdoutTruncated);
        Assert.False(result.StdoutSpilled);
        Assert.Null(result.StdoutSpillPath);
        Assert.Null(result.StdoutSpillError);
        Assert.False(Directory.Exists(Path.Combine(_workspace, ".harness", "exec-output")));
    }

    [Fact]
    public async Task BoundaryPlusOneSpillsCompleteRawBytesAtWorkspaceRelativePath()
    {
        var executionId = Guid.NewGuid();
        var result = await ExecTool.ExecuteAsync(
            $"head -c {ExecTool.MaxOutputBytes + 1} /dev/zero | tr '\\0' x",
            _workspace,
            executionId: executionId);

        Assert.Equal(ExecTool.MaxOutputBytes + 1, result.StdoutByteCount);
        Assert.True(result.StdoutTruncated);
        Assert.True(result.StdoutSpilled);
        Assert.Equal($".harness/exec-output/{executionId:N}/stdout.log", result.StdoutSpillPath);
        Assert.False(Path.IsPathFullyQualified(result.StdoutSpillPath!));
        Assert.Contains($"[HARNESS_SPILL path={result.StdoutSpillPath} offset=0 total_bytes={ExecTool.MaxOutputBytes + 1}]", result.Stdout,
            StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(result.Stdout) <= ExecTool.MaxOutputBytes);
        Assert.Equal(
            Enumerable.Repeat((byte)'x', ExecTool.MaxOutputBytes + 1),
            await File.ReadAllBytesAsync(Path.Combine(_workspace, result.StdoutSpillPath!)));
        Assert.False(result.StderrSpilled);
        Assert.Null(result.StderrSpillPath);
        Assert.False(File.Exists(Path.Combine(
            _workspace, ".harness", "exec-output", executionId.ToString("N"), "stderr.log")));
    }

    [Fact]
    public async Task SimultaneousStreamsSpillSeparatelyAndPreserveNonzeroResult()
    {
        var result = await ExecTool.ExecuteAsync(
            "head -c 70000 /dev/zero | tr '\\0' x; head -c 71000 /dev/zero | tr '\\0' y >&2; exit 7",
            _workspace);

        Assert.Equal("failed", result.Status);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(70_000, result.StdoutByteCount);
        Assert.Equal(71_000, result.StderrByteCount);
        Assert.True(result.StdoutTruncated);
        Assert.True(result.StderrTruncated);
        Assert.True(result.StdoutSpilled);
        Assert.True(result.StderrSpilled);
        Assert.True(Encoding.UTF8.GetByteCount(result.Stdout) <= ExecTool.MaxOutputBytes);
        Assert.True(Encoding.UTF8.GetByteCount(result.Stderr) <= ExecTool.MaxOutputBytes);
        Assert.NotEqual(result.StdoutSpillPath, result.StderrSpillPath);
        Assert.Equal(70_000, new FileInfo(Path.Combine(_workspace, result.StdoutSpillPath!)).Length);
        Assert.Equal(71_000, new FileInfo(Path.Combine(_workspace, result.StderrSpillPath!)).Length);
        Assert.All(await File.ReadAllBytesAsync(Path.Combine(_workspace, result.StdoutSpillPath!)),
            value => Assert.Equal((byte)'x', value));
        Assert.All(await File.ReadAllBytesAsync(Path.Combine(_workspace, result.StderrSpillPath!)),
            value => Assert.Equal((byte)'y', value));
    }

    [Fact]
    public async Task Utf8SplitAtPreviewBoundaryDoesNotChangeCompleteSpillBytes()
    {
        var executionId = Guid.NewGuid();
        var output = Path.Combine(_workspace, "utf8.bin");
        // 3-byte scalars on both sides of the omitted middle; at least one of the head
        // and tail cuts falls inside a scalar for this length.
        var expected = Enumerable.Range(0, 2 * ExecTool.MaxOutputBytes / 3 + 1)
            .SelectMany(_ => new byte[] { 0xE2, 0x82, 0xAC }).ToArray();
        await File.WriteAllBytesAsync(output, expected);

        var result = await ExecTool.ExecuteAsync(
            "cat utf8.bin", _workspace, executionId: executionId);

        Assert.True(result.StdoutTruncated);
        Assert.True(result.StdoutSpilled);
        Assert.Equal(expected.Length, result.StdoutByteCount);
        Assert.DoesNotContain('\uFFFD', result.Stdout);
        var marker = $"full output saved at .harness/exec-output/{executionId:N}/stdout.log ...]\n" +
                     $"[HARNESS_SPILL path=.harness/exec-output/{executionId:N}/stdout.log offset=0 total_bytes={expected.Length}]\n";
        var markerAt = result.Stdout.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerAt > 0);
        Assert.All(result.Stdout[..result.Stdout.LastIndexOf("\n[... ", markerAt, StringComparison.Ordinal)],
            character => Assert.Equal('€', character));
        Assert.All(result.Stdout[(markerAt + marker.Length)..], character => Assert.Equal('€', character));
        Assert.True(Encoding.UTF8.GetByteCount(result.Stdout) <= ExecTool.MaxOutputBytes);
        Assert.Equal(expected, await File.ReadAllBytesAsync(
            Path.Combine(_workspace, result.StdoutSpillPath!)));
    }

    [Fact]
    public async Task InvalidBinaryPreviewAccountsForReplacementEncodingWithinByteLimit()
    {
        var output = Path.Combine(_workspace, "invalid.bin");
        var expected = Enumerable.Repeat((byte)0xFF, ExecTool.MaxOutputBytes + 1).ToArray();
        await File.WriteAllBytesAsync(output, expected);

        var result = await ExecTool.ExecuteAsync("cat invalid.bin", _workspace);

        Assert.True(result.StdoutTruncated);
        Assert.True(result.StdoutSpilled);
        Assert.Contains('\uFFFD', result.Stdout);
        Assert.True(Encoding.UTF8.GetByteCount(result.Stdout) <= ExecTool.MaxOutputBytes);
        Assert.Equal(expected, await File.ReadAllBytesAsync(
            Path.Combine(_workspace, result.StdoutSpillPath!)));
    }

    [Fact]
    public async Task SpillFailureReportsTruncatedWithoutClaimingPreservation()
    {
        var executionId = Guid.NewGuid();
        var blockedPath = Path.Combine(
            _workspace, ".harness", "exec-output", executionId.ToString("N"), "stdout.log");
        Directory.CreateDirectory(blockedPath);

        var result = await ExecTool.ExecuteAsync(
            $"head -c {ExecTool.MaxOutputBytes + 1} /dev/zero | tr '\\0' x",
            _workspace,
            executionId: executionId);

        Assert.Equal(ExecTool.MaxOutputBytes + 1, result.StdoutByteCount);
        Assert.True(result.StdoutTruncated);
        Assert.False(result.StdoutSpilled);
        Assert.Null(result.StdoutSpillPath);
        Assert.False(string.IsNullOrWhiteSpace(result.StdoutSpillError));
        Assert.Contains("full output was not preserved", result.Stdout, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(result.Stdout) <= ExecTool.MaxOutputBytes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SpillFlushAndCloseFailuresAlwaysCloseAndRetainBothStageDiagnostics(bool failFlush, bool failClose)
    {
        var flush = failFlush ? new IOException("flush-marker " + new string('f', 2_000)) : null;
        var close = failClose ? new IOException("close-marker " + new string('c', 2_000)) : null;
        using var spill = new FaultingSpillFile(Path.Combine(_workspace, "faulted-spill.log"), flushFailure: flush, closeFailure: close);
        var handle = spill.SafeFileHandle;
        using var capture = new ExecTool.BoundedUtf8Capture(ExecTool.MaxOutputBytes,
            _workspace, ".harness/exec-output/faulted", "stdout.log", _ => spill);
        using var source = new MemoryStream(Enumerable.Repeat((byte)'x', ExecTool.MaxOutputBytes + 1).ToArray());

        await capture.CopyFromAsync(source);
        var result = capture.GetResult();

        Assert.True(handle.IsClosed);
        Assert.Equal(1, spill.CloseCalls);
        Assert.Equal(ExecTool.MaxOutputBytes + 1, result.ByteCount);
        Assert.False(result.Spilled);
        Assert.Null(result.SpillPath);
        Assert.Contains("full output was not preserved", result.Preview, StringComparison.Ordinal);
        Assert.True(result.SpillError!.Length <= ExecTool.MaxErrorLength);
        if (failFlush) Assert.Contains("flush-marker", result.SpillError, StringComparison.Ordinal);
        if (failClose) Assert.Contains("close-marker", result.SpillError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpillWriteAndCloseFailuresPreserveExpectedReceiptOrUnexpectedAggregate(bool unexpectedWrite)
    {
        Exception write = unexpectedWrite ? new InvalidOperationException("write-marker") : new IOException("write-marker");
        var close = new IOException("close-marker");
        using var spill = new FaultingSpillFile(Path.Combine(_workspace, "write-fault-spill.log"), writeFailure: write, closeFailure: close);
        var handle = spill.SafeFileHandle;
        using var capture = new ExecTool.BoundedUtf8Capture(ExecTool.MaxOutputBytes,
            _workspace, ".harness/exec-output/write-fault", "stdout.log", _ => spill);
        using var source = new MemoryStream(new byte[ExecTool.MaxOutputBytes + 1]);

        if (unexpectedWrite)
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => capture.CopyFromAsync(source));
            Assert.Contains(write, failure.Flatten().InnerExceptions);
            Assert.Contains(close, failure.Flatten().InnerExceptions);
        }
        else
        {
            await capture.CopyFromAsync(source);
            var result = capture.GetResult();
            Assert.False(result.Spilled);
            Assert.Contains("write-marker", result.SpillError!, StringComparison.Ordinal);
            Assert.Contains("close-marker", result.SpillError!, StringComparison.Ordinal);
        }
        Assert.True(handle.IsClosed);
        Assert.Equal(1, spill.CloseCalls);
    }

    [Fact]
    public async Task ReplacementPreviewSpillClosesAfterFlushFailureAndRetainsCloseFailure()
    {
        using var spill = new FaultingSpillFile(Path.Combine(_workspace, "preview-fault-spill.log"),
            flushFailure: new IOException("preview-flush-marker"), closeFailure: new IOException("preview-close-marker"));
        var handle = spill.SafeFileHandle;
        using var capture = new ExecTool.BoundedUtf8Capture(ExecTool.MaxOutputBytes,
            _workspace, ".harness/exec-output/preview-fault", "stdout.log", _ => spill);
        using var source = new MemoryStream(Enumerable.Repeat((byte)0xFF, 30_000).ToArray());
        await capture.CopyFromAsync(source);

        var result = capture.GetResult();

        Assert.True(handle.IsClosed);
        Assert.Equal(1, spill.CloseCalls);
        Assert.False(result.Spilled);
        Assert.Contains("preview-flush-marker", result.SpillError!, StringComparison.Ordinal);
        Assert.Contains("preview-close-marker", result.SpillError!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaptureReadFailureRetainsBothFlushAndCloseFailuresAfterClosingTheFile()
    {
        var read = new IOException("read-marker");
        var flush = new IOException("flush-marker");
        var close = new IOException("close-marker");
        using var spill = new FaultingSpillFile(Path.Combine(_workspace, "read-fault-spill.log"), flushFailure: flush, closeFailure: close);
        var handle = spill.SafeFileHandle;
        using var capture = new ExecTool.BoundedUtf8Capture(ExecTool.MaxOutputBytes,
            _workspace, ".harness/exec-output/read-fault", "stdout.log", _ => spill);
        using var source = new FaultingCaptureSource(new byte[ExecTool.MaxOutputBytes + 1], read);

        var failure = await Assert.ThrowsAsync<AggregateException>(() => capture.CopyFromAsync(source));

        var causes = failure.Flatten().InnerExceptions;
        Assert.Contains(read, causes);
        Assert.Contains(flush, causes);
        Assert.Contains(close, causes);
        Assert.True(handle.IsClosed);
        Assert.Equal(1, spill.CloseCalls);
    }

    [Fact]
    public async Task SpillDoesNotFollowSymlinkedOutputDirectoryOutsideWorkspace()
    {
        if (!OperatingSystem.IsLinux()) return;

        var executionId = Guid.NewGuid();
        var outside = Path.Combine(
            Path.GetTempPath(), "harness-exec-spill-outside", Guid.NewGuid().ToString("N"));
        var outputRoot = Path.Combine(_workspace, ".harness", "exec-output");
        Directory.CreateDirectory(outputRoot);
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(outputRoot, executionId.ToString("N")), outside);

        try
        {
            var result = await ExecTool.ExecuteAsync(
                $"head -c {ExecTool.MaxOutputBytes + 1} /dev/zero | tr '\\0' x",
                _workspace,
                executionId: executionId);

            Assert.Equal("succeeded", result.Status);
            Assert.True(result.StdoutTruncated);
            Assert.False(result.StdoutSpilled);
            Assert.NotNull(result.StdoutSpillError);
            Assert.False(File.Exists(Path.Combine(outside, "stdout.log")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task TimeoutPreservesOutputSpilledBeforeTermination()
    {
        // The timeout covers starting the pipeline too, so on a loaded host it can end the command before all 70,000
        // bytes were written. Whatever was written must still be kept, and the timeout then doubles until the whole
        // output comes before termination, which this test is about.
        for (var timeout = TimeSpan.FromMilliseconds(200); ; timeout *= 2)
        {
            var result = await ExecTool.ExecuteAsync(
                "head -c 70000 /dev/zero | tr '\\0' z; sleep 30",
                _workspace,
                timeout);

            Assert.Equal("timed_out", result.Status);
            if (result.StdoutByteCount == 70_000)
            {
                Assert.True(result.StdoutTruncated);
                Assert.True(result.StdoutSpilled);
                Assert.Equal(70_000, new FileInfo(Path.Combine(_workspace, result.StdoutSpillPath!)).Length);
                return;
            }
            Assert.InRange(result.StdoutByteCount, 0, 70_000);
            if (result.StdoutSpilled)
                Assert.Equal(result.StdoutByteCount, new FileInfo(Path.Combine(_workspace, result.StdoutSpillPath!)).Length);
            Assert.True(timeout < TimeSpan.FromSeconds(10), "the output never came before the timeout");
        }
    }

    [Fact]
    public async Task ExecuteFailsFastAndKillsBackgroundChildThatKeepsInheritedPipes()
    {
        var marker = Path.Combine(_workspace, "pipe-leak-marker");
        var execution = ExecTool.ExecuteAsync(
            "(sleep 1; printf leaked > pipe-leak-marker) &",
            _workspace,
            TimeSpan.FromSeconds(5));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("execution_failed", result.Status);
        Assert.Null(result.ExitCode);
        Assert.Contains("background process", result.Error, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task ExecuteExternalCancellationKillsProcessGroupAndBackgroundChild()
    {
        var marker = Path.Combine(_workspace, "cancelled-leak-marker");
        using var cancellation = new CancellationTokenSource();
        var execution = ExecTool.ExecuteAsync(
            "(sleep 1; printf leaked > cancelled-leak-marker) & wait",
            _workspace,
            TimeSpan.FromSeconds(5),
            cancellation.Token);

        await Task.Delay(TimeSpan.FromMilliseconds(100));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task TerminateExecutionKillsLauncherBeforeItCreatesProcessGroup()
    {
        var marker = Path.Combine(_workspace, "launcher-leak-marker");
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo("/bin/bash")
            {
                UseShellExecute = false,
                WorkingDirectory = _workspace
            }
        };
        process.StartInfo.ArgumentList.Add("--noprofile");
        process.StartInfo.ArgumentList.Add("--norc");
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("(sleep 1; printf leaked > launcher-leak-marker) & wait");

        Assert.True(process.Start());
        await ExecTool.TerminateExecutionAsync(process, process.Id);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));

        Assert.False(File.Exists(marker));
    }

    // A stop takes effect when the process next runs, and until then it can finish a fork that no list taken meanwhile
    // shows. Eight busy children on the root's only CPU make it wait for that.
    [Fact]
    public async Task TerminateExecutionLeavesNoChildForkedWhileTheLauncherIsBeingStopped()
    {
        var cpu = File.ReadLines("/proc/self/status").First(line => line.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))
            .Split('\t')[1].Split('-', ',')[0];
        for (var round = 0; round < 20; round++)
        {
            var name = "token" + Guid.NewGuid().ToString("N");
            using var process = new System.Diagnostics.Process
            {
                StartInfo = new("taskset")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    ArgumentList =
                    {
                        "-c", cpu, "/bin/bash", "--noprofile", "--norc", "-c",
                        $"exec 3<&0; for i in 1 2 3 4 5 6 7 8; do while :; do :; done & done; while :; do (read -rt 5 -u 3 {name}) & done"
                    }
                }
            };
            Assert.True(process.Start());
            // The root and the busy children carry the name too.
            for (var attempt = 0; attempt < 1000 && Children(name) < 11; attempt++)
                await Task.Delay(TimeSpan.FromMilliseconds(1));

            await ExecTool.TerminateExecutionAsync(process, process.Id);

            // The killed children need a moment to go; a missed one keeps waiting for its input.
            var left = Children(name);
            for (var attempt = 0; attempt < 100 && left > 0; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10));
                left = Children(name);
            }
            Assert.True(left == 0, $"Round {round}: {left} children were left running.");
        }

        static int Children(string name) => Directory.EnumerateDirectories("/proc")
            .Where(path => int.TryParse(Path.GetFileName(path), out _))
            .Count(path => StartedProcessSignals.ReadProcFile(Path.Combine(path, "cmdline"), 4096) is { } line
                && System.Text.Encoding.UTF8.GetString(line).Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SupervisedTerminationAllowsCleanupBeforeForceKill()
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo("/bin/bash")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                WorkingDirectory = _workspace
            }
        };
        process.StartInfo.ArgumentList.Add("--noprofile");
        process.StartInfo.ArgumentList.Add("--norc");
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add(
            "trap 'printf cleaned > supervised-cleanup; exit 0' TERM; printf 'ready\\n'; while :; do sleep 1; done");
        Assert.True(process.Start());
        try
        {
            Assert.Equal("ready", await process.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(5)));
            await ExecTool.TerminateExecutionAsync(process, process.Id, supervised: true);
            Assert.True(process.HasExited);
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("cleaned", await File.ReadAllTextAsync(Path.Combine(_workspace, "supervised-cleanup")));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task ExecuteFailsAndKillsRedirectedBackgroundChildAfterShellExit()
    {
        var marker = Path.Combine(_workspace, "redirected-leak-marker");
        var result = await ExecTool.ExecuteAsync(
            "(sleep 1; printf leaked > redirected-leak-marker) >/dev/null 2>&1 &",
            _workspace,
            TimeSpan.FromSeconds(5));

        Assert.Equal("execution_failed", result.Status);
        Assert.Null(result.ExitCode);
        Assert.Contains("background process", result.Error, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task FileExecutionFailsFastAndKillsBackgroundChildThatKeepsInheritedPipes()
    {
        var marker = Path.Combine(_workspace, "file-pipe-leak-marker");
        var execution = ExecFileExecution.ExecuteAsync(
            "(sleep 1; printf leaked > file-pipe-leak-marker) &",
            _workspace,
            ".harness/test-job/stdout.log",
            ".harness/test-job/stderr.log",
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken,
            useTrustedLauncher: false);
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("execution_failed", result.Status);
        Assert.Null(result.ExitCode);
        Assert.Contains("background process", result.Error, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(1_300), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task FileExecutionRejectsSymlinkedOutputParentBeforeStartingCommand()
    {
        if (!OperatingSystem.IsLinux()) return;

        var outside = Path.Combine(
            Path.GetTempPath(), "harness-exec-outside", Guid.NewGuid().ToString("N"));
        var linkedOutput = Path.Combine(_workspace, "linked-output");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(linkedOutput, outside);

        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => ExecFileExecution.ExecuteAsync(
                "printf ran > should-not-run",
                _workspace,
                "linked-output/stdout.log",
                "linked-output/stderr.log",
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken,
                useTrustedLauncher: false));

            Assert.False(File.Exists(Path.Combine(outside, "stdout.log")));
            Assert.False(File.Exists(Path.Combine(outside, "stderr.log")));
            Assert.False(File.Exists(Path.Combine(_workspace, "should-not-run")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    private sealed class FaultingSpillFile(string path, Exception? writeFailure = null,
        Exception? flushFailure = null, Exception? closeFailure = null)
        : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4_096, useAsync: true)
    {
        private bool asyncClosing;
        private bool closed;
        internal int CloseCalls { get; private set; }
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            flushFailure is null ? base.FlushAsync(cancellationToken) : Task.FromException(flushFailure);
        public override void Flush()
        {
            if (flushFailure is not null) throw flushFailure;
            base.Flush();
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            writeFailure is null ? base.WriteAsync(buffer, offset, count, cancellationToken) : Task.FromException(writeFailure);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            writeFailure is null ? base.WriteAsync(buffer, cancellationToken) : ValueTask.FromException(writeFailure);
        public override async ValueTask DisposeAsync()
        {
            if (closed) return;
            asyncClosing = true;
            CloseCalls++;
            try { await base.DisposeAsync(); }
            finally { asyncClosing = false; closed = true; }
            if (closeFailure is not null) throw closeFailure;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && closed) return;
            base.Dispose(disposing);
            if (disposing && !asyncClosing)
            {
                closed = true;
                CloseCalls++;
                if (closeFailure is not null) throw closeFailure;
            }
        }
    }

    private sealed class FaultingCaptureSource(byte[] bytes, Exception failure) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length ? ValueTask.FromException<int>(failure) : base.ReadAsync(buffer, cancellationToken);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ExecTool.LocaleEnvironmentVariable, _previousLocale);
        Environment.SetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable, _previousTimeZone);
        Directory.Delete(_workspace, recursive: true);
    }
}

[CollectionDefinition("Process environment tests", DisableParallelization = true)]
public sealed class ProcessEnvironmentTestCollection;
