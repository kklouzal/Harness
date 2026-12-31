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
        var automation = Automation(tokenPath, api);
        try
        {
            var first = automation.ConfigureAsync("first.example.test", CompanionHostnameUpdate.Unchanged, TestContext.Current.CancellationToken);
            await api.CertificateWritten.Task.WaitAsync(TestContext.Current.CancellationToken);
            var second = disable
                ? automation.DisableAsync(TestContext.Current.CancellationToken)
                : automation.ConfigureAsync("second.example.test", CompanionHostnameUpdate.Unchanged, TestContext.Current.CancellationToken);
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
            Assert.Equal(disable ? null : "second.example.test", api.LeafHostname);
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
        var automation = Automation(tokenPath, api);
        try
        {
            var first = automation.ConfigureAsync("first.example.test", CompanionHostnameUpdate.Unchanged, TestContext.Current.CancellationToken);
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
    [InlineData(null)]
    public void HostnamesRejectNonDnsAndAmbiguousInput(string? input) =>
        // The Settings page shows this sentence as it is: no "(Parameter 'hostname')" after it.
        Assert.EndsWith(".", Assert.Throws<ArgumentException>(() => KubernetesHttpsAutomation.NormalizeHostname(input)).Message, StringComparison.Ordinal);

    [Fact]
    public void KubernetesResourcesUseStableNamesDurationsAndTrustChain()
    {
        var automation = Automation();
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

        // A hostname the state makes invalid is the same answer as one the text makes invalid.
        automation.RefuseHostname = true;
        using var refused = await client.PutAsJsonAsync("/api/https", new { hostname = "taken.example.test" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        automation.RefuseHostname = false;

        using var certificate = await client.GetAsync("/api/https/ca-certificate");
        Assert.Equal(HttpStatusCode.OK, certificate.StatusCode);
        Assert.Equal("application/x-pem-file", certificate.Content.Headers.ContentType?.MediaType);
        Assert.Equal("harness-local-ca.crt", certificate.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(FakeHttpsAutomation.Certificate, await certificate.Content.ReadAsByteArrayAsync());

        // With nothing else configured, this hostname is the only way in: AC95's refusal below.
        using var disabledResponse = await client.DeleteAsync("/api/https");
        Assert.Equal(HttpStatusCode.Conflict, disabledResponse.StatusCode);
        Assert.Equal(0, automation.DisableCalls);
    }

    // AC95, spec 6.2: the sole login origin needs a replacement first, and a hostname change cannot strand the configured one.
    [Theory]
    [InlineData("https://harness.example.test", HttpStatusCode.Conflict)]
    [InlineData("https://HARNESS.example.test:8443", HttpStatusCode.Conflict)]
    [InlineData("https://replacement.example.test", HttpStatusCode.OK)]
    public async Task TheOnlyBrowserOriginCannotBeRemovedWithoutAReplacement(string origin, HttpStatusCode expected)
    {
        var automation = new FakeHttpsAutomation();
        await automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Unchanged, TestContext.Current.CancellationToken);
        await using var factory = new HttpsFactory(automation, origin);
        using var client = factory.CreateClient();
        using var response = await client.DeleteAsync("/api/https");
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, automation.DisableCalls);
    }

    // AC95's OAuth half: with no configured callback, the address comes from the hostname as it is now, so a rename needs no second edit.
    [Fact]
    public async Task TheOAuthCallbackFollowsTheConfiguredHostname()
    {
        var token = TestContext.Current.CancellationToken;
        var automation = new FakeHttpsAutomation();
        var configuration = new ConfigurationBuilder().Build();
        Assert.Null((await new McpOAuthSettings(configuration, automation).RedirectAsync(token)).Redirect);
        await automation.ConfigureAsync("first.example.test", CompanionHostnameUpdate.Unchanged, token);
        Assert.Equal("first.example.test", (await new McpOAuthSettings(configuration, automation).RedirectAsync(token)).Redirect!.Host);
        await automation.ConfigureAsync("second.example.test", CompanionHostnameUpdate.Unchanged, token);
        Assert.Equal("second.example.test", (await new McpOAuthSettings(configuration, automation).RedirectAsync(token)).Redirect!.Host);
    }

    [Fact]
    public async Task AHostnameOtherThanThePublicOriginsIsRefusedUntilTheOriginMoves()
    {
        var automation = new FakeHttpsAutomation();
        await using var factory = new HttpsFactory(automation, "https://harness.example.test");
        using var client = factory.CreateClient();
        using var other = await client.PutAsJsonAsync("/api/https", new { hostname = "other.example.test" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Equal(0, automation.ConfigureCalls);
        using var same = await client.PutAsJsonAsync("/api/https", new { hostname = "Harness.Example.Test" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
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
            new byte[KubernetesApiClient.MaxApiResponseBytes + 1]);
        var declaredFailure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            KubernetesApiClient.ReadApiDocumentAsync(
                declared, TestContext.Current.CancellationToken));
        Assert.Contains("response exceeded", declaredFailure.Message,
            StringComparison.Ordinal);

        using var streaming = new StreamContent(new MemoryStream(
            new byte[KubernetesApiClient.MaxApiResponseBytes + 1]));
        streaming.Headers.ContentLength = null;
        var streamingFailure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            KubernetesApiClient.ReadApiDocumentAsync(
                streaming, TestContext.Current.CancellationToken));
        Assert.Contains("response exceeded", streamingFailure.Message,
            StringComparison.Ordinal);
    }

    private const string ReadyCertificate = """
        {"spec":{"dnsNames":["harness.example.test"]},"status":{"conditions":[{"type":"Ready","status":"True"}]}}
        """;

    public static TheoryData<string> MalformedHttpsMetadata => new()
    {
        "[]",
        "42",
        "null",
        ReadyCertificate.Replace("\"Ready\"", "3", StringComparison.Ordinal),
        ReadyCertificate.Replace("\"True\"", "false", StringComparison.Ordinal),
        "{\"status\":{\"conditions\":{}}}",
        "{\"status\":{\"conditions\":[3]}}",
        ReadyCertificate.Replace("\"harness.example.test\"", "true", StringComparison.Ordinal),
        ReadyCertificate.Replace("\"Ready\"", "\"\\uD800\"", StringComparison.Ordinal),
        ReadyCertificate.Replace("\"True\"", "\"\\uDFFF\"", StringComparison.Ordinal),
        ReadyCertificate.Replace("\"harness.example.test\"", "\"\\uD800\"", StringComparison.Ordinal),
        "{\"status\":{\"conditions\":[{\"type\":\"Ready\",\"status\":\"True\",\"message\":\"\\uD800\"}]}}",
        "{\"status\":{\"notAfter\":\"\\uD800\"}}",
        GenerationCertificate("\"2\"", "2"),
        GenerationCertificate("-1", "2"),
        GenerationCertificate("1.5", "2"),
        GenerationCertificate("9223372036854775808", "2"),
        GenerationCertificate("2", "\"2\""),
        GenerationCertificate("2", "null"),
        "{\"metadata\":[],\"status\":{\"conditions\":[]}}"
    };

    [Theory]
    [MemberData(nameof(MalformedHttpsMetadata))]
    public async Task MalformedKubernetesSuccessMetadataRemainsAnUnavailableEndpoint(string certificate)
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var handler = new MetadataKubernetesApi(certificate);
        var automation = Automation(tokenPath, handler);
        try
        {
            var failure = await Assert.ThrowsAsync<HttpsAutomationUnavailableException>(() =>
                automation.GetStatusAsync(TestContext.Current.CancellationToken));
            Assert.IsType<InvalidDataException>(failure.InnerException);

            await using var factory = new HttpsFactory(automation);
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/api/https", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("Automatic HTTPS status is temporarily unavailable.",
                (await response.Content.ReadFromJsonAsync<ErrorResponse>(TestContext.Current.CancellationToken))?.Error);
        }
        finally { File.Delete(tokenPath); }
    }

    [Fact]
    public async Task MalformedPostConfigureMetadataReturnsUnavailableWithoutStrandingTheMutationLane()
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var handler = new MetadataKubernetesApi("[]");
        var automation = Automation(tokenPath, handler);
        try
        {
            await using var factory = new HttpsFactory(automation);
            using var client = factory.CreateClient();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var response = await client.PutAsJsonAsync("/api/https", new
                {
                    hostname = "harness.example.test"
                }, TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            }
            // Each attempt applies generation 1's five objects and the leaf, then fails reading the status.
            Assert.Equal(12, handler.Patches);
        }
        finally { File.Delete(tokenPath); }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"message\":\"\\uD800\"}")]
    [InlineData("PRIVATE-INVALID-DETAIL")]
    public async Task FailedKubernetesApiKeepsItsStatusWhenOptionalDetailsAreInvalid(string body)
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var handler = new MetadataKubernetesApi(body, readStatus: HttpStatusCode.Forbidden);
        var automation = Automation(tokenPath, handler);
        try
        {
            var failure = await Assert.ThrowsAsync<HttpsAutomationUnavailableException>(() =>
                automation.GetStatusAsync(TestContext.Current.CancellationToken));
            var refusal = Assert.IsType<HttpRequestException>(failure.InnerException);
            Assert.Equal(HttpStatusCode.Forbidden, refusal.StatusCode);
            Assert.Equal("Kubernetes API returned HTTP 403.", refusal.Message);
            Assert.DoesNotContain("PRIVATE-INVALID-DETAIL", failure.ToString(), StringComparison.Ordinal);

            await using var factory = new HttpsFactory(automation);
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/api/https", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("Automatic HTTPS status is temporarily unavailable.",
                (await response.Content.ReadFromJsonAsync<ErrorResponse>(TestContext.Current.CancellationToken))?.Error);
        }
        finally { File.Delete(tokenPath); }
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"spec\":{\"dnsNames\":[]}}", false)]
    [InlineData("{\"spec\":{\"dnsNames\":[\"harness.example.test\"]},\"status\":{\"conditions\":null}}", true)]
    [InlineData("{\"spec\":{\"dnsNames\":[\"harness.example.test\"]},\"status\":{\"conditions\":[{\"type\":\"Ready\",\"status\":null}]}}", true)]
    public async Task IncompleteKubernetesControllerMetadataRemainsProvisioning(string certificate, bool configured)
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var handler = new MetadataKubernetesApi(certificate);
        var automation = Automation(tokenPath, handler);
        try
        {
            var status = await automation.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.Equal("provisioning", status.State);
            Assert.Equal(configured, status.Configured);
        }
        finally { File.Delete(tokenPath); }
    }

    [Theory]
    [InlineData("2", "1", "provisioning")]
    [InlineData("2", "2", "ready")]
    [InlineData(null, null, "ready")]
    [InlineData("2", null, "ready")]
    [InlineData(null, "2", "ready")]
    public async Task CertificateReadinessUsesOptionalGenerationApplicability(
        string? generation, string? observedGeneration, string expectedState)
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var handler = new MetadataKubernetesApi(GenerationCertificate(generation, observedGeneration));
        var automation = Automation(tokenPath, handler);
        try
        {
            var status = await automation.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.Equal(expectedState, status.State);
            Assert.Equal("harness.example.test", status.Hostname);
        }
        finally { File.Delete(tokenPath); }
    }

    [Fact]
    public async Task NewHostnameWaitsForTheCertificateConditionToObserveItsPatchedGeneration()
    {
        var tokenPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenPath, new string('t', 32));
        using var handler = new MetadataKubernetesApi(GenerationCertificate("1", "1"),
            advanceCertificateGeneration: true);
        var automation = Automation(tokenPath, handler);
        try
        {
            Assert.Equal("ready", (await automation.GetStatusAsync(TestContext.Current.CancellationToken)).State);
            await using var factory = new HttpsFactory(automation);
            using var client = factory.CreateClient();
            using var response = await client.PutAsJsonAsync("/api/https", new
            {
                hostname = "new.example.test"
            }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var pending = await response.Content.ReadFromJsonAsync<HttpsAutomationStatus>(TestContext.Current.CancellationToken);
            Assert.Equal("new.example.test", pending?.Hostname);
            Assert.Equal("provisioning", pending?.State);
            Assert.Equal("The certificate status is reconciling.", pending?.Message);

            handler.Certificate = GenerationCertificate("2", "2", "new.example.test");
            var ready = await client.GetFromJsonAsync<HttpsAutomationStatus>("/api/https", TestContext.Current.CancellationToken);
            Assert.Equal("ready", ready?.State);
            Assert.Equal("new.example.test", ready?.Hostname);
        }
        finally { File.Delete(tokenPath); }
    }

    private static string GenerationCertificate(string? generation, string? observedGeneration,
        string hostname = "harness.example.test") => "{"
        + (generation is null ? "" : "\"metadata\":{\"generation\":" + generation + "},")
        + "\"spec\":{\"dnsNames\":[" + JsonSerializer.Serialize(hostname) + "]},"
        + "\"status\":{\"conditions\":[{\"type\":\"Ready\",\"status\":\"True\""
        + (observedGeneration is null ? "" : ",\"observedGeneration\":" + observedGeneration) + "}]}}";

    internal static KubernetesHttpsAutomation Automation() => Automation(new HttpsAutomationSettings(
        true,
        new Uri("https://kubernetes.invalid/"),
        "harness",
        "/token",
        "/ca.crt",
        "/public-ca.crt",
        "172.16.8.17"));

    [Fact]
    public async Task ADatabaseOutageIsTheUnavailableAnswerNotAServerError()
    {
        var state = new MemoryHttpsAutomationState { ReadFailure = new Npgsql.NpgsqlException("The database is down.") };
        var automation = Automation("/no/token", new PausedKubernetesApi(), state);
        await Assert.ThrowsAsync<HttpsAutomationUnavailableException>(() => automation.GetStatusAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<HttpsAutomationUnavailableException>(() => automation.ConfigureAsync("a.example.test", CompanionHostnameUpdate.Unchanged, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<HttpsAutomationUnavailableException>(() => automation.DisableAsync(TestContext.Current.CancellationToken));
    }

    private static KubernetesHttpsAutomation Automation(HttpsAutomationSettings settings) => new(
        settings, settings.CreateApiClient(), new MemoryHttpsAutomationState(), new CompanionTrustView(), TimeProvider.System,
        NullLogger<KubernetesHttpsAutomation>.Instance);

    private static KubernetesHttpsAutomation Automation(string tokenPath, HttpMessageHandler handler) =>
        Automation(tokenPath, handler, new MemoryHttpsAutomationState());

    internal static KubernetesHttpsAutomation Automation(string tokenPath, HttpMessageHandler handler, IHttpsAutomationState state, CompanionTrustView? trust = null, TimeProvider? time = null)
    {
        var settings = new HttpsAutomationSettings(true, new Uri("https://kubernetes.invalid/"), "harness",
            tokenPath, "/ca.crt", "/public-ca.crt", "", "172.16.8.19");
        return new KubernetesHttpsAutomation(
            settings,
            settings.CreateApiClient(new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://kubernetes.invalid/") }),
            state, trust ?? new CompanionTrustView(), time ?? TimeProvider.System,
            NullLogger<KubernetesHttpsAutomation>.Instance);
    }

    private sealed class PausedKubernetesApi : HttpMessageHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _resources = new();
        private int _paused;
        internal TaskCompletionSource CertificateWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCertificate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool FailNextMutation { get; set; }
        internal string? LeafHostname
        {
            get
            {
                var resource = _resources.FirstOrDefault(pair => pair.Key.EndsWith("/certificates/harness-tls", StringComparison.Ordinal)).Value;
                if (resource is null) return null;
                using var document = JsonDocument.Parse(resource);
                return document.RootElement.GetProperty("spec").GetProperty("dnsNames")[0].GetString();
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

    private sealed class MetadataKubernetesApi(string certificate,
        bool advanceCertificateGeneration = false, HttpStatusCode readStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        internal int Patches { get; private set; }
        internal string Certificate { get; set; } = certificate;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Patch)
            {
                Patches++;
                if (advanceCertificateGeneration)
                {
                    if (path.EndsWith("/certificates/harness-tls", StringComparison.Ordinal))
                    {
                        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                        using var resource = JsonDocument.Parse(body);
                        Certificate = JsonSerializer.Serialize(new
                        {
                            metadata = new { generation = 2 },
                            spec = resource.RootElement.GetProperty("spec"),
                            status = new { conditions = new[] { new { type = "Ready", status = "True", observedGeneration = 1 } } }
                        });
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            var value = path.EndsWith("/certificates/harness-tls", StringComparison.Ordinal) ? Certificate : null;
            return value is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(readStatus) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
        }
    }

    private static JsonDocument Json(object value) => JsonDocument.Parse(
        JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class HttpsFactory(IHttpsAutomation automation, string? publicOrigin = null) : HarnessWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (publicOrigin is not null) builder.UseSetting(AccountAuthentication.PublicOriginSetting, publicOrigin);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpsAutomation>();
                services.AddSingleton<IHttpsAutomation>(automation);
                // HTTPS is instance configuration: what these routes need is a signed-in Administrator.
                services.RemoveAll<CurrentIdentity>();
                services.AddSingleton(new CurrentIdentity(new CurrentUser(Guid.NewGuid(), "HTTPS test", AccountRoles.Administrator)));
            });
        }
    }

    [Fact]
    public void CompanionUrlsCarryAPortOnlyWhenItIsNot443()
    {
        var instance = new MemoryHttpsAutomationState().Instance with { CompanionHostname = "companion.example" };
        Assert.Equal("https://companion.example", instance.CompanionUrl);
        Assert.Equal("wss://companion.example/api/companion/connect", instance.ControlUrl);
        var shared = instance with { CompanionPort = 8443 };
        Assert.Equal("https://companion.example:8443", shared.CompanionUrl);
        Assert.Equal("wss://companion.example:8443/api/companion/connect", shared.ControlUrl);

        static IConfiguration Port(string value) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["HttpsAutomation:CompanionPort"] = value }).Build();
        Assert.Equal(443, HttpsAutomationSettings.CompanionPortFrom(new ConfigurationBuilder().Build()));
        Assert.Equal(8443, HttpsAutomationSettings.CompanionPortFrom(Port("8443")));
        foreach (var invalid in new[] { "0", "65536", "-1", "+8443", " 8443", "port" })
            Assert.Throws<InvalidOperationException>(() => HttpsAutomationSettings.FromConfiguration(Port(invalid)));
    }

    [Fact]
    public async Task OperatorCommandConfiguresHttpsBeforeAnyoneCanSignIn()
    {
        static IConfiguration Origin(string? origin) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Accounts:PublicOrigin"] = origin }).Build();
        var automation = new FakeHttpsAutomation();

        Assert.Equal(64, await HttpsOperatorCommand.RunAsync(["--configure-https"], Origin(null), automation));
        Assert.Equal(64, await HttpsOperatorCommand.RunAsync(["--configure-https", "--hostname"], Origin(null), automation));
        Assert.Equal(64, await HttpsOperatorCommand.RunAsync(["--configure-https", "--host", "a.example"], Origin(null), automation));
        Assert.Equal(64, await HttpsOperatorCommand.RunAsync(["--configure-https", "--hostname", "not a name"], Origin(null), automation));
        Assert.Equal(64, await HttpsOperatorCommand.RunAsync(
            ["--configure-https", "--hostname", "a.example", "--companion-hostname", "A.example"], Origin(null), automation));
        // As PUT /api/https: a certificate for another name than the configured origin would strand every session.
        Assert.Equal(78, await HttpsOperatorCommand.RunAsync(
            ["--configure-https", "--hostname", "b.example"], Origin("https://a.example"), automation));
        Assert.Equal(0, automation.ConfigureCalls);

        Assert.Equal(0, await HttpsOperatorCommand.RunAsync(
            ["--configure-https", "--hostname", "Harness.Example"], Origin("https://harness.example"), automation));
        Assert.Equal(1, automation.ConfigureCalls);
        Assert.Equal("harness.example", automation.ConfiguredHostname);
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
        internal bool RefuseHostname { get; set; }

        public Task<HttpsAutomationStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            if (ThrowUnavailable)
                throw new HttpsAutomationUnavailableException(
                    "Automatic HTTPS status is temporarily unavailable.");
            return Task.FromResult(Status(ConfiguredHostname));
        }

        public Task<HttpsKnownState> GetKnownAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HttpsKnownState(ConfiguredHostname, null));

        public Task<HttpsAutomationStatus> ConfigureAsync(
            string hostname,
            CompanionHostnameUpdate companion,
            CancellationToken cancellationToken = default)
        {
            if (RefuseHostname) throw new ArgumentException("The companion hostname must differ from the browser hostname.");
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

        public Task<byte[]?> GetCaCertificateAsync(int? generation = null, CancellationToken cancellationToken = default) =>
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

// The persisted instance record, in memory, for tests that need no database.
internal sealed class MemoryHttpsAutomationState : IHttpsAutomationState
{
    internal CompanionInstance Instance { get; set; } = new(
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        null, null, null, null, 1, "stable", null, null, null, null, null, null, null, null, null);

    internal Exception? ReadFailure { get; set; }

    public Task<CompanionInstance> GetInstanceAsync(CancellationToken cancellationToken) =>
        ReadFailure is { } failure ? Task.FromException<CompanionInstance>(failure) : Task.FromResult(Instance);

    public Task SetManagedHostnameAsync(string? hostname, CancellationToken cancellationToken)
    {
        Instance = Instance with { ManagedHostname = hostname };
        return Task.CompletedTask;
    }

    public Task SetCompanionHostnameAsync(string? hostname, string? previous, DateTimeOffset? changedAt, CancellationToken cancellationToken)
    {
        Instance = Instance with { CompanionHostname = hostname, CompanionPreviousHostname = previous, CompanionHostnameChangedAt = changedAt };
        return Task.CompletedTask;
    }

    public Task<int> CountDevicesBehindCompanionCertificateAsync(DateTimeOffset certificateNotAfter, CancellationToken cancellationToken) =>
        Task.FromResult(0);
}
