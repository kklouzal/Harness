using System.Text;
using System.Text.Json;
using Npgsql;

internal sealed class SkillLearningWorker(
    SkillLearningStore store,
    SkillStore catalog,
    IProviderRegistryReader providers,
    ProviderAdapterCatalog adapters,
    DatabaseInitializationReadiness databaseReadiness,
    ServerRecoveryReadiness runtimeReadiness,
    SkillProviderActivity activity,
    ILogger<SkillLearningWorker> logger,
    IRuntimeSettingsAccessor? runtimeSettings = null,
    BackgroundProviderLoadGate? loadGate = null,
    OwnerWorkFence? ownerWork = null,
    int auditSampleRate = SkillLearningWorker.AuditSampleRate) : BackgroundService
{
    // Every top-level parameter has one JSON type: XML tool-call providers (TensorFold 0.6.1's Qwen
    // parameter decoder) convert parameter text to JSON only for a single non-string type and pass
    // unions or nullable type lists through as raw strings. Optional values are therefore 0..1 arrays.
    internal const int MaxRefinementOperations = 6;
    internal const int MaxNonObviousItems = 4;
    internal const int MaxAssessmentCharacters = 500;
    internal static readonly string[] RefinementSections = ["useWhen", "requires", "procedure", "avoid", "verify", "capabilityRequirements"];
    internal static readonly string[] RemovalReasons = ["contradicted_by_evidence", "unsafe"];
    internal static readonly HarnessFunctionDefinition DistillationFunction = SkillLearningContract.Function("submit_skill_candidate",
        "Submit one new reusable skill as the only candidates item, or a refinement of one refinable related skill as typed operations in the only refinement item, or candidates:[] and refinement:[] when nothing worth a skill is supported. Harness validates, applies, renders and versions the result before review.", $$"""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "candidates": {
              "type": "array",
              "minItems": 0,
              "maxItems": 1,
              "description": "[] for a refinement, or when unsupported, already covered, not worth a skill, unsafe or dependent on missing evidence; otherwise exactly one complete new document within 8 KiB when rendered. All text must be nonblank, without outer whitespace or NUL characters.",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "kind": {
                    "type": "string",
                    "enum": {{SkillLearningContract.RoutineKindsJson}},
                    "description": "{{SkillLearningContract.RoutineKindDescription}}"
                  },
                  "nonObvious": {
                    "type": "array",
                    "items": { "type": "string", "minLength": 1, "maxLength": {{MaxAssessmentCharacters}} },
                    "minItems": 0,
                    "maxItems": {{MaxNonObviousItems}},
                    "description": "What this teaches that a capable agent reading the tool descriptions would not already do: each a discovered pitfall, correction, workaround or technique shown in the evidence. [] when there is none."
                  },
                  "reusableBeyond": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": {{MaxAssessmentCharacters}},
                    "description": "Another project or situation, unrelated to this conversation, where the same procedure applies unchanged."
                  },
                  "title": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": {{SkillContract.MaximumTitleCharacters}},
                    "description": "Names the class of task, never this instance: no IDs, URLs, dates, ticket numbers, file or element names of this project."
                  },
                  "summary": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": {{SkillContract.MaximumSummaryCharacters}}
                  },
                  "useWhen": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": {{SkillContract.MaximumUseWhenCharacters}}
                  },
                  "requires": {
                    "type": "array",
                    "items": { "type": "string", "minLength": 1, "maxLength": {{SkillContract.MaximumItemCharacters}} },
                    "minItems": 0,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  },
                  "procedure": {
                    "type": "array",
                    "items": { "type": "string", "minLength": 1, "maxLength": {{SkillContract.MaximumItemCharacters}} },
                    "minItems": 2,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  },
                  "avoid": {
                    "type": "array",
                    "items": { "type": "string", "minLength": 1, "maxLength": {{SkillContract.MaximumItemCharacters}} },
                    "minItems": 0,
                    "maxItems": {{SkillContract.MaximumSectionItems}},
                    "description": "Each an imperative rule with one clause of why; never a bare claim that a tool does not work."
                  },
                  "verify": {
                    "type": "array",
                    "items": { "type": "string", "minLength": 1, "maxLength": {{SkillContract.MaximumItemCharacters}} },
                    "minItems": 1,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  },
                  "capabilityRequirements": {
                    "type": "array",
                    "items": { "type": "string", "minLength": 1, "maxLength": {{SkillContract.MaximumItemCharacters}} },
                    "minItems": 0,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  }
                },
                "required": [
                  "kind",
                  "nonObvious",
                  "reusableBeyond",
                  "title",
                  "summary",
                  "useWhen",
                  "requires",
                  "procedure",
                  "avoid",
                  "verify",
                  "capabilityRequirements"
                ]
              }
            },
            "evidenceRefs": {
              "type": "array",
              "description": "{{SkillLearningContract.EvidenceRefsDescription}}",
              "maxItems": {{SkillLearningContract.MaxEvidenceRefs}},
              "items": {
                "type": "string"
              }
            },
            "refinement": {
              "type": "array",
              "minItems": 0,
              "maxItems": 1,
              "description": "[] for a new skill or no result. To refine a related skill marked refinable, one item copying its id and revision, with the operations that add what the evidence shows it lacks or correct what the evidence contradicts.",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "existingSkillId": {
                    "type": "string"
                  },
                  "expectedRevision": {
                    "type": "integer",
                    "minimum": 1
                  },
                  "operations": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": {{MaxRefinementOperations}},
                    "description": "Applied to the expected revision's items; every index names that revision's item order (0-based). Rewording, reordering or new examples are not changes and are discarded.",
                    "items": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "op": { "type": "string", "enum": ["add", "replace", "remove"] },
                        "section": { "type": "string", "enum": {{JsonSerializer.Serialize(RefinementSections)}} },
                        "index": { "type": "integer", "minimum": 0, "description": "add: insert before this item (the item count appends); replace and remove: the item to change. useWhen has the single index 0 and allows replace only." },
                        "text": { "type": "string", "maxLength": {{SkillContract.MaximumItemCharacters}}, "description": "The new item for add and replace; empty for remove." },
                        "reason": { "type": "string", "enum": ["none", "contradicted_by_evidence", "unsafe"], "description": "remove requires contradicted_by_evidence or unsafe; add and replace use none." }
                      },
                      "required": ["op", "section", "index", "text", "reason"]
                    }
                  }
                },
                "required": [
                  "existingSkillId",
                  "expectedRevision",
                  "operations"
                ]
              }
            },
            "recurrenceOf": {
              "type": "array",
              "minItems": 0,
              "maxItems": 1,
              "description": "[] normally. When a related skill marked incubating already describes this same procedure, its id as the only item, with candidates:[] and refinement:[]: this window then shows the procedure again.",
              "items": { "type": "string" }
            },
            "readRequests": {{SkillLearningContract.ReadRequestsSchema}}
          },
          "required": [
            "candidates",
            "evidenceRefs",
            "refinement",
            "recurrenceOf",
            "readRequests"
          ]
        }
        """);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await databaseReadiness.WaitAsync(stoppingToken);
        await runtimeReadiness.WaitAsync(stoppingToken);
        var recovered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!recovered) { await store.RecoverAsync(stoppingToken); recovered = true; }
                if (await ProcessOneAsync(stoppingToken)) { await Task.Yield(); continue; }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Skill learning storage is unavailable; durable work remains pending.");
            }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    internal async Task<bool> ProcessOneAsync(CancellationToken token)
    {
        var selection = await store.SelectAsync(token, CanLearnAsync);
        var job = selection.Job;
        if (job is null) return selection.MadeProgress;
        // Ends with the account's authority as well as its own time (spec 16.3), and starts only while the account has it.
        OwnerWorkFence.Scope? fenced = null;
        ProviderConfig? jobProvider = null;
        try
        {
            if (ownerWork is not null) fenced = await ownerWork.EnterActiveAsync(job.Owner, token);
            var authority = fenced?.Token ?? token;
            if (job.Stage == "publish")
            {
                await store.PublishAsync(job, token);
                return true;
            }
            var provider = await providers.GetDefaultSkillLearningAsync(job.Owner, authority);
            // Selection passes over an owner without a usable provider; one removed or disabled since then makes
            // this job wait like the rest of that owner's work, not fail.
            if (provider is null || !CanLearnWith(provider, adapters))
            {
                await store.DeferAsync(job, token);
                return true;
            }
            jobProvider = provider;
            using var admission = activity.TryBeginLearning(provider);
            if (admission is null) { await store.DeferAsync(job, token); return true; }
            // The in-process gate sees Harness's own foreground runs; the server's
            // reported load also covers other clients and queued work.
            if (loadGate is not null
                && !await loadGate.TryAdmitAsync(provider, BackgroundProviderWorkload.SkillLearning, authority))
            {
                await store.DeferAsync(job, token);
                return true;
            }
            var evidence = await store.LoadEvidenceAsync(job, authority);
            if (evidence is null)
            {
                await store.SaveAsync(job, "stale", job.State with { Candidate = null, Routines = [], Unresolved = [] }, token);
                return true;
            }
            // The model sees and cites only per-job handles; validators map them back to source UUIDs.
            var references = new SkillLearningReferences(evidence);
            switch (job.Stage)
            {
                case "discovery":
                    {
                        // Only a window with an error then a fix, a user's instruction about method, or several successful
                        // tool calls with a check reaches the model (docs/goals-and-skills.md, "Evidence gate").
                        // A flagged window (Dreaming, a user request, the audit sample) is always mined. A skipped window keeps
                        // its reason in its state, so Dreaming can flag it later (SkillLearningStore.FlagWindowsAsync).
                        if (job.State.Flag is null && job.State.Unresolved.Length == 0
                            && EvidenceGate(await store.WindowSignalsAsync(job, authority)) is { } skipped)
                        {
                            if (!AuditSampled(job.Id, auditSampleRate))
                            {
                                if (logger.IsEnabled(LogLevel.Information))
                                    logger.LogInformation("Skill learning job {JobId} skipped discovery: {Reason}.", job.Id, skipped);
                                await store.SaveAsync(job, "done", job.State with { Routines = [], Flag = "gated:" + skipped }, token);
                                break;
                            }
                            job = job with { State = job.State with { Flag = "audit" } };
                        }
                        var submission = await CompleteAsync(job, provider, references, DiscoveryInput(job.State, references), SkillLearningContract.DiscoveryFunction,
                            (output, corrections) => SkillLearningContract.Discovery(output, references, corrections), authority);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        var discovery = submission.Value!;
                        var admitted = AdmitRoutines(discovery.Routines, evidence);
                        foreach (var (_, reason) in admitted.Dropped)
                            if (logger.IsEnabled(LogLevel.Information))
                                logger.LogInformation("Skill learning job {JobId} dropped a discovered routine: {Reason}.", job.Id, reason);
                        var state = job.State with { Routines = admitted.Admitted, Unresolved = discovery.Unresolved };
                        await store.SaveAsync(job, admitted.Admitted.Length == 0 ? "done" : "distill", state, token);
                        break;
                    }
                case "distill":
                    {
                        var routine = job.State.Routines[job.State.RoutineIndex];
                        // Skills used in this window come first: only they can be refined from it (SkillLearningStore.InPlayAsync).
                        var inPlay = await store.InPlayAsync(job, authority);
                        var related = await catalog.SearchForLearningAsync(job.Owner, job.Agent, routine.Operation, authority);
                        var used = new List<StoredSkill>();
                        foreach (var skill in inPlay.Values)
                            if (await catalog.GetRevisionAsync(job.Owner, job.Agent, skill.Id, skill.Revision, authority) is { } stored) used.Add(stored);
                        related = used.Concat(related.Where(item => !inPlay.ContainsKey(item.Id))).ToArray();
                        var refinable = inPlay.Values.Where(item => item.Refinable).Select(item => item.Id).ToHashSet();
                        // In Active mode a shadow learned skill is incubating: its recurrence here can promote it.
                        var incubating = job.Mode == "active" ? related.Where(item => item.Status == "shadow").Select(item => item.Id).ToHashSet() : [];
                        var source = DistillInput(job.State, routine, references, related, inPlay, incubating);
                        var submission = await CompleteAsync(job, provider, references, source, DistillationFunction,
                            (output, corrections) => ParseCandidate(output, references, corrections, related, refinable, incubating), authority);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        var parsed = submission.Value;
                        if (parsed.RecurrenceOf is { } recurring)
                        {
                            var revision = related.First(item => item.Id == recurring).Revision;
                            var promoted = await store.IndependentRecurrenceAsync(job, recurring, revision, authority)
                                && await catalog.ActivateAsync(job.Owner, job.Agent, recurring, revision, token) == SkillActivationOutcome.Activated;
                            if (logger.IsEnabled(LogLevel.Information))
                                logger.LogInformation("Skill learning job {JobId} saw incubating skill {SkillId} revision {Revision} again; {Outcome}.",
                                    job.Id, recurring, revision, promoted ? "activated" : "not an independent recurrence, left incubating");
                            var after = SkillLearningStore.NextRoutine(job.State);
                            await store.SaveAsync(job, after.Stage, after.State, token);
                            break;
                        }
                        if (Admit(parsed, related, evidence) is { } dropped)
                        {
                            if (parsed.Candidate is not null && logger.IsEnabled(LogLevel.Information))
                                logger.LogInformation("Skill learning job {JobId} dropped its candidate ({Reason}); refinement of {SkillId} revision {Revision}; {Rewording} rewording operations discarded.",
                                    job.Id, dropped, parsed.ExistingSkillId, parsed.ExpectedRevision, parsed.RewordingOps);
                            var next = SkillLearningStore.NextRoutine(job.State);
                            await store.SaveAsync(job, next.Stage, next.State, token);
                        }
                        else await store.SaveAsync(job, "review", job.State with
                        { Candidate = parsed.Candidate, CandidateEvidence = parsed.Refs, ExistingSkillId = parsed.ExistingSkillId, ExpectedRevision = parsed.ExpectedRevision }, token);
                        break;
                    }
                case "review":
                    {
                        var related = await catalog.SearchForLearningAsync(job.Owner, job.Agent, job.State.Candidate!.Title, authority);
                        // A refined title can stop matching its predecessor; review still needs the exact comparison revision.
                        if (job.State.ExistingSkillId is { } target && !related.Any(item => item.Id == target && item.Revision == job.State.ExpectedRevision))
                        {
                            var previous = await catalog.GetRevisionAsync(job.Owner, job.Agent, target, job.State.ExpectedRevision!.Value, token)
                                ?? throw new SkillLearningResponseException(SkillLearningFailure.CandidateMismatch, "Skill refinement comparison revision is no longer available.");
                            related = related.Prepend(previous).Take(3).ToArray();
                        }
                        var source = ReviewInput(job.State, references, related);
                        var submission = await CompleteAsync(job, provider, references, source, SkillLearningContract.ReviewFunction,
                            (output, corrections) => SkillLearningContract.Review(output, references, corrections), authority);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        if (submission.Value.Approved)
                        {
                            // The audit sample measures what the evidence gate misses: every approval here is a miss.
                            if (job.State.Flag == "audit" && logger.IsEnabled(LogLevel.Warning))
                                logger.LogWarning("Skill learning job {JobId}: the evidence gate would have skipped a window whose skill was approved (audit sample).", job.Id);
                            var reviewedRefs = submission.Value.Refs;
                            await store.SaveAsync(job, "publish", job.State with
                            { CandidateEvidence = job.State.CandidateEvidence.Concat(reviewedRefs).Distinct().ToArray() }, token);
                        }
                        else
                        {
                            var next = SkillLearningStore.NextRoutine(job.State);
                            await store.SaveAsync(job, next.Stage, next.State, token);
                        }
                        break;
                    }
                default: throw new InvalidOperationException("Unknown skill learning stage.");
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException exception) when (exception is OwnerWorkRefusedException
            || fenced?.Token.IsCancellationRequested == true)
        {
            // The account lost its authority after this job was chosen, before it began or while a call ran: not the job's
            // failure, so it waits, as for a busy provider, and this run is not charged (an interrupted call keeps its receipt).
            await store.DeferAsync(job, token);
            return true;
        }
        catch (SkillLearningStaleException) { return true; }
        catch (SkillLearningDeferredException) { return true; }
        catch (NpgsqlException) { throw; }
        catch (Exception exception) when (exception is ProviderProtocolException or ProviderContextUnavailableException
            or ProviderUnavailableException or OperationCanceledException or HttpRequestException or ArgumentException)
        {
            // The provider is down (shared tracker): waits like a busy provider instead of spending an attempt.
            if (loadGate is not null && await loadGate.DeferForOutageAsync(jobProvider, job.Owner, exception, token))
            {
                await store.DeferAsync(job, token);
                return true;
            }
            var (category, retry) = Classify(exception, job.Stage);
            await store.FailAsync(job, category, retry, token);
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Skill learning job {JobId} at stage {Stage} {Disposition} with category {Category}; exception={ExceptionType}; inner={InnerExceptionType}; diagnostic={Diagnostic}.",
                    job.Id, job.Stage, retry ? "failed (retryable while attempts remain)" : "held", category, exception.GetType().Name,
                    exception.InnerException?.GetType().Name ?? "none", ProjectDiagnostic(exception));
            return true;
        }
        finally
        {
            fenced?.Dispose();
        }
    }

    private async Task<bool> CanLearnAsync(Guid owner, CancellationToken token) =>
        await providers.GetDefaultSkillLearningAsync(owner, token) is { } provider && CanLearnWith(provider, adapters);

    // Not worth a skill (docs/goals-and-skills.md, "What is worth a skill"); shared by discovery and distillation.
    private const string NotSkills = "Not worth a skill: casual conversation, greetings, role-play, persona, tone, format or storytelling; opinions, analysis, summaries and answers from general knowledge or one web search; a single tool request that worked as asked (playing a song, one search, one screenshot, one page inspection); edits, inspections or measurements that only fit this project's code, files, element IDs or values; the agent's own context, memory or reply habits; failures caused only by a missing binary, credential or setup; transient errors that a plain retry resolved; dead ends that never worked; claims that a tool does not work.";

    internal static string DiscoveryInput(SkillLearningState state, SkillLearningReferences references) => ModelInputJson.Serialize(new
    {
        // Measured on gemma4-26b-a4b with production windows (review/feature-audit-20261111/skills-quality-r14.md).
        instruction = "Discover up to four routines worth a skill: a reusable method of at least two concrete actions, shown by tool or job results in the evidence together with its outcome, that a capable agent reading the tool descriptions would not already follow: a failure diagnosed and fixed, a tool limit or constraint worked around, or a non-obvious technique. A method that failed and was then corrected, or that the user corrected, is the strongest signal. Name each routine as a class of task that applies on other projects and classify it with kind honestly. " + NotSkills + " When the evidence holds none, return routines:[] and unresolved:[]. Carry up to four concise unresolved needs only for a promising procedure whose essential steps or outcome evidence are still missing, never for the meaning or intent of a chat message; do not manufacture closure. If more independent routines exist than fit, set capacityExceeded instead of silently omitting them." + FlagNote(state.Flag),
        sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
        unresolved = state.Unresolved.Select(references.Project).ToArray(),
        evidence = references.Evidence
    });

    private static string FlagNote(string? flag) => flag switch
    {
        "requested" => " The user asked for a skill from this conversation: find the procedure they asked for; when they described it themselves, that description is the procedure.",
        { } flagged when flagged.StartsWith("dreaming:", StringComparison.Ordinal) => " A review of this conversation flagged it as likely holding a procedure worth a skill (" + flagged["dreaming:".Length..] + ").",
        _ => ""
    };

    internal static string DistillInput(SkillLearningState state, SkillRoutine routine, SkillLearningReferences references,
        IReadOnlyList<StoredSkill> related, IReadOnlyDictionary<Guid, SkillInPlay>? inPlay = null, IReadOnlySet<Guid>? incubating = null) => ModelInputJson.Serialize(new
        {
            instruction = "Distill exactly this one routine into a skill only if it is worth one; otherwise return candidates:[] and refinement:[]. Worth a skill: at least two concrete steps, grounded in tool or job evidence that shows the outcome, reusable on other projects, and teaching something non-obvious, which you state in nonObvious ([] means it is not worth a skill). Classify kind honestly; only troubleshooting_fix, workaround, technique and multi_step_workflow are published. The title names the class of task, never this instance. " + NotSkills + " Related skills come from the shared library across agents; they are comparison only, never evidence, and if one already covers this method return candidates:[]. Only a related skill marked refinable (it was used in this window) may be refined, and only with operations that add a step, condition, pitfall or verification the evidence shows it lacked, or replace or remove what the evidence contradicts; rewording, reordering, swapped examples and narrowing are discarded. A related skill marked incubating was learned once and is not yet delivered: if it describes this same procedure, put its id in recurrenceOf and submit no candidate. Do not reintroduce a retired method. Write each avoid item as an imperative rule with one clause of why. Include all essential operations and verification within an 8 KiB rendered body.",
            routine = references.Project(routine),
            sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
            evidence = references.Evidence,
            related = Related(related, inPlay, incubating)
        });

    // Fresh messages contain only the immutable candidate and original sources, not author reasoning or previous review text.
    // A refinement's review also gets the item changes Harness applied, so it judges what changed rather than the whole body.
    internal static string ReviewInput(SkillLearningState state, SkillLearningReferences references, IReadOnlyList<StoredSkill> related) =>
        ModelInputJson.Serialize(new
        {
            instruction = "Independently review this exact candidate against original evidence. Give every check a specific reason before its verdict. Fail unsupported steps, overbroad claims, missing prerequisites, leaked secrets/private values, unverified outcomes, a redundant/retired method, and anything not worth a skill. " + NotSkills + " When existingSkillId and expectedRevision identify a refinement, judge its changes: each added or replaced item must be shown by this evidence, each removed item contradicted by it; shared steps alone do not make a refinement redundant. The author is not trusted. Evidence refs must specifically support the procedure; review approval does not establish execution or transfer testing.",
            candidate = state.Candidate,
            existingSkillId = state.ExistingSkillId,
            expectedRevision = state.ExpectedRevision,
            changes = Changes(state, related),
            sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
            evidence = references.Evidence,
            related = Related(related)
        });

    private static object[]? Changes(SkillLearningState state, IReadOnlyList<StoredSkill> related)
    {
        if (state.Candidate is not { } candidate || related.FirstOrDefault(item => item.Id == state.ExistingSkillId && item.Revision == state.ExpectedRevision) is not { } current)
            return null;
        return RefinementSections.Select(name => (name, before: Section(current.Document, name), after: Section(candidate, name)))
            .Where(section => !section.before.SequenceEqual(section.after))
            .Select(section => (object)new
            {
                section = section.name,
                removed = section.before.Except(section.after).ToArray(),
                added = section.after.Except(section.before).ToArray()
            }).ToArray();
    }

    private static object[] Related(IReadOnlyList<StoredSkill> related, IReadOnlyDictionary<Guid, SkillInPlay>? inPlay = null,
        IReadOnlySet<Guid>? incubating = null) => related.Select(item => (object)new
    {
        id = item.Id,
        revision = item.Revision,
        body = item.Body,
        validation = item.Validation,
        status = item.Status,
        retirementReason = item.RetirementReason,
        usedInThisWindow = inPlay?.ContainsKey(item.Id) == true,
        refinable = inPlay?.TryGetValue(item.Id, out var used) == true && used.Refinable,
        failedAfterUse = inPlay?.TryGetValue(item.Id, out var failed) == true && failed.FailedAfterUse,
        incubating = incubating?.Contains(item.Id) == true
    }).ToArray();

    // Durable categories carry fixed codes only. Adapter metadata/count failures occur before
    // generation and are environmental: they use the bounded attempt retry instead of the
    // permanent hold reserved for worker-owned capacity bounds and semantic rejections.
    /// <summary>The provider is enabled and offers exact prompt metrics, text completion and private function submission.</summary>
    internal static bool CanLearnWith(ProviderConfig provider, ProviderAdapterCatalog adapters) => provider.Enabled
        && adapters.TryResolveCapability<IProviderPromptMetricsCapability>(provider.Type, out _)
        && adapters.TryResolveCapability<IProviderTextCompletionCapability>(provider.Type, out _)
        && adapters.TryResolveCapability<IProviderFunctionSubmissionCapability>(provider.Type, out _);

    internal static (string Category, bool Retry) Classify(Exception exception, string stage) => exception switch
    {
        SkillLearningResponseException response => (response.Diagnostic(stage), false),
        ProviderFunctionSubmissionException submission => ("invalid_response:" + submission.FailureCategory, false),
        SkillLearningCapacityException capacity => ($"capacity_unavailable; stage={stage}; reason={capacity.Reason}", false),
        ProviderPromptMeasurementTooLargeException => ($"capacity_unavailable; stage={stage}; reason=prompt_measurement_limit", false),
        ProviderContextDiagnosticException diagnostic => ($"provider_context_unavailable; stage={stage}; reason="
            + (IsTransport(diagnostic.InnerException) ? "transport" : "provider_response"), true),
        ProviderContextUnavailableException => ($"capacity_unavailable; stage={stage}; reason=context_unavailable", false),
        ArgumentException => ("invalid_response:invalid_procedure", false),
        ProviderProtocolException => ("invalid_response:provider_protocol", false),
        OperationCanceledException => ("provider_timeout", true),
        HttpRequestException => ("provider_transport", true),
        ProviderTransientCompletionException => ($"provider_unavailable; stage={stage}; reason=transient_status", true),
        ProviderUnavailableException unavailable when IsTransport(unavailable.InnerException) =>
            ($"provider_unavailable; stage={stage}; reason=transport", true),
        _ => ("provider_unavailable", false)
    };

    private static bool IsTransport(Exception? exception) =>
        exception is HttpRequestException or IOException or TimeoutException or OperationCanceledException;

    // Only diagnostics whose text is project-owned by contract; never model output or HTTP bodies.
    private static string ProjectDiagnostic(Exception exception) => exception switch
    {
        SkillLearningResponseException response => response.Reason,
        SkillLearningCapacityException or ProviderContextDiagnosticException or ProviderPromptMeasurementTooLargeException => exception.Message,
        _ => "none"
    };

    internal static SkillLearningState? ReadExpansion(string stage, SkillLearningState state, string output, SkillLearningReferences references,
        SkillLearningCorrections corrections)
    {
        var root = SkillLearningContract.Parse(output);
        string[] fields = stage switch
        {
            "discovery" => ["routines", "unresolved", "capacityExceeded", "readRequests"],
            "distill" => root.TryGetProperty("recurrenceOf", out _) ? ["candidates", "evidenceRefs", "refinement", "recurrenceOf", "readRequests"] : ["candidates", "evidenceRefs", "refinement", "readRequests"],
            "review" => ["checks", "evidenceRefs", "issues", "readRequests"],
            _ => throw new InvalidOperationException("This stage cannot expand source evidence.")
        };
        SkillLearningContract.Shape(root, fields);
        return SkillLearningContract.Expand(output, state, references, corrections);
    }

    private async Task<bool> SaveExpansionAsync(SkillLearningJob job, SkillLearningState? expanded, CancellationToken token)
    {
        if (expanded is null) return false;
        await store.SaveAsync(job, job.Stage, expanded, token);
        return true;
    }

    private async Task<(T Value, SkillLearningState? Expansion)> CompleteAsync<T>(SkillLearningJob job, ProviderConfig provider,
        SkillLearningReferences references, string source, HarnessFunctionDefinition function,
        Func<string, SkillLearningCorrections, T> validate, CancellationToken token)
    {
        if (Encoding.UTF8.GetByteCount(source) > SkillLearningContract.MaxInputBytes + SkillLearningContract.MaxStageOverheadBytes)
            throw new SkillLearningCapacityException("prompt_bytes", "Skill learning prompt exceeded its byte limit.");
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.Instruction(SkillLearningContract.SystemPrompt), HarnessMessage.User(source)];
        // Each correction appends one rejected call (bounded by the response limit) and one bounded
        // feedback result. Exact token admission still gates every call against the context window.
        var correctionLimit = HarnessTranscript.MeasureUtf8(messages) + (SkillLearningContract.MaxAttempts - 1L)
            * (SkillLearningContract.MaxResponseBytes + SkillLearningContract.MaxCorrectionFeedbackBytes);
        // The caller's token already ends with the account's authority (ProcessOneAsync).
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(provider.RequestTimeout);
        for (var attempt = job.Attempts; ; attempt++)
        {
            timeout.Token.ThrowIfCancellationRequested();
            HarnessToolCall? receivedCall = null;
            T value = default!;
            SkillLearningState? expansion = null;
            var corrections = new SkillLearningCorrections();
            try
            {
                await CompleteCallAsync(job, provider, messages, function, async result =>
                {
                    receivedCall = result.FunctionCall;
                    var content = SkillLearningCorrections.DefaultReadRequests(result.Content, corrections);
                    try { expansion = ReadExpansion(job.Stage, job.State, content, references, corrections); }
                    catch (SkillLearningResponseException rejected) when (rejected.Reason == SkillLearningContract.ReadBudgetReason)
                    {
                        // The same correction also names the submission's own validation defects.
                        try { validate(content, corrections); }
                        catch (SkillLearningResponseException defect) { rejected.Violations = Defects(defect); }
                        throw;
                    }
                    if (expansion is null) value = validate(content, corrections);
                    else await AdmitExpansionAsync(job, expansion, token);
                }, timeout.Token, token);
                // An accepted submission ends the stage, so applied corrections are observable only here.
                if (corrections.Any && logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation("Skill learning job {JobId} at stage {Stage} accepted a submission after corrections: identifiers={Identifiers}; spellings={Spellings}; duplicates={Duplicates}; omittedReadRequests={OmittedReadRequests}.",
                        job.Id, job.Stage, corrections.Identifiers, corrections.Spellings, corrections.Duplicates, corrections.OmittedReads);
                return (value, expansion);
            }
            catch (Exception rejected) when (attempt + 1 < SkillLearningContract.MaxAttempts
                && rejected is SkillLearningResponseException { Failure: SkillLearningFailure.IncompleteOutputLimit })
            {
                // A submission cut off at the output limit has no complete call to pair a tool error with. The same input
                // with a notice is asked again within the stage's attempt allowance: TensorFold decodes deterministically,
                // so an unchanged request would only repeat the cut-off output (24 production distillations).
                messages = [messages[0], HarnessMessage.User(source + OutputLimitNotice), .. messages.Skip(2)];
            }
            catch (Exception rejected) when (attempt + 1 < SkillLearningContract.MaxAttempts
                && (rejected is SkillLearningResponseException correctable && IsCorrectable(correctable) && receivedCall is not null
                    || rejected is ProviderFunctionSubmissionException { ReceivedCalls.Count: > 0, FinishReason: not HarnessFinishReason.OutputLimit, FailureCategory: "multiple_calls" or "unexpected_call" }))
            {
                var calls = rejected is ProviderFunctionSubmissionException submission ? submission.ReceivedCalls : [receivedCall!];
                messages = PrivateToolFeedback.Append(messages, calls,
                    CorrectionFeedback(function.Name, rejected, SkillLearningContract.ReadsRemaining(job.State), references, corrections));
                if (HarnessTranscript.MeasureUtf8(messages) > correctionLimit)
                    throw new SkillLearningCapacityException("correction_bytes", "Skill learning correction exceeded its bounded transcript allowance.");
            }
        }
    }

    internal static readonly string OutputLimitNotice = $"\n\n[Harness: an earlier attempt for this same input reached the {SkillLearningContract.CompletionTokens}-token output limit before its function call was complete, and was discarded. Call the function once with a complete, concise result: keep each list to its essential items and do not repeat text.]";

    internal static IReadOnlyList<SkillLearningViolation> Defects(SkillLearningResponseException defect) =>
        defect.Violations.Any(item => item.Path == defect.SchemaPath && item.Reason == defect.Reason)
            ? defect.Violations
            : [new(defect.SchemaPath ?? "$", defect.Reason), .. defect.Violations];

    private static readonly JsonSerializerOptions FeedbackJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = ModelInputJson.Options.Encoder,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // Paired tool result for a rejected submission. Every value is a validator code, schema path,
    // project-owned message, handle list or computed count; rejected provider text is never echoed.
    internal static string CorrectionFeedback(string function, Exception rejected, int readsRemaining,
        SkillLearningReferences references, SkillLearningCorrections? corrections = null)
    {
        var response = rejected as SkillLearningResponseException;
        var violations = response?.Violations ?? [];
        var feedback = JsonSerializer.Serialize(new
        {
            status = "error",
            code = response?.Category ?? "invalid_function_submission",
            function,
            path = response?.SchemaPath ?? "$",
            reasonCode = response?.Reason ?? ((ProviderFunctionSubmissionException)rejected).FailureCategory,
            reason = response?.Message ?? "The provider returned an invalid function submission: " + ((ProviderFunctionSubmissionException)rejected).FailureCategory,
            violations = violations.Count == 0 ? null : violations,
            notes = corrections?.Notes(),
            validEvidenceRefs = references.Valid,
            sourceReadsRemaining = readsRemaining,
            correctiveAction = $"The submission was not accepted and no learning state was changed. Call {function} exactly once with a corrected complete result for this stage using the same original evidence. Fix every listed violation and the indicated field, honor all schema bounds, and preserve supported procedure details. Cite evidence only with handles copied exactly from evidence[].Ref (validEvidenceRefs). Do not invent evidence or remove necessary steps merely to fit."
                + (violations.Count == 0 ? "" : " Rewrite each listed text field as a complete new value near rewriteTargetCharacters Unicode characters and never above maximumCharacters; state the essential point concisely and move secondary detail to a field with room instead of trimming a few characters. Blank fields need non-whitespace text.")
        }, FeedbackJson);
        if (Encoding.UTF8.GetByteCount(feedback) > SkillLearningContract.MaxCorrectionFeedbackBytes)
            throw new SkillLearningCapacityException("correction_feedback_bytes", "Skill learning correction feedback exceeded its fixed bound.");
        return feedback;
    }

    // Accept reads only while the expanded window still loads within its byte bound. Otherwise the
    // model can finish from supplied evidence instead of leaving a held snapshot that cannot load.
    private async Task AdmitExpansionAsync(SkillLearningJob job, SkillLearningState expanded, CancellationToken token)
    {
        try { await store.LoadEvidenceAsync(job with { State = expanded }, token); }
        catch (SkillLearningCapacityException exception) when (exception.Reason == SkillLearningStore.EvidenceWindowReason)
        {
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidEvidence,
                "The requested source reads do not fit this evidence window, so none were added. Request fewer reads or submit the final result with readRequests:[]; do not assert unseen content.",
                exception, reason: "read_capacity_exceeded")
            { SchemaPath = "$.readRequests" };
        }
    }

    internal static bool IsCorrectable(SkillLearningResponseException exception) => exception.Failure is
        SkillLearningFailure.InvalidJson or SkillLearningFailure.InvalidSchema or SkillLearningFailure.InvalidEvidence
        or SkillLearningFailure.CandidateMismatch;

    private async Task CompleteCallAsync(SkillLearningJob job, ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages, HarnessFunctionDefinition function, Func<HarnessTextCompletion, Task> validate, CancellationToken deadline, CancellationToken token)
    {
        var metrics = adapters.ResolveCapability<IProviderPromptMetricsCapability>(provider.Type);
        var completion = adapters.ResolveCapability<IProviderTextCompletionCapability>(provider.Type);
        var options = new HarnessTextCompletionOptions(EnableThinking: false, Function: function);
        var callId = await store.BeginCallAsync(job, provider.Id, token)
            ?? throw new SkillLearningStaleException();
        HarnessTextUsage? usage = new(0, 0, 0);
        var success = false;
        Exception? failure = null;
        try
        {
            var metadata = ProviderResultContract.Validate(await metrics.GetOrchestrationMetadataAsync(provider, deadline));
            if (metadata.Capability.ContextMaximum is not int maximum
                || metadata.Compatibility.State != ProviderCompatibilityState.Compatible)
                throw new SkillLearningCapacityException("context_capability_unknown", "Skill learner requires known compatible context capability.");
            var input = ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPlainPromptTokensAsync(provider, messages, options, deadline));
            if ((long)input + SkillLearningContract.CompletionTokens > maximum)
                throw new SkillLearningCapacityException("completion_reserve", "Skill learning prompt leaves insufficient completion reserve.");
            var promptCaching = runtimeSettings is null
                ? HarnessPromptCaching.NoReuse
                : RuntimePromptCaching.For(await runtimeSettings.GetAsync(deadline), HarnessBackgroundPromptWorkload.SkillLearning);
            // Preflight awaits can admit foreground work after the initial stage gate.
            // Recheck at generation dispatch; do not await between acceptance and invocation.
            if (!activity.CanDispatchLearning(provider))
            {
                await store.DeferUndispatchedAsync(job, callId, token);
                throw new SkillLearningDeferredException();
            }
            usage = null;
            var result = await completion.CompleteNonStreamingAsync(provider, messages,
                SkillLearningContract.CompletionTokens, 0, SkillLearningContract.MaxResponseBytes,
                promptCaching,
                options, deadline);
            // Preserve actual usage even when the returned content or finish reason is invalid.
            if (result?.Usage is { } reported && (reported.PromptTokens < 0 || reported.CompletionTokens < 0
                || (long)reported.PromptTokens + reported.CompletionTokens != reported.TotalTokens))
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidUsage, "Skill learner returned invalid token usage.");
            usage = result?.Usage;
            result = ValidateCompletion(result);
            await validate(result);
            success = true;
        }
        catch (Exception exception)
        {
            if (exception is ProviderFunctionSubmissionException submission) usage = submission.Usage;
            failure = exception;
            throw;
        }
        finally
        {
            using var accounting = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            try
            {
                if (failure is not SkillLearningDeferredException)
                    await store.RecordCallAsync(job.Owner, callId, usage, success, accounting.Token);
            }
            catch (Exception exception) when (failure is not null && exception is NpgsqlException or TimeoutException or OperationCanceledException)
            {
                // The durable started receipt remains explicitly unknown; preserve the original provider failure.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Skill learning call {CallId} usage could not be persisted; its existing receipt remains unknown.", callId);
            }
        }
    }

    internal static HarnessTextCompletion ValidateCompletion(HarnessTextCompletion? result)
    {
        try { result = ProviderResultContract.ValidateTextCompletion(result, SkillLearningContract.MaxResponseBytes); }
        catch (ProviderProtocolException exception)
        { throw new SkillLearningResponseException(SkillLearningFailure.InvalidEnvelope, "Skill learner returned an invalid envelope.", exception); }
        if (result.FinishReason != HarnessFinishReason.Completed)
            throw new SkillLearningResponseException(result.FinishReason == HarnessFinishReason.OutputLimit
                ? SkillLearningFailure.IncompleteOutputLimit : SkillLearningFailure.IncompleteToolCalls,
                "Skill learner returned an incomplete result.");
        // An identified tool call with empty arguments is a correctable argument
        // failure; absent calls retain the terminal empty-completion diagnostic.
        if (string.IsNullOrWhiteSpace(result.Content) && result.FunctionCall is null)
            throw new SkillLearningResponseException(SkillLearningFailure.EmptyCompleted, "Skill learner returned empty content.");
        return result;
    }

    // The evidence gate (round 14): a window reaches discovery only with a server-visible sign of a learnable method. On
    // 863 production windows it skipped 309 (all role-play, 166 of 187 voice/chat), and every window of the eval set
    // holding a worthy routine passed (review/feature-audit-20261111/skills-quality-r14.md). Null admits.
    internal const int GateSuccessfulCalls = 3;
    private static readonly System.Text.RegularExpressions.Regex Instruction = new(
        @"(^|\b)(no[,.!]|nope\b|not (that|what|like)\b|instead\b|don'?t\b|do not\b|never\b|always\b|make sure\b|shouldn'?t\b|should\b|wrong\b|you need to\b|you have to\b|please use\b|use the\b|stop\b)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Check = new(
        @"(test|check|verify|assert|build|grep|\bcat\b|\bls\b|status|snapshot|screenshot|curl|diff|node -e|--version|readback|inspect|evaluate|run_code)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly HashSet<string> DelegationTools = new(StringComparer.Ordinal)
        { "subagent", "team", "subagent_create", "subagent_status", "subagent_cancel", "subagent_wait" };

    // One window in AuditSampleRate that the gate would skip is mined anyway, chosen by its job id, so the gate's miss rate
    // stays measured: an approval in such a window is a gate miss (logged; jobs with Flag "audit" in state).
    internal const int AuditSampleRate = 20;
    internal static bool AuditSampled(Guid job, int rate) => rate > 0 && job.ToByteArray()[15] % rate == 0;

    internal static string? EvidenceGate(IReadOnlyList<SkillWindowSignal> window)
    {
        var tools = window.Where(item => item.Kind == "job" || item.Kind == "tool" && item.Name is { } name && !DelegationTools.Contains(name)).ToArray();
        if (tools.Length == 0) return "no_tool_execution";
        // An error then a fix: a call that did not succeed followed by a successful call of the same tool.
        for (var index = 0; index < tools.Length; index++)
            if (tools[index].Status != "succeeded" && tools.Skip(index + 1).Any(later => later.Name == tools[index].Name && later.Status == "succeeded"))
                return null;
        // The user said how to do something (a correction or a procedure instruction) while tools were in use.
        if (window.Any(item => item.Kind == "message" && item.Name == "user" && Instruction.IsMatch(item.Text))) return null;
        var succeeded = tools.Where(item => item.Status == "succeeded").ToArray();
        if (succeeded.Length >= GateSuccessfulCalls && succeeded.Any(item => item.Kind == "job" || Check.IsMatch(item.Text))) return null;
        return "no_learnable_signal";
    }

    // Deterministic admission of discovered routines before any distillation call (docs/goals-and-skills.md, "What is
    // worth a skill"). A routine its own discoverer classifies as one of the non-skill kinds, or that cites no tool or job
    // execution, cannot become a skill: the learner can verify an outcome only from execution evidence.
    internal static (SkillRoutine[] Admitted, (SkillRoutine Routine, string Reason)[] Dropped) AdmitRoutines(
        SkillRoutine[] routines, IReadOnlyList<SkillLearningEvidence> evidence)
    {
        var admitted = new List<SkillRoutine>();
        var dropped = new List<(SkillRoutine, string)>();
        foreach (var routine in routines)
        {
            if (routine.Kind is { } kind && !SkillLearningContract.SkillKinds.Contains(kind, StringComparer.Ordinal)) dropped.Add((routine, "kind_" + kind));
            else if (!CitesExecution(routine.EvidenceRefs, evidence)) dropped.Add((routine, "no_execution_evidence"));
            else admitted.Add(routine);
        }
        return (admitted.ToArray(), dropped.ToArray());
    }

    internal static bool CitesExecution(IEnumerable<string> refs, IReadOnlyList<SkillLearningEvidence> evidence) =>
        refs.Any(reference => evidence.Any(item => item.Ref == reference && item.Kind is "tool" or "job" && item.Origin != "delegation_control"));

    // Deterministic admission of a distilled candidate before its review call: null admits, otherwise a fixed reason code.
    // A refinement that changes no procedural text (33 of 129 production refinements only renamed, resummarised or re-cased
    // their revision) ends like an unsupported routine, without a review call or revision.
    internal static string? Admit(DistilledCandidate parsed, IReadOnlyList<StoredSkill> related, IReadOnlyList<SkillLearningEvidence> evidence)
    {
        if (parsed.Candidate is not { } candidate) return "no_candidate";
        if (parsed.ExistingSkillId is { } target)
            return AddsNothing(candidate, related.First(item => item.Id == target).Document) ? "adds_nothing" : null;
        if (parsed.Kind is { } kind && !SkillLearningContract.SkillKinds.Contains(kind, StringComparer.Ordinal)) return "kind_" + kind;
        if (parsed.NonObvious == 0) return "nothing_non_obvious";
        if (candidate.Procedure.Length < 2) return "single_step";
        if (!CitesExecution(parsed.Refs, evidence)) return "no_execution_evidence";
        return null;
    }

    // Equal when every part an agent acts on (use-when condition, prerequisites, steps, pitfalls, verification, capability
    // requirements) is the same, section by section, after letter case and punctuation are set aside; title and summary
    // are labels.
    internal static bool AddsNothing(SkillDocument candidate, SkillDocument current) =>
        Procedural(candidate).Zip(Procedural(current))
            .All(section => section.First.Select(Normal).SequenceEqual(section.Second.Select(Normal)));

    private static string[][] Procedural(SkillDocument document) => [[document.UseWhen], document.Requires, document.Procedure,
        document.Avoid, document.Verify, document.CapabilityRequirements];

    private static string Normal(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune)) builder.Append(Rune.ToLowerInvariant(rune));
            else if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
        }
        return builder.ToString().TrimEnd();
    }

    // Rewording, not a change: the item's words are largely the same (Jaccard similarity of its word sets at least
    // RewordingSimilarity) and it brings no new literal, that is no new token carrying a digit or a code character such as
    // `-`, `_`, `.`, `/`, `=`, `(` or a backtick (a command, flag, path, number or identifier). Measured on production
    // refinement pairs (review/feature-audit-20261111/skills-quality-r14.md).
    internal const double RewordingSimilarity = 0.6;

    internal static bool IsRewording(string before, string after)
    {
        var old = Words(Normal(before));
        var updated = Words(Normal(after));
        if (old.SetEquals(updated)) return true;
        var union = old.Union(updated).Count();
        var similarity = union == 0 ? 1 : (double)old.Intersect(updated).Count() / union;
        if (similarity < RewordingSimilarity) return false;
        var oldLiterals = Literals(before);
        return !Literals(after).Any(literal => !oldLiterals.Contains(literal));
    }

    private static HashSet<string> Words(string normal) => normal.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> Literals(string text) => text.Split((char[])[' ', '\t', '\n', ',', ';', '"', '\''], StringSplitOptions.RemoveEmptyEntries)
        .Select(token => token.TrimEnd('.', ':', ')', ']'))
        .Where(token => token.Any(c => char.IsDigit(c) || c is '-' or '_' or '.' or '/' or '=' or '(' or '`' or '$' or '<' or '>' or '|' or '\\' or '[' or '{'))
        .ToHashSet(StringComparer.Ordinal);

    // Title, item and assistant-markup checks a correction can fix. A gemma4 tool-call delimiter (<|"|>) leaked into a
    // published summary in production; titles named this conversation's instance (element names, ports, ids).
    private static readonly System.Text.RegularExpressions.Regex InstanceTitle = new(
        @"https?://|\b\d{4}-\d{2}-\d{2}\b|#\d+|\b(?:PR|issue|ticket)\s*\d+|\b[0-9a-f]{8,}\b|\b[0-9a-f]{8}-[0-9a-f]{4}-",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex NegativeToolClaim = new(
        @"\b(?:does not|doesn't|do not|don't|did not|didn't)\s+work\b|\bis broken\b|\bnever works\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static void CheckText(SkillDocument candidate, string prefix, List<SkillLearningViolation> violations)
    {
        if (InstanceTitle.IsMatch(candidate.Title)) violations.Add(new(prefix + ".title", "title_names_instance"));
        for (var index = 0; index < candidate.Avoid.Length; index++)
            if (NegativeToolClaim.IsMatch(candidate.Avoid[index])) violations.Add(new($"{prefix}.avoid[{index}]", "negative_tool_claim"));
        foreach (var (name, values) in new (string, string[])[] { ("title", [candidate.Title]), ("summary", [candidate.Summary]), ("useWhen", [candidate.UseWhen]),
            ("requires", candidate.Requires), ("procedure", candidate.Procedure), ("avoid", candidate.Avoid), ("verify", candidate.Verify),
            ("capabilityRequirements", candidate.CapabilityRequirements) })
            for (var index = 0; index < values.Length; index++)
                if (values[index].Contains("<|", StringComparison.Ordinal) || values[index].Contains("|>", StringComparison.Ordinal))
                    violations.Add(new(name is "title" or "summary" or "useWhen" ? $"{prefix}.{name}" : $"{prefix}.{name}[{index}]", "template_markup"));
    }


    // Related skills, when supplied, are the only comparison context; refinable ones (in play in this window and past their
    // budget, SkillLearningStore.InPlayAsync) are the only refinement targets. A refinement is typed operations against the
    // expected revision, applied here; rewording operations are discarded and counted. Each rejection names its field.
    internal static DistilledCandidate ParseCandidate(string text, SkillLearningReferences references, SkillLearningCorrections? corrections = null,
        IReadOnlyList<StoredSkill>? related = null, IReadOnlySet<Guid>? refinable = null, IReadOnlySet<Guid>? incubating = null)
    {
        var root = SkillLearningContract.Parse(text);
        // recurrenceOf only means something when incubating skills were shown; its absence is [] (as readRequests').
        var hasRecurrence = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("recurrenceOf", out _);
        SkillLearningContract.Shape(root, hasRecurrence
            ? ["candidates", "evidenceRefs", "refinement", "recurrenceOf", "readRequests"]
            : ["candidates", "evidenceRefs", "refinement", "readRequests"]);
        if (hasRecurrence)
        {
            var recurrence = root.GetProperty("recurrenceOf");
            if (recurrence.ValueKind != JsonValueKind.Array || recurrence.GetArrayLength() > 1)
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Skill distillation requires an array of at most one item.", reason: "array_count_or_type") { SchemaPath = "$.recurrenceOf" };
            if (recurrence.GetArrayLength() == 1)
            {
                var valid = incubating is null || incubating.Count == 0 ? " No related skill is incubating: submit recurrenceOf: []."
                    : " Incubating skills: " + string.Join(", ", incubating.Select(id => id.ToString("D"))) + ".";
                if (recurrence[0].ValueKind != JsonValueKind.String || !Guid.TryParseExact(recurrence[0].GetString()!.Trim(), "D", out var recurring)
                    || incubating is not null && !incubating.Contains(recurring))
                    throw new SkillLearningResponseException(SkillLearningFailure.CandidateMismatch,
                        "recurrenceOf[0] must copy the id of a related skill marked incubating." + valid, reason: "recurrence_not_incubating") { SchemaPath = "$.recurrenceOf[0]" };
                if (root.GetProperty("candidates").GetArrayLength() != 0 || root.GetProperty("refinement").GetArrayLength() != 0)
                    throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema,
                        "A recurrence names the incubating skill only: submit candidates: [] and refinement: [] with it.", reason: "recurrence_with_candidate") { SchemaPath = "$.recurrenceOf" };
                var cited = new List<SkillLearningViolation>();
                var recurrenceRefs = SkillLearningContract.Collect(cited, references, () =>
                    SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), references, true, "$.evidenceRefs", cited, corrections));
                return new(null, recurrenceRefs, null, null, RecurrenceOf: recurring);
            }
        }
        foreach (var name in new[] { "candidates", "refinement" })
            if (root.GetProperty(name) is not { ValueKind: JsonValueKind.Array } optional || optional.GetArrayLength() > 1)
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Skill distillation requires an array of at most one item.", reason: "array_count_or_type") { SchemaPath = "$." + name };
        var violations = new List<SkillLearningViolation>();
        string[] Cited(bool required) => SkillLearningContract.Collect(violations, references, () =>
            SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), references, required, "$.evidenceRefs", violations, corrections));
        if (root.GetProperty("refinement").GetArrayLength() == 1)
        {
            // The identity is checked first: gemma4 fills the item with a blank id when it means a new skill.
            var (_, existing, revision, applied, rewording) = Refinement(root.GetProperty("refinement")[0], related, refinable);
            if (root.GetProperty("candidates").GetArrayLength() != 0)
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema,
                    "A refinement carries only its operations: submit candidates: [] with it, or refinement: [] for a new skill.", reason: "refinement_with_candidate")
                { SchemaPath = "$.candidates" };
            return new(applied, Cited(true), existing, revision, RewordingOps: rewording);
        }
        if (root.GetProperty("candidates").GetArrayLength() == 0)
        {
            Cited(false);
            return new(null, [], null, null);
        }
        const string prefix = "$.candidates[0]";
        var item = root.GetProperty("candidates")[0];
        SkillLearningContract.At(prefix, () => { SkillLearningContract.Shape(item, "kind", "nonObvious", "reusableBeyond", "title", "summary", "useWhen", "requires", "procedure", "avoid", "verify", "capabilityRequirements"); return true; });
        var kind = SkillLearningContract.At(prefix + ".kind", () => SkillLearningContract.Text(item.GetProperty("kind"), MaxAssessmentCharacters));
        if (!SkillLearningContract.RoutineKinds.Contains(kind, StringComparer.Ordinal))
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema,
                "kind must be exactly one of: " + string.Join(", ", SkillLearningContract.RoutineKinds) + ".", reason: "invalid_kind")
            { SchemaPath = prefix + ".kind" };
        var nonObvious = item.GetProperty("nonObvious");
        if (nonObvious.ValueKind != JsonValueKind.Array || nonObvious.GetArrayLength() > MaxNonObviousItems)
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, $"nonObvious must be an array of at most {MaxNonObviousItems} strings.", reason: "array_count_or_type") { SchemaPath = prefix + ".nonObvious" };
        var position = 0;
        foreach (var point in nonObvious.EnumerateArray())
        {
            var path = $"{prefix}.nonObvious[{position++}]";
            SkillLearningContract.At(path, () => SkillLearningContract.Text(point, MaxAssessmentCharacters, false, violations, path));
        }
        SkillLearningContract.At(prefix + ".reusableBeyond", () => SkillLearningContract.Text(item.GetProperty("reusableBeyond"), MaxAssessmentCharacters, false, violations, prefix + ".reusableBeyond"));
        var document = new System.Text.Json.Nodes.JsonObject();
        foreach (var property in item.EnumerateObject())
            if (property.Name is not ("kind" or "nonObvious" or "reusableBeyond"))
                document[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
        var candidate = Document(document.Deserialize<JsonElement>(), prefix);
        CheckText(candidate, prefix, violations);
        var refs = Cited(true);
        return new(candidate, refs, null, null, kind, nonObvious.GetArrayLength());
    }

    private static SkillDocument Document(JsonElement document, string prefix)
    {
        SkillDocument candidate;
        try { candidate = document.Deserialize<SkillDocument>(SkillContract.Json)!; }
        catch (JsonException exception)
        {
            var path = prefix;
            // Shape already proved these field names belong to the schema. Never retain an arbitrary JSON exception path.
            foreach (var property in document.EnumerateObject())
            {
                var field = "$." + property.Name;
                if (exception.Path == field) path += "." + property.Name;
                else if (exception.Path is { } reported && reported.StartsWith(field + "[", StringComparison.Ordinal)
                    && reported.EndsWith(']') && reported.Length <= field.Length + 4
                    && int.TryParse(reported.AsSpan(field.Length + 1, reported.Length - field.Length - 2),
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
                    && index < SkillContract.MaximumSectionItems)
                    path += $".{property.Name}[{index}]";
            }
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Skill learner returned an invalid procedure.", reason: "invalid_procedure") { SchemaPath = path };
        }
        try { SkillContract.Render(candidate); }
        catch (ArgumentException exception)
        {
            // SkillContract messages are fixed bound descriptions; they never contain candidate text.
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Skill learner returned an invalid procedure: " + exception.Message, reason: "invalid_procedure")
            { SchemaPath = prefix + (exception.ParamName is { } path ? path[1..] : "") };
        }
        return candidate;
    }

    private static (StoredSkill? Current, Guid Id, int Revision, SkillDocument Applied, int Rewording) Refinement(JsonElement refinement,
        IReadOnlyList<StoredSkill>? related, IReadOnlySet<Guid>? refinable)
    {
        const string prefix = "$.refinement[0]";
        SkillLearningContract.At(prefix, () => { SkillLearningContract.Shape(refinement, "existingSkillId", "expectedRevision", "operations"); return true; });
        var targets = related?.Where(item => refinable is null || refinable.Contains(item.Id)).ToArray();
        var hint = targets is null ? "" : targets.Length == 0
            ? " No related skill is refinable from this evidence (a skill can be refined only after it was used in this window, and not within a day of its last revision unless that use failed), so submit refinement: [] and either a new skill or candidates: []."
            : " Refinable skills: " + string.Join("; ", targets.Select(item => $"existingSkillId {item.Id:D}, expectedRevision {item.Revision}")) + ".";
        SkillLearningResponseException Mismatch(string field, string reason) => new(SkillLearningFailure.CandidateMismatch,
            "refinement[0] must copy existingSkillId and expectedRevision exactly from one refinable related skill; for a new skill submit refinement: [] instead of an item with an empty or invented identity." + hint,
            reason: reason)
        { SchemaPath = prefix + field };
        var identity = refinement.GetProperty("existingSkillId");
        var expected = refinement.GetProperty("expectedRevision");
        if (identity.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(SkillLearningContract.At(prefix + ".existingSkillId", () =>
                SkillLearningContract.Text(identity, SkillLearningContract.MaxResponseBytes, empty: true)).Trim(), "D", out var id))
            throw Mismatch(".existingSkillId", "refinement_identity");
        if (expected.ValueKind != JsonValueKind.Number || !expected.TryGetInt32(out var revision) || revision <= 0)
            throw Mismatch(".expectedRevision", "refinement_revision");
        var current = targets?.FirstOrDefault(item => item.Id == id && item.Revision == revision);
        if (targets is not null && current is null) throw Mismatch("", "refinement_not_related");
        var operations = refinement.GetProperty("operations");
        if (operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() is 0 or > MaxRefinementOperations)
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, $"operations must hold 1 to {MaxRefinementOperations} items.", reason: "array_count_or_type") { SchemaPath = prefix + ".operations" };
        // Without the related revision (validator tests) the operations are checked but nothing can be applied.
        var document = current?.Document ?? new SkillDocument("", "", "", [], [""], [], [""], []);
        var sections = RefinementSections.ToDictionary(name => name, name => (IReadOnlyList<string>)Section(document, name), StringComparer.Ordinal);
        var replaced = RefinementSections.ToDictionary(name => name, _ => new Dictionary<int, string?>(), StringComparer.Ordinal);
        var inserted = RefinementSections.ToDictionary(name => name, _ => new List<(int Index, string Text)>(), StringComparer.Ordinal);
        var rewording = 0;
        var position = 0;
        foreach (var operation in operations.EnumerateArray())
        {
            var path = $"{prefix}.operations[{position++}]";
            SkillLearningContract.At(path, () => { SkillLearningContract.Shape(operation, "op", "section", "index", "text", "reason"); return true; });
            SkillLearningResponseException Invalid(string field, string reason, string message) =>
                new(SkillLearningFailure.InvalidSchema, message, reason: reason) { SchemaPath = path + field };
            var op = SkillLearningContract.At(path + ".op", () => SkillLearningContract.Text(operation.GetProperty("op"), 16));
            var section = SkillLearningContract.At(path + ".section", () => SkillLearningContract.Text(operation.GetProperty("section"), 32));
            var reason = SkillLearningContract.At(path + ".reason", () => SkillLearningContract.Text(operation.GetProperty("reason"), 32));
            var value = SkillLearningContract.At(path + ".text", () => SkillLearningContract.Text(operation.GetProperty("text"), SkillContract.MaximumItemCharacters, empty: true));
            if (op is not ("add" or "replace" or "remove")) throw Invalid(".op", "invalid_operation", "op must be add, replace or remove.");
            if (!sections.TryGetValue(section, out var items)) throw Invalid(".section", "invalid_section", "section must be one of: " + string.Join(", ", RefinementSections) + ".");
            if (operation.GetProperty("index") is not { ValueKind: JsonValueKind.Number } indexValue || !indexValue.TryGetInt32(out var index) || index < 0
                || index > (op == "add" ? items.Count : items.Count - 1) || section == "useWhen" && op != "replace")
                throw Invalid(".index", "invalid_index", section == "useWhen" ? "useWhen allows only replace at index 0."
                    : $"index must be 0 to {(op == "add" ? items.Count : items.Count - 1)} for {op} in {section} of the expected revision ({items.Count} items).");
            if (op == "remove")
            {
                if (!RemovalReasons.Contains(reason, StringComparer.Ordinal))
                    throw Invalid(".reason", "removal_reason", "remove requires reason contradicted_by_evidence or unsafe; an item the evidence does not contradict stays.");
            }
            else if (string.IsNullOrWhiteSpace(value) || value != value.Trim()) throw Invalid(".text", "blank_string", "add and replace need the new item's text, without outer whitespace.");
            if (op != "add" && replaced[section].ContainsKey(index)) throw Invalid(".index", "duplicate_index", "Each existing item can be replaced or removed once.");
            if (op == "remove") { replaced[section][index] = null; continue; }
            // A replacement or addition that restates an existing item of its section teaches nothing.
            if (op == "replace" ? IsRewording(items[index], value) : items.Any(existingItem => IsRewording(existingItem, value))) { rewording++; continue; }
            if (op == "replace") replaced[section][index] = value;
            else inserted[section].Add((index, value));
        }
        string[] Apply(string name)
        {
            var result = new List<string>();
            var items = sections[name];
            for (var index = 0; index <= items.Count; index++)
            {
                result.AddRange(inserted[name].Where(item => item.Index == index).Select(item => item.Text));
                if (index == items.Count) break;
                if (!replaced[name].TryGetValue(index, out var replacement)) result.Add(items[index]);
                else if (replacement is not null) result.Add(replacement);
            }
            return result.ToArray();
        }
        var applied = document with
        {
            UseWhen = Apply("useWhen").Single(),
            Requires = Apply("requires"),
            Procedure = Apply("procedure"),
            Avoid = Apply("avoid"),
            Verify = Apply("verify"),
            CapabilityRequirements = Apply("capabilityRequirements")
        };
        if (current is not null)
        {
            var violations = new List<SkillLearningViolation>();
            CheckText(applied with { Title = "x" }, prefix, violations);
            if (violations.Count > 0)
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "A refinement item breaks a text rule: " + string.Join("; ", violations.Select(item => SkillLearningContract.TextRules[item.Reason]).Distinct()) + ".", reason: violations[0].Reason) { SchemaPath = prefix + ".operations" };
            try { SkillContract.Render(applied); }
            catch (ArgumentException exception)
            {
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "The refined skill is invalid: " + exception.Message, reason: "invalid_procedure") { SchemaPath = prefix + ".operations" };
            }
        }
        return (current, id, revision, applied, rewording);
    }

    private static string[] Section(SkillDocument document, string name) => name switch
    {
        "useWhen" => [document.UseWhen],
        "requires" => document.Requires,
        "procedure" => document.Procedure,
        "avoid" => document.Avoid,
        "verify" => document.Verify,
        _ => document.CapabilityRequirements
    };
}

// A parsed distillation: the new or refined document (null for no result), its cited sources, the refinement target, and
// the author's own worthiness statement (kind and count of non-obvious points; a refinement has neither), the number
// of rewording operations discarded, and an incubating skill this window shows again (no candidate then).
internal sealed record DistilledCandidate(SkillDocument? Candidate, string[] Refs, Guid? ExistingSkillId, int? ExpectedRevision,
    string? Kind = null, int NonObvious = 0, int RewordingOps = 0, Guid? RecurrenceOf = null);

// A learned skill used (delivered or looked up) in a run of the window. Refinable: its current revision was the one used
// and is at least SkillLearningStore.RefinementCooldown old, or a tool failed in the window after that use.
// One frozen source as the evidence gate reads it: kind, message role or tool name, tool status, and the user's text or
// the tool's command and arguments (bounded).
internal sealed record SkillWindowSignal(string Kind, string? Name, string? Status, string Text);

internal sealed record SkillInPlay(Guid Id, int Revision, bool Refinable, bool FailedAfterUse);

internal sealed class SkillLearningStaleException : Exception { }

internal sealed class SkillLearningDeferredException : Exception { }
