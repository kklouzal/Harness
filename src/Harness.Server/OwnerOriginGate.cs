using Microsoft.Extensions.Primitives;

// Host and browser-origin refusal for every owner /api route except the probes
// (docs/architecture.md#trust-boundaries). It stops DNS rebinding and cross-site requests before
// sessions are read, and refuses a request not on the configured scheme and port. It sits beside
// ApiProxyKeyGate; neither authenticates a person. Companion routes authenticate devices and carry
// no browser ambient authority, so they stay outside it.
internal sealed class OwnerOriginGate
{
    internal const string AllowedHostsKey = "ApiAccess:AllowedHosts";
    internal const string HostRefusedCode = "host_refused";
    internal const string CrossOriginRefusedCode = "cross_origin_refused";
    internal const string HostCheckUnavailableCode = "host_check_unavailable";
    internal const string HttpsRequiredCode = "https_required";
    internal const string ForwardedProtoHeader = "X-Forwarded-Proto";
    private const long ReportIntervalMilliseconds = 60_000;
    private static readonly string[] DefaultHosts = ["localhost", "127.0.0.1", "[::1]"];

    private readonly HashSet<string> _allowedHosts;
    private readonly IManagedHostnameSource _managedHostname;
    private readonly ILogger _logger;
    private readonly string _scheme;
    private readonly int _port;
    private long _unreported;
    private long _nextReportAt;

    internal OwnerOriginGate(IEnumerable<string> allowedHosts, IManagedHostnameSource managedHostname, ILogger logger, Uri? publicOrigin = null)
    {
        _scheme = publicOrigin?.Scheme ?? Uri.UriSchemeHttps;
        _port = publicOrigin?.Port ?? 443;
        _allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in DefaultHosts.Concat(allowedHosts)) _allowedHosts.Add(NormalizeHost(host));
        _managedHostname = managedHostname;
        _logger = logger;
    }

    internal static OwnerOriginGate FromConfiguration(
        IConfiguration configuration, IManagedHostnameSource managedHostname, ILogger logger)
    {
        var section = configuration.GetSection(AllowedHostsKey);
        var configured = section.Value is { Length: > 0 } list
            ? list.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            : section.GetChildren().Select(child => child.Value).OfType<string>();
        return new OwnerOriginGate(configured, managedHostname, logger, ReadPublicOrigin(configuration));
    }

    // Scheme and port of the one browser origin. HTTPS is required except on a loopback development origin.
    internal static Uri? ReadPublicOrigin(IConfiguration configuration)
    {
        var value = configuration[AccountAuthentication.PublicOriginSetting];
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) || origin.AbsolutePath != "/"
            || (origin.Scheme != Uri.UriSchemeHttps && !(origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)))
            throw new InvalidOperationException(
                $"Configuration '{AccountAuthentication.PublicOriginSetting}' must be an https origin, or http on a loopback address.");
        return origin;
    }

    internal static bool IsCovered(PathString path) =>
        path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
        && !ApiProxyKeyGate.IsExempt(path)
        && !ApiProxyKeyGate.IsCompanionRoute(path);

    internal async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!IsCovered(request.Path))
        {
            await next(context);
            return;
        }

        // Set by the proxy that passed ApiProxyKeyGate. A browser session never exists on another scheme,
        // except that the public root certificate stays reachable before anyone can trust HTTPS.
        if (!IsPublicTrustRoute(request.Path) && !string.Equals(request.Headers[ForwardedProtoHeader], _scheme, StringComparison.OrdinalIgnoreCase))
        {
            Report(context, HttpsRequiredCode);
            await RefuseAsync(context, StatusCodes.Status403Forbidden, HttpsRequiredCode, "Use the HTTPS address for Harness.");
            return;
        }
        // TLS ends at that proxy, so this connection is plain. Antiforgery and anything else asking whether the request is secure
        // need the scheme the proxy just vouched for: its key was checked before this gate, and only it can set the header.
        if (!IsPublicTrustRoute(request.Path)) request.Scheme = _scheme;

        var host = NormalizeHost(request.Host.Host);
        if (host.Length == 0 || !_allowedHosts.Contains(host))
        {
            var managed = await _managedHostname.GetAsync(context.RequestAborted);
            if (!managed.Known)
            {
                // Never host_refused: the hostname exists in the database, which is unreachable.
                await RefuseAsync(context, StatusCodes.Status503ServiceUnavailable, HostCheckUnavailableCode,
                    "The configured hostname could not be read yet. Use the LAN address or retry.");
                return;
            }
            if (host.Length == 0 || !string.Equals(host, managed.Hostname, StringComparison.OrdinalIgnoreCase))
            {
                Report(context, HostRefusedCode);
                await RefuseAsync(context, StatusCodes.Status403Forbidden, HostRefusedCode,
                    "This hostname is not allowed. Use the configured Harness address.");
                return;
            }
        }

        if ((IsUnsafe(request.Method) || IsDeviceRoute(request.Path)) && IsCrossSite(request, host))
        {
            Report(context, CrossOriginRefusedCode);
            await RefuseAsync(context, StatusCodes.Status403Forbidden, CrossOriginRefusedCode,
                "This request came from another site and was refused.");
            return;
        }
        await next(context);
    }

    private static bool IsPublicTrustRoute(PathString path) =>
        path.Equals("/api/https/ca-certificate", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnsafe(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method)
        || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    // Reads are covered here because the setup download carries a secret.
    private static bool IsDeviceRoute(PathString path) =>
        path.StartsWithSegments("/api/devices", StringComparison.OrdinalIgnoreCase);

    private bool IsCrossSite(HttpRequest request, string host)
    {
        var fetchSite = request.Headers["Sec-Fetch-Site"];
        if (fetchSite.Count > 0 && !IsSameOriginFetch(fetchSite)) return true;

        // Exact scheme, host and port. A request with neither header is a non-browser client; it still
        // needs a session and an antiforgery token, so this admission grants it nothing.
        var origin = request.Headers.Origin;
        if (origin.Count == 0) return false;
        if (origin.Count != 1 || !Uri.TryCreate(origin[0], UriKind.Absolute, out var parsed)) return true;
        return !string.Equals(parsed.Scheme, _scheme, StringComparison.OrdinalIgnoreCase)
            || parsed.Port != _port
            || !string.Equals(NormalizeHost(parsed.Host), host, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOriginFetch(StringValues value) =>
        value.Count == 1 && value[0] is "same-origin" or "none";

    internal static string NormalizeHost(string? host)
    {
        var value = (host ?? string.Empty).Trim();
        if (value.EndsWith('.')) value = value[..^1];
        return value.ToLowerInvariant();
    }

    private static Task RefuseAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsJsonAsync(new { error = message, code });
    }

    private void Report(HttpContext context, string code)
    {
        Interlocked.Increment(ref _unreported);
        var now = Environment.TickCount64;
        var due = Interlocked.Read(ref _nextReportAt);
        if (now < due || Interlocked.CompareExchange(ref _nextReportAt, now + ReportIntervalMilliseconds, due) != due)
            return;
        var count = Interlocked.Exchange(ref _unreported, 0);
        if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(
                "Refused {Count} owner API request(s) since the last report; latest {Code} {Method} {Path}.",
                count, code, context.Request.Method, context.Request.Path.Value);
    }
}

internal readonly record struct ManagedHostname(bool Known, string? Hostname);

// The managed HTTPS hostname as the origin gate sees it: persisted in PostgreSQL and held in
// memory, so a Kubernetes API outage can never produce host_refused.
internal interface IManagedHostnameSource
{
    ValueTask<ManagedHostname> GetAsync(CancellationToken cancellationToken);
}
