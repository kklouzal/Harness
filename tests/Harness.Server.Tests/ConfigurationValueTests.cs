using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConfigurationValueTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public void RequiredKeepsTheEstablishedMissingValueDiagnostic(string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ConfigurationValue.Required(value, "Setting:Name"));
        Assert.Equal("Required configuration 'Setting:Name' is missing or empty.", error.Message);
    }

    [Theory]
    [InlineData(" value ", "value")]
    [InlineData(" \tα 😀\r\n", "α 😀")]
    [InlineData("a  b", "a  b")]
    public void RequiredTrimsOnlyTheSameOuterWhitespace(string input, string expected) =>
        Assert.Equal(expected, ConfigurationValue.Required(input, "Setting:Name"));

    [Theory]
    [InlineData("1", 1)]
    [InlineData("600", 600)]
    [InlineData(" +2 ", 2)]
    public void IntegerPreservesInclusiveRangeAndNormalParsing(string input, int expected) =>
        Assert.Equal(expected, ConfigurationValue.Integer(input, "Setting:Limit", 1, 600));

    [Theory]
    [InlineData("0")]
    [InlineData("601")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("invalid")]
    public void IntegerKeepsTheEstablishedInvalidRangeDiagnostic(string input)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ConfigurationValue.Integer(input, "Setting:Limit", 1, 600));
        Assert.Equal("Configuration 'Setting:Limit' must be an integer from 1 to 600.", error.Message);
    }

    [Fact]
    public void ExistingDefaultsAndProviderSpecificChecksRemainAtTheirCallers()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Compaction:BaseUrl"] = "http://example.test",
            ["Compaction:Model"] = " model ",
            ["Compaction:RequestTimeoutSeconds"] = "30"
        }).Build();
        var settings = CompactionSettings.FromConfiguration(configuration);
        Assert.Equal("model", settings.Model);
        Assert.Equal(TimeSpan.FromSeconds(30), settings.RequestTimeout);
        Assert.Equal(new CompactionPolicySettings(), CompactionPolicySettings.FromConfiguration(configuration));
        configuration["Compaction:TriggerPercentage"] = "0";
        Assert.Throws<InvalidOperationException>(() => CompactionPolicySettings.FromConfiguration(configuration));
        configuration["Compaction:BaseUrl"] = "file:///not-http";
        Assert.Throws<InvalidOperationException>(() => CompactionSettings.FromConfiguration(configuration));
    }
}
