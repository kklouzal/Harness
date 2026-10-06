using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class HttpsAutomationTests
{
    [Fact]
    public void ExplicitVerifiedApiOriginDoesNotReplaceTheGenericInClusterDefault()
    {
        var defaults = HttpsAutomationSettings.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.Equal(new Uri("https://kubernetes.default.svc/"), defaults.ApiBaseUrl);
        var configured = HttpsAutomationSettings.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HttpsAutomation:Enabled"] = "true",
                ["HttpsAutomation:ApiBaseUrl"] = "https://172.16.0.10:6443/"
            }).Build());
        Assert.True(configured.Enabled);
        Assert.Equal(new Uri("https://172.16.0.10:6443/"), configured.ApiBaseUrl);
        Assert.Equal(defaults.CaCertificatePath, configured.CaCertificatePath);
        Assert.Equal(defaults.TokenPath, configured.TokenPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentMutationsFinishInOrderWithoutBlockingStatusReads(bool disable)
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var api = new PausedKubernetesApi();
        using var automation = Automation(tokenPath, api);
        try
        {
            var first = automation.ConfigureAsync("first.example.test", TestContext.Current.CancellationToken);
            await api.CertificateWritten.Task.WaitAsync(TestContext.Current.CancellationToken);
            var second = disable
                ? automation.DisableAsync(TestContext.Current.CancellationToken)
                : automation.ConfigureAsync("second.example.test", TestContext.Current.CancellationToken);
            try
            {
                var status = await automation.GetStatusAsync(TestContext.Current.CancellationToken);
                Assert.Equal("first.example.test", status.Hostname);
                Assert.False(second.IsCompleted);
            }
            finally
            {
                api.ReleaseCertificate.TrySetResult();
                await Task.WhenAll(first, second);
            }
            await first;
            var final = await second;
            Assert.Equal(!disable, final.Configured);
            Assert.Equal(disable ? null : "second.example.test", final.Hostname);
            Assert.Equal(disable ? null : "second.example.test", api.IngressHostname);
        }
        finally
        {
            api.ReleaseCertificate.TrySetResult();
            File.Delete(tokenPath);
        }
    }

    [Fact]
    public async Task CancelledWaiterAndFailedMutationReleaseConfigurationLane()
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var api = new PausedKubernetesApi();
        using var automation = Automation(tokenPath, api);
        try
        {
            var first = automation.ConfigureAsync("first.example.test", TestContext.Current.CancellationToken);
            await api.CertificateWritten.Task.WaitAsync(TestContext.Current.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            var cancelled = automation.DisableAsync(cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            api.ReleaseCertificate.TrySetResult();
            await first;

            api.FailNextMutation = true;
            await Assert.ThrowsAsync<HttpsAutomationUnavailableException>(() =>
                automation.DisableAsync(TestContext.Current.CancellationToken));
            var final = await automation.DisableAsync(TestContext.Current.CancellationToken);
            Assert.False(final.Configured);
        }
        finally
        {
            api.ReleaseCertificate.TrySetResult();
            File.Delete(tokenPath);
        }
    }

    [Theory]
    [InlineData("Harness.Example.Internal", "harness.example.internal")]
    [InlineData("harness.example.internal.", "harness.example.internal")]
    [InlineData("härness.example", "xn--hrness-bua.example")]
    public void HostnamesAreNormalizedForDnsAndCertificateSans(string input, string expected) =>
        Assert.Equal(expected, KubernetesHttpsAutomation.NormalizeHostname(input));

    [Theory]
    [InlineData("")]
    [InlineData("https://harness.example")]
    [InlineData("harness.example:443")]
    [InlineData("*.example.test")]
    [InlineData("127.0.0.1")]
    [InlineData("bad_label.example")]
    [InlineData("-bad.example")]
    public void HostnamesRejectNonDnsAndAmbiguousInput(string input) =>
        Assert.Throws<ArgumentException>(() => KubernetesHttpsAutomation.NormalizeHostname(input));

    [Fact]
    public void KubernetesResourcesUseStableNamesDurationsAndTrustChain()
    {
        using var automation = Automation();
        using var bootstrap = Json(automation.BootstrapIssuer());
        Assert.Equal(JsonValueKind.Object,
            bootstrap.RootElement.GetProperty("spec").GetProperty("selfSigned").ValueKind);

        using var leaf = Json(automation.ServerCertificate("harness.example.test"));
        Assert.Equal("harness-tls", leaf.RootElement.GetProperty("metadata").GetProperty("name").GetString());
        var leafSpec = leaf.RootElement.GetProperty("spec");
        Assert.Equal("19800h", leafSpec.GetProperty("duration").GetString());
        Assert.Equal("2280h", leafSpec.GetProperty("renewBefore").GetString());
        Assert.Equal(1, leafSpec.GetProperty("revisionHistoryLimit").GetInt32());
        Assert.Equal("harness.example.test", leafSpec.GetProperty("dnsNames")[0].GetString());
        Assert.Equal("Always", leafSpec.GetProperty("privateKey").GetProperty("rotationPolicy").GetString());
        Assert.Equal("harness-local-ca", leafSpec.GetProperty("issuerRef").GetProperty("name").GetString());

        using var root = Json(automation.CertificateAuthority());
        var rootSpec = root.RootElement.GetProperty("spec");
        Assert.True(rootSpec.GetProperty("isCA").GetBoolean());
        Assert.Equal("harness-local-ca", rootSpec.GetProperty("secretName").GetString());
        Assert.Equal("175200h", rootSpec.GetProperty("duration").GetString());
        Assert.Equal("2280h", rootSpec.GetProperty("renewBefore").GetString());
        Assert.Equal(1, rootSpec.GetProperty("revisionHistoryLimit").GetInt32());
        Assert.Equal("Never", rootSpec.GetProperty("privateKey").GetProperty("rotationPolicy").GetString());

        using var issuer = Json(automation.CertificateAuthorityIssuer());
        Assert.Equal("harness-local-ca", issuer.RootElement.GetProperty("spec")
            .GetProperty("ca").GetProperty("secretName").GetString());

        using var ingress = Json(automation.Ingress("harness.example.test"));
        var ingressSpec = ingress.RootElement.GetProperty("spec");
        Assert.Equal("nginx", ingressSpec.GetProperty("ingressClassName").GetString());
        Assert.Equal("harness.example.test", ingressSpec.GetProperty("rules")[0].GetProperty("host").GetString());
        Assert.Equal("harness-tls", ingressSpec.GetProperty("tls")[0].GetProperty("secretName").GetString());
        Assert.Equal("harness-web", ingressSpec.GetProperty("rules")[0].GetProperty("http")
            .GetProperty("paths")[0].GetProperty("backend").GetProperty("service")
            .GetProperty("name").GetString());
    }

    [Fact]
    public void SettingsAreOptInAndRejectUnsafeControlPlaneLocations()
    {
        var disabled = HttpsAutomationSettings.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.False(disabled.Enabled);
        Assert.Equal("harness", disabled.Namespace);

        Assert.Throws<InvalidOperationException>(() => HttpsAutomationSettings.FromConfiguration(
            Configuration(new Dictionary<string, string?>
            {
                ["HttpsAutomation:ApiBaseUrl"] = "http://kubernetes.invalid/"
            })));
        Assert.Throws<InvalidOperationException>(() => HttpsAutomationSettings.FromConfiguration(
            Configuration(new Dictionary<string, string?>
            {
                ["HttpsAutomation:ApiBaseUrl"] = "https://kubernetes.invalid/unexpected"
            })));
        Assert.Throws<InvalidOperationException>(() => HttpsAutomationSettings.FromConfiguration(
            Configuration(new Dictionary<string, string?>
            {
                ["HttpsAutomation:TokenPath"] = "relative/token"
            })));
        Assert.Throws<InvalidOperationException>(() => HttpsAutomationSettings.FromConfiguration(
            Configuration(new Dictionary<string, string?>
            {
                ["HttpsAutomation:PublicCaCertificatePath"] = "relative/ca.crt"
            })));
    }

    [Fact]
    public void PublicCaDownloadAcceptsOnlyAValidCertificateAuthorityCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            "CN=Harness test CA",
            key,
            HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: true,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1));

        KubernetesHttpsAutomation.ValidatePublicCaCertificate(
            Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()));

        var leafRequest = new CertificateRequest(
            "CN=Harness test leaf",
            key,
            HashAlgorithmName.SHA256);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        using var leaf = leafRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        Assert.Throws<InvalidDataException>(() =>
            KubernetesHttpsAutomation.ValidatePublicCaCertificate(
                Encoding.ASCII.GetBytes(leaf.ExportCertificatePem())));
        Assert.Throws<InvalidDataException>(() =>
            KubernetesHttpsAutomation.ValidatePublicCaCertificate(new byte[100]));
        Assert.Throws<InvalidDataException>(() =>
            KubernetesHttpsAutomation.ValidatePublicCaCertificate(Encoding.ASCII.GetBytes(
                certificate.ExportCertificatePem() + "\n-----BEGIN PRIVATE KEY-----\nTEST\n-----END PRIVATE KEY-----\n")));
    }

    [Fact]
    public async Task EndpointsNormalizeConfigureReportDisableAndServeOnlyThePublicCa()
    {
        var automation = new FakeHttpsAutomation();
        await using var factory = new HttpsFactory(automation);
        using var client = factory.CreateClient();

        var initial = await client.GetFromJsonAsync<HttpsAutomationStatus>("/api/https");
        Assert.Equal("disabled", initial?.State);

        using var configuredResponse = await client.PutAsJsonAsync("/api/https", new
        {
            hostname = " Harness.Example.Test. "
        });
        Assert.Equal(HttpStatusCode.OK, configuredResponse.StatusCode);
        Assert.Equal("harness.example.test", automation.ConfiguredHostname);

        using var invalid = await client.PutAsJsonAsync("/api/https", new
        {
            hostname = "https://harness.example.test"
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(1, automation.ConfigureCalls);

        using var certificate = await client.GetAsync("/api/https/ca-certificate");
        Assert.Equal(HttpStatusCode.OK, certificate.StatusCode);
        Assert.Equal("application/x-pem-file", certificate.Content.Headers.ContentType?.MediaType);
        Assert.Equal("harness-local-ca.crt", certificate.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(FakeHttpsAutomation.Certificate, await certificate.Content.ReadAsByteArrayAsync());

        using var disabledResponse = await client.DeleteAsync("/api/https");
        Assert.Equal(HttpStatusCode.OK, disabledResponse.StatusCode);
        Assert.Equal(1, automation.DisableCalls);
    }

    [Fact]
    public async Task EndpointsMakeUnavailableAndProvisioningStatesExplicit()
    {
        var automation = new FakeHttpsAutomation { ThrowUnavailable = true, CertificateBytes = null };
        await using var factory = new HttpsFactory(automation);
        using var client = factory.CreateClient();

        using var unavailable = await client.GetAsync("/api/https");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Equal("Automatic HTTPS status is temporarily unavailable.",
            (await unavailable.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);

        automation.ThrowUnavailable = false;
        using var pendingCertificate = await client.GetAsync("/api/https/ca-certificate");
        Assert.Equal(HttpStatusCode.Conflict, pendingCertificate.StatusCode);
    }

    [Fact]
    public async Task KubernetesApiDocumentsRejectDeclaredAndStreamingOverflow()
    {
        using var declared = new ByteArrayContent(
            new byte[KubernetesHttpsAutomation.MaxApiResponseBytes + 1]);
        var declaredFailure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            KubernetesHttpsAutomation.ReadApiDocumentAsync(
                declared, TestContext.Current.CancellationToken));
        Assert.Contains("response exceeded", declaredFailure.Message,
            StringComparison.Ordinal);

        using var streaming = new StreamContent(new MemoryStream(
            new byte[KubernetesHttpsAutomation.MaxApiResponseBytes + 1]));
        streaming.Headers.ContentLength = null;
        var streamingFailure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            KubernetesHttpsAutomation.ReadApiDocumentAsync(
                streaming, TestContext.Current.CancellationToken));
        Assert.Contains("response exceeded", streamingFailure.Message,
            StringComparison.Ordinal);
    }

    private static KubernetesHttpsAutomation Automation() => new(
        new HttpsAutomationSettings(
            true,
            new Uri("https://kubernetes.invalid/"),
            "harness",
            "/token",
            "/ca.crt",
            "/public-ca.crt",
            "nginx",
            "172.16.8.17"),
        NullLogger<KubernetesHttpsAutomation>.Instance);

    private static KubernetesHttpsAutomation Automation(string tokenPath, HttpMessageHandler handler) => new(
        new HttpsAutomationSettings(true, new Uri("https://kubernetes.invalid/"), "harness",
            tokenPath, "/ca.crt", "/public-ca.crt", "nginx", ""),
        NullLogger<KubernetesHttpsAutomation>.Instance,
        new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://kubernetes.invalid/") });

    private sealed class PausedKubernetesApi : HttpMessageHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _resources = new();
        private int _paused;
        internal TaskCompletionSource CertificateWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCertificate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool FailNextMutation { get; set; }
        internal string? IngressHostname
        {
            get
            {
                var resource = _resources.FirstOrDefault(pair => pair.Key.EndsWith("/ingresses/harness", StringComparison.Ordinal)).Value;
                if (resource is null) return null;
                using var document = JsonDocument.Parse(resource);
                return document.RootElement.GetProperty("spec").GetProperty("rules")[0].GetProperty("host").GetString();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method != HttpMethod.Get && FailNextMutation)
            {
                FailNextMutation = false;
                return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            }
            if (request.Method == HttpMethod.Patch)
            {
                _resources[path] = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (path.EndsWith("/certificates/harness-tls", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref _paused, 1) == 0)
                {
                    CertificateWritten.TrySetResult();
                    await ReleaseCertificate.Task.WaitAsync(cancellationToken);
                }
            }
            else if (request.Method == HttpMethod.Delete)
                _resources.TryRemove(path, out _);
            if (request.Method == HttpMethod.Get)
                return _resources.TryGetValue(path, out var resource)
                    ? new(HttpStatusCode.OK) { Content = new StringContent(resource, Encoding.UTF8, "application/json") }
                    : new(HttpStatusCode.NotFound);
            return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private static JsonDocument Json(object value) => JsonDocument.Parse(
        JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class HttpsFactory(FakeHttpsAutomation automation) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpsAutomation>();
                services.AddSingleton<IHttpsAutomation>(automation);
            });
        }
    }

    private sealed class FakeHttpsAutomation : IHttpsAutomation
    {
        internal static readonly byte[] Certificate =
            "-----BEGIN CERTIFICATE-----\nTEST\n-----END CERTIFICATE-----\n"u8.ToArray();
        internal string? ConfiguredHostname { get; private set; }
        internal int ConfigureCalls { get; private set; }
        internal int DisableCalls { get; private set; }
        internal bool ThrowUnavailable { get; set; }
        internal byte[]? CertificateBytes { get; set; } = Certificate;

        public Task<HttpsAutomationStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            if (ThrowUnavailable)
                throw new HttpsAutomationUnavailableException(
                    "Automatic HTTPS status is temporarily unavailable.");
            return Task.FromResult(Status(ConfiguredHostname));
        }

        public Task<HttpsAutomationStatus> ConfigureAsync(
            string hostname,
            CancellationToken cancellationToken = default)
        {
            ConfigureCalls++;
            ConfiguredHostname = hostname;
            return Task.FromResult(Status(hostname));
        }

        public Task<HttpsAutomationStatus> DisableAsync(CancellationToken cancellationToken = default)
        {
            DisableCalls++;
            ConfiguredHostname = null;
            return Task.FromResult(Status(null));
        }

        public Task<byte[]?> GetCaCertificateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CertificateBytes);

        private static HttpsAutomationStatus Status(string? hostname) => new(
            true,
            hostname is not null,
            hostname,
            hostname is null ? "disabled" : "provisioning",
            null,
            hostname is null ? null : $"https://{hostname}/",
            "172.16.8.17",
            null,
            null,
            null,
            hostname is not null,
            null,
            825,
            95);
    }

    private sealed record ErrorResponse(string Error);
}
