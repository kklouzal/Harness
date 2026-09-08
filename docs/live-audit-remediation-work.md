# Live audit remediation work

Scope: apply high-confidence fixes for every finding in live-audit-2026-09-08.md, preserving functionality and minimizing provider work. Baseline source6f18e21, full backend2,098 passed before these changes. Audit evidence remains unchanged. No deployment/commit requested this turn; verify against isolated PostgreSQL and bounded real provider probes where needed, no production state mutation.

Ownership: root G2 schema/S1 provider serialization and integration; goal migration agent G1; native packaging agent N1; learner agent S2/S3. Root alone runs backend builds and DB suites. No concurrent builds over running local tests.

Initial worklist (decisions and results below):
- G2 remove unsupported generation-only uniqueness keyword while retaining authoritative duplicate rejection; regression + actual provider schema completion.
- S1 choose verified per-request bounded JSON whitespace control on vLLM; inspect installed implementation and official documentation, no guessed unsupported options or server restart.
- G1 initialize legacy idle scopes using existing trusted import/cursor semantics; restart/idempotency/failure coverage.
- N1 establish pinned Codex auxiliary-binary contract, package/validate it, genuine native dynamic-tool smoke.
- S2 preserve bounded typed failure reason/finish cause without raw prompt/result leakage or added retry state.
- S3 improve existing author/reviewer evidence grounding for necessity/precision; verify known counterexample with bounded model probes; no extra review loop.
- Evaluate additional observations: Qwen deliberation, unknown cancelled usage and static provider eligibility; do not impose speculative caps or new probing costs.
- Complete integration/build/format/full tests, relevant image/runtime checks, document remaining empirical limits.

Decisions/evidence and completion gates will be recorded below. Performance objective: eliminate unsupported-schema calls and structured-output whitespace runaway at the provider boundary while keeping bounded attempt/token limits; no added inference on normal lookup or admission paths. No new throughput or hardware contract introduced.

## Reviewed decisions

- **G2 implemented:** remove only `uniqueItems` from the generation schema. Application-level `Strings` still rejects duplicates before changes or context requests. A regression covers operation evidence and all three request-ref lists. Live exact-schema replay (all13 unsupported keys removed, otherwise same schema) returned HTTP200 and `{"decision":"apply","operations":[]}`, stop,25prompt/9completion. Evidence: `evidence/live-audit-2026-09-08/remediation/goal-schema-{request,response}.json`. This proves schema interoperability; full live active-goal lifecycle still requires the new Harness deployment.
- **G1 implemented:** startup initializes ordinary/isolated scopes with canonical user evidence, imports existing legacy state once, and allows existing dirty-generation catch-up.64-scope batches bound retained metadata. Existing initialized ledgers are untouched. Shared import reader accepts coverage only when scope/source hash/epoch match; NULL historical hashes now require replay rather than throwing. PostgreSQL regression covers five trust variants, visibility before inference, pending admission, unchanged IDs across restart, and replay.
- **N1 implemented:** install exact official0.149.0 `codex-code-mode-host` sibling with archive and binary SHA256 verification; startup checks it can launch. Genuine V1 IPC smoke executes JavaScript calling a dynamic tool and verifies callback/result/shutdown in the built final container, without inference. This exercises the formerly missing executable; it does not claim a new live model-selected Harness tool run. Evidence: remediation/native-host files.
- **S2 implemented:** fixed, typed learner validation categories retain invalid JSON/schema/evidence/candidate and incomplete finish distinctions through the existing failure column. Logs add the processing stage; no raw response/prompt, new table, retry loop, or model call. Returned valid usage survives incomplete content. The standalone `Expand` helper now rejects nonobject roots as invalid_schema. Correction from the second review: the worker already called `Shape` first, so scalar/null JSON was already contained in production. These regressions establish the helper contract and preserve existing worker containment; they do not prove a former host-crash path.
- **S3 implemented:** strengthen the existing shared grounding and independent-review instructions: an observed working choice is not proof of necessity or alternatives failing; verification wording must match the check actually executed. Preserve working BOM handling. No extra inference stage, exact-phrase blacklist, or hard-coded CSV policy. The defective audit skill was already deleted; there is no production artifact to rewrite. Model judgment remains fallible and is not transfer/execution proof.
- **Additional observations:** retain existing cancellation and unknown-usage accounting. Deliberation duration alone does not prove a Harness defect, so no arbitrary thinking/run cap or model change. Static provider eligibility remains a capability claim; actual observation success supplies readiness evidence. No added per-request health/model probes.

## Verification in progress

First focused backend gate:71 passed,0failed,0skipped. Build passed with0warnings/errors; first format verification passed. Final full suite follows the additional scalar-response regression. Final server image built successfully and genuine native host callback smoke passed. No frontend contracts changed. No production Harness rollout, active-mode activation, or skill enablement performed.

- **S1 source correction implemented; runtime activation pending:** installed vLLM0.27.1 xgrammar uses engine-level whitespace configuration and ignores the request-level flags. Its validated startup setting requires both `backend:"xgrammar"` and `disable_any_whitespace:true`; setting the latter under default auto backend fails validation. Updated canonical `gb10:/home/kklouzal/gemma4-e2b-vllm/docker-compose.yml` with a backup and passed compose/config validation, without restarting the shared provider. No ineffective Harness request flags or schema-to-grammar runtime dependency were added. One equivalent compact-grammar replay of the saved actual discovery prompt/schema returned valid empty discovery with stop in32completion tokens (441prompt), versus the original128-token diagnostic's unfinished whitespace. Evidence: `evidence/live-audit-2026-09-08/skill-whitespace-remediation-probe.json`. Production remains on its existing loaded config until restart; do not claim the deployed runaway is fixed yet.
- **S3 empirical limit:** one compact-grammar review using the configured Gemma provider returned sourceFidelity=false and an invalid evidence reference, so it would not publish. However, its prose praised the candidate instead of explaining the unsupported necessity/byte-identity claims. This does **not** demonstrate reliable semantic discrimination; retained as inconclusive. Usage2242prompt/222completion, no repeated attempts. Evidence: `evidence/live-audit-2026-09-08/skill-grounding-remediation-probe.json`. Stronger instructions are warranted but provider semantic quality remains a limitation; no unrequested provider switch, keyword ban, or review-loop expansion.

Final provider CPU gate: all nine structured-completion schemas extracted from the newly built Harness assembly passed installed vLLM xgrammar validation and compact JSON grammar compilation (persistent/legacy goals, skill discovery/distillation/review, four memory schemas). Per-schema hashes/results: `evidence/live-audit-2026-09-08/structured-schema-xgrammar-validation.json`. This required no inference. Rollout order is corrected Harness first, then Gemma recreation; unchanged old Harness still sends unsupported goal uniqueness keywords. Hold mining retries until the provider recreation and a normal JSON-schema replay succeed.

## Final checkpoint

All six findings have been reasoned through and remediated in code or canonical configuration, with S3 model-quality limits explicitly retained. Standalone scalar JSON helper contract strengthened; the worker already contained this input. No untriaged code finding remains from this pass.

- Final backend build: passed, zero warnings/errors.
- Final format verification and diff check: passed.
- Full isolated PostgreSQL/backend suite: **2,117 passed; 0 failed; 0 skipped**, 5m14s.
- Final server image: built; actual native JavaScript/dynamic-tool callback/shutdown smoke passed.
- Nine structured-completion schemas: installed provider CPU validation and compact grammar compilation passed.
- Three bounded live diagnostics: total 2,708 prompt and 263 completion tokens. Goal schema completed successfully; compact skill discovery completed successfully; semantic-review discrimination inconclusive. No additional calls or retry loops.
- Full logs and final image identity: `evidence/live-audit-2026-09-08/remediation/`.

Changes remain uncommitted; no Kubernetes deployment or provider restart was performed. Activation and post-rollout checks remain separate: deploy Harness, recreate Gemma using its validated source configuration, then verify normal JSON-schema skill delivery and active-goal/native-tool lifecycles. Skill mode remains disabled and goal mode shadow. Do not interpret these local/diagnostic checks as unrun production lifecycle coverage.

## Second once-over — in progress

Scope: current dirty changes and related callers, startup/transaction/scope lifecycle, goal catch-up, learner parsing/accounting/publishing, provider schemas, native host/admission and diagnostic cleanup. Reuse existing live/provider/compiler evidence; no inference or production mutations in this review.

- Confirmed correction needed: initialization could import an already-held uninitialized goal ledger but leave failed_generation equal to dirty_generation, keeping it excluded from catch-up. Clear the failure hold only on the first initialization transition; preserve initialized authoritative holds. Add regression and scope/batch coverage.
- Fixed smoke-only cleanup race: a child exiting between returncode observation and terminate/kill must not mask the primary protocol error. Catch only ProcessLookupError around those signals and still join. Existing-image success smoke and early-exit failure fixture passed.
- Corrected earlier scalar-response claim after tracing the actual caller: ExpandAsync already validates Shape before Expand. The helper guard remains valid, but no production host-crash claim is supported.
- Learner review traced malformed fields/Unicode, candidate bounds, finish/usage classification, durable failure/retry/publish consumers and UI failure rendering. No further concrete production defect found in these paths. No speculative parsing framework, additional model stage, or provider call added.

Second-review implementation is frozen. The goal fix clears `failed_generation` only where `NOT initialized`; a previously failed import can enter catch-up, while initialized held ledgers retain their hold. Focused PostgreSQL gate: **7 passed, 0 failed, 0 skipped**. New batch fixture covers 65 eligible isolated scopes across the 64-row boundary, an initialized held scope, unknown history, and an empty ordinary scope across two initializer runs. The fixture initially omitted required message run_sequence; corrected to the canonical zero sequence before the passing run. No production contract was weakened.

Second-review build passed with zero warnings/errors. Full backend suite and format gate in progress. Existing native image smoke remains valid because the binary/image contract did not change; only diagnostic cleanup did. All provider schema/prompt/config inputs remain unchanged, so prior compiler/live evidence is reused. No inference, deployment, provider restart, or shared runtime settings changes in this pass.

### Second-review final checkpoint

All review findings resolved and checked. Full backend/PostgreSQL suite: **2,118 passed, 0 failed, 0 skipped**, 5m15s. Build, format verification and diff check passed. Native smoke success and early-exit failure cleanup passed using the unchanged native image. New evidence logs are `evidence/live-audit-2026-09-08/remediation/once-over-{build,focused,full,format}.log`. No new provider calls or runtime mutations.

The latest C# source is built and tested; the earlier container image was reused only to validate its unchanged native binaries. Build a new release image before deployment. Previously recorded production rollout, provider restart, and semantic-review quality limitations remain unchanged.

## Release 271ec8a

User authorized commit, push, rebuild and Kubernetes redeployment, explicitly holding the provider restart. Source commit `271ec8a6e3d43d57bfad16dae544c918a518275d` was pushed before rebuilding all three images. Images imported and verified on all three schedulable nodes; canonical manifests now reference this source. Server and web rollouts passed; all containers ready with zero restarts and image configuration digests matching build output. LAN page/live/ready endpoints returned HTTP200, deployed native dynamic-tool smoke passed, and post-apply manifest diff is empty. Deployment configuration tests9passed; rebuilt sidecar launcher lifecycle tests passed.

Read-only postdeployment verification:33/33 ledgers initialized; Beginnings DB/API exposes its six original goals. Skills remain disabled, goals shadow, shared Gemma provider unchanged. At the captured catch-up snapshot there were4 successful new observations,1 invalid-completion-envelope failure, and1 pending observation; do not claim complete catch-up or attribute the failure to whitespace without evidence. Retain that provider-response finding for subsequent investigation.

Provider container StartedAt remains2026-09-05T15:54:25.45427788Z. Its prepared Compose whitespace setting has not been activated. The explicit restart hold remains in force. Release receipts: `evidence/release-271ec8a/`; build/import/rollout logs retained under `/tmp/harness-release-271ec8a-*`.

## Provider restart verification

User manually restarted Gemma. Container StartedAt is now2026-09-08T23:28:21.580854104Z and its actual command includes `--structured-outputs-config {"backend":"xgrammar","disable_any_whitespace":true}`. One unchanged128-token replay of the original failing discovery diagnostic through normal JSON-schema response_format completed HTTP200/stop with all four expected fields and no routines, using441prompt+32completion tokens (13.61s wall time including queue/compilation). Prior identical diagnostic exhausted128completion tokens on unfinished structural whitespace. This validates the deployed whitespace correction through the normal API, not only the earlier equivalent-grammar probe. Harness readiness remains HTTP200. No held-job retries, skill enablement, goal-mode promotion, or additional provider changes were performed. Evidence: `evidence/release-271ec8a/provider-restart-check.json`. Semantic-review quality and complete goal catch-up remain separate verification limits.
