using System.Globalization;
using System.Text;
using System.Text.Json;

/// <summary>One recognized word and its emphasis score: the estimated fraction of listeners who would hear the word as
/// stressed (0..1).</summary>
internal sealed record ProviderSpeechWord(string Word, double Emphasis);

/// <summary>The two emphasis levels' score thresholds (fractions, 0..1) of a speech-to-text provider with word emphasis on.</summary>
internal sealed record SpeechEmphasisSettings(double Emphasis, double Strong)
{
    internal const string EnabledKey = "wordEmphasis";
    internal const string EmphasisKey = "emphasisThreshold";
    internal const string StrongKey = "strongEmphasisThreshold";
    // Provisional (owner chose live without calibration, 2026-12-09): on read LibriSpeech speech about 7% of words
    // score 0.6 or more and almost none 0.75 (review/word-emphasis-20261209).
    internal const int DefaultEmphasisPercent = 60;
    internal const int DefaultStrongPercent = 75;

    /// <summary>The provider's settings, or null when word emphasis is off.</summary>
    internal static SpeechEmphasisSettings? From(ProviderConfig provider)
    {
        var configuration = provider.Configuration;
        if (provider.Type != ProviderTypes.OpenAiSpeechToText
            || !configuration.TryGetProperty(EnabledKey, out var enabled) || enabled.ValueKind != JsonValueKind.True)
            return null;
        return new(Percent(configuration, EmphasisKey, DefaultEmphasisPercent) / 100.0,
            Percent(configuration, StrongKey, DefaultStrongPercent) / 100.0);
    }

    // The settings form bounds both fields to 1..100; a stored value outside that is a configuration defect.
    private static int Percent(JsonElement configuration, string key, int fallback)
    {
        if (!configuration.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return fallback;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var percent) && percent is >= 1 and <= 100
            ? percent
            : throw new InvalidOperationException($"Speech-to-text provider setting {key} must be a whole percentage from 1 to 100.");
    }
}

/// <summary>
/// Emphasis markup of a voice transcript (docs/channels.md#voice-emphasis). A word scoring at least the emphasis threshold is
/// wrapped in one pair of asterisks, one scoring at least both thresholds in two; adjacent words of a level share one pair,
/// so a level-two word inside a level-one run nests: "*a b *c**". Punctuation around a word stays outside its marks.
/// The markup minus its asterisks is exactly the plain transcript, which every classifier keeps reading.
/// </summary>
internal static class SpeechEmphasisMarkup
{
    /// <summary>The marked transcript, or null when no word reaches a level or the words do not spell
    /// <paramref name="text"/> exactly (single spaces, same order), which leaves the plain transcript alone.</summary>
    internal static string? Render(string text, IReadOnlyList<ProviderSpeechWord> words, SpeechEmphasisSettings settings)
    {
        if (words.Count == 0 || text.Contains('*') || !text.Equals(string.Join(' ', words.Select(word => word.Word)), StringComparison.Ordinal))
            return null;
        var levels = new int[words.Count + 1];
        var cores = new (int Start, int End)[words.Count];
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index].Word;
            var start = 0;
            while (start < word.Length && !IsCore(word[start])) start++;
            var end = word.Length;
            while (end > start && !IsCore(word[end - 1])) end--;
            cores[index] = (start, end);
            if (start == end) continue;
            var score = words[index].Emphasis;
            levels[index] = score >= settings.Emphasis && score >= settings.Strong ? 2 : score >= settings.Emphasis ? 1 : 0;
        }
        if (levels.All(level => level == 0)) return null;
        var builder = new StringBuilder(text.Length + 4 * words.Count);
        var depth = 0;
        for (var index = 0; index < words.Count; index++)
        {
            if (index > 0) builder.Append(' ');
            var (word, (start, end)) = (words[index].Word, cores[index]);
            // Open up to this word's level; close down to the level it shares with the next word.
            var after = Math.Min(levels[index], levels[index + 1]);
            builder.Append(word, 0, start).Append('*', levels[index] - depth).Append(word, start, end - start)
                .Append('*', levels[index] - after).Append(word, end, word.Length - end);
            depth = after;
        }
        return builder.ToString();
    }

    // A word's core runs from its first to its last letter or digit, with the combining marks that belong to them (a
    // decomposed "café" keeps its accent inside the marks).
    private static bool IsCore(char character) => char.IsLetterOrDigit(character)
        || CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    /// <summary>Whether <paramref name="markup"/> is a valid marking of <paramref name="content"/>.</summary>
    internal static bool Marks(string markup, string content) =>
        markup.Contains('*') && markup.Replace("*", "", StringComparison.Ordinal).Equals(content, StringComparison.Ordinal);

    /// <summary>Asterisks add at most four characters to a word; a 20,000-character transcript stays below this.</summary>
    internal const int MaximumLength = 60_000;

    /// <summary>
    /// Schema 58: a voice utterance's marked transcript beside its plain <c>content</c>. It is derived from the content, so
    /// any change to the content (an edit, a deletion, a prune) clears it; the check keeps the two consistent.
    /// </summary>
    internal static readonly string SchemaSql = string.Format(CultureInfo.InvariantCulture, """
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS content_markup text;
        DO $content_markup$ BEGIN
            ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_content_markup_check CHECK (
                content_markup IS NULL OR (channel_mode='voice' AND content IS NOT NULL
                    AND char_length(content_markup) <= {0} AND strpos(content_markup, '*') > 0
                    AND replace(content_markup, '*', '')=content));
        EXCEPTION WHEN duplicate_object THEN NULL; END $content_markup$;
        CREATE OR REPLACE FUNCTION harness_clear_stale_content_markup() RETURNS trigger LANGUAGE plpgsql AS $markup$
        BEGIN
            NEW.content_markup := NULL;
            RETURN NEW;
        END $markup$;
        DROP TRIGGER IF EXISTS channel_inbound_events_clear_stale_content_markup ON channel_inbound_events;
        CREATE TRIGGER channel_inbound_events_clear_stale_content_markup BEFORE UPDATE OF content
            ON channel_inbound_events FOR EACH ROW
            WHEN (NEW.content IS DISTINCT FROM OLD.content AND NEW.content_markup IS NOT DISTINCT FROM OLD.content_markup)
            EXECUTE FUNCTION harness_clear_stale_content_markup();
        """, MaximumLength);
}
