using System.Security.Cryptography;
using System.Text;

/// <summary>
/// At-rest protection of upstream (GitHub) tokens. A token is stored only as AES-256-GCM
/// ciphertext in <c>project_upstreams.credential_ciphertext</c>, bound to its project by the
/// associated data, under a key the operator provisions as a server-only file
/// (<c>Upstream:CredentialKeyPath</c>: base64 of 32 random bytes, for example a Kubernetes Secret
/// mounted only into the server container). A database copy or backup therefore does not reveal
/// tokens, the key never enters the execution sidecar, the database or the environment inherited by
/// child processes, and no API ever returns a token. Without a configured key, tokens cannot be
/// saved or used (anonymous fetches of public repositories still work).
/// </summary>
internal sealed class UpstreamCredentialProtector
{
    internal const string KeyPathSetting = "Upstream:CredentialKeyPath";
    internal const int MaximumTokenLength = 255;
    private const byte FormatVersion = 1;
    private const int KeyBytes = 32;
    private const int KeyIdBytes = 8;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = 1 + KeyIdBytes + NonceBytes;
    internal const int MaximumCiphertextBytes = HeaderBytes + MaximumTokenLength + TagBytes;
    private const int MaximumKeyFileBytes = 256;

    private readonly string? keyPath;
    private readonly object gate = new();
    private byte[]? key;
    private byte[]? keyId;

    public UpstreamCredentialProtector(IConfiguration configuration)
    {
        var configured = configuration[KeyPathSetting];
        if (string.IsNullOrWhiteSpace(configured)) return;
        if (!Path.IsPathFullyQualified(configured))
            throw new InvalidOperationException($"Configuration '{KeyPathSetting}' must be an absolute path.");
        var path = Path.GetFullPath(configured);
        var workspaces = Path.GetFullPath(configuration["Workspaces:RootPath"] ?? "/var/lib/harness/workspaces");
        var control = Path.GetFullPath(Path.GetDirectoryName(configuration["ExecutionRuntime:TokenPath"] ?? "/run/harness-exec/token")!);
        foreach (var exposed in new[] { workspaces, control })
        {
            var root = Path.TrimEndingDirectorySeparator(exposed);
            if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Configuration '{KeyPathSetting}' must be outside agent workspaces and shared execution-control mounts.");
        }
        keyPath = path;
    }

    // Tests supply the key directly; production reads the operator's file.
    internal UpstreamCredentialProtector(byte[] testKey)
    {
        if (testKey.Length != KeyBytes) throw new ArgumentException("A 32-byte key is required.", nameof(testKey));
        (key, keyId) = (testKey.ToArray(), KeyId(testKey));
    }

    internal bool Configured => keyPath is not null || key is not null;

    /// <summary>Printable ASCII without whitespace, 1–255 characters (GitHub tokens are 40–93).</summary>
    internal static bool ValidToken(string? token) =>
        token is { Length: >= 1 and <= MaximumTokenLength } && token.All(c => c is >= '!' and <= '~');

    internal byte[] Protect(Guid projectId, string token)
    {
        if (!ValidToken(token)) throw new ArgumentException("The token is not a valid credential.", nameof(token));
        var (secret, id) = Key();
        var plaintext = Encoding.ASCII.GetBytes(token);
        var output = new byte[HeaderBytes + plaintext.Length + TagBytes];
        output[0] = FormatVersion;
        id.CopyTo(output.AsSpan(1));
        var nonce = output.AsSpan(1 + KeyIdBytes, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(secret, TagBytes);
        aes.Encrypt(nonce, plaintext, output.AsSpan(HeaderBytes, plaintext.Length),
            output.AsSpan(HeaderBytes + plaintext.Length), AssociatedData(projectId));
        CryptographicOperations.ZeroMemory(plaintext);
        return output;
    }

    /// <summary>The stored token, or an actionable failure when the key changed or the value is corrupt.</summary>
    internal string Unprotect(Guid projectId, byte[] ciphertext)
    {
        var (secret, id) = Key();
        if (ciphertext.Length is <= HeaderBytes + TagBytes or > MaximumCiphertextBytes || ciphertext[0] != FormatVersion)
            throw Unreadable();
        if (!CryptographicOperations.FixedTimeEquals(ciphertext.AsSpan(1, KeyIdBytes), id))
            throw new UpstreamException("credential_key_changed",
                "The saved GitHub token was encrypted with a different credential key. Enter the token again in the project's upstream settings.");
        var length = ciphertext.Length - HeaderBytes - TagBytes;
        var plaintext = new byte[length];
        try
        {
            using var aes = new AesGcm(secret, TagBytes);
            aes.Decrypt(ciphertext.AsSpan(1 + KeyIdBytes, NonceBytes), ciphertext.AsSpan(HeaderBytes, length),
                ciphertext.AsSpan(HeaderBytes + length), plaintext, AssociatedData(projectId));
            var token = Encoding.ASCII.GetString(plaintext);
            if (!ValidToken(token)) throw Unreadable();
            return token;
        }
        catch (AuthenticationTagMismatchException) { throw Unreadable(); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>Whether this ciphertext was written under the currently configured key (no decryption).</summary>
    internal bool IsCurrentKey(byte[] ciphertext)
    {
        if (!Configured || ciphertext.Length <= HeaderBytes) return false;
        try { return CryptographicOperations.FixedTimeEquals(ciphertext.AsSpan(1, KeyIdBytes), Key().Id); }
        catch (UpstreamException) { return false; }
    }

    private (byte[] Secret, byte[] Id) Key()
    {
        lock (gate)
        {
            if (key is not null) return (key, keyId!);
            if (keyPath is null)
                throw new UpstreamException("credential_storage_unavailable",
                    $"Upstream credential storage is not configured. The operator must provide a server-only key file ({KeyPathSetting}); see docs/upstream.md.");
            byte[] decoded;
            try
            {
                var info = new FileInfo(keyPath);
                // Kubernetes Secret files are symlinks into the projected volume;
                // the resolved file is what must be private and well formed.
                var target = info.LinkTarget is null ? info : (FileInfo?)info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !target.Exists || target.Length is < 1 or > MaximumKeyFileBytes)
                    throw new IOException("The credential key file is missing or has an invalid size.");
                if (!OperatingSystem.IsWindows() && (target.UnixFileMode & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
                    throw new IOException("The credential key file is readable by other users.");
                var text = File.ReadAllText(keyPath, Encoding.ASCII).Trim();
                decoded = Convert.FromBase64String(text);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or FormatException)
            {
                throw new UpstreamException("credential_storage_unavailable",
                    $"The upstream credential key ({KeyPathSetting}) could not be read: {failure.Message} It must be a private file holding base64 of 32 random bytes.");
            }
            if (decoded.Length != KeyBytes)
            {
                CryptographicOperations.ZeroMemory(decoded);
                throw new UpstreamException("credential_storage_unavailable",
                    $"The upstream credential key ({KeyPathSetting}) must decode to exactly 32 bytes.");
            }
            (key, keyId) = (decoded, KeyId(decoded));
            return (key, keyId);
        }
    }

    private static byte[] KeyId(byte[] secret) =>
        SHA256.HashData([.. "harness-upstream-credential-key-id:"u8, .. secret])[..KeyIdBytes];

    private static byte[] AssociatedData(Guid projectId) =>
        Encoding.ASCII.GetBytes($"harness:upstream-credential:v1:{projectId:D}");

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
