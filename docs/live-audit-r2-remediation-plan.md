# R2 remediation decisions

Scope: analyze the remaining R2 live-audit failures and select corrections; no production/source changes or provider calls in this analysis. Baseline9631272, deployed271ec8a. Preserve authorization, canonical state, evidence validation, tool ownership, cancellation and provider accounting. Optimize first for successful bounded work and avoided unnecessary inference, then implementation simplicity. No new numeric latency or model-quality guarantees are inferred from this small sample.

Status: analysis complete; implementation and verification remain outstanding. Source-backed decisions and verification gates follow; rejected model proposals were not retained, so their exact contents cannot be reconstructed.

## Native resumed-turn failure (N1)

Confirmed code mismatch: `CodexAppServerRuntime.CollectAsync` applies active-turn scope validation to `thread/tokenUsage/updated`. Pinned upstream resume can legally replay historical usage after its response. The observed failure stack is specifically the usage branch. Exact historical event IDs are unavailable, so this is not proof that the particular failed event was that replay.

Treat usage as thread telemetry filtered for the active turn, not as an effect-bearing active-turn event. Validate required identities and thread ownership; ignore non-active-turn usage for current accounting. Continue validating current-turn numeric fields and accumulating only current-turn usage. Leave tool requests, content, item events and terminal events strictly scoped. This removes the legal replay failure without additional model calls, persisted history IDs, broad exception handling, global serialization or retries. Implement only after a deterministic protocol fixture demonstrates the current failure and the correction preserves current accounting.

Required fixture orderings: resume response -> old usage before turn/start response; old usage after current turn starts; ordinary fresh/current usage; malformed identity/current usage; wrong-turn tools/content/terminal events still rejected. Existing collector routing must continue isolating threads. Duplicate current-usage accounting is a separate contract and should not be redesigned without evidence.

Add bounded method and expected/actual identity context to protocol mismatch diagnostics, without logging payload text or credentials. Enforce bounded formatting at the error boundary.

## Interactive receipt presentation (U1)

`RunWorker.InteractiveAuditResult` fabricates exit0 for running/succeeded/terminated results. Provider payload correctly preserves actual process lifecycle, while the generic web bubble displays the fabricated exit. Small correction: retain successful *operation* status but preserve the nullable actual process exit code. Running => no exit code. Use existing bubble phase-note support to explain successful terminal interaction does not mean process completion. Do not add a new lifecycle store or replay raw provider payloads into the UI. Verify running, successful exit, failed exit, termination and cancellation; retain actual tool success semantics.

## Goal semantics and reference contract (G1/G2)

Teach persistent intent separately from immediate execution: an explicitly authorized, currently pursued goal must be recorded even when the user asks only for acknowledgment. Do not force nonempty deltas for casual conversation, nor infer authorization from quoted task text.

Generate compact operation signatures from the existing authoritative Fields contract. Include legal states/detail kinds, nullability, exact local-reference syntax, cross-kind declaration uniqueness, supplied existing aliases and evidence membership, plus one small illustrative creation/constraint/focus example. Keep the provider grammar and runtime validator aligned using shared lexical patterns where the production grammar supports them. Cross-reference membership, kind, cycles and atomicity remain runtime checks.

Forward references already work. Do not impose declaration order or silently repair model-provided references. New objects must supply their final fields rather than being immediately revised within the same proposal. Preserve omitted existing state. Bump the existing prompt/schema version to distinguish evaluations.

The complete instructions correct concrete omissions; they cannot guarantee Gemma's semantic interpretation. Required live cases include deferred execution of authorized intent, true no-op, refinement preserving identity, checked progress without premature satisfaction, pause/resume/cancel/satisfaction, constraints and parent/focus relationships. The original rejected output is unavailable; no exact malformed token or reason for omission is claimed.

## Atomic failed-generation settlement (G3)

Confirmed cause: GoalLedgerStore.FailAsync settles only the attempt; the pending worker alone marks failed_generation after another inference. Put both writes in one transaction at the store boundary, used by foreground and worker. Only settlement of a still-pending attempt may hold its matching owner/scope, evidence epoch, dirty generation and progress revision, with observation still behind. Do not require foreground inactivity, advance accepted coverage, or hold newer evidence.

Use a narrow typed failure classification to distinguish deterministic invalid proposals/configuration/protocol rejection from cancellation and transient storage failure. Preserve bounded explicit provider-failure recovery policy; do not create a retry loop. Preserve deliberate foreground retry and existing configuration/new-evidence triggers. Remove the worker-only duplicate policy after equivalent coverage passes.

Verify stale settlement races, failed transaction rollback, cancellation/storage recovery, ambiguous success commit, partial catch-up batches, and one-inference-only foreground rejection. No new queue, scheduler or generation column is needed.

## Learner grounding contract (S1)

A concrete mismatch exists: discovery schema permits an unresolved item's evidenceRefs to be empty while its parser requires evidence. Add minItems:1 to that schema. Preserve the stricter parser because carry-forward grounding depends on those refs.

Tell the model to copy evidence[].Ref exactly, not IDs embedded inside Content; select distinct supplied refs and obey the required/nonrequired-array cases. Explain read expansion using those same source refs and existing offset/two-read bounds. Do not guess, normalize, discard invalid refs or publish partially valid candidates.

First pair these contract corrections with exact diagnostics and replay the original useful packet plus no-skill/unresolved cases on configured Gemma. Do not silently replace the shared provider or add an automatic repair inference. Per-packet reference enums are a bounded candidate only if observed unknown-reference failures persist: assess production grammar compatibility, valid grounding and total prompt/compilation/cache cost. They cannot prevent duplicate choices or unsupported semantic claims. Local alias translation is not selected; evidence does not currently justify another representation across persisted jobs/reads.

## Bounded diagnostics (D1)

Reuse existing persisted failure fields. Add stable typed categories for required-empty, duplicate, unknown, wrong-kind, lexical and read-bound failures. Include trusted field path/operation index and counts where useful; never raw rejected values or full proposals. Goal classification can share the type used for deterministic settlement. Preserve stage, provider/version and token usage. Native mismatch diagnostics may contain bounded identity metadata, never event bodies.

Tests must distinguish every newly classified branch, preserve accounting and reject leakage of arbitrary model/source text. No new diagnostic database or extra model call is needed.

## Reusable verification and withdrawal (S2/W1)

Add concise distillation/review guidance: verify the successful new task; reproduce the historical failure only when the current diagnostic task requires it. Keep the existing review stage; no keyword filter, extra reviewer or automatic rewriting of published revisions.

Clarify documentation and existing deletion UI copy: deletion withdraws managed active guidance, clears retained continuations and redacts lookup bodies; it does not rewrite historical user/assistant prose, derived artifacts or already processed provider material. Retirement/disablement preserve previously accepted guidance. Preserve these distinctions in tests.

Do not introduce a second withdrawal marker: the existing redacted lookup already explains withdrawal and the live model distinguished history correctly. Full derivative erasure would require a different explicit product contract, not speculative transcript rewriting.

## Implementation order and completion gates

1. Add precise failure categories and deterministic regression fixtures, then atomic failed-generation settlement and native telemetry classification.
2. Align the goal and learner contracts with their validators; make the small verification/presentation/documentation corrections.
3. Run relevant goal/parser/store/cadence/worker/native protocol tests, PostgreSQL integration tests, web tests/type build and existing project checks appropriate to changed surfaces. Add failure/race tests at changed boundaries rather than mirroring implementation.
4. Run a bounded actual-provider evaluation with production adapter/settings and isolated artifacts. Require meaningful correct goals, successful useful skill publication/transfer, no-op correctness, strict rejection, and accounting. Record every inference and rejected outcome. Do not count an empty response as success on known useful evidence.
5. Repeat live native resume, goal lifecycle/projection, automatic/explicit skill delivery and withdrawal/isolation checks. Restore settings and leave no audit work running. Prompt/schema unit tests alone cannot close model-quality findings.

If the strengthened configured-provider contract still fails, retain the failure as open and evaluate the same small fixtures against an explicitly selected shared-provider candidate. One Qwen publication is insufficient to recommend it for both systems. Do not compensate with silent fail-open admission, extra perpetual repair calls, global native serialization or fabricated successful learning.

No code tests or provider calls were run during this reasoning pass. Independent source reviews: [goals](evidence/live-audit-2026-09-08-r2/goal-remediation-analysis.md), [skills](evidence/live-audit-2026-09-08-r2/skill-remediation-analysis.md). Production configuration is unchanged.
