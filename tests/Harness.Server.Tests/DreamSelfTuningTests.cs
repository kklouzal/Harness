using Xunit;

namespace Harness.Server.Tests;

// The self-tuning start budget's rule (DreamSelfTuning.Evaluate), on recorded attempts.
public sealed class DreamSelfTuningTests
{
    private static readonly TimeSpan Recent = TimeSpan.FromHours(1);
    private static readonly TimeSpan Old = TimeSpan.FromDays(2);

    // A rejected range of `tokens` on its own page, then the halves that cleared it (each accepted).
    private static IEnumerable<DreamSelfTuning.Evidence> ClearedRejection(int tokens, TimeSpan age, int halves = 2)
    {
        var page = Guid.NewGuid();
        yield return new(page, 1, 0, halves, tokens, DreamSelfTuning.Narrowed, age);
        for (var half = 0; half < halves; half++)
            yield return new(page, 1, half, half + 1, tokens / 2 - half, DreamSelfTuning.Accepted, age);
    }

    private static IEnumerable<DreamSelfTuning.Evidence> Accepted(int tokens, int count, TimeSpan age) =>
        Enumerable.Range(0, count).Select(_ => new DreamSelfTuning.Evidence(
            Guid.NewGuid(), 1, 0, 1, tokens, DreamSelfTuning.Accepted, age));

    [Fact]
    public void NoEvidenceOrASingleRejectionLeavesTheProviderLimit()
    {
        Assert.Equal(new(null, false), DreamSelfTuning.Evaluate([]));
        Assert.Equal(new(null, false), DreamSelfTuning.Evaluate([.. ClearedRejection(180_000, Recent), .. Accepted(40_000, 5, Recent)]));
    }

    // Production 2026-11-16's shape: two attachment-heavy chunks of 177-187k rejected and cleared by their halves, while
    // ~40k pages pass. The start budget is the largest size below the failing ones; no probe within a day of them.
    [Fact]
    public void TwoClearedRejectionsBoundTheStartBelowTheFailingSizes()
    {
        var attempts = new List<DreamSelfTuning.Evidence>([
            .. Accepted(40_000, 20, Recent), .. ClearedRejection(187_000, Recent), .. ClearedRejection(177_000, Recent)]);
        // Accepted halves: 93,500 and 93,499; 88,500 and 88,499. At 93,499 and above, two rejections tie two accepted
        // halves (not failing); at 93,500 and above they outweigh one: failing.
        Assert.Equal(new(93_499, false), DreamSelfTuning.Evaluate(attempts));
        // A day later the next fresh chunk probes the provider limit.
        Assert.Equal(new(93_499, true), DreamSelfTuning.Evaluate(attempts.Select(attempt => attempt with { Age = Old }).ToList()));
    }

    // Recovery: accepted probes at or above the failing sizes outweigh the rejections, and the budget lifts.
    [Fact]
    public void AcceptedProbesLiftTheBudget()
    {
        List<DreamSelfTuning.Evidence> attempts = [.. ClearedRejection(187_000, Old), .. ClearedRejection(177_000, Old)];
        Assert.NotNull(DreamSelfTuning.Evaluate(attempts).Tokens);
        attempts.AddRange(Accepted(200_000, 1, Recent));
        Assert.NotNull(DreamSelfTuning.Evaluate(attempts).Tokens);
        attempts.AddRange(Accepted(210_000, 1, Recent));
        Assert.Equal(new(null, false), DreamSelfTuning.Evaluate(attempts));
    }

    // Two rejections among more accepted attempts of that size are noise, not a size limit.
    [Fact]
    public void RejectionsOutweighedByAcceptedAttemptsOfTheirSizeDoNotCount()
    {
        Assert.Equal(new(null, false), DreamSelfTuning.Evaluate([
            .. Accepted(190_000, 3, Recent), .. ClearedRejection(187_000, Recent), .. ClearedRejection(180_000, Recent)]));
    }

    // Only a rejection that narrowing alone cleared is size-related: one whose range ends in an unprocessable message
    // failed for its content, and one whose range is not yet passed is undecided.
    [Fact]
    public void OnlyRejectionsClearedByNarrowingCount()
    {
        var poisoned = Guid.NewGuid();
        var pending = Guid.NewGuid();
        List<DreamSelfTuning.Evidence> attempts = [
            .. ClearedRejection(180_000, Recent),
            new(poisoned, 1, 0, 4, 190_000, DreamSelfTuning.Narrowed, Recent),
            new(poisoned, 1, 0, 2, 95_000, DreamSelfTuning.Accepted, Recent),
            new(poisoned, 1, 2, 3, 1_000, DreamSelfTuning.Unprocessable, Recent),
            new(poisoned, 1, 3, 4, 90_000, DreamSelfTuning.Accepted, Recent),
            new(pending, 1, 5, 9, 200_000, DreamSelfTuning.Narrowed, Recent),
            new(pending, 1, 5, 7, 100_000, DreamSelfTuning.Accepted, Recent),
            // Another stage of the same page does not pass the range.
            new(pending, 2, 0, 9, 1_000, DreamSelfTuning.Accepted, Recent),
        ];
        Assert.Equal(new(null, false), DreamSelfTuning.Evaluate(attempts));
        // Passing the pending range makes it the second size-related rejection.
        attempts.Add(new(pending, 1, 7, 10, 100_000, DreamSelfTuning.Accepted, Recent));
        Assert.NotNull(DreamSelfTuning.Evaluate(attempts).Tokens);
    }

    [Fact]
    public void TheBudgetNeverGoesBelowTheFloor()
    {
        Assert.Equal(DreamSelfTuning.FloorTokens, DreamSelfTuning.Evaluate([
            .. ClearedRejection(30_000, Recent), .. ClearedRejection(31_000, Recent)]).Tokens);
    }
}
