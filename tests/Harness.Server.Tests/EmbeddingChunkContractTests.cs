using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using Npgsql;

namespace Harness.Server.Tests;

public sealed class EmbeddingChunkContractTests
{
    private static readonly Func<string, string> Plain = text => text;

    [Fact]
    public void WindowsPreserveAllTokensAndNativeStrictBoundary()
    {
        var tokens = Enumerable.Range(0, 42_773).ToArray();
        var windows = OpenAiEmbeddingTransport.TokenWindows(tokens, 32_768);
        Assert.Equal([32_767, 10_006], windows.Select(window => window.Length));
        Assert.Equal(tokens, windows.SelectMany(window => window));
        Assert.All(windows, window => Assert.True(window.Length < 32_768));
        Assert.Equal([3, 1], OpenAiEmbeddingTransport.TokenWindows([1, 2, 3, 4], 4).Select(window => window.Length));
    }

    [Fact]
    public void InvalidOrExhaustedWindowInputsFailInsteadOfClipping()
    {
        Assert.Throws<ArgumentException>(() => OpenAiEmbeddingTransport.TokenWindows([], 4));
        Assert.Throws<ArgumentException>(() => OpenAiEmbeddingTransport.TokenWindows([-1], 4));
        Assert.Throws<ArgumentException>(() => OpenAiEmbeddingTransport.TokenWindows([1], 1));
        Assert.Throws<ArgumentException>(() => OpenAiEmbeddingTransport.TokenWindows(new int[33], 2));
        Assert.Throws<ArgumentException>(() => OpenAiEmbeddingTransport.TokenWindows(new int[HarnessProviderLimits.MaxEmbeddingInputTokens + 1], 4));
    }

    [Fact]
    public void RejectionParserAcceptsEqualityButNeverEchoesUntrustedContent()
    {
        var context = EmbeddingProviderFailure.FromBody(HttpStatusCode.BadRequest, Encoding.UTF8.GetBytes("""
            {"error":{"type":"exceed_context_size_error","message":"request (32768 tokens) exceeds the available context size (32768 tokens), private tail"}}
            """));
        Assert.Equal("context_exceeded", context.ErrorCode); Assert.Equal(32_768, context.ContextLimit);
        Assert.Equal(32_768, context.RequestedTokens); Assert.DoesNotContain("private", context.Message);
        foreach (var body in new[] { "not json", "{\"error\":{\"type\":\"private secret\",\"message\":\"private secret\"}}", "{\"error\":{\"type\":\"x\",\"type\":\"exceed_context_size_error\"}}" })
        {
            var failure = EmbeddingProviderFailure.FromBody(HttpStatusCode.BadRequest, Encoding.UTF8.GetBytes(body));
            Assert.Equal("http_400", failure.ErrorCode); Assert.DoesNotContain("private", failure.Message);
        }
    }

    // ProviderOne's refusal (tests/test_companion_serving.py there): OpenAI's code in error.code, its own type beside it.
    [Fact]
    public void ARefusalWithOpenAisCodeIsSplitAsText()
    {
        var refused = EmbeddingProviderFailure.FromBody(HttpStatusCode.BadRequest, Encoding.UTF8.GetBytes(TooLong("input[1] has 9145")));
        Assert.Equal(("context_exceeded", true, (int?)8_192, (long?)9_145),
            (refused.ErrorCode, refused.SplitAsText, refused.ContextLimit, refused.RequestedTokens));
        Assert.False(refused.Transient);
        // Without a count, or with one that contradicts itself, it is still that refusal; nothing of the message survives.
        foreach (var problem in new[] { "input takes more", "input has 12 private words", "input has 8192", "input has 99999999999999999999" })
        {
            var unnumbered = EmbeddingProviderFailure.FromBody(HttpStatusCode.BadRequest, Encoding.UTF8.GetBytes(TooLong(problem)));
            Assert.Equal(("context_exceeded", true, null, null),
                (unnumbered.ErrorCode, unnumbered.SplitAsText, unnumbered.ContextLimit, unnumbered.RequestedTokens));
            Assert.DoesNotContain("private", unnumbered.Message);
        }
        var native = EmbeddingProviderFailure.FromBody(HttpStatusCode.BadRequest, Encoding.UTF8.GetBytes(
            """{"error":{"code":400,"type":"exceed_context_size_error","message":"request (9 tokens) exceeds the available context size (8 tokens)"}}"""));
        Assert.Equal(("context_exceeded", false), (native.ErrorCode, native.SplitAsText));
        var other = EmbeddingProviderFailure.FromBody(HttpStatusCode.BadRequest, Encoding.UTF8.GetBytes(
            """{"error":{"code":"model_not_found","type":"invalid_request_error","message":"maximum context length is 8 tokens for this model; input has 9"}}"""));
        Assert.Equal(("http_400", false, null), (other.ErrorCode, other.SplitAsText, other.ContextLimit));
    }

    [Fact]
    public void TextPartsAreTheWholeTextCutAtLinesOrWords()
    {
        var lines = string.Concat(Enumerable.Range(0, 400).Select(line => $"line {line} of the text\n"));
        var words = lines.Replace('\n', ' ');
        var solid = string.Concat(Enumerable.Repeat("\U0001F408", 501)); // Surrogate pairs only.
        foreach (var text in new[] { lines, words, solid, "ab", new string(' ', 9_000) + "end" })
            foreach (var count in new[] { 1, 2, 3, 7, 32 })
            {
                var parts = OpenAiEmbeddingTransport.TextParts(text, count);
                Assert.InRange(parts.Count, 1, count);
                Assert.Equal(text.Trim(), string.Concat(parts).Trim());
                Assert.All(parts, part => Assert.False(string.IsNullOrWhiteSpace(part) || char.IsLowSurrogate(part[0]) || char.IsHighSurrogate(part[^1])));
            }
        Assert.All(OpenAiEmbeddingTransport.TextParts(lines, 7), part => Assert.EndsWith("\n", part));
        Assert.All(OpenAiEmbeddingTransport.TextParts(words, 7), part => Assert.EndsWith(" ", part));
        Assert.All(OpenAiEmbeddingTransport.TextParts(lines, 7), part => Assert.InRange(part.Length, lines.Length / 7 * 3 / 4, lines.Length / 7 * 5 / 4));
    }

    // A server that counts words as tokens and holds 8 of them; dense text has a token per letter.
    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.TensorFold)]
    public async Task ATextThatIsTooLongForProviderOneIsSplitUntilEveryPartFits(string type)
    {
        var requests = new List<string[]>();
        var dimensions = 2;
        var transport = new OpenAiEmbeddingTransport(new Factory(async (request, token) =>
        {
            Assert.Equal("/prefix/v1/embeddings", request.RequestUri!.AbsolutePath); // Never /props or /tokenize.
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var input = body.RootElement.GetProperty("input");
            var single = input.ValueKind == JsonValueKind.String;
            var texts = single ? [input.GetString()!] : input.EnumerateArray().Select(item => item.GetString()!).ToArray();
            requests.Add(texts);
            for (var index = 0; index < texts.Length; index++)
                if (Tokens(texts[index]) is > 8 and var count)
                    return new(HttpStatusCode.BadRequest) { Content = new StringContent(TooLong($"input{(single ? "" : $"[{index}]")} has {count}", 8), Encoding.UTF8, "application/json") };
            return Json($"{{\"data\":[{string.Join(',', texts.Select((text, index) => $"{{\"index\":{index},\"embedding\":[{Tokens(text)}{string.Concat(Enumerable.Repeat(",1", dimensions - 1))}]}}"))}]}}");
        }));
        var provider = Provider() with { Type = type };

        // 20 tokens: three parts would do, four leave room.
        var even = string.Join(' ', Enumerable.Repeat("word", 20));
        var vectors = await transport.EmbedChunksAsync(provider, even, Plain, 2, TestContext.Current.CancellationToken);
        Assert.Equal([1, 4], requests.Select(texts => texts.Length));
        Assert.Equal(even, string.Concat(requests[1]));
        Assert.Equal(requests[1].Select(text => (float)Tokens(text)), vectors.Select(vector => vector[0]));

        // The end holds most of the tokens, so the parts are halved until they fit; the vectors are of one split only.
        requests.Clear();
        var uneven = string.Join(' ', Enumerable.Repeat("wordwordword", 8)) + " " + string.Join(' ', Enumerable.Repeat("a", 40));
        vectors = await transport.EmbedChunksAsync(provider, uneven, Plain, 2, TestContext.Current.CancellationToken);
        Assert.Equal([1, 8, 16], requests.Select(texts => texts.Length));
        Assert.Equal(uneven, string.Concat(requests[^1]));
        Assert.Equal(16, vectors.Count);

        // In a batch the texts that fit stay whole.
        requests.Clear();
        var batch = await transport.EmbedBatchChunksAsync(provider, ["short", even, "also short"], Plain, 2, TestContext.Current.CancellationToken);
        Assert.Equal([1, 4, 1], batch.Select(chunks => chunks.Count));

        // Wide vectors need several requests for one split; a refusal in a later one discards the vectors before it.
        requests.Clear();
        dimensions = 3_072;
        var refusedLate = string.Join(' ', Enumerable.Repeat("wordwordwo", 98)) + " " + string.Join(' ', Enumerable.Repeat("after", 13));
        vectors = await transport.EmbedChunksAsync(provider, refusedLate, Plain, dimensions, TestContext.Current.CancellationToken);
        dimensions = 2;
        Assert.Equal([1, 14, 1, 14, 14, 2], requests.Select(texts => texts.Length));
        Assert.Equal(refusedLate, string.Concat(requests.Skip(3).SelectMany(texts => texts)));
        Assert.Equal(30, vectors.Count);

        // Thirty-two parts are the most: a text beyond them fails as too long, and for good.
        requests.Clear();
        var refused = await Assert.ThrowsAsync<EmbeddingProviderFailure>(() => transport.EmbedChunksAsync(provider,
            string.Join(' ', Enumerable.Repeat("word", 600)), Plain, 2, TestContext.Current.CancellationToken));
        Assert.Equal([1, 32], requests.Select(texts => texts.Length));
        Assert.Equal(600, refused.RequestedTokens);
        Assert.Equal(("permanent", "context_exceeded", false), (MemoryIndexFailurePolicy.Classify(refused).Kind,
            MemoryIndexFailurePolicy.Classify(refused).Code, MemoryIndexFailurePolicy.Classify(refused).Retryable));

        static int Tokens(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    // Each part is a document of its own to the model, so each has the whole format, with what stands after {text} too.
    [Theory]
    [InlineData("{}", null, "title: none | text: ", "")]
    [InlineData("""{"embeddingDocumentFormat":"[{title}] {text} [end]"}""", "On {text}", "[On {text}] ", " [end]")]
    public async Task EveryPartOfASplitTextHasTheDocumentFormat(string configuration, string? title, string before, string after)
    {
        var requests = new List<string[]>();
        var bodies = new List<string>();
        var transport = new OpenAiEmbeddingTransport(new Factory(async (request, token) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(token));
            using var body = JsonDocument.Parse(bodies[^1]);
            var input = body.RootElement.GetProperty("input");
            string[] texts = input.ValueKind == JsonValueKind.String ? [input.GetString()!] : [.. input.EnumerateArray().Select(item => item.GetString()!)];
            requests.Add(texts);
            if (texts.Select(Words).FirstOrDefault(count => count > 60) is > 0 and var words)
                return new(HttpStatusCode.BadRequest) { Content = new StringContent(TooLong($"input has {words}", 60), Encoding.UTF8, "application/json") };
            return Json($"{{\"data\":[{string.Join(',', texts.Select((_, index) => $"{{\"index\":{index},\"embedding\":[1,0]}}"))}]}}");
        }));
        var provider = Provider() with { ConfigurationJson = configuration };
        var format = EmbeddingTaskFormats.DocumentFormat(provider, title);
        var text = string.Join(' ', Enumerable.Range(0, 300).Select(word => word % 50 == 7 ? "{text}\n{title}" : $"word{word}"));

        // A text that fits is sent as it always was: one string, formatted.
        Assert.Single(await transport.EmbedChunksAsync(provider, "short text", format, 2, TestContext.Current.CancellationToken));
        Assert.Equal([$$"""{"model":"model","input":"{{before}}short text{{after}}"}"""], bodies);

        requests.Clear();
        var vectors = await transport.EmbedChunksAsync(provider, text, format, 2, TestContext.Current.CancellationToken);
        Assert.Equal([before + text + after], requests[0]);
        AssertParts(Assert.Single(requests.Skip(1)));
        Assert.Equal(requests[1].Length, vectors.Count);

        requests.Clear();
        var batch = await transport.EmbedBatchChunksAsync(provider, ["short", text, "also short"], format, 2, TestContext.Current.CancellationToken);
        Assert.Equal([1, vectors.Count, 1], batch.Select(chunks => chunks.Count));
        Assert.Equal([before + "short" + after, before + text + after, before + "also short" + after], requests[0]);
        Assert.Equal([before + "short" + after], requests[1]);
        AssertParts(requests[3]);
        Assert.Equal([before + "also short" + after], requests[4]);

        void AssertParts(string[] parts)
        {
            Assert.InRange(parts.Length, 2, HarnessProviderLimits.MaxEmbeddingChunks);
            Assert.All(parts, part => { Assert.StartsWith(before, part); Assert.EndsWith(after, part); });
            Assert.Equal(text, string.Concat(parts.Select(part => part[before.Length..^after.Length])));
        }

        static int Words(string text) => text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static string TooLong(string problem, int context = 8_192) => JsonSerializer.Serialize(new
    {
        error = new
        {
            message = $"This server's maximum context length is {context} tokens for this model; {problem}",
            type = "invalid_request_error",
            param = "input",
            code = "context_length_exceeded"
        }
    });

    [Fact]
    public void FailurePolicyBoundsTransientFailuresAndQuarantinesPermanentOnes()
    {
        Assert.Equal(8, MemoryIndexFailurePolicy.MaxAttempts);
        Assert.True(MemoryIndexFailurePolicy.Classify(EmbeddingProviderFailure.FromBody(HttpStatusCode.TooManyRequests, [])).Retryable);
        Assert.Equal("permanent", MemoryIndexFailurePolicy.Classify(EmbeddingProviderFailure.FromBody(HttpStatusCode.BadRequest, [])).Kind);
        Assert.False(MemoryIndexFailurePolicy.Classify(new ProviderProtocolException("private payload")).Retryable);
        Assert.DoesNotContain("private", MemoryIndexFailurePolicy.Classify(new Exception("private payload")).Error);
        Assert.Equal("configuration", MemoryIndexFailurePolicy.Classify(new EmbeddingConfigurationFailure("missing_provider")).Kind);
        var interrupted = new NpgsqlException("private storage details", new IOException("private transport details"));
        Assert.True(interrupted.IsTransient);
        var temporary = MemoryIndexFailurePolicy.Classify(interrupted);
        Assert.Equal("storage", temporary.Code); Assert.Equal("transient", temporary.Kind); Assert.True(temporary.Retryable);
        Assert.DoesNotContain("private", temporary.Error);
        // A PostgreSQL restart ends the connection with a code Npgsql does not call transient.
        Assert.Equal(temporary, MemoryIndexFailurePolicy.Classify(new PostgresException("terminating connection", "FATAL", "FATAL", "57P01")));
        var permanent = MemoryIndexFailurePolicy.Classify(new PostgresException("private constraint details", "ERROR", "ERROR", "23514"));
        Assert.Equal("unexpected", permanent.Kind); Assert.Equal("index_failure", permanent.Code); Assert.False(permanent.Retryable);
        Assert.DoesNotContain("private", permanent.Error);
    }

    [Fact]
    public async Task PhysicalBatchRejectionIsANonTransientContextLimit()
    {
        var batch = EmbeddingProviderFailure.FromBody(HttpStatusCode.InternalServerError,
            await BatchTooLarge(19_203, 8_192).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(("context_exceeded", (int?)8_192, (long?)19_203), (batch.ErrorCode, batch.ContextLimit, batch.RequestedTokens));
        Assert.False(batch.Transient);
        Assert.False(MemoryIndexFailurePolicy.Classify(batch).Retryable);
        foreach (var response in new[] { BatchTooLarge(19_203, 8_192, " private"), BatchTooLarge(8_192, 8_192) })
        {
            var generic = EmbeddingProviderFailure.FromBody(HttpStatusCode.InternalServerError,
                await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
            Assert.Equal("http_500", generic.ErrorCode); Assert.True(generic.Transient);
            Assert.DoesNotContain("private", generic.Message);
        }
    }

    [Fact]
    public async Task PhysicalBatchRejectionChunksBelowTheBatchSize()
    {
        var windows = new List<int[]>();
        var transport = new OpenAiEmbeddingTransport(new Factory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/props", StringComparison.Ordinal))
                return Json("{\"default_generation_settings\":{\"n_ctx\":8}}");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            if (request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal))
                return Json("{\"tokens\":[101,2,3,4,102]}");
            var input = body.RootElement.GetProperty("input");
            if (input.ValueKind == JsonValueKind.String) return BatchTooLarge(5, 3);
            windows.AddRange(input.EnumerateArray().Select(window => window.EnumerateArray().Select(value => value.GetInt32()).ToArray()));
            return Json("{\"data\":[" + string.Join(",", Enumerable.Range(0, input.GetArrayLength())
                .Select(index => $"{{\"index\":{index},\"embedding\":[1,0]}}")) + "]}");
        }));

        var vectors = await transport.EmbedChunksAsync(Provider(), "long source", Plain, 2, TestContext.Current.CancellationToken);

        // The physical batch (3), not the larger slot context (8), bounds every window.
        Assert.Equal(3, vectors.Count);
        Assert.Equal([[101, 2], [3, 4], [102]], windows);
    }

    [Fact]
    public async Task NativeChunkingRetainsSpecialTokensPrefixAndOrderedVectors()
    {
        var seen = new List<string>(); int tokenPosts = 0; int props = 0;
        var transport = new OpenAiEmbeddingTransport(new Factory(async (request, token) =>
        {
            seen.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath.EndsWith("/props", StringComparison.Ordinal))
            {
                Assert.Equal("/prefix/props", request.RequestUri.AbsolutePath); Assert.Equal(HttpMethod.Get, request.Method);
                props++; return Json("{\"default_generation_settings\":{\"n_ctx\":4}}");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            Assert.NotNull(request.Content.Headers.ContentLength);
            if (request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal))
            {
                Assert.Equal("/prefix/tokenize", request.RequestUri.AbsolutePath); Assert.Equal(HttpMethod.Post, request.Method);
                tokenPosts++; Assert.True(body.RootElement.GetProperty("add_special").GetBoolean());
                Assert.True(body.RootElement.GetProperty("parse_special").GetBoolean());
                Assert.Equal("document: full source", body.RootElement.GetProperty("content").GetString());
                return Json("{\"tokens\":[101,2,3,4,102]}");
            }
            Assert.Equal("/prefix/v1/embeddings", request.RequestUri.AbsolutePath);
            var input = body.RootElement.GetProperty("input");
            if (input.ValueKind == JsonValueKind.String) return Context(5, 4);
            Assert.Equal([101, 2, 3], input[0].EnumerateArray().Select(value => value.GetInt32()));
            Assert.Equal([4, 102], input[1].EnumerateArray().Select(value => value.GetInt32()));
            // Provider ordering is not trusted: indices determine final order.
            return Json("{\"data\":[{\"index\":1,\"embedding\":[0,1]},{\"index\":0,\"embedding\":[1,0]}]}");
        }));
        var vectors = await transport.EmbedChunksAsync(Provider(), "full source", text => "document: " + text, 2, TestContext.Current.CancellationToken);
        Assert.Equal([1f, 0f], vectors[0]); Assert.Equal([0f, 1f], vectors[1]);
        await transport.EmbedChunksAsync(Provider(), "full source", text => "document: " + text, 2, TestContext.Current.CancellationToken);
        Assert.Equal(1, props); Assert.Equal(2, tokenPosts);
        Assert.All(seen, path => Assert.StartsWith("/prefix/", path));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"tokens\":[-1]}")]
    [InlineData("{\"tokens\":[0.5]}")]
    [InlineData("{\"tokens\":[]}")]
    [InlineData("{\"tokens\":[1],\"tokens\":[2]}")]
    public async Task MalformedTokenizerResponsesNeverGenerateOrReturnPartialVectors(string tokenizerJson)
    {
        var transport = new OpenAiEmbeddingTransport(new Factory((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/props", StringComparison.Ordinal) ? Json("{\"default_generation_settings\":{\"n_ctx\":4}}") :
            request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal) ? Json(tokenizerJson) : Context(5, 4))));
        await Assert.ThrowsAsync<ProviderProtocolException>(() => transport.EmbedChunksAsync(Provider(), "input", Plain, 2, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IndependentCapacityChangeReplansOnceWithoutPartialResults()
    {
        var chunks = new List<int[]>(); int metadata = 0; int embedding = 0;
        var transport = new OpenAiEmbeddingTransport(new Factory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/props", StringComparison.Ordinal))
                return Json($"{{\"default_generation_settings\":{{\"n_ctx\":{(++metadata == 1 ? 4 : 3)}}}}}");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            if (request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal)) return Json("{\"tokens\":[1,2,3,4,5]}");
            embedding++;
            if (body.RootElement.GetProperty("input").ValueKind == JsonValueKind.String) return Context(5, 4);
            if (embedding == 2) return Context(3, 3);
            foreach (var window in body.RootElement.GetProperty("input").EnumerateArray()) chunks.Add(window.EnumerateArray().Select(id => id.GetInt32()).ToArray());
            return Json("{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":1,\"embedding\":[0,1]},{\"index\":2,\"embedding\":[1,1]}]}");
        }));
        Assert.Equal(3, (await transport.EmbedChunksAsync(Provider(), "source", Plain, 2, TestContext.Current.CancellationToken)).Count);
        Assert.Equal([2, 2, 1], chunks.Select(window => window.Length)); Assert.Equal([1, 2, 3, 4, 5], chunks.SelectMany(window => window));
        Assert.Equal(2, metadata);
    }

    [Fact]
    public async Task CancelledDiscoveryReleasesTheSharedGate()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int metadata = 0;
        var transport = new OpenAiEmbeddingTransport(new Factory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/props", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref metadata) == 1) { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); }
                return Json("{\"default_generation_settings\":{\"n_ctx\":4}}");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            if (request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal)) return Json("{\"tokens\":[1]}");
            return body.RootElement.GetProperty("input").ValueKind == JsonValueKind.String ? Context(5, 4) :
                Json("{\"data\":[{\"index\":0,\"embedding\":[1,0]}]}");
        }));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = transport.EmbedChunksAsync(Provider(), "source", Plain, 2, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Single(await transport.EmbedChunksAsync(Provider(), "source", Plain, 2, TestContext.Current.CancellationToken));
        Assert.Equal(2, metadata);
    }

    [Fact]
    public async Task ProfileExpiryAndConfigurationChangesRefreshOutsideChunkLoop()
    {
        var time = new Clock(); int metadata = 0;
        var transport = new OpenAiEmbeddingTransport(new Factory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/props", StringComparison.Ordinal))
            { metadata++; return Json("{\"default_generation_settings\":{\"n_ctx\":4}}"); }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            if (request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal)) return Json("{\"tokens\":[1]}");
            return body.RootElement.GetProperty("input").ValueKind == JsonValueKind.String ? Context(5, 4) :
                Json("{\"data\":[{\"index\":0,\"embedding\":[1,0]}]}");
        }), time);
        await transport.EmbedChunksAsync(Provider(), "source", Plain, 2, TestContext.Current.CancellationToken);
        await transport.EmbedChunksAsync(Provider(), "source", Plain, 2, TestContext.Current.CancellationToken); Assert.Equal(1, metadata);
        time.Advance(TimeSpan.FromMinutes(2));
        await transport.EmbedChunksAsync(Provider(), "source", Plain, 2, TestContext.Current.CancellationToken); Assert.Equal(2, metadata);
        await transport.EmbedChunksAsync(Provider() with { Model = "new model" }, "source", Plain, 2, TestContext.Current.CancellationToken); Assert.Equal(3, metadata);
    }

    private sealed class Clock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        internal void Advance(TimeSpan value) => timestamp += value.Ticks;
    }

    // The embedding response bound (1 MiB) holds whether the length is declared or only streamed; a body cut short is
    // invalid JSON. Both are protocol failures, never a partial vector.
    [Fact]
    public async Task OversizedOrTruncatedEmbeddingResponsesAreProtocolFailures()
    {
        var valid = """{"data":[{"index":0,"embedding":[0.5,0.25]}]}""";
        var padding = new string(' ', MemoryTools.MaxProviderResponseBytes);
        async Task<ProviderProtocolException> Fails(Func<HttpResponseMessage> respond) =>
            await Assert.ThrowsAsync<ProviderProtocolException>(() => new OpenAiEmbeddingTransport(
                new Factory((_, _) => Task.FromResult(respond()))).EmbedAsync(Provider(), "input", 2, TestContext.Current.CancellationToken));
        Assert.Contains("1 MiB", (await Fails(() =>
        {
            var response = Json(valid);
            response.Content.Headers.ContentLength = MemoryTools.MaxProviderResponseBytes + 1;
            return response;
        })).Message, StringComparison.Ordinal);
        Assert.Contains("bounded response limit", (await Fails(() => new(HttpStatusCode.OK)
        { Content = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(valid + padding))) })).Message, StringComparison.Ordinal);
        Assert.Contains("invalid JSON", (await Fails(() => new(HttpStatusCode.OK)
        { Content = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(valid[..^5]))) })).Message, StringComparison.Ordinal);
        // Exactly at the bound is accepted.
        var inside = new OpenAiEmbeddingTransport(new Factory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(valid + padding[..(MemoryTools.MaxProviderResponseBytes - valid.Length)]))) })));
        Assert.Equal(new[] { 0.5f, 0.25f }, await inside.EmbedAsync(Provider(), "input", 2, TestContext.Current.CancellationToken));
    }

    private static ProviderConfig Provider() => new(Guid.Parse("10000000-0000-0000-0000-000000000001"), Guid.Empty, "Embeddings", ProviderTypes.LlamaCpp,
        new("http://provider.invalid/prefix/"), "model", TimeSpan.FromSeconds(30), true, 0, 2);
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Context(int tokens, int context) => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent(
        $"{{\"error\":{{\"type\":\"exceed_context_size_error\",\"message\":\"request ({tokens} tokens) exceeds the available context size ({context} tokens), try increasing it\"}}}}", Encoding.UTF8, "application/json")
    };
    private static HttpResponseMessage BatchTooLarge(int tokens, int batch, string suffix = "") => new(HttpStatusCode.InternalServerError)
    {
        Content = new StringContent(
        $"{{\"error\":{{\"code\":500,\"message\":\"input ({tokens} tokens) is too large to process. increase the physical batch size (current batch size: {batch}){suffix}\",\"type\":\"server_error\"}}}}", Encoding.UTF8, "application/json")
    };
    private sealed class Factory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : IHttpClientFactory
    {
        private readonly Handler handler = new(respond);
        public HttpClient CreateClient(string name) => new(handler, false) { Timeout = Timeout.InfiniteTimeSpan };
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request, token); }
}

/// <summary>A response body whose length is not declared (StreamContent declares a seekable stream's), so a reader's
/// streamed bound is what refuses it.</summary>
internal sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
{
    public override bool CanSeek => false;
}
