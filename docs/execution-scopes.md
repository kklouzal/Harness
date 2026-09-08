# Execution scope and follow-up identity

An execution scope owns the history, native provider continuation, active compaction,
and autonomous authority of related runs. Every conversation has an ordinary scope.
Each newly admitted isolated scheduled occurrence receives a fresh isolated scope;
its identity survives schedule edits and all subsequent question answers and internal
wake follow-ups. Scope IDs and run authority snapshots are immutable.

`POST /api/conversations/{id}/turns` accepts optional `answerToQuestionId` or
`resumeRunId`. Question answers resolve the exact pending question's originating
scope. A run-based follow-up resolves an existing run in the same owner and
conversation. These selectors are included in the immutable replay receipt: replay
is resolved before checking whether a question remains pending or a successor is
active. Changed selectors conflict rather than reroute a previously accepted turn.

When the latest run belongs to an isolated occurrence, an unbound input returns
`409 scope_selection_required`. The composer offers explicit scheduled-occurrence
selection; it retains that selection with queued work across reloads. Stale question
answers return `409 stale_question` and remain visibly failed for review. Bound
answers and follow-ups cannot be sent as arbitrary in-flight steering.

`GET /api/conversations/{id}/execution-scopes` returns whether explicit selection
is currently required and a bounded list of proven isolated occurrence roots plus
a stable ordinary representative (its earliest run), with scope kinds, creation
timestamps and run IDs. The
composer can resume ordinary history even after isolated work; past isolated runs
do not force selection when the latest run is ordinary. Older run IDs remain valid
explicit API selectors. User-visible transcript history remains
conversation-wide; provider context is always scope-specific. The composer sends
its selected `resumeRunId` to `/context-estimate` and invalidates pending/displayed
estimates when that selection changes. Invalid or foreign estimate selectors never
fall back to another scope.

Turn admission returns `409 conversation_busy` only for queued/running work and
`409 conversation_wake_pending` for ready internal work. These are the only turn
conflicts the composer waits and retries automatically; identity, attachment,
provider, stale-question and scope-selection failures retain their actionable error.

Stopping work advances its scope's autonomous epoch. Late job results remain stored,
but wakes from older epochs cannot restart work. A new user turn snapshots the new
epoch and does not revive old timers. Recovery wakes and scheduled follow-ups retain
their originating scope. Scope-specific compaction and native state cannot be reused
across different occurrences.

Migration uses historical observation records where they prove a run's isolation;
it never infers history from a schedule's current setting. Unproven historical cron
runs receive `legacy_unknown` scopes and are excluded from autonomous admission and
provider context. Pending unproven work is failed with an actionable explanation.
Mixed historical continuation or compaction pointers are discarded while retaining
the raw history. Historical conversation pointer columns are migration inputs only;
all current continuation and compaction reads and writes use `execution_scopes`.

Idle goal observation waits until both foreground-run and background-job startup
recovery finish. It then rotates over durable dirty scopes with no active work in
the owning conversation, using the same observer serialization as foreground runs.
There is no separate transcript queue and no fabricated user turn. Failed unchanged
generations are held until new evidence, a relevant configuration change, or an
explicit foreground retry. A successful partial observation remains eligible.
Direct scheduled roots retain the scheduler's existing recovery policy.

Historical conversations are not scheduled for automatic goal-observer backfill.
Canonical goal state initializes lazily on the next foreground observation or new
evidence. A trustworthy prior observation cursor is preserved where scope, source
and evidence-version validation permit it. Imported goals await reconciliation at
that next eligible observation rather than triggering inference across old history.
