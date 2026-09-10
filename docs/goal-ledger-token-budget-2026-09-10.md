# Goal ledger token budget

User requests a settings maximum defaulting to 16,384 tokens, measured with the main conversation provider, with current/max/used/free statistics and consolidation guidance in the hidden observer's system prompt. This first phase is advisory: no token-budget rejection, truncation, extra summarizer or correction loop. Existing independent byte/context safety limits remain unchanged.

Implementation:
- Durable runtime setting `goalLedgerMaxTokens`, default 16384, validated 1..131072. Settings UI/API round-trip it; older clients omitting it preserve the current value under revision CAS.
- Measure the rendered injected projection, not the canonical JSON or historical revisions. Use the same transient user-prefix projection as main inference. Count the canonical user message with and without the ledger using the main provider's plain-prompt tokenizer; the difference excludes shared template overhead. This is a tokenizer-measured injection delta for that user message, not a remeasurement of the entire conversation or a character estimate.
- Active/terminal run observations use that run's immutable provider/model/configuration snapshot. Background observations use the conversation's selected provider/model. Never substitute the hidden goal provider's tokenizer.
- A per-observation meter retains only the last result and user baseline, reusing them through context expansion/unchanged projections. No process-wide cache or generation calls. New projection requires one token count after the user baseline; changed user requires two. Counting has a ten-second ceiling (or shorter provider timeout), bounded by observation cancellation; a failed count is not retried within the observation.
- Unsupported/disabled/unavailable main counting is explicitly unknown in the goal prompt, preserving the maximum and concise-management guidance. Count failures log provider ID/failure type without payloads or secrets. They do not disable otherwise valid goal analysis. External cancellation remains cancellation.
- Prompt version 12 instructs increasingly deliberate consolidation as usage approaches 100%, reduction above budget, and preservation of essential outcomes/requirements/evidence. Negative free percentage truthfully exposes over-budget state. Statistics describe the prior projection, not uncounted proposed output.
- Reserve 512 bytes for bounded numeric telemetry in observer evidence selection so dynamic instructions cannot overfill its byte envelope.

Verification: unit tests cover exact projection inputs, selected provider identity, baseline/result reuse, changed user, percentages including overage, unavailable counts, no retries after failure and cancellation. PostgreSQL coverage checks selected-model vs run-snapshot resolution, owner/conversation isolation, canonical user capture, settings migration/persistence; existing observer/goal tests cover integration. Final commands/results below.

No live ledger mutation, provider inference, commit, push or deployment is part of this work. Prior dirty prompt, message-usage and timer changes are preserved.

Final validation:
- `dotnet build tests/Harness.Server.Tests --no-restore`: passed, zero warnings/errors.
- `scripts/with-kubernetes-test-postgres dotnet run --project tests/Harness.Server.Tests --no-build -- --filter-class '*GoalLedger*' '*PersistentGoal*' '*GoalProjection*' '*RuntimeSettingsTests' '*RuntimeSettingsEndpointTests'`: 214 passed, zero failed/skipped, 24.099 seconds; isolated PostgreSQL only, sequential test processes.
- `npm test` / `npm run build` in web: 316 tests passed; build passed.
- `dotnet format whitespace Harness.slnx --no-restore --verify-no-changes --include` all changed C# files: passed.
- `git diff --check`: passed.

Full logs: `docs/evidence/goal-ledger-token-budget-2026-09-10/`. All scoped work complete. No live inference or model-behavior improvement claim: actual consolidation quality remains to be observed after deployment.
