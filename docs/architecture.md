# Architecture Baseline

## Purpose and trust model

Harness is a self-hosted AI harness whose web UI is the centralized command center. It is intended for trusted environments, and the web UI has no public exposure outside the LAN. Configured external LLM providers and messaging platforms are trusted integrations; the architecture does not add security mechanisms for their use without a concrete need.

## Principles

KISS governs the design: be deliberate, exact, and minimal. Add complexity only to meet a concrete current need, and avoid premature mechanisms, abstractions, and distributed-system patterns.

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

The native `exec` tool runs commands in an agent's persistent workspace. Harness does not define an SSH subsystem or SSH-specific architecture; SSH is simply a command that may be used through `exec` when available.

## State and streaming

PostgreSQL is authoritative and persists meaningful state. Partial assistant content may be updated periodically when needed. SSE supplies live browser updates, while snapshots and refetching recover current state after interruption. The initial design does not require WebSockets or a permanent token-event journal.

Minimal database-backed claiming may be added only if a concrete need arises. The baseline does not prescribe elaborate queues or stored procedures.

## Observability

The backend uses structured .NET logging. OpenTelemetry-compatible export is optional where an operational need justifies it.

## Deployment shape

Docker Compose runs the ASP.NET Core backend, the NGINX-hosted frontend/reverse proxy, and PostgreSQL. The web UI remains LAN-only.

## Deferred and non-goals

The foundation intentionally excludes:

- an SSH subsystem or host agent;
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

No unresolved foundation questions remain. Implementation details stay deferred until bounded implementation slices justify them.
