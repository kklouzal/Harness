using System.Net.Sockets;

/// <summary>A generation's native-provider worker, as the server sees it. The typed bridge extends this.</summary>
internal interface INativeWorkerClient
{
    Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken);
}

/// <summary>What pins the Pod on the native side: live operations, a pending sign-in, or a credential writer.</summary>
internal sealed record NativeWorkerState(int ActiveOperations, int PendingLogins, int CredentialWriters, bool Quarantined)
{
    internal bool HasLiveWork => ActiveOperations > 0 || PendingLogins > 0 || CredentialWriters > 0 || Quarantined;
}

internal sealed class OwnerRuntimeConnector(OwnerRuntimeSettings settings, TimeProvider timeProvider) : IOwnerRuntimeConnector
{
    private static readonly TimeSpan ProbeDeadline = TimeSpan.FromSeconds(2);

    public async Task<OwnerRuntimeConnection> ConnectAsync(Guid owner, Guid generation, string podUid, CancellationToken cancellationToken)
    {
        var execution = new ExecRuntimeClient(
            settings.ControlSocketPath(owner, generation, OwnerRuntimeSettings.ComponentExecution),
            settings.ControlTokenPath(owner, generation, OwnerRuntimeSettings.ComponentExecution));
        var native = new NativeWorkerClient(
            settings.ControlSocketPath(owner, generation, OwnerRuntimeSettings.ComponentNative),
            settings.ControlTokenPath(owner, generation, OwnerRuntimeSettings.ComponentNative));
        try
        {
            var identity = await execution.GetIdentityAsync(cancellationToken);
            Require(identity.Owner, identity.Generation, identity.PodUid, identity.Protocol, ExecRuntimeClient.ControlProtocolVersion, owner, generation, podUid);
            var nativeIdentity = await native.GetIdentityAsync(cancellationToken);
            Require(nativeIdentity.Owner, nativeIdentity.Generation, nativeIdentity.PodUid, nativeIdentity.Protocol, NativeWorkerClient.ProtocolVersion, owner, generation, podUid);
            return new OwnerRuntimeConnection(execution, native);
        }
        catch
        {
            execution.Dispose();
            native.Dispose();
            throw;
        }
    }

    // A recycled name or PID is not continuity: both components must prove this exact owner, generation and Pod.
    private static void Require(Guid actualOwner, Guid actualGeneration, string actualPod, int actualProtocol, int protocol, Guid owner, Guid generation, string podUid)
    {
        if (actualOwner != owner || actualGeneration != generation || !string.Equals(actualPod, podUid, StringComparison.Ordinal) || actualProtocol != protocol)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, "The execution environment did not prove its identity.");
    }

    public async Task<bool> BothComponentsGoneAsync(Guid owner, Guid generation, CancellationToken cancellationToken) =>
        await RefusesAsync(settings.ControlSocketPath(owner, generation, OwnerRuntimeSettings.ComponentExecution), cancellationToken)
        && await RefusesAsync(settings.ControlSocketPath(owner, generation, OwnerRuntimeSettings.ComponentNative), cancellationToken);

    // A stuck process still accepts connections through its backlog, so a refusal means no listener exists.
    private async Task<bool> RefusesAsync(string socketPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(socketPath)) return true;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ProbeDeadline);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), deadline.Token);
            return false;
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable)
        {
            _ = timeProvider;
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }
}
