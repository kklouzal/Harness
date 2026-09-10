using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class EmbeddingResponseContractTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{\"data\":[{\"index\":null,\"embedding\":[0.1]}]}")]
    [InlineData("{\"data\":[{\"index\":\"0\",\"embedding\":[0.1]}]}")]
    [InlineData("{\"data\":[{\"index\":true,\"embedding\":[0.1]}]}")]
    [InlineData("{\"data\":[{\"index\":{},\"embedding\":[0.1]}]}")]
    public void WrongJsonKindsAreProviderProtocolFailures(string json)
    {
        using var document = JsonDocument.Parse(json);
        var error = Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(document.RootElement, 1, 1));
        Assert.Equal("Embedding provider returned an invalid embedding response.", error.Message);
    }
}
