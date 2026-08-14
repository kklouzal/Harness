# Architecture Baseline

## Purpose and trust model

Harness is a self-hosted AI harness whose web UI is the centralized command center. It is intended for trusted environments, and the web UI has no public exposure outside the LAN. Once a person or LLM has access to Harness, it is fully trusted. This is intentionally a YOLO, get-work-done harness; configured external LLM providers and messaging platforms are trusted integrations, and Harness is not a security boundary around model actions.

## Principles

KISS governs the design: be deliberate, exact, and minimal. Add complexity only to meet a concrete current need, avoid premature mechanisms, abstractions, and distributed-system patterns, and do not add a specialized mechanism when trusted `exec` or the deployment environment already supplies the capability. Genuinely ambiguous mechanisms remain explicit product decisions rather than becoming invented requirements.

## Stack

- ASP.NET Core backend organized as a modular monolith
- React, TypeScript, and Vite frontend
- NGINX for static hosting and reverse proxying
- PostgreSQL as the sole application data and coordination service
- Docker Compose deployment
- HTTP commands with Server-Sent Events (SSE) for live updates
- Structured .NET logging with optional OpenTelemetry-compatible export

Redis, a message broker, microservices, Kubernetes, custom RPC, and event sourcing are not part of the current architecture.

## Core ownership

The core owns:

- internal identity and user records, and authorization;
- private-by-default, explicitly shareable agents;
- conversations and messages;
- runs and the provider/tool loop;
- tools, including native command execution;
- persistent per-agent workspaces; and
- minimal plugin discovery, configuration, and registration.

## Identity

Identity is present from the first implementation. The first usable release uses trusted-LAN authentication mapped to real, stable internal database user records; native credentials are not required. Later authentication-provider plugins perform interactive authentication and link external identities to internal Harness users.

## Plugin categories and boundary

Plugins are trusted in-process .NET assemblies loaded at startup through minimal abstractions and dependency injection. The currently justified categories are:

- **Providers:** adapt provider APIs, tool-call formats, and streaming to a core provider abstraction. The first provider is llama.cpp; other providers are possible examples, not commitments.
- **Authentication providers:** perform interactive authentication and link external identities to internal users.
- **External messaging:** adapt messaging platforms to core conversations.

Hot loading, out-of-process plugin RPC, a marketplace, arbitrary frontend extensions, and plugin isolation are outside the initial design.

## Messaging model

Messaging plugins may connect platforms such as Discord, Matrix, or Telegram. A platform channel binds to an agent and to a durable, segregated conversation. An external platform user must be explicitly linked to an internal Harness user before interacting; an unlinked user cannot interact.

Threads are deferred. If introduced later, each separate thread begins as a fresh conversation and context. The web UI shows external-origin conversations that the current user is authorized to see.

## Tools and workspaces

Implemented now: the concrete llama.cpp run path advertises only the native `exec` function tool. It accepts one strict nonblank command, runs `/bin/sh -c` under `/usr/bin/setsid` with a fixed overall timeout in a UUID-derived persistent per-agent workspace, captures bounded output, persists ownership-scoped audit rows, and feeds exact assistant/tool messages back to llama.cpp until final text. Provider calls and executions are bounded. Compose persists workspaces in their own named volume.

This implementation is command execution, not sandboxing. Harness gives each invocation a dedicated Linux process/session group, terminates that group on timeout/cancellation, and reports failure if non-escaped background members remain after shell exit. A command that deliberately escapes into another session is outside this containment. The backend process user/environment, container mounts, network, and operating-system permissions are the actual boundary. Native `exec` is the remote-operation primitive too: when the host or container provides SSH tools, the trusted LLM may use them through `exec`. Harness intentionally will not add an approval framework, an SSH subsystem or host agent, or a stronger execution sandbox. Operators who require isolation must sandbox the Harness deployment, container, or host. PTY/background APIs and an arbitrary tool registry are not implemented in the current slice.

## State and streaming

PostgreSQL is authoritative and persists meaningful state. Normal command-center submission locks the owned conversation row and atomically inserts one user message plus one queued run; standalone message/run endpoints use the same lock and remain available. Active-run conflicts roll back the whole turn, with the partial unique index as the final race guard. Owned conversation deletion locks the ownership-scoped conversation row, rejects queued/running work, and atomically relies on existing foreign-key cascades for messages, terminal runs, and tool executions; owned agent deletion locks the agent and all owned conversations in ID order, rejects queued/running descendant work, and uses the same cascades; neither operation is generalized deletion. The selected conversation has one ownership-scoped SSE endpoint. It emits an immediate deterministic `conversation-state` snapshot and emits another only when the durable messages, runs, or latest-run tool executions change. Message and run ordering is creation timestamp then ID; tool ordering is sequence then ID. The first snapshot resolves the race with the UI's preserved initial REST reads.

Each open server stream reconciles authoritative PostgreSQL once per second, opening and releasing a connection per bounded read rather than holding database resources for the stream lifetime. Snapshots include at most the latest 50 messages, latest 100 runs, and latest run's 8 tool rows, with a 16 MiB serialized-frame limit. Fifteen-second comment heartbeats keep quiet connections alive. NGINX proxy buffering/cache are disabled. This is server-side bounded reconciliation, not browser polling, LISTEN/NOTIFY, Redis, a transient-event schema, or a permanent event journal.

While a run is active, a process-local broadcaster forwards assistant text as explicit `assistant-delta` events carrying `{ conversationId, runId, sequence, text, reset, complete }` on the same owned SSE response. An `assistant-reset` event starts/reconciles a subscription, reports overflow, and closes completion. Fan-out permits eight subscribers per active conversation/run, 32 queued events per subscriber, and 65,536 UTF-8 bytes per delta. Publishing never waits for clients; overflow drops transient deltas and forces reset. State is removed when the run terminates and all channels close on application disposal. The React partial response is separate from durable `messages` and is discarded on reset, gaps, malformed data, reconnect, run/conversation change, or terminal durable state. PostgreSQL remains authoritative and final assistant insertion plus run success remains atomic. An ownership-safe cancel command atomically changes only queued/running runs to terminal `cancelled`; after commit a narrow process-local coordinator cancels active provider or exec work and the broadcaster resets transient text. Conditional run updates resolve completion/cancellation races with one terminal winner; this does not add multi-instance cancellation delivery.

Transient delivery is deliberately single-process. It is neither replayable nor shared across instances; reconnects may lose prior deltas and a client attached to another instance sees only durable snapshots. Multi-instance fan-out would require a future broker or routing policy and is unsupported now.

Provider generation uses OpenAI-compatible SSE (`stream: true`) and is consumed incrementally under exact limits: 1,048,576 stream bytes, 262,144 bytes per UTF-8 SSE line/frame, 65,536 UTF-8 argument bytes per tool call, and 20,000 final assistant characters. Exactly choice index 0, ordered tool-call indexes, stable IDs/types/names, coherent `stop`/`tool_calls`, and `[DONE]` are required. Malformed, oversized, inconsistent, mixed, or unterminated streams fail without retry or non-streaming fallback. Successful final assistant insertion and run success are atomic, tool terminal state is durable before provider continuation, and running runs/tools are failed during startup recovery. The design does not require WebSockets or a permanent token-event journal.

Minimal PostgreSQL-backed claiming is implemented for queued runs. The baseline does not prescribe elaborate queues or stored procedures.

## Observability

The backend uses structured .NET logging. OpenTelemetry-compatible export is optional where an operational need justifies it.

## Deployment shape

Docker Compose runs the ASP.NET Core backend, the NGINX-hosted frontend/reverse proxy, and PostgreSQL. The web UI remains LAN-only.

## Permanent non-goals and other exclusions

The following are intentional permanent product non-goals, not deferred roadmap gaps:

- an approval framework;
- an SSH subsystem or host agent; and
- a stronger execution sandbox inside Harness; isolation belongs at the deployment, container, or host boundary.

The foundation also intentionally excludes:

- WebSockets;
- Redis or another broker;
- clustering and Kubernetes;
- microservices;
- plugin RPC, isolation, or hot loading;
- event sourcing;
- complex tenancy or RBAC;
- arbitrary plugin UI;
- a plugin marketplace;
- permanent token-event journaling; and
- premature schemas, interfaces, folder structures, state machines, or implementation milestones.

## Implementation boundary

Implemented: trusted-LAN identity, private agents/conversations/messages, PostgreSQL run claiming and concurrency rules, bounded streaming llama.cpp chat completions, the concrete `exec` provider/tool/provider loop, persistent agent workspaces, durable tool auditing, ownership-safe read APIs, and ownership-scoped SSE durable snapshots plus transient assistant deltas.

Not implemented: generalized provider/plugin loading, additional tools, PTY/background work, authentication plugins, sharing/RBAC, messaging adapters, retries, cross-instance cancellation or transient fan-out, clustering, or production deployment mechanisms. Future-facing sections above are architecture direction, not claims of current behavior; the permanent non-goals are not roadmap items.
