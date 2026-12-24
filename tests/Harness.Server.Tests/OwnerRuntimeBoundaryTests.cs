using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

// What a consumer of owner runtimes may and may not do (spec 12, 13.2, 13.3, AC33, AC36, AC38-40, AC44, AC50,
// AC80, AC85). Real Pods are the staging suite's: every Kubernetes and component fact here is a test double,
// except the socket-path test, which makes real connections at the longest supported path.
public sealed class OwnerRuntimeBoundaryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("harness-owner-boundary-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }

    private sealed class PerOwner(params (Guid Owner, IExecRuntime Runtime)[] runtimes) : IOwnerRuntimes
    {
        internal List<(Guid, OwnerRuntimePurpose)> Acquired { get; } = [];
        internal void Replace(Guid owner, IExecRuntime runtime) => runtimes[Array.FindIndex(runtimes, item => item.Owner == owner)].Runtime = runtime;
        internal Func<Guid, OwnerRuntimeStatus>? StatusFor { get; init; }
        public IReadOnlyCollection<Guid> RunningOwners => runtimes.Select(item => item.Owner).ToArray();
        public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken)
        {
            Acquired.Add((owner, purpose));
            return Task.FromResult(new OwnerRuntimeLease(owner, Guid.NewGuid(), Runtime(owner), null!, () => { }));
        }
        private IExecRuntime Runtime(Guid owner) => runtimes.Single(item => item.Owner == owner).Runtime;
        public IExecRuntime? TryRunning(Guid owner) => runtimes.Where(item => item.Owner == owner).Select(item => item.Runtime).FirstOrDefault();
        public INativeWorkerClient? TryRunningNative(Guid owner) => null;
        public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) =>
            Task.FromResult(StatusFor?.Invoke(owner) ?? new OwnerRuntimeStatus(OwnerRuntimeStates.Ready, Guid.NewGuid(), null, null, false));
        public void MarkActivity(Guid owner) { }
        public Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken) => GetStatusAsync(owner, cancellationToken);
    }

    private sealed class Git : IExecRuntime
    {
        internal List<GitRunRequest> Requests { get; } = [];
        public Task<GitRunResult> RunGitAsync(GitRunRequest request, CancellationToken token)
        {
            Requests.Add(request);
            return Task.FromResult(new GitRunResult("succeeded", 0, [], [], false, false, 0, null));
        }
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // AC33: the root names its owner, the owner selects the runtime, and the owner never goes on the wire.
    [Fact]
    public async Task GitGoesToTheRootsOwnerAndARootWithoutOneIsRefused()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var (firstRuntime, secondRuntime) = (new Git(), new Git());
        var owners = new PerOwner((first, firstRuntime), (second, secondRuntime));
        var client = new GitRunnerClient(owners);
        var agent = Guid.NewGuid();

        var project = Guid.NewGuid();
        await client.RunAsync(ExecRootDescriptor.Project(first, agent, project), ["status"], cancellationToken: Token);
        Assert.Single(firstRuntime.Requests);
        Assert.Empty(secondRuntime.Requests);
        Assert.Equal((first, OwnerRuntimePurpose.Git), Assert.Single(owners.Acquired));

        await client.RunAsync(ExecRootDescriptor.Project(second, agent, project), ["status"], cancellationToken: Token);
        Assert.Single(secondRuntime.Requests);
        Assert.DoesNotContain(second.ToString("D"), JsonSerializer.Serialize(secondRuntime.Requests[0], new JsonSerializerOptions(JsonSerializerDefaults.Web)), StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() => client.RunAsync(ExecRootDescriptor.Project(Guid.Empty, agent, project), ["status"], cancellationToken: Token));
    }

    // AC36: a passive git read reports the stopped environment and starts nothing.
    [Fact]
    public async Task APassiveGitReadOnAStoppedEnvironmentStartsNothing()
    {
        var owners = new TestOwnerRuntimes();
        var client = new GitRunnerClient(owners);
        var root = ExecRootDescriptor.Project(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()).IfRunning();
        var stopped = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => client.RunAsync(root, ["status"], cancellationToken: Token));
        Assert.Equal(OwnerRuntimeUnavailableException.Stopped, stopped.Code);
        Assert.Equal(0, owners.AcquireAttempts);

        // The same read of an explicit action may start it, and here says plainly that it cannot.
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            client.RunAsync(root with { RunningOnly = false }, ["status"], cancellationToken: Token));
        Assert.Equal(OwnerRuntimeUnavailableException.NoRuntime, refused.Code);
        Assert.Equal(1, owners.AcquireAttempts);
    }

    // AC85 (HTTP half), AC36: a run that never needs the runtime never acquires it, and closing it starts nothing.
    [Fact]
    public async Task ARunHoldsNoLeaseUntilItNeedsTheRuntimeThenOneUntilClosed()
    {
        var runtime = new NoopExecRuntime();
        var owners = new TestOwnerRuntimes(runtime);
        var owner = Guid.NewGuid();
        var retained = new RetainedExecRuntime(owners, owner, OwnerRuntimePurpose.Run);
        await retained.CloseInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), Token);
        Assert.Empty(await retained.ListInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), Token));
        Assert.Null(retained.FileExecutionFence);
        Assert.Empty(owners.Acquired);

        // First use acquires; the gap between tool calls keeps it, and many calls share it.
        await Assert.ThrowsAsync<NotSupportedException>(() => retained.ExecuteAsync(
            ExecRootDescriptor.Agent(owner, Guid.NewGuid()), Guid.NewGuid(), "true", TimeSpan.FromSeconds(1), Guid.NewGuid(), Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => retained.ExecuteAsync(
            ExecRootDescriptor.Agent(owner, Guid.NewGuid()), Guid.NewGuid(), "true", TimeSpan.FromSeconds(1), Guid.NewGuid(), Token));
        Assert.Equal((owner, OwnerRuntimePurpose.Run), Assert.Single(owners.Acquired));
        Assert.Equal(1, owners.LiveLeases);
        Assert.NotNull(retained.FileExecutionFence);
        await retained.DisposeAsync();
        Assert.Equal(0, owners.LiveLeases);
    }

    // AC40: a failed start reaches the caller as the coordinator's own error, with nothing run anywhere.
    [Fact]
    public async Task AnUnavailableRuntimeIsAnExplicitErrorAndNotAFallback()
    {
        await using var retained = new RetainedExecRuntime(new UnsupportedOwnerRuntimes(), Guid.NewGuid(), OwnerRuntimePurpose.Run);
        var marker = Path.Combine(_root, "must-not-exist");
        var failure = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => retained.ExecuteAsync(
            ExecRootDescriptor.Agent(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), $"touch {marker}", TimeSpan.FromSeconds(1), Guid.NewGuid(), Token));
        Assert.Equal(OwnerRuntimeUnavailableException.NoRuntime, failure.Code);
        Assert.False(File.Exists(marker));
    }

    // AC44, spec 12.2: an owner's tree appears only on the provisioned store, through no link.
    [Fact]
    public void AnOwnersTreeIsCreatedOnlyOnTheProvisionedStore()
    {
        var owner = Guid.NewGuid();
        var workspaces = new WorkspaceSettings(_root);
        Assert.Equal(Path.Combine(_root, "users", owner.ToString("D")), workspaces.OwnerRoot(owner));
        Assert.Throws<ArgumentException>(() => workspaces.OwnerRoot(Guid.Empty));

        var unmounted = Assert.Throws<OwnerRuntimeUnavailableException>(() => workspaces.EnsureOwner(owner));
        Assert.Equal(OwnerRuntimeUnavailableException.StorageUnavailable, unmounted.Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));

        // The marker without users: provisioning did not finish. Nothing is created to make up for it.
        File.WriteAllText(Path.Combine(_root, WorkspaceSettings.BackingMarkerName), "");
        Assert.Throws<OwnerRuntimeUnavailableException>(() => workspaces.EnsureOwner(owner));
        Assert.False(Directory.Exists(Path.Combine(_root, "users")));

        // users replaced by a link leads somewhere else, and is refused.
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(_root, "users"), elsewhere);
        Assert.Throws<OwnerRuntimeUnavailableException>(() => workspaces.EnsureOwner(owner));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        File.Delete(Path.Combine(_root, "users"));

        Directory.CreateDirectory(Path.Combine(_root, "users"));
        Assert.Equal(workspaces.OwnerRoot(owner), workspaces.EnsureOwner(owner).RootPath);
        var agent = Guid.NewGuid();
        Assert.Equal(Path.Combine(workspaces.OwnerRoot(owner), agent.ToString("D")), workspaces.EnsureAgentWorkspace(owner, agent));
    }

    // AC33: two owners' same IDs are two places on the server and one shape inside each Pod.
    [Fact]
    public async Task TwoOwnersResolveToTheirOwnTreesAndTheSameInsideEachPod()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var resolver = TestWorkspaces.Create(_root).AgentRoots();
        var (agent, conversation) = (Guid.NewGuid(), Guid.NewGuid());
        var one = await resolver.ResolveAsync(first, agent, conversation, Token);
        var two = await resolver.ResolveAsync(second, agent, conversation, Token);
        Assert.NotEqual(one.ServerPath, two.ServerPath);
        Assert.StartsWith(Path.Combine(_root, "users", first.ToString("D")), one.ServerPath, StringComparison.Ordinal);
        Assert.Equal(one.ExecPath, two.ExecPath);
        Assert.Equal($"/workspaces/{agent:D}", one.ExecPath);
        // The lexical helpers look only at trailing segments, so the longer prefix changes nothing.
        Assert.Equal(one.ExecPath, ExecutionRootLayout.ExecVisiblePath(one.ServerPath));
        Assert.Equal("inbox", ExecutionRootLayout.ManagedAreaDirectory(one.ServerPath, "inbox"));
    }

    // Spec 12.1: secrets stay out of everything a Pod or the shared parents can reach.
    [Theory]
    [InlineData("/var/lib/harness/workspaces/users/key")]
    [InlineData("/var/lib/harness/native/key")]
    [InlineData("/run/hc/key")]
    public void ServerOnlySecretsAreRefusedInsideEveryExposedRoot(string path)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [UpstreamCredentialProtector.KeyPathSetting] = path,
            ["WebSearch:StatePath"] = Path.GetDirectoryName(path),
            ["ProjectStorage:CredentialPath"] = Path.GetDirectoryName(path)
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new UpstreamCredentialProtector(configuration));
        Assert.Throws<InvalidOperationException>(() => new WebSearchSettingsStore(configuration));
        Assert.Throws<InvalidOperationException>(() => new ProjectStorageCredentialStore(configuration));
    }

    // Not a check by itself: scripts/test-admission-policy runs it to get the server's real owner and sign-in templates,
    // with the images and paths the home site's owner-Pod admission policy pins, and submits them to a local API server.
    [Fact]
    public void WritesPodTemplatesForTheAdmissionCheck()
    {
        var directory = Environment.GetEnvironmentVariable("HARNESS_ADMISSION_TEMPLATES");
        Assert.SkipWhen(string.IsNullOrEmpty(directory), "Set HARNESS_ADMISSION_TEMPLATES (scripts/test-admission-policy).");
        string Pinned(string name) => Environment.GetEnvironmentVariable("HARNESS_ADMISSION_" + name)!;
        var settings = new OwnerRuntimeSettings("harness-execution", Pinned("NODE"), Pinned("EXEC_IMAGE"), Pinned("NATIVE_IMAGE"),
            Pinned("HOST_WORKSPACE_ROOT"), Pinned("HOST_NATIVE_ROOT"), "/run/hc", Pinned("HOST_TOOLS_ROOT"), "/var/lib/harness/workspaces", "/var/lib/harness/native", "/run/hc",
            6, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
        var (owner, generation, signIn) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Directory.CreateDirectory(directory!);
        File.WriteAllText(Path.Combine(directory!, "owner-pod.json"), JsonSerializer.Serialize(OwnerPodTemplate.Build(settings, owner, generation)));
        File.WriteAllText(Path.Combine(directory!, "signin-pod.json"), JsonSerializer.Serialize(OwnerPodTemplate.BuildSignIn(settings, owner, signIn)));
    }

    // Spec 14: the fixed template, with the admission policy that pins it.
    [Fact]
    public void ThePodTemplateIsWhatTheAdmissionPolicyPins()
    {
        var settings = new OwnerRuntimeSettings("harness-execution", "k8s-cp-03", "harness-exec-runtime:t", "harness-native-worker:t",
            "/srv/harness/workspaces", "/srv/harness/native", "/run/hc", "/srv/harness/tools", "/var/lib/harness/workspaces", "/var/lib/harness/native", "/run/hc",
            6, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
        var (owner, generation) = (Guid.NewGuid(), Guid.NewGuid());
        using var pod = JsonDocument.Parse(JsonSerializer.Serialize(OwnerPodTemplate.Build(settings, owner, generation)));
        var spec = pod.RootElement.GetProperty("spec");
        JsonElement Container(string name) => spec.GetProperty("containers").EnumerateArray().Single(item => item.GetProperty("name").GetString() == name);
        string[] Mounts(string name) => Container(name).GetProperty("volumeMounts").EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray();

        // AC50: the native worker sees no workspace, so no nested remote mount can reach it, and neither sees the other's control.
        Assert.DoesNotContain("workspaces", Mounts("native"));
        Assert.DoesNotContain("exec-control", Mounts("native"));
        Assert.DoesNotContain("native-home", Mounts("exec"));
        Assert.DoesNotContain("native-control", Mounts("exec"));
        Assert.Equal("HostToContainer", Container("exec").GetProperty("volumeMounts").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == "workspaces").GetProperty("mountPropagation").GetString());
        var volumes = spec.GetProperty("volumes").EnumerateArray().ToDictionary(item => item.GetProperty("name").GetString()!);
        Assert.Equal($"/srv/harness/workspaces/users/{owner:D}", volumes["workspaces"].GetProperty("hostPath").GetProperty("path").GetString());
        Assert.All(volumes.Values.Where(volume => volume.TryGetProperty("hostPath", out _)),
            volume => Assert.Equal("Directory", volume.GetProperty("hostPath").GetProperty("type").GetString()));
        Assert.Contains(Container("exec").GetProperty("env").EnumerateArray(), item => item.GetProperty("name").GetString() == "TMPDIR");

        var policy = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../deploy/kubernetes/base/execution.yaml"));
        Assert.Contains(OwnerPodTemplate.InitializerCommand, policy, StringComparison.Ordinal);
        Assert.Equal(OwnerPodTemplate.InitializerCommand,
            spec.GetProperty("initContainers")[0].GetProperty("command")[2].GetString());
        // Nothing the template sets may be missing from what the policy pins, or the policy refuses every real Pod.
        foreach (var (name, map) in new[] { ("exec", "execMounts"), ("native", "nativeMounts") })
        {
            var pinned = System.Text.RegularExpressions.Regex.Match(policy, $@"- name: {map}\s+expression: >-\s+\{{(?<body>[^}}]+)\}}").Groups["body"].Value;
            Assert.All(Container(name).GetProperty("volumeMounts").EnumerateArray(), mount =>
                Assert.Contains($"'{mount.GetProperty("name").GetString()}': '{mount.GetProperty("mountPath").GetString()}'", pinned, StringComparison.Ordinal));
            Assert.Equal(Container(name).GetProperty("volumeMounts").GetArrayLength(), System.Text.RegularExpressions.Regex.Matches(pinned, "':").Count);
            Assert.False(Container(name).TryGetProperty("command", out _));
            Assert.False(Container(name).TryGetProperty("args", out _));
            Assert.All(Container(name).GetProperty("env").EnumerateArray(), item => Assert.Contains($"'{item.GetProperty("name").GetString()}'", policy, StringComparison.Ordinal));
            Assert.True(Container(name).GetProperty("resources").GetProperty("limits").TryGetProperty("memory", out _));
        }
        Assert.Equal("/workspaces", spec.GetProperty("initContainers")[0].GetProperty("volumeMounts")[0].GetProperty("mountPath").GetString());

        // Each pinned value the policy names exactly. A real API server is the proof that the expressions work (staging records), not this.
        foreach (var name in new[] { "exec", "native" })
        {
            var container = Container(name);
            var limits = container.GetProperty("resources").GetProperty("limits");
            var pinnedLimits = $"variables.{name}Container[0].resources.limits['cpu'] == '{limits.GetProperty("cpu").GetString()}' && variables.{name}Container[0].resources.limits['memory'] == '{limits.GetProperty("memory").GetString()}'";
            Assert.Contains(pinnedLimits, policy, StringComparison.Ordinal);
        }
        foreach (var volume in volumes.Values.Where(volume => volume.TryGetProperty("emptyDir", out _)))
            Assert.Contains($"'{volume.GetProperty("name").GetString()}': '{volume.GetProperty("emptyDir").GetProperty("sizeLimit").GetString()}'", policy, StringComparison.Ordinal);
        Assert.Contains($"object.metadata.labels['{OwnerPodTemplate.ManagedByLabel}'] == '{OwnerPodTemplate.ManagedByValue}'", policy, StringComparison.Ordinal);
        Assert.Contains($"name: {KubernetesOwnerPodApi.NamespacePolicyName}\n  namespace: harness-execution", policy, StringComparison.Ordinal);
        // Without an ingress section Cilium leaves ingress open, whatever enableDefaultDeny says (measured in staging on 1.19).
        Assert.Matches(@"ingressDeny:\s+- fromEntities:\s+- all", policy);
        // CEL has no key for an empty subresource or a false host namespace field; comparing them denied every real Pod.
        Assert.DoesNotContain("request.subResource ==", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("hostNetwork ==", policy, StringComparison.Ordinal);
    }

    // AC44 at the one root process: the kubelet resolves a hostPath through links, so a compromised server could make users/<uuid> a link to
    // /etc. The previous initializer then chowned the host's /etc to group 1654 and made it writable. Run with chown and chmod recorded
    // instead of applied (this test is not root), against real directories standing in for /workspaces.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void TheInitializerChangesOnlyAnOwnerRootTheServerMadeOrSecured()
    {
        var stubs = Directory.CreateDirectory(Path.Combine(_root, "stubs")).FullName;
        var log = Path.Combine(_root, "log");
        foreach (var tool in new[] { "chown", "chmod" })
        {
            File.WriteAllText(Path.Combine(stubs, tool), $"#!/bin/sh\necho \"{tool} $*\" >> '{log}'\n");
            File.SetUnixFileMode(Path.Combine(stubs, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        (int Exit, string[] Calls) Run(string ownerRoot, string workspaceUid)
        {
            File.WriteAllText(log, "");
            var info = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardError = true, RedirectStandardOutput = true };
            info.ArgumentList.Add("-ceu");
            info.ArgumentList.Add(OwnerPodTemplate.InitializerCommand.Replace("/workspaces", ownerRoot, StringComparison.Ordinal).Replace("1654", workspaceUid, StringComparison.Ordinal));
            info.Environment["PATH"] = $"{stubs}:/usr/bin:/bin";
            using var process = System.Diagnostics.Process.Start(info)!;
            process.WaitForExit();
            return (process.ExitCode, File.ReadAllLines(log));
        }

        // Root's own directory: refused with nothing touched.
        var redirected = Run("/etc", "1654");
        Assert.NotEqual(0, redirected.Exit);
        Assert.Empty(redirected.Calls);

        // A directory the workspace user made is taken over; a projects entry that is not a plain directory never gets its mode set, and its own
        // ownership change does not follow it.
        var uid = Harness.StorageHelper.Native.EffectiveUserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var fresh = Directory.CreateDirectory(Path.Combine(_root, "fresh")).FullName;
        File.CreateSymbolicLink(Path.Combine(fresh, "projects"), "/etc");
        var linked = Run(fresh, uid);
        Assert.NotEqual(0, linked.Exit);
        Assert.Equal([$"chown 0:{uid} {fresh}", $"chmod 1770 {fresh}", $"chown -h --from={uid} 0 {fresh}/projects"], linked.Calls);
    }

    private sealed class PolicyApi(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath.Split('/')[^1]}");
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage PolicyReply(string? validStatus) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(validStatus is null ? "{}" : "{\"status\":{\"conditions\":[{\"type\":\"Valid\",\"status\":\"" + validStatus + "\"}]}}", System.Text.Encoding.UTF8, "application/json")
    };

    private (KubernetesOwnerPodApi Api, PolicyApi Handler) PolicyRig(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new PolicyApi(respond);
        var token = Path.Combine(_root, "api-token");
        File.WriteAllText(token, new string('t', 32));
        var settings = new OwnerRuntimeSettings("harness-execution", "node", "e", "n", "/h/w", "/h/n", "/h/c", "/h/t", _root, _root, _root,
            1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        return (new KubernetesOwnerPodApi(settings, new KubernetesApiClient(new Uri("https://api.invalid/"), token, token, "test", new HttpClient(handler) { BaseAddress = new Uri("https://api.invalid/") })), handler);
    }

    // Found in staging: Cilium marks a rule with an empty egress invalid, and nothing read its verdict (spec 14.5).
    [Fact]
    public async Task AnEmptyAllowlistHasNoPolicyObjectAndARefusedPolicyBlocksAdmission()
    {
        var owner = Guid.NewGuid();
        var name = $"harness-owner-{owner:N}";
        var (empty, emptyCalls) = PolicyRig(_ => PolicyReply("True"));
        await empty.ApplyNetworkAllowlistAsync(owner, [], CancellationToken.None);
        Assert.Equal([$"GET {KubernetesOwnerPodApi.NamespacePolicyName}", $"DELETE {name}"], emptyCalls.Calls);

        var (accepted, acceptedCalls) = PolicyRig(_ => PolicyReply("True"));
        await accepted.ApplyNetworkAllowlistAsync(owner, ["192.168.0.0/16"], CancellationToken.None);
        Assert.Equal([$"GET {KubernetesOwnerPodApi.NamespacePolicyName}", $"PATCH {name}", $"GET {name}"], acceptedCalls.Calls);

        var (refused, _) = PolicyRig(request => PolicyReply(request.RequestUri!.AbsolutePath.EndsWith(name, StringComparison.Ordinal) ? "False" : "True"));
        Assert.Equal(OwnerRuntimeUnavailableException.NetworkPolicy,
            (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => refused.ApplyNetworkAllowlistAsync(owner, ["192.168.0.0/16"], CancellationToken.None))).Code);

        // Without the namespace's rules a Pod has no boundary at all, whatever this owner's list says.
        var (missing, missingCalls) = PolicyRig(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => missing.ApplyNetworkAllowlistAsync(owner, [], CancellationToken.None));
        Assert.Single(missingCalls.Calls);
    }

    // Spec 13.1, OD9: the second shape. What is absent is the point: nothing here shares a network namespace with an agent command, or can.
    [Fact]
    public void TheSignInPodTemplateIsTheOtherShapeTheAdmissionPolicyPins()
    {
        var settings = new OwnerRuntimeSettings("harness-execution", "k8s-cp-03", "harness-exec-runtime:t", "harness-native-worker:t",
            "/srv/harness/workspaces", "/srv/harness/native", "/run/hc", "/srv/harness/tools", "/var/lib/harness/workspaces", "/var/lib/harness/native", "/run/hc",
            6, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
        var (owner, signIn) = (Guid.NewGuid(), Guid.NewGuid());
        using var pod = JsonDocument.Parse(JsonSerializer.Serialize(OwnerPodTemplate.BuildSignIn(settings, owner, signIn)));
        using var ownerPod = JsonDocument.Parse(JsonSerializer.Serialize(OwnerPodTemplate.Build(settings, owner, signIn)));
        var spec = pod.RootElement.GetProperty("spec");
        var labels = pod.RootElement.GetProperty("metadata").GetProperty("labels");
        Assert.Equal(OwnerPodTemplate.RoleSignIn, labels.GetProperty(OwnerPodTemplate.RoleLabel).GetString());
        Assert.Equal(OwnerPodTemplate.RoleOwner, ownerPod.RootElement.GetProperty("metadata").GetProperty("labels").GetProperty(OwnerPodTemplate.RoleLabel).GetString());
        Assert.Equal(OwnerPodTemplate.ManagedByValue, labels.GetProperty(OwnerPodTemplate.ManagedByLabel).GetString());
        Assert.Equal(owner.ToString("D"), labels.GetProperty(OwnerPodTemplate.OwnerLabel).GetString());
        Assert.Equal(signIn.ToString("D"), labels.GetProperty(OwnerPodTemplate.GenerationLabel).GetString());

        var container = Assert.Single(spec.GetProperty("containers").EnumerateArray());
        Assert.Equal("native", container.GetProperty("name").GetString());
        Assert.False(spec.TryGetProperty("initContainers", out _));
        var volumes = spec.GetProperty("volumes").EnumerateArray().ToDictionary(item => item.GetProperty("name").GetString()!);
        Assert.Equal(["native-control", "native-home", "native-shm", "native-tmp"], volumes.Keys.Order());
        Assert.Equal($"/srv/harness/native/{owner:D}", volumes["native-home"].GetProperty("hostPath").GetProperty("path").GetString());
        Assert.Equal($"/run/hc/{owner:D}/{signIn:D}/native", volumes["native-control"].GetProperty("hostPath").GetProperty("path").GetString());
        // The same container as an owner Pod's in every respect but the role that lets it sign in.
        var sibling = ownerPod.RootElement.GetProperty("spec").GetProperty("containers").EnumerateArray().Single(item => item.GetProperty("name").GetString() == "native");
        foreach (var field in new[] { "image", "securityContext", "resources", "startupProbe", "volumeMounts" })
            Assert.Equal(sibling.GetProperty(field).GetRawText(), container.GetProperty(field).GetRawText());
        var environment = container.GetProperty("env").EnumerateArray().ToDictionary(item => item.GetProperty("name").GetString()!);
        Assert.Equal(OwnerPodTemplate.RoleSignIn, environment[OwnerPodTemplate.RoleEnvironmentVariable].GetProperty("value").GetString());
        Assert.DoesNotContain(sibling.GetProperty("env").EnumerateArray(), item => item.GetProperty("name").GetString() == OwnerPodTemplate.RoleEnvironmentVariable);
        foreach (var field in new[] { "restartPolicy", "automountServiceAccountToken", "enableServiceLinks", "shareProcessNamespace", "hostNetwork", "hostPID", "hostIPC", "nodeSelector", "terminationGracePeriodSeconds" })
            Assert.Equal(ownerPod.RootElement.GetProperty("spec").GetProperty(field).GetRawText(), spec.GetProperty(field).GetRawText());

        var policy = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../deploy/kubernetes/base/execution.yaml"));
        // The two values are the only ones admitted, and each selects its own shape rather than widening the other.
        Assert.Contains($"'{OwnerPodTemplate.RoleLabel}'", policy, StringComparison.Ordinal);
        Assert.Contains($"variables.role == '{OwnerPodTemplate.RoleOwner}' || variables.signIn", policy, StringComparison.Ordinal);
        Assert.Contains($"name: signIn\n      expression: \"variables.role == '{OwnerPodTemplate.RoleSignIn}'\"", policy, StringComparison.Ordinal);
        Assert.Contains("? object.spec.containers.size() == 1 && variables.nativeContainer.size() == 1", policy, StringComparison.Ordinal);
        Assert.Contains("!variables.signIn || !has(object.spec.initContainers)", policy, StringComparison.Ordinal);
        Assert.Contains($"e.name == '{OwnerPodTemplate.RoleEnvironmentVariable}' && e.value == '{OwnerPodTemplate.RoleSignIn}'", policy, StringComparison.Ordinal);
        Assert.Contains($"!variables.signIn || variables.nativeContainer[0].env.exists(e, e.name == '{OwnerPodTemplate.RoleEnvironmentVariable}')", policy, StringComparison.Ordinal);
        // Each host path and scratch volume the sign-in shape's own branch admits, and none of the owner shape's.
        var hostPaths = System.Text.RegularExpressions.Regex.Match(policy, @"- name: expectedHostPaths\s+expression: >-\s+variables\.signIn\s+\? \{(?<signIn>[^}]+)\}").Groups["signIn"].Value;
        Assert.Contains("'native-home': variables.hostNativeRoot + '/' + variables.owner", hostPaths, StringComparison.Ordinal);
        Assert.Contains("'native-control': '/run/hc/' + variables.owner + '/' + variables.generation + '/native'", hostPaths, StringComparison.Ordinal);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(hostPaths, "':").Count);
        var scratch = System.Text.RegularExpressions.Regex.Match(policy, @"- name: memoryVolumes\s+expression: ""variables\.signIn \? \{(?<signIn>[^}]+)\}").Groups["signIn"].Value;
        foreach (var volume in volumes.Values.Where(volume => volume.TryGetProperty("emptyDir", out _)))
            Assert.Contains($"'{volume.GetProperty("name").GetString()}': '{volume.GetProperty("emptyDir").GetProperty("sizeLimit").GetString()}'", scratch, StringComparison.Ordinal);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(scratch, "':").Count);
        var mounts = System.Text.RegularExpressions.Regex.Match(policy, @"- name: nativeMounts\s+expression: >-\s+\{(?<body>[^}]+)\}").Groups["body"].Value;
        Assert.All(container.GetProperty("volumeMounts").EnumerateArray(), mount =>
            Assert.Contains($"'{mount.GetProperty("name").GetString()}': '{mount.GetProperty("mountPath").GetString()}'", mounts, StringComparison.Ordinal));
        Assert.Contains($"resources.limits['cpu'] == '{container.GetProperty("resources").GetProperty("limits").GetProperty("cpu").GetString()}'", policy, StringComparison.Ordinal);
        Assert.Contains($"resources.limits['memory'] == '{container.GetProperty("resources").GetProperty("limits").GetProperty("memory").GetString()}'", policy, StringComparison.Ordinal);
        // The namespace's default deny selects it as it does an owner Pod, and an account's allowlist object selects only the owner Pod.
        Assert.Contains($"{OwnerPodTemplate.ManagedByLabel}: {OwnerPodTemplate.ManagedByValue}", policy, StringComparison.Ordinal);
    }

    // AC42, spec 13.5: a host stopping on SIGTERM closes its listener first, so a refused socket with its process alive is not an end.
    [Fact]
    public async Task ARefusedSocketIsNotAnEndWhileTheComponentStillHoldsItsLifetimeLock()
    {
        var (owner, generation) = (Guid.NewGuid(), Guid.NewGuid());
        var control = Directory.CreateDirectory("/tmp/" + Guid.NewGuid().ToString("N")[..8]).FullName;
        try
        {
            var settings = new OwnerRuntimeSettings("ns", "node", "e", "n", "/h/w", "/h/n", "/h/c", "/h/t", _root, _root, control,
                1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            var leaf = Directory.CreateDirectory(settings.ServerControlLeaf(owner, generation, OwnerRuntimeSettings.ComponentNative)).FullName;
            using (var closed = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
                closed.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(settings.ControlSocketPath(owner, generation, OwnerRuntimeSettings.ComponentNative)));
            var connector = new OwnerRuntimeConnector(settings, _ => Task.FromResult(Guid.NewGuid()));
            Assert.True(await connector.BothComponentsGoneAsync(owner, generation, Token), "No lock was ever taken: a component that never started.");

            using (new FileStream(Path.Combine(leaf, ComponentLifetime.FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                Assert.False(await connector.BothComponentsGoneAsync(owner, generation, Token));
            Assert.True(await connector.BothComponentsGoneAsync(owner, generation, Token));
        }
        finally { Directory.Delete(control, recursive: true); }
    }

    // AC80: the longest component path is exactly the platform's bound, and real connections work at it.
    [Fact]
    public async Task BothComponentsAnswerAtTheLongestSupportedSocketPathAndLongerIsRefused()
    {
        var (owner, generation) = (Guid.NewGuid(), Guid.NewGuid());
        // <control>/<36>/<36>/native/runtime.sock leaves 13 bytes of the 107 for the root. Not the configured
        // temporary directory, which may already be longer than that.
        var control = "/tmp/" + Guid.NewGuid().ToString("N")[..8];
        var parent = Directory.CreateDirectory(control).FullName;
        OwnerRuntimeSettings Settings(string root) => new("ns", "node", "e", "n", "/h/w", "/h/n", "/h/c", "/h/t", _root, _root, root,
            1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        var settings = Settings(control);
        settings.Validate();
        var longest = settings.ControlSocketPath(owner, generation, OwnerRuntimeSettings.ComponentNative);
        Assert.Equal(OwnerRuntimeSettings.MaximumSocketPathBytes, System.Text.Encoding.UTF8.GetByteCount(longest));
        Assert.Throws<InvalidOperationException>(() => Settings(control + "x").Validate());

        const string podUid = "pod-uid";
        await using var execution = await ComponentAsync(settings, owner, generation, OwnerRuntimeSettings.ComponentExecution, podUid, ExecRuntimeClient.ControlProtocolVersion);
        await using var native = await ComponentAsync(settings, owner, generation, OwnerRuntimeSettings.ComponentNative, podUid, NativeWorkerClient.ProtocolVersion);
        var instance = Guid.NewGuid();
        var connector = new OwnerRuntimeConnector(settings, _ => Task.FromResult(instance));
        await using var connection = await connector.ConnectAsync(owner, generation, podUid, Token);
        Assert.False(await connector.BothComponentsGoneAsync(owner, generation, Token));

        // A recycled name is not continuity: another Pod's identity is refused.
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => connector.ConnectAsync(owner, generation, "another-pod", Token));
        Directory.Delete(parent, recursive: true);
    }

    private static async Task<WebApplication> ComponentAsync(OwnerRuntimeSettings settings, Guid owner, Guid generation, string component, string podUid, int protocol)
    {
        Directory.CreateDirectory(settings.ServerControlLeaf(owner, generation, component));
        await File.WriteAllTextAsync(settings.ControlTokenPath(owner, generation, component), new string('t', 44));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.ListenUnixSocket(settings.ControlSocketPath(owner, generation, component)));
        var app = builder.Build();
        // Execution proves its identity by a read; the native worker by a handshake, which also binds the instance it is told.
        app.MapGet("/v1/identity", () => Results.Ok(new { owner, generation, podUid, protocol, runtime = RuntimeIdentity.Current }));
        app.MapPost("/v1/handshake", async (HttpContext context) =>
        {
            var request = await JsonSerializer.DeserializeAsync<NativeHandshakeRequest>(context.Request.Body, NativeBridgeJson.Options, context.RequestAborted);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(
                new NativeWorkerIdentity(request!.InstanceId, owner, generation, podUid, protocol, RuntimeIdentity.Current, "codex", "claude", OwnerPodTemplate.RoleOwner), NativeBridgeJson.Options));
        });
        await app.StartAsync();
        return app;
    }

    // The coordinator sits under everything that takes a lease, and its recovery touches durable stores: this is
    // the composition production runs, whose validation would refuse a dependency cycle at start.
    [PostgreSqlFact]
    public async Task ThePodCoordinatorComposesWithTheWholeServer()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"compose-{Guid.NewGuid():N}", "Compose"));
        try
        {
            var settings = new OwnerRuntimeSettings("harness-execution", "node", "e", "n", "/h/w", "/h/n", "/h/c", "/h/t", _root, _root, "/run/hc",
                1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            await using var factory = new DatabaseApplicationFactory(cs, owner, _root, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddOwnerRuntimes(settings);
                services.RemoveAll<IHostedService>();
            });
            using var client = factory.CreateClient();
            Assert.IsType<OwnerRuntimeCoordinator>(factory.Services.GetRequiredService<IOwnerRuntimes>());
            Assert.IsType<OwnerGenerationRecovery>(Assert.Single(factory.Services.GetServices<IOwnerRuntimeRecovery>()));

            // AC79: the server resolves native kinds to its bridge adapters and has nothing that could launch a native CLI itself.
            var catalog = factory.Services.GetRequiredService<ProviderAdapterCatalog>();
            Assert.IsType<CodexWorkerProviderAdapter>(catalog.ResolvePlugin(ProviderTypes.Codex));
            Assert.IsType<ClaudeCodeWorkerProviderAdapter>(catalog.ResolvePlugin(ProviderTypes.ClaudeCode));
            foreach (var launcher in new[] { typeof(ICodexAppServerProcessFactory), typeof(ICodexAppServerRuntime), typeof(CodexAppServerConnectionHost), typeof(ICodexAccountService),
                typeof(ICodexVersionProbe), typeof(CodexProviderAdapter), typeof(IClaudeCodeRuntime), typeof(IClaudeCodeAccountService), typeof(ClaudeCodeProviderAdapter), typeof(NativeWorkerOperations) })
                Assert.Null(factory.Services.GetService(launcher));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ExecutionStatusIsPassiveOwnerOnlyAndDoesNotExposeRuntimeDiagnostics()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var name = $"execution-view-{Guid.NewGuid():N}";
        var account = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, name, "Execution view"));
        try
        {
            var owner = new CurrentUser(account.Id, name, AccountRoles.User);
            var status = new OwnerRuntimeStatus(OwnerRuntimeStates.Stopped, null, null, null, false);
            var owners = new PerOwner
            {
                StatusFor = id => id == account.Id ? status
                    : throw new InvalidOperationException("A different account's status was requested.")
            };
            await using var factory = new DatabaseApplicationFactory(cs, owner, _root, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(owners);
            });
            using var client = factory.CreateClient();
            using var diagnostics = await client.GetAsync("/api/runtime", Token);
            Assert.Equal(HttpStatusCode.Forbidden, diagnostics.StatusCode);

            async Task CheckAsync(string? expectedReason)
            {
                using var response = await client.GetAsync($"/api/account/execution?owner={Guid.NewGuid()}", Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
                var field = Assert.Single(document.RootElement.EnumerateObject());
                Assert.Equal("environment", field.Name);
                Assert.Equal(["operator_action_required", "reason", "state"],
                    field.Value.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal));
                Assert.Equal(status.State, field.Value.GetProperty("state").GetString());
                Assert.Equal(expectedReason, field.Value.GetProperty("reason").GetString());
                Assert.Equal(status.OperatorActionRequired, field.Value.GetProperty("operator_action_required").GetBoolean());
            }

            await CheckAsync(null);
            status = status with { ReasonCode = OwnerRuntimeUnavailableException.NoRuntime };
            await CheckAsync("execution_unsupported");
            status = new OwnerRuntimeStatus(OwnerRuntimeStates.Quarantined, Guid.NewGuid(), DateTimeOffset.UtcNow, "internal-reason", true);
            await CheckAsync(null);
            status = status with { ReasonCode = "unclaimed_pod" };
            await CheckAsync("unclaimed_pod");
            Assert.Empty(owners.Acquired);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, account.Id); }
    }

    // Spec 13.2: these answer from a stopped environment, and starting one would defeat idle stop.
    [PostgreSqlFact]
    public async Task PollingRoutesReportStoppedAndWakeNothing()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"passive-{Guid.NewGuid():N}", "Passive"));
        var owners = new TestOwnerRuntimes();
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner, _root, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(owners);
            });
            using var client = factory.CreateClient();
            using var runtime = await client.GetAsync("/api/runtime", Token);
            Assert.Equal(HttpStatusCode.OK, runtime.StatusCode);
            using (var body = JsonDocument.Parse(await runtime.Content.ReadAsStringAsync(Token)))
            {
                Assert.Equal("stopped", body.RootElement.GetProperty("execution_status").GetString());
                // The owner's environment state is reported with whether an operator must act.
                var environment = body.RootElement.GetProperty("environment");
                Assert.False(string.IsNullOrEmpty(environment.GetProperty("state").GetString()));
                Assert.Equal(JsonValueKind.False, environment.GetProperty("operator_action_required").ValueKind);
            }
            using var packs = await client.GetAsync("/api/language-packs/runtime", Token);
            Assert.Equal(HttpStatusCode.OK, packs.StatusCode);
            using (var body = JsonDocument.Parse(await packs.Content.ReadAsStringAsync(Token)))
                Assert.Equal("stopped", body.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, owners.AcquireAttempts);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // AC36: the status line of one owner carries no other owner's cgroup, and a stopped Pod is not asked.
    [Fact]
    public async Task ResourceBudgetsAreKeptPerOwnerAndAStoppedPodIsNotAsked()
    {
        var (first, second, stopped) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var owners = new PerOwner((first, new Budget("1 vCPU")), (second, new Budget("9 vCPU")));
        var service = new RuntimeContextStatusService(ownerRuntimes: owners);
        Assert.Contains("1 vCPU", await service.CreateAsync(first, 100, 1000, Token), StringComparison.Ordinal);
        var other = await service.CreateAsync(second, 100, 1000, Token);
        Assert.Contains("9 vCPU", other, StringComparison.Ordinal);
        Assert.DoesNotContain("1 vCPU", other, StringComparison.Ordinal);
        var none = await service.CreateAsync(stopped, 100, 1000, Token);
        Assert.DoesNotContain("vCPU /", none, StringComparison.Ordinal);
        // The owner's next Pod is asked at once: the last one's limits and start time are not its own.
        owners.Replace(first, new Budget("2 vCPU"));
        Assert.Contains("2 vCPU", await service.CreateAsync(first, 100, 1000, Token), StringComparison.Ordinal);
        Assert.Empty(owners.Acquired);
    }

    private sealed class Budget(string cpu) : IExecRuntime
    {
        public Task<ExecutionResourceBudget> GetResourceBudgetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ExecutionResourceBudget(cpu, "3.0 GiB", "100 pids"));
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // AC38: compression is fenced on the wire, so a stale generation refuses it and the drain sees it as live work.
    [Fact]
    public async Task CompressionTravelsUnderTheGenerationFence()
    {
        var token = Path.Combine(_root, "token");
        await File.WriteAllTextAsync(token, new string('t', 44), Token);
        string? body = null;
        using var http = new HttpClient(new StubHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/media/compress") body = await request.Content!.ReadAsStringAsync();
            if (request.RequestUri!.AbsolutePath == "/v1/file-executions/state")
                return Reply("""{"fence":{"runtimeInstanceId":"11111111-1111-4111-8111-111111111111","generation":0},"resetting":false,"occupied":0,"retained":0,"capacity":65536}""");
            if (request.RequestUri!.AbsolutePath == "/v1/file-executions/reset")
                return Reply("""{"fence":{"runtimeInstanceId":"11111111-1111-4111-8111-111111111111","generation":1},"settlementConfirmed":true}""");
            if (request.RequestUri!.AbsolutePath == "/health/live") return Reply("{}");
            return Reply("""{"succeeded":true,"error":null}""");
        }))
        { BaseAddress = new Uri("http://harness-exec-runtime/") };
        using var client = new ExecRuntimeClient(http, token);
        var attempt = new MediaCompressionAttempt(Guid.NewGuid(), "wav", "wav", "output.wav", 30);

        // Before this generation's recovery there is no fence to send, so nothing is sent.
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompressMediaAsync(attempt, Token));
        Assert.Null(body);

        await client.RecoverFileExecutionsAsync(Token);
        Assert.True((await client.CompressMediaAsync(attempt, Token)).Succeeded);
        using var wire = JsonDocument.Parse(body!);
        Assert.Equal(1, wire.RootElement.GetProperty("fileFence").GetProperty("generation").GetInt64());
        Assert.NotEqual(Guid.Empty, wire.RootElement.GetProperty("executionId").GetGuid());
        Assert.Equal(attempt.JobId, wire.RootElement.GetProperty("attempt").GetProperty("jobId").GetGuid());
    }

    private static HttpResponseMessage Reply(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
