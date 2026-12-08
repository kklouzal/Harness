/// <summary>
/// Deployment configuration of owner Pods. Nothing here is a user input. Paths are as the server sees
/// them unless named Host: the Pod template mounts host paths, the server its own aliases.
/// </summary>
internal sealed record OwnerRuntimeSettings(
    string Namespace,
    string Node,
    string ExecutionImage,
    string NativeImage,
    string HostWorkspaceRoot,
    string HostNativeRoot,
    string HostControlRoot,
    string HostToolsRoot,
    string ServerWorkspaceRoot,
    string ServerNativeRoot,
    string ServerControlRoot,
    int MaximumActivePods,
    TimeSpan IdleTimeout,
    TimeSpan StartupDeadline,
    TimeSpan TerminationGrace,
    int MaximumSignInPods = OwnerRuntimeSettings.DefaultMaximumSignInPods)
{
    // A sign-in Pod is one native container: 1 GiB against an owner Pod's 5 (4 GiB execution + 1 GiB native). Five owner Pods and two sign-in
    // Pods are 27 GiB of limits (26 GiB before the owner's 2026-11-20 raise) on a node of about 30 GiB allocatable that also runs the server (MD1, MD31).
    internal const int DefaultMaximumSignInPods = 2;
    // A sign-in's own limit in the worker, which the Pod must not outlive by more than its start and stop.
    internal static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(15);
    internal const int MaximumSocketPathBytes = 107;
    internal const string ExecutionControlInPod = "/run/harness-exec";
    internal const string NativeControlInPod = "/run/harness-native";
    internal const string ComponentExecution = "exec";
    internal const string ComponentNative = "native";
    internal const string SocketFileName = "runtime.sock";
    internal const string TokenFileName = "token";
    internal const string BackingMarkerName = WorkspaceSettings.BackingMarkerName;
    internal const string DefaultServerControlRoot = "/run/hc";
    internal const string DefaultServerNativeRoot = "/var/lib/harness/native";

    internal static OwnerRuntimeSettings? FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("Execution");
        var ns = section["Namespace"];
        if (string.IsNullOrWhiteSpace(ns)) return null;
        var settings = new OwnerRuntimeSettings(
            ns,
            Required(section, "Node"),
            Required(section, "ExecutionImage"),
            Required(section, "NativeImage"),
            Required(section, "HostWorkspaceRoot"),
            Required(section, "HostNativeRoot"),
            Required(section, "HostControlRoot"),
            Required(section, "HostToolsRoot"),
            // The same managed root everything else uses: one setting, so the two cannot disagree.
            ConfigurationValue.Required(configuration["Workspaces:RootPath"], "Workspaces:RootPath"),
            Required(section, "ServerNativeRoot"),
            Required(section, "ServerControlRoot"),
            section.GetValue("MaximumActivePods", 4),
            TimeSpan.FromSeconds(section.GetValue("IdleTimeoutSeconds", 600)),
            TimeSpan.FromSeconds(section.GetValue("StartupDeadlineSeconds", 120)),
            TimeSpan.FromSeconds(section.GetValue("TerminationGraceSeconds", 60)),
            section.GetValue("MaximumSignInPods", DefaultMaximumSignInPods));
        settings.Validate();
        return settings;
    }

    /// <summary>
    /// Paths a Pod can see or the server shares with one, which server-only secrets must stay out of: the managed
    /// workspace root, the native-state root and the control root. Works with or without owner Pods configured.
    /// </summary>
    internal static string[] ExposedRoots(IConfiguration configuration) =>
    [
        Path.GetFullPath(configuration["Workspaces:RootPath"] ?? "/var/lib/harness/workspaces"),
        Path.GetFullPath(configuration["Execution:ServerControlRoot"] ?? DefaultServerControlRoot),
        Path.GetFullPath(configuration["Execution:ServerNativeRoot"] ?? DefaultServerNativeRoot)
    ];

    private static string Required(IConfigurationSection section, string key) =>
        ConfigurationValue.Required(section[key], $"Execution:{key}");

    internal void Validate()
    {
        if (MaximumActivePods < 1) throw new InvalidOperationException("Execution:MaximumActivePods must be at least 1.");
        if (MaximumSignInPods < 1) throw new InvalidOperationException("Execution:MaximumSignInPods must be at least 1.");
        // Validated at the longest possible value, before any Pod exists: no transport fallback.
        var longest = ControlSocketPath(Guid.Empty, Guid.Empty, ComponentNative);
        if (System.Text.Encoding.UTF8.GetByteCount(longest) > MaximumSocketPathBytes)
            throw new InvalidOperationException(
                $"Execution:ServerControlRoot makes a control socket path longer than {MaximumSocketPathBytes} bytes.");
    }

    internal string ServerOwnerRoot(Guid owner) => Path.Combine(ServerWorkspaceRoot, WorkspaceSettings.UsersDirectory, owner.ToString("D"));
    internal string HostOwnerRoot(Guid owner) => $"{HostWorkspaceRoot}/{WorkspaceSettings.UsersDirectory}/{owner:D}";
    internal string ServerNativeHome(Guid owner) => Path.Combine(ServerNativeRoot, owner.ToString("D"));
    internal string HostNativeHome(Guid owner) => $"{HostNativeRoot}/{owner:D}";
    internal string ServerControlLeaf(Guid owner, Guid generation, string component) =>
        Path.Combine(ServerControlRoot, owner.ToString("D"), generation.ToString("D"), component);
    internal string HostControlLeaf(Guid owner, Guid generation, string component) =>
        $"{HostControlRoot}/{owner:D}/{generation:D}/{component}";
    internal string ControlSocketPath(Guid owner, Guid generation, string component) =>
        Path.Combine(ServerControlLeaf(owner, generation, component), SocketFileName);
    internal string ControlTokenPath(Guid owner, Guid generation, string component) =>
        Path.Combine(ServerControlLeaf(owner, generation, component), TokenFileName);
    internal static string PodName(Guid owner, Guid generation) => $"harness-owner-{owner:N}-{generation.ToString("N")[..12]}";
    internal static string SignInPodName(Guid owner, Guid signIn) => $"harness-signin-{owner:N}-{signIn.ToString("N")[..12]}";
}
