/// <summary>
/// Coordinates what an account's authority change means for its running work (spec 16.3). The account
/// stays denied whether or not settlement finishes: channel admission and dispatch read the role and state
/// live, and <see cref="ChannelLifecycleWorker"/> resumes anything an interruption left.
/// </summary>
internal sealed class AccountLifecycle(ChannelRouteLifecycle channels)
{
    internal Task AfterDisabledAsync(Guid accountId, CancellationToken cancellationToken) =>
        channels.AfterDisabledAsync(accountId, cancellationToken);

    internal Task AfterRoleChangedAsync(Guid accountId, string role, CancellationToken cancellationToken) =>
        channels.AfterRoleChangedAsync(accountId, role, cancellationToken);
}
