# Harness

Harness is a self-hosted AI harness with a web command-center UI for a trusted LAN. Once access to Harness is granted, the LLM is fully trusted: this is intentionally a YOLO, get-work-done harness rather than a security boundary around model actions.

## Current scope

This vertical slice provides:

- one configured trusted-LAN user backed by a stable internal UUID;
- private agents owned by that user (`name`, `systemPrompt`);
- durable conversations owned by that user and attached to one owned agent (`title`);
- durable ordered `user` and `assistant` messages;
- durable per-conversation runs with `queued`, `running`, `succeeded`, `failed`, and `cancelled` status;
- one concrete, streaming llama.cpp OpenAI-compatible provider/tool/provider loop with one native `exec` function tool;
- stable UUID-derived per-agent workspaces in a Compose-persisted volume;
- durable, ownership-scoped tool execution audit rows;
- a React command center with first-class Chat, Agents, and Settings views for runtime completion-reserve control, creating, selecting, and editing agents, creating/selecting/renaming/deleting conversations, sending atomic user turns, cancelling active runs, and showing actionable run status, per-message provider usage, messages, and live tool activity through REST plus ownership-scoped Server-Sent Events (SSE);
- liveness, PostgreSQL readiness, current-user status, configured llama.cpp model/reachability visibility, authoritative live context metadata, and exact provider-native prompt estimates; and
- NGINX static hosting/API proxying plus a three-service Docker Compose stack.

PostgreSQL is authoritative. Startup transactionally and idempotently creates or upgrades the `users`, `agents`, `conversations`, `messages`, `runs`, and `tool_executions` schema, then resolves the configured user before requests are accepted. The prior v2-to-v3 upgrade still preserves existing messages while widening the message-role constraint from `user` to `user`/`assistant`; this upgrade adds ownership-safe composite keys and the tool audit table without replacing existing rows. Every feature query filters with the cached user's internal ID. Owner IDs are never accepted from clients, and an absent or another user's resource is uniformly `404`.

A background worker claims the oldest queued run through PostgreSQL. It sends the selected agent's system prompt followed by all conversation messages in creation/ID order to exactly `${LlamaCpp:BaseUrl}/v1/chat/completions`, with the configured model, `stream: true`, and one strict function tool named `exec`. The tool schema accepts exactly one required, nonblank `command` string (maximum 8,192 characters). When llama.cpp returns valid assistant tool calls, Harness preserves any accompanying assistant text as an inline durable assistant part before the tool bubbles and sends that same text (or `null` when absent) back to the provider with the exact `tool_calls`, followed by one `role: "tool"` message per call. Truly terminal assistant content remains content-only and completes the run. The loop permits at most six provider calls and eight executions. Unknown tools, malformed/duplicate/missing IDs, invalid JSON or arguments, inconsistent finish reasons, empty terminal responses, and limit violations fail the run without inserting a final assistant message.

`exec` invokes `/bin/sh -c` in `<Workspaces:RootPath>/<agent UUID>`, creating that stable directory before execution. Commands have a fixed 30-second timeout, process-tree termination on timeout/cancellation, and independent 65,536-byte stdout/stderr capture bounds (a truncation marker is appended). Audit rows preserve provider call ID, command, status (`succeeded`, nonzero `failed`, `timed_out`, `malformed_arguments`, or `execution_failed`), output/error, exit code, and timestamps. Tool terminal state is persisted before provider continuation. **This is not a filesystem or process sandbox:** commands run with the backend process's environment, user, network access, mounted files, and permissions. Compose limits the normal backend user and gives it a dedicated persistent workspace volume, but the LLM is trusted to execute local code with everything that deployment exposes. Operators who need stronger isolation must sandbox the Harness container, host, or deployment itself.

The aggregate UTF-8 bytes of the initial system prompt plus durable message content are capped at exactly 1 MiB (1,048,576 bytes); roles and JSON framing are not counted. The bound is enforced while PostgreSQL rows are read. Context at or below it is preserved exactly; an over-limit run fails without calling llama.cpp or inserting an assistant message. Serialized provider requests are capped at 4 MiB, every provider response and tool follow-up payload at 1 MiB, assistant text at 20,000 characters, command text at 8,192 characters, stdout/stderr at 65,536 captured bytes each, and persisted errors at 1,000 characters. Successful final assistant insertion and run completion commit atomically. Provider/protocol failures store a bounded error and no new assistant message. Streaming responses are capped at 1,048,576 bytes total, 262,144 bytes per UTF-8 SSE line and per assembled `data` frame, 65,536 bytes of assembled UTF-8 arguments per tool call, and 20,000 UTF-16 characters of final assistant text; every bound is enforced while reading without `ReadLineAsync` or whole-response buffering. Chunks must contain exactly choice index 0, stable ordered tool-call indexes/IDs/types/names, one coherent `stop` or `tool_calls` finish reason, and terminal `[DONE]`. No retry or non-streaming fallback occurs.

Run cancellation is ownership-safe and process-local. `POST /api/runs/{runId}/cancel` atomically changes only queued/running work to terminal `cancelled`, sets `completedAt`, releases the active-run index, and returns the run; missing/not-owned is `404` and an already-terminal run is `409`. Queued work can no longer be claimed. For running work, the endpoint signals the registered provider/exec cancellation token after the database commit; an active exec process group is terminated and its row becomes `execution_failed` with bounded cancellation text. Cancellation and successful completion race through conditional database updates, so exactly one terminal outcome wins and cancelled work cannot insert a later assistant message or continue to the provider.

Transient fan-out is process-local: at most eight subscribers attach to an active conversation run, each receives a bounded 32-event channel, and each text delta is at most 65,536 UTF-8 bytes. New/reconnecting subscribers and overflowed slow subscribers receive `assistant-reset`; completion also resets and closes the run channel. The browser discards partial text on reset, sequence gaps, reconnect, run/conversation change, malformed events, or a terminal durable snapshot. A reconnect may therefore lose partial text, while the next PostgreSQL snapshot reconciles the authoritative final message. Multi-instance transient fan-out is unsupported: clients must connect to the worker process producing that run or rely on durable reconciliation. A run or tool row left `running` across server interruption is failed on startup, and a partial unique index permits only one queued/running run per conversation. Message and atomic-turn creation transactions lock the owned conversation row, so they are serialized. Sending a turn atomically inserts one user message and one queued run; a conflict rolls back both. Standalone message creation remains available for manual history workflows, but new assistant work starts only through an atomic turn.

This slice deliberately has no tools beyond `exec`, PTY, background-process API, arbitrary tool registry, provider retries, generalized provider/plugin abstraction, sharing/RBAC, generalized deletion, pagination, metadata, or external origins. Approval frameworks, a Harness SSH subsystem, and stronger in-Harness execution sandboxing are permanent product non-goals, not deferred work. Native `exec` is the primitive: the LLM may use SSH or other host/container tools through `exec` when the deployment provides them, and operators place any required isolation around the Harness deployment. The UI keeps its initial REST reads, then opens one native `EventSource` for the selected conversation and closes it immediately on selection change or unmount. It renders durable tool executions inline with their run-linked messages and does not poll run or tool REST endpoints.

## API

JSON properties use camel case. Agent/conversation/message creates return `201`; atomic turn creation returns `202`; lists/reads and agent/conversation updates return `200`; invalid bodies return `400 {"error":"..."}`; turns and messages attempted during active runs return `409 {"error":"..."}`; missing or not-owned resources return `404` without ownership detail.

| Method and path | Request | Response |
| --- | --- | --- |
| `GET /api/me` | — | `{ id, displayName }` |
| `GET /api/provider/status` | — | `{ provider: "llama.cpp", model, status, contextMaximum, contextCapabilityStatus, compatibilityStatus, reservedCompletionTokens, exactPromptCountingStatus: "not_probed" }`; context maximum is nullable and never inferred from training context; status reads do not run exact-count requests |
| `GET /api/settings` | — | durable singleton `{ reservedCompletionTokens, revision }`; the configured reserve seeds the first row only |
| `PUT /api/settings` | `{ reservedCompletionTokens, expectedRevision }` | atomically updates the reserve for new provider calls; validates 1–131072 and, when available, less than live context; stale revisions return `409` |
| `GET /api/agents` | — | owned `[{ id, ownerUserId, name, systemPrompt }]`, ordered by name then ID |
| `POST /api/agents` | `{ name, systemPrompt }` | created agent; name is trimmed, 1–100 chars; system prompt is required and 0–10,000 chars |
| `PUT /api/agents/{agentId}` | `{ name, systemPrompt }` | fully replaces the owned agent's editable fields using the same validation as create |
| `DELETE /api/agents/{agentId}` | — | deletes an owned agent and all cascaded history; `204`, or `409` if any conversation has a queued/running run |
| `GET /api/agents/{agentId}/conversations` | — | owned conversations, ordered by title then ID |
| `POST /api/agents/{agentId}/conversations` | `{ title }` | created conversation; title is trimmed, 1–200 chars |
| `PUT /api/conversations/{conversationId}` | `{ title }` | replaces the owned conversation title using create validation; identity, agent, and history are unchanged |
| `DELETE /api/conversations/{conversationId}` | — | deletes an owned conversation and cascaded history; `204`, or `409` while a run is queued/running |
| `GET /api/conversations/{conversationId}/messages` | — | ordered `[{ id, conversationId, runId, runSequence, role, content, createdAt }]`; run linkage and sequence place generated transcript items durably |
| `POST /api/conversations/{conversationId}/messages` | `{ content }` | created `user` message; non-whitespace, at most 20,000 chars; `409` while a run is queued/running |
| `POST /api/conversations/{conversationId}/context-estimate` | `{ candidateMessage?: string | null }` | exact next-request estimate for the owned conversation; candidate uses the same 1–20,000 validation when present; returns `{ contextMaximum, promptTokens, currentPromptTokens, candidateMessageTokens, availableTokens }` or bounded `503` when live metadata/counting is unavailable |
| `POST /api/conversations/{conversationId}/turns` | `{ content }` | atomically created `{ message, run }` with a queued run; `202`, or `409` while a run is queued/running |
| `GET /api/conversations/{conversationId}/events` | — | owned `text/event-stream`; `conversation-state` snapshots described below; missing/not-owned is `404` before streaming |
| `GET /api/conversations/{conversationId}/runs` | — | ordered owned run records |
| `GET /api/conversations/{conversationId}/tool-executions` | — | ordered owned tool audit rows for the full REST transcript |
| `GET /api/runs/{runId}` | — | owned run record with timestamps and bounded failure text |
| `POST /api/runs/{runId}/cancel` | empty | terminal `cancelled` run; `409` if already terminal |
| `GET /api/runs/{runId}/tool-executions` | — | ordered owned tool audit rows, including command, status, bounded stdout/stderr/error, exit code, and timestamps |

The SSE endpoint emits `event: conversation-state` frames containing `{ conversationId, messages, runs, toolExecutions }`. Frames are bounded durable PostgreSQL snapshots ordered by message/run creation timestamp then ID and by each run's durable transcript sequence then ID. REST remains the full initial-history authority; the first SSE frame closes the REST/subscription race and can provide bounded fallback/live state if REST fails, in which case the UI keeps a visible incomplete-history warning. Later frames are emitted only when serialized durable state changes. Each open stream reconciles PostgreSQL once per second with no long-held database connection, includes at most the latest 50 messages, latest 100 runs, and at most 8 tool executions for each included run, rejects a serialized snapshot above 16 MiB, and sends a comment heartbeat after 15 unchanged seconds. This is bounded server-side reconciliation, not browser polling, LISTEN/NOTIFY, or an event journal. During an active owned run it also forwards bounded, transient `assistant-delta` frames and deterministic `assistant-reset` reconciliation frames from an in-process broadcaster; these are never inserted into `messages`. NGINX buffering and caching are disabled for `/api/` so frames are flushed promptly.

Health endpoints are `GET /api/health/live` and `GET /api/health/ready`. Provider status performs three short, cancellation-aware metadata/readiness calls beneath the configured base URL: `/health` for reachability plus concurrent `/props` and `/v1/models` reads for runtime `n_ctx`. It does not call `/apply-template` or `/tokenize`; exact counting is honestly reported as `not_probed` until an estimate invokes it. Matching metadata is corroborated; one valid metadata source may supply a fallback; disagreement is reported as `inconsistent`; only the exact configured live model ID is selected and `n_ctx_train` is never used as the runtime maximum. Provider URL, templates, slots, and response/error bodies are not exposed. This remains informational and does not affect PostgreSQL readiness or create a run.

Conversation estimates load the selected agent system prompt and all durable messages in creation/ID order, fetch `/props` and `/v1/models` once and concurrently, then use the exact generation message/tool construction with llama.cpp `/apply-template` followed by `/tokenize` and `add_special: true`. Current-only estimates perform one exact count; candidate estimates perform current and candidate-inclusive counts. Those count calls are the exact-count availability test, without a separate pre-probe. `candidateMessageTokens` is the inclusive-minus-current prompt delta, so it intentionally includes template-boundary effects. `availableTokens` is only raw `max(0, contextMaximum - promptTokens)` capacity.

A separate concrete llama.cpp compaction-provider service is registered against independent `Compaction:*` settings. Its bounded primitives fail closed while probing `/health`, generation-template support from `/props`, and the exact configured model/runtime `n_ctx` plus completion capability from `/v1/models`; count the fixed no-tools summary prompt exactly through `/apply-template` then `/tokenize`; and make one non-streaming, no-tools `/v1/chat/completions` summary request with `ReservedCompletionTokens` as its output bound. Historical transcript text is JSON-escaped and delimited as untrusted data beneath a fixed instruction contract, and provider errors do not include source or response bodies. These are provider primitives only: the runtime context assembly and worker do not yet trigger, persist, publish, or consume summaries.

The web composer does not show the conversation's exact-context landscape below the message field. When a draft has an exact candidate estimate, only that candidate message's exact token delta appears in the `New user message (N tokens)` label; current or draft-inclusive prompt totals and raw capacity are not displayed. It debounces draft changes and remains sendable when llama.cpp metadata/counting is unavailable. Estimation is paused while local unsent turns are queued because those turns are not durable provider context; it refreshes after the queue drains. It is not an output-safe budget and does not reserve output tokens or compact context.

Same-tab composer recovery also shows a compact, content-free “Unsent work” navigator for drafts and queued turns in other conversations, including failed or delivery-unknown queue heads. It retains bounded agent/conversation labels only while that conversation has a nonblank draft or nonempty queue, reconciles those labels with loaded resources, and requires a count-only permanent-deletion confirmation before removing an unresolved target. Successful conversation deletion clears that conversation's local draft, queue, and label; successful agent deletion clears the same state for every conversation safely associated through loaded or retained metadata, after its confirmation reports the affected local counts. Recovery is `sessionStorage`-local to one tab, never dispatches background conversations, and has no server deduplication; an interrupted ambiguous dispatch still requires history review and explicit retry or discard in the selected conversation. If browser storage cannot be read or written, composing and sending remain available, but the UI warns that reload recovery is unavailable and to keep the tab open; a later successful write clears the warning.

## Configuration

Required server settings use normal ASP.NET Core configuration keys:

| Key | Compose environment override | Meaning |
| --- | --- | --- |
| `ConnectionStrings:Postgres` | fixed to the Compose PostgreSQL service | PostgreSQL connection string |
| `TrustedLan:IdentityKey` | `HARNESS_TRUSTED_LAN_IDENTITY_KEY` | stable trusted-LAN identity key |
| `TrustedLan:DisplayName` | `HARNESS_TRUSTED_LAN_DISPLAY_NAME` | current display name for that identity |
| `LlamaCpp:BaseUrl` | `HARNESS_LLAMACPP_BASE_URL` | absolute HTTP(S) base URL; a trailing slash is normalized; no query/fragment |
| `LlamaCpp:Model` | `HARNESS_LLAMACPP_MODEL` | model string sent to llama.cpp |
| `LlamaCpp:RequestTimeoutSeconds` | `HARNESS_LLAMACPP_TIMEOUT_SECONDS` | request timeout, integer 1–600 |
| `LlamaCpp:ReservedCompletionTokens` | `HARNESS_LLAMACPP_RESERVED_COMPLETION_TOKENS` | initial durable completion reserve, integer 1–131072 (default 4096); later Settings saves persist in PostgreSQL |
| `Compaction:BaseUrl` | `HARNESS_COMPACTION_BASE_URL` | independent absolute HTTP(S) base URL for the generation-capable llama.cpp compaction provider |
| `Compaction:Model` | `HARNESS_COMPACTION_MODEL` | exact compaction model ID corroborated against `/v1/models` and sent for summaries |
| `Compaction:RequestTimeoutSeconds` | `HARNESS_COMPACTION_TIMEOUT_SECONDS` | per-request compaction-provider timeout, integer 1–600 |
| `Compaction:TriggerPercentage` | `HARNESS_COMPACTION_TRIGGER_PERCENTAGE` | future runtime trigger setting, integer 1–100 (default 80); not wired yet |
| `Compaction:ProtectedSuffixTokens` | `HARNESS_COMPACTION_PROTECTED_SUFFIX_TOKENS` | future protected-suffix setting, integer 1–1048576 (default 32768); not wired yet |
| `Compaction:ReservedCompletionTokens` | `HARNESS_COMPACTION_RESERVED_COMPLETION_TOKENS` | summary output bound, integer 1–131072 and less than protected suffix (default 8192) |
| `Workspaces:RootPath` | fixed to `/var/lib/harness/workspaces` in Compose | required absolute, non-filesystem-root directory; symlinked paths are accepted and are not an isolation boundary |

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

Open <http://localhost:8080>. Compose defaults to port `8080`, identity key `local-user`, display name `Local User`, model `local-model`, and a 120-second provider timeout. PostgreSQL and per-agent workspaces use separate named volumes (`postgres-data`, `workspace-data`). Override user-facing defaults through the host environment:

```bash
HARNESS_PORT=8081 \
HARNESS_TRUSTED_LAN_IDENTITY_KEY='stable-secret-key' \
HARNESS_TRUSTED_LAN_DISPLAY_NAME='Workstation User' \
HARNESS_LLAMACPP_BASE_URL='http://host.docker.internal:18080/' \
HARNESS_LLAMACPP_MODEL='loaded-model' \
HARNESS_LLAMACPP_TIMEOUT_SECONDS=60 \
HARNESS_LLAMACPP_RESERVED_COMPLETION_TOKENS=4096 \
  docker compose up --build -d
```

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
Compaction__TriggerPercentage=80 \
Compaction__ProtectedSuffixTokens=32768 \
Compaction__ReservedCompletionTokens=8192 \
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
