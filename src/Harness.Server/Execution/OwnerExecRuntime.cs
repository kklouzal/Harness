/// <summary>
/// Where this deployment has no owner Pods (Compose, or a server without Execution settings). Every operation
/// that needs execution reports it plainly; nothing runs on the server or in another owner's runtime.
/// </summary>
internal sealed class UnsupportedOwnerRuntimes : IOwnerRuntimes, IOwnerNativeStateRetirement
{
    // No owner Pods means no native homes.
    public Task RetireNativeStateAsync(Guid owner, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<int> SweepNativeSessionsAsync(Guid owner, CancellationToken cancellationToken) => Task.FromResult(0);

    public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken) =>
        throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NoRuntime,
            "This deployment has no execution environments. Multi-user execution requires the Kubernetes deployment.");
    public IExecRuntime? TryRunning(Guid owner) => null;
    public INativeWorkerClient? TryRunningNative(Guid owner) => null;
    public IReadOnlyCollection<Guid> RunningOwners => [];
    public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) =>
        Task.FromResult(new OwnerRuntimeStatus(OwnerRuntimeStates.Stopped, null, null, OwnerRuntimeUnavailableException.NoRuntime, false));
    public void MarkActivity(Guid owner) { }
    public Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken) => GetStatusAsync(owner, cancellationToken);
    public Task ApplyNetworkAllowlistAsync(Guid owner, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class OwnerRuntimeRegistration
{
    internal static IServiceCollection AddOwnerRuntimes(this IServiceCollection services, OwnerRuntimeSettings? settings)
    {
        if (settings is null)
        {
            services.AddSingleton<UnsupportedOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(provider => provider.GetRequiredService<UnsupportedOwnerRuntimes>());
            services.AddSingleton<IOwnerNativeStateRetirement>(provider => provider.GetRequiredService<UnsupportedOwnerRuntimes>());
            return services;
        }
        services.AddSingleton(settings);
        services.AddSingleton<OwnerRuntimeStore>();
        services.AddSingleton<OwnerRuntimeFiles>();
        services.AddSingleton<IOwnerPodApi, KubernetesOwnerPodApi>();
        services.AddSingleton<IOwnerRuntimeConnector>(provider =>
        {
            var configuration = provider.GetRequiredService<IConfiguration>();
            return new OwnerRuntimeConnector(settings, provider.GetRequiredService<TimeProvider>(),
                token => HarnessInstance.ReadIdAsync(ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres"), token));
        });
        services.AddSingleton<IOwnerRuntimeRecovery, OwnerGenerationRecovery>();
        services.AddSingleton<OwnerRuntimeCoordinator>();
        services.AddSingleton<IOwnerRuntimes>(provider => provider.GetRequiredService<OwnerRuntimeCoordinator>());
        services.AddSingleton<IOwnerNativeStateRetirement>(provider => provider.GetRequiredService<OwnerRuntimeCoordinator>());
        services.AddHostedService(provider => provider.GetRequiredService<OwnerRuntimeCoordinator>());
        return services;
    }
}
