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

    [Theory]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[\"bad\",\"bad\"]}]}", 1)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[0,0]}]}", 1)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1e40,0]}]}", 1)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1e-40,0]}]}", 1)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1e30,1e30]}]}", 1)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[]}]}", 1)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":0,\"embedding\":[0,1]}]}", 2)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":2,\"embedding\":[0,1]}]}", 2)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":1,\"embedding\":[\"bad\",\"bad\"]}]}", 2)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":1,\"embedding\":[0,1,0,0]}]}", 2)]
    public void MalformedMismatchedResponsesCannotExposeAnAdoptableWidth(string json, int count)
    {
        using var document = JsonDocument.Parse(json);

        // Exact type matters: the width-change subtype is a durable recovery signal.
        Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(document.RootElement, 3, count));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CompleteUsableResponsesStillExposeValidWidthChanges(int count)
    {
        using var document = JsonDocument.Parse(count == 1
            ? "{\"data\":[{\"index\":0,\"embedding\":[1,0]}]}"
            : "{\"data\":[{\"index\":1,\"embedding\":[0,1]},{\"index\":0,\"embedding\":[1,0]}]}");

        var error = Assert.Throws<EmbeddingDimensionMismatchException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(document.RootElement, 3, count));

        Assert.Equal(2, error.ActualDimensions);
        Assert.Equal(3, error.ExpectedDimensions);
    }

    [Fact]
    public void WidthAboveTheSupportedBoundCannotBecomeAnAdoptionSignal()
    {
        var vector = new float[HarnessProviderLimits.MaxEmbeddingDimensions + 1];
        vector[0] = 1;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            data = new[] { new { index = 0, embedding = vector } }
        }));

        Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(document.RootElement, 3, 1));
    }
}
