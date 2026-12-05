internal enum VoiceSidechatDecision
{
    Listen,
    Respond,
    Score,
}

/// <summary>The most recent agent playback when its audio completed successfully before the utterance.</summary>
internal readonly record struct VoiceSidechatPlayback(string? TriggeredBy, DateTime EndedAt);

internal static class VoiceSidechatPolicy
{
    internal const double Threshold = 0.116563;
    internal const string ModelRevision = "06f691ec63b3a4b6a522116d555156ac81e2e31f";
    internal const int HistoryLimit = 8;
    private const int MinimumFirstContactWords = 24;
    private const int MinimumFirstContactSpeechMilliseconds = 10_000;
    private static readonly TimeSpan GroupWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SoloWindow = TimeSpan.FromSeconds(60);

    internal static VoiceSidechatDecision ReferenceDecision(ShadowScene reference)
    {
        // At threshold one, a perfect top-person score isolates the existing entry guards. No model score isolates
        // its separate question shortcut, so the two routes share the same authority as Audience.
        if (!ChannelAudienceAdmission.Admits(reference, 1, true, 1))
            return VoiceSidechatDecision.Listen;
        return ChannelAudienceAdmission.Admits(reference, 0, false, 1) ? VoiceSidechatDecision.Respond : VoiceSidechatDecision.Score;
    }

    internal static bool InContinuation(ShadowScene reference, IReadOnlyList<ShadowLine> modelHistory, VoiceSidechatPlayback? playback)
    {
        if (playback is not { } completed || completed.TriggeredBy != reference.SpeakerNativeUserId)
            return false;

        var elapsed = reference.At - completed.EndedAt;
        if (elapsed < TimeSpan.Zero || elapsed > SoloWindow)
            return false;
        if (elapsed <= GroupWindow)
            return true;
        return !modelHistory.TakeLast(HistoryLimit).Any(line => line.NativeUserId is { } human && human != reference.SpeakerNativeUserId);
    }

    /// <summary>The quiet-room eligibility screen, after the existing guards and before any model call.</summary>
    internal static bool IsFirstContactCandidate(ShadowScene reference, int? speechMilliseconds)
    {
        if (speechMilliseconds is null or < MinimumFirstContactSpeechMilliseconds
            || reference.RosterSource != AudienceRosterSource.Presence
            || reference.CrowdOrNone.Present is null || reference.CrowdOrNone.Speakers != 0)
            return false;

        var wordCount = 0;
        var inWord = false;
        foreach (var character in reference.Text)
        {
            var wordCharacter = !PythonText.IsSpace(character);
            if (wordCharacter && !inWord && ++wordCount == MinimumFirstContactWords)
                return true;
            inWord = wordCharacter;
        }
        return false;
    }
}

internal sealed record VoiceSidechatLine(string Speaker, string Text, string Role);

/// <summary>The pinned model sees local speaker aliases and utterances, never channel or account identifiers.</summary>
internal sealed record VoiceSidechatRequest(string Agent, string Speaker, string Utterance,
    IReadOnlyList<VoiceSidechatLine> History, bool? Alone);
