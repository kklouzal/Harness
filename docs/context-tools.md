# Native context tools

Harness manages context automatically. The native `context_status` and
`context_compact` tools give an agent visibility and optional control without
requiring a context-management ritual or a second persistent ledger.

The injected `[Harness context status]` notice remains a compact provider/model,
execution-budget and prompt-occupancy snapshot. It states when it was measured
and excludes its own text and subsequent output. It is not refreshed during
tool exchanges. It deliberately does not display a numeric distance to automatic
compaction: that distance is not a budget for how much work the agent can do.
When newer details would help, `context_status` uses the latest already-counted
admitted request, including its tool definitions and transient metadata. No extra
model call, periodic polling or additional token-count request is needed.

## `context_status({})`

Returns a compact structured snapshot without a provider request, token-counting
call, summarizer call, or per-group compaction planning pass. It uses the run's
loaded canonical history projection and the latest available admitted-request
measurement. It is not cumulative run usage or a live generation meter.

The result distinguishes:

- The effective provider name, provider type, and selected model, without exposing
  provider configuration or credentials.
- Model token capacity, if known, from the automatic maintenance threshold.
- The last measurement's request sequence, timestamp, units, precision, and
  reserved response headroom, when available. Subsequent tool results and ongoing
  generation are not included in that snapshot.
- The historical whole-conversation compaction cutoff and receipt from the first
  retained history group. These history boundaries are unrelated to the trigger
  percentage.
- Individually summarized tool exchanges in the retained history. A retained
  suffix is therefore not necessarily entirely verbatim.
- Older history candidates from actual eligibility. The recent protected suffix,
  complete tool-pair boundaries, and useful savings still require planning.

An unavailable measurement is explicitly unknown. Native continuation providers
manage their own context; Harness UTF-8 serialization pressure is not model token
occupancy. Cached tokens still occupy context, and cumulative input usage must not
be substituted for current prompt occupancy.

The automatic threshold starts considering maintenance. It is neither the model
context limit nor a deadline, and crossing it does not guarantee compaction.
Automatic maintenance is considered between runs, not when ongoing generation
crosses a number. The active run remains protected. `context_compact` is the
explicit safe-checkpoint option; neither tool needs to be called on a schedule.

The UI's **Stored context** and channel's **Stored context estimate** are separate
draft-independent durable-history estimates, not live provider occupancy. They
exclude transient runtime metadata and do not subtract output headroom. Channels
label provider-reported occupancy separately as the last report. Percentages can
exceed 100% when stored history is too large; they are not clamped to hide excess.

Tool-result maintenance keeps bounded per-atom planning costs so oversized
history can still be reduced before constructing an admissible request. These
costs include linked assistant text once and the eligible goal ledger. Native
byte costs use the projected summaries, not raw payloads retained for recovery.
Assistant text is retained when a tool pair is summarized and therefore is not
counted as removable savings. Final request admission still counts the actual
provider prompt; planning costs are not a replacement for that measurement.

## `context_compact({"hint": "Preserve the exact migration ID and unresolved test failure."})`

Requests one controlled compaction attempt at a safe execution checkpoint. Omit
`hint` when unnecessary; `{}` is valid. A hint must be a nonblank string of at most
1,024 Unicode scalar values. Surrounding whitespace is trimmed after validation. Null,
oversized input, unknown properties, duplicate properties, and malformed input
produce validation errors rather than silently changing the request.

Hints prioritize source-supported details. They do not introduce new facts,
override user requirements, or guarantee verbatim preservation. They apply only
to that attempt, including archive consolidation when needed, and count toward
summarizer admission. They are not separately injected into future prompts or
automatically written to memory or the goal ledger.

A manual request bypasses the automatic trigger, not integrity protections. The
active run and recent suffix remain protected. A very large ongoing run can thus
have no older history that can safely be compacted. Tool calls must remain paired
with their results. Request compaction as the final tool in a provider segment;
earlier tools must finish before the checkpoint. A successful compaction must commit before execution resumes
using rebuilt context; a deferred request is not a completed compaction. Native
continuations require a controlled transition because changing the database alone
does not replace a provider's already-running context.

Each attempt selects the largest admissible prefix of complete historical groups.
If a vLLM or llama.cpp prompt-measurement request or response exceeds Harness's bounded measurement size, that
candidate is rejected and the existing prefix search tries smaller chunks; the
response limit and exact-count requirement are not relaxed. Timeouts, malformed
responses, and provider outages remain failures, not signals to retry smaller
requests. One chunk is committed per attempt. Later maintenance passes or explicit
requests continue with the remaining history, carrying the committed summaries
forward. If even one whole group or the existing summaries cannot fit, the prior
projection remains intact; groups are never silently truncated or skipped.

Whole-conversation prompt measurement has a separate 8 MiB response ceiling for
rendered templates/token arrays, versus 1 MiB during summary admission. This lets
maintenance measure a large conversation before selecting smaller summary chunks.
Requests remain bounded to 4 MiB. Exceeding the whole-context ceiling still fails
safely; these limits are transport bytes, not the model's context-token budget.

Explicit outcomes (`compacted`, `not_needed`, `no_eligible_history`, `deferred`,
and `failed`) distinguish completed compaction, no useful change, no eligible
history, deferral, and failure. Repeated requests must not repeatedly pay to
summarize unchanged eligible history. Failures leave the prior projection usable;
the receipt describes committed state, not an LLM's claim of success. Receipts
include historical before/after usage with their units, not a guarantee of current
live free space or semantic fidelity. The persisted historical receipt's after
measurement excludes the receipt's own text; status labels that scope explicitly.
Compaction acceptance also measures the resulting projection with receipt overhead.

Within a run, an evaluated `not_needed` or `no_eligible_history` outcome is reused
without another planning/counting pass or summarizer request, even if a later
hint differs. A later run can reevaluate history, including external edits or
changed pressure. Failed attempts are not cached as permanent no-ops. Multiple
pending checkpoint requests do not start concurrent summarization. A native
provider must acknowledge the checkpoint before maintenance starts; a normal
completion without that acknowledgement is a protocol failure, not compaction.

## Limits

### Execution budget in the existing context-status block

The transient `[Harness context status]` block includes a compact line such as:

`Exec cgroup: 2 vCPU / 3.0 GiB / 14684 pids (visible shared limits, not free).`

This is execution capacity, separate from model context capacity. It comes from
the exec-runtime container through its existing authenticated local socket, not
from the server container, Kubernetes requests, host `free`, or `nproc`. CPU uses
quota/period constrained by effective cpuset membership; memory and PIDs use
their visible hierarchical limits. PID limits count kernel tasks, including
threads. These are ceilings shared by execution jobs and browsers, not current
headroom, guaranteed allocations, or a safe concurrency count. Ancestors hidden
by a cgroup namespace cannot be inspected. See the
[kernel cgroup v2 specification](https://www.kernel.org/doc/html/latest/admin-guide/cgroup-v2.html).

The implementation reads bounded cgroup v2 files without starting processes.
Unsupported cgroup versions and missing, unreadable, or malformed values are
explicitly unknown; `max` is not converted to host capacity. The server reuses one
snapshot for up to 30 seconds across conversations, including unavailable
results, with a one-second fetch deadline. Like the surrounding block, the
in-context value remains a turn-start snapshot, not a refresh during generation.
Caller cancellation stays independent
of that shared read. An older sidecar without this endpoint yields unknown until
it is upgraded; no schema migration or deployment configuration change is needed.

The line uses the existing transient block's provider support and token-admission
rules, with no additional model request. It is not a new block for native Codex
continuations, which do not receive this existing block, and is not a live meter
in the `context_status` tool response.

### Preservation

Summaries are not lossless backups. These tools do not add original-history
retrieval, extend retention, or guarantee that every historical tool payload
remains available. Exact identifiers and unresolved requirements deserve concise
preservation hints when useful, but an agent should not repeatedly compact simply
to drive down a percentage.
