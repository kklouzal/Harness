using System.Globalization;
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
    string ExternalAddress,
    string CompanionExternalAddress = "",
    string PublicDeviceCaCertificatePath = "/var/run/harness-device-ca/ca.crt",
    bool ManageIngress = true)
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
    internal const string DeviceCaName = "harness-device-ca";
    internal const string DeviceCaSecretName = "harness-device-ca";
    internal const string DeviceIssuerName = "harness-device-issuer";
    internal const string CompanionCertificateName = "harness-companion-tls";
    internal const string CompanionCertificateSecretName = "harness-companion-tls";
    internal const string DeviceCaDuration = "8760h";
    internal const string DeviceCaRenewBefore = "2160h";
    // How long a changed companion hostname keeps the old name on the leaf (section 8.2).
    internal static readonly TimeSpan CompanionHostnameOverlap = TimeSpan.FromDays(30);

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
        var companionExternalAddress = configuration["HttpsAutomation:CompanionExternalAddress"] ?? string.Empty;
        if (companionExternalAddress.Length > 253 || companionExternalAddress.Any(char.IsControl))
            throw new InvalidOperationException("Configuration 'HttpsAutomation:CompanionExternalAddress' is invalid.");
        var publicDeviceCaCertificatePath = configuration["HttpsAutomation:PublicDeviceCaCertificatePath"]
            ?? "/var/run/harness-device-ca/ca.crt";
        if (!Path.IsPathFullyQualified(publicDeviceCaCertificatePath))
            throw new InvalidOperationException("HTTPS automation credential paths must be absolute.");

        return new HttpsAutomationSettings(
            enabled,
            apiBaseUrl,
            targetNamespace,
            tokenPath,
            caCertificatePath,
            publicCaCertificatePath,
            ingressClassName,
            externalAddress,
            companionExternalAddress,
            publicDeviceCaCertificatePath,
            configuration.GetValue("HttpsAutomation:ManageIngress", true));
    }

    internal KubernetesApiClient CreateApiClient(HttpClient? client = null) =>
        new(ApiBaseUrl, TokenPath, CaCertificatePath, "harness-server", client);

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
    int CertificateRenewBeforeDays,
    HttpsCompanionStatus? Companion = null,
    HttpsTrustStatus? Trust = null);

// The companion endpoint: its DNS name, the address that name's record must point to, and whether
// the proxy has visibly loaded the current certificate.
internal sealed record HttpsCompanionStatus(
    string? Hostname,
    string? PreviousHostname,
    string? Url,
    string State,
    string? Message,
    string? ExternalAddress,
    DateTimeOffset? NotAfter,
    bool DeviceCaReady,
    DateTimeOffset? DeviceCaNotAfter,
    bool ProxyCertificateStale);

internal sealed record HttpsTrustStatus(
    int Generation,
    string Phase,
    int? TransitionGeneration,
    DateTimeOffset? TransitionStartedAt,
    DateTimeOffset? TransitionCutoverAt,
    string? Failure,
    string? RotatorFailure,
    DateTimeOffset? RotatorLastRunAt,
    DateTimeOffset? RootNotAfter,
    bool RootExpiryWarning,
    IReadOnlyList<int> DownloadableGenerations);

// PUT /api/https's companion field: omitted keeps it, so an older page saving only the browser
// hostname cannot remove it; explicit null clears it.
internal readonly record struct CompanionHostnameUpdate(bool Specified, string? Hostname)
{
    internal static CompanionHostnameUpdate Unchanged => default;
    internal static CompanionHostnameUpdate Clear => new(true, null);
    internal static CompanionHostnameUpdate Set(string hostname) => new(true, hostname);
}

internal interface IHttpsAutomation
{
    Task<HttpsAutomationStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<HttpsAutomationStatus> ConfigureAsync(
        string hostname,
        CompanionHostnameUpdate companion,
        CancellationToken cancellationToken = default);
    Task<HttpsAutomationStatus> DisableAsync(CancellationToken cancellationToken = default);
    Task<byte[]?> GetCaCertificateAsync(int? generation = null, CancellationToken cancellationToken = default);
}

internal sealed class HttpsAutomationUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed class KubernetesHttpsAutomation(
    HttpsAutomationSettings settings,
    KubernetesApiClient api,
    IHttpsAutomationState state,
    CompanionTrustView trust,
    TimeProvider time,
    ILogger<KubernetesHttpsAutomation> logger) : IHttpsAutomation
{
    internal static readonly TimeSpan RootExpiryWarningWindow = TimeSpan.FromDays(730);
    private static readonly TimeSpan ProxyReloadGrace = TimeSpan.FromMinutes(10);
    // This singleton owns the multi-resource configuration sequence in the
    // supported single-server deployment. Status reads remain independent.
    private readonly SemaphoreSlim _mutationGate = new(1, 1);

    public async Task<HttpsAutomationStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        if (!settings.Enabled) return DisabledStatus(supported: false);

        try
        {
            var instance = await state.GetInstanceAsync(cancellationToken);
            using var certificate = await api.GetAsync(
                CertificatePath(HttpsAutomationSettings.CertificateName), cancellationToken);
            // Generation 1 is a Certificate. A later root is its Secret and its bundle entry.
            using var rootCertificate = instance.TrustGeneration == 1
                ? await api.GetAsync(CertificatePath(HttpsAutomationSettings.CertificateAuthorityName), cancellationToken)
                : null;
            var companion = await ReadCompanionStatusAsync(instance, cancellationToken);
            var trustStatus = ReadTrustStatus(instance, rootCertificate?.RootElement);
            if (certificate is null)
                return DisabledStatus(supported: true, rootCertificate?.RootElement) with { Companion = companion, Trust = trustStatus };

            using var ingress = settings.ManageIngress
                ? await api.GetAsync(IngressPath(HttpsAutomationSettings.IngressName), cancellationToken)
                : null;
            return ReadStatus(
                certificate.RootElement,
                rootCertificate?.RootElement,
                ingress?.RootElement) with
            { Companion = companion, Trust = trustStatus };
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
        CompanionHostnameUpdate companion,
        CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        var normalizedHostname = NormalizeHostname(hostname);
        var normalizedCompanion = companion.Hostname is null ? companion : CompanionHostnameUpdate.Set(NormalizeHostname(companion.Hostname));
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var instance = await state.GetInstanceAsync(cancellationToken);
            // Against the name it will have, so saving only the browser hostname cannot collide either.
            if ((normalizedCompanion.Specified ? normalizedCompanion.Hostname : instance.CompanionHostname) == normalizedHostname)
                throw new ArgumentException("The companion hostname must differ from the browser hostname: only the proxy behind its address has a client-certificate listener.", nameof(companion));
            var generation = instance.TrustGeneration;
            // Generation 1 is the only one the server may create. After a cutover a PUT must not
            // recreate a superseded root, and the admission policy would refuse any later one.
            if (generation == 1)
            {
                await api.ApplyAsync(
                    IssuerPath(HttpsAutomationSettings.BootstrapIssuerName),
                    BootstrapIssuer(), cancellationToken);
                await api.ApplyAsync(
                    CertificatePath(HttpsAutomationSettings.CertificateAuthorityName),
                    CertificateAuthority(), cancellationToken);
                await api.ApplyAsync(
                    IssuerPath(HttpsAutomationSettings.CertificateAuthorityIssuerName),
                    CertificateAuthorityIssuer(), cancellationToken);
                await api.ApplyAsync(
                    CertificatePath(HttpsAutomationSettings.DeviceCaName),
                    DeviceCertificateAuthority(), cancellationToken);
                await api.ApplyAsync(
                    IssuerPath(HttpsAutomationSettings.DeviceIssuerName),
                    DeviceIssuer(), cancellationToken);
            }
            await api.ApplyAsync(
                CertificatePath(HttpsAutomationSettings.CertificateName),
                ServerCertificate(normalizedHostname, generation), cancellationToken);
            await ApplyCompanionHostnameAsync(instance, normalizedCompanion, generation, cancellationToken);
            if (settings.ManageIngress)
                await api.ApplyAsync(
                    IngressPath(HttpsAutomationSettings.IngressName),
                    Ingress(normalizedHostname), cancellationToken);
            await state.SetManagedHostnameAsync(normalizedHostname, cancellationToken);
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

    // Omitted keeps the name and refreshes the leaf's issuer; a change puts both names on the leaf
    // until every active device has moved or the overlap ends (section 8.2).
    private async Task ApplyCompanionHostnameAsync(
        CompanionInstance instance, CompanionHostnameUpdate update, int generation, CancellationToken cancellationToken)
    {
        var current = instance.CompanionHostname;
        var previous = instance.CompanionPreviousHostname;
        var changedAt = instance.CompanionHostnameChangedAt;
        if (update.Specified)
        {
            if (update.Hostname is null)
            {
                await api.DeleteAsync(CertificatePath(HttpsAutomationSettings.CompanionCertificateName), cancellationToken);
                await state.SetCompanionHostnameAsync(null, null, null, cancellationToken);
                return;
            }
            if (update.Hostname == previous)
            {
                // Moving back onto the name devices are still acknowledged on.
                previous = current;
                changedAt = time.GetUtcNow();
                current = update.Hostname;
            }
            else if (update.Hostname != current)
            {
                previous = current;
                changedAt = current is null ? null : time.GetUtcNow();
                current = update.Hostname;
            }
        }
        if (current is null) return;
        await api.ApplyAsync(
            CertificatePath(HttpsAutomationSettings.CompanionCertificateName),
            CompanionCertificate(CompanionLeafNames(current, previous), generation), cancellationToken);
        if (current != instance.CompanionHostname || previous != instance.CompanionPreviousHostname)
            await state.SetCompanionHostnameAsync(current, previous, changedAt, cancellationToken);
    }

    private static string[] CompanionLeafNames(string current, string? previous) =>
        previous is null ? [current] : [current, previous];

    public async Task<HttpsAutomationStatus> DisableAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            // The roots and the device CA stay, for trust continuity.
            if (settings.ManageIngress)
                await api.DeleteAsync(IngressPath(HttpsAutomationSettings.IngressName), cancellationToken);
            await api.DeleteAsync(CertificatePath(HttpsAutomationSettings.CertificateName), cancellationToken);
            await api.DeleteAsync(CertificatePath(HttpsAutomationSettings.CompanionCertificateName), cancellationToken);
            await state.SetManagedHostnameAsync(null, cancellationToken);
            await state.SetCompanionHostnameAsync(null, null, null, cancellationToken);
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

    // Serves the bundle's roots once it exists; the projected root covers the time before that.
    public async Task<byte[]?> GetCaCertificateAsync(
        int? generation = null,
        CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if (trust.Document is { } document)
        {
            var selected = document.Generation(generation ?? document.ActiveGeneration);
            if (selected is null) return null;
            var bytes = Encoding.ASCII.GetBytes(selected.RootPem);
            ValidatePublicCaCertificate(bytes);
            return bytes;
        }
        if (generation is not (null or 1)) return null;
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

    // The leaf Certificates' cert-manager revision and Ready state, for the cutover reconciler.
    internal async Task<(long? Revision, bool Ready, bool Exists)> ReadLeafAsync(string certificateName, CancellationToken cancellationToken)
    {
        using var certificate = await api.GetAsync(CertificatePath(certificateName), cancellationToken);
        if (certificate is null) return (null, false, false);
        long? revision = TryGet(certificate.RootElement, out var value, "status", "revision")
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
        return (revision, ReadReadyCondition(certificate.RootElement, out _), true);
    }

    // Moves both existing leaf Certificates onto a root generation; the Secrets keep their names, so
    // serving software only reloads. Used for cutover and for restoring after a blocked one.
    internal async Task ApplyLeafIssuersAsync(int generation, CancellationToken cancellationToken)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var instance = await state.GetInstanceAsync(cancellationToken);
            if (instance.ManagedHostname is { } hostname)
                await api.ApplyAsync(CertificatePath(HttpsAutomationSettings.CertificateName),
                    ServerCertificate(hostname, generation), cancellationToken);
            if (instance.CompanionHostname is { } companion)
                await api.ApplyAsync(CertificatePath(HttpsAutomationSettings.CompanionCertificateName),
                    CompanionCertificate(CompanionLeafNames(companion, instance.CompanionPreviousHostname), generation), cancellationToken);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    // Section 8.2 step 3: the old name leaves the certificate once nothing needs it.
    internal async Task RemovePreviousCompanionHostnameAsync(CancellationToken cancellationToken)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var instance = await state.GetInstanceAsync(cancellationToken);
            if (instance.CompanionHostname is not { } current || instance.CompanionPreviousHostname is null) return;
            await api.ApplyAsync(CertificatePath(HttpsAutomationSettings.CompanionCertificateName),
                CompanionCertificate([current], instance.TrustGeneration), cancellationToken);
            await state.SetCompanionHostnameAsync(current, null, null, cancellationToken);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<HttpsCompanionStatus> ReadCompanionStatusAsync(CompanionInstance instance, CancellationToken cancellationToken)
    {
        using var deviceCa = await api.GetAsync(CertificatePath(
            instance.TrustGeneration == 1 ? HttpsAutomationSettings.DeviceCaName : $"{HttpsAutomationSettings.DeviceCaName}-g{instance.TrustGeneration}"), cancellationToken);
        var deviceCaReady = deviceCa is not null && ReadReadyCondition(deviceCa.RootElement, out _);
        var deviceCaNotAfter = deviceCa is null ? null : ReadTimestamp(deviceCa.RootElement, "status", "notAfter");
        var externalAddress = EmptyToNull(settings.CompanionExternalAddress);
        if (instance.CompanionHostname is null)
            return new HttpsCompanionStatus(null, null, null, "disabled", null, externalAddress, null, deviceCaReady, deviceCaNotAfter, false);
        using var certificate = await api.GetAsync(CertificatePath(HttpsAutomationSettings.CompanionCertificateName), cancellationToken);
        string? message = null;
        var ready = certificate is not null && ReadReadyCondition(certificate.RootElement, out message);
        var notAfter = certificate is null ? null : ReadTimestamp(certificate.RootElement, "status", "notAfter");
        var notBefore = certificate is null ? null : ReadTimestamp(certificate.RootElement, "status", "notBefore");
        var stale = false;
        if (notAfter is { } expected && notBefore is { } issued && time.GetUtcNow() - issued > ProxyReloadGrace)
            stale = await state.CountDevicesBehindCompanionCertificateAsync(expected, cancellationToken) > 0;
        return new HttpsCompanionStatus(
            instance.CompanionHostname, instance.CompanionPreviousHostname, instance.CompanionUrl,
            ready ? "ready" : "provisioning", message, externalAddress, notAfter, deviceCaReady, deviceCaNotAfter, stale);
    }

    private DateTimeOffset? RootNotAfter(JsonElement? rootCertificate)
    {
        if (trust.Document is { } document)
        {
            using var root = X509Certificate2.CreateFromPem(document.Active.RootPem);
            return new DateTimeOffset(root.NotAfter.ToUniversalTime());
        }
        return rootCertificate is JsonElement value ? ReadTimestamp(value, "status", "notAfter") : null;
    }

    // Once the bundle exists it is what the download route serves, for every generation.
    private bool CaCertificateAvailable(JsonElement? rootCertificate) =>
        trust.Document is not null
        || (rootCertificate is JsonElement root && ReadReadyCondition(root, out _) && File.Exists(settings.PublicCaCertificatePath));

    private HttpsTrustStatus ReadTrustStatus(CompanionInstance instance, JsonElement? rootCertificate)
    {
        var document = trust.Document;
        var rootNotAfter = RootNotAfter(rootCertificate);
        var phase = document?.Phase ?? instance.TransitionPhase;
        var warning = phase == "stable" && rootNotAfter is { } notAfter && notAfter - time.GetUtcNow() <= RootExpiryWarningWindow;
        return new HttpsTrustStatus(
            document?.ActiveGeneration ?? instance.TrustGeneration,
            phase,
            document?.TransitionGeneration ?? instance.TransitionGeneration,
            document?.StartedAt ?? instance.TransitionStartedAt,
            document?.CutoverAt ?? instance.TransitionCutoverAt,
            document?.Failure ?? instance.TransitionFailure,
            document?.Rotator?.Failure,
            document?.Rotator?.LastRunAt,
            rootNotAfter,
            warning,
            document?.Generations.Select(item => item.Generation).ToArray() ?? []);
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

    internal object DeviceCertificateAuthority() => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Certificate",
        metadata = Metadata(HttpsAutomationSettings.DeviceCaName),
        spec = new
        {
            isCA = true,
            commonName = "Harness Device CA",
            secretName = HttpsAutomationSettings.DeviceCaSecretName,
            duration = HttpsAutomationSettings.DeviceCaDuration,
            renewBefore = HttpsAutomationSettings.DeviceCaRenewBefore,
            revisionHistoryLimit = 1,
            privateKey = new { algorithm = "ECDSA", size = 256, rotationPolicy = "Never" },
            usages = new[] { "cert sign", "crl sign", "digital signature" },
            issuerRef = new
            {
                name = HttpsAutomationSettings.CertificateAuthorityIssuerName,
                kind = "Issuer",
                group = "cert-manager.io"
            }
        }
    };

    internal object DeviceIssuer() => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Issuer",
        metadata = Metadata(HttpsAutomationSettings.DeviceIssuerName),
        spec = new { ca = new { secretName = HttpsAutomationSettings.DeviceCaSecretName } }
    };

    internal object ServerCertificate(string hostname, int generation = 1) => LeafCertificate(
        HttpsAutomationSettings.CertificateName, HttpsAutomationSettings.CertificateSecretName, [hostname], generation);

    // Same lifecycle as harness-tls. Its Secret is mounted only by harness-companion-proxy.
    internal object CompanionCertificate(string[] hostnames, int generation = 1) => LeafCertificate(
        HttpsAutomationSettings.CompanionCertificateName, HttpsAutomationSettings.CompanionCertificateSecretName, hostnames, generation);

    private object LeafCertificate(string name, string secretName, string[] hostnames, int generation) => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Certificate",
        metadata = Metadata(name),
        spec = new
        {
            secretName,
            duration = $"{HttpsAutomationSettings.CertificateDurationDays * 24}h",
            renewBefore = $"{HttpsAutomationSettings.CertificateRenewBeforeDays * 24}h",
            revisionHistoryLimit = 1,
            dnsNames = hostnames,
            privateKey = new { algorithm = "ECDSA", size = 256, rotationPolicy = "Always" },
            usages = new[] { "server auth", "digital signature" },
            issuerRef = new
            {
                name = CompanionTrustView.RootIssuerName(generation),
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
                ["nginx.ingress.kubernetes.io/proxy-request-buffering"] = "off",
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
        var routeReady = hostname is not null
            && (!settings.ManageIngress
                || (ingress is JsonElement ingressValue && IngressMatchesHostname(ingressValue, hostname)));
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
            CaCertificateAvailable: CaCertificateAvailable(rootCertificate),
            CaNotAfter: RootNotAfter(rootCertificate),
            CertificateDurationDays: HttpsAutomationSettings.CertificateDurationDays,
            CertificateRenewBeforeDays: HttpsAutomationSettings.CertificateRenewBeforeDays);
    }

    private HttpsAutomationStatus DisabledStatus(
        bool supported,
        JsonElement? rootCertificate = null)
    {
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
            CaCertificateAvailable: CaCertificateAvailable(rootCertificate),
            CaNotAfter: RootNotAfter(rootCertificate),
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
        // The hostnames and generation are read from the database first, so an outage reaches here too.
        exception is HttpRequestException or IOException or InvalidDataException or JsonException or CryptographicException or FormatException or System.Data.Common.DbException
        || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static string? Bound(string? value, int maximumLength) => value is null
        ? null
        : TextBounds.Truncate(value, maximumLength);

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;
}

internal static class HttpsAutomationEndpoints
{
    internal static void MapHttpsAutomation(this WebApplication app)
    {
        app.MapGet("/api/https", GetStatusAsync).RequireAdministrator();
        app.MapPut("/api/https", ConfigureAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapDelete("/api/https", DisableAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapGet("/api/https/ca-certificate", GetCaCertificateAsync).AllowAnonymous();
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
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        string hostname;
        CompanionHostnameUpdate companion;
        try
        {
            hostname = KubernetesHttpsAutomation.NormalizeHostname(request.Hostname);
            companion = request.CompanionHostname.ValueKind switch
            {
                JsonValueKind.Undefined => CompanionHostnameUpdate.Unchanged,
                JsonValueKind.Null => CompanionHostnameUpdate.Clear,
                JsonValueKind.String => CompanionHostnameUpdate.Set(
                    KubernetesHttpsAutomation.NormalizeHostname(request.CompanionHostname.GetString()!)),
                _ => throw new ArgumentException("The companion hostname must be a DNS hostname or null.")
            };
            if (companion.Hostname == hostname)
                throw new ArgumentException("The companion hostname must differ from the browser hostname.");
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }

        // Sessions and account links live on the configured origin, which a certificate for another name would strand (spec 6.2).
        if (OwnerOriginGate.ReadPublicOrigin(configuration) is { Scheme: "https" } origin
            && !string.Equals(origin.Host, hostname, StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { error = $"Accounts:PublicOrigin names {origin.Host}. Change it to https://{hostname} first, then set this hostname.", code = "public_origin_mismatch" },
                statusCode: StatusCodes.Status409Conflict);

        try
        {
            return Results.Ok(await automation.ConfigureAsync(hostname, companion, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (HttpsAutomationUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> DisableAsync(
        IHttpsAutomation automation,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        try
        {
            // The only way in must not go without a replacement already configured (spec 6.2, AC95): plain HTTP has no session.
            var origin = OwnerOriginGate.ReadPublicOrigin(configuration);
            if ((await automation.GetStatusAsync(cancellationToken)).Hostname is { } hostname
                && (origin is null || origin.Scheme == Uri.UriSchemeHttps && string.Equals(origin.Host, hostname, StringComparison.OrdinalIgnoreCase)))
                return Results.Json(new { error = "This hostname is the only browser HTTPS origin. Configure another in Accounts:PublicOrigin before disabling it.", code = "public_origin_required" },
                    statusCode: StatusCodes.Status409Conflict);
            return Results.Ok(await automation.DisableAsync(cancellationToken));
        }
        catch (HttpsAutomationUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> GetCaCertificateAsync(
        int? generation,
        IHttpsAutomation automation,
        CancellationToken cancellationToken)
    {
        if (generation is < TrustBundleDocument.MinimumGeneration or > TrustBundleDocument.MaximumGeneration)
            return Results.BadRequest(new { error = "Unknown certificate authority generation." });
        try
        {
            var certificate = await automation.GetCaCertificateAsync(generation, cancellationToken);
            return certificate is null
                ? Results.Conflict(new { error = "The Harness certificate authority is not ready yet." })
                : Results.File(
                    certificate,
                    "application/x-pem-file",
                    generation is null or 1 ? "harness-local-ca.crt" : $"harness-local-ca-g{generation}.crt",
                    enableRangeProcessing: false);
        }
        catch (HttpsAutomationUnavailableException exception)
        {
            return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}

// CompanionHostname stays a JsonElement so that omitted (Undefined) and null remain distinct.
internal sealed record UpdateHttpsAutomationRequest(string Hostname, JsonElement CompanionHostname = default);
