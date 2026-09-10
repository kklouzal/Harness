# One-time legacy goal cleanup

User authorization: remove imported goals in Beginnings and all other legacy imported goals from the live database, without adding reconciliation logic to Harness. Preserve the newer system's goals for further observation.

## Preview and invariants

- 32 nodes explicitly tagged `origin=imported`, across 12 scopes in 12 conversations. All belong to existing initialized persistent ledgers.
- Six imported goals in Test1/Beginnings; 26 across Byte and Virrel conversations.
- Seven new-system goals survive in the affected scopes, all in Beginnings (g7–g13). Seventeen other new-system goals are outside the affected scopes.
- No surviving goal depends on an imported parent, detail relation or constraint binding. Beginnings' focus g8 survives. Other affected scopes become empty.
- One Byte imported goal had received support review; it is still an imported goal and is included in the user's requested legacy cleanup. It has no new-system children/dependents.
- Historical observation snapshots are retained as audit evidence. Removed goal nodes' cascading goal-history rows are backed up before deletion. A new zero-token, provider-free, explicitly administrative snapshot publishes each cleaned ledger without falsifying an LLM analysis.
- Preserve IDs/aliases and payloads of all newer goals; never renumber g7–g13. Preserve initialized flags, next aliases, evidence cursors/epochs and admission generations. Increment semantic/progress revisions to fence stale work.

## Execution method and evidence

`docs/evidence/legacy-goal-cleanup-2026-09-10/cleanup.sql` is a one-time operation artifact, not application logic. It waits for no pending goal observations, locks conversations through Harness's existing fence, rechecks bounded inventory/dependencies, backs up affected rows, removes only imported nodes, validates remaining payloads and projections, publishes administrative snapshots, checks constraints and commits atomically. Connection credentials are never written to artifacts.

Completed at 2026-09-10 02:16:21 UTC. One atomic transaction deleted 32 imported nodes, updated 12 ledger revisions/foci and inserted 12 administrative snapshots with zero token usage and no provider attribution. There are zero imported nodes, zero dangling focus references and zero orphan history rows; all 24 newer goals remain.

Verified all 12 conversations through the live goals API: 11 now have no goals, and Beginnings retains exactly g7–g13 with original IDs. Its SSE state exposes the cleaned successful snapshot at revision 245, while the next normal observation is pending at revision 246. Runtime analysis therefore continues against the updated canonical state. An already-open page may need refresh because direct SQL does not emit the application's in-memory broadcaster signal.

Backup: `docs/evidence/legacy-goal-cleanup-2026-09-10/before.json.gz` contains removed nodes, cascading history, old ledger rows, preserved survivors and snapshot inputs. The original observation history was not rewritten. Executed SQL, output, API checks, SSE goal state and SHA256 manifest accompany it. No application code changes, commit, push, deployment, restart or provider changes were performed.
