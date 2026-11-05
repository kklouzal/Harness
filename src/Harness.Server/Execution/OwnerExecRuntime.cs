/// <summary>
/// Where this deployment has no owner Pods (Compose, or a server without Execution settings). Every operation
/// that needs execution reports it plainly; nothing runs on the server or in another owner's runtime.
/// </summary>
internal sealed class UnsupportedOwnerRuntimes : IOwnerRuntimes
{
    public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken) =>
        throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NoRuntime,
            "This deployment has no execution environments. Multi-user execution requires the Kubernetes deployment.");
    public IExecRuntime? TryRunning(Guid owner) => null;
    public INativeWorkerClient? TryRunningNative(Guid owner) => null;
    public IReadOnlyCollection<Guid> RunningOwners => [];
    public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) =>
        Task.FromResult(new OwnerRuntimeStatus(OwnerRuntimeStates.Stopped, null, null, OwnerRuntimeUnavailableException.NoRuntime, false));
    public void MarkActivity(Guid owner) { }
}
