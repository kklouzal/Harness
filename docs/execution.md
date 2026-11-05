# Tools and execution lifecycle

## Choose the correct lifetime

| Work | Tool / lifetime |
|---|---|
| One bounded command | `exec`; wait for completion. |
| Independent long-running command | `exec` with `background: true`; a durable job and later result, not a detached foreground descendant. |
| Program requiring stdin/terminal state | `exec_interactive`; a PTY owned by the current run. |
| Browser work across turns | `playwright_page`, `playwright_act` and `playwright_inspect`; one conversation-scoped managed browser, subject to idle expiry. |
| Read one public web page as text | `web_fetch`; Core-executed, private-network guarded, no browser or JavaScript ([Web Fetch](web-fetch.md)). |
| Files | `file_list`, `file_search`, `file_read`, `file_create`, `file_edit`; confined to the conversation's execution root. |
| Compiler/type-checker problems, semantic navigation | `diagnostics`, `code_navigate`; offered while a [language pack](language-packs.md) is installed. |
| Scheduled independent work | `cron_list` / `cron_edit` or the Cron UI. |
| Resume this work after a delay | `yield_until`; persist a wake and end the current turn. |
| Parallel bounded analysis/work | `subagent_create`, `subagent_status`, `subagent_cancel`, `subagent_wait`. |
| User decision required | `ask_user`; persist the question and end the turn. |

The fixed catalogue and each tool’s parser are authoritative for exact fields. Unknown/duplicate fields and invalid combinations are rejected before execution; tools do not gain an arbitrary JSON escape hatch because another tool accepts code.

## Commands and persistent workspaces

`exec` invokes `/bin/bash --noprofile --norc -c` in the conversation's persistent execution root (see [Execution roots and sandbox policy](#execution-roots-and-sandbox-policy)): the selected agent’s workspace, or a coding conversation's project worktree. `command` is a nonblank bounded string. Optional `background`, `parallel`, and `steer_on_complete` default to false. `parallel` applies only to compatible foreground siblings in one batch; steering on completion applies only to a background job. `timeout_seconds` is a JSON integer, not a quoted string (`60`, not `"60"`): a positive override or `-1` for explicitly unlimited background work only. A rejected argument has not dispatched a command; correct the matching tool submission rather than coercing the value or treating the field as unavailable.

Foreground/background default timeouts are 900/3,600 seconds and are adjustable in Runtime Settings. A foreground shell that leaves owned descendants behind fails and those descendants are terminated. Cancellation/timeouts target every owned descendant (the launcher's command session and its adopted children); a successful shell exit alone is not permission to retain untracked daemon work.

The command environment is deliberately bounded: Bash and trusted tool PATH, the root’s `.tools/bin`, `.home`, `.tmp`, locale/time zone, and the documented noninteractive/Playwright settings; a worktree root adds its project's dependency-cache variables; installed [language packs](language-packs.md) add their toolchains (for example `dotnet` with `DOTNET_ROOT`, placed after `.tools/bin` on PATH). No server/database/identity/Codex/channel secrets, `BASH_ENV`, profile or arbitrary workspace environment file is inherited. `TMPDIR` is persistent per-agent scratch; global `/tmp` and `/dev/shm` remain bounded shared volatile mounts.

System packages cannot be installed at runtime. The reviewed exec image provides `esbuild` 0.28.2 on `PATH`. Bake other common dependencies into the reviewed exec image; put occasional user-owned tools in the workspace. New agent-workspace ignores cover `.harness`, `.tools`, `.home`, `.tmp` and Playwright state without replacing an existing user-maintained ignore file; worktrees are never seeded with one (their runtime directories are excluded through the repository's `info/exclude`). No automatic `STATE.md` is created to compete with the goal ledger.

## Owner Pods

Each owner has at most one Pod, created on demand by the server in namespace `harness-execution` (template in [`OwnerPodTemplate.cs`](../src/Harness.Server/Execution/OwnerPodTemplate.cs), pinned by the admission policy in [`execution.yaml`](../deploy/kubernetes/execution.yaml)). It holds an execution container and a native-provider worker, with separate process namespaces and disjoint mounts, no API token and `restartPolicy: Never`. The execution container mounts that owner's subtree `users/<owner>` of the workspace store at `/workspaces`, so everything below `/workspaces` keeps one layout and a runtime never learns whose tree it holds. Below, "sidecar" means that container.

The server's coordinator keeps one durable row per owner (`user_execution_runtimes`) and reserves capacity in it before touching Kubernetes: at most `Execution:MaximumActivePods` (default 6) potentially live generations, counting every Pod whose end is not yet proved. Concurrent requesters join one start. A generation is admitted only after both components prove the exact owner, generation and Pod UID over their sockets and that generation's recovery has run. A missing API object or a failed phase is not proof a process ended: such an owner stays quarantined, and nothing replaces it, until the sockets refuse. Other owners are unaffected, and the server needs no Pod to be healthy.

**What starts a Pod.** Shell, PTY, browser, language, git and compression work, through a lease from `IOwnerRuntimes.AcquireAsync`; acquisition failure is an ordinary tool error with `executed: false`, and nothing runs anywhere else. A run acquires at its first tool that needs the runtime and keeps its lease across the gaps between tool calls until its resources close; each background job and project terminal holds its own; other work holds one for the call. Waiting for a start spends none of a tool's own timeout. Harness-side file tools do not need a Pod, and Compose has no owner Pods: there every such operation reports `execution_unsupported`.

**What does not.** `GET /api/runtime` and `GET /api/language-packs/runtime` (which report `stopped`), the conversation stream's session list, the resource line of a run's status frame, the 5 s lifecycle observation, a project's branch counts and the branch view of `GET .../coding` (whose `git` is then null, which is not an error), coding maintenance (deferred until the owner's Pod next runs), and automatic project analysis (a person's request does start it). Browsing a ref with the files API, a diff or a checkpoint is a person's explicit action, so it may start the Pod.

**Idle stop.** With no lease, no live work in either container (tracked executions, compressions, terminals, browsers, native operations, pending sign-ins, credential writers) and 10 minutes since activity, the coordinator moves the row to draining and deletes the Pod by its exact UID, 60 s grace. Workspace and native state stay. Work arriving meanwhile waits for the next generation. Live handles do not survive a generation: a terminal reports it ended, and a browser or PTY session is gone.

**Recovery.** At server start, only the database: every interrupted run is failed, and each owner's running background jobs are settled unless they belong to that owner's live generation. Stopped owners need no runtime for any of this. When a generation connects, new or after a server restart, it closes its sessions, takes a fresh fence and settles that owner's jobs dispatched into earlier generations, plus its terminals; when one is proved terminated, its rows settle even if no new generation follows. `exec_jobs.execution_lifecycle_generation` names the Pod a job went to, which is not `execution_runtime_generation`, the fence counter that advances at each reset inside one process. A runtime's reports (lifecycle events, its boot notice) are that tenant's claims: they wake only that owner's conversations, under an ID derived with the owner in it, at a time no later than now.

**Storage limits.** The workspace PV's declared capacity is not a quota, and Harness claims no per-user hard disk limit: an owner's shell writes are bounded only by the shared filesystem. A nested remote share or the native-state root has no bound from it either. Project quotas would need configuring and testing on the backing filesystem first. Encryption at rest and a per-Pod process limit are likewise not provided.

## Nodes

A **node** is where a tool executes: `harness`, the owner's execution container described below, or one enrolled [device](companion.md). The exception to "one root per conversation" is here: a node-targeted call runs on that computer, with its user's full authority, and no root, sandbox or Landlock domain applies.

| Tools | Node behavior |
| --- | --- |
| `exec`, `exec_interactive` | Optional `node`. Device targets also accept `shell` and `cwd`, which are refused on Harness, where Bash at the workspace root is unchanged. |
| `exec_status`, `exec_cancel`, `exec_history` | No parameter: the job or session already identifies its node. |
| `file_read`, `file_list`, `file_search`, `file_edit`, `file_create` | Optional `node`, with the same content limits. A device edit is a hash-checked read and write. Relative device paths resolve against the directory `cwd` last set in this conversation, initially the user's home. |
| `node_copy` | One file between two nodes, through artifacts. |
| `desktop_view`, `desktop_act`, `desktop_record` | Device only; a call that resolves to Harness fails with `node_required`. |
| Everything else | Harness only, with no `node` parameter. |

**Choosing the node.** An explicit `node` if the run's scope permits it; otherwise the run's default, snapshotted at claim (`runs.default_node_id`, `runs.node_scope`), as `runs.multi_user_channel` is. A selection changed while a run is active applies from the next run.

| Conversation, first match wins | Default set by | Explicit `node` |
| --- | --- | --- |
| Subagent | Its parent run's default | As the parent |
| Coding | Harness, in this release | Any device in Build; none in Plan |
| Cloak-bound, including voice and sub-conversations | The binding's **Tools run on** | With **Restrict to this node only**, on by default, fixed to that node: another value is refused, even `harness`, and `node_copy` moves files only between it and Harness. Turned off, any device, and anyone who can talk to the binding can ask the agent to use one |
| A cron job's conversation | The job's node | Fixed, as above |
| Web | The conversation's **Node** dropdown | Any device |

Only the web UI can change a default or scope. `cron_edit`, channel commands and every other model- or channel-facing path have no node field.

**No fallback.** A selected node that is offline, revoked or lacks a capability fails the call, and nothing runs anywhere else. A revoked device stays selected until the owner changes it.

**The catalog does not follow online state.** Node parameters and device tools appear when the conversation can reach a device: a fixed conversation when its node is a device, any other when an active device exists. Pending setups do not count. So the catalog and continuation fingerprint change only at owner events, once, like the language tools. The `[Harness nodes]` runtime frame at a run's input lists the nodes, online state, default and scope, and is recorded only when that list changed in the context window. It is a hint; a call's result is the authority.

**Every node failure reaches the model.** A failure is a normal failed tool result, and the run continues:

```json
{"status":"node_unavailable","code":"device_offline","node":"dev-01","executed":false,"retryable":true,"last_seen":"2026-11-02T18:00:00Z","available_nodes":["harness"],"error":"Node dev-01 is offline, last seen 4 minutes ago. Nothing was run. Tell the user, try again later, or use another permitted node."}
```

`executed` is `false` or `"unknown"`, and says whether repeating a call is safe. `retryable` is true for `device_offline`, `desktop_busy`, `device_updating`, `identity_conflict` and `overload`, and false for states the model cannot fix by waiting. `available_nodes` lists only what the scope permits.

**Unknown outcomes.** Harness journals each effectful call in `companion_device_calls` and commits the reservation before the frame leaves: if that fails, nothing is sent. A repeated call ID resolves through its record, and a changed request is `duplicate_id_conflict`. A call with no terminal result gets `call.inspect` when the device is reachable, waiting at most until the call's own deadline. If it is still unknown, the receipt says `outcome_unknown` with `executed: "unknown"`. Harness never repeats the call, and the conversation is not quarantined. This differs on purpose from the stop-the-run rule for uncertain sidecar acknowledgements, which exists because Harness must prove its own processes are settled. It provides duplicate suppression with explicit uncertainty, not exactly-once effects.

**Device jobs.** A background `exec` is an `exec_jobs` row with `device_id` and `device_job_id`, so status, history, wakes and `steer_on_complete` work as usual, with output in the usual log files on Harness. It has no sidecar slot and counts only against the device's own 4-job limit. `DeviceJobSupervisor` follows it with `process.inspect`. A device that loses its connection cancels what it owns, so a server or proxy replacement ends a device job: the supervisor resumes after a server restart, reads how the job ended, and reports it `interrupted`, with its partial output and a wake. So does a device that stays away for a minute. Nothing is replayed. A device job runs for at most 3,600 seconds, and longer or unlimited is refused rather than shortened.

**Interactive device sessions.** An `exec_interactive` session on a device is the same row, with `device_id`, `device_job_id` and its terminal size. While its run runs it lists with the run's sessions and the read-only terminal in the web UI follows the output Harness keeps; `exec_status`, `exec_cancel` and `exec_history` take its session ID. As on Harness it ends with its run, and at 1 MiB of output as `output_limit_exceeded`. A session wakes nobody unless its device was lost. Nothing can be left running out of reach: the run closes its sessions; the supervisor cancels any row whose run is over, which covers a run that could not and a previous server lifetime's; a start with no answer is asked about by call and cancelled; and a device whose connection is lost cancels what it owns.

**Desktop tools.** A run takes a device's desktop on first use, keeps it with `desktop.keepalive`, and releases it when it ends. Another run gets `desktop_busy` immediately, naming the conversation holding it. There is no server queue, because that would hide a wait the model can reason about. A `desktop_act` batch is at most 64 actions and 61,440 bytes of text, refused with the limit named and nothing partly done. A failed batch reports its progress and failing index.

**Policy.** Every node-targeted call passes `ToolCallPolicyChain` before dispatch, and a refusal names the node. `project_storage` applies only to Harness targets. In Plan mode, every device target is refused, including `node_copy` in either direction and all desktop tools, because a device has no Landlock; `exec_status`, `exec_cancel` and `exec_history` keep working for a job started in Build. `tool` deny rules apply on every node. **`shell` and `path` rules apply to Harness targets only:** they parse Bash and are workspace-relative, and have no meaning on a device. So a device has no command or path rule, and the seeded force-push rule does not cover it. The Harness side of a `node_copy` is an ordinary workspace path, under the path rules. Deny rules remain guardrails, not the security boundary.

## Execution roots and sandbox policy

Every conversation has one execution root, apart from [node-targeted calls](#nodes), resolved by `ExecutionRootResolver` from the agent and conversation: a coding conversation (or a subagent child of one, through `subagent_tasks`) runs in its project worktree, everything else in the agent workspace. Runs, background jobs, attachment uploads and retirement, and job-log readers all use this one resolver; readers resolve without creating or repairing a root, and a missing, replaced or symbolic-link worktree fails explicitly instead of being recreated. Coding bindings come from the [coding projects](coding.md) store, which keeps resolving a binding while its worktree exists, also after the conversation was deleted; a run whose worktree is still `pending` creates it before the root is prepared. The browser stays rooted at the agent workspace.

| Root | Sidecar path | Server path |
|---|---|---|
| Agent | `/workspaces/<agent-id>` | `Workspaces:RootPath/<agent-id>` |
| Worktree | `/workspaces/projects/<project-id>/worktrees/<conversation-id>` | `Workspaces:RootPath/projects/...` (same layout) |
| Project setup (git only) | `/workspaces/projects/<project-id>` | same layout |

A project on a remote NFS or SMB share has exactly this layout: the share is mounted at the project directory itself ([Remote project storage](remote-storage.md)). The project directory also holds the shared bare repository `repo.git` and the per-project dependency caches `caches/{npm,pnpm-store,uv,pip,nuget,ccache}`. Worktree commands get `HOME=<worktree>/.home`, `TMPDIR=<worktree>/.tmp`, `<worktree>/.tools/bin` first on `PATH`, and `npm_config_cache`, `npm_config_store_dir`, `UV_CACHE_DIR`, `UV_LINK_MODE=hardlink`, `PIP_CACHE_DIR`, `NUGET_PACKAGES` and `CCACHE_DIR` pointing at those caches, created on demand. Harness-managed attachment areas are `inbox/` and `outbox/` in an agent workspace and `.harness/inbox/` and `.harness/outbox/` in a worktree, so uploads never become repository content. Absolute paths that file tools accept are the root's own exec path (`/workspaces/<agent-id>/…` or the worktree path).

The server never sends filesystem paths to the sidecar, nor the owner: a root descriptor names IDs within the one owner tree that sidecar has. Requests carry a root descriptor; the sidecar maps its IDs to the fixed layout, opens every component with symbolic links refused, creates only the runtime directories (`.home`, `.tmp`, `.tools/bin`, `.harness/{plans,exec-output,exec-jobs}`, `repo.git/logs`, caches), and builds the policy itself. The git layout is validated before any directory is created, so a missing or linked git layout refuses the root unchanged; a runtime directory that is itself a symbolic link refuses the root when the walk reaches it. In plan mode, any file in a writable runtime directory that is a hard link to a file outside it (a tracked worktree or git file) is copied to a private inode first, so a link planted in Build mode cannot make a plan-mode write reach the read-only worktree. Policies (classes `rw` every right, `ro` read, `rx` read and execute, `tmp` write without execute or device creation):

| Root | Rules |
|---|---|
| Agent | The workspace `rw` (unchanged; no policy is sent). |
| Worktree, build | Worktree `rw`; `repo.git` `ro`, with `objects`, `refs`, `logs`, `worktrees/<conversation>` (and `rr-cache` when present) `rw`; each project cache `rw`. |
| Worktree, plan | Worktree `rx`; `.harness/plans`, `.harness/exec-output`, `.harness/exec-jobs`, `.home`, `.tmp` `rw`; `repo.git` `ro`; caches `ro`. |
| Project setup | The project directory `rw`. |

Every root also receives the same fixed system rules (tools and libraries read/execute, configuration and kernel metadata read-only, standard devices, writable no-execute `/tmp` and `/dev/shm`); a policy can neither widen nor narrow them. Other agents' workspaces and other projects are never granted. A Landlock domain cannot be narrowed after start, so a background job or terminal started in build mode keeps build access until it ends.

The native launcher receives a policy as a counted argument block, `--policy COUNT CLASS PATH ...`, before the mode and workspace, so a path can never be confused with the command, and stdin stays free for terminal control and git input. It refuses anything outside its grammar (at most 32 entries), then re-validates each entry: lexically canonical, identical to its `realpath`, opened with `openat2` refusing symbolic and magic links, a directory, and inside the workspace's own project directory. A policy workspace must be a project directory or one of its worktrees; a policy-less workspace must be exactly `/workspaces/<agent-id>`. Any failure stops before confinement with exit 125. The managed fallback (`--harness-exec-sandbox`, used without the isolated runtime) applies the same classes, scope check and link refusal with its smaller fixed system list.

### Sandboxed git runner

All Harness-initiated local git runs in the sidecar through `POST /v1/git`, under the root's policy (worktree build/plan, or project setup for `init --bare`, `worktree add/lock/remove` and maintenance). There is no server-side local git: a worktree's hooks, config and `gitdir`/`commondir` files are agent-writable, and inside the sandbox they can do nothing the agent cannot already do. A request carries the root descriptor, an argv whose first element is an allowlisted local subcommand (no transport, credential, daemon or interactive commands; no global options), an optional environment overlay limited to `GIT_INDEX_FILE` (a relative path inside the root's own git directory) and `GIT_AUTHOR_*`/`GIT_COMMITTER_*`, at most 4 MiB of stdin, and a 1–900 second timeout. The sidecar runs `/usr/bin/git` directly with `-c core.hooksPath=/dev/null -c core.fsmonitor=false -c gc.auto=0 -c maintenance.auto=false -c protocol.allow=never`, `--no-ext-diff --no-textconv` for diff-producing commands (`--no-textconv` for `blame`), and an environment it builds from scratch: explicit `GIT_DIR`/`GIT_COMMON_DIR`/`GIT_WORK_TREE` (never discovery), `GIT_CONFIG_NOSYSTEM=1`, `GIT_CONFIG_GLOBAL=/dev/null`, `GIT_ATTR_NOSYSTEM=1`, `GIT_NO_REPLACE_OBJECTS=1`, `GIT_OPTIONAL_LOCKS=0`, no prompts/editors/pagers, a nonexistent `HOME`, `C` locale and the configured time zone. It is supervised and settled like a foreground command (its own one-request scope in the foreground allowance). The reply has the exit status, stdout (first 512 KiB) and stderr (first 64 KiB) as bytes with truncation flags, and the duration; a result without confirmed process settlement is an error, never a success. Credentialed network git (fetch and push to a project's GitHub upstream) is the one server-side git path; see [GitHub upstream](upstream.md#network-git-server-side).

## Verification evidence and browser readiness

An `exec` success means the process exited successfully, not that every printed check was true. Test assertions must cause a nonzero exit on failure. Check the final edited artifacts after the last relevant mutation; an earlier test or syntax-only rebuild does not certify later behavior. Report the actual checks and gaps. DOM stubs are useful unit fixtures, but they do not measure real browser layout, overflow, interactions, screenshots or visual fidelity.

`playwright_page` permits absolute HTTP(S) URLs without embedded credentials and `about:blank`, not `file://`. Serve workspace artifacts over HTTP, establish that the tracked server job has started, and independently verify its endpoint is ready. A queued receipt is not a running service, and a running process is not proof that its HTTP endpoint is listening. Use `open` to establish a browser session before `goto`, then inspect the page and relevant console/request failures. Keep any server foreground inside its tracked background command; shell-detached descendants are terminated after their owning command exits.

Landlock confines persistent access to the root's policy plus permitted immutable tools/configuration and standard devices. Other agents’ workspaces and server-control files remain denied. The sidecar still shares its network, PID/user environment and volatile filesystems among commands; this is not a hostile-tenant VM boundary. Language-pack project checks additionally run with TCP bind and connect denied by Landlock (kernel ABI 4, Linux 6.7 or later; on older kernels only their offline configuration applies); Landlock does not restrict UDP.

Commands reach the public Internet and DNS, and nothing private: the namespace's policy in [`execution.yaml`](../deploy/kubernetes/execution.yaml) denies other Pods, the Harness front doors, PostgreSQL, the cluster, nodes and metadata endpoints, and an Administrator's per-account allowlist can only add ranges those denials still outrank. Commands are not API callers: the server admits a request only with the web proxy's key, which they never receive. Treat everything a command can reach by address alone, such as unauthenticated LAN model endpoints, as reachable by any agent. See [Trust boundaries](architecture.md#trust-boundaries).

The runtime signals a process it started (a launcher to cancel, time out or stop) only through a Linux process handle (pidfd) that it has proved still names that process by its exact command line, which carries a per-launch `--identity` token; it never signals a numeric PID or process group, which an unrelated process may hold once the started one has exited. Descendants are stopped by their launcher, which pins each one the same way; a launcher that has to be killed writes no settlement proof, so its descendants stay unconfirmed and keep their ownership.

The trusted PID1 runtime and native supervisors disable their own dumpability so
same-UID workspace commands cannot reopen their process descriptors or debug
control/cleanup authority through `/proc`. Executed workspace programs retain
normal dumpability and their supported debugging tools. Failure to establish the
runtime-owner guard prevents startup, rather than weakening that boundary.

After establishing a fresh PID1 container lifetime and before command admission,
startup reclaims only the previous lifetime's validated protected proof cache
(at most 65,536 lower-case GUID-named regular files, each 0 or 1 byte). Invalid entries,
links, excess cache or cleanup failures stop startup; the control token and other
control files are not cache and are not removed. Live-owner proofs are never
reclaimed by a periodic scan or mistaken for persistent execution authority.

## Output and file operations

Foreground stdout/stderr have separate 65,536-byte inline previews. Exact captured bytes that exceed the inline representation are spilled to `.harness/exec-output/<execution-id>/{stdout,stderr}.log`; the result provides a deterministic marker/path and counts. A truncated preview keeps the start and the end of the stream around one omitted-middle marker. The tail gets three quarters of the text budget, because build/test output usually ends with the decisive error or summary; the head keeps the opening context and first reported failure. The marker is `[... N bytes (L line breaks) omitted from byte offset O of T; full output saved at <path> ...]`, followed on the next line by the `[HARNESS_SPILL path=<path> offset=0 total_bytes=T]` integrity sentinel that compaction preserves. Offsets and counts are raw captured bytes, and line breaks are the `\n` bytes in the omitted range, so `tail -c +$((O+1)) <path> | head -c N` reads exactly the omitted part. Both cuts fall on UTF-8 scalar boundaries. UTF-8 replacement in a readable preview is not proof of original binary identity. Read the spill or use binary file modes when exact bytes matter. A spill failure is explicit rather than a successful truncated result: the marker then ends `full output was not preserved ...]` with no path or sentinel, and the result carries the stream's `*_spill_error`. Background jobs write complete logs instead; `exec_status` returns their tails (below).

The isolated runtime tracks foreground commands by agent/run/tool ID and the
recovered runtime generation, using the same protected native proof authority as
background work. Closing a run fences late requests before joining its foreground
commands and PTYs; detached background jobs remain separately owned. A disconnected
request, supervisor exit, empty output, or terminal database status is not settlement
proof. An uncertain foreground acknowledgement stops the run; failed cleanup keeps
its conversation quarantined rather than continuing into another tool/model call.

Foreground admission is bounded to 64 concurrently occupied commands (matching
the declared maximum run-worker count), independently of the background allowance
(at most 32). Parallel waves share this allowance; exhaustion rejects before any
process starts. The registry retains at most 65,536 execution IDs and closed-run
fences until confirmed generation recovery. Background and foreground recovery
must both finish before workers dispatch new work. Physical confirmation does not
prove task success or make repeating external effects safe.

Interactive PTY starts carry the same runtime identity/generation fence and consult
the shared closed-run authority. A delayed start after run closure or generation
recovery is rejected before a process starts; closing the manager stops new admission.
Generation recovery joins previously admitted PTYs before publishing its new fence.
If closed-run fence capacity is exhausted, PTY admission closes and captured cleanup
is still attempted; the failed outcome requires controlled runtime replacement.

Private runtime replies have operation-specific deadlines covering headers and
body reads. Foreground and finite background commands allow their rounded-up
native timeout plus 20 seconds; explicitly unlimited background services remain
caller-owned without a reply deadline. Interactive actions allow their requested
wait plus 20 seconds (a project terminal's start waits 0), browser actions 75+20 seconds, PTY reads their requested wait
plus 5 seconds, and PTY lists 5 seconds. Scoped/startup closure allows 35 seconds,
file cancellation 25 seconds, and fenced startup recovery 40 seconds, derived
from the native 20-second join and bounded availability/receipt allowances.
An earlier caller deadline still wins. Expiry means the reply is unavailable,
not that the action was unreceived or processes settled: mutating requests are
never replayed, and existing scope cleanup or background lease quarantine applies.

The private control protocol is versioned (`ControlProtocolVersion`, currently 3:
root descriptors on execute/interactive-start and the git runner). Interactive
start requests may add `retention` and session listings report it; this is
additive, and the server refuses project terminals from a runtime whose listing
does not report `window` rather than running them with bounded retention. These private
server/sidecar protocol changes (`/v1/media/compress` now also takes the fence; `/v1/file-executions/query` is gone) require matching new server and
execution images at an authorized cutover. Mixed-version cleanup responses are
rejected, not interpreted as confirmation. Source development does not alter the
currently deployed runtime or recover existing production work.

`file_list` and `file_search` report actual bounded traversal/search progress. Discovery is budgeted before collecting arbitrarily many directory entries; hidden/skipped/failed metadata work does not provide unlimited free scanning. Truncation and permission limitations must not be interpreted as “no file exists.”

Search bounds the read itself by the smaller of the per-file limit and the remaining aggregate allowance; a file growing after its initial length check cannot consume the full per-file budget again. One extra detection byte distinguishes exact-limit EOF from overflow. Invalid UTF-8 and failed/growing reads still consume scan work, and aggregate exhaustion remains an explicit truncated result.

`file_search` skips paths excluded by `.gitignore` files inside the workspace, and `.git` directories, unless `include_ignored: true`; the result reports `ignored_entries`, and a search with no matches says how many entries were left out. The supported subset of gitignore(5): one `.gitignore` per directory, read when that directory is scanned (files in the workspace root and every directory above an explicit search `path` also apply); patterns are relative to their file's directory, a deeper file overrides a shallower one and the last matching line of a file wins; blank lines and `#` comments are skipped, a UTF-8 BOM and CR before LF are ignored, unescaped trailing spaces are trimmed; `!` re-includes, `\` escapes the next character (`\#`, `\!`, `\ `); a trailing `/` matches directories only; a `/` at the start or in the middle anchors the pattern to its directory, otherwise it matches a name at any depth; `*` and `?` match within one path segment, `[...]` classes support ranges, `!`/`^` negation and git's ASCII `[:name:]` classes (`alnum`, `alpha`, `blank`, `cntrl`, `digit`, `graph`, `lower`, `print`, `punct`, `space`, `upper`, `xdigit`; an unknown name makes the pattern never match), a pattern ending in an unescaped `\` never matches, and `**` is special as `**/`, `/**/`, a trailing `/**` (contents only) or the whole pattern; matching is case-sensitive. An excluded directory is never entered, so, as in git, nothing beneath it can be re-included. An explicitly named search `path` is always searched even when ignored. Not applied: `.git/info/exclude`, `core.excludesFile` and other git configuration, `.ignore`/`.rgignore` files, and `.gitignore` files that are symbolic links (git does not follow them either). A `.gitignore` that cannot be read, is not UTF-8, exceeds 256 KiB, exceeds the 4 MiB per-scan total, or would bring the patterns that apply to one path (its directory chain's files) above 4,096 is not applied and the result warns that ignored paths may appear. The search backend stays the descriptor-confined .NET scan: ripgrep opens files by path inside the privileged server process, so a path swapped for a symbolic link between listing and opening could be read outside the workspace, and it cannot enforce the aggregate byte budget or report these counters.

`file_read` supports `utf8`, `hex`, and `base64`. Binary modes use byte offsets and independently decodable chunks, reject line selectors, preserve whole-file hashing, and continue with `next_byte`; encoded data contains no prose truncation marker. Text interpretation must distinguish incomplete UTF-8 boundaries from invalid data.

`line_numbers: true` (utf8 line reads only; rejected with `start_byte` or binary encodings) prefixes every returned line with its 1-based decimal number and one TAB, for example `12\tvalue = 1`; the prefix is not file content and must not be copied into `old_text`. The prefixes count toward the same 131,072-byte returned-content bound, so a numbered page may hold fewer lines, while `returned_*`, `next_line`, `next_byte` and the hash keep describing exact file lines and bytes. A missing path returns `not_found` with up to three `did_you_mean` files: a case-insensitively equal path, then the same file name elsewhere, the same name ignoring case, and names within a small edit distance, nearer the requested directory first. The suggestion scan starts at the nearest existing ancestor directory and uses the file_search traversal and its 100,000-entry bound (no symbolic links, `.gitignore` honoured, hidden entries only when the request names one, never a path a read deny rule hides); a suggestion is advice, never a substituted read.

`file_edit` replaces one unique `old_text`. The exact ordinal match is tried first; only when it finds nothing are looser views tried, each including the previous one's normalization: `line_endings` (CRLF and LF compare equal), `typographic` (also curly quotes, Unicode dashes and minus, NBSP and other Unicode spaces as their ASCII forms, `…` as `...`) and `trailing_whitespace` (also spaces/tabs at line ends are ignored; when `old_text`'s last line ends in whitespace the match must end a line too). Each tier must find exactly one match: an ambiguous tier fails with `duplicate_match`, names the tier and lists the lines, and never falls through to a looser tier. Indentation and other interior whitespace are never normalized. A view match maps back to exact original offsets, so the BOM, line endings elsewhere and the final-newline state are preserved byte for byte; `new_text` is written as given, except that when the matched lines use one line ending (CRLF or LF) and `old_text` used another, `new_text`'s line breaks take the file's ending. The result's `match` names the loosest tier used and `edits` lists `{match, replacements}` per edit.

`edits` (1–50 `{old_text, new_text, replace_all?}` objects) replaces the top-level `old_text`/`new_text`/`replace_all` form; supplying both forms, or neither, is rejected. Edits apply in order to the in-memory result of the previous ones and the call is atomic per file: a failing edit returns its conflict with `edit_index` and `edits[i]` in the error (line numbers then count the earlier edits of the call) and nothing is written; otherwise one revision check and one atomic write cover the call. `replace_all` replaces every non-overlapping exact occurrence from the start of the file, never uses the looser tiers, and fails like a miss when there is none. An edit whose `old_text` equals its `new_text` must still match uniquely but changes nothing; a call that leaves the content unchanged is a `noop` without rewrite. The sum of all `old_text` and `new_text` is capped at 61,440 UTF-8 bytes: the 64 KiB per-call transport limit minus 4 KiB for the path, hash, names and JSON escaping (heavily escaped text can still exceed the transport limit, which reports its own failure). The 50-edit bound keeps a call on a 16 MiB file to a bounded number of full-text scans.

`expected_sha256` is optional and applies to the whole call: without it (`strategy: unique_match`) or with a stale one (`unique_relocation`) the edits apply only to unique matches in the current file; `require_sha256_match: true` (which requires `expected_sha256`) rejects any changed file before matching (`strict_revision`). Do not describe a stale edit as applied. A missing or repeated `old_text` returns a conflict with a bounded read-only `hint`: an apparently already-applied `new_text`, the exact current lines when only interior whitespace or indentation differ, or the point where `old_text` diverges; a looser-tier ambiguity carries the same hint. A malformed `expected_sha256` is rejected rather than ignored.

A successful `file_edit`, and a `file_create` that replaces a file, returns `diff`: `unified` (hunks only, no file header, three context lines, standard `@@ -start,count +start,count @@` line numbers and `\ No newline at end of file` markers), `added`/`removed` line counts and `truncated`. The text is at most 8,192 UTF-8 bytes of whole lines (each line clipped to 400 characters with `…`); when cut it ends with `[diff truncated after N lines; +A -R lines in total]`, and the counts always describe the whole diff. Only the regions around the changed spans are compared (Myers' algorithm on the lines left after trimming common leading/trailing lines, at most 20,000 lines and edit distance 512); a larger region, or a call with more than 10,000 replacements, is reported as one replaced block, which is correct but not necessarily minimal. Creating a new file returns no diff.

`file_create` content is capped at 61,440 UTF-8 bytes (the same per-call bound as `file_edit` text). Without `expected_sha256` it only creates new files. Its `already_exists` conflict reports the current size and sha256 and the exact retry (`expected_sha256` set to that sha256) for a deliberate whole-file replacement; a stale hash or a hash for a missing file writes nothing and says what to do. `file_create` and artifact paths reject escapes/symlinks according to their confined filesystem contracts.

File tools and `attach_file` take root-relative paths. An absolute path that lexically names the conversation's own execution root, as exec shows it (`/workspaces/<agent-id>/…` or `/workspaces/projects/<project-id>/worktrees/<conversation-id>/…`) or as the server stores it, is converted to the equivalent relative path and the result carries a `note`; dot segments are resolved first and the converted path passes the same confinement, so this never reaches another workspace, a symlink target or `/tmp`. Other absolute paths are rejected with the workspace root and the `.tmp/` alternative. Unsupported-property errors list the tool's supported properties, and invalid-JSON errors include the parser's position.

When an installed language pack handles the file, a changing `file_edit` or `file_create` also returns a bounded `diagnostics` delta (new and resolved problems relative to the file before the call) and, when the root enables it in `.harness/format.json`, a reported `format` result with the formatter's sha256 and diff; neither can fail the edit or block it beyond its bound. See [Language packs](language-packs.md#after-file_edit-and-file_create).

A successful `file_read`, `file_edit`, `file_create` or `file_list` below a subdirectory with its own `AGENTS.md` (or `CLAUDE.md`) appends that file once per context as a `project_instructions` object; see [project instructions](context.md#project-instructions).

Exec-family and file-tool results are JSON for the model, not HTML: source text such as `<`, `&`, quotes and non-ASCII characters stays literal (only JSON-required escapes are applied), so `old_text` can be copied exactly from `file_read` or command output.

The 16MiB file-mutation ceiling applies to both the existing file and the edited
UTF-8 result, not its character count. First-party edits of the same path are
serialized and revalidated before atomic replacement. This is optimistic conflict
detection, not a filesystem transaction with arbitrary `exec` processes or external
writers; coordinate concurrent writers instead of relying on a revision hash as a
cross-process lock.

The prepared content is written in a service-only staging directory beside the root
(`Workspaces:RootPath/.harness-staging` for an agent workspace,
`projects/<id>/worktrees/.harness-staging` for a worktree) and published by one atomic
rename. No sandbox policy grants those parents, so no command, language server, check or
browser can see or replace the staged file: a successful result's sha256 is the content
that was published. This also covers attachment and media files Harness writes into a
root. The staging directory is on the root's own mount in the supported layouts (the
whole workspace volume, a project share mounted at `projects/<id>`); a root that is
itself a separate mount point is not supported, and publication into it fails with
`write_failed` naming the layout instead of falling back to a name inside the root.
Files left there by a crash are removed after 24 hours.

## Background jobs and wakes

Background admission returns a durable job UUID, not proof of execution or application readiness. The single installation-wide scheduler reserves separate lanes for finite jobs and indefinite services (`timeout_seconds: -1`): defaults are two slots each, a global waiting queue of 64, and 16 outstanding jobs per owner. Both lanes share the execution container's resource ceiling. Admission and claims use serialized durable accounting; lane-local dispatch favors owners/conversations that have waited longest since their last dispatch, with deterministic creation/UUID ties. Capacity exhaustion returns a structured failure without creating a job. Existing jobs are not cancelled or given a new timeout when limits change.

Logs live under `.harness/exec-jobs/<conversation-id>/<job-id>/`. Queued jobs survive restart; interrupted dispatched commands are never replayed automatically. A slot remains occupied until authenticated execution-runtime recovery confirms owned processes stopped. Output drain, HTTP cancellation, a terminal database status, or a command exit code alone is insufficient. Unconfirmed cleanup is visible as a held/quarantined lease in the Runtime inspector. **Confirm stopped processes** requests scoped cancellation/join again; it does not rerun the command. Unrecoverable native cleanup requires controlled execution-container recovery, not deleting the job. Conversation/agent/provider and binding mutations retain active-work guards while such leases exist.

Use `exec_status` with `wait_until: "started"` to wait for dispatch, or its default `"terminal"` to wait for completion; neither establishes service readiness. Before opening a browser page, separately verify the server's HTTP endpoint. `service_ready` remains explicitly unknown. Successful cleanup acknowledgement remains successful if the subsequent read fails; refresh canonical state without replaying a command or mutation.

`exec_status` can wait 0–30 seconds and return separate bounded stdout/stderr tails up to 32,768 bytes. `exec_history` lists bounded recent records with its explicit filters; `exec_cancel` acts on a particular job. History is evidence, not a trigger to execute it again. A successful terminal status/cancel observation acknowledges its pending completion notice atomically with the tool result; a failed save cannot consume the notice, and merely listing history does not acknowledge it.

Tail availability is separate from an empty readable log. Missing/inaccessible
logs produce explicit per-stream availability/error metadata in `exec_status` and
the Runtime inspector; status reads do not recreate removed workspaces. Historical
responses lacking those fields leave availability unknown. Stored byte counts
and process-settlement status remain independent evidence; unavailable output
never authorizes replaying the command.

Completion wakes contain bounded status metadata rather than entire logs. `steer_on_complete: false` uses a safe provider-call boundary or an eligible later run; true permits the existing compatible native steering path. A provider lacking native steering is not cancelled to force delivery. Wakes retain originating scope, channel and authority so a late result cannot enter another scheduled occurrence.

`yield_until` accepts one supported relative delay or absolute UTC time and a concise reason. An RFC 3339 time with an explicit numeric offset names the same instant and is converted to UTC with a result `note`; a time without `Z` or an offset is rejected as ambiguous. It records a timer and ends the turn without holding a process or provider request open. Due internal work is durably ordered/batched; the nominal scheduler polling interval is not a delivery guarantee. Active work, disabled providers and capacity can delay it. Old-epoch wakes remain evidence after a stop but cannot restart revoked work.

## Interactive terminals

`exec_interactive` starts, interacts with, resizes, or closes a **run-scoped** PTY. Defaults are 40 rows × 120 columns and `xterm-256color`. The per-run session limit defaults to three, configurable 1–8; the process-wide cap is 32. Sessions have a one-hour maximum and are closed when the run or execution sidecar ends.

Text input normally submits a line, adding a newline only when no terminal newline/carriage return was provided. `raw: true` sends the decoded string without that insertion. Mutually exclusive `input_hex` sends exact bytes such as `03` for Ctrl-C or `1b5b41` for Up Arrow; it is not decoded as text escapes a second time.

Input is bounded to 16 KiB per action; result text to 32 KiB; retained output to 1 MiB; dimensions to 500 × 500; waits to 30 seconds. Input-bearing calls coalesce output until a 250 ms quiet period, termination or wait expiry rather than attempting shell-specific prompt detection. An incomplete UTF-8 suffix must not cause a zero-wait busy loop.

The browser’s terminal inspector is read-only. It has an independent output cursor and cannot consume the model’s cursor or submit input. Ambiguous omitted session IDs reject rather than choose a terminal arbitrarily. A new run cannot adopt the preceding run’s PTY.

**Retention.** A start chooses how its PTY retains output (`retention` on the private start request). Agent sessions use `bounded`: the first 1 MiB, then the session ends with `output_limit_exceeded`, so the model's cursor never loses bytes. The user's [project terminals](coding.md#project-terminals) use `window`: the newest 512 KiB–1 MiB stay readable and older output is dropped (down to half the buffer at a time, the cut moved to a UTF-8 lead byte); offsets stay absolute stream positions, a reader behind the window resumes at its oldest byte (the result's start offset then exceeds the requested one), and control replies (input, resize) carry state but no output copy. Session listings report each session's `retention`; a start reply from a runtime that does not report `window` is refused and closed. A project terminal is the one PTY of its own scope (its terminal ID in place of a run ID), so the per-run limit is irrelevant to it and closing it fences, closes and joins exactly that scope; it shares the process-wide cap of 32.

## Deny rules

Deny rules are guardrails the user sets in **Settings → Rules** (and, for a coding project, in the versioned `.harness/rules` file). They refuse matching tool calls **before** anything runs. They are not the security boundary: the sandbox and credential separation remain that boundary. On a [device](#nodes), only `tool` rules apply.

**Where they are checked.** Every accepted call passes the dispatch policy chain (`ToolCallPolicyChain`, seam `IToolCallPolicy`) at the top of `RunWorker.ExecuteAcceptedToolAsync`, for HTTP providers and native Codex/Claude Code callbacks alike, before background jobs are queued. A refused call keeps its call identity and gets a failed receipt (`status: "execution_failed"`, error bounded to 1,000 characters) whose model-facing content is `{"status":"refused","policy":"deny_rules","error":…,"denials":[{subject, construct, reason, suggestion, uncertain?, rule:{scope, kind, pattern, access, note, source}}]}`. Siblings in the same group still run. If rules cannot be loaded, the call is refused (fail closed) and a warning is logged. The chain runs `project_storage` first (an offline [project share](remote-storage.md) refuses every call but `ask_user`), then `plan_mode` ([plan mode](coding.md#plan-mode); it also refuses [MCP tools](mcp.md#policies) not marked read-only), then deny rules; the subject carries the run's coding mode and an MCP call's operation carries its server, tool and read-only flag.

| Kind | Pattern | Checked on |
|---|---|---|
| `tool` | One exact Harness tool name, or MCP tools as `<server>__<tool>` where `*` matches any characters (`github__*`, `*__delete_*`). MCP names are dynamic, so these patterns are validated by form; they can never match a built-in. | Every call of that tool; a `playwright_page` rule also covers `playwright_act` and `playwright_inspect`, which share its browser session. The tool stays in the advertised catalogue (changing the request would drop prompt caches and native threads); its calls are refused. |
| `shell` | Command words (below). | `exec` commands (foreground and background) and `exec_interactive` **start** commands. Input sent to a running PTY is keystrokes, not analysable shell text, and is not checked. The user's [project terminals](coding.md#project-terminals) are not agent tool calls and are not checked either; their sandbox applies. |
| `path` (`read`, `write`, `read_write`) | Gitignore-style glob, root-relative. | `file_read`, `attach_file`, `media_view` (read); `file_create` (write; a replacement with `expected_sha256` also reads, since its diff shows the old content); `file_edit` (both); `file_list`/`file_search` (the path read; entries/matches under read-denied paths are removed from results with a note); `playwright_page` files (`upload`/`drop` paths and `state_load` read; `screenshot`, `pdf`, `snapshot`, `state_save`, `request`, `evaluate` and `video_start` paths write); the file tools never reveal read-denied paths as `did_you_mean` suggestions or nested `project_instructions`; shell redirect targets and the file operands of well-known commands. |

`network` kind and the `ask` effect exist in the schema for later and are refused at creation.

**Evaluation.** Rules apply in three scopes: global (all agents), project (coding conversations of one project) and agent. Within a scope, rules are ordered by `position` and the **last matching rule** decides, so `allow git status *` after `deny git *` carves an exception. Across scopes a **deny always wins**: a more specific scope cannot lift a broader deny (move the deny to narrower scopes instead). Scope precedence global < project < agent decides only which denial is reported first (one per subject, most specific scope). Within the project scope the `.harness/rules` entries come first and Settings project rules after them, so the user's Settings rules win ties.

**Shell command patterns** are matched against each analysed command's words with quoting removed; globs, brace lists and variables are not expanded. Tokens are separated by whitespace. A token that is a lone `*` matches any number of words, including none (`git push *` matches `git push` and `git push origin main`; `git push` alone matches only those two words). Inside a token, `*` matches any characters, `?` one character, `[...]` a class (`!`/`^` negates, ranges allowed) and `{a,b}` one of its alternatives; `\` makes the next character literal (`\*` is a literal star, `\ ` a space). The first token also matches the basename of a command run by path (`/usr/bin/git`). A word containing a run-time value (`$x`, `$(…)`) matches only wildcards, except in the pattern's leading literal words, where a value that *could* match (`git $op …` against `git push *`) counts as a possible match: it denies with an "uncertain" reason, and never lets an allow rule apply.

**Path patterns** follow gitignore: without a slash (other than a trailing one) they match at any depth (`.env*`, `.git`); a leading or inner slash anchors to the root (`/build`, `secrets/**`); `*`, `?`, `[...]` stay within a component; a leading `**/`, inner `/**/` and trailing `/**` span directories. A path matches when it or any parent directory matches, so `.git` covers everything inside `.git/`. A trailing `/` is accepted but does not distinguish files from directories; `!` negation is rejected (use an allow rule). File tool paths are normalized like the tools do (exec-absolute paths inside the root become relative). Shell paths are resolved lexically from the root: `cd` is not followed, `~/` is the workspace `.home`, absolute paths inside the root are converted, other absolute paths are outside every path rule. An unquoted glob in a shell operand (`cat .e*`) is a possible match; `*` cannot produce a leading dot.

**Shell analysis.** Commands are parsed with tree-sitter-bash (below). Every simple command that would execute is checked: through `&&`, `||`, `;`, `&`, pipelines, subshells, `{ }`, `$(…)`, backticks, process substitution, arithmetic, `if`/`while`/`until`/`for`/`case` bodies, function bodies (whether or not called), unquoted here-documents, assignment prefixes (`FOO=1 cmd`), declaration builtins, `coproc` commands and `mapfile`/`readarray -C` callbacks. Wrappers are unwrapped and both the wrapper and the real command are checked: `env`, `command` (not `-v`/`-V`), `builtin`, `exec`, `nohup`, `time`, `nice`, `ionice`, `timeout`, `stdbuf`, `setsid`, `sudo`, `doas`, `flock`, `watch`, `unbuffer`, `chronic`, `taskset`, `chrt`, `prlimit`, `strace`, `ltrace`, `unshare`, `nsenter`, `chroot`, `busybox`, and `runuser`/`su -u`; `xargs`, `parallel` and `find -exec/-execdir/-ok/-okdir` run their command operand with run-time arguments appended. Each wrapper's value-taking options are known in both their short (`-s`) and long (`--signal`) forms, including a value in the next word or attached in the same word or short cluster, so an option value is never mistaken for the command. Literal shell code is parsed recursively up to 4 levels: `bash`/`sh`/`dash`/`zsh`/`ksh -c '…'`, `eval '…'`, `trap '…'`, `env -S` (including the attached `-S…` and clustered `-vS` forms; env's options are read as GNU getopt does, so `-uS`/`-CS` are `-u S`/`-C S` and unambiguous long-option prefixes such as `--un`, `--ch` and `--sp` are recognized), `sudo -s/-i`, `flock -c`, `su`/`runuser`/`sg`/`script -c`, `watch` without `-x`, and quoted here-documents or here-strings fed to a shell. `$'…'` ANSI-C escapes, including `\uXXXX`, `\UXXXXXXXX` and `\cX`, are decoded so a command name spelled with them still matches its rule. Scripts are inspected with the same rules: `bash x.sh`, `sh x.sh`, `source`/`.`, and programs run by path (`./x.sh`, `scripts/x`) whose content is shell (a shell shebang, `env bash`, or text without a shebang). An interactive bash (`-i` without `--norc`) first runs `~/.bashrc` or its `--rcfile`, and a login shell (`-l`/`--login` without `--noprofile`) `~/.bash_profile`, `~/.bash_login` and `~/.profile`; `~` is the root's writable `.home`, so these startup files are inspected like sourced scripts. After a literal `cd`/`pushd` in the same text, a relative script path is resolved from the root and from every directory the text may have changed to, and each existing file is inspected; after a `cd` to a directory only known at run time (`cd "$d"`, `cd -`, `popd`), a relative script or program path cannot be resolved and is opaque. They are read from the workspace with the file tools' openat2 confinement (final-component symlinks followed within the root, at most 8), at most 256 KiB each, 16 scripts and 1 MiB of text per command. Programs with other interpreters (Python, Node) and binaries are not analysed, whatever their size (only shell text is subject to the 256 KiB bound).

**Computed command names.** Before a computed name counts as unknown, the analysis resolves what the text itself fixes:

- *Constant propagation* (`ShellBindings`): straight-line program-level assignments (`name=value`, or `export`, `readonly`, `declare`/`typeset`/`local` with at most `-r`/`-x`/`-g`) give `$name`/`${name}` their value where the name is used as a command (including wrapped names such as `sudo "$TOOL"`, and `bash -c "$script"`); the last such assignment before the use applies, and inside a function all of them must agree and precede its definition. Values may be partially known (`dir="$(pwd)"; tool="$dir/bin/x"`). Any other write of the name anywhere in the same text makes it unknown everywhere: assignments inside lists, conditionals, loops, subshells or functions, `+=`, arrays and other attributes, `read`, `mapfile`/`readarray`, `getopts`, `printf -v`, `let`, arithmetic, `${name:=…}`, `unset`, `export -n`, and `for` variables; `eval`, `source`/`.` or a nameref anywhere disables propagation for that text. An unquoted value is substituted only if it is plain literal text (split on whitespace when the whole word is the expansion and IFS is never assigned); values with glob characters stay unknown. Environment variables are never assumed.
- *Partially known names* are checked as possible matches: a literal basename decides (`"$dir/git"` is `git`; `"$dir/proof-lifecycle"` cannot match `git push *`), otherwise each rule's first word is compared with the known parts. If the literal basename is a shell or wrapper (`"$dir/bash" -c …`, `"$bin/sudo" …`) it is analysed as that command. The name stays opaque when it could name a shell, wrapper, `eval` or `source` (`"${x}sh"`, `git-"$sub"`, because a value may contain `/`), when it ends in a shell-script extension (`"$d/deploy.sh"`), or when a computed basename is run by path (`./"$x"`), since such scripts cannot be inspected. A command name with an unquoted glob or brace that bash would expand before running (`git*`, `{git,hg}`) is opaque for the same reason; a quoted name (`'git*'`) is literal and does not expand.
- *Run-time path operands* of a file command (`cat "$f"`, `rm "$dir/$name"`) are possible matches of a path deny rule: an operand whose value is only known at run time could name a denied path, so it is treated like a partly known command name rather than passed through.
- *Positional parameters*: a script run with known words (`./wrap.sh git status`, `bash x.sh a b`, `source x.sh a` or a `source` that inherits bound parameters) binds `$@`, `$*`, `$#` and `$1`… at its program level; a function defined in the same text is analysed at each direct call with that call's words bound inside its body (at most 4 nested calls; recursion beyond that is opaque). `"$@"` splices the words. Parameters stay unknown when the invocation contains an unbound `"$@"`, has more than 64 words, or the script or function uses `shift` or `set` with operands; functions that are never called directly (for example only from a `trap`) are analysed with unknown parameters.

**Opaque commands.** Only genuinely dynamic execution is opaque: `eval`, `bash -c`, `trap`, `env -S` or here-documents of text computed at run time; any assignment of `BASH_ENV` or `ENV` (a later shell would first run that startup file); a word with an unquoted `$IFS`, which splits into words only at run time; command names that remain unknown after the resolution below (`$EDITOR …`, `"$(which git)" …`, `"${CC:-cc}"`, `"$@"` of an unknown invocation), or that contain an unquoted glob or brace (`git*`); turning on alias expansion while defining an alias (`shopt -s expand_aliases` with `alias …`, or any alias defined under an interactive `bash -i`), whose rewrite of a later command's name cannot be read; a git alias defined in the command itself (`git -c alias.x=…`, `--config-env=alias.…`, or an `alias.*` key in `GIT_CONFIG_KEY_<n>`/`GIT_CONFIG_PARAMETERS`); aliases already saved in git configuration files are not read, so rules on git subcommands should not rely on aliases being unavailable; `source`/`bash` of a computed path; text piped into a shell (`curl … | sh`); a shell reading commands from a file redirect; scripts that cannot be inspected (missing for `bash`/`source`, written by the same command and then run, in `/tmp`, `/dev/shm`, `/var/tmp` or `/run`, named through `/dev` or `/proc` (`/dev/stdin`, `/dev/fd/0`, `/proc/self/cwd/…`, which alias runtime input or another location), too large, unreadable); syntax errors (including tree-sitter-bash gaps: the `<>` redirect and POSIX `for name do` without `in`); and analysis limits. A program run by path that does not exist yet and is not written by the command itself (`gcc -o app main.c && ./app`, `npm ci && ./node_modules/.bin/tsc`) is treated as a program the command builds or installs. An opaque command is refused, naming the construct and a rewrite (for example writing a workspace script and running it), **only while an enabled shell or path deny rule applies** to the conversation (any scope, or an invalid `.harness/rules`). With no such rule nothing is parsed, so the parser library is not needed. Every `exec` is refused with a diagnostic while such a rule applies and the parser library is missing or incompatible.

**Defaults.** Harness seeds editable rows once per owner (global) and once per coding project; each seed is recorded in `deny_rule_seeds`, so a deleted default stays deleted and defaults added later are seeded once. Global: `git * push * {--force*,-f*,-[!-]*f*,+*} *` (force push, including `-C dir`, `--force-with-lease` and `+refspec`), path write `.git` (repository internals change only through git), and `rm * -*[rR]* * {.,./,\*,./\*}` (recursive removal of the root or all its entries). Project (seeded by the projects module through `DenyRuleStore.SeedProjectDefaultsAsync` when it creates a project): deny `git checkout *`, allow `git checkout * -- *` (restoring files), deny `git switch *`.

**`.harness/rules`** (project root, versioned) is strict JSON, at most 64 KiB and 256 rules, without comments, trailing commas, duplicate or unknown properties: `{"version":1,"rules":[{"effect":"deny","kind":"shell","pattern":"make deploy *","note":"CI deploys."},{"effect":"deny","kind":"path","access":"read","pattern":"secrets/**"}]}`. Each rule is validated like the API. A file that exists but is invalid, too large or not a regular file (a symbolic link included, wherever it points) fails closed for the project scope: every call is refused with its diagnostic except file tool calls on `.harness/rules` itself, so it can be fixed. The file is agent-editable like any code; its changes are visible in the project history, and Settings project rules still decide after it.

**Native parser.** `scripts/build-bash-parser OUTPUT_DIR CACHE_DIR` downloads tree-sitter v0.27.1 (tag archive, SHA256 `982cd3d4…f0f333`, 1,026,138 bytes) and tree-sitter-bash v0.25.1 (release asset, SHA256 `bd0d7281…df36`, 542,490 bytes) through `fetch-pinned-archive`, and compiles them with the shim `src/Harness.BashParser/harness_bash.c` into `libharness_bash.so`, exporting only `harness_bash_*`. The shim copies each tree into a flat preorder node array (parent, byte range, symbol, field, flags), frees the tree-sitter parser and tree before returning, and bounds input (4 MiB in the shim, 1 MiB in the server), nodes (262,144) and time (500 ms, through tree-sitter's progress callback); it keeps no mutable global state. The server loads it from its application directory with `NativeLibrary`, checks its ABI, and releases it with the owner. The server build runs the script automatically into `artifacts/native/` on Linux (`-p:HarnessBuildBashParser=false` disables it); the image builds it in a stage on the final image's base and copies it to `/app`.

## Deletion and browser retirement

Agent, conversation and scheduled-job deletion retain ownership and active-work
guards, including delegated children and unsettled background processes. They
also require confirmed retirement of their protected managed browsers. An agent
targets its own browser scopes; a conversation targets its actual delegated tree,
preserving unrelated conversations on the same agent. Database locks are released
during native cleanup, then ownership and eligibility are checked again before
the delete commits.

Deletion admission is bounded to eight active or unresolved scopes, including
waiting acquisitions. Ambiguous cleanup retains an exact-scope quarantine and
holds overlapping run claims; unrelated scopes remain eligible. `409` can report
active/new work or changed state. `503` means cleanup or its acknowledgement is
unavailable/unconfirmed; durable rows remain, although some targeted browsers may
already have closed. Retry the same exact deletion after restoring availability:
reconciliation settles only the saved old control before rechecking current
eligibility, so it may still return `409` or `404`. It never reruns original tools.
Persistent unproved ownership requires controlled server/execution-runtime startup
recovery, not manually clearing guards.

These confirmations cover only the selected owned managed resources. They do not
certify model output, agent task success, application readiness, or cleanup of
unrelated manually launched browser targets.

## Cron and isolated occurrences

Cron jobs retain provider/model/thinking, cadence, maximum duration, isolation and one-shot policy. Their private conversations stay out of normal Chat lists. A continuous job reuses its ordinary scope; each isolated occurrence gets a new scope, including its authorized question answers and internal follow-ups. The audit transcript can remain conversation-wide while provider context is scope-specific.

A new job first runs after its configured interval. Changing cadence schedules from that change; unrelated jobs do not shift its schedule. Recurrence advances persisted due times, never overlaps the same job, and collapses missed ticks into bounded pending work. Maximum duration starts at actual execution start. Active jobs cannot be edited/deleted in violation of their current-work guards.

For `cron_edit`, copy `job_id` and the listed `revision` (as `expected_revision`) from `cron_list`. Rejections name the missing or extra fields. `remove` stays strict: extra definition fields are rejected rather than dropped, because they may mean an edit was intended.

The Cron editor retains an acknowledged saved identity/revision or confirmed removal before refreshing the list. A failed follow-up read is reported separately from the successful change; it is not a reason to create the schedule again. Stale refresh failures cannot overwrite a newer list, and cancelling a one-shot does not create a recurring cadence.

A one-shot admits once and automatically removes its schedule/private conversation
only after its run, supported continuations and required cleanup settle. An
unanswered pending user question holds automatic retirement until answered or
explicitly dismissed; completion alone does not expire it. A separate cleanup
worker handles browser retirement and retained-control reconciliation, so the
scheduler does not await native cleanup while admitting runs or checking maximum
durations. Deferred jobs remain stored; a failed cleanup pass waits 30 seconds
before another pass, without a per-job retry deadline. Fresh eligibility is checked
again after reconciliation. Manual explicit removal follows the deletion guards
above. No final mining/goal pass runs synchronously just to save possible knowledge.
Previously published generalized skills keep their own retention clock; unpublished
work can lose unavailable evidence.

When responding to isolated work, the composer uses the originating question or an explicit `resumeRunId`. A `scope_selection_required` or `stale_question` conflict is not an ordinary busy-run condition to retry blindly. Duplicate request handling resolves existing receipts before attempting new work.

## Subagents

Delegate only self-contained bounded work that can proceed independently. The parent retains orchestration, integration and final verification. A child receives the delegated task plus applicable agent instructions and the workspace's [project instructions](context.md#project-instructions), shares the agent workspace and available work permissions, but does not inherit the parent transcript.

The current limits are **four active children per parent execution scope**, **32 creations per parent run**, and **one hour per child**. Child roles cannot recursively delegate or schedule their own continuations; their advertised catalog excludes `subagent_*` and `yield_until`. `ask_user` is still available with child-specific wording: it ends the child and returns the structured blocker to the parent, rather than promising direct user interaction. Avoid overlapping file edits because sharing a workspace is not conflict-free isolation.

`subagent_status` lists up to eight children, active/pending first, and can retrieve a specific retained report. `subagent_wait` is terminal when no independent work is useful; it releases the parent turn for automatic report resumption rather than busy-polling. Cancellation requests do not prove cleanup. Reports are bounded to 8,000 characters, preserve actual evidence and do not certify their own claims.

The parent conversation's live snapshot lists its children for the Chat page ([API](api.md#subagent-list)). Listed are every queued or running child and, until the parent's next turn starts, the finished children delegated during its current turn. A turn starts with a parent run that is not a wake delivery (a user message, an answer, steering, a channel message or a scheduled job); the runs that subagent reports, job completions and timers resume are continuations of the same turn, so a finished child stays visible while the parent processes its report. "Starts" means the next such run has started, not merely been queued. Children whose `subagent_create` receipt a rewind hid are never listed, even while their cancellation settles. The list is newest first and bounded to 32 entries (active children are kept when more exist, and the snapshot says it is truncated). The page lists **Main** (the parent's own latest run) first, then the children, each with status and the derived output rate of its latest provider call (`—` while unknown); Main is *Waiting* while no parent run is active and a child still works. Choosing a child shows its transcript and live tail read-only from the child conversation's own stream, with a banner and **Back to Main**; the composer is replaced by a note because a child takes no user input. In a coding conversation the child shares the worktree, so the coding bar and inspector stay the parent's. A shown child stays shown after the list drops it, until the user returns to Main or opens another conversation. In the parent's transcript, the succeeded `subagent_create`, `subagent_status`, `subagent_cancel` and `subagent_wait` rows and each subagent report (`[Harness subagent result]`) offer **Open subagent**, which looks up the children the row refers to (also finished ones no longer listed) and shows the one, or lets the user choose. Child conversations are not rows of the Chat or Coding rail (`parentConversationId` in the conversation list); a link, notification or restored selection naming a child opens its parent, in the parent's mode, with the child shown, so rename, delete and the other conversation controls never act on a child.

Child startup, new provider/tool admissions, lifetime and parent-epoch checks constrain new work after revocation. They cannot undo effects already accepted externally. Failed cleanup retains quarantine/capacity ownership; an unavailable diagnostic write does not make cleanup successful. Original child execution is learning evidence; delegated prompts and control receipts are not independent human requests or successful experiments.

## Restarts and settlement

A durable terminal row and physical process/callback settlement are different. Per-conversation execution ownership persists until foreground cleanup completes. A later queued run cannot overlap an unsettled predecessor merely because its database status changed. Other conversations should remain serviceable.

Startup recovery records interrupted work and verifies required runtime cleanup before claims proceed. If it cannot prove settlement, the conversation/runtime remains blocked. Restore connectivity or restart the relevant runtime, then follow normal recovery; do not release guards manually without understanding remaining processes.

Eligible conversational recovery notices instruct the model to inspect outputs before continuing. Completed/cancelled work is not revived, and Cron retains its separate scheduler-owned policy. Browser closures/restarts use bounded runtime-journal/wake paths; lost or overflowed notices are reported, not imagined into exact closure timestamps. Graceful and hard process exits have different evidence.

The durable wake queue does not silently discard its oldest events. Its receipts distinguish pending, observed, native steer, safe boundary and admitted follow-up. Delivery can be delayed by actual work and provider readiness; no fixed latency or global exactly-once guarantee is claimed.

## Implementation reference

[`ExecTool.cs`](../src/Harness.Server/ExecTool.cs); [`ExecutionRoots.cs`](../src/Harness.Server/ExecutionRoots.cs); [`ExecSandboxPolicy.cs`](../src/Harness.Server/ExecSandboxPolicy.cs); [`GitRunner.cs`](../src/Harness.Server/GitRunner.cs); [`launcher.c`](../src/Harness.ExecLauncher/launcher.c); [`ExecInteractiveTool.cs`](../src/Harness.Server/ExecInteractiveTool.cs); [`FileTools.cs`](../src/Harness.Server/FileTools.cs); [`ExecJobStore.cs`](../src/Harness.Server/ExecJobStore.cs); [`ConversationWakes.cs`](../src/Harness.Server/ConversationWakes.cs); [`CronJobStore.cs`](../src/Harness.Server/CronJobStore.cs); [`CronJobRetirementWorker.cs`](../src/Harness.Server/CronJobRetirementWorker.cs); [`SubagentStore.cs`](../src/Harness.Server/SubagentStore.cs); [`SubagentViews.tsx`](../web/src/SubagentViews.tsx); [`SubagentLink.tsx`](../web/src/SubagentLink.tsx); [`RunExecutionSettlement.cs`](../src/Harness.Server/RunExecutionSettlement.cs); [`ConversationDeletionSettlement.cs`](../src/Harness.Server/ConversationDeletionSettlement.cs); [`ToolCallPolicy.cs`](../src/Harness.Server/ToolCallPolicy.cs); [`DenyRules.cs`](../src/Harness.Server/DenyRules.cs); [`DenyRulePatterns.cs`](../src/Harness.Server/DenyRulePatterns.cs); [`BashCommandAnalysis.cs`](../src/Harness.Server/BashCommandAnalysis.cs); [`ShellBindings.cs`](../src/Harness.Server/ShellBindings.cs); [`BashParser.cs`](../src/Harness.Server/BashParser.cs); [`harness_bash.c`](../src/Harness.BashParser/harness_bash.c).

[Documentation index](README.md) · [Project README](../README.md)
