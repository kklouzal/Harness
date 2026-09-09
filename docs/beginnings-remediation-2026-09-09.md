# Beginnings remediation and live verification

## Authorized scope

Implement high-confidence fixes from the overnight incident, rebuild/redeploy canonical Harness, and run bounded isolated live tests. Preserve user conversations, provider choices, and existing approved dirty changes. No provider restart. The previously approved goal/skill/interactive-process fixes are part of the pending deployment.

## Invariants and objectives

- Exact context admission and strict valid-summary checks remain mandatory; failure retains the authoritative transcript.
- Required discovery/counting honors provider and caller deadlines; UI health probes remain short. No guessed context sizes or stale metadata fallback.
- Diagnostics expose safe stage/reason without raw provider content or credentials.
- Do not repeat deterministic invalid generation or increase goal budgets without evidence.
- Deploy one canonical server using the existing Recreate policy; verify source identity and readiness.
- Live tests use owned isolated conversations. Minimize generation calls; run representative long-context measurement, a summary, goal/tool boundaries, and bounded diagnostic failure checks. Preserve all existing production settings.

## Work ledger

- [x] Operational context deadline + diagnostics implementation and tests.
- [x] Compaction response diagnostics, explicit non-thinking options, retry policy and tests.
- [x] Goal failure review; only proven semantic fixes or targeted diagnostic improvements.
- [x] Integrated review/build/backend/frontend/format gates for all pending changes.
- [x] Source checkpoint, immutable image build/import, manifest preview, deploy and readiness.
- [x] Isolated live verification, failure evidence, teardown/accounting and final findings.

Evidence will be retained under `docs/evidence/beginnings-remediation-2026-09-09/`. Source incident: [investigation](beginnings-overnight-2026-09-09-investigation.md).

## Implementation and predeployment evidence

Operational discovery and counting use provider/caller deadlines, including both
compaction maintenance paths. UI probes retain two seconds. A small typed safe
context diagnostic survives compaction persistence. Plain summaries explicitly
disable thinking in both counting and completion. Retry is limited to 429/503,
one 250ms backoff; gateway failures, timeouts and invalid responses do not replay.
Goal validation remains strict; failures now distinguish inactive focus, pending
support, unresolved prerequisites, output exhaustion and unexpected tool finish.
Rejected historical goal delta was not retained, so no semantic relaxation or
output-budget increase was justified.

Full isolated-PostgreSQL suite: 2230 passed, 2 explicit live skips, no failures.
After the final diagnostic wording and sanitization test, a clean rebuild and
177 focused context/compaction/parser tests passed. Build had zero warnings/errors.
Frontend unit/build and Chromium skills/media smoke passed. Initial browser smoke
could not find its default browser; rerun used the installed Chromium executable.
Format and diff checks passed. Baseline read-only Beginnings estimate returned
225975/262144 tokens in 0.369s while idle; this is not a load/performance comparison.

Current provider snapshot shows the user has already disambiguated the compactor
name to GB10 Qwen 3.6 and selected it for goals/skills/compaction. Preserve these
choices; live results must identify the actual selected model rather than assume
the historical Qwen 3.8 role configuration.

## First deployment and live findings

Source `3481b6e` / manifests `5fdbe92` pushed and deployed. All three nodes had
matching image digests; dry-run, LAN ownership, idle-run/compaction/goal-work
checks passed. Server and web became ready; post-deploy manifest diff was empty.
Read-only Beginnings estimate remained exactly 225975 tokens (0.587s idle).

The scripted foreground fixture exposed the precise missing-model error with
zero foreground generation. Two other cases stopped earlier because the real
Qwen 3.6 goal observer rejected a delta with the still-generic missing/unknown
property message. Added safe schema-owned location/field diagnostics without
changing accepted goal operations. Context-estimate API also discarded typed
context details; it now preserves only the safe diagnostic subtype, retaining
generic responses for arbitrary provider exceptions. Focused delta validation:
110 tests passed. An existing counting-error endpoint fixture used a mismatched
provider URL/model and only tested missing metadata; corrected it to actually
exercise HTTP 500 counting failure and response-body redaction.

Audit-runner defects (not Harness defects): Python Request.method access failed
after agent creation; recovered the exact owned agent. Scripted SSE placed usage
on a choice frame; Harness correctly rejected it. A retry initially polled the
oldest run instead of its admitted run; corrected to exact run ID. These cases do
not count as successful compaction/deadline verification. Owned fixture IDs and
every API response are retained for teardown and evidence.

## Final deployed result

Final application source: `81dd0010e857e06a3ce1430a55f50b6324d5c71b`;
deployment manifests: `8ed796b`. Both pushed before deployment. All three images
were built/imported and their digests matched across all three nodes. Server 2/2
and web 1/1 ready, zero restarts, PostgreSQL readiness healthy, canonical manifest
diff empty. The execution image also passed the actual live command described
below. No provider container was restarted.

### Live checks and limits

| Check | Evidence/result |
| --- | --- |
| Existing long conversation | Read-only Beginnings estimate retained exactly 225975/262144 real provider tokens. No user transcript edits or real-conversation compaction. |
| Slow required metadata | Scripted endpoint responded after 3001.9236ms; deployed Harness accepted it and completed the run. `final-live-server.log` records the request/response; `live-state.json` records one foreground stream. |
| Missing model | Failed before foreground generation with `vLLM configured model was absent from model metadata`. |
| Malformed count | Failed before foreground generation with `vLLM tokenize response has no valid non-negative integer count.` The context-estimate API returned the same safe cause with HTTP 503; fixture response content was not exposed. |
| Real compaction | Configured Qwen3.6-35B-A3B-NVFP4-Fast produced a valid plain-text summary and Harness committed it. Summary accurately retained local-only artifacts, checksum success as a user assertion, and deployment pending approval. Scripted foreground resumed after the checkpoint. |
| Real chat / execution | Qwen3.8-27B invoked exec; actual stdout was `HARNESS_LIVE_OK` and `EXIT_STATUS=0`, with persisted exitCode 0. Initial goal analysis completed before execution. |
| Required tool boundary | Tool completed 15:25:21.635 UTC; goal analysis began 15:25:21.653 and rejected inactive focus at 15:25:27.467. Run stopped before another foreground generation. The valid persisted goal remained active, proving rejected mutation did not replace authoritative state. |
| Failed-input hold | Failed goal observations did not repeat against unchanged evidence during the audit. Later attempts on the earlier compaction fixture followed a new user input. |

The scripted foreground provider used deterministic fixture units for its token
counts; the 10223→6330 compaction comparison is **not** a real-token performance
claim. Real long-context tokenization and real hidden-provider generation are
identified separately above. These bounded tests are not a statistical model
quality benchmark or proof that all future summaries/goal proposals will succeed.

### Remaining model-output findings

Qwen 3.6 goal analysis remains unreliable on some inputs. Across the isolated
audit it produced two property-shape failures (before the second diagnostics
release), one output-limit failure at 4096 tokens, and two inactive-focus failures.
The final release reproduced `Primary focus g1 is not active` both after a terminal
fixture response and at the real execution boundary. The latter correctly failed
the run under the requested active/shadow blocking parity. Real chat execution
passed; the whole real-chat turn did **not** pass.

No evidence justified relaxing goal-state invariants, silently repairing the
model's proposal, increasing output budgets, or changing the user's provider
selection. Those model-validity/output-capacity issues remain open. The new
schema diagnostics are unit-tested; a property-shape failure was not reproduced
again after their deployment, so its precise earlier field remains unknown.

### Accounting and cleanup

`final-accounting.txt` records 12 real goal calls: 74108 prompt tokens and 12718
completion tokens, including failed proposals. The real chat call used 6800
prompt / 115 completion tokens. Scripted foreground usage is explicitly excluded
from real-model accounting. Compaction completion occurred through the real
configured summarizer; this table does not invent missing prompt-usage telemetry
for that call.

All owned runs and goal work were terminal before cleanup; no active exec jobs.
Removed the exact audit agent, its eight conversations, temporary provider, and
its workspace (only bootstrap `.gitignore` and empty runtime directories).
Stopped the local fixture HTTP server. Provider configuration/defaults, goal
mode, and skill mode compared exactly equal before/after cleanup. Beginnings and
other user conversations were preserved. Full API responses, goal failure rows,
summary, timings, release logs, and cleanup state remain in the evidence directory.
