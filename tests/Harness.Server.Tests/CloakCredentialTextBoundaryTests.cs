using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakCredentialTextBoundaryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedCredentialTextIsRejectedBeforeAnyCanonicalWrite(bool malformedUnicode)
    {
        var token = "bot.part.sec" + (malformedUnicode ? '\ud800' : '\0') + "ret";
        var root = Directory.CreateTempSubdirectory("harness-cloak-token-").FullName;
        var account = Account();
        var store = Store(root);
        try
        {
            Assert.False(CloakChannelAdapter.ValidTokenShape(token));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.WriteAsync(account, token, new("bot", "Bot"), CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptStoredEncodingOrNulCannotBecomeAuthenticatedShapeOrPublicCredentialBytes(bool malformedEncoding)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-token-read-").FullName;
        var account = Account();
        var directory = Path.Combine(root, account.OwnerUserId.ToString("N"), account.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "token");
        try
        {
            await File.WriteAllBytesAsync(path, malformedEncoding
                ? [(byte)'b', 0xff, (byte)'t', (byte)'.', (byte)'p', (byte)'.', (byte)'s']
                : "bot.part.sec\0ret"u8.ToArray());
            var error = await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => Store(root).ReadTokenAsync(account, CancellationToken.None));
            Assert.DoesNotContain("sec", error.Message, StringComparison.Ordinal);
            Assert.Null(error.InnerException);
        }
        finally { File.Delete(path); Directory.Delete(directory); Directory.Delete(Path.GetDirectoryName(directory)!); Directory.Delete(root); }
    }

    private static ChannelAccountContext Account() => new(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualOversizedCredentialAndIdentityFilesCannotAllocateUnboundedMetadata(bool identity)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-bounded-read-").FullName;
        var account = Account();
        var directory = Path.Combine(root, account.OwnerUserId.ToString("N"), account.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, identity ? "identity.json" : "token");
        try
        {
            await File.WriteAllBytesAsync(path, new byte[(identity ? 16384 : 8192) + 1]);
            if (identity)
                await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => Store(root).ReadIdentityAsync(account, CancellationToken.None));
            else
                await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => Store(root).ReadTokenAsync(account, CancellationToken.None));
        }
        finally { File.Delete(path); Directory.Delete(directory); Directory.Delete(Path.GetDirectoryName(directory)!); Directory.Delete(root); }
    }

    private static CloakCredentialStore Store(string root) => new(new CloakAdapterSettings(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:StatePath"] = root }).Build()));
}
