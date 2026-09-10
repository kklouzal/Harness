# Hidden prompt review

Scope: goal observer system prompt plus operation contract and budget statistics; skill discovery/distillation/review shared and stage prompts plus schemas/read expansion/render bounds; archive/recent/tool-pair compaction contracts, source rendering, hints and completion controls. Preserve existing dirty work. No deployment requested.

High-confidence findings and changes:
- Goal budget guidance could conflict with capacity_exceeded by calling an advisory maximum a ceiling. Prompt version 13 explicitly allows useful supported changes when essential state remains over budget; overage alone does not justify capacity_exceeded. Shortened that paragraph while retaining progressive consolidation, evidence/obligation preservation and no fabricated savings. Existing goal identity, chronology, authorization, pending support and evidence-replacement instructions remain intact.
- Skill exact-value preservation could conflict with required safe parameterization. Specify behavior-critical literals versus replaceable task inputs and review substitutions by their behavioral role. Do not retain run-specific identifiers, while leaving reusable technical identifiers intact. Read expansion supplies source text (up to 8192 Unicode characters), not a guarantee of original binary bytes. Removed duplicated review necessity/verification sentences from stage instructions because their complete rules remain in the shared system prompt on every call; removed the now-duplicated distillation placeholder sentence.
- Conversation compaction lacked explicit supersession/repetition policy. Shared archive/recent rules preserve current supported state, material edits/caveats and unresolved failures, distinguish reports/plans from verification, and consolidate repeated attempts. Only user-authorized changes supersede user requirements. Archive chronology must not interpret omission as cancellation. Recent compaction still summarizes only its selected source, not reference summaries.
- Tool-pair compaction now explicitly preserves partial/uncertain outcomes and limits success to the reported check. Existing source delimiters, integrity sentinel copying, plain-text restrictions and bounded output controls remain intact.

Deliberately retained: detailed skill evidence provenance (including delegated reports, repeated receipts, retained logs and lossy tails), exact tool schemas, existing staged review, original-evidence requirements, source isolation, goal identity/retraction semantics, and all runtime validation. These address concrete failure classes; removing them to shorten text would risk quality. No new model calls, tools, schemas, retries, caches or reasoning budgets were introduced.

Verification completed below. Prompt review and deterministic regression tests do not prove future model compliance; no live inference comparison or measured token savings is claimed.

First focused run: 408 passed, 2 opt-in live tests skipped, one receipt-savings fixture failed before producing a compaction record. Inspection found its separate toy summarizer input allowance was too small after the added correctness guidance, so it never reached the receipt-savings check. Gave only that branch a normal 16384-token summarizer capacity; retained the exact rejection, receipt-error and unchanged-active-projection assertions. Admission-limit branches retain their original tight capacities. This isolates the test's intended invariant instead of weakening it or changing production fallback behavior.

Final validation:
- `dotnet build tests/Harness.Server.Tests --no-restore`: passed, zero warnings/errors.
- `scripts/with-kubernetes-test-postgres dotnet run --project tests/Harness.Server.Tests --no-build -- --filter-class '*GoalLedger*' '*PersistentGoal*' '*GoalProjection*' '*Skill*' '*Compaction*'`: 409 passed, zero failed, two explicit opt-in live tests skipped (411 total), 51.703 seconds. PostgreSQL isolated; test processes sequential.
- `dotnet format whitespace Harness.slnx --no-restore --verify-no-changes --include` four changed production prompt files and the adjusted compaction fixture: passed.
- `git diff --check`: passed.

Full logs and a prompt-only diff relative to the beginning of this review: `docs/evidence/hidden-prompt-review-2026-09-10/`. No frontend changes in this pass; no repeated frontend build needed. No live inference, commit, push or deployment performed. All scoped findings resolved; production model behavior remains an empirical follow-up after deployment.
