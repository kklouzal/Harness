// Delivery at the right time (docs/skills.md "Delivery timing"). The task's words (SkillStore.LookupAsync,
// with learned aliases) only nominate a skill that has a procedure signature; at each completed tool group the same
// procedure matcher the maintenance pass uses (SkillProcedure) delivers it once the latest calls perform enough of its
// procedure (SkillProcedure.NominatedFloor), and delivers any other active skill whose procedure the calls have begun
// (just in time) or perform to SkillProcedure.DeliveryFloor. A skill without a signature yet is delivered on the task's
// words as before (Selection). Measured on the labelled replay.
// Active skills only, never a revision already present (the retained-context checks in PrepareAsync).
internal sealed partial class SkillContextSession
{
    // Per run, as before: at most three just-in-time skills, and at most three the task's words selected that the
    // calls confirmed.
    internal const int MaximumTriggeredSkills = 3;

    private IReadOnlyList<SkillCandidate> catalog = [];
    private string? catalogVersion;
    private DateTimeOffset catalogReadAt;
    private IReadOnlyList<StoredSkill> taskSelected = [];
    // Skills the task's words selected this run that wait for the calls to confirm them.
    private readonly HashSet<Guid> nominated = [];
    // Skills a boundary triggered, in trigger order, with how and at which call; they stay wanted for the rest of the run.
    private readonly List<(StoredSkill Skill, SkillTrigger Trigger, int ToolIndex)> triggered = [];
    private int observedCalls;
    private readonly Dictionary<Guid, (SkillTrigger Trigger, int ToolIndex)> selectionReasons = [];
    // The run's parsed calls by position, reused while the same call and result objects are still there.
    private readonly List<RunStep> runSteps = [];

    internal sealed record RunStep(HarnessToolCall Call, HarnessMessage Result, SkillToolStep Step);

    // The run's completed calls since its latest user message, as the matcher sees them. With a cache, a call already
    // parsed at the same position (the same call and result objects) is not parsed again.
    internal static List<SkillToolStep> RunSteps(IReadOnlyList<HarnessMessage> messages, List<RunStep>? cache = null)
    {
        var start = 0;
        for (var index = messages.Count - 1; index >= 0; index--)
            if (messages[index].Kind == HarnessMessageKind.User) { start = index; break; }
        var calls = new Dictionary<string, HarnessToolCall>(StringComparer.Ordinal);
        var steps = new List<SkillToolStep>();
        for (var index = start; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Kind == HarnessMessageKind.Assistant)
                foreach (var call in message.ToolCalls) calls[call.CallId] = call;
            else if (message.Kind == HarnessMessageKind.ToolResult && message.ToolCallId is { } id && calls.Remove(id, out var call)
                && !SkillProcedure.IsBookkeeping(call.ToolName))
            {
                var position = steps.Count;
                if (cache is not null && position < cache.Count && ReferenceEquals(cache[position].Call, call)
                    && ReferenceEquals(cache[position].Result, message))
                {
                    steps.Add(cache[position].Step);
                    continue;
                }
                var step = SkillProcedure.Step(call.ToolName, call.ArgumentsJson, null, result: message.Content);
                steps.Add(step);
                if (cache is null) continue;
                if (position < cache.Count) cache.RemoveRange(position, cache.Count - position);
                cache.Add(new(call, message, step));
            }
        }
        if (cache is not null && cache.Count > steps.Count) cache.RemoveRange(steps.Count, cache.Count - steps.Count);
        return steps;
    }

    // How the task's words select a skill: nominated for the calls to confirm when it has a signature; delivered at
    // once when none is derived yet, or for a skill the owner wrote whose text names no tool or code; never for a
    // learned skill whose source calls left it neither steps nor keywords (on the replay, 56 such deliveries of learned
    // chat skills, none useful).
    private enum TaskSelection { Nominate, Deliver, Skip }

    private TaskSelection Selection(StoredSkill skill) =>
        catalog.FirstOrDefault(candidate => candidate.Id == skill.Id) is not { Signature: { } signature } candidate
            ? TaskSelection.Deliver
            : !signature.Empty ? TaskSelection.Nominate : candidate.Learned ? TaskSelection.Skip : TaskSelection.Deliver;

    private async Task TriggerAsync(IReadOnlyList<HarnessMessage> messages, CancellationToken token)
    {
        var steps = RunSteps(messages, runSteps);
        // Only new calls can trigger: a boundary that adds none (a rebuild) changes nothing.
        if (steps.Count <= observedCalls) { observedCalls = steps.Count; return; }
        foreach (var candidate in catalog)
        {
            if (candidate.Signature is not { Empty: false } signature || triggered.Any(item => item.Skill.Id == candidate.Id)) continue;
            var trigger = nominated.Contains(candidate.Id) ? SkillTrigger.Task : SkillTrigger.JustInTime;
            if (triggered.Count(item => item.Trigger == trigger) >= MaximumTriggeredSkills) continue;
            var recent = SkillProcedure.Recent(signature, steps);
            if ((trigger == SkillTrigger.Task ? recent >= SkillProcedure.NominatedFloor
                : recent >= SkillProcedure.DeliveryFloor || SkillProcedure.PrefixStarted(signature, steps))
                && await store.GetRevisionAsync(claim.OwnerUserId, agentId, candidate.Id, candidate.Revision, token) is { } skill)
                triggered.Add((skill, trigger, steps.Count));
        }
        // Last: a read that failed leaves these calls for the next boundary.
        observedCalls = steps.Count;
    }

    private void Nominate(IReadOnlyList<StoredSkill> selection)
    {
        taskSelected = [.. selection.Where(skill => Selection(skill) == TaskSelection.Deliver)];
        nominated.UnionWith(selection.Where(skill => Selection(skill) == TaskSelection.Nominate).Select(skill => skill.Id));
    }

    // Triggered skills in trigger order, then the task's unconfirmable choices.
    private IReadOnlyList<StoredSkill> SelectedWithTriggers()
    {
        var result = new List<StoredSkill>();
        foreach (var item in triggered)
        {
            result.Add(item.Skill);
            selectionReasons.TryAdd(item.Skill.Id, (item.Trigger, item.ToolIndex));
        }
        foreach (var skill in taskSelected.Where(skill => result.All(chosen => chosen.Id != skill.Id)))
        {
            result.Add(skill);
            selectionReasons.TryAdd(skill.Id, (SkillTrigger.Task, observedCalls));
        }
        return result;
    }

    // The use rows of newly accepted deliveries, in the acceptance transaction (SkillOutcomeStore; a multi-user
    // channel conversation records none).
    private async Task RecordUsesAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        IEnumerable<SkillDeliveryKey> accepted, CancellationToken token)
    {
        var window = SkillWindow.ForRun(claim.Id, claim.ConversationId, clock.GetUtcNow());
        foreach (var (id, revision, _) in accepted)
        {
            var (trigger, toolIndex) = attachedIds.Contains(id) ? (SkillTrigger.Attached, observedCalls)
                : selectionReasons.GetValueOrDefault(id, (SkillTrigger.Task, observedCalls));
            await SkillOutcomeStore.RecordUsageAsync(connection, transaction, claim.OwnerUserId,
                new SkillUsage(id, revision, trigger, window, toolIndex), token);
        }
    }
}
