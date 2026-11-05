/// <summary>
/// Coordinates what an account's authority change means for its running work (spec 16.3). The account
/// stays denied whether or not settlement finishes.
/// </summary>
internal sealed class AccountLifecycle
{
    internal Task AfterDisabledAsync(Guid accountId, CancellationToken cancellationToken)
    {
        _ = accountId;
        _ = cancellationToken;
        return Task.CompletedTask;
    }
}
