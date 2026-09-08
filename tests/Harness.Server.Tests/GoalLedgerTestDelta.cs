using System.Text.Json;

namespace Harness.Server.Tests;

// Test providers still express their intended outcomes with the concise legacy
// fixture model; the wire response is always a real, evidence-grounded delta.
internal static class GoalLedgerTestDelta
{
    internal const string Empty = "{\"decision\":\"apply\",\"operations\":[]}";
    internal static string ForLedger(GoalLedgerObservationSource source, GoalLedger ledger)
    {
        var evidence = source.Events.Concat(source.ContextEvidence).Select(e => e.Id.ToString()).FirstOrDefault();
        var refs = source.PersistentState!.Goals.OrderBy(g => g.Alias).Select(g => "g" + g.Alias).ToArray();
        return Build(ledger, refs, evidence);
    }

    internal static string FromPrompt(string prompt, string focus, string outcome)
    {
        using var document = JsonDocument.Parse(prompt);
        var root = document.RootElement;
        var refs = root.GetProperty("ledgerView").GetProperty("goals").EnumerateArray()
            .Select(g => g.GetProperty("goalRef").GetString()!).ToArray();
        var evidence = root.GetProperty("events").EnumerateArray()
            .Select(e => e.GetProperty("evidenceRef").GetString()).FirstOrDefault();
        return Build(new(focus, [new(outcome, "active", [])]), refs, evidence);
    }

    private static string Build(GoalLedger ledger, string[] existing, string? evidence)
    {
        if (evidence is null) return Empty;
        var ops = new List<Dictionary<string, object?>>();
        void Add(string name, params (string Key, object? Value)[] fields)
        {
            var op = new Dictionary<string, object?> { ["op"] = name, ["reason"] = "Fixture evidence supports this update.", ["evidenceRefs"] = new[] { evidence } };
            foreach (var (key, value) in fields) op.Add(key, value);
            ops.Add(op);
        }
        var refs = new List<string>();
        for (var i = 0; i < ledger.Goals.Count; i++)
        {
            var goal = ledger.Goals[i];
            var reference = i < existing.Length ? existing[i] : "new:goal" + i;
            refs.Add(reference);
            if (i < existing.Length)
            {
                Add("revise_goal", ("goalRef", reference), ("outcome", goal.Outcome));
                Add("set_state", ("goalRef", reference), ("state", goal.State));
            }
            else
                Add("add_goal", ("newRef", reference), ("parentRef", null), ("outcome", goal.Outcome),
                    ("state", goal.State), ("origin", "user_explicit"));
            for (var j = 0; j < goal.Details.Count; j++)
                Add("add_detail", ("newRef", $"new:detail{i}_{j}"), ("goalRef", reference),
                    ("kind", goal.Details[j].Kind), ("text", goal.Details[j].Text));
        }
        // Explicit retirement preserves history; omission alone never replaces it.
        foreach (var reference in existing.Skip(ledger.Goals.Count))
            Add("set_state", ("goalRef", reference), ("state", "cancelled"));
        var active = ledger.Goals.Select((goal, index) => (goal, index)).FirstOrDefault(item => item.goal.State == "active");
        Add("set_focus", ("goalRef", active.goal is null ? null : refs[active.index]), ("explanation", ledger.Focus));
        return JsonSerializer.Serialize(new { decision = "apply", operations = ops });
    }
}
