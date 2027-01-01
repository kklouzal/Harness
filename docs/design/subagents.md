# Subagent teams: as-built design

Status: releases 1-4 of the owner-approved plan (revision 4), schema 11 (release 1), 13 (releases 2 and 3), 14 (release 4)
and 15 (plan-conformance audit fixes). User-facing behavior: [Subagents](../execution.md#subagents); API:
[api.md](../api.md#subagent-list).

## Objective

Cost first (provider tokens and time, local-model decode time above all), without reducing capability. Every mechanism below
names the cost it avoids.

## Data (`SubagentSchema.cs`)

| Table | One row per | Holds |
|---|---|---|
| `team_members` | member | team (root conversation), parent conversation, `parent_member_id` and `depth` (release 3), its own conversation, handle (unique per team for the team's life), title, `isolation` (release 4), chosen reasoning effort, creation receipt, `retire_requested_at`, `retired_at` |
| `subagent_tasks` | activation (one run of a member, keyed by the run id) | as in schema 10: parent run and scope (the authority), settlement, cleanup error, cancellation reason, summary, `reported_at`; plus `member_id` and `ended_waiting` |
| `team_messages` | message, written once | team, sender conversation, `reply_to` (release 2), body |
| `team_message_deliveries` | recipient of a message | recipient conversation, **authority run**, `wake` |
| `team_waits` | pending `team wait` | waiting run, receipt, mode `any`/`all`, named members (schema 47), timeout |
| `team_board_reads` | agent (conversation) | the highest board post already digested in its status or read with `team board` (release 2) |
| `team_notices` | Harness notice (release 4) | recipient conversation, **authority run**, `wake` (an expiry reminder wakes; a parked-branch notice does not) |
| `subagent_settings` | instance | the ten limits (plan section 5) and a revision |

A board post (release 2) is a message without deliveries. Delivery reuses `conversation_wakes`: kind `agent_message`
(source: the delivery) and kind `team_wait` (source: the wait's receipt). The member row is written before any message of
its conversation, so a trigger can always tell a member conversation (`team_members.conversation_id`) from a root.

## Flow

1. **Create** (the team lock, an advisory transaction lock keyed by the team, then the parent's run lock): checks the per-run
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
   run failed or cancelled, scope epoch moved), and `ExecutionAuthoritySql` its time limit, which counts from the run's start.
4. **End.** Settlement and reports as in schema 10 (`ReconcileOwnerAsync`), per activation; the report is stored whole and
   delivered by measured room ([`LongWakes.cs`](../../src/Harness.Server/LongWakes.cs), schema 63: `conversation_wakes.part_ends`,
   `part_run_id`, `offered_run_id`; [behaviour](../execution.md#long-reports)). Silent (reported, no wake):
   an activation that ended with `team wait` (`ended_waiting`), or one its parent cancelled or whose creation was rewound.
5. **Retirement** (`RetireDueAsync`, same worker): a member with no unsettled or unreported activation, no wait, no
   waking message and no report or job notice about to wake it retires when its last activity is older than the setting,
   when retirement was requested, or when its creation receipt is hidden. Its background jobs are cancelled first, through
   the job store's own cancellation path (`ExecJobStore.CancelAsync`, after the retirement decision commits; the member is
   marked `retire_deferred_at`, or keeps the parent's `retire_requested_at`, so the cancellation notices wake nobody), and
   it retires on a later pass once they have settled. A new activation in the meantime clears `retire_deferred_at` (it is
   activity); the parent's request stands. The decision, the mark and the wake deletion are one statement. Retirement deletes every undelivered wake of its conversation (held messages, its wait and timeout, notices
   from its children, its jobs' notices: nobody can act on them) and sets `retired_at`; the conversation stays (owner rule,
   plan revision 4). The worker sleeps until the next retirement or reminder is due (`ReconcileAsync` returns the delay).
6. **Background jobs** (schema 15). A member's job notifies the member: at its next boundary while it runs, and as a wake
   (an activation under the usual slot and admission rules) while it is idle, like a message. The notice stands while the
   activation that started the job does (`harness_activation_live`), so a rewind of the root revokes it, and a Stop of the root does not. Schema 14 moved a
   notice to the parent once the member's run had ended; schema 15's migration moved those still pending back.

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
`agent_message` wake only while the run is not older than its scope's team epoch, so whatever ends the subagents' work
revokes undelivered messages in both directions. A person's Stop keeps the team epoch
([After a Stop](../execution.md#after-a-stop)): the messages stand, and those to the stopped agent are held. Message text is framed `[Harness agent message] From: …` and appended at the end of the
context (never the system prompt or tool list), so provider prefix caches keep hitting. A send reads its recipients
`FOR SHARE`, so it serializes with a retirement of the same member.

## Tools and catalogue

Two tools, fixed per role: `subagent` (the root, and members created below the depth limit) and `team` (every member:
`send`, `board`, `wait`). The root's `subagent` also takes `send`, `board` and `wait` (with `handles` for `to`), and the
root has no `team` (tool-tuning group 7: gemma4 confused the pair); a delegating member has both. A wait may name the
members it waits for (`team_waits.members`, schema 47); the report hold in `ConversationWakeStore.AutonomousWakeSql`
then looks only at those. Their schemas are static: the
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
| An activation stands while every run above it does (a failed or cancelled ancestor ends the subtree; since schema 73 one that a person stopped does not) | `harness_activation_live(run)`: claim, execution authority, reconcile, agent-message and report wakes |
| Team turn and token use | `harness_team_turn_start(team)` (latest root run not started by Harness itself: a wake batch or a scheduled job's result notice), `harness_team_turn_tokens(team)` |
| Limits | `subagent_settings.max_depth`, `active_members_per_team`, `messages_per_turn`, `messages_per_activation`, `team_token_budget` |

**Messaging.** `team send` reaches the sender's parent (`parent` or its handle), children (`children` = active ones, or
handles) and siblings (handles; authority: the run that authorized the sender's activation, which is in the shared
parent's conversation). Anyone else is refused per recipient (`not_sent`) and pointed at the board. `team board` posts to
the whole team (numbered); a reply (`to: "#n"`) is also delivered to the post's author as an agent message, without a wake
unless `wake: true`. Posts are never pushed otherwise: an agent's next status frame carries one line per new post (at most
8, then a count), the children waiting for its reply, a coding lead's rule and team line
([below](#the-lead-of-a-coding-conversation)), a member's own handle and its siblings, and the team's token use when a budget
is set (`SubagentStore.TeamStatusAsync`, appended to the frame that is recorded with the run's input; the read position advances
only once the frame is recorded). Several pending items reach an agent in one delivery (the scheduler's batch).

**Siblings.** A member cannot learn its siblings from its prompt, because a handle exists only once its member does. Its status
names them, and `team board` without a message and a `team send` that missed a handle return them as they are then
(`SiblingsAsync`), which covers those created after the status was written.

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

## The lead of a coding conversation

Offering the `subagent` tool did not make agents delegate: most long coding turns created no subagent, and none used isolation.
A coding conversation's main agent is therefore given the job, in `CodingLead.cs` ([what it reads and when](../coding.md#the-main-agent-leads)).
Design rules:

- **Who.** `CodingLead.ReadAsync`: the conversation codes in a worktree of its own, is no member, and the run's tool switches
  leave `subagent` on. The prompt's assemblies ask with the same run id as the tool catalogue, so the block and the tools agree.
- **Cost.** The role is fixed text in the cached prefix. The rule and team line join the status frame, and the report lines join the
  report batch: both are appended at the input, once per run or batch. The reminder is a projection on one request.
- **The team line** (`SubagentStore.RosterAsync`) has the states of `StateSql`, so it agrees with `subagent status` and the
  Subagents list; unmerged work is the record the branch list uses.
- **Not enforced.** Nothing refuses a lead that works alone: the size of a task is its judgement.

### The user's number (schema 64)

"All at once" made leads start as many subagents as they could find parts for. The user's [number](../execution.md#the-number-of-subagents)
(`agents.subagent_number`, `conversations.subagent_number`; −1 is Automatic) limits that. Design rules:

- **One place in the prefix, one line for a change.** The prompt has the number its context window began with
  (`execution_scopes.prompt_subagent_number`, recorded by the run that sends the window's first prompt, cleared by a trigger when
  the active compaction changes). A later number is a frame of its own (`subagent_number_frames`, like the frames for devices and SSH
  hosts), appended at a turn's input. So a change costs its own few tokens and no re-read, and a native provider keeps its thread. The
  status's turn rule, which is written anew at each input anyway, always has the current number.
- **Checked where work starts.** Creation and the messages that wake a finished member count the team under the team lock. The scheduler does not:
  what was accepted under an earlier number still starts and goes on.
- **Windows from before the upgrade** count as Automatic, which is what their prompt says.

### The task ledger (schema 59; every conversation of one person since schema 78)

A long task outlasts the history a model can keep. The lead therefore keeps the task's parts in a [ledger](../coding.md#the-task-ledger)
(`TaskLedger.cs`, `TaskLedgerStore.cs`). It replaces the goal ledger, in which a second model read the conversation and wrote goals:
that cost a model call per turn, could misread the work, and did not know the subagents. Design rules:

- **One writer.** The lead writes what only it can judge. Who works on a part, what is not merged and what is ready is derived from
  the team at each reading (`TaskLedger.StateOf`), never stored: an assignment is a handle with the ledger revision that made it, and
  a subagent works on the part given to it last.
- **One ledger, two forms.** An ordinary chat has the same store and the same tool with fewer fields (`TaskLedgerStore.FormOf`). `HarnessToolCatalog.All`
  holds the chat's form, and a lead's catalogue has its own in that place.
- **No request is lost to a limit.** Open parts have no maximum. A part links the user's messages by the id of the first original
  (`copied_from_id`), so the link holds in a branch of a branch, and a summary ends with the user's messages
  until the agent has named one of them to the ledger or has had three turns for it (`TaskLedgerMessages.ListAsync`).
- **Hard to keep wrong.** `done` is refused while the part's subagent works or its branch is unmerged. A new subagent finds its part by
  title, and a receipt says when the ledger does not follow it.
- **Follows the transcript.** A revision's key is the tool execution that made it, so rewinds and redos need no code of their own
  (`TranscriptVisibility`). Whole revisions, not deltas: closed parts beyond 40 are only counted.
- **Cost.** One tool definition and a few sentences in the cached prefix. A lead's ledger is in the status frame, once per turn and per
  compaction; a chat's status has the names, and the texts when no copy is near ([context](../context.md#the-task-ledger-in-the-status)). A report batch and the tool's result carry one line.
- **Sent on by an event.** `TaskLedgerStore.ContinueAsync` runs in the transaction that completes the turn and records a
  `conversation_wakes` row of kind `ledger`, whose source is that run. The scheduler, Stop (the epoch) and batching then treat it as any
  other event; `UnsuppressedWakeSql` drops it once a later run exists.
- **Bounded.** The number in a row is counted from delivered events since the ledger first had as many closed parts as now, so
  reopening and closing a part is no progress.
- **Switched off per run.** `harness_run_tool_exclusions` adds `ledger` to a run's switched-off tools while the setting is off, and for scheduled jobs, home voice devices and
  channels for several people outside projects (a voice device's runs take the device's own list, to which the claim adds it), so
  the prompt, the catalogue and the store agree for the whole run.

## Isolated worktree members

Release 4, schema 14.

Plan section 6. Source:
[`SubagentWorktrees.cs`](../../src/Harness.Server/SubagentWorktrees.cs) (schema, team side: retirement disposition, reminders,
notices, report line) and [`CodingSubagentBranches.cs`](../../src/Harness.Server/CodingSubagentBranches.cs) (git side).

**An isolated member is a coding conversation of its own.** `subagent create` with `isolation: worktree` (coding
conversations only; refused in Plan mode) first snapshots the parent's worktree as a tool-group checkpoint of the parent's
run (tracked and untracked, non-ignored files; the parent's branch does not move), then, in the creation transaction,
inserts the member's `project_branches` row (branch `harness/sub/<root stem>/<handle>` at the snapshot, worktree `pending`,
`source_conversation_id` = the coding conversation whose worktree it forked) and its `coding_conversations` row. Everything
coding mode does for a conversation then applies unchanged: the worktree is created before its first run, the execution root
is its worktree, tool groups record snapshots, each activation's settlement commits its turn to its branch, the invariant
guard runs, maintenance measures and reclaims it. The member's **base branch** is its source's branch (`CodingBranch.BaseBranch`),
so `git_inspect status/diff` count against it and a plain `git_sync` (or `source: parent`) brings the parent's current branch in,
where the member resolves conflicts in its smaller context. Its catalogue has all three git tools (a shared member keeps
`git_inspect` only); a delegating coding agent's catalogue has `subagent` with `isolation`/`discard_unmerged`, `git_inspect`
with `ref` and `git_sync` with `source`. All variants are fixed per conversation; agents without a coding worktree keep the
release-1 catalogue byte for byte. Only an agent that owns its worktree (a coding root or an isolated member) gets the
coding `subagent` and delegator git tools: a delegating member that shares its parent's worktree keeps `git_inspect` and the
plain `subagent`, and `isolation: worktree` is refused for it. A nested isolated member forks from and merges into its
parent member's branch (`source_conversation_id`); its branch name uses the team root's stem.

**Unmerged work.** After each activation commits its turn (and after each merge), `project_branches.unmerged` records the
member's work not contained in its source branch: the member's tree (its worktree captured through the private index, so
uncommitted files count) is merged in memory (`git merge-tree --write-tree`) into the source tip on the member's last merged
state; a clean merge equal to the source tree means nothing is unmerged. Otherwise it records the files and lines that merge
would change in the source and the member's commits not reachable from its last merged state or the source. Its report adds
`Branch: <name>, not merged: N commits, N files +I -D` (or `nothing to merge`), `subagent status` adds `branch` and
`unmerged`, and the team list shows it.

**Merge (squash).** `git_sync start source: <handle>` needs a clean parent worktree on its branch, no sync in progress and a
member that is not running (no activation queued, running or unsettled) and not stopped in its own `git_sync` (refused,
naming the member: its worktree would hold conflict markers; the parent asks it with `team send` to continue or abort). Under the parent's git lane (then the member's,
briefly, to capture its tree) it claims the merge in `coding_conversations` (`sync_operation = 'squash'`,
`sync_source_conversation_id`; the claim also defers the member's retirement), writes a squash commit whose tree is the
member's work and whose first parent is the member's **last merged state** (`project_branches.squashed_commit`, initially the
fork snapshot) and second parent the member's tip, and applies it with `git cherry-pick --no-commit -m 1`: a three-way merge
on the last merged state, so a later merge brings only new changes even after the parent changed what it merged. A clean
apply is committed at once as one commit on the parent's branch (a `sync` checkpoint); conflicts stay in the index and files
for `git_sync continue` (refused while markers remain) or `abort` (`git reset --merge`), with the same invariant guard as any
sync. Completion moves `squashed_commit` (kept by `refs/harness/squash/<member>`) and records the unmerged work again. Only
the member's own new work is applied; the parent's later changes are never reverted. A member's own `git_sync` (rebase or
merge of its source branch, or one finding it already contained) also moves `squashed_commit` forward, to the graph merge
base of its branch and the source branch (the source commit it now contains; never to one the recorded state contains): the
next merge, its review diff and the unmerged record start there, so conflicts the member resolved against its parent are
not raised again and the parent's own changes are not shown as the member's. It is a compare-and-set on the state read; a
member's sync is refused while its parent merges from it (a squash left in conflicts), whose completion records the state.

**Reminders.** The subagent sweep (`SubagentWorktrees.RemindDueAsync`) reminds a parent of idle isolated members with
unmerged work at 1/2, 3/4 and 11/12 of the retirement setting after their last activity (30, 45 and 55 minutes of 60);
every member of the same parent whose next mark falls within 1/12 of the setting of a due one shares one reminder, a missed
mark is not sent after a newer one, and `project_branches.reminded_at` holds the mark sent. The reminder is a `team_notices`
row plus a `team_notice` wake under the newest parent run that authorized one of their activations (a rewind revokes it): it
wakes an idle parent, reaches a running one at its next boundary, and is held while the parent waits in `team wait`
(whatever ends the wait delivers it). Shared members, merged members, members with a pending message or wait, and members
being merged are never reminded. While the parent is in Plan mode (its own, or a coding conversation's above it) no reminder is
sent, because `git_sync` is refused there and the wake could do nothing; the latest mark passed is sent once it is in Build mode
again, and the branch is parked at retirement as always. A parent that a person stopped gets none either until it works again. Cost: at most three reminders per member's idle hour, only when work would otherwise be parked.

**Retirement.** `subagent retire` refuses an isolated member with unmerged work unless `discard_unmerged: true`
(`discarded_at`). When a member retires (requested, or at the setting) its branch becomes `parked` when work is unmerged and
was not discarded, else `abandoned`; the project's branch maintenance is due at once. `reconcile` then removes the worktree
directory of either. For an abandoned member branch that was not discarded it first checks git again and parks the branch if
it still holds unmerged work (a stale record never deletes work); for a parked one it commits any uncommitted worktree content
to the branch first. An abandoned branch is archived (`refs/harness/archive/<member>`) and deleted as any abandoned branch; a
parked branch stays, listed for the user in the parent's Coding inspector (inspect, merge, delete) and in `GET .../coding`
(`parkedBranches`). The parent is told once, without being woken (a passive `team_notice`), that the branch was parked; it can
still merge it with `git_sync source: <handle>`. A parked branch is abandoned (archived, deleted) when the user deletes it,
when a merge leaves nothing unmerged, or with its parent conversation. The member's transcript stays, as for every member.

**Storage and lifecycle.** Member worktrees live where every worktree of the project lives
(`projects/<project>/worktrees/<member>`), on the workspace disk or the project's remote share, and every git step passes
the project storage gate. Deleting the parent conversation, its agent or the account deletes the member conversations (taking
the affected teams' locks first, in one order, like every team writer: `SubagentStore.LockTeamsAsync`); their
branch records then follow the ordinary rule (a branch whose conversation is gone is abandoned, archived and deleted by
`reconcile`; a parked branch goes with its parent conversation). Restarts lose nothing: every mark is durable, a crash
mid-merge leaves `squash` in progress for continue or abort (abort only, when it had not been applied yet), and the sweep and maintenance resume where they were.

