# Test1 / Beginnings: programming-session review

Reviewed 2026-09-08. Conversation `ce5d5550-7631-4a0c-91fa-5f73cb971a65`.

Scope: read-only production transcript/database inspection and current first-party source review. No production mutation, destructive reproduction, deployment, or implementation. Private raw exports are outside the repository. Current source describes present contracts; no deployed binary equivalence or historical provider-wire capture is asserted.

## Assessment

The session demonstrates useful sustained iteration, but preventable destruction and false confidence consumed substantial work. The strongest evidence points to erroneous commands, not spontaneous storage loss. Harness's native mutation safeguards worked; workspace-wide recoverability, environment clarity, and verification evidence are the larger gaps. Native-only safety cannot cover arbitrary shell writes.

There are 103 messages (3 user, 100 assistant), 178 tool calls across two runs, and 23 non-successful tool calls: 15 execution_failed, 6 failed, 1 malformed_arguments, 1 timed_out. Some failures are successful safety rejections. The development run spans September 7 15:49:30 through September 8 02:28:24 UTC (10h38m54s). It used the recorded vLLM Qwen 3.8 27B configuration.

## Confirmed incidents and interpretation

### 1. Wrong-directory cleanup destroyed sources

At 16:43:07 UTC, T012 derived its destination as `/`, failed copying/moving, and still ran cleanup against workspace-relative source directories. Earlier util.ts had been created under `scraprock/src`, so that cleanup explains its disappearance. The HTML was subsequently moved successfully by T013; the agent's earlier blanket claim that both files were lost was inaccurate.

At 18:22 UTC, T024/T025 independently listed app/index.html and all three TypeScript source files. At 18:24 UTC, T026 failed checks against ../../app, then unconditionally deleted `app` in the actual workspace root and printed “duplicate removed.” It exited zero. T027/T028 confirmed the actual app tree was gone. This is direct evidence of a destructive command, not a mount split or persistence failure.

The agent repeatedly assumed persistent shell cwd and confused HOME with workspace root. T006 explicitly printed the real root. Current exec starts each ordinary command in the workspace; HOME is its .home subdirectory. Native tools use workspace-relative paths. file_list hid the internal directories (T005 returned no visible entries with four scanned), which plausibly added confusion. Initial sources under .home are also excluded by the seeded .gitignore; no actual Git-related loss is established here.

### 2. A Python rewrite emptied game.ts

At 23:04:20 UTC, T084 first performed a valid in-memory replacement. Its next expression opened the same file for writing before reading it as an argument to write. Opening in write mode truncated the file first; the subsequent read returned empty content. T093 confirmed a zero-byte game.ts at 23:14:44. T095 independently returned the SHA-256 of an empty file.

The shell and bundle reported success. The bundle contained `new (void 0)()` (T090), and the standalone game module was only 15 bytes (T092). The agent regenerated the source instead of restoring an exact previous revision. T096 restored nonempty content at 00:02:35: approximately 58 minutes after destruction, with fidelity to the prior version unproven. Do not diagnose this as a native file_create truncation bug.

### 3. Whole-file generation and retries wasted work

Four creates were rejected because files already existed: T015, T018, T051, T095. T038 supplied config.ts's hash while targeting the now-missing game.ts. The safeguards correctly refused the operation.

T045 supplied exactly 30,000 characters of draw.ts, ending mid-expression. The receipt reports all 30,010 UTF-8 bytes written. All 19 successful file_create receipts match the UTF-8 byte length of their recorded content. Current parsing rejects oversized content; it does not truncate writes. The recorded argument was incomplete, but whether upstream generation was constrained or voluntarily stopped is not established by this transcript. The advertised 30,000-character operand limit and very large one-shot writes deserve a more usable incremental editing workflow.

There were six native file_edit calls, but no file_read calls. Many later changes used shell string replacements with no match-count assertion. Recovery repeatedly meant generating another large version from context. A full rewrite should remain available, but cheap preflight metadata and deterministic patch receipts would reduce expensive failed submissions and accidental omissions.

### 4. Tool success obscured failed work

T032 printed directory/file errors followed by OK and exited zero. T160 produced a Python AssertionError, then ran a successful bundle and was recorded succeeded. Many builds piped diagnostics into tail or grep. This follows normal shell status semantics, but a green tool bubble is easy to misread as a successful edit or test.

Do not infer universal failure from stderr or silently change all Bash semantics. Provide an explicit checked-script contract, clear process-status labels, and structured test/mutation results. Restoring recoverability is more reliable than trying to recognize every dangerous command string.

### 5. Browser evidence did not support several claims

T111 exercised simulation and clicked DOM cards through page.evaluate. The agent called the draft UI working at 00:45 UTC, but around 02:06–02:12 discovered the entire action overlay was hidden by its CSS class. Programmatic DOM clicks can bypass visibility; this test established underlying behavior, not a usable UI.

T170's repair check returned t1:null and hp:-1 because no repair target existed, yet the final response claimed repairs passed. Operator upgrade and forced death/restart did produce affirmative evidence. The final standalone artifact was checked over HTTP (T174), not demonstrated on every desktop platform or through a local file URL.

During the 01:13–01:31 “black screenshot” investigation, screenshot results were text paths, and no image_view was called. The agent sampled canvas pixels, changed the palette, attempted more captures, and returned a 9,899-character image data URL into text (T138). Native visual viewing resumed at T147. Current RunWorker likewise returns textual Playwright results; capturing alone does not submit pixels. There is no confirmed screenshot-rendering defect in this evidence. Snapshot receipts should explicitly distinguish captured from viewed and offer the appropriate media_view action. The newly implemented expanded preview helps humans audit actual visual submissions, but does not itself make capture results visible to the model.

T151 failed at its final return because b was undefined, after screenshot writes and page mutations had already executed. The agent inferred earlier capture steps had been interrupted, which the code does not support. Failed arbitrary scripts can have substantial completed side effects. Receipts should preserve known completed artifacts and avoid suggesting rollback.

### 6. Runtime contracts and memory quality added friction

Browser failures included TypeScript in JavaScript, window used outside page.evaluate, unavailable require, undefined variables, and an invalid requestAnimationFrame callback. A long soak exceeded the 75-second action limit. A nohup server was correctly killed as an untracked descendant (T057); a tracked replacement initially served the wrong directory before being corrected. Browser idle expiry was explicitly delivered and recovered from.

The compact tool contracts should make execution context, action deadline, cwd reset, and tracked background behavior explicit. Correct sandbox restrictions and lifecycle cleanup should remain.

T029 persisted a speculative, contradictory path mapping as immediately searchable memory. T034's attempt to revise it failed on an unsupported id property; T035/T041 instead added correction memories. These writes risk carrying an environment misunderstanding into future work. Runtime facts belong in authoritative environment metadata; hypotheses should remain task notes until verified, and corrections should supersede the original where the existing memory contract supports it. This review does not claim the stale memory was subsequently retrieved or caused another mistake.

### 7. Long runtime and context expenditure

The development run reports 25,271,927 cumulative prompt tokens and 294,484 completion tokens. These are accumulated provider usage, not simultaneous context occupancy or proved uncached computation. Cached-token and context-size fields are null. No conversation_compactions rows or compacted tool pairs exist for this conversation.

Recorded tool execution intervals sum to about 7m48s (including the planning run), far below the 10h39m development duration. This is a diagnostic, not a complete latency attribution: background work and provider stages need separate accounting. Large repeated source generations and full history are evident. Inspect per-provider-step input/output, cache hits, latency, and compaction decisions before changing thresholds or blaming infrastructure. The incoherent terminology and code appear early, so late context pressure alone cannot explain quality problems.

## Recommended sequence

1. **Recoverability across all workspace writers.** Evaluate bounded revision/checkpoint storage that covers native tools and exec, retains prior bytes, exposes diffs and selective restore, and protects recovery data from ordinary agent cleanup. Include untracked files; plain Git commits or native-only backups are incomplete. Specify exclusions, capacity, concurrent/background writers, capture boundaries, and restoration behavior. Never silently restore over later valid work. This is the most important design work; no particular storage implementation is selected without measurement.
2. **Small contract improvements.** Canonical workspace/cwd/HOME identity at run start; explicit nonpersistent shell state; optional validated workspace-relative cwd; clear browser JavaScript/page context and deadline; screenshot captured-versus-viewed guidance. Preserve concise prompts and existing sandbox restrictions.
3. **Safer editing and failure visibility.** Preserve atomic native mutation and hash checks, favor exact checked edits, expose before/after sizes and revision identities, and surface destructive diffs. An explicit checked-script mode can help propagate stage failures without pretending arbitrary shell execution is transactional. Avoid keyword blocklists or universal approval prompts as the principal solution.
4. **Evidence-driven development checkpoints.** Encourage an early minimal runnable slice, type checking where applicable, real visible user interactions, assertions that fail when setup is absent, immutable test/build artifact identities, and revalidation after edits. A structural observation is not a passed acceptance test. Repeated failed assumptions should trigger a bounded diagnostic/restore step rather than another large rewrite.
5. **Targeted evaluations and accounting.** Turn the recorded incidents into isolated regression scenarios: failed-copy cleanup, same-file read/write ordering, native conflict retries, hidden UI, missing repair fixtures, partial browser failures, capture without visual input, and correction memory. Evaluate the selected model/tool workflow on these before another long unattended programming run. Preserve autonomy; add recoverability and feedback rather than arbitrary time limits.

## Source references reviewed

- Native limits/parser: `src/Harness.Server/FileTools.cs:27`, `:365`; create conflict checks `:1056`; staged publication `:1086`; edit matching `:861`; process-local locks `:1161`.
- Workspace HOME and ignore rules: `src/Harness.Server/WorkspaceSettings.cs:45`; exec environment `src/Harness.Server/ExecTool.cs:463`; sandbox workspace write authority `src/Harness.Server/ExecSandbox.cs:161`.
- Browser model-facing contract: `src/Harness.Server/PlaywrightPageTool.cs:47`, `:71`; text-result forwarding `src/Harness.Server/PlaywrightPageRuntime.cs:191`; RunWorker Playwright branch `src/Harness.Server/RunWorker.cs:1962`.

## Checkpoint ledger

Completed: transcript inventory; read all messages and tool inventory; inspect all non-success results and successful destructive/verification calls; correlate current file/exec/browser contracts; independent read-only file-safety review; evidence-based recommendations. No fixes requested or applied. Unresolved: historical upstream cause of the exactly-30,000-character generation, whether any old screenshot pixels were actually black, exact provider-stage latency/cache behavior, and which recovery storage design meets the deployment's cost/consistency requirements.

## Durable evidence index

Times below are UTC. T numbers are local review ordinals sorted by run_sequence then sequence; UUIDs identify durable tool rows.

| Review | Time | Tool execution ID | Tool/status |
| --- | --- | --- | --- |
| T006 | 2026-09-07T16:28:26.527669+00:00 | `662b48f7-df9c-4ce8-87a7-01986f2518d5` | exec / succeeded |
| T012 | 2026-09-07T16:43:07.373557+00:00 | `f32e6f5f-d8dc-4832-bff9-ed923e05f87f` | exec / failed |
| T013 | 2026-09-07T16:43:33.401214+00:00 | `1a48fac5-81b3-489f-8822-18b278622068` | exec / failed |
| T024 | 2026-09-07T18:22:07.737835+00:00 | `e65ce3ab-731a-473d-b2d1-f6e500f9d217` | file_list / succeeded |
| T026 | 2026-09-07T18:24:00.982933+00:00 | `f3eb6a9c-b013-443d-935b-8885e4d01233` | exec / succeeded |
| T028 | 2026-09-07T18:26:27.672644+00:00 | `982fd6fa-0542-4d4f-bea3-20642741f2e4` | file_list / execution_failed |
| T029 | 2026-09-07T18:34:40.393465+00:00 | `0c325af7-8821-476b-9579-c901cb602c03` | memory_edit / succeeded |
| T034 | not started | `26677a84-ce40-493d-9834-4f1c997a05b5` | memory_edit / malformed_arguments |
| T038 | 2026-09-07T19:38:17.96285+00:00 | `c165a5f0-90ab-4abe-9a58-0e2f78e673ec` | file_create / execution_failed |
| T045 | 2026-09-07T21:09:50.229737+00:00 | `91623144-8b54-43bb-9527-e83651d36e53` | file_create / succeeded |
| T057 | 2026-09-07T22:40:10.909692+00:00 | `d715db3b-fe7b-4d81-9b47-5ba27e3a2448` | exec / failed |
| T084 | 2026-09-07T23:04:20.184282+00:00 | `59ad1c19-92f5-4f5c-beb6-2fb13310d499` | exec / succeeded |
| T090 | 2026-09-07T23:12:51.62244+00:00 | `b0eef47c-1eac-41af-b5d0-3cac926bebf0` | exec / succeeded |
| T093 | 2026-09-07T23:14:44.435338+00:00 | `3c35cb11-1eef-4994-8e92-cb1e6595c331` | exec / failed |
| T095 | 2026-09-07T23:39:46.633991+00:00 | `28bbad47-708e-48d4-82b6-eec8f212781a` | file_create / execution_failed |
| T096 | 2026-09-08T00:02:35.822259+00:00 | `3d15f81b-7c23-40f4-82c5-1f6de83d4379` | file_create / succeeded |
| T111 | 2026-09-08T00:41:50.308298+00:00 | `0fe67a0a-04b8-4400-bc1f-3d7c03cbc8cb` | playwright_page / succeeded |
| T115 | 2026-09-08T00:56:50.433291+00:00 | `77697f81-406c-4cca-96d6-76b8b1c4e441` | playwright_page / timed_out |
| T138 | 2026-09-08T01:29:40.471052+00:00 | `4157e048-a4cd-44b8-8711-34514df723ac` | playwright_page / succeeded |
| T147 | 2026-09-08T01:45:39.428626+00:00 | `76c50e21-8c74-4cf6-918d-c75c2ea85e26` | image_view / succeeded |
| T151 | 2026-09-08T01:55:21.420624+00:00 | `d5662237-8181-456c-9e73-e5a06cd0c4ae` | playwright_page / execution_failed |
| T160 | 2026-09-08T02:08:18.208056+00:00 | `63bbc541-622a-4571-a6ef-a2de27de053a` | exec / succeeded |
| T170 | 2026-09-08T02:19:23.954687+00:00 | `5ffec14c-4fd5-4830-8eab-0070cf2e336b` | playwright_page / succeeded |
| T174 | 2026-09-08T02:22:43.654013+00:00 | `3affab08-8f0d-4c36-b53f-70ac1be79317` | playwright_page / succeeded |
