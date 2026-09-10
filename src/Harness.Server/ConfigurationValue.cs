// Small shared parsers for the existing deployment-setting contracts. Callers
// still own defaults, setting names, ranges and provider-specific validation.
internal static class ConfigurationValue
{
    internal static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Required configuration '{name}' is missing or empty.");
        return value.Trim();
    }

    internal static int Integer(string value, string name, int minimum, int maximum)
    {
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException(
                $"Configuration '{name}' must be an integer from {minimum} to {maximum}.");
        return parsed;
    }
}
