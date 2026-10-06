using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakAuthenticationSuspensionTests
{
    [Fact]
    public void SuspensionExcludesRestartAndSecondVerifierUntilCommitOwnerReleases()
    {
        var suspensions = new CloakAuthenticationSuspensions();
        var account = Guid.NewGuid();
        var identity = suspensions.Reserve(account);
        Assert.True(suspensions.IsHeld(account));
        suspensions.RequireActive(account);
        Assert.Throws<ChannelAuthenticationUnavailableException>(() => suspensions.Reserve(account));
        suspensions.Finish(account, identity, cleanupConfirmed: true);
        Assert.False(suspensions.IsHeld(account));
        Assert.Throws<ChannelAuthenticationUnavailableException>(() => suspensions.RequireActive(account));
    }

    [Fact]
    public void UnconfirmedCleanupRetainsSuspensionAndRetryFencesOldIdentity()
    {
        var suspensions = new CloakAuthenticationSuspensions();
        var account = Guid.NewGuid();
        var old = suspensions.Reserve(account);
        suspensions.Finish(account, old, cleanupConfirmed: false);
        Assert.True(suspensions.IsHeld(account));
        Assert.Throws<ChannelAuthenticationUnavailableException>(() => suspensions.RequireActive(account));
        var current = suspensions.Reserve(account);
        Assert.Throws<ChannelAuthenticationUnavailableException>(() => suspensions.Finish(account, old, cleanupConfirmed: true));
        Assert.True(suspensions.IsHeld(account));
        suspensions.Finish(account, current, cleanupConfirmed: true);
        Assert.False(suspensions.IsHeld(account));
    }

    [Fact]
    public async Task AdmissionAndShutdownJoinAreBoundedWithoutReleasingHeldOwners()
    {
        var suspensions = new CloakAuthenticationSuspensions();
        var owners = Enumerable.Range(0, CloakAuthenticationSuspensions.Capacity)
            .Select(_ => Guid.NewGuid()).Select(account => (Account: account, Identity: suspensions.Reserve(account))).ToArray();
        Assert.Throws<ChannelAuthenticationUnavailableException>(() => suspensions.Reserve(Guid.NewGuid()));
        var joined = suspensions.CloseAdmissionAndJoinAsync();
        Assert.False(joined.IsCompleted);
        foreach (var owner in owners)
            suspensions.Finish(owner.Account, owner.Identity, cleanupConfirmed: false);
        await joined.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.All(owners, owner => Assert.True(suspensions.IsHeld(owner.Account)));
        Assert.Throws<ChannelAuthenticationUnavailableException>(() => suspensions.Reserve(owners[0].Account));
    }
}
