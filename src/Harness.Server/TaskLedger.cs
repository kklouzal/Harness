using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

/// <summary>
/// The task ledger of a coding conversation (docs/coding.md#the-task-ledger): the parts of the whole task, kept by its lead
/// (<see cref="CodingLead"/>) with the <see cref="TaskLedgerTool"/>. It outlives summarized history: the status of every
/// turn, and of one that compacted, shows it anew. The lead writes what needs judgement (the parts, what they need first,
/// whether one is done); who works on a part and what is not merged is read from the team when the ledger is shown
/// (<see cref="StateOf"/>), so it cannot go stale.
/// </summary>
internal sealed record TaskLedger(string Goal, IReadOnlyList<TaskLedger.Part> Parts)
{
    internal const int MaximumParts = 40;
    internal const int MaximumGoalCharacters = 600;
    internal const int MaximumIdCharacters = 24;
    internal const int MaximumTitleCharacters = 100;
    internal const int MaximumTextCharacters = 200;

    /// <summary>What a status shows at most (<see cref="Describe"/>); it shares the status frame with the team's lines.</summary>
    internal const int MaximumDescribedCharacters = 4_000;

    // The lead sets these.
    internal const string Open = "open";
    internal const string Done = "done";
    internal const string Dropped = "dropped";
    internal const string Blocked = "blocked";

    // An open part is in one of these (StateOf).
    internal const string Working = "working";
    internal const string Unmerged = "unmerged";
    internal const string Ended = "ended";
    internal const string Ready = "ready";
    internal const string Waiting = "waiting";

    /// <param name="Agents">The subagents given the part, oldest first.</param>
    internal sealed record Part(string Id, string Title, string? DoneWhen, IReadOnlyList<string> After, string State, string? Note,
        IReadOnlyList<Assignment> Agents)
    {
        [JsonIgnore] internal bool Closed => State is Done or Dropped;
    }

    /// <param name="Revision">The ledger's revision that gave the subagent the part: its latest one is what it works on.</param>
    internal sealed record Assignment(string Handle, long Revision);

    /// <summary>A change to one part, by id: null leaves a value as it is, an empty text or list clears it.</summary>
    internal sealed record Change(string Id, string? Title, string? DoneWhen, IReadOnlyList<string>? After, string? State, string? Note);

    private static readonly JsonSerializerOptions Json = new(ModelInputJson.Options) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal string Serialize() => JsonSerializer.Serialize(this, Json);

    internal static TaskLedger Parse(string json) => JsonSerializer.Deserialize<TaskLedger>(json, Json)
        ?? throw new InvalidOperationException("A stored task ledger is empty.");

    [JsonIgnore] internal int ClosedParts => Parts.Count(part => part.Closed || part.State == Blocked);

    /// <summary>
    /// The ledger after the lead's changes; unnamed parts stay as they are. A new goal with a new part starts a new ledger when
    /// nothing of the old one is left. Throws with the reason, and changes nothing, when a change is impossible or not true: a
    /// part is not done while its subagent works on it or its branch is not merged.
    /// </summary>
    internal static TaskLedger Apply(TaskLedger? current, string? goal, IReadOnlyList<Change> changes,
        IReadOnlyList<SubagentStore.RosterMember> team)
    {
        if (current is null && goal is null)
            throw Refused("There is no ledger yet: give goal (the whole task and when it is done) with its parts.");
        var fresh = current is null || goal is not null && goal != current.Goal && current.Parts.All(part => part.Closed)
            && changes.Any(change => current.Parts.All(part => part.Id != change.Id));
        var parts = fresh ? [] : current!.Parts.ToList();
        var done = parts.Where(part => part.State == Done).Select(part => part.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            var index = parts.FindIndex(part => part.Id == change.Id);
            if (index < 0)
            {
                if (change.Title is null)
                    throw Refused($"There is no part \"{change.Id}\"; a new one needs a title." +
                        (parts.Count == 0 ? "" : $" The parts are {string.Join(", ", parts.Select(part => part.Id))}."));
                index = parts.Count;
                parts.Add(new(change.Id, change.Title, null, [], Open, null, []));
            }
            var part = parts[index];
            parts[index] = part with
            {
                Title = change.Title ?? part.Title,
                DoneWhen = change.DoneWhen is null ? part.DoneWhen : NullIfEmpty(change.DoneWhen),
                After = change.After ?? part.After,
                State = change.State ?? part.State,
                Note = change.Note is null ? part.Note : NullIfEmpty(change.Note)
            };
        }
        if (parts.Count == 0) throw Refused("A ledger needs parts: give at least one, with id and title.");
        if (parts.Count > MaximumParts)
            throw Refused($"A ledger has at most {MaximumParts} parts, and this makes {parts.Count}: combine small ones.");
        var ledger = new TaskLedger(goal ?? current!.Goal, parts);
        foreach (var part in changes.Select(change => change.Id).Distinct().Select(id => parts.Find(part => part.Id == id)!))
            ledger.Check(part, team, done.Contains(part.Id));
        if (ledger.Cycle() is { } cycle) throw Refused($"These parts wait for each other: {string.Join(" after ", cycle)}.");
        return ledger;
    }

    // A part that was done stays so, whatever else its subagent has done since.
    private void Check(Part part, IReadOnlyList<SubagentStore.RosterMember> team, bool wasDone)
    {
        if (part.After.FirstOrDefault(id => id == part.Id || Parts.All(other => other.Id != id)) is { } wrong)
            throw Refused(wrong == part.Id ? $"{part.Id} cannot come after itself."
                : $"{part.Id} comes after \"{wrong}\", which is not a part. The parts are {string.Join(", ", Parts.Select(other => other.Id))}.");
        if (part is { State: Blocked, Note: null })
            throw Refused($"{part.Id} is blocked: say in its note what the user must decide or provide.");
        if (part.State != Done || wasDone) return;
        // A retired one's branch is parked: it shows as not merged, but only the user can delete it, so it holds up nothing.
        foreach (var member in Current(part, team).Where(member => !member.Retired))
        {
            if (member.Working)
                throw Refused($"{part.Id} is not done: {member.Handle} is still working on it. Wait for its report, or cancel it.");
            if (member.Unmerged)
                throw Refused($"{part.Id} is not done: the work of {member.Handle} is not merged. Merge it with git_sync, or retire " +
                    $"{member.Handle} with discard_unmerged if you do not want it.");
        }
    }

    // The parts of one circle of After, or null.
    private List<string>? Cycle()
    {
        var after = Parts.ToDictionary(part => part.Id, part => part.After, StringComparer.Ordinal);
        var finished = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        List<string>? Visit(string id)
        {
            if (finished.Contains(id)) return null;
            if (path.IndexOf(id) is var start and >= 0) return [.. path[start..], id];
            path.Add(id);
            foreach (var next in after[id])
                if (Visit(next) is { } found) return found;
            path.RemoveAt(path.Count - 1);
            finished.Add(id);
            return null;
        }
        return Parts.Select(part => Visit(part.Id)).FirstOrDefault(found => found is not null);
    }

    /// <summary>
    /// The ledger with a part given to subagents, which opens it again. Without a part's id, the open part a new subagent's
    /// title names is meant, when nobody has it. Null when no part is meant; throws when the named one does not exist.
    /// </summary>
    internal (TaskLedger Ledger, string Part)? Assign(string? id, string? title, IReadOnlyList<string> handles, long revision)
    {
        var parts = Parts.ToList();
        var index = id is not null ? parts.FindIndex(part => part.Id == id)
            : title is null ? -1
            : parts.FindIndex(part => part is { State: Open, Agents.Count: 0 }
                && (string.Equals(part.Title, title, StringComparison.OrdinalIgnoreCase) || part.Id == IdFor(title)));
        if (index < 0)
        {
            if (id is null) return null;
            var open = string.Join(", ", parts.Where(part => !part.Closed).Select(part => part.Id));
            throw Refused($"There is no part \"{id}\" in the ledger. Its open parts are {(open.Length == 0 ? "none" : open)}.");
        }
        var part = parts[index];
        parts[index] = part with
        {
            State = Open,
            Agents = [.. part.Agents.Where(agent => !handles.Contains(agent.Handle)), .. handles.Select(handle => new Assignment(handle, revision))]
        };
        return (this with { Parts = parts }, part.Id);
    }

    internal static string IdFor(string title) => Regex.Replace(title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // The team members whose latest part this is.
    private IEnumerable<SubagentStore.RosterMember> Current(Part part, IReadOnlyList<SubagentStore.RosterMember> team) =>
        team.Where(member => part.Agents.Any(agent => agent.Handle == member.Handle && Parts.All(other => other.Id == part.Id
            || other.Agents.All(later => later.Handle != agent.Handle || later.Revision <= agent.Revision))));

    /// <summary>
    /// A part's state now. An open one is, first match first: working (a subagent whose latest part it is), unmerged, ended
    /// (its subagents stopped and the lead has not judged it), waiting (for a part in After) or ready. A subagent the roster
    /// does not list is retired and left nothing to merge.
    /// </summary>
    internal string StateOf(Part part, IReadOnlyList<SubagentStore.RosterMember> team) =>
        part.State != Open ? part.State
        : Current(part, team).Any(member => member.Working) ? Working
        : team.Any(member => member.Unmerged && part.Agents.Any(agent => agent.Handle == member.Handle)) ? Unmerged
        : part.Agents.Count > 0 ? Ended
        : part.After.Any(id => Parts.Any(other => other.Id == id && !other.Closed)) ? Waiting
        : Ready;

    /// <summary>The parts the lead can go on with now, each as "id (what it needs)"; empty when all wait for others or the user.</summary>
    internal IReadOnlyList<string> Actionable(IReadOnlyList<SubagentStore.RosterMember> team) =>
        [.. Parts.Select(part => StateOf(part, team) switch
        {
            Ready => $"{part.Id} (ready to start)",
            Unmerged => $"{part.Id} (ended, not merged)",
            Ended => $"{part.Id} (ended, to check)",
            _ => null
        }).OfType<string>()];

    private string Progress => $"{Parts.Count(part => part.State == Done)} of {Parts.Count(part => part.State != Dropped)} parts done";

    /// <summary>One line, ids only: "Ledger: 3 of 12 parts done. Ready to start: a, b. Working: c. …"</summary>
    internal string Summary(IReadOnlyList<SubagentStore.RosterMember> team)
    {
        (string State, string Label)[] groups =
        [
            (Ready, "Ready to start"), (Unmerged, "Ended, not merged"), (Ended, "Ended, to check"), (Working, "Working"),
            (Waiting, "Waiting for others"), (Blocked, "Blocked")
        ];
        var states = Parts.ToLookup(part => StateOf(part, team), part => part.Id);
        return $"Ledger: {Progress}." + string.Concat(groups.Where(group => states[group.State].Any())
            .Select(group => $" {group.Label}: {string.Join(", ", states[group.State])}."));
    }

    /// <summary>
    /// The whole ledger as the lead reads it: closed parts by id, each other with its state, title, when it is done and note.
    /// Over <paramref name="maximum"/> characters the parts that wait lose those details first, then all do; when lists of
    /// needed parts or subagents are still too long, only the parts' ids are left, by state.
    /// </summary>
    internal string Describe(IReadOnlyList<SubagentStore.RosterMember> team, int maximum = MaximumDescribedCharacters)
    {
        if (Parts.All(part => part.Closed))
            return $"Task ledger: finished, {Progress}. The goal was: " +
                $"{(Goal.Length > FinishedGoalCharacters ? TextBounds.Truncate(Goal, FinishedGoalCharacters) + "…" : Goal)}\nA new goal with new parts starts a new ledger.";
        foreach (var detail in new[] { Detail.All, Detail.NotWaiting, Detail.None })
            if (Text(team, detail) is var text && text.Length <= maximum) return text;
        return $"Task ledger. Goal: {Goal}\n{Summary(team)}{Shortened}";
    }

    // A finished ledger stays in every status, so it takes little.
    private const int FinishedGoalCharacters = 120;

    private const string Shortened = "\n(Shortened: ledger without arguments shows everything.)";

    private enum Detail { All, NotWaiting, None }

    private string Text(IReadOnlyList<SubagentStore.RosterMember> team, Detail detail)
    {
        var text = new StringBuilder($"Task ledger, {Progress}. Goal: {Goal}");
        foreach (var (state, label) in new[] { (Done, "Done"), (Dropped, "Dropped") })
            if (Parts.Where(part => part.State == state).Select(part => part.Id).ToArray() is { Length: > 0 } closed)
                text.Append($"\n{label}: {string.Join(", ", closed)}.");
        foreach (var part in Parts.Where(part => !part.Closed))
        {
            var state = StateOf(part, team);
            // Only those the state is about: not one that failed, beside the subagent that replaced it.
            var shown = state switch
            {
                Working => Current(part, team).Where(member => member.Working),
                Unmerged => team.Where(member => member.Unmerged),
                _ => team
            };
            var agents = string.Join(", ", part.Agents.Select(agent => agent.Handle).Where(handle => shown.Any(member => member.Handle == handle)));
            var waits = part.After.Where(id => Parts.Any(other => other.Id == id && !other.Closed)).ToArray();
            text.Append($"\n- {part.Id} [").Append(state switch
            {
                Working => $"working: {agents}",
                Unmerged => $"ended, not merged: {agents}",
                Ended => agents.Length == 0 ? "ended, to check" : $"ended, to check: {agents}",
                Waiting => $"waits for {string.Join(", ", waits)}",
                _ => state
            }).Append(']');
            if (detail == Detail.None || detail == Detail.NotWaiting && state == Waiting) continue;
            text.Append(' ').Append(part.Title);
            if (part.DoneWhen is not null) text.Append("; done when: ").Append(part.DoneWhen);
            if (part.Note is not null) text.Append("; note: ").Append(part.Note);
        }
        if (detail != Detail.All) text.Append(Shortened);
        return text.ToString();
    }

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    private static InvalidOperationException Refused(string reason) => new(reason + " Nothing was changed.");
}

/// <summary>The lead's tool for its <see cref="TaskLedger"/>: without arguments it reads, else it adds and changes parts.</summary>
internal static partial class TaskLedgerTool
{
    internal const string Name = "ledger";

    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "The list of your task's parts. It stays when history is summarized. goal: the whole task and when it is done. " +
        "parts: those to add or change, by id; the others stay as they are. after: ids it needs first. state: done once you " +
        "checked it, blocked when only the user can help (note says with what), dropped when not wanted any more. Harness adds " +
        "who works on each part and what is not merged. Without arguments: read it.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                goal = new { type = "string", maxLength = TaskLedger.MaximumGoalCharacters },
                parts = new
                {
                    type = "array",
                    maxItems = TaskLedger.MaximumParts,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            id = new { type = "string", maxLength = TaskLedger.MaximumIdCharacters, description = "Short name, e.g. parser." },
                            title = new { type = "string", maxLength = TaskLedger.MaximumTitleCharacters },
                            done_when = new { type = "string", maxLength = TaskLedger.MaximumTextCharacters },
                            after = new { type = "array", items = new { type = "string" } },
                            state = new { type = "string", @enum = new[] { TaskLedger.Open, TaskLedger.Done, TaskLedger.Blocked, TaskLedger.Dropped } },
                            note = new { type = "string", maxLength = TaskLedger.MaximumTextCharacters }
                        },
                        required = new[] { "id" },
                        additionalProperties = false
                    }
                }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    /// <summary>Goal and changes; both absent: read.</summary>
    internal sealed record Arguments(string? Goal, IReadOnlyList<TaskLedger.Change> Parts)
    {
        internal bool Reads => Goal is null && Parts.Count == 0;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex IdPattern();

    internal static bool TryParseArguments(string argumentsJson, out Arguments? arguments, out string? error)
    {
        arguments = null;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new() { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("ledger arguments must be one JSON object with goal and parts.", out error);
            if (Unknown(root, ["goal", "parts"]) is { } unknown)
                return Fail($"ledger has no \"{unknown}\"; use goal and parts.", out error);
            if (!TryText(root, "goal", TaskLedger.MaximumGoalCharacters, "goal", out var goal, out error)) return false;
            var changes = new List<TaskLedger.Change>();
            if (root.TryGetProperty("parts", out var parts) && parts.ValueKind != JsonValueKind.Null)
            {
                if (parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() > TaskLedger.MaximumParts)
                    return Fail($"parts must be an array of at most {TaskLedger.MaximumParts} objects, for example " +
                        "[{\"id\":\"parser\",\"title\":\"Read the config file\"}].", out error);
                foreach (var part in parts.EnumerateArray())
                {
                    if (!TryChange(part, out var change, out error)) return false;
                    if (changes.Any(other => other.Id == change!.Id)) return Fail($"parts has {change!.Id} twice.", out error);
                    changes.Add(change!);
                }
            }
            arguments = new(string.IsNullOrEmpty(goal) ? null : goal, changes);
            error = null;
            return true;
        }
        // An escape that is no valid text (half a surrogate pair) shows only when its string is read.
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return Fail($"ledger arguments are not valid JSON: {TextBounds.BoundDiagnostic(exception.Message, 200)}", out error);
        }
    }

    private static bool TryChange(JsonElement part, out TaskLedger.Change? change, out string? error)
    {
        change = null;
        if (part.ValueKind != JsonValueKind.Object) return Fail("Each of parts must be an object with an id.", out error);
        if (Unknown(part, ["id", "title", "done_when", "after", "state", "note"]) is { } unknown)
            return Fail($"A part has no \"{unknown}\"; use id, title, done_when, after, state and note.", out error);
        if (!TryId(part.TryGetProperty("id", out var value) ? value : default, out var id))
            return Fail($"Each part needs an id: lower-case letters, digits and hyphens, at most {TaskLedger.MaximumIdCharacters}, for example parser.", out error);
        if (!TryText(part, "title", TaskLedger.MaximumTitleCharacters, $"The title of {id}", out var title, out error)
            || !TryText(part, "done_when", TaskLedger.MaximumTextCharacters, $"done_when of {id}", out var doneWhen, out error)
            || !TryText(part, "note", TaskLedger.MaximumTextCharacters, $"The note of {id}", out var note, out error)
            || !TryText(part, "state", 20, $"The state of {id}", out var state, out error))
            return false;
        if (state is not (null or TaskLedger.Open or TaskLedger.Done or TaskLedger.Blocked or TaskLedger.Dropped))
            return Fail($"The state of {id} must be open, done, blocked or dropped; Harness works out the others.", out error);
        List<string>? after = null;
        if (part.TryGetProperty("after", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > TaskLedger.MaximumParts)
                return Fail($"after of {id} must be an array of part ids.", out error);
            after = [];
            foreach (var item in list.EnumerateArray())
            {
                if (!TryId(item, out var needed)) return Fail($"after of {id} must be an array of part ids.", out error);
                if (!after.Contains(needed)) after.Add(needed);
            }
        }
        change = new(id, string.IsNullOrEmpty(title) ? null : title, doneWhen, after, state, note);
        return true;
    }

    // Case and surrounding space do not make another part.
    internal static bool TryId(JsonElement value, out string id)
    {
        id = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim().ToLowerInvariant() : "";
        return id.Length is > 0 and <= TaskLedger.MaximumIdCharacters && IdPattern().IsMatch(id);
    }

    private static string? Unknown(JsonElement value, string[] known) =>
        value.EnumerateObject().Select(property => property.Name).FirstOrDefault(name => !known.Contains(name)) is { } unknown
            ? TextBounds.BoundDiagnostic(unknown, 60) : null;

    // Every text is one line, without control characters: the ledger is shown as lines.
    private static bool TryText(JsonElement value, string property, int maximum, string label, out string? text, out string? error)
    {
        text = error = null;
        if (!value.TryGetProperty(property, out var found) || found.ValueKind == JsonValueKind.Null) return true;
        if (found.ValueKind != JsonValueKind.String) return Fail($"{label} must be text.", out error);
        text = string.Join(' ', string.Concat(found.GetString()!.Select(character => char.IsControl(character) ? ' ' : character))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= maximum || Fail($"{label} must be at most {maximum} characters.", out error);
    }

    private static bool Fail(string reason, out string? error)
    {
        error = reason;
        return false;
    }
}
