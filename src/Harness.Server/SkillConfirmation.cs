using System.Text.Json;

// A decision the deterministic matcher cannot make alone (round 14 design, sections 3 and 6), made by one bounded model
// call in a skill-learning job behind the background gate:
// - "recurrence": does this independent run carry out the Learning skill's procedure? (SkillOutcomeStore candidates;
//   matcher-only promotion reached 1 of 4 recurring skills on the labelled replay). SkillId is the Learning skill, the
//   window the candidate run (its key, run, conversation and time).
// - "duplicate": does the newer skill (SkillId) describe the same procedure as the older keeper (OtherSkillId)? A
//   confirmed newer one is retired as a duplicate (Restore brings it back) and its words become the keeper's aliases.
internal sealed record SkillConfirmation(string Kind, Guid SkillId, int Revision, string? WindowKey = null, Guid? RunId = null,
    Guid? ConversationId = null, DateTimeOffset? At = null, double Score = 0, Guid? OtherSkillId = null, int? OtherRevision = null)
{
    internal const string Recurrence = "recurrence";
    internal const string Duplicate = "duplicate";
    internal const int MaxReasonCharacters = 500;

    // A key per decision, so the maintenance step never asks the same question twice (also after a failure).
    internal string Key => Kind == Recurrence ? $"recurrence:{SkillId:D}:{WindowKey}" : $"duplicate:{SkillId:D}:{OtherSkillId:D}";

    internal SkillWindow Window => new(WindowKey!, ConversationId!.Value, RunId, At!.Value);

    internal string Verdict => Kind == Recurrence ? "performed" : "duplicate";
    internal string[] Fields => Kind == Recurrence ? ["reason", "sameTask", "performed", "evidenceRefs", "readRequests"] : ["reason", "duplicate", "readRequests"];

    internal static readonly HarnessFunctionDefinition RecurrenceFunction = SkillLearningContract.Function("submit_skill_recurrence",
        "Submit whether this run carried out the skill's procedure, with the reason first.", $$"""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "reason": { "type": "string", "minLength": 1, "maxLength": {{MaxReasonCharacters}}, "description": "What the run was for, and the steps in the evidence that match or miss the skill's characteristic steps." },
            "sameTask": { "type": "boolean", "description": "true only when the run's own goal is the situation the skill's useWhen describes, not merely a related topic or tool." },
            "performed": { "type": "boolean", "description": "true only when the run carried out this method's characteristic steps; sharing tools or a topic is not enough." },
            "evidenceRefs": { "type": "array", "maxItems": {{SkillLearningContract.MaxEvidenceRefs}}, "items": { "type": "string" }, "description": "{{SkillLearningContract.EvidenceRefsDescription}} Required when performed is true." },
            "readRequests": {{SkillLearningContract.ReadRequestsSchema}}
          },
          "required": ["reason", "sameTask", "performed", "evidenceRefs", "readRequests"]
        }
        """);

    internal static readonly HarnessFunctionDefinition DuplicateFunction = SkillLearningContract.Function("submit_skill_duplicate",
        "Submit whether the two skills describe the same procedure, with the reason first.", $$"""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "reason": { "type": "string", "minLength": 1, "maxLength": {{MaxReasonCharacters}}, "description": "The steps that make them the same method, or the step or situation that tells them apart." },
            "duplicate": { "type": "boolean", "description": "true only when an agent following the kept skill would carry out the other one's method; related or overlapping skills are not duplicates." },
            "readRequests": {{SkillLearningContract.ReadRequestsSchema}}
          },
          "required": ["reason", "duplicate", "readRequests"]
        }
        """);

    internal HarnessFunctionDefinition Function => Kind == Recurrence ? RecurrenceFunction : DuplicateFunction;

    private static object Skill(StoredSkill skill) => new
    {
        title = skill.Document.Title,
        summary = skill.Document.Summary,
        useWhen = skill.Document.UseWhen,
        procedure = skill.Document.Procedure,
        avoid = skill.Document.Avoid,
        verify = skill.Document.Verify
    };

    internal static string RecurrenceInput(SkillLearningState state, StoredSkill skill, SkillLearningReferences references) => ModelInputJson.Serialize(new
    {
        instruction = "A run in another conversation looks like it may have carried out this learned skill's procedure again. Decide from the evidence whether it did: the same method for the same class of task, shown by its characteristic steps (the commands, checks or workaround that make this skill non-obvious), whether or not the run knew the skill. Sharing a tool, a file type or a topic is not enough, nor is a different method for a similar goal. Answer two questions: sameTask, whether the run's own goal is the situation the skill's useWhen names (a different goal that happens to use the same tool, such as searching the web or editing a file, is not); and performed, whether it carried out the skill's characteristic steps. Give the reason first; cite the evidence that shows the steps when performed is true.",
        skill = Skill(skill),
        sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
        evidence = references.Evidence
    });

    internal static string DuplicateInput(StoredSkill newer, StoredSkill keeper) => ModelInputJson.Serialize(new
    {
        instruction = "Two learned skills in one library share most of their steps and key words. Decide whether they are duplicates: an agent following the kept skill would carry out the other skill's method for the same class of task, so keeping both adds nothing. Skills that apply to different situations, that differ in a step that matters, or where one is a narrower part of the other, are not duplicates. Give the reason first.",
        kept = Skill(keeper),
        other = Skill(newer)
    });

    // The verdict and, for a performed recurrence, the cited evidence.
    internal (bool Confirmed, string[] Refs) Parse(string text, SkillLearningReferences references, SkillLearningCorrections? corrections = null)
    {
        var root = SkillLearningContract.Parse(text);
        SkillLearningContract.Shape(root, Fields);
        if (root.GetProperty(Verdict).ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, Verdict + " must be true or false.", reason: "expected_boolean") { SchemaPath = "$." + Verdict };
        // A recurrence needs both answers (code decides from the model's two judgements): the same class of task and the method.
        if (Kind == Recurrence && root.GetProperty("sameTask").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "sameTask must be true or false.", reason: "expected_boolean") { SchemaPath = "$.sameTask" };
        var confirmed = root.GetProperty(Verdict).GetBoolean() && (Kind != Recurrence || root.GetProperty("sameTask").GetBoolean());
        var violations = new List<SkillLearningViolation>();
        var refs = SkillLearningContract.Collect(violations, references, () =>
        {
            // The reason only makes the model think before its verdict; nobody reads it, so its length never costs the verdict.
            SkillLearningContract.At("$.reason", () => SkillLearningContract.Text(root.GetProperty("reason"), int.MaxValue, empty: true));
            // Only a confirmed recurrence rests on its evidence: otherwise nothing reads the citations, so they cost no correction.
            return Kind == Recurrence && confirmed
                ? SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), references, true, "$.evidenceRefs", violations, corrections)
                : [];
        });
        return (confirmed, refs);
    }
}
