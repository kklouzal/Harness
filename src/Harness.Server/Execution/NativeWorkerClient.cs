using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

/// <summary>The exact identity a native worker proves after authenticating.</summary>
internal sealed record NativeWorkerIdentity(Guid Owner, Guid Generation, string PodUid, int Protocol, RuntimeIdentity Runtime);

/// <summary>The authenticated, typed bridge to one generation's native-provider worker over its Unix socket.</summary>
internal sealed class NativeWorkerClient : INativeWorkerClient, IDisposable
{
    internal const int ProtocolVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _client;
    private readonly string _tokenPath;
    private string? _token;

    internal NativeWorkerClient(string socketPath, string tokenPath)
    {
        _tokenPath = tokenPath;
        _client = new HttpClient(UnixSocketHttp.Handler(socketPath))
        {
            BaseAddress = new Uri("http://harness-native-worker/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private async Task AuthorizeAsync(CancellationToken cancellationToken)
    {
        if (_token is not null) return;
        _token = (await File.ReadAllTextAsync(_tokenPath, cancellationToken)).Trim();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
    }

    internal async Task<NativeWorkerIdentity> GetIdentityAsync(CancellationToken cancellationToken)
    {
        await AuthorizeAsync(cancellationToken);
        return await _client.GetFromJsonAsync<NativeWorkerIdentity>("v1/identity", Json, cancellationToken)
            ?? throw new InvalidOperationException("The native worker returned no identity.");
    }

    public async Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken)
    {
        await AuthorizeAsync(cancellationToken);
        return await _client.GetFromJsonAsync<NativeWorkerState>("v1/state", Json, cancellationToken)
            ?? throw new InvalidOperationException("The native worker returned no state.");
    }

    public void Dispose() => _client.Dispose();
}
