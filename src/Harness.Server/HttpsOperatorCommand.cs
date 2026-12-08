using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// <c>--configure-https --hostname &lt;name&gt; [--companion-hostname &lt;name&gt;]</c>: what <c>PUT /api/https</c> does, for an
/// instance nobody can sign in to yet. Signing in needs the HTTPS origin this sets up, so the installer runs it once in the
/// server container (its service account and database login), then restarts the server, which caches the hostname.
/// Never reachable through Settings or an agent tool.
/// </summary>
internal static class HttpsOperatorCommand
{
    internal const string Configure = "--configure-https";

    internal static bool Handles(string[] args) => args.Length > 0 && args[0] == Configure;

    internal static Task<int> RunAsync(string[] args) =>
        RunAsync(args, new ConfigurationBuilder().AddEnvironmentVariables().Build(), automation: null);

    internal static async Task<int> RunAsync(string[] args, IConfiguration configuration, IHttpsAutomation? automation)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length || args[index] is not ("--hostname" or "--companion-hostname"))
                return Usage($"Unexpected argument {args[index]}.");
            options[args[index]] = args[index + 1];
        }
        if (!options.TryGetValue("--hostname", out var requested)) return Usage("--hostname is required.");
        string hostname;
        var companion = CompanionHostnameUpdate.Unchanged;
        try
        {
            hostname = KubernetesHttpsAutomation.NormalizeHostname(requested);
            if (options.TryGetValue("--companion-hostname", out var companionName))
                companion = CompanionHostnameUpdate.Set(KubernetesHttpsAutomation.NormalizeHostname(companionName));
            if (companion.Hostname == hostname) throw new ArgumentException("The companion hostname must differ from the browser hostname.");
        }
        catch (ArgumentException failure) { return Usage(failure.Message); }
        if (HttpsAutomationEndpoints.PublicOriginMismatch(configuration, hostname) is { } mismatch)
        {
            await Console.Error.WriteLineAsync(mismatch);
            return 78;
        }

        automation ??= CreateAutomation(configuration);
        try
        {
            var status = await automation.ConfigureAsync(hostname, companion, CancellationToken.None);
            Console.WriteLine($"HTTPS hostname {status.Hostname ?? hostname} saved; certificate state: {status.State}.");
            await Console.Error.WriteLineAsync("Restart the server so it serves this hostname.");
            return 0;
        }
        catch (ArgumentException failure) { return Usage(failure.Message); }
        catch (HttpsAutomationUnavailableException failure)
        {
            await Console.Error.WriteLineAsync($"{failure.Message} {failure.InnerException?.Message}");
            return 69;
        }
    }

    private static KubernetesHttpsAutomation CreateAutomation(IConfiguration configuration)
    {
        var settings = HttpsAutomationSettings.FromConfiguration(configuration);
        return new KubernetesHttpsAutomation(settings, settings.CreateApiClient(),
            new CompanionInstanceStore(configuration, NullLogger<CompanionInstanceStore>.Instance), new CompanionTrustView(),
            TimeProvider.System, NullLogger<KubernetesHttpsAutomation>.Instance);
    }

    private static int Usage(string reason)
    {
        Console.Error.WriteLine(reason);
        Console.Error.WriteLine($"Usage: {Configure} --hostname <name> [--companion-hostname <name>]");
        return 64;
    }
}
