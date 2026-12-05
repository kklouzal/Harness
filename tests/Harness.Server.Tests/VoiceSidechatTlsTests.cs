using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VoiceSidechatTlsTests
{
    [Theory]
    [InlineData("issuer", true, true)]
    [InlineData("system", true, false)]
    [InlineData("unrelated", true, false)]
    [InlineData("issuer", false, false)]
    public async Task HttpsRequiresAValidatedIssuerAndIpBeforeSendingTheBearer(
        string trust, bool matchingAddress, bool shouldConnect)
    {
        var token = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        using var issuerKey = RSA.Create(2048);
        using var serverKey = RSA.Create(2048);
        using var issuer = CreateAuthority(issuerKey, now);
        using var certificate = CreateServerCertificate(issuer, serverKey, now, matchingAddress);
        var directory = Directory.CreateTempSubdirectory("harness-sidechat-tls-");
        try
        {
            var rootPath = Path.Combine(directory.FullName, "root.pem");
            switch (trust)
            {
                case "issuer":
                    await File.WriteAllTextAsync(rootPath, issuer.ExportCertificatePem(), token);
                    break;
                case "unrelated":
                    // The same subject name with a different key is still an unrelated trust root.
                    using (var unrelatedKey = RSA.Create(2048))
                    using (var unrelated = CreateAuthority(unrelatedKey, now))
                        await File.WriteAllTextAsync(rootPath, unrelated.ExportCertificatePem(), token);
                    break;
            }

            var requests = new ConcurrentQueue<(string? Path, string Authorization)>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            await using var app = builder.Build();
            app.Run(async context =>
            {
                requests.Enqueue((context.Request.Path.Value, context.Request.Headers.Authorization.ToString()));
                await context.Response.WriteAsJsonAsync(new
                {
                    score = 0.5,
                    model_revision = VoiceSidechatClient.ModelRevision,
                }, context.RequestAborted);
            });
            await app.StartAsync(token);
            try
            {
                var listener = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
                var endpoint = new Uri(Assert.Single(listener.Addresses));
                const string key = "test-sidechat-bearer";
                using var client = new VoiceSidechatClient(endpoint, key, trust == "system" ? null : rootPath);
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
                bounded.CancelAfter(TimeSpan.FromSeconds(5));
                var request = new VoiceSidechatRequest("Claudia", "h1", "Could you check that?", [], false);
                if (shouldConnect)
                {
                    Assert.Equal(0.5, await client.ScoreAsync(request, firstContact: false, cancellationToken: bounded.Token));
                    Assert.Equal((VoiceSidechatClient.ScorePath, "Bearer " + key), Assert.Single(requests));
                }
                else
                {
                    var refusal = await Assert.ThrowsAsync<HttpRequestException>(() =>
                        client.ScoreAsync(request, firstContact: false, cancellationToken: bounded.Token));
                    Assert.Equal(HttpRequestError.SecureConnectionError, refusal.HttpRequestError);
                    Assert.Empty(requests);
                }
            }
            finally
            {
                await app.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheTrustFileMustContainAValidAuthorityCertificate()
    {
        var now = DateTimeOffset.UtcNow;
        using var issuerKey = RSA.Create(2048);
        using var serverKey = RSA.Create(2048);
        using var issuer = CreateAuthority(issuerKey, now);
        using var leaf = CreateServerCertificate(issuer, serverKey, now, matchingAddress: true);
        var directory = Directory.CreateTempSubdirectory("harness-sidechat-invalid-root-");
        try
        {
            var endpoint = new Uri("https://127.0.0.1/");
            var path = Path.Combine(directory.FullName, "root.pem");
            File.WriteAllText(path, leaf.ExportCertificatePem());
            Assert.Throws<InvalidDataException>(() => new VoiceSidechatClient(endpoint, "test-key", path));
            File.WriteAllText(path, "not a certificate");
            Assert.Throws<CryptographicException>(() => new VoiceSidechatClient(endpoint, "test-key", path));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static X509Certificate2 CreateAuthority(RSA key, DateTimeOffset now)
    {
        var request = new CertificateRequest("CN=Harness Sidechat test CA", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 issuer, RSA key, DateTimeOffset now,
        bool matchingAddress)
    {
        var request = new CertificateRequest("CN=Sidechat loopback fixture", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var alternativeNames = new SubjectAlternativeNameBuilder();
        if (matchingAddress)
            alternativeNames.AddIpAddress(IPAddress.Loopback);
        else
            alternativeNames.AddDnsName("localhost");
        request.CertificateExtensions.Add(alternativeNames.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true));
        using var certificate = request.Create(issuer, now.AddDays(-1), now.AddDays(1), [1]);
        return certificate.CopyWithPrivateKey(key);
    }
}
