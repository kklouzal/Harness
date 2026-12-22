using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Harness.Server.Tests;

public sealed class KubernetesApiClientTests
{
    [Fact]
    public void EveryCertificateOfTheClusterCaBundleIsTrustedAndNothingElse()
    {
        using var oldRoot = Authority("old-root", issuer: null);
        using var newRoot = Authority("new-root", issuer: null);
        using var intermediate = Authority("intermediate", newRoot);
        using var otherRoot = Authority("other-root", issuer: null);
        using var fromOld = Leaf(oldRoot);
        using var fromNew = Leaf(newRoot);
        using var fromIntermediate = Leaf(intermediate);
        using var fromOther = Leaf(otherRoot);

        // During a CA rotation the bundle holds both roots, in either order.
        foreach (var rotating in new[] { Bundle(oldRoot, newRoot), Bundle(newRoot, oldRoot) })
        {
            Assert.True(KubernetesApiClient.IsTrusted(fromOld, null, rotating));
            Assert.True(KubernetesApiClient.IsTrusted(fromNew, null, rotating));
            Assert.False(KubernetesApiClient.IsTrusted(fromOther, null, rotating));
        }
        // An intermediate comes from the bundle, or from the server with its certificate; its root must still be trusted.
        Assert.True(KubernetesApiClient.IsTrusted(fromIntermediate, null, Bundle(intermediate, newRoot)));
        Assert.True(KubernetesApiClient.IsTrusted(fromIntermediate, Bundle(intermediate), Bundle(newRoot)));
        Assert.False(KubernetesApiClient.IsTrusted(fromIntermediate, null, Bundle(newRoot)));
        Assert.False(KubernetesApiClient.IsTrusted(fromIntermediate, Bundle(intermediate, newRoot), Bundle(oldRoot)));
    }

    private static X509Certificate2Collection Bundle(params X509Certificate2[] certificates)
    {
        var bundle = new X509Certificate2Collection();
        bundle.ImportFromPem(string.Join('\n', certificates.Select(certificate => certificate.ExportCertificatePem())));
        return bundle;
    }

    private static X509Certificate2 Authority(string name, X509Certificate2? issuer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return Issue(request, key, issuer);
    }

    private static X509Certificate2 Leaf(X509Certificate2 issuer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Issue(new CertificateRequest("CN=kubernetes", key, HashAlgorithmName.SHA256), key, issuer);
    }

    private static X509Certificate2 Issue(CertificateRequest request, ECDsa key, X509Certificate2? issuer)
    {
        var from = DateTimeOffset.UtcNow.AddHours(-1);
        var until = DateTimeOffset.UtcNow.AddHours(1);
        if (issuer is null) return request.CreateSelfSigned(from, until);
        using var certificate = request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(issuer.GetECDsaPrivateKey()!),
            from, until, RandomNumberGenerator.GetBytes(8));
        return certificate.CopyWithPrivateKey(key);
    }
}
