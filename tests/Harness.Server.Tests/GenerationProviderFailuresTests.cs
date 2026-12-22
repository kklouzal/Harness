using System.Net;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GenerationProviderFailuresTests
{
    private static readonly GenerationFailureWording Wording = new("Image provider", "no image was generated",
        static provider => $"Timed out after {GenerationProviderFailures.Seconds(provider)} s.", "Image provider is unavailable.");

    private static readonly ProviderConfig Provider = new(Guid.NewGuid(), null, "Images", ProviderTypes.Automatic1111,
        new Uri("http://192.168.1.50:7860/"), "last-generation", TimeSpan.FromSeconds(45), true, 0);

    [Theory]
    [InlineData(HttpRequestError.ConnectionError, "the connection failed")]
    [InlineData(HttpRequestError.NameResolutionError, "its host name did not resolve")]
    [InlineData(HttpRequestError.SecureConnectionError, "the TLS connection failed")]
    public async Task AServerThatWasNeverReachedIsNamedWithWhatToCheck(HttpRequestError transport, string reason)
    {
        var error = await Fails(new HttpRequestException(transport, "socket detail"));
        Assert.Equal($"Image provider could not be reached ({reason}); no image was generated. An Administrator can check that "
            + "the server is running and the provider's base URL in Settings → Providers.", error.Message);
        Assert.IsType<HttpRequestException>(error.InnerException);
    }

    [Fact]
    public async Task AnUnreadableCredentialKeepsItsReasonAndSaysNothingWasSent()
    {
        var error = await Fails(new ProviderCredentialUnavailableException(
            "The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers."));
        Assert.Equal("The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers. "
            + "Nothing was sent to the provider; no image was generated.", error.Message);
    }

    [Fact]
    public async Task ARefusedRedirectNamesTheFixWithoutItsTarget()
    {
        var error = await Fails(new ProviderRedirectRefusedException("redirected to http://elsewhere.test"));
        Assert.Equal("The server redirects to another address, which Harness does not follow. An Administrator can enter that address "
            + "as the base URL in Settings → Providers; no image was generated.", error.Message);
    }

    [Fact]
    public async Task ATimeoutNamesTheProviderTimeoutAndOtherTransportFailuresStayGeneric()
    {
        Assert.Equal("Timed out after 45 s.", (await Fails(new TaskCanceledException())).Message);
        Assert.Equal("Image provider is unavailable.", (await Fails(new HttpRequestException(HttpRequestError.ResponseEnded))).Message);
        Assert.Equal("Image provider is unavailable.", (await Fails(new IOException("reset"))).Message);
        Assert.Equal("Image provider is unavailable.", (await Fails(new TimeoutException())).Message);
    }

    [Fact]
    public async Task TheCallersCancellationAndProviderRefusalsPassThrough()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => GenerationProviderFailures.InvokeAsync<int>(
            () => throw new OperationCanceledException(cancelled.Token), Provider, Wording, cancelled.Token));
        var protocol = new ProviderProtocolException("invalid");
        Assert.Same(protocol, await Assert.ThrowsAsync<ProviderProtocolException>(() => GenerationProviderFailures.InvokeAsync<int>(
            () => throw protocol, Provider, Wording, CancellationToken.None)));
        Assert.Equal(7, await GenerationProviderFailures.InvokeAsync(() => Task.FromResult(7), Provider, Wording, CancellationToken.None));
    }

    [Fact]
    public void OnlyStatusesThatPointAtConfigurationCarryAHint()
    {
        Assert.Contains("credential", GenerationProviderFailures.StatusHint(HttpStatusCode.Unauthorized), StringComparison.Ordinal);
        Assert.Contains("credential", GenerationProviderFailures.StatusHint(HttpStatusCode.Forbidden), StringComparison.Ordinal);
        Assert.Contains("base URL", GenerationProviderFailures.StatusHint(HttpStatusCode.NotFound), StringComparison.Ordinal);
        Assert.Equal("", GenerationProviderFailures.StatusHint(HttpStatusCode.InternalServerError));
        Assert.Equal("", GenerationProviderFailures.StatusHint(HttpStatusCode.ServiceUnavailable));
    }

    private static Task<ProviderUnavailableException> Fails(Exception failure) =>
        Assert.ThrowsAsync<ProviderUnavailableException>(() => GenerationProviderFailures.InvokeAsync<int>(
            () => throw failure, Provider, Wording, CancellationToken.None));
}
