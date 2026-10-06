using System.Text;
using System.Text.Json;
using Npgsql;

internal sealed class SkillLearningWorker(
    SkillLearningStore store,
    SkillStore catalog,
    IProviderRegistryReader providers,
    ProviderAdapterCatalog adapters,
    DatabaseInitializationReadiness databaseReadiness,
    RuntimeRecoveryReadiness runtimeReadiness,
    SkillProviderActivity activity,
    ILogger<SkillLearningWorker> logger,
    IRuntimeSettingsAccessor? runtimeSettings = null) : BackgroundService
{
    internal static readonly HarnessFunctionDefinition DistillationFunction = SkillLearningContract.Function("submit_skill_candidate",
        "Submit one complete reusable procedure grounded in the supplied evidence, or candidate:null when unsupported or already covered. For a supported refinement, copy existingSkillId and expectedRevision from related skills; for a new skill both are null. Harness validates, renders and versions the candidate before publication.", $$"""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "candidate": {
              "anyOf": [
                {
                  "type": "null"
                },
                {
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
              ],
              "description": "Complete document within 8 KiB when rendered. All text must be nonblank, without outer whitespace or NUL characters."
            },
            "evidenceRefs": {
              "type": "array",
              "description": "Distinct exact values copied from supplied evidence[].Ref, never IDs inside Content.",
              "maxItems": 32,
              "items": {
                "type": "string"
              }
            },
            "existingSkillId": {
              "type": [
                "string",
                "null"
              ]
            },
            "expectedRevision": {
              "type": [
                "integer",
                "null"
              ],
              "minimum": 1
            },
            "readRequests": {
              "type": "array",
              "maxItems": 2,
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "sourceRef": {
                    "type": "string",
                    "description": "Exact source UUID of a supplied fragment."
                  },
                  "offset": {
                    "type": "integer",
                    "minimum": 8192,
                    "description": "Unicode character offset into that source, outside already supplied content."
                  }
                },
                "required": [
                  "sourceRef",
                  "offset"
                ]
              }
            }
          },
          "required": [
            "candidate",
            "evidenceRefs",
            "existingSkillId",
            "expectedRevision",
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
        var selection = await store.SelectAsync(token);
        var job = selection.Job;
        if (job is null) return selection.MadeProgress;
        try
        {
            if (job.Stage == "publish")
            {
                await store.PublishAsync(job, token);
                return true;
            }
            var provider = await providers.GetDefaultSkillLearningAsync(job.Owner, token);
            if (provider is null || !provider.Enabled
                || !adapters.TryResolveCapability<IProviderPromptMetricsCapability>(provider.Type, out _)
                || !adapters.TryResolveCapability<IProviderTextCompletionCapability>(provider.Type, out _)
                || !adapters.TryResolveCapability<IProviderFunctionSubmissionCapability>(provider.Type, out _))
            {
                await store.FailAsync(job, "provider_unavailable", false, token);
                return true;
            }
            using var admission = activity.TryBeginLearning(provider);
            if (admission is null) { await store.DeferAsync(job, token); return true; }
            var evidence = await store.LoadEvidenceAsync(job, token);
            if (evidence is null)
            {
                await store.SaveAsync(job, "stale", job.State with { Candidate = null, Routines = [], Unresolved = [] }, token);
                return true;
            }
            switch (job.Stage)
            {
                case "discovery":
                    {
                        var source = ModelInputJson.Serialize(new
                        {
                            instruction = "Discover up to four independently useful routines. Return no routines if none are established. Carry up to four concise unresolved evidence needs for later new evidence; do not manufacture closure. If more independent routines exist than fit, set capacityExceeded instead of silently omitting them.",
                            unresolved = job.State.Unresolved,
                            evidence
                        });
                        var submission = await CompleteAsync(job, provider, source, SkillLearningContract.DiscoveryFunction,
                            output => SkillLearningContract.Discovery(output, evidence), token);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        var discovery = submission.Value!;
                        var state = job.State with { Routines = discovery.Routines, Unresolved = discovery.Unresolved };
                        await store.SaveAsync(job, discovery.Routines.Length == 0 ? "done" : "distill", state, token);
                        break;
                    }
                case "distill":
                    {
                        var routine = job.State.Routines[job.State.RoutineIndex];
                        var related = await catalog.SearchForLearningAsync(job.Owner, job.Agent, routine.Operation, token);
                        var source = ModelInputJson.Serialize(new
                        {
                            instruction = "Distill exactly this one routine into a complete reusable procedure. Return candidate:null if unsupported, already covered, redundant, unsafe, or dependent on missing evidence. Related skills come from the shared library across agents; they are comparison only, never evidence. Do not reintroduce a retired method or make a cosmetic variant. For a genuine supported refinement, supply existingSkillId and expectedRevision copied from related skills; for a new method both fields are null. Include all essential operations and verification within an 8 KiB rendered body.",
                            routine,
                            evidence,
                            related = related.Select(item => new
                            {
                                id = item.Id,
                                revision = item.Revision,
                                body = item.Body,
                                validation = item.Validation,
                                status = item.Status,
                                retirementReason = item.RetirementReason
                            })
                        });
                        var submission = await CompleteAsync(job, provider, source, DistillationFunction, output =>
                        {
                            var candidate = ParseCandidate(output, evidence);
                            if (candidate.ExistingSkillId is { } existing && !related.Any(s => s.Id == existing && s.Revision == candidate.ExpectedRevision))
                                throw new SkillLearningResponseException(SkillLearningFailure.CandidateMismatch, "Skill refinement did not match a supplied current revision.");
                            return candidate;
                        }, token);
                        if (await SaveExpansionAsync(job, submission.Expansion, token)) break;
                        var parsed = submission.Value;
                        if (parsed.Candidate is null)
                        {
                            var next = SkillLearningStore.NextRoutine(job.State);
                            await store.SaveAsync(job, next.Stage, next.State, token);
                        }
                        else await store.SaveAsync(job, "review", job.State with
                        { Candidate = parsed.Candidate, CandidateEvidence = parsed.Refs, ExistingSkillId = parsed.ExistingSkillId, ExpectedRevision = parsed.ExpectedRevision }, token);
                        break;
                    }
                case "review":
                    {
                        var related = await catalog.SearchForLearningAsync(job.Owner, job.Agent, job.State.Candidate!.Title, token);
                        // A refined title can stop matching its predecessor; review still needs the exact comparison revision.
                        if (job.State.ExistingSkillId is { } target && !related.Any(item => item.Id == target && item.Revision == job.State.ExpectedRevision))
                        {
                            var previous = await catalog.GetRevisionAsync(job.Owner, job.Agent, target, job.State.ExpectedRevision!.Value, token)
                                ?? throw new SkillLearningResponseException(SkillLearningFailure.CandidateMismatch, "Skill refinement comparison revision is no longer available.");
                            related = related.Prepend(previous).Take(3).ToArray();
                        }
                        // Fresh messages contain only the immutable candidate and original sources, not author reasoning or previous review text.
                        var reviewToken = Guid.NewGuid();
                        var source = ModelInputJson.Serialize(new
                        {
                            instruction = "Independently review this exact candidate against original evidence. Reject unsupported steps, overbroad claims, missing prerequisites, leaked secrets/private values, unverified outcomes, or a redundant/retired method. When existingSkillId and expectedRevision identify a refinement, assess its evidence-supported improvement over that revision; shared steps alone do not make a refinement redundant. The author is not trusted. Evidence refs must specifically support the procedure; review approval does not establish execution or transfer testing.",
                            workToken = reviewToken.ToString("D"),
                            candidate = job.State.Candidate,
                            existingSkillId = job.State.ExistingSkillId,
                            expectedRevision = job.State.ExpectedRevision,
                            evidence,
                            related = related.Select(item => new
                            {
                                id = item.Id,
                                revision = item.Revision,
                                body = item.Body,
                                validation = item.Validation,
                                status = item.Status,
                                retirementReason = item.RetirementReason
                            })
                        });
                        var submission = await CompleteAsync(job, provider, source, SkillLearningContract.ReviewFunction, output =>
                        {
                            var approved = SkillLearningContract.Review(output, reviewToken, evidence);
                            var refs = approved ? SkillLearningContract.Refs(SkillLearningContract.Parse(output).GetProperty("evidenceRefs"), evidence, true) : [];
                            return (Approved: approved, Refs: refs);
                        }, token);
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
        catch (SkillLearningStaleException) { return true; }
        catch (SkillLearningDeferredException) { return true; }
        catch (NpgsqlException) { throw; }
        catch (Exception exception) when (exception is ProviderProtocolException or ProviderContextUnavailableException
            or ProviderUnavailableException or OperationCanceledException or HttpRequestException or ArgumentException)
        {
            var retry = exception is HttpRequestException or OperationCanceledException;
            var category = exception switch
            {
                ProviderContextUnavailableException => "capacity_unavailable",
                SkillLearningResponseException response => response.Diagnostic(job.Stage),
                ProviderFunctionSubmissionException submission => "invalid_response:" + submission.FailureCategory,
                ArgumentException => "invalid_response:invalid_procedure",
                ProviderProtocolException => "invalid_response:provider_protocol",
                OperationCanceledException => "provider_timeout",
                HttpRequestException => "provider_transport",
                _ => "provider_unavailable"
            };
            await store.FailAsync(job, category, retry, token);
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Skill learning job {JobId} at stage {Stage} held with category {Category}.", job.Id, job.Stage, category);
            return true;
        }
    }

    private static SkillLearningState? ReadExpansion(SkillLearningJob job, string output)
    {
        var root = SkillLearningContract.Parse(output);
        string[] fields = job.Stage switch
        {
            "discovery" => ["routines", "unresolved", "capacityExceeded", "readRequests"],
            "distill" => ["candidate", "evidenceRefs", "existingSkillId", "expectedRevision", "readRequests"],
            "review" => ["workToken", "approved", "sourceFidelity", "outcomeSupported", "privacySafe", "boundedApplicability", "evidenceRefs", "issues", "readRequests"],
            _ => throw new InvalidOperationException("This stage cannot expand source evidence.")
        };
        SkillLearningContract.Shape(root, fields);
        return SkillLearningContract.Expand(output, job.State);
    }

    private async Task<bool> SaveExpansionAsync(SkillLearningJob job, SkillLearningState? expanded, CancellationToken token)
    {
        if (expanded is null) return false;
        await store.SaveAsync(job, job.Stage, expanded, token);
        return true;
    }

    private async Task<(T Value, SkillLearningState? Expansion)> CompleteAsync<T>(SkillLearningJob job, ProviderConfig provider,
        string source, HarnessFunctionDefinition function, Func<string, T> validate, CancellationToken token)
    {
        if (Encoding.UTF8.GetByteCount(source) > SkillLearningContract.MaxInputBytes + 32768)
            throw new ProviderContextUnavailableException("Skill learning prompt exceeded its byte limit.");
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.Instruction(SkillLearningContract.SystemPrompt), HarnessMessage.User(source)];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(provider.RequestTimeout);
        for (var attempt = job.Attempts; ; attempt++)
        {
            timeout.Token.ThrowIfCancellationRequested();
            HarnessToolCall? receivedCall = null;
            T value = default!;
            SkillLearningState? expansion = null;
            try
            {
                await CompleteCallAsync(job, provider, messages, function, result =>
                {
                    receivedCall = result.FunctionCall;
                    expansion = ReadExpansion(job, result.Content);
                    if (expansion is null) value = validate(result.Content);
                }, timeout.Token, token);
                return (value, expansion);
            }
            catch (Exception rejected) when (attempt + 1 < SkillLearningContract.MaxAttempts
                && (rejected is SkillLearningResponseException correctable && IsCorrectable(correctable) && receivedCall is not null
                    || rejected is ProviderFunctionSubmissionException { ReceivedCalls.Count: > 0, FinishReason: not HarnessFinishReason.OutputLimit, FailureCategory: "multiple_calls" or "unexpected_call" }))
            {
                var calls = rejected is ProviderFunctionSubmissionException submission ? submission.ReceivedCalls : [receivedCall!];
                var response = rejected as SkillLearningResponseException;
                var error = JsonSerializer.Serialize(new
                {
                    status = "error",
                    code = response?.Category ?? "invalid_function_submission",
                    function = function.Name,
                    path = response?.SchemaPath ?? "$",
                    reason = response?.Message ?? "The provider returned an invalid function submission: " + ((ProviderFunctionSubmissionException)rejected).FailureCategory,
                    correctiveAction = $"The submission was not accepted and no learning state was changed. Call {function.Name} exactly once with a corrected complete result for this stage using the same original evidence. Fix the indicated field, honor all schema bounds, and preserve supported procedure details. Do not invent evidence or remove necessary steps merely to fit."
                });
                messages = PrivateToolFeedback.Append(messages, calls, error);
                if (HarnessTranscript.MeasureUtf8(messages) > SkillLearningContract.MaxInputBytes + 32768L)
                    throw new ProviderContextUnavailableException("Skill learning correction exceeded its unchanged prompt byte limit.");
            }
        }
    }

    private static bool IsCorrectable(SkillLearningResponseException exception) => exception.Failure is
        SkillLearningFailure.InvalidJson or SkillLearningFailure.InvalidSchema or SkillLearningFailure.InvalidEvidence
        or SkillLearningFailure.CandidateMismatch;

    private async Task CompleteCallAsync(SkillLearningJob job, ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages, HarnessFunctionDefinition function, Action<HarnessTextCompletion> validate, CancellationToken deadline, CancellationToken token)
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
                throw new ProviderContextUnavailableException("Skill learner requires known compatible context capability.");
            var input = ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPlainPromptTokensAsync(provider, messages, options, deadline));
            if ((long)input + SkillLearningContract.CompletionTokens > maximum)
                throw new ProviderContextUnavailableException("Skill learning prompt leaves insufficient completion reserve.");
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
            validate(result);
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
                    await store.RecordCallAsync(callId, usage, success, accounting.Token);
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

    internal static (SkillDocument? Candidate, string[] Refs, Guid? ExistingSkillId, int? ExpectedRevision) ParseCandidate(string text, IReadOnlyList<SkillLearningEvidence> evidence)
    {
        var root = SkillLearningContract.Parse(text);
        SkillLearningContract.Shape(root, "candidate", "evidenceRefs", "existingSkillId", "expectedRevision", "readRequests");
        Guid? existing = null;
        int? revision = null;
        var identity = root.GetProperty("existingSkillId");
        var expected = root.GetProperty("expectedRevision");
        if (identity.ValueKind != JsonValueKind.Null || expected.ValueKind != JsonValueKind.Null)
        {
            if (identity.ValueKind != JsonValueKind.String || !Guid.TryParseExact(SkillLearningContract.Text(identity, 36), "D", out var id)
                || expected.ValueKind != JsonValueKind.Number || !expected.TryGetInt32(out var number) || number <= 0)
                throw new SkillLearningResponseException(SkillLearningFailure.CandidateMismatch, "Skill refinement identity must be a supplied skill and positive revision pair.");
            existing = id; revision = number;
        }
        var document = root.GetProperty("candidate");
        if (document.ValueKind == JsonValueKind.Null)
        {
            SkillLearningContract.At("$.evidenceRefs", () => SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), evidence, false));
            return (null, [], null, null);
        }
        SkillLearningContract.At("$.candidate", () => { SkillLearningContract.Shape(document, "title", "summary", "useWhen", "requires", "procedure", "avoid", "verify", "capabilityRequirements"); return true; });
        SkillDocument candidate;
        try { candidate = document.Deserialize<SkillDocument>(SkillContract.Json)!; }
        catch (JsonException exception)
        {
            var path = "$.candidate";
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
            throw new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Skill learner returned an invalid procedure.", reason: "invalid_procedure")
            { SchemaPath = "$.candidate" + (exception.ParamName is { } path ? path[1..] : "") };
        }
        return (candidate, SkillLearningContract.At("$.evidenceRefs", () => SkillLearningContract.Refs(root.GetProperty("evidenceRefs"), evidence, true)), existing, revision);
    }
}

internal sealed class SkillLearningStaleException : Exception { }

internal sealed class SkillLearningDeferredException : Exception { }
