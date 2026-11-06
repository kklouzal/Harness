using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
using Renci.SshNet.Common;

/// <summary>
/// SSH user keys Harness holds for an account (docs/design/ssh-implementation.md section 3). The stored form is
/// the PEM text SSH.NET reads plus an optional passphrase, encrypted with the credential key; it is never returned,
/// logged or sent to an owner's execution container.
/// </summary>
internal static class SshKeys
{
    internal const string GenerateEd25519 = "ed25519";
    internal const string GenerateRsa = "rsa";
    internal const int RsaGeneratedBits = 3072;
    internal const int RsaMinimumBits = 2048;
    internal const int MaximumImportCharacters = 16_384;
    internal const int MaximumPassphraseCharacters = 1_024;
    internal const int MaximumStoredBytes = 32_768;

    internal static readonly IReadOnlySet<string> Algorithms = new HashSet<string>(StringComparer.Ordinal)
    {
        "ssh-ed25519", "ssh-rsa", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521"
    };

    internal sealed record Material(string Pem, string? Passphrase);

    /// <summary>The public half: the wire type, the authorized_keys form without comment, and its SHA-256 fingerprint.</summary>
    internal sealed record PublicKey(string Algorithm, string Line, string Fingerprint);

    internal sealed class SshKeyException(string code, string message) : Exception(message)
    {
        internal string Code { get; } = code;
    }

    internal static (Material Material, PublicKey Public) Generate(string kind)
    {
        Material material = kind switch
        {
            GenerateEd25519 => new(Ed25519Pem(RandomNumberGenerator.GetBytes(32)), null),
            GenerateRsa => new(RsaPem(), null),
            _ => throw new SshKeyException("key_algorithm_invalid", "The key type must be ed25519 or rsa.")
        };
        return (material, Describe(material));
    }

    internal static (Material Material, PublicKey Public) Import(string privateKey, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(privateKey) || privateKey.Length > MaximumImportCharacters)
            throw new SshKeyException("key_invalid", $"Paste the private key file's text, at most {MaximumImportCharacters} characters.");
        if (passphrase is { Length: > MaximumPassphraseCharacters })
            throw new SshKeyException("key_invalid", $"The passphrase can have at most {MaximumPassphraseCharacters} characters.");
        var material = new Material(privateKey.Replace("\r\n", "\n").Trim() + "\n", string.IsNullOrEmpty(passphrase) ? null : passphrase);
        var described = Describe(material);
        // SSH.NET 2026.0.0 derives a different Ed25519 key from PKCS#8 than OpenSSH does (it reads the outer
        // OCTET STRING), so such a key would not be the person's key. The OpenSSH format is read correctly.
        if (described.Algorithm == "ssh-ed25519" && material.Pem.Contains("PRIVATE KEY-----", StringComparison.Ordinal)
            && !material.Pem.Contains("OPENSSH PRIVATE KEY", StringComparison.Ordinal))
            throw new SshKeyException("key_format_unsupported",
                "Ed25519 keys in PKCS#8 (BEGIN PRIVATE KEY) format cannot be imported. Convert it to OpenSSH format first: ssh-keygen -p -f <file>.");
        return (material, described);
    }

    /// <summary>Opens the key; the caller disposes it. Refusals carry a code a person can act on.</summary>
    internal static PrivateKeyFile Open(Material material)
    {
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(material.Pem));
            return new PrivateKeyFile(stream, material.Passphrase);
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            throw new SshKeyException("key_passphrase_required", "This private key is encrypted: enter its passphrase.");
        }
        catch (Exception exception) when (exception is SshException or ArgumentException or FormatException or CryptographicException
                                              or NotSupportedException or InvalidOperationException or IndexOutOfRangeException)
        {
            // SSH.NET reports a wrong passphrase as a padding or format failure of the decrypted key.
            throw new SshKeyException("key_invalid", material.Passphrase is null
                ? "This is not a private key Harness can read (OpenSSH, PEM, PKCS#8 or PuTTY; Ed25519, ECDSA or RSA)."
                : "The private key could not be read: the passphrase may be wrong, or the format is not supported.");
        }
    }

    internal static PublicKey Describe(Material material)
    {
        using var file = Open(material);
        var blob = file.HostKeyAlgorithms.First().Data;
        var algorithm = ReadWireType(blob);
        if (!Algorithms.Contains(algorithm))
            throw new SshKeyException("key_algorithm_invalid", $"Key type {algorithm} is not supported; use Ed25519, ECDSA or RSA.");
        if (algorithm == "ssh-rsa" && RsaBits(blob) < RsaMinimumBits)
            throw new SshKeyException("key_algorithm_invalid", $"RSA keys need at least {RsaMinimumBits} bits.");
        return new(algorithm, $"{algorithm} {Convert.ToBase64String(blob)}", Fingerprint(blob));
    }

    /// <summary>OpenSSH's form: <c>SHA256:</c> and unpadded base64 of the key blob's digest.</summary>
    internal static string Fingerprint(ReadOnlySpan<byte> blob) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');

    /// <summary>The first string of an SSH public key blob (RFC 4253 section 6.6).</summary>
    internal static string ReadWireType(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 4) throw new SshKeyException("key_invalid", "The public key is malformed.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(blob);
        if (length is 0 or > 64 || blob.Length < 4 + length) throw new SshKeyException("key_invalid", "The public key is malformed.");
        return Encoding.ASCII.GetString(blob.Slice(4, (int)length));
    }

    // ssh-rsa blob: string type, mpint e, mpint n. The modulus' bit length, ignoring its sign byte.
    private static int RsaBits(ReadOnlySpan<byte> blob)
    {
        var offset = 0;
        for (var field = 0; field < 2; field++)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(blob[offset..]);
            offset += 4 + length;
        }
        var modulusLength = (int)BinaryPrimitives.ReadUInt32BigEndian(blob[offset..]);
        var modulus = blob.Slice(offset + 4, modulusLength).TrimStart((byte)0);
        return modulus.IsEmpty ? 0 : (modulus.Length - 1) * 8 + (8 - BitOperations.LeadingZeroCount((uint)modulus[0]) + 24);
    }

    /// <summary>
    /// OpenSSH's own unencrypted format (PROTOCOL.key): the one Ed25519 encoding SSH.NET and OpenSSH read alike.
    /// The public key comes from SSH.NET's seed constructor, which a test checks against ssh-keygen.
    /// </summary>
    private static string Ed25519Pem(byte[] seed)
    {
        byte[] publicKey;
        using (var file = new PrivateKeyFile(new Renci.SshNet.Security.ED25519Key(seed)))
            publicKey = file.HostKeyAlgorithms.First().Data[^32..];
        var type = "ssh-ed25519"u8.ToArray();
        var privatePair = new byte[64];
        seed.CopyTo(privatePair, 0);
        publicKey.CopyTo(privatePair, 32);
        using var publicBlob = new MemoryStream();
        WriteString(publicBlob, type);
        WriteString(publicBlob, publicKey);
        using var section = new MemoryStream();
        var check = RandomNumberGenerator.GetBytes(4);
        section.Write(check);
        section.Write(check);
        WriteString(section, type);
        WriteString(section, publicKey);
        WriteString(section, privatePair);
        WriteString(section, []);
        for (byte pad = 1; section.Length % 8 != 0; pad++) section.WriteByte(pad);
        using var body = new MemoryStream();
        body.Write("openssh-key-v1\0"u8);
        WriteString(body, "none"u8);
        WriteString(body, "none"u8);
        WriteString(body, []);
        Span<byte> count = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(count, 1);
        body.Write(count);
        WriteString(body, publicBlob.ToArray());
        var sectionBytes = section.ToArray();
        WriteString(body, sectionBytes);
        var encoded = body.ToArray();
        try
        {
            var base64 = Convert.ToBase64String(encoded);
            var text = new StringBuilder("-----BEGIN OPENSSH PRIVATE KEY-----\n");
            for (var offset = 0; offset < base64.Length; offset += 70)
                text.Append(base64, offset, Math.Min(70, base64.Length - offset)).Append('\n');
            return text.Append("-----END OPENSSH PRIVATE KEY-----\n").ToString();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(privatePair);
            CryptographicOperations.ZeroMemory(sectionBytes);
            CryptographicOperations.ZeroMemory(encoded);
            CryptographicOperations.ZeroMemory(section.GetBuffer());
            CryptographicOperations.ZeroMemory(body.GetBuffer());
        }
    }

    private static void WriteString(Stream stream, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
        stream.Write(length);
        stream.Write(value);
    }

    private static string RsaPem()
    {
        using var rsa = RSA.Create(RsaGeneratedBits);
        return rsa.ExportRSAPrivateKeyPem() + "\n";
    }

    internal static byte[] Serialize(Material material) =>
        JsonSerializer.SerializeToUtf8Bytes(new StoredMaterial(material.Pem, material.Passphrase));

    internal static Material Deserialize(ReadOnlySpan<byte> plaintext)
    {
        var stored = JsonSerializer.Deserialize<StoredMaterial>(plaintext)
                     ?? throw new SshKeyException("key_invalid", "The stored key is unreadable.");
        if (string.IsNullOrEmpty(stored.Pem)) throw new SshKeyException("key_invalid", "The stored key is unreadable.");
        return new(stored.Pem, stored.Passphrase);
    }

    private sealed record StoredMaterial(string Pem, string? Passphrase);
}
