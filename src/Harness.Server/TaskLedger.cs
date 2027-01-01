using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

/// <summary>
/// The task ledger of a conversation (docs/coding.md#the-task-ledger): what the user asked for and has not got yet, and the
/// rules they set, kept by the agent with the <see cref="TaskLedgerTool"/>. It outlives summarized history: the status of a
/// turn names it, and shows it in full when no copy is near (<see cref="TaskLedgerStatus"/>). In a coding conversation its
/// lead (<see cref="CodingLead"/>) also keeps the parts of the whole task in it. The lead writes what needs judgement (the
/// parts, what they need first, whether one is done); who works on a part and what is not merged is read from the team when
/// the ledger is shown (<see cref="StateOf"/>), so it cannot go stale.
/// <para>What is not closed is never refused or pushed out, however many there are: a request that the user made must not
/// disappear. Of closed parts the newest <see cref="MaximumParts"/> stay in the list; older ones are only counted.</para>
/// </summary>
/// <param name="Goal">The lead's own goal; empty in a chat, and while the user's /goal was the main goal from the start.</param>
internal sealed record TaskLedger(string Goal, IReadOnlyList<TaskLedger.Part> Parts)
{
    /// <summary>Of closed parts in the stored list, and of changes in one call.</summary>
    internal const int MaximumParts = 40;
    internal const int MaximumGoalCharacters = 600;
    internal const int MaximumIdCharacters = 24;
    internal const int MaximumTitleCharacters = 100;
    internal const int MaximumTextCharacters = 200;
    // The schema asks for shorter titles and notes; longer ones are taken, for a refusal did not make them shorter.
    internal const int MaximumAcceptedCharacters = 300;
    internal const int MaximumMessages = 8;

    /// <summary>From here on a change's result asks whether something is already done.</summary>
    internal const int LongList = 15;

    /// <summary>What a status shows at most (<see cref="Describe"/>); it shares the status frame with the team's lines.</summary>
    internal const int MaximumDescribedCharacters = 4_000;

    // The lead sets these.
    internal const string Open = "open";
    internal const string Done = "done";
    internal const string Dropped = "dropped";
    internal const string Blocked = "blocked";
    // A rule, limit or decision of the user: it holds until they change it, is no work and is never done.
    internal const string Rule = "rule";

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

        /// <summary>
        /// The user's messages it comes from, oldest first: the first and the newest seven. Harness writes them, never the model.
        /// The ids are those of the first originals (copied_from_id), so they hold in a branch of a branch.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<Guid>? Messages { get; init; }

        /// <summary>It is or was a rule, so that dropping it is no progress.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool WasRule { get; init; }

        /// <summary>Counts up with each part that is closed; 0: open, or closed before this was recorded.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int ClosedOrder { get; init; }

        // Nothing waits for it any more, and it is nothing to do.
        [JsonIgnore] internal bool Settled => Closed || State == Rule;
    }

    // Closed parts that are no longer in the list: done, dropped, and dropped rules.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int EarlierDone { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int EarlierDropped { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int EarlierRules { get; init; }

    [JsonIgnore] internal int Earlier => EarlierDone + EarlierDropped + EarlierRules;

    /// <summary>The closed parts of the list in the order they were closed.</summary>
    [JsonIgnore] internal IEnumerable<Part> ClosedList => Parts.Where(part => part.Closed).OrderBy(part => part.ClosedOrder);

    [JsonIgnore] internal int NotClosed => Parts.Count(part => !part.Closed);

    /// <param name="Revision">The ledger's revision that gave the subagent the part: its latest one is what it works on.</param>
    internal sealed record Assignment(string Handle, long Revision);

    /// <summary>A change to one part, by id: null leaves a value as it is, an empty text or list clears it.</summary>
    internal sealed record Change(string Id, string? Title, string? DoneWhen, IReadOnlyList<string>? After, string? State, string? Note)
    {
        /// <summary>The number of the user's summarized message that the part comes from, as the model named it; 0: what it gave is no number.</summary>
        internal int? Message { get; init; }
    }

    private static readonly JsonSerializerOptions Json = new(ModelInputJson.Options) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal string Serialize() => JsonSerializer.Serialize(this, Json);

    internal static TaskLedger Parse(string json) => JsonSerializer.Deserialize<TaskLedger>(json, Json)
        ?? throw new InvalidOperationException("A stored task ledger is empty.");

    /// <summary>What progress is measured by (TaskLedgerStore.ContinueAsync). Trimming the list does not lower it.</summary>
    [JsonIgnore]
    internal int ClosedParts => EarlierDone + EarlierDropped
        + Parts.Count(part => part.State is Done or Blocked || part is { State: Dropped, WasRule: false });

    /// <summary>Where changes are made: in an ordinary chat or by a coding lead, and what they come from.</summary>
    /// <param name="Message">The user's message that the turn answers (<see cref="Part.Messages"/>); null in a turn without one.</param>
    /// <param name="Named">The messages that changes name by number, by the changed part's id; null: the number is no message's, so none is linked.</param>
    internal sealed record Origin(bool Chat = false, Guid? Message = null, IReadOnlyDictionary<string, Guid?>? Named = null);

    /// <summary>
    /// The ledger after the agent's changes; unnamed parts stay as they are. A closed part that gets a new title and no state is
    /// open again. A new goal with a new part starts a new ledger when nothing but rules is left of the old one; they go along.
    /// Throws with the reason, and changes nothing, when a change is impossible or not true: a part is not done while its
    /// subagent works on it or its branch is not merged, and a rule never is.
    /// </summary>
    internal static TaskLedger Apply(TaskLedger? current, string? goal, IReadOnlyList<Change> changes,
        IReadOnlyList<SubagentStore.RosterMember> team, Origin? origin = null)
    {
        origin ??= new();
        var fresh = current is null || goal is not null && goal != current.Goal && current.Parts.All(part => part.Settled)
            && changes.Any(change => current.Parts.All(part => part.Id != change.Id));
        var parts = current is null ? [] : fresh ? [.. current.Parts.Where(part => part.State == Rule).Select(part => part with { After = [] })]
            : current.Parts.ToList();
        var closing = parts.Select(part => part.ClosedOrder).DefaultIfEmpty().Max();
        var done = parts.Where(part => part.State == Done).Select(part => part.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            var index = parts.FindIndex(part => part.Id == change.Id);
            var added = index < 0;
            if (added)
            {
                if (change.Title is null)
                    throw Refused($"There is no part \"{change.Id}\"; a new one needs a title." +
                        (parts.Count == 0 ? "" : $" The parts are {Names(parts.Select(part => part.Id))}."));
                if (TaskLedgerTool.IsMessageNumber(change.Id))
                    throw Refused(TaskLedgerTexts.IdIsMessageNumber(change.Id));
                index = parts.Count;
                parts.Add(new(change.Id, change.Title, null, [], Open, null, []));
            }
            var part = parts[index];
            if (part.State == Rule && change.State == Done) throw Refused(TaskLedgerTexts.RuleNotDone(part.Id));
            var renamed = added || change.Title is not null && change.Title != part.Title;
            // A chat's agent that writes a closed item again means that it is wanted again, in the same words too.
            var state = change.State ?? (part.Closed && (renamed || origin.Chat && change.Title is not null) ? part.WasRule ? Rule : Open : part.State);
            var closes = state is Done or Dropped;
            var message = origin.Named is { } numbers && numbers.TryGetValue(change.Id, out var named) ? named
                : renamed || part.Closed && !closes ? origin.Message : null;
            parts[index] = part with
            {
                Title = change.Title ?? part.Title,
                DoneWhen = change.DoneWhen is null ? part.DoneWhen : NullIfEmpty(change.DoneWhen),
                After = change.After ?? part.After,
                State = state,
                Note = change.Note is null ? part.Note : NullIfEmpty(change.Note),
                WasRule = part.WasRule || state == Rule,
                ClosedOrder = !closes ? 0 : state == part.State ? part.ClosedOrder : ++closing,
                Messages = Linked(part.Messages, message)
            };
        }
        if (parts.Count == 0) throw Refused("A ledger needs parts: give at least one, with id and title.");
        var ledger = fresh ? new TaskLedger(goal ?? "", parts) : current! with { Goal = goal ?? current.Goal, Parts = parts };
        foreach (var part in changes.Select(change => change.Id).Distinct().Select(id => parts.Find(part => part.Id == id)!))
            ledger.Check(part, team, done.Contains(part.Id), origin.Chat);
        if (ledger.Cycle() is { } cycle) throw Refused($"These parts wait for each other: {string.Join(" after ", cycle)}.");
        return ledger.Trimmed();
    }

    private static IReadOnlyList<Guid>? Linked(IReadOnlyList<Guid>? messages, Guid? message) =>
        message is not { } id || messages?.Contains(id) == true ? messages
        : messages is not { Count: >= MaximumMessages } ? [.. messages ?? [], id]
        : [messages[0], .. messages.Skip(messages.Count - MaximumMessages + 2), id];

    // The list without the closed parts beyond the newest MaximumParts. They stay counted, and in the older revisions.
    private TaskLedger Trimmed()
    {
        var closed = ClosedList.ToArray();
        if (closed.Length <= MaximumParts) return this;
        var removed = closed[..^MaximumParts];
        var ids = removed.Select(part => part.Id).ToHashSet(StringComparer.Ordinal);
        return this with
        {
            Parts = [.. Parts.Where(part => !ids.Contains(part.Id))
                .Select(part => part.After.Any(ids.Contains) ? part with { After = [.. part.After.Where(id => !ids.Contains(id))] } : part)],
            EarlierDone = EarlierDone + removed.Count(part => part.State == Done),
            EarlierDropped = EarlierDropped + removed.Count(part => part is { State: Dropped, WasRule: false }),
            EarlierRules = EarlierRules + removed.Count(part => part is { State: Dropped, WasRule: true })
        };
    }

    // A part that was done stays so, whatever else its subagent has done since.
    private void Check(Part part, IReadOnlyList<SubagentStore.RosterMember> team, bool wasDone, bool chat)
    {
        if (part.After.FirstOrDefault(id => id == part.Id || Parts.All(other => other.Id != id)) is { } wrong)
            throw Refused(wrong == part.Id ? $"{part.Id} cannot come after itself."
                : $"{part.Id} comes after \"{wrong}\", which is not a part. The parts are {Names(Parts.Select(other => other.Id))}." +
                    (Earlier == 0 ? "" : " Parts closed long ago are no longer listed and need not be named."));
        // A chat's agent is asked for the same, but an item without it is better than none.
        if (!chat && part is { State: Blocked, Note: null })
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
            var open = Names(parts.Where(part => !part.Settled).Select(part => part.Id));
            throw Refused($"There is no part \"{id}\" in the ledger. Its open parts are {(open.Length == 0 ? "none" : open)}.");
        }
        var part = parts[index];
        if (part.State == Rule)
            throw Refused($"{part.Id} is a rule of the user, not work: write it into the subagent's prompt, and name the part it works on.");
        parts[index] = part with
        {
            State = Open,
            ClosedOrder = 0,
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
        : part.After.Any(id => Parts.Any(other => other.Id == id && !other.Settled)) ? Waiting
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

    private string Progress => $"{EarlierDone + Parts.Count(part => part.State == Done)} of " +
        $"{EarlierDone + Parts.Count(part => part.State is not (Dropped or Rule))} parts done";

    /// <summary>Ids in one line, as many as fit; the rest is counted.</summary>
    internal static string Names(IEnumerable<string> ids, int maximum = MaximumNamesCharacters)
    {
        var text = new StringBuilder();
        var all = ids.ToArray();
        for (var index = 0; index < all.Length; index++)
        {
            if (text.Length + all[index].Length > maximum)
                return index == 0 ? $"{all.Length} not named here" : text.Append(" and ").Append(all.Length - index).Append(" more").ToString();
            text.Append(index == 0 ? "" : ", ").Append(all[index]);
        }
        return text.ToString();
    }

    // Forty ids of the longest kind.
    private const int MaximumNamesCharacters = 1_100;

    /// <summary>One line, ids only: "Ledger: 3 of 12 parts done. Ready to start: a, b. Working: c. … Rules: d."</summary>
    /// <param name="maximum">What the ids may take; those without room are counted.</param>
    internal string Summary(IReadOnlyList<SubagentStore.RosterMember> team, int maximum = MaximumNamesCharacters)
    {
        (string State, string Label)[] groups =
        [
            (Ready, "Ready to start"), (Unmerged, "Ended, not merged"), (Ended, "Ended, to check"), (Working, "Working"),
            (Waiting, "Waiting for others"), (Blocked, "Blocked"), (Rule, "Rules")
        ];
        var states = Parts.ToLookup(part => StateOf(part, team), part => part.Id);
        var left = maximum;
        return $"Ledger: {Progress}." + string.Concat(groups.Where(group => states[group.State].Any())
            .Select(group =>
            {
                var names = Names(states[group.State], left);
                left -= names.Length;
                return $" {group.Label}: {names}.";
            }));
    }

    // ---- As an ordinary chat reads it ----

    /// <summary>One line, ids only: "Ledger: open: a, b. Blocked: c. Rules: d."</summary>
    internal string ChatSummary()
    {
        var left = MaximumNamesCharacters;
        string[] groups = [.. ChatSections.OrderBy(section => section.State == Rule).Select(section =>
        {
            if (Parts.All(part => part.State != section.State)) return "";
            var names = Names(Parts.Where(part => part.State == section.State).Select(part => part.Id), left);
            left -= names.Length;
            return section.State switch { Open => "open", Blocked => "Blocked", _ => "Rules" } + $": {names}.";
        }).Where(group => group.Length > 0)];
        return $"Ledger: {(Parts.Any(part => part.State is Open or Blocked) ? "" : "nothing is open. ")}{string.Join(' ', groups)}".TrimEnd();
    }

    private static readonly (string State, string Header)[] ChatSections =
        [(Rule, TaskLedgerTexts.RulesHeader), (Open, TaskLedgerTexts.OpenHeader), (Blocked, TaskLedgerTexts.BlockedHeader)];

    /// <summary>
    /// What is not closed, in words, oldest first: rules, open items, blocked ones. Beyond <paramref name="maximum"/> characters the
    /// rest stands by name, and beyond the room for names the rest is counted. The same ledger gives the same text. Null without any.
    /// </summary>
    internal string? Items(IReadOnlyDictionary<string, string> numbers, int maximum)
    {
        var shown = new Shown(numbers, false);
        string Line(Part part) => $"\n- {Name(part, shown)}: {part.Title}{(part.DoneWhen is null ? "" : $"; done when: {part.DoneWhen}")}{(part.Note is null ? "" : $"; note: {part.Note}")}";
        var sections = ChatSections.Select(section => (section.Header, Parts: Parts.Where(part => part.State == section.State).ToArray()))
            .Where(section => section.Parts.Length > 0).ToArray();
        if (sections.Length == 0) return null;
        long room = (long)maximum - sections.Sum(section => section.Header.Length + 1) - (numbers.Count == 0 ? 0 : TaskLedgerTexts.NumberedItems.Length + 1);
        if (sections.Sum(section => section.Parts.Sum(part => (long)Line(part).Length)) > room)
            room -= MaximumNamesCharacters + 3 * (ByName.Length + 20);
        else room = long.MaxValue;
        var names = MaximumNamesCharacters;
        var text = new StringBuilder();
        foreach (var (header, parts) in sections)
        {
            text.Append(text.Length == 0 ? "" : "\n").Append(header);
            var count = 0;
            for (; count < parts.Length && Line(parts[count]) is var line; count++)
            {
                if (line.Length > room)
                {
                    room = 0;
                    break;
                }
                room -= line.Length;
                text.Append(line);
            }
            if (count == parts.Length) continue;
            var rest = Names(parts[count..].Select(part => part.Id), names);
            names -= rest.Length;
            text.Append(ByName).Append(rest);
        }
        return text.Append(numbers.Count == 0 ? "" : "\n" + TaskLedgerTexts.NumberedItems).ToString();
    }

    private const string ByName = "\n- only by name here: ";

    /// <summary>The whole ledger of a chat, closed items last.</summary>
    internal string DescribeChat(IReadOnlyDictionary<string, string> numbers)
    {
        var text = new StringBuilder(Items(numbers, int.MaxValue) ?? "Nothing is open.");
        foreach (var (state, label) in new[] { (Done, "Done"), (Dropped, "Dropped") })
            if (ClosedList.Where(part => part.State == state).ToArray() is { Length: > 0 } closed)
                text.Append($"\n{label}, newest last:").AppendJoin("", closed.Select(part => $"\n- {part.Id}: {part.Title}"));
        return Earlier == 0 ? text.ToString() : text.Append($"\nClosed before these: {Earlier}.").ToString();
    }

    // ---- As a lead reads it ----

    /// <summary>What the status adds to the parts that the lead reads: the number of the user's message that a part comes from,
    /// when it was summarized, and that the user's /goal stands in place of the ledger's own.</summary>
    internal sealed record Shown(IReadOnlyDictionary<string, string> Numbers, bool MainGoal);

    private static readonly Shown Plain = new(new Dictionary<string, string>(), false);

    /// <summary>
    /// The whole ledger as the lead reads it: closed parts by id, each other with its state, title, when it is done and note.
    /// Over <paramref name="maximum"/> characters the parts that wait lose those details first, then all do; when lists of
    /// needed parts or subagents are still too long, only the parts' ids are left, by state, and those without room are
    /// counted. Rules keep their words as long as they fit in, and so does the goal after that. The shortest form takes at most
    /// <see cref="ShortestDescription"/>.
    /// </summary>
    internal string Describe(IReadOnlyList<SubagentStore.RosterMember> team, int maximum = MaximumDescribedCharacters, Shown? shown = null)
    {
        shown ??= Plain;
        if (Parts.All(part => part.Settled))
        {
            var goal = shown.MainGoal ? "" : Goal;
            var finished = Parts.Any(part => part.Closed) || Earlier > 0 ? $"Task ledger: finished, {Progress}." : "Task ledger: no parts yet.";
            var was = goal.Length == 0 ? "" : " The goal was: " +
                $"{(goal.Length > FinishedGoalCharacters ? TextBounds.Truncate(goal, FinishedGoalCharacters) + "…" : goal)}\nA new goal with new parts starts a new ledger.";
            if (finished.Length + was.Length + Rules(shown).Length is var whole && whole <= maximum) return finished + was + Rules(shown);
            return Parts.All(part => part.State != Rule) ? finished : Named(finished, was, room =>
                $"\nRules of the user: {Names(Parts.Where(part => part.State == Rule).Select(part => part.Id), room)}.{Shortened}");
        }
        foreach (var detail in new[] { Detail.All, Detail.NotWaiting, Detail.None })
            if (Text(team, detail, shown) is var text && text.Length <= maximum) return text;
        var names = $"Task ledger.{OwnGoal(shown)}\n{Summary(team)}";
        return names.Length + Rules(shown).Length + Shortened.Length <= maximum ? names + Rules(shown) + Shortened
            : Named("Task ledger.", OwnGoal(shown), room => $"\n{Summary(team, room)}{Shortened}");

        // The goal when it leaves room to name some parts, and as many ids as the rest allows. An id takes more than it does counted.
        string Named(string start, string ofGoal, Func<int, string> ids)
        {
            var room = maximum - start.Length - ids(0).Length;
            if (room - ofGoal.Length >= LeastNames) (start, room) = (start + ofGoal, room - ofGoal.Length);
            return start + ids(Math.Clamp(room, 0, MaximumNamesCharacters));
        }
    }

    /// <summary>What a ledger takes at most in a status that has no room even for its parts' names, and with room for them.</summary>
    internal const int ShortestDescription = 420, NamedDescription = ShortestDescription + MaximumNamesCharacters;

    // Some ten ids.
    private const int LeastNames = 200;

    private string OwnGoal(Shown shown) => Goal.Length == 0 || shown.MainGoal ? "" : $" Goal: {Goal}";

    private string Rules(Shown shown) => Parts.Any(part => part.State == Rule)
        ? "\nRules of the user, for the whole task:" + string.Concat(Parts.Where(part => part.State == Rule).Select(part =>
            $"\n- {Name(part, shown)}: {part.Title}{(part.Note is null ? "" : $"; note: {part.Note}")}")) : "";

    private static string Name(Part part, Shown shown) => shown.Numbers.TryGetValue(part.Id, out var number) ? $"{part.Id} ({number})" : part.Id;

    // A finished ledger stays in every status, so it takes little.
    private const int FinishedGoalCharacters = 120;

    private const string Shortened = "\n(Shortened: ledger without arguments shows everything.)";

    private enum Detail { All, NotWaiting, None }

    private string Text(IReadOnlyList<SubagentStore.RosterMember> team, Detail detail, Shown shown)
    {
        var text = new StringBuilder($"Task ledger, {Progress}.{OwnGoal(shown)}");
        foreach (var (state, label) in new[] { (Done, "Done"), (Dropped, "Dropped") })
            if (Parts.Where(part => part.State == state).Select(part => part.Id).ToArray() is { Length: > 0 } closed)
                text.Append($"\n{label}: {string.Join(", ", closed)}.");
        text.Append(Rules(shown));
        foreach (var part in Parts.Where(part => !part.Settled))
        {
            var state = StateOf(part, team);
            // Only those the state is about: not one that failed, beside the subagent that replaced it.
            var working = state switch
            {
                Working => Current(part, team).Where(member => member.Working),
                Unmerged => team.Where(member => member.Unmerged),
                _ => team
            };
            var agents = string.Join(", ", part.Agents.Select(agent => agent.Handle).Where(handle => working.Any(member => member.Handle == handle)));
            var waits = part.After.Where(id => Parts.Any(other => other.Id == id && !other.Settled)).ToArray();
            text.Append($"\n- {Name(part, shown)} [").Append(state switch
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

    internal static InvalidOperationException Refused(string reason) => new(reason + " Nothing was changed.");
}

/// <summary>
/// The agent's tool for its <see cref="TaskLedger"/>: without arguments it reads, else it adds and changes parts, or gives the
/// user's exact words. One tool with two forms: what the one for ordinary chats takes is part of what the lead's takes.
/// </summary>
internal static partial class TaskLedgerTool
{
    internal const string Name = "ledger";

    private const int MaximumNumberCharacters = 8;
    private const string MessageDescription = "Only for a message from the numbered list after a summary: its number, e.g. m31.";
    private static readonly string[] States = [TaskLedger.Open, TaskLedger.Done, TaskLedger.Blocked, TaskLedger.Dropped, TaskLedger.Rule];

    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "The list of your task's parts. It stays when history is summarized. goal: the whole task and when it is done; not while " +
        "the user's /goal stands, which is then the main goal. parts: those to add or change, by id; the others stay as they are. " +
        "after: ids it needs first. state: done once you checked it, blocked when only the user can help (note says with what), " +
        "dropped when not wanted any more, rule for a rule, limit or decision of the user that holds from now on, or what they want " +
        "done each time something comes up. Harness adds who works on each part and what is not merged. read: a part's id gives the " +
        "user's exact words for it. Without arguments: read it all.",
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
                            state = new { type = "string", @enum = States },
                            note = new { type = "string", maxLength = TaskLedger.MaximumTextCharacters },
                            message = new { type = "string", maxLength = MaximumNumberCharacters, description = MessageDescription }
                        },
                        required = new[] { "id" },
                        additionalProperties = false
                    }
                },
                read = new { type = "string", maxLength = MaximumReadCharacters, description = "The id of a part, or a number from that list." }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    /// <summary>The form of an ordinary chat (HarnessToolCatalog.All); a project's lead gets the other one (HarnessToolCatalog.CodingRootTools).</summary>
    internal static readonly HarnessToolDefinition ChatToolDefinition = new(Name,
        "Your task ledger: what the user asked for and has not got yet, and the rules they set. parts: the items to add or change, " +
        "by id; the others stay as they are. state: open, blocked (waits for the user or for something to happen or turn up), rule " +
        "(holds until the user changes it, or is to be done each time something comes up), done (the user has all of it) or dropped " +
        "(the user no longer wants it). read: an item's id gives the user's exact words for it. Without arguments: the whole ledger.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                parts = new
                {
                    type = "array",
                    maxItems = TaskLedger.MaximumParts,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            id = new { type = "string", maxLength = TaskLedger.MaximumIdCharacters, description = "Short name, e.g. book-hotel." },
                            title = new { type = "string", maxLength = TaskLedger.MaximumTextCharacters, description = "The request or rule in one short line." },
                            state = new { type = "string", @enum = States },
                            note = new { type = "string", maxLength = TaskLedger.MaximumTextCharacters, description = "What it waits for, or what is left of it." },
                            message = new { type = "string", maxLength = MaximumNumberCharacters, description = MessageDescription }
                        },
                        required = new[] { "id" },
                        additionalProperties = false
                    }
                },
                read = new { type = "string", maxLength = MaximumReadCharacters, description = "The id of an item, or a number from that list." }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    /// <summary>Goal and changes, or what to read; all absent: read the whole ledger.</summary>
    internal sealed record Arguments(string? Goal, IReadOnlyList<TaskLedger.Change> Parts, Reading? Read = null);

    /// <summary>What to read: the id of a part, the number of a message or "goal", and which part of a long text ("m31/2").</summary>
    internal sealed record Reading(string Of, int Part = 1);

    [GeneratedRegex("^(.+)/([1-9][0-9]{0,2})$")]
    private static partial Regex PartPattern();

    private const int MaximumReadCharacters = TaskLedger.MaximumIdCharacters + 4;

    [GeneratedRegex("^m?([0-9]{1,7})$")]
    private static partial Regex NumberPattern();

    /// <summary>The number in "m31" or "31", or null.</summary>
    internal static int? MessageNumber(string? text) =>
        text is not null && NumberPattern().Match(text.Trim().ToLowerInvariant()) is { Success: true } match
            ? int.Parse(match.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture) : null;

    // Of any length: "m123456789" would read as a number too.
    internal static bool IsMessageNumber(string id) => id.Length > 1 && id[0] == 'm' && id.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex IdPattern();

    /// <param name="chat">The call is one of an ordinary chat: a refusal names the fields of its form. The fields of a lead are taken all the same.</param>
    internal static bool TryParseArguments(string argumentsJson, out Arguments? arguments, out string? error, bool chat = false)
    {
        arguments = null;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new() { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("ledger arguments must be one JSON object.", out error);
            if (Unknown(root, ["goal", "parts", "read"]) is { } unknown)
                return Fail($"ledger has no \"{unknown}\"; use {(chat ? "parts" : "goal and parts")}. To read the user's exact words for {(chat ? "an item" : "a part")}, use read.", out error);
            if (!TryText(root, "goal", TaskLedger.MaximumGoalCharacters, "goal", out var goal, out error)
                || !TryText(root, "read", MaximumReadCharacters, "read", out var read, out error)) return false;
            var changes = new List<TaskLedger.Change>();
            if (root.TryGetProperty("parts", out var parts) && parts.ValueKind != JsonValueKind.Null)
            {
                if (parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() > TaskLedger.MaximumParts)
                    return Fail($"parts must be an array of at most {TaskLedger.MaximumParts} objects, for example " +
                        "[{\"id\":\"parser\",\"title\":\"Read the config file\"}].", out error);
                foreach (var part in parts.EnumerateArray())
                {
                    if (!TryChange(part, chat, out var change, out error)) return false;
                    if (changes.Any(other => other.Id == change!.Id)) return Fail($"parts has {change!.Id} twice.", out error);
                    changes.Add(change!);
                }
            }
            arguments = new(string.IsNullOrEmpty(goal) ? null : goal, changes, string.IsNullOrEmpty(read) ? null
                : PartPattern().Match(read = read.ToLowerInvariant()) is { Success: true } match
                    ? new(match.Groups[1].Value, int.Parse(match.Groups[2].ValueSpan, System.Globalization.CultureInfo.InvariantCulture)) : new(read));
            error = null;
            return true;
        }
        // An escape that is no valid text (half a surrogate pair) shows only when its string is read.
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return Fail($"ledger arguments are not valid JSON: {TextBounds.BoundDiagnostic(exception.Message, 200)}", out error);
        }
    }

    private static bool TryChange(JsonElement part, bool chat, out TaskLedger.Change? change, out string? error)
    {
        change = null;
        if (part.ValueKind != JsonValueKind.Object) return Fail("Each of parts must be an object with an id.", out error);
        if (Unknown(part, ["id", "title", "done_when", "after", "state", "note", "message"]) is { } unknown)
            return Fail($"A part has no \"{unknown}\"; use id, title, {(chat ? "state and message" : "done_when, after, state, note and message")}.", out error);
        if (!TryId(part.TryGetProperty("id", out var value) ? value : default, out var id))
            return Fail($"Each part needs an id: lower-case letters, digits and hyphens, at most {TaskLedger.MaximumIdCharacters}, for example parser.", out error);
        if (!TryText(part, "title", TaskLedger.MaximumAcceptedCharacters, $"The title of {id}", out var title, out error)
            || !TryText(part, "done_when", TaskLedger.MaximumAcceptedCharacters, $"done_when of {id}", out var doneWhen, out error)
            || !TryText(part, "note", TaskLedger.MaximumAcceptedCharacters, $"The note of {id}", out var note, out error)
            || !TryText(part, "state", 20, $"The state of {id}", out var state, out error))
            return false;
        if (state is not null && !States.Contains(state))
            return Fail($"The state of {id} must be " + (chat
                ? "open, done, blocked, dropped or rule. What waits for the user, a later time or an event is blocked."
                : "open, done, blocked or dropped; Harness works out the others. A rule of the user has the state rule."), out error);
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
        // Never an error: a wrong number links nothing, and the result says so (TaskLedgerStore.ApplyAsync).
        int? message = !part.TryGetProperty("message", out var number) || number.ValueKind == JsonValueKind.Null
            || number.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(number.GetString()) ? null : MessageNumber(number.ToString()) ?? 0;
        change = new(id, string.IsNullOrEmpty(title) ? null : title, doneWhen, after, state, note) { Message = message };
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
