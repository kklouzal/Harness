# Subagent teams: as-built design (release 1)

Status: release 1 of the owner-approved plan [`review/subagents/plan.md`](../../review/subagents/plan.md) (revision 4),
schema 11. User-facing behavior: [Subagents](../execution.md#subagents); API: [api.md](../api.md#subagent-list);
implementation record, deviations and measurements: [`review/subagents/implementation-r1.md`](../../review/subagents/implementation-r1.md).
Later releases (siblings and the board, nesting, isolated worktrees) build on the structures below.

## Objective

Cost first (provider tokens and time, GB10 decode time above all), without reducing capability. Every mechanism below
names the cost it avoids.

## Data (`SubagentSchema.cs`)

| Table | One row per | Holds |
|---|---|---|
| `team_members` | member | team (root conversation), parent conversation, `parent_member_id` and `depth` (release 3), its own conversation, handle (unique per team for the team's life), title, `isolation` (release 4), chosen reasoning effort, creation receipt, `retire_requested_at`, `retired_at` |
| `subagent_tasks` | activation (one run of a member, keyed by the run id) | as in schema 10: parent run and scope (the authority), settlement, cleanup error, cancellation reason, summary, `reported_at`; plus `member_id` and `ended_waiting` |
| `team_messages` | message, written once | team, sender conversation, `reply_to` (release 2), body |
| `team_message_deliveries` | recipient of a message | recipient conversation, **authority run**, `wake` |
| `team_waits` | pending `team wait` | waiting run, receipt, mode `any`/`all`, timeout |
| `subagent_settings` | instance | the five release-1 limits and a revision |

A board post (release 2) is a message without deliveries. Delivery reuses `conversation_wakes`: kind `agent_message`
(source: the delivery) and kind `team_wait` (source: the wait's receipt). The member row is written before any message of
its conversation, so a trigger can always tell a member conversation (`team_members.conversation_id`) from a root.

## Flow

1. **Create** (parent's run lock, then the team lock, an advisory transaction lock keyed by the team): checks the per-run
   creation limit and the effort, takes the next free handle, and inserts the conversation (provider and model of the
   parent run; effort chosen or inherited), the member, the task message, its delivery and an `agent_message` wake. No run.
2. **Activation.** The wake scheduler starts every member run. `AutonomousWakeSql` lets an idle member's wake start a run
   only for a `wake: true` message or its live wait's timeout, and only while its parent has a free slot (activations
   queued, running or unsettled); `SubagentStore.AdmitActivationAsync` rechecks under the team lock in
   `TryQueueDueRunAsync`, which inserts the activation (`InsertActivationSql`) with the run. The authority is the sender
   of the newest message in the batch, else (a timeout) the previous activation's. A member's batch is its messages
   verbatim, without the scheduler preamble other events carry (about 100 tokens saved per activation); its creation
   prompt is its first message exactly.
3. **Run.** Unchanged run machinery. `ExecutionAuthoritySql` and the claim check the run's **own** activation (parent
   run failed or cancelled, scope epoch moved, activation time limit).
4. **End.** Settlement and reports as in schema 10 (`ReconcileOwnerAsync`), per activation. Silent (reported, no wake):
   an activation that ended with `team wait` (`ended_waiting`), or one its parent cancelled or whose creation was rewound.
5. **Retirement** (`RetireDueAsync`, same worker): a member with no unsettled or unreported activation, no wait and no
   waking message retires when its last activity is older than the setting, when retirement was requested, or when its
   creation receipt is hidden; deferred while a background job of its conversation is unsettled. Retirement deletes its
   undelivered messages, wait and timeout and sets `retired_at`; the conversation stays (owner rule, plan revision 4). The
   worker sleeps until the next retirement is due (`ReconcileAsync` returns the delay).

## Waits

`team wait` records a `team_waits` row and, with a timeout, a `team_wait` wake. It is terminal: boundary and steering
delivery skip a run with a wait row. With mode `all`, `AutonomousWakeSql` holds the agent's `subagent` report wakes while
any child is outstanding (an unreported activation or a waking message); when the last report lands they are due
together and one activation receives them. An addressed message is never held. The trigger
`runs_supersede_team_wait` deletes the wait row and a not-yet-due timeout whenever a new run of that conversation is
inserted, by any path, so a timeout never wakes an agent a second time.

## Messages and authority

A delivery's **authority run** is a parent-side run: the parent's sending run for a message to a child, the parent run
that authorized the member's current activation for a message to the parent. `UnsuppressedWakeSql` accepts an
`agent_message` wake only while that run's execution scope is still in the run's epoch, so a Stop revokes undelivered
messages in both directions. Message text is framed `[Harness agent message] From: …` and appended at the end of the
context (never the system prompt or tool list), so provider prefix caches keep hitting. A send reads its recipients
`FOR SHARE`, so it serializes with a retirement of the same member.

## Tools and catalogue

Two tools, fixed per role: `subagent` (root only in release 1) and `team` (every agent). Their schemas are static: the
reasoning effort is a validated string, not a per-provider enum (deviation D3 in the implementation record), so the
catalogue, its continuation fingerprint and context counting stay identical everywhere and cache-stable. Members lose
`subagent`, `yield_until` and `ask_user`. The constant member system block (`SubagentTools.SystemPrompt`) is one text.

## Later releases

- Release 2 (siblings, board, budgets): `team_messages.reply_to`, messages without deliveries, digests in status frames.
- Release 3 (nesting): `parent_member_id`, `depth`, the team lock already keyed by team; members whose depth allows it get
  `subagent`; `harness_owners_with_subagent_work` and the recursive ancestor walks already follow `team_members`.
- Release 4 (isolated worktrees): `team_members.isolation`; retirement removes the worktree directory and parks or
  deletes the branch.
