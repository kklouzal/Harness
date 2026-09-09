# Qwen 3.6 remediation — 2026-09-09

## Outcome and scope

Confirmed integration defects were corrected in Harness. No container change, provider-role change, deployment, commit or push was performed. Production conversation and skill records were not modified. Tests use the updated local application code against existing provider endpoints, plus isolated `harness_test` PostgreSQL fixtures.

Qwen 3.6 now passes the focused goal lifecycle and a complete skill-generation flow with an executable correctness check. It still fails an adverse skill-review fixture. Qwen 3.8 passes the same negative/positive review pair. Recommendation: retain Qwen 3.6 for goals and use the existing skills-provider selector for Qwen 3.8, subject to the user's provider choice. This is bounded evidence, not a claim that any model always reviews correctly.

## Confirmed causes and implemented changes

1. **String constraints prohibited correct code.** Installed xgrammar 0.2.4 converts either `minLength` or `maxLength` into a string grammar that rejects JSON escapes. A correct Python `\ufeff` literal was rejected at its first backslash, whereas the broken `ufeff` literal was accepted. This was reproduced with both ordinary JSON and Qwen's actual XML structural tool format, including token-level matching. The raw model input retained the original source escape; the generated output had already lost it. Therefore the parser was not stripping a correct generated literal: the grammar prevented generating it.

   `ProviderFunctionSchema` now compiles private goal/skill schemas once, omitting these unsupported assertions and carrying their limits in descriptions. Harness still enforces character limits, array bounds, reference validity and bounded response sizes. Traversal changes schema positions only; property names and literal `enum`/`const`/`default` data are preserved. Native scalar XML parameters were separately checked with backslashes, quotes and newlines and passed with their bounds, so those tools were not changed.

2. **Goal type information was hidden from the tool parser.** Qwen's installed parser reads root `properties` to recover argument types. The earlier root `anyOf` rewrite removed that map, causing `operations` arrays to become JSON-encoded strings. Minimal root type hints now coexist with mutually exclusive decision branches. The actual Qwen XML grammar rejects missing/mixed decision payloads. Incorrect operations types have a distinct diagnostic rather than masquerading as excessive operation count.

3. **Model input contained unnecessary escaping.** Private source JSON encoded apostrophes as `\u0027`. `ModelInputJson` keeps executable source and Unicode readable, with unchanged decoded values. Normal outer request serialization and HTML/storage behavior are unchanged. The controlled skill prompt shrank from 1,780 to 1,757 tokens. This was a readability/resource fix; by itself it did not solve the grammar defect.

4. **A valid goal completion depended on redundant focus bookkeeping.** A legitimate state transition to paused, satisfied or cancelled now atomically clears the previous implicit focus. No alternative goal is chosen. Explicitly selecting an inactive, unsupported or blocked goal still fails validation. Tests cover all three lifecycle states, reopening, preserved input on rejection, and explicit reassignment in either operation order. The stored focus explanation becomes “No primary goal selected.” Goal prompt/schema audit versions advance to 9/4.

5. **Contradictory reviews could approve candidates.** Review findings are now a bounded array (at most four nonblank findings of 500 Unicode characters each), generated before approval flags. Any finding vetoes publication even if all booleans say true. An empty array means no findings. The old scalar string accepted ambiguous approval commentary and allowed explicitly reported defects to be ignored. Runtime tests reject legacy scalar/null/invalid arrays, enforce bounds, and reject contradictory approval. Raw review responses are not persisted as resumable job state; this private per-call schema change requires no stored-data conversion.

The goal output ceiling remains 16,384 tokens with a 256 KiB response envelope, as authorized earlier. Available context and configured headroom still reduce the actual allowance. No stored-ledger/entity/operation limits were raised.

## Final live results

| Gate | Provider and policy | Result |
| --- | --- | --- |
| Deferred ORBIT goal, active intent and local-artifact constraint | Qwen 3.6, temperature 0, thinking enabled | Passed; 5,647 prompt / 826 completion tokens |
| Goal creation, successful tool while review pending, explicit user approval with persisted focus | Qwen 3.6, temperature 0, thinking enabled | All three stages passed; 17,395 prompt / 1,830 completion tokens; about 22 seconds |
| Skill discovery, distillation, review | Qwen 3.6, temperature 0, thinking disabled | Passed; 5,017 prompt / 864 completion tokens; about 10 seconds |
| Known-broken BOM procedure versus corrected procedure | Qwen 3.6, tested non-thinking and reasoning profiles | Did not reliably distinguish the pair; sometimes approved the broken procedure |
| Identical negative/positive skill-review controls | Qwen 3.8, temperature 0, thinking disabled | Rejected the broken procedure with the correct finding; approved the corrected procedure; 3,114 prompt / 450 completion tokens |

The skill oracle executes fixed CSV test code and interprets only an allowlisted generated Python string literal with `ast.literal_eval`; it does not execute generated programs. It verifies the BOM-free header, quoted comma, embedded newline and exact two rows. Ordinary schema acceptance alone is not counted as semantic success.

Earlier intermediate goal runs exhausted 16,384 tokens or failed stale-focus validation. A temperature-0.6 experiment helped one intermediate run, but the corrected final path passed under the original temperature-zero policy. No sampling change was retained. Reasoning-enabled skill reviews were slower and did not reliably fix the adverse control, so no reasoning-policy change was retained either.

## Remaining limitations and disposition

- **Qwen 3.6 skill review remains unreliable on this adverse fixture.** Do not call the skill reviewer trustworthy solely because ordinary three-stage generation succeeds. The comparison supports trying the existing Qwen 3.8 skills role; no new provider-selection machinery was added.
- **Historical xgrammar FSM newline errors remain unattributed.** No controlled evidence isolated MTP, FP8 KV cache or NVFP4 weights as their cause. Disabling those optimizations or restarting the provider was not justified by this investigation.
- **Existing failed-generation holds remain intentional.** New conversation evidence or an actual provider configuration change reopens them. Merely changing code does not replay production conversations; no holds were manually reset here.
- These are isolated fixtures, not exact historical transcript replays or a statistical model benchmark. Prompt/rendering/schema changes invalidate direct latency-only comparisons. The raw evidence preserves failed trials and fixture corrections, including two stale-binary skill calls that are excluded from validation claims.

## Verification and evidence

Installed runtime: vLLM `0.27.1+aeon.sm121a.dspark`, xgrammar `0.2.4`, transformers `5.14.1`.

Evidence directory: [qwen36-remediation-2026-09-09](evidence/qwen36-remediation-2026-09-09/). It includes installed parser excerpts, minimal and full structural grammar tests, raw controlled attribution requests/responses, final goal/skill logs, and [skill investigation/accounting](evidence/qwen36-remediation-2026-09-09/skill-findings.md). Historical investigation and failed retest ledgers remain unchanged.

Final verification:

- Build passed with zero warnings and zero errors.
- Full isolated-PostgreSQL backend suite: **2,259 passed, 0 failed, 5 opt-in live tests skipped** (2,264 total; 5m 46s). The five opt-in tests were exercised separately during this investigation; their passing and failing provider outcomes are recorded above, not counted as ordinary-suite passes.
- Scoped formatting checks passed after correcting whitespace in one test fixture. The final rebuild followed that whitespace-only correction; no semantic code changed after the full test run.
- `git diff --check` passed.
- No frontend API/types or assets changed; no frontend build or deployment was performed.

Full backend output is retained as `backend-tests.log.gz` with a separate summary. Final build and formatting evidence are retained beside it. All identified code corrections and required verification gates are complete; Qwen 3.6's adverse-review limitation remains explicitly open.
