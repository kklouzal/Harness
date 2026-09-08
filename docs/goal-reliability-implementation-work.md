# Goal and execution reliability implementation

Scope: confirmed non-skills improvements from the proposal review. Local implementation and disposable test-database verification only; no deployment or live provider evaluation. Preserve pressure compaction, pending media, exact context admission, and detached execution semantics.

Invariants: successor claims wait for owned execution cleanup; stop revokes originating scope wake authority without falsifying results; pending-question identity survives retries; isolated occurrences retain immutable context membership; goal changes preserve identity, constraints, and evidence; source corrections remain distinguishable from typed internal appends; observer output never authorizes execution.

Implemented:
- Exact question/replay identity, explicit isolated-occurrence follow-up selection, scoped native state and compaction.
- Execution settlement and cleanup quarantine; epoch-fenced autonomous wakes and truthful suppressed delivery.
- Persistent hierarchical goals with atomic typed deltas, stable aliases, revision history, bounded working views/context expansion, and lazy history UI.
- Durable observation generations, restart readiness, partial catch-up, and unchanged-failure suppression.
- Typed append provenance, chronological source fencing, and revisioned support review for corrected goal/detail evidence.

Decisions:
- Excluded dynamic skills and associated mining/retrieval/publishing/delivery infrastructure.
- Dropped model-controlled sibling ordering; stable aliases provide deterministic sibling order.
- No automatic historical backfill or new Cron restart policy; import existing goal state lazily and preserve trustworthy cursors.
- Reuse existing PostgreSQL transactions, execution worker, observer gate, provider metrics, and UI streams. No extra service or inference tier.
- Keep historical conversation pointer columns as inert migration inputs; execution scopes own all live pointers.
- Separate semantic changes from accepted observation progress; no-op output does not churn goals or foreground prompt text.

Verification completed:
- Complete backend suite: 2,002 passed, zero failed/skipped, using the isolated harness_test database.
- Final provider-retry refinement: 26 focused provider, observer, persistent-goal, and scope tests passed after rebuilding. Provider presentation changes no longer retry held observations; execution-configuration changes still do.
- Frontend: all 277 tests and production build passed. Backend build passed with zero warnings/errors. Exec launcher lifecycle checks and formatting/diff checks passed.
- Added regressions for semantic/progress separation, original intent after satisfaction, independently revalidated constraint support, chronological provenance expansion, stale-CAS rejection, and scope boundaries.
- Earlier failures resolved stale-CAS ordering, scope fixtures, token-fitting input, and a table-specific provider-trigger field reference. Seven exact abandoned fixtures from interrupted runs were removed from the isolated test database after identity verification; unrelated records were retained. Temporary audit code remains outside the repository.
- No deployment, live inference, dependency changes, or unresolved implementation tasks. Changes remain local for review.

Limitations: deterministic/mock provider behavior is tested; live model interpretation quality and provider token-cost changes are unmeasured. Explicit capacity failures preserve canonical data instead of truncating required constraints or history.

## Follow-up critical-code review

Reviewed direct changes and coupled admission, continuation, compaction, wake, execution-runtime, observer, storage, endpoint, and UI paths. Confirmed corrections:
- Preserve an existing ordinary continuation when isolated history requires explicit scope selection; remove obsolete conversation-pointer writes.
- Require independent outcome and lifecycle revalidation after source correction, and supported satisfied prerequisites before explicit dependent completion.
- Preserve off-page parent, constraint, dependency, and inherited support information in bounded history queries.
- Keep transient background storage failures retryable, avoid observation dirt from unchanged writes, select the latest chronological source anchor, and preserve attachment evidence during historical expansion.
- Keep cleanup ownership through shared disposal, diagnostic persistence failures, monitoring faults, and termination timeouts. Wait for startup recovery before delivering wakes.
- Distinguish launcher-confirmed descendant cleanup from ordinary command failure and forced helper termination. Unconfirmed cleanup retains quarantine; parse the trusted diagnostic with bounded memory.

Kept existing selectors, delta operations, PostgreSQL transactions, retry ownership, and launcher diagnostics. Added no service, provider call, dependency, or persisted support-state framework. A never-used ordinary scope selector and speculative evidence-retrieval redesign remain excluded.

Verification completed: 123 focused backend regressions passed; the final complete backend suite passed all 2,016 tests (zero failed/skipped) against the isolated harness_test database after the launcher/runtime cleanup corrections. Frontend 277 tests, production build, backend build (zero warnings/errors), launcher lifecycle checks, formatting verification, and diff checks passed. No deployment or live inference; changes remain local. Live model interpretation quality and provider token-cost changes remain unmeasured.

## Final meticulous review

Completed independent goal, scope/UI, and worker-lifecycle reviews alongside launcher/runtime inspection, then checked their integration. Additional confirmed corrections:
- Reject circular prerequisite proof among goals newly asserted satisfied. Permit releasing retracted constraint bindings, and omit retracted dependency targets from required working-view closure while retaining historical payloads.
- Retry turn submission only for explicit busy/wake conflicts. Estimate the selected immutable scope, invalidate stale estimates when selection changes, and keep ordinary scope picker IDs stable as runs append. Question-card and queued-edit bindings were rechecked separately.
- Cancel and join detached jobs if their scheduler faults before host cancellation; correct documentation of interrupted-job passive delivery and cancellation ordering.
- Require a positive launcher-owned cleanup acknowledgment, including safe supervisor setup failures before child creation. Child-side failures cannot acknowledge supervisor cleanup. Keep exact control lines out of command diagnostics, preserve ordinary exit-code semantics, and quarantine missing acknowledgment or forced retirement.
- Treat unreadable process entries and directory-iteration errors as unknown cleanup; ordinary process disappearance remains distinct. Bounded launcher checks cover acknowledgment ownership, successful confirmation, missing entries, inspection failures, and descendant cleanup.

Verification complete: all 2,024 backend tests passed (zero failed/skipped) against the isolated harness_test database, following 107 focused backend regressions. All 278 frontend tests, frontend production build, backend build (zero warnings/errors), formatting verification, launcher lifecycle checks, and final diff checks passed. No deployment, live inference, new dependencies/services, or additional provider calls. No unresolved confirmed finding remains in the reviewed paths; live model interpretation and provider token-cost effects remain unmeasured. Changes are local and uncommitted.
