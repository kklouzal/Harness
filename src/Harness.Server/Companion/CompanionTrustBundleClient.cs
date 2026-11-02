using System.Text.Json;

internal sealed record TrustBundleRead(TrustBundleDocument Document, string ResourceVersion);

// Reads and writes the harness-trust-bundle ConfigMap. Updates carry the observed resourceVersion:
// the server and the rotator both write it, and neither may overwrite what it has not read.
internal sealed class CompanionTrustBundleClient(string targetNamespace, KubernetesApiClient api)
{
    private string CollectionPath => $"api/v1/namespaces/{Uri.EscapeDataString(targetNamespace)}/configmaps";
    private string ResourcePath => $"{CollectionPath}/{TrustBundleDocument.ConfigMapName}";

    internal async Task<TrustBundleRead?> ReadAsync(CancellationToken cancellationToken)
    {
        using var resource = await api.GetAsync(ResourcePath, cancellationToken);
        if (resource is null) return null;
        var root = resource.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty(TrustBundleDocument.DocumentKey, out var document)
            || document.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("metadata", out var metadata)
            || !metadata.TryGetProperty("resourceVersion", out var version)
            || version.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("The trust bundle ConfigMap has no document.");
        return new TrustBundleRead(TrustBundleDocument.Parse(document.GetString()!), version.GetString()!);
    }

    internal Task<bool> CreateAsync(TrustBundleDocument document, CancellationToken cancellationToken) =>
        api.CreateAsync(CollectionPath, new
        {
            apiVersion = "v1",
            kind = "ConfigMap",
            metadata = new
            {
                name = TrustBundleDocument.ConfigMapName,
                @namespace = targetNamespace,
                labels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["app.kubernetes.io/name"] = "harness",
                    ["app.kubernetes.io/component"] = "trust",
                    ["app.kubernetes.io/part-of"] = "harness"
                }
            },
            data = document.RenderData()
        }, cancellationToken);

    // False when another writer changed the bundle first; the caller rereads and decides again.
    internal Task<bool> UpdateAsync(TrustBundleDocument document, string resourceVersion, CancellationToken cancellationToken) =>
        api.MergePatchAsync(ResourcePath, new
        {
            metadata = new { resourceVersion },
            data = document.RenderData()
        }, cancellationToken);
}
