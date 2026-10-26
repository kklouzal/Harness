using System.Text;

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

    // Diagnostics can quote invalid provider/tool text. Repair only the bounded
    // diagnostic copy, never user content or executable inputs. This keeps an
    // error-reporting write from failing for the same invalid text it reports.
    internal static string BoundDiagnostic(string value, int maximum) => Repair(Truncate(value, maximum));

    // NUL and each unpaired surrogate become U+FFFD; valid text is returned as is.
    // Also for external data that is model input by contract (fetched web pages).
    internal static string Repair(string value)
    {
        if (IsPersistable(value)) return value;
        var result = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            result.Append(rune.Value == 0 ? Rune.ReplacementChar : rune);
        return result.ToString();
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

    // At most maximum code units including the trailing ellipsis that marks a cut.
    internal static string Ellipsize(string value, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
        return value.Length <= maximum ? value : Truncate(value, maximum - 1) + "…";
    }
}
