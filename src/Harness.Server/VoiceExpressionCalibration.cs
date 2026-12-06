using System.Globalization;

/// <summary>Centers the model's delivery scores using the neutral observations from its calibration set.</summary>
internal sealed class VoiceExpressionCalibration
{
    private readonly double _gain;
    private readonly double _biasMix;
    private readonly double _deadzone;
    private readonly Dictionary<string, double> _neutral = new(StringComparer.Ordinal);

    internal VoiceExpressionCalibration(IConfigurationSection settings, IEnumerable<(string Name, bool Signed)> axes)
    {
        _gain = Read(settings, "Gain", 1, 0, 1);
        _biasMix = Read(settings, "BiasMix", 0, 0, 1);
        _deadzone = Read(settings, "Deadzone", 0, 0, 1, includeMaximum: false);
        foreach (var (name, signed) in axes)
            _neutral.Add(name, Read(settings, $"Neutral:{name}", 0, signed ? -1 : 0, 1));
    }

    internal double Apply(string name, double score, bool signed)
    {
        var bias = _biasMix * _neutral[name];
        var difference = score - bias;
        var relative = difference switch
        {
            < 0 when signed => difference / (1 + bias),
            > 0 => difference / (1 - bias),
            _ => 0
        };
        var distance = Math.Max(0, Math.Abs(relative) - _deadzone) / (1 - _deadzone);
        return Math.CopySign(Math.Min(1, distance * _gain), relative);
    }

    private static double Read(IConfiguration settings, string key, double fallback, double min, double max, bool includeMaximum = true)
    {
        if (settings[key] is not { } value) return fallback;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) && number >= min && (includeMaximum ? number <= max : number < max))
            return number;

        throw new InvalidOperationException($"Channels:VoiceExpression:Calibration:{key} is out of range.");
    }
}
