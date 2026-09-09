# Goal submission schema and output allowance — 2026-09-09

Authorized scope: correct the advertised goal decision schema and raise the goal observer's 4,096-token ceiling. Preserve atomic semantic validation, bounded calls, provider context admission and configured headroom. No provider configuration or deployment change is part of this task.

Decisions:
- Three disjoint `anyOf` object branches require the corresponding payload and reject other decision fields. Existing typed operation schemas are reused.
- Context requests require a nonempty reference list or query; receipt validation still checks actual references, duplicate entries and semantic invariants.
- Raise goal completion ceiling to 16,384 tokens, leaving the actual allowance capped by available context minus configured headroom. This is a ceiling, not a minimum generation target.
- Raise the bounded provider response envelope from 64 KiB to 256 KiB so the larger reasoning allowance is not immediately defeated by the old byte bound. Ledger size, entity/operation limits and batch limit are unchanged.
- Live goal tests use production goal token/envelope limits; skill tests retain their existing limits.

Verification checkpoint:
- Initial build: passed, zero warnings/errors.
- Initial focused suite: 129 passed.
- Final build: passed, zero warnings/errors.
- Scoped `dotnet format --verify-no-changes` and `git diff --check`: passed.
- Final focused suite, including isolated `harness_test` PostgreSQL integration: 142 passed, zero skipped/failed.
- Installed Qwen provider xgrammar: compiled the exact generated schema and passed nine positive/negative decision cases without inference. The initial sibling-property formulation admitted an empty request; it was discarded in favor of self-contained alternatives, which reject it. Compact whitespace was also rejected under the configured fixed-whitespace policy; checks use that policy's normal JSON formatting.
- Evidence and repeatable read-only grammar check: `evidence/qwen36-goal-schema-remediation-2026-09-09/`.
- No claim of improved model semantic accuracy: no generation A/B test was performed, and semantic state validation remains mandatory.
- No deployment, commit or push was requested or performed in this task.
