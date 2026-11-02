using System.Text;
using System.Text.Json;

internal enum CompanionSigningState { Pending, Issued, Failed }

internal sealed record CompanionSigningResult(CompanionSigningState State, string? CertificateChainPem, string? Failure);

// cert-manager holds the CA keys and signs; the server creates a CertificateRequest and reads its
// status. A deterministic name makes every retry find the same request.
internal interface ICompanionCertificateSigner
{
    Task<CompanionSigningResult> SubmitAsync(string requestName, byte[] csrDer, string issuerName, CancellationToken cancellationToken);
    Task DeleteAsync(string requestName, CancellationToken cancellationToken);
}

internal sealed class KubernetesCertificateSigner(HttpsAutomationSettings settings, KubernetesApiClient api) : ICompanionCertificateSigner
{
    internal const string Duration = "2160h";
    private string Collection => $"apis/cert-manager.io/v1/namespaces/{Uri.EscapeDataString(settings.Namespace)}/certificaterequests";

    internal object Request(string requestName, byte[] csrDer, string issuerName) => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "CertificateRequest",
        metadata = new
        {
            name = requestName,
            @namespace = settings.Namespace,
            labels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["app.kubernetes.io/part-of"] = "harness",
                ["app.kubernetes.io/component"] = "device-credential",
                ["app.kubernetes.io/managed-by"] = "harness-server"
            }
        },
        spec = new
        {
            request = Convert.ToBase64String(Encoding.ASCII.GetBytes(CompanionCertificates.ToPem("CERTIFICATE REQUEST", csrDer))),
            issuerRef = new { name = issuerName, kind = "Issuer", group = "cert-manager.io" },
            isCA = false,
            duration = Duration,
            usages = new[] { "digital signature", "client auth" }
        }
    };

    public async Task<CompanionSigningResult> SubmitAsync(string requestName, byte[] csrDer, string issuerName, CancellationToken cancellationToken)
    {
        var body = Request(requestName, csrDer, issuerName);
        await api.CreateAsync(Collection, body, cancellationToken);
        using var document = await api.GetAsync($"{Collection}/{Uri.EscapeDataString(requestName)}", cancellationToken);
        if (document is null) return new(CompanionSigningState.Pending, null, null);
        return ReadStatus(document.RootElement, csrDer);
    }

    public Task DeleteAsync(string requestName, CancellationToken cancellationToken) =>
        api.DeleteAsync($"{Collection}/{Uri.EscapeDataString(requestName)}", cancellationToken);

    internal static CompanionSigningResult ReadStatus(JsonElement resource, byte[] csrDer)
    {
        if (!resource.TryGetProperty("spec", out var spec) || !spec.TryGetProperty("request", out var request)
            || request.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("cert-manager returned an invalid CertificateRequest.");
        var expected = Convert.ToBase64String(Encoding.ASCII.GetBytes(CompanionCertificates.ToPem("CERTIFICATE REQUEST", csrDer)));
        if (request.GetString() != expected)
            return new(CompanionSigningState.Failed, null, "A different certificate request already uses this operation's name.");
        if (!resource.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
            return new(CompanionSigningState.Pending, null, null);
        if (status.TryGetProperty("conditions", out var conditions) && conditions.ValueKind == JsonValueKind.Array)
            foreach (var condition in conditions.EnumerateArray())
            {
                var type = condition.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
                var value = condition.TryGetProperty("status", out var statusValue) ? statusValue.GetString() : null;
                var reason = condition.TryGetProperty("reason", out var reasonValue) ? reasonValue.GetString() : null;
                var message = condition.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : null;
                if (type == "Denied" && value == "True")
                    return new(CompanionSigningState.Failed, null, TextBounds.Truncate(message ?? "cert-manager denied the request.", 500));
                if (type == "Ready" && value == "False" && reason == "Failed")
                    return new(CompanionSigningState.Failed, null, TextBounds.Truncate(message ?? "cert-manager could not sign the request.", 500));
            }
        if (status.TryGetProperty("certificate", out var certificate) && certificate.ValueKind == JsonValueKind.String
            && certificate.GetString() is { Length: > 0 } encoded)
            return new(CompanionSigningState.Issued, Encoding.ASCII.GetString(Convert.FromBase64String(encoded)), null);
        return new(CompanionSigningState.Pending, null, null);
    }
}
