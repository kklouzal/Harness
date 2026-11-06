using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Harness.Server.Tests;

// The key ring behind session tickets and antiforgery tokens lives in PostgreSQL with the data it protects, so with a credential
// key configured it is stored only as ciphertext under that key (ConfigureKeyManagement).
public sealed class DataProtectionKeyRingTests
{
    private sealed class MemoryRepository : IXmlRepository
    {
        internal List<XElement> Elements { get; } = [];
        public IReadOnlyCollection<XElement> GetAllElements() => Elements.Select(element => new XElement(element)).ToArray();
        public void StoreElement(XElement element, string friendlyName) => Elements.Add(new XElement(element));
    }

    private static IDataProtector Protector(MemoryRepository repository, CredentialProtector credentials)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IXmlRepository>(repository);
        services.AddSingleton(credentials);
        services.AddDataProtection().SetApplicationName("Harness");
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>, ConfigureKeyManagement>();
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
    }

    [Fact]
    public void AConfiguredKeyStoresTheKeyRingOnlyAsCiphertextThatAnotherProcessWithTheKeyReads()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var repository = new MemoryRepository();
        var protectedText = Protector(repository, new CredentialProtector(key)).Protect("ticket");

        var stored = Assert.Single(repository.Elements);
        Assert.Contains(stored.Descendants(), element => element.Name.LocalName == "encryptedKey");
        Assert.DoesNotContain(stored.Descendants(), element => element.Name.LocalName == "masterKey");
        // A restart: a new key ring from the stored element alone.
        Assert.Equal("ticket", Protector(repository, new CredentialProtector(key)).Unprotect(protectedText));
        // A replaced key: what the old one protected is unreadable (every session ends), and a new key ring key is written under
        // the new one, so signing in again works.
        var replaced = Protector(repository, new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
        Assert.ThrowsAny<CryptographicException>(() => replaced.Unprotect(protectedText));
        Assert.Equal("next", replaced.Unprotect(replaced.Protect("next")));
    }

    // A configured path whose file is absent (the Kubernetes Secret is optional) can neither write a key nor read one: protection
    // fails, and nothing is stored in the clear in its place. Every sign-in and antiforgery token needs this.
    [Fact]
    public void AConfiguredButMissingKeyFileFailsClosedAndStoresNothing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "harness-missing-" + Guid.NewGuid().ToString("N"), "credential-key");
        CredentialProtector Missing() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [CredentialProtector.KeyPathSetting] = missing
        }).Build());
        var empty = new MemoryRepository();
        Assert.ThrowsAny<CryptographicException>(() => Protector(empty, Missing()).Protect("ticket"));
        Assert.Empty(empty.Elements);

        var written = new MemoryRepository();
        var protectedText = Protector(written, new CredentialProtector(RandomNumberGenerator.GetBytes(32))).Protect("ticket");
        Assert.ThrowsAny<CryptographicException>(() => Protector(written, Missing()).Unprotect(protectedText));
    }
}
