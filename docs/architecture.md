# Architecture Baseline

## Purpose and trust model

Harness is a self-hosted AI harness with a centralized web command center for a trusted LAN. The configured user and LLM are fully trusted. Harness is not an authentication boundary, model-action approval boundary, filesystem sandbox, or process sandbox; deployment, container, and host controls provide isolation.

KISS governs the design: add complexity only for a concrete current need, keep PostgreSQL authoritative, and prefer native `exec` plus deployment-provided capabilities over speculative abstractions.

## Current system

Harness is one ASP.NET Core modular-monolith backend and one React/TypeScript/Vite frontend. NGINX serves the frontend and proxies the API. Docker Compose runs those services with PostgreSQL, the sole application data and coordination authority.

The configured trusted-LAN identity resolves to one stable internal user. That user owns private agents, conversations, messages, runs, tool-execution audit rows, and ordered durable provider records. There is no interactive authentication-provider system, external identity linking, sharing, or RBAC.

The provider registry is owner-scoped and currently admits only concrete `llama.cpp` records. Each record stores its normalized name, type, base URL, model, configured timeout, enabled state, and display order. An owner has one required default chat provider and may have an explicit default compaction provider; absent explicit compaction selection falls back to the chat default. Defaults cannot target disabled records, a provider cannot be disabled while it is a default, and deletion is blocked while defaults, conversations, run snapshots, or compaction snapshots reference it. Reordering requires the owner's exact complete provider set, so omission, duplication, and cross-owner IDs fail rather than silently corrupting order.

Legacy `LlamaCpp:*` and optional `Compaction:*` configuration seed the registry exactly once per owner. The first complete bootstrap imports chat; a complete and materially distinct compaction endpoint/model/timeout imports a second record, while absent or equivalent compaction configuration reuses chat. A durable import marker prevents later startup configuration from overwriting database-owned records or defaults. The PostgreSQL singleton runtime-settings record remains separately authoritative for reserved context headroom; revision-checked updates prevent lost writes and provider calls read the durable value without restart.

New conversations copy the current default chat provider as their selected provider. Selection can switch only to an enabled owned provider and is blocked while the conversation has queued or running work. Exact context estimates resolve the current conversation selection. Turn admission locks the conversation, resolves that selection, returns not-found for a missing/non-owned provider and conflict for a disabled one, and copies provider ID, name, type, base URL, model, and timeout into the queued run. The worker uses this immutable snapshot rather than re-reading the registry, so an admitted run's routing is stable across later edits, reordering, default changes, or disablement.

The streaming path remains a concrete OpenAI-compatible llama.cpp integration. It sends an agent system prompt and durable conversation history to the snapshotted endpoint/model, supports one strict native `exec` tool, and iterates through bounded provider/tool calls until terminal assistant text. Each call's raw SSE response-body allowance is derived from its admitted completion budget as 1 MiB plus 512 bytes per completion token, with a 64 MiB absolute ceiling; independent line, frame, tool-argument, assistant-content, and reasoning-content bounds still fail closed. The snapshotted provider timeout is an inactivity interval rather than a whole-request deadline: it resets when response headers arrive and after each response-body read, while a genuinely silent provider still times out. If a provider stream times out, fails protocol validation, or terminates with OpenAI-compatible `finish_reason: "length"` after producing reasoning or answer text, that accumulated partial output is inserted durably in transcript order before the run becomes failed. The `length` case has a distinct completion-budget-exhaustion diagnostic; it is not treated as malformed protocol or successful completion, and unknown finish reasons remain rejected. A concrete context service concurrently fetches and corroborates live runtime `n_ctx` from the conversation-selected provider's `/props` and exact `/v1/models` entry (with explicit inconsistency and one-source fallback), and counts exact prompt tokens through `/apply-template` then `/tokenize` with `add_special: true`. It never falls back to training context. Status reads do not probe exact counting; an estimate's one current count or two current/candidate counts are the availability test. Generation and counting share one message/tool request builder to keep the strict `exec` advertisement identical.

The concrete llama.cpp compaction service resolves the explicit default compaction provider or falls back to chat. It exposes only bounded provider primitives: a fail-closed enabled-provider/generation/context/model capability probe, exact rendered-token counting for its fixed no-tools summary messages, and one non-streaming no-tools summary completion bounded by the configured completion reserve. Transcript text remains an escaped, delimited untrusted-data value under a fixed system contract; errors omit transcript and provider bodies. Runtime context construction and the worker still do not trigger, publish, or consume compaction summaries.

Ownership-scoped conversation estimates load the conversation-selected provider, selected agent prompt, and durable messages in creation/ID order and optionally append one validated candidate user message. They report current and candidate-inclusive prompt counts, their template-aware delta, and raw remaining runtime context. They do not reserve output tokens or perform compaction. Separately, strict terminal llama.cpp usage chunks are accumulated across completed provider calls and persisted as nullable run totals. Missing usage makes totals unknown; prior complete totals survive a later-call failure. An ownership-scoped conversation endpoint sums known terminal rows across all history, counts unknown terminal rows, and excludes queued/running work; the selected-conversation run area fetches it abortably when durable terminal state changes. This is provider work, not context occupancy or cost.

The web composer consumes that endpoint with a debounced, abortable request keyed to conversation, draft, and durable message/run state. It displays exact current or draft-inclusive prompt use and labels remaining capacity as raw availability. Provider failures are non-blocking, and exact figures are suppressed with an explicit caveat while local unsent turns are queued, then refreshed after the queue drains. Per-conversation drafts and local queued turns recover across same-tab reloads through versioned `sessionStorage`. Deterministic normalization retains bounded agent/conversation labels only for nonblank drafts or nonempty queues; loaded resources refresh labels for genuine unsent work without persisting the full conversation list. Those labels make non-selected unsent work discoverable and permit ownership-checked navigation after server reconciliation. Unresolved targets require count-only permanent-deletion confirmation, while successful conversation or agent deletion prunes safely associated draft, queue, and metadata state only after the server delete succeeds; metadata-free orphans are never guessed into agent cleanup. Storage read/write denial is nonblocking but visibly disables the reload-recovery claim until a later write succeeds. Only selected conversations dispatch. This is tab-local, not cross-tab synchronization. The persisted queued-turn ID is sent as the turn `requestId`, allowing an interrupted dispatch to retry the same content without duplicating a server turn.

## Native execution and workspaces

`exec` runs `/bin/sh -c` in a persistent UUID-derived per-agent workspace. Harness bounds provider calls, executions, command length, time, output, and persisted errors; records durable tool audit state; and terminates the Linux process/session group on timeout or cancellation.

This is operational containment, not a security sandbox. Commands inherit the backend process user, environment, network, mounts, and permissions. A command that deliberately escapes its session is outside the process-group containment. Operators who require isolation must place it around the Harness deployment, container, or host. Native `exec` is also the remote-operation primitive when deployment-provided tools such as SSH are available.

Approval frameworks, a Harness SSH subsystem or host agent, and stronger execution sandboxing inside Harness are permanent product non-goals. PTY/background APIs and an arbitrary tool registry are not implemented.

## PostgreSQL state and concurrency

PostgreSQL persists all meaningful state, including provider records, defaults, import completion, conversation selections, and immutable run/compaction provider snapshots. Normal assistant work starts only through the atomic turn endpoint, which locks the owned conversation row and atomically inserts one user message plus one queued run and its provider snapshot. Runs additively store an optional bounded request ID. Under that same lock, an identical conversation/request-ID/content retry replays the original user message and current run representation regardless of run status; different content conflicts before writes. A partial unique `(conversation_id, request_id)` index closes races while permitting the same ID in different conversations and unlimited legacy null IDs. Standalone message creation remains supported only for manual history workflows and uses the same conversation lock. A separate partial unique index is the final guard against more than one queued/running run per conversation.

Owned conversation deletion locks the conversation and rejects active work before using foreign-key cascades. Owned agent deletion locks the agent and its conversations in ID order, rejects active descendant work, and uses the same cascades. Message and run ordering is creation timestamp then ID; tool ordering is sequence then ID.

A background worker claims queued runs through PostgreSQL. Successful final assistant insertion and run completion commit atomically, tool terminal state is durable before provider continuation, and startup recovery fails interrupted running rows. Cancellation commits a conditional terminal database transition, then signals the process-local provider/exec cancellation coordinator; completion and cancellation race to one terminal winner.

## REST and SSE UI

REST supplies authoritative full initial selected-conversation history. One ownership-scoped native `EventSource` then supplies bounded `conversation-state` snapshots and transient assistant events. If the initial REST read fails, an SSE snapshot may render bounded fallback/live state, but the UI keeps warning that history may be incomplete until the conversation is reloaded successfully. The server subscribes to its process-local broadcaster before taking the initial PostgreSQL snapshot in a repeatable-read transaction. Durable mutations publish bounded, coalesced invalidations after commit; only those invalidations trigger authoritative PostgreSQL reloads, and unchanged serialized state is not re-emitted. Snapshots have fixed message/run/tool and serialized-frame limits, quiet streams receive comment heartbeats without database polling, and no database connection is held for the stream lifetime.

Transient assistant deltas use the same bounded process-local broadcaster, which accumulates bounded reasoning and answer text for the active run. A same-process reconnect receives `assistant-reset` snapshots replaying both accumulated streams; after subscriber overflow, the broadcaster discards that subscriber's queued deltas and deterministically resets it to the current accumulated text before continuing. PostgreSQL remains authoritative. The current design assumes one server process: neither transient deltas nor durable invalidations are signaled across instances, so multi-server operation can leave a client connected to a different process stale until reconnect and a fresh initial snapshot.

The system does not use browser or periodic server-side PostgreSQL polling for active state, WebSockets, LISTEN/NOTIFY, Redis, a message broker, event sourcing, or a permanent token-event journal.

## Deployment and observability

The current deployment baseline is the three-service Docker Compose stack: backend, NGINX-hosted frontend/reverse proxy, and PostgreSQL. The backend uses structured .NET logging. Kubernetes, clustering, microservices, custom RPC, and OpenTelemetry export are not implemented architecture commitments.

## Present limitations and exclusions

Current source intentionally has no:

- provider plugin loading or provider types beyond durable concrete llama.cpp registry records; arbitrary tool, authentication, or other plugin systems;
- external messaging adapters or external conversation origins;
- sharing, complex tenancy, or RBAC;
- provider retry or non-streaming fallback;
- runtime compaction orchestration/consumption (only isolated provider primitives exist), pricing, usage backfill, or per-tool token allocation;
- cross-instance cancellation delivery, durable invalidation signaling, or transient fan-out;
- PTY/background process API;
- generalized deletion, pagination, or metadata framework; or
- production deployment orchestration beyond the supplied Docker Compose baseline.

These statements describe the current baseline and explicit present limitations. They are not a replacement roadmap. The permanent trusted-execution non-goals above remain intentional product boundaries.
