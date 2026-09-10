# Assistant message output-token deltas

User accepts output generated since the preceding assistant message, including reasoning/tool-call output. Persist immutable known boundaries; never display a growing run aggregate as message usage. Existing messages have no recoverable boundary and remain unknown. Preserve prior dirty goal-prompt changes; no commit/deploy requested.

Design: nullable message completion_tokens stores delta, cumulative_completion_tokens records the run checkpoint. Capture only at a completed provider-usage boundary, in the message insertion transaction. Subtract the immediately preceding assistant checkpoint within the same run (zero only when there is no previous assistant). Unknown prior/current checkpoints yield unknown delta. Inline providers may emit multiple messages before usage; leave those intervals unknown rather than invent allocation. No extra model calls or per-render historical queries.

Verification completed below; all scoped findings resolved.

Implementation: additive nullable columns, one indexed previous-message lookup inside existing persistence transactions, REST/SSE `completionTokens`, and frontend use of that fixed value. No model calls, configuration changes or transcript content changes. Run totals and user input badges retain their existing behavior. Partial/legacy/inline unknowns remain hidden; zero is displayed. Completed inline output with no newly persisted assistant has no measurable message boundary and remains unknown.

Independent review confirmed deferred ordering, terminal-tool zero, unknown propagation, and atomic captures. Added end-to-end deferred coverage with output usages 2 (tool only), 3 (assistant/tool), 7 (tool only), 11 (assistant): message deltas remain 5 and 18, checkpoints 5 and 23. Additional coverage: unknown predecessor, zero, partial output, inline intermediate/final output, REST, SSE, frontend fixed badges and invalid inputs.

First API test invocation used a build that overlapped an agent's already-corrected SELECT offset edit; it failed on stale response-reader offsets. Rebuilt after all edits finished and reran. No live database or deployment changes were made.

Final verification:
- `dotnet build tests/Harness.Server.Tests --no-restore`: passed, zero warnings/errors.
- `scripts/with-kubernetes-test-postgres dotnet run --project tests/Harness.Server.Tests --no-build -- --filter-class '*RunWorkerPostgreSqlTests' '*FeatureEndpointTests' '*ConversationEventsTests'`: 140 passed, zero failed/skipped, 67.685 seconds. Isolated PostgreSQL database, one test process at a time.
- `npm test` and `npm run build` in web: 315 passed and production build passed.
- `dotnet format whitespace Harness.slnx --no-restore --verify-no-changes --include` with all changed backend/test files: passed.
- `git diff --check`: passed.

Full logs: `docs/evidence/message-token-deltas-2026-09-10/`. No live/provider evaluation was required for deterministic accounting; no production mutation, commit, push or deployment performed. Earlier goal-prompt changes remain intact and uncommitted.
