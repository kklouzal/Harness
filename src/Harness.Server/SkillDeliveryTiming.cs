using System.Diagnostics;

// Delivery at the right time (docs/goals-and-skills.md "Delivery timing"): at run start and rebuilds lexical retrieval
// over the task (SkillStore.LookupAsync, with learned aliases) picks skills; at each completed tool group the same procedure matcher the
// maintenance pass uses (SkillProcedure) adds a skill whose procedure the calls have begun (just in time) or whose
// pitfall a failed call just hit (error). Active skills only, at most MaximumTriggeredSkills triggered per run, never a
// revision already present (the retained-context checks in PrepareAsync).
internal sealed partial class SkillContextSession
{
    internal const int MaximumTriggeredSkills = 3;

    private IReadOnlyList<SkillCandidate> catalog = [];
    private IReadOnlyList<StoredSkill> taskSelected = [];
    // Skills a boundary triggered, in trigger order, with how and at which call; they stay wanted for the rest of the run.
    private readonly List<(StoredSkill Skill, SkillTrigger Trigger, int ToolIndex)> triggered = [];
    private int observedCalls;
    private readonly Dictionary<Guid, (SkillTrigger Trigger, int ToolIndex)> selectionReasons = [];

    // The run's completed calls since its latest user message, as the matcher sees them.
    internal static List<SkillToolStep> RunSteps(IReadOnlyList<HarnessMessage> messages)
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
                steps.Add(SkillProcedure.Step(call.ToolName, call.ArgumentsJson, null, result: message.Content));
        }
        return steps;
    }

    internal static long LastTriggerTicks { get; private set; }

    private void Trigger(IReadOnlyList<HarnessMessage> messages)
    {
        var timer = Stopwatch.StartNew();
        var steps = RunSteps(messages);
        // Only new calls can trigger: a boundary that adds none (a rebuild) changes nothing.
        if (steps.Count <= observedCalls) { observedCalls = steps.Count; return; }
        var fresh = steps.Skip(observedCalls).ToArray();
        observedCalls = steps.Count;
        foreach (var candidate in catalog)
        {
            if (triggered.Count >= MaximumTriggeredSkills) break;
            if (candidate.Signature is not { } signature || triggered.Any(item => item.Skill.Id == candidate.Skill.Id)
                || taskSelected.Any(skill => skill.Id == candidate.Skill.Id)) continue;
            if (fresh.Any(step => SkillProcedure.ErrorMatches(signature, step)))
                triggered.Add((candidate.Skill, SkillTrigger.Error, steps.Count));
            else if (SkillProcedure.PrefixStarted(signature, steps))
                triggered.Add((candidate.Skill, SkillTrigger.JustInTime, steps.Count));
        }
        LastTriggerTicks = timer.ElapsedTicks;
    }

    // Error-triggered first (the agent is stuck now), then just in time, then the task's choices.
    private IReadOnlyList<StoredSkill> SelectedWithTriggers()
    {
        var result = new List<StoredSkill>();
        foreach (var item in triggered.OrderBy(item => item.Trigger == SkillTrigger.Error ? 0 : 1))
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
        IEnumerable<(Guid Id, int Revision)> accepted, CancellationToken token)
    {
        var window = SkillWindow.ForRun(claim.Id, claim.ConversationId, clock.GetUtcNow());
        foreach (var (id, revision) in accepted)
        {
            var (trigger, toolIndex) = attachedIds.Contains(id) ? (SkillTrigger.Attached, observedCalls)
                : selectionReasons.GetValueOrDefault(id, (SkillTrigger.Task, observedCalls));
            await SkillOutcomeStore.RecordUsageAsync(connection, transaction, claim.OwnerUserId,
                new SkillUsage(id, revision, trigger, window, toolIndex), token);
        }
    }
}
