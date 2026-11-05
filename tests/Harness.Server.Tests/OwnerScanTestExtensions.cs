namespace Harness.Server.Tests;

/// <summary>
/// One step of a scheduler's sweep for tests that assert what happens next, not to whom: the production
/// schedule names the owners with due work, then the first with an action takes it, as the worker would.
/// </summary>
internal static class OwnerScanTestExtensions
{
    private static readonly TimeSpan SweepDelay = TimeSpan.FromSeconds(30);

    internal static async Task<ConversationWakeCandidate?> PeekDueAsync(this ConversationWakeStore store, DateTime utcNow,
        CancellationToken token, IReadOnlyCollection<Guid>? excludedConversationIds = null)
    {
        foreach (var owner in (await store.ReadScheduleAsync(utcNow, SweepDelay, token)).DueOwners)
            if (await store.PeekDueAsync(owner, utcNow, token, excludedConversationIds) is { } candidate) return candidate;
        return null;
    }

    internal static async Task<TimeSpan> NextWakeDelayAsync(this ConversationWakeStore store, DateTime utcNow,
        TimeSpan maximumDelay, CancellationToken token) =>
        (await store.ReadScheduleAsync(utcNow, maximumDelay, token)).Delay;

    internal static async Task<CronSchedulerAction> ProcessOneAsync(this CronJobStore store, DateTime utcNow, CancellationToken token)
    {
        foreach (var owner in (await store.ReadScheduleAsync(utcNow, SweepDelay, token)).DueOwners)
        {
            var action = await store.ProcessOneAsync(owner, utcNow, token);
            if (action.Progressed) return action;
        }
        return new(false);
    }

    internal static async Task<TimeSpan> NextWakeDelayAsync(this CronJobStore store, DateTime utcNow,
        TimeSpan maximumDelay, CancellationToken token) =>
        (await store.ReadScheduleAsync(utcNow, maximumDelay, token)).Delay;
}
