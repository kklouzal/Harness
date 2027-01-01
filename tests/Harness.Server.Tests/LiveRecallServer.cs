using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The embedding and reranking server of the opt-in recall measurements (ActiveMemoryCalibrationLiveTests,
/// MemorySearchLiveTests), chosen by environment: <c>HARNESS_TEST_ACTIVE_MEMORY_EMBEDDING_URL</c>, <c>_RERANKER_URL</c>, and
/// optionally <c>_EMBEDDING_MODEL</c>, <c>_RERANKER_MODEL</c> and <c>_KEY</c>, a bearer key read from the environment only.
/// The server may be somebody else's: at most two requests at a time, of at most 32 texts to embed or 64 to rerank, and none
/// after the third refusal in a row. With a file, every answer is kept there, so that a repeated run asks for nothing twice.
/// </summary>
internal sealed class LiveRecallServer(string embeddingUrl, string rerankerUrl, string? answers = null) : HttpMessageHandler, IHttpClientFactory
{
    internal const string Variables = "HARNESS_TEST_ACTIVE_MEMORY_EMBEDDING_URL and HARNESS_TEST_ACTIVE_MEMORY_RERANKER_URL";
    internal const int MaximumTexts = 32;
    internal const int MaximumDocuments = 64;
    private const int MaximumRefusals = 3;

    private sealed record Answer(string Key, string? Vector, string? Body, double Milliseconds);

    private readonly HttpMessageInvoker _server = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly SemaphoreSlim _atOnce = new(2);
    private readonly Dictionary<string, Answer> _answers = Read(answers);
    private int _refusals;

    internal string EmbeddingUrl { get; } = embeddingUrl;
    internal string RerankerUrl { get; } = rerankerUrl;
    internal string EmbeddingModel { get; } = Setting("EMBEDDING_MODEL") ?? "embeddinggemma2";
    internal string RerankerModel { get; } = Setting("RERANKER_MODEL") ?? "qwen3-reranker";
    /// <summary>How long the server took for the last rerank request, as measured when it was sent.</summary>
    internal double RerankMilliseconds { get; private set; }
    internal int Requests { get; private set; }
    /// <summary>Rerank requests so far, those answered from the file included.</summary>
    internal int Reranks { get; private set; }

    internal static string? Setting(string name) =>
        Environment.GetEnvironmentVariable("HARNESS_TEST_ACTIVE_MEMORY_" + name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    // A transport disposes its client; the handler and its connections outlive it.
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>Asks for the vectors of <paramref name="texts"/> in full batches ahead of the code that needs them one by one.</summary>
    internal async Task WarmAsync(ProviderConfig provider, IEnumerable<string> texts, CancellationToken token)
    {
        var transport = new OpenAiEmbeddingTransport(this);
        foreach (var batch in texts.Distinct(StringComparer.Ordinal).Chunk(MaximumTexts))
            await transport.EmbedBatchAsync(provider, batch, provider.EmbeddingDimensions!.Value, token);
    }

    /// <summary>The vectors of Wiki pages as the index worker asks for them, page by page.</summary>
    internal Task WarmAsync(ProviderConfig provider, IEnumerable<(string Title, string Markdown)> pages, CancellationToken token) =>
        WarmAsync(provider, pages.SelectMany(page => WikiPassages.Split(page.Title, page.Markdown).Select(passage =>
            EmbeddingTaskFormats.Document(provider, page.Title, WikiPassages.EmbeddingText(passage.Header, passage.Content)))), token);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(token);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var model = root.GetProperty("model").GetString()!;
        if (!root.TryGetProperty("input", out var input))
        {
            Assert.InRange(root.GetProperty("documents").GetArrayLength(), 1, MaximumDocuments);
            if (!_answers.TryGetValue(Key(body), out var reranked))
            {
                var (scores, milliseconds) = await AskAsync(request.RequestUri!, body, token);
                reranked = Keep(new(Key(body), null, scores, milliseconds));
            }
            RerankMilliseconds = reranked.Milliseconds;
            Reranks++;
            return Json(reranked.Body!);
        }
        string[] texts = input.ValueKind == JsonValueKind.Array ? [.. input.EnumerateArray().Select(item => item.GetString()!)] : [input.GetString()!];
        Assert.InRange(texts.Length, 1, MaximumTexts);
        if (answers is null) return Json((await AskAsync(request.RequestUri!, body, token)).Body);
        string[] keys = [.. texts.Select(text => Key(Encoding.UTF8.GetBytes(model + "\n" + text)))];
        int[] missing = [.. Enumerable.Range(0, texts.Length).Where(index => !_answers.ContainsKey(keys[index]))];
        if (missing.Length > 0)
        {
            var (given, time) = await AskAsync(request.RequestUri!,
                JsonSerializer.SerializeToUtf8Bytes(new { model, input = missing.Select(index => texts[index]) }), token);
            using var vectors = JsonDocument.Parse(given);
            foreach (var item in vectors.RootElement.GetProperty("data").EnumerateArray())
                Keep(new(keys[missing[item.GetProperty("index").GetInt32()]], item.GetProperty("embedding").GetRawText(), null, time));
        }
        return Json($$"""{"data":[{{string.Join(',', keys.Select((key, index) => $$"""{"index":{{index}},"embedding":{{_answers[key].Vector}}}"""))}}]}""");
    }

    private async Task<(string Body, double Milliseconds)> AskAsync(Uri uri, byte[] body, CancellationToken token)
    {
        await _atOnce.WaitAsync(token);
        try
        {
            if (_refusals >= MaximumRefusals) throw new InvalidOperationException("The server refused several requests in a row: nothing more is sent.");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (Setting("KEY") is { } key) request.Headers.Authorization = new("Bearer", key);
            Requests++;
            var started = Stopwatch.GetTimestamp();
            using var response = await _server.SendAsync(request, token);
            var text = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode)
            {
                _refusals++;
                throw new HttpRequestException($"The server answered {(int)response.StatusCode}.", null, response.StatusCode);
            }
            _refusals = 0;
            return (text, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            _atOnce.Release();
        }
    }

    private Answer Keep(Answer answer)
    {
        if (answers is null) return answer;
        lock (_answers)
        {
            _answers[answer.Key] = answer;
            File.AppendAllText(answers, JsonSerializer.Serialize(answer) + "\n");
        }
        return answer;
    }

    private static Dictionary<string, Answer> Read(string? path) => path is null || !File.Exists(path) ? []
        : File.ReadLines(path).Select(line => JsonSerializer.Deserialize<Answer>(line)!).GroupBy(answer => answer.Key)
            .ToDictionary(same => same.Key, same => same.Last(), StringComparer.Ordinal);

    private static string Key(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _server.Dispose();
            _atOnce.Dispose();
        }
        base.Dispose(disposing);
    }
}
