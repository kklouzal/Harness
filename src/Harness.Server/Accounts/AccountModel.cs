using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>The two fixed application roles. There is no role editor.</summary>
internal static class AccountRoles
{
    internal const string User = "User";
    internal const string Administrator = "Administrator";

    internal static bool IsValid(string? role) => role is User or Administrator;
}

/// <summary>
/// Account lifecycle states. Temporary password lockout is a separate authentication condition, not
/// a state, and nothing reactivates a disabled account implicitly.
/// </summary>
internal static class AccountStates
{
    internal const string Pending = "pending";
    internal const string Active = "active";
    internal const string Disabled = "disabled";
    internal const string Deleting = "deleting";
}

/// <summary>Claim types carried by a session ticket. Authority is always re-read from PostgreSQL.</summary>
internal static class AccountClaims
{
    internal const string SessionContext = "harness:session_context";

    // What a login verified the password against. The session store creates a session only while both are still current, and
    // removes them before the ticket is stored.
    internal const string VerifiedSecurityStamp = "harness:verified_security_stamp";
    internal const string VerifiedAuthorizationRevision = "harness:verified_authorization_revision";
}

/// <summary>Named authorization policies. The fallback policy is <see cref="ActiveAccount"/>.</summary>
internal static class AccountPolicies
{
    internal const string ActiveAccount = "ActiveAccount";
    internal const string Administrator = "Administrator";
}

/// <summary>
/// The Identity user. Mirrors one <c>users</c> row and its separate credential row. Hash and stamp
/// fields never leave the authentication repository; administrative listings use
/// <see cref="AccountSummary"/>.
/// </summary>
internal sealed class HarnessAccount
{
    public Guid Id { get; init; }
    public string Username { get; set; } = "";
    public string NormalizedUsername { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = AccountRoles.User;
    public string State { get; set; } = AccountStates.Pending;
    public long AuthorizationRevision { get; set; } = 1;
    public string? RecoveryEmail { get; set; }
    public string? NormalizedRecoveryEmail { get; set; }
    public bool RecoveryEmailConfirmed { get; set; }
    public string ConcurrencyStamp { get; set; } = Guid.NewGuid().ToString("N");
    public string? PasswordHash { get; set; }
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
    public int AccessFailedCount { get; set; }
    public DateTimeOffset? LockoutEnd { get; set; }

    /// <summary>The written fields as the store last read or wrote them; an update writes only what changed since.</summary>
    internal HarnessAccountValues? Stored { get; set; }

    internal HarnessAccountValues Values() => new(Username, NormalizedUsername, DisplayName, RecoveryEmail, NormalizedRecoveryEmail,
        RecoveryEmailConfirmed, PasswordHash, SecurityStamp);
}

/// <summary>
/// The fields a manager may change and the store writes back. Lockout counters are not among them: the store writes those at
/// once, atomically, so concurrent failures all count.
/// </summary>
internal sealed record HarnessAccountValues(
    string Username, string NormalizedUsername, string DisplayName, string? RecoveryEmail, string? NormalizedRecoveryEmail,
    bool RecoveryEmailConfirmed, string? PasswordHash, string SecurityStamp);

/// <summary>Administrative metadata for one account. Holds no credential or private-content field.</summary>
internal sealed record AccountSummary(
    Guid Id, string Username, string DisplayName, string Role, string State,
    DateTimeOffset CreatedAt, DateTimeOffset? ActivatedAt, bool RecoveryEmailConfirmed,
    IReadOnlyList<string> NetworkAllowlist, AccountSettlementView? Settlement = null, DateTimeOffset? LastSignInAt = null);

/// <summary>What an Administrator sees of a disablement or deletion still settling: a phase and a bounded code, no private detail.</summary>
internal sealed record AccountSettlementView(
    string Kind, string Phase, DateTimeOffset RequestedAt, DateTimeOffset? SettledAt, int Attempts, string? Blocker, int UnresolvedRetirements);

/// <summary>Validates and normalizes the username grammar: 3-64 ASCII letters, digits, dot, underscore, hyphen.</summary>
internal static partial class AccountNames
{
    internal const int MaximumDisplayNameLength = 128;

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{3,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();

    internal static bool IsValidUsername(string? username) =>
        username is not null && UsernamePattern().IsMatch(username);

    internal static string NormalizeUsername(string username) => username.ToLowerInvariant();

    internal static bool IsValidDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumDisplayNameLength) return false;
        foreach (var rune in name.EnumerateRunes())
            if (Rune.IsControl(rune)) return false;
        return true;
    }

    /// <summary>Recovery-email canonical form, used only to compare a reset request's verified address.</summary>
    internal static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
}

/// <summary>Bearer capabilities: at least 256 random bits, stored only as a SHA-256 hash.</summary>
internal static class AccountCapability
{
    internal static string Create() => Base64Url(RandomNumberGenerator.GetBytes(32));

    internal static byte[] Hash(string capability) => SHA256.HashData(Encoding.UTF8.GetBytes(capability));

    // A capability that cannot be the Base64url encoding of 32 bytes is rejected before any lookup.
    internal static bool IsWellFormed(string? capability) =>
        capability is { Length: 43 } && capability.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal static class AccountPrincipal
{
    internal static ClaimsPrincipal Create(HarnessAccount account, Guid sessionContext)
    {
        var identity = new ClaimsIdentity(AccountAuthentication.Scheme, ClaimTypes.NameIdentifier, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, account.Id.ToString("D", CultureInfo.InvariantCulture)));
        identity.AddClaim(new Claim(AccountClaims.SessionContext, sessionContext.ToString("D", CultureInfo.InvariantCulture)));
        identity.AddClaim(new Claim(AccountClaims.VerifiedSecurityStamp, account.SecurityStamp));
        identity.AddClaim(new Claim(AccountClaims.VerifiedAuthorizationRevision, account.AuthorizationRevision.ToString(CultureInfo.InvariantCulture)));
        return new ClaimsPrincipal(identity);
    }
}
