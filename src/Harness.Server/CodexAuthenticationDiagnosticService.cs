internal sealed class CodexDiagnosticCapacityException : IOException
{
    internal CodexDiagnosticCapacityException() : base("Codex is busy; authentication diagnosis requires an idle native host.") { }
}

internal sealed record CodexAuthenticationDiagnosticObservation(
    bool? AccountPresent, bool? RequiresOpenaiAuth, string? AccountType,
    string? ErrorClass = null, long? RpcErrorCode = null, string? RoutingClass = null);

internal sealed record CodexAuthenticationDiagnosticResult(
    string State,
    CodexAuthenticationDiagnosticObservation? Before,
    CodexAuthenticationDiagnosticObservation? After,
    bool HoldCompleted,
    bool SawRefreshFailure,
    IReadOnlyList<string> RefreshFailureCodes,
    bool StderrTruncated,
    bool NormalExitAndAllIoSettled,
    string? OperationErrorClass);

// One explicit, idle inspection uses the application's actual singleton host and
// scope. It never authenticates, executes a model, or reads native credential files.
// Native startup may perform its own automatic refresh. Flags are observations,
// not account/continuation authority; absent flags do not establish absence of failure.
internal sealed class CodexAuthenticationDiagnosticService(
    CodexAppServerConnectionHost host,
    ICodexAuthenticationScopeStore scope,
    CodexSettings settings,
    TimeProvider timeProvider) : IAsyncDisposable
{
    internal static readonly TimeSpan HoldDuration = TimeSpan.FromSeconds(11);
    private readonly object _gate = new();
    private readonly OwnedCancellationSignal _lifetime = new();
    private Task<CodexAuthenticationDiagnosticResult>? _operation;
    private Task? _disposeTask;
    private Exception? _cleanupFailure;
    private bool _disposed;

    internal Task<CodexAuthenticationDiagnosticResult> RunAsync(CancellationToken callerToken = default)
    {
        callerToken.ThrowIfCancellationRequested();
        Task<CodexAuthenticationDiagnosticResult> operation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_operation is { IsCompleted: false }) throw new CodexDiagnosticCapacityException();
            operation = _operation = RunOwnedAsync(_lifetime.Token);
            _ = operation.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        // Disconnecting the HTTP caller never abandons native ownership/retirement.
        return operation.WaitAsync(callerToken);
    }

    private async Task<CodexAuthenticationDiagnosticResult> RunOwnedAsync(CancellationToken lifetimeToken)
    {
        await Task.Yield();
        await using var inspection = await scope.AcquireDiagnosticInspectionAsync(lifetimeToken);
        CodexAppServerConnectionLease? lease = null;
        CodexAuthenticationDiagnosticObservation? before = null;
        CodexAuthenticationDiagnosticObservation? after = null;
        var diagnostic = new CodexNativeAuthenticationDiagnostic(false, CodexNativeRefreshFailureCode.None, false);
        var holdCompleted = false;
        var settled = false;
        string? operationError = null;
        var cleanupFailures = new List<Exception>(2);
        CancellationTokenSource? metadataLifetime = null;
        try
        {
            lease = await host.AcquireAsync(settings.LaunchOptions(), CodexAccountService.ClientInfo,
                requireAuthentication: false, cancellationToken: lifetimeToken, exclusiveDiagnostic: true);
            metadataLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, lease.HostStoppingToken);
            before = await ObserveAsync(lease.Connection, metadataLifetime.Token);
            await Task.Delay(HoldDuration, timeProvider, metadataLifetime.Token);
            holdCompleted = true;
            after = await ObserveAsync(lease.Connection, metadataLifetime.Token);
            if (metadataLifetime.IsCancellationRequested) operationError = "serviceStopping";
        }
        catch (CodexDiagnosticCapacityException) { throw; }
        catch (OperationCanceledException) { operationError = "serviceStopping"; }
        catch (Exception failure) when (IsOperationalFailure(failure)) { operationError = ErrorClass(failure); }
        finally
        {
            if (lease is not null)
            {
                Task? retirement = null;
                try
                {
                    retirement = lease.Connection.RetireCredentialWriterAsync();
                    await retirement.WaitAsync(CodexAppServerClient.DefaultRequestTimeout);
                }
                catch (Exception failure) { cleanupFailures.Add(failure); }
                metadataLifetime?.Dispose();
                lease.Invalidate();
                try { await lease.DisposeAsync(); }
                catch (Exception failure) { cleanupFailures.Add(failure); }
                // Successful retirement joins stderr too, so a late pipe read
                // cannot hide a diagnostic that native emitted before EOF.
                try { diagnostic = lease.Connection.SnapshotAuthenticationDiagnostic(); }
                catch (Exception failure) { cleanupFailures.Add(failure); }
                settled = retirement?.IsCompletedSuccessfully == true && lease.Connection.IsRetirementComplete;
                // Lease disposal joins cleanup or publishes the host's retained
                // quarantine before this exclusive scope can be released.
                if (!settled && cleanupFailures.Count == 0)
                    cleanupFailures.Add(new CodexAppServerProtocolException("Codex diagnostic retirement remains quarantined."));
            }
            if (cleanupFailures.Count != 0)
            {
                var failure = new AggregateException("Codex diagnostic native retirement failed or remains owned.", cleanupFailures);
                lock (_gate) _cleanupFailure ??= failure;
            }
        }
        return new(settled && holdCompleted && operationError is null && cleanupFailures.Count == 0 ? "settled" : "unavailable", before, after, holdCompleted,
            diagnostic.SawRefreshFailure, Codes(diagnostic.Codes), diagnostic.Truncated, settled, operationError);
    }

    private static async Task<CodexAuthenticationDiagnosticObservation> ObserveAsync(
        CodexAppServerConnection connection, CancellationToken token)
    {
        try
        {
            var account = await CodexAccountAuthentication.ReadAsync(connection, token);
            return new(account.Type is not null, account.RequiresOpenaiAuth, account.Type);
        }
        catch (CodexAppServerRemoteException failure)
        {
            var code = failure.Code is -32700 or -32600 or -32601 or -32603 ? failure.Code : (long?)null;
            return new(null, null, null, "nativeRpc", code, RoutingClass(failure));
        }
        catch (Exception failure) when (IsOperationalFailure(failure) || failure is OperationCanceledException)
        {
            return new(null, null, null, ErrorClass(failure));
        }
    }

    private static bool IsOperationalFailure(Exception failure) => failure is
        CodexAppServerProtocolException or ProviderUnavailableException or IOException
        or TimeoutException or System.ComponentModel.Win32Exception or ObjectDisposedException;

    private static string ErrorClass(Exception failure) => failure switch
    {
        OperationCanceledException => "cancelled",
        TimeoutException => "timeout",
        CodexAppServerProtocolException => "nativeProtocol",
        ProviderUnavailableException => "startupUnavailable",
        ObjectDisposedException => "disposed",
        System.ComponentModel.Win32Exception => "process",
        _ => "io"
    };

    private static string? RoutingClass(CodexAppServerRemoteException failure)
    {
        var prefix = $"Codex app-server returned error {failure.Code}: ";
        return failure.Message switch
        {
            var value when value == prefix + "workspace routing discovery unauthorized (401)" => "unauthorized",
            var value when value == prefix + "workspace routing discovery timed out" => "timeout",
            var value when value == prefix + "workspace routing discovery failed" => "failed",
            var value when value == prefix + "selected workspace missing from routing discovery" => "workspaceMissing",
            var value when value == prefix + "account changed during workspace routing discovery" => "accountChanged",
            var value when value == prefix + "configuration changed during workspace routing discovery; retry account/read" => "configurationChanged",
            _ => null
        };
    }

    private static IReadOnlyList<string> Codes(CodexNativeRefreshFailureCode codes)
    {
        var result = new List<string>(4);
        if ((codes & CodexNativeRefreshFailureCode.Expired) != 0) result.Add("expired");
        if ((codes & CodexNativeRefreshFailureCode.Reused) != 0) result.Add("reused");
        if ((codes & CodexNativeRefreshFailureCode.Revoked) != 0) result.Add("revoked");
        if ((codes & CodexNativeRefreshFailureCode.InvalidGrant) != 0) result.Add("invalidGrant");
        return result;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            return new(_disposeTask = DisposeCoreAsync(_operation));
        }
    }

    private async Task DisposeCoreAsync(Task<CodexAuthenticationDiagnosticResult>? operation)
    {
        await Task.Yield();
        var failures = new List<Exception>(2);
        try { _lifetime.Cancel(); }
        catch (Exception failure) { failures.Add(failure); }
        try
        {
            if (operation is not null) await operation;
        }
        catch (CodexDiagnosticCapacityException) { }
        catch (OperationCanceledException) { }
        catch (Exception failure) { failures.Add(failure); }
        finally { _lifetime.Dispose(); }
        lock (_gate)
            if (_cleanupFailure is not null) failures.Add(_cleanupFailure);
        if (failures.Count != 0)
            throw new AggregateException("Codex diagnostic shutdown failed or remains quarantined.", failures);
    }
}
