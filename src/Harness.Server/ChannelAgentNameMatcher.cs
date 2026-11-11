internal static class ChannelAgentNameMatcher
{
    /// <summary>
    /// Whether the text names the agent: the name's words, in order, as whole words of the text. It reads words exactly
    /// as the voice stop word does (<see cref="ChannelVoiceStopWord.Tokens"/>: case, punctuation and spacing ignored),
    /// so a name that stops the bot also triggers it. "Dr Ada" and "Dr., Ada" name "Dr. Ada"; "renovation" does not
    /// name "Nova", and "Elise" does not name "Élise".
    /// </summary>
    internal static bool IsPresent(string transcript, string agentName)
    {
        var name = ChannelVoiceStopWord.Tokens(agentName);
        return name.Count > 0 && ChannelVoiceStopWord.IndexOf(ChannelVoiceStopWord.Tokens(transcript), name) >= 0;
    }
}
