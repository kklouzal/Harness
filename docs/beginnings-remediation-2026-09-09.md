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
- [ ] Source checkpoint, immutable image build/import, manifest preview, deploy and readiness.
- [ ] Isolated live verification, failure evidence, teardown/accounting and final findings.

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
