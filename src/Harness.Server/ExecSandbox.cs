using System.Diagnostics;
using System.Runtime.InteropServices;
using Harness.Storage;

internal static class ExecSandbox
{
    internal const string InvocationArgument = "--harness-exec-sandbox";
    internal const string TrustedLauncherPath = "/app/harness-exec-launcher";
    internal const string GitExecutable = "/usr/bin/git";
    internal const string IdentityArgument = "--identity";

    private const string SetsidPath = "/usr/bin/setsid";
    private const string EnvPath = "/usr/bin/env";
    internal const string DiagnosticsVariable = "DOTNET_EnableDiagnostics";
    private const int OPath = LinuxOpenFlags.PathOnly;
    private const int OCloexec = LinuxOpenFlags.CloseOnExec;
    private const int PrSetNoNewPrivileges = 38;
    private const int PrSetDumpable = 4;
    private const int PrGetDumpable = 3;
    private const int LandlockRulePathBeneath = 1;
    private const uint LandlockCreateRulesetVersion = 1;

    // landlock_create_ruleset, landlock_add_rule, and landlock_restrict_self use
    // the generic syscall numbers on every Linux architecture supported by this
    // x64-only server image.
    private const long LandlockCreateRuleset = 444;
    private const long LandlockAddRule = 445;
    private const long LandlockRestrictSelf = 446;

    private const ulong Execute = 1UL << 0;
    private const ulong WriteFile = 1UL << 1;
    private const ulong ReadFile = 1UL << 2;
    private const ulong ReadDirectory = 1UL << 3;
    private const ulong RemoveDirectory = 1UL << 4;
    private const ulong RemoveFile = 1UL << 5;
    private const ulong MakeCharacterDevice = 1UL << 6;
    private const ulong MakeDirectory = 1UL << 7;
    private const ulong MakeRegularFile = 1UL << 8;
    private const ulong MakeSocket = 1UL << 9;
    private const ulong MakeFifo = 1UL << 10;
    private const ulong MakeBlockDevice = 1UL << 11;
    private const ulong MakeSymbolicLink = 1UL << 12;
    private const ulong Refer = 1UL << 13;
    private const ulong Truncate = 1UL << 14;
    private const ulong IoctlDevice = 1UL << 15;
    private const ulong ScopeSignal = 1UL << 1;
    private const ulong BindTcp = 1UL << 0;
    private const ulong ConnectTcp = 1UL << 1;

    private const ulong ReadOnly = ReadFile | ReadDirectory;
    private const ulong ReadExecute = ReadOnly | Execute;

    internal static void ProtectRuntimeOwner()
    {
        // Landlock intentionally permits /proc for workspace tool diagnostics.
        // Its same-UID child must not reopen PID1's control/proof descriptors or
        // debug the trusted owner. Native exec restores normal child dumpability.
        // The declared isolated image is Linux x64, matching this prctl ABI.
        if (!OperatingSystem.IsLinux())
            throw new InvalidOperationException("Execution runtime owner protection requires Linux.");
        if (Prctl(PrSetDumpable, 0, 0, 0, 0) != 0)
            ThrowLastError("Could not protect execution runtime process ownership");
        if (Prctl(PrGetDumpable, 0, 0, 0, 0) != 0)
            throw new InvalidOperationException("Execution runtime owner protection could not be confirmed.");
    }

    /// <summary>
    /// Command start for a root. A null <paramref name="policy"/> is an agent root (the workspace
    /// is the one writable root); otherwise the policy's rules replace that implicit rule.
    /// </summary>
    internal static ProcessStartInfo BuildStartInfo(
        string workingDirectory,
        string command,
        bool useTrustedLauncher = false,
        string? settlementProofPath = null,
        ExecSandboxPolicy? policy = null)
    {
        if (useTrustedLauncher)
        {
            var runtimeStartInfo = TrustedStartInfo(workingDirectory, settlementProofPath, policy,
                "Isolated runtime execution requires the trusted static launcher.");
            runtimeStartInfo.ArgumentList.Add(workingDirectory);
            runtimeStartInfo.ArgumentList.Add(command);
            return runtimeStartInfo;
        }

        var startInfo = ManagedStartInfo(workingDirectory, policy);
        startInfo.ArgumentList.Add("/bin/bash");
        startInfo.ArgumentList.Add("--noprofile");
        startInfo.ArgumentList.Add("--norc");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("umask 002\n" + command);
        return startInfo;
    }

    /// <summary>
    /// Runs an absolute program with exact argv (no shell) under a root's confinement. Each
    /// argument is its own argv string, so a long list (a project check's files) is bounded only
    /// by the total argv size, not by the 128 KiB of a single shell command string.
    /// </summary>
    internal static ProcessStartInfo BuildProgramStartInfo(
        string workingDirectory,
        IReadOnlyList<string> argv,
        bool useTrustedLauncher,
        ExecSandboxPolicy? policy = null)
    {
        if (argv.Count == 0 || !Path.IsPathFullyQualified(argv[0]))
            throw new ArgumentException("An absolute program path is required.", nameof(argv));
        ProcessStartInfo startInfo;
        if (useTrustedLauncher)
        {
            startInfo = TrustedStartInfo(workingDirectory, null, policy,
                "Isolated program execution requires the trusted static launcher.");
            startInfo.ArgumentList.Add("--exec");
            startInfo.ArgumentList.Add(workingDirectory);
        }
        else startInfo = ManagedStartInfo(workingDirectory, policy);
        foreach (var argument in argv) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>
    /// Runs <see cref="GitExecutable"/> with exact argv (no shell) under a root policy. Git roots
    /// are always policy roots (worktree or project setup), never agent workspaces.
    /// </summary>
    internal static ProcessStartInfo BuildGitStartInfo(
        string workingDirectory,
        IReadOnlyList<string> gitArguments,
        ExecSandboxPolicy policy,
        bool useTrustedLauncher,
        string? settlementProofPath = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (gitArguments.Count == 0)
            throw new ArgumentException("Git arguments are required.", nameof(gitArguments));
        ProcessStartInfo startInfo;
        if (useTrustedLauncher)
        {
            startInfo = TrustedStartInfo(workingDirectory, settlementProofPath, policy,
                "Isolated git execution requires the trusted static launcher.");
            startInfo.ArgumentList.Add("--git");
            startInfo.ArgumentList.Add(workingDirectory);
        }
        else
        {
            startInfo = ManagedStartInfo(workingDirectory, policy);
            startInfo.ArgumentList.Add(GitExecutable);
        }
        foreach (var argument in gitArguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static ProcessStartInfo TrustedStartInfo(string workingDirectory, string? settlementProofPath,
        ExecSandboxPolicy? policy, string unavailable)
    {
        var launcher = Environment.GetEnvironmentVariable("HARNESS_EXEC_LAUNCHER");
        if (!string.Equals(launcher, TrustedLauncherPath, StringComparison.Ordinal)
            || !File.Exists(TrustedLauncherPath))
            throw new InvalidOperationException(unavailable);
        var startInfo = BaseStartInfo(workingDirectory, TrustedLauncherPath);
        // A fresh per-launch token: the launcher ignores it, and it makes this command line
        // unique, which is what StartedProcessSignals proves before signaling a pinned handle.
        startInfo.ArgumentList.Add(IdentityArgument);
        startInfo.ArgumentList.Add(Guid.NewGuid().ToString("N"));
        if (settlementProofPath is not null)
        {
            startInfo.ArgumentList.Add("--settlement-proof");
            startInfo.ArgumentList.Add(settlementProofPath);
        }
        policy?.AppendArguments(startInfo.ArgumentList);
        return startInfo;
    }

    // Managed fallback: env DOTNET_EnableDiagnostics=0 dotnet Harness.Server.dll --harness-exec-sandbox [--policy ...]
    // WORKSPACE setsid TARGET ARG...
    // The sandbox runtime replaces itself with its target (execv), so its shutdown never runs, and the debugger pipes and
    // diagnostic socket it would create in TMPDIR at startup stay behind for every launch (the server's upstream git, the
    // fallback's exec and git). Nothing attaches to it, so it starts without them. env sets that for the sandbox runtime
    // alone, whatever environment the caller gives the start afterwards (git and exec replace it whole); Run removes it
    // again before the exec, so the target never sees it.
    private static ProcessStartInfo ManagedStartInfo(string workingDirectory, ExecSandboxPolicy? policy)
    {
        var assemblyPath = typeof(ExecSandbox).Assembly.Location;
        if (string.IsNullOrWhiteSpace(assemblyPath) || !Path.IsPathFullyQualified(assemblyPath))
            throw new InvalidOperationException("Harness server assembly path is unavailable for sandboxed execution.");

        var startInfo = BaseStartInfo(workingDirectory, EnvPath);
        startInfo.ArgumentList.Add(DiagnosticsVariable + "=0");
        startInfo.ArgumentList.Add(ResolveDotnetHost());
        startInfo.ArgumentList.Add(assemblyPath);
        startInfo.ArgumentList.Add(InvocationArgument);
        policy?.AppendArguments(startInfo.ArgumentList);
        startInfo.ArgumentList.Add(workingDirectory);
        startInfo.ArgumentList.Add(SetsidPath);
        return startInfo;
    }

    internal static ProcessStartInfo BuildInteractiveStartInfo(
        string workingDirectory,
        string command,
        int rows,
        int columns,
        ExecSandboxPolicy? policy = null)
    {
        var startInfo = TrustedStartInfo(workingDirectory, null, policy,
            "Interactive execution requires the trusted static launcher.");
        startInfo.ArgumentList.Add("--interactive");
        startInfo.ArgumentList.Add(workingDirectory);
        startInfo.ArgumentList.Add(rows.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(columns.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(command);
        return startInfo;
    }

    internal static ProcessStartInfo BuildPlaywrightOwnerStartInfo(
        string workingDirectory, string runtimeSession, string proofPath, bool maintenance = false)
    {
        var launcher = Environment.GetEnvironmentVariable("HARNESS_EXEC_LAUNCHER");
        if (!string.Equals(launcher, TrustedLauncherPath, StringComparison.Ordinal)
            || !File.Exists(TrustedLauncherPath))
            throw new InvalidOperationException("Native browser ownership requires the trusted static launcher.");
        var startInfo = BaseStartInfo(workingDirectory, TrustedLauncherPath);
        startInfo.ArgumentList.Add(maintenance ? PlaywrightOwnerProtocol.MaintenanceMode : PlaywrightOwnerProtocol.ManagedMode);
        startInfo.ArgumentList.Add(proofPath);
        startInfo.ArgumentList.Add(workingDirectory);
        startInfo.ArgumentList.Add($"-s={runtimeSession}");
        return startInfo;
    }

    internal static int Run(string[] arguments)
    {
        if (arguments.Length < 3 || arguments[0] != InvocationArgument)
            return Fail("Invalid Harness exec sandbox invocation.");
        if (!OperatingSystem.IsLinux())
            return Fail("Harness exec requires Linux Landlock filesystem confinement.");

        var index = 1;
        var denyNetwork = arguments[index] == ExecSandboxPolicy.NoNetworkArgument;
        if (denyNetwork) index++;
        IReadOnlyList<ExecSandboxRule>? rules = null;
        if (arguments[index] == ExecSandboxPolicy.Argument
            && !ExecSandboxPolicy.TryParseArguments(arguments, index, out rules, out index))
            return Fail("Harness exec sandbox policy is invalid.");
        if (arguments.Length < index + 2)
            return Fail("Invalid Harness exec sandbox invocation.");

        var workspace = arguments[index];
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace))
            return Fail("Harness exec sandbox workspace is unavailable.");
        if (rules is not null && ExecSandboxPolicy.ValidateScope(workspace, rules) is null)
            return Fail("Harness exec sandbox policy is outside its project scope.");

        var executable = arguments[index + 1];
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            return Fail("Harness exec sandbox target is unavailable.");

        try
        {
            ApplyLandlock(workspace, rules, denyNetwork);
            // ManagedStartInfo's setting for this runtime only. execv passes the C environment, which
            // Environment.SetEnvironmentVariable does not change on Unix.
            if (Unsetenv(DiagnosticsVariable) != 0)
                ThrowLastError("Could not remove the sandbox's diagnostics setting");
            return Exec(executable, arguments[(index + 1)..]);
        }
        catch (Exception exception)
        {
            return Fail($"Harness exec sandbox could not be applied: {exception.Message}");
        }
    }

    private static ProcessStartInfo BaseStartInfo(string workingDirectory, string executable) => new()
    {
        FileName = executable,
        WorkingDirectory = workingDirectory,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };

    // Mirrors the launcher's policy semantics for the managed fallback (tests and
    // runtime-less development): the same rule classes, scope check and link
    // refusal; only its fixed system list is the smaller managed set.
    private static void ApplyLandlock(string workspace, IReadOnlyList<ExecSandboxRule>? rules, bool denyNetwork)
    {
        var abi = checked((int)SyscallCreateRuleset(IntPtr.Zero, 0, LandlockCreateRulesetVersion));
        if (abi < 1)
            ThrowLastError("Landlock is unavailable");

        var handled = Execute | WriteFile | ReadFile | ReadDirectory | RemoveDirectory | RemoveFile
                      | MakeCharacterDevice | MakeDirectory | MakeRegularFile | MakeSocket | MakeFifo
                      | MakeBlockDevice | MakeSymbolicLink;
        if (abi >= 2) handled |= Refer;
        if (abi >= 3) handled |= Truncate;
        if (abi >= 5) handled |= IoctlDevice;

        var rulesetAttribute = new RulesetAttribute
        {
            HandledAccessFileSystem = handled,
            // As the launcher: no network rule is added, so handled TCP rights are denied (ABI 4+).
            HandledAccessNetwork = denyNetwork && abi >= 4 ? BindTcp | ConnectTcp : 0,
            Scoped = abi >= 6 ? ScopeSignal : 0
        };
        var ruleset = checked((int)SyscallCreateRuleset(
            ref rulesetAttribute,
            abi >= 6
                ? (nuint)Marshal.SizeOf<RulesetAttribute>()
                : abi >= 4 ? 2 * (nuint)sizeof(ulong) : (nuint)sizeof(ulong),
            0));
        if (ruleset < 0)
            ThrowLastError("Landlock ruleset creation failed");

        try
        {
            var temporaryAccess = handled
                                  & ~(Execute | MakeCharacterDevice | MakeBlockDevice | IoctlDevice);
            if (rules is null)
                AddPathRule(ruleset, workspace, handled);
            else
                foreach (var rule in rules)
                {
                    if (!string.Equals(RealPath(rule.Path), rule.Path, StringComparison.Ordinal))
                        throw new InvalidOperationException($"Sandbox policy path '{rule.Path}' is not canonical or traverses a link.");
                    using var directory = WorkspaceFileSystem.OpenDirectoryWithoutLinks(rule.Path);
                    AddRule(ruleset, directory.DangerousGetHandle().ToInt32(), rule.Path, rule.Access switch
                    {
                        ExecSandboxAccess.ReadWrite => handled,
                        ExecSandboxAccess.ReadOnly => ReadOnly & handled,
                        ExecSandboxAccess.ReadExecute => ReadExecute & handled,
                        _ => temporaryAccess
                    });
                }
            AddPathRule(ruleset, "/usr", ReadExecute & handled);
            AddPathRule(ruleset, "/etc", ReadOnly & handled);

            var assemblyDirectory = Path.GetDirectoryName(typeof(ExecSandbox).Assembly.Location);
            if (!string.IsNullOrWhiteSpace(assemblyDirectory))
                AddPathRule(ruleset, assemblyDirectory, ReadExecute & handled);

            foreach (var device in new[] { "/dev/null", "/dev/zero", "/dev/random", "/dev/urandom" })
            {
                if (File.Exists(device))
                    AddPathRule(ruleset, device, (ReadFile | WriteFile | IoctlDevice) & handled);
            }

            foreach (var path in new[] { "/tmp", "/dev/shm" })
            {
                if (Directory.Exists(path))
                    AddPathRule(ruleset, path, temporaryAccess);
            }

            if (Prctl(PrSetNoNewPrivileges, 1, 0, 0, 0) != 0)
                ThrowLastError("PR_SET_NO_NEW_PRIVS failed");
            if (SyscallRestrictSelf(ruleset, 0) != 0)
                ThrowLastError("Landlock restriction failed");
        }
        finally
        {
            _ = Close(ruleset);
        }
    }

    private static void AddPathRule(int ruleset, string path, ulong access)
    {
        var parent = Open(path, OPath | OCloexec);
        if (parent < 0)
            ThrowLastError($"Landlock could not open allowed path '{path}'");
        try
        {
            AddRule(ruleset, parent, path, access);
        }
        finally
        {
            _ = Close(parent);
        }
    }

    private static void AddRule(int ruleset, int parent, string path, ulong access)
    {
        var attribute = new PathBeneathAttribute
        {
            AllowedAccess = access,
            ParentFileDescriptor = parent
        };
        if (SyscallAddRule(ruleset, LandlockRulePathBeneath, ref attribute, 0) != 0)
            ThrowLastError($"Landlock could not allow path '{path}'");
    }

    private static string? RealPath(string path)
    {
        var resolved = RealPathNative(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(resolved); }
        finally { Free(resolved); }
    }

    private static int Exec(string executable, string[] arguments)
    {
        var pointers = new IntPtr[arguments.Length];
        var vector = IntPtr.Zero;
        try
        {
            for (var index = 0; index < arguments.Length; index++)
                pointers[index] = Marshal.StringToCoTaskMemUTF8(arguments[index]);
            vector = Marshal.AllocHGlobal(IntPtr.Size * (arguments.Length + 1));
            for (var index = 0; index < pointers.Length; index++)
                Marshal.WriteIntPtr(vector, index * IntPtr.Size, pointers[index]);
            Marshal.WriteIntPtr(vector, pointers.Length * IntPtr.Size, IntPtr.Zero);
            _ = Execv(executable, vector);
            ThrowLastError($"Could not execute '{executable}'");
            return 126;
        }
        finally
        {
            foreach (var pointer in pointers)
                if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
            if (vector != IntPtr.Zero) Marshal.FreeHGlobal(vector);
        }
    }

    private static string ResolveDotnetHost()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
            return configured;

        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && string.Equals(Path.GetFileName(processPath), "dotnet", StringComparison.Ordinal))
            return processPath;

        var runtimeHost = Path.GetFullPath(Path.Combine(
            RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
        if (File.Exists(runtimeHost)) return runtimeHost;

        const string conventionalHost = "/usr/share/dotnet/dotnet";
        if (File.Exists(conventionalHost)) return conventionalHost;
        throw new InvalidOperationException("The dotnet host path is unavailable for sandboxed execution.");
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 125;
    }

    private static void ThrowLastError(string operation)
    {
        var error = Marshal.GetLastPInvokeError();
        throw new InvalidOperationException($"{operation} (errno {error}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RulesetAttribute
    {
        internal ulong HandledAccessFileSystem;
        internal ulong HandledAccessNetwork;
        internal ulong Scoped;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathBeneathAttribute
    {
        internal ulong AllowedAccess;
        internal int ParentFileDescriptor;
        private int _padding;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SyscallCreateRuleset(
        long number,
        ref RulesetAttribute attribute,
        nuint size,
        uint flags);

    private static long SyscallCreateRuleset(ref RulesetAttribute attribute, nuint size, uint flags) =>
        SyscallCreateRuleset(LandlockCreateRuleset, ref attribute, size, flags);

    private static long SyscallCreateRuleset(IntPtr attribute, nuint size, uint flags) =>
        SyscallCreateRulesetRaw(LandlockCreateRuleset, attribute, size, flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SyscallCreateRulesetRaw(long number, IntPtr attribute, nuint size, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SyscallAddRuleRaw(
        long number,
        int ruleset,
        int ruleType,
        ref PathBeneathAttribute attribute,
        uint flags);

    private static long SyscallAddRule(
        int ruleset,
        int ruleType,
        ref PathBeneathAttribute attribute,
        uint flags) =>
        SyscallAddRuleRaw(LandlockAddRule, ruleset, ruleType, ref attribute, flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SyscallRestrictSelfRaw(long number, int ruleset, uint flags);

    private static long SyscallRestrictSelf(int ruleset, uint flags) =>
        SyscallRestrictSelfRaw(LandlockRestrictSelf, ruleset, flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Prctl(int option, ulong argument2, ulong argument3, ulong argument4, ulong argument5);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Open(string path, int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fileDescriptor);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "realpath", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern IntPtr RealPathNative(string path, IntPtr resolved);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "unsetenv", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Unsetenv(string name);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "execv", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Execv(string path, IntPtr arguments);
}
