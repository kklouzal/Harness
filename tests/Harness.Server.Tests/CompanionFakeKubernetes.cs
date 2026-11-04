using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Harness.Server.Tests;

// The API server and cert-manager, in memory: real certificates, real signatures, resourceVersion
// preconditions, and create conflicts. Failures can be injected per request, to test what a crash or
// outage between two steps leaves behind.
internal sealed class CompanionFakeKubernetes : HttpMessageHandler
{
    internal readonly Dictionary<string, JsonObject> Objects = new(StringComparer.Ordinal);
    internal readonly List<string> Requests = [];
    internal readonly Dictionary<string, ECDsa> IssuerKeys = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, X509Certificate2> IssuerCertificates = new(StringComparer.Ordinal);
    internal Func<string, string, bool>? FailWhen { get; set; }
    // The request takes effect and its answer never arrives, as when a Job is killed at that moment.
    internal Func<string, string, bool>? LoseAnswerWhen { get; set; }
    // When false, Certificates never become Ready, as with a broken issuer.
    internal bool LeafIssuanceWorks { get; set; } = true;
    private long _resourceVersion = 100;
    private const string Base = "/apis/cert-manager.io/v1/namespaces/harness/";

    internal static string Certificate(string name) => $"{Base}certificates/{name}";
    internal static string Issuer(string name) => $"{Base}issuers/{name}";
    internal static string CertificateRequest(string name) => $"{Base}certificaterequests/{name}";
    internal static string Secret(string name) => $"/api/v1/namespaces/harness/secrets/{name}";
    internal const string Bundle = "/api/v1/namespaces/harness/configmaps/harness-trust-bundle";

    // An existing root that the fake signs for, as cert-manager's Issuer would.
    internal void AddRootIssuer(string name, X509Certificate2 root, ECDsa key)
    {
        IssuerKeys[name] = key;
        IssuerCertificates[name] = root;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var method = request.Method.Method;
        lock (Requests) Requests.Add($"{method} {path}");
        if (FailWhen?.Invoke(method, path) == true)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
        var answer = Handle(request, method, path, body);
        return LoseAnswerWhen?.Invoke(method, path) == true
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") }
            : answer;
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string method, string path, string? body)
    {
        lock (Objects)
        {
            switch (method)
            {
                case "GET":
                    return Objects.TryGetValue(path, out var found) ? Json(found) : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                case "DELETE":
                    Objects.Remove(path);
                    return Json(new JsonObject());
                case "POST":
                    {
                        var resource = JsonNode.Parse(body!)!.AsObject();
                        var target = $"{path}/{resource["metadata"]!["name"]!.GetValue<string>()}";
                        if (Objects.ContainsKey(target)) return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{}") };
                        // A dry run answers as the real create would, and keeps nothing.
                        if (request.RequestUri!.Query.Contains("dryRun=All", StringComparison.Ordinal)) return Json(resource);
                        Store(target, resource);
                        return Json(resource);
                    }
                case "PATCH":
                    {
                        var patch = JsonNode.Parse(body!)!.AsObject();
                        if (request.Content!.Headers.ContentType!.MediaType == "application/merge-patch+json")
                        {
                            if (!Objects.TryGetValue(path, out var current)) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                            var expected = patch["metadata"]?["resourceVersion"]?.GetValue<string>();
                            if (expected is not null && expected != current["metadata"]!["resourceVersion"]!.GetValue<string>())
                                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{}") };
                            current["data"] = patch["data"]!.DeepClone();
                            current["metadata"]!["resourceVersion"] = (++_resourceVersion).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            return Json(current);
                        }
                        // Server-side apply replaces the managed spec and keeps status.
                        var status = Objects.TryGetValue(path, out var existing) ? existing["status"]?.DeepClone() : null;
                        var revision = status?["revision"]?.Deserialize<long?>();
                        var sameSpec = existing is not null && JsonNode.DeepEquals(existing["spec"], patch["spec"]);
                        if (status is not null) patch["status"] = status;
                        Store(path, patch, revision, sameSpec);
                        return Json(patch);
                    }
                default:
                    return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }
        }
    }

    private void Store(string path, JsonObject resource, long? previousRevision = null, bool sameSpec = false)
    {
        var metadata = resource["metadata"]!.AsObject();
        metadata["resourceVersion"] = (++_resourceVersion).ToString(System.Globalization.CultureInfo.InvariantCulture);
        metadata["generation"] = 1;
        Objects[path] = resource;
        var kind = resource["kind"]?.GetValue<string>();
        if (kind == "Certificate" && !sameSpec) ReconcileCertificate(resource, previousRevision);
        if (kind == "CertificateRequest") SignRequest(resource);
        if (kind == "Secret" && resource["type"]?.GetValue<string>() == "kubernetes.io/tls") LoadKeyPair(resource);
    }

    // cert-manager's CA Issuer reads these two keys of whatever Secret it names.
    private void LoadKeyPair(JsonObject secret)
    {
        var data = secret["data"]!;
        var key = ECDsa.Create();
        key.ImportFromPem(Encoding.ASCII.GetString(Convert.FromBase64String(data["tls.key"]!.GetValue<string>())));
        IssuerKeysBySecret[secret["metadata"]!["name"]!.GetValue<string>()] = (key,
            X509Certificate2.CreateFromPem(Encoding.ASCII.GetString(Convert.FromBase64String(data["tls.crt"]!.GetValue<string>()))));
    }

    private void ReconcileCertificate(JsonObject resource, long? previousRevision)
    {
        var name = resource["metadata"]!["name"]!.GetValue<string>();
        var spec = resource["spec"]!;
        var issuerName = spec["issuerRef"]!["name"]!.GetValue<string>();
        var isCa = spec["isCA"]?.GetValue<bool>() == true;
        var secret = spec["secretName"]!.GetValue<string>();
        foreach (var issuerPath in Objects.Keys.Where(item => item.Contains("/issuers/", StringComparison.Ordinal)).ToArray())
            RegisterIssuer(Objects[issuerPath]);
        if (!isCa)
        {
            if (!LeafIssuanceWorks || !IssuerKeys.ContainsKey(issuerName))
            {
                resource["status"] = new JsonObject
                {
                    ["revision"] = previousRevision,
                    ["conditions"] = new JsonArray(new JsonObject { ["type"] = "Ready", ["status"] = "False", ["reason"] = "Pending" })
                };
                return;
            }
            var now = DateTimeOffset.UtcNow;
            resource["status"] = new JsonObject
            {
                ["revision"] = (previousRevision ?? 0) + 1,
                ["notBefore"] = now.ToString("O"),
                ["notAfter"] = now.AddDays(825).ToString("O"),
                ["conditions"] = new JsonArray(new JsonObject { ["type"] = "Ready", ["status"] = "True", ["observedGeneration"] = 1 })
            };
            return;
        }
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var commonName = spec["commonName"]!.GetValue<string>();
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        X509Certificate2 certificate;
        if (issuerName == HttpsAutomationSettings.BootstrapIssuerName)
            certificate = request.CreateSelfSigned(from, from.AddYears(20));
        else
        {
            var issuer = IssuerCertificates[issuerName];
            certificate = request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(IssuerKeys[issuerName]),
                from, from.AddYears(1), RandomNumberGenerator.GetBytes(16));
        }
        Objects[Secret(secret)] = new JsonObject
        {
            ["metadata"] = new JsonObject { ["name"] = secret },
            ["data"] = new JsonObject
            {
                ["tls.crt"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(certificate.ExportCertificatePem() + "\n")),
                ["tls.key"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(key.ExportECPrivateKeyPem()))
            }
        };
        // The Issuer reading this Secret signs from here on, under whichever name refers to it.
        IssuerKeysBySecret[secret] = (key, certificate);
        Objects[CertificateRequest($"{name}-1")] = new JsonObject
        {
            ["metadata"] = new JsonObject { ["name"] = $"{name}-1" },
            ["status"] = new JsonObject { ["certificate"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(certificate.ExportCertificatePem() + "\n")) }
        };
        resource["status"] = new JsonObject
        {
            ["revision"] = 1,
            ["notBefore"] = certificate.NotBefore.ToUniversalTime().ToString("O"),
            ["notAfter"] = certificate.NotAfter.ToUniversalTime().ToString("O"),
            ["conditions"] = new JsonArray(new JsonObject { ["type"] = "Ready", ["status"] = "True" })
        };
        foreach (var issuerPath in Objects.Keys.Where(item => item.Contains("/issuers/", StringComparison.Ordinal)).ToArray())
            RegisterIssuer(Objects[issuerPath]);
    }

    private readonly Dictionary<string, (ECDsa Key, X509Certificate2 Certificate)> IssuerKeysBySecret = new(StringComparer.Ordinal);

    private void RegisterIssuer(JsonObject issuer)
    {
        var secret = issuer["spec"]?["ca"]?["secretName"]?.GetValue<string>();
        if (secret is not null && IssuerKeysBySecret.TryGetValue(secret, out var pair))
        {
            IssuerKeys[issuer["metadata"]!["name"]!.GetValue<string>()] = pair.Key;
            IssuerCertificates[issuer["metadata"]!["name"]!.GetValue<string>()] = pair.Certificate;
        }
    }

    private void SignRequest(JsonObject resource)
    {
        var spec = resource["spec"]!;
        var issuerName = spec["issuerRef"]!["name"]!.GetValue<string>();
        foreach (var issuerPath in Objects.Keys.Where(item => item.Contains("/issuers/", StringComparison.Ordinal)).ToArray())
            RegisterIssuer(Objects[issuerPath]);
        if (!IssuerKeys.TryGetValue(issuerName, out var key)) return;
        var issuer = IssuerCertificates[issuerName];
        var pem = Encoding.ASCII.GetString(Convert.FromBase64String(spec["request"]!.GetValue<string>()));
        var loaded = System.Security.Cryptography.X509Certificates.CertificateRequest.LoadSigningRequestPem(
            pem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(loaded.SubjectName, loaded.PublicKey, HashAlgorithmName.SHA256);
        foreach (var extension in loaded.CertificateExtensions) request.CertificateExtensions.Add(extension);
        // As cert-manager: its own choice of identifier, which is not the one .NET's default would give.
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(loaded.PublicKey, X509SubjectKeyIdentifierHashAlgorithm.ShortSha1, false));
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        using var signed = request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(key), from, from.AddYears(5), RandomNumberGenerator.GetBytes(16));
        resource["status"] = new JsonObject
        {
            ["certificate"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(signed.ExportCertificatePem() + "\n" + issuer.ExportCertificatePem() + "\n"))
        };
    }

    // Marks issued leaves Ready again after LeafIssuanceWorks flips, as cert-manager's retry would.
    internal void RetryPendingLeaves()
    {
        lock (Objects)
            foreach (var name in new[] { "harness-tls", "harness-companion-tls" })
                if (Objects.TryGetValue(Certificate(name), out var certificate))
                    ReconcileCertificate(certificate, certificate["status"]?["revision"]?.Deserialize<long?>());
    }

    internal TrustBundleDocument? ReadBundle()
    {
        lock (Objects)
            return Objects.TryGetValue(Bundle, out var bundle)
                ? TrustBundleDocument.Parse(bundle["data"]![TrustBundleDocument.DocumentKey]!.GetValue<string>())
                : null;
    }

    internal string BundleData(string key)
    {
        lock (Objects) return Objects[Bundle]["data"]![key]!.GetValue<string>();
    }

    internal void SeedBundle(TrustBundleDocument document)
    {
        lock (Objects)
        {
            var data = new JsonObject();
            foreach (var (key, value) in document.RenderData()) data[key] = value;
            Objects[Bundle] = new JsonObject
            {
                ["kind"] = "ConfigMap",
                ["metadata"] = new JsonObject { ["name"] = TrustBundleDocument.ConfigMapName, ["resourceVersion"] = (++_resourceVersion).ToString(System.Globalization.CultureInfo.InvariantCulture) },
                ["data"] = data
            };
        }
    }

    private static HttpResponseMessage Json(JsonObject value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
