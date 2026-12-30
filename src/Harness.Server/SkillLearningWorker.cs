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
    int auditSampleRate = SkillSignals.AuditSampleRate,
    SkillOutcomeStore? outcomes = null) : BackgroundService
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
        "Submit the related skill that already describes this procedure in coveredBy, or one new reusable skill as the only candidates item, or candidates:[] and coveredBy:[] when nothing worth a skill is supported. Harness validates and renders a new skill before review.", $$"""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "candidates": {
              "type": "array",
              "minItems": 0,
              "maxItems": 1,
              "description": "[] when a related skill covers it (name it in coveredBy), or when unsupported, not worth a skill, unsafe or dependent on missing evidence; otherwise exactly one complete new document within 8 KiB when rendered. All text must be nonblank, without outer whitespace or NUL characters.",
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
            "coveredBy": {
              "type": "array",
              "minItems": 0,
              "maxItems": 1,
              "description": "[] when no related skill describes this procedure. When one does (active or incubating), its id copied from related as the only item, with candidates:[].",
              "items": { "type": "string" }
            },
            "readRequests": {{SkillLearningContract.ReadRequestsSchema}}
          },
          "required": [
            "candidates",
            "evidenceRefs",
            "coveredBy",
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
                        // Discovery evaluates flagged windows only (docs/skills.md, "Detection"): a user's request, a
                        // window holding an error then a fix, carried needs, or the audit sample. A skipped window keeps its
                        // reason in its state.
                        if (job.State.Flag is null && job.State.Unresolved.Length == 0
                            && SkillSignals.Trigger(await store.WindowSignalsAsync(job, authority)) is { } skipped)
                        {
                            if (!SkillSignals.AuditSampled(job.Id, auditSampleRate))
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
                        var admitted = AdmitRoutines(discovery.Routines, evidence, UserAsked(job.State.Flag), ProseFlag(job.State.Flag));
                        foreach (var (_, reason) in admitted.Dropped)
                            if (logger.IsEnabled(LogLevel.Information))
                                logger.LogInformation("Skill learning job {JobId} dropped a discovered routine: {Reason}.", job.Id, reason);
                        var state = job.State with { Routines = admitted.Admitted, Unresolved = discovery.Unresolved };
                        await store.SaveAsync(job, admitted.Admitted.Length == 0 ? "done" : "distill", state, token);
                        break;
                    }
                case "distill":
                    {
                        if (job.State.Confirm is { } confirm)
                        {
                            await ConfirmAsync(job, provider, references, confirm, authority, token);
                            break;
                        }
                        if (job.State.Usage is { } usage)
                        {
                            await ReviewUsageAsync(job, provider, references, usage, authority, token);
                            break;
                        }
                        var routine = job.State.Routines[job.State.RoutineIndex];
                        // The library comes first: skills used in this window, then lexical matches (active, incubating, retired).
                        var used = await store.InPlayAsync(job, authority);
                        var related = await catalog.SearchForLearningAsync(job.Owner, job.Agent, routine.Operation, authority);
                        var delivered = new List<StoredSkill>();
                        foreach (var skill in used)
                            if (await catalog.GetRevisionAsync(job.Owner, job.Agent, skill.Id, skill.Revision, authority) is { } stored) delivered.Add(stored);
                        related = delivered.Concat(related.Where(item => used.All(skill => skill.Id != item.Id))).ToArray();
                        // In Active mode a shadow learned skill is incubating (learned once, not yet delivered).
                        var incubating = job.Mode == "active" ? related.Where(item => item.Status == "shadow").Select(item => item.Id).ToHashSet() : [];
                        var usedIds = used.Select(item => item.Id).ToHashSet();
                        var source = DistillInput(job.State, routine, references, related, usedIds, incubating);
                        var submission = await CompleteAsync(job, provider, references, source, DistillationFunction,
                            (output, corrections) => ParseCandidate(output, references, corrections, related), authority);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        var parsed = submission.Value;
                        if (parsed.CoveredBy is { } covered)
                        {
                            await CoveredAsync(job, routine, related.First(item => item.Id == covered), usedIds.Contains(covered), incubating.Contains(covered), related, authority);
                            var after = SkillLearningStore.NextRoutine(job.State);
                            await store.SaveAsync(job, after.Stage, after.State, token);
                            break;
                        }
                        if (Admit(parsed, evidence, UserAsked(job.State.Flag), ProseFlag(job.State.Flag)) is { } dropped)
                        {
                            if (parsed.Candidate is not null && logger.IsEnabled(LogLevel.Information))
                                logger.LogInformation("Skill learning job {JobId} dropped its candidate ({Reason}).", job.Id, dropped);
                            var next = SkillLearningStore.NextRoutine(job.State);
                            await store.SaveAsync(job, next.Stage, next.State, token);
                        }
                        else await store.SaveAsync(job, "review", job.State with { Candidate = parsed.Candidate, CandidateEvidence = parsed.Refs }, token);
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
                            (output, corrections) => SkillLearningContract.Review(output, references, corrections, UserAsked(job.State.Flag), UserStated(job.State.Flag)), authority);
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

    // A routine an existing skill already describes is not learned again (round 14, "the evaluator checks the library
    // first"). An incubating skill seen again is a model-confirmed recurrence and, from an independent window, activates it;
    // an active skill that this window did not use is a missed opportunity (a vocabulary miss also adds aliases). Both go
    // through the outcome store, one observation per (run, skill) whichever of the evaluation and the post-run pass sees it
    // first, under the same independence and promotion rules.
    private async Task CoveredAsync(SkillLearningJob job, SkillRoutine routine, StoredSkill skill, bool used, bool incubating,
        IReadOnlyList<StoredSkill> related, CancellationToken authority)
    {
        string outcome;
        // The user asked for this skill (skill_save) and the library already has it learning: their request activates it.
        if (incubating && UserAsked(job.State.Flag))
            outcome = await catalog.ActivateAsync(job.Owner, job.Agent, skill.Id, skill.Revision, authority) == SkillActivationOutcome.Activated
                ? "requested; activated" : "requested; not activated (mode or revision changed)";
        else if (outcomes is null) outcome = "not recorded";
        else if (incubating)
        {
            var window = await store.ObservationWindowAsync(job, authority);
            var recorded = await outcomes.RecordRecurrenceAsync(job.Owner, skill.Id, window, "evaluator", modelConfirmed: true, cancellationToken: authority);
            var promoted = recorded && await outcomes.PromoteRecurredAsync(job.Owner, skill.Id, authority);
            outcome = promoted ? "recurred; activated" : recorded ? "recurred; still learning" : "seen again (dependent window or already recorded)";
        }
        else if (!used && skill.Status == "active")
        {
            var window = await store.ObservationWindowAsync(job, authority);
            var aliases = await outcomes.AliasesAsync(job.Owner, skill.Id, authority);
            var task = string.Join('\n', (await store.WindowSignalsAsync(job, authority)).Where(item => item.Kind == "message" && item.Name == "user").Select(item => item.Text));
            var cause = job.Mode != "active" ? SkillMissCause.Mode : SkillMatchPass.Cause(SkillAliases.Words(task), skill.Document, aliases);
            var recorded = await outcomes.RecordMissedOpportunityAsync(job.Owner, skill.Id, skill.Revision, window, cause, "evaluator", cancellationToken: authority);
            if (recorded && cause == SkillMissCause.Vocabulary)
                await outcomes.AddAliasesAsync(job.Owner, skill.Id, SkillAliases.Terms(task + "\n" + routine.Operation, skill.Document, aliases,
                    related.Select(item => SkillAliases.Words(SkillProcedure.DocumentText(item.Document))).ToArray()), "evaluator", authority);
            outcome = "missed opportunity (" + SkillOutcomeStore.CauseName(cause) + ")";
        }
        else outcome = used ? "used in this window" : "covered by a " + skill.Status + " skill";
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Skill learning job {JobId}: a routine is covered by skill {SkillId} revision {Revision}: {Outcome}.",
                job.Id, skill.Id, skill.Revision, outcome);
    }

    // A confirmation (SkillConfirmation): one call, then the decision is recorded and the job ends. The finished job keeps
    // its question, which is how the maintenance step knows it was asked (SkillLearningStore.ConfirmationAskedAsync), unless
    // the decision could not be applied: then the pair is asked again on a later pass.
    private async Task ConfirmAsync(SkillLearningJob job, ProviderConfig provider, SkillLearningReferences references,
        SkillConfirmation confirm, CancellationToken authority, CancellationToken token)
    {
        var skill = await catalog.GetRevisionAsync(job.Owner, job.Agent, confirm.SkillId, confirm.Revision, authority);
        var other = confirm.OtherSkillId is { } otherId ? await catalog.GetRevisionAsync(job.Owner, job.Agent, otherId, confirm.OtherRevision!.Value, authority) : null;
        // The question no longer stands: the skill changed, was retired, promoted or deleted meanwhile.
        if (outcomes is null || skill is null || confirm.Kind == SkillConfirmation.Recurrence && skill.Status != "shadow"
            || confirm.Kind == SkillConfirmation.Duplicate && (other is null || skill.Status == "retired" || other.Status == "retired"))
        {
            await store.SaveAsync(job, "done", job.State, token);
            return;
        }
        var input = confirm.Kind == SkillConfirmation.Recurrence ? SkillConfirmation.RecurrenceInput(job.State, skill, references)
            : SkillConfirmation.DuplicateInput(skill, other!);
        var submission = await CompleteAsync(job, provider, references, input, confirm.Function,
            (output, corrections) => confirm.Parse(output, references, corrections), authority);
        if (await SaveExpansionAsync(job, submission.Expansion, token)) return;
        var confirmed = submission.Value.Confirmed;
        var resolved = true;
        string outcome;
        if (confirm.Kind == SkillConfirmation.Recurrence)
        {
            if (confirmed)
            {
                await outcomes.RecordRecurrenceAsync(job.Owner, skill.Id, confirm.Window, "evaluator", confirm.Score, modelConfirmed: true, cancellationToken: authority);
                outcome = await outcomes.PromoteRecurredAsync(job.Owner, skill.Id, authority) ? "confirmed; activated" : "confirmed";
            }
            else
            {
                await outcomes.DiscardRecurrenceCandidateAsync(job.Owner, skill.Id, confirm.WindowKey!, authority);
                outcome = "not a recurrence";
            }
        }
        else
        {
            var aliases = confirmed ? SkillAliases.Terms(string.Join('\n', skill.Document.Title, skill.Document.UseWhen, skill.Document.Summary),
                other!.Document, await outcomes.AliasesAsync(job.Owner, other.Id, authority), []) : [];
            resolved = await outcomes.ResolveDuplicateAsync(job.Owner, skill.Id, other!.Id, confirmed, aliases, authority);
            outcome = !resolved ? "duplicate; still held by a running run" : confirmed ? "duplicate; retired" : "distinct";
        }
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Skill learning job {JobId}: {Kind} confirmation of skill {SkillId}: {Outcome}.", job.Id, confirm.Kind, skill.Id, outcome);
        await store.SaveAsync(job, "done", resolved ? job.State : job.State with { Confirm = null }, token);
    }

    // A usage review: one call over a batch of a skill's learnable uses (the finished job keeps its batch: SkillCurationQueue
    // reads its runs so an occurrence is reviewed once), proposing delta operations on its current revision
    // (the only source of refinements). An empty or rewording-only result ends the job; otherwise review and publication
    // follow as for any candidate.
    private async Task ReviewUsageAsync(SkillLearningJob job, ProviderConfig provider, SkillLearningReferences references,
        SkillUsageBatch usage, CancellationToken authority, CancellationToken token)
    {
        var skill = await catalog.GetRevisionAsync(job.Owner, job.Agent, usage.SkillId, usage.Revision, authority);
        if (skill is null || skill.Status == "retired")
        {
            await store.SaveAsync(job, "done", job.State, token);
            return;
        }
        var submission = await CompleteAsync(job, provider, references, SkillUsageReview.Input(job.State, usage, skill, references),
            SkillUsageReview.Function, (output, corrections) => SkillUsageReview.Parse(output, references, skill, corrections), authority);
        if (await SaveExpansionAsync(job, submission.Expansion, token)) return;
        var parsed = submission.Value;
        if (parsed.Candidate is null)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Skill learning job {JobId}: the usage review of skill {SkillId} revision {Revision} changes nothing ({Rewording} rewording operations discarded).",
                    job.Id, skill.Id, skill.Revision, parsed.RewordingOps);
            await store.SaveAsync(job, "done", job.State, token);
            return;
        }
        await store.SaveAsync(job, "review", job.State with
        { Candidate = parsed.Candidate, CandidateEvidence = parsed.Refs, ExistingSkillId = skill.Id, ExpectedRevision = skill.Revision }, token);
    }

    private async Task<bool> CanLearnAsync(Guid owner, CancellationToken token) =>
        await providers.GetDefaultSkillLearningAsync(owner, token) is { } provider && CanLearnWith(provider, adapters);

    // Not worth a skill (docs/skills.md, "What is worth a skill"); shared by discovery and distillation.
    // A window Dreaming flagged as holding a prose method (role-play, writing, research, planning) is judged as a method, not
    // as tool work: facts, descriptions and lone preferences stay memory; a method the user shaped, stated or accepted counts.
    private const string NotProseSkills = "Not worth a skill: small talk or greetings; facts about people, characters, places, settings or the world (memory keeps those); a character's or persona's description; a lone preference about tone or format; a single answer, summary, story or analysis that shows no method reusable on another task of its kind; the agent's own context, memory or reply habits; plans never carried out.";
    private const string ProseMethod = " This window was flagged for a method that may live in prose rather than tool work: role-play, writing, research or planning can hold a skill, such as a way to run a kind of scene, structure a kind of document or work through a kind of question, that the user stated, shaped with corrections, or accepted. Its evidence is the messages: cite the user's message that states, corrects or accepts it. Without tool work, the outcome is shown by the user's own later messages (they approved it, kept using it, or stopped correcting it); an assistant's claim alone shows nothing.";
    private static string NotSkillsFor(string? flag) => ProseFlag(flag) ? NotProseSkills : NotSkills;

    private const string NotSkills = "Not worth a skill: casual conversation, greetings, role-play, persona, tone, format or storytelling; opinions, analysis, summaries and answers from general knowledge or one web search; a single tool request that worked as asked (playing a song, one search, one screenshot, one page inspection); edits, inspections or measurements that only fit this project's code, files, element IDs or values; the agent's own context, memory or reply habits; failures caused only by a missing binary, credential or setup; transient errors that a plain retry resolved; dead ends that never worked; claims that a tool does not work.";

    internal static string DiscoveryInput(SkillLearningState state, SkillLearningReferences references) => ModelInputJson.Serialize(new
    {
        // Measured on gemma4-26b-a4b with production windows.
        instruction = "Discover up to four routines worth a skill: a reusable method of at least two concrete actions, shown by tool or job results in the evidence together with its outcome, that a capable agent reading the tool descriptions would not already follow: a failure diagnosed and fixed, a tool limit or constraint worked around, or a non-obvious technique. A method that failed and was then corrected, or that the user corrected, is the strongest signal. Name each routine as a class of task that applies on other projects and classify it with kind honestly. " + NotSkillsFor(state.Flag) + " When the evidence holds none, return routines:[] and unresolved:[]. Carry up to four concise unresolved needs only for a promising procedure whose essential steps or outcome evidence are still missing, never for the meaning or intent of a chat message; do not manufacture closure. If more independent routines exist than fit, set capacityExceeded instead of silently omitting them." + FlagNote(state.Flag, state.Note),
        sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
        unresolved = state.Unresolved.Select(references.Project).ToArray(),
        evidence = references.Evidence
    });

    private static string FlagNote(string? flag, string? note = null) => flag switch
    {
        "requested" => " The user asked for a skill from this conversation" + (note is null ? "" : " (the agent noted: " + note + ")")
            + ": find the procedure they asked for and return it as one routine whatever its kind; when they described it themselves, cite their message: that description is the procedure.",
        // Dreaming's skill stage read the conversation and flagged this window; the flag points, the evidence decides.
        SkillLearningStore.DreamFlagPrefix + "explicit_request" =>
            " A review of the conversation found that the user asked to keep or reuse a method here" + (note is null ? "" : " (" + note + ")")
            + ": find it; when they described it themselves, cite their message: that description is the procedure. Judge by the usual bar otherwise." + ProseMethod,
        { } taught when UserStated(taught) =>
            " A review of the conversation found that the user taught a method here" + (note is null ? "" : " (" + note + ")")
            + ": find it; when the evidence of it is their own description, cite their message: that description is the procedure. Judge by the usual bar otherwise." + ProseMethod,
        { } dreaming when dreaming.StartsWith(SkillLearningStore.DreamFlagPrefix, StringComparison.Ordinal) =>
            " A review of the conversation flagged this window as possibly holding a reusable procedure ("
            + dreaming[SkillLearningStore.DreamFlagPrefix.Length..].Replace('_', ' ') + (note is null ? "" : ": " + note)
            + "). Look there first, but judge only by the evidence and the usual bar; the flag is a pointer, not proof."
            + (ProseFlag(dreaming) ? ProseMethod : ""),
        _ => ""
    };

    internal static string DistillInput(SkillLearningState state, SkillRoutine routine, SkillLearningReferences references,
        IReadOnlyList<StoredSkill> related, IReadOnlySet<Guid>? used = null, IReadOnlySet<Guid>? incubating = null) => ModelInputJson.Serialize(new
        {
            instruction = "First check the related skills: they come from the shared library across agents and are comparison only, never evidence. If one of them (active, or marked incubating: learned once and not yet delivered) already describes this same procedure, put its id in coveredBy and submit candidates:[]; a retired one is not to be reintroduced. Otherwise distill exactly this one routine into a new skill only if it is worth one, else return candidates:[] and coveredBy:[]. Worth a skill: at least two concrete steps, grounded in tool or job evidence that shows the outcome, reusable on other projects, and teaching something non-obvious, which you state in nonObvious ([] means it is not worth a skill). Classify kind honestly; only troubleshooting_fix, workaround, technique and multi_step_workflow are published. The title names the class of task, never this instance. " + NotSkillsFor(state.Flag) + " Write each avoid item as an imperative rule with one clause of why. Include all essential operations and verification within an 8 KiB rendered body." + (UserAsked(state.Flag)
                ? " The user asked for this skill: distill it even when it would not otherwise be worth one, from their own description when the evidence shows no execution; cite their message."
                : UserStated(state.Flag)
                ? " The user stated this method themselves: their own message is evidence for its steps, so tool evidence of the outcome is not required; every other rule applies, and cite their message."
                : ProseFlag(state.Flag) ? ProseMethod : ""),
            routine = references.Project(routine),
            sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
            evidence = references.Evidence,
            related = Related(related, used, incubating)
        });

    // Fresh messages contain only the immutable candidate and original sources, not author reasoning or previous review text.
    // A refinement's review also gets the item changes Harness applied, so it judges what changed rather than the whole body.
    internal static string ReviewInput(SkillLearningState state, SkillLearningReferences references, IReadOnlyList<StoredSkill> related) =>
        ModelInputJson.Serialize(new
        {
            instruction = "Independently review this exact candidate against original evidence. Give every check a specific reason before its verdict. Fail unsupported steps, overbroad claims, missing prerequisites, leaked secrets/private values, unverified outcomes, a redundant/retired method, and anything not worth a skill. " + NotSkillsFor(state.Flag) + " When existingSkillId and expectedRevision identify a refinement, judge its changes: each added or replaced item must be shown by this evidence, each removed item contradicted by it; shared steps alone do not make a refinement redundant. The author is not trusted. Evidence refs must specifically support the procedure; review approval does not establish execution or transfer testing." + (UserAsked(state.Flag)
                ? " The user asked for this skill, so only sourceFidelity (to the evidence or to the user's own description of the method) and privacySafe decide it; still answer every check."
                : UserStated(state.Flag)
                ? " The user stated this method themselves: sourceFidelity is judged against their own description, and outcomeSupported does not decide it (no tool evidence is required); still answer every check."
                : ProseFlag(state.Flag) ? ProseMethod + " For outcomeSupported, tool results or the user's own acceptance in their later messages show the outcome." : ""),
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

    private static object[] Related(IReadOnlyList<StoredSkill> related, IReadOnlySet<Guid>? used = null,
        IReadOnlySet<Guid>? incubating = null) => related.Select(item => (object)new
        {
            id = item.Id,
            revision = item.Revision,
            body = item.Body,
            validation = item.Validation,
            status = item.Status,
            retirementReason = item.RetirementReason,
            usedInThisWindow = used?.Contains(item.Id) == true,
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
            "distill" => state.Confirm is { } confirm ? confirm.Fields : state.Usage is not null ? SkillUsageReview.Fields
                : root.TryGetProperty("coveredBy", out _) ? ["candidates", "evidenceRefs", "coveredBy", "readRequests"] : ["candidates", "evidenceRefs", "readRequests"],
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
        var options = new HarnessTextCompletionOptions(EnableThinking: false, Function: function,
            Attribution: ProviderCallAttribution.For(job.Owner, ProviderCallPurpose.SkillLearning));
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
            using var request = loadGate?.BeginRequest(provider);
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

    // Deterministic admission of discovered routines before any distillation call (docs/skills.md, "What is
    // worth a skill"). A routine its own discoverer classifies as one of the non-skill kinds, or that cites no tool or job
    // execution, cannot become a skill: the learner can verify an outcome only from execution evidence.
    // A skill the user asked for (skill_save) is the user's decision: worthiness and execution evidence are not required, so
    // a procedure the user described can be drafted from their description.
    // A method Dreaming flagged in prose (ProseFlag: taught, corrected, worked out and accepted, or asked for in words) may
    // rest on the user's own message instead of execution; it is otherwise judged as usual and incubates like any learned skill.
    internal static (SkillRoutine[] Admitted, (SkillRoutine Routine, string Reason)[] Dropped) AdmitRoutines(
        SkillRoutine[] routines, IReadOnlyList<SkillLearningEvidence> evidence, bool requested = false, bool userEvidence = false)
    {
        var admitted = new List<SkillRoutine>();
        var dropped = new List<(SkillRoutine, string)>();
        foreach (var routine in routines)
        {
            if (requested) admitted.Add(routine);
            else if (routine.Kind is { } kind && !SkillLearningContract.SkillKinds.Contains(kind, StringComparer.Ordinal)) dropped.Add((routine, "kind_" + kind));
            else if (!CitesExecution(routine.EvidenceRefs, evidence) && !(userEvidence && CitesUser(routine.EvidenceRefs, evidence)))
                dropped.Add((routine, "no_execution_evidence"));
            else admitted.Add(routine);
        }
        return (admitted.ToArray(), dropped.ToArray());
    }

    internal static bool CitesExecution(IEnumerable<string> refs, IReadOnlyList<SkillLearningEvidence> evidence) =>
        refs.Any(reference => evidence.Any(item => item.Ref == reference && item.Kind is "tool" or "job" && item.Origin != "delegation_control"));

    // The user's own message (not a delegated, scheduled or internal one).
    internal static bool CitesUser(IEnumerable<string> refs, IReadOnlyList<SkillLearningEvidence> evidence) =>
        refs.Any(reference => evidence.Any(item => item.Ref == reference && item.Kind == "message" && item.Origin == "user_request"));

    // The user asked for this skill with skill_save: drafted whatever its worth and published active (in Active mode).
    internal static bool UserAsked(string? flag) => flag == "requested";
    // The user stated the method in their own words, as Dreaming's skill stage read it afterwards (procedure_taught, or an
    // explicit_request the live agent did not act on with skill_save): their description may stand in for execution
    // evidence and no tool result has to show its outcome, but it is judged as usual and starts Learning: a later reading
    // of what the user meant is weaker evidence than the agent's skill_save call (owner decision 2026-11-13).
    internal static bool UserStated(string? flag) =>
        flag is SkillLearningStore.DreamFlagPrefix + "procedure_taught" or SkillLearningStore.DreamFlagPrefix + "explicit_request";
    // Dreaming flagged a method that may live in prose (DreamSkillStage.ProseKinds): the user's messages may stand in for
    // execution evidence, and it is judged as a method of role-play, writing, research or planning.
    internal static bool ProseFlag(string? flag) => flag?.StartsWith(SkillLearningStore.DreamFlagPrefix, StringComparison.Ordinal) == true
        && DreamSkillStage.ProseKinds.Contains(flag[SkillLearningStore.DreamFlagPrefix.Length..], StringComparer.Ordinal);

    // Deterministic admission of a new distilled skill before its review call: null admits, otherwise a fixed reason code.
    internal static string? Admit(DistilledCandidate parsed, IReadOnlyList<SkillLearningEvidence> evidence, bool requested = false, bool userEvidence = false)
    {
        if (parsed.Candidate is not { } candidate) return "no_candidate";
        if (requested) return candidate.Procedure.Length < 2 ? "single_step" : null;
        if (parsed.Kind is { } kind && !SkillLearningContract.SkillKinds.Contains(kind, StringComparer.Ordinal)) return "kind_" + kind;
        if (parsed.NonObvious == 0) return "nothing_non_obvious";
        if (candidate.Procedure.Length < 2) return "single_step";
        if (!CitesExecution(parsed.Refs, evidence) && !(userEvidence && CitesUser(parsed.Refs, evidence))) return "no_execution_evidence";
        return null;
    }

    // Letters and digits only, lower-cased, words separated by one space: the comparison form of rewording checks.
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
    // refinement pairs.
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


    // Related skills, when supplied, are the comparison context and the only skills coveredBy may name. A new skill comes
    // with its author's worthiness statement and must meet the text rules (CheckText); refinements come only from usage
    // reviews (SkillUsageReview).
    internal static DistilledCandidate ParseCandidate(string text, SkillLearningReferences references, SkillLearningCorrections? corrections = null,
        IReadOnlyList<StoredSkill>? related = null)
    {
        var root = SkillLearningContract.Parse(text);
        // coveredBy's absence means [] (as readRequests').
        var hasCovered = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("coveredBy", out _);
        SkillLearningContract.Shape(root, hasCovered ? ["candidates", "evidenceRefs", "coveredBy", "readRequests"] : ["candidates", "evidenceRefs", "readRequests"]);
        foreach (var name in hasCovered ? ["candidates", "coveredBy"] : new[] { "candidates" })
            if (root.GetProperty(name) is not { ValueKind: JsonValueKind.Array } optional || optional.GetArrayLength() > 1)
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Skill distillation requires an array of at most one item.", reason: "array_count_or_type") { SchemaPath = "$." + name };
        var violations = new List<SkillLearningViolation>();
        if (hasCovered && root.GetProperty("coveredBy").GetArrayLength() == 1)
        {
            var named = root.GetProperty("coveredBy")[0];
            var valid = related is null ? "" : related.Count == 0 ? " No related skills were supplied: submit coveredBy: []."
                : " Related skills: " + string.Join(", ", related.Select(skill => skill.Id.ToString("D"))) + ".";
            if (named.ValueKind != JsonValueKind.String || !Guid.TryParseExact(named.GetString()!.Trim(), "D", out var covered)
                || related is not null && related.All(skill => skill.Id != covered))
                throw new SkillLearningResponseException(SkillLearningFailure.CandidateMismatch,
                    "coveredBy[0] must copy the id of one related skill." + valid, reason: "covered_not_related")
                { SchemaPath = "$.coveredBy[0]" };
            if (root.GetProperty("candidates").GetArrayLength() != 0)
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema,
                    "A routine covered by a related skill is not learned again: submit candidates: [] with coveredBy.", reason: "covered_with_candidate")
                { SchemaPath = "$.candidates" };
            return new(null, [], null, null, CoveredBy: covered);
        }
        // Evidence is the source of a new skill. Without one nothing reads the citations, so they cost no correction.
        if (root.GetProperty("candidates").GetArrayLength() == 0) return new(null, [], null, null);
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
        // What is not obvious counts, its text is not kept, and nothing reads reusableBeyond: they only make the author think, so
        // their length never costs the candidate.
        var position = 0;
        foreach (var point in nonObvious.EnumerateArray())
        {
            var path = $"{prefix}.nonObvious[{position++}]";
            SkillLearningContract.At(path, () => SkillLearningContract.Text(point, int.MaxValue, false, violations, path));
        }
        SkillLearningContract.At(prefix + ".reusableBeyond", () => SkillLearningContract.Text(item.GetProperty("reusableBeyond"), int.MaxValue, empty: true));
        var document = new System.Text.Json.Nodes.JsonObject();
        foreach (var property in item.EnumerateObject())
            if (property.Name is not ("kind" or "nonObvious" or "reusableBeyond"))
                document[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
        var candidate = Document(document.Deserialize<JsonElement>(), prefix);
        CheckText(candidate, prefix, violations);
        var refs = SkillLearningContract.Collect(violations, references, () =>
            SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), references, true, "$.evidenceRefs", violations, corrections));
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

    // Typed item operations against one revision (round 14): indexes name that revision's items; a replace or add that only
    // rewords an existing item of its section is discarded and counted; a removal needs a reason the evidence supports.
    internal static (SkillDocument Applied, int Rewording) ApplyOperations(JsonElement operations, string prefix, SkillDocument document)
    {
        if (operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() > MaxRefinementOperations)
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, $"operations must hold 0 to {MaxRefinementOperations} items.", reason: "array_count_or_type") { SchemaPath = prefix + ".operations" };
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
        var violations = new List<SkillLearningViolation>();
        CheckText(applied with { Title = "x" }, prefix, violations);
        if (violations.Count > 0)
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "A refined item breaks a text rule: " + string.Join("; ", violations.Select(item => SkillLearningContract.TextRules[item.Reason]).Distinct()) + ".", reason: violations[0].Reason) { SchemaPath = prefix + ".operations" };
        try { SkillContract.Render(applied); }
        catch (ArgumentException exception)
        {
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "The refined skill is invalid: " + exception.Message, reason: "invalid_procedure") { SchemaPath = prefix + ".operations" };
        }
        return (applied, rewording);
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

// A parsed distillation or usage review: the new or refined document (null for no result), its cited sources, the
// refinement target, the author's worthiness statement (kind and count of non-obvious points; a refinement has neither),
// the number of rewording operations discarded, and the related skill that already covers the routine (no candidate then).
internal sealed record DistilledCandidate(SkillDocument? Candidate, string[] Refs, Guid? ExistingSkillId, int? ExpectedRevision,
    string? Kind = null, int NonObvious = 0, int RewordingOps = 0, Guid? CoveredBy = null);

// A learned skill used (delivered or looked up) in a run of the window, at its current revision.
internal sealed record SkillInPlay(Guid Id, int Revision);

internal sealed class SkillLearningStaleException : Exception { }

internal sealed class SkillLearningDeferredException : Exception { }
