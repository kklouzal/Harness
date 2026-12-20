using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecJobSchedulingPolicyTests
{
    [Fact]
    public void DefaultsReserveFiniteCapacityIndependentlyOfServices()
    {
        var policy = ExecJobSchedulingPolicy.Read(new ConfigurationBuilder().Build());
        Assert.Equal(new ExecJobSchedulingPolicy(2, 2, 64, 16), policy);
        Assert.Equal(4, policy.TotalConcurrency);
        var fullServices = new ExecJobSchedulingPolicy.Capacity(0, 2, 2, 2, 0, 64, 2, 16, 2);
        Assert.Null(policy.AdmissionFailure(fullServices, 3600));
        Assert.Equal("service_capacity", policy.AdmissionFailure(fullServices, -1));
    }

    [Theory]
    [InlineData("FiniteConcurrency", "0")]
    [InlineData("ServiceConcurrency", "33")]
    [InlineData("MaxQueued", "4097")]
    [InlineData("MaxOutstandingPerOwner", "0")]
    [InlineData("MaxOutstandingPerOwner", "4097")]
    [InlineData("FiniteConcurrency", "2.0")]
    [InlineData("FiniteConcurrency", " 2")]
    [InlineData("FiniteConcurrency", "")]
    public void InvalidConfigurationFailsBeforeServing(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [$"ExecJobs:{key}"] = value }).Build();
        Assert.Throws<InvalidOperationException>(() => ExecJobSchedulingPolicy.Read(configuration));
    }

    [Fact]
    public void CombinedConcurrencyAndOwnerBoundsAreValidated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ExecJobs:FiniteConcurrency"] = "32" }).Build();
        Assert.Throws<InvalidOperationException>(() => ExecJobSchedulingPolicy.Read(configuration));
        configuration["ExecJobs:FiniteConcurrency"] = "2";
        configuration["ExecJobs:MaxQueued"] = "1";
        Assert.Throws<InvalidOperationException>(() => ExecJobSchedulingPolicy.Read(configuration));
    }

    [Fact]
    public void AdmissionRejectionsDoNotLookLikeQueuedJobs()
    {
        var policy = new ExecJobSchedulingPolicy(2, 2, 2, 2);
        var fullOwner = new ExecJobSchedulingPolicy.Capacity(0, 2, 0, 2, 2, 2, 2, 2, 0);
        Assert.Equal("owner_outstanding", policy.AdmissionFailure(fullOwner, 30));
        Assert.Equal("global_queue", policy.AdmissionFailure(fullOwner with { OwnerOutstanding = 0 }, 30));
        var payload = JsonSerializer.SerializeToElement(new ExecJobAdmissionException("global_queue", fullOwner).ProviderPayload());
        Assert.Equal("execution_failed", payload.GetProperty("status").GetString());
        Assert.Equal("background_exec_capacity_exhausted", payload.GetProperty("code").GetString());
        Assert.False(payload.TryGetProperty("job_id", out _));
    }

    [Theory]
    [InlineData("queued", false, "queued", "not_started")]
    [InlineData("running", true, "dispatched", "application_check_required")]
    [InlineData("cancelled", false, "terminal", "terminal")]
    [InlineData("succeeded", true, "terminal", "terminal")]
    public void ReadinessNeverInventsApplicationHealth(string status, bool started, string state, string readiness)
    {
        var capacity = new ExecJobSchedulingPolicy.Capacity(2, 2, 2, 2, 1, 64, 3, 16, 2, 2, 2);
        var scheduling = ExecJobSchedulingPolicy.Describe(status, started, -1, capacity);
        Assert.Equal(state, scheduling.State);
        Assert.Equal(readiness, scheduling.Readiness);
        Assert.Equal(started, scheduling.Started);
        Assert.Null(scheduling.ServiceReady);
        var provider = JsonSerializer.SerializeToElement(scheduling.ProviderPayload());
        Assert.True(provider.TryGetProperty("service_ready", out var serviceReady));
        Assert.Equal(JsonValueKind.Null, serviceReady.ValueKind);
        Assert.Equal(status == "queued" ? "service_capacity" : null, scheduling.WaitingReason);
        // The lane counts explain a wait; a dispatched or terminal job's copy for the model leaves them out.
        Assert.Equal(status == "queued", provider.TryGetProperty("capacity", out _));
    }
}
