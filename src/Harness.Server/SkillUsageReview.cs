using System.Text.Json;

// One learnable use of a skill (round 14 design, revision 4): a correction, a failed step, a pitfall hit, or a deviation
// that still succeeded, with the handles of the evidence that shows it. Kinds come from the usage triage.
internal sealed record SkillUse(string Kind, string[] EvidenceRefs);

// A batch of one skill revision's learnable uses whose evidence is the job's frozen sources; the job runs it at its
// distill stage (SkillLearningWorker.ReviewUsageAsync). Runs are the runs the uses came from (SkillCurationQueue reads them
// to queue an occurrence once).
internal sealed record SkillUsageBatch(Guid SkillId, int Revision, SkillUse[] Uses, Guid[]? Runs = null);

// The usage review: the only source of refinements. One call reads a batch of a skill's learnable uses and proposes
// typed item operations on its current revision; Harness applies them (SkillLearningWorker.ApplyOperations), discards
// rewording, and sends a real change through the ordinary review and publication.
internal static class SkillUsageReview
{
    internal static readonly string[] UseKinds = ["correction", "failed_step", "pitfall_hit", "deviation"];
    internal static readonly string[] Fields = ["operations", "evidenceRefs", "readRequests"];

    internal static readonly HarnessFunctionDefinition Function = SkillLearningContract.Function("submit_skill_usage_review",
        "Submit the item operations that make the skill prevent what went wrong in these uses, or operations:[] when the skill was not at fault or the evidence shows no better step. Harness applies them to the given revision and reviews the result.", $$"""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "operations": {
              "type": "array",
              "minItems": 0,
              "maxItems": {{SkillLearningWorker.MaxRefinementOperations}},
              "description": "Applied to the skill's items; every index names the given revision's item order (0-based). Rewording, reordering or new examples are not changes and are discarded.",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "op": { "type": "string", "enum": ["add", "replace", "remove"] },
                  "section": { "type": "string", "enum": {{JsonSerializer.Serialize(SkillLearningWorker.RefinementSections)}} },
                  "index": { "type": "integer", "minimum": 0, "description": "add: insert before this item (the item count appends); replace and remove: the item to change. useWhen has the single index 0 and allows replace only." },
                  "text": { "type": "string", "maxLength": {{SkillContract.MaximumItemCharacters}}, "description": "The new item for add and replace; empty for remove." },
                  "reason": { "type": "string", "enum": ["none", "contradicted_by_evidence", "unsafe"], "description": "remove requires contradicted_by_evidence or unsafe; add and replace use none." }
                },
                "required": ["op", "section", "index", "text", "reason"]
              }
            },
            "evidenceRefs": {
              "type": "array",
              "description": "{{SkillLearningContract.EvidenceRefsDescription}} Required with any operation.",
              "maxItems": {{SkillLearningContract.MaxEvidenceRefs}},
              "items": { "type": "string" }
            },
            "readRequests": {{SkillLearningContract.ReadRequestsSchema}}
          },
          "required": ["operations", "evidenceRefs", "readRequests"]
        }
        """);

    internal static string Input(SkillLearningState state, SkillUsageBatch usage, StoredSkill skill, SkillLearningReferences references) =>
        ModelInputJson.Serialize(new
        {
            instruction = "These are uses of one skill where something went wrong or the agent deviated: a user correction, a failed step, a pitfall the skill should have prevented, or a different path that still succeeded. Decide whether the skill was at fault. If it was, change it with item operations so a future agent following it avoids the problem: add the missing step, condition, pitfall (an imperative rule with one clause of why) or verification the evidence shows, replace an item the evidence shows is wrong, remove an item only when the evidence contradicts it or it is unsafe. Cite the evidence. If the skill was not at fault, or the evidence shows no better step, return operations:[]. Never reword, reorder or swap examples; never narrow the skill to this one task.",
            skill = new
            {
                id = skill.Id,
                revision = skill.Revision,
                title = skill.Document.Title,
                summary = skill.Document.Summary,
                sections = SkillLearningWorker.RefinementSections.ToDictionary(name => name, name => Items(skill.Document, name))
            },
            uses = usage.Uses.Select(use => new { kind = use.Kind, evidenceRefs = references.Handles(use.EvidenceRefs) }).ToArray(),
            sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
            evidence = references.Evidence
        });

    private static object[] Items(SkillDocument document, string section) => (section switch
    {
        "useWhen" => [document.UseWhen],
        "requires" => document.Requires,
        "procedure" => document.Procedure,
        "avoid" => document.Avoid,
        "verify" => document.Verify,
        _ => document.CapabilityRequirements
    }).Select((text, index) => (object)new { index, text }).ToArray();

    // The applied revision (null for operations:[]) with its refs, the target and the discarded rewording count.
    internal static DistilledCandidate Parse(string text, SkillLearningReferences references, StoredSkill skill, SkillLearningCorrections? corrections = null)
    {
        var root = SkillLearningContract.Parse(text);
        SkillLearningContract.Shape(root, Fields);
        var operations = root.GetProperty("operations");
        // Only a change rests on evidence: without one nothing reads the citations, so they cost no correction.
        if (operations.ValueKind == JsonValueKind.Array && operations.GetArrayLength() == 0) return new(null, [], skill.Id, skill.Revision);
        var violations = new List<SkillLearningViolation>();
        var refs = SkillLearningContract.Collect(violations, references, () =>
            SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), references, true, "$.evidenceRefs", violations, corrections));
        var (applied, rewording) = SkillLearningWorker.ApplyOperations(operations, "$", skill.Document);
        // Only rewording: nothing changes (33 of 129 production refinements changed no procedural text).
        return new(rewording == operations.GetArrayLength() ? null : applied, refs, skill.Id, skill.Revision, RewordingOps: rewording);
    }
}
