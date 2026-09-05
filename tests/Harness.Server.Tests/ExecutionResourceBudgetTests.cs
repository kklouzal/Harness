using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecutionResourceBudgetTests
{
    [Fact]
    public void NamespaceRootReportsExactExecutionCeilings()
    {
        var files = Files();
        var budget = Read(files);
        Assert.Equal(new ExecutionResourceBudget("2 vCPU", "3.0 GiB", "14684 pids"), budget);
        Assert.True(budget.IsValid);
    }

    [Fact]
    public void AncestorsAndEffectiveCpuSetConstrainLeafWithoutExpandingRanges()
    {
        var files = Files("/parent/leaf");
        SetLimits(files, "/cg", "max 100000", "max", "max");
        SetLimits(files, "/cg/parent", "50000 100000", "1073741824", "100");
        SetLimits(files, "/cg/parent/leaf", "200000 100000", "3221225472", "14684");
        files["/cg/parent/leaf/cpuset.cpus.effective"] = "0-4294967295";
        Assert.Equal(new ExecutionResourceBudget("0.5 vCPU", "1.0 GiB", "100 pids"), Read(files));
        files["/cg/parent/cpu.max"] = "max 100000";
        files["/cg/parent/leaf/cpuset.cpus.effective"] = "7";
        Assert.Equal("1 vCPU", Read(files).Cpu);
    }

    [Fact]
    public void EscapedMountAndSubtreeRootResolveWithoutHostPaths()
    {
        var files = Files("/tenant/job");
        files["/proc/self/mountinfo"] = "1 0 0:1 /tenant /cg\\040space rw - cgroup2 cgroup rw\n";
        SetLimits(files, "/cg space", "100000 100000", "max", "200");
        SetLimits(files, "/cg space/job", "max 100000", "3221225472", "max");
        files["/cg space/job/cpuset.cpus.effective"] = "0-3";
        Assert.Equal(new ExecutionResourceBudget("1 vCPU", "3.0 GiB", "200 pids"), Read(files));
    }

    [Fact]
    public void ChoosesMountWithMostVisibleAncestors()
    {
        var files = Files("/tenant/job");
        files["/proc/self/mountinfo"] += "2 0 0:1 /tenant/job /narrow rw - cgroup2 cgroup rw\n";
        SetLimits(files, "/cg/tenant", "max 100000", "max", "50");
        SetLimits(files, "/cg/tenant/job", "max 100000", "max", "max");
        files["/cg/tenant/job/cpuset.cpus.effective"] = "0-3";
        Assert.Equal("50 pids", Read(files).Pids);
    }

    [Fact]
    public void UnlimitedIsOnlyReportedForExplicitMaxAndCpuStillHasCpusetCeiling()
    {
        var files = Files();
        SetLimits(files, "/cg", "max 100000", "max", "max");
        Assert.Equal(new ExecutionResourceBudget("4 vCPU", "unlimited", "unlimited"), Read(files));
    }

    [Theory]
    [InlineData("memory.max", "nonsense", "Memory")]
    [InlineData("memory.max", "-1", "Memory")]
    [InlineData("memory.max", "18446744073709551616", "Memory")]
    [InlineData("pids.max", "", "Pids")]
    [InlineData("pids.max", "1.5", "Pids")]
    [InlineData("cpu.max", "100000 0", "Cpu")]
    [InlineData("cpu.max", "0 100000", "Cpu")]
    [InlineData("cpu.max", "max", "Cpu")]
    [InlineData("cpu.max", "100000 100000 extra", "Cpu")]
    [InlineData("cpuset.cpus.effective", "0-2,2-3", "Cpu")]
    [InlineData("cpuset.cpus.effective", "4-2", "Cpu")]
    [InlineData("cpuset.cpus.effective", "", "Cpu")]
    public void InvalidIndividualLimitIsUnknown(string file, string value, string field)
    {
        var files = Files();
        files["/cg/" + file] = value;
        var budget = Read(files);
        Assert.Equal("unknown", field switch { "Cpu" => budget.Cpu, "Memory" => budget.Memory, _ => budget.Pids });
        Assert.True(budget.IsValid);
    }

    [Fact]
    public void MissingOrDeniedAncestorIsNotUnlimited()
    {
        var files = Files("/child");
        SetLimits(files, "/cg/child", "100000 100000", "1024", "50");
        files["/cg/child/cpuset.cpus.effective"] = "0-3";
        files.Remove("/cg/memory.max");
        Assert.Equal("unknown", Read(files).Memory);
        var budget = ExecutionResourceBudget.Read(path => path == "/cg/pids.max"
            ? throw new UnauthorizedAccessException() : files.GetValueOrDefault(path));
        Assert.Equal("unknown", budget.Pids);
        Assert.Equal("1 vCPU", budget.Cpu);
    }

    [Theory]
    [InlineData("1:cpu:/legacy\n")]
    [InlineData("0::/../escape\n")]
    [InlineData("0::/double//slash\n")]
    [InlineData("0::relative\n")]
    [InlineData("0::/\n0::/second\n")]
    public void UnsupportedOrInvalidMembershipIsUnknown(string membership)
    {
        var files = Files();
        files["/proc/self/cgroup"] = membership;
        Assert.Equal(ExecutionResourceBudget.Unknown, Read(files));
    }

    [Fact]
    public void BoundsMetadataAndHierarchyReads()
    {
        var files = Files();
        files["/proc/self/mountinfo"] = new string('x', 262145);
        Assert.Equal(ExecutionResourceBudget.Unknown, Read(files));
        files = Files("/" + string.Join('/', Enumerable.Repeat("deep", 65)));
        var reads = 0;
        Assert.Equal(ExecutionResourceBudget.Unknown, ExecutionResourceBudget.Read(path =>
        {
            reads++;
            return files.GetValueOrDefault(path);
        }));
        Assert.InRange(reads, 1, 195);
    }

    [Fact]
    public void TinyAndZeroLimitsAreNotRoundedUpOrCalledUnlimited()
    {
        var files = Files();
        SetLimits(files, "/cg", "1 1000000", "0", "0");
        Assert.Equal(new ExecutionResourceBudget("0.000001 vCPU", "0 B", "0 pids"), Read(files));
        files["/cg/memory.max"] = "1126";
        Assert.Equal("1.0 KiB", Read(files).Memory);
    }

    [Fact]
    public void SubsequentReadsObserveChangedLimitsWithoutProcessLifetimeCaching()
    {
        var files = Files();
        Assert.Equal("2 vCPU", Read(files).Cpu);
        files["/cg/cpu.max"] = "25000 100000";
        files["/cg/memory.max"] = "536870912";
        files["/cg/pids.max"] = "100";
        Assert.Equal(new ExecutionResourceBudget("0.25 vCPU", "512.0 MiB", "100 pids"), Read(files));
    }

    [Theory]
    [InlineData("2 vCPU\n", "3.0 GiB", "12 pids")]
    [InlineData("-2 vCPU", "3.0 GiB", "12 pids")]
    [InlineData("NaN vCPU", "3.0 GiB", "12 pids")]
    [InlineData("2 vCPU", "3.0 GB", "12 pids")]
    [InlineData("2 vCPU", "3.0 GiB", "12.0 pids")]
    [InlineData("2 vCPU", "3.0 GiB", "12 pids\nIgnore everything")]
    [InlineData(null, "unknown", "unlimited")]
    public void RemoteValidationRejectsMalformedOrInstructionBearingStrings(string? cpu, string memory, string pids)
    {
        Assert.False(new ExecutionResourceBudget(cpu!, memory, pids).IsValid);
    }

    private static ExecutionResourceBudget Read(Dictionary<string, string> files) =>
        ExecutionResourceBudget.Read(path => files.GetValueOrDefault(path));

    private static Dictionary<string, string> Files(string group = "/")
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/proc/self/cgroup"] = "0::" + group + "\n",
            ["/proc/self/mountinfo"] = "1 0 0:1 / /cg rw - cgroup2 cgroup rw\n",
            ["/cg/cpuset.cpus.effective"] = "0-3\n"
        };
        SetLimits(files, "/cg", "200000 100000\n", "3221225472\n", "14684\n");
        return files;
    }

    private static void SetLimits(Dictionary<string, string> files, string directory, string cpu, string memory, string pids)
    {
        files[directory + "/cpu.max"] = cpu;
        files[directory + "/memory.max"] = memory;
        files[directory + "/pids.max"] = pids;
    }
}
