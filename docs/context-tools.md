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
admitted request, including its tool definitions and transient metadata, or the
latest native provider occupancy report. No extra model call, periodic polling
or additional token-count request is needed.

## `context_status({})`

Returns a compact structured snapshot without a provider request, token-counting
call, summarizer call, or per-group compaction planning pass. It uses the run's
current durable projection of completed tool groups and the latest available measurement.
History is refreshed only when status is requested; token counts are reused. The
measurement scope distinguishes an admitted request from a native provider
occupancy report. Neither is cumulative run usage or a live generation meter.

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
- Older history candidates from actual eligibility, including completed iterations
  of the active run. The latest active iteration is excluded from candidates;
  the recent protected suffix, complete tool batches, and useful savings still
  require planning. The compatibility field `active_run_protected` is false:
  protection applies to the current task and safe boundaries, not the entire run.

An unavailable measurement is explicitly unknown. Native continuation providers
report context occupancy when available; Harness exposes the latest valid
occupancy and capacity report for status only. The native provider owns automatic
compaction within its invocation. Its policy is separate from Harness's configured
trigger percentage, so `automatic_trigger_usage` is unavailable for native
continuations. Harness's canonical history planner remains bounded in explicitly
labeled UTF-8 bytes, which are not model token occupancy. No exact token-capacity
guarantee is inferred when native occupancy is unavailable.
Cached tokens still occupy context, and cumulative input usage must not be
substituted for current prompt occupancy.

The automatic threshold starts considering maintenance. It is neither the model
context limit nor a deadline, and crossing it does not guarantee compaction.
For providers whose model/tool loop Harness controls, automatic maintenance is
considered at safe boundaries between completed model/tool iterations, including
during a long active run. It preserves the
current user task, pending tool calls, the latest iteration, and a recent suffix.
Pressure triggers consideration, not elapsed time or iteration count.
`context_compact` is the explicit safe-checkpoint option; neither tool needs to be
called on a schedule.

For native Codex invocations, automatic context reduction belongs to Codex.
The documented `model_auto_compact_token_limit` controls its token threshold;
when unset, the model's default applies. See the
[official configuration reference](https://learn.chatgpt.com/docs/config-file/config-reference).
Harness does not interrupt arbitrary native callbacks for automatic maintenance:
a usage report cannot prove that queued sibling tools finished or prior media was
consumed. Explicit final-tool `context_compact` checkpoints remain supported and
can now compact older completed iterations within the active run.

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
current task, latest iteration, pending tools and recent suffix remain protected.
Older completed iterations of the active run are eligible; a provider turn's
sibling calls and linked assistant output stay together. A large protected suffix
can still leave no safely compactable prefix. Tool calls remain paired with their
results. Request compaction as the final tool in a provider segment;
earlier tools must finish before the checkpoint. A successful compaction must commit before execution resumes
using rebuilt context; a deferred request is not a completed compaction. Native
continuations require a controlled transition because changing the database alone
does not replace a provider's already-running context.

Each attempt selects a prefix outside the protected recent suffix. Whole-suffix
measurements grow geometrically and then refine a measured-safe boundary, avoiding
one tokenizer request per historical iteration and avoiding additive-token
assumptions. Below pressure, Harness reuses the normal admission measurement.
Text transport pressure also triggers consideration before the aggregate context
limit, even when the model has a larger token window.

The existing summarizer admission may split oversized input into bounded chunks
and merge their summaries. The complete selected prefix is published atomically;
partial chunk results never replace history. Before/after savings use the same
canonical projection, so omitted live media or runtime metadata cannot count as
savings. The next request is independently admitted with its actual live media,
metadata and response headroom. If the protected task/latest batch, existing
summaries, or transport bounds prevent compaction/admission, execution fails safely
rather than truncating source or sending an over-capacity request.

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

An evaluated `not_needed` or `no_eligible_history` outcome is reused at an
unchanged checkpoint without another planning/counting pass or summarizer request,
even if a later hint differs. Another completed iteration permits reevaluation
because eligible history and context pressure may have changed. Failed attempts
are not cached as permanent no-ops. Multiple pending checkpoint requests do not start concurrent summarization. A native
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

Required metadata discovery and exact token counting use the configured provider
request timeout, bounded by caller cancellation. Informational capability probes
retain their short deadline. Compaction uses the required path and requests
non-thinking summaries with matching tokenization options. It retries an explicit
HTTP 429 or 503 rejection once with bounded backoff; malformed summaries,
transport timeouts, and gateway errors are not automatically replayed.

Failed compaction retains the authoritative projection. Its receipt reports a
safe failure cause, including failures before a summary attempt could be stored.
Completion-shape diagnostics include the finish reason and validated usage when
available, but exclude provider content and private reasoning.

Summaries are not lossless backups. These tools do not add original-history
retrieval, extend retention, or guarantee that every historical tool payload
remains available. Exact identifiers and unresolved requirements deserve concise
preservation hints when useful, but an agent should not repeatedly compact simply
to drive down a percentage.
