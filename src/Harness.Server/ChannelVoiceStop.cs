using Npgsql;
using System.Globalization;
using System.Text;

/// <summary>
/// The voice stop word (docs/channels.md#voice-stop-word): an utterance that is only the agent's name and "stop" stops
/// every sound the bot plays in its voice channel. The match is strict, so a sentence that merely contains "stop" ("don't
/// stop the music", "Nova, can you stop the timer") stays an ordinary utterance: the name and the stop phrase, optionally
/// with a greeting or "please" before (or "please" between name and stop), a short object ("it", "that", "talking") after, and repeated "stop"s.
/// </summary>
internal static class ChannelVoiceStopWord
{
    internal const string Word = "stop";
    private static readonly HashSet<string> Leading = new(StringComparer.Ordinal) { "hey", "ok", "okay", "please" };
    private static readonly HashSet<string> Objects = new(StringComparer.Ordinal) { "it", "that", "now", "please", "talking", "playing" };

    /// <summary>A cheap test that runs before the agent's name is read: no "stop" word, no command.</summary>
    internal static bool MayBeCommand(string transcript) => Tokens(transcript).Contains(Word);

    internal static bool IsCommand(string transcript, string agentName)
    {
        var tokens = Tokens(transcript);
        var name = Tokens(agentName);
        if (name.Count == 0 || tokens.Count > name.Count + 6) return false;
        var at = IndexOf(tokens, name);
        if (at < 0) return false;
        var before = tokens[..at];
        var after = tokens[(at + name.Count)..];
        // "Nova, stop", "hey Nova stop it", "Nova, please stop": the stop phrase follows the name, after at most one
        // politeness word.
        var polite = after.Count > 0 && after[0] is "please" or "ok" or "okay" ? 1 : 0;
        if (before.All(Leading.Contains) && before.Count <= 2 && StopPhrase(after[polite..])) return true;
        // "Stop, Nova", "please stop it Nova now": it precedes the name, which may end with "please" or "now".
        var leading = before.TakeWhile(Leading.Contains).Count();
        return leading <= 2 && StopPhrase(before[leading..]) && after.Count <= 1 && after.All(token => token is "please" or "now");
    }

    // stop+ followed by at most one short object.
    private static bool StopPhrase(List<string> tokens)
    {
        var stops = tokens.TakeWhile(token => token == Word).Count();
        if (stops is 0 or > 3) return false;
        var rest = tokens.Count - stops;
        return rest == 0 || rest == 1 && Objects.Contains(tokens[^1]);
    }

    private static int IndexOf(List<string> tokens, List<string> name)
    {
        for (var index = 0; index + name.Count <= tokens.Count; index++)
            if (tokens.Skip(index).Take(name.Count).SequenceEqual(name, StringComparer.Ordinal)) return index;
        return -1;
    }

    // Lower-case words: letters, digits and marks, with apostrophes inside a word kept; everything else separates.
    internal static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.SpacingCombiningMark
                || (rune.Value is '\'' or '’' && word.Length > 0))
                word.Append(Rune.ToLowerInvariant(rune).ToString());
            else if (word.Length > 0)
            {
                tokens.Add(word.ToString().TrimEnd('\'', '’'));
                word.Clear();
            }
        }
        if (word.Length > 0) tokens.Add(word.ToString().TrimEnd('\'', '’'));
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
