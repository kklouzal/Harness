/// <summary>
/// Something a run reads before each of its steps. The read can be begun beside other work, and one begun within the last second
/// is taken instead of reading again: a change after it is met by the next step, as if it had been made a moment later.
/// </summary>
internal sealed class StepRead<T>(Func<CancellationToken, Task<T>> read, TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(1);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private (Task<T> Read, long BegunAt)? begun;

    /// <summary>Reads anew. A failure is met by <see cref="GetAsync"/>, which then reads once more.</summary>
    internal void Begin(CancellationToken cancellationToken) => begun = (read(cancellationToken), clock.GetTimestamp());

    internal Task<T> GetAsync(CancellationToken cancellationToken)
    {
        if (begun is not { } last || last.Read.IsFaulted || last.Read.IsCanceled || clock.GetElapsedTime(last.BegunAt) >= FreshFor)
            Begin(cancellationToken);
        return begun!.Value.Read;
    }
}
