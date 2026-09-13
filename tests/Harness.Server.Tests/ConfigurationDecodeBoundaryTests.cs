using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConfigurationDecodeBoundaryTests
{
    private static readonly ProviderPluginDescriptor Provider = new("boundary-test", "Boundary", ProviderCapabilities.None,
        [new("label", "Label", ProviderConfigurationFieldType.String),
         new("endpoint", "Endpoint", ProviderConfigurationFieldType.HttpUrl)]);
    private static readonly ChannelPluginDescriptor Channel = new("boundary-test", "Boundary", ChannelCapabilities.Authentication,
        [new("label", "Label", ChannelConfigurationFieldType.String),
         new("endpoint", "Endpoint", ChannelConfigurationFieldType.HttpUrl),
         new("token", "Token", ChannelConfigurationFieldType.Secret)]);

    [Theory]
    [InlineData("\\uD800")]
    [InlineData("\\uDC00")]
    [InlineData("\\uD800\\u0041")]
    [InlineData("\\u0000")]
    public void InvalidTextFailsNormallyForPublicStringsAndCredentialValues(string invalid)
    {
        using var publicValue = JsonDocument.Parse("{\"label\":\"PRIVATE_SOURCE" + invalid + "\"}");
        Assert.False(ProviderConfiguration.TryNormalize(Provider, publicValue.RootElement, out var provider, out var providerError));
        Assert.Null(provider);
        Assert.Contains("Label", providerError, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_SOURCE", providerError, StringComparison.Ordinal);
        Assert.False(ChannelConfiguration.TryNormalizePublic(Channel, publicValue.RootElement, out var channel, out var channelError));
        Assert.Null(channel);
        Assert.Contains("Label", channelError, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_SOURCE", channelError, StringComparison.Ordinal);
        using var secret = JsonDocument.Parse("{\"token\":\"PRIVATE_SECRET" + invalid + "\"}");
        Assert.False(ChannelConfiguration.TryNormalizeCredentials(Channel, secret.RootElement, out var credentials, out var secretError));
        Assert.Null(credentials);
        Assert.Contains("Token", secretError, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_SECRET", secretError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\\uD800")]
    [InlineData("\\uDC00")]
    [InlineData("\\u0000")]
    public void InvalidUrlTextDoesNotReachUriNormalizationOrPersistence(string invalid)
    {
        using var value = JsonDocument.Parse("{\"endpoint\":\"https://service.invalid/" + invalid + "\"}");
        Assert.False(ProviderConfiguration.TryNormalize(Provider, value.RootElement, out var provider, out var error));
        Assert.Null(provider);
        Assert.Contains("Endpoint", error, StringComparison.Ordinal);
        Assert.False(ChannelConfiguration.TryNormalizePublic(Channel, value.RootElement, out var channel, out error));
        Assert.Null(channel);
        Assert.Contains("Endpoint", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\\uD800")]
    [InlineData("\\uDC00")]
    [InlineData("\\u0000")]
    public void InvalidObjectKeysAreNotQuotedInValidationErrors(string invalid)
    {
        using var value = JsonDocument.Parse("{\"PRIVATE_KEY" + invalid + "\":\"private value\"}");
        Assert.False(ProviderConfiguration.TryNormalize(Provider, value.RootElement, out var provider, out var error));
        Assert.Null(provider);
        Assert.Equal("Provider configuration contains an invalid field name.", error);
        Assert.False(ChannelConfiguration.TryNormalizePublic(Channel, value.RootElement, out var channel, out error));
        Assert.Null(channel);
        Assert.Equal("Invalid field name in channel configuration.", error);
        Assert.False(ChannelConfiguration.TryNormalizeCredentials(Channel, value.RootElement, out var credentials, out error));
        Assert.Null(credentials);
        Assert.Equal("Invalid field name in channel credentials.", error);
    }

    [Theory]
    [InlineData("café 中文 😀")]
    [InlineData("literal \\u0000 and \\uD800")]
    [InlineData("line one\nline two\tvalue")]
    public void ValidUnicodeAndLiteralEscapesKeepTheirActualValues(string text)
    {
        var input = JsonSerializer.SerializeToElement(new { label = text });
        Assert.True(ProviderConfiguration.TryNormalize(Provider, input, out var provider, out var error), error);
        using var savedProvider = JsonDocument.Parse(provider!.Json);
        Assert.Equal(text, savedProvider.RootElement.GetProperty("label").GetString());
        Assert.True(ChannelConfiguration.TryNormalizePublic(Channel, input, out var channel, out error), error);
        using var savedChannel = JsonDocument.Parse(channel!.Json);
        Assert.Equal(text, savedChannel.RootElement.GetProperty("label").GetString());
        var secret = " \t" + text + " \r\n";
        Assert.True(ChannelConfiguration.TryNormalizeCredentials(Channel,
            JsonSerializer.SerializeToElement(new { token = secret }), out var credentials, out error), error);
        Assert.Equal(secret, credentials!["token"]);
    }

    [Fact]
    public void ValidEscapedSupplementaryTextIsDecodedWithoutAReplacementCharacter()
    {
        using var input = JsonDocument.Parse("{\"label\":\"\\uD83D\\uDE00\"}");
        Assert.True(ProviderConfiguration.TryNormalize(Provider, input.RootElement, out var normalized, out var error), error);
        using var result = JsonDocument.Parse(normalized!.Json);
        Assert.Equal("😀", result.RootElement.GetProperty("label").GetString());
    }

    [Fact]
    public void DisposedDocumentsRemainLifecycleErrorsRatherThanInvalidUserText()
    {
        var document = JsonDocument.Parse("{\"label\":\"value\"}");
        var property = document.RootElement.EnumerateObject().Single();
        var value = property.Value;
        document.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ConfigurationJson.TryReadString(value, out _));
        Assert.Throws<ObjectDisposedException>(() => ConfigurationJson.TryReadPropertyName(property, out _));
    }

    [Fact]
    public void InvalidPrimitiveShapeAndRepeatedKnownFieldsRetainTheirNormalValidation()
    {
        using var value = JsonDocument.Parse("{\"label\":12}");
        Assert.False(ProviderConfiguration.TryNormalize(Provider, value.RootElement, out _, out var error));
        Assert.Contains("Label", error, StringComparison.Ordinal);
        using var duplicate = JsonDocument.Parse("{\"label\":\"one\",\"label\":\"two\"}");
        Assert.False(ProviderConfiguration.TryNormalize(Provider, duplicate.RootElement, out _, out error));
        Assert.Contains("repeated field 'label'", error, StringComparison.Ordinal);
        Assert.False(ChannelConfiguration.TryNormalizePublic(Channel, duplicate.RootElement, out _, out error));
        Assert.Contains("repeated field 'label'", error, StringComparison.Ordinal);
    }
}
