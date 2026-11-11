using Npgsql;
using System.Globalization;
using System.Text;

/// <summary>
/// The voice stop words (docs/channels.md#voice-stop-word): an utterance that is only the agent's name and one of the
/// binding's stop words or phrases stops every sound the bot plays in its voice channel. A binding without its own list
/// uses <see cref="DefaultPhrases"/>. The match is strict, so a sentence that merely contains a stop word ("don't stop the
/// music", "Nova, can you stop the timer") stays an ordinary utterance: the name and the phrase, optionally with a greeting
/// or "please" before (or "please" between name and phrase). A one-word phrase may also repeat (up to three times) and be
/// followed by a short object ("it", "that", "talking"); a phrase of several words matches only exactly.
/// </summary>
internal static class ChannelVoiceStopWord
{
    internal const string DefaultPhrase = "stop";
    internal static readonly string[] DefaultPhrases = [DefaultPhrase];
    internal const int MaximumPhrases = 16;
    internal const int MaximumPhraseWords = 4;
    internal const int MaximumPhraseCharacters = 40;
    private static readonly HashSet<string> Leading = new(StringComparer.Ordinal) { "hey", "ok", "okay", "please" };
    private static readonly HashSet<string> Objects = new(StringComparer.Ordinal) { "it", "that", "now", "please", "talking", "playing" };
    // The words the match itself allows around a phrase: a phrase made only of them would turn a greeting into a stop.
    private static readonly string[] Fillers = ["hey", "ok", "okay", "please", "it", "that", "now", "talking", "playing"];

    /// <summary>
    /// Schema 16: a voice binding's own stop words, normalized (<see cref="NormalizePhrases"/>) and in the order the
    /// Administrator gave them. Null is the default list, so every existing binding keeps "stop"; a text binding has none.
    /// The server validates each entry; the check bounds the stored shape.
    /// </summary>
    internal const string SchemaSql = """
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS voice_stop_phrases text[];
        DO $voice_stop_phrases$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_voice_stop_phrases_check
                CHECK (voice_stop_phrases IS NULL OR (channel_mode = 'voice'
                    AND cardinality(voice_stop_phrases) BETWEEN 1 AND 16
                    AND array_position(voice_stop_phrases, NULL) IS NULL
                    AND NOT ('' = ANY (voice_stop_phrases))
                    AND char_length(array_to_string(voice_stop_phrases, ' ')) <= 16 * 41));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $voice_stop_phrases$;
        """;

    /// <summary>A cheap test that runs before the agent's name is read: no phrase's words in sequence, no command.</summary>
    internal static bool MayBeCommand(string transcript, IReadOnlyList<string> phrases)
    {
        var tokens = Tokens(transcript);
        return phrases.Any(phrase => IndexOf(tokens, Tokens(phrase)) >= 0);
    }

    internal static bool IsCommand(string transcript, string agentName, IReadOnlyList<string> phrases)
    {
        var tokens = Tokens(transcript);
        var name = Tokens(agentName);
        return name.Count != 0 && phrases.Any(phrase => IsCommand(tokens, name, Tokens(phrase)));
    }

    private static bool IsCommand(List<string> tokens, List<string> name, List<string> phrase)
    {
        if (phrase.Count == 0 || tokens.Count > name.Count + 2 + (phrase.Count == 1 ? 4 : phrase.Count + 1)) return false;
        var at = IndexOf(tokens, name);
        if (at < 0) return false;
        var before = tokens[..at];
        var after = tokens[(at + name.Count)..];
        // "Nova, stop", "hey Nova stop it", "Nova, please stop": the phrase follows the name, after at most one
        // politeness word (which may also be the phrase's own first word).
        var polite = after.Count > 0 && after[0] is "please" or "ok" or "okay";
        if (before.All(Leading.Contains) && before.Count <= 2
            && (Phrase(after, phrase) || polite && Phrase(after[1..], phrase))) return true;
        // "Stop, Nova", "please stop it Nova now": it precedes the name, which may end with "please" or "now".
        if (after.Count > 1 || !after.All(token => token is "please" or "now")) return false;
        var leading = Math.Min(2, before.TakeWhile(Leading.Contains).Count());
        for (var count = 0; count <= leading; count++)
            if (Phrase(before[count..], phrase)) return true;
        return false;
    }

    // A one-word phrase: it, repeated up to three times, then at most one short object. Several words: exactly them.
    private static bool Phrase(List<string> tokens, List<string> phrase)
    {
        if (phrase.Count > 1) return tokens.SequenceEqual(phrase, StringComparer.Ordinal);
        var stops = tokens.TakeWhile(token => token == phrase[0]).Count();
        if (stops is 0 or > 3) return false;
        var rest = tokens.Count - stops;
        return rest == 0 || rest == 1 && Objects.Contains(tokens[^1]);
    }

    /// <summary>
    /// A binding's list as entered: each entry normalized as transcripts are tokenized (NFC, lower case, words joined by
    /// one space), duplicates dropped, order kept. Null when the result is the default list, so it is stored as null.
    /// Entries are numbered from 1 in the errors, in the order given.
    /// </summary>
    internal static string[]? NormalizePhrases(IReadOnlyList<string?> entries)
    {
        if (entries.Count == 0)
            throw new ChannelManagementValidationException("A voice binding needs at least one stop word.");
        if (entries.Count > MaximumPhrases)
            throw new ChannelManagementValidationException($"At most {MaximumPhrases} stop words can be set.");
        var phrases = new List<string>();
        for (var index = 0; index < entries.Count; index++)
        {
            var phrase = NormalizePhrase(entries[index], index + 1);
            if (!phrases.Contains(phrase, StringComparer.Ordinal)) phrases.Add(phrase);
        }
        return phrases.SequenceEqual(DefaultPhrases, StringComparer.Ordinal) ? null : [.. phrases];
    }

    private static string NormalizePhrase(string? entry, int number)
    {
        var text = entry?.Trim() ?? "";
        if (text.Length == 0)
            throw new ChannelManagementValidationException($"Stop word {number} is empty.");
        // Bounds the work below; a longer entry cannot normalize to the limit in any realistic input.
        if (text.Length > MaximumPhraseCharacters * 4)
            throw new ChannelManagementValidationException(
                $"Stop word {number} must be at most {MaximumPhraseCharacters} characters.");
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
            if (!WordRune(rune) && !Rune.IsWhiteSpace(rune) && rune.Value is not ('\'' or '’'))
                throw new ChannelManagementValidationException(
                    $"Stop word {number} may contain only letters, digits, apostrophes and spaces.");
        var words = Tokens(text);
        if (words.Count == 0)
            throw new ChannelManagementValidationException($"Stop word {number} is empty.");
        if (words.Count > MaximumPhraseWords)
            throw new ChannelManagementValidationException($"Stop word {number} must be at most {MaximumPhraseWords} words.");
        if (words.All(Fillers.Contains))
            throw new ChannelManagementValidationException(
                $"Stop word {number} needs a word other than {string.Join(", ", Fillers[..^1])} and {Fillers[^1]}.");
        var phrase = string.Join(' ', words);
        if (phrase.EnumerateRunes().Count() > MaximumPhraseCharacters)
            throw new ChannelManagementValidationException(
                $"Stop word {number} must be at most {MaximumPhraseCharacters} characters.");
        return phrase;
    }

    /// <summary>The number (from 1) of the first entry that contains the agent's whole name, or null.</summary>
    internal static int? EntryNamingAgent(IReadOnlyList<string?> entries, string agentName)
    {
        var name = Tokens(agentName);
        if (name.Count == 0) return null;
        for (var index = 0; index < entries.Count; index++)
            if (IndexOf(Tokens(entries[index] ?? ""), name) >= 0) return index + 1;
        return null;
    }

    internal static string AgentNameError(int number) => $"Stop word {number} must not contain the agent’s name.";

    internal static int IndexOf(List<string> tokens, List<string> name)
    {
        for (var index = 0; index + name.Count <= tokens.Count; index++)
            if (tokens.Skip(index).Take(name.Count).SequenceEqual(name, StringComparer.Ordinal)) return index;
        return -1;
    }

    private static bool WordRune(Rune rune) => Rune.IsLetterOrDigit(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    // Lower-case words: letters, digits and marks, with apostrophes inside a word kept (as '); everything else separates.
    internal static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            if (WordRune(rune)) word.Append(Rune.ToLowerInvariant(rune).ToString());
            // Either apostrophe is the same one, so a typed stop word matches whichever the transcript has.
            else if (rune.Value is '\'' or '’' && word.Length > 0) word.Append('\'');
            else if (word.Length > 0)
            {
                tokens.Add(word.ToString().TrimEnd('\''));
                word.Clear();
            }
        }
        if (word.Length > 0) tokens.Add(word.ToString().TrimEnd('\''));
        return tokens;
    }
}

/// <summary>
/// Stops what the bot plays for a Cloak account: the voice reply being delivered (its remaining speech chunks and
/// generated clips are not played) and, through the bridge, the audio playing now and the music player. The reply's
/// text, already in the transcript, is untouched; the run is not cancelled.
/// </summary>
internal sealed class ChannelVoicePlaybackStops(Func<Guid, CancellationToken, Task> stopBridge)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _active = [];

    /// <summary>A delivery's stop token for its account, until <see cref="End"/>.</summary>
    internal CancellationTokenSource Begin(Guid accountId)
    {
        var stop = new CancellationTokenSource();
        lock (_gate) _active[accountId] = stop;
        return stop;
    }

    internal void End(Guid accountId, CancellationTokenSource stop)
    {
        lock (_gate)
            if (_active.TryGetValue(accountId, out var current) && current == stop) _active.Remove(accountId);
        stop.Dispose();
    }

    /// <summary>Stops the delivery first, so no further chunk starts, then the bridge's audio. True when a reply was being delivered.</summary>
    internal async Task<bool> StopAsync(Guid accountId, CancellationToken cancellationToken)
    {
        CancellationTokenSource? stop;
        lock (_gate)
        {
            _active.TryGetValue(accountId, out stop);
            try { stop?.Cancel(); }
            catch (ObjectDisposedException) { stop = null; }
        }
        await stopBridge(accountId, cancellationToken);
        return stop is not null;
    }
}

internal static class ChannelVoiceStopNames
{
    /// <summary>The name of the agent a voice binding talks to, read in the room owner's scope; null when the binding is gone.</summary>
    internal static async Task<string?> AgentNameAsync(string connectionString, Guid ownerUserId, Guid bindingId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT a.name FROM channel_bindings b
            JOIN agents a ON a.id=b.agent_id AND a.owner_user_id=b.owner_user_id
            WHERE b.id=@binding AND b.owner_user_id=@owner
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}
