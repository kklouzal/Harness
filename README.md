# Harness

Harness is a self-hosted AI harness with a web command-center UI for a trusted LAN. Once access to Harness is granted, the LLM is fully trusted: this is intentionally a YOLO, get-work-done harness rather than a security boundary around model actions.

## Current scope

This vertical slice provides:

- one configured trusted-LAN user backed by a stable internal UUID;
- private agents owned by that user (`name`, `systemPrompt`);
- durable conversations owned by that user and attached to one owned agent (`title`);
- durable ordered `user` and `assistant` messages;
- durable per-conversation runs with `queued`, `running`, `succeeded`, `failed`, and `cancelled` status;
- a durable, owner-scoped provider registry for llama.cpp, vLLM, and local Codex app-server providers with ordered records, chat plus optional compaction and memory-curator defaults, per-conversation selection, and a provider-neutral streaming provider/tool/provider loop with native `exec` and strict memory tools;
- stable UUID-derived per-agent workspaces and workspace-local tool bins in a Compose-persisted volume;
- durable, ownership-scoped tool execution audit rows;
- a React command center with first-class Chat, Agents, and Settings views for durable provider/default management, per-conversation provider selection, runtime reserved-context-headroom control, creating, selecting, and editing agents, creating/selecting/renaming/deleting conversations, sending atomic user turns, cancelling active runs, and showing actionable run status, per-message provider usage, messages, and live tool activity through REST plus ownership-scoped Server-Sent Events (SSE);
- liveness, PostgreSQL readiness, current-user status, default-chat and per-provider model/reachability visibility, conversation-selected live context metadata, and exact provider-native prompt estimates; and
- NGINX static hosting/API proxying plus a three-service Docker Compose stack.

PostgreSQL is authoritative. Startup transactionally and idempotently creates or upgrades the user, agent, conversation, message, run, tool-audit, compaction, provider-registry, provider-default, and per-section import state, then resolves the configured user before requests are accepted. Each owner has ordered provider-plugin records, a required chat default, and optional explicit compaction, memory-curator, and embedding defaults. Every feature query filters with the cached user's internal ID. Owner IDs are never accepted from clients, and an absent or another user's resource is uniformly `404`.

Legacy `LlamaCpp:*`, `Compaction:*`, and `Embeddings:*` sections import independently the first time each section is complete for an owner. Imports reuse compatible records where possible and never overwrite an existing default; a section absent on an earlier startup can be imported later, while its durable marker prevents later configuration changes from overwriting registry edits. New conversations select the current chat default. A new turn rejects a missing selected provider as `404` and a disabled one as `409`, then snapshots the selected provider ID, name, type, generic configuration, compatibility transport projections, model, and timeout into the queued run. An optional 1–200 character, trim-stable `requestId` makes turn admission idempotent within one conversation: an exact-content retry returns the original message/run even after the run becomes terminal, while reuse with different content returns `409` without writes. A partial unique database index on `(conversation_id, request_id)` closes races; omitted IDs retain the legacy behavior. A bounded worker pool claims different conversations concurrently while the database continues to permit only one active run per conversation. Each worker uses the immutable run snapshot, so already queued work survives later provider edits or disablement. It projects the selected agent instruction, durable user/assistant text, and durable tool calls/results into one typed Harness transcript, then gives that transcript and the strict `exec`, `exec_status`, `exec_cancel`, file, and memory tools to the selected provider adapter. llama.cpp and vLLM adapters translate the transcript to OpenAI-compatible `/v1/chat/completions`; the Codex adapter uses native developer instructions, Responses-style history injection for a new thread, and plain live user input for `turn/start`. Harness initializes one shared Codex app-server process, keeps it warm without an idle timeout while authentication remains valid, and multiplexes concurrent conversation threads through thread-scoped protocol collectors. Its configured timeout bounds provider requests and inactivity between protocol events, but is paused while a Core tool callback runs; caller cancellation still interrupts the tool and turn. A failed or cancelled turn invalidates its opaque continuation without tearing down a healthy shared transport; actual transport corruption, process exit, unauthenticated state, or logout closes the process. The `exec` schema requires one nonblank `command` string (maximum 16,384 characters); optional boolean `background` defaults to false and optional integral `timeout_seconds` accepts a positive per-call override or `-1` only for durable background work, while duplicates, wrong types, and unknown fields are rejected. False preserves synchronous execution; true atomically queues a durable conversation-scoped job and immediately returns its UUID. `exec_status` and `exec_cancel` accept only that UUID; status returns metadata plus independent valid-UTF-8 stdout/stderr tails, each bounded to 32,768 encoded bytes with a corresponding truncation flag. Queued jobs survive restart; running jobs are terminally interrupted on startup. Raw streams persist under the owning agent workspace at `.harness/exec-jobs/<conversation-id>/<job-id>/`, while REST list/status/cancel routes and bounded conversation snapshots expose metadata without injecting job logs into SSE. When a provider returns valid assistant tool calls, Harness preserves any accompanying assistant text as an inline durable assistant part and returns the same typed assistant call plus linked tool results through the adapter. Native dynamic calls persist preceding reasoning/assistant output before each call and retain each sequential call/result boundary. Truly terminal assistant content remains content-only and completes the run. A short tool-free action preamble gets one corrective retry with tool use required when the provider advertises that capability; otherwise Core supplies a corrective visible turn. Repetition fails the run truthfully. There is no arbitrary run-wide provider-call or tool-execution count cap. Unknown tools and malformed argument JSON are durably recorded and returned as bounded error tool results; duplicate or missing call IDs, inconsistent finish reasons, empty terminal responses, and limit violations fail the run without inserting a final assistant message.

`exec` routes foreground and durable background work to a credential-free execution sidecar, which invokes `/bin/bash --noprofile --norc -c` in the selected agent's persistent workspace. The sidecar has a writable container root, so APT and package installation are functional, and its image baseline includes `build-essential`; it never mounts Codex state or receives server/database/identity secrets. System-package mutations are shared within that one runtime and last only for the current Pod lifetime. The workspace PVC—not a mutable root overlay—is the durable boundary: source, build output, `.home`, `.tmp`, and `.tools/bin` survive rollout, while common system dependencies must be baked into the execution image and occasional dependencies can be restored by a workspace bootstrap script.

Every command gets only `SHELL=/bin/bash`, `PATH=$WORKSPACE/.tools/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin`, `HOME=$WORKSPACE/.home`, `LANG=C.UTF-8`, `LC_ALL=C.UTF-8`, `DEBIAN_FRONTEND=noninteractive`, and `TMPDIR=$WORKSPACE/.tmp`; no `BASH_ENV`, `ENV`, profile, rc, or workspace environment file is sourced, and Harness applies group-writable umask `002` so files created by the root execution runtime remain editable by Core through shared GID `1654`. Before Bash starts, Linux Landlock grants read/write/execute access to that one workspace and the runtime's mutable system directories, read access to kernel metadata, and minimal standard devices. Other agent workspaces, application binaries, and the token-protected runtime control files remain outside those writable paths. A missing or blocked Landlock implementation fails closed. The server and execution sidecar use separate container PID namespaces; commands still share the sidecar's PID, user, system-package, and network environment, so this is a filesystem and credential boundary rather than a VM or tenant-isolation mechanism. Commands use configured foreground/background timeout defaults unless strict `timeout_seconds` supplies a positive override; `-1` disables timeout only for `background: true`. Cancellation and timeout terminate the full process group, and a shell that leaves descendants behind fails with those descendants terminated. Stdout and stderr each retain an exact 65,536-byte inline preview; larger streams are preserved beneath workspace-relative `.harness/exec-output/<execution ID>/`. Durable background streams live beneath `.harness/exec-jobs/<conversation ID>/<job ID>/`. Tool terminal state is persisted before provider continuation. Operators requiring stronger network, kernel, resource, or side-channel isolation must add it around the deployment.

The aggregate UTF-8 bytes of the initial system prompt plus durable text and tool-result content are capped at exactly 1 MiB (1,048,576 bytes); roles, tool arguments, and JSON framing are not counted. The bound is enforced while PostgreSQL rows are read. Context at or below it is preserved exactly; an over-limit run fails without calling the provider or inserting an assistant message. Serialized provider requests are capped at 4 MiB, tool follow-up payloads at 1 MiB, persisted/replayed assistant content at 1 MiB UTF-8, persisted/replayed reasoning content at a separate 1 MiB UTF-8, command text at 16,384 characters, stdout/stderr at 65,536 captured bytes each, and persisted errors at 1,000 characters. The 20,000-character message limit applies to user input, not provider output. Successful final assistant insertion and run completion commit atomically. The snapshotted provider timeout is an inactivity timeout: its deadline resets when response headers arrive and after every response-body read, so a provider may stream for longer than the configured interval while continuing to make progress, but a genuinely silent provider still times out. On a provider stream timeout, protocol failure, or `length` finish, nonempty accumulated reasoning and non-whitespace answer text are durably inserted in transcript order before the run is marked failed; whitespace-only assistant content adds no message. A `length` finish is reported specifically as completion-token-budget exhaustion and is never presented as a successful complete answer. Each streaming response has a deterministic raw SSE response-body allowance of 1 MiB plus 512 bytes per admitted `max_tokens`, capped at 64 MiB. This allowance follows the completion budget admitted for that call rather than implying a fixed size from the configured context headroom. It accommodates metadata-heavy SSE framing while retaining an absolute bound on pathological streams. Independent limits remain 262,144 bytes per UTF-8 SSE line and per assembled `data` frame and 65,536 bytes of assembled UTF-8 arguments per tool call; every bound is enforced while reading without `ReadLineAsync` or whole-response buffering. Chunks must contain exactly choice index 0, stable ordered tool-call indexes/IDs/types/names, one coherent `stop`, `tool_calls`, or `length` finish reason, and terminal `[DONE]`. Unknown finish reasons still fail protocol validation. No retry or non-streaming fallback occurs.

Run cancellation is ownership-safe and process-local. `POST /api/runs/{runId}/cancel` atomically changes only queued/running work to terminal `cancelled`, sets `completedAt`, releases the active-run index, and returns the run; missing/not-owned is `404` and an already-terminal run is `409`. Queued work can no longer be claimed. For running work, the endpoint signals the registered provider/exec cancellation token after the database commit; an active exec process group is terminated and its row becomes `execution_failed` with bounded cancellation text. Cancellation and successful completion race through conditional database updates, so exactly one terminal outcome wins and cancelled work cannot insert a later assistant message or continue to the provider.

Transient fan-out is process-local: at most eight subscribers attach to an active conversation run, each receives a bounded 32-event channel, and each text delta is at most 65,536 UTF-8 bytes. The broadcaster accumulates bounded reasoning and answer text for the active run. New or reconnecting subscribers in the same server process receive `assistant-reset` snapshots that replay both accumulated streams, and an overflowed slow subscriber is deterministically reset to the current accumulated text before delivery continues; completion also sends reset snapshots and closes the run channel. The browser replaces partial text with reset content and suppresses partial display on an unrecoverable sequence gap or malformed event until a reset arrives. Authoritative `conversation-state` and `assistant-reset` frames carry process-local, strictly monotonic baseline IDs formatted `v1.<processEpochGuidN>.<counterDecimal>`; ordinary `assistant-delta` frames do not carry IDs. These IDs are version/baseline markers, not replay cursors: every connection and reconnect reads a fresh authoritative snapshot and current active-stream reset state, and any `Last-Event-ID` value is ignored rather than looked up or replayed. The current runtime assumes one server process: there is no cross-instance durable-invalidation or transient-delta signaling, so running multiple server processes can leave a client connected to another process stale until it reconnects and reads a new authoritative snapshot. A run or tool row left `running` across server interruption is failed on startup, and a partial unique index permits only one queued/running run per conversation. Message and atomic-turn creation transactions lock the owned conversation row, so they are serialized. Sending a turn atomically inserts one user message and one queued run; a conflict rolls back both. Standalone message creation remains available for manual history workflows, but new assistant work starts only through an atomic turn.

The provider registry stores records for installed provider plugins. Harness Core owns neutral transcript, tool, run, admission, persistence, continuation, and retry semantics; plugins advertise optional capabilities and translate those semantics to their provider. Settings obtains plugin descriptors from the server, so configuration fields, health actions, and eligible chat/compaction/curation/embedding defaults follow capabilities instead of provider-name checks. llama.cpp, vLLM, and Codex are compiled-in plugins; runtime assembly loading is not required. Chat permits switching among enabled records only while no local turn is queued and no run is queued/running; server `404`/`409` conflicts remain visible. Clearing the explicit compaction default restores chat-default fallback; clearing the explicit memory-curator default restores compaction-then-chat fallback. This slice deliberately has no PTY, arbitrary user tool registry, provider retries, sharing/RBAC, generalized deletion, or external origins. Approval frameworks, a Harness SSH subsystem, and general VM/container orchestration inside Harness remain product non-goals. Native `exec` is the primitive: the LLM may use SSH or other installed tools through the workspace-confined process, while operators add any required network or stronger workload isolation around the deployment. The UI keeps its initial REST reads, then opens one native `EventSource` for the selected conversation and closes it immediately on selection change or unmount. It renders durable tool executions inline with their run-linked messages and does not poll run or tool REST endpoints.

Provider capability semantics are split deliberately: deferred-batch versus inline-callback tool execution is independent from native continuation. Declared plugin flags describe structural support, while `GET /api/providers/{providerId}/capabilities` reports which safe read-only checks were verified, unavailable, or left unverified at runtime. Provider switching, explicit model selection, and turn admission all enforce installed/enabled chat eligibility. Compaction and memory curation both require exact prompt metrics plus neutral text completion; Core performs their context admission rather than relying on provider-specific heuristics. Interactive authentication is discovered and invoked through provider-plugin capability routes rather than a Core provider-name branch. Descriptor-defined provider configuration is non-secret because it is published and copied into immutable run snapshots; credentials must remain behind provider-managed authentication or deployment-side secure references.

## API

JSON properties use camel case. Every non-2xx `/api` response is JSON with a non-empty `error` string. Agent/conversation/message creates return `201`; atomic turn creation returns `202`; lists/reads and agent/conversation updates return `200`; invalid or malformed JSON bodies return `400 {"error":"..."}`; unsupported request media types return `415 {"error":"..."}`; turns and messages attempted during active runs return `409 {"error":"..."}`; missing or not-owned resources return a generic `404 {"error":"..."}` without ownership detail. Framework-generated routing/binding errors and unexpected failures before a response use the same envelope; unexpected exceptions are logged server-side without exposing details. Readiness failures retain `status` and `database` alongside `error`.

| Method and path | Request | Response |
| --- | --- | --- |
| `GET /api/me` | — | `{ id, displayName }` |
| `GET /api/provider/status` | — | `{ provider, model, status, contextMaximum, contextCapabilityStatus, compatibilityStatus, reservedCompletionTokens, exactPromptCountingStatus: "not_probed" }`; context maximum is nullable and never inferred from training context; status reads do not run exact-count requests |
| `GET /api/settings` | — | separate durable singleton `{ reservedCompletionTokens, revision }`; the configured reserved context headroom seeds the first row only and is not part of provider records |
| `PUT /api/settings` | `{ reservedCompletionTokens, expectedRevision }` | atomically updates reserved context headroom for new provider calls; validates 1–131072 and, when available, less than live context; stale revisions return `409` |
| `GET /api/providers` | — | ordered owned `[{ id, ownerUserId, name, type, baseUrl, model, requestTimeoutSeconds, enabled, displayOrder, embeddingDimensions, configuration, isDefaultChat, isDefaultCompaction, isDefaultMemoryCurator, isDefaultEmbedding }]`; typed transport fields remain compatibility projections of plugin-defined `configuration` |
| `GET /api/provider-plugins` | — | installed runtime-plugin descriptors `[{ type, displayName, capabilities, configurationFields, capabilityNames, supportedPurposes }]`; drives provider configuration and workflow eligibility without a duplicated browser-side provider table |
| `POST /api/providers` | `{ name, type, model, requestTimeoutSeconds, enabled, displayOrder, configuration }` | created provider for an installed plugin; normalizes its descriptor-defined configuration and clamps insertion order; legacy `baseUrl`/`embeddingDimensions` inputs remain accepted; invalid fields return `400` |
| `PUT /api/providers/{providerId}` | same full body as create | replaces editable fields and moves the provider; `204`, `404` when absent/not owned, or `409` when disabling a current default |
| `DELETE /api/providers/{providerId}` | — | `204`; `409` while referenced by either default, a conversation, a run snapshot, or a compaction snapshot; missing/not owned is `404` |
| `PUT /api/providers/reorder` | `{ providerIds }` | `204` when the unique IDs are the owner's complete provider set; malformed/duplicate/incomplete sets return `400`, and any absent/not-owned ID returns `404` |
| `PUT /api/providers/default-chat/{providerId}` | empty | selects an enabled owned chat default; `204`, `404` when absent/not owned, or `409` when disabled |
| `PUT /api/providers/default-compaction/{providerId}` | empty | selects an enabled owned explicit compaction default with the same statuses |
| `DELETE /api/providers/default-compaction` | — | clears the explicit compaction default (`204`), causing compaction primitives to fall back to the chat default |
| `PUT /api/providers/default-memory-curator/{providerId}` | empty | selects an enabled owned explicit memory-curator default with the same statuses |
| `DELETE /api/providers/default-memory-curator` | — | clears the explicit memory-curator default (`204`), causing curation to fall back to compaction, then chat |
| `PUT /api/providers/default-embedding/{providerId}` | empty | selects an enabled owned embedding default that declares exact embedding dimensions |
| `GET /api/providers/{providerId}/status` | — | `{ providerId, status, metadata }`, where metadata is nullable and, when the plugin advertises prompt metrics, contains `{ capability: { status, contextMaximum }, compatibility: { status, detail } }`; missing/not owned is `404` |
| `GET /api/providers/{providerId}/authentication` | — | `{ authenticated, accountType, displayIdentifier, planType }` for providers advertising authentication; missing/not owned is `404`, unsupported or unavailable capability is `503` |
| `GET /api/providers/{providerId}/capabilities` | — | numeric declared/verified/unavailable/unverified flags plus corresponding `*CapabilityNames` arrays and notes; generation and embedding are never probed merely to claim availability |
| `GET /api/provider-plugins/{providerType}/authentication` | — | capability-driven plugin authentication status; authenticated reads reconcile managed provider records |
| `POST /api/provider-plugins/{providerType}/authentication/login` | — | starts the plugin's interactive authentication flow and returns its bounded browser challenge |
| `GET /api/provider-plugins/{providerType}/authentication/login/{loginId}` | `waitSeconds?` | polls an opaque authentication session for up to 25 seconds |
| `GET /api/agents` | — | owned `[{ id, ownerUserId, name, systemPrompt }]`, ordered by name then ID |
| `POST /api/agents` | `{ name, systemPrompt }` | created agent; name is trimmed, 1–100 chars; system prompt is required and 0–10,000 chars |
| `PUT /api/agents/{agentId}` | `{ name, systemPrompt }` | fully replaces the owned agent's editable fields using the same validation as create |
| `DELETE /api/agents/{agentId}` | — | deletes an owned agent and all cascaded history; `204`, or `409` if any conversation has a queued/running run |
| `GET /api/agents/{agentId}/conversations` | — | owned conversations, ordered by title then ID |
| `POST /api/agents/{agentId}/conversations` | `{ title }` | created `{ id, ownerUserId, agentId, title, providerId, providerName }` using the current chat default; title is trimmed, 1–200 chars |
| `PUT /api/conversations/{conversationId}` | `{ title }` | replaces the owned conversation title using create validation; identity, agent, provider selection, and history are unchanged |
| `PUT /api/conversations/{conversationId}/provider/{providerId}` | empty | switches to an enabled owned provider (`204`); missing conversation/provider or not-owned resources return `404`; disabled providers or queued/running conversation work return `409` |
| `DELETE /api/conversations/{conversationId}` | — | deletes an owned conversation and cascaded history; `204`, or `409` while a run is queued/running |
| `GET /api/conversations/{conversationId}/messages` | — | ordered `[{ id, conversationId, runId, runSequence, role, content, createdAt }]`; run linkage and sequence place generated transcript items durably |
| `GET /api/conversations/{conversationId}/compactions` | — | latest 50 durable lifecycle records with exact cutoff, provider snapshot, pre-compaction usage and unit, timestamps, active status, and successful archive/recent summaries |
| `POST /api/conversations/{conversationId}/messages` | `{ content }` | created `user` message; non-whitespace, at most 20,000 chars; `409` while a run is queued/running |
| `POST /api/conversations/{conversationId}/context-estimate` | `{ candidateMessage?: string | null }` | exact next-request estimate for the owned conversation; candidate uses the same 1–20,000 validation when present; returns `{ contextMaximum, promptTokens, currentPromptTokens, candidateMessageTokens, availableTokens }` or bounded `503` when live metadata/counting is unavailable |
| `POST /api/conversations/{conversationId}/turns` | `{ content, requestId? }` | atomically created `{ message, run }` with a queued run and immutable provider snapshot; a bounded request ID is idempotent per conversation for identical content and conflicts on different content; `202`, `409` while a different run is queued/running or selection is disabled, and `404` when the selection is missing |
| `GET /api/conversations/{conversationId}/events` | — | owned `text/event-stream`; `conversation-state` snapshots described below; missing/not-owned is `404` before streaming |
| `GET /api/conversations/{conversationId}/runs` | — | ordered owned run records |
| `GET /api/conversations/{conversationId}/tool-executions` | — | ordered owned tool audit rows for the full REST transcript |
| `GET /api/runs/{runId}` | — | owned run record with timestamps and bounded failure text |
| `POST /api/runs/{runId}/cancel` | empty | terminal `cancelled` run; `409` if already terminal |
| `GET /api/runs/{runId}/tool-executions` | — | ordered owned tool audit rows, including command, status, bounded stdout/stderr/error, exit code, and timestamps |

The SSE endpoint emits `event: conversation-state` frames containing `{ conversationId, messages, reasoningMessages, runs, toolExecutions, execJobs }`. Frames are bounded durable PostgreSQL snapshots ordered by message/run creation timestamp then ID and by each run's durable transcript sequence then ID. Each authoritative snapshot and transient `assistant-reset` baseline has an `id: v1.<processEpochGuidN>.<counterDecimal>` line allocated monotonically and concurrency-safely for that server process; the epoch changes on process restart. These IDs are baseline/version markers only, not durable replay cursors or event-journal offsets. A new connection or native `EventSource` reconnect always receives a fresh snapshot and any current active-stream reset baseline regardless of an absent, current, stale, or unknown `Last-Event-ID`; the server does not perform resume lookup or suppress those frames. REST remains the full initial-history authority. The stream subscribes to its process-local broadcaster before reading its initial PostgreSQL snapshot in a repeatable-read transaction, so the first frame plus any queued post-commit invalidation closes the REST/subscription race and can provide bounded fallback/live state if REST fails; the UI keeps a visible incomplete-history warning in that fallback case. Durable writes publish bounded, coalesced invalidations only after commit, and each open stream reloads authoritative PostgreSQL state only when it receives one of those invalidations; unchanged serialized state is not re-emitted. Snapshots include at most the latest 50 messages and latest 100 runs plus every durable tool execution for those included runs, reject a serialized snapshot above 16 MiB, and do not hold a database connection for the stream lifetime. A comment heartbeat is sent after 15 quiet seconds without polling PostgreSQL. This is process-local invalidation and bounded server-side reconciliation, not browser polling, periodic database polling, LISTEN/NOTIFY, or an event journal. During an active owned run the stream also forwards bounded transient assistant/reasoning deltas, deterministic reset/replay frames, `tool-call-started` activity, and provider-neutral input-processing progress. A tool-start frame contains only the provider call ID and provider-neutral tool name, appears as soon as a provider exposes valid call metadata, and is replaced in the UI by the matching authoritative `toolExecutions` row; arguments and results come only from durable state. Transient frames are never inserted into `messages`, and ordinary deltas, tool-start activity, and progress are deliberately un-IDed. NGINX buffering and caching are disabled for `/api/` so frames are flushed promptly.

The chat UI shows a temporary `Assistant working…` bubble from run admission until provider output or a tool bubble takes over. Harness does not infer prefill state, calculate request latency, or poll provider diagnostics. The llama.cpp adapter opts into its streamed `prompt_progress` extension and translates reported values into the neutral progress contract; the vLLM adapter has no live progress because `--enable-per-request-metrics` reports timing only on the final usage chunk. Provider-reported final llama.cpp `timings` and vLLM `metrics` are normalized, bounded, stored on the run with latest-provider-call semantics, and shown after the composer context status. Providers that report no telemetry retain the same generic activity bubble and no fabricated statistics.

Prompt caching is a provider-neutral chat capability and Core always requests prefix reuse. Core constructs the cache-friendly shape once: the stable agent instruction is first, the immutable ordered Harness tool catalog is advertised unchanged, durable messages and structured tool call/results retain exact order, and new turns append at the end. Tool-pair compaction necessarily changes the history at the first summarized pair, but it does not move or rewrite the stable instruction/tool contract. Persisting that rewrite atomically invalidates any native provider continuation so the next turn rebuilds from Core's canonical summarized transcript. Cache state is an optimization rather than durable Harness state; a provider restart, eviction, model/configuration/tool change, or changed historical prefix can produce a legitimate cold prefill.

- llama.cpp receives its native `cache_prompt: true` extension on streaming chat and non-streaming compaction/curation requests. Keep server prompt caching enabled (`--cache-prompt`, currently the server default); automatic slot selection then reuses the longest available matching prefix without Harness pinning conversations to a finite slot.
- vLLM owns Automatic Prefix Caching in the engine, so Harness intentionally sends no invented OpenAI request flag. Run vLLM with APC enabled (`--enable-prefix-caching`; vLLM 0.27.1 enables it by default) and use `--enable-prompt-tokens-details` when cached-token counts should appear in responses. Harness translates vLLM's `cached_tokens` and `created_cache_tokens` fields into the neutral cache-read/cache-write contract. `--enable-per-request-metrics` remains independently useful for final timing metrics. Harness is currently a trusted single-user deployment, so it omits vLLM `cache_salt` to maximize reuse; a future multi-tenant deployment must add a secret random tenant-scoped salt before sharing a backend.
- Codex app-server owns the Responses request and its cache controls. Harness maximizes reuse by retaining one authenticated app-server process, resuming the exact persisted native conversation thread, keeping model/developer instructions/dynamic tools/configuration stable, and sending only the new user item on resumed turns. Identified ChatGPT account scopes remain stable across normal Harness/app-server restarts, allowing `thread/resume` to retain the same Codex session and cache key; authentication modes that expose no durable account identifier remain conservatively process-scoped so an opaque credential change cannot attach another credential's thread. In the pinned Codex 0.149.0 runtime, Codex supplies one stable session-scoped Responses `prompt_cache_key` and reuses it for compaction. The app-server thread/turn protocol does not expose Responses prompt-cache mode, TTL, key, or breakpoint controls, so Harness does not fabricate them.

Run usage stores provider-reported prompt, completion, cache-read, and cache-write tokens. llama.cpp cache reads fall back to its exact `timings.cache_n` when OpenAI usage details are absent; vLLM uses `prompt_tokens_details.cached_tokens` and `created_cache_tokens` when enabled; Codex accumulates the app-server's per-response `thread/tokenUsage/updated` values across every model response in one Harness turn. The UI reports cache reads and writes only when the provider supplied them.

The implementation is anchored to the upstream [llama.cpp server contract](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md), [vLLM 0.27.1 APC guide](https://docs.vllm.ai/en/v0.27.1/features/automatic_prefix_caching/), [vLLM cache-isolation guidance](https://docs.vllm.ai/en/latest/usage/security/), [OpenAI prompt-caching guide](https://developers.openai.com/api/docs/guides/prompt-caching), and [Codex app-server protocol](https://learn.chatgpt.com/docs/app-server). Re-check those versioned contracts when upgrading a provider; Harness must not guess at unadvertised cache controls or telemetry fields.

Health endpoints are `GET /api/health/live` and `GET /api/health/ready`. Legacy `GET /api/provider/status` resolves the owner's current default chat provider; the per-provider status route resolves the requested owned record. Status performs three short, cancellation-aware metadata/readiness calls beneath that provider's base URL: `/health` for reachability plus concurrent `/props` and `/v1/models` reads for runtime `n_ctx`. It does not call `/apply-template` or `/tokenize`; exact counting is honestly reported as `not_probed` until an estimate invokes it. Matching metadata is corroborated; one valid metadata source may supply a fallback; disagreement is reported as `inconsistent`; only the selected provider's exact model ID is used and `n_ctx_train` is never used as the runtime maximum. Provider URL, templates, slots, and response/error bodies are not exposed. This remains informational and does not affect PostgreSQL readiness or create a run.

Conversation estimates load the conversation-selected provider, selected agent system prompt, all durable text messages, and completed durable tool call/result pairs. They use the same typed Harness transcript projection as generation before the HTTP adapter translates it for `/apply-template` and `/tokenize` with `add_special: true`. Current-only estimates perform one exact count; candidate estimates perform current and candidate-inclusive counts. Those count calls are the exact-count availability test, without a separate pre-probe. `candidateMessageTokens` is the inclusive-minus-current prompt delta, so it intentionally includes template-boundary effects. `availableTokens` is only raw `max(0, contextMaximum - promptTokens)` capacity.

The compaction service resolves the owner's explicit default compaction provider or falls back to the default chat provider, then routes metadata discovery, exact counting, and non-streaming no-tools completion through that provider type's adapter. llama.cpp uses `/props`, `/v1/models`, `/apply-template`, and `/tokenize`; vLLM uses its OpenAI-compatible model metadata and tokenization surfaces. Health checks remain a separate explicit capability and are not redundantly invoked during admission or compaction. Tool-pair maintenance starts at 70% occupancy, counts with the claimed run's immutable provider snapshot, protects one recent token suffix, and attempts the largest eligible pairs until projected occupancy falls below the trigger, with a four-attempt bound per run. Each prompt contains one plain-labeled copy of the arguments and result (with fixed delimiters escaped) and defaults to a 1,024-token summary request with a 4,096-token effective ceiling. Source fields remain delimited untrusted data beneath a fixed instruction contract. A plain-text summary is stored only when its measured projection is at least 10% smaller; legacy JSON envelopes are decoded during projection, and provider errors do not include source or response bodies.

The web composer shows the durable conversation's exact prompt occupancy below the message field. When a draft has an exact candidate estimate, that candidate message's exact token delta also appears in the `New user message (N tokens)` label; the occupancy display remains current-only rather than silently including the unsent draft. It debounces draft changes and remains sendable when provider metadata/counting is unavailable. Estimation is paused while local unsent turns are queued because those turns are not durable provider context; it refreshes after the queue drains. It is not an output-safe budget and does not reserve output tokens or compact context.

Same-tab composer recovery also shows a compact, content-free “Unsent work” navigator for drafts and queued turns in other conversations, including failed or delivery-unknown queue heads. It retains bounded agent/conversation labels only while that conversation has a nonblank draft or nonempty queue, reconciles those labels with loaded resources, and requires a count-only permanent-deletion confirmation before removing an unresolved target. Successful conversation deletion clears that conversation's local draft, queue, and label; successful agent deletion clears the same state for every conversation safely associated through loaded or retained metadata, after its confirmation reports the affected local counts. Recovery is `sessionStorage`-local to one tab and never dispatches background conversations. Each queued turn sends its persisted stable queue ID as the server `requestId`, so an interrupted ambiguous dispatch can safely retry the same content and receive the original result; changing the queued payload under that ID is rejected. If browser storage cannot be read or written, composing and sending remain available, but the UI warns that reload recovery is unavailable and to keep the tab open; a later successful write clears the warning.

Whole-conversation maintenance follows tool-pair maintenance and plans only across complete ordinary turns and complete runs, never the active run. Core owns two provider-neutral summary slots ahead of the remaining verbatim suffix: a bounded archive of older summaries and a larger recent summary. On each later compaction, the previous archive and recent slots are rolled into a new archive, while only the newly selected verbatim prefix becomes the new recent slot; prior slots are reference-only in that request. Both prompts are plain text, preflighted against the designated compaction provider's exact capacity, and bounded by durable character targets from Settings. A model may spill up to 15% beyond a target before Core trims the result, and a hard generation or validation failure receives one retry. Harness records `pending` before completion work and publishes both slots and the cutoff atomically only after every required request succeeds, simultaneously invalidating native continuation. Exact-count providers report tokens; native-continuation providers without a tokenizer report explicitly labeled UTF-8 transcript pressure rather than invented token counts. Both modes protect a recent suffix and preserve every verbatim row for display and audit; unlike tool-pair maintenance, whole-conversation publication does not add a second post-generation savings gate or remeasure the complete resulting prompt. The `conversation-state` SSE snapshot includes the latest 50 `compactions`. While work is pending the chat displays pre-compaction usage; completion adds duration and the normal context estimate refreshes afterward. A separate expandable marker at the exact durable cutoff exposes both generated slots and distinguishes summarized older history from verbatim newer history.

Whole-conversation and tool-pair compaction can change the reusable historical prefix, but neither moves or rewrites the stable instruction/tool contract. A successful rewrite clears native continuation only after publication, so the next turn rebuilds from Core's canonical archive summary, recent summary, and verbatim suffix. Failed summaries retain the existing context and continuation.

## Configuration

Required server settings use normal ASP.NET Core configuration keys:

| Key | Compose environment override | Meaning |
| --- | --- | --- |
| `ConnectionStrings:Postgres` | fixed to the Compose PostgreSQL service | PostgreSQL connection string |
| `TrustedLan:IdentityKey` | `HARNESS_TRUSTED_LAN_IDENTITY_KEY` | stable trusted-LAN identity key |
| `TrustedLan:DisplayName` | `HARNESS_TRUSTED_LAN_DISPLAY_NAME` | current display name for that identity |
| `RunWorker:MaxConcurrency` | `HARNESS_RUN_WORKER_MAX_CONCURRENCY` | concurrent conversation-run workers, integer 1–64 (default 4); the database still enforces one active run per conversation |
| `LlamaCpp:BaseUrl` | `HARNESS_LLAMACPP_BASE_URL` | one-time default-chat registry import: absolute HTTP(S) base URL; a trailing slash is normalized; no query/fragment/user info |
| `LlamaCpp:Model` | `HARNESS_LLAMACPP_MODEL` | one-time default-chat registry import model |
| `LlamaCpp:RequestTimeoutSeconds` | `HARNESS_LLAMACPP_TIMEOUT_SECONDS` | one-time default-chat registry import inactivity timeout, integer 1–600 |
| `LlamaCpp:ReservedCompletionTokens` | `HARNESS_LLAMACPP_RESERVED_COMPLETION_TOKENS` | initial durable reserved context headroom, integer 1–131072 (default 4096); later Settings saves persist in PostgreSQL |
| `Compaction:BaseUrl` | `HARNESS_COMPACTION_BASE_URL` | optional one-time compaction-default import; absent/equivalent settings reuse chat, while a distinct endpoint/model/timeout creates a second record |
| `Compaction:Model` | `HARNESS_COMPACTION_MODEL` | optional one-time compaction-default import model |
| `Compaction:RequestTimeoutSeconds` | `HARNESS_COMPACTION_TIMEOUT_SECONDS` | optional one-time compaction-default import timeout, integer 1–600 |
| `Compaction:TriggerPercentage` | `HARNESS_COMPACTION_TRIGGER_PERCENTAGE` | tool-pair and whole-conversation maintenance trigger, integer 1–100 (default 70) |
| `Compaction:ProtectedSuffixTokens` | `HARNESS_COMPACTION_PROTECTED_SUFFIX_TOKENS` | recent transcript suffix protected from tool-pair and whole-conversation summarization, capped at 25% of live measured capacity, integer 1–1048576 (default 32768) |
| `Compaction:ReservedCompletionTokens` | `HARNESS_COMPACTION_RESERVED_COMPLETION_TOKENS` | summary output bound, integer 1–131072 (default 1024); effective requests are capped at 4096 for upgrade compatibility |
| `Compaction:ArchiveSummaryTargetCharacters` | `HARNESS_COMPACTION_ARCHIVE_SUMMARY_TARGET_CHARACTERS` | initial durable archive-summary target, integer 512–32768 (default 4096); later Settings saves persist in PostgreSQL |
| `Compaction:RecentSummaryTargetCharacters` | `HARNESS_COMPACTION_RECENT_SUMMARY_TARGET_CHARACTERS` | initial durable recent-summary target, integer 512–32768 and not smaller than the archive target (default 8192); later Settings saves persist in PostgreSQL |
| `Embeddings:BaseUrl` | `HARNESS_EMBEDDINGS_BASE_URL` | OpenAI-compatible embeddings endpoint base URL |
| `Embeddings:Model` | `HARNESS_EMBEDDINGS_MODEL` | embedding model identifier stored with each vector |
| `Embeddings:Dimensions` | `HARNESS_EMBEDDINGS_DIMENSIONS` | exact model output dimensions, integer 1–4096 |
| `Embeddings:RequestTimeoutSeconds` | `HARNESS_EMBEDDINGS_TIMEOUT_SECONDS` | embedding request timeout, integer 1–600 |
| `Workspaces:RootPath` | fixed to `/var/lib/harness/workspaces` in Compose | required absolute, non-filesystem-root directory; an operator-configured root symlink is accepted, but UUID-derived agent directories may not be symlinks |

`Embeddings:*` bootstraps the initial owner-scoped embedding provider/default. After bootstrap, runtime indexing and search resolve the current default from the provider registry on every operation; Settings edits and default changes therefore take effect without restarting the server.

Harness exposes strict `memory_search`, `memory_get`, and queued `memory_write` model tools. `memory_search` defaults to 4 results and permits at most 12, returning curated Memory Wiki matches first and then filling the remaining limit from asynchronously embedded durable user/assistant messages. `memory_get` accepts case-insensitive typed `wiki:<uuid>` or `message:<uuid>` input without leading or trailing whitespace; parsed and returned IDs are canonical lowercase. `memory_write` accepts 1–32,768 trimmed characters and queues content for curation. Every operation is scoped in SQL by the server-derived owner and selected agent. Reasoning, tool records, and compaction summaries are never embedded. Message search combines semantic similarity, bounded keyword overlap, and mild recency while suppressing exact duplicates and conversation monopolies. Stored content hashes and embedding provider/model/dimension/index-version metadata cause stale rows to be regenerated by the background worker. PostgreSQL must already have the `vector` extension installed by a privileged database migration; the application role does not attempt extension installation.

`memory_write` normalizes candidate content, deduplicates exact content, and queues it without synchronously changing the Wiki. The curator recovers available work at startup and sweeps every 15 minutes, claiming lease-safe batches for one owner and agent. It accepts only strict bounded output, requires optimistic existing-page ID/version checks, and applies page changes and completes the queue batch atomically. Retry and terminal-failure transitions apply coherently to the whole leased batch. Provider selection uses the explicit memory-curator default, then the compaction default, then the chat default.

The web Memory Wiki remains a separate read-only curated Markdown surface with stable normalized paths. It lists, searches, and renders only the selected agent's server-scoped pages through the sanitized message renderer, clearing stale page state when the agent changes. There is no model-facing direct Wiki upsert/delete tool, generic CMS, or approval layer. Browser research through deployment-provided `exec` remains separate and is never ingested automatically; useful findings enter the Wiki only through queued `memory_write` curation.

The concrete endpoint must accept OpenAI-compatible `POST /v1/chat/completions`, strict function-tool definitions, assistant `tool_calls`, and follow-up `tool` messages, and return OpenAI-compatible `text/event-stream` chunks terminated by `[DONE]`. Harness requests `stream_options.include_usage: true`. Validated nonnegative usage from each fully parsed provider call is accumulated with checked arithmetic and saved on the run. Totals remain null if a completed call omits usage; if a later call fails, complete totals from prior calls remain available. These totals are provider work, not context occupancy, composer estimates, cost, or per-tool allocation. The UI shows the run's whole provider prompt usage as `N TOKENS IN` immediately beside the atomic-turn `USER` label and its completion usage as `N TOKENS OUT` immediately beside the generated `ASSISTANT` label; unknown or unlinked usage shows no number. In Compose, a provider on the Docker host can use `http://host.docker.internal:8081/` (the default).

## Run with Docker Compose

Requirements: Docker with Compose and a reachable llama.cpp-compatible endpoint.

```bash
HARNESS_LLAMACPP_BASE_URL='http://host.docker.internal:8081/' \
HARNESS_LLAMACPP_MODEL='local-model' \
  docker compose up --build -d

curl --fail http://localhost:8080/api/health/live
curl --fail http://localhost:8080/api/health/ready
curl --fail http://localhost:8080/api/me
curl --fail http://localhost:8080/api/provider/status
```

Open <http://localhost:8080>. Compose defaults to port `8080`, identity key `local-user`, display name `Local User`, model `local-model`, and a 120-second provider inactivity timeout. PostgreSQL and per-agent workspaces use separate named volumes (`postgres-data`, `workspace-data`). Override user-facing defaults through the host environment:

```bash
HARNESS_PORT=8081 \
HARNESS_TRUSTED_LAN_IDENTITY_KEY='stable-secret-key' \
HARNESS_TRUSTED_LAN_DISPLAY_NAME='Workstation User' \
HARNESS_LLAMACPP_BASE_URL='http://host.docker.internal:18080/' \
HARNESS_LLAMACPP_MODEL='loaded-model' \
HARNESS_LLAMACPP_TIMEOUT_SECONDS=60 \
HARNESS_LLAMACPP_RESERVED_COMPLETION_TOKENS=4096 \
HARNESS_EMBEDDINGS_BASE_URL='http://host.docker.internal:18080/' \
HARNESS_EMBEDDINGS_MODEL='loaded-embedding-model' \
HARNESS_EMBEDDINGS_DIMENSIONS=768 \
HARNESS_EMBEDDINGS_TIMEOUT_SECONDS=60 \
  docker compose up --build -d
```

On first initialization of the Compose PostgreSQL volume, the read-only
`deploy/compose/postgres-init/001-vector.sql` bootstrap installs the bundled
`vector` extension idempotently. Existing volumes are not reinitialized. If an
older volume predates this file, stop the server and run the same idempotent SQL
through the PostgreSQL container's bootstrap role before starting it again:

```bash
docker compose stop server
docker compose exec postgres sh -ceu \
  'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --set=ON_ERROR_STOP=1 --command="CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;"'
docker compose start server
```

This migration uses the already-privileged Compose database bootstrap role; it
does not grant extension-management privileges to a separate application role.

Keep the identity key unchanged to retain the same user UUID. Changing only the display name updates that user. The identity key and owner UUID are server-controlled, never request fields.

For the current local Kubernetes deployment, see [`deploy/kubernetes/README.md`](deploy/kubernetes/README.md).

```bash
docker compose down                 # preserve PostgreSQL data
docker compose down --volumes       # intentionally discard this project's data
```

## Local build and verification

Requirements: .NET SDK 10 and Node.js 24/npm.

```bash
dotnet restore Harness.slnx
dotnet build Harness.slnx --no-restore
dotnet test Harness.slnx --no-build

cd web
npm ci
npm run build
cd ..

docker compose config --quiet
git diff --check
```

Without `HARNESS_TEST_POSTGRES`, the deterministic .NET suite runs and PostgreSQL/provider integration tests are reported as skipped. Run the full suite only against the isolated, disposable `harness_test` database. Tests must never target the application `harness` database or use its `harness-postgres-client` Secret.

With current `kubectl` access to the `data-services/harness-postgres-test-client` Secret, use the tracked helper so the connection string is decoded without being printed and `HARNESS_TEST_POSTGRES` exists only in the test process:

```bash
scripts/with-kubernetes-test-postgres dotnet test Harness.slnx --no-build
```

The helper builds its small Npgsql validator as needed, then fail-closes unless the Secret has all expected keys and both its `database` value and connection string select `harness_test`; it explicitly refuses `harness-postgres-client`. To use a differently named test Secret or namespace, set the non-secret `HARNESS_TEST_POSTGRES_SECRET` or `HARNESS_TEST_POSTGRES_NAMESPACE` override only for the helper invocation. Do not store the connection string in `.env`, shell startup files, shell history, or Git.

The deterministic suite covers exact-byte aggregate context-limit accounting, including multibyte UTF-8. The database-backed suite covers fresh bootstrap, stable identity, ownership isolation, API validation/order/conflicts, conversation-turn serialization (including a database-lock-barrier race), exact ordered provider request context and endpoint, aggregate-context rejection with zero provider calls and no assistant insertion, atomic success/failure persistence, interruption recovery, and an explicit isolated-schema v2-to-v3 upgrade that proves the old auto-named role check is replaced without losing an existing user message. Tests create unique users/schemas and delete only those records, but the configured database should still be disposable.

For local development, configure all required backend settings and run Vite separately:

```bash
ConnectionStrings__Postgres='Host=localhost;Port=5432;Database=harness;Username=harness;Password=secret' \
TrustedLan__IdentityKey='local-user' \
TrustedLan__DisplayName='Local User' \
LlamaCpp__BaseUrl='http://localhost:8081/' \
LlamaCpp__Model='local-model' \
LlamaCpp__RequestTimeoutSeconds=120 \
LlamaCpp__ReservedCompletionTokens=4096 \
Compaction__BaseUrl='http://localhost:8082/' \
Compaction__Model='summary-model' \
Compaction__RequestTimeoutSeconds=120 \
Compaction__TriggerPercentage=70 \
Compaction__ProtectedSuffixTokens=32768 \
Compaction__ReservedCompletionTokens=1024 \
Compaction__ArchiveSummaryTargetCharacters=4096 \
Compaction__RecentSummaryTargetCharacters=8192 \
Workspaces__RootPath='/tmp/harness-workspaces' \
  dotnet run --project src/Harness.Server --urls http://localhost:5080

cd web && npm run dev
```

## Key principles

- Keep the design deliberate, exact, and minimal.
- Add complexity only for a concrete current need.
- Keep one modular-monolith server and one web app.
- Keep PostgreSQL authoritative.
- Prefer trusted `exec` and deployment-provided capabilities over specialized Harness mechanisms.
- Defer abstractions and future mechanisms until a bounded slice requires them.

See [docs/architecture.md](docs/architecture.md) for the concise current architecture baseline and explicit present limitations.
