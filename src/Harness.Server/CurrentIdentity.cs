internal sealed record CurrentUser(Guid Id, string DisplayName);

internal sealed class CurrentIdentity
{
    private CurrentUser? _user;

    public CurrentIdentity()
    {
    }

    internal CurrentIdentity(CurrentUser user)
    {
        _user = user;
    }

    internal CurrentUser User => _user
        ?? throw new InvalidOperationException("The trusted-LAN identity has not been initialized.");

    internal void Set(CurrentUser user)
    {
        _user = user;
    }
}
