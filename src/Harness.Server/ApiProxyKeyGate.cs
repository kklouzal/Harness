using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// Admits API requests only from the web proxy (docs/architecture.md#trust-boundaries).
// Agent commands share the server Pod's network namespace (Kubernetes) or the deployment's
// network (Compose), so a TCP connection to the API is not proof of a trusted caller: the
// NGINX web proxy adds this deployment-wide key to every proxied /api request and the server
// rejects everything else. Only the probe endpoints are exempt; they read no owner data.
internal sealed partial class ApiProxyKeyGate
{
    internal const string ConfigurationKey = "ApiAccess:ProxyKey";
    internal const string HeaderName = "X-Harness-Proxy-Key";
    internal const int MinimumLength = 32;
    internal const int MaximumLength = 512;
    private const long ReportIntervalMilliseconds = 60_000;
    private static readonly string[] ExemptPaths = ["/api/health/live", "/api/health/ready"];

    private readonly byte[] _keyHash;
    private readonly ILogger _logger;
    private long _unreported;
    private long _nextReportAt;

    private ApiProxyKeyGate(byte[] keyHash, ILogger logger)
    {
        _keyHash = keyHash;
        _logger = logger;
    }

    // The key is an opaque value that NGINX also writes into its configuration, so the
    // accepted alphabet excludes quotes, '$', ';', backslashes, whitespace and control
    // characters (deploy/nginx-proxy-key.sh enforces the same rule). Never trimmed.
    internal static ApiProxyKeyGate FromConfiguration(IConfiguration configuration, ILogger logger)
    {
        var key = configuration[ConfigurationKey];
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException(
                $"Required configuration '{ConfigurationKey}' is missing or empty. Set it to the web proxy key " +
                "(the same value NGINX receives as HARNESS_PROXY_KEY; see docs/configuration.md).");
        if (!KeyPattern().IsMatch(key))
            throw new InvalidOperationException(
                $"Configuration '{ConfigurationKey}' must be {MinimumLength}-{MaximumLength} characters of " +
                "A-Z, a-z, 0-9, '+', '/', '=', '_' or '-'.");
        return new(SHA256.HashData(Encoding.ASCII.GetBytes(key)), logger);
    }

    internal static bool IsExempt(PathString path)
    {
        foreach (var exempt in ExemptPaths)
            if (string.Equals(path.Value, exempt, StringComparison.Ordinal)) return true;
        return false;
    }

    // Exactly one header value whose SHA-256 equals the key's. Comparing fixed-length digests
    // with FixedTimeEquals keeps the comparison time independent of the key's content and length.
    internal bool Admits(HttpRequest request)
    {
        if (IsExempt(request.Path)) return true;
        var values = request.Headers[HeaderName];
        if (values.Count != 1 || values[0] is not { Length: > 0 and <= MaximumLength } value) return false;
        Span<byte> bytes = stackalloc byte[MaximumLength * 3];
        var length = Encoding.UTF8.GetBytes(value, bytes);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes[..length], hash);
        return CryptographicOperations.FixedTimeEquals(hash, _keyHash);
    }

    internal Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (Admits(context.Request)) return next(context);
        Report(context);
        return ApiErrors.WriteAsync(context.Response, StatusCodes.Status403Forbidden,
            "This request did not come through the Harness web proxy.");
    }

    // A rejected request is either a misconfigured proxy or something on the server's network
    // (such as an agent command) calling the API directly. Report it, at most once a minute.
    private void Report(HttpContext context)
    {
        Interlocked.Increment(ref _unreported);
        var now = Environment.TickCount64;
        var due = Interlocked.Read(ref _nextReportAt);
        if (now < due || Interlocked.CompareExchange(ref _nextReportAt, now + ReportIntervalMilliseconds, due) != due)
            return;
        var count = Interlocked.Exchange(ref _unreported, 0);
        if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(
                "Rejected {Count} API request(s) without a valid web proxy key since the last report; latest {Method} {Path} from {RemoteAddress}.",
                count, context.Request.Method, context.Request.Path.Value, context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
    }

    [GeneratedRegex(@"\A[A-Za-z0-9+/=_-]{32,512}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
