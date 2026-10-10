using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record PersistentGoal(Guid Id, long Alias, Guid? ParentId, string Outcome,
    string State, long Revision, IReadOnlyList<PersistentGoalDetail> Details, IReadOnlyList<Guid> ConstraintRefs)
{
    public string Origin { get; init; } = "user_explicit";
    public IReadOnlyList<string> EvidenceRefs { get; init; } = [];
    public IReadOnlyList<string> IntentEvidenceRefs { get; init; } = [];
    public bool SupportPending { get; init; }
}

internal sealed record PersistentGoalDetail(Guid Id, long Alias, string Kind, string Text,
    Guid? RelatedGoalId, bool Retracted, long Revision)
{
    public IReadOnlyList<string> EvidenceRefs { get; init; } = [];
    public bool SupportPending { get; init; }
}

internal sealed record PersistentGoalState(long Revision, long NextAlias, Guid? FocusGoalId,
    string Focus, IReadOnlyList<PersistentGoal> Goals)
{
    public bool Complete { get; init; } = true;
    // Observation-local visibility of explicitly requested details that the working
    // view otherwise omits (retired progress, closed-goal details). Never part of
    // canonical state or history.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<long> RequestedHistoricalDetailAliases { get; init; } = [];
    // Observation-local: closed goals whose recorded details need_context requested.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<long> RequestedGoalAliases { get; init; } = [];

    internal static bool IsClosed(string state) => state is "satisfied" or "cancelled";

    // Working-view retention. Open (active/paused) goals keep their current details.
    // A satisfied or cancelled goal is an outcome record: its details stay canonical
    // (history, UI, reopening) but leave the observer view and its budget, except a
    // constraint still bound by open work, support awaiting review, or an explicit
    // lookup. A closed ancestor of open work (not reachable through validated deltas)
    // keeps its inherited restrictions rather than silently dropping them.
    internal Func<PersistentGoal, PersistentGoalDetail, bool> DetailVisibility()
    {
        var open = Goals.Where(goal => !IsClosed(goal.State)).ToArray();
        var live = open.SelectMany(goal => goal.ConstraintRefs).ToHashSet();
        var governing = PersistentGoalProjection.GoverningAncestors(open, Goals, goal => goal.Id, goal => goal.ParentId);
        var requestedDetails = RequestedHistoricalDetailAliases.ToHashSet();
        var requestedGoals = RequestedGoalAliases.ToHashSet();
        return (goal, detail) => requestedDetails.Contains(detail.Alias)
            || !(detail.Retracted && detail.Kind == "progress")
                && (!IsClosed(goal.State) || governing.Contains(goal.Id) || detail.SupportPending
                    || requestedGoals.Contains(goal.Alias)
                    || detail.Kind == "constraint" && !detail.Retracted && live.Contains(detail.Id));
    }
}

internal sealed class PersistentGoalContextRequestException(
    IReadOnlyList<string> refs, string? query) : Exception("The goal observer requested more context.")
{
    internal IReadOnlyList<string> Refs { get; } = refs;
    internal string? Query { get; } = query;
    internal bool CoreRequested { get; init; }
}

// Pure validation/application. Persistence owns the evidence frontier, source proof,
// revision CAS and the audit record; a rejected proposal never mutates its input.
internal static class PersistentGoalLedgerContract
{
    // The whole rendered ledger has an exact configured token budget. Keep a
    // generous per-detail safety ceiling so a useful 800–900 character current-state
    // summary does not burn multiple correction generations for no capacity benefit.
    internal const int MaximumDetailTextCharacters = 1_024;
    internal const int MaximumEntities = 1024;
    internal const int MaximumOperations = 64;
    internal const int MaximumDepth = 12;
    private static readonly HashSet<string> States = ["active", "paused", "satisfied", "cancelled"];
    private static readonly HashSet<string> Kinds = ["constraint", "acceptance", "progress", "blocker", "question", "dependency"];
    private static readonly Dictionary<string, string[]> Fields = new(StringComparer.Ordinal)
    {
        ["add_goal"] = ["newRef", "parentRef", "outcome", "state", "origin"],
        ["revise_goal"] = ["goalRef", "outcome"],
        ["set_state"] = ["goalRef", "state"],
        ["move_goal"] = ["goalRef", "parentRef"],
        ["add_detail"] = ["newRef", "goalRef", "kind", "text", "relatedGoalRef?"],
        ["revise_detail"] = ["detailRef", "text", "relatedGoalRef?"],
        ["retract_detail"] = ["detailRef"],
        ["bind_constraint"] = ["goalRef", "detailRef"],
        ["release_constraint"] = ["goalRef", "detailRef"],
        ["set_focus"] = ["goalRef", "explanation"]
    };
    private static readonly HashSet<string> SchemaFields = Fields.Values.SelectMany(fields => fields)
        .Select(field => field.TrimEnd('?'))
        .Concat(["decision", "operations", "requests", "reason", "op", "evidenceRefs", "goalRefs", "detailRefs", "query"])
        .ToHashSet(StringComparer.Ordinal);
    internal static readonly HarnessFunctionDefinition SubmissionFunction = ProviderFunctionSchema.Create(
        "submit_goal_delta",
        "Submit one atomic batch of evidence-backed goal changes, request missing context, or report capacity exceeded. Harness validates the entire decision and assigns durable IDs; this does not execute the user's work.",
        BuildSchema());
    internal static readonly string OperationInstructions =
        "For decision=apply, supply operations (empty only when no justified change). Detail text is limited to 1024 Unicode characters; aim for 400–600 or fewer for progress. Summarize current findings and unresolved checks; replace superseded diagnostic history rather than appending it. Preserve operative constraints and necessary specifics. Other free-text fields are limited to 500 characters. Each operation requires op, reason and evidenceRefs plus these fields (? means optional): "
        + string.Join("; ", Fields.Select(entry => entry.Key + "(" + string.Join(",", entry.Value) + ")"))
        + ". newRef must be unique across all added goals AND details in this batch and match new:[a-z][a-z0-9_-]{0,39}, e.g. new:release and new:check. References can point forward within the same batch. Existing goalRef uses g1, g2, etc.; detailRef uses d1, d2, etc. Never substitute UUIDs for goal/detail aliases. parentRef is null for a root; set_focus.goalRef may be null. Only dependency details may have a nonnull relatedGoalRef; revising a detail preserves its relationship when omitted and clears it with null. New objects must contain their final fields; do not revise them in the same batch or change one field twice. Keep the hierarchy acyclic: active children require active ancestors, and satisfied parents cannot retain unfinished descendants. Dependencies point to prerequisites; completion requires those goals to be supported and satisfied, without cycles. Focus must remain active with supported evidence and resolved prerequisites. Harness automatically clears existing focus when its goal changes to paused, satisfied or cancelled, unless this batch explicitly sets focus. Set focus only to an eligible active goal; clear or reassign it in the same batch when other changes invalidate it. Constraints already apply to their owning goal and descendants; bind_constraint adds an existing constraint to another goal, release_constraint removes that binding, and retract_detail withdraws the constraint itself. Copy evidenceRefs exactly from supplied events/contextEvidence evidenceRef fields; never use gN, dN, new:name, or IDs merely mentioned inside content. Ledger rows are not source events. Before consolidating historical rows, use need_context with requests.detailRefs to retrieve their backing events if those events are not supplied. Use distinct available references. origin is user_explicit or inferred_subgoal; kind is constraint, acceptance, progress, blocker, question or dependency. For decision=need_context, supply requests with existing gN goalRefs, existing dN detailRefs, event UUID evidenceRefs and/or one query; never request new:name references. For decision=capacity_exceeded, supply reason. Example (replace the evidence placeholder with a supplied event reference): {\"decision\":\"apply\",\"operations\":[{\"op\":\"add_goal\",\"newRef\":\"new:release\",\"parentRef\":null,\"outcome\":\"Prepare the requested release checklist\",\"state\":\"active\",\"origin\":\"user_explicit\",\"reason\":\"User explicitly designated this as active; execution is not required now\",\"evidenceRefs\":[\"<supplied evidenceRef>\"]}]}";


    internal static PersistentGoalState Apply(string json, PersistentGoalState state,
        IReadOnlySet<string> suppliedEvidenceRefs)
    {
        var corrections = new List<string>();
        try { return ApplyCore(json, state, suppliedEvidenceRefs, corrections); }
        catch (GoalLedgerUnavailableException rejected) when (corrections.Count > 0 && rejected.ProposalRejected)
        {
            // Applied corrections are reported even when the rest of the batch is
            // rejected for an unrelated reason, so the next submission uses the canonical form.
            throw new GoalLedgerUnavailableException(rejected.Message + " (" + string.Join(" ", corrections) + ")", rejected)
            {
                ProposalRejected = true,
                TextLengthViolation = rejected.TextLengthViolation,
                TextLengthViolations = rejected.TextLengthViolations
            };
        }
    }

    // A missing decision is unambiguous only when exactly one decision payload is
    // present: operations means apply, requests means need_context. A lone reason
    // is never read as a capacity decline, which would hold unchanged evidence.
    private static string Decision(JsonElement root, List<string> corrections)
    {
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("decision", out _))
        {
            var operations = root.TryGetProperty("operations", out _);
            var requests = root.TryGetProperty("requests", out _);
            var reason = root.TryGetProperty("reason", out _);
            if (operations && !requests && !reason)
            {
                corrections.Add("Core read the missing decision as apply because only operations were supplied; include \"decision\":\"apply\".");
                return "apply";
            }
            if (requests && !operations && !reason) return "need_context";
            throw Invalid("Missing required 'decision'. Use \"decision\":\"apply\" with operations, \"need_context\" with requests, or \"capacity_exceeded\" with reason.");
        }
        return Text(root, "decision");
    }

    private static PersistentGoalState ApplyCore(string json, PersistentGoalState state,
        IReadOnlySet<string> suppliedEvidenceRefs, List<string> corrections)
    {
        string? operationPath = null;
        try
        {
            if (Encoding.UTF8.GetByteCount(json) > GoalLedgerSettings.MaxProviderResponseBytes)
                throw Invalid("Goal delta exceeds the response byte bound. Submit a smaller coherent batch of concise operations.");
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            CheckDuplicateKeys(document.RootElement);
            var root = document.RootElement;
            var decision = Decision(root, corrections);
            var explicitDecision = root.TryGetProperty("decision", out _);
            if (decision == "capacity_exceeded")
            {
                // A valid decline is terminal; malformed arguments still deserve correction.
                // Never forward model-authored decline reasons into warnings or logs.
                Shape(root, ["decision", "reason"]);
                _ = Text(root, "reason");
                throw new GoalLedgerUnavailableException("Goal observer could not represent the supplied work within its capacity.");
            }
            if (decision == "need_context")
            {
                // decision is the explicit discriminator: unconstrained XML tool calls can
                // fill every advertised parameter, and other decisions' payloads are inert.
                Shape(root, explicitDecision ? ["decision", "requests"] : ["requests"], explicitDecision ? ["operations", "reason"] : null);
                var requests = root.GetProperty("requests");
                Shape(requests, [], ["goalRefs", "detailRefs", "evidenceRefs", "query"], "$.requests");
                var requestedRefs = new List<string>();
                foreach (var field in new[] { "goalRefs", "detailRefs", "evidenceRefs" })
                    if (requests.TryGetProperty(field, out var values))
                    {
                        var requestedValues = Strings(values, 32, field);
                        if (field != "evidenceRefs" && requestedValues.Any(value =>
                            !Regex.IsMatch(value, field == "goalRefs" ? @"^g[1-9][0-9]*\z" : @"^d[1-9][0-9]*\z", RegexOptions.CultureInvariant)))
                            throw Invalid("Context goalRefs must use existing gN aliases and detailRefs existing dN aliases. Do not use new:name or UUIDs for these fields.");
                        if (field == "evidenceRefs" && requestedValues.Any(value => !Guid.TryParseExact(value, "D", out _)))
                            throw Invalid("Context evidenceRefs must be source-event UUIDs. Put gN aliases in goalRefs and dN aliases in detailRefs.");
                        requestedRefs.AddRange(requestedValues);
                    }
                var query = requests.TryGetProperty("query", out _) ? Text(requests, "query", 1024) : null;
                if (requestedRefs.Count == 0 && query is null) throw Invalid("Empty context request. Supply at least one goalRefs, detailRefs, or evidenceRefs item, or a nonempty query.");
                throw new PersistentGoalContextRequestException(requestedRefs.AsReadOnly(), query);
            }
            if (decision != "apply") throw Invalid("Unknown goal delta decision. Use apply, need_context, or capacity_exceeded.");
            Shape(root, explicitDecision ? ["decision", "operations"] : ["operations"], explicitDecision ? ["requests", "reason"] : null);
            var ignored = new[] { "requests", "reason" }.Where(field => root.TryGetProperty(field, out _)).ToArray();
            if (ignored.Length > 0)
                corrections.Add($"Core ignored {string.Join(" and ", ignored.Select(field => "'" + field + "'"))} because decision=apply uses only operations; omit unused decision payloads.");
            var array = root.GetProperty("operations");
            if (array.ValueKind != JsonValueKind.Array)
                throw Invalid("Goal delta operations must be an array.");
            if (array.GetArrayLength() > MaximumOperations)
                throw Invalid("Too many operations; maximum 64 per atomic batch. Submit a smaller coherent batch.");
            var operations = array.EnumerateArray().ToArray();
            if (operations.Length == 0) return state;
            ValidateBatchEvidence(operations, suppliedEvidenceRefs);
            if (state.Goals.Count + state.Goals.Sum(g => g.Details.Count + g.ConstraintRefs.Count) > MaximumEntities)
                throw Invalid("Goal validation capacity exceeds 1024 entities and constraint bindings. Avoid adding entities; if the work cannot be represented, return decision=capacity_exceeded.");
            if (state.NextAlias < 1) throw Invalid("Invalid stored alias frontier.");
            var goals = state.Goals.ToDictionary(g => g.Id);
            var details = state.Goals.SelectMany(g => g.Details).ToDictionary(d => d.Id);
            var owners = state.Goals.SelectMany(g => g.Details.Select(d => (d.Id, g.Id)))
                .ToDictionary(x => x.Item1, x => x.Item2);
            var refs = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var goal in state.Goals)
            {
                refs.Add("g" + goal.Alias.ToString(CultureInfo.InvariantCulture), goal.Id);
                foreach (var detail in goal.Details)
                    refs.Add("d" + detail.Alias.ToString(CultureInfo.InvariantCulture), detail.Id);
            }
            var newKinds = new Dictionary<Guid, string>();
            var nextAlias = state.NextAlias;
            var newAliases = new Dictionary<Guid, long>();
            var lengthViolations = new List<GoalLedgerTextLengthViolation>();
            // Structural and reference problems are collected across the whole batch so
            // one correction can repair them together; a first-error report spent the
            // bounded corrections one operation at a time.
            var problems = new List<string>();
            var shaped = new List<(int Index, string Name)>();
            // Allocate local aliases before interpreting relationships, permitting forward references.
            for (var operationIndex = 0; operationIndex < operations.Length; operationIndex++)
            {
                var path = $"$.operations[{operationIndex}]";
                var op = operations[operationIndex];
                try
                {
                    var name = Text(op, "op");
                    if (!Fields.TryGetValue(name, out var fields)) throw Invalid("Unknown goal operation. Use an op from the advertised submit_goal_delta schema.");
                    if (name is "add_goal" or "add_detail")
                    {
                        try
                        {
                            var local = Text(op, "newRef", 64);
                            if (!Regex.IsMatch(local, @"^new:[a-z][a-z0-9_-]{0,39}\z", RegexOptions.CultureInvariant)
                                || refs.ContainsKey(local)) throw Invalid("newRef must match new:[a-z][a-z0-9_-]{0,39} and be unique across all new goals and details in this batch.");
                            var id = Guid.NewGuid();
                            refs.Add(local, id);
                            newKinds.Add(id, name == "add_goal" ? "goal" : "detail");
                            newAliases.Add(id, nextAlias);
                            nextAlias = checked(nextAlias + 1);
                        }
                        catch (GoalLedgerUnavailableException problem) when (problem.ProposalRejected)
                        {
                            problems.Add($"{path}.{name}: {problem.Message}");
                            // Shape below still reports this operation's other fields.
                        }
                    }
                    Shape(op, fields.Where(f => !f.EndsWith('?')).Concat(["op", "reason", "evidenceRefs"]).ToArray(),
                        fields.Where(f => f.EndsWith('?')).Select(f => f[..^1]).ToArray(), "$.operations." + name);
                    path += "." + name;
                    foreach (var field in fields.Select(f => f.TrimEnd('?')).Where(f => f is "text" or "outcome" or "explanation"))
                        _ = Text(op, field, field == "text" ? MaximumDetailTextCharacters : 500,
                            lengthViolations, path + "." + field);
                    _ = Text(op, "reason", 500, lengthViolations, path + ".reason");
                    shaped.Add((operationIndex, name));
                }
                catch (GoalLedgerUnavailableException problem) when (problem.ProposalRejected)
                {
                    problems.Add($"{path}: {problem.Message}");
                }
            }
            string? ReferenceKind(string value) => !refs.TryGetValue(value, out var id) ? null
                : goals.ContainsKey(id) || newKinds.GetValueOrDefault(id) == "goal" ? "goal" : "detail";
            foreach (var (index, name) in shaped)
                foreach (var field in Fields[name].Select(f => f.TrimEnd('?')).Where(f => f.EndsWith("Ref", StringComparison.Ordinal) && f != "newRef"))
                {
                    var op = operations[index];
                    if (!op.TryGetProperty(field, out var value)
                        || value.ValueKind == JsonValueKind.Null && (field is "parentRef" or "relatedGoalRef" || name == "set_focus"))
                        continue;
                    var kind = field == "detailRef" ? "detail" : "goal";
                    try
                    {
                        var reference = Text(op, field, 64);
                        if (ReferenceKind(reference) != kind)
                            throw Invalid("Unknown or incorrectly typed " + field + ". " + ReferenceProblem(reference, kind, ReferenceKind(reference)));
                    }
                    catch (GoalLedgerUnavailableException problem) when (problem.ProposalRejected)
                    {
                        problems.Add($"$.operations[{index}]: {problem.Message}");
                    }
                }
            operationPath = null;
            if (problems.Count > 0) throw Problems(problems, lengthViolations);
            if (lengthViolations.Count > 0) throw Lengths(lengthViolations);
            Guid Resolve(JsonElement op, string field, string kind)
            {
                var value = Text(op, field, 64);
                if (!refs.TryGetValue(value, out var id)
                    || (kind == "goal" ? !goals.ContainsKey(id) : !details.ContainsKey(id))
                    && (!newKinds.TryGetValue(id, out var newKind) || newKind != kind))
                    throw Invalid("Unknown or incorrectly typed " + field + ". " + ReferenceProblem(value, kind,
                        refs.TryGetValue(value, out var known) ? goals.ContainsKey(known) || newKinds.GetValueOrDefault(known) == "goal" ? "goal" : "detail" : null));
                return id;
            }
            Guid? NullableRef(JsonElement op, string field, string kind) =>
                op.GetProperty(field).ValueKind == JsonValueKind.Null ? null : Resolve(op, field, kind);
            var placements = new Dictionary<Guid, Guid?>();
            var explicitStates = new HashSet<Guid>();
            var changedFields = new HashSet<(Guid, string)>();
            var released = new HashSet<(Guid, Guid)>();
            var focusId = state.FocusGoalId;
            var focus = state.Focus;
            void Field(Guid id, string field)
            {
                if (!changedFields.Add((id, field))) throw Invalid("Conflicting changes to one goal/detail field. Change each field only once per batch; put final values on newly added objects.");
            }
            for (var index = 0; index < operations.Length; index++)
            {
                var op = operations[index];
                operationPath = $"$.operations[{index}]";
                var name = Text(op, "op");
                var evidence = Strings(op.GetProperty("evidenceRefs"), 32, "evidenceRefs");
                if (name == "add_goal")
                {
                    var id = refs[Text(op, "newRef", 64)];
                    var parent = NullableRef(op, "parentRef", "goal");
                    var origin = Text(op, "origin");
                    if (origin is not ("user_explicit" or "inferred_subgoal")) throw Invalid("origin must be user_explicit or inferred_subgoal.");
                    goals.Add(id, new(id, newAliases[id], parent, Text(op, "outcome"), State(op), 1, [], [])
                    { Origin = origin, EvidenceRefs = evidence, IntentEvidenceRefs = evidence });
                    placements.Add(id, parent);
                    explicitStates.Add(id);
                    foreach (var field in new[] { "outcome", "state", "placement" }) Field(id, field);
                }
            }
            for (var index = 0; index < operations.Length; index++)
            {
                var op = operations[index];
                if (Text(op, "op") != "add_detail") continue;
                operationPath = $"$.operations[{index}].add_detail";
                var id = refs[Text(op, "newRef", 64)];
                var owner = Resolve(op, "goalRef", "goal");
                var kind = Text(op, "kind");
                if (!Kinds.Contains(kind)) throw Invalid("kind must be constraint, acceptance, progress, blocker, question, or dependency.");
                var related = op.TryGetProperty("relatedGoalRef", out _) ? NullableRef(op, "relatedGoalRef", "goal") : null;
                if (kind != "dependency" && related is not null)
                    throw Invalid("Only dependency details accept relatedGoalRef.");
                details.Add(id, new(id, newAliases[id], kind, Text(op, "text", MaximumDetailTextCharacters), related, false, 1)
                { EvidenceRefs = Strings(op.GetProperty("evidenceRefs"), 32, "evidenceRefs") });
                owners.Add(id, owner);
                Field(id, "text"); Field(id, "retracted");
            }
            for (var index = 0; index < operations.Length; index++)
            {
                var op = operations[index];
                operationPath = $"$.operations[{index}]";
                var name = Text(op, "op");
                if (name is "add_goal" or "add_detail") continue;
                var evidence = Strings(op.GetProperty("evidenceRefs"), 32, "evidenceRefs");
                if (name == "set_focus")
                {
                    Field(Guid.Empty, "focus");
                    focusId = NullableRef(op, "goalRef", "goal"); focus = Text(op, "explanation");
                    continue;
                }
                if (name is "revise_detail" or "retract_detail")
                {
                    var id = Resolve(op, "detailRef", "detail");
                    if (newKinds.ContainsKey(id)) throw Invalid("A new detail must contain its final fields. Edit its add_detail operation instead of revising or retracting it in the same batch.");
                    var detail = details[id];
                    if (name == "retract_detail") { Field(id, "retracted"); detail = detail with { Retracted = true }; }
                    else
                    {
                        Field(id, "text");
                        var related = detail.RelatedGoalId;
                        if (op.TryGetProperty("relatedGoalRef", out _))
                        {
                            related = NullableRef(op, "relatedGoalRef", "goal");
                            if (detail.Kind != "dependency" && related is not null)
                                throw Invalid("Only dependencies accept relatedGoalRef.");
                        }
                        detail = detail with { Text = Text(op, "text", MaximumDetailTextCharacters), RelatedGoalId = related };
                    }
                    if (detail != details[id] || detail.SupportPending) detail = detail with { EvidenceRefs = evidence, SupportPending = false };
                    details[id] = detail;
                    continue;
                }
                var goalId = Resolve(op, "goalRef", "goal");
                var goal = goals[goalId];
                switch (name)
                {
                    case "revise_goal":
                        Field(goalId, "outcome");
                        var outcome = Text(op, "outcome");
                        if (outcome != goal.Outcome || goal.SupportPending)
                        {
                            var intent = goal.IntentEvidenceRefs.Concat(evidence).Distinct(StringComparer.Ordinal).ToArray();
                            if (intent.Length > 32) throw Invalid("Goal intent evidence exceeds 32 references; support cannot be silently discarded. Avoid unnecessary outcome revisions; report capacity_exceeded if this revision is essential.");
                            goal = goal with { Outcome = outcome, IntentEvidenceRefs = intent };
                        }
                        break;
                    case "set_state":
                        Field(goalId, "state"); explicitStates.Add(goalId); goal = goal with { State = State(op) }; break;
                    case "move_goal":
                        Field(goalId, "placement");
                        var parent = NullableRef(op, "parentRef", "goal");
                        placements.Add(goalId, parent);
                        goal = goal with { ParentId = parent }; break;
                    case "bind_constraint":
                    case "release_constraint":
                        var detailId = Resolve(op, "detailRef", "detail");
                        var constraint = details[detailId];
                        if (constraint.Kind != "constraint" || name == "bind_constraint" && constraint.Retracted)
                            throw Invalid("Binding requires an active constraint; release requires a constraint.");
                        Field(goalId, "binding:" + detailId);
                        var bindings = goal.ConstraintRefs.ToHashSet();
                        if (name == "bind_constraint") bindings.Add(detailId);
                        else { bindings.Remove(detailId); released.Add((goalId, detailId)); }
                        goal = goal with { ConstraintRefs = bindings.Order().ToArray() }; break;
                }
                var reassertsOutcome = name is "revise_goal" or "set_state";
                if (!SameGoal(goal, goals[goalId]) || goal.SupportPending && reassertsOutcome)
                    goal = goal with
                    {
                        EvidenceRefs = name == "set_state" ? evidence : goal.EvidenceRefs,
                        SupportPending = goal.SupportPending
                    };
                goals[goalId] = goal;
            }
            operationPath = null;
            if (goals.Count + details.Count + goals.Values.Sum(g => g.ConstraintRefs.Count) > MaximumEntities) throw Invalid("Goal validation capacity exceeds 1024 entities and constraint bindings. Avoid adding entities; if the work cannot be represented, return decision=capacity_exceeded.");
            var oldGoals = state.Goals.ToDictionary(g => g.Id);
            List<Guid> Ancestors(Guid id, IReadOnlyDictionary<Guid, PersistentGoal> source)
            {
                var chain = new List<Guid>();
                var seen = new HashSet<Guid> { id };
                var current = source[id].ParentId;
                while (current is Guid parent)
                {
                    if (!source.TryGetValue(parent, out var ancestor) || !seen.Add(parent)) throw Invalid("Invalid or cyclic goal ancestry. Use existing parents and remove self-parent or circular parentRef relationships.");
                    chain.Add(parent);
                    if (chain.Count >= MaximumDepth) throw Invalid("Goal tree depth exceeds the maximum of 12 levels. Flatten parentRef relationships.");
                    current = ancestor.ParentId;
                }
                return chain;
            }
            HashSet<Guid> Constraints(Guid id, IReadOnlyDictionary<Guid, PersistentGoal> source,
                IReadOnlyDictionary<Guid, PersistentGoalDetail> detailSource)
            {
                var set = new HashSet<Guid>();
                foreach (var node in Ancestors(id, source).Prepend(id))
                {
                    foreach (var detail in source[node].Details)
                        if (detail.Kind == "constraint" && !detail.Retracted) set.Add(detail.Id);
                    foreach (var binding in source[node].ConstraintRefs)
                        if (detailSource.TryGetValue(binding, out var detail) && !detail.Retracted) set.Add(binding);
                }
                return set;
            }
            // Attach changed details before graph validation; do not mutate caller arrays.
            foreach (var id in goals.Keys.ToArray())
                goals[id] = goals[id] with { Details = details.Values.Where(d => owners[d.Id] == id).OrderBy(d => d.Alias).ToArray() };
            var ancestorChains = goals.Keys.ToDictionary(id => id, id => Ancestors(id, goals));
            foreach (var id in goals.Keys.OrderBy(id => ancestorChains[id].Count).ToArray())
            {
                var goal = goals[id];
                var ancestors = ancestorChains[id];
                var cancelled = ancestors.Any(a => goals[a].State == "cancelled");
                var paused = ancestors.Any(a => goals[a].State == "paused");
                if ((cancelled || paused) && goal.State == "active" && explicitStates.Contains(id))
                    throw Invalid("An explicitly active goal cannot have a paused or cancelled ancestor.");
                if (cancelled && goal.State is "active" or "paused") goal = goal with { State = "cancelled" };
                else if (paused && goal.State == "active") goal = goal with { State = "paused" };
                goals[id] = goal;
            }
            if (goals.Values.Any(g => g.State is "active" or "paused"
                && ancestorChains[g.Id].Any(a => goals[a].State == "satisfied")))
                throw Invalid("A satisfied parent cannot contain unfinished descendants.");
            var oldDetails = state.Goals.SelectMany(g => g.Details).ToDictionary(d => d.Id);
            foreach (var id in placements.Keys.Where(oldGoals.ContainsKey))
            {
                var lost = Constraints(id, oldGoals, oldDetails);
                lost.ExceptWith(Constraints(id, goals, details));
                lost.RemoveWhere(d => !details.TryGetValue(d, out var detail) || detail.Retracted || released.Contains((id, d)));
                if (lost.Count > 0)
                {
                    var carried = goals[id].ConstraintRefs.Concat(lost).Distinct().Order().ToArray();
                    if (goals.Count + details.Count + goals.Values.Sum(g => g.ConstraintRefs.Count)
                        + carried.Length - goals[id].ConstraintRefs.Count > MaximumEntities)
                        throw Invalid("Moving goals would carry constraints beyond the 1024-entity capacity. Avoid this move or report capacity_exceeded; do not discard required constraints.");
                    goals[id] = goals[id] with { ConstraintRefs = carried };
                }
            }
            foreach (var detail in details.Values.Where(d => !d.Retracted && d.RelatedGoalId is not null))
                if (detail.Kind != "dependency" || detail.RelatedGoalId == owners[detail.Id]
                    || !goals.ContainsKey(detail.RelatedGoalId!.Value))
                    throw Invalid("Invalid dependency target. relatedGoalRef must identify a different existing goal; only dependency details may use it.");
            // Source corrections can invalidate authorization and lifecycle proof independently.
            // Preserve uncertainty until both assertions are explicitly reviewed together.
            foreach (var id in goals.Keys.ToArray())
                if (changedFields.Contains((id, "outcome")) && changedFields.Contains((id, "state")))
                    goals[id] = goals[id] with { SupportPending = false };
            // Reasserting an outcome cannot certify an independently changed detail.
            foreach (var id in goals.Keys.ToArray())
                if (goals[id].Details.Any(detail => !detail.Retracted && detail.SupportPending))
                    goals[id] = goals[id] with { SupportPending = true };
            var pendingSupport = goals.ToDictionary(pair => pair.Key,
                pair => HasPendingSupport(pair.Value, goals, details));
            foreach (var id in explicitStates.Where(id => goals[id].State == "satisfied"))
                if (goals[id].Details.Any(detail => !detail.Retracted && detail.Kind == "dependency"
                    && detail.RelatedGoalId is Guid predecessor
                    && (goals[predecessor].State != "satisfied" || pendingSupport[predecessor])))
                    throw Invalid("A goal cannot be satisfied before its explicit prerequisites are supported and satisfied.");
            var edges = goals.Keys.ToDictionary(id => id, _ => new HashSet<Guid>());
            // Newly asserted completion must not use another assertion in this delta
            // as circular proof. Already supported historical completion remains resolved.
            bool RequiresCompletionCheck(PersistentGoal goal) => goal.State is "active" or "paused"
                || goal.State == "satisfied" && explicitStates.Contains(goal.Id);
            foreach (var goal in goals.Values.Where(RequiresCompletionCheck))
            {
                foreach (var child in goals.Values.Where(g => g.ParentId == goal.Id && RequiresCompletionCheck(g)))
                    edges[goal.Id].Add(child.Id);
                foreach (var dependency in goal.Details.Where(d => !d.Retracted && d.Kind == "dependency" && d.RelatedGoalId is not null))
                {
                    var target = dependency.RelatedGoalId!.Value;
                    if (target == goal.Id || !goals.ContainsKey(target)) throw Invalid("Invalid dependency target. relatedGoalRef must identify a different existing goal; only dependency details may use it.");
                    if (goals[target].State != "satisfied" || pendingSupport[target] || explicitStates.Contains(target))
                        edges[goal.Id].Add(target);
                }
            }
            var visiting = new HashSet<Guid>(); var visited = new HashSet<Guid>();
            void Visit(Guid id)
            {
                if (visited.Contains(id)) return;
                if (!visiting.Add(id)) throw Invalid("Goal completion prerequisites form a cycle. Remove circular dependency/parent relationships; completion cannot justify itself.");
                foreach (var target in edges[id]) Visit(target);
                visiting.Remove(id); visited.Add(id);
            }
            foreach (var id in goals.Keys) Visit(id);
            // Lifecycle changes invalidate the old focus deterministically. An explicit
            // selection is still validated below; never silently repair a requested focus.
            if (focusId is Guid previousFocus
                && !changedFields.Contains((Guid.Empty, "focus")) && goals[previousFocus].State != "active")
            {
                focusId = null;
                focus = "No primary goal selected.";
            }
            if (focusId is Guid selected)
            {
                var selectedGoal = goals[selected];
                // Only bounded, core-assigned aliases and fixed reasons enter diagnostics.
                if (selectedGoal.State != "active")
                    throw Invalid($"Primary focus g{selectedGoal.Alias} is not active. Focus an active goal, or use set_focus with goalRef=null.");
                if (pendingSupport[selected])
                    throw Invalid($"Primary focus g{selectedGoal.Alias} has pending evidence support. In the same batch, review it (revise_goal plus set_state for a pending goal; revise_detail or retract_detail for each pending detail or inherited constraint), or focus another eligible goal or goalRef=null.");
                var unresolved = selectedGoal.Details.FirstOrDefault(d => !d.Retracted && d.Kind == "dependency"
                    && d.RelatedGoalId is Guid predecessor && (goals[predecessor].State != "satisfied" || pendingSupport[predecessor]));
                if (unresolved?.RelatedGoalId is Guid prerequisite)
                {
                    var predecessor = goals[prerequisite];
                    throw Invalid($"Primary focus g{selectedGoal.Alias} has unresolved prerequisite d{unresolved.Alias} " +
                        $"on g{predecessor.Alias} (" +
                        (predecessor.State != "satisfied" ? "not satisfied" : "pending evidence support") + ").");
                }
            }
            // Presentation uses stable creation aliases within each parent. Moving
            // an outcome never renumbers omitted historical siblings.
            var result = goals.Values.OrderBy(g => g.ParentId).ThenBy(g => g.Alias).ToArray();
            for (var i = 0; i < result.Length; i++)
            {
                var goal = result[i];
                var revisedDetails = goal.Details.Select(d => oldDetails.TryGetValue(d.Id, out var old)
                    ? d with { Revision = SameDetail(d, old) ? old.Revision : checked(old.Revision + 1) } : d).ToArray();
                goal = goal with { Details = revisedDetails };
                if (oldGoals.TryGetValue(goal.Id, out var oldGoal))
                    goal = goal with { Revision = SameGoal(goal, oldGoal) ? oldGoal.Revision : checked(oldGoal.Revision + 1) };
                result[i] = goal;
            }
            var changed = focusId != state.FocusGoalId || focus != state.Focus || result.Length != state.Goals.Count
                || result.Where((g, i) => i >= state.Goals.Count || g.Id != state.Goals[i].Id || !SameGoal(g, state.Goals[i])).Any();
            return changed ? new(checked(state.Revision + 1), nextAlias, focusId, focus, result) { Complete = state.Complete } : state;
        }
        catch (GoalLedgerUnavailableException exception) when (exception.ProposalRejected && operationPath is not null)
        {
            var violations = exception.TextLengthViolations.Count > 0
                ? exception.TextLengthViolations.Select(violation => violation with
                { Path = operationPath + "." + violation.Path }).ToArray()
                : exception.TextLengthViolation is { } single
                    ? [single with { Path = operationPath + "." + single.Path }]
                    : [];
            throw new GoalLedgerUnavailableException($"{operationPath}: {exception.Message}", exception)
            {
                ProposalRejected = true,
                TextLengthViolation = violations.Length == 1 ? violations[0] : null,
                TextLengthViolations = violations
            };
        }
        catch (JsonException)
        {
            throw Invalid("Goal-ledger provider returned invalid JSON.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException or OverflowException)
        {
            // Parser/runtime exceptions can include model-controlled keys or text.
            // Explicit schema-owned validation above provides the useful diagnostics.
            throw Invalid("Invalid goal delta syntax or value.");
        }
    }

    // Inherited/bound support is derived, so reviewing an ancestor does not require
    // rewriting every descendant's stored lifecycle or evidence assertions.
    internal static bool HasPendingSupport(PersistentGoal goal,
        IReadOnlyDictionary<Guid, PersistentGoal> goals,
        IReadOnlyDictionary<Guid, PersistentGoalDetail> details)
    {
        if (goal.SupportPending || goal.Details.Any(detail => !detail.Retracted && detail.SupportPending)) return true;
        var seen = new HashSet<Guid>();
        var node = goal;
        while (true)
        {
            if (!seen.Add(node.Id)) throw Invalid("Invalid goal ancestry during support validation.");
            if (node.Details.Any(detail => !detail.Retracted && detail.Kind == "constraint" && detail.SupportPending)) return true;
            foreach (var id in node.ConstraintRefs)
            {
                if (!details.TryGetValue(id, out var detail)) throw Invalid("Required bound constraint is missing.");
                if (!detail.Retracted && detail.SupportPending) return true;
            }
            if (node.ParentId is not Guid parent) return false;
            if (!goals.TryGetValue(parent, out node!)) throw Invalid("Required ancestor is missing.");
        }
    }

    private static bool SameDetail(PersistentGoalDetail a, PersistentGoalDetail b) =>
        a.Id == b.Id && a.Alias == b.Alias && a.Kind == b.Kind && a.Text == b.Text && a.RelatedGoalId == b.RelatedGoalId
        && a.Retracted == b.Retracted && a.SupportPending == b.SupportPending && a.EvidenceRefs.SequenceEqual(b.EvidenceRefs);
    private static bool SameGoal(PersistentGoal a, PersistentGoal b) =>
        a.Id == b.Id && a.Alias == b.Alias && a.ParentId == b.ParentId && a.Outcome == b.Outcome && a.State == b.State
        && a.Origin == b.Origin && a.IntentEvidenceRefs.SequenceEqual(b.IntentEvidenceRefs) && a.SupportPending == b.SupportPending && a.EvidenceRefs.SequenceEqual(b.EvidenceRefs)
        && a.ConstraintRefs.ToHashSet().SetEquals(b.ConstraintRefs) && a.Details.Count == b.Details.Count
        && a.Details.Zip(b.Details).All(pair => SameDetail(pair.First, pair.Second));
    // The operation bound keeps this complete report below the correction prompt's
    // 1000-character diagnostic limit. Never echo model-authored reference values.
    private static void ValidateBatchEvidence(JsonElement[] operations, IReadOnlySet<string> supplied)
    {
        var malformed = new List<int>();
        var misspelled = new List<int>();
        var aliases = new List<int>();
        var unavailable = new List<int>();
        for (var index = 0; index < operations.Length; index++)
        {
            var op = operations[index];
            if (op.ValueKind != JsonValueKind.Object || !op.TryGetProperty("evidenceRefs", out var value))
            {
                (op.ValueKind == JsonValueKind.Object && op.EnumerateObject().Any(property => NearMiss(property.Name, "evidenceRefs"))
                    ? misspelled : malformed).Add(index);
                continue;
            }
            IReadOnlyList<string> evidence;
            try { evidence = Strings(value, 32, "evidenceRefs"); }
            catch (GoalLedgerUnavailableException error) when (error.ProposalRejected)
            {
                malformed.Add(index);
                continue;
            }
            if (evidence.Count == 0) malformed.Add(index);
            else if (evidence.Any(reference => !supplied.Contains(reference)
                && Regex.IsMatch(reference, @"^(?:[gd][1-9][0-9]*|new:[a-z][a-z0-9_-]{0,39})\z", RegexOptions.CultureInvariant)))
                aliases.Add(index);
            else if (evidence.Any(reference => !supplied.Contains(reference))) unavailable.Add(index);
        }
        if (malformed.Count + misspelled.Count + aliases.Count + unavailable.Count == 0) return;
        var issues = new List<string>();
        if (malformed.Count > 0) issues.Add($"missing/empty/malformed list: [{string.Join(",", malformed)}]");
        if (misspelled.Count > 0) issues.Add($"list under a misspelled property name (use exactly 'evidenceRefs'): [{string.Join(",", misspelled)}]");
        if (aliases.Count > 0) issues.Add($"ledger aliases used as evidence: [{string.Join(",", aliases)}]");
        if (unavailable.Count > 0) issues.Add($"unavailable event references: [{string.Join(",", unavailable)}]");
        throw Invalid("Invalid evidenceRefs across operations (zero-based indices): " + string.Join("; ", issues) +
            ". Repair ALL affected operations. Each list needs 1-32 distinct, trimmed, nonempty strings, at most 128 Unicode characters each, without NUL. " +
            "Every reference must exactly match a supplied event evidenceRef. gN/dN/new:name are ledger aliases, not evidence. " +
            "For historical consolidation, submit decision=need_context with requests.detailRefs=[existing dN aliases] or goalRefs=[existing gN aliases] to load backing events; then cite their evidenceRef values. " +
            "Do not invent references or substitute unrelated evidence.");
    }

    private static string State(JsonElement op)
    {
        var state = Text(op, "state");
        return States.Contains(state) ? state : throw Invalid("state must be active, paused, satisfied, or cancelled.");
    }
    private static string Text(JsonElement element, string field, int maximum = 500,
        List<GoalLedgerTextLengthViolation>? lengthViolations = null, string? violationPath = null)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid($"Expected an object containing '{field}'. Supply the documented tool argument object.");
        if (!element.TryGetProperty(field, out var value))
            throw Invalid($"Missing required '{field}'. Add this property using the tool schema.");
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid($"'{field}' must be a JSON string, not {value.ValueKind}.");
        var text = value.GetString()!;
        if (string.IsNullOrWhiteSpace(text))
            throw Invalid($"'{field}' must contain non-whitespace text.");
        if (text.Contains('\0'))
            throw Invalid($"'{field}' contains a NUL character. Remove it.");
        if (!string.Equals(text, text.Trim(), StringComparison.Ordinal))
            throw Invalid($"'{field}' has leading or trailing whitespace. Trim it.");
        var length = text.EnumerateRunes().Count();
        if (length > maximum)
        {
            var violation = new GoalLedgerTextLengthViolation(violationPath ?? field, length, maximum,
                maximum == MaximumDetailTextCharacters ? 600 : maximum * 2 / 3);
            if (lengthViolations is not null)
            {
                lengthViolations.Add(violation);
                return text;
            }
            throw Lengths([violation], field);
        }
        return text;
    }

    // One problem keeps its established path-prefixed message. Several are listed in
    // operation order within the correction prompt's 1,000-character diagnostic bound;
    // every entry is Core-authored and echoes only alias-shaped references.
    private static GoalLedgerUnavailableException Problems(IReadOnlyList<string> problems,
        IReadOnlyList<GoalLedgerTextLengthViolation> lengthViolations)
    {
        var lengths = lengthViolations.Count == 0 ? ""
            : $" Also rewrite {lengthViolations.Count} text field(s) above their Unicode limits listed in the structured feedback.";
        string message;
        if (problems.Count == 1) message = problems[0] + lengths;
        else
        {
            var builder = new StringBuilder($"Goal delta has {problems.Count} invalid operation fields; none was applied. Correct all of them: ");
            var listed = 0;
            foreach (var problem in problems)
            {
                if (builder.Length + problem.Length + lengths.Length > 920) break;
                builder.Append(listed == 0 ? "" : " | ").Append(problem);
                listed++;
            }
            if (listed < problems.Count) builder.Append($" | ...and {problems.Count - listed} more; recheck every operation against the schema.");
            message = builder.Append(lengths).ToString();
        }
        return new GoalLedgerUnavailableException(message)
        {
            ProposalRejected = true,
            TextLengthViolation = lengthViolations.Count == 1 ? lengthViolations[0] : null,
            TextLengthViolations = lengthViolations.ToArray()
        };
    }

    private static GoalLedgerUnavailableException Lengths(
        IReadOnlyList<GoalLedgerTextLengthViolation> violations, string? singleField = null)
    {
        if (violations.Count == 0) throw new ArgumentException("At least one text-length violation is required.", nameof(violations));
        var message = violations.Count == 1
            ? $"'{singleField ?? violations[0].Path}' contains {violations[0].ActualCharacters} Unicode characters; maximum {violations[0].MaximumCharacters}. Shorten this field while preserving the necessary information."
            : $"Goal delta contains {violations.Count} text fields above their Unicode limits. Rewrite every field listed in the structured validation feedback while preserving necessary information.";
        return new GoalLedgerUnavailableException(message)
        {
            ProposalRejected = true,
            TextLengthViolation = violations.Count == 1 ? violations[0] : null,
            TextLengthViolations = violations.ToArray()
        };
    }
    private static IReadOnlyList<string> Strings(JsonElement element, int maximum, string field)
    {
        if (element.ValueKind != JsonValueKind.Array) throw Invalid($"'{field}': Reference list must be a JSON array of strings.");
        if (element.GetArrayLength() > maximum) throw Invalid($"'{field}': Reference list contains {element.GetArrayLength()} items; maximum {maximum}. Keep only necessary references.");
        var values = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateArray())
        {
            var path = $"'{field}[{values.Count}]'";
            if (item.ValueKind != JsonValueKind.String)
                throw Invalid($"{path} must be a JSON string. Copy a supplied reference exactly.");
            var value = item.GetString()!;
            if (string.IsNullOrWhiteSpace(value)) throw Invalid($"{path} is empty. Supply a nonempty reference.");
            if (value.Contains('\0')) throw Invalid($"{path} contains NUL. Copy a supplied reference without control characters.");
            if (value != value.Trim()) throw Invalid($"{path} has surrounding whitespace. Copy the reference without padding.");
            var length = value.EnumerateRunes().Count();
            if (length > 128) throw Invalid($"{path} contains {length} Unicode characters; maximum 128. Use the reference, not evidence content.");
            if (!seen.Add(value)) throw Invalid($"{path} duplicates an earlier reference. Remove the duplicate.");
            values.Add(value);
        }
        return values;
    }
    private static void Shape(JsonElement element, string[] required, string[]? optional = null, string path = "$")
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid($"Goal delta {path}: expected an object.");
        foreach (var field in required)
            if (!element.TryGetProperty(field, out _))
                throw Invalid($"Goal delta {path}: missing required property '{field}'.");
        var allowed = required.Concat(optional ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name))
            {
                // Paths and named properties come only from the core schema. An arbitrary
                // provider key can itself contain sensitive content and must never be echoed;
                // a near-miss is identified only by naming the canonical allowed property.
                var allowedList = string.Join(", ", required.Concat(optional ?? []));
                var nearMiss = allowed.FirstOrDefault(candidate => NearMiss(property.Name, candidate));
                throw Invalid($"Goal delta {path}: " + (SchemaFields.Contains(property.Name)
                    ? $"unexpected schema property '{property.Name}'." : "unknown property.")
                    + (nearMiss is null ? "" : $" A property name differs from '{nearMiss}' only by case, separators or plural; use exactly '{nearMiss}'.")
                    + $" Allowed here: {allowedList}.");
            }
    }

    private static bool NearMiss(string name, string canonical)
    {
        static string Normalize(string value) => new(value.Where(c => c is not ('_' or '-' or ' ')).Select(char.ToLowerInvariant).ToArray());
        var normalized = Normalize(name);
        var expected = Normalize(canonical);
        return normalized == expected || normalized + "s" == expected || normalized == expected + "s";
    }

    // Only Core-recognizable alias shapes are echoed; anything else may be model text.
    private static string ReferenceProblem(string value, string kind, string? actualKind)
    {
        var alias = Regex.IsMatch(value, @"^(?:[gd][1-9][0-9]{0,18}|new:[a-z][a-z0-9_-]{0,39})\z", RegexOptions.CultureInvariant);
        var prefix = kind == "goal" ? "gN" : "dN";
        if (!alias)
            return $"Use a {prefix} alias shown in the supplied ledger view or a newRef defined in this batch; never a UUID, outcome text or other value.";
        if (actualKind is not null && actualKind != kind)
            return $"'{value}' identifies a {actualKind}, but this field needs a {kind} ({prefix} alias or a newRef added by add_{kind}).";
        if (value.StartsWith("new:", StringComparison.Ordinal))
            return $"'{value}' is not defined by an add_{kind} newRef in this batch. Define it with add_{kind} in the same batch or use an existing {prefix} alias.";
        return $"'{value}' is not in the supplied ledger view. Use an alias shown in ledgerView; if it belongs to an omitted goal or detail, submit decision=need_context with requests.{(kind == "goal" ? "goalRefs" : "detailRefs")} first instead of guessing.";
    }
    private static void CheckDuplicateKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw Invalid("Duplicate JSON property. Include each property only once in its object.");
                CheckDuplicateKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) CheckDuplicateKeys(child);
    }
    private static GoalLedgerUnavailableException Invalid(string message, Exception? inner = null) => new(message, inner) { ProposalRejected = true };
    private static JsonElement BuildSchema()
    {
        object TextSchema(int max = 500) => new { type = "string", minLength = 1, maxLength = max };
        object RefSchema(bool nullable = false, string pattern = "^(g[1-9][0-9]*|d[1-9][0-9]*|new:[a-z][a-z0-9_-]{0,39})$") => new
        {
            type = nullable ? new[] { "string", "null" } : new[] { "string" },
            minLength = 1,
            maxLength = 64,
            pattern,
            description = nullable
                ? "Use a supplied typed alias or a new reference in this batch; absent relationship is JSON null, never the string null."
                : "Use a supplied typed alias or a new reference defined in this batch."
        };
        // Generation grammars do not all support uniqueItems; Strings enforces uniqueness on receipt.
        var variants = new List<object>();
        foreach (var (name, fields) in Fields)
        {
            var properties = new Dictionary<string, object>
            {
                ["op"] = new { @const = name },
                ["reason"] = TextSchema(),
                ["evidenceRefs"] = new { type = "array", minItems = 1, maxItems = 32, items = TextSchema(128), description = "Supplied source-event evidenceRef values only, never gN/dN/new:name. Request missing historical evidence with need_context." }
            };
            foreach (var field in fields)
            {
                var key = field.TrimEnd('?');
                properties[key] = key switch
                {
                    "text" => TextSchema(MaximumDetailTextCharacters),
                    "state" => new { type = "string", @enum = States.ToArray(), description = "Honor explicit active intent even when execution is deferred. satisfied needs completion evidence; cancelled needs abandonment." },
                    "kind" => new { type = "string", @enum = Kinds.ToArray() },
                    "origin" => new { type = "string", @enum = new[] { "user_explicit", "inferred_subgoal" } },
                    "newRef" => RefSchema(pattern: "^new:[a-z][a-z0-9_-]{0,39}$"),
                    "parentRef" or "relatedGoalRef" => RefSchema(true, "^(g[1-9][0-9]*|new:[a-z][a-z0-9_-]{0,39})$"),
                    "goalRef" => RefSchema(name == "set_focus", "^(g[1-9][0-9]*|new:[a-z][a-z0-9_-]{0,39})$"),
                    "detailRef" => RefSchema(pattern: "^(d[1-9][0-9]*|new:[a-z][a-z0-9_-]{0,39})$"),
                    _ when key.EndsWith("Ref", StringComparison.Ordinal) => RefSchema(),
                    _ => TextSchema()
                };
            }
            variants.Add(new
            {
                type = "object",
                additionalProperties = false,
                properties,
                required = fields.Where(f => !f.EndsWith('?')).Concat(["op", "reason", "evidenceRefs"]).ToArray()
            });
        }
        object RequestList(string key, int minimum) => new
        {
            type = "array",
            minItems = minimum,
            maxItems = 32,
            items = key switch
            {
                "goalRefs" => RefSchema(pattern: "^g[1-9][0-9]*$"),
                "detailRefs" => RefSchema(pattern: "^d[1-9][0-9]*$"),
                _ => new { type = "string", pattern = "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", description = "Source-event UUID, not a goal/detail alias." }
            }
        };
        var requests = new Dictionary<string, object>();
        foreach (var key in new[] { "goalRefs", "detailRefs", "evidenceRefs" })
            requests[key] = RequestList(key, 0);
        requests["query"] = new { type = "string", minLength = 1, maxLength = 1024, description = "Case-insensitive substring of saved goal outcomes only; not a transcript or tool-output search. Use specific goalRefs/detailRefs to recall backing evidence." };
        // Keep each alternative self-contained: generation backends may not intersect
        // sibling properties with anyOf when compiling the grammar.
        var requestVariants = requests.Keys.Select(key =>
        {
            var properties = new Dictionary<string, object>(requests);
            if (key != "query") properties[key] = RequestList(key, 1);
            return new { type = "object", additionalProperties = false, required = new[] { key }, properties };
        }).ToArray();
        // llama.cpp's grammar compiler does not reliably compose a root object with
        // a discriminated anyOf: it has accepted an empty argument object even though
        // the root requires decision. Keep the provider-facing root shallow and
        // unconditional. Apply remains the authoritative decision-specific validator,
        // including required payloads, shapes, bounds, aliases, and evidence.
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "decision" },
            properties = new
            {
                decision = new { type = "string", @enum = new[] { "apply", "need_context", "capacity_exceeded" } },
                operations = new
                {
                    type = "array",
                    minItems = 0,
                    maxItems = MaximumOperations,
                    items = new { anyOf = variants },
                    description = "Required when decision is apply. An atomic batch of justified changes; empty when no change is justified."
                },
                requests = new
                {
                    type = "object",
                    anyOf = requestVariants,
                    description = "Required when decision is need_context."
                },
                reason = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = 500,
                    description = "Required when decision is capacity_exceeded."
                }
            }
        });
    }
}
