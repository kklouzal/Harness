using System.Text.Json;

// Dreaming's stage 2 (owner design 2026-11-13): after the memory review (stage 1), a page whose conversation holds a window
// the skill evidence gate skipped (tool work without an error then a fix, or prose) is read once more, only to flag procedures
// that may deserve a skill, in tool work or in prose (role-play, writing, research, planning). Stage 1 stays memory-only:
// round 14 measured that asking the memory stage for skill signals cut its memory edits (18 to 13 on six production chunks).
// Stage 2 writes no memory. Each signal marks the skipped skill-learning
// windows holding its evidence (SkillLearningStore.FlagWindowsAsync) for the evaluation, which reads the original records
// and decides; a new learned skill still starts Learning. A false flag costs one evaluation.
internal static class DreamSkillStage
{
    internal const int Stage = 2;
    internal const int MaxSignals = 4;
    internal const int MaxSignalEvidence = 8;
    internal const int MaxNoteRunes = 200;
    // The tool outline beside an assistant message: its run's completed calls in order, each line bounded.
    internal const int MaxOutlineCalls = 24;
    internal const int MaxOutlineLineChars = 160;

    internal static readonly string[] Kinds =
        ["explicit_request", "procedure_taught", "correction", "error_fix", "discovered_technique"];
    // Kinds the user's own words establish: a signal of one must cite a user_request message (Parse).
    internal static readonly string[] UserEvidenceKinds = ["explicit_request", "procedure_taught", "correction"];
    // Kinds a method can show in prose alone (role-play, writing, research, planning): they may flag a window without tool
    // work, and the evaluation then judges a prose method on the user's own messages (SkillLearningWorker.ProseFlag).
    // error_fix needs a failed step and its fix, which only tool work shows.
    internal static readonly string[] ProseKinds = ["explicit_request", "procedure_taught", "correction", "discovered_technique"];

    // Stage 2's task, the final user turn after Dreaming's shared contract and page source (MemoryMaintenanceCoordinator.DreamMessages).
    internal const string Task =
        "Review stage 2 of 2, skills. You read this page for reusable procedures that may deserve a skill: a written method another agent could follow later on a different task of the same kind. " +
        "You only flag. A separate evaluation reads the original records of each flagged part and decides whether a skill is written, so flag a plausible procedure rather than miss it. " +
        "Procedures live in tool work and in prose alike: role-play, writing, research and planning can hold a skill, such as a way to run a kind of scene, structure a kind of document, or work through a kind of question, that the user stated, shaped with corrections, or accepted. A procedure is a method another agent could follow, not a fact: facts about people, characters, settings or the world are memory. " +
        "Return only JSON with exactly one property, signals. signals is an array of at most four objects with exactly kind, evidenceMessageIds and note; return signals:[] when the page holds no procedure. " +
        "kind is one of: explicit_request (the user asked to keep, remember or reuse how something was done, or to make a skill of it); procedure_taught (the user described how to do a kind of task: steps, an order, or rules for the method); correction (the user corrected how the work was done and the corrected method was then used); error_fix (a tool step failed, was diagnosed and fixed, so the working method is known); discovered_technique (the work arrived at a non-obvious method, through tool steps or through iterations the user accepted). explicit_request, procedure_taught and correction must cite the user's own message. " +
        "evidenceMessageIds is a nonempty array of at most eight message ids, such as m3, copied exactly from messages[].id: the messages where the procedure is asked for, taught, corrected or carried out. " +
        "note is one line of at most 200 Unicode characters naming the reusable method in general terms (what it achieves and its key technique), not this conversation's particulars; never put secrets, credentials or personal values in it. " +
        "Do not flag: small talk; a story, scene, answer, summary or analysis that shows no method reusable on another task of its kind; a character's, persona's or person's description; a lone preference about tone, format or style (memory keeps those); a news or information lookup, a single tool call that answers a question, or ordinary use of one tool; plans that were not carried out; work that failed without a fix. " +
        "One procedure is one signal even when it spans several messages; never flag the same procedure twice.";

    internal const string CorrectionInstruction = "No signals were recorded. Return the complete corrected signals against the same supplied messages, retaining every still-supported signal. Copy evidenceMessageIds only from messages[].id, never ids mentioned inside content. Return signals:[] only when the chunk holds no procedure.";

    internal static readonly HarnessJsonSchema Schema = new(
        "memory_dream_skill_signals",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                signals = new
                {
                    type = "array",
                    maxItems = MaxSignals,
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new
                        {
                            kind = new { type = "string", @enum = Kinds },
                            evidenceMessageIds = new
                            {
                                type = "array",
                                minItems = 1,
                                maxItems = MaxSignalEvidence,
                                items = new { type = "string" }
                            },
                            note = new { type = "string", maxLength = MaxNoteRunes }
                        },
                        required = new[] { "kind", "evidenceMessageIds", "note" }
                    }
                }
            },
            required = new[] { "signals" }
        }));

    internal sealed record Signal(string Kind, IReadOnlyList<Guid> EvidenceMessageIds, string Note);

    // A model-authored mistake throws ProviderProtocolException, so the chunk takes Dreaming's one correction, then narrows.
    internal static IReadOnlyList<Signal> Parse(string json, IReadOnlyList<MemoryMaintenanceStore.DreamMessage> supplied)
    {
        using var document = MemoryMaintenanceCoordinator.ParseJson(json, "Dreaming's skill review returned invalid JSON.");
        var root = document.RootElement;
        if (!MemoryCuratorWorker.HasExactProperties(root, ["signals"])
            || root.GetProperty("signals").ValueKind != JsonValueKind.Array)
            throw new ProviderProtocolException("The skill review must return exactly one property, signals, containing an array.");
        var count = root.GetProperty("signals").GetArrayLength();
        if (count > MaxSignals)
            throw new ProviderProtocolException($"The skill review returned {count} signals; at most {MaxSignals} are allowed.");
        var handles = supplied.Select((message, index) => (MemoryMaintenanceCoordinator.DreamHandle(index), message.Id))
            .ToDictionary(pair => pair.Item1, pair => pair.Id, StringComparer.Ordinal);
        var signals = new List<Signal>();
        var index = -1;
        foreach (var item in root.GetProperty("signals").EnumerateArray())
        {
            index++;
            if (!MemoryCuratorWorker.HasExactProperties(item, ["kind", "evidenceMessageIds", "note"])
                || item.GetProperty("kind").ValueKind != JsonValueKind.String
                || item.GetProperty("note").ValueKind != JsonValueKind.String
                || item.GetProperty("evidenceMessageIds").ValueKind != JsonValueKind.Array)
                throw new ProviderProtocolException(
                    $"signals[{index}] must contain exactly a string kind, an evidenceMessageIds array and a string note.");
            var kind = item.GetProperty("kind").GetString()!;
            if (!Kinds.Contains(kind, StringComparer.Ordinal))
                throw new ProviderProtocolException($"signals[{index}].kind must be one of {string.Join(", ", Kinds)}.");
            // Only a pointer for the skill learner: shortened to its line, it still points, and the other signals are kept.
            var note = MemoryCuratorWorker.BoundReason(
                string.Join(' ', item.GetProperty("note").GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), MaxNoteRunes);
            if (note.Length == 0)
                throw new ProviderProtocolException($"signals[{index}].note must not be empty.");
            var evidence = item.GetProperty("evidenceMessageIds");
            if (evidence.GetArrayLength() is 0 or > MaxSignalEvidence)
                throw new ProviderProtocolException(
                    $"signals[{index}].evidenceMessageIds must contain 1 to {MaxSignalEvidence} ids.");
            var ids = new List<Guid>();
            foreach (var value in evidence.EnumerateArray())
            {
                var id = Guid.Empty;
                if (value.ValueKind != JsonValueKind.String || !handles.TryGetValue(value.GetString()!, out id))
                    throw new ProviderProtocolException(
                        $"signals[{index}].evidenceMessageIds[{ids.Count}] is not an exact supplied message id; copy one of messages[].id, such as m1.");
                if (!ids.Contains(id)) ids.Add(id);
            }
            // A kind that rests on what the user said must cite the user's own message.
            if (UserEvidenceKinds.Contains(kind, StringComparer.Ordinal)
                && !ids.Any(id => supplied.First(message => message.Id == id).IsHumanEvidence))
                throw new ProviderProtocolException(
                    $"signals[{index}] ({kind}) must cite the user's own message (origin user_request).");
            signals.Add(new(kind, ids, note));
        }
        return signals;
    }

    // One outline per run: its completed tool calls in order, "name status: command or arguments", each line bounded.
    internal static string Outline(IEnumerable<(string Name, string Status, string Text)> calls)
    {
        var lines = calls.Take(MaxOutlineCalls + 1).Select(call =>
        {
            var text = string.Join(' ', call.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var line = text.Length == 0 ? $"{call.Name} {call.Status}" : $"{call.Name} {call.Status}: {text}";
            return TextBounds.Ellipsize(line, MaxOutlineLineChars);
        }).ToList();
        if (lines.Count > MaxOutlineCalls) lines[MaxOutlineCalls] = "(more calls not shown)";
        return string.Join('\n', lines);
    }
}
