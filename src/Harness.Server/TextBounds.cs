internal static class TextBounds
{
    // Limits are UTF-16 code units, matching existing caller budgets.
    // Cutting a valid surrogate pair would make a bounded error itself unpersistable.
    internal static string Truncate(string value, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximum);
        if (value.Length <= maximum) return value;
        if (maximum > 0 && char.IsHighSurrogate(value[maximum - 1])
            && char.IsLowSurrogate(value[maximum])) maximum--;
        return value[..maximum];
    }
}
