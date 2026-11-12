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
    OwnerWorkFence? ownerWork = null) : BackgroundService
{
    // Every top-level parameter has one JSON type: XML tool-call providers (TensorFold 0.6.1's Qwen
    // parameter decoder) convert parameter text to JSON only for a single non-string type and pass
    // unions or nullable type lists through as raw strings. Optional values are therefore 0..1 arrays.
    internal static readonly HarnessFunctionDefinition DistillationFunction = SkillLearningContract.Function("submit_skill_candidate",
        "Submit one complete reusable procedure grounded in the supplied evidence as the only candidates item, or candidates:[] when unsupported or already covered. For a supported refinement, put existingSkillId and expectedRevision copied from related skills in the only refinement item; for a new skill use refinement:[]. Harness validates, renders and versions the candidate before publication.", $$"""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "candidates": {
              "type": "array",
              "minItems": 0,
              "maxItems": 1,
              "description": "[] when unsupported, already covered, redundant, unsafe or dependent on missing evidence; otherwise exactly one complete document within 8 KiB when rendered. All text must be nonblank, without outer whitespace or NUL characters.",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "title": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": {{SkillContract.MaximumTitleCharacters}}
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
                    "items": {
                      "type": "string",
                      "minLength": 1,
                      "maxLength": {{SkillContract.MaximumItemCharacters}}
                    },
                    "minItems": 0,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  },
                  "procedure": {
                    "type": "array",
                    "items": {
                      "type": "string",
                      "minLength": 1,
                      "maxLength": {{SkillContract.MaximumItemCharacters}}
                    },
                    "minItems": 1,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  },
                  "avoid": {
                    "type": "array",
                    "items": {
                      "type": "string",
                      "minLength": 1,
                      "maxLength": {{SkillContract.MaximumItemCharacters}}
                    },
                    "minItems": 0,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  },
                  "verify": {
                    "type": "array",
                    "items": {
                      "type": "string",
                      "minLength": 1,
                      "maxLength": {{SkillContract.MaximumItemCharacters}}
                    },
                    "minItems": 1,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  },
                  "capabilityRequirements": {
                    "type": "array",
                    "items": {
                      "type": "string",
                      "minLength": 1,
                      "maxLength": {{SkillContract.MaximumItemCharacters}}
                    },
                    "minItems": 0,
                    "maxItems": {{SkillContract.MaximumSectionItems}}
                  }
                },
                "required": [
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
              "description": "[] for a new skill. For a supported refinement, one item copying id and revision from related skills.",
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
                  }
                },
                "required": [
                  "existingSkillId",
                  "expectedRevision"
                ]
              }
            },
            "readRequests": {{SkillLearningContract.ReadRequestsSchema}}
          },
          "required": [
            "candidates",
            "evidenceRefs",
            "refinement",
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
                        var submission = await CompleteAsync(job, provider, references, DiscoveryInput(job.State, references), SkillLearningContract.DiscoveryFunction,
                            (output, corrections) => SkillLearningContract.Discovery(output, references, corrections), authority);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        var discovery = submission.Value!;
                        var admitted = AdmitRoutines(discovery.Routines, references.Evidence);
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
                        var related = await catalog.SearchForLearningAsync(job.Owner, job.Agent, routine.Operation, authority);
                        var source = DistillInput(job.State, routine, references, related);
                        var submission = await CompleteAsync(job, provider, references, source, DistillationFunction,
                            (output, corrections) => ParseCandidate(output, references, corrections, related), authority);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        var parsed = submission.Value;
                        if (Admit(parsed, related, references.Evidence) is { } dropped)
                        {
                            if (parsed.Candidate is not null && logger.IsEnabled(LogLevel.Information))
                                logger.LogInformation("Skill learning job {JobId} dropped its candidate ({Reason}); refinement of {SkillId} revision {Revision}.",
                                    job.Id, dropped, parsed.ExistingSkillId, parsed.ExpectedRevision);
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

    internal static string DiscoveryInput(SkillLearningState state, SkillLearningReferences references) => ModelInputJson.Serialize(new
    {
        // Measured on gemma4-26b-a4b (review/feature-audit-20261111/skills-r13.md): role-play and chat windows no longer
        // yield routines, a procedural window keeps its routines.
        instruction = "Discover up to four independently useful routines: reusable methods a future agent would otherwise have to rediscover, because the work needed investigation, correction, troubleshooting or a non-obvious technique and the evidence shows its outcome. These are not routines: casual conversation, greetings, role-play, persona, tone or storytelling replies, opinions, answers from general knowledge, and a single tool request that simply worked as asked (such as playing a requested song or running one search). When the evidence holds none, return routines:[] and unresolved:[]. Carry up to four concise unresolved needs only for a promising procedure whose essential steps or outcome evidence are still missing, never for the meaning or intent of a chat message; do not manufacture closure. If more independent routines exist than fit, set capacityExceeded instead of silently omitting them.",
        sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
        unresolved = state.Unresolved.Select(references.Project).ToArray(),
        evidence = references.Evidence
    });

    internal static string DistillInput(SkillLearningState state, SkillRoutine routine, SkillLearningReferences references,
        IReadOnlyList<StoredSkill> related) => ModelInputJson.Serialize(new
        {
            instruction = "Distill exactly this one routine into a complete reusable procedure. Return candidates:[] if unsupported, already covered, redundant, unsafe, or dependent on missing evidence. Related skills come from the shared library across agents; they are comparison only, never evidence. Do not reintroduce a retired method or make a cosmetic variant. For a genuine supported refinement, supply one refinement item with existingSkillId and expectedRevision copied from related skills; for a new method use refinement:[]. Include all essential operations and verification within an 8 KiB rendered body.",
            routine = references.Project(routine),
            sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
            evidence = references.Evidence,
            related = Related(related)
        });

    // Fresh messages contain only the immutable candidate and original sources, not author reasoning or previous review text.
    internal static string ReviewInput(SkillLearningState state, SkillLearningReferences references, IReadOnlyList<StoredSkill> related) =>
        ModelInputJson.Serialize(new
        {
            instruction = "Independently review this exact candidate against original evidence. Reject unsupported steps, overbroad claims, missing prerequisites, leaked secrets/private values, unverified outcomes, or a redundant/retired method. When existingSkillId and expectedRevision identify a refinement, assess its evidence-supported improvement over that revision; shared steps alone do not make a refinement redundant. The author is not trusted. Evidence refs must specifically support the procedure; review approval does not establish execution or transfer testing.",
            candidate = state.Candidate,
            existingSkillId = state.ExistingSkillId,
            expectedRevision = state.ExpectedRevision,
            sourceReadsRemaining = SkillLearningContract.ReadsRemaining(state),
            evidence = references.Evidence,
            related = Related(related)
        });

    private static object[] Related(IReadOnlyList<StoredSkill> related) => related.Select(item => (object)new
    {
        id = item.Id,
        revision = item.Revision,
        body = item.Body,
        validation = item.Validation,
        status = item.Status,
        retirementReason = item.RetirementReason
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
            "distill" => ["candidates", "evidenceRefs", "refinement", "readRequests"],
            "review" => ["approved", "sourceFidelity", "outcomeSupported", "privacySafe", "boundedApplicability", "evidenceRefs", "issues", "readRequests"],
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

    // Deterministic admission of discovered routines before any distillation call.
    internal static (SkillRoutine[] Admitted, (SkillRoutine Routine, string Reason)[] Dropped) AdmitRoutines(
        SkillRoutine[] routines, IReadOnlyList<SkillLearningEvidence> evidence) => (routines, []);

    // Deterministic admission of a distilled candidate before its review call: null admits, otherwise a fixed reason code.
    // A refinement that only renames, resummarises or re-cases its revision teaches nothing (33 of 129 production
    // refinements): it ends like an unsupported routine, without a review call or revision.
    internal static string? Admit((SkillDocument? Candidate, string[] Refs, Guid? ExistingSkillId, int? ExpectedRevision) parsed,
        IReadOnlyList<StoredSkill> related, IReadOnlyList<SkillLearningEvidence> evidence)
    {
        if (parsed.Candidate is null) return "no_candidate";
        if (parsed.ExistingSkillId is { } target && AddsNothing(parsed.Candidate, related.First(item => item.Id == target).Document))
            return "adds_nothing";
        return null;
    }

    // Equal when every part an agent acts on (use-when condition, prerequisites, steps, pitfalls, verification, capability
    // requirements) is the same, section by section, after letter case and punctuation are set aside; title and summary
    // are labels.
    internal static bool AddsNothing(SkillDocument candidate, SkillDocument current)
    {
        static string[][] Procedural(SkillDocument document) => [[document.UseWhen], document.Requires, document.Procedure,
            document.Avoid, document.Verify, document.CapabilityRequirements];
        static string Normal(string text)
        {
            var builder = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes())
            {
                if (Rune.IsLetterOrDigit(rune)) builder.Append(Rune.ToLowerInvariant(rune));
                else if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
            }
            return builder.ToString().TrimEnd();
        }
        return Procedural(candidate).Zip(Procedural(current))
            .All(section => section.First.Select(Normal).SequenceEqual(section.Second.Select(Normal)));
    }

    // Related skills, when supplied, are the only refinement targets: a refinement must name one of them at its current
    // revision. Each refinement rejection names its field and the valid pairs, which are the ids and revisions the
    // model was given, so a correction can copy one or choose refinement: [] for a new skill.
    internal static (SkillDocument? Candidate, string[] Refs, Guid? ExistingSkillId, int? ExpectedRevision) ParseCandidate(string text,
        SkillLearningReferences references, SkillLearningCorrections? corrections = null, IReadOnlyList<StoredSkill>? related = null)
    {
        var root = SkillLearningContract.Parse(text);
        SkillLearningContract.Shape(root, "candidates", "evidenceRefs", "refinement", "readRequests");
        foreach (var name in new[] { "candidates", "refinement" })
            if (root.GetProperty(name) is not { ValueKind: JsonValueKind.Array } optional || optional.GetArrayLength() > 1)
                throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Skill distillation requires an array of at most one item.", reason: "array_count_or_type") { SchemaPath = "$." + name };
        Guid? existing = null;
        int? revision = null;
        if (root.GetProperty("refinement").GetArrayLength() == 1)
        {
            var refinement = root.GetProperty("refinement")[0];
            SkillLearningContract.At("$.refinement[0]", () => { SkillLearningContract.Shape(refinement, "existingSkillId", "expectedRevision"); return true; });
            var targets = related is null ? null : related.Count == 0
                ? " No related skills were supplied, so no refinement is possible: submit refinement: []."
                : " Related skills: " + string.Join("; ", related.Select(item => $"existingSkillId {item.Id:D}, expectedRevision {item.Revision}")) + ".";
            SkillLearningResponseException Mismatch(string field, string reason) => new(SkillLearningFailure.CandidateMismatch,
                "refinement[0] must copy existingSkillId and expectedRevision exactly from one related skill; for a new skill submit refinement: [] instead of an item with an empty or invented identity." + targets,
                reason: reason)
            { SchemaPath = "$.refinement[0]" + field };
            var identity = refinement.GetProperty("existingSkillId");
            var expected = refinement.GetProperty("expectedRevision");
            if (identity.ValueKind != JsonValueKind.String
                || !Guid.TryParseExact(SkillLearningContract.At("$.refinement[0].existingSkillId", () =>
                    SkillLearningContract.Text(identity, SkillLearningContract.MaxResponseBytes, empty: true)).Trim(), "D", out var id))
                throw Mismatch(".existingSkillId", "refinement_identity");
            if (expected.ValueKind != JsonValueKind.Number || !expected.TryGetInt32(out var number) || number <= 0)
                throw Mismatch(".expectedRevision", "refinement_revision");
            if (related is not null && !related.Any(item => item.Id == id && item.Revision == number))
                throw Mismatch("", "refinement_not_related");
            existing = id; revision = number;
        }
        var violations = new List<SkillLearningViolation>();
        string[] Cited(bool required) => SkillLearningContract.Collect(violations, references, () =>
            SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), references, required, "$.evidenceRefs", violations, corrections));
        if (root.GetProperty("candidates").GetArrayLength() == 0)
        {
            Cited(false);
            return (null, [], null, null);
        }
        const string prefix = "$.candidates[0]";
        var document = root.GetProperty("candidates")[0];
        SkillLearningContract.At(prefix, () => { SkillLearningContract.Shape(document, "title", "summary", "useWhen", "requires", "procedure", "avoid", "verify", "capabilityRequirements"); return true; });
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
        return (candidate, Cited(true), existing, revision);
    }
}

internal sealed class SkillLearningStaleException : Exception { }

internal sealed class SkillLearningDeferredException : Exception { }
