using System.Net;

/// <summary>
/// How an image, audio or speech provider's transport failure is worded for the person who reads the tool result or the
/// log: which party failed, whether anything reached the server, and what an Administrator can check. <c>Nothing</c>
/// states what was not produced ("no image was generated"); <c>TimedOut</c> and <c>Unavailable</c> are whole sentences,
/// since only the caller knows whether work may still run on the server.
/// </summary>
internal sealed record GenerationFailureWording(string Provider, string Nothing, Func<ProviderConfig, string> TimedOut, string Unavailable);

internal static class GenerationProviderFailures
{
    internal const string Settings = "Settings → Providers";

    internal static async Task<T> InvokeAsync<T>(Func<Task<T>> operation, ProviderConfig provider,
        GenerationFailureWording wording, CancellationToken callerToken)
    {
        try
        {
            return await operation();
        }
        // The stored credential cannot be read (no credential key, or another key): the pipeline sent nothing, and its
        // message names the fix.
        catch (ProviderCredentialUnavailableException unusable)
        {
            throw new ProviderUnavailableException($"{unusable.Message} Nothing was sent to the provider; {wording.Nothing}.", unusable);
        }
        catch (ProviderRedirectRefusedException refused)
        {
            throw new ProviderUnavailableException(
                $"{ProviderRedirectRefusedException.StatusDetail.TrimEnd('.')}; {wording.Nothing}.", refused);
        }
        // No connection was made, so this request never reached a server.
        catch (HttpRequestException unreached) when (unreached.HttpRequestError
            is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError)
        {
            throw new ProviderUnavailableException(
                $"{wording.Provider} could not be reached ({Reason(unreached.HttpRequestError)}); {wording.Nothing}. " +
                $"An Administrator can check that the server is running and the provider's base URL in {Settings}.", unreached);
        }
        catch (OperationCanceledException exception) when (!callerToken.IsCancellationRequested)
        {
            throw new ProviderUnavailableException(wording.TimedOut(provider), exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException)
        {
            throw new ProviderUnavailableException(wording.Unavailable, exception);
        }
    }

    /// <summary>What an Administrator can check after a refusal whose status points at configuration; empty otherwise.</summary>
    internal static string StatusHint(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            $" An Administrator can check the provider's credential in {Settings}.",
        HttpStatusCode.NotFound => $" An Administrator can check the provider's base URL in {Settings}.",
        _ => ""
    };

    internal static string Seconds(ProviderConfig provider) => provider.RequestTimeout.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    private static string Reason(HttpRequestError error) => error switch
    {
        HttpRequestError.NameResolutionError => "its host name did not resolve",
        HttpRequestError.SecureConnectionError => "the TLS connection failed",
        _ => "the connection failed"
    };
}
