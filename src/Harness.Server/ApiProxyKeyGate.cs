using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// Admits API requests only from the proxy that owns their route family
// (docs/architecture.md#trust-boundaries). Agent commands share the server Pod's network
// namespace (Kubernetes) or the deployment's network (Compose), so a TCP connection to the API
// is not proof of a trusted caller. The NGINX web proxy adds the owner key to every proxied /api
// request; the companion proxy adds the companion key to /api/companion/* and nothing else. The
// two families are exclusive: neither key admits the other's routes. Only the probe endpoints
// are exempt; they read no owner data.
//
// A forwarded device certificate is public data, so this gate plus NGINX replacing the identity
// headers are the entire defense against impersonating a device: only code behind the companion
// family may read those headers (CompanionClientAuthenticator).
internal sealed partial class ApiProxyKeyGate
{
    internal const string ConfigurationKey = "ApiAccess:ProxyKey";
    internal const string HeaderName = "X-Harness-Proxy-Key";
    internal const string CompanionConfigurationKey = "ApiAccess:CompanionProxyKey";
    internal const string CompanionHeaderName = "X-Harness-Companion-Proxy-Key";
    internal const string CompanionFamily = "/api/companion";
    internal const string VoiceDeviceAudioFamily = "/api/voice-device-audio";
    internal const int MinimumLength = 32;
    internal const int MaximumLength = 512;
    private static readonly string[] ExemptPaths = ["/api/health/live", "/api/health/ready"];

    private readonly byte[] _keyHash;
    private readonly byte[]? _companionKeyHash;
    private readonly ILogger _logger;
    private readonly RefusalReport _report = new();

    private ApiProxyKeyGate(byte[] keyHash, byte[]? companionKeyHash, ILogger logger)
    {
        _keyHash = keyHash;
        _companionKeyHash = companionKeyHash;
        _logger = logger;
    }

    // Each key is an opaque value that NGINX also writes into its configuration, so the
    // accepted alphabet excludes quotes, '$', ';', backslashes, whitespace and control
    // characters (deploy/nginx-proxy-key.sh enforces the same rule). Never trimmed.
    // The companion key is optional: without it no request can reach the companion family,
    // which is the state of every deployment without a companion proxy (Compose).
    internal static ApiProxyKeyGate FromConfiguration(IConfiguration configuration, ILogger logger)
    {
        var key = configuration[ConfigurationKey];
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException(
                $"Required configuration '{ConfigurationKey}' is missing or empty. Set it to the web proxy key " +
                "(the same value NGINX receives as HARNESS_PROXY_KEY; see docs/configuration.md).");
        RequireSafe(ConfigurationKey, key);

        var companionKey = configuration[CompanionConfigurationKey];
        if (string.IsNullOrEmpty(companionKey))
            return new(SHA256.HashData(Encoding.ASCII.GetBytes(key)), null, logger);
        RequireSafe(CompanionConfigurationKey, companionKey);
        if (string.Equals(key, companionKey, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Configuration '{CompanionConfigurationKey}' must differ from '{ConfigurationKey}': the route families are exclusive.");
        return new(
            SHA256.HashData(Encoding.ASCII.GetBytes(key)),
            SHA256.HashData(Encoding.ASCII.GetBytes(companionKey)),
            logger);
    }

    private static void RequireSafe(string name, string key)
    {
        if (!KeyPattern().IsMatch(key))
            throw new InvalidOperationException(
                $"Configuration '{name}' must be {MinimumLength}-{MaximumLength} characters of " +
                "A-Z, a-z, 0-9, '+', '/', '=', '_' or '-'.");
    }

    internal static bool IsExempt(PathString path)
    {
        foreach (var exempt in ExemptPaths)
            if (string.Equals(path.Value, exempt, StringComparison.Ordinal)) return true;
        return false;
    }

    // Classifies the decoded path case-insensitively, because ASP.NET route matching is
    // case-insensitive: /api/Companion/connect reaches the same endpoint.
    internal static bool IsCompanionRoute(PathString path)
    {
        var value = path.Value;
        if (value is null || !value.StartsWith(CompanionFamily, StringComparison.OrdinalIgnoreCase)) return false;
        return value.Length == CompanionFamily.Length || value[CompanionFamily.Length] == '/';
    }

    internal static string? PathForLog(PathString path) =>
        path.StartsWithSegments(VoiceDeviceAudioFamily, StringComparison.OrdinalIgnoreCase)
            ? VoiceDeviceAudioFamily + "/[redacted]"
            : path.Value;

    internal bool Admits(HttpRequest request)
    {
        if (IsExempt(request.Path)) return true;
        return IsCompanionRoute(request.Path)
            ? _companionKeyHash is not null && Matches(request, CompanionHeaderName, _companionKeyHash)
            : Matches(request, HeaderName, _keyHash);
    }

    // Exactly one header value whose SHA-256 equals the key's. Comparing fixed-length digests
    // with FixedTimeEquals keeps the comparison time independent of the key's content and length.
    private static bool Matches(HttpRequest request, string headerName, byte[] keyHash)
    {
        var values = request.Headers[headerName];
        if (values.Count != 1 || values[0] is not { Length: > 0 and <= MaximumLength } value) return false;
        Span<byte> bytes = stackalloc byte[MaximumLength * 3];
        var length = Encoding.UTF8.GetBytes(value, bytes);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes[..length], hash);
        return CryptographicOperations.FixedTimeEquals(hash, keyHash);
    }

    internal Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (Admits(context.Request)) return next(context);
        Report(context);
        return ApiErrors.WriteAsync(context.Response, StatusCodes.Status403Forbidden,
            IsCompanionRoute(context.Request.Path)
                ? "This request did not come through the Harness companion proxy."
                : "This request did not come through the Harness web proxy.");
    }

    // A rejected request is either a misconfigured proxy or something on the server's network
    // (such as an agent command) calling the API directly. Report it, at most once a minute.
    private void Report(HttpContext context)
    {
        if (!_report.Take(out var count)) return;
        if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(
                "Rejected {Count} API request(s) without a valid proxy key since the last report; latest {Method} {Path} from {RemoteAddress}.",
                count, context.Request.Method, PathForLog(context.Request.Path), context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
    }

    [GeneratedRegex(@"\A[A-Za-z0-9+/=_-]{32,512}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}

/// <summary>Counts refusals and lets one report through at most once a minute, with the count since the last.</summary>
internal sealed class RefusalReport
{
    private const long IntervalMilliseconds = 60_000;
    private long _unreported;
    private long _nextAt;

    internal bool Take(out long count)
    {
        Interlocked.Increment(ref _unreported);
        var now = Environment.TickCount64;
        var due = Interlocked.Read(ref _nextAt);
        if (now < due || Interlocked.CompareExchange(ref _nextAt, now + IntervalMilliseconds, due) != due)
        {
            count = 0;
            return false;
        }
        count = Interlocked.Exchange(ref _unreported, 0);
        return true;
    }
}
