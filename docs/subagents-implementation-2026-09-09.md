# Native subagents implementation ledger

## Scope and invariants

Implement native bounded single-level delegation with `subagent_create`, `subagent_status`, `subagent_cancel`, and terminal `subagent_wait`. Reuse durable runs, provider adapters, execution runtime, and conversation wakes. Children share the parent agent workspace and tool permissions, but have separate transcripts/continuations and cannot invoke delegation tools. Parent instructions and explicit delegated prompt replace transcript copying. A child must produce a final report; failures remain failures. No additional summarization model call.

Children use separate conversations because per-conversation active-run uniqueness and cleanup leases are required existing invariants. Parent scope identity and autonomous epoch govern authority. Pending completion reports are durable; acknowledgment and tool-result persistence must commit together. Native steering reservations must not race status consumption. Parent waiting releases its worker. Cancellation/restart/deletion must not leave unowned work or silently replay interrupted mutations.

Objectives: preserve execution/data integrity first; avoid idle model calls, copied parent context, nested fan-out, duplicate report injection, and unlimited concurrent tasks. Reuse existing provider resource concurrency budget. Validate deferred and inline tool paths, migrations, ownership, delivery races, failure/restart/cancellation, and exact tool tokenization.

## Completed scope

- [x] Durable task relation, admission limits, inherited provider/workspace, terminal reports.
- [x] Tool schemas, strict parsing, actual no-nesting enforcement, specific child instructions.
- [x] Wake delivery/status atomic acknowledgment/terminal wait.
- [x] Cancellation and shutdown/restart reconciliation.
- [x] API/learning/lifecycle surfaces and docs.
- [x] Regression and end-to-end tests, build and required checks.

## Decisions and evidence

- Existing `runs_one_active_per_conversation_idx` and `RunExecutionSettlement` prohibit parallel children in one conversation. Separate child conversations preserve both rather than weakening them.
- Existing `yield_until` is a durable timer, not an in-process wait. A terminal `subagent_wait` avoids worker-pool deadlock and timer polling.
- Completion reporting uses existing wake delivery for both native steering and deferred tool boundaries. Child autonomous continuations are suppressed: one delegation owns one run and one final report.
- Implementation is not yet deployed; no production tests or performance results claimed.

## Implementation checkpoint

Implemented durable task relation and atomic create/status/cancel/wait receipts; separate child conversations and run snapshots; no-nesting advertisement and dispatch guards; explicit role instructions; exact effective-tool metrics in execution, UI context estimation, and compaction; bounded concurrency/lifetime/reports; read-only child admission; child-owned detached job parent access and lifecycle-dependent wake routing; parent/agent/one-shot deletion fences; restart settlement and failure reporting. Goal analysis is omitted for bounded child tasks, including terminal failure refreshes. Parent orchestration and ordinary skill tool access remain available.

Independent review findings fixed before final gates:

- Successful structured tool persistence must set exit_code=0 (initial creation rolled back without it).
- Atomic status receipt must preserve server-added detached-job metadata, not only generated summary.
- Active/pending tasks precede historical tasks in the bounded status batch; eight full reports fit the existing UTF-8/JSON tool result contract, including escaped Unicode.
- Native steering and terminal wait must serialize on the run and re-read receipts after locking. Reserved/delivered steering into the current run prevents terminal waiting; the model must process those events and finish normally. Later wake reservations defer once the wait receipt exists.
- Cleanup failure reports the quarantine without falsely settling execution or releasing its concurrency slot.
- Cancellation reasons are written only when the actual cancellation transition succeeds.
- Parent job access is limited by owner, parent conversation, and execution scope; underlying child job records and output paths do not move.

Verification in progress: initial focused subagent run 55/56 passed; the single failure was a new test fixture attempting a second active run in one conversation, correctly rejected by the existing invariant. Fixture corrected. Earlier separate test processes collided while migrating the shared isolated harness_test schema; those runs are invalid evidence and final database verification is serialized in one root-owned runner. No production mutation or deployment performed.

## Gate checkpoint

- Build succeeded with zero warnings/errors (`/tmp/harness-subagents-build6.log`).
- Final focused subagent tests: 63 passed, zero failed/skipped, 7.048 seconds. Includes actual Core execution with controlled deferred/inline providers and PostgreSQL persistence; this is not a live deployed-provider evaluation.
- Recurring prompt contract tests: 18 passed, zero failed/skipped. Four delegation declarations fit the added 2 KiB allowance, and child catalogs retain the earlier 18 KiB bound.
- Scoped whitespace verification and `git diff --check` passed.
- Full backend regression run completed in one process after targeted cleanup of exactly three stale, identified harness_test fixture owners. Production data was not touched. Earlier full run had 2,307 passes and 23 failures: stale global scheduling fixtures, old tool-catalog/error expectations, and a new test rollback-after-commit mistake. Each was investigated; none was hidden or converted into a skipped check.

Subagent wait is deliberately unavailable after native events have been steered into that same parent run: process those results and finish normally instead; remaining child completions still resume the parent. This avoids replay/clock heuristics and the terminal-wait lost-delivery race. The gate uses a fresh database snapshot after taking the run lock, accounting for PostgreSQL READ COMMITTED behavior.

## Final verification and completion

Full backend suite: **2,336 total; 2,330 passed, zero failed, six opt-in live checks skipped; 5m39.724s**. The clean final run includes HTTP/API, PostgreSQL, provider-adapter, scheduler, goal/skill, compaction, cancellation, and subagent regression coverage. Build and scoped whitespace verification passed, with zero build warnings/errors. No frontend assets changed. Controlled inline/deferred provider execution is covered; a real-provider/deployed-cluster canary was not run.

Evidence: [manifest](evidence/subagents-2026-09-09/manifest.json), [full suite](evidence/subagents-2026-09-09/backend-tests.log.gz), [focused tests](evidence/subagents-2026-09-09/focused-tests.log), [prompt bounds](evidence/subagents-2026-09-09/prompt-budget-tests.log), [build](evidence/subagents-2026-09-09/build.log). Earlier full failure evidence and exact fixture cleanup SQL/results are retained in the same directory. Final source hashes are recorded in the manifest. Production rollout, commit, and push were not part of this implementation request and have not been performed.

All identified in-scope production findings are remediated. Bounds and child lifecycle semantics are documented in README.md. Status distinguishes execution settlement from a historical failure report; recovery does not rewrite delivered evidence.

## Follow-up review

The requested final review reopened lifecycle, wake routing, cancellation, provider/tool context, and API ownership paths. Previous gate evidence above describes the initial implementation; the results below cover this review's final source.

- Fixed a recovery/report race: if runtime recovery settles a quarantined child before its first report is published, the report now preserves the original run failure without claiming that execution is still quarantined. Already delivered reports remain historical evidence. Added a database regression covering this ordering.
- Restricted storage retries to transient Npgsql failures/timeouts; permanent schema or invariant failures must surface through the hosted worker failure policy instead of being mislabeled as temporary storage outages forever.
- Fixed duplicate completion updates to move conversation, execution scope, and channel together when a child has finished. Reserved/delivered notices retain their original delivery owner.
- Added bounded reconciliation of pending child job notices independently of whether the child report was already published. This covers both completion just before child termination and inserts based on an older snapshot that commit after reporting. Reusing the existing worker avoids introducing run/job lock inversions or extra inference. Reserved notices remain fixed, with job IDs in the parent report for inspection.
- Provider/tool/context review found no further production defect. Added separate inline child-question and malformed terminal-wait ordering coverage.
- Review build: zero warnings/errors. Focused subagent tests: 68 passed, zero failed/skipped. Scoped whitespace verification and diff checks passed. Full backend regression gate: **2,341 total; 2,335 passed, zero failed, six opt-in live checks skipped; 5m43.929s**, exit zero, in the single primary-owned database test process.

Review completed with no unresolved identified production finding. Final source hashes, commands, and results are retained in the [review manifest](evidence/subagents-2026-09-09/review/manifest.json), with [full backend output](evidence/subagents-2026-09-09/review/backend.log.gz), [focused output](evidence/subagents-2026-09-09/review/focused.log), and [build output](evidence/subagents-2026-09-09/review/build.log). This is controlled-provider integration evidence, not a live-model behavior guarantee. Changes remain local, uncommitted, and undeployed.

Subsequent authorized goal-failure remediation changed shared run-worker/API paths. Its full integration gate also covers these subagent changes: 2,354 backend tests passed, zero failed, six live checks skipped. See the [goal remediation ledger](goal-boundary-failure-2026-09-09.md) and [current source manifest](evidence/goal-boundary-remediation-2026-09-09/manifest.json); earlier manifests above remain historical evidence for their recorded source hashes.
