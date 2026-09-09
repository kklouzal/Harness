# R3 approved remediation work

Baseline: `404effc`. Approval: interactive exit receipts, stale/failed skill status, bounded diagnostic classification, and one-shot teardown races. Other R3 proposals remain pending. No deployment, provider configuration changes, or live model experiments are authorized by this approval.

## Invariants and work

- Interactive tool-operation success must preserve the actual nullable process exit code. Implemented; nullable and nonzero terminated receipts covered in backend and UI tests.
- Stale skill work is invalidated, not retryable failure. API, UI, and retry behavior must agree. Implemented; focused validation passed.
- Capacity decline is distinct from malformed arguments. Diagnostics must be bounded and contain schema-owned descriptions, never arbitrary model values or keys. Strict validation and holds remain. Implemented; focused validation passed.
- One-shot teardown must close observation admission and settle admitted work before deletion, preserving waiting/resumable exceptions and existing ephemeral-history semantics. Implemented; focused validation passed.
- Inspect native tool isolation without changing configuration. Source disables shell/unified exec on start and resume. The audited nonexistent callable is assistant-reported, not an authoritative tool receipt; it does not prove tools leaked. Existing request-contract tests will be checked.

## Verification evidence

- Initial build overlapped unfinished API/test edits and failed on the temporarily missing `SkillLearningStatus.Stale` member. This is not final verification; rebuild after coherent edits complete.
- No live provider calls, production data mutations, commits, pushes, container rebuilds, or deployments performed. Local validation builds are recorded below.

## Completion gates

Review integrated diffs and callers; build; focused regression tests with isolated PostgreSQL where required; frontend tests/build and relevant browser checks; final diff validation. Record actual results and remaining limits here.

## Integrated review

- Native isolation inspection: `CodexAppServerRuntime.IsolatedThreadConfig` disables `features.shell_tool` and `features.unified_exec` on both thread start and resume. `ProviderTurnExecutors` registers Harness dynamic tools. A nonexistent property reference in generated code does not demonstrate provider-tool leakage. The audit preserves assistant narrative, not an authoritative failed invocation/catalog receipt. Actual model-visible catalog verification remains pending under proposal 10.
- Goal context rejection now distinguishes already-supplied references, unavailable references at the permitted frontier, and a query yielding no additional context. It does not expose requested strings or infer whether a reference exists in another scope. More specific expired-evidence handling belongs to the unapproved retention proposal.
- One-shot database test proves an observer actually waits on the conversation lock using `pg_blocking_pids`; terminal persistence then closes its admission. Already-admitted work blocks deletion until settled, but failed/dirty work does not. Startup recovery already fails abandoned pending attempts before workers become ready (`RunWorker.FailInterruptedRunsAsync`), with existing integration coverage.
- Scheduler candidate selection and next-wake calculation exclude pending observation ownership to prevent tight polling. Goal pending-worker selection excludes cleanup-eligible one-shots.
- Shared skill-document validation remains independent of the learning envelope. Learning diagnostics map only schema-owned fields/bounded indices. No additional inference stage or retry was added.

## Results so far

- Local solution build: zero warnings/errors.
- Cron/goal focused suite: 138 passed, zero skipped, including real blocked admission and goal diagnostic cases.
- Skill focused suite: 59 passed against isolated PostgreSQL; final combined suite also covers the final retained-source assertion and failure-only formatting change.
- Frontend: 280 tests passed; production build passed.
- Skills browser smoke passed using available cached Chromium. The default Playwright executable was absent; no browser install or live application mutation was needed.
- Format check identified two indentation-only issues; corrected. Final format and combined isolated-PostgreSQL suite passed; see final results below.

## Full-suite finding and correction

The first combined run completed with 2,192 passing tests, one failure, and two opt-in live-inference skips. `InteractiveExecKeepsCursorInternalAcrossProviderTurns` exposed existing database constraints requiring a nonnull zero exit code for all successful tool receipts. The application correctly retained null, but persistence rejected it and returned a tool error.

Corrected both canonical creation and expected upgrade constraint definitions in `DatabaseInitializer`: only successful `exec_interactive` lifecycle receipts may carry an unknown or nonzero process exit code. All other tool exit-presence rules, ordinary command-success zero requirements, and failed-command nonzero requirements remain. Existing schema reconciliation performs the upgrade transactionally; no backfill of historical invented codes is attempted.

The targeted provider-turn integration regression now verifies the original structured receipt survives persistence with null, a completed receipt retains zero, a terminated interactive code can be stored, and treating the nonzero code as ordinary exec success is rejected. It passed (1/1). An initial incorrectly combined class filter ran zero tests and was replaced with the exact method filter; no zero-test result is counted as validation. The full suite passed after this schema change; see final results below.

## Final results — approved scope complete

- [Solution build](evidence/r3-approved-remediation/build.log): passed, zero warnings/errors.
- [Full backend suite](evidence/r3-approved-remediation/full-tests.log): 2,193 passed, zero failed, two explicitly opt-in real-inference tests skipped; 5m23s. Includes isolated PostgreSQL and native start/resume isolation contract coverage.
- [Supplementary persistence regression](evidence/r3-approved-remediation/interactive-persistence-tests.log): passed after strengthening assertions to check the exact ordinary-command null-exit and nonzero-exit constraint names. Only test assertions changed after the full-suite build; production code was identical.
- [Frontend tests](evidence/r3-approved-remediation/web-tests.log): 280 passed, zero skipped/failed. [Production web build](evidence/r3-approved-remediation/web-build.log) passed.
- [Skills browser smoke](evidence/r3-approved-remediation/skills-browser.log) passed, including stale-only retry disappearance.
- [Format verification](evidence/r3-approved-remediation/format.log): exit 0. Final `git diff --check`: exit 0.
- Independent migration review confirmed the interactive exception does not weaken ordinary-command constraints through SQL null semantics; canonical and upgrade definitions agree and existing reconciliation remains idempotent.

No live inference, provider setting changes, production data changes, commits, pushes, container rebuilds, or deployments were performed. All other proposal items remain pending approval. The existing R3 audit artifacts were preserved.

## Follow-up approval: authoritative goal failure admission (R3-08)

User approved proposal 1 after the initial four groups were implemented. Other unapproved proposals remain pending. This follow-up changes only goal-observation admission and required callers/tests/docs; no model tuning, broader shadow scheduling, provider configuration, or deployment.

Invariants: unchanged held work dispatches no metadata/tokenization/generation and creates no new attempt; active admission cannot return stale guidance as current; background deferral is not failure; new evidence/provider configuration or valid progress remains eligible; cancellation and transient storage preserve recovery.

Implementation: recheck durable failed generation under the conversation lock before loading the working projection. Distinguish held admission from no new evidence. Recheck background foreground-activity eligibility at the same serialized boundary and bypass failed-admission fallback on normal deferral. Existing failure/evidence/configuration generation mechanisms remain authoritative.

Verification in progress: deterministic waiting-observer regression, no-call/no-attempt assertions, active/shadow behavior, new evidence/provider change, partial progress, cancellation/storage recovery, and queued foreground deferral. Independent race review pending.

Follow-up review also found that the pending-worker fallback for deterministic pre-attempt failures settled after releasing the observation semaphore. It now settles inside that same lease, using the store's conversation transaction lock and unchanged generation/progress guards. Normal deferral, cancellation, and propagated transient storage failures bypass fallback. This closes repeated admission/database validation as well as the originally confirmed repeated model-call race, without a new queue or retry mechanism.

Follow-up focused verification: 121/121 goal tests passed against isolated PostgreSQL, including exactly one failed generation with waiting callers, no stale projection on held active admission, fallback hold before waiter release, queued foreground deferral, meaningful input/provider-change recovery, presentation-only provider changes retaining holds, and interruption/partial-progress preservation. Earlier test-fixture failures were corrected to respect the single canonical user message per run and provider-snapshot hold guards; the synthetic interruption explicitly uses non-holding failure semantics. No production bypass or retry was added to make those tests pass. Full backend regression and final formatting are pending.

The first full follow-up run completed with 2,186 passing tests, 10 failures, and two opt-in inference skips. One older background attachment-evidence fixture still had a running foreground run; it now settles that run before testing background observation, preserving its original evidence assertions. The remaining failures encountered a confirmed abandoned fixture from an earlier failed race-test run in the isolated database (owner `a59ef5e5-d037-4902-bce3-83c6d1cdf3fa`, identity `ledger-held-race-1b73e8bd920341d7999435f84e564509`). After the suite exited, exact identity/database/conversation/no-active-run guards permitted deleting that one test owner. Competing-task cleanup in the race fixture now joins all started observations before deletion. No unrelated or production data was removed. A broader goal test selection and full clean rerun are pending.

## R3-08 follow-up complete

- [Broader goal suite](evidence/r3-approved-remediation/goal-admission-all-goal-tests.log): 131 passed, zero skipped/failed; command builds the updated source before testing.
- [Final full backend suite](evidence/r3-approved-remediation/goal-admission-full-tests.log): 2,196 passed, zero failed, two opt-in live-inference tests skipped; 5m12s. This clean rerun resolves the earlier fixture-related failures.
- [Format verification](evidence/r3-approved-remediation/goal-admission-format.log): exit 0. Final `git diff --check`: exit 0.
- Independent final review found no new high-confidence defects in admission or fallback settlement. Generation/progress guards, foreground deferral, cancellation/transient-storage bypass, deleted-scope handling, and lease cleanup remain intact.
- [Exact isolated-fixture cleanup proof](evidence/r3-approved-remediation/goal-admission-fixture-cleanup.log) and [identity inspection](evidence/r3-approved-remediation/goal-admission-fixture-inspection.log) retained alongside the initial failed-run evidence.

The approved duplicate-goal-analysis remediation is implemented and verified. No live inference, provider configuration changes, production mutations, commits, pushes, or deployments occurred. Proposals 2, 3, 5, 9, and 10 remain pending approval.

## Follow-up direction: matching blocking boundaries in shadow and active

The user superseded the nonblocking-shadow proposal: block at user-input admission, completed tool boundaries, and other supported safe boundaries in both modes. Shadow differs only by withholding goal-guidance injection. This authorizes matching boundary failure behavior too; background work cannot retroactively interrupt an in-flight model request, and completed terminal outcomes retain the existing non-enforcing terminal-refresh policy.

Implementation in progress: mandatory deferred-tool-group observation, native callback barriers with edit-generation fencing, active/shadow fail-closed parity, and removal of the unused refresh projection cache. Preserve background debounce, edit fencing, cancellation/joining, native checkpoint-only reinjection, and one-shot teardown. No provider tuning, thread rebuild per tool, shared provider scheduler, or retention change.

Tests: active/shadow initial and deferred tool barriers passed focused checks; native callback and terminal behavior coverage in progress. Full regression, format, and final documentation review pending.

Blocking-boundary focused validation passed: 139 goal tests with zero skips/failures, including native ordinary/malformed callback waits, active/shadow failure parity, terminal question outcome preservation, deferred per-group fresh guidance, shadow withholding, and refresh cancellation/coalescing after cache removal. The error message now identifies a required conversation boundary rather than incorrectly implying the main provider has never started. Final source build passed with zero warnings/errors. Full backend suite and final formatting remain pending.

## Matching blocking boundaries complete

- Active and shadow both await initial input analysis, completed deferred tool groups, ordinary/malformed native callback results, and supported compaction/context checkpoints. Boundary analysis/held failures stop continuation in both modes. Only active scopes inject goal guidance.
- Native callback waits do not rewrite the existing native context. Updated projection injection remains at supported checkpoints/subsequent turns; no per-tool thread rebuild or provider protocol change was added.
- Terminal tools persist their canonical outcome and use the existing awaited terminal refresh. Its failure does not convert a completed question/outcome into a failed run. Existing one-shot teardown protection remains.
- Removed the unused refresh projection cache while retaining debounce, input-edit generation fences, cancellation and joining.
- [Final build](evidence/r3-approved-remediation/blocking-boundaries-build.log): zero warnings/errors.
- [Full backend run](evidence/r3-approved-remediation/blocking-boundaries-full-tests.log): 2,203 passed, two opt-in live-inference skips, one stale assertion expecting the old initial-only error wording. Production code did not change after this run; only that assertion was updated to the new boundary-appropriate message.
- [Final goal regression rerun](evidence/r3-approved-remediation/blocking-boundaries-goal-tests.log): all 139 passed, including the corrected timeout assertion and native/shadow/terminal cases. The whole suite was not rerun after this test-only correction; its other passing results remain applicable to identical production code.
- [Formatting](evidence/r3-approved-remediation/blocking-boundaries-format.log) and final `git diff --check`: exit 0.

No live provider calls, production changes, commits, pushes or deployments. The original nonblocking-shadow proposal is superseded. Remaining proposal groups: active latency/output tuning (3), skill quality/grounding (5), native historical usage replay (9), and native exec discovery verification (10).
