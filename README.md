# Harness

Harness is a self-hosted AI harness with a web command-center UI for a trusted LAN.

## Current scope

This vertical slice provides:

- one configured trusted-LAN user backed by a stable internal UUID;
- private agents owned by that user (`name`, `systemPrompt`);
- durable conversations owned by that user and attached to one owned agent (`title`);
- durable ordered `user` and `assistant` messages;
- durable per-conversation runs with `queued`, `running`, `succeeded`, and `failed` status;
- one concrete, non-streaming llama.cpp OpenAI-compatible chat-completions call;
- a single-screen React command center for creating/selecting agents and conversations, posting messages, starting runs, and showing run/message results with bounded polling;
- liveness, PostgreSQL readiness, current-user status, and configured llama.cpp model/reachability visibility; and
- NGINX static hosting/API proxying plus a three-service Docker Compose stack.

PostgreSQL is authoritative. Startup transactionally and idempotently creates or upgrades the `users`, `agents`, `conversations`, `messages`, and `runs` schema, then resolves the configured user before requests are accepted. The v2-to-v3 upgrade preserves existing messages while widening the message-role constraint from `user` to `user`/`assistant`. Every feature query filters with the cached user's internal ID. Owner IDs are never accepted from clients, and an absent or another user's resource is uniformly `404`.

A background worker claims the oldest queued run through PostgreSQL. It sends the selected agent's system prompt followed by all conversation messages in creation/ID order to exactly `${LlamaCpp:BaseUrl}/v1/chat/completions`, with the configured model and `stream: false`. The aggregate UTF-8 bytes of the system-prompt content plus every durable message content are capped at exactly 1 MiB (1,048,576 bytes); roles and JSON framing are not counted. The bound is enforced while PostgreSQL rows are read. Context at or below it is preserved exactly, without truncation, dropping, summarization, or token counting; an over-limit run fails without calling llama.cpp or inserting an assistant message. Provider responses are separately capped at 1 MiB and assistant text at 20,000 characters. Successful assistant-message insertion and run completion commit atomically. Provider/parse/validation failures store a bounded error and no new assistant message. A run left `running` across server interruption is failed on startup, and a partial unique index permits only one queued/running run per conversation. User-message and run creation transactions lock the owned conversation row, so they are serialized; a user message is rejected while a run is queued or running.

This slice deliberately has **no** tools, tool calls, SSE, streaming/partial output, provider retries, run cancellation API, generalized provider/plugin abstraction, sharing/RBAC, deletion, pagination, metadata, or external origins. The UI polls one active run every two seconds for at most ten minutes and stops immediately when the conversation changes or the run completes.

## API

JSON properties use camel case. Agent/conversation/message creates return `201`; run creation returns `202`; lists/reads return `200`; invalid bodies return `400 {"error":"..."}`; duplicate active runs and messages attempted during active runs return `409 {"error":"..."}`; missing or not-owned resources return `404` without ownership detail.

| Method and path | Request | Response |
| --- | --- | --- |
| `GET /api/me` | — | `{ id, displayName }` |
| `GET /api/provider/status` | — | `{ provider: "llama.cpp", model, status: "reachable" | "unavailable" }` |
| `GET /api/agents` | — | owned `[{ id, ownerUserId, name, systemPrompt }]`, ordered by name then ID |
| `POST /api/agents` | `{ name, systemPrompt }` | created agent; name is trimmed, 1–100 chars; system prompt is required and 0–10,000 chars |
| `GET /api/agents/{agentId}/conversations` | — | owned conversations, ordered by title then ID |
| `POST /api/agents/{agentId}/conversations` | `{ title }` | created conversation; title is trimmed, 1–200 chars |
| `GET /api/conversations/{conversationId}/messages` | — | ordered `[{ id, conversationId, role, content, createdAt }]` |
| `POST /api/conversations/{conversationId}/messages` | `{ content }` | created `user` message; non-whitespace, at most 20,000 chars; `409` while a run is queued/running |
| `GET /api/conversations/{conversationId}/runs` | — | ordered owned run records |
| `POST /api/conversations/{conversationId}/runs` | `{}` | queued run, or `409` while that conversation already has queued/running work |
| `GET /api/runs/{runId}` | — | owned run record with timestamps and bounded failure text |

Health endpoints are `GET /api/health/live` and `GET /api/health/ready`. Provider status performs one short, cancellation-aware, non-generative `GET` to the llama.cpp `/health` path beneath the configured base URL. Only a 2xx response is `reachable`; timeout, network failure, and non-2xx responses are reported as `unavailable` without exposing the provider URL or response. This is informational and does not affect application/PostgreSQL readiness or create a run. Reachability is not proof that the configured model can successfully generate.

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

The concrete endpoint must accept OpenAI-compatible `POST /v1/chat/completions` and return textual `choices[0].message.content` JSON. In Compose, a provider on the Docker host can use `http://host.docker.internal:8081/` (the default).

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

Open <http://localhost:8080>. Compose defaults to port `8080`, identity key `local-user`, display name `Local User`, model `local-model`, and a 120-second provider timeout. Override all user-facing defaults through the host environment:

```bash
HARNESS_PORT=8081 \
HARNESS_TRUSTED_LAN_IDENTITY_KEY='stable-secret-key' \
HARNESS_TRUSTED_LAN_DISPLAY_NAME='Workstation User' \
HARNESS_LLAMACPP_BASE_URL='http://host.docker.internal:18080/' \
HARNESS_LLAMACPP_MODEL='loaded-model' \
HARNESS_LLAMACPP_TIMEOUT_SECONDS=60 \
  docker compose up --build -d
```

Keep the identity key unchanged to retain the same user UUID. Changing only the display name updates that user. The identity key and owner UUID are server-controlled, never request fields.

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

Without `HARNESS_TEST_POSTGRES`, the deterministic .NET suite runs and PostgreSQL/provider integration tests are reported as skipped. Run the full suite only against a disposable PostgreSQL database:

```bash
HARNESS_TEST_POSTGRES='Host=localhost;Port=5432;Database=harness_test;Username=harness;Password=secret' \
  dotnet test Harness.slnx --no-build
```

The deterministic suite covers exact-byte aggregate context-limit accounting, including multibyte UTF-8. The database-backed suite covers fresh bootstrap, stable identity, ownership isolation, API validation/order/conflicts, conversation-turn serialization (including a database-lock-barrier race), exact ordered provider request context and endpoint, aggregate-context rejection with zero provider calls and no assistant insertion, atomic success/failure persistence, interruption recovery, and an explicit isolated-schema v2-to-v3 upgrade that proves the old auto-named role check is replaced without losing an existing user message. Tests create unique users/schemas and delete only those records, but the configured database should still be disposable.

For local development, configure all required backend settings and run Vite separately:

```bash
ConnectionStrings__Postgres='Host=localhost;Port=5432;Database=harness;Username=harness;Password=secret' \
TrustedLan__IdentityKey='local-user' \
TrustedLan__DisplayName='Local User' \
LlamaCpp__BaseUrl='http://localhost:8081/' \
LlamaCpp__Model='local-model' \
LlamaCpp__RequestTimeoutSeconds=120 \
  dotnet run --project src/Harness.Server --urls http://localhost:5080

cd web && npm run dev
```

## Key principles

- Keep the design deliberate, exact, and minimal.
- Add complexity only for a concrete current need.
- Keep one modular-monolith server and one web app.
- Keep PostgreSQL authoritative.
- Defer abstractions and future mechanisms until a bounded slice requires them.

See [docs/architecture.md](docs/architecture.md) for the architecture baseline. Its future-facing provider/tool/plugin/SSE descriptions are not implemented by this slice; the concrete boundary above is authoritative for current behavior.
