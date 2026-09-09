# R3 remediation proposal — approval pending

Scope: the legitimate concerns from [R3 audit](live-audit-2026-09-09-r3.md), reviewed against repository baseline `404effc`. This document proposes work; no product implementation, provider experiment, configuration change, or deployment has been performed in this review.

Subsequent approval: proposals **1, 4, 6, 7, and 8** were approved for implementation. Their progress and verification are recorded in the [approved work ledger](r3-approved-remediation-work.md). The user subsequently superseded proposal 2 with matching blocking boundaries in active and shadow modes; that replacement is implemented in the work ledger. Proposals 3, 5, 9, and 10 remain pending; the review's original statements above describe the proposal stage.

The user confirmed that TTS and STT are intentionally offline. R3-09 is closed as expected environmental state, not a Harness defect. Speech/voice testing remains deferred until those services are online. Historical channel counters, normal dream-tail retention, intentional parser failures, and the correctly protected compaction no-op need no product fix.

## Approval map

| Proposal | Findings | Recommendation |
| --- | --- | --- |
| 1. Authoritative failed-work admission | R3-08 | Implement; deterministic correctness/resource fix |
| 2. Matching active/shadow blocking boundaries | R3-04, part of R3-03 | User superseded nonblocking proposal; implement matching barriers, injection remains active-only |
| 3. Active latency and output exhaustion | R3-03, R3-05 | Implement measurement/no-op improvements; choose model tuning only after bounded replay |
| 4. One-shot teardown | R3-06 | Implement; preserve existing ephemeral-history and waiting/resume contracts |
| 5. Skill usefulness, grounding and consistency | R3-07, R3-12 | Strengthen existing stages; validate with a small positive/negative replay set |
| 6. Accurate bounded learning diagnostics | R3-13, diagnostic part of R3-05 | Implement diagnostics/classification; diagnose before changing response schemas |
| 7. Stale versus failed mining status | R3-10 | Implement; API/UI consistency fix |
| 8. Truthful interactive exit receipts | R3-01 | Implement; use existing nullable field |
| 9. Native historical usage replay | R3-02 | Deterministic protocol reproduction first, then narrow event fix |
| 10. Native ordinary exec discovery | R3-11 | Bounded actual registration/invocation smoke; change adapter only if needed |

## 1. Enforce failure holds where observation actually begins

`GoalLedgerStore.BeginAsync` must check the failed generation after serialized observation admission and under its authoritative database lock, before creating an attempt or requesting metadata/tokenization/generation. An earlier pending-worker selection check cannot protect a waiter whose predecessor has since failed.

Use distinct outcomes for no new evidence, held failure, and temporary deferral. A held active admission must report that current goal guidance is unavailable; returning the old ledger as current would hide the failure. Background/shadow callers settle without another model call. Recheck background eligibility after waiting so a stale background selection does not run ahead of an already queued foreground run.

Preserve existing meaningful recovery: genuinely new evidence, changed provider configuration, and valid partial progress may permit new work. Cancellation and transient storage errors remain recoverable. Ordinary refresh/foreground calls are not implicit operator retries.

Acceptance: reproduce background-selection → lock wait → predecessor failure → foreground waiter. Exactly one generation occurs for unchanged evidence; held admission neither advances the cursor nor claims fresh guidance. New-input/provider-change cases permit one new attempt; storage/cancellation recovery still works.

## 2. Match active and shadow blocking boundaries — superseded direction

The user explicitly rejected making shadow nonblocking. Shadow must rehearse active scheduling and failure behavior; only main-model goal injection differs. Both modes await observation before initial main-provider admission, after complete deferred tool groups, and at supported context checkpoints. Native dynamic callbacks await observation before releasing ordinary tool results. Native completed-output notifications do not guarantee a pause and retain background observation.

Boundary failure/held evidence stops continuation in either mode. Terminal tools finish their canonical result first; the existing awaited terminal refresh cannot change that completed outcome. One-shot teardown safeguards remain. Native callback observation does not rewrite an in-flight thread: projection changes enter at existing context checkpoints or subsequent turns. Do not force a native thread rebuild after every tool merely to inject a projection.

The earlier proposals to remove shadow/terminal waits, add shared provider scheduling, or alter retention are not part of this implementation. No retention or provider-activity policy change is required to establish these boundaries.

Acceptance: deterministic provider gates prove matching active/shadow waits and failure behavior; shadow injects no goal guidance; active deferred requests receive updated goals. Native tool response waits, malformed receipts cannot bypass observation, callback failures/cancellation settle safely, terminal outcome remains stable, and existing compaction/checkpoint behavior remains intact.

## 3. Reduce active waiting while preserving correctness

Keep current active goal guidance as a prerequisite for foreground generation. Do not speculate against stale goals, run competing main/observer generations to hide latency, or silently downgrade failures.

The user requires goal freshness barriers in shadow as well as active mode. A compaction no-op must not bypass pending goal evidence at a required boundary. Already-observed evidence produces no new inference; consider eliminating redundant admission work only if measurements justify it while preserving this contract.

Record bounded per-attempt timings for admission wait, metadata/tokenization, generation, and persistence, plus finish reason and applied output allowance. These separate provider time from Harness waiting. Use existing activity reporting to show that goals are being updated when that is what the user is waiting on. No payload dumps or separate telemetry subsystem.

The goal observer currently forces `EnableThinking: true` and caps completion at 4,096 tokens; skill learning uses `false`. Disabling hidden goal thinking is the strongest first candidate, not a proven fix. Replay a fixed small set of failed and successful audit scenarios with the same output ceiling, compare correctness and latency, then adopt the request-time setting only if the quality gates hold. Check that the provider actually honors it. Preserve authorization, stable identity, constraints, pause/reopen, evidence-backed satisfaction, edits and historical references.

Do not globally raise output limits or timeouts, add escalating retries, or truncate operations. If adequate quality needs more output, a separately measured, bounded goal-specific allowance is a subsequent decision—not an automatic fallback. Do not infer that every exhausted token was reasoning; use provider-reported detail only when available.

For the no-additional-context rejection, retain safe failure/hold behavior pending diagnosis. Clarify that `need_context` retrieves omitted stored context, not unavailable external proof, future fragments, or user clarification; the prompt already exposes whether the ledger view is complete. Record a bounded reason distinguishing already supplied, nonexistent/out-of-scope, expired, or otherwise unavailable context. Do not automatically add another corrective model call without evidence that it is useful.

Acceptance: already-observed evidence needs zero additional goal generation calls; eligible or concurrently changed prefixes remain protected. Replay the named goal semantics, record stage timings and usage, stop rather than retry identical failures. Prompt-string tests alone are insufficient for the tuning decision.

## 4. Close one-shot observation ownership before deleting its history

The current one-shot contract deletes its job and conversation. Once existing cleanup rules establish that this history is truly finished and destined for deletion, new terminal goal interpretation has no retained consumer and should not be scheduled.

Stop/join run-owned observation before exposing the ephemeral run as cleanup-ready. Close new background/terminal observation admission under the same conversation lifecycle/locking discipline used for deletion, and settle already admitted ownership before removing state. Preserve waiting questions, resumable occurrences, and other existing reasons a job is not ready for cleanup.

Do not rely solely on a pending-attempt-row query: another observer can be waiting to create a row. Do not wait for every dirty generation to succeed: a held model failure must not retain an otherwise finished one-shot forever. No new archive or permanent usage-ledger feature is proposed; deleting ephemeral history remains the existing contract.

Acceptance: one firing only; observer running or waiting during completion; restart between completion and cleanup; held failure; unresolved/resumable occurrence; no new generation after teardown admission closes; no publication into deleted scope.

## 5. Tighten skill quality within the existing three stages

Keep discovery → distillation → independent review. Existing prompts already demand grounding and discourage mandatory failure reproduction; duplicating general instructions or adding another reviewer would not address the specific failures efficiently.

- Discovery must identify what rediscovery the routine saves, using existing `avoidedDiscovery`. A demonstrated correction, useful decision procedure, or non-obvious technique qualifies. Accurate reporting or obeying an audit request alone normally does not. Do not impose a blanket ban on generic/conceptual skills.
- Review must distinguish evidence that an assistant made a claim from evidence that its diagnosis is true. Capability absence, command success and causal conclusions need appropriate authoritative support. User-authoritative requirements and conceptual procedures need not all have executable receipts.
- A failed `tools.exec_command` lookup proves that invocation did not start the target program; it does not prove Harness's differently named `exec` is unavailable. A procedure must check actual names/signatures and branch on evidence, or be rejected as unsupported.
- Optional or conditional steps must have equally conditional verification. Ordinary CSV use verifies the repaired parse; reproducing a known failure is only a diagnostic branch. Remove incidental audit IDs/markers when their identity is irrelevant, while retaining useful concrete examples.

Use existing no-candidate/review-reject outcomes. No automatic repair loop, new scoring subsystem, keyword stripping, blanket ban on assistant evidence, or silent bulk rewriting of existing user skills. R3's generated audit skills have already been deleted. Any suspect real skill should be evaluated individually before revision/retirement, not automatically replaced with an unevidenced correction.

Acceptance: small bounded Qwen replay set with positive and negative cases: wrong callable versus authoritative missing capability; conceptual/user-authoritative procedure; audit-only reporting; CSV repair without mandatory naive failure/marker; legitimate diagnostic failure reproduction; preserved restrictions and verification. Inspect complete procedures and actual independent transfer, not just schema acceptance.

## 6. Make learning rejection diagnosable without retaining sensitive output

The observed category `invalid_response:invalid_schema` is insufficient to identify the failure. Source review additionally found that a schema-valid `capacityExceeded: true` is assigned that same category. Thus the audit does not establish whether this particular response was malformed or a valid capacity decline.

Keep strict validation and one-attempt holds. Give capacity refusal its own accurate category while preserving frozen work; do not silently drop excess routines or raise limits automatically. Extend existing validators to retain one small diagnostic: stage, schema-owned path/bounded array index, fixed reason code, and safe expected/actual JSON kind or bounded count. Do not log arbitrary unexpected property names, string values, free-form exception text, or full responses. No second schema validator or raw-response archive.

Expose the bounded diagnostic with the held failure so the cause is actionable. Only after classification should a narrowly targeted schema/prompt fix or explicit replay be selected. A completed HTTP call and usage receipt must remain distinguishable from accepted domain output.

Acceptance: missing/extra/duplicate fields, wrong types, invalid Unicode/JSON, size/count/ref errors, valid capacity decline, and sensitive unexpected keys/values. Diagnostics remain bounded, rejection remains strict, and known/unknown usage stays accurate.

## 7. Separate stale mining work from actual failure

Count `failed` and `stale` separately in the existing status response. Label stale work as invalidated/superseded, select `lastFailure` only from failed jobs, and show the retry action only for actual held failed work. Preserve endpoint concurrency checks and an honest zero-queued result if eligibility changes before the click. Do not make stale packets retryable.

Update the API record, UI type/rendering and fixtures together. Test stale-only, mixed old failure/new stale, actual retry, and concurrent eligibility changes.

## 8. Stop inventing interactive process exit zero

Keep successful start/poll/termination as successful tool operations, but copy the actual nullable `InteractiveResult.ExitCode` instead of hardcoding zero in `InteractiveAuditResult`. The API already accepts null and the UI suppresses null exit codes; the terminal panel already has process state. A small label clarification may distinguish tool exchange from command completion if needed.

No new schema, automatic polling, or historical receipt backfill. Test running/null, terminal success/zero, terminal nonzero failure, termination with null or actual exit, timeout, and the expanded bubble display.

## 9. Handle recognized historical native usage replay narrowly

First encode the pinned runtime sequence as a deterministic protocol test: resume acknowledgement, historical usage before/around new-turn start, then current usage/content/completion. Identify permitted replay from the actual resume/lifecycle metadata. Exclude recognized historical usage from new-turn accounting without weakening thread, tool, content, or terminal-event ownership checks.

Reject unknown or foreign scopes. Do not globally ignore mismatching turn IDs, serialize all conversations, or retry on a fresh thread to hide the bug. Add bounded expected/actual scope identifiers to the relevant diagnostic.

Acceptance: varied event order, correct current usage exactly once, foreign/unknown-scope rejection, and a small real fresh/resumed native confirmation. If the reproduction disproves the suspected sequence, revise the diagnosis before changing production behavior.

## 10. Reproduce native exec discovery before changing tool names

Harness registers `exec`; current evidence establishes a wrong callable attempt and failed discovery, not definitive omission. Run a bounded pinned-native smoke on fresh and resumed threads using the exact advertised namespace/name. Capture actual registration and calls for a harmless foreground command and background start/status/history/cancel.

If the native mapping is defective, fix only that adapter mapping and its regression test. If invocation works, classify the earlier incidents as model discovery errors; add a concise description clarification only if repeatable ambiguity warrants it. No global rename, redundant aliases, shell bypass, or prompt-wide tutorial.

## Order and completion gates

Implement authoritative admission and safe diagnostics first, then approved blocking-boundary/lifecycle changes and small receipt/status fixes. Apply skill-review changes and native protocol tests next. Run the bounded model replay/discovery experiments after deterministic gates pass; they determine any model-option or adapter adjustment. Finish with one targeted end-to-end pass, not repeated broad audits while known duplicate inference remains unfixed.

Use existing backend/frontend/browser checks plus deterministic concurrency/replay fixtures. Recheck previously proven skill injection, deferred deduplication, retirement/deletion, active goal lifecycle, file integrity and media previews after related changes. Actual pressure-compaction summary quality needs an isolated fixture/test environment, not production context flooding. Speech/voice and real external delivery wait for online services and appropriate recipients. No build/redeployment or provider restart is included without approval of that action.
