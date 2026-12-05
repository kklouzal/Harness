using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;


internal enum VoiceSidechatDecision
{
    Listen,
    Respond,
    Score,
}

/// <summary>The most recent agent playback when its audio completed successfully before the utterance.</summary>
internal readonly record struct VoiceSidechatPlayback(string? TriggeredBy, DateTime EndedAt);

internal static class VoiceSidechatPolicy
{
    internal const double Threshold = 0.116563;
    internal const double FirstContactThreshold = 0.1663823351264;
    internal const int HistoryLimit = 8;
    private const int MinimumFirstContactWords = 24;
    private static readonly TimeSpan GroupWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SoloWindow = TimeSpan.FromSeconds(60);

    internal static VoiceSidechatDecision ReferenceDecision(ShadowScene reference)
    {
        // At threshold one, a perfect top-person score isolates the existing entry guards. No model score isolates
        // its separate question shortcut, so the two routes share the same authority as Audience.
        if (!ChannelAudienceAdmission.Admits(reference, 1, true, 1))
            return VoiceSidechatDecision.Listen;
        return ChannelAudienceAdmission.Admits(reference, 0, false, 1) ? VoiceSidechatDecision.Respond : VoiceSidechatDecision.Score;
    }

    internal static bool InContinuation(ShadowScene reference, IReadOnlyList<ShadowLine> modelHistory, VoiceSidechatPlayback? playback)
    {
        if (playback is not { } completed || completed.TriggeredBy != reference.SpeakerNativeUserId)
            return false;

        var elapsed = reference.At - completed.EndedAt;
        if (elapsed < TimeSpan.Zero || elapsed > SoloWindow)
            return false;
        if (elapsed <= GroupWindow)
            return true;
        return !modelHistory.TakeLast(HistoryLimit).Any(line => line.NativeUserId is { } human && human != reference.SpeakerNativeUserId);
    }

    /// <summary>The quiet-room eligibility screen, after the existing guards and before any model call.</summary>
    internal static bool IsFirstContactCandidate(ShadowScene reference)
    {
        if (reference.RosterSource != AudienceRosterSource.Presence
            || reference.CrowdOrNone.Present is null || reference.CrowdOrNone.Speakers != 0)
            return false;

        var wordCount = 0;
        var inWord = false;
        foreach (var character in reference.Text)
        {
            var wordCharacter = !PythonText.IsSpace(character);
            if (wordCharacter && !inWord && ++wordCount == MinimumFirstContactWords)
                return true;
            inWord = wordCharacter;
        }
        return false;
    }
}

internal sealed record VoiceSidechatLine(string Speaker, string Text, string Role);

/// <summary>The pinned model sees local speaker aliases and utterances, never channel or account identifiers.</summary>
internal sealed record VoiceSidechatRequest(string Agent, string Speaker, string Utterance,
    IReadOnlyList<VoiceSidechatLine> History, bool? Alone);

internal sealed class VoiceSidechatClient : IDisposable
{
    internal const string ModelRevision = "06f691ec63b3a4b6a522116d555156ac81e2e31f";
    internal const string FirstContactModelRevision = "22c9979ce4fbcdc5acdc310c6641c32797eff1aa980b8f7a2db8a8ea23429a48";
    internal const string ScorePath = "/v1/voice-admission/score";
    internal const string FirstContactPath = "/v1/voice-admission/first-contact";

    private readonly Uri _destination;
    private readonly Uri _firstContactDestination;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly HttpClient _http;
    private readonly X509Certificate2? _trustedRoot;

    internal VoiceSidechatClient(Uri endpoint, string apiKey, string? trustedRootFile = null)
    {
        var address = endpoint.IsAbsoluteUri && IPAddress.TryParse(endpoint.IdnHost, out var parsed) ? parsed : null;
        if (address is null || !IsLocal(address) || endpoint.Scheme is not ("http" or "https")
            || endpoint.Scheme == "http" && !IsLoopback(address)
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0
            || endpoint.AbsolutePath != "/")
            throw new ArgumentException("Sidechat endpoint must use HTTPS on the private network or HTTP on loopback.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > 4_096 || apiKey.Any(character => character <= ' ' || character > '~'))
            throw new ArgumentException("Sidechat requires an API key of up to 4096 visible ASCII characters.", nameof(apiKey));
        if (trustedRootFile is not null && (endpoint.Scheme != "https" || string.IsNullOrWhiteSpace(trustedRootFile)))
            throw new ArgumentException("Sidechat's trusted root file requires an HTTPS endpoint and a certificate path.", nameof(trustedRootFile));

        _destination = new Uri(endpoint, ScorePath);
        _firstContactDestination = new Uri(endpoint, FirstContactPath);
        _authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _trustedRoot = trustedRootFile is null ? null : LoadTrustedRoot(trustedRootFile);
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (_trustedRoot is not null)
        {
            // Scope this private CA to the scorer. SslStream still checks the origin's IP address, certificate lifetime,
            // and server usage. The server must supply its intermediates without an external certificate download.
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { _trustedRoot },
                RevocationMode = X509RevocationMode.NoCheck,
                DisableCertificateDownloads = true,
            };
        }
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4_096,
        };
    }

    /// <summary>Call only within a bounded admission cancellation scope, including response decoding.</summary>
    internal async Task<double> ScoreAsync(VoiceSidechatRequest scene, bool firstContact, CancellationToken cancellationToken)
    {
        var address = firstContact ? _firstContactDestination : _destination;
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = JsonContent.Create(scene) };
        request.Headers.Authorization = _authorization;
        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<ScoreResponse>(cancellationToken);
        var revision = firstContact ? FirstContactModelRevision : ModelRevision;
        if (answer is null || answer.ModelRevision != revision || !double.IsFinite(answer.Score) || answer.Score is < 0 or > 1)
            throw new InvalidDataException("Sidechat returned an incompatible score or model revision.");
        cancellationToken.ThrowIfCancellationRequested();
        return answer.Score;
    }

    private static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168)
            : (bytes[0] & 0xfe) == 0xfc;
    }

    private static X509Certificate2 LoadTrustedRoot(string path)
    {
        const int MaxCertificateBytes = 64 * 1024;
        using var file = File.OpenRead(path);
        var length = file.Length;
        if (length is <= 0 or > MaxCertificateBytes)
            throw new InvalidDataException("Sidechat's trusted root must be a single certificate of up to 64 KiB.");
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1)
            throw new InvalidDataException("Sidechat's trusted root file changed during the read.");
        var certificate = X509CertificateLoader.LoadCertificate(bytes);
        if (certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is { CertificateAuthority: true })
            return certificate;
        certificate.Dispose();
        throw new InvalidDataException("Sidechat's trusted root must be a CA certificate.");
    }

    public void Dispose()
    {
        _http.Dispose();
        _trustedRoot?.Dispose();
    }

    private sealed record ScoreResponse(
        [property: JsonRequired] double Score,
        [property: JsonRequired, JsonPropertyName("model_revision")] string ModelRevision);
}
