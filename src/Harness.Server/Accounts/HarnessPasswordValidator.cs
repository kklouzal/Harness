using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Identity;

/// <summary>
/// The selected password policy (15 to 128 Unicode scalar values, bounded UTF-8 size, local common
/// password blocklist). Replaces Identity's default validator, which counts UTF-16 code units and
/// imposes character classes. Nothing is trimmed, normalized or truncated, and candidate passwords
/// never leave the process.
/// </summary>
internal sealed class HarnessPasswordValidator : IPasswordValidator<HarnessAccount>
{
    internal const int MinimumScalars = 15;
    internal const int MaximumScalars = 128;
    // Four bytes per scalar: anything larger cannot satisfy the scalar bound.
    internal const int MaximumUtf8Bytes = MaximumScalars * 4;

    private static readonly Lazy<HashSet<string>> Blocklist = new(LoadBlocklist);

    public Task<IdentityResult> ValidateAsync(UserManager<HarnessAccount> manager, HarnessAccount user, string? password) =>
        Task.FromResult(Validate(password, user.Username));

    internal static IdentityResult Validate(string? password, string? username)
    {
        if (password is null) return Failed("password_required", "Enter a password.");
        if (!TryCountScalars(password, out var scalars))
            return Failed("password_malformed", "The password contains invalid Unicode.");
        if (scalars < MinimumScalars)
            return Failed("password_too_short", $"Use at least {MinimumScalars} characters.");
        if (scalars > MaximumScalars)
            return Failed("password_too_long", $"Use at most {MaximumScalars} characters.");
        var lowered = password.ToLowerInvariant();
        if (Blocklist.Value.Contains(lowered))
            return Failed("password_common", "This password is too common. Choose a less predictable one.");
        if (!string.IsNullOrEmpty(username) && string.Equals(lowered, username.ToLowerInvariant(), StringComparison.Ordinal))
            return Failed("password_matches_username", "The password cannot be your username.");
        return IdentityResult.Success;
    }

    internal static bool TryCountScalars(string password, out int scalars)
    {
        scalars = 0;
        for (var index = 0; index < password.Length; index++)
        {
            var character = password[index];
            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= password.Length || !char.IsLowSurrogate(password[index + 1])) return false;
                index++;
            }
            else if (char.IsLowSurrogate(character)) return false;
            scalars++;
        }
        return true;
    }

    private static IdentityResult Failed(string code, string description) =>
        IdentityResult.Failed(new IdentityError { Code = code, Description = description });

    private static HashSet<string> LoadBlocklist()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Harness.Server.Accounts.password-blocklist.txt")
            ?? throw new InvalidOperationException("The embedded password blocklist is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && line[0] != '#') set.Add(line);
        if (set.Count == 0) throw new InvalidOperationException("The embedded password blocklist is empty.");
        return set;
    }
}
