# Goal progress prompt refinement

User requests concise, evolving progress: retain distinct useful findings, then consolidate them when newer established state supersedes the need for separate entries. Preserve goal granularity, requirements, uncertainty and incomplete verification. No fixed entry cap or separate summarization worker.

Reviewed complete observer SystemPrompt, generated operation instructions/submission schema, prompt payload, context expansion, detail mutation and projection contracts. Missing policy was progress curation: old prompt prohibited per-command goals but did not discourage per-command progress. revise_detail replaces evidenceRefs, so consolidation must retain supporting evidence or request it through existing need_context. Existing revision/retraction and historical persistence already supply the mechanism.

Implementation: prompt version 11 adds one focused paragraph; schema and runtime behavior unchanged. Consolidate only same-goal progress in one proposal, preserve independent findings and protected requirement/detail kinds, distinguish implementation from verification, avoid cosmetic rewrites and arbitrary count limits. Existing scope/authorization/lifecycle/evidence instructions are retained.

Verification: added a regression exercising a single revision/retraction proposal, stable goal/detail identities, replacement evidence references, independent progress, preserved constraint/acceptance/blocker details, current projection filtering and immutable prior state. The first run exposed a duplicate evidenceRefs key in the new test setup; corrected the fixture, with no production contract change. Final build and focused goal-suite results are recorded in the evidence directory below. Whitespace verification and git diff checks also run.

Commands (repository root):
- `dotnet build tests/Harness.Server.Tests --no-restore`
- `scripts/with-kubernetes-test-postgres dotnet run --project tests/Harness.Server.Tests --no-build -- --filter-class '*GoalLedger*' '*PersistentGoal*'`
- `dotnet format whitespace Harness.slnx --no-restore --verify-no-changes --include src/Harness.Server/GoalLedgerObserver.cs tests/Harness.Server.Tests/PersistentGoalLedgerTests.cs`
- `git diff --check`

Evidence: `docs/evidence/goal-progress-prompt-2026-09-10/`. PostgreSQL checks used the isolated test database, sequentially. No live inference evaluation was run: these checks establish contract compatibility, not reliable model compliance. Observe actual consolidation and retained distinctions after deployment; no model-quality or token-saving measurements are claimed. No live ledger mutation, configuration change or deployment was performed. The policy runs inside existing observations; it adds no worker or mandatory model call, although necessary historical evidence can use the existing context-expansion round.

Final results: build succeeded with zero warnings/errors; all 180 focused goal tests passed (22.316 seconds); whitespace verification and diff checks passed. Changes remain uncommitted and undeployed.
