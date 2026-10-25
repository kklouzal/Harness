using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record HttpsAutomationSettings(
    bool Enabled,
    Uri ApiBaseUrl,
    string Namespace,
    string TokenPath,
    string CaCertificatePath,
    string PublicCaCertificatePath,
    string IngressClassName,
    string ExternalAddress)
{
    internal const int CertificateDurationDays = 825;
    internal const int CertificateRenewBeforeDays = 95;
    internal const string BootstrapIssuerName = "harness-selfsigned-bootstrap";
    internal const string CertificateAuthorityName = "harness-local-ca";
    internal const string CertificateAuthorityIssuerName = "harness-local-ca";
    internal const string CertificateAuthoritySecretName = "harness-local-ca";
    internal const string CertificateName = "harness-tls";
    internal const string CertificateSecretName = "harness-tls";
    internal const string IngressName = "harness";

    internal static HttpsAutomationSettings FromConfiguration(IConfiguration configuration)
    {
        var enabled = configuration.GetValue("HttpsAutomation:Enabled", false);
        var baseUrl = configuration["HttpsAutomation:ApiBaseUrl"]
            ?? "https://kubernetes.default.svc/";
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var apiBaseUrl)
            || apiBaseUrl.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(apiBaseUrl.UserInfo)
            || apiBaseUrl.AbsolutePath != "/"
            || !string.IsNullOrEmpty(apiBaseUrl.Query)
            || !string.IsNullOrEmpty(apiBaseUrl.Fragment))
        {
            throw new InvalidOperationException(
                "Configuration 'HttpsAutomation:ApiBaseUrl' must be an absolute HTTPS URL without credentials.");
        }

        var targetNamespace = configuration["HttpsAutomation:Namespace"] ?? "harness";
        var ingressClassName = configuration["HttpsAutomation:IngressClassName"] ?? "nginx";
        if (!IsDnsLabel(targetNamespace))
            throw new InvalidOperationException("Configuration 'HttpsAutomation:Namespace' is invalid.");
        if (!IsDnsSubdomain(ingressClassName))
            throw new InvalidOperationException("Configuration 'HttpsAutomation:IngressClassName' is invalid.");

        var tokenPath = configuration["HttpsAutomation:TokenPath"]
            ?? "/var/run/secrets/harness-kubernetes/token";
        var caCertificatePath = configuration["HttpsAutomation:CaCertificatePath"]
            ?? "/var/run/secrets/harness-kubernetes/ca.crt";
        var publicCaCertificatePath = configuration["HttpsAutomation:PublicCaCertificatePath"]
            ?? "/var/run/harness-ca/ca.crt";
        if (!Path.IsPathFullyQualified(tokenPath)
            || !Path.IsPathFullyQualified(caCertificatePath)
            || !Path.IsPathFullyQualified(publicCaCertificatePath))
            throw new InvalidOperationException("HTTPS automation credential paths must be absolute.");

        var externalAddress = configuration["HttpsAutomation:ExternalAddress"] ?? string.Empty;
        if (externalAddress.Length > 253 || externalAddress.Any(char.IsControl))
            throw new InvalidOperationException("Configuration 'HttpsAutomation:ExternalAddress' is invalid.");

        return new HttpsAutomationSettings(
            enabled,
            apiBaseUrl,
            targetNamespace,
            tokenPath,
            caCertificatePath,
            publicCaCertificatePath,
            ingressClassName,
            externalAddress);
    }

    private static bool IsDnsLabel(string value) =>
        value.Length is >= 1 and <= 63
        && Regex.IsMatch(value, "^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", RegexOptions.CultureInvariant);

    private static bool IsDnsSubdomain(string value) =>
        value.Length is >= 1 and <= 253
        && value.Split('.').All(IsDnsLabel);
}

internal sealed record HttpsAutomationStatus(
    bool Supported,
    bool Configured,
    string? Hostname,
    string State,
    string? Message,
    string? HttpsUrl,
    string? ExternalAddress,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    DateTimeOffset? RenewAt,
    bool CaCertificateAvailable,
    DateTimeOffset? CaNotAfter,
    int CertificateDurationDays,
    int CertificateRenewBeforeDays);

internal interface IHttpsAutomation
{
    Task<HttpsAutomationStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<HttpsAutomationStatus> ConfigureAsync(
        string hostname,
        CancellationToken cancellationToken = default);
    Task<HttpsAutomationStatus> DisableAsync(CancellationToken cancellationToken = default);
    Task<byte[]?> GetCaCertificateAsync(CancellationToken cancellationToken = default);
}

internal sealed class HttpsAutomationUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed class KubernetesHttpsAutomation(
    HttpsAutomationSettings settings,
    ILogger<KubernetesHttpsAutomation> logger) : IHttpsAutomation, IDisposable
{
    internal const int MaxApiResponseBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _clientLock = new();
    // This singleton owns the multi-resource configuration sequence in the
    // supported single-server deployment. Status reads remain independent.
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private HttpClient? _client;

    internal KubernetesHttpsAutomation(
        HttpsAutomationSettings settings,
        ILogger<KubernetesHttpsAutomation> logger,
        HttpClient client) : this(settings, logger) => _client = client;

    public async Task<HttpsAutomationStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        if (!settings.Enabled) return DisabledStatus(supported: false);

        try
        {
            using var certificate = await GetAsync(
                CertificatePath(HttpsAutomationSettings.CertificateName), cancellationToken);
            using var rootCertificate = await GetAsync(
                CertificatePath(HttpsAutomationSettings.CertificateAuthorityName), cancellationToken);
            if (certificate is null)
                return DisabledStatus(supported: true, rootCertificate?.RootElement);

            using var ingress = await GetAsync(
                IngressPath(HttpsAutomationSettings.IngressName), cancellationToken);
            return ReadStatus(
                certificate.RootElement,
                rootCertificate?.RootElement,
                ingress?.RootElement);
        }
        catch (Exception exception) when (IsExpectedFailure(exception, cancellationToken))
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not read Harness HTTPS automation state");
            throw new HttpsAutomationUnavailableException(
                "Automatic HTTPS status is temporarily unavailable.", exception);
        }
    }

    public async Task<HttpsAutomationStatus> ConfigureAsync(
        string hostname,
        CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        var normalizedHostname = NormalizeHostname(hostname);
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            await ApplyAsync(
                IssuerPath(HttpsAutomationSettings.BootstrapIssuerName),
                BootstrapIssuer(), cancellationToken);
            await ApplyAsync(
                CertificatePath(HttpsAutomationSettings.CertificateAuthorityName),
                CertificateAuthority(), cancellationToken);
            await ApplyAsync(
                IssuerPath(HttpsAutomationSettings.CertificateAuthorityIssuerName),
                CertificateAuthorityIssuer(), cancellationToken);
            await ApplyAsync(
                CertificatePath(HttpsAutomationSettings.CertificateName),
                ServerCertificate(normalizedHostname), cancellationToken);
            await ApplyAsync(
                IngressPath(HttpsAutomationSettings.IngressName),
                Ingress(normalizedHostname), cancellationToken);
            return await GetStatusAsync(cancellationToken);
        }
        catch (Exception exception) when (IsExpectedFailure(exception, cancellationToken))
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not configure Harness HTTPS for {Hostname}", normalizedHostname);
            throw new HttpsAutomationUnavailableException(
                "Automatic HTTPS was not fully reconciled. Refresh its status before retrying.",
                exception);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<HttpsAutomationStatus> DisableAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            await DeleteAsync(IngressPath(HttpsAutomationSettings.IngressName), cancellationToken);
            await DeleteAsync(CertificatePath(HttpsAutomationSettings.CertificateName), cancellationToken);
            return await GetStatusAsync(cancellationToken);
        }
        catch (Exception exception) when (IsExpectedFailure(exception, cancellationToken))
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not disable Harness HTTPS automation");
            throw new HttpsAutomationUnavailableException(
                "Automatic HTTPS could not be disabled. Refresh its status before retrying.", exception);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<byte[]?> GetCaCertificateAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        try
        {
            if (!File.Exists(settings.PublicCaCertificatePath)) return null;
            await using var stream = new FileStream(
                settings.PublicCaCertificatePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 16_384,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is < 100 or > 64_000)
                throw new InvalidDataException("The managed CA projection has an invalid size.");
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            ValidatePublicCaCertificate(bytes);
            return bytes;
        }
        catch (Exception exception) when (IsExpectedFailure(exception, cancellationToken))
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not read the Harness HTTPS certificate authority");
            throw new HttpsAutomationUnavailableException(
                "The Harness certificate authority is temporarily unavailable.", exception);
        }
    }

    internal static string NormalizeHostname(string hostname)
    {
        ArgumentNullException.ThrowIfNull(hostname);
        var value = hostname.Trim().TrimEnd('.');
        if (value.Length is < 1 or > 253 || value.Contains('*', StringComparison.Ordinal))
            throw new ArgumentException("Enter a DNS hostname without a scheme, port, path, or wildcard.", nameof(hostname));

        string ascii;
        try
        {
            ascii = new IdnMapping().GetAscii(value).ToLowerInvariant();
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException("Enter a valid DNS hostname.", nameof(hostname), exception);
        }

        if (Uri.CheckHostName(ascii) != UriHostNameType.Dns
            || ascii.Length > 253
            || ascii.Split('.').Any(label => label.Length is < 1 or > 63
                || !Regex.IsMatch(
                    label,
                    "^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$",
                    RegexOptions.CultureInvariant)))
        {
            throw new ArgumentException("Enter a valid DNS hostname without a scheme, port, path, or wildcard.", nameof(hostname));
        }
        return ascii;
    }

    internal static void ValidatePublicCaCertificate(byte[] certificate)
    {
        if (certificate.Length is < 100 or > 64_000)
            throw new InvalidDataException("The managed CA projection has an invalid size.");

        try
        {
            var pem = Encoding.ASCII.GetString(certificate);
            if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
                throw new InvalidDataException(
                    "The managed CA projection unexpectedly contains private key material.");

            using var parsed = X509Certificate2.CreateFromPem(pem);
            var constraints = parsed.Extensions
                .OfType<X509BasicConstraintsExtension>()
                .Take(2)
                .ToArray();
            if (constraints.Length != 1 || !constraints[0].CertificateAuthority)
                throw new InvalidDataException(
                    "The managed CA projection does not contain a certificate-authority certificate.");
        }
        catch (CryptographicException exception)
        {
            throw new InvalidDataException(
                "The managed CA projection does not contain a valid PEM certificate.", exception);
        }
    }

    internal object BootstrapIssuer() => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Issuer",
        metadata = Metadata(HttpsAutomationSettings.BootstrapIssuerName),
        spec = new { selfSigned = new { } }
    };

    internal object CertificateAuthority() => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Certificate",
        metadata = Metadata(HttpsAutomationSettings.CertificateAuthorityName),
        spec = new
        {
            isCA = true,
            commonName = "Harness Local CA",
            secretName = HttpsAutomationSettings.CertificateAuthoritySecretName,
            duration = "175200h",
            renewBefore = "2280h",
            revisionHistoryLimit = 1,
            privateKey = new { algorithm = "ECDSA", size = 256, rotationPolicy = "Never" },
            usages = new[] { "cert sign", "crl sign", "digital signature" },
            issuerRef = new
            {
                name = HttpsAutomationSettings.BootstrapIssuerName,
                kind = "Issuer",
                group = "cert-manager.io"
            }
        }
    };

    internal object CertificateAuthorityIssuer() => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Issuer",
        metadata = Metadata(HttpsAutomationSettings.CertificateAuthorityIssuerName),
        spec = new { ca = new { secretName = HttpsAutomationSettings.CertificateAuthoritySecretName } }
    };

    internal object ServerCertificate(string hostname) => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Certificate",
        metadata = Metadata(HttpsAutomationSettings.CertificateName),
        spec = new
        {
            secretName = HttpsAutomationSettings.CertificateSecretName,
            duration = $"{HttpsAutomationSettings.CertificateDurationDays * 24}h",
            renewBefore = $"{HttpsAutomationSettings.CertificateRenewBeforeDays * 24}h",
            revisionHistoryLimit = 1,
            dnsNames = new[] { hostname },
            privateKey = new { algorithm = "ECDSA", size = 256, rotationPolicy = "Always" },
            usages = new[] { "server auth", "digital signature" },
            issuerRef = new
            {
                name = HttpsAutomationSettings.CertificateAuthorityIssuerName,
                kind = "Issuer",
                group = "cert-manager.io"
            }
        }
    };

    internal object Ingress(string hostname) => new
    {
        apiVersion = "networking.k8s.io/v1",
        kind = "Ingress",
        metadata = new
        {
            name = HttpsAutomationSettings.IngressName,
            @namespace = settings.Namespace,
            labels = ManagedLabels(),
            annotations = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["nginx.ingress.kubernetes.io/proxy-body-size"] =
                    AttachmentLimits.MaxMultipartBytes.ToString(CultureInfo.InvariantCulture),
                ["nginx.ingress.kubernetes.io/proxy-buffering"] = "off",
                ["nginx.ingress.kubernetes.io/proxy-read-timeout"] = "75",
                ["nginx.ingress.kubernetes.io/ssl-redirect"] = "true"
            }
        },
        spec = new
        {
            ingressClassName = settings.IngressClassName,
            tls = new[]
            {
                new
                {
                    hosts = new[] { hostname },
                    secretName = HttpsAutomationSettings.CertificateSecretName
                }
            },
            rules = new[]
            {
                new
                {
                    host = hostname,
                    http = new
                    {
                        paths = new[]
                        {
                            new
                            {
                                path = "/",
                                pathType = "Prefix",
                                backend = new
                                {
                                    service = new
                                    {
                                        name = "harness-web",
                                        port = new { number = 80 }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    };

    private object Metadata(string name) => new
    {
        name,
        @namespace = settings.Namespace,
        labels = ManagedLabels()
    };

    private static Dictionary<string, string> ManagedLabels() => new(StringComparer.Ordinal)
    {
        ["app.kubernetes.io/name"] = "harness",
        ["app.kubernetes.io/component"] = "web",
        ["app.kubernetes.io/part-of"] = "harness",
        ["app.kubernetes.io/managed-by"] = "harness-server"
    };

    private HttpsAutomationStatus ReadStatus(
        JsonElement certificate,
        JsonElement? rootCertificate,
        JsonElement? ingress)
    {
        var hostname = TryGet(certificate, out var dnsName, "spec", "dnsNames", "0")
                ? ReadMetadataString(dnsName)
                : null;
        var ready = ReadReadyCondition(certificate, out var message);
        var caReady = rootCertificate is JsonElement root && ReadReadyCondition(root, out _);
        var routeReady = hostname is not null
            && ingress is JsonElement ingressValue
            && IngressMatchesHostname(ingressValue, hostname);
        if (ready && !routeReady) message = "The certificate is ready; the HTTPS route is reconciling.";
        return new HttpsAutomationStatus(
            Supported: true,
            Configured: !string.IsNullOrWhiteSpace(hostname),
            Hostname: hostname,
            State: ready && routeReady ? "ready" : "provisioning",
            Message: message,
            HttpsUrl: hostname is null ? null : $"https://{hostname}/",
            ExternalAddress: EmptyToNull(settings.ExternalAddress),
            NotBefore: ReadTimestamp(certificate, "status", "notBefore"),
            NotAfter: ReadTimestamp(certificate, "status", "notAfter"),
            RenewAt: ReadTimestamp(certificate, "status", "renewalTime"),
            CaCertificateAvailable: caReady && File.Exists(settings.PublicCaCertificatePath),
            CaNotAfter: rootCertificate is JsonElement rootValue
                ? ReadTimestamp(rootValue, "status", "notAfter")
                : null,
            CertificateDurationDays: HttpsAutomationSettings.CertificateDurationDays,
            CertificateRenewBeforeDays: HttpsAutomationSettings.CertificateRenewBeforeDays);
    }

    private HttpsAutomationStatus DisabledStatus(
        bool supported,
        JsonElement? rootCertificate = null)
    {
        var caReady = rootCertificate is JsonElement root && ReadReadyCondition(root, out _);
        return new(
            supported,
            Configured: false,
            Hostname: null,
            State: supported ? "disabled" : "unavailable",
            Message: supported
                ? null
                : "Automatic HTTPS is available only in a Kubernetes deployment configured for cert-manager.",
            HttpsUrl: null,
            ExternalAddress: EmptyToNull(settings.ExternalAddress),
            NotBefore: null,
            NotAfter: null,
            RenewAt: null,
            CaCertificateAvailable: caReady && File.Exists(settings.PublicCaCertificatePath),
            CaNotAfter: rootCertificate is JsonElement rootValue
                ? ReadTimestamp(rootValue, "status", "notAfter")
                : null,
            CertificateDurationDays: HttpsAutomationSettings.CertificateDurationDays,
            CertificateRenewBeforeDays: HttpsAutomationSettings.CertificateRenewBeforeDays);
    }

    private static bool ReadReadyCondition(JsonElement resource, out string? message)
    {
        message = null;
        long? currentGeneration = null;
        if (TryGet(resource, out var metadata, "metadata"))
        {
            if (metadata.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Kubernetes API returned invalid HTTPS resource metadata.");
            currentGeneration = ReadGeneration(metadata, "generation");
        }
        if (!TryGet(resource, out var conditions, "status", "conditions")
            || conditions.ValueKind == JsonValueKind.Null) return false;
        if (conditions.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Kubernetes API returned invalid HTTPS condition metadata.");
        foreach (var condition in conditions.EnumerateArray())
        {
            if (condition.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Kubernetes API returned invalid HTTPS condition metadata.");
            if (!TryGet(condition, out var type, "type")
                || ReadMetadataString(type) != "Ready") continue;
            var observedGeneration = ReadGeneration(condition, "observedGeneration");
            // cert-manager conditions belong to their observed spec generation.
            // Older controllers may omit this optional applicability metadata.
            if (currentGeneration is { } current && observedGeneration is { } observed
                && current != observed)
            {
                message = "The certificate status is reconciling.";
                return false;
            }
            if (TryGet(condition, out var conditionMessage, "message")
                && conditionMessage.ValueKind == JsonValueKind.String)
                message = Bound(ReadMetadataString(conditionMessage), 500);
            return TryGet(condition, out var status, "status") && ReadMetadataString(status) == "True";
        }
        return false;
    }

    private static bool IngressMatchesHostname(JsonElement ingress, string hostname) =>
        TryGet(ingress, out var ruleHost, "spec", "rules", "0", "host")
        && ReadMetadataString(ruleHost) == hostname
        && TryGet(ingress, out var tlsHost, "spec", "tls", "0", "hosts", "0")
        && ReadMetadataString(tlsHost) == hostname
        && TryGet(ingress, out var secretName, "spec", "tls", "0", "secretName")
        && ReadMetadataString(secretName) == HttpsAutomationSettings.CertificateSecretName;

    // Missing/null controller fields remain incomplete. A present value used as
    // text must not escape as an internal exception or become a readiness fact.
    private static string? ReadMetadataString(JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new InvalidDataException("Kubernetes API returned invalid HTTPS text metadata.");
        try { return value.GetString(); }
        catch (InvalidOperationException exception)
        {
            // JsonDocument can defer escaped-surrogate validation until GetString.
            throw new InvalidDataException("Kubernetes API returned invalid HTTPS text encoding.", exception);
        }
    }

    private static long? ReadGeneration(JsonElement owner, string property)
    {
        if (!owner.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var generation)
            || generation < 0)
            throw new InvalidDataException("Kubernetes API returned invalid HTTPS generation metadata.");
        return generation;
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement resource, params string[] path)
    {
        if (!TryGet(resource, out var value, path) || value.ValueKind != JsonValueKind.String)
            return null;
        return DateTimeOffset.TryParse(
            ReadMetadataString(value),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var timestamp)
                ? timestamp
                : null;
    }

    private static bool TryGet(JsonElement root, out JsonElement value, params string[] path)
    {
        value = root;
        foreach (var segment in path)
        {
            if (value.ValueKind == JsonValueKind.Array
                && int.TryParse(segment, CultureInfo.InvariantCulture, out var index))
            {
                if (index < 0 || index >= value.GetArrayLength()) return false;
                value = value[index];
                continue;
            }
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
                return false;
        }
        return true;
    }

    private async Task ApplyAsync(string path, object resource, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(resource, JsonOptions);
        using var request = await CreateRequestAsync(
            HttpMethod.Patch,
            $"{path}?fieldManager=harness-server&force=true",
            cancellationToken);
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/apply-patch+yaml");
        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
    }

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Get, path, cancellationToken);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
        return await ReadApiDocumentAsync(response.Content, cancellationToken);
    }

    private async Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Delete, path, cancellationToken);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        var token = (await File.ReadAllTextAsync(settings.TokenPath, cancellationToken)).Trim();
        if (token.Length is < 20 or > 32_768 || token.Any(char.IsControl))
            throw new InvalidDataException("The Kubernetes service-account token is invalid.");
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return await Client.SendAsync(request, timeout.Token);
    }

    private static async Task ThrowApiFailureAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var detail = string.Empty;
        try
        {
            using var document = await ReadApiDocumentAsync(
                response.Content, cancellationToken);
            if (TryGet(document.RootElement, out var message, "message")
                && message.ValueKind == JsonValueKind.String)
                detail = Bound(ReadMetadataString(message), 500) ?? string.Empty;
        }
        catch (Exception exception) when (
            exception is JsonException or InvalidOperationException or InvalidDataException or IOException)
        {
            // Kubernetes status details are optional diagnostics.
        }
        throw new HttpRequestException(
            $"Kubernetes API returned HTTP {(int)response.StatusCode}" +
            (detail.Length > 0 ? $": {detail}" : "."),
            null,
            response.StatusCode);
    }

    internal static async Task<JsonDocument> ReadApiDocumentAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Headers.ContentLength is long length
            && length > MaxApiResponseBytes)
            throw new InvalidDataException(
                $"Kubernetes API response exceeded the {MaxApiResponseBytes}-byte limit.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(
            stream,
            MaxApiResponseBytes,
            static () => new InvalidDataException(
                $"Kubernetes API response exceeded the {MaxApiResponseBytes}-byte limit."));
        var document = await JsonDocument.ParseAsync(
            bounded,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            },
            cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new InvalidDataException("Kubernetes API response must be a JSON object.");
        }
        return document;
    }

    private HttpClient Client
    {
        get
        {
            if (_client is not null) return _client;
            lock (_clientLock)
            {
                return _client ??= CreateClient();
            }
        }
    }

    private HttpClient CreateClient()
    {
        var trustedCa = X509Certificate2.CreateFromPem(
            File.ReadAllText(settings.CaCertificatePath));
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null
                || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
                || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return false;
            using var presented = new X509Certificate2(certificate);
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(trustedCa);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(presented);
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = settings.ApiBaseUrl,
            Timeout = Timeout.InfiniteTimeSpan,
            // SendAsync intentionally uses ResponseContentRead so its 15-second token
            // covers both headers and body. Bound that buffering before parsing, then keep
            // the stream wrapper as defense against alternate/internal content sources.
            MaxResponseContentBufferSize = MaxApiResponseBytes
        };
    }

    private string IssuerPath(string name) =>
        $"apis/cert-manager.io/v1/namespaces/{Uri.EscapeDataString(settings.Namespace)}/issuers/{Uri.EscapeDataString(name)}";

    private string CertificatePath(string name) =>
        $"apis/cert-manager.io/v1/namespaces/{Uri.EscapeDataString(settings.Namespace)}/certificates/{Uri.EscapeDataString(name)}";

    private string IngressPath(string name) =>
        $"apis/networking.k8s.io/v1/namespaces/{Uri.EscapeDataString(settings.Namespace)}/ingresses/{Uri.EscapeDataString(name)}";

    private void EnsureEnabled()
    {
        if (!settings.Enabled)
            throw new HttpsAutomationUnavailableException(
                "Automatic HTTPS is not available in this deployment.");
    }

    private static bool IsExpectedFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or IOException or InvalidDataException or JsonException or CryptographicException or FormatException
        || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static string? Bound(string? value, int maximumLength) => value is null
        ? null
        : TextBounds.Truncate(value, maximumLength);

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    public void Dispose()
    {
        lock (_clientLock)
        {
            _client?.Dispose();
            _client = null;
        }
    }
}

internal static class HttpsAutomationEndpoints
{
    internal static void MapHttpsAutomation(this WebApplication app)
    {
        app.MapGet("/api/https", GetStatusAsync);
        app.MapPut("/api/https", ConfigureAsync);
        app.MapDelete("/api/https", DisableAsync);
        app.MapGet("/api/https/ca-certificate", GetCaCertificateAsync);
    }

    private static async Task<IResult> GetStatusAsync(
        IHttpsAutomation automation,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await automation.GetStatusAsync(cancellationToken));
        }
        catch (HttpsAutomationUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ConfigureAsync(
        UpdateHttpsAutomationRequest request,
        IHttpsAutomation automation,
        CancellationToken cancellationToken)
    {
        string hostname;
        try
        {
            hostname = KubernetesHttpsAutomation.NormalizeHostname(request.Hostname);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }

        try
        {
            return Results.Ok(await automation.ConfigureAsync(hostname, cancellationToken));
        }
        catch (HttpsAutomationUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> DisableAsync(
        IHttpsAutomation automation,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await automation.DisableAsync(cancellationToken));
        }
        catch (HttpsAutomationUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> GetCaCertificateAsync(
        IHttpsAutomation automation,
        CancellationToken cancellationToken)
    {
        try
        {
            var certificate = await automation.GetCaCertificateAsync(cancellationToken);
            return certificate is null
                ? Results.Conflict(new { error = "The Harness certificate authority is not ready yet." })
                : Results.File(
                    certificate,
                    "application/x-pem-file",
                    "harness-local-ca.crt",
                    enableRangeProcessing: false);
        }
        catch (HttpsAutomationUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}

internal sealed record UpdateHttpsAutomationRequest(string Hostname);
