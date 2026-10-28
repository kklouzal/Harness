using System.Security.Cryptography;
using System.Text;

/// <summary>
/// GitHub upstream tokens under the shared <see cref="CredentialProtector"/>: stored only as ciphertext
/// in <c>project_upstreams.credential_ciphertext</c>, bound to its project by the associated data.
/// Without a configured key, tokens cannot be saved or used (anonymous fetches of public repositories
/// still work).
/// </summary>
internal sealed class UpstreamCredentialProtector
{
    internal const string KeyPathSetting = CredentialProtector.KeyPathSetting;
    internal const int MaximumTokenLength = 255;
    internal const int MaximumCiphertextBytes = CredentialProtector.OverheadBytes + MaximumTokenLength;

    private readonly CredentialProtector protector;

    internal UpstreamCredentialProtector(CredentialProtector protector) => this.protector = protector;

    internal UpstreamCredentialProtector(IConfiguration configuration) : this(new CredentialProtector(configuration)) { }

    // Tests supply the key directly; production reads the operator's file.
    internal UpstreamCredentialProtector(byte[] testKey) : this(new CredentialProtector(testKey)) { }

    /// <summary>
    /// Whether tokens can be saved and used now: a key is configured and loads. A deployment that
    /// configures the key path while its Secret is absent is not available; a key file provided
    /// later is picked up without a restart.
    /// </summary>
    internal bool Available => protector.Available(out _);

    /// <summary>Refuses a token operation before the token is sent anywhere when it could not be stored.</summary>
    internal void RequireAvailable()
    {
        if (!protector.Available(out var reason)) throw StorageUnavailable(reason);
    }

    /// <summary>Printable ASCII without whitespace, 1–255 characters (GitHub tokens are 40–93).</summary>
    internal static bool ValidToken(string? token) =>
        token is { Length: >= 1 and <= MaximumTokenLength } && token.All(c => c is >= '!' and <= '~');

    internal byte[] Protect(Guid projectId, string token)
    {
        if (!ValidToken(token)) throw new ArgumentException("The token is not a valid credential.", nameof(token));
        var plaintext = Encoding.ASCII.GetBytes(token);
        try { return protector.Protect(plaintext, AssociatedData(projectId)); }
        catch (CredentialProtectionException failure) { throw Translate(failure); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>The stored token, or an actionable failure when the key changed or the value is corrupt.</summary>
    internal string Unprotect(Guid projectId, byte[] ciphertext)
    {
        byte[] plaintext;
        try { plaintext = protector.Unprotect(ciphertext, AssociatedData(projectId), MaximumTokenLength); }
        catch (CredentialProtectionException failure) { throw Translate(failure); }
        try
        {
            var token = Encoding.ASCII.GetString(plaintext);
            return ValidToken(token) ? token : throw Unreadable();
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>Whether this ciphertext was written under the currently configured key (no decryption).</summary>
    internal bool IsCurrentKey(byte[] ciphertext) => protector.IsCurrentKey(ciphertext);

    private UpstreamException Translate(CredentialProtectionException failure) => failure.Failure switch
    {
        CredentialProtectionFailure.KeyChanged => new("credential_key_changed",
            "The saved GitHub token was encrypted with a different credential key. Enter the token again in the project's upstream settings."),
        CredentialProtectionFailure.Unreadable => Unreadable(),
        _ => StorageUnavailable(failure.Detail)
    };

    private UpstreamException StorageUnavailable(string? detail) => new("credential_storage_unavailable", protector.Configured
        ? $"The upstream credential key could not be used: {detail}"
        : $"Upstream credential storage is not configured. The operator must provide a server-only key file ({KeyPathSetting}); see docs/upstream.md.");

    private static string AssociatedData(Guid projectId) => $"harness:upstream-credential:v1:{projectId:D}";

    private static UpstreamException Unreadable() => new("credential_unreadable",
        "The saved GitHub token could not be decrypted. Enter the token again in the project's upstream settings.");

    public override string ToString() => "UpstreamCredentialProtector [key redacted]";
}

/// <summary>An actionable upstream failure. <see cref="Code"/> is stable; the message names the next step.</summary>
internal sealed class UpstreamException(string code, string message, DateTimeOffset? retryAt = null, Exception? cause = null)
    : Exception(message, cause)
{
    internal string Code { get; } = code;
    internal DateTimeOffset? RetryAt { get; } = retryAt;

    /// <summary>Foreign text (git stderr, GitHub messages) quoted in an error: one line, at most <paramref name="maximum"/> characters.</summary>
    internal static string Excerpt(string text, int maximum) =>
        TextBounds.Ellipsize(new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim(), maximum);

    // Never interpolate inner causes (they may carry foreign text) into ordinary logs.
    public override string ToString() => GetType().FullName + ": [" + Code + "] " + Message
        + (StackTrace is { Length: > 0 } stack ? Environment.NewLine + stack : string.Empty);
}
