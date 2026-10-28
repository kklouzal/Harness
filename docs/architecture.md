# Architecture

## Purpose and trust model

Harness owns durable orchestration around language-model providers. The provider supplies inference and, where supported, native conversation continuity; it does not become the owner of user intent, authorization, canonical tool results, or delivery state.

The deployment is a modular monolith with a separate command-execution sidecar. A configured trusted-LAN identity resolves to a stable internal user UUID. Owner and agent IDs are derived on the server; clients cannot choose another owner, and absent/foreign resources normally have the same not-found behavior. This is not a public authentication system or hostile multitenant platform. The web proxy is the API's trust boundary; agent commands are not trusted callers even though they share the server's network ([Trust boundaries](#trust-boundaries)).

## Trust boundaries

Whatever sends the API a request that the server accepts acts as the owner: it can change deny rules, settings, providers, agents and every conversation. Trusted callers are the web proxy (NGINX in the `web` container, which LAN browsers and the HTTPS ingress reach) and the container probes. Agent commands (`exec`, terminals, background jobs, language servers and the agent's browser) are untrusted: a page, repository or document can instruct them. In Kubernetes they run in the server Pod's network namespace, so `127.0.0.1:8080`, the Pod address and the `server` Service all reach the server's listener; Landlock cannot help, because its network rules are allow-lists and commands need general network access. Two mechanisms keep commands out of the API:

- **Proxy key.** The server rejects every request (HTTP 403) that does not carry the header `X-Harness-Proxy-Key` with exactly the value of `ApiAccess:ProxyKey`, except `GET /api/health/live` and `/api/health/ready`, which the probes use and which read no owner data ([`ApiProxyKeyGate.cs`](../src/Harness.Server/ApiProxyKeyGate.cs)). The comparison is constant-time (SHA-256 digests compared with `FixedTimeEquals`). The key is required: the server does not start without a valid one (32–512 characters of `A-Z a-z 0-9 + / = _ -`). NGINX renders it at container start from `HARNESS_PROXY_KEY` ([`nginx-proxy-key.sh`](../deploy/nginx-proxy-key.sh); the container does not start without it) and sets it on every proxied `/api` request with `proxy_set_header`, which replaces any copy the client sent. Only the `server` and `web` containers receive the key (Kubernetes Secret `harness-proxy-key`). The execution sidecar, its init container and commands never do, and they cannot read the server's environment or files: the Pod does not share a process namespace, and the sidecar mounts none of the server's private volumes.
- **No route to the proxy.** Because the proxy adds the key, commands must not reach it either. In Kubernetes the deny-only CiliumNetworkPolicy `harness-server-egress` ([`network-policy.yaml`](../deploy/kubernetes/network-policy.yaml)) drops the server Pod's connections to the web Pods, to the ingress-nginx controller, to both LoadBalancer addresses and to NodePorts; every other connection is unaffected. Under Compose the execution sidecar has its own network with no route to the server, web or PostgreSQL containers, and the web port is published on loopback by default ([Compose network isolation](setup.md#compose-network-isolation)).

What remains: commands share the server Pod's network identity, so a service that admits the server by address alone (an unauthenticated model endpoint on the LAN, a database's network rules) also admits commands; the credentials stay in the server. A route back to the web proxy that these rules cannot see (another reverse proxy, a VPN, hairpin NAT, or a Compose web port published on a reachable interface) reopens the owner API to commands; expose the UI only through the paths above. LAN clients that reach the web proxy are the trusted-LAN owner, as before.

## Components

| Component | Responsibility |
|---|---|
| `src/Harness.Server` | ASP.NET Core API, PostgreSQL stores, run/tool orchestration, provider/channel contracts, background maintenance, and SSE. |
| `web` | React client, local drafts/unsent queue, validated snapshots/deltas, context estimates, inspectors, and feature controls. |
| PostgreSQL with `vector` | Authoritative users, agents, scope/history, providers, runs, tools, attachments, goals, skills, memory, queues, and operational records. |
| `exec-runtime` / `Harness.ExecLauncher` | Credential-separated shell/PTY/process ownership, bounded output, per-root filesystem confinement (agent workspace or coding worktree policy), sandboxed local git, and runtime cleanup; also the language servers and formatters of installed [language packs](language-packs.md), launched under the same per-root confinement from the read-only tools volume. |
| `Harness.BrowserRuntime` | Pinned Playwright CLI/browser distribution used inside the execution sidecar. |
| `Harness.CloakAdapter` | Supervised official SDK bridge, native identity/keys, messaging, and voice transport. |
| Provider adapters | Verified feature interfaces, wire translation, streaming/private-function protocols, and account-bound native state. |

Application libraries remain in the same backend unless an actual isolation or protocol boundary requires a process. Shared readers and parsers consolidate identical contracts; different admission, transaction, credential, or lifecycle policies remain separate.

## End-to-end turn

1. Web or an authorized channel submits input. Core validates ownership, scope, attachments, request identity, pending questions, and the conversation’s active-work guard.
2. One transaction admits the canonical user message and queued run, with immutable provider/model/configuration attribution. A duplicate request resolves its original receipt rather than executing the task again.
3. A worker claims eligible work. Execution scope selects history, compaction, autonomous authority, and native continuation. Goal observation and ordinary context maintenance prepare admissible input.
4. The provider produces text and tool calls. Core validates call identity/shape, persists accepted output in order, executes the permitted tools, and saves results before continuation. Deferred batches and inline callbacks have different transport shapes but the same durable ownership.
5. Terminal success, failure, cancellation, a question, or a timer/wait is persisted through its established path. A completed HTTP/model call alone is not proof that a real-world objective was achieved.
6. The browser reconciles durable snapshots and bounded transient deltas. Channels deliver only the relevant authorized external projection, through their durable outbox.

## Conversation, run, and scope

A conversation is the visible history. A run is one admitted agent execution. An execution scope binds the history and autonomous state that related runs may use.

Ordinary chat has an ordinary scope. Each isolated scheduled occurrence receives a separate scope whose authorized answers and internal follow-ups retain its identity. Current schedule configuration is not historical evidence of an old run’s isolation. Unproven legacy lineage is held as unknown rather than mixed into a different occurrence.

Provider continuation and active compaction are scope-owned. The visible transcript can remain conversation-wide while the provider receives only the chosen scope. `answerToQuestionId` and `resumeRunId` bind replies/follow-ups; they participate in duplicate-request identity. A stale question or unbound isolated follow-up fails explicitly rather than silently becoming ordinary input.

Stopping work advances autonomous authority. Late results remain evidence, but an older timer/job notice cannot restart work under revoked authority. Scope changes do not erase past effects or make interrupted actions safe to repeat.

## Persistence and concurrency

Startup creates/upgrades schema idempotently and resolves identity before accepting normal work. PostgreSQL remains authoritative for active-run exclusion, request deduplication, row revisions, evidence cursors, job leases, and side-effect receipts. Saved provider snapshots preserve historical attribution after registry edits/removal.

Source ordering, semantic goal revision, observation progress, and process-local refresh signals represent different facts. A no-op observation can consume new evidence without changing goals or prompt text. A failed or stale attempt cannot advance successful coverage.

The supported deployment has one server runtime. Database guards and process-local execution-settlement ownership complement one another: terminal database status does not alone prove that callbacks or child processes have finished. Cleanup uncertainty leaves the affected conversation quarantined rather than authorizing overlapping new effects.

## Context, memory, and skills

These mechanisms have separate purposes:

| Mechanism | Purpose |
|---|---|
| Goal ledger | Persistent current intent and evidence-backed progress, projected through a bounded view. |
| Compaction | Reduce old model-facing history without treating summaries as complete backups. |
| Explicit/curated memory | Recall durable facts and accepted memory requests across tasks. |
| Skill Library | Owner-wide reviewed procedures reusable across agents; originating evidence and consuming context remain scoped. Not stored answers or authorization. |

Core-managed goal/status/skill projections do not become new user messages merely because a provider requires a user-role carrier. Identified skill bodies are excluded before Harness-owned summarization. Ordinary goal changes add no provider-interruption or skill-reconstruction mechanism. Native provider-internal compaction is opaque unless the adapter has verified control.

## Delivery and observability

Transient fan-out is bounded and process-local. Slow or reconnected clients must reconcile against canonical snapshots; token usage, deltas, sequence identity, and response completion are not interchangeable. Browser drafts and unsent queue rows remain local until admission.

Health exposes server/database/runtime readiness separately from provider capabilities. Stored context estimates, provider-reported occupancy, cumulative token usage, and cached-token counts each have their own units and scope. A cache hit does not remove occupied context. Historical deployment logs describe their recorded revision, not the working tree in this package.

## Deliberate limits

Commands and browsers share the sidecar’s network and portions of its kernel/process environment. Landlock is a filesystem/credential boundary, not a VM or an egress policy; the owner API is kept from commands by the [trust boundaries](#trust-boundaries) above, not by the sandbox. Each conversation executes in one root resolved on the server and mapped by the sidecar from IDs, never from server-supplied paths; local git runs only inside that sandbox ([Execution roots and sandbox policy](execution.md#execution-roots-and-sandbox-policy)). The browser sandbox tradeoff and workspace credentials are documented in [Browser automation](browser.md) and [Setup](setup.md).

There is no public per-request user authentication (the proxy key identifies the web proxy, not a user), automatic multi-replica orchestration, arbitrary external-channel fan-out, autonomous helper-program synthesis in the skill learner, or promise of exactly-once external side effects across failures. Preserve these boundaries rather than infer stronger guarantees from a database transaction or a successful test report.

## Implementation reference

[`Program.cs`](../src/Harness.Server/Program.cs); [`DatabaseInitializer.cs`](../src/Harness.Server/DatabaseInitializer.cs); [`ExecutionScopes.cs`](../src/Harness.Server/ExecutionScopes.cs); [`RunWorker.cs`](../src/Harness.Server/RunWorker.cs); [`HarnessTranscript.cs`](../src/Harness.Server/HarnessTranscript.cs); [`ProviderContracts.cs`](../src/Harness.Server/ProviderContracts.cs).

[Documentation index](README.md) · [Project README](../README.md)
