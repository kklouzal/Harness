using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SshKeysTests
{
    private static bool KeygenAvailable => File.Exists("/usr/bin/ssh-keygen");

    // The public line and fingerprint must be what OpenSSH itself derives from the stored private key.
    [Theory]
    [InlineData(SshKeys.GenerateEd25519, "ssh-ed25519")]
    [InlineData(SshKeys.GenerateRsa, "ssh-rsa")]
    public async Task GeneratedKeysMatchOpenSsh(string kind, string algorithm)
    {
        Assert.SkipUnless(KeygenAvailable, "ssh-keygen is not installed.");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The ssh-keygen oracle runs on the Linux test host.");
        var (material, publicKey) = SshKeys.Generate(kind);
        Assert.Equal(algorithm, publicKey.Algorithm);
        Assert.Null(material.Passphrase);
        var directory = Directory.CreateTempSubdirectory("harness-sshkey-");
        try
        {
            var path = Path.Combine(directory.FullName, "key");
            await File.WriteAllTextAsync(path, material.Pem);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var derived = (await SshdServer.RunAsync("/usr/bin/ssh-keygen", "-y", "-f", path)).Trim();
            Assert.Equal(publicKey.Line, string.Join(' ', derived.Split(' ').Take(2)));
            await File.WriteAllTextAsync(path + ".pub", derived + "\n");
            var fingerprint = (await SshdServer.RunAsync("/usr/bin/ssh-keygen", "-l", "-E", "sha256", "-f", path + ".pub")).Split(' ')[1];
            Assert.Equal(fingerprint, publicKey.Fingerprint);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ImportsAnEncryptedOpenSshKeyOnlyWithItsPassphrase()
    {
        Assert.SkipUnless(KeygenAvailable, "ssh-keygen is not installed.");
        var directory = Directory.CreateTempSubdirectory("harness-sshkey-");
        try
        {
            var path = Path.Combine(directory.FullName, "key");
            await SshdServer.RunAsync("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "correct horse", "-f", path);
            var text = await File.ReadAllTextAsync(path);
            var expected = (await SshdServer.RunAsync("/usr/bin/ssh-keygen", "-l", "-E", "sha256", "-f", path + ".pub")).Split(' ')[1];

            var (material, publicKey) = SshKeys.Import(text, "correct horse");
            Assert.Equal(expected, publicKey.Fingerprint);
            Assert.Equal("correct horse", material.Passphrase);
            using (SshKeys.Open(SshKeys.Deserialize(SshKeys.Serialize(material)))) { }

            Assert.Equal("key_passphrase_required", Assert.Throws<SshKeys.SshKeyException>(() => SshKeys.Import(text, null)).Code);
            Assert.Equal("key_invalid", Assert.Throws<SshKeys.SshKeyException>(() => SshKeys.Import(text, "wrong")).Code);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RefusesShortRsaKeys()
    {
        Assert.SkipUnless(KeygenAvailable, "ssh-keygen is not installed.");
        var directory = Directory.CreateTempSubdirectory("harness-sshkey-");
        try
        {
            var path = Path.Combine(directory.FullName, "key");
            await SshdServer.RunAsync("/usr/bin/ssh-keygen", "-q", "-t", "rsa", "-b", "1024", "-N", "", "-f", path);
            var refusal = Assert.Throws<SshKeys.SshKeyException>(() => SshKeys.Import(File.ReadAllText(path), null));
            Assert.Equal("key_algorithm_invalid", refusal.Code);
        }
        finally { directory.Delete(recursive: true); }
    }

    // SSH.NET 2026.0.0 misreads PKCS#8 Ed25519 (the outer OCTET STRING), so it would not be the person's key.
    [Fact]
    public void RefusesPkcs8Ed25519Imports()
    {
        byte[] prefix = [0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20];
        var pem = System.Security.Cryptography.PemEncoding.WriteString("PRIVATE KEY",
            prefix.Concat(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToArray());
        Assert.Equal("key_format_unsupported", Assert.Throws<SshKeys.SshKeyException>(() => SshKeys.Import(pem, null)).Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a key")]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\nAAAA\n-----END OPENSSH PRIVATE KEY-----")]
    public void RefusesTextThatIsNotAKey(string text) =>
        Assert.Equal("key_invalid", Assert.Throws<SshKeys.SshKeyException>(() => SshKeys.Import(text, null)).Code);

    [Fact]
    public void TheCaptureKeepsHeadAndTailAndCountsEverything()
    {
        var capture = new SshCapture.Builder(30);
        capture.Append("0123456789"u8);
        capture.Append("abcdefghijklmnopqrstuvwxyz"u8);
        capture.Append("ABCDEFGHIJ"u8);
        var built = capture.Build();
        Assert.True(built.Truncated);
        Assert.Equal(46, built.TotalBytes);
        Assert.StartsWith("0123456789abcdefghij", built.Text);
        Assert.EndsWith("ABCDEFGHIJ", built.Text);
        Assert.Contains("[... 16 bytes omitted ...]", built.Text);

        var small = new SshCapture.Builder(30);
        small.Append("hello"u8);
        Assert.Equal(new SshCapture("hello", 5, false), small.Build());
    }

    // Head 20 bytes and tail 10: each cut falls inside a multi-byte character, which is omitted whole, never shown as U+FFFD.
    [Theory]
    [InlineData("é")]
    [InlineData("€")]
    [InlineData("🌄")]
    public void TheCaptureCutsOnCharacterBoundaries(string character)
    {
        foreach (var offset in Enumerable.Range(0, 4))
        {
            var text = new string('a', 19 - offset) + string.Concat(Enumerable.Repeat(character, 20)) + new string('z', 5);
            var bytes = Encoding.UTF8.GetBytes(text);
            var capture = new SshCapture.Builder(30);
            foreach (var chunk in bytes.Chunk(7)) capture.Append(chunk);
            var built = capture.Build();
            Assert.True(built.Truncated);
            Assert.Equal(bytes.Length, built.TotalBytes);
            Assert.DoesNotContain('\uFFFD', built.Text);
            var parts = built.Text.Split('\n');
            Assert.StartsWith(parts[0], text, StringComparison.Ordinal);
            Assert.EndsWith(parts[2], text, StringComparison.Ordinal);
            var omitted = bytes.Length - Encoding.UTF8.GetByteCount(parts[0]) - Encoding.UTF8.GetByteCount(parts[2]);
            Assert.Equal($"[... {omitted} bytes omitted ...]", parts[1]);
        }

        // Within the budget the halves join before decoding, so a character across them stays whole.
        var whole = new SshCapture.Builder(30);
        whole.Append(Encoding.UTF8.GetBytes(new string('a', 19) + character));
        whole.Append("tail"u8);
        Assert.Equal(new SshCapture(new string('a', 19) + character + "tail", 19 + Encoding.UTF8.GetByteCount(character) + 4, false), whole.Build());
    }
}
