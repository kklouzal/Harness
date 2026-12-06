using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VoiceExpressionCalibrationTests
{
    [Fact]
    public void NeutralMediansCenterAndAttenuateWithoutTurningControlsIntoPresets()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["calibration:Gain"] = "0.5",
            ["calibration:BiasMix"] = "0.5",
            ["calibration:Deadzone"] = "0.1",
            ["calibration:Neutral:pace"] = "0.4",
            ["calibration:Neutral:calm"] = "0.4",
        }).Build();
        var calibration = new VoiceExpressionCalibration(configuration.GetSection("calibration"),
            [("pace", true), ("calm", false)]);

        Assert.Equal(0, calibration.Apply("pace", 0.25, true));
        Assert.Equal(-0.5, calibration.Apply("pace", -1, true));
        Assert.Equal(0.5, calibration.Apply("pace", 1, true));
        Assert.Equal(0.22222222, calibration.Apply("calm", 0.6, false), 8);
        Assert.Equal(0, calibration.Apply("calm", 0.05, false));
    }
}
