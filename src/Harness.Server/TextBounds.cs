internal static class TextBounds
{
    // PostgreSQL text/jsonb cannot retain NUL. Reject malformed UTF-16 rather
    // than silently replacing user data while encoding it for persistence.
    // Length, emptiness and whitespace remain the individual caller's policy.
    internal static bool IsPersistable(string? value)
    {
        if (value is null) return false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '\0') return false;
            if (!char.IsSurrogate(character)) continue;
            if (!char.IsHighSurrogate(character) || index + 1 == value.Length
                || !char.IsLowSurrogate(value[++index])) return false;
        }
        return true;
    }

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
