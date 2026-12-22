using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

// The bounded, CA-pinned Kubernetes API access shared by managed HTTPS, device certificate
// issuance, the trust reconciler and the root rotator. Every call has a 15-second deadline that
// covers headers and body; responses are parsed only below MaxApiResponseBytes.
internal sealed class KubernetesApiClient : IDisposable
{
    internal const int MaxApiResponseBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _clientLock = new();
    private readonly Uri _baseUrl;
    private readonly string _tokenPath;
    private readonly string _caCertificatePath;
    private readonly string _fieldManager;
    private HttpClient? _client;

    internal KubernetesApiClient(Uri baseUrl, string tokenPath, string caCertificatePath, string fieldManager, HttpClient? client = null)
    {
        _baseUrl = baseUrl;
        _tokenPath = tokenPath;
        _caCertificatePath = caCertificatePath;
        _fieldManager = fieldManager;
        _client = client;
    }

    // Server-side apply needs create and patch; the admission policy pins what either may write.
    internal async Task ApplyAsync(string path, object resource, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(
            HttpMethod.Patch, $"{path}?fieldManager={_fieldManager}&force=true", cancellationToken);
        request.Content = JsonContent(resource, "application/apply-patch+yaml");
        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
    }

    // A merge patch, normally carrying metadata.resourceVersion so a concurrent writer is detected.
    // Returns false on 409 Conflict; the caller rereads and decides again.
    internal async Task<bool> MergePatchAsync(string path, object patch, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(
            HttpMethod.Patch, $"{path}?fieldManager={_fieldManager}", cancellationToken);
        request.Content = JsonContent(patch, "application/merge-patch+json");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
        return true;
    }

    // True when this call created the object; false when it already existed. AlreadyExists is
    // what makes deterministic names idempotent (section 5.2 of the companion specification). A dry
    // run gives the same answer through admission and writes nothing.
    internal async Task<bool> CreateAsync(string collectionPath, object resource, CancellationToken cancellationToken, bool dryRun = false)
    {
        using var request = await CreateRequestAsync(
            HttpMethod.Post, $"{collectionPath}?fieldManager={_fieldManager}{(dryRun ? "&dryRun=All" : "")}", cancellationToken);
        request.Content = JsonContent(resource, "application/json");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
        return true;
    }

    internal async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Get, path, cancellationToken);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
        return await ReadApiDocumentAsync(response.Content, cancellationToken);
    }

    internal async Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Delete, path, cancellationToken);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
    }

    // Deletes only that exact incarnation: a recycled name with another UID answers 409, which this reports.
    internal async Task DeleteWithUidAsync(string path, string uid, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Delete, path, cancellationToken);
        request.Content = JsonContent(new
        {
            apiVersion = "v1",
            kind = "DeleteOptions",
            preconditions = new { uid }
        }, "application/json");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        if (!response.IsSuccessStatusCode) await ThrowApiFailureAsync(response, cancellationToken);
    }

    private static ByteArrayContent JsonContent(object resource, string mediaType)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(resource, JsonOptions)));
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return content;
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method, string path, CancellationToken cancellationToken)
    {
        var token = (await File.ReadAllTextAsync(_tokenPath, cancellationToken)).Trim();
        if (token.Length is < 20 or > 32_768 || token.Any(char.IsControl))
            throw new InvalidDataException("The Kubernetes service-account token is invalid.");
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return await Client.SendAsync(request, timeout.Token);
    }

    private static async Task ThrowApiFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var detail = string.Empty;
        try
        {
            using var document = await ReadApiDocumentAsync(response.Content, cancellationToken);
            if (document.RootElement.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String)
                detail = TextBounds.Truncate(message.GetString() ?? string.Empty, 500);
        }
        catch (Exception exception) when (
            exception is JsonException or InvalidOperationException or InvalidDataException or IOException)
        {
            // Kubernetes status details are optional diagnostics.
        }
        throw new HttpRequestException(
            $"Kubernetes API returned HTTP {(int)response.StatusCode}" + (detail.Length > 0 ? $": {detail}" : "."),
            null,
            response.StatusCode);
    }

    internal static async Task<JsonDocument> ReadApiDocumentAsync(HttpContent content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Headers.ContentLength is long length && length > MaxApiResponseBytes)
            throw new InvalidDataException($"Kubernetes API response exceeded the {MaxApiResponseBytes}-byte limit.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(
            stream,
            MaxApiResponseBytes,
            static () => new InvalidDataException($"Kubernetes API response exceeded the {MaxApiResponseBytes}-byte limit."));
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
            lock (_clientLock) return _client ??= CreateClient();
        }
    }

    private HttpClient CreateClient()
    {
        var trusted = new X509Certificate2Collection();
        trusted.ImportFromPem(File.ReadAllText(_caCertificatePath));
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, presented, errors) =>
            certificate is not null
            && !errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
            && !errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)
            && IsTrusted(certificate, presented?.ChainPolicy.ExtraStore, trusted);
        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = _baseUrl,
            Timeout = Timeout.InfiniteTimeSpan,
            // SendAsync intentionally uses ResponseContentRead so its 15-second token
            // covers both headers and body. Bound that buffering before parsing, then keep
            // the stream wrapper as defense against alternate/internal content sources.
            MaxResponseContentBufferSize = MaxApiResponseBytes
        };
    }

    // ca.crt is a bundle: a cluster whose CA is being rotated lists the old and the new root, and one with its own
    // intermediate CA lists that before its root. The server may also send intermediates with its certificate.
    internal static bool IsTrusted(X509Certificate certificate, X509Certificate2Collection? intermediates, X509Certificate2Collection trusted)
    {
        using var presented = new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(trusted);
        if (intermediates is not null) chain.ChainPolicy.ExtraStore.AddRange(intermediates);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(presented);
    }

    public void Dispose()
    {
        lock (_clientLock)
        {
            _client?.Dispose();
            _client = null;
        }
    }
}
