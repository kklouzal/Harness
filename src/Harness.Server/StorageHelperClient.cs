using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Harness.Storage;

/// <summary>A storage-helper call that did not produce a result; <see cref="Code"/> is a protocol or transport code.</summary>
internal sealed class StorageHelperException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    internal const string Unavailable = "helper_unavailable";
    internal const string Timeout = "helper_timeout";
    internal const string InvalidResponse = "helper_invalid_response";

    internal string Code { get; } = code;
}

/// <summary>The privileged storage-mount helper (docs/remote-storage.md), as the server uses it.</summary>
internal interface IStorageHelper
{
    Task<StorageMountStatus> MountAsync(Guid ownerId, Guid projectId, RemoteStorageSettings settings, SmbCredential? credential, CancellationToken cancellationToken);

    Task<StorageMountStatus> GetStatusAsync(Guid ownerId, Guid projectId, bool probe, CancellationToken cancellationToken);

    Task<StorageMountList> ListAsync(CancellationToken cancellationToken);

    Task<StorageUnmountResult> UnmountAsync(Guid ownerId, Guid projectId, bool force, bool removeMountPoint, CancellationToken cancellationToken);

    Task<GitCompatibilityReport> CheckGitCompatibilityAsync(Guid ownerId, Guid projectId, CancellationToken cancellationToken);

    /// <summary>Removes a purged owner's root-owned directories, once the server has deleted everything it can.</summary>
    Task<StorageOwnerRetirement> RetireOwnerAsync(Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>
/// Typed client for the helper's Unix-socket protocol (<see cref="StorageHelperProtocol"/>). Every
/// call has its own deadline covering the helper's bounded child processes; the helper never
/// lets a stalled share block its request threads, so a deadline here means the helper itself is
/// unhealthy. The bearer token is re-read once after a 401, because a restarted helper rotates it
/// (a 401 is decided before any effect, so the retry cannot repeat one).
/// </summary>
internal sealed class StorageHelperClient : IStorageHelper, IDisposable
{
    internal static readonly TimeSpan MountDeadline = TimeSpan.FromSeconds(75);
    internal static readonly TimeSpan StatusDeadline = TimeSpan.FromSeconds(20);
    // The helper's worst unmount: a normal unmount and four forced detaches of stacked mounts,
    // each a 10 s child plus its 2 s kill grace (60 s), so the server never abandons one mid-way.
    internal static readonly TimeSpan UnmountDeadline = TimeSpan.FromSeconds(75);
    internal static readonly TimeSpan CompatibilityDeadline = TimeSpan.FromSeconds(50);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
        AllowDuplicateProperties = false
    };
    private readonly HttpClient _client;
    private readonly string _tokenPath;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;

    internal StorageHelperClient(ProjectStorageSettings settings)
        : this(new HttpClient(UnixSocketHttp.Handler(settings.HelperSocketPath))
        {
            BaseAddress = new Uri("http://harness-storage-helper/")
        }, settings.HelperTokenPath)
    {
    }

    internal StorageHelperClient(HttpClient client, string tokenPath)
    {
        _client = client;
        _client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        _client.MaxResponseContentBufferSize = StorageHelperProtocol.MaximumResponseBytes;
        _tokenPath = tokenPath;
    }

    public Task<StorageMountStatus> MountAsync(Guid ownerId, Guid projectId, RemoteStorageSettings settings, SmbCredential? credential,
        CancellationToken cancellationToken) =>
        SendAsync<StorageMountStatus>(() => new(HttpMethod.Post, Route(ownerId, projectId))
        {
            Content = JsonContent.Create(new StorageMountRequest(settings, credential), options: Json)
        }, MountDeadline, cancellationToken);

    public Task<StorageMountStatus> GetStatusAsync(Guid ownerId, Guid projectId, bool probe, CancellationToken cancellationToken) =>
        SendAsync<StorageMountStatus>(() => new(HttpMethod.Get, $"{Route(ownerId, projectId)}?probe={(probe ? "true" : "false")}"),
            StatusDeadline, cancellationToken);

    public Task<StorageMountList> ListAsync(CancellationToken cancellationToken) =>
        SendAsync<StorageMountList>(() => new(HttpMethod.Get, "v1/mounts"), StatusDeadline, cancellationToken);

    public Task<StorageUnmountResult> UnmountAsync(Guid ownerId, Guid projectId, bool force, bool removeMountPoint, CancellationToken cancellationToken) =>
        SendAsync<StorageUnmountResult>(() => new(HttpMethod.Delete,
                $"{Route(ownerId, projectId)}?force={(force ? "true" : "false")}&removeMountPoint={(removeMountPoint ? "true" : "false")}"),
            UnmountDeadline, cancellationToken);

    public Task<GitCompatibilityReport> CheckGitCompatibilityAsync(Guid ownerId, Guid projectId, CancellationToken cancellationToken) =>
        SendAsync<GitCompatibilityReport>(() => new(HttpMethod.Post, $"{Route(ownerId, projectId)}/compatibility"),
            CompatibilityDeadline, cancellationToken);

    public Task<StorageOwnerRetirement> RetireOwnerAsync(Guid ownerId, CancellationToken cancellationToken) =>
        SendAsync<StorageOwnerRetirement>(() => new(HttpMethod.Post, $"v1/owners/{ownerId:D}/retire"), UnmountDeadline, cancellationToken);

    private static string Route(Guid ownerId, Guid projectId) =>
        ownerId == Guid.Empty || projectId == Guid.Empty
            ? throw new ArgumentException("An owner and a project ID are required.")
            : $"v1/owners/{ownerId:D}/mounts/{projectId:D}";

    private async Task<T> SendAsync<T>(Func<HttpRequestMessage> create, TimeSpan budget, CancellationToken caller)
    {
        using var deadline = new CancellationTokenSource(budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, caller);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var token = await TokenAsync(reload: attempt > 0, linked.Token);
                using var request = create();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _client.SendAsync(request, linked.Token);
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
                var body = await response.Content.ReadAsStringAsync(linked.Token);
                if (response.IsSuccessStatusCode)
                    return Deserialize<T>(body) ?? throw new StorageHelperException(StorageHelperException.InvalidResponse,
                        "The storage-mount helper returned an empty response.");
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new StorageHelperException(StorageHelperException.Unavailable,
                        "The storage-mount helper rejected the server's control token.");
                var error = Deserialize<StorageHelperError>(body)
                            ?? throw new StorageHelperException(StorageHelperException.InvalidResponse,
                                $"The storage-mount helper returned HTTP {(int)response.StatusCode} without an error description.");
                if (error.Error == StorageHelperProtocol.InvalidRequest)
                    throw new RemoteStorageValidationException(error.Field ?? "settings", error.Message);
                throw new StorageHelperException(error.Error, error.Message);
            }
        }
        catch (OperationCanceledException failure) when (deadline.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw new StorageHelperException(StorageHelperException.Timeout,
                $"The storage-mount helper did not answer within {budget.TotalSeconds:0} s.", failure);
        }
        catch (HttpRequestException failure)
        {
            throw new StorageHelperException(StorageHelperException.Unavailable,
                $"The storage-mount helper is unavailable: {failure.Message}", failure);
        }
    }

    private static T? Deserialize<T>(string body)
    {
        try { return JsonSerializer.Deserialize<T>(body, Json); }
        catch (JsonException failure)
        {
            throw new StorageHelperException(StorageHelperException.InvalidResponse,
                "The storage-mount helper returned a malformed response.", failure);
        }
    }

    private async Task<string> TokenAsync(bool reload, CancellationToken cancellationToken)
    {
        if (!reload && Volatile.Read(ref _token) is { } cached) return cached;
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (!reload && _token is { } loaded) return loaded;
            string token;
            try { token = (await File.ReadAllTextAsync(_tokenPath, cancellationToken)).Trim(); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                throw new StorageHelperException(StorageHelperException.Unavailable,
                    $"The storage-mount helper control token is unavailable ({failure.Message}); is the helper deployed on this node?", failure);
            }
            if (token.Length < StorageHelperProtocol.MinimumTokenLength)
                throw new StorageHelperException(StorageHelperException.Unavailable, "The storage-mount helper control token is invalid.");
            Volatile.Write(ref _token, token);
            return token;
        }
        finally { _tokenGate.Release(); }
    }

    public void Dispose()
    {
        _client.Dispose();
        _tokenGate.Dispose();
    }
}
