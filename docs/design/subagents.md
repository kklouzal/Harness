# Subagent teams: as-built design (releases 1-3)

Status: releases 1-3 of the owner-approved plan [`review/subagents/plan.md`](../../review/subagents/plan.md) (revision 4),
schema 11 (release 1) and 13 (releases 2 and 3; implementation record
[`review/subagents/implementation-r23.md`](../../review/subagents/implementation-r23.md)). User-facing behavior: [Subagents](../execution.md#subagents); API: [api.md](../api.md#subagent-list);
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

Two tools, fixed per role: `subagent` (the root, and members created below the depth limit) and `team` (every agent:
`send`, `board`, `wait`). Their schemas are static: the
reasoning effort is a validated string, not a per-provider enum (deviation D3 in the implementation record), so the
catalogue, its continuation fingerprint and context counting stay identical everywhere and cache-stable. Members lose
`yield_until` and `ask_user`, and `subagent` unless they may delegate. The member system block is one constant text per
depth class (`SubagentTools.MemberSystemPrompt`).

## Releases 2 and 3 (schema 13)

| Addition | Where |
|---|---|
| Message kinds (`task`, `message`, `post`), post numbers per team (assigned under the team lock, so they commit in order) | `team_messages.kind`, `.number` |
| Each agent's board read position (digests and `team board` reads advance it) | `team_board_reads` |
| Depth class fixed at creation (below the depth limit then: it keeps `subagent`) | `team_members.delegates`; `HarnessToolCatalog.DelegatingChildTools`; `SubagentTools.MemberSystemPrompt` |
| Implicit wait: a member's run that ends while its own children are out (or their reports undelivered) reports nothing and waits for all of them | trigger `runs_member_waits_for_children`; `team_waits.on_children`, nullable `tool_execution_id` |
| An activation stands while every run above it does (a failed, cancelled or stopped ancestor, the root's Stop included, ends the subtree) | `harness_activation_live(run)`: claim, execution authority, reconcile, agent-message and report wakes |
| Team turn and token use | `harness_team_turn_start(team)` (latest root run not started by a wake), `harness_team_turn_tokens(team)` |
| Limits | `subagent_settings.max_depth`, `active_members_per_team`, `messages_per_turn`, `messages_per_activation`, `team_token_budget` |

**Messaging.** `team send` reaches the sender's parent (`parent` or its handle), children (`children` = active ones, or
handles) and siblings (handles; authority: the run that authorized the sender's activation, which is in the shared
parent's conversation). Anyone else is refused per recipient (`not_sent`) and pointed at the board. `team board` posts to
the whole team (numbered); a reply (`reply_to`) is also delivered to the post's author as an agent message, without a wake
unless `wake: true`. Posts are never pushed otherwise: an agent's next status frame carries one line per new post (at most
8, then a count), the children waiting for its reply, and the team's token use when a budget is set
(`SubagentStore.TeamStatusAsync`, appended to the frame that is recorded with the run's input; the read position advances
only once the frame is recorded). Several pending items reach an agent in one delivery (the scheduler's batch).

**Budgets.** Messages and posts per root turn (team-wide) and per member run are checked under the team lock before
anything is written. The token budget sums the input and output tokens of the team's member runs created since the root's
turn began: creation refuses once it is used up, the claim does not start an activation, and the reconcile pass cancels
running activations with a reported reason (one provider call may overshoot: usage is persisted per call).

**Nesting.** Creation takes the team, depth and parent member from the creating member, checks the current depth limit,
and records `delegates`. Admission (scheduler and `AdmitActivationAsync`, under the team lock) checks the parent's
active-children limit and the team's active-members limit. Cancel and retire act on the whole subtree (cancel silently;
retire refuses while anything below is running); the sweep retires a member only after its children. A member woken by its
children's reports is admitted like a message. The team's root lists the whole tree (`ParentHandle`, relative `Depth`,
`WaitingFor`); the Team tab reads `GET /api/conversations/{id}/team/messages`.

## Later releases

- Release 4 (isolated worktrees): `team_members.isolation`; retirement removes the worktree directory and parks or
  deletes the branch.
