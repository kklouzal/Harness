using Microsoft.AspNetCore.Identity;

/// <summary>
/// Deployment-operator commands. Never reachable through Settings or an agent tool. They run in the
/// server image with its restricted database authority and print only the one-time link.
/// </summary>
internal static class AccountOperatorCommand
{
    internal const string Bootstrap = "--bootstrap-admin";
    internal const string Recover = "--recover-account";

    internal static bool Handles(string[] args) => args.Length > 0 && args[0] is Bootstrap or Recover;

    internal static Task<int> RunAsync(string[] args) =>
        RunAsync(args, new ConfigurationBuilder().AddEnvironmentVariables().Build());

    internal static async Task<int> RunAsync(string[] args, IConfiguration configuration)
    {
        var options = ParseOptions(args);
        var hasTarget = options.TryGetValue("--target", out var targetText);
        if (hasTarget && !Guid.TryParse(targetText, out _)) return Usage("--target takes an account ID (a UUID), as Settings → Accounts shows it on the account's row.");

        var links = new AccountLinks(configuration, new NoManagedHostname());
        // Before anything changes: a recovery revokes the old password and a bootstrap creates the account, and a link that
        // cannot then be printed leaves the operator locked out of the first and without the new account's ID for the second.
        try { await links.OriginAsync(CancellationToken.None); }
        catch (InvalidOperationException failure)
        {
            await Console.Error.WriteLineAsync(failure.Message);
            return 78;
        }
        var store = new AccountStore(configuration, new PasswordHasher<HarnessAccount>(), TimeProvider.System, new AccountAuthorityRegistry());
        InvitationIssued? issued;
        if (args[0] == Bootstrap)
        {
            if (!options.TryGetValue("--username", out var username)) return Usage("--username is required.");
            if (!AccountNames.IsValidUsername(username)) return Usage("A username has 3 to 64 letters, digits, dots, underscores or hyphens.");
            var display = options.GetValueOrDefault("--display-name");
            if (display is not null && !AccountNames.IsValidDisplayName(display)) return Usage($"A display name has 1 to {AccountNames.MaximumDisplayNameLength} characters.");
            issued = hasTarget
                ? await store.OperatorBootstrapAsync(Guid.Parse(targetText!), username, display, CancellationToken.None)
                : await store.OperatorBootstrapNewInstanceAsync(username, display ?? username, CancellationToken.None);
        }
        else
        {
            if (!hasTarget) return Usage("--target <account ID> is required.");
            issued = await store.OperatorRecoverAsync(Guid.Parse(targetText!), CancellationToken.None);
        }
        if (issued is null)
        {
            await Console.Error.WriteLineAsync("The target account does not exist or is not eligible for this operation. Without --target, bootstrap works only on an instance with no accounts.");
            return 2;
        }
        Console.WriteLine(await links.ActivationAsync(issued.Capability, CancellationToken.None));
        await Console.Error.WriteLineAsync($"This link works once and expires at {issued.ExpiresAt:O}.");
        return 0;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index + 1 < args.Length; index += 2) options[args[index]] = args[index + 1];
        return options;
    }

    // What was wrong first, then the forms: a bare usage line left the operator guessing which argument it refused.
    private static int Usage(string reason)
    {
        Console.Error.WriteLine(reason);
        Console.Error.WriteLine($"Usage: {Bootstrap} [--target <existing owner uuid>] --username <name> [--display-name <name>] | {Recover} --target <uuid>");
        return 64;
    }

    // The operator supplies Accounts:PublicOrigin; a command has no reason to read HTTPS automation state.
    private sealed class NoManagedHostname : IManagedHostnameSource
    {
        public ValueTask<ManagedHostname> GetAsync(CancellationToken cancellationToken) => ValueTask.FromResult(new ManagedHostname(true, null));
    }
}
