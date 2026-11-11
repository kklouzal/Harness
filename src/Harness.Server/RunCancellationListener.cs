using System.Text.Json;

/// <summary>
/// Run cancellations committed inside another writer's transaction. A source correction retires a learned skill from a
/// trigger (invalidate_corrected_skills), whichever writer changed its evidence: a channel edit, a tool row, an exec
/// job's learning evidence. The withdrawal trigger (withdraw_skill_contexts) then cancels the runs that retain the skill,
/// in the owner's other conversations too, and none of those writers knows which. The trigger announces each with
/// <c>pg_notify</c>, which PostgreSQL delivers only when that transaction commits; this listener then does what an
/// explicit cancellation does after its commit (FeatureEndpoints.CancelRunAsync): it stops a started run in process and
/// refreshes the conversation's open streams. A notice sent while the connection is being replaced is lost: that run
/// then stops at its next durable write, as every such run did before.
/// </summary>
internal sealed class RunCancellationListener(
    IConfiguration configuration, DatabaseInitializationReadiness readiness, RunCancellationCoordinator cancellations,
    AssistantDeltaBroadcaster broadcaster, ILogger<RunCancellationListener> logger)
    : CommittedNoticeListener(configuration, readiness, logger, Channel, "trigger-committed run cancellations")
{
    internal const string Channel = "harness_run_cancelled";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override void Apply(string payload)
    {
        Cancellation? cancellation = null;
        try { cancellation = JsonSerializer.Deserialize<Cancellation>(payload, Json); }
        catch (JsonException) { }
        if (cancellation is not { Run: var run, Owner: var owner, Conversation: var conversation }
            || run == Guid.Empty || owner == Guid.Empty || conversation == Guid.Empty)
        {
            if (Logger.IsEnabled(LogLevel.Error))
                Logger.LogError("Ignored a malformed run cancellation notice of {Length} characters.", payload.Length);
            return;
        }
        if (cancellation.Started) cancellations.Cancel(run);
        broadcaster.NotifyDurableStateChanged(owner, conversation);
        broadcaster.Complete(owner, conversation, run);
    }

    private sealed record Cancellation(Guid Run, Guid Owner, Guid Conversation, bool Started);
}
