# Beginnings goal-boundary failure — 2026-09-09

Read-only production investigation; no inference, configuration changes, database mutation, or deployment. Existing subagent changes are preserved.

## Evidence

- Conversation: Test1 / Beginnings, `ce5d5550-7631-4a0c-91fa-5f73cb971a65`.
- Run `84c87156-dd45-4cd0-a9da-5354fb50a70c`: started 18:09:19 UTC, failed 19:25:04 UTC. User-facing error: `Goal-ledger observation failed at a required conversation boundary.`
- Failed observation `99a0d022-742a-4a3a-9ab9-5a94f36ebe39`: 19:20:44–19:25:04 UTC; configured provider `GB10 Qwen 3.8`, configured model `unsloth/Qwen3.8-27B-NVFP4`; 8,774 prompt tokens, 6,741 completion tokens. These are database configuration/usage fields, not independent proof of the runtime's loaded weights.
- Server logs show HTTP 200 after ~259.9 seconds, followed by `GoalLedgerUnavailableException: Primary focus g3 has pending evidence support.` from `PersistentGoalLedgerContract.Apply`, through `GoalLedgerStore.ApplyAsync` and the required RunWorker boundary. The observer was in shadow mode, which intentionally uses the same blocking boundary policy.
- Accepted canonical focus remains g8. Goal g3 remains active with `supportPending=true`; its only history entry is import revision 1 at 2026-09-08 23:25:15 UTC, with null observation ID. Goals g1–g6 carry pending support from migration. `PersistentGoalStore.InitializeAsync` intentionally marks imported goals pending until revalidated.
- Accepted semantic revision remains 11. Dirty generation 29, observed generation 27, failed generation 29: unchanged failed input is held, not automatically resubmitted.
- Failed observation `operations` is null. The exact rejected proposal is not durably retained, so its individual operations cannot be reconstructed from the observation record.

## Diagnosis

The resulting proposal selected g3 as primary focus without satisfying its evidence-support requirements. The validator correctly rejected the transaction; the accepted ledger/focus was preserved. This is a semantic proposal failure, not the earlier context metadata failure or a demonstrated output-cap exhaustion. The outer wrapper hides the actionable cause from the conversation. Missing rejected operations limit postmortem analysis.

The observer prompt already explains pending-support revalidation (revise outcome and lifecycle, plus affected details) and eligible focus; merely repeating instructions is not a sufficient remediation.

## Initial investigation recommendations

1. Surface bounded, safe domain validation reasons in required-boundary errors while retaining generic/redacted messages for unexpected/internal failures.
2. Retain the bounded rejected operation envelope on its failed observation with clear failed status; never apply it to canonical goal state.
3. Add one bounded correction opportunity for deterministic semantic proposal errors, returning the precise validation reason to the hidden observer. Preserve the same evidence snapshot and transaction preconditions; revalidate the corrected proposal, reject stale work, and retain the existing hold after an unsuccessful correction. Successful first proposals incur no additional inference. Validate resource limits and failure/restart paths before adoption.
4. Preserve evidence checks and blocking semantics in both shadow and active mode. Do not silently certify imported goals or accept an invalid explicitly selected focus.

No production remediation has been applied during this investigation. Full server log snapshot remains at `/tmp/harness-goal-boundary-live.log`; only bounded diagnostic facts are retained here.

## Authorized remediation work

The user approved remediation and changed the failure policy: required boundaries still await goal analysis, but goal failures must not fail the main turn if a visible conversation warning is retained. This supersedes the earlier recommendation to fail the whole turn after unsuccessful correction.

Implementation invariants: failed proposals never change accepted goals/cursors; one correction attempt at most per observation; no extra inference for valid first proposals; preserve exact evidence snapshot, context/response bounds, request deadline and token accounting; durable bounded rejected envelopes; preserve caller cancellation; omit failed/newly invalidated projections from fresh main-model context; keep already-admitted native requests immutable; retain one durable warning per affected run, independent of later successful observations. Existing subagent edits remain untouched except shared RunWorker integration.

- [x] Implement bounded correction and rejected proposal persistence.
- [x] Isolate failures at all foreground/background/terminal goal boundaries.
- [x] Expose durable run warnings in conversation API/UI.
- [x] Verify projection removal, cancellation, failure/recovery, usage and bounds.
- [x] Run backend/frontend build, focused/full regression and formatting gates; retain evidence.

No deployment or production-state repair is part of this remediation pass.

Implementation review also covers goal-only transport/token overflow: omit guidance and retry prompt preparation without it, retaining normal base-context maintenance and propagating any genuine main-context/provider failure. Warning writes do not create model evidence or advance goal dirty generations. Existing native request snapshots remain immutable.

Gate checkpoint: backend build and scoped formatting passed; frontend build/type checking passed; all 281 frontend tests passed. Goal-focused regression found two old policy expectations and a fixture that incorrectly assumed the final user message was always the original evidence payload; corrected the expectations and fixture without weakening production validation. Final focused/full backend gates subsequently passed (results below).

## Final verification

Implemented and reviewed all authorized items. The main run still waits at goal boundaries, but goal-only failures omit fresh goal guidance and retain a visible per-run warning. Canonical state/evidence remain transactional; at most one bounded correction is attempted, rejected proposals are retained separately, and neither caller cancellation nor genuine primary context/storage/provider failures are hidden. Added direct regression coverage for the imported pending-focus g3 failure, successful correction without fabricated support, exhaustion/no-room/stale/protocol/unknown-usage cases, initial/deferred/native failure isolation, warning ownership/durability, and goal-only capacity fallback with main-context maintenance preserved.

- Backend build: zero warnings/errors.
- Goal-focused backend suite: **179 passed**, zero failed/skipped, 23.045 seconds.
- Full backend suite: **2,360 total; 2,354 passed, zero failed, six opt-in live checks skipped**, 5m51.693s, exit zero.
- Frontend suite: **281 passed**, zero failed/skipped. Type checking and production web build passed.
- Scoped whitespace verification and `git diff --check` passed.

[Final source hashes and commands](evidence/goal-boundary-remediation-2026-09-09/manifest.json), [full backend output](evidence/goal-boundary-remediation-2026-09-09/backend.log.gz), [focused output](evidence/goal-boundary-remediation-2026-09-09/focused.log), [frontend tests](evidence/goal-boundary-remediation-2026-09-09/web-tests.log), and build/format evidence are retained together. Earlier focused failures are retained as evidence of the policy/fixture updates, not hidden or skipped.

No known unresolved in-scope finding remains. Verification uses controlled providers and the isolated test database; no live-model guarantee is claimed. Changes remain local and uncommitted; production and the original failed run were not modified or redeployed.
