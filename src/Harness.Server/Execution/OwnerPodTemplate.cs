/// <summary>
/// The fixed owner Pod (spec 12-14): an execution container and a native-provider worker, separate process
/// namespaces, disjoint mounts, no API token, and one narrow initializer. Beside it, the fixed Claude sign-in Pod:
/// that same native container alone, since a pending login's loopback listener must share a network namespace with
/// no agent command (spec 13.1). No field comes from a request; the admission policy checks the same two shapes,
/// so a change here needs one there.
/// </summary>
internal static class OwnerPodTemplate
{
    internal const string ManagedByLabel = "app.kubernetes.io/managed-by";
    internal const string ManagedByValue = "harness-server";
    internal const string OwnerLabel = "harness.kklouzal.com/owner";
    internal const string GenerationLabel = "harness.kklouzal.com/generation";
    internal const string RoleLabel = "harness.kklouzal.com/role";
    internal const string RoleOwner = "owner";
    internal const string RoleSignIn = "native-sign-in";
    internal const string RoleEnvironmentVariable = "HARNESS_RUNTIME_ROLE";
    // The execution container's memory limit; execution.yaml's admission policy pins the same value. Exceeding it ends the
    // whole container (memory.oom.group), which RunWorker.EnvironmentLossRecoveryNotice tells the resumed turn.
    internal const string ExecutionMemoryRequest = "2Gi";
    internal const string ExecutionMemoryLimit = "5Gi";
    private const long WorkspaceUid = 1654;
    // The only root process in the Pod, so it trusts nothing the server could have left at the host path (spec 12.2). The kubelet resolves
    // a hostPath, links included, so /workspaces is whatever directory the name reached; its inode is fixed once mounted. It is accepted
    // only as a directory the server made (uid 1654, whose rights the server has anyway) or one already secured, and nothing else is
    // ever chowned. projects is first taken from uid 1654 without following anything; once root's, in a root-owned sticky directory,
    // the server can no longer swap it, so the check that follows holds for the chmod.
    internal const string InitializerCommand =
        "case $(stat -c %F:%u:%g:%a /workspaces) in directory:0:1654:1770) ;; "
        + "directory:1654:*) chown 0:1654 /workspaces && chmod 1770 /workspaces ;; "
        + "*) echo \"The owner root is neither new nor secured; refusing it.\" >&2; exit 1 ;; esac "
        + "&& mkdir -p /workspaces/projects && chown -h --from=1654 0 /workspaces/projects "
        + "&& test \"$(stat -c %F:%u /workspaces/projects)\" = directory:0 "
        + "&& chown -h 0:1654 /workspaces/projects && chmod 1770 /workspaces/projects";

    private static readonly object Hardened = new
    {
        runAsUser = WorkspaceUid,
        runAsGroup = WorkspaceUid,
        runAsNonRoot = true,
        allowPrivilegeEscalation = false,
        readOnlyRootFilesystem = true,
        capabilities = new { drop = new[] { "ALL" } },
        seccompProfile = new { type = "RuntimeDefault" }
    };

    private static object[] IdentityEnvironment(Guid owner, Guid generation) =>
    [
        new { name = "HARNESS_RUNTIME_OWNER", value = owner.ToString("D") },
        new { name = "HARNESS_RUNTIME_GENERATION", value = generation.ToString("D") },
        new { name = "HARNESS_RUNTIME_POD_UID", valueFrom = new { fieldRef = new { fieldPath = "metadata.uid" } } }
    ];

    private static object NativeContainer(OwnerRuntimeSettings settings, object[] environment) => new
    {
        name = "native",
        image = settings.NativeImage,
        env = environment,
        securityContext = Hardened,
        // Idle measurements only so far (worker about 95 MiB, app-server about 95, each Claude session about 150): see the
        // multi-user ledger's MD22. Real inference with real contexts is staging's to measure before this is final.
        resources = new
        {
            requests = new { cpu = "50m", memory = "128Mi" },
            limits = new { cpu = "1", memory = "1Gi" }
        },
        startupProbe = new { exec = new { command = HealthCommand(OwnerRuntimeSettings.NativeControlInPod) }, periodSeconds = 1, failureThreshold = 110 },
        volumeMounts = new object[]
        {
            new { name = "native-home", mountPath = "/var/lib/harness/native" },
            new { name = "native-control", mountPath = OwnerRuntimeSettings.NativeControlInPod },
            new { name = "native-tmp", mountPath = "/tmp" },
            new { name = "native-shm", mountPath = "/dev/shm" }
        }
    };

    private static object[] NativeVolumes(OwnerRuntimeSettings settings, Guid owner, Guid generation) =>
    [
        HostDirectory("native-home", settings.HostNativeHome(owner)),
        HostDirectory("native-control", settings.HostControlLeaf(owner, generation, OwnerRuntimeSettings.ComponentNative)),
        Memory("native-tmp", "256Mi"),
        Memory("native-shm", "64Mi")
    ];

    private static object Metadata(OwnerRuntimeSettings settings, string name, Guid owner, Guid generation, string role) => new
    {
        name,
        @namespace = settings.Namespace,
        labels = new Dictionary<string, string>
        {
            [ManagedByLabel] = ManagedByValue,
            [OwnerLabel] = owner.ToString("D"),
            [GenerationLabel] = generation.ToString("D"),
            [RoleLabel] = role
        }
    };

    // Commands run in the instance's time zone (InstanceTimeZone). The execution image carries its default zone
    // (ExecTool.DefaultTimeZone, the Dockerfile's HARNESS_EXEC_TIME_ZONE); the Pod names the zone only when the instance's
    // differs, so a Pod of an instance in the default zone is exactly the Pod it always was. A zone without a name
    // cannot be given, and commands then keep the image's.
    internal static object[] ExecutionEnvironment(object[] identityEnvironment, string? instanceTimeZoneId) =>
    [
        .. identityEnvironment,
        new { name = "TMPDIR", value = $"{OwnerRuntimeSettings.ExecutionControlInPod}/tmp" },
        // Only a zone name the admission policy admits (InstanceTimeZone.IsZoneName: no path, no "." or ".." segment).
        .. instanceTimeZoneId is null or ExecTool.DefaultTimeZone || !InstanceTimeZone.IsZoneName(instanceTimeZoneId) ? (object[])[]
            : [new { name = ExecTool.TimeZoneEnvironmentVariable, value = instanceTimeZoneId }]
    ];

    internal static object Build(OwnerRuntimeSettings settings, Guid owner, Guid generation) =>
        Build(settings, owner, generation, InstanceTimeZone.Current.Id);

    internal static object Build(OwnerRuntimeSettings settings, Guid owner, Guid generation, string? instanceTimeZoneId)
    {
        var identityEnv = IdentityEnvironment(owner, generation);
        return new Dictionary<string, object?>
        {
            ["apiVersion"] = "v1",
            ["kind"] = "Pod",
            ["metadata"] = Metadata(settings, OwnerRuntimeSettings.PodName(owner, generation), owner, generation, RoleOwner),
            ["spec"] = new
            {
                restartPolicy = "Never",
                automountServiceAccountToken = false,
                enableServiceLinks = false,
                shareProcessNamespace = false,
                hostNetwork = false,
                hostPID = false,
                hostIPC = false,
                nodeSelector = new Dictionary<string, string> { ["kubernetes.io/hostname"] = settings.Node },
                terminationGracePeriodSeconds = (long)settings.TerminationGrace.TotalSeconds,
                initContainers = new object[]
                {
                    new
                    {
                        name = "prepare-owner-root",
                        image = settings.ExecutionImage,
                        // The owner's tree and its projects are root-owned, sticky: the workspace user creates its own entries inside
                        // but cannot rename them, which the storage helper relies on before mounting under them.
                        command = new[] { "/bin/sh", "-ceu", InitializerCommand },
                        securityContext = new
                        {
                            runAsUser = 0L,
                            runAsNonRoot = false,
                            allowPrivilegeEscalation = false,
                            readOnlyRootFilesystem = true,
                            capabilities = new { drop = new[] { "ALL" }, add = new[] { "CHOWN", "FOWNER" } },
                            seccompProfile = new { type = "RuntimeDefault" }
                        },
                        volumeMounts = new object[] { new { name = "workspaces", mountPath = "/workspaces" } }
                    }
                },
                containers = new object[]
                {
                    new
                    {
                        name = "exec",
                        image = settings.ExecutionImage,
                        // Inside this generation's control leaf, where the server created it.
                        env = ExecutionEnvironment(identityEnv, instanceTimeZoneId),
                        securityContext = Hardened,
                        resources = new
                        {
                            // The request reserves room for four owner Pods on the execution node beside its other workloads,
                            // and is what a node with swap shares swap by (Kubernetes LimitedSwap).
                            requests = new { cpu = "50m", memory = ExecutionMemoryRequest },
                            limits = new { cpu = "2", memory = ExecutionMemoryLimit }
                        },
                        startupProbe = new { exec = new { command = HealthCommand(OwnerRuntimeSettings.ExecutionControlInPod) }, periodSeconds = 1, failureThreshold = 110 },
                        volumeMounts = new object[]
                        {
                            new { name = "workspaces", mountPath = "/workspaces", mountPropagation = "HostToContainer" },
                            new { name = "tools", mountPath = "/opt/harness-tools", readOnly = true },
                            new { name = "exec-control", mountPath = OwnerRuntimeSettings.ExecutionControlInPod },
                            new { name = "exec-tmp", mountPath = "/tmp" },
                            new { name = "exec-shm", mountPath = "/dev/shm" }
                        }
                    },
                    NativeContainer(settings, identityEnv)
                },
                volumes = (object[])
                [
                    HostDirectory("workspaces", settings.HostOwnerRoot(owner)),
                    HostDirectory("tools", settings.HostToolsRoot),
                    HostDirectory("exec-control", settings.HostControlLeaf(owner, generation, OwnerRuntimeSettings.ComponentExecution)),
                    Memory("exec-tmp", "1Gi"),
                    Memory("exec-shm", "1Gi"),
                    .. NativeVolumes(settings, owner, generation)
                ]
            }
        };
    }

    /// <summary>The native container, its home and its own control leaf, and nothing else: no workspace, no execution component, no initializer.</summary>
    internal static object BuildSignIn(OwnerRuntimeSettings settings, Guid owner, Guid signIn) => new Dictionary<string, object?>
    {
        ["apiVersion"] = "v1",
        ["kind"] = "Pod",
        ["metadata"] = Metadata(settings, OwnerRuntimeSettings.SignInPodName(owner, signIn), owner, signIn, RoleSignIn),
        ["spec"] = new
        {
            restartPolicy = "Never",
            automountServiceAccountToken = false,
            enableServiceLinks = false,
            shareProcessNamespace = false,
            hostNetwork = false,
            hostPID = false,
            hostIPC = false,
            nodeSelector = new Dictionary<string, string> { ["kubernetes.io/hostname"] = settings.Node },
            terminationGracePeriodSeconds = (long)settings.TerminationGrace.TotalSeconds,
            containers = new object[]
            {
                NativeContainer(settings, [.. IdentityEnvironment(owner, signIn), new { name = RoleEnvironmentVariable, value = RoleSignIn }])
            },
            volumes = NativeVolumes(settings, owner, signIn)
        }
    };

    // Tokenless and content-free. Anything bearing a secret stays off argv, where sandboxed commands could read /proc.
    private static string[] HealthCommand(string controlDirectory) =>
        ["/usr/bin/curl", "--fail", "--silent", "--max-time", "2", "--unix-socket", $"{controlDirectory}/{OwnerRuntimeSettings.SocketFileName}", "http://runtime/healthz"];

    private static object HostDirectory(string name, string path) => new { name, hostPath = new { path, type = "Directory" } };

    private static object Memory(string name, string size) => new { name, emptyDir = new { medium = "Memory", sizeLimit = size } };
}
