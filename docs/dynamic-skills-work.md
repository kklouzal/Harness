# Dynamic skills implementation

Scope: complete minimal historical transcript -> evidence-backed reusable procedure -> later scoped retrieval/context use loop. Include explicit historical mining, incremental new evidence, skill_lookup, additive guidance, summary exclusion, correction/privacy handling, bounded costs and simple operator controls. Implement locally; no deployment or live provider inference in verification.

Invariants: user requirements remain authoritative; learned procedures never authorize execution. Reuse immutable execution scope/goal state/recovery. Skills stay owner+agent scoped. Publication requires reviewed immutable content and still-valid source proof. Lookup is lexical and makes no generation/embedding call. Skill guidance never triggers a run, interrupt, compaction or provider restart. Required current input/tool pairs/media stay intact. Semantic work and retries remain bounded and durable; no repeated unchanged mining.

Implementation split: catalog/contracts/source validation; historical/incremental learner; projection exclusion; root integrates foreground delivery/tool, setup, minimal operator UI and all coupled consumers. Root owns exclusive backend verification.

Decisions: no helper execution/packaging, vector search, reranking, skill graphs, extra agent runtime, new provider default or independent context coordinator. Explicit agent-scoped historical mining uses the same pipeline as ongoing evidence. Feature starts without active foreground changes until operator mode selection.

Implemented: immutable catalog/revisions/source hashes; owner modes; historical and new-evidence cursors; discovery/distillation/independent review; bounded original-source expansion and unresolved proof references; transactional publication/use; lexical lookup; typed automatic delivery at run start or actual context rebuild; summary/goal exclusion; retirement/privacy; minimal agent-editor controls.

Review decisions: no late automatic additions anchored into an already dispatched prefix. Explicit skill_lookup supplies procedures during active native iterations. New automatic guidance is optional until dispatch; exact token/transport pressure excludes it from compaction triggers. Source withdrawal cancels affected runs and invalidates continuation. Submission uncertainty stops dispatch; post-success acceptance accounting cannot discard successful provider output. Learning uses only settled source windows and yields admission to foreground work on the same provider authority.

Checks: focused integration85/85 passed. First full backend pass2053/2059 found only old tool-catalog expectations/budget scope; updated exact names and added a separate512-byte cap for skill_lookup while preserving the existing catalog allowance. Latest build:0 warnings/errors. Frontend278/278 and production build passed after retry control. Execution launcher lifecycle checks passed. Full backend rerun passed2060/2060 (4m47s); after the final malformed-Unicode boundary fix and concise tool description, focused skills/transcript tests passed49/49. Final rebuild passed with0 warnings/errors and final format verification passed. No live generation, production DB change, deployment, or measured real-world skill-quality claim.

Final review fixes: original-source byte partitioning without cursor loss; actual memory/context artifact exclusions; reviewed evidence-proof union; mode/epoch dispatch guard; lost-acknowledgement attempt exhaustion settles instead of busy-looping; privacy/receipt lock order; successful foreground output survives optional accounting failure. Batched source locks replace up to192 lookup round trips with at most2. Comparison prompts serialize each related procedure once, and exact admission reuses an identical base token count. Removed provisional draft-schema compatibility statements after isolated test schema upgrade; feature has not been deployed.

Complete: implementation, integration, final diff inspection, and required verification. No pending implementation tasks. User documentation is docs/dynamic-skills.md. Intentional boundary: detached job output without a canonical tool receipt is not mined, and native opaque occupancy is not claimed to be known.


Final commands/results:
- `dotnet build Harness.slnx --no-restore`: passed,0 warnings/errors.
- `scripts/with-kubernetes-test-postgres dotnet test --solution Harness.slnx --no-build`:2060 passed,0 skipped; exclusive isolated harness_test database, no production DB writes.
- Final focused `--filter-class '*Skill*' --filter-class '*HarnessTranscriptTests'`:49 passed after final parser hardening.
- `dotnet format Harness.slnx --no-restore --verify-no-changes` and `git diff --check`: passed.
- `npm test`:278 passed; `npm run build`: passed.
- `bash scripts/test-exec-launcher`: passed (including intentional failure diagnostics).
- No live provider inference or deployment. Real-world learned-skill utility remains unmeasured. Learning needs an existing compatible text-completion/prompt-metrics curator; native chat alone does not supply those capabilities.

## Exhaustive follow-up audit

User requested an independent end-to-end once-over after implementation. Independent learner, catalog, and projection/UI reviews are complete; root inspected and integrated their changes. Prior completion/checks above describe the baseline implementation, not this audit.

Confirmed fixes:
- Exact combined JSONB state admission prevents repeated generation after oversized state; cursor updates occur only after an accepted job update.
- Frozen source descriptors reload behind the conversation fence; source cleanup remains effective after learning audit retention expires.
- Historical mining retains its original opt-in cutoff; canonical exec_status output tails are eligible evidence.
- Explicit revision-checked shadow activation makes reviewed procedures usable without new inference; short technical queries work; byte-identical active/shadow duplicates are suppressed while new support can replace retired methods.
- Publication source validation and evidence inserts are batched; deletion acquires skill before run to match correction/withdrawal order.
- Optional selection outages preserve loaded guidance, replay uncertainty stops dispatch, and durable delivery ordinals preserve exact guidance order.
- Required goals and provider carrier bytes displace optional guidance; context rebuilds query the latest user task; maintenance and runtime agree on compacted lookup receipts.
- Browser controls preserve confirmed mutations when refresh fails, clear deleted bodies immediately, and expose exact revision activation and accurate attempt labels.

Candidates rejected: extra worker/services, semantic retrieval/model calls, direct detached-job crawling, guessed native usage, and fabricated reconstruction of undeployed draft cursor state. Existing deployment is single-replica Recreate, matching the single-learner assumption. No live inference, production mutation, or deployment.

Checkpoint: integrated focused backend81/81 passed; final full backend2071/2071 passed with0 skipped in4m41s, including the last historical-cutoff/background-output regressions. Final build passed with0 warnings/errors; frontend278/278, production build, Chromium smoke, and launcher lifecycle checks passed. Final format verification and git diff --check passed. Audit complete with no pending in-scope fixes. Stitched mocked regression covers source mining -> discovery/distillation/review -> shadow artifact -> explicit activation -> lexical lookup -> exact reviewed context bytes without extra model calls.


Audit verification commands:
- `dotnet build Harness.slnx --no-restore`: passed, 0 warnings/errors.
- `scripts/with-kubernetes-test-postgres dotnet test --solution Harness.slnx --no-build`: 2,071 passed, 0 skipped, 4m41s; isolated harness_test PostgreSQL.
- `dotnet format Harness.slnx --no-restore --verify-no-changes` and `git diff --check`: passed.
- `npm test` and `npm run build` in web: 278 passed and production build passed.
- `npm run test:skills` with HARNESS_TEST_CHROMIUM_EXECUTABLE selecting existing cached Chromium: passed; local API mocks, no external requests.
- `bash scripts/test-exec-launcher`: passed.

No live provider inference, commit/push, or deployment performed in this audit. Model review establishes evidence_reviewed, not execution or transfer utility. Native implicit guidance reuse remains conservatively uncounted when opaque continuation contents cannot be proven. Process loss after a provider response can require bounded repeated generation; durable attempts prevent an exactly-once claim or unbounded retries.


## Final independent audit

Independent reviews of learning coverage/scheduling, catalog withdrawal, and actual provider context found and remediated additional edges:
- Bounded scope scanning now distinguishes progress from global idleness, preventing a30-second delay per empty scope.
- Unavailable retired tool payloads are excluded before mining and reloading.
- An interrupted source-changed packet re-reads its surviving original IDs/current hashes in the original mode and restarts discovery; obsolete candidate/reads are discarded, charged call audit remains. All-deleted sources settle without inference; completed and mode-stale packets are not reopened. A corrected source can later receive bounded repeated discovery through the ordinary forward cursor; no cursor rewind or new coverage ledger was added.
- Deferred lookup deduplication requires exact id/revision/hash/body presence in actual typed guidance or a correctly paired full lookup result. No audit-row or native-retention inference. Already-available metadata carries no body and does not add a delivery-use receipt. Same-iteration repeated lookups are exercised through RunWorker; native still receives full bodies.
- Automatic admission skips an oversized candidate and continues to smaller complete procedures.
- Shared retained-scope SQL separates current-guidance cancellation/reset from archival body redaction after actual compaction.
- Sequential summary tool-call classification preserves genuine execution evidence when a later tool reuses a lookup call ID.

Integrated review complete; full backend verification, final formatting verification, and git diff --check passed. No pending identified in-scope fixes remain. Focused98/98 passed before the last learner regressions. Latest focused100/101 passed; the sole failure was fixture creation duplicating the existing automatic ordinary-scope trigger, now corrected. Retired-source fixture also follows the real summary/120-day retirement constraints. No production validation was weakened. Final build0 warnings/errors. No live inference, deployment, commit or push.


Final independent audit verification:
- Final build: 0 warnings/errors.
- Full isolated PostgreSQL backend suite: 2,080 passed, 0 skipped, 4m48s (`/tmp/harness-skills-last-audit-full.log`).
- Corrected learner regression class: 8/8 passed; earlier integrated focused pass98/98 passed before the final learner additions.
- Current frontend files are unchanged from the prior verified278-test/build/Chromium pass; no additional frontend behavior was introduced.
- No new service, model call, cache, or coverage ledger was introduced. Context deduplication reads actual outgoing messages; correction recovery preserves the existing job/audit and bounded forward cursor.
- No live inference, production mutation, commit, push, or deployment. Real-world transferred utility and opaque native provider retention remain unmeasured.


## Specification reconciliation after final code audit

Scope: read-only comparison of the dynamic-skills portions of Harness-goal-ledger-dynamic-skills-implementation.md against current source, using the verified audit baseline. No implementation changes or new test runs; earlier checks remain evidence for unchanged behavior, not proof of full specification coverage.

Recommended corrective follow-up:
- INT-09/INT-32/17.1: separate qualifying current need from physical body delivery. Explicit successful already_available lookup should renew once per tool-call receipt; incidental retained-guidance replay should not renew on every new run. Preserve body deduplication.
- 17.2: routine inactivity expiry needs bounded in-flight/current-need protection and must not act as privacy cancellation. RetireInactiveAsync currently deletes whole skills through the withdrawal trigger. Add bounded cleanup for unused/unreferenced superseded bodies and obsolete use receipts while retaining required proof/deduplication invariants.
- RET-02/18: implement an explicit bounded lookup deadline rather than relying on general database/run cancellation. Preserve retained context on optional-selection failure.

Documented coverage additions worth considering separately:
- EPI-01: eligible settled windows within long active invocations; current learner waits for no queued/running run.
- INT-10: terminal detached execution evidence even when no canonical exec_status read occurs; current input authority is messages/tool rows only.
- EPI-02/MIN-02: bounded related setup/validation and explanatory goal context; current fragment reads expand only already-frozen source IDs.

Keep current minimal departures: no advisory steering coordinator, speculative coverage/negative-cache framework, embeddings/reranker, helper-program subsystem, extra system-role path, or distributed lease service for the single-worker deployment. Exact current-prompt presence is sufficient for already_available without a public contextWindowId. Bounds may intentionally differ from the proposal when documented and tested.

Remaining validation from RET-02/23: small representative held-out applicability and transferred-task evaluations with matched provider configuration and cost accounting. Deterministic/mock tests do not establish net real-world benefit. No live inference authorized or performed in this comparison. Update proposal scope before claiming complete compliance with every SHALL.


## Completion of specification coverage (complete)

Authorized scope: qualifying-use/retention fixes, two-second lookup deadline, active settled-iteration mining, detached terminal evidence, bounded attributable setup context, and representative model validation. Preserve exact source provenance, owner/scope boundaries, foreground admission, fixed mining budgets, and no inference in retrieval. Independent agent ownership: catalog retention/proof, context accounting, learning coverage; root integrates lookup deadline and exec snapshots and exclusively runs backend builds/tests.

Decision: persist bounded immutable background-job observations only for opted-in owners; finalized worker output has explicit status, while restart interruption cannot claim final output. Reuse confined workspace reads and existing worker, no crawler/service. Backfill in bounded idle batches. Current goal state is not historical explanatory evidence; use attributable canonical prior user context instead. Baseline2080 backend tests passed before these edits, frontend unchanged.


Coverage checkpoint: first focused run76/80 passed; active-packet owner deletion exposed a real invalidation-trigger cascade FK failure, now guarded by surviving execution-scope parent. Three subsequent failures selected the leaked fixture; removed only that known owner from isolated harness_test after installing the corrected trigger. Regression explicitly deletes an owner with an active packet. Retention review also fixed post-lock snapshot races, protected-candidate starvation, and selective lookup-item redaction. Current-need protection follows actual provider request timeout+10s, not arbitrary2min. Exec snapshots honor historical opt-in under settings lock, distinguish retained logs from drained completion, and use database recovery boundary. Durable nullable output_drained marks settled/unknown output for restart-safe cancellation metadata. Capture budgets are2s; queued execution is admitted before idle backfill.

Bounded live model evidence is retained in docs/evidence/dynamic-skills-utility (script, exact original manifest/requests/responses, summary). Seven fixed local vLLM Qwen calls; 3,793 prompt+1,071 completion tokens, all usage known. Discovery/distillation/review approved one cursor-pagination procedure. Matched deterministic held-out replay: baseline1/2 correct (missed terminal empty-page request in offset case), guided2/2 correct; applicable task tied. This small single-sample probe does NOT establish broad net utility, real-world execution benefit, safety, or statistically significant performance. It bypasses product provider admission and catalog selection; deterministic integration tests cover those paths. Original3 responses safely reused after fixing probe-only assumption that approved reviews require empty issues; product correctly permits bounded review commentary. No extra provider calls or product relaxation.


Final review decision: do not infer provider absence from a retention-redacted lookup body. An expired receipt still identifies previously delivered text that an in-flight/native provider can retain until normal compaction. Privacy/correctness withdrawal therefore keeps conservative scope references until the existing adopted-compaction cutoff; exact-body presence for lookup deduplication is intentionally a different, stronger proof. Rejected a proposed body-only withdrawal filter because it would weaken privacy containment.

Second focused pass82/84: only two evidence-fixture lifecycle timestamp races failed (separate volatile clock evaluations), corrected with one statement timestamp. Latest evidence class5/5 passed. Final full backend suite and format verification are in progress; no production database mutation, commit/push, or deployment.


Final verification: implementation and all identified in-scope corrections complete. Full isolated PostgreSQL backend suite2,092/2,092 passed,0 skipped,5m04s (`/tmp/harness-skills-coverage-full.log`). Latest build0 warnings/errors (`/tmp/harness-skills-coverage-build.log`); format verification passed (`/tmp/harness-skills-coverage-format-verify.log`); git diff --check passed. The final withdrawal clarification is a SQL comment only and does not change verified execution semantics. Frontend and launcher files are unchanged from their previously verified278-test/build/Chromium/launcher checks. No further model calls beyond the bounded seven-call probe. No production data mutation, commit/push, or deployment performed. No unresolved identified implementation defects; broad field utility remains an empirical rollout question, not an assertion established by this small probe.


## Exhaustive dirty-file audit (complete)

Scope: all current tracked/untracked changes and direct lifecycle/provider/storage/UI dependencies. Reuse prior2092-test baseline for unchanged contracts; root owns RunWorker/UI/integration and all backend builds/DB checks, independent agents review catalog, learning/job evidence, and context/compaction. Confirmed follow-ups: bound automatic selection's mode read; replace fictitious absolute provider timeout pin with actual dispatch/run lifecycle protection (real deadline is renewable inactivity); preserve source+delivery metadata when superseded bodies expire; confined read-only job evidence acquisition handles unusable workspace and binary NUL; preserve primary provider failure if accounting times out. No new model calls planned: existing seven-call utility artifact remains valid limited evidence, not broad benefit proof.


Audit integration checkpoint:117 focused backend tests passed before final dispatch-time admission fix; frontend278/278, production build and Chromium skills smoke passed. Implemented admission recheck immediately before generation; known-undispatched attempt atomically becomes deferred with zero usage, refunds retry once, and uses existing30-second deferral. Schema upgrades the bounded call status set idempotently. No provider calls beyond prior probe. Kept earliest stage admission to avoid needless preflight work during known foreground use. Confirmed no semantic changes to native implicit-presence assumptions or compaction privacy cutoff.

Current fixes also unify activity eligibility on GREATEST(activated_at,last_used_at) with exact-boundary inclusion across lookup and dispatch; remove cleanup DB calls after known protection release; exclude cleared payloads from the expiry index; UI now describes settled evidence rather than only completed conversations. In-flight pins are lifecycle/count bounded and released by provider finally/acceptance or existing run settlement/recovery, matching renewable inactivity timeouts without adding heartbeat writes or changing provider execution deadlines. Source-correction regression covers obsolete body purge with original source and opaque delivery links retained.


Final audit verification: full isolated PostgreSQL backend suite2,097/2,097 passed,0 skipped,5m00s (`/tmp/harness-skills-exhaustive-full.log`). Dispatch/admission regression class5/5 passed after idempotent deferred-status schema upgrade. Build passed with0 warnings/errors (`/tmp/harness-skills-exhaustive-build.log`); format verification and git diff --check passed. Frontend278/278, production build, and Chromium skills smoke passed (`/tmp/harness-skills-exhaustive-web-tests.log`, `/tmp/harness-skills-exhaustive-web-build.log`, `/tmp/harness-skills-exhaustive-browser.log`). All independent review ownership returned complete with confirmed findings integrated; no known unresolved in-scope findings remain. Existing7-call model probe was not rerun because this audit changes storage/lifecycle/admission, not the evaluated cursor procedure; its original source manifest remains explicit and broad field utility remains unproven. No production writes, deployment, or commit/push performed by this audit.


## Authorized release and shared goal provider (complete)

User authorized committing/pushing all changes and rebuilding/redeploying canonical Kubernetes. Skill learning now resolves the owner's explicit goal-ledger provider on each stage, matching goal analysis without a separate setting or fallback. The integration registry rejects memory-curator selection to enforce this contract. Reuse the completed 2,097-test audit; rerun affected worker integration tests, build, and formatting before release.

Release provider change verified: affected worker integration class5/5 passed; build0 warnings/errors. Full feature baseline remains2,097 backend and278 frontend tests plus browser/build checks. Source release and three-image Kubernetes rollout follow; no additional inference requested for verification.

Canonical release6f18e21 is deployed and healthy. Initial rollout exposed an existing restart migration trigger conflict after compaction; fixed by skipping already-migrated scopes before INSERT, with full initializer restart regression. Final full backend2,098/2,098 passed,0 skipped,5m33s (`/tmp/harness-release-final-full.log`); final build/format passed. Three corrected images imported and verified on all schedulable nodes; server2/2 and web1/1 ready with0 restarts, readiness/runtime HTTP200, no startup failure markers, nine served assets and HTML match the image, post-apply diff empty. See deployment-de762d3-work.md for initial failure and corrected release evidence. All source/manifests pushed; no live inference initiated for validation.
