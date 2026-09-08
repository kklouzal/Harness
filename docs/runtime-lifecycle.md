# Execution lifecycle and coding-tool contracts

## Restarts and notices

Durable background job rows and workspace logs are not durable processes. Harness
does not replay commands automatically: an interrupted command may already have
performed side effects. Server recovery marks supervised running jobs interrupted
and atomically queues their terminal notices. Loss of the execution-runtime HTTP
connection is also reported as interrupted, with completion explicitly unknown.
Inspect the process/logs before explicitly restarting it.
The detached-job worker cancels and joins its owned executions when its scheduler
fails as well as during host shutdown, before reporting the service failure.

Ordinary commands are supervised until their command exits. The trusted launcher
adopts orphaned descendants and cleans up its owned children on exit or cancellation;
it does not scan for arbitrary PID-1 children or terminate another execution's work.
A successful shell that leaves live descendants now reports failure with a cleanup
diagnostic rather than implying that an untracked server remains available.
Use `exec` with `background: true` and keep the server command in the foreground
inside that job for intentional long-running work. Existing timeout controls and
status/cancellation tools apply; no second daemon-management interface is needed.
PTY and browser sessions retain their existing session-owned lifetimes.

A terminal run row does not mean its foreground execution has settled. The single
server worker excludes that conversation from new claims until provider callbacks
and run-owned session cleanup finish; other conversations remain claimable.
The execution runtime retains sessions until disposal completes; concurrent close
and restart-recovery requests join the same cleanup, including its failure.
Autonomous wake delivery waits for both run and detached-job startup recovery,
so stale running rows cannot receive steering before recovery settles them.
Detached background jobs retain their independent lifetime. If session cleanup
cannot be confirmed, the conversation remains blocked without holding a worker
slot, and the terminal run records a visible cleanup error. Restart Harness after
restoring runtime connectivity: startup must successfully close all interactive
sessions before any queued runs can start. A recorded runtime cleanup failure is
retained by that runtime instance; recovering it requires restoring or restarting
the execution runtime too. No timeout silently releases this block. Helper-process
exit and drained pipes confirm those tracked resources. The launcher separately
checks remaining session and adopted processes and acknowledges confirmed cleanup
on its own stderr; this control line is omitted from command diagnostics. Missing
acknowledgment, unconfirmed cleanup, or forced helper termination retains the
runtime fault. Process inspection errors are unknown, not evidence of absence.
Helper disappearance alone never establishes descendant cleanup. Known supervisor
setup failures before child creation also acknowledge that no owned work remains;
child-side setup failures cannot acknowledge supervisor cleanup.

Graceful runtime shutdown cancels active executions, and cancellation gives the
trusted supervisor time to clean up before forced termination. Hard termination
or lost connectivity cannot guarantee cleanup or completion: restart notices retain
that uncertainty, and Harness never blindly replays commands. Pre-existing unowned
processes are not retrospectively claimed or killed by this change.

Newly interrupted conversational runs also atomically queue one recovery wake per
run, retaining the originating channel and clearing native provider continuation
state. The existing scheduler admits the continuation when capacity is available.
Its notice instructs the model to inspect outcomes before continuing: interrupted
tools may already have had side effects, and cancelled or superseded work must not
be repeated. Completed, cancelled, historically failed and cron-owned runs are not
revived by this path; cron recovery remains scheduler-owned.

Interrupted-job notices are passive: they can be included at a provider-call
boundary but do not independently steer or start a run. Other completion notices
respect `steer_on_complete` for active-run steering; non-steerable providers receive
due notices at a provider-call boundary or a later admitted run.
`exec_history` is conversation-scoped, newest-first, defaults to 20 records, and
honors its explicit filters; an absent listing is not proof that a row was deleted.

Both `exec_status` and `exec_history` include `completion_notice_at_read`, with
`kind`, delivery timestamp `at`, and `run_id`. Kinds are `pending`, `observed`
(a saved direct terminal-status/cancel result), or event delivery via `steer`,
`boundary`, or `turn`. `not_queued` means no notice record exists; it is expected
for an unfinished job and does not prove why a historical terminal notice is absent.
Timestamp and run ID are null before delivery. These are snapshots before the
current read is acknowledged. A terminal status/cancel observation acknowledges a
pending notice atomically with its successful tool-result save; failed saves cannot
consume notices. History listing alone never acknowledges them.

`GET /api/runtime` reports server and execution instance IDs/start timestamps,
configured run/background worker counts, and execution event-buffer occupancy and
oldest-first drops. Unavailable execution metadata is explicitly unavailable.
The existing context-status block also reports the execution start timestamp.
These timestamps identify runtime starts, not the exact instant a prior process
died. They do not establish that a particular historical rollout caused a failure.

Browser idle closures enter a 256-entry execution-runtime journal. The existing
background worker polls it on a nominal five-second cadence (subject to its loop
and active work), copies a bounded batch into the PostgreSQL conversation-wake
queue in one transaction, then acknowledges it. Retried acknowledgements do not
duplicate durable notices. Overflow drops oldest unacknowledged entries and
increments the public counter; a changed counter also notifies recently used
browser conversations. Graceful shutdown emits closure events, but a process can
exit before those events are transferred. Hard termination cannot emit a final
event. A new execution instance therefore also invalidates prior live handles in
conversations with browser activity in the preceding maximum idle lifetime (two
hours). This is not an assertion that every such conversation had an open browser.

The durable wake queue does not silently drop oldest events. Event batch headers
name the due-event trigger, maximum 16-event batch, five-second wake-scheduler
polling cadence, readiness/assembly times, and worker-pool sizes. Excess events
remain queued. Provider steering, an active tool call, disabled providers, database
availability, and occupied run slots can delay delivery; there is no honest fixed
wall-clock delivery guarantee. No separate event summarizer or model call is added.

An event offered to an active provider reserves its exact transcript bytes in the
existing wake row. User steering shares that budget. Reservations survive an
ambiguous handoff timeout, and offered content is frozen until delivery: a late
provider acknowledgement cannot overfill the canonical message or change a retry's
content. Pending bytes and saved bytes are counted in one database snapshot.

## Toolchains and workspaces

The execution image bakes Rust/Cargo 1.98.1 (including formatting/lint tools), Go
1.27.1, and the distro's headless JDK 21. Rust and Go archives are version-pinned
and SHA-256 verified from their official distribution sites; see the
[Rust release](https://blog.rust-lang.org/2026/09/03/Rust-1.98.1/) and
[Go downloads](https://go.dev/dl/). They are exposed on the existing trusted exec
PATH. Projects may need newer or additional dependencies; no universal project
compatibility is promised. Runtime apt is not supported: the execution container
remains non-root with a read-only system filesystem. System-package changes belong
in a reviewed image build, not an attempted `apt-get update` during an agent run.
After installing those dependencies, the execution image removes the apt package
and its command-line tools so agents do not mistake their presence for supported
runtime installation. Installed packages and `dpkg` inspection/extraction utilities
remain intact; this does not enable system-package installation through `dpkg`.

New workspace `.gitignore` files exclude `/.harness/`, `/.tools/`, `/.home/`,
`/.tmp/`, and `/.playwright*/`. Existing files, directories, and symlinks at that
path remain user-owned and untouched; existing repositories may need those rules
merged manually. No STATE.md file is automatically created or injected. That
optional second task anchor would overlap the existing goal ledger and consume
recurring context; explicit memory or an ordinary project-owned state file remain
available without an additional automatic instruction source.

## Browser, terminal, memory, and file operations

- Browser idle lifetime defaults to 30 minutes; `open`/`state_load` accept
  `idle_minutes` 1–120. `state_load` can recreate a missing/reaped live session,
  then restore saved cookies/storage. It cannot restore tabs or in-flight work.
  See [browser automation](browser-automation.md).
- `exec_interactive` remains **run-scoped**. `start` takes a command, not a session
  ID; its result supplies the ID used by `interact`/`close`. Repeated calls in the
  same run retain the PTY; a different Harness run cannot adopt it, and run cleanup
  closes it. Cross-turn PTY persistence would require a deliberate ownership and
  lifecycle contract change; it is not currently advertised as implemented.
- `memory_edit` acknowledges a durable save and actual curation state. Explicit
  `remember` entries are immediately available to lexical recall and `memory_get`,
  including after curator failure. Revision/forgetting still require asynchronous
  curation; an acknowledgement does not falsely claim those mutations completed.
  `memory_list` returns bounded recent snippets and curation status without a model
  call. Suppressed or successfully curated raw requests remain excluded from fallback.
  Lexical search ranks wiki pages and eligible explicit remembers together in one
  database snapshot, so wiki results cannot unconditionally crowd out fresh writes
  and concurrent curation cannot create a gap between separate source reads.
  Immediate eligibility is not guaranteed inclusion in a bounded ranked result:
  use `memory_get` with the acknowledged ID for deterministic verification.
  Explicit write IDs remain readable as receipts after curation, including for
  revise/forget. A known receipt returns `found: true`, its action and actual
  `curation_status`, and `recall_suppressed`; `memory` is null when original text
  is no longer eligible for recall. `curated` means reconciliation completed,
  not that the submission was retained verbatim or produced a new memory. Search
  for current knowledge; a receipt does not resurrect curated or suppressed text.
  Unknown or out-of-scope IDs still return `found: false`. No receipt promises a
  completion deadline: the worker waits 15 minutes after finishing a sweep, and
  maintenance, retries, or provider availability can affect processing time.
- `file_edit` already supports strict revision matching with
  `require_sha256_match: true`: a stale hash fails without editing. The existing
  default permits safe unique relocation and is unchanged.
- `file_read` accepts `encoding: "utf8" | "hex" | "base64"`. Binary modes use raw
  byte offsets, reject line selectors, return independently decodable bounded
  chunks, and retain a whole-file SHA-256. Continue at `next_byte`; encoded content
  never contains a prose truncation marker.
