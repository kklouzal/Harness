internal sealed record CurrentUser(Guid Id, string DisplayName, string Role = AccountRoles.User);

/// <summary>
/// The authenticated account of one HTTP request, set once by <see cref="AccountRequestGate"/>. It exists
/// only in a request's scope: background work carries an explicit owner, never this.
/// </summary>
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
        ?? throw new InvalidOperationException("This request has no authenticated account.");

    internal void Set(CurrentUser user)
    {
        _user = user;
    }
}
