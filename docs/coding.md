# Coding projects

A **project** is a git repository that Harness owns for the user on the workspace volume. Each **coding conversation** in a project works on its own branch in its own git worktree; the agent's workspace root is that worktree. Harness records checkpoints while the agent works, commits each turn to the branch, and lets the user (or the agent) restore files to any checkpoint. Merging into the default branch happens only through GitHub pull requests; nothing in Harness merges into or commits to it. Source: [`CodingStore.cs`](../src/Harness.Server/CodingStore.cs), [`CodingService.cs`](../src/Harness.Server/CodingService.cs), [`GitEngine.cs`](../src/Harness.Server/GitEngine.cs), [`CodingRunHooks.cs`](../src/Harness.Server/CodingRunHooks.cs), [`GitTools.cs`](../src/Harness.Server/GitTools.cs), [`CodingOverlay.cs`](../src/Harness.Server/CodingOverlay.cs), [`CodingMaintenance.cs`](../src/Harness.Server/CodingMaintenance.cs).

## Layout and git execution

| Path (under the workspace volume) | Content |
|---|---|
| `projects/<project>/repo.git` | Bare repository: default branch, conversation branches `harness/<title-slug>-<id8>`, hidden refs under `refs/harness/`. Root `config`, `HEAD`, `hooks/`, `info/` are read-only to agents. |
| `projects/<project>/worktrees/<conversation>` | One locked worktree per coding conversation (`git worktree lock`; `gc.worktreePruneExpire=never`). |
| `projects/<project>/caches/` | Per-project dependency caches (see [Execution](execution.md#execution-roots-and-sandbox-policy)). |

Every Harness git operation runs in the exec sidecar through the [sandboxed git runner](execution.md#sandboxed-git-runner), under the project descriptor (setup, maintenance) or the worktree's **build** descriptor, with agent hooks and configuration disabled. Plan mode restricts the agent, not Harness. Paths are passed to git relative to the descriptor's directory. The repository config sets `gc.auto=0` and `maintenance.auto=false`, so packing happens only in Harness maintenance; `info/exclude` lists the runtime directories (`/.harness/exec-output/ /.harness/exec-jobs/ /.harness/inbox/ /.harness/outbox/ /.home/ /.tmp/ /.tools/ /.playwright*/`), while `.harness/commands`, `.harness/rules` and `.harness/plans` stay versioned.

**Creating a project.** Empty projects start with an empty root commit on the default branch (`main` unless given). **Import by copy** copies a directory of the owner's agent workspace on owned descriptors: no symbolic link is followed (a link is recreated with its literal target; a link on the source path is refused), special files are skipped, `.git` entries are skipped (no nested repositories), and at the source root `.home`, `.tmp`, `.tools`, `.playwright*`, `.harness/{exec-output,exec-jobs,inbox,outbox}` and, when the whole workspace is imported, its `inbox`/`outbox` attachment areas are skipped. The copy is bounded (200,000 entries, 8 GiB, depth 64); exceeding a bound fails the creation, and a failed creation removes the project and its directory. The copy becomes the root commit of the default branch. The project's default deny rules are seeded in the same transaction as its row.

**Creating a conversation.** The branch starts at the default branch tip, or at a checkpoint of any conversation of the project (fork). Its worktree is created immediately; if that fails, the conversation is kept with its worktree `pending` and the next turn creates it (a run never falls back to the agent workspace). The branch start is recorded as the first (`base`) checkpoint. A pinned project provider/model applies to new conversations; any agent may be chosen.

**From Cloak.** A [coding binding](channels.md#coding-bindings) creates the project's conversations from a channel: one per forum post, or one per text channel with `/new` starting the next. They start at the recorded default-branch commit (`main_commit`) with their worktree `pending` (created before the first run), appear in `GET /api/projects/{id}/conversations` like any other, and their final channel replies carry the turn commit's change summary. A project that a binding targets cannot be deleted.

## Checkpoints, turn commits and rewinds

Change detection uses a private index (`repo.git/worktrees/<c>/harness-index`), reset to HEAD with `read-tree --reset` (stat data of unchanged entries kept) and updated with `add -A`, so the branch, the files and the agent's own index never move while Harness captures. Untracked files above **5 MiB** are left out of checkpoints and commits and reported (tool results, checkpoint `omittedFiles`, a `large_files_omitted` diagnostic); `.gitignore` is respected.

| Checkpoint | When | Where |
|---|---|---|
| `snapshot` | After a completed tool group containing `file_edit`, `file_create`, foreground `exec`, `exec_interactive` or a mutating git tool; for native Codex/Claude Code after each such callback. Read-only groups skip git. Identical trees record nothing. | Commit under `refs/harness/snapshots/<conversation>/<run>/<n>`, parent the previous checkpoint. |
| `turn` | When a run settles (cleanup, after interactive sessions close) and the worktree differs from the branch tip. Subagent runs are committed with their parent's next turn. | Commit on the branch: subject `<agent>: <first line of the turn's request>` (at most 72 characters), body with file stats, `Harness-Run`, `Harness-Conversation` and `Harness-Checkpoint` trailers; author the agent (`agent-<id>@harness.local`), committer `Harness <harness@harness.local>`. |
| `milestone` | `git_checkpoint save`. | Commit on the branch with the given message. |
| `sync` | A completed `git_sync`. | The branch tip after the rebase or merge. |

Non-snapshot checkpoints keep a ref under `refs/harness/checkpoints/<conversation>/<checkpoint>`. A failed snapshot or turn commit never fails or blocks the run: it is recorded in `coding_diagnostics` (shown by the API and the conversation state stream) and resolved by the next success. Snapshots of one conversation are serialized and coalesced: requests that queue behind an in-flight capture are answered by the next capture.

**Restore and rewind.** Restoring to a checkpoint first records a safety point (`refs/harness/safety/<conversation>/<rewind>/files` for the current files, `.../tip` for the branch tip), then rewrites only the files that differ from the checkpoint (a file added later is removed; untracked large or ignored files are never touched, unchanged files keep their timestamps). A whole-conversation restore that crosses a branch commit resets the branch to the newest branch commit at or before the checkpoint that is still an ancestor of the tip, and resets the agent's index to it. Restoring by path never moves the branch.

The user's **rewind** (API, `/undo`) is refused while the conversation has an active or queued turn, a running or process-unsettled background command, or an unsettled subagent. Its two forms:

- **files and conversation**: the files are restored now, and the later messages are hidden when the next message is admitted (turn admission reads the pending rewind through `IPendingConversationRewindSource` and marks it applied; see [`CodingRewindContracts.cs`](../src/Harness.Server/CodingRewindContracts.cs)). A tool-group checkpoint keeps its run visible through that group; a turn checkpoint keeps its whole run. The branch-creation checkpoint has no turn, and a checkpoint recorded during a subagent's work belongs to no turn of this transcript; both support files only.
- **files only**: the transcript stays; the next turn's input carries a coding notice saying which checkpoint the files were restored to.

Rewind creation and redo hold the conversation row lock that turn admission takes while it applies pending rewinds, for the whole restore, so a rewind is either seen by an admission or created after it; a visible-through point is always a tool-group boundary (milestone and sync checkpoints use the end of the group that made them). A conversation rewind whose run an earlier rewind hid is refused at creation, so admission never meets an inapplicable rewind. A newer rewind supersedes an older open one. **Redo** returns files and branch to the newest user rewind's safety point while no new turn was admitted since it (and refuses when the branch moved meanwhile).

**Invariant guard.** After every build-mode `exec`, `exec_interactive` and mutating git tool call, Harness checks that the worktree is on its own branch, that no rebase, merge, cherry-pick, revert or bisect is left in progress outside `git_sync`, and that the default branch still points where it was recorded. A violation is added to that call's result (`coding_invariant_violations`, with the git command that repairs it) and recorded as an `invariant_violation` diagnostic until a later check passes. Turn commits are skipped (with a diagnostic) while the worktree is off its branch or a sync is in progress.

## Agent git tools and the coding overlay

Coding conversations receive the base catalogue plus three tools (a subagent child, which shares its parent's worktree, receives `git_inspect` only):

| Tool | Actions | Notes |
|---|---|---|
| `git_inspect` | `status`, `diff`, `history`, `show` | `diff` compares the working tree (including untracked files) with the merge base (`against: base`, default), the last commit (`head`) or a checkpoint; by path; bounded patch (`max_bytes` 1–128 KiB, default 32 KiB) with a stat summary. Works in Plan mode. |
| `git_checkpoint` | `save`, `restore` | `restore` with `paths` restores those paths from `checkpoint_id` (or the last commit); without paths it rolls back every changed file, crossing branch commits as above. |
| `git_sync` | `start`, `continue`, `abort` | Rebase (default) or merge of the default branch into the branch; refused with uncommitted changes (save a milestone first); conflict state survives between calls; `continue` refuses while conflict markers remain. |

The overlay also appends one system-prompt block (`[Harness coding mode]`: project, branch, base, the git tools, the pull-request route and that `playwright_page` stays rooted at the agent workspace). It is applied by `CodingOverlay.EffectiveSystemPrompt` at every prompt assembly, so the continuation fingerprint hashes exactly what the model receives. The block names no mode.

## Plan mode

Plan/Build is per coding conversation (`coding_conversations.mode` with a revision). The catalogue and system prompt are identical in both modes, so switching keeps prompt caches and native threads. Instead:

- The mode reaches the model as a **coding notice** frame at a turn's input (same anchor and window as the project-instruction frame, recorded after it). Plan mode is announced when the last notice in the context window was not Plan, so it is announced again after every compaction; returning to Build is announced once.
- The `plan_mode` dispatch policy (first in the tool policy chain) refuses `file_edit` and `file_create` outside `.harness/plans/`, and `git_checkpoint`/`git_sync`, with a receipt naming the mode and the next step. The plan belongs at `.harness/plans/<conversation>.md`.
- `exec`, `exec_interactive` and background jobs run under the worktree's **plan** sandbox descriptor (read-only worktree; `.harness/plans`, `.home`, `.tmp` and the exec output areas writable).
- The agent requests Build mode with `ask_user` (the notice tells it to); the user switches with the toggle (`PUT .../coding/mode`) or `/build`. No separate tool exists: `ask_user` already ends the turn, persists the question on every surface and keeps the catalogue fixed.

A mode change is refused while the conversation has a queued or running turn (the mode is fixed for a turn). Switching to Plan while background commands of the conversation are running requires `cancelRunning: true` (their sandbox domain cannot be narrowed); they are cancelled and the switch proceeds.

## Maintenance and storage

`CodingMaintenanceWorker` runs per-project lease rows (`coding_maintenance`, claimed with `SKIP LOCKED`); cutoffs use the injected clock.

| Task | Interval | Effect |
|---|---|---|
| `reconcile` | hourly | A branch whose conversation no longer exists (deleted, or its agent deleted) becomes `abandoned`; for abandoned and merged branches, after their background jobs settle, the worktree is removed and the branch moved to `refs/harness/archive/<conversation>`. Worktree directories that no branch owns are removed. |
| `retention` | daily | 30 days after abandonment or merge, the branch's snapshot, checkpoint, safety and archive refs are deleted and its checkpoints marked unavailable. |
| `pack` | daily, or after 200 snapshots | `git gc --prune=2.weeks.ago`. |
| `reclaim` | daily | In worktrees idle for 14 days, ignored content of `node_modules`, `.venv`, `bin`, `obj`, `build`, `target`, `dist` and `__pycache__` directories is deleted (`git clean -ffdX`): only files the project's ignore rules declare, never tracked files; branch and history stay. |
| `measure` | every 6 hours | History, worktree, dependency-directory and cache bytes (allocated blocks, links not followed); a `storage_warning` when the project exceeds its soft quota (default 10 GiB) or the workspace disk has less than 10% free. |

Projects whose creation never finished (a restart during setup) are removed after an hour. A project lives on the workspace disk (`storageKind: local`) or, chosen at creation, on a remote NFS or SMB share mounted at its project directory ([Remote project storage](remote-storage.md)); a remote project's maintenance waits while its share is offline. Storage cannot be changed after creation.

## Upstream and pull requests

A project can have a GitHub upstream ([GitHub upstream](upstream.md)); the projects module is its directory (`CodingUpstreamDirectory`). `POST /api/projects` with `clone: { url, token? }` creates a project from a GitHub repository: the bare repository is initialized in the sidecar, the upstream service fetches the default branch into local main and saves the upstream, then `HEAD`, the project's default branch and its recorded main commit follow the repository (a default branch name outside the project name rules is refused). When a run settles and its branch tip moved since it was last handed over (a turn commit, milestone, sync or rewind), Harness calls `UpdateAfterTurnCommitAsync` with `rewritten` true when the previously handed-over tip is no longer an ancestor; the upstream service only queues the push for an open pull request. A merged pull request marks the branch `merged` and schedules reconciliation, which removes its worktree and archives the branch like an abandoned one (retention then applies); a fast-forwarded local main updates the recorded main commit the invariant guard checks.

## Coding UI (web)

The Chat page has a **Conversation / Coding** switch at the top of its rail, remembered per tab with the rest of the workspace navigation (`chatMode`). Coding mode's views are one code-split chunk ([`CodingViews.tsx`](../web/src/CodingViews.tsx)), so Conversation mode never downloads them; decoders ([`codingApi.ts`](../web/src/codingApi.ts)), state rules ([`codingModel.ts`](../web/src/codingModel.ts)) and the live-state hooks ([`codingHooks.ts`](../web/src/codingHooks.ts)) are in the main bundle.

- **Projects rail** ([`ProjectRail.tsx`](../web/src/ProjectRail.tsx)): projects expand into their live conversations, each with title, branch, agent, status (active, pull request open or closed, merged, abandoned), Plan badge and ahead/behind against the default branch. Rows other than the selected one read `GET .../coding` and `GET .../pull-request` once per `lastActivityAt`, one at a time with at most two reads in flight; the selected row shows the conversation's live state instead. **New project** creates an empty project, an import by copy or a clone of a GitHub repository (its token is write-only); **New conversation** picks the agent (the project's default first). Rename and delete use the same controls as Conversation mode.
- **Coding bar** under the chat header ([`CodingBar.tsx`](../web/src/CodingBar.tsx)): branch with ahead/behind, the Plan/Build toggle, the plan file (`.harness/plans/<conversation>.md` at the branch tip, through the files API), open issues (live invariant violations, `gitError` and the snapshot's diagnostics) and the pull-request control. A switch to Plan refused because background commands run offers *Cancel N jobs and switch* (`cancelRunning: true`); the toggle is disabled while a turn is queued or running. Without an upstream the control says *Local only* and opens the project's GitHub settings. *Open pull request* first states that the title and body publish the conversation title and turn summaries to GitHub; afterwards a status chip shows open, closed or merged, links to GitHub, says whether new turns update it, and flags forced (lease) updates and push or poll errors. There is no merge control: merging happens on GitHub.
- **Inspector** ([`CodingInspector.tsx`](../web/src/CodingInspector.tsx)) replaces the Runtime panel for coding conversations and keeps it as its fourth pane. *Changes* shows the diff since the branch left the default branch or since the latest turn commit, as a file list with +/- stats and expandable unified diffs (the transcript's `FileDiffView`); a patch cut at 128 KiB lists the remaining files from the stat header and reads each on request. *Checkpoints* groups checkpoints by run (turn commit and its tool steps; branch start and milestones stand alone), shows each checkpoint's diff against the previous one, and offers **Rewind files & conversation**, **Rewind files only** and **Fork new conversation** behind a confirmation that explains both rewinds; a pending rewind shows a banner with **Redo** here and above the composer until the next message is sent. *Files* is a read-only tree and line-numbered viewer of the committed files at the branch or the default branch. Panes read over REST when shown, re-read when the snapshot's latest checkpoint or redo state changes, and abort their reads when they close or the conversation changes. At 900 px and narrower an open inspector takes the conversation's place, with a back control.
- **Project settings** ([`ProjectDialogs.tsx`](../web/src/ProjectDialogs.tsx)): name, the fixed default branch, pinned default agent, provider and model; the GitHub upstream ([GitHub upstream](upstream.md)) with the write-only token (keep, replace or remove; never shown); storage (measurement, snapshot count, disk, soft quota and its warnings, *Measure now*); a link to Settings → Rules showing only the global and this project's rules; and deletion, which shows the server's refusal while conversations exist. The storage location is shown per `storageKind` so remote kinds add a label, not a new view.

The browser check is `npm --prefix web run test:coding` ([`scripts/test-coding-ui.mjs`](../scripts/test-coding-ui.mjs); `HARNESS_CODING_SCREENSHOTS=<dir>` saves screenshots).

## Not in this phase

A run-independent project terminal is a separate slice. A local-only project's branches are browsable, diffable and restorable, but have no route into the default branch inside Harness.

[Documentation index](README.md)
