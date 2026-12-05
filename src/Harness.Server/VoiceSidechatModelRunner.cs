using Microsoft.ML.OnnxRuntime;

internal interface IVoiceSidechatModel : IDisposable
{
    double Score(VoiceSidechatRequest request);
}

internal sealed record VoiceSidechatModelSpec(string Revision, double Threshold, Func<IVoiceSidechatModel> Load);

/// <summary>Owns the local model and the native work that can outlive an admission deadline.</summary>
internal sealed class VoiceSidechatModelRunner : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Task<IVoiceSidechatModel?> _continuation;
    private readonly Task<IVoiceSidechatModel?>? _firstContact;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ILogger _logger;
    private Task? _dispose;
    private int _running;
    private bool _firstContactRunning;
    private bool _stopping;
    private int _reportedContinuationError;
    private int _reportedFirstContactError;

    internal VoiceSidechatModelRunner(Func<IVoiceSidechatModel> continuation, Func<IVoiceSidechatModel>? firstContact, ILogger logger)
    {
        _logger = logger;
        _continuation = Task.Run(() => Load(continuation, firstContact: false));
        if (firstContact is not null)
            _firstContact = Task.Run(() => Load(firstContact, firstContact: true));
    }

    internal Task WarmupCompletion => _firstContact is null ? _continuation : Task.WhenAll(_continuation, _firstContact);

    /// <summary>Null means busy. A task with no score means the model is warming or unavailable.</summary>
    internal Task<double?>? TryStart(VoiceSidechatRequest request, bool firstContact, CancellationToken cancellationToken)
    {
        var loading = firstContact ? _firstContact : _continuation;
        if (loading is null || !loading.IsCompletedSuccessfully || loading.Result is not { } model)
            return Task.FromResult<double?>(null);
        lock (_gate)
        {
            if (_stopping || _running == ChannelAudienceAdmission.MaxInferences || firstContact && _firstContactRunning)
                return null;
            _running++;
            if (firstContact) _firstContactRunning = true;
        }
        // Scheduling ignores caller cancellation so every reservation is released by the worker, even if it starts late.
        return Task.Run(() => Run(model, request, firstContact, cancellationToken));
    }

    private IVoiceSidechatModel? Load(Func<IVoiceSidechatModel> load, bool firstContact)
    {
        try { return load(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OnnxRuntimeException
            or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException or InvalidOperationException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            ReportError(firstContact, error);
            return null;
        }
    }

    private double? Run(IVoiceSidechatModel model, VoiceSidechatRequest request, bool firstContact, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return null;
            // Preserve the scorer's text contract for stored strings that only Python treats as whitespace.
            if (request.Agent.All(PythonText.IsSpace) || request.Utterance.All(PythonText.IsSpace)
                || request.History.Any(line => line.Text.All(PythonText.IsSpace)))
                throw new InvalidDataException("Sidechat cannot score blank text.");
            var score = model.Score(request);
            if (!double.IsFinite(score) || score is < 0 or > 1)
                throw new InvalidDataException("Sidechat returned an invalid probability.");
            return score;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OnnxRuntimeException or ArgumentException or InvalidOperationException)
        {
            ReportError(firstContact, error);
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _running--;
                if (firstContact) _firstContactRunning = false;
                if (_stopping && _running == 0) _drained.TrySetResult();
            }
        }
    }

    private void ReportError(bool firstContact, Exception error)
    {
        ref var reported = ref (firstContact ? ref _reportedFirstContactError : ref _reportedContinuationError);
        if (Interlocked.Exchange(ref reported, 1) == 0)
            _logger.LogWarning("Local Sidechat {Route} model is unavailable ({ErrorType})",
                firstContact ? "first-contact" : "continuation", error.GetType().Name);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            if (_running == 0) _drained.TrySetResult();
            return new(_dispose ??= DisposeModelsAsync());
        }
    }

    private async Task DisposeModelsAsync()
    {
        await _drained.Task;
        try { (await _continuation)?.Dispose(); }
        finally
        {
            if (_firstContact is not null) (await _firstContact)?.Dispose();
        }
    }
}
