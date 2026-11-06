# GitHub upstream and pull requests

[Documentation index](README.md) · [Configuration](configuration.md) · [API](api.md#projects-github-upstream-and-pull-requests)

A coding project may stay local-only, or name a GitHub repository as its **upstream**. Harness never merges into the default branch and never commits to it: local `main` (the project's default branch) is a read-only mirror of the upstream default branch, moved only by fast-forward fetches. The only route into `main` is a pull request that is reviewed and merged on GitHub. Source: [`UpstreamService.cs`](../src/Harness.Server/UpstreamService.cs), [`UpstreamGit.cs`](../src/Harness.Server/UpstreamGit.cs), [`GitHubClient.cs`](../src/Harness.Server/GitHubClient.cs), [`UpstreamStore.cs`](../src/Harness.Server/UpstreamStore.cs), [`UpstreamCredentials.cs`](../src/Harness.Server/UpstreamCredentials.cs).

## Settings

| Setting | Rule |
|---|---|
| Repository URL | Exactly `https://github.com/OWNER/REPOSITORY`, optionally ending in `.git`: no other scheme, host, port, user information, path, query, fragment or trailing slash. The canonical owner and name GitHub reports are stored. |
| Token | Optional for a public repository (fetch only); required for pull requests. Write-only: **keep**, **replace** or **remove**, never returned. |
| Default branch | The pull-request base; defaults to the repository's GitHub default branch. |
| Branch prefix | Default `harness/<project-slug>/`. Branch-name components ending in `/`; it may not cover the default branch. Harness pushes only `<prefix><conversation-slug>`. |
| Update open PR after each turn | Default on. |
| Fetch interval | 60–86,400 seconds (default 900), or null for manual **Sync from upstream** only. |

**History rule.** Harness never writes the upstream default branch, and local `main` only ever fast-forwards to it. So an upstream is accepted only when local `main` is the upstream default branch or one of its ancestors. Adding an upstream, changing its repository or changing its default branch first fetches that branch in a dry run (`git fetch --dry-run`: no ref moves; the 5-minute fetch bound applies) and lets git decide the fast-forward; the check and the save run under the project's network lane, so no sync moves `main` in between. Otherwise nothing is saved:

- `upstream_history_mismatch` (`409`): local `main` has commits the default branch lacks. Create the project by cloning the repository from GitHub instead, or make the repository's default branch contain this project's `main` outside Harness first. A project created empty in Harness has only its own root commit, which a repository contains only when that history was pushed to it outside Harness; an imported project likewise starts from its own root commit.
- `repository_empty` (`422`): the repository has no commits on its default branch (Harness never creates that branch); `remote_ref_missing` (`422`): a chosen default branch does not exist.

Changing only the token, prefix or schedules does not fetch. The fetch uses the token that will be saved (anonymous without one), so a token that cannot read the repository is refused here rather than at the first sync.

A save is revision-checked and verified against GitHub before anything is stored (20 s per request): `GET /repos/{owner}/{repo}` with the token that will be used (or anonymously when none is saved), then a one-item pull-request listing to prove *Pull requests: read*. A token whose account GitHub reports cannot push, an archived repository, or a prefix that covers the default branch is refused. Write access itself (*Contents: write* to push, *Pull requests: write* to open) can only be proven by the first push and pull request; their failures name the missing permission. GitHub's token expiry header is stored and shown. The repository cannot be changed while one of its pull requests is open (refused before the history fetch, and again when saving); removing the upstream drops all branch records (pull requests stay on GitHub).

**Use a fine-grained token** limited to that one repository, with *Contents: Read and write* and *Pull requests: Read and write*, and nothing else. To see CI results on the pull-request chip, also grant *Commit statuses: Read*. GitHub serves check runs (GitHub Actions and other apps) to classic tokens and apps but not to fine-grained personal access tokens, so with a fine-grained token the checks summary covers commit statuses only and says so (`partial`).

## Credentials

Tokens never enter the sandbox. Agent commands (`exec`, terminals, templates) cannot push structurally: the execution container's git runner has no transport subcommands and no credential, and the server-side network runner below is not reachable from tools.

At rest a token is AES-256-GCM ciphertext in `project_upstreams.credential_ciphertext`, bound to its project, under a key the operator provisions as a server-only file (`Upstream:CredentialKeyPath`, see [Configuration](configuration.md#credential-key)). Database rows and backups therefore do not reveal tokens; the key is not in the database, the environment, the execution container or any workspace, and a world-readable key file is refused. Without a usable key (none configured, or a configured file that is absent or unreadable, such as the optional Kubernetes Secret not created), the upstream view reports `credentialStorageAvailable: false` and saving a token, or cloning with one, reports `credential_storage_unavailable` before the token is sent to GitHub; a key file provided later is used without a restart. If the key changes, saved tokens report `credential_key_changed` until they are entered again. Tokens are never logged, and request records redact them in their string form.

## Network git (server side)

All local git runs in the execution container ([Execution](execution.md#sandboxed-git-runner)). The only server-side git is credentialed `fetch` and `push` against the configured repository (PHASE2-DESIGN D1.1):

- **Repository.** The project's bare `repo.git` on the workspace mount with explicit `GIT_DIR`, never a worktree (worktree metadata holds execution-container paths and is not needed). The repository is opened component by component without following links, and every run is refused while `objects/info/alternates` or `objects/info/http-alternates` exists (`repository_alternates`).
- **Confinement.** Git runs under Landlock through the managed sandbox: the project directory is the sandbox root and `repo.git` the only writable rule; nothing else of the workspace volume is readable. An alternates file an agent plants after the check still cannot make git read another project's objects. This needs the same Landlock support as the execution container.
- **Configuration.** No system, global or user configuration (`GIT_CONFIG_NOSYSTEM=1`, `GIT_CONFIG_GLOBAL=/dev/null`, nonexistent `HOME`), `core.hooksPath=/dev/null`, fsmonitor, auto-gc, maintenance and commit-graph writes off, submodules off, `protocol.allow=never` with only `protocol.https.allow=always`, `credential.helper=` (empty), `http.followRedirects=false`, `http.sslVerify=true`, no prompts, editors, pagers or optional locks. The environment is built from scratch: the execution container's git runner's isolated base without its time zone (fetch and push print no dates).
- **Credential.** Only as a host-scoped `http.https://github.com/.extraHeader` (`Authorization: Basic` with `x-access-token`) supplied through `GIT_CONFIG_COUNT/KEY/VALUE` in git's own environment: never in argv, the repository configuration or a file.
- **Refspecs.** Fetch: `+refs/heads/<default>:refs/remotes/upstream/<default>` (a forced mirror) and `refs/heads/<default>:refs/heads/<local default>` with `--show-forced-updates`, so git performs the ancestry check and refuses a non-fast-forward of local main. Push: `<commit>:refs/heads/<prefix><slug>`, optionally with `--force-with-lease=<that ref>:<expected>`.
- **Bounds.** Fetch and push 5 minutes, clone 15; stdout 512 KiB and stderr 64 KiB retained; cancellation stops the process group. Failures map to actionable codes (`credentials_rejected`, `permission_missing`, `repository_not_found`, `repository_moved`, `remote_ref_missing`, `network_unavailable`, `git_timed_out`, ...) by git's own messages, never by words in the quoted URL (a redirect is curl's `returned error: 30x`, since redirects are not followed); git never prints the header.

## Pull requests

**Open** (`POST /api/conversations/{id}/pull-request`, or `/pr` on the web and Cloak):

1. Push the conversation branch's tip (its latest turn commit; uncommitted worktree changes are not part of a pull request) to `<prefix><slug>`.
2. Reuse the branch's open pull request if there is one (also one opened directly on GitHub), otherwise create one against the default branch. Repeating the request is idempotent: it pushes new turn commits and returns the same pull request. The tracked pull request is read before pushing: one merged since the last poll is recorded and the request is refused (`pull_request_merged`) without a push or a second pull request.
3. The title is the conversation title; the body is a Harness-owned region between `<!-- harness:summary:start -->` and `<!-- harness:summary:end -->` with a link back to the conversation (when the web supplies `conversationUrl`) and the latest 30 turn summaries. Later updates replace only that region, so reviewer text around it stays; without the markers the body is left alone. `@` mentions, `#` issue references (which with a closing keyword such as "fixes #12" would close issues on merge) and comment markers in conversation text are neutralized.

**Updates.** While a pull request is open and the project allows it, each turn commit is queued (`UpdateAfterTurnCommitAsync`) and pushed by the worker, off the run's settlement path, then the summary region is refreshed. The worker reads the pull request before pushing: one merged or closed since the last poll is recorded (a merge is settled) and receives no push. A queued commit that the remote branch already contains (an interactive `/pr` pushed a newer tip meanwhile) is dropped, never pushed over the newer one. A failed summary refresh after a landed push is reported as a poll error, not a push error.

**Rewrites and force pushes.** A normal push is fast-forward only. Harness force-updates only the conversation's own branch, and only with `--force-with-lease` on the commit Harness last pushed there: after a rewrite (a `git_sync` rebase or a rewind across a pushed turn commit), or when a plain push was rejected while GitHub still holds exactly that commit. The pull request records the forced update (`forcedAt`, `push: "forced"`) for the UI. Anything else on the remote branch (another push, GitHub's *Update branch*) is never overwritten: the push fails with `remote_branch_changed` (or `remote_branch_diverged` for a branch Harness never pushed) and waits for the next turn commit. A conversation keeps the remote branch name it was first pushed under (also after a prefix change); if the settings later make that name the default branch, every push is refused with `invalid_settings` instead, so the default branch is never written.

**Polling.** Open pull requests are read every 60 seconds with conditional requests (an unchanged pull request answers `304` and costs no rate allowance). Each poll of an open pull request then reads its head commit's CI, also conditionally: the combined commit status (`GET /repos/{o}/{r}/commits/{sha}/status`) and the check runs (`.../check-runs?filter=latest`), one page of 100 each. The summary is `checks { state, total, failed, partial }` on the pull-request view: `failure` when any status or run failed (failure, error, timed out, cancelled, action required, startup failure), else `pending` while any is queued, running or beyond the page read, else `success` when any succeeded, else `neutral` (only neutral, skipped or stale); `none` when nothing reports, `unavailable` when the token may read neither source. A source GitHub refuses (`403`/`404`) is recorded as refused, makes the summary `partial`, is not a poll failure and is asked again after an hour or for a new head commit; rate limits and outages are poll failures as usual. `checks` is null until read for the current head commit. The summary is stored per pull request (`project_pull_requests.checks`, with each source's ETag). Merged is read from the pull request's own state, so squash and rebase merges count; ancestry is never used. On **merge** Harness fetches the default branch (fast-forwarding local main), asks the projects module to mark the conversation merged and archive its branch, and stops polling. A **closed** pull request leaves the conversation usable; opening again creates a new pull request for the same branch.

**Rate limits.** `X-RateLimit-Remaining: 0` blocks further requests with that token until `X-RateLimit-Reset`; secondary limits wait for `Retry-After`, or one minute when GitHub gives none. Blocked requests fail locally with `rate_limited` and `retryAt` and do not contact GitHub; the worker reschedules at that time.

## Sync and clone

**Sync from upstream** (`POST /api/projects/{id}/upstream/sync`, and the scheduled fetch) fetches the default branch and fast-forwards local main. Local main cannot diverge by design; if it has commits the upstream lacks, sync reports `diverged` as an **invariant violation**, leaves it untouched and records it in the project's fetch status.

**Clone from GitHub** is part of project creation: the projects module creates the project and an empty bare repository through the execution container, then calls `CloneProjectAsync`, which verifies repository and token, fetches the default branch into local main and saves the upstream (the project starts with it configured, auto-update on, 900-second fetch interval). An empty GitHub repository is refused (`repository_empty`): push an initial commit first.

## Worker

`UpstreamWorker` claims due rows with ten-minute leases (`FOR UPDATE SKIP LOCKED`), at most 16 per pass, every 15 seconds or when signalled: queued pushes, due polls, unsettled merges, then due fetches. Network work for one project is serialized in-process (one server replica). Transient failures retry after five minutes or at the rate-limit reset (a failed fetch, scheduled or interactive, reschedules the next scheduled fetch that way instead of after the fetch interval); permanent push failures wait for the next turn commit. A due push whose token is missing or unusable is recorded as a push failure too (`credential_missing` and the other credential codes are permanent), so the row is not claimed again on every pass.

## Projects-module integration

The projects module provides `IUpstreamProjectDirectory` (`CodingUpstreamDirectory`, see [Coding projects](coding.md#upstream-and-pull-requests)) and calls the service:

| Contract | Direction |
|---|---|
| `FindProjectAsync(owner, projectId)` → name, local default branch | projects → upstream |
| `FindConversationBranchAsync(owner, conversationId)` → project, branch slug, tip commit, title, turn summaries | projects → upstream |
| `MarkBranchMergedAsync(owner, projectId, conversationId, mergeCommit)` (idempotent: mark merged, archive the branch) | upstream → projects |
| `DefaultBranchUpdatedAsync(owner, projectId, commit)` (local main moved) | upstream → projects |
| `UpdateAfterTurnCommitAsync(owner, projectId, conversationId, newTip, rewritten)` after each turn commit, rewind or sync that moved the branch | projects → upstream |
| `CloneProjectAsync(owner, projectId, url, token)` during clone-from-GitHub creation | projects → upstream |

The projects module's schema adds `project_upstreams_project_fk` (`(project_id, owner_user_id) → projects(id, owner_user_id) ON DELETE CASCADE`) and `project_pull_requests_branch_fk` (`(conversation_id, owner_user_id) → project_branches(conversation_id, owner_user_id) ON DELETE CASCADE`).

## Verification

`UpstreamContractsTests`, `UpstreamGitRunnerTests`, `GitHubClientTests` and `UpstreamPostgreSqlTests` cover the checks summary (conditional reads, refused check runs reported as partial without a poll failure or a retry every poll), URL validation, the history rule (dry-run fetch, mismatched and empty-project mains, empty repositories, missing default branches), write-only credentials and key handling, the network runner against a loopback smart-HTTP server (`git http-backend` requiring the header credential), push and lease semantics, alternates refusal and Landlock confinement, cancellation, the GitHub client against a fake API (pull-request lifecycle, conditional reads, error mapping, primary and secondary rate limits), and the pull-request state machine (auto-update, rewrite leases, refused overwrites, squash merge settlement, closed and adopted pull requests, fast-forward-only sync, clone, `/pr`). The fixture's plain-HTTP transport is allowed only through `UpstreamEndpoints.Loopback`, which accepts loopback addresses only; production endpoints are fixed. No test contacts GitHub or uses a real token. Live GitHub behaviour (fine-grained permission errors, secondary limits, the expiry header format) is verified only against GitHub's documentation.
