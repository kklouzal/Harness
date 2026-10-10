using System.Text;
using System.Text.Json;

internal static class PersistentGoalProjection
{
    internal const int MaximumBytes = HarnessProviderLimits.MaxAggregateContextContentBytes;
    internal const int MaximumGoals = 128;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static GoalLedger Create(Guid scopeId, PersistentGoalState state, int omitted)
    {
        var nodes = state.Goals.ToDictionary(goal => goal.Id);
        var goalRefs = state.Goals.ToDictionary(goal => goal.Id, goal => "g" + goal.Alias.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var details = state.Goals.SelectMany(goal => goal.Details).ToDictionary(detail => detail.Id);
        string GoalRef(Guid id) => goalRefs.TryGetValue(id, out var reference) ? reference
            : throw new GoalLedgerUnavailableException("Required goal relationship is missing from the working view.");
        string? ConstraintRef(Guid id)
        {
            if (!details.TryGetValue(id, out var detail) || detail.Kind != "constraint")
                throw new GoalLedgerUnavailableException("Required constraint is missing from the working view.");
            return detail.Retracted ? null : "d" + detail.Alias.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var goals = state.Goals.OrderBy(goal => goal.Alias).Select(goal => new GoalLedgerGoal(
            goal.Outcome, goal.State, goal.Details.Where(detail => !detail.Retracted)
                .Select(detail => new GoalLedgerDetail(detail.Kind, detail.Text)
                {
                    Id = detail.Id,
                    SupportPending = detail.SupportPending,
                    DetailRef = "d" + detail.Alias.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    RelatedGoalRef = detail.RelatedGoalId is { } related ? GoalRef(related) : null
                }).ToArray())
        {
            Id = goal.Id,
            GoalRef = GoalRef(goal.Id),
            ParentId = goal.ParentId,
            ParentRef = goal.ParentId is { } parent ? GoalRef(parent) : null,
            ConstraintRefs = goal.ConstraintRefs.Select(ConstraintRef).OfType<string>().ToArray(),
            SupportPending = PersistentGoalLedgerContract.HasPendingSupport(goal, nodes, details)
        }).ToArray();
        var projection = Compact(new GoalLedger(state.Focus, goals)
        { Version = 3, ScopeId = scopeId, PrimaryGoalId = state.FocusGoalId, HistoryAvailable = omitted > 0 });
        Validate(projection);
        return projection;
    }

    // Stored projections written before closed-goal compaction are normalized on
    // read, so every guidance, budget, compaction and UI consumer sees one contract.
    internal static GoalLedger Parse(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes * 2)
            throw new ProviderProtocolException("Stored goal projection exceeds its bound.");
        var value = JsonSerializer.Deserialize<GoalLedger>(json, Json)
            ?? throw new ProviderProtocolException("Stored goal projection is empty.");
        Validate(value);
        return Compact(value);
    }

    // A satisfied or cancelled goal is a compact outcome record in the working
    // projection: identity, state, outcome, parent and support flag. Its details
    // remain canonical in goal_nodes/goal_history (UI history, need_context and
    // reopening restore them) but no longer consume the guidance budget. Only a
    // constraint still bound by open work stays, because it restricts that work.
    // A closed ancestor of open work is left intact: its constraints are inherited.
    internal static GoalLedger Compact(GoalLedger ledger)
    {
        if (ledger.Version != 3 || !ledger.Goals.Any(goal => PersistentGoalState.IsClosed(goal.State)))
            return ledger;
        var open = ledger.Goals.Where(goal => !PersistentGoalState.IsClosed(goal.State)).ToArray();
        var live = open.SelectMany(goal => goal.ConstraintRefs ?? []).ToHashSet(StringComparer.Ordinal);
        var governing = GoverningAncestors(open, ledger.Goals, goal => goal.Id, goal => goal.ParentId);
        var changed = false;
        var goals = ledger.Goals.Select(goal =>
        {
            if (!PersistentGoalState.IsClosed(goal.State) || goal.Id is { } id && governing.Contains(id))
                return goal;
            var details = goal.Details.Where(detail => detail.Kind == "constraint"
                && detail.DetailRef is { } reference && live.Contains(reference)).ToArray();
            if (details.Length == goal.Details.Count && goal.ConstraintRefs is not { Count: > 0 }) return goal;
            changed = true;
            return goal with { Details = details, ConstraintRefs = goal.ConstraintRefs is null ? null : [] };
        }).ToArray();
        return changed ? ledger with { Goals = goals } : ledger;
    }

    // Ancestors of open goals within the supplied view, bounded by the view size.
    internal static HashSet<Guid> GoverningAncestors<T>(IEnumerable<T> open, IEnumerable<T> all,
        Func<T, Guid?> id, Func<T, Guid?> parent)
    {
        var byId = new Dictionary<Guid, T>();
        foreach (var item in all)
            if (id(item) is { } key) byId[key] = item;
        var governing = new HashSet<Guid>();
        foreach (var item in open)
            for (var current = parent(item); current is { } ancestor && byId.TryGetValue(ancestor, out var node)
                && governing.Add(ancestor); current = parent(node)) { }
        return governing;
    }

    internal static string Serialize(GoalLedger value)
    {
        Validate(value);
        return JsonSerializer.Serialize(value, Json);
    }

    internal static void Validate(GoalLedger value)
    {
        static bool Ref(string? value, char prefix) => value is null || value.Length is >= 2 and <= 20
            && value[0] == prefix && value[1] != '0'
            && long.TryParse(value.AsSpan(1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var alias) && alias > 0;
        if (value.Version != 3 || value.ScopeId is null || value.ScopeId == Guid.Empty
            || string.IsNullOrWhiteSpace(value.Focus) || value.Focus.Length > 1000
            || value.Goals.Count > MaximumGoals || value.OmittedGoalCount < 0
            || value.Goals.Any(goal => goal.Id is null || goal.Id == Guid.Empty
                || !Ref(goal.GoalRef, 'g') || !Ref(goal.ParentRef, 'g')
                || goal.ConstraintRefs is { } refs && (refs.Count > 1024 || refs.Any(reference => reference is null || !Ref(reference, 'd'))
                    || refs.Distinct().Count() != refs.Count)
                || string.IsNullOrWhiteSpace(goal.Outcome)
                || goal.State is not ("active" or "paused" or "satisfied" or "cancelled")
                || goal.Details.Any(detail => detail.Id is null || !Ref(detail.DetailRef, 'd')
                    || !Ref(detail.RelatedGoalRef, 'g') || string.IsNullOrWhiteSpace(detail.Text)))
            || Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, Json)) > MaximumBytes)
            throw new GoalLedgerUnavailableException("The required goal projection exceeds its capacity or is invalid; canonical goals remain preserved.");
        if (!value.Goals.Any(goal => goal.GoalRef is not null)) return;
        var goals = new Dictionary<string, GoalLedgerGoal>(StringComparer.Ordinal);
        var details = new Dictionary<string, GoalLedgerDetail>(StringComparer.Ordinal);
        foreach (var goal in value.Goals)
        {
            if (goal.GoalRef is null || !goals.TryAdd(goal.GoalRef, goal)) InvalidRelationship();
            foreach (var detail in goal.Details)
                if (detail.DetailRef is null || !details.TryAdd(detail.DetailRef, detail)) InvalidRelationship();
        }
        foreach (var goal in value.Goals)
        {
            if (goal.ParentRef is null ? goal.ParentId is not null
                : !goals.TryGetValue(goal.ParentRef, out var parent) || parent.Id != goal.ParentId)
                InvalidRelationship();
            if (goal.ConstraintRefs?.Any(reference => !details.TryGetValue(reference, out var detail)
                || detail.Kind != "constraint") == true) InvalidRelationship();
            if (goal.Details.Any(detail => detail.RelatedGoalRef is { } related && !goals.ContainsKey(related)))
                InvalidRelationship();
        }
        static void InvalidRelationship() => throw new GoalLedgerUnavailableException(
            "Required goal relationship metadata is incomplete or invalid; canonical goals remain preserved.");
    }
}
