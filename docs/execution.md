# Tools and execution lifecycle

## Choose the correct lifetime

| Work | Tool / lifetime |
|---|---|
| One bounded command | `exec`; wait for completion. |
| Independent long-running command | `exec` with `background: true`; a durable job and later result, not a detached foreground descendant. |
| Program requiring stdin/terminal state | `exec_interactive`; a PTY owned by the current run. |
| Browser work across turns | `playwright_page`; conversation-scoped managed browser, subject to idle expiry. |
| Files | `file_list`, `file_search`, `file_read`, `file_create`, `file_edit`; confined to the agent workspace. |
| Scheduled independent work | `cron_list` / `cron_edit` or the Cron UI. |
| Resume this work after a delay | `yield_until`; persist a wake and end the current turn. |
| Parallel bounded analysis/work | `subagent_create`, `subagent_status`, `subagent_cancel`, `subagent_wait`. |
| User decision required | `ask_user`; persist the question and end the turn. |

The fixed catalogue and each tool’s parser are authoritative for exact fields. Unknown/duplicate fields and invalid combinations are rejected before execution; tools do not gain an arbitrary JSON escape hatch because another tool accepts code.

## Commands and persistent workspaces

`exec` invokes `/bin/bash --noprofile --norc -c` in the selected agent’s persistent workspace. `command` is a nonblank bounded string. Optional `background`, `parallel`, and `steer_on_complete` default to false. `parallel` applies only to compatible foreground siblings in one batch; steering on completion applies only to a background job. `timeout_seconds` is a JSON integer, not a quoted string (`60`, not `"60"`): a positive override or `-1` for explicitly unlimited background work only. A rejected argument has not dispatched a command; correct the matching tool submission rather than coercing the value or treating the field as unavailable.

Foreground/background default timeouts are 900/3,600 seconds and are adjustable in Runtime Settings. A foreground shell that leaves owned descendants behind fails and those descendants are terminated. Cancellation/timeouts target the complete owned process group; a successful shell exit alone is not permission to retain untracked daemon work.

The command environment is deliberately bounded: Bash and trusted tool PATH, the workspace’s `.tools/bin`, `.home`, `.tmp`, locale/time zone, and the documented noninteractive/Playwright settings. No server/database/identity/Codex/channel secrets, `BASH_ENV`, profile or arbitrary workspace environment file is inherited. `TMPDIR` is persistent per-agent scratch; global `/tmp` and `/dev/shm` remain bounded shared volatile mounts.

System packages cannot be installed at runtime. The reviewed exec image provides `esbuild` 0.28.2 on `PATH`. Bake other common dependencies into the reviewed exec image; put occasional user-owned tools in the workspace. New workspace ignores cover `.harness`, `.tools`, `.home`, `.tmp` and Playwright state without replacing an existing user-maintained ignore file. No automatic `STATE.md` is created to compete with the goal ledger.

## Verification evidence and browser readiness

An `exec` success means the process exited successfully, not that every printed check was true. Test assertions must cause a nonzero exit on failure. Check the final edited artifacts after the last relevant mutation; an earlier test or syntax-only rebuild does not certify later behavior. Report the actual checks and gaps. DOM stubs are useful unit fixtures, but they do not measure real browser layout, overflow, interactions, screenshots or visual fidelity.

`playwright_page` permits absolute HTTP(S) URLs without embedded credentials and `about:blank`, not `file://`. Serve workspace artifacts over HTTP, establish that the tracked server job has started, and independently verify its endpoint is ready. A queued receipt is not a running service, and a running process is not proof that its HTTP endpoint is listening. Use `open` to establish a browser session before `goto`, then inspect the page and relevant console/request failures. Keep any server foreground inside its tracked background command; shell-detached descendants are terminated after their owning command exits.

Landlock confines persistent access to that workspace plus permitted immutable tools/configuration and standard devices. Other agents’ workspaces and server-control files remain denied. The sidecar still shares its network, PID/user environment and volatile filesystems among commands; this is not a hostile-tenant VM boundary.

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

Foreground stdout/stderr have separate 65,536-byte inline previews. Exact captured bytes that exceed the inline representation are spilled to `.harness/exec-output/<execution-id>/`; the result provides a deterministic marker/path and counts. UTF-8 replacement in a readable preview is not proof of original binary identity. Read the spill or use binary file modes when exact bytes matter. A spill failure is explicit rather than a successful truncated result.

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
wait plus 20 seconds, browser actions 75+20 seconds, PTY reads their requested wait
plus 5 seconds, and PTY lists 5 seconds. Scoped/startup closure allows 35 seconds,
file cancellation 25 seconds, and fenced startup recovery 40 seconds, derived
from the native 20-second join and bounded availability/receipt allowances.
An earlier caller deadline still wins. Expiry means the reply is unavailable,
not that the action was unreceived or processes settled: mutating requests are
never replayed, and existing scope cleanup or background lease quarantine applies.

These private server/sidecar protocol changes require matching new server and
execution images at an authorized cutover. Mixed-version cleanup responses are
rejected, not interpreted as confirmation. Source development does not alter the
currently deployed runtime or recover existing production work.

`file_list` and `file_search` report actual bounded traversal/search progress. Discovery is budgeted before collecting arbitrarily many directory entries; hidden/skipped/failed metadata work does not provide unlimited free scanning. Truncation and permission limitations must not be interpreted as “no file exists.”

Search bounds the read itself by the smaller of the per-file limit and the remaining aggregate allowance; a file growing after its initial length check cannot consume the full per-file budget again. One extra detection byte distinguishes exact-limit EOF from overflow. Invalid UTF-8 and failed/growing reads still consume scan work, and aggregate exhaustion remains an explicit truncated result.

`file_read` supports `utf8`, `hex`, and `base64`. Binary modes use byte offsets and independently decodable chunks, reject line selectors, preserve whole-file hashing, and continue with `next_byte`; encoded data contains no prose truncation marker. Text interpretation must distinguish incomplete UTF-8 boundaries from invalid data.

`file_edit` replaces exactly one exact, unique `old_text`. `expected_sha256` is optional: without it (`strategy: unique_match`) or with a stale one (`unique_relocation`) the edit applies only to a single exact match in the current file; `require_sha256_match: true` (which requires `expected_sha256`) rejects any changed file (`strict_revision`). Do not describe a stale edit as applied. A missing or repeated `old_text` returns a conflict with a bounded read-only `hint`: an apparently already-applied `new_text`, the exact current lines when only whitespace/line endings differ, or the point where `old_text` diverges; duplicate conflicts list the matching lines. Whitespace-insensitive matches are never applied, because indentation, tabs and CRLF can be semantic. A malformed `expected_sha256` is rejected rather than ignored.

`file_create` without `expected_sha256` only creates new files. Its `already_exists` conflict reports the current size and sha256 and the exact retry (`expected_sha256` set to that sha256) for a deliberate whole-file replacement; a stale hash or a hash for a missing file writes nothing and says what to do. `file_create` and artifact paths reject escapes/symlinks according to their confined filesystem contracts.

File tools and `attach_file` take workspace-relative paths. An absolute path that lexically names the agent's own workspace, as exec shows it (`/workspaces/<agent-id>/…`) or as the server stores it, is converted to the equivalent relative path and the result carries a `note`; dot segments are resolved first and the converted path passes the same confinement, so this never reaches another workspace, a symlink target or `/tmp`. Other absolute paths are rejected with the workspace root and the `.tmp/` alternative. Unsupported-property errors list the tool's supported properties, and invalid-JSON errors include the parser's position.

Exec-family and file-tool results are JSON for the model, not HTML: source text such as `<`, `&`, quotes and non-ASCII characters stays literal (only JSON-required escapes are applied), so `old_text` can be copied exactly from `file_read` or command output.

The 16MiB file-mutation ceiling applies to both the existing file and the edited
UTF-8 result, not its character count. First-party edits of the same path are
serialized and revalidated before atomic replacement. This is optimistic conflict
detection, not a filesystem transaction with arbitrary `exec` processes or external
writers; coordinate concurrent writers instead of relying on a revision hash as a
cross-process lock.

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

## Deny rules

Deny rules are guardrails the user sets in **Settings → Rules** (and, for a coding project, in the versioned `.harness/rules` file). They refuse matching tool calls **before** anything runs. They are not the security boundary: the sandbox and credential separation remain that boundary.

**Where they are checked.** Every accepted call passes the dispatch policy chain (`ToolCallPolicyChain`, seam `IToolCallPolicy`) at the top of `RunWorker.ExecuteAcceptedToolAsync`, for HTTP providers and native Codex/Claude Code callbacks alike, before background jobs are queued. A refused call keeps its call identity and gets a failed receipt (`status: "execution_failed"`, error bounded to 1,000 characters) whose model-facing content is `{"status":"refused","policy":"deny_rules","error":…,"denials":[{subject, construct, reason, suggestion, uncertain?, rule:{scope, kind, pattern, access, note, source}}]}`. Siblings in the same group still run. If rules cannot be loaded, the call is refused (fail closed) and a warning is logged.

| Kind | Pattern | Checked on |
|---|---|---|
| `tool` | One exact Harness tool name. | Every call of that tool. The tool stays in the advertised catalogue (changing the request would drop prompt caches and native threads); its calls are refused. |
| `shell` | Command words (below). | `exec` commands (foreground and background) and `exec_interactive` **start** commands. Input sent to a running PTY is keystrokes, not analysable shell text, and is not checked. |
| `path` (`read`, `write`, `read_write`) | Gitignore-style glob, root-relative. | `file_read`, `attach_file`, `media_view` (read); `file_create` (write); `file_edit` (both); `file_list`/`file_search` (the path read; entries/matches under read-denied paths are removed from results with a note); shell redirect targets and the file operands of well-known commands. |

`network` kind and the `ask` effect exist in the schema for later and are refused at creation.

**Evaluation.** Rules apply in three scopes: global (all agents), project (coding conversations of one project) and agent. Within a scope, rules are ordered by `position` and the **last matching rule** decides, so `allow git status *` after `deny git *` carves an exception. Across scopes a **deny always wins**: a more specific scope cannot lift a broader deny (move the deny to narrower scopes instead). Scope precedence global < project < agent decides only which denial is reported first (one per subject, most specific scope). Within the project scope the `.harness/rules` entries come first and Settings project rules after them, so the user's Settings rules win ties.

**Shell command patterns** are matched against each analysed command's words with quoting removed; globs, brace lists and variables are not expanded. Tokens are separated by whitespace. A token that is a lone `*` matches any number of words, including none (`git push *` matches `git push` and `git push origin main`; `git push` alone matches only those two words). Inside a token, `*` matches any characters, `?` one character, `[...]` a class (`!`/`^` negates, ranges allowed) and `{a,b}` one of its alternatives; `\` makes the next character literal (`\*` is a literal star, `\ ` a space). The first token also matches the basename of a command run by path (`/usr/bin/git`). A word containing a run-time value (`$x`, `$(…)`) matches only wildcards, except in the pattern's leading literal words, where a value that *could* match (`git $op …` against `git push *`) counts as a possible match: it denies with an "uncertain" reason, and never lets an allow rule apply.

**Path patterns** follow gitignore: without a slash (other than a trailing one) they match at any depth (`.env*`, `.git`); a leading or inner slash anchors to the root (`/build`, `secrets/**`); `*`, `?`, `[...]` stay within a component; a leading `**/`, inner `/**/` and trailing `/**` span directories. A path matches when it or any parent directory matches, so `.git` covers everything inside `.git/`. A trailing `/` is accepted but does not distinguish files from directories; `!` negation is rejected (use an allow rule). File tool paths are normalized like the tools do (exec-absolute paths inside the root become relative). Shell paths are resolved lexically from the root: `cd` is not followed, `~/` is the workspace `.home`, absolute paths inside the root are converted, other absolute paths are outside every path rule. An unquoted glob in a shell operand (`cat .e*`) is a possible match; `*` cannot produce a leading dot.

**Shell analysis.** Commands are parsed with tree-sitter-bash (below). Every simple command that would execute is checked: through `&&`, `||`, `;`, `&`, pipelines, subshells, `{ }`, `$(…)`, backticks, process substitution, arithmetic, `if`/`while`/`until`/`for`/`case` bodies, function bodies (whether or not called), unquoted here-documents, assignment prefixes (`FOO=1 cmd`), and declaration builtins. Wrappers are unwrapped and both the wrapper and the real command are checked: `env`, `command` (not `-v`/`-V`), `builtin`, `exec`, `nohup`, `time`, `nice`, `ionice`, `timeout`, `stdbuf`, `setsid`, `sudo`, `doas`, `flock`, `watch`, `unbuffer`, `chronic`; `xargs` and `find -exec/-execdir/-ok/-okdir` run their command operand with run-time arguments appended. Literal shell code is parsed recursively up to 4 levels: `bash`/`sh`/`dash`/`zsh`/`ksh -c '…'`, `eval '…'`, `trap '…'`, `env -S`, `sudo -s/-i`, `flock -c`, `watch` without `-x`, and quoted here-documents or here-strings fed to a shell. Scripts are inspected with the same rules: `bash x.sh`, `sh x.sh`, `source`/`.`, and programs run by path (`./x.sh`, `scripts/x`) whose content is shell (a shell shebang, `env bash`, or text without a shebang). They are read from the workspace with the file tools' openat2 confinement (final-component symlinks followed within the root, at most 8), at most 256 KiB each, 16 scripts and 1 MiB of text per command. Programs with other interpreters (Python, Node) and binaries are not analysed.

**Opaque commands.** Only genuinely dynamic execution is opaque: `eval`, `bash -c`, `trap`, `env -S` or here-documents of text computed at run time; command names held in variables or substitutions (`$cmd …`, `"$(which git)" …`, `"$@"` in a wrapper function); `source`/`bash` of a computed path; text piped into a shell (`curl … | sh`); a shell reading commands from a file redirect; scripts that cannot be inspected (missing for `bash`/`source`, written by the same command and then run, in `/tmp`, `/dev/shm`, `/var/tmp` or `/run`, too large, unreadable); syntax errors (including tree-sitter-bash gaps: the `<>` redirect and POSIX `for name do` without `in`); and analysis limits. A program run by path that does not exist yet and is not written by the command itself (`gcc -o app main.c && ./app`, `npm ci && ./node_modules/.bin/tsc`) is treated as a program the command builds or installs. An opaque command is refused, naming the construct and a rewrite (for example writing a workspace script and running it), **only while an enabled shell or path deny rule applies** to the conversation (any scope, or an invalid `.harness/rules`). With no such rule nothing is parsed, so the parser library is not needed. Every `exec` is refused with a diagnostic while such a rule applies and the parser library is missing or incompatible.

**Defaults.** Harness seeds editable rows once per owner (global) and once per coding project; each seed is recorded in `deny_rule_seeds`, so a deleted default stays deleted and defaults added later are seeded once. Global: `git * push * {--force*,-f*,-[!-]*f*,+*} *` (force push, including `-C dir`, `--force-with-lease` and `+refspec`), path write `.git` (repository internals change only through git), and `rm * -*[rR]* * {.,./,\*,./\*}` (recursive removal of the root or all its entries). Project (seeded by the projects module through `DenyRuleStore.SeedProjectDefaultsAsync` when it creates a project): deny `git checkout *`, allow `git checkout * -- *` (restoring files), deny `git switch *`.

**`.harness/rules`** (project root, versioned) is strict JSON, at most 64 KiB and 256 rules, without comments, trailing commas, duplicate or unknown properties: `{"version":1,"rules":[{"effect":"deny","kind":"shell","pattern":"make deploy *","note":"CI deploys."},{"effect":"deny","kind":"path","access":"read","pattern":"secrets/**"}]}`. Each rule is validated like the API. A file that exists but is invalid, too large or not a regular file fails closed for the project scope: every call is refused with its diagnostic except file tool calls on `.harness/rules` itself, so it can be fixed. The file is agent-editable like any code; its changes are visible in the project history, and Settings project rules still decide after it.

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

Delegate only self-contained bounded work that can proceed independently. The parent retains orchestration, integration and final verification. A child receives the delegated task plus applicable agent instructions, shares the agent workspace and available work permissions, but does not inherit the parent transcript.

The current limits are **four active children per parent execution scope**, **32 creations per parent run**, and **one hour per child**. Child roles cannot recursively delegate or schedule their own continuations; their advertised catalog excludes `subagent_*` and `yield_until`. `ask_user` is still available with child-specific wording: it ends the child and returns the structured blocker to the parent, rather than promising direct user interaction. Avoid overlapping file edits because sharing a workspace is not conflict-free isolation.

`subagent_status` lists up to eight children, active/pending first, and can retrieve a specific retained report. `subagent_wait` is terminal when no independent work is useful; it releases the parent turn for automatic report resumption rather than busy-polling. Cancellation requests do not prove cleanup. Reports are bounded to 8,000 characters, preserve actual evidence and do not certify their own claims.

Child startup, new provider/tool admissions, lifetime and parent-epoch checks constrain new work after revocation. They cannot undo effects already accepted externally. Failed cleanup retains quarantine/capacity ownership; an unavailable diagnostic write does not make cleanup successful. Original child execution is learning evidence; delegated prompts and control receipts are not independent human requests or successful experiments.

## Restarts and settlement

A durable terminal row and physical process/callback settlement are different. Per-conversation execution ownership persists until foreground cleanup completes. A later queued run cannot overlap an unsettled predecessor merely because its database status changed. Other conversations should remain serviceable.

Startup recovery records interrupted work and verifies required runtime cleanup before claims proceed. If it cannot prove settlement, the conversation/runtime remains blocked. Restore connectivity or restart the relevant runtime, then follow normal recovery; do not release guards manually without understanding remaining processes.

Eligible conversational recovery notices instruct the model to inspect outputs before continuing. Completed/cancelled work is not revived, and Cron retains its separate scheduler-owned policy. Browser closures/restarts use bounded runtime-journal/wake paths; lost or overflowed notices are reported, not imagined into exact closure timestamps. Graceful and hard process exits have different evidence.

The durable wake queue does not silently discard its oldest events. Its receipts distinguish pending, observed, native steer, safe boundary and admitted follow-up. Delivery can be delayed by actual work and provider readiness; no fixed latency or global exactly-once guarantee is claimed.

## Implementation reference

[`ExecTool.cs`](../src/Harness.Server/ExecTool.cs); [`ToolCallPolicy.cs`](../src/Harness.Server/ToolCallPolicy.cs); [`DenyRules.cs`](../src/Harness.Server/DenyRules.cs); [`DenyRulePatterns.cs`](../src/Harness.Server/DenyRulePatterns.cs); [`BashCommandAnalysis.cs`](../src/Harness.Server/BashCommandAnalysis.cs); [`BashParser.cs`](../src/Harness.Server/BashParser.cs); [`harness_bash.c`](../src/Harness.BashParser/harness_bash.c); [`ExecInteractiveTool.cs`](../src/Harness.Server/ExecInteractiveTool.cs); [`FileTools.cs`](../src/Harness.Server/FileTools.cs); [`ExecJobStore.cs`](../src/Harness.Server/ExecJobStore.cs); [`ConversationWakes.cs`](../src/Harness.Server/ConversationWakes.cs); [`CronJobStore.cs`](../src/Harness.Server/CronJobStore.cs); [`CronJobRetirementWorker.cs`](../src/Harness.Server/CronJobRetirementWorker.cs); [`SubagentStore.cs`](../src/Harness.Server/SubagentStore.cs); [`RunExecutionSettlement.cs`](../src/Harness.Server/RunExecutionSettlement.cs); [`ConversationDeletionSettlement.cs`](../src/Harness.Server/ConversationDeletionSettlement.cs).

[Documentation index](README.md) · [Project README](../README.md)
