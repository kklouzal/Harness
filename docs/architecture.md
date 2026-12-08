# Architecture

## Purpose and trust model

Harness owns durable orchestration around language-model providers. The provider supplies inference and, where supported, native conversation continuity; it does not become the owner of user intent, authorization, canonical tool results, or delivery state.

The deployment is a modular monolith that runs each owner's commands in that owner's own on-demand Pod ([Owner Pods](execution.md#owner-pods)). A person signs in to a local account ([Accounts](accounts.md)), whose stable internal UUID owns their content. Owner and agent IDs are derived on the server from the session; clients cannot choose another owner, and absent/foreign resources have the same not-found behavior. PostgreSQL row-level security backs this up ([Private data](#private-data)). Administrators manage the instance and get no access to another account's content, but they and the deployment operator are trusted, so this is not a hostile multitenant platform. The web proxy is the API's trust boundary; agent commands are not trusted callers even though they share the server's network ([Trust boundaries](#trust-boundaries)).

## Trust boundaries

A request acts for a person only with that person's session (`__Host-Harness`), its session context and an antiforgery token; the keys below prove which proxy it came through, and neither authenticates anyone. Trusted callers are the web proxy (NGINX in the `web` container, which LAN browsers reach on its plain and TLS ports) and the container probes. Agent commands (`exec`, terminals, background jobs, language servers and the agent's browser) are untrusted: a page, repository or document can instruct them. In Kubernetes they run in their owner's Pod, whose network policy allows only DNS and public addresses (plus an Administrator's allowlist for that account), with deny rules that hold the Harness front doors, PostgreSQL, nodes and the API server shut. Several mechanisms keep them out of the API:

- **Proxy key.** The server rejects every request (HTTP 403) that does not carry the header `X-Harness-Proxy-Key` with exactly the value of `ApiAccess:ProxyKey`, except `GET /api/health/live` and `/api/health/ready`, which the probes use and which read no owner data ([`ApiProxyKeyGate.cs`](../src/Harness.Server/ApiProxyKeyGate.cs)). The comparison is constant-time (SHA-256 digests compared with `FixedTimeEquals`). The key is required: the server does not start without a valid one (32–512 characters of `A-Z a-z 0-9 + / = _ -`). NGINX renders it at container start from `HARNESS_PROXY_KEY` ([`nginx-proxy-key.sh`](../deploy/nginx-proxy-key.sh); the container does not start without it) and sets it on every proxied `/api` request with `proxy_set_header`, which replaces any copy the client sent. Only the `server` and `web` containers receive the key (Kubernetes Secret `harness-proxy-key`). Owner Pods never do: their containers, initializer and commands run in Pods of their own, which mount none of the server's Secrets or private volumes.
- **Second key, exclusive families.** `/api/companion` and everything under it, on the decoded path and without regard to case, is admitted only with `X-Harness-Companion-Proxy-Key` (`ApiAccess:CompanionProxyKey`), held by `harness-companion-proxy` and the server; the owner key does not admit it, and that key admits no owner route. Only this family reads the device identity headers, which that proxy overwrites on every request ([Native companion](companion.md#the-companion-proxy)).
- **Origin gate.** A session cookie and a browser's network position are ambient authority: a page from another site can send requests to the LAN address, and a rebinding domain can read responses. Beside the key gate, every owner route except the probes requires the scheme of `Accounts:PublicOrigin` (`https_required` otherwise) and the hostname in `Host` to be in `ApiAccess:AllowedHosts` (loopback names always included) or equal the managed HTTPS hostname, which stops DNS rebinding including reads. `POST`, `PUT`, `PATCH`, `DELETE` and all `/api/devices` requests are refused as cross-site if `Sec-Fetch-Site` is present and not `same-origin` or `none`, or, when it is absent, if an `Origin` header's scheme, hostname or port differs. A request with neither is a non-browser client, which still needs a session and an antiforgery token. Refusals are `403` with stable codes `host_refused` and `cross_origin_refused`. The managed hostname is read from PostgreSQL and held in memory, so a Kubernetes API outage never produces `host_refused` ([`OwnerOriginGate.cs`](../src/Harness.Server/OwnerOriginGate.cs)). No route legitimately receives a cross-site unsafe request: every web request is a same-origin `fetch`, and the MCP OAuth callback is a `GET`.
- **No route to the proxy.** Because the proxies add the keys, commands must not reach them either. Owner Pods cannot ([`execution.yaml`](../deploy/kubernetes/base/execution.yaml)); and the deny-only CiliumNetworkPolicy `harness-server-egress` ([`network-policy.yaml`](../deploy/kubernetes/base/network-policy.yaml)) drops the server Pod's connections to the web Pods, the companion proxy Pods, the ingress-nginx controller, all three LoadBalancer addresses and NodePorts; every other connection is unaffected. Compose runs no agent commands at all.

With native companions ([Native companion](companion.md)), these things are true and are not reduced by anything above:

- **A signed-in account's web access means command execution on every computer that account enrolled**, as the enrolling user, and on no other account's. Harness keeps accounts' devices apart; people who share one operating-system user on a computer also share what that companion can do there.
- **A command running on a device can reach the web API over the LAN.** On Harness, a Cilium policy keeps agent commands away from the web proxy. A device has no such policy, so an agent on a device can call the API. It needs a session to do anything there, but it runs with that computer's user's full authority, so it can use a signed-in browser's session stored on that computer. Treat a prompt injection on one device as reaching whatever that session can reach, including that account's other devices. Devices are not isolated from each other on the network.
- **Screen contents leave the device.** Screenshots and recordings go to the conversation's model provider, which can be a cloud service, and are stored on Harness.
- **Enrolled computers trust an unconstrained root.** Anyone able to read the root key can impersonate any HTTPS site to those computers and can authorize a new root through the trust helper. The admission policy limits what the Harness server can get signed, and it cannot read that key, but this property remains. A compromised server can still point a leaf at one attacker-chosen hostname, because choosing the hostname is what `PUT /api/https` does; the key stays in a Secret it cannot read, and only the proxy serves it.
- **Off-LAN use is out of scope.** Do not publish the companion endpoint or the web API beyond the LAN you control. Signing in does not change that.

What remains: an Administrator's allowlist for an account lets that account's commands reach a LAN service that admits by address alone. A registered [SSH host](ssh.md) can be commanded by that account's agents with the authority its configured user has there; its private key stays in the server, and its TCP connection leaves from the owner's Pod under the same policy. A route back to the web proxy that these rules cannot see (another reverse proxy, a VPN, hairpin NAT) lets commands reach the login page and API, where they still need a session. Administrators can direct future processing through the shared providers and MCP services they configure; Harness's server, database and storage helper are trusted components, and durable storage is not encrypted.

## Private data

Private tables carry an owner, directly or through a parent, and every reach into one goes through `OwnerDb`: a transaction that sets `harness.owner_user_id` for its own lifetime, so it cannot leak through the connection pool. Row-level security ([`RowLevelSecurity.cs`](../src/Harness.Server/RowLevelSecurity.cs)) compares rows to that setting, as a backstop behind the explicit owner predicates, against the serving role, which owns no table and has no `BYPASSRLS`. The migration role owns the schema and is used only by the `--migrate` job. `SystemDb` is the deliberate non-content path, for sessions, account lookup, instance configuration and routing metadata: it sets no owner, so private tables read as empty on it. A workers' sweep enumerates accounts, then claims each owner's work in that owner's transaction. Where a decision needs a fact across owners with none set, a narrow `SECURITY DEFINER` function returns only an account ID or a count (the run, background-job and wake polls, and the goal-pending, memory-index, subagent and device-job workers, first ask one which accounts have work for them, so an idle pass is one statement: active accounts only, except that subagent settlement and device-job following also finish what a disabled account left); one more, `harness_prune_channel_route_tombstones`, deletes a bounded batch of closed-route tombstones past their fixed retention, from an unprotected table the serving role cannot otherwise delete from; and `harness_mcp_clear_account_credentials` deletes every account's own credential for one MCP server when an Administrator's change to that server requires it ([per-account credentials](mcp.md#per-account-credentials)), and refuses inside an owner's transaction. Each fixes its `search_path` and none is executable by `PUBLIC`.

Providers, provider defaults, deny rules and deny-rule seed markers hold both shared rows (no owner) and an owner's own. Every owner reads the shared rows and may lock them (a selection holds the provider it names), but only the instance context, a transaction with no owner, writes one: `SystemDb`, or an owner transaction that has called `UseInstanceContextAsync` because an Administrator's change must be atomic with that owner's rows (a deny rule moving between the global and an agent's rules). So an owner transaction, a User's or an Administrator's, cannot change shared configuration, whatever the role checks above it do. The serving role also cannot write the schema version, the one-time migration markers, the provider import flags or the route tables, and of the instance record only adopts its UUID; the rollback fences there are the operator's. Each migration brings every protected table's policies to exactly their definitions (a comment records the clauses each was created with, so a changed predicate replaces the policy on an upgraded schema too) and turns row-level security off on tables that are not protected.

Two kinds of private data are also read by an active Administrator: feedback (the reviewers' queue) and usage statistics (`provider_calls` and `provider_usage_hourly`, [Usage](usage.md)), which hold counts, timings, prices and provider names, never content. Their policies read the Administrator's role and state from the account row, so the database, not only the route, decides who reads everyone's; writes stay the owner's own.

## Components

| Component | Responsibility |
|---|---|
| `src/Harness.Server` | ASP.NET Core API, PostgreSQL stores, run/tool orchestration, provider/channel contracts, background maintenance, and SSE. |
| `web` | React client, local drafts and not-yet-accepted sends, validated snapshots/deltas, context estimates, inspectors, and feature controls. |
| PostgreSQL with `vector` | Authoritative users, agents, scope/history, providers, runs, tools, attachments, goals, skills, memory, queues, and operational records. |
| `harness-companion-proxy`, device router | NGINX terminating device TLS with optional client certificates; device identity, certificates through cert-manager, sessions and call correlation; a separate root rotator job ([Native companion](companion.md)). |
| `exec-runtime` / `Harness.ExecLauncher` | Credential-separated shell/PTY/process ownership, bounded output, per-root filesystem confinement (agent workspace or coding worktree policy), sandboxed local git, and runtime cleanup; also the language servers and formatters of installed [language packs](language-packs.md), launched under the same per-root confinement from the read-only tools volume. |
| `OwnerRuntimeCoordinator` | One Pod per owner: durable lifecycle rows, capacity, joined starts, idle stop, proof of termination, per-generation recovery. |
| `Harness.BrowserRuntime` | Pinned Playwright CLI/browser distribution used inside the execution container. |
| `Harness.CloakAdapter` | Supervised official SDK bridge, native identity/keys, messaging, and voice transport. |
| Provider adapters | Verified feature interfaces, wire translation, streaming/private-function protocols, and account-bound native state. |

Application libraries remain in the same backend unless an actual isolation or protocol boundary requires a process. Shared readers and parsers consolidate identical contracts; different admission, transaction, credential, or lifecycle policies remain separate.

**Native companion.** A Rust workspace, [`src/Harness.Companion`](../src/Harness.Companion), one executable acting as installer, launcher and app ([companion](companion.md)). Selected: `rustls` over `ring` for TLS and the signed renewal proof, `eframe` with `ksni` and `tray-icon` for windows and the tray, and OpenH264 built from source in an own fragmented MP4 writer for recording ([encoder decision](../src/Harness.Companion/crates/desktop/ENCODER.md)).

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

Writers signal process-local workers and open conversation streams after their commit. Runs cancelled by the skill-withdrawal trigger are the exception: the writer whose edit corrected a learned skill's evidence cannot know which runs that cancelled, so the trigger sends a PostgreSQL notification, delivered at that commit, on which `RunCancellationListener` stops each run and refreshes its conversation as an explicit cancellation does. The conversation list is the other: a conversation is created, retitled, moved to another model or deleted by many writers (the web, commands, channels, provider retirement, cascades), so row triggers on `conversations` send a notification (identifiers only) and `ConversationDirectoryListener` passes it to the owner's notification stream as `conversations-changed` ([API](api.md)); a page keeps the list it shows in step without reloading it.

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

Transient fan-out is bounded and process-local. Slow or reconnected clients must reconcile against canonical snapshots; token usage, deltas, sequence identity, and response completion are not interchangeable. Browser drafts remain local. A message sent while a run is active is held by the server ([the message queue](api.md#the-message-queue)) and sent when that run ends; a tab keeps only what the server has not accepted yet (a failed request, an answer bound to a question, a context choice).

Health exposes server/database/runtime readiness separately from provider capabilities. Stored context estimates, provider-reported occupancy, cumulative token usage, and cached-token counts each have their own units and scope. A cache hit does not remove occupied context. Historical deployment logs describe their recorded revision, not the working tree in this package.

## Deliberate limits

Within one owner's Pod, commands and browsers share a network and portions of a kernel/process environment; different owners share neither Pod nor mounts. Landlock is a filesystem/credential boundary, not a VM or an egress policy; the owner API is kept from commands by the [trust boundaries](#trust-boundaries) above, not by the sandbox. Each conversation executes in one root resolved on the server and mapped by the execution container from IDs, never from server-supplied paths; local git runs only inside that sandbox ([Execution roots and sandbox policy](execution.md#execution-roots-and-sandbox-policy)). The exception is a [node-targeted call](execution.md#nodes), which runs on an enrolled computer with its user's full authority, outside every root and sandbox. The browser sandbox tradeoff and workspace credentials are documented in [Browser automation](browser.md) and [Setup](setup.md).

There is no public per-request user authentication (the proxy key identifies the web proxy, not a user), automatic multi-replica orchestration, arbitrary external-channel fan-out, autonomous helper-program synthesis in the skill learner, or promise of exactly-once external side effects across failures. Preserve these boundaries rather than infer stronger guarantees from a database transaction or a successful test report.

## Implementation reference

[`Program.cs`](../src/Harness.Server/Program.cs); [`DatabaseInitializer.cs`](../src/Harness.Server/DatabaseInitializer.cs); [`ExecutionScopes.cs`](../src/Harness.Server/ExecutionScopes.cs); [`RunWorker.cs`](../src/Harness.Server/RunWorker.cs); [`HarnessTranscript.cs`](../src/Harness.Server/HarnessTranscript.cs); [`ProviderContracts.cs`](../src/Harness.Server/ProviderContracts.cs).

[Documentation index](README.md) · [Project README](../README.md)
