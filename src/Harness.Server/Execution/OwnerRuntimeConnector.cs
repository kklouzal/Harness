using System.Net.Sockets;

/// <summary>
/// A generation's native-provider worker, as the server sees it: the only way any part of the server reaches a native
/// CLI. Narrow and typed, with no arbitrary method, path or JSON-RPC pass-through.
/// </summary>
internal interface INativeWorkerClient
{
    Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken);
    Task<NativeSettlement> SettleAsync(Guid operationId, TimeSpan wait, CancellationToken cancellationToken);
    Task<NativeSettlement> RetireIdleHostsAsync(CancellationToken cancellationToken);
    Task<NativeAuthScope> ReadAuthScopeAsync(NativeCall call, CancellationToken cancellationToken);
    Task<NativeAuthStatusReply> ReadAuthenticationAsync(NativeCall call, CancellationToken cancellationToken);
    Task<NativeLoginStart> StartLoginAsync(NativeCall call, CancellationToken cancellationToken);
    Task<NativeLoginCompletion> PollLoginAsync(NativeCall call, string loginId, TimeSpan wait, CancellationToken cancellationToken);
    Task<NativeLoginCompletion> CancelLoginAsync(NativeCall call, string loginId, CancellationToken cancellationToken);
    Task<NativeLoginCompletion> SubmitLoginCodeAsync(NativeCall call, string loginId, string authorizationCode, CancellationToken cancellationToken);
    Task AbandonLoginsAsync(CancellationToken cancellationToken);
    Task<NativeAuthScope> EraseAccountAsync(NativeCall call, CancellationToken cancellationToken);
    Task<CodexAuthenticationDiagnosticResult> DiagnoseAsync(NativeCall call, CancellationToken cancellationToken);
    Task<string> ReadContinuationScopeAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken);
    Task<NativeCatalogReply> ListModelsAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken);
    Task<HarnessProviderModelSupport> ReadModelSupportAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken);
    Task<HarnessTurnResult> ExecuteTurnAsync(NativeCall call, ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken);
}

/// <summary>What pins the Pod on the native side: live operations, a pending sign-in, or a credential writer.</summary>
internal sealed record NativeWorkerState(int ActiveOperations, int PendingLogins, int CredentialWriters, bool Quarantined)
{
    internal bool HasLiveWork => ActiveOperations > 0 || PendingLogins > 0 || CredentialWriters > 0 || Quarantined;
}

internal sealed class OwnerRuntimeConnector(OwnerRuntimeSettings settings, TimeProvider timeProvider, Func<CancellationToken, Task<Guid>> instanceId) : IOwnerRuntimeConnector
{
    private static readonly TimeSpan ProbeDeadline = TimeSpan.FromSeconds(2);

    public async Task<OwnerRuntimeConnection> ConnectAsync(Guid owner, Guid generation, string podUid, CancellationToken cancellationToken)
    {
        var instance = await instanceId(cancellationToken);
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
            var nativeIdentity = await native.HandshakeAsync(instance, owner, generation, podUid, cancellationToken);
            Require(nativeIdentity.Owner, nativeIdentity.Generation, nativeIdentity.PodUid, nativeIdentity.Protocol, NativeWorkerClient.ProtocolVersion, owner, generation, podUid);
            if (nativeIdentity.InstanceId != instance)
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, "The execution environment did not prove its identity.");
            return new OwnerRuntimeConnection(execution, native);
        }
        catch (ProviderUnavailableException exception)
        {
            execution.Dispose();
            native.Dispose();
            // A worker refused this handshake, or is not answering: either way it is not this exact generation's.
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, exception.Message);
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
