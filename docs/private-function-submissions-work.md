# Private goal and skill function submissions — 2026-09-09

Current contract update (2026-09-09): see [Qwen remediation and final evidence](qwen36-remediation-2026-09-09.md). Private schemas now preserve JSON escapes by exporting string bounds as guidance while enforcing them in Harness. Goal decisions have exclusive payload shapes and root type hints; valid lifecycle transitions clear implicit stale focus. Skill review `issues` is a bounded array, generated before verdicts, and any finding blocks approval. The earlier scalar-commentary convention below is historical. The following original audit entries are retained as evidence.

Status: implementation and automated verification complete. Live Gemma quality checks failed; do not describe this as a successful model-quality remediation or deploy it as proven ready.

## Scope and decisions

User authorized specialized private functions for goal and skill work, request-time forcing where supported, otherwise strong prompt instruction, with diverse functions where responsibilities justify them. No deployment, provider configuration/restart, shared-provider selection change or production data mutation is part of this implementation.

- `submit_goal_delta` is one atomic batch with ten distinct operation types: add/revise goal, state, move, add/revise/retract detail, bind/release constraint and focus. Keeping the batch avoids partial commits or extra acknowledgment inference. Context/capacity decisions remain supported.
- Skill stages each expose their own function: `submit_skill_discovery`, `submit_skill_candidate`, `submit_skill_review`. Candidate submission supports creation and existing revision CAS; discovery/review do not publish.
- Each invocation exposes only its required private function, sends named `tool_choice`, `strict:true`, `parallel_tool_calls:false`, and no `response_format`. Ordinary agent tools remain unchanged. No text-JSON fallback or repair-agent loop.
- Harness validates exactly one expected call before applying existing semantic validators. Wrong/missing/multiple calls fail closed. Valid reported token usage survives protocol rejection. Output exhaustion retains its existing classification.
- Exact prompt counting contains the same function definition, thinking mode and choice fields as generation. Capability/eligibility now distinguish function submission from plain structured output. Provider-side enforcement is not guaranteed by the capability flag.
- Goal function uses a standard root object with explicit parameters, shared operation definitions, nullable/reference patterns and complete compact instructions. Removed the unused old goal JSON-output schema variant. Prompt version7; canonical goal operation/schema version3 remains unchanged.
- Learner fixes required unresolved evidence minimum, valid read offset, exact distinct evidence references and conditional historical failure reproduction. Existing queues, held-job policy, validators, skill state/revision storage and publication stages remain intact.

## Evidence and live finding

Evidence under `evidence/private-function-submissions-2026-09-09/`:

1. Initial Gemma goal call returned the correct function name but invalid arguments (missing decision, incorrect state/null/reference). Its union-root tool schema was poorly surfaced: counted/charged1112prompt,397completion. The standard root-object revision correctly conveyed decision and explicit active state but still returned an oversized newRef and string `null`, rejected by the existing validator: counted/charged4634prompt,483completion. These are different prompt/schema inputs, not a controlled performance comparison.
2. Independent Gemma skill discovery returned no function call and was rejected as `missing_call`. No skill was published. Its reported usage was not printed by the initial live test helper; the helper now logs bounded exception usage for future evaluations. Do not assume zero usage. Production failure-accounting tests cover preservation.
3. Read-only inspection of installed vLLM `0.27.1+aeon.sm121a.dspark` found the concrete enforcement limit: `Gemma4EngineToolParser.supports_required_and_named=False`, and its adjustment deliberately bypasses structured tool-argument decoding because JSON-only grammar conflicts with native tool syntax and can crash speculative decoding. The running configuration uses that parser and speculative mode. Source excerpt and investigation retained. No protective provider behavior was bypassed and no provider restart occurred.

Thus request-time named choice plus strong instructions is implemented, but configured Gemma does not reliably honor it. Do not weaken validators, silently parse prose as a submission, or manufacture successful goal/skill data. A suitable model/parser configuration still needs successful representative evaluation before model-quality findings can close.

## Verification ledger

- Initial integrated solution build: success, zero warnings/errors.
- Full isolated PostgreSQL suite:2135passed,0failed,1optional live test skipped (before splitting that live test and final schema-only cleanup);5m06s. No application database targeted.
- Selected goal tests after standard function-parameter refinement:59passed,0skipped.
- Final solution build: success, zero warnings/errors.
- Final affected goal/skill/provider/parser PostgreSQL and unit run:192passed,0failed,0skipped. Includes recorded Qwen goal replay and new null/Unicode/preflight cases.
- Opt-in actual-provider tests preserve goal and skill expectations independently; failures remain failures. No automatic live inference in the normal suite.
- Existing R2 audit artifacts were preserved. Remaining G3/N1/general diagnostic remediations are not claimed implemented by this focused feature change.

## Final comparison and correctness fixes

A bounded comparison used the existing Qwen endpoint without changing any configured default. Three live skill submissions completed discovery, candidate validation and approving review on a controlled fixture. This was an in-memory evaluation, not production skill publication. Successful test stdout was not retained by the runner's default display policy, so candidate prose and per-call usage are unavailable in the saved log; do not claim independent artifact-quality inspection or zero cost. Future documented invocations enable all test stdout.

The Qwen goal call produced a coherent active goal, local-artifact constraint, binding and focus (4602prompt/990completion; counted input exactly matched usage), but exposed an existing validator/schema mismatch: `relatedGoalRef:null` was declared legal but rejected on nondependency details. Corrected the domain contract: null means no relationship and is legal for every detail; only dependency details may hold a nonnull goal relationship. On revision, omission still preserves the old dependency relationship and explicit null clears it. Tests cover all five nondependency kinds, nonnull rejection, dependency preservation/clearing, and the exact captured Qwen submission (`Fixtures/goal-function-qwen.json`). That actual response now validates and applies in a deterministic regression, without another model call. This is not described as a fresh post-fix live observation.

Independent final review also found and corrected conflicting output options reaching token-count preflight and malformed Unicode escaping private response containment. Invalid options now fail before provider access; malformed property/name/argument strings become bounded protocol failures and preserve already decoded usage. Existing plain-text completion behavior remains covered.

Seven real generation calls were made in this work: two Gemma goal attempts with a substantive schema revision between them, one independent Gemma discovery attempt, and one Qwen goal plus three Qwen skill stages. No blind retries, provider setting changes, restarts, or application state mutations. Known saved goal usage totals10348prompt/1870completion; four skill-call usage receipts are not available in saved runner output. Production rejected-submission usage preservation passed its isolated database tests.

The installed parser exception is documented alongside the standard request interface: [vLLM tool calling](https://docs.vllm.ai/en/stable/features/tool_calling/). Advertised transport support cannot override the installed specialization's behavior. Gemma goal/skill quality findings remain open. G3 failure settlement and N1 native replay remain outside this focused change.

## Meticulous once-over — complete

This follow-up audits the function shapes and their complete job paths; no live calls or deployment changes are planned. Independent reviews are recorded in `goal-once-over.md`, `skill-once-over.md`, and `transport-once-over.md` under the evidence directory.

Findings corrected:
- Goal context-reference shapes and missing atomic lifecycle/focus/graph/null guidance (prompt version8).
- Candidate schema bounds shared with canonical skill validation; exact refinement target and predecessor supplied to review even after a rename;32-reference receipt/schema agreement.
- Atomic goal failure settlement so a rejected foreground submission holds only its unchanged generation, without another idle inference. Epoch/generation/progress guards, cancellation and transient-storage recovery, late success/failure and partial progress must remain correct. This closes the deterministic code defect G3, previously deferred; a fresh production observation has not been claimed.
- Full private request/count parity and duplicate-envelope/accounting regression coverage.

Verification complete: integrated build passed with zero warnings/errors; the full isolated PostgreSQL suite passed 2,173 tests with zero failures and two opt-in live tests skipped (5m06.837s). This includes the new failure-settlement, configuration-race, batch-continuation and renamed-refinement cases. The known Gemma quality/enforcement failures remain open; do not infer a provider fix from these deterministic corrections.

### Integration decisions and failure-path coverage

Keep one goal submission with distinct operation variants: graph/lifecycle/focus changes must validate and commit atomically, so independent per-operation calls add partial-state risk without reducing inference. Keep three skill stage submissions: discovery, complete candidate creation/refinement, and independent review have distinct inputs and authority. No extra model stage, acknowledgment call, repair loop, public-tool registration or alternate JSON fallback was added.

G3 implementation now also fences configuration races. The source retains the actual immutable provider snapshot; a failed attempt holds work only when the current selected provider's execution settings still match. Relevant configuration changes advance pending as well as held generations, without reobserving clean scopes or reacting to display-name changes. A stale snapshot failure remains a failed attempt with its known usage. Batch exhaustion stops after the last accepted batch, leaving continuation eligible and avoiding a dangling next attempt. The worker retains a narrow unchanged-snapshot fallback for deterministic admission failures that occur before an attempt exists; removing it would create repeated idle admission work.

Success/publication paths retain the existing validation and atomic storage contracts. Failure settlement adds one transaction under the existing conversation lock; it does not advance accepted coverage. Regression cases exercise transaction rollback, cancellation/transient-storage classification, generation/progress/epoch changes, provider changes before a later batch, late failure after success, foreground rejection with exactly one model call, explicit successful retry, and bounded catch-up continuation. Production evidence-epoch changes also advance dirty generation through the message-edit triggers; the admission fallback's generation guard therefore fences those edits.

The ordered objective is correctness and useful grounded results within the existing admission, source-expansion, response-size and per-observation batch bounds, then avoiding repeated inference and unnecessary context. No latency/throughput benchmark or live model-quality improvement is claimed. This turn made no real generation calls; deterministic providers and an isolated test database verify code behavior.

### Final evidence

- `dotnet build Harness.slnx --no-restore`: exit0, zero warnings/errors; [build log](evidence/private-function-submissions-2026-09-09/once-over-build.log).
- Targeted pending-worker run before the final provider-snapshot guard:4 passed; [targeted log](evidence/private-function-submissions-2026-09-09/once-over-pending-tests.log). Superseded for integrated coverage by the full suite below.
- `scripts/with-kubernetes-test-postgres dotnet test --solution Harness.slnx --no-build`: exit0,2,173 passed/0 failed/2 optional live tests skipped; [full log](evidence/private-function-submissions-2026-09-09/once-over-full-tests.log). The wrapper validates the Kubernetes test-only credential and database before execution; production application data was not targeted.
- `git diff --check`: passed. Final source/caller review confirms source resizing/expansion retains the provider snapshot and all failure-settlement callers pass the full observation source.
- No commits, pushes, deployment, provider changes/restarts or real inference were performed in this follow-up. Existing unrelated dirty changes and R2 evidence were preserved. Earlier live Gemma failures and unrelated N1 remain open.

## Requested live retest — 2026-09-09 (complete; both failed)

User requested rerunning the previous failures against the function approach. Rebuilt the current source and confirmed the prior Gemma endpoint advertises `unsloth/gemma-4-E2B-it-NVFP4` with65,536 context. Running the two existing opt-in `PrivateFunctionLiveTests` with detailed stdout capture: one goal call and skill discovery followed by candidate/review only if preceding stages validate. Same controlled semantic fixtures and production adapters, latest audited prompts/schemas, temperature0,4,096 completion-token cap per call. This is bounded in-memory inference, without application data/settings changes or publication. No blind retries or model substitution. These fixtures compare contract compliance and bounded semantic expectations, not a full replay of the original production transcript or a statistically controlled model benchmark.


Results:2 failed,0 passed,0 skipped; runner exit2,8.648s. Build exit0, zero warnings/errors. Exactly two generation calls; no retry, candidate/review call, database mutation or skill publication.

| Stage | Observed outcome | Counted/reported prompt | Completion | Total |
| --- | --- | ---: | ---: | ---: |
| Goal | Correct function and apply/active intent, but `new:ORBIT_release_checklist` violates lowercase alias syntax. Parser rejected it. Captured arguments also contain string `"null"` for parentRef and no constraint detail operation. |4859|663|5522|
| Skill discovery | Rejected `missing_call`; later stages were not reached. |1092|289|1381|
| Total | Both meaningful-result tests failed. |5951|952|6903|

The goal output is somewhat more structurally complete than the earliest union-root attempt, but still unusable; the immediately preceding standard-root attempt also returned an invalid reference/string null. Discovery repeats its earlier missing-call failure. Therefore this retest does not demonstrate successful remediation or superiority over JSON-output generation for the configured Gemma provider. The prior installed-parser enforcement limitation remains relevant; it was not changed or newly re-inspected in this run. No validator was weakened and no output was repaired into success. Skill candidate/review quality remains untested on this run because discovery failed.

Exact output, arguments, valid usage, failure stacks and test summary: [live retest log](evidence/private-function-submissions-2026-09-09/live-audited-retest.log). [Build log](evidence/private-function-submissions-2026-09-09/live-audited-retest-build.log). No deployment, provider configuration changes or restarts. This retest adds two real generation calls to the seven previously recorded (nine across these documented passes).

## User-selected Qwen shared provider evaluation — complete; both passed

User explicitly authorized switching the goal/skill provider to the existing Qwen3.8 27B and retesting. Read the live provider registry, then PUT `/api/providers/default-goal-ledger/8ec6ddd2-a8b2-421e-97d8-f3b6f439105d` returned204. Fresh registry read confirmed `GB10 vLLM Qwen 3.8 27B`, model `unsloth/Qwen3.8-27B-NVFP4`, is now the shared default. SkillLearningWorker uses this same goal-provider selection. Other defaults were not changed. The selection is intentionally retained. No rebuild/redeployment or provider restart requested or performed.

Running the same two opt-in live fixtures against Qwen with current audited local implementation and detailed stdout, same temperature0/4096-token cap and120-second per-call test timeout used for Gemma (configured Qwen production timeout is600seconds). Skill candidate/review run only after discovery succeeds. This tests the local tool implementation against the live provider, not a deployment of the dirty source into the cluster. Changing the live default may also permit existing deployed background work according to current goal/skill modes; test-call accounting below is not cluster-wide accounting.


Results:2 passed,0 failed,0 skipped; runner exit0,3m18.378s. Exactly four test generation calls, no retries. All prompt counts matched reported prompt usage.

| Stage | Prompt | Completion | Total |
| --- | ---: | ---: | ---: |
| Goal delta |4819|2001|6820|
| Skill discovery |1422|258|1680|
| Skill candidate |1848|558|2406|
| Skill review |1764|325|2089|
| Total |9853|3142|12995|

Goal result passed the canonical validator and meaningful active-goal/constraint assertions. Inspection confirms a separate local-artifacts constraint and valid focus; aliases and JSON nulls are correct. Goal test elapsed102.158s. Skill discovery, candidate rendering/validation and independent review all passed, elapsed95.775s combined. The candidate is a coherent standard-library CSV procedure covering BOM removal, quoted commas, embedded newlines, header/row assertions and fixture limitations. It avoids byte-identity and universal-dialect claims. Manual inspection still notes that its categorical BOM-necessity language is stronger than the fixture's direct comparative evidence (only naive comma splitting was explicitly observed failing); review approval is not an independent proof of every causal assertion. No skill was published or transfer-executed by these in-memory tests.

Compared with the immediately preceding Gemma run, meaningful goal and skill tests improve from0/2 to2/2, with all four required Qwen calls accepted. Latency and output-token cost are materially higher in this run; different shared-provider load and model execution make this an observed comparison, not an isolated performance benchmark. This small successful fixture set does not close broader production lifecycle, learning-grounding or transfer-quality audits.

[Exact responses, usage and test results](evidence/private-function-submissions-2026-09-09/live-qwen-selected.log). [Verified live selection change](evidence/private-function-submissions-2026-09-09/qwen-shared-selection.json). Qwen remains selected for both hidden systems. No application source deployment or provider restart occurred. Four test calls added to nine earlier documented calls (thirteen across these passes); independently scheduled cluster work is outside this test accounting.


## Subsequent release

The audited private-function implementation was committed and deployed as source `d2d6794` with the independent skill-provider setting. The earlier shared-selection contract is superseded: existing selection was copied once at upgrade and goals/skills now have separate Settings defaults. Both initially remain Qwen. See [implementation and verified deployment ledger](skill-provider-setting-work.md). Historical live evaluations above retain their original scope and results.
