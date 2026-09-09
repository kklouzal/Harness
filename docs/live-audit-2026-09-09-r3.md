# Harness live audit R3 — 2026-09-09

Status: completed with open findings. Canonical deployment source `d2d6794`; repository baseline `404effc`. This is a bounded comprehensive audit across representative feature paths, not proof of every possible path. No product remediation is part of this pass. Evidence under [R3 evidence](evidence/live-audit-2026-09-09-r3/).

## Controls and invariants

- Preserve the user's provider selections: Qwen3.8 27B for chat, compaction, curation, goals and skills; separate existing embedding/STT/TTS/image providers.
- Baseline modes: goals shadow/no canaries; skills disabled. Temporarily enable conversation-scoped active goal canary and skill shadow/active for the owned test. Restore exact baseline modes and canonical deployment afterward.
- Isolated audit agents, conversations and workspaces; only real model/tool evidence. No direct database mutation, fabricated skills or tool receipts. Read-only SQL may supplement API evidence and cost accounting.
- No external channel messages, login changes, credential disclosure, upstream restarts, production clock manipulation or unnecessary context flooding. External connectors without authorized test recipients get read-only coverage, not claimed functional success.
- Keep live generation bounded and mostly serial; distinguish model failure, Harness defect, caller error and unsupported/unexercised capability. Record known usage without assuming missing usage is zero.

## Coverage plan / ledger

| Surface | Status |
| --- | --- |
| Deployment, provider settings/capability, health, Settings browser | 23 HTTP reads + eight browser panels passed; see surface evidence |
| Agent/conversation/cron CRUD and wiki read boundaries |43 HTTP checks passed; owned objects removed; no generation |
| Automated backend/frontend and component regression gates | 2,175 backend + 279 frontend passed; media/skills component browser checks passed |
| Active goal creation, refinement, lifecycle, projection and failure containment | Passed create/refine/pause/resume/verify/satisfy, stable identity and projected guidance; active failure containment has automated coverage only |
| Real coding/tools and historical skill mining | Real failing/repaired CSV source; two genuine shadow skills published; history enrollment deduplicated |
| Skill quality, independent transfer, shadow/activation, lookup/deduplication, withdrawal | Lifecycle/independent transfer/deletion passed; native full/full and deferred already_available verified; quality/schema findings remain |
| Deferred/native tool paths, resume, file integrity, background/interactive lifecycle, cancellation/steering | Native resume/file hash protection/interactive exit7 passed; steering returned restart and cancelled; ordinary/background exec not exercised |
| Context/manual compaction and retained guidance | context_status + safe manual no-op passed; 348s observer delay found; no successful pressure compaction induced |
| Media viewing/previews, local browser, attachment and speech/image variants | Blind image/video + actual expanded previews + image generation/delivery passed; TTS connection refused; native browser/STT/voice unexercised |
| Memory write/retrieval and user-question/cron execution | Immediate pending memory retrieval passed; bound answer accepted; one-shot cron executed/cleaned up; curation and consumed answer not established |
| External channel delivery/voice, long expiry, broad concurrency/scale | limited to available safe coverage; explicit gaps retained |
| Restore modes, settle owned work, final accounting/health | Restored; ready; canonical diff0; no owned active runs/jobs/skills or pending goal observations; final accounting captured |

## Baseline observations

- Existing modes intentionally suppress active guidance: shadow goals and disabled skills are configuration, not provider failures.
- Historical channel failure/indeterminate counters predate this audit; no new channel failures were observed. Dream backlog ages matched the configured unsealed-tail policy, so neither counter alone establishes a new defect.
- Local Playwright default browser version is absent; explicitly selected installed Chromium1234 supports smoke tests. Tooling setup limitation, not an application defect.

## Findings / follow-up ledger

### R3-01 — Interactive receipt conflates tool success with process exit (medium)

The controlled naive CSV parser visibly raised an assertion. Its model-facing interactive result truthfully said `running`, `exit_code=null`, but the public tool receipt showed `succeeded`, `exitCode=0`. This is deliberate mapping in `RunWorker.InteractiveAuditResult`, so it is a presentation/receipt contract issue, not evidence of a lost terminal failure. Avoid displaying an invented terminal process exit; preserve the distinction between successful session launch/poll and subprocess outcome. [Independent investigation](evidence/live-audit-2026-09-09-r3/regressions/followup.md).

### R3-02 — Prior native usage replay race remains unclosed (medium, historical)

Three R3 native goal turns succeeded using the same continuation with distinct turn IDs. This establishes real resume coverage but does not close R2 N1: source still validates historical usage events against the current active turn without deterministic replay coverage. Retain the original issue and require a bounded historical-event regression. No recurrence in these three turns. [Evidence](evidence/live-audit-2026-09-09-r3/regressions/followup.md).

### R3-03 — Goal admission latency needs a responsiveness decision (observation)

Initial active goal observations took 59.104s and 70.251s; complete foreground turns took 63.808s and 73.497s. Stored timings do not isolate provider inference from Harness overhead. Correct goal guidance arrived, but synchronous admission materially delays first response. Do not skip correctness barriers or add retries without measuring where the time goes. [Timing analysis](evidence/live-audit-2026-09-09-r3/surface/followup.md).

Historical channel counters have no new failures during this audit; they are not classified as a new regression. Skills historical enrollment returned four scopes, and repeating it returned zero, proving request deduplication. CSV source contains a real expected failing parser and a verified standard-library repair; no synthetic receipts were inserted.

### R3-04 — Shadow goal observation blocks foreground/checkpoints (high)

Post-audit direction: the user explicitly requires shadow to match active blocking behavior. Removing these waits is no longer a proposed remediation. The approved follow-up establishes matching user-input/tool-boundary/checkpoint barriers and failure handling; see the [work ledger](r3-approved-remediation-work.md).

Runtime describes shadow observation as nonblocking, but the scheduled noncanary conversation spent 24.935 of 27.675 seconds awaiting its initial observer. More severely, native manual `context_compact` remained pending 348.318 seconds; source awaits goal observation before completing the checkpoint. The eventual safe `no_eligible_history` receipt arrived about 14ms after the delayed observation finished. This did not run a successful compaction and does not establish compaction-provider latency. [Shadow policy evidence](evidence/live-audit-2026-09-09-r3/surface/followup.md), [native evidence](evidence/live-audit-2026-09-09-r3/native/).

### R3-05 — Qwen hidden goal failures on the longer tool scenario (high)

Unlike the successful small goal lifecycle, the native tool scenario produced two failed Qwen goal attempts, including a 4,096-token output limit. The other rejection requested goal context that had no additional available information; full attempt and usage evidence is retained in the native audit. Preserve these as current failures; successful function shape/lifecycle tests do not close model or observation-policy failure paths. No retry beyond Harness's built-in behavior was requested by the audit.

### R3-06 — One-shot cron cleanup races terminal goal observation (medium)

The one-shot run fired once about 20ms after its due time, returned exactly `R3_CRON_OK`, and cleaned up. Its terminal hidden goal attempt was pending when the conversation was automatically deleted. This establishes a lifecycle/accounting race risk, not a measured amount of wasted inference. Cleanup checks terminal run state without waiting for the observer started after that state. [Cron evidence](evidence/live-audit-2026-09-09-r3/cron/findings.md).

### R3-07 — Learned procedure retains unnecessary demonstration baggage (low)

The genuine CSV skill is coherent and evidence-grounded, but labels naive-failure reproduction optional in its procedure while listing that failure unconditionally in verification, and retains an audit-specific success-marker example. Normal transfer should verify the corrected operation without needing to recreate a known failure. Treat this as a narrow generalization/prompt-quality improvement, not rejection of the working skill. [Reviewed document](evidence/live-audit-2026-09-09-r3/skills/document-reviewed.json).

Live multimodal result: Qwen correctly described blind PNG shapes/positions and six-second video temporal sequence. Actual expanded persisted image/video bubbles decoded in the browser; video frame samples at 1/3/5 seconds independently matched yellow/magenta/cyan. [UI evidence](evidence/live-audit-2026-09-09-r3/media-ui/README.md). The original media turn used valid staged workspace paths without attaching their IDs to that message (audit caller omission); text attachment association is being tested separately.

### R3-08 — Failed-generation hold is bypassed after waiting for observation lock (high)

Confirmed in two conversations. The services foreground attempt repeated identical cursor/hash/base progress/provider configuration immediately after a background attempt failed and set `failed_generation = dirty_generation`. Native attempts `ade1c2bb → 9e63aef4` also duplicated identical evidence and each consumed 10,818 prompt + 4,096 completion tokens. Pending-worker selection checks the hold before the semaphore, while `BeginAsync` does not recheck it at actual admission. This proves redundant inference, not an infinite loop. Subsequent attempts with a genuinely new user answer are distinguished and are not counted as this defect. [Exact state/source evidence](evidence/live-audit-2026-09-09-r3/surface/failure-suppression.md).

### R3-09 — Configured TTS endpoint refuses connections (closed: intentional outage)

The real `tts` call failed before HTTP processing at `192.168.1.50:8005/v1/audio/speech`; read-only checks from the workspace and Harness pod also received connection refusal. The specific host-side cause is not established. This is not a Qwen function-argument failure. No restart or retry generation was attempted. [Transport evidence](evidence/live-audit-2026-09-09-r3/services-tts/findings.md).

Post-audit clarification: the user confirmed that both TTS and STT containers are intentionally offline. No Harness remediation is indicated by this result; speech/voice validation remains deferred until those services are available.

### R3-10 — Skill mining status conflates stale work with retryable failure (low)

The mining API reported one failed job with no last failure, but the underlying job was `stale`, attempts zero, and had no failure category. The UI offers retry for this aggregate while the retry endpoint selects only `failed` jobs. Stale publication fencing is correct; status/action wording should distinguish it from held provider failures. [Evidence](evidence/live-audit-2026-09-09-r3/surface/failure-suppression.md).

Additional successful service checks: text attachment association is now explicit and persisted on the user message; generated PNG was persisted with hash/attachment/workspace path and viewed through media_view; memory remember returned a searchable pending receipt and search/get retrieved the exact isolated sentinel. These establish immediate retrieval, not completion of asynchronous curation. Final assistant attachment delivery and matching download hashes also passed.

### R3-11 — Native ordinary exec discovery needs a targeted integration check (unresolved)

Two native model scenarios claimed ordinary exec was unavailable. One attempted nonexistent `tools.exec_command` and stopped before Python; `exec_interactive` works. Source sends `HarnessToolCatalog.All`, including `exec`, through dynamic-tool registration without filtering. This is not proof of actual tool omission; name/namespace collision, discovery behavior, and model error remain alternatives. The audit's non-interactive-only transfer instruction compounded the gap and was corrected for a final bounded interactive transfer. Preserve a focused real native discovery smoke as follow-up rather than declaring ordinary/background exec passed. [Native ledger](evidence/live-audit-2026-09-09-r3/native/summary.md), [skill ledger](evidence/live-audit-2026-09-09-r3/skills/README.md).

The generated image and associated text downloads both returned HTTP200 and matched stored SHA-256. Root independently viewed the PNG and confirmed a red circle on white. Unassociated PNG/video upload fixtures were removed after their media-view tests; the associated text and generated image remain in the evidence conversation.

### R3-12 — Skill review promotes an unsupported capability diagnosis (high quality concern)

An automatically published missing-runner skill cites only user/assistant messages and turns `TypeError: tools.exec_command is not a function` into the conclusion that the requested runner is unavailable. That error establishes that the attempted callable did not run the target program; it does not establish that Harness's differently named `exec` capability is absent. The cited packet contains no authoritative metadata/error receipt establishing absence. The procedure lacks the wrong-name/correct-callable branch and unconditionally reports unavailability. Keep the sound distinction between pre-execution and target-program failure, but require appropriate evidence for the capability claim before publishing it. A separate lookup-reporting skill is corroborated but mostly restates an audit prompt, raising a lower-priority reuse/quality concern. [Independent review](evidence/live-audit-2026-09-09-r3/surface/skills-quality.md).

### R3-13 — Skill discovery rejection is too coarsely classified to diagnose (medium)

Job `f473879c-4396-4f38-852c-07a21b98b86d` failed discovery with `invalid_response:invalid_schema` on its first attempt and was held. The Qwen call returned HTTP200 and reported 9,879 prompt + 1,200 completion tokens; transport completion does not imply valid submission. Available logs preserve the category but not the exact rejected field/shape, limiting targeted remediation. No audit retry was requested. Retain a safe bounded validation reason/path without exposing secrets or dumping unlimited provider content. [Evidence](evidence/live-audit-2026-09-09-r3/surface/skills-quality.md).

Post-audit source review: `SkillLearningContracts.Discovery` also categorizes a valid `capacityExceeded: true` response as `InvalidSchema`. The recorded category therefore does not prove malformed model output. Separate a capacity decline from schema violations and preserve a bounded diagnostic before selecting a schema or model remediation. See the [approval proposal](live-audit-r3-remediation-proposal.md).

Default Qwen deferred delivery passed end to end: accepted automatic delivery preceded both identical lookups, which returned `matched` / `already_available`, metadata only, without duplicate bodies. Native delivery deliberately returned full/full under the documented opaque-context contract. After soft retirement, a new native lookup returned `no_match`, no body, while old delivered context was retained by design. [Deferred receipts](evidence/live-audit-2026-09-09-r3/deferred-skills/summary.md), [native lifecycle](evidence/live-audit-2026-09-09-r3/skills/README.md).

## Coverage limits and controlled side effects

- No production context flood or pressure-threshold change was used to force summarization. The live manual compaction test safely returned no eligible history; actual summary quality under pressure remains unverified here, with complementary automated coverage.
- Native ordinary/background exec discovery remains unresolved. Interactive process completion/exit7 was verified; active background-job cancellation was not. Bound ask_user answer submission was accepted, but the follow-up was cancelled by steering's documented restart fallback before model consumption. No claim of in-place steering or completed replacement is made.
- External channel sending, live voice/STT (only wired through voice), push delivery, long-term expiry/retention, sustained scale and adversarial concurrency were not exercised against real recipients/production clocks. Read-only health/configuration and automated tests do not substitute for those live paths.
- Immediate memory write/search/get passed. Asynchronous curation/forgetting and long-term dream consolidation were not forced; the isolated fixture is explicitly labelled as test data.
- Skills mode is owner-wide. Its temporary enablement also processed two previously enrolled R2 audit scopes: four calls, 13,101 reported tokens, zero published skills. Those prior artifacts were not deleted or modified by the audit runner. One prior-agent goal observation also occurred. Capture these costs separately rather than attributing everything to the R3 fixture. [Cross-agent accounting](evidence/live-audit-2026-09-09-r3/main/other-agent-learning.txt).
- The audit intentionally omitted attachment IDs from the first media user turn by mistake; valid staged workspace paths still supported the real tool/media test. A later explicit text attachment association, download hash check, and actual generated-image assistant attachment passed. Staged PNG/MP4 cleanup did not break persisted media previews.
- All source changes in this pass are audit artifacts only. No product remediation, upstream restart, commit, push, or new-image deployment was performed.

## Final lifecycle and restoration evidence

The corrected transfer run `4897fafe-0929-4c08-8a77-53cbec362598` applied previously delivered CSV guidance after soft retirement to different headers/records. The actual command printed `R3_TRANSFER_VERIFIED`; a subsequent poll of the same interactive session established terminal success, exit0 and a completion timestamp. This verifies use of retained guidance, not fresh retrieval after retirement. The first transfer attempt had been blocked by the audit's non-interactive-only instruction and the model's wrong callable; that limitation was not misreported as a Python failure.

Hard deletion of the CSV skill returned204. Independent SQL showed no remaining skill/delivery records, cleared native continuation, and redaction of both prior full lookup bodies to unavailable/empty skills with a withdrawal note. Remaining skills belonging only to the R3 agent were captured and deleted; the final catalog is empty. No prior R2/user skill artifacts were deleted. [Final skill ledger](evidence/live-audit-2026-09-09-r3/skills/README.md).

Original settings restored at03:15:28UTC: goals shadow, zero canaries, skills disabled; provider configuration/role selections equal the saved baseline. The whole pod template equals the original; server and execution images remain `d2d6794`. Server readiness/database readiness and execution availability passed; Kubernetes rollout succeeded and canonical `kubectl diff -k deploy/kubernetes` exited0. No upstream provider restarted. [Restoration proof](evidence/live-audit-2026-09-09-r3/main/restoration-proof.json), [rollout](evidence/live-audit-2026-09-09-r3/main/restoration-rollout.log).

The final pre-restoration observer exhausted its output allowance. Its next terminal catch-up began03:14:07 and was cancelled by ordinary shutdown03:14:18; recovery created a new pending attempt03:14:29, demonstrating pending evidence survived. Cancellation is recorded separately from model failure, with unknown token usage retained as unknown. The recovery outcome and final accounting are captured below.

## Closure and reported resource use

Audit closed 2026-09-09T03:20:55.548225+00:00. Recovery attempt `b59b7185-fd5a-40ed-8ae7-28d1fd995eec` finished03:17:36UTC with the same output-limit failure and preserved pending evidence. Final queries show zero owned queued/running foreground runs, zero active exec jobs, zero cron jobs, zero remaining skills, and zero pending goal observations. Failed interpretation evidence remains held for remediation; no further audit generation was submitted. Conversations and explicitly labelled memory/file fixtures remain available for inspection. [Final cleanup/recovery](evidence/live-audit-2026-09-09-r3/main/final-cleanup-and-recovery.txt), [cron count](evidence/live-audit-2026-09-09-r3/main/final-cron-count.txt).

| Retained R3 category | Outcome | Known reported tokens |
| --- | --- | ---: |
| Foreground | 13 succeeded, 1 steering-restart cancellation | 508,361 |
| Hidden goal observations | 21 succeeded; 21 output-limit failures; 1 no-additional-context rejection; 2 cancellations | 410,546 |
| Skill learning | 16 response calls; 5 completed jobs / 4 publications; 1 held invalid-schema job; 1 stale job | 97,289 |
| Retained R3 total | Known usage only | 1,016,196 |

Separate captured overhead: deleted one-shot foreground10,012 tokens; prior R2 skill scopes13,101; prior R2 goal observation7,939. Combined known reported total across those categories is **1,047,248 tokens**. The deleted cron's goal usage, one cancelled foreground run, and two cancelled goal observations are not known; they are not counted as zero. These counters include repeated prompt processing, not unique context or a bill. Native cached prompt tokens reported329,216; image/audio/embedding/token-counting work and unreported usage are not quantified by this total. Correlated fixture observations and deliberate failure scenarios are not a production failure-rate estimate. [Accounting rows and query](evidence/live-audit-2026-09-09-r3/main/accounting-final.json).

Two independently confirmed same-evidence duplicate goal calls alone consumed26,831 reported tokens (the later outcomes are now known). This is a directly evidenced avoidable cost subset, not a claim that every failed observation was redundant. [Duplicate outcomes](evidence/live-audit-2026-09-09-r3/main/duplicate-outcomes.txt).

All ledger links and176 JSON evidence files were checked before closure; only audit documentation/evidence is dirty in Git. Findings remain open for a separate remediation pass. No product code was changed, committed or pushed.
