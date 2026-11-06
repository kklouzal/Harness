using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakManagedLifetimeTests(ITestOutputHelper output)
{
    // Root also selects this exact fact with the matching server image process
    // itself as PID1. It tests actual process identity, not an injected flag.
    [Fact]
    public void ActualProcessRoleMatchesManagedLifetimeAdmission()
    {
        var settings = new CloakAdapterSettings(new ConfigurationBuilder().Build());
        var expected = OperatingSystem.IsLinux() && Environment.ProcessId == 1;
        Assert.Equal(expected, settings.ManagedProcessLifetimeSupported);
        if (expected) settings.RequireManagedProcessLifetime();
        else Assert.Throws<ChannelAuthenticationUnavailableException>(settings.RequireManagedProcessLifetime);
        output.WriteLine(JsonSerializer.Serialize(new
        { check = "Actual managed Cloak process lifetime", pid = Environment.ProcessId, linux = OperatingSystem.IsLinux(), admitted = expected }));
    }

    [Fact]
    public async Task NonPid1ManagedEntryPointsRejectBeforeLaunchOrAccountMutation()
    {
        // Canonical host MTP test execution is a child process, not namespace init.
        // The matching image acceptance gate selects only the role fact above.
        Assert.NotEqual(1, Environment.ProcessId);
        var root = Directory.CreateTempSubdirectory("harness-cloak-lifetime-target-").FullName;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Channels:Cloak:StatePath"] = Path.Combine(root, "state"),
            ["Channels:Cloak:MediaRootPath"] = Path.Combine(root, "media"),
            ["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Database=unused;Username=unused;Password=unused"
        }).Build();
        var settings = new CloakAdapterSettings(configuration);
        var credentials = new CloakCredentialStore(settings);
        var spools = new CloakSpoolOwnership(settings);
        var queue = new ChannelVoiceIngressQueue(settings, spools);
        var account = new ChannelAccountContext(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
        var wake = new ChannelRuntimeWakeSignal();
        await using var launcher = new CloakBridgeLauncher(settings, credentials, spools, new Lazy<ChannelNativeCommandSet>(new ChannelNativeCommandSet([])), new MediaMemoryGate(), NullLogger<CloakBridgeLauncher>.Instance);
        using var contexts = new ChannelVoiceContextStore(configuration);
        using var host = new CloakRuntimeHost(configuration, settings, new DatabaseInitializationReadiness(), credentials,
            launcher, null!, null!, null!, null!, queue, contexts,
            spools, wake, NullLogger<CloakRuntimeHost>.Instance);
        using var services = new ServiceCollection().AddSingleton(host).BuildServiceProvider();
        var adapter = new CloakChannelAdapter(credentials, launcher, new CloakRuntimeControl(services, wake));
        try
        {
            Assert.False(settings.ManagedProcessLifetimeSupported);
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => credentials.PrepareKeystorePath(account));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => launcher.StartAsync(account,
                new(null, null, null, false), "bot.payload.secret", credentials.KeystorePath(account), false, _ => Task.CompletedTask, CancellationToken.None));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => launcher.VerifyAsync(account,
                new(null, null, null, false), "bot.payload.secret", credentials.KeystorePath(account), CancellationToken.None));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => launcher.CleanupHeldAccountAsync(account.Id));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => host.BeginAuthenticationSuspensionAsync(account.Id, CancellationToken.None));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => adapter.ConfigureAuthenticationAsync(account,
                new Dictionary<string, string> { ["token"] = "bot.payload.secret" }, CancellationToken.None));
            Assert.Equal(0, launcher.ReservationCount);
            Assert.False(spools.IsAccountClosed(account.Id));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));

            // Storage-only fixture seeding does not start an SDK owner. Read-only
            // inspection remains allowed; every actual destructive entry rejects.
            await credentials.WriteAsync(account, "bot.payload.secret", new("bot", "Bot"), CancellationToken.None);
            Assert.True((await adapter.GetAuthenticationStatusAsync(account, CancellationToken.None)).Authenticated);
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => credentials.ClearToken(account));
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => credentials.DeleteAccountState(account));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => adapter.ClearAuthenticationAsync(account, CancellationToken.None));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => adapter.DeleteAccountStateAsync(account, CancellationToken.None));
            Assert.Equal("bot.payload.secret", await credentials.ReadTokenAsync(account, CancellationToken.None));
            Assert.Equal(new CloakStoredIdentity("bot", "Bot"), await credentials.ReadIdentityAsync(account, CancellationToken.None));
        }
        finally { queue.CloseAndDiscardPending(); Directory.Delete(root, recursive: true); }
    }
}
