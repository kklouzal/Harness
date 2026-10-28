using System.Security.Cryptography;
using System.Text;

/// <summary>
/// At-rest protection of owner credentials (GitHub upstream tokens, MCP server headers and tokens).
/// A credential is stored only as AES-256-GCM ciphertext bound to its owning record by the
/// associated data, under a key the operator provisions as a server-only file
/// (<c>Upstream:CredentialKeyPath</c>: base64 of 32 random bytes, for example a Kubernetes Secret
/// mounted only into the server container). A database copy or backup therefore does not reveal
/// credentials, the key never enters the execution sidecar, the database or the environment inherited
/// by child processes, and no API ever returns a credential. Without a configured key, credentials
/// cannot be saved or used. Callers own their plaintext format, bounds and failure wording.
/// </summary>
internal sealed class CredentialProtector
{
    // The setting predates MCP; one operator key protects every credential kind.
    internal const string KeyPathSetting = "Upstream:CredentialKeyPath";
    private const byte FormatVersion = 1;
    private const int KeyBytes = 32;
    private const int KeyIdBytes = 8;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    internal const int OverheadBytes = 1 + KeyIdBytes + NonceBytes + TagBytes;
    private const int HeaderBytes = 1 + KeyIdBytes + NonceBytes;
    private const int MaximumKeyFileBytes = 256;

    private readonly string? keyPath;
    private readonly object gate = new();
    private byte[]? key;
    private byte[]? keyId;

    public CredentialProtector(IConfiguration configuration)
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
    internal CredentialProtector(byte[] testKey)
    {
        if (testKey.Length != KeyBytes) throw new ArgumentException("A 32-byte key is required.", nameof(testKey));
        (key, keyId) = (testKey.ToArray(), KeyId(testKey));
    }

    internal bool Configured => keyPath is not null || key is not null;

    /// <summary>
    /// Whether credentials can be protected now: a key is configured and loads. A Kubernetes
    /// deployment always configures the path while the Secret is optional, so <see cref="Configured"/>
    /// alone does not say the file exists. Success is cached; a failure is retried on the next call,
    /// so creating the Secret later needs no restart. <paramref name="reason"/> carries no key material.
    /// </summary>
    internal bool Available(out string? reason)
    {
        try
        {
            Key();
            reason = null;
            return true;
        }
        catch (CredentialProtectionException failure)
        {
            reason = failure.Message;
            return false;
        }
    }

    /// <summary>Encrypts <paramref name="plaintext"/> bound to <paramref name="associatedData"/>; the caller zeroes its plaintext.</summary>
    internal byte[] Protect(ReadOnlySpan<byte> plaintext, string associatedData)
    {
        var (secret, id) = Key();
        var output = new byte[HeaderBytes + plaintext.Length + TagBytes];
        output[0] = FormatVersion;
        id.CopyTo(output.AsSpan(1));
        var nonce = output.AsSpan(1 + KeyIdBytes, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(secret, TagBytes);
        aes.Encrypt(nonce, plaintext, output.AsSpan(HeaderBytes, plaintext.Length),
            output.AsSpan(HeaderBytes + plaintext.Length), Encoding.ASCII.GetBytes(associatedData));
        return output;
    }

    /// <summary>The plaintext (the caller zeroes it after use), or a <see cref="CredentialProtectionException"/>.</summary>
    internal byte[] Unprotect(byte[] ciphertext, string associatedData, int maximumPlaintextBytes)
    {
        var (secret, id) = Key();
        if (ciphertext.Length <= OverheadBytes || ciphertext.Length > OverheadBytes + maximumPlaintextBytes
            || ciphertext[0] != FormatVersion)
            throw new CredentialProtectionException(CredentialProtectionFailure.Unreadable);
        if (!CryptographicOperations.FixedTimeEquals(ciphertext.AsSpan(1, KeyIdBytes), id))
            throw new CredentialProtectionException(CredentialProtectionFailure.KeyChanged);
        var length = ciphertext.Length - OverheadBytes;
        var plaintext = new byte[length];
        try
        {
            using var aes = new AesGcm(secret, TagBytes);
            aes.Decrypt(ciphertext.AsSpan(1 + KeyIdBytes, NonceBytes), ciphertext.AsSpan(HeaderBytes, length),
                ciphertext.AsSpan(HeaderBytes + length), plaintext, Encoding.ASCII.GetBytes(associatedData));
            return plaintext;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new CredentialProtectionException(CredentialProtectionFailure.Unreadable);
        }
    }

    /// <summary>Whether this ciphertext was written under the currently configured key (no decryption).</summary>
    internal bool IsCurrentKey(byte[] ciphertext)
    {
        if (!Configured || ciphertext.Length <= HeaderBytes) return false;
        try { return CryptographicOperations.FixedTimeEquals(ciphertext.AsSpan(1, KeyIdBytes), Key().Id); }
        catch (CredentialProtectionException) { return false; }
    }

    private (byte[] Secret, byte[] Id) Key()
    {
        lock (gate)
        {
            if (key is not null) return (key, keyId!);
            if (keyPath is null)
                throw new CredentialProtectionException(CredentialProtectionFailure.Unavailable,
                    $"no server-only key file is configured ({KeyPathSetting})");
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
                throw new CredentialProtectionException(CredentialProtectionFailure.Unavailable,
                    $"the key file ({KeyPathSetting}) could not be read: {failure.Message} It must be a private file holding base64 of 32 random bytes.");
            }
            if (decoded.Length != KeyBytes)
            {
                CryptographicOperations.ZeroMemory(decoded);
                throw new CredentialProtectionException(CredentialProtectionFailure.Unavailable,
                    $"the key file ({KeyPathSetting}) must decode to exactly 32 bytes.");
            }
            (key, keyId) = (decoded, KeyId(decoded));
            return (key, keyId);
        }
    }

    // The label is part of every stored ciphertext's key identity; changing it would
    // report every existing credential as written under a different key.
    private static byte[] KeyId(byte[] secret) =>
        SHA256.HashData([.. "harness-upstream-credential-key-id:"u8, .. secret])[..KeyIdBytes];

    public override string ToString() => "CredentialProtector [key redacted]";
}

internal enum CredentialProtectionFailure { Unavailable, KeyChanged, Unreadable }

/// <summary>A protection failure without plaintext; <see cref="Detail"/> explains an unavailable key.</summary>
internal sealed class CredentialProtectionException(CredentialProtectionFailure failure, string? detail = null)
    : Exception(failure switch
    {
        CredentialProtectionFailure.Unavailable => "Credential storage is unavailable: " + detail,
        CredentialProtectionFailure.KeyChanged => "The credential was encrypted with a different credential key.",
        _ => "The credential could not be decrypted."
    })
{
    internal CredentialProtectionFailure Failure { get; } = failure;
    internal string? Detail { get; } = detail;
}
