using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecutionRootsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-execution-roots", Guid.NewGuid().ToString("N"));
    private readonly Guid _agent = Guid.NewGuid();
    private readonly Guid _project = Guid.NewGuid();
    private readonly Guid _conversation = Guid.NewGuid();

    public ExecutionRootsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task DefaultSourceResolvesEveryConversationToItsAgentWorkspaceWithoutEffects()
    {
        var resolver = new WorkspaceSettings(_root).AgentRoots();
        var root = await resolver.ResolveAsync(Guid.NewGuid(), _agent, _conversation, TestContext.Current.CancellationToken);

        Assert.Equal(ExecutionRootKind.Agent, root.Kind);
        Assert.Equal(Path.Combine(_root, _agent.ToString("D")), root.ServerPath);
        Assert.Equal($"/workspaces/{_agent:D}", root.ExecPath);
        Assert.Equal(CodingMode.Build, root.Mode);
        Assert.Equal(ExecRootDescriptor.Agent(_agent), root.Descriptor);
        Assert.Equal("inbox", root.ManagedAreaDirectory("inbox"));
        Assert.False(Directory.Exists(root.ServerPath), "Resolution must not create or repair a root.");

        Assert.Same(root, resolver.Prepare(root));
        Assert.True(Directory.Exists(Path.Combine(root.ServerPath, ".home")));
        Assert.True(File.Exists(Path.Combine(root.ServerPath, ".gitignore")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            resolver.ResolveAsync(Guid.NewGuid(), Guid.Empty, _conversation, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            resolver.ResolveAsync(Guid.NewGuid(), _agent, Guid.Empty, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false, "build")]
    [InlineData(true, "plan")]
    public async Task CodingConversationResolvesToItsWorktreeAndMode(bool planMode, string wireMode)
    {
        var mode = planMode ? CodingMode.Plan : CodingMode.Build;
        var source = new TestCodingRoots();
        source.Bindings[_conversation] = new(_project, _conversation, mode);
        var resolver = new ExecutionRootResolver(new WorkspaceSettings(_root), source);

        var root = await resolver.ResolveAsync(Guid.NewGuid(), _agent, _conversation, TestContext.Current.CancellationToken);

        Assert.Equal(ExecutionRootKind.Worktree, root.Kind);
        Assert.Equal(_project, root.ProjectId);
        Assert.Equal(_conversation, root.CodingConversationId);
        Assert.Equal(mode, root.Mode);
        Assert.Equal(Path.Combine(_root, "projects", _project.ToString("D"), "worktrees", _conversation.ToString("D")),
            root.ServerPath);
        Assert.Equal($"/workspaces/projects/{_project:D}/worktrees/{_conversation:D}", root.ExecPath);
        Assert.Equal(new ExecRootDescriptor("worktree", _agent, _project, _conversation, wireMode), root.Descriptor);
        Assert.Equal(".harness/inbox", root.ManagedAreaDirectory("inbox"));
        Assert.Equal(".harness/outbox", root.ManagedAreaDirectory("outbox"));
        Assert.Throws<ArgumentException>(() => root.ManagedAreaDirectory("plans"));
    }

    [Fact]
    public async Task SubagentChildrenShareTheParentCodingRootAndCorruptChainsFailClosed()
    {
        var source = new TestCodingRoots();
        var child = Guid.NewGuid();
        source.Bindings[_conversation] = new(_project, _conversation, CodingMode.Plan);
        source.Parents[child] = _conversation;
        var resolver = new ExecutionRootResolver(new WorkspaceSettings(_root), source);

        var root = await resolver.ResolveAsync(Guid.NewGuid(), _agent, child, TestContext.Current.CancellationToken);
        Assert.Equal(ExecutionRootKind.Worktree, root.Kind);
        Assert.Equal(_conversation, root.CodingConversationId);
        Assert.Equal(CodingMode.Plan, root.Mode);

        var ordinaryChild = Guid.NewGuid();
        source.Parents[ordinaryChild] = Guid.NewGuid();
        Assert.Equal(ExecutionRootKind.Agent,
            (await resolver.ResolveAsync(Guid.NewGuid(), _agent, ordinaryChild, TestContext.Current.CancellationToken)).Kind);

        var looping = Guid.NewGuid();
        source.Parents[looping] = looping;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync(Guid.NewGuid(), _agent, looping, TestContext.Current.CancellationToken));

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        source.Parents[first] = second;
        source.Parents[second] = first;
        Assert.Contains("depth", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync(Guid.NewGuid(), _agent, first, TestContext.Current.CancellationToken))).Message);

        var invalid = Guid.NewGuid();
        source.Bindings[invalid] = new(Guid.Empty, invalid, CodingMode.Build);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync(Guid.NewGuid(), _agent, invalid, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WorktreePreparationNeverCreatesAndRefusesMissingOrLinkedWorktrees()
    {
        var source = new TestCodingRoots();
        source.Bindings[_conversation] = new(_project, _conversation, CodingMode.Build);
        var resolver = new ExecutionRootResolver(new WorkspaceSettings(_root), source);
        var root = await resolver.ResolveAsync(Guid.NewGuid(), _agent, _conversation, TestContext.Current.CancellationToken);

        Assert.Contains("unavailable", Assert.Throws<InvalidOperationException>(() => resolver.Prepare(root)).Message);
        Assert.False(Directory.Exists(root.ServerPath));

        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(Path.GetDirectoryName(root.ServerPath)!);
        Directory.CreateSymbolicLink(root.ServerPath, elsewhere);
        Assert.Throws<InvalidOperationException>(() => resolver.Prepare(root));

        Directory.Delete(root.ServerPath);
        Directory.CreateDirectory(root.ServerPath);
        Assert.Same(root, resolver.Prepare(root));
        Assert.False(File.Exists(Path.Combine(root.ServerPath, ".gitignore")),
            "Agent-workspace ignore seeding must not run for worktrees.");
    }

    [Fact]
    public void ExecVisibleRootUsesTheRootRelativeLayout()
    {
        var worktree = Path.Combine(_root, "projects", _project.ToString("D"), "worktrees", _conversation.ToString("D"));
        Assert.Equal($"/workspaces/projects/{_project:D}/worktrees/{_conversation:D}",
            WorkspacePathNormalization.ExecVisibleRoot(worktree + "/"));
        Assert.Equal($"/workspaces/{_agent:D}",
            WorkspacePathNormalization.ExecVisibleRoot(Path.Combine(_root, _agent.ToString("D"))));
        Assert.Equal("src/app.py", WorkspacePathNormalization.Normalize(
            $"/workspaces/projects/{_project:D}/worktrees/{_conversation:D}/src/app.py", worktree, out var note));
        Assert.NotNull(note);
        var otherConversation = $"/workspaces/projects/{_project:D}/worktrees/{Guid.NewGuid():D}/x";
        Assert.Equal(otherConversation, WorkspacePathNormalization.Normalize(otherConversation, worktree, out note));
        Assert.Null(note);
        Assert.Equal(".harness/outbox", ExecutionRootLayout.ManagedAreaDirectory(worktree, "outbox"));
        Assert.Equal("outbox", ExecutionRootLayout.ManagedAreaDirectory(Path.Combine(_root, _agent.ToString("D")), "outbox"));
    }

    [Fact]
    public void RootDescriptorWireFormatRoundTripsAndIsStrict()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var worktree = ExecRootDescriptor.Worktree(_agent, _project, _conversation, CodingMode.Plan);
        var json = JsonSerializer.Serialize(worktree, web);
        Assert.Equal($$"""{"kind":"worktree","agentId":"{{_agent:D}}","projectId":"{{_project:D}}","conversationId":"{{_conversation:D}}","mode":"plan"}""", json);
        Assert.Equal(worktree, JsonSerializer.Deserialize<ExecRootDescriptor>(json, web));
        Assert.Equal($$"""{"kind":"agent","agentId":"{{_agent:D}}","projectId":null,"conversationId":null,"mode":null}""",
            JsonSerializer.Serialize(ExecRootDescriptor.Agent(_agent), web));

        ExecRootDescriptor.Validate(worktree, allowAgent: false, allowWorktree: true, allowProject: false);
        ExecRootDescriptor.Validate(ExecRootDescriptor.Project(_agent, _project), false, false, allowProject: true);
        foreach (var invalid in new ExecRootDescriptor?[]
                 {
                     null,
                     ExecRootDescriptor.Agent(Guid.Empty),
                     new("agent", _agent, _project),
                     new("agent", _agent, Mode: "build"),
                     new("worktree", _agent, _project, _conversation, "Build"),
                     new("worktree", _agent, _project, null, "build"),
                     new("worktree", _agent, Guid.Empty, _conversation, "build"),
                     new("project", _agent, _project, _conversation),
                     new("project", _agent, _project, Mode: "plan"),
                     new("Agent", _agent),
                     new("other", _agent)
                 })
            Assert.Throws<ArgumentException>(() =>
                ExecRootDescriptor.Validate(invalid, allowAgent: true, allowWorktree: true, allowProject: true));
        Assert.Throws<ArgumentException>(() => ExecRootDescriptor.Validate(
            ExecRootDescriptor.Project(_agent, _project), allowAgent: true, allowWorktree: true, allowProject: false));
        Assert.Throws<ArgumentException>(() => ExecRootDescriptor.Validate(
            ExecRootDescriptor.Agent(_agent), allowAgent: false, allowWorktree: true, allowProject: true));
    }

    [Fact]
    public void ExecuteRequestsCarryTheRootAndPinTheSameJobLogLayoutForEveryRootKind()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var fence = new ExecFileFence(Guid.NewGuid(), 3);
        var job = Guid.NewGuid();
        var directory = $".harness/exec-jobs/{Guid.NewGuid():D}/{job:D}";
        foreach (var root in new[] { ExecRootDescriptor.Agent(_agent), ExecRootDescriptor.Worktree(_agent, _project, _conversation, CodingMode.Plan) })
        {
            var background = new ExecRuntimeRequest(root, "true", null, job, $"{directory}/stdout.log", $"{directory}/stderr.log", fence);
            var wire = JsonSerializer.Deserialize<ExecRuntimeRequest>(JsonSerializer.Serialize(background, web), web)!;
            Assert.Equal(root, wire.Root);
            ExecRuntimeHost.Validate(wire);
            ExecRuntimeHost.Validate(new ExecRuntimeRequest(root, "true", 5, Guid.NewGuid(), null, null, fence, Guid.NewGuid()));
            Assert.Throws<ArgumentException>(() => ExecRuntimeHost.Validate(background with
            {
                StdoutRelativePath = $"../{directory}/stdout.log",
                StderrRelativePath = $"../{directory}/stderr.log"
            }));
            Assert.Throws<ArgumentException>(() => ExecRuntimeHost.Validate(background with
            {
                StdoutRelativePath = $".harness/plans/{Guid.NewGuid():D}/{job:D}/stdout.log",
                StderrRelativePath = $".harness/plans/{Guid.NewGuid():D}/{job:D}/stderr.log"
            }));
        }
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.Validate(new ExecRuntimeRequest(
            ExecRootDescriptor.Project(_agent, _project), "true", 5, Guid.NewGuid(), null, null, fence, Guid.NewGuid())));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.Validate(new ExecRuntimeRequest(
            null!, "true", 5, Guid.NewGuid(), null, null, fence, Guid.NewGuid())));
    }

    [Fact]
    public void InteractiveStartRequiresItsAgentRootAndOtherActionsRejectOne()
    {
        var run = Guid.NewGuid();
        var fence = new ExecFileFence(Guid.NewGuid(), 0);
        InteractiveRuntimeRequest Start(ExecRootDescriptor? root) => new(
            "start", _agent, run, "bash", null, null, null, null, null, 0, null, null, 1, fence, root);

        Assert.Equal("start", ExecRuntimeHost.ValidateInteractive(
            Start(ExecRootDescriptor.Worktree(_agent, _project, _conversation, CodingMode.Build)))!.Action);
        Assert.Equal("start", ExecRuntimeHost.ValidateInteractive(Start(ExecRootDescriptor.Agent(_agent)))!.Action);
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(Start(null)));
        Assert.Contains("session agent", Assert.Throws<ArgumentException>(() =>
            ExecRuntimeHost.ValidateInteractive(Start(ExecRootDescriptor.Agent(Guid.NewGuid())))).Message);
        Assert.Throws<ArgumentException>(() =>
            ExecRuntimeHost.ValidateInteractive(Start(ExecRootDescriptor.Project(_agent, _project))));
        Assert.Contains("only when starting", Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(
            new InteractiveRuntimeRequest("list", _agent, run, null, null, null, null, null, null, null, null, null, null,
                Root: ExecRootDescriptor.Agent(_agent)))).Message);
    }
}
