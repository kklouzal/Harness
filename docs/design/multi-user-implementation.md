# Harness Multi-User Implementation

**Status:** implementation specification. **Prepared:** 2026-11-02. **Last source reconciliation:** 2026-11-04, America/Phoenix. **Repository:** [kklouzal/Harness](https://github.com/kklouzal/Harness). **Reviewed source:** [`2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40`](https://github.com/kklouzal/Harness/tree/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40), reverified as `master` during this review.

This document defines the account, ownership, administrative integration, and execution-isolation changes needed to operate one Harness installation for multiple users. It incorporates the owner's final decisions in this conversation. It is a design and source review, not evidence that the implementation or deployment has passed its acceptance tests.

The reviewed repository contains the companion implementation. Its current operating guide, source, protocol contract and tests are the integration baseline [S9]; design/archive records do not establish current runtime behavior or release evidence. Preserve its certificate, enrollment, update, native-tool and platform contracts except where section 15 explicitly replaces single-owner access assumptions. Human login does not change the certificate hierarchy.

**Normative language:** MUST and MUST NOT define acceptance requirements. SHOULD identifies a recommendation that needs an explicit, recorded reason to depart from. Defaults below are selected Harness product defaults, not claims about existing behavior or a compliance certification. Refactor canonical source and documentation in place; remove superseded trusted-LAN ownership and shared-executor paths at cutover. Do not add compatibility layers or a second authentication architecture.

## Contents

1. [Product decisions and scope](#1-product-decisions-and-scope)
2. [Source reconciliation](#2-source-reconciliation)
3. [Trust and deployment boundaries](#3-trust-and-deployment-boundaries)
4. [Account and ownership model](#4-account-and-ownership-model)
5. [Local credentials and account lifecycle](#5-local-credentials-and-account-lifecycle)
6. [Sessions and browser authentication](#6-sessions-and-browser-authentication)
7. [Authorization contract](#7-authorization-contract)
8. [PostgreSQL isolation and background data access](#8-postgresql-isolation-and-background-data-access)
9. [Settings, providers, and integrations](#9-settings-providers-and-integrations)
10. [Cloak connections and channel bindings](#10-cloak-connections-and-channel-bindings)
11. [Private content and derived state](#11-private-content-and-derived-state)
12. [Filesystem and persistent storage](#12-filesystem-and-persistent-storage)
13. [On-demand execution lifecycle](#13-on-demand-execution-lifecycle)
14. [Kubernetes isolation and resource controls](#14-kubernetes-isolation-and-resource-controls)
15. [Companion ownership integration](#15-companion-ownership-integration)
16. [Revocation and autonomous work](#16-revocation-and-autonomous-work)
17. [Web interface and account switching](#17-web-interface-and-account-switching)
18. [API and tool boundaries](#18-api-and-tool-boundaries)
19. [Existing-data cutover](#19-existing-data-cutover)
20. [Operations, diagnostics, and recovery](#20-operations-diagnostics-and-recovery)
21. [Future directory and interserver integration](#21-future-directory-and-interserver-integration)
22. [Implementation milestones](#22-implementation-milestones)
23. [Acceptance scenarios](#23-acceptance-scenarios)
24. [Completion criteria and references](#24-completion-criteria-and-references)

## 1. Product decisions and scope

### 1.1 Required first implementation

| Area | Decision |
|---|---|
| Accounts | Local accounts using ASP.NET Core Identity, custom Npgsql storage, and the existing PostgreSQL database. |
| Application roles | Exactly `User` and `Administrator`. No role editor, user-group feature defaults, or individual feature overrides. |
| Ordinary sections | Every active account has Chat, Agents, Cron, Memory Wiki, and Skill Library, with private ownership throughout. |
| Administrative sections | Settings and Channel Bindings require Administrator. Ordinary Users never manage shared providers/API credentials, MCP configuration/authentication, Cloak connections, or Cloak bindings. |
| Personal surfaces | Account and Devices are available for own security, preferences, notifications, storage summary, native-provider connections, and registered devices. Account → Providers exposes only Codex and Claude Code. |
| Administrator privacy | Administrator grants instance-management authority, not access to another account's private content or execution authority. |
| Administrator trust | Administrators are trusted to configure provider/integration destinations honestly. Protection from a malicious infrastructure operator or deliberate redirection through trusted settings is outside this guarantee. |
| Model services | Non-native providers are shared, administrator-managed services. Native `codex` and `claude-code` providers are private to their owner, who may configure/connect them regardless of User/Administrator role. Their native processes run only in that owner's Pod. |
| MCP | Administrators configure shared services and credentials; calls, transport sessions, selections, results, and elicitations remain separated by consuming user. |
| Cloak | Connections are instance configuration. Bindings are owned by their creating administrator and require an active Administrator owner. External visibility and native participant access are the administrator's responsibility. |
| Execution | One on-demand disposable Pod per user, with fixed execution and native-provider worker containers, separate process namespaces/mounts, and selectively persisted owner state. No additional per-user service or Pod. |
| Initial scale and storage | Approximately 5–10 expected users with at most 6 live owner Pods by default; retain the existing local, same-node storage backend. This is a sizing assumption, not a hard account limit. |
| Idle behavior | Start for authorized work; stop after work has settled and 10 minutes without meaningful activity. Persistent schedules can wake it. |
| Deployment | Kubernetes, one Harness server replica, one storage node (at the [original multi-node site](../../deploy/kubernetes/sites/home/README.md), `k8s-cp-03` after cutover). Harness user-account authentication stays inside the existing server; there is no new identity-service Pod. |
| Directory future | Document an OIDC integration contract for a future provider such as Keycloak, which may federate a private LDAP/AD directory. Do not implement LDAP, an OIDC provider, or directory synchronization now. |
| Interserver future | Shared identity does not imply shared sessions, content, device authority, or remote tool execution. Those require separate future authorization. |

The first account administrator retains the existing owner's private data. New accounts start with their own empty space and private default agent. There is no shared conversation/project/library feature and no automatic copying of another account's memories or learned skills.

### 1.2 Deliberate boundaries

This implementation does not add organizations, tenant hierarchies, per-feature grants, personal non-native/API providers, user-managed MCP servers, cross-user device sharing, interserver job routing, or an LDAP-over-WebSocket protocol. The only personal provider kinds are `codex` and `claude-code`; their supported native authentication choices follow section 9.2.3. This fixed exception does not create a general provider-permissions system.

NFS/iSCSI-backed user workspaces, distributed storage, and new storage provisioners are deferred. Do not introduce a storage-platform abstraction for that possible future. Section 12.3 adapts Harness's existing remote-project-mount feature to owner isolation; it does not select remote storage as the new backend for per-user execution environments.

Shared provider configuration remains centrally managed. Each person signs in to a native provider with their own account through the flows in section 9.2.3; do not pool accounts or dispatch one owner's requests under another account. Preserve normal upstream limits and accurate unavailable/authentication errors. Do not add IP-based account restrictions, proxy or IP-rotation machinery, or egress-identity manipulation. Personal native access does not expose arbitrary endpoint, executable, environment, or plugin controls; a supported credential choice inside a private native client does not grant general API-provider management.

Cloak integrations preserve their configured agent's capabilities and existing native allowlists. Do not force a separate bot-only agent, remove the owner's memory from a configured bot, or add a new consent workflow. Harness must enforce the configured owner and routing boundaries; administrators decide which bots may operate in public or private external spaces.

## 2. Source reconciliation

Read the applicable repository instructions and record the actual implementation commit before editing. The pinned baseline includes the companion, separate browser/device proxies, HTTPS/trust automation, node routing and managed media processing. It still uses the configured trusted-LAN identity and shared execution sidecar; local account authentication, private-table RLS and disposable per-user execution Pods remain requirements of this specification. Reuse working ownership, cancellation, generation and tool-receipt contracts.

| Source area at the reviewed commit | Observed structure | Required integration |
|---|---|---|
| `src/Harness.Server/Harness.Server.csproj` | .NET 10 and Npgsql; direct SQL stores. | Use framework Identity managers with Npgsql stores; retain one schema authority. |
| `CurrentIdentity.cs`, `Program.cs`, `DatabaseInitializer.cs` | Mutable singleton populated from a configured trusted-LAN identity. | Authenticated request identity plus explicit background owner; remove singleton-user fallback. |
| `ApiProxyKeyGate.cs`, `OwnerOriginGate.cs`, browser/companion proxies | Separate exclusive proxy keys admit owner versus companion route families; host and browser-origin checks protect owner routes. Neither authenticates a person. | Preserve route-family/header isolation and host checks; add user sessions, antiforgery and exact scheme/host/port validation. |
| `DatabaseInitializer.cs`, feature stores | Many owner columns, composite references, and owner-filtered operations already exist. | Audit the whole graph and add RLS; do not assume a column alone proves isolation. |
| `ProviderRegistry.cs`, `CronJobStore.cs`, provider consumers | Provider definitions/defaults and many provider joins assume matching owners. | Keep native provider rows private; globalize non-native services and instance defaults; validate provider visibility/capability on every consumer. |
| `ProviderAuthenticationEndpoints.cs`, Codex/Claude account services and runtimes | Native account/runtime services and their homes are shared in the server. | Place native services in the owner's Pod; bind all authentication/runtime operations and state to owner, provider kind, and exact runtime generation. |
| `McpStore.cs`, `McpConnectionManager.cs`, `McpSelection.cs`, `McpOAuth.cs` | Owner-configured services and owner/server connection keys. | Global service definitions; consuming-owner session keys; global credential refresh coordination. |
| `ChannelTransportWorkers.cs`, `ChannelSubconversationRouter.cs`, channel stores | Inbound ownership is derived from the connection owner. | Global connection lookup followed by binding-derived immutable ownership. |
| `ChannelManagementEndpoints.cs` | Duplicate native-address checks currently include owner. | Enforce account/address uniqueness across the instance without disclosing another binding's private metadata. |
| `WorkspaceSettings.cs`, `ExecutionRoots.cs`, `WorkspaceFileSystem.cs`, project/file consumers | Roots are derived from agent/project/conversation IDs. | Add the trusted owner subtree on the server; retain fixed root layouts inside each user's runtime. |
| `ExecRuntime.cs`, `UnixSocketHttp.cs`, `ExecSandbox.cs` | Authenticated Unix-socket control; mutable runtime token/fence state; Landlock/process supervision. | Bind clients and lifecycle state to owner and runtime generation; retain one supported UDS transport. |
| `deploy/kubernetes/server.yaml`, server Dockerfile | Execution sidecar plus native CLIs/private homes in the server deployment. | Use one owner Pod with separate execution/native-worker containers; move native CLIs and private owner homes there, keeping shared/server credentials outside both. |
| `deploy/kubernetes/workspace-storage.yaml`, storage helper | Retained hostPath storage on one node (`k8s-cp-01` at the original site); privileged helper for remote mounts. | Scoped owner subtrees, same-node placement, owner-aware approved remote roots. |
| `deploy/kubernetes/network-policy.yaml`, TLS RBAC/admission and proxy manifests | Cilium protects browser/device front doors; separate TLS and root-rotation authorities already exist. | Extend execution-Pod policy/admission/RBAC without replacing those controls or granting root-rotator privileges to the server. |
| `Companion/CompanionSchema.cs`, instance/device stores, endpoints and lifecycle worker | Companion state exists; the instance/trust record and many machine operations still use the configured owner. | Make instance state global; retain private devices and proof-derived immutable machine ownership; reconcile instance maintenance across owners. |
| `Companion/NodeRouting.cs`, node endpoints and sessions, cron/channel stores | Harness/device selection, configurable binding restrictions and inherited scopes are implemented. | Preserve wire shapes and configured node restrictions; resolve `harness` to the admitted owner runtime. |
| `Companion/MediaAdmission.cs`, `MediaCompressionRunner.cs`, `ManagedAttachmentRetirement.cs` | Execution-backed compression, derived/job/transfer files and exact-copy retirement journals exist. | Scope private media by owner, acquire execution only when needed, and retain server-only cleanup evidence after owner deletion. |
| `HttpsAutomation.cs`, `KubernetesApiClient.cs` | Server manages named TLS resources through a bounded CA-pinned Kubernetes client; generic deletion has no Pod UID precondition. | Retain existing TLS authority; add narrowly scoped execution lifecycle operations and UID-qualified Pod deletion. |
| `AssistantDeltaBroadcaster.cs`, event/notification modules | Existing owner-scoped delivery groundwork. | Add session invalidation and verify every fan-out/cache key. |
| `web/src/App.tsx`, `SettingsWorkspace.tsx`, device/node views, `composerSession.ts`, attachment/media endpoints | Retained workspaces and early draft restoration; attachment previews still permit immutable caching, while tool-media snapshots use no-store. | Authenticate before controller initialization; isolate account transitions and device/root banners; remove remaining private immutable caching. |

Repository facts are grounded in the pinned source links in section 24. No runtime exploit test, cluster inspection, or source build was performed while preparing this specification.

## 3. Trust and deployment boundaries

### 3.1 What the privacy guarantee covers

An authenticated User or Administrator MUST NOT gain another account's private content or effects by changing an ID, route, payload, search filter, cursor, stream subscription, tool argument, node, filesystem path, cache key, or session handle. The same rule covers indirect model calls and background processing.

Administrators may manage account metadata, roles, service configuration, global policies, and aggregate operational health. They do not receive a content browser, impersonation feature, cross-user shell, credential export, or another owner's device controls. Audit fields recording who created global configuration do not make that configuration private to its creator.

Harness's server, database, storage helper, deployment operator, and administrators entrusted with global destinations are trusted processing components. Native provider workers execute within the consuming owner's Pod and their output is validated by the server. Administrators can direct future processing through configured shared services; the owner explicitly accepts that tradeoff. Encryption at rest and TLS do not turn this into protection against a malicious server operator.

Container isolation and ownership enforcement defend against ordinary users and their executed code. They do not promise resistance to every host-kernel vulnerability. Shared remote services have the external authority of their configured credentials; Harness cannot manufacture private upstream ACLs through a local owner column.

### 3.2 Topology

| Connection | Transport | Authority |
|---|---|---|
| Browser to Harness | HTTPS | Current authenticated user session and operation/ownership checks. |
| Harness to PostgreSQL | Deployment's protected database connection | Restricted application role plus transaction-local owner context. |
| Harness to a user's execution/native worker | Authenticated Unix sockets on the storage node | Exact instance, owner, Pod generation, component, and container identity. |
| Companion to Harness | Outbound WSS with device mTLS through the separate companion proxy | Registered device identity and its owning account's permitted state; public trust/bootstrap routes retain their specific proof rules. |
| Harness server to shared non-native providers/MCP | Their supported authenticated transport | Shared configured credential; private consuming-owner request state. |
| Owner's native worker to Codex/Claude service | Vendor-supported authenticated HTTPS | That owner's private native account and persisted native state. |
| Cloak transport to Harness routing | Existing authenticated adapter connection | Global connection plus exact administrator-owned binding and native allowlist. |

Execution and native-provider control reuse authenticated Unix sockets on the supported storage node. Companion control uses its existing authenticated outbound WSS connection. Shared provider/MCP credentials remain in the trusted server. Personal native credentials are mounted only in that owner's native-worker container; ordinary execution containers receive neither category.

One Harness server remains the supported orchestrator. Retain `replicas: 1` and the existing `Recreate` deployment strategy; verify old-orchestrator termination or fencing before replacement or maintenance recovery. A desired replica count alone is not no-overlap evidence. PostgreSQL protects admission and durable state; this work does not introduce active-active server replication. A dedicated fixed execution namespace contains user Pods. Separate namespaces per person are unnecessary for the selected design; isolation comes from explicit storage, process, network, admission, and authorization controls.

## 4. Account and ownership model

### 4.1 Stable identity

Preserve `users.id` as an immutable, server-assigned UUID. Renaming an account or changing email, password, role, authentication method, or directory mapping never changes ownership. Do not use username, display name, email, LDAP DN, IP address, or an external display label as a resource key.

Maintain a distinct Harness instance UUID. Runtime/device/session identities belong to that instance. An external login added later maps to a local user; it does not replace local resource keys.

Use these account states: `pending`, `active`, `disabled`, `deleting`. Temporary password lockout is a separate authentication condition. A disabled account is never implicitly reactivated by login, invitation redemption, reset completion, or provider callbacks.

### 4.2 Logical records

Integrate these records with the existing schema rather than introducing another persistence service. Names are proposed implementation names; consolidate with equivalent existing records where their ownership and lifecycle match.

| Record | Essential data and invariants |
|---|---|
| `users` | Existing UUID; unique normalized username; display name; fixed role; state; optional verified recovery email; Identity password/security/concurrency fields; timestamps; monotonic authorization revision. |
| Authentication credential state | Framework-supported password hash, lockout counters, and concurrency protection. Protect secrets at rest and never return hashes or secrets in account listings. |
| `user_sessions` | Opaque random internal session key, distinct non-secret browser context UUID, user UUID, protected ticket, captured authorization/security revisions, creation/expiry/last interactive use and revocation metadata. No session selects a different owner from request input. |
| `account_invitations` | Pending account UUID, hash of activation secret, expiry, consumed/revoked state, issuer audit ID. Reissue invalidates the old invitation. |
| Password-reset consumption state | Single-use reset identity bound to account and credential/security revision; use framework token validation plus atomic replay prevention. Only needed for the delivered reset flow. |
| `account_audit_events` | Actor, action, target account/resource class, timestamp, outcome, bounded redacted metadata. No conversation bodies, passwords, cookies, reset links, or tool output. |
| `user_execution_runtimes` | Owner UUID; desired state; lifecycle state/generation; exact Pod UID; exact execution and native-worker container identities/handshake state; transition deadline; last activity; reason/error code; concurrency revision. |
| Runtime admissions | Durable or reconcilable references to actual owner runs/jobs/operations that prevent idle shutdown. Reuse existing execution ownership where possible; no duplicate competing job ledger. |
| Provider configuration | Stable provider UUID; native kinds require owner UUID, other kinds require instance scope. Enforce this fixed kind/scope rule and private-row ownership; clients cannot choose scope independently. |
| Personal native account state | One persistent home/account/authentication generation per owner and native kind, shared by that owner's model presets; no credential bytes in general account/provider DTOs. |
| Global service configuration | Instance scope for non-native providers, capability-qualified defaults, MCP definitions/credentials, Cloak connections, and selected Settings records. Creator/updater IDs are audit attributes, not ownership. |
| Companion instance/trust state | Convert `companion_instances` to instance scope, retaining the existing instance UUID, managed hostnames, trust generations, transition state and last-good trust document; its lifetime does not cascade from a user. |
| Instance recovery fence | Operator-controlled fresh restore epoch and recovery cutoff; invalidates rolled-back browser/capability state. Ordinary restart does not create a restore fence. |
| Managed attachment retirement | Existing owner-attributed journal/capture intent without a parent/account cascade; protected exact-copy quarantine and reconciliation survive account deletion until cleanup settles. |

A scalar constrained role is sufficient. If Identity's `IUserRoleStore` is used, project the scalar role through it; do not introduce editable roles or permission matrices. Credential fields may be absent for pending accounts and later external-only accounts. Do not create unused external-login tables or federation endpoints now.

Account creation and private default-agent provisioning MUST commit atomically, or use an explicit provisioning state that cannot be used until its private resources are ready. Never fall back to an administrator's default agent or to a shared agent when a new account has no usable agent.

### 4.3 Resource scope

| Resource | Scope |
|---|---|
| Conversations, messages, agents, projects/worktrees, goals, runs, tool executions, attachments, captures | Private owner |
| Cron, execution jobs, subagents, timers/wakes, terminal/browser handles | Private owner, with inherited narrower run/project/node scope |
| Memory Wiki, factual/semantic memory, embeddings, learning inputs and learned skills | Private owner; preserve existing agent-level scope within that owner |
| Device registration, personalized enrollment packages, device jobs/artifacts, desktop leases | Private owner; generic installer binaries contain no owner identity or enrollment secret |
| Companion instance UUID, hostnames, trust document/generations and transition coordination | Instance infrastructure, independent of the account that configured it |
| Derived media, compression jobs/transfers and staged-copy retirement evidence | Private owner attribution; server-only cleanup journals/quarantine outlive parent/account deletion when required for settlement |
| Account security/preferences, push subscriptions, private storage usage | Private owner |
| Provider/MCP selections, native provider definitions/account homes/catalog state/continuations, MCP elicitations/resource state/results | Private consuming owner; native definitions/authentication belong only to that owner |
| Non-native provider catalog/authentication, instance provider defaults, MCP service configuration/credentials, Cloak connections | Instance, administrator-managed |
| Cloak bindings and their private conversation/history/agent/project/device relationships | Private administrator owner; Administrator role additionally required for channel operations |
| HTTPS, language packs, global command templates, Web Search, global deny defaults, instance runtime/storage policies | Instance, administrator-managed |
| Project upstream/SMB credentials and private project configuration already exposed by Coding | Private project owner, subject to remote-storage admission in section 12 |

There is no null-owner or special administrator UUID meaning unrestricted private access. Remove owner semantics from genuinely global configuration; do not make users impersonate the administrator who configured a service.

## 5. Local credentials and account lifecycle

### 5.1 Use the existing framework

Use ASP.NET Core Identity's supported user/sign-in managers, password hashing, token providers, and lockout facilities. Implement the necessary custom Npgsql store interfaces under the same SQL schema authority as the rest of Harness. Identity supports custom storage without Entity Framework [R1]. Do not implement password cryptography or an OAuth authorization server.

Implement only interfaces used by shipped features: user lookup/update, password, security/concurrency stamp, fixed role, lockout, email confirmation where enabled, and required tokens. Store updates and sensitive state transitions need actual optimistic concurrency/transactions; a manager's method name does not supply database atomicity automatically.

Selected password policy: 15 to 128 Unicode scalar values, with a bounded UTF-8 request size; spaces, paste, and password managers allowed. Do not trim, silently normalize, or truncate passwords. No mandatory character-class combinations or routine expiry. Use a maintained local compromised/common-password blocklist; do not transmit candidate passwords to a third party. Enforce scalar/byte limits and the blocklist through an explicit `IPasswordValidator`, rejecting malformed Unicode. Disable or replace conflicting default length/character/uniqueness checks: Identity’s default validator counts UTF-16 code units, not Unicode scalars. Retain framework hashing/managers and verify hasher settings and rehash-on-success behavior against current guidance and deployment latency. This is a Harness policy, not a claim of NIST certification [R6, R21].

Normalize usernames consistently before uniqueness checks. A simple first-release username grammar is 3–64 ASCII letters, digits, dot, underscore, and hyphen, case-insensitive; keep Unicode display names separate. Preserve the chosen recovery-email semantics and canonicalization consistently. Public login/recovery failures MUST NOT disclose whether a username or email exists through message, status, redirect, or an obvious processing-time difference. Account for unknown-user and known-account rejection fast paths, including pending/disabled/locked/not-allowed prechecks, with bounded equivalent verification work; preserve their denial and lockout behavior. Decouple recovery-mail delivery from public response timing. Apply rate limits before expensive work; do not promise identical network timing [R5].

### 5.2 Bootstrap and invitations

Provide a deployment-operator bootstrap command using the existing server code and restricted database authority. It binds initial credentials to the existing owner's UUID and produces a short-lived one-time setup capability. There is no unauthenticated first-visitor administrator election. Initial setup of the populated existing owner is an operator action, not the normal invitation API.

Once bootstrapped, administrators create empty pending accounts, choose one of the two roles, and obtain an activation link for the intended recipient. Store only a cryptographic hash of the random bearer secret; use at least 256 random bits. Default invitation validity is 24 hours. Public redemption validates the configured instance, state, expiry, and hash, then consumes the invitation and establishes the recipient's credentials atomically. Require a fresh login after activation.

Administrators can view activation links only for genuinely empty pending accounts: never activated, no established credentials and no owner-authored/imported private content. Product-seeded default-agent state is permitted. Eligibility follows immutable activation/provisioning history, not the current resource count after deletion. They MUST NOT turn an established account into a pending account to obtain a credential-reset path. Pending invitations carry the currently assigned role; changing/revoking the account invalidates outstanding capabilities. Account activation does not grant permissions based on a role copied into an old URL.

### 5.3 Account recovery

Password changes/reset and operator credential recovery rotate the account security stamp/revision, invalidate outstanding reset capabilities and revoke existing browser sessions. Either end the current session too or replace it only after proving the current password, with a fresh key/context. Revocation settles its pending interactive native sign-in. These browser credential fences do not transfer ownership or independently revoke otherwise eligible autonomous work; role/state authority is checked separately. Promotion to Administrator invalidates the old User session and requires a fresh login.

Support optional administrator-configured SMTP for verified-email account recovery. It uses an external SMTP service, not a new mail-server Pod. Apply verified TLS and a maintained mail library. If SMTP is not configured, omit the self-service forgot-password feature and document operator-assisted recovery; ordinary login, invitations, and owner password changes still work.

When email recovery is enabled, the request identifies the account by normalized username; email is not a login/ownership lookup key and need not be unique. Only send to that account's already verified recovery address. Issue a framework-validated, purpose-bound, expiring single-use reset capability; default validity 30 minutes. Use a fixed configured public origin for links. Atomically consume the reset, update credentials/security revision, and revoke sessions. A disabled account remains disabled. Password reset does not automatically authenticate the browser. Recovery email changes require fresh owner authentication and verification and invalidate reset capabilities for the old address/security revision; they are not normal administrator edits [R5].

Activation/reset landing pages are no-store and use a no-referrer policy with no third-party resources. Keep bearer capabilities out of access logs and referrers; a URL fragment consumed by the first-party page and immediately removed from browser history is suitable. Redeem through a protected POST body. A link-preview GET never consumes or activates a capability.

Normal administrator APIs MUST NOT set an established account's password, expose its reset token, replace its recovery address, or impersonate it. A deployment-operator recovery command may deliberately reestablish access after loss of all recovery methods; require explicit target UUID, audit the operation, invalidate old credentials/sessions/capabilities as appropriate, and acknowledge that infrastructure operators are already trusted. Do not expose that command through an agent tool or Settings.

### 5.4 Account administration

Administrators may list account identity/status/role, create/revoke invitations, change roles, disable/reactivate accounts, and request deletion. Listings expose operational metadata, not private resource names or content. They may revoke another account's sessions without seeing session secrets.

Serialize role/state changes that affect the last usable Administrator. Concurrent requests must not remove the final active Administrator with established credentials. A pending account does not count as a replacement. The controlled initial bootstrap is the explicit exception before any active Administrator exists; normal administrative operations remain unavailable until it completes. Operator recovery remains available if all usable administrative credentials are lost.

Deletion is an explicit destructive action: mark `deleting`, revoke authority, settle work, then purge owner data and private storage. Do not transfer data to the administrator. Preserve minimum redacted audit/tombstone data needed for deduplication, revocation, and non-reuse. Never reuse an old UUID for a new account with the same username.

## 6. Sessions and browser authentication

### 6.1 Session contract

Use the standard ASP.NET Core cookie handler with a PostgreSQL-backed `ITicketStore` or its supported equivalent [R2]. The browser receives a protected reference to a server-side session. Do not put long-lived bearer tokens in local/session storage and do not invent a second token protocol.

Use a host-only `__Host-Harness` cookie with `Secure`, `HttpOnly`, `Path=/`, and `SameSite=Lax`. Selected defaults: 12-hour session idle lifetime, 7-day absolute lifetime, and a 5-minute fresh-authentication window for sensitive account/administrative actions. Fresh authentication re-verifies the account password. Rotate session identity at login and privilege changes. Do not extend lifetime from failed requests or background polling; handle explicit remember-me only if deliberately specified later.

Session renewal is a conditional update of an existing, unrevoked, unexpired record for the same user and security/authorization revision; it MUST NOT upsert a missing record, undo revocation, or extend the original absolute deadline. Preserve immutable creation/absolute-expiry fields independently of a renewed ticket's issue time. Configure the cookie handler's automatic sliding refresh and store integration so background traffic cannot renew interactive idle time. A response finishing after logout, account switching, or privilege change cannot revive the old session. Explicitly retire the prior session and create a fresh internal key and browser-context UUID at login/privilege transitions: the framework's session-store sign-in path can otherwise renew an existing key [R2].

Every protected request checks the session’s revocation/expiry, captured credential/security stamp or revision, and current account state/role/authorization revision. Prefer a direct indexed PostgreSQL check initially. Do not rely solely on a role claim or periodic security-stamp validation captured at login. Persist and protect Data Protection keys across server replacement, restrict them to the trusted application, and back them up with the database. Use a stable per-instance application discriminator; do not share cookie keys across Harness installations [R2–R3].

Temporary password lockout limits authentication attempts but does not suspend cron or device work. Use a combined username/account and source-rate limit; derive client address only from the configured trusted proxy. Default account lockout is 10 failed password attempts followed by 15 minutes of login lockout. Independently rate-limit unknown usernames, invitation redemption, and recovery to prevent enumeration and resource exhaustion. Return bounded, generic errors; never log submitted credentials or token-bearing URLs.

### 6.2 Origin, TLS, and request handling

Browser authentication requires the configured HTTPS origin, including correct hostname and effective port. Plain HTTP may redirect safe browser navigation to HTTPS; it MUST NOT accept authenticated mutations or act as an anonymous owner endpoint. Maintain the companion's self-signed-root/browser-trust deployment where applicable. An application session cookie is not a device certificate and uses separate key material. Before first login on a new browser/device, the operator distributes the public root certificate and verifiable fingerprint through an approved trusted channel and establishes browser trust. Obtaining that public trust artifact must not require an existing user session; it grants no private API or configuration authority. This avoids a login/trust bootstrap cycle without changing the certificate hierarchy.

Retain both existing proxy-admission families: the browser key admits owner APIs and the distinct companion key admits only `/api/companion/*`, with only the existing minimal health probes exempt. The browser proxy cannot forward trusted device-identity headers; the companion proxy replaces those headers and cannot admit owner routes. Neither key is a human session or device proof. Strip untrusted identity/forwarding headers and trust only configured proxies. Login/recovery/activation remain public in application authorization terms but still arrive through the approved browser transport [S2, S4].

Extend `OwnerOriginGate` in place with the authenticated-origin contract. Its current Origin fallback compares hostnames without scheme/port and permits headerless non-browser requests; neither behavior is user authentication or sufficient CSRF protection. Preserve hostname/rebinding refusal, then validate the effective configured HTTPS origin and antiforgery/session context. Machine routes retain their separate proof rules and do not acquire browser authority from an Origin exception.

The current Kubernetes browser front door terminates its own TLS behind a load balancer; `ManageIngress` is false in the checked-in deployment. Keep that supported path and the separate companion mTLS front door. Once multi-user authentication is enabled, reject disabling the only supported browser HTTPS origin unless a validated replacement HTTPS origin is already configured. Hostname changes reconcile public-origin, origin checks, recovery/invitation links and configured OAuth redirects; establish a fresh session at the new origin rather than copying host-only cookies or downgrading to HTTP. Bootstrap/operator recovery remains a separate restricted path. A companion-hostname overlap does not establish browser-origin overlap [S4].

Use ASP.NET antiforgery protection for browser mutations, including login and logout, and validate expected Origin/Fetch Metadata where appropriate. SameSite cookies are not the only CSRF protection. Every private browser stream handshake/reconnect requires current session authentication and its originating expected-session context; browser WebSockets also require the exact allowed Origin. Do not place browser session tokens in query strings. Native companion endpoints use their distinct device/bootstrap authentication, not browser-origin exceptions.

Use framework validation for local return URLs. Generated activation/reset links use the configured public origin, never an arbitrary Host header. Browser-session API failures return JSON `401` for no valid session and `403` for a missing role; do not return a successful HTML login page to an API client. Preserve the companion machine routes' frozen status/error shapes and proof requirements.

### 6.3 Long-lived connections

Associate browser SSE/WebSocket subscriptions and private user streaming downloads/exports with session ID, expected browser-session context, user UUID, security/authorization revisions and authorized resource. Validate that originating context at every connection/reconnection; a reconnect cannot adopt a different account merely because the shared browser cookie changed. Revoke/close them on logout, session revocation, account disablement, or a relevant role change. Recheck authority before publishing delayed private responses/frames and before accepting effectful input. Stop further controlled delivery after the invalidation boundary; bytes already sent cannot be recalled. A stream authenticated once is not perpetual authorization. Machine WSS uses its device proof, immutable stored owner, connection generation and account-state checks; browser logout does not terminate that separate maintenance/unattended-work authority.

The account owner can list and revoke their sessions. Logout revokes the current session server-side, clears the cookie, and triggers frontend teardown. Logout-all revokes all browser sessions. Neither action implicitly cancels legitimate durable autonomous work; section 16 distinguishes session and account authority.

## 7. Authorization contract

### 7.1 Fixed role matrix

| Operation | Active User | Active Administrator |
|---|---|---|
| Chat, coding projects, saved agents, Cron, Memory Wiki, Skill Library | Own resources | Own resources |
| Account security, notification preferences, personal usage | Own account | Own account |
| Device enrollment, status, artifacts, and tools | Own devices | Own devices |
| Consume approved providers and MCP tools | Own runs using shared services or own native providers | Own runs using shared services or own native providers |
| Configure/connect native Codex and Claude Code | Own native providers only | Own native providers only |
| Settings, shared provider/MCP/Cloak authentication, language-pack management, global policy | Denied | Allowed |
| Create/manage channel bindings and native participant allowlists | Denied | Own bindings and targets |
| Direct Cloak/channel tools | Denied | Within owned configured scope |
| Accounts/roles/session-revocation/per-account network allowlist administration | Denied | Administrative metadata/actions only |
| Another owner's private resource | Denied | Denied |

Define named policies for authenticated active accounts and for Administrator. Require authentication by default on application routes, with a small reviewed list of public authentication/health and separately authenticated machine routes. No feature-default or override framework is needed [R7].

### 7.2 Request and execution identity

`CurrentIdentity` becomes request-scoped and immutable after authentication. Background services receive explicit immutable execution context containing the owner UUID, originating run/scope, authorization revision, origin type, and any fixed node restriction. They must not read an ambient browser identity or retain an administrator request's identity in a singleton.

For a private operation, require current account authority, operation permission, resource ownership, and existing narrower execution scope. For a global configuration operation, require current administrative authority. Never write `isAdmin || isOwner` for private content. Raw owner IDs from clients and model tool arguments are rejected or ignored as authority; resolve owner from the authenticated session or persisted authorized lineage.

Nested references need matching ownership: conversation/agent, job/run, project/worktree, attachment/conversation, child/parent run, device/artifact, binding/private target, and every personal native-provider reference. Global non-native provider/MCP references use their explicit instance-service contract. Foreign private IDs return the same not-found result as absent IDs, including provider/authentication status, exports, previews, cursor continuation, and cancellation.

### 7.3 Agents and tools

Model tool execution derives authority from the admitted run, never from instructions in model output. Administrative tools are unavailable to User runs and denied independently at dispatch. MCP tools that consume an approved service do not grant MCP configuration or OAuth-management authority. Cron and subagents inherit the owner and narrower scope; they cannot promote themselves or change execution owner.

Retain existing policy ordering, plan/build restrictions, deny rules, idempotency records, and normal model-visible error receipts. A denied action must not be silently rerouted to another user, node, provider credential, or server process. Account/role checks apply at admission and again before effectful dispatch after asynchronous waits.

## 8. PostgreSQL isolation and background data access

### 8.1 Ownership plus RLS

Keep explicit owner predicates and composite ownership constraints. Add PostgreSQL row-level security to private tables as a backstop against missing predicates [R4]. Protect both row visibility (`USING`) and inserted/updated ownership (`WITH CHECK`). Derived rows without a redundant owner column must be protected through an enforced owner-bearing relationship or be given an owner column where that simplifies correct policies.

Use a runtime database role that is not a superuser, table owner, or `BYPASSRLS`. It must not alter policies, grant itself privileges, truncate protected tables, or inherit the migration role. Apply `FORCE ROW LEVEL SECURITY` where appropriate and verify the actual grants. RLS does not protect against a compromised trusted application choosing another owner context; it protects the integration from accidental unscoped access [R4].

Introduce one small owner-transaction facility around the existing Npgsql data access. It begins a transaction, sets a transaction-local owner value on that connection, executes owner-scoped operations, and commits/rolls back before returning the connection. Missing context denies private access. Never use a process-global owner or a session-level setting carried through the pool. Pass explicit transaction/context to store methods; do not hide the dependency in thread-local state.

The policy concept is:

```sql
owner_user_id = NULLIF(current_setting('harness.owner_user_id', true), '')::uuid
```

This illustrates the owner predicate, not a migration to paste unchanged into every table. Supply validated UUIDs with parameterized `set_config(..., true)` inside the same transaction. Inventory every table, policy, trigger, security-definer function, view, generated projection, and maintenance query. Fix search paths and grants on any privileged functions. A foreign-key uniqueness error must not expose another owner's private metadata.

### 8.2 Global and authentication data

Account lookup before login, session validation, administrative account metadata, instance configuration, and runtime/device routing metadata have deliberate non-content access paths. Machine entry points use bounded enrollment/device/challenge lookup and proof validation before adopting the stored owner; they do not require a browser identity or expose a general private-row bypass. Keep internal authentication repositories separate from public account DTOs; authorization code must not return hash/token columns. Instance trust/hostname maintenance reads only its global state and the minimum cross-owner device lifecycle projection, then performs bounded owner-scoped maintenance [S9].

Private content access through global service selection must still enter an owner transaction. Avoid a generic `system=true` switch or null-owner bypass on ordinary store methods.

Provider visibility is the fixed union of enabled global non-native services and the caller's own native configurations. Use matching-owner foreign keys where possible and explicit database-enforced reference validation where a private row may select either scope; a simple provider-ID foreign key alone cannot enforce that union. Provider-table policies distinguish public consumption projections from private native rows and administrative mutation. A private provider never becomes visible because its owner is an Administrator. Preserve historical snapshots without granting access to current foreign configuration.

### 8.3 Workers and schema authority

For the first single-server implementation, system schedulers can enumerate account IDs/status from administrative routing metadata, then claim due work in a bounded owner transaction. Use fair paging/rotation and existing durable leases; no privileged cross-owner content-query role is required. Disabled/deleting accounts may be visited only by explicitly defined settlement, retention, deletion, or configuration-reference maintenance for an approved global service removal. Disabled accounts may also receive section 15.4's restricted device maintenance; deleting accounts' devices are revoked. Such maintenance uses bounded owner transactions, serializes with account purge, does not reactivate the account or start model/tool work, and cannot recreate content already purged by account deletion.

Retirement cleanup also enumerates existing owner-attributed journal records after an account row is gone; it must not depend solely on paging active users. Preserve the journal's no-parent/account-FK invariant, transaction-local owner isolation and minimum exact-copy/capture evidence. Its system maintenance path can settle approved cleanup without restoring the account, authorizing model work or recreating purged private rows [S11].

Preserve efficient indexes for owner/due-time and existing row-lock/lease semantics. Do not hold a database transaction while waiting for a model, network service, Kubernetes API, process, or native device. Claim/revalidate around those waits. A crash cannot discard a durable due event just because its execution Pod was absent.

Refactor the existing `DatabaseInitializer` into one canonical schema/version/data-migration path, invoked only by an explicit deployment mode/job with separate migration credentials. Remove its configured trusted-LAN identity UPSERT, `CurrentIdentity.Set` and normal-startup per-user provider imports; merely moving the current initializer into a job would preserve those wrong semantics [S1, S5]. Bind the original UUID only through operator bootstrap. New-account private-agent/preferences provisioning belongs to the account-lifecycle owner transaction. Convert `provider_registry_imports`/provider bootstrap into an idempotent once-per-instance deployment-configuration import, preserving import flags, stable service IDs and operator edits; neither migration reruns nor new users reimport shared services into owned rows. The serving process validates schema compatibility with restricted runtime credentials and never receives the migration secret. There remains one migration implementation; do not introduce parallel EF migrations. Serialize schema changes with the existing migration guard or a dedicated database advisory lock. Apply privileges and RLS before opening multi-user traffic.

## 9. Settings, providers, and integrations

### 9.1 Settings classification

All Settings management routes require Administrator. Keep shared providers, MCP, Cloak and instance policy there. Account contains personal security/preferences/notifications, private usage, and a Providers panel limited to the owner's Codex and Claude Code configurations/authentication. Reuse the existing native-provider forms and flow components with this scope; a hidden Settings controller is not the personal-provider interface.

| Existing category | Implementation scope |
|---|---|
| Non-native providers and instance defaults | Shared catalog/credentials and capability-qualified defaults; Administrator only. |
| Native Codex and Claude Code | Own configurations, native sign-in/status and optional default Chat preference in Account; no cross-owner administrative access. |
| MCP servers and authentication | Instance connection definitions, approved schemas, trust decisions, and shared credentials. |
| Cloak accounts/connections | Instance connection definitions and protected native account state. |
| HTTPS, runtime/context defaults, language packs | Instance policy and infrastructure configuration. |
| Web Search | Instance provider credentials/defaults and permitted service behavior; results remain private to requesting runs. |
| Global command templates | Instance templates available to authorized conversations; template execution uses the requesting owner's scope. |
| Deny rules | Instance global rules, which Administrators write and every account reads. Each account, whatever its role, manages the rules of its own agents and projects (Account → Rules for a User, Settings → Rules for an Administrator) and tests against the rules that bind it; no account sees another's. Narrower rules cannot relax global restrictions. |
| Storage governance | Instance policy and aggregate health; per-user private usage is projected through Account without content-bearing global reports. |
| Notifications/attention | Owner preferences/subscriptions in Account; global delivery configuration remains administrative. |
| Project GitHub upstream and remote-storage credentials | Existing private Coding features, with section 12's storage admission; independent of provider/MCP management. |

Audit management endpoints outside `/api/settings` too. Shared provider/MCP/Cloak authentication, language-pack operations, commands, global rules, Web Search and storage policy require Administrator. Personal native authentication and diagnostics require the exact owner. A page URL is not the permission boundary.

Expose a small authenticated client-bootstrap projection containing the user's identity/role, safe runtime display values, approved model/service summaries, and own resource readiness. Do not return the full administrator Settings DTO to Users merely because Chat previously loaded it. Credential values, sign-in challenges, private filesystem paths, and raw provider configuration are excluded.

### 9.2 Provider scope and native execution

#### 9.2.1 Fixed scope and selection

Use one provider registry with scope fixed by the canonical provider kind [S5]:

| Kind | Configuration/authentication owner | Execution location |
|---|---|---|
| `codex`, `claude-code` | Private Harness owner, for both User and Administrator accounts | That owner's native-worker container |
| Every other approved provider kind | Instance, administrator-managed | Existing trusted server adapter |

Native kinds MUST have an owner UUID; non-native kinds MUST be instance-scoped. Enforce the invariant in schema and service validation. Do not offer a shared-native variant, user-selected scope, or personal non-native/API provider. Native provider configuration fields are limited to the existing supported name/model/effort/timeout/enabled options and the supported native authentication choices in section 9.2.3; binary/version, command arguments, environment, home paths, endpoints, plugins, and local MCP configuration are not user settings.

A consumer may resolve an enabled global non-native service or its own native provider. Preserve stable provider IDs, model capabilities, configuration revisions, usage attribution, and historical snapshots. Audit every provider join/reference, including projects, cron, channels, subagents, memory/skill maintenance, compaction, and deletion. An owner UUID or native login ID supplied by a client never selects another account. Missing authentication yields an owner-sign-in-required result; a disabled/unavailable service yields an explicit unavailable result. Never switch credentials/providers silently.

Instance defaults reference only global non-native providers with the required advertised capability. Personal Account preferences may select a default Chat provider/model from the visible union; existing private conversation/project/cron/binding selections use the same visibility checks. Do not introduce a personal override matrix for all maintenance purposes. Native sign-in does not imply embedding, speech, image-generation, compaction, or private-function capabilities; retain the actual adapter-purpose checks. Global auxiliary defaults remain responsible for those workflows where supported [S5].

#### 9.2.2 Native worker and control boundary

Run both native provider implementations in one fixed native-worker container alongside the execution container in each owner Pod. Reuse the current compiled application, provider interfaces, pinned vendor binaries, and Docker build stages with a dedicated worker entry mode. Move every native launch there, including version probes, authentication status/login, catalog discovery, inference, cancellation, and credential-writer reconciliation. Remove main-server native launches, global native account/runtime singletons, and global native warmup. A worker may keep its own idle native host process, but launches are lazy and operation-driven.

The main server owns database access, human authorization, canonical history, provider selection, accounting, and tool dispatch. Extend the existing authenticated Unix-socket control with a narrow typed provider bridge: authentication operations, bounded catalog/status requests, model requests/events, matched tool callbacks/results, and cancellation/settlement. Reuse existing provider DTO validation, IDs, ordering, deadlines, media/event limits, and backpressure. Do not add an arbitrary CLI/JSON-RPC proxy, provider-host TCP service, per-user Kubernetes Service, or second orchestration layer.

Bind each operation to instance, owner, provider kind/configuration revision, server-admitted run/job/operation and any initiating browser session, native authentication generation, Pod UID/generation, and exact native container identity. Interactive authentication additionally requires its initiating session. The server derives these values from admitted authority and the selected connection. Worker responses cannot choose an owner, target node, tool permissions, or new run. Accept callbacks only against a matching server-admitted operation, advertised tool and valid correlated call ID; authorize and record tool dispatch on the server. Transport loss preserves dispatched/unknown-effect evidence and cannot replay an effectful callback. A disconnected browser poll does not prove the native operation stopped.

The native worker mounts only its owner's native state, its own control leaf, and bounded private temporary storage. It has no real project/workspace mount, execution-control token, shared service credential, database/proxy/cluster secret, or other owner's state. Use a managed native working directory within its private state, replacing the actual project cwd in native process startup and Codex thread-start/resume, configuration-read and turn-start arguments. Changing only process startup cwd is insufficient. Keep the canonical project/root/node context and its continuation checks in Harness; supply composed instructions and owner-validated model inputs through the bridge. Preserve each adapter's supported input capabilities: Claude supplies composed text and inline images; Codex already supplies inline tool-result images, which does not imply new direct user-image support. Use content/data inputs where supported; if a pinned API requires a local media file, stage only validated bounded bytes in native-private temporary storage and retire them after use. Do not send model-selected host paths, mirror workspaces, or introduce a remote filesystem API [S5, S10].

Preserve the current disabled native builtins, Codex no-environment controls, and Claude safe/restricted/empty-configuration, disabled-hook/memory, composed-input, and exact callback restrictions. These maintain Plan/Build, deny rules, project scope, selected companion node, and tool receipts; moving a CLI into a Pod does not authorize a second untracked execution path. Native project/plugin/MCP discovery and implicit local file expansion must not bypass that contract, including after migration or resume [R20]. Cross-user/main-server containment is enforced by Pod/container mounts and credentials, rather than by assuming those CLI flags form a tenant sandbox. Prove the actual pinned binaries with the selected no-workspace layout before enabling them.

#### 9.2.3 Personal authentication and persistent state

Use one private native home and authentication/admission gate per `(owner_user_id, native_kind)`. That owner's model presets share this home; do not duplicate credentials per preset or implement multiple native accounts of one kind per owner. Preserve the complete vendor state layout, including `HOME`, `CODEX_HOME` or `CLAUDE_CONFIG_DIR`, required private temporary paths, refresh state, native sessions, and durable authentication-generation evidence. Native credentials remain managed by the unmodified official CLI; do not extract them for a generic HTTP adapter [S5, S10, R22].

Only the authenticated owner can start, inspect, submit to, or cancel that owner's native sign-in. Bind the login record to owner, provider kind, initiating browser session, expiry, and worker generation before dispatch. Require fresh owner authentication to start/replace a native sign-in or explicitly erase established credentials; follow-up steps validate the still-current initiating session and bounded flow without repeatedly prompting on polls. Another Administrator has no exemption. Use the existing Codex device-code and Claude browser-link/authorization-code flows; return only the owner-scoped challenge and forward the code to its exact pending native process. Keep codes out of persistence, logs and command arguments. These flows need no public Pod callback port [R22]. Preserve their bounded expiry (currently 15 minutes). Native credential choices, including an owner's own API key where the client supports it, stay inside that private native client and grant no access to shared provider Settings. Any different authentication flow requires its own concrete lifecycle/credential contract before release; do not assume it inherits these protocol details.

Retain the existing owner/kind admission semantics: native-use leases may coexist where the adapter permits, while managed sign-in/account replacement excludes conflicting users/writers. Different owners do not share a lock or credential generation. Logout/session revocation closes that session's interactive controls and cancels/settles its pending login; it does not erase established native credentials or stop intentional autonomous work. Demotion retains personal native-provider access after fresh login. Account disablement blocks new native admission and settles admitted work.

Cancellation, expiry, or demotion cannot promise rollback of a native credential publication. Preserve qualified process retirement, settled I/O, actual-account reinspection, authentication-generation updates and unknown-writer quarantine. A possibly live/unretired writer blocks new writers and Pod replacement until retirement is proved; a new Pod is not an escape from that uncertainty. Distinguish this from an unresolved authentication generation after the writer is conclusively retired: that durable marker blocks inference and continuation reuse, but does not by itself pin compute or prevent the adapter's supported owner-authorized sign-in recovery. Preserve the marker across Pod replacement; account-presence inspection cannot invent a known generation. A stopped Pod is not a signed-out account [S10].

All native session/rollout/trace files remain private owner data. Include them in bounded retention, settled account deletion, migration and protected backups. Removing one provider preset follows the existing configuration-deletion behavior and does not erase the owner/kind account used by other presets. Explicit account-state removal, when supported, must settle every reader/writer of that home; owner deletion removes all its native homes only after settlement.

#### 9.2.4 Catalogs, continuations and deletion

Native status/catalog inspection can launch processes. Passive bootstrap, Account-page polling and catalog display use owner-scoped last-known metadata with verification time and stopped/unknown status; they do not wake Pods or assert current authentication. Explicit owner refresh and actual native inference may wake the Pod and perform live validation. Key caches by owner, native kind, configuration/authentication generation and relevant image/model context. Do not publish private account identity, entitlements, continuations, activity or errors into a global provider catalog.

Native inference is live Pod work even without tool calls or when every tool targets a companion. Its provider placement does not change the fixed tool node. Keep native account generation distinct from Pod/container generation. Persist canonical history and native state, but reuse a native continuation only when its existing scope checks pass. The current Claude continuation identity includes runtime/account identity; after replacement, reconstruct fresh native context from settled canonical history when continuation reuse cannot be proven. This is normal context reconstruction, never replay of prior tool effects or a switch to another provider [S5].

Current provider disablement blocks new dispatch, including queued work with older snapshots. Credential/configuration changes preserve historical attribution and deliberately invalidate incompatible continuations. Provider deletion preserves active-work blockers, replacement/default rules, project/conversation updates, cron/binding revisions, private notifications and past snapshots. Fence new dispatch and new/changed references to the retiring provider before cleanup [S5].

Personal provider deletion processes only that owner's dependencies; an explicitly chosen replacement must be its own supported native provider or an approved global service. Global provider deletion processes affected owners through bounded owner transactions, serializes with account purge, and retains durable progress/reconciliation. Its automatic cross-owner reference updates may use only an approved global replacement, never a person's private native account. Administrative previews expose safe aggregate impact. Do not drop private predicates or use the requesting administrator as another owner's identity.

### 9.3 Shared MCP configuration and private execution

Convert MCP service definitions, static credentials, OAuth tokens, administrator-approved tool/prompt definitions, static capability metadata, schema/trust decisions, and global enablement to instance configuration. A User can select and consume approved tools in their conversation but cannot register a server, change endpoints, approve a changed schema/read-only annotation, widen trust, or replace shared credentials. The owner may inspect/reconnect only its own consuming session under the currently enabled approved configuration, including recovery after the existing reconnect limit. This cannot reconnect another owner, authenticate shared credentials or publish discovery into the global registry; changed definitions stay quarantined for administrative approval [S6].

Dynamic resource listings/URIs/templates, argument completions, subscriptions, cached contents, and results remain consuming-owner state unless an item is explicitly defined as shared configuration without user-session data. Discovery or a list-change notification from a user's live session cannot publish that user's resource metadata into the global catalog or an administrative status DTO. Global definition approval uses a controlled administrative discovery flow; owner-specific discovery is never automatic declassification.

Retain client/transport state partitioning by `(consuming_user_id, server_id, configuration_generation)`, including wire sessions when the selected MCP transport/version uses them. Do not replace the existing owner/server connection key with one unrestricted instance-wide client. Responses, progress, notifications, cached resource contents, pending calls, elicitations, subscriptions, and reconnect state must be routed to that owner. A global service display status must not contain a different user's call error/body.

OAuth refresh coordinates once per global credential generation, with a lease/concurrency check around rotating refresh tokens. User connections must not independently spend the same rotating refresh token. User-side `needs_auth` is an administrator-action-required condition. User elicitations may answer their own tool request, but cannot perform a shared credential or trust change.

Administrative OAuth callbacks validate state, PKCE, configured issuer/redirect URI, initiating session/administrator, and current configuration generation. An unrelated browser, demoted administrator, stale callback, or callback for a replaced server cannot overwrite shared tokens. Reuse the protocol library and existing OAuth validation; do not implement a second OAuth stack.

Private sessions separate Harness results; they do not change the external permissions of a shared MCP credential. Administrators are responsible for the authority they expose through a shared integration. Harness MUST NOT publish its private database, parent workspace tree, or other users' files through an unrestricted shared MCP service. If a service supplies user-specific remote state, require its actual per-user authorization rather than assuming session separation provides it.

### 9.4 Shared tools and mutable global configuration

Global configuration mutation is administrative and audited. Avoid whole-configuration dumps in logs. Secrets are write-only/masked in UI responses and protected at rest; rotation changes a credential generation. Creator deletion does not cascade-delete a shared service, default, or secret required by other users.

Apply a coordinated lifecycle to global MCP and Cloak services as well as providers. Before disablement, deletion or credential/endpoint/native-account replacement, fence new references/dispatch, invalidate all affected owner sessions and stale authentication callbacks, and settle/cancel admitted calls and unsent delivery. Replace the current owner-keyed connection-close and broad private cascades with bounded affected-owner maintenance. Preserve canonical private histories, explicit unavailable selections and minimum uncertain-effect/transport tombstones; do not reroute old work or erase its evidence. Cleanup serializes with owner purge and remains resumable after interruption. A credential change advances its generation without republishing an old callback/result [S6, S7].

A system template or integration-selected instruction runs under the consuming owner's permissions. Text can influence a model, but cannot select a new owner, override a denied route, or promote a tool to administrative authority. Preserve existing continuation-fingerprint rules when catalogs/prompts change; the selected node going online/offline does not itself mutate a stable tool schema.

## 10. Cloak connections and channel bindings

### 10.1 Chosen ownership

Cloak connections and Cloak-native authentication are instance Settings managed by Administrators. Each binding is owned by its creating administrator and has that owner's private agent, conversation, project, and optional device. Another administrator can disable or reconfigure the shared connection but cannot browse that binding's private content or select its private targets.

All binding-management operations require both Administrator and binding ownership. The native participant allowlist belongs to the binding. An ordinary Harness User has no direct Cloak tools or channel-management API access. If that person speaks to a public bot, they participate under the administrator-configured external binding's authority; this is not a login to their private Harness account.

Do not impose a new private-context or separate-bot-agent rule. The administrator deliberately chooses the agent, scope, native audience, allowlist, and public/private deployment. Existing multi-user speaker labeling and voice collection/trigger distinctions remain intact. Native display names and matching emails never establish Harness identity. A binding may resolve its owner’s native provider under section 9.2.1.

### 10.2 Route before assigning owner

The baseline copies the connection owner's UUID into inbound events. With global connections, replace this with binding-derived routing:

1. Validate the event from the authenticated global connection and normalize its exact native address through the adapter.
2. Resolve the current unique binding route for that connection/address.
3. Require an enabled route and an active Administrator binding owner.
4. Apply the existing native participant and operation authorization.
5. Persist the admitted receipt with immutable binding ID, owner UUID, route generation, native identity, and event identity.
6. Perform subsequent private reads/admission under that owner context.

The current exact address is `(account_id, native_scope_id, native_conversation_id, native_thread_id)` with null-safe scope/thread equality. Enforce uniqueness across the instance, independent of owner, using a database constraint that preserves those semantics. A collision with another administrator's binding returns only that the address is occupied; no private agent, owner, project, or conversation label is returned.

Because owner is not known before routing, use a small explicit internal routing projection containing only account/address, binding ID, owner UUID, route generation, and enabled state. Maintain it transactionally with the private binding and constrain its owner/binding relationship. It is not a public directory and does not bypass private-content RLS. A fixed route resolver reads this projection; it cannot enumerate private binding bodies.

Deduplication of transport events must be global to the authenticated connection/event key, not only `(owner, account, event_key)`. Preserve a compact receipt/tombstone mapping to the original owner and route generation. Otherwise a replay after rebinding could execute under a new owner. Retention must cover the supported adapter replay horizon; reject events whose provenance is too old/ambiguous to establish their binding generation. Stored unbound messages are never automatically reinterpreted as newly authorized work.

### 10.3 Lineage, lifecycle, and delivery

Forum children, voice batches, replies, edits/deletions, canonical-conversation rotations, subagents, media, and outbox rows retain the original receipt's owner and route generation. Changing a global connection's authenticated native identity or endpoint requires the existing identity-generation reconciliation; native-address strings alone do not prove the same destination after account replacement.

A binding can select only its owner's agent/project/conversation/device. Preserve each binding's configured “Restrict to this node only” choice, defaulting to enabled, and cron's fixed selected-node scope. An unrestricted binding may reach only its owner's eligible nodes. Descendants inherit the admitted scope; channel input and raw job/session IDs cannot widen it. Closing or replacing a binding fences old delayed input and unsent output. An outbox retry cannot adopt the latest binding owner or destination merely because a native address matches.

Demoting or disabling the owner suspends their bindings, fences channel-originated work, and prevents unsent outbox effects. Re-promotion does not replay cancelled/uncertain messages; explicit owner re-enablement resumes new eligible events. Ordinary private Chat and Cron remain available after demotion to User, subject to their own active-account authority.

Deleting an owner does not transfer bindings or bot transcripts to another administrator. Global connections survive creator deletion. Operational diagnostics may identify a disabled route by opaque ID and status without exposing its private transcript.

## 11. Private content and derived state

### 11.1 Complete the graph

Audit each source of user content, not only visible section endpoints: conversation summaries/compaction, reasoning, goal ledgers, tool traces, media previews, staged uploads, edit/rewind histories, coding branches/worktrees, diagnostic results, archived executions, search indexes, pending questions, exports, and retention jobs.

All private queries and effects require owner plus the existing resource scope. That includes download range requests, preview/thumbnail routes, attachment provenance, derived-media cache/jobs/transfers, bulk exports, search cursors, job cancellation, tool-result reopening, and child conversation links. Signed or opaque URLs are not authorization by themselves; private downloads require a valid owning session or an explicitly scoped internal transfer capability.

A new account receives no prior memory, learned skill, provider continuation, project, browser profile, or device registration. Common shipped templates are product configuration; learned procedures are private data. Skill reuse remains across the same owner's agents. Semantic retrieval filters by owner in the database/vector query before selecting candidate content, not after returning global matches to the model.

### 11.2 In-memory and provider state

Inventory dictionaries, gates, caches, broadcast hubs, deduplication keys, cancellation sources, file locks, provider handles, and runtime clients. Key private state by owner and any required resource/generation, or document a proven globally unique resource ID plus an ownership check before every lookup/use. Deliberate instance-wide admission/configuration coordination gates, including media memory/compression scheduling and shared OAuth refresh, remain global; they hold no unpartitioned private result/session cache, and every admitted private item retains its owner. A key that merely happens to be a UUID is not sufficient authorization.

Provider continuation/compaction state remains owner and execution-scope specific. On account switch, configuration changes, or scope changes, do not reuse another owner's native handle. Background summarization, memory curation, learning, embedding maintenance, and media compression carry the original owner; global service credentials do not change that attribution.

Preserve embedding-space fingerprint/generation guards when the embedding provider becomes global. Separate the consuming owner from provider identity: sample/rebuild private vectors only in that owner’s transaction, serialize one shared provider fingerprint/generation transition against configuration edits, reject stale vector commits, and schedule bounded fair reindexing for every affected owner. Equal dimensions do not establish the same embedding space. Searches must never compare incompatible generations or expose another owner’s sampled/rebuilt content [S12].

User-created executable content, HTML previews, markdown links, and attachments must not acquire the Harness web origin's scripting authority. Preserve safe rendering, restrictive content headers, and sandboxed/untrusted previews. Do not mount user output as privileged application static assets.

### 11.3 Retention and capacity

Apply capture/media/attachment quotas to the owner as well as any instance ceiling. Preserve companion capture age/byte limits and pin active reads/admissions against deletion. Retain one server-wide weighted `MediaMemoryGate` with bounded waiters while adding owner attribution/fair budgets; do not multiply its memory allowance per execution Pod or release a media lease merely because its tool returned. Preserve the lease through the supported model-consumption boundary [S11]. Keep the existing server-side compression admission guard (`MediaAdmission._oneJob`) instance-wide before owner dispatch; a runtime-local `MediaCompressionRunner.OneJob` cannot bound all user Pods. Private usage DTOs contain only the caller's data. Global dashboards can show capacity and aggregate workload counts, not private paths, filenames, prompts, or conversation titles.

Quota pressure never evicts another owner's required execution receipt or creates a deduplication gap that authorizes replay. Keep compact settlement/revocation tombstones separately bounded. Purges must traverse only validated owner roots and join owner constraints in database operations.

Preserve managed attachment retirement's durable owner-attributed journal, capture intent and exact-copy cleanup contract [S11]. It intentionally has no parent/account cascade: deleting rows or an account must not discard evidence of staged originals or private quarantine copies. Keep `.harness-retirements` service-owned and outside every Pod-mounted user subtree. (Implemented deviation, 2026-11-06: a copy in a remote project's worktree is captured on that share, in `projects/<id>/worktrees/.harness-retirements`, because capture is a rename and cannot cross the mount; no sandbox policy grants that directory. See [media.md](../media.md#retiring-staged-copies).) Disabled/deleted-owner cleanup uses a narrowly scoped maintenance path and may finish from a verified captured copy; missing original roots, absent accounts or removed database rows are not physical-cleanup proof. Retain unresolved receipts and report settlement accurately.

## 12. Filesystem and persistent storage

### 12.1 Owner roots

Under the configured host workspace root, store each user's data beneath `users/<user_uuid>/`. Inside that subtree preserve the current agent/project layout. The execution container mounts exactly this subtree at `/workspaces`, so existing root descriptors still map to `/workspaces/<agent_uuid>` and `/workspaces/projects/<project_uuid>/...`.

The server resolves owner before selecting a filesystem root. Update all direct `WorkspaceSettings`, execution-root, attachment, coding, language-service, git, storage-governance, preview, media admission/compression/transfer, retirement and cleanup consumers. Do not fix only the shell endpoint. The model never selects a host path, Pod name, control directory, owner UUID, or lifecycle generation.

Parent directories and mount targets must be protected from command-controlled rename, replacement, symlink, and hard-link attacks. Preserve the existing secure descriptor/path-opening and same-filesystem atomic-publication rules. Runtime-root preparation accepts only canonical server-derived UUID paths under configured prefixes. No user-authored PodSpec or arbitrary mount input is accepted.

The trusted server can access managed parent storage for orchestration; owner Pods cannot. Mount no other owner's state, shared provider credential, channel state, database secret, storage-helper socket, CA key, cookie keys, or proxy key into an owner Pod. The execution container mounts only its workspace/tool/control resources; the native worker mounts only its native state/control/temp resources. Shared tools are read-only, administrator-installed code. Writable homes and caches follow the lifetime inventory below.

Use one reviewed execution image with the supported common tools/toolchains already installed, supplemented by the existing read-only administrator-managed language packs. Reuse the current Dockerfile/catalog rather than installing system packages at each cold start or copying a complete operating-system/toolchain tree into each user's storage [S3]. Intentional owner-installed tools remain within that owner's workspace and execution permissions.

| State | Persistence contract |
|---|---|
| Projects, repositories/worktrees, authored files, useful `.home` configuration, intentional `.tools` installs | Persist in the owner subtree across idle stops, Pod replacement, and image updates. Preserve application data inside these directories; do not classify an entire home as cache. |
| Common system tools and administrator-managed language packs | Image/read-only shared installation; no per-user persistent copy is required. |
| Pod-local `/tmp`, `/dev/shm`, process state, and live PTY/browser handles | Disposable after generation settlement. Preserve separately designated browser artifacts/configuration under their existing owner retention contracts. |
| Rebuildable package/project caches and the existing persistent `.tmp` scratch | Use explicit bounded retention/reclamation rules. Retaining useful owner caches is allowed; do not make them unbounded or silently change the current persistent `TMPDIR` contract. |
| `.harness` journals, outputs, execution receipts, and control-root settlement evidence | Retain for their existing recovery/retention contract; preserve unresolved-effect evidence regardless of idle shutdown. |
| `.harness-media/{jobs,derived,transfers}` | Owner-scoped paths, cache identities and accounting; bounded compression/transfer roots admitted through existing descriptors. No cross-owner content-addressed cache or private-result reuse. Retire only after active readers/jobs and retention permit it. |
| `.harness-retirements` journal/quarantine | Protected server-only state outside mounted owner workspaces (a remote project's quarantine is on its share, beside the worktrees, as noted above); preserve exact-copy cleanup/capture evidence across Pod replacement, parent deletion and account purge until reconciliation settles. |
| Native provider homes, credentials, configuration, sessions/traces and authentication journals | Persist in protected owner-specific native storage on the same backend; mount only in that owner's native worker. Idle Pod deletion never signs the user out or erases recovery evidence. |

Preserve the shared `AttachmentStaging` seam for uploads and MCP resource/prompt media, and the live-tool media admission path. Storage acceptance and model delivery have separate budgets: the reviewed pipeline permits content-qualified image/video/WAV storage up to 256 MiB, other files up to 25 MiB, at most six files and 512 MiB per turn; model delivery independently uses the supported provider/model/administrator limit, default 25 MiB and at most the current 119 MiB JSON-bound ceiling. Larger stored inputs do not imply model support or permission to bypass compression, memory or payload checks [S11].

Inventory and document concrete paths before migration. Reclaim only identified rebuildable/scratch state after all readers/jobs have settled and the declared retention policy permits it. Pod disposal itself never authorizes deletion of meaningful user files, intentional tools, or unresolved receipts. Existing user-authored files are not automatically reclassified or purged by this storage-layout migration.

### 12.2 Selected storage deployment

The first deployment retains the current storage node and retained hostPath-backed storage. Use constrained direct hostPath mounts of the owner subtree, with `HostToContainer` propagation for approved nested project mounts. Do not rely on PVC `subPath` propagation for this contract. Kubernetes recommends hostPath or memory-backed emptyDir for mount propagation; prove the chosen mount/remount/unmount behavior on the target kubelet/runtime [R8].

Retain the configured workspace backing path, `/srv/harness/workspaces`, and node affinity as deployment configuration rather than application constants. At the original multi-node site the cutover moves the server, storage and owner Pods from `k8s-cp-01` to the larger `k8s-cp-03`; every one of them stays on that single node. Verify the expected backing filesystem/mount identity and readiness before any owner/native/control directory creation or Pod admission. A missing/unmounted/locked backing store must be unavailable; `DirectoryOrCreate` or application directory creation must not create a new empty workspace/native home on another filesystem. The user Pod does not own/delete the parent PV/PVC. Idle compute shutdown leaves persistent owner files intact. Do not advertise arbitrary-node scheduling or automatic node failover while this storage/control topology remains node-local.

Provision protected native-state roots by owner on the existing local backend, outside the subtree mounted at `/workspaces`. Each native worker mounts only that owner's leaf and gives Codex and Claude distinct private homes. Use deployment-owned paths and ownership/mode checks; do not let users select host paths. No new storage platform or per-user PVC controller is needed.

Encryption at rest is outside this release: durable storage stays on the node's existing unencrypted filesystem, and documentation records that as an operational limitation. Do not claim storage encryption from permissions, PVC declarations or TLS, and do not invent per-user cryptography. Ordinary file APIs, project scanners and workspace cleanup do not traverse native-state roots. Include native-state bytes in owner usage/retention and backup/deletion inventories.

Provision a protected host control root with owner/generation directories and separate execution/native component leaves. The trusted server mounts the parent; each container mounts only its own exact control leaf, with distinct authentication material. Neither container receives the other's socket/token. Preserve root-owned protected control files and non-dumpable supervisor protections. The server authorizes each bridge operation independently of worker output.

Use a short server-visible mount alias for that control root, independently of the host backing path. Validate every complete UTF-8 socket pathname, including owner/generation/component and filename, before accepting configuration or creating a Pod. Linux pathname sockets have 108 bytes including the terminating NUL, so each pathname must fit within 107 bytes [R19]. Prove both connections at the longest supported configured path; reject excessive lengths instead of adding a TCP fallback.

Deployment provisioning establishes protected parent paths. A fixed trusted initializer prepares only the exact owner workspace/native-state leaves and generation component-control leaves. It may run as root with only the required ownership/mode capabilities, following the existing CHOWN/FOWNER pattern; both regular containers remain non-root. Validate parent components and leaf types, use no-follow/exclusive control-file creation, and never recursively chown user content, overwrite credentials, or replace a live generation's token. Mount no shared parent/other owner's tree into the initializer. Section 14 permits only this initializer operation.

### 12.3 Remote project storage

Add owner identity to storage-helper requests and target derivation. Preserve authenticated UDS control, protected parent paths, inaccessible unmounted sentinels, no symlink traversal, and refusal when the share is unavailable. Never expose a local empty directory as fallback after remote storage disappears.

Remote roots must be explicitly approved and assigned to the owner. Users may use their private project credentials through existing Coding functionality, but cannot select another owner's mount or an instance-privileged credential. For host-mediated NFS or other shared machine-identity storage, the administrator must provision disjoint authorized roots or actual backing ACLs. Two mounts of the same writable export under one machine identity are not private just because their Harness IDs differ.

The privileged helper's kernel NFS/SMB traffic originates outside the user Pod's network policy. Validate permitted remote server/export/subdirectory and owner assignment before mounting, and test direct user-network attempts separately. Global configuration supplies infrastructure policy, not access to other users' content. A remote location intentionally shared by its external administrator retains that external sharing; Harness must not claim to override it.

Prove that mount, unmount, and replacement are visible in the trusted server and correct owner's execution container, remain invisible to other owner Pods and the native worker, and keep unmounted paths inaccessible. Planned cutover detaches old remote mounts safely before changing their target layout. Do not add a native-worker read-only workspace mirror: a simple read-only bind does not recursively protect nested mounts, and recursive read-only support has propagation constraints [R8]. The worker uses composed inputs instead.

### 12.4 Real limits

The existing hostPath PV's declared capacity is not a hard filesystem quota. Application byte accounting cannot limit arbitrary shell writes. Do not label a UI value a hard user disk limit unless the backing filesystem enforces it.

For a deployment promising per-user hard workspace limits, configure and test filesystem project quotas on the managed owner subtrees through operator-controlled provisioning. Reject enabling that promise when the filesystem cannot enforce it. This does not require another authentication service or a volume controller. Without enforced workspace quotas, explicitly report shared-disk capacity risk; retain actual CPU/memory/process/temp limits, bounded application-managed storage, capacity monitoring, and admission refusal before exhaustion. Never silently claim a hostPath capacity declaration supplies the missing limit. State exactly which filesystem/paths/bytes each hard limit covers. A local project quota does not constrain nested NFS/SMB mounts, another native-state filesystem or retained snapshots/backups; enforce those separately or report their explicit exclusion/unenforced status. Usage accounting and admission include these separate budgets without advertising one whole-account hard limit that the backend cannot enforce [R23].

## 13. On-demand execution lifecycle

### 13.1 Runtime identity and state

Manage one Pod per owner from a small coordinator inside the existing server. Its fixed template contains the execution runtime and native-provider worker as ordinary containers under `restartPolicy: Never`, not independently restarting Kubernetes sidecars. Reuse existing images/build stages, authenticated UDS, root descriptors, journals, Landlock, process supervision and settlement. Do not introduce an operator/CRD, Service, or network-control transport, or any Pod beyond these two shapes.

**Claude sign-in Pod (owner decision OD9).** While `claude auth login` is pending, the pinned client listens on a random `127.0.0.1` port (measured on 2.1.311), and containers in a Pod share loopback, so an agent command in the owner's execution container could reach it and make the sign-in fail. Claude sign-in therefore runs in a second fixed template: the owner's native-worker container alone, with the same image, security context, limits and native home, no execution container, no initializer and no workspace mount. It has its own control leaf, socket and token, and its own handshake bound to instance, owner, its identity and exact Pod UID, plus its role. The role is one fixed environment value that only this template sets; an owner Pod's worker refuses Claude sign-in with no fallback, and the sign-in worker serves nothing but sign-in and reading what it left. Codex device-code sign-in opens no listener and stays in the owner Pod's worker.

At most one sign-in Pod exists per owner, beside or without their owner Pod. It stops when the sign-in settles, expires (15 minutes) or its session ends, and on account stop. The coordinator holds it in memory only: no durable generation row claims it, so it is not a generation to recovery or reconciliation, and a restarted server deletes it as unclaimed before admitting work, abandoning that sign-in. Account stop reports not stopped, and purge refuses to retire the home, until its API object is gone and its socket refuses. It holds no slot of the maximum active Pods; section 13.6 gives its separate bound.

The fence spans Pods in three layers. The server refuses Claude work for an owner with a sign-in that may still be writing. Before the Pod starts, an owner worker already running takes its exclusive account lease, which proves its Claude processes ended (a turn still running past the bound refuses the sign-in, with nothing changed), and writes the durable unresolved mark in the shared home under it. Every worker reads that record at each Claude admission rather than remembering it, so a running worker refuses while the mark stands and learns the new authentication generation at its next admission, with no message to lose. A start that fails before the login launches takes off exactly the mark it wrote. Once a login may have launched, only a successful sign-in clears it (section 9.2.3).

Runtime clients and mutable token/fence state are keyed by owner, lifecycle generation and component. Bind both handshakes to instance UUID, owner UUID, generation, exact Pod UID, and their exact container/runtime identities. A recycled Pod name or PID does not establish continuity. Keep the model-facing tool node `harness` bound to the owner's execution container; the native worker is an internal provider component, not an additional selectable tool node.

```mermaid
stateDiagram-v2
  [*] --> Stopped
  Stopped --> Starting: Authorized work
  Starting --> Ready: Verified readiness
  Ready --> Draining: Idle or controlled stop
  Draining --> Stopped: Termination confirmed
  Starting --> Unavailable: No work admitted
  Ready --> Quarantined: Settlement uncertain
  Draining --> Quarantined: Termination uncertain
  Unavailable --> Starting: Safe explicit retry
  Quarantined --> Stopped: Termination or fencing proved
```

`Unavailable` does not itself prove an existing Pod is gone. Retain its identity and block replacement until its termination is established. Quarantine is owner-specific; it does not make other users' runtimes available as substitutes.

### 13.2 When to start

Start lazily for authorized shell/PTY/browser/git/language work, actual native Codex/Claude inference, native sign-in, or an explicitly requested live native account/catalog refresh. Shared non-native inference and companion tools alone do not require the Pod when there is no execution-runtime dependency. Automatic media compression uses `IExecRuntime.CompressMediaAsync` and therefore acquires the same owner’s execution component and Pod admission, including for companion-produced media. Harness-side file I/O or a `node_copy` endpoint alone does not require a Pod; follow the actual implementation dependency [S11]. A native provider requires its Pod even with no tool calls or a fixed companion tool target; this does not grant permission to execute tools on `harness`.

Harness web login, passive polling, history browsing, cached capability/catalog display, future cron timestamps and device heartbeats do not start Pods. Safe server-side file reads may use the validated owner root. Display stopped native status from owner-scoped last-known metadata; actual native dispatch reacquires the Pod and verifies current account/model capability.

Concurrent Chat, cron, subagent, terminal, native authentication, media compression and maintenance requests use the same owner admission/startup coordination. One conditional database transition elects a start and reserves capacity atomically; others join it. Persist the intended generation before Kubernetes mutation and reconcile timed-out creation by exact identity rather than creating another Pod.

Require correct mounts, both authenticated component handshakes, matching identities, supported control protocols, startup recovery and filesystem readiness before publishing Pod readiness. Native authentication/model readiness is additionally checked for native operations; a new owner with no native login can still use the execution container and shared providers. A provider-specific auth problem does not disable another owner. `Running` or liveness alone is insufficient. Verify toolchains/pinned native binaries at image build and expected identity/capabilities at admission; do not reinstall or run a full suite on every cold start.

Default startup deadline is 120 seconds, configurable within an explicit deployment bound. Report image-pull, scheduling/capacity, storage, and readiness failures distinctly. Keep a bounded pending queue and cancellation path. A run may display `Starting execution environment`; cold-start time does not consume its tool's execution timeout, though overall user cancellation/deadline still applies. A failed start with no dispatched effects can be retried deliberately; a lost effectful tool response cannot.

### 13.3 Work leases and activity

Once an active run acquires server execution, retain its runtime admission through the run's relevant reasoning/tool lifecycle so a gap between tool calls does not discard its browser/PTY state. Long-lived background jobs and project terminals have their own admissions. Reconcile admissions against durable actual work after restart; a crashed web request must not create an immortal pin or prematurely release live work.

The selected idle rule is **no live work and 10 minutes since meaningful user/runtime activity**. Record server timestamps; do not trust a client-supplied timestamp. Interactive input and actual account actions can extend an already running Pod's idle window. Polling, SSE keepalives, device heartbeats, an open background tab, and routine health checks do not count. Activity alone need not start a stopped Pod.

Running tools/jobs/subagents/PTYs, execution-backed compression, native inference/callback streams, pending native login and credential writers pin the Pod. Media admissions preserve their owner, source/node provenance, bounded job roots and cancellation/retirement contract through cold start, compression, result publication and cleanup; unrelated owners cannot reuse the job or derived cache. The bounded native login may outlast the ten-minute idle interval; poll traffic does not extend its native expiry. Possibly live/unretired native work retains admission until proved safe; a durable unresolved authentication generation alone does not keep a retired writer's Pod alive. An intentionally running background service is live work even without output. Managed browsers pin until their idle-close policy settles them. Idle native app-server hosts, language servers and caches can close during drain and do not pin indefinitely. Delayed wakes/waiting-for-user may release compute when no actual process or unsettled writer remains.

Future cron occurrences remain in PostgreSQL. The server scheduler admits an occurrence under its owner and starts that owner's runtime when necessary. Preserve existing occurrence identity, missed-run policy, maximum runtime, and deduplication. Do not create an additional Kubernetes CronJob per Harness schedule.

### 13.4 Drain and race handling

Use the same owner admission gate for startup, work acquisition, and idle shutdown:

1. Reconcile actual work references and the activity deadline.
2. Conditionally move `Ready` to `Draining` and stop new admissions to that generation.
3. A new request during drain remains durably queued for the next ready generation, or receives an explicit bounded wait/cancel outcome. Never lose it or dispatch into closing processes.
4. Close disposable sessions and idle native hosts, flush bounded evidence, and confirm work/credential writers in both containers have settled under their existing contracts.
5. Stop/delete with the exact Pod UID precondition; maintain a termination deadline and enough grace for process settlement. Extend the existing bounded, CA-pinned `KubernetesApiClient` for UID-qualified Pod deletion; its current generic `DeleteAsync` sends no precondition and is not sufficient evidence. Preserve existing TLS-resource deletion behavior [S4].
6. Publish `Stopped` only after both exact container instances and their owned processes are terminated or fenced. Execution-container exit alone cannot retire a live native writer. Keep workspace/native state and unresolved evidence; retire only safely settled generation-control artifacts.

Do not hold SQL transactions across Kubernetes or process waits. Default controlled termination grace is 60 seconds, subject to proof that it exceeds the runtime's complete settlement path. Exhausting the deadline produces uncertainty/quarantine, not permission to overlap another runtime.

### 13.5 Restart, partition, and failure

Use manager-owned Pods with `restartPolicy: Never`. The coordinator decides recovery/replacement instead of an independent controller restarting one component or creating another active instance. A Harness restart reconciles the Pod generation, both container identities and handshakes, and owned native/execution work before admission. Stopped users are healthy; server readiness must not require their Pods to exist. A failed component triggers bounded settlement/drain of the existing generation, not an overlapping replacement. Runtime Pods must not depend on an ephemeral server Pod’s owner reference for lifetime; server replacement must reconcile, not garbage-collect, live owner work.

The controlled 60-second drain is not guaranteed for OOM, node-pressure eviction or host failure. Ordinary containers may receive termination signals in any order and hard eviction can allow zero grace. Each component independently handles termination/abrupt restart, with pending native-writer/effect evidence durable before dispatch. Failure of one container does not prove its sibling or external effects ended; retain the generation reservation and settle/quarantine both before replacement [R9].

Refactor global `RuntimeRecoveryReadiness`, fixed runtime client state, startup warmup, and job/browser/cancellation registries into the appropriate owner/runtime scope. An affected owner's uncertain runtime blocks that owner's execution, while account pages and unrelated owners remain available.

Never equate a missing API object, `Failed` phase, token revocation, or elapsed timeout with proof that an old process has stopped. Kubernetes force deletion does not wait for node termination [R9]. An unreachable/partitioned node leaves the owner quarantined until authenticated shutdown/container termination evidence or operator node fencing establishes that the old workload cannot continue. No automatic force-delete-and-replace path is permitted.

Generation fences reject stale dispatch and callbacks, but cannot stop an already executing arbitrary command from contacting an external service. Preserve unknown-effect receipts and do not replay them after recovery. Live browser/terminal handles do not survive a Pod generation change; return an explicit ended/lost-session status while preserving durable files and historical evidence.

### 13.6 Capacity and updates

Keep one owner Pod maximum per owner and a deployment-configured maximum number of potentially live runtime generations, 6 by default (6 × the 4 GiB per-Pod budget fits the storage node's memory). A Claude sign-in Pod is not one of these: a slot is sized for 4 GiB and this is 1 GiB, and an owner may need it before they can use a slot at all. It has its own deployment-configured bound, 2 by default, the 2 GiB of the node's 26 GiB left above six owner Pods. A sign-in over either bound is refused with nothing started. Starting, Ready, Draining, and every unresolved Unavailable/Quarantined Pod consume a capacity reservation. Canceling the last waiter does not release capacity while creation/termination is uncertain. Release only after termination is proved or it is proved creation never occurred. Reconciliation rebuilds these reservations before admitting new starts.

Reserve capacity fairly across users; one account's repeated wake requests cannot occupy an unbounded queue. Default pending acquisition bounds are 32 per owner and 256 per instance, with existing run admission allowed to impose a smaller bound. Startup waiting is bounded. Evict only cleanly idle runtimes through normal drain; never kill active work to make a cold start look successful.

The execution container may retain the reviewed starting profile: request 50m CPU/128Mi memory, limit 2 CPU/3Gi memory. Set explicit finite native-worker requests/limits from measured concurrent native clients and include both containers and their private temporary memory in owner/instance admission. The 3Gi execution limit is not a whole-Pod limit. Native CLIs are remote-service clients; their presence alone does not require a GPU. Size for approximately 5–10 expected users, not ten guaranteed simultaneous Pods or a hard account cap. Validate aggregate capacity and set maximum active Pods; retain instance-wide and per-user budgets rather than multiplying existing concurrency ceilings by user count.

Update the approved execution/native-worker images through deployment-owned configuration, with pinned native versions and no in-container auto-updater. A generation retains both image identities until settled. New generations use the verified compatible pair after controlled drain; old handles are never reinterpreted. Do not retain a main-server native process or shared-executor fallback.

## 14. Kubernetes isolation and resource controls

### 14.1 Pod and manager authority

Create a fixed dedicated execution namespace and a narrowly scoped manager Role/RoleBinding for the existing server service account. The added role grants only the Pod lifecycle/read verbs and metadata used there. Retain the server's existing separate namespaced TLS-resource/trust-bundle authority and certificate admission controls; the root rotator keeps its own service account, Role and CronJob. Do not transfer its root/Secret privileges to the server. Execution management needs no `pods/exec`, attach, arbitrary secret reads, cluster-admin, or permission to create namespaces/roles [S4]. Execution Pods have no Kubernetes API token (`automountServiceAccountToken: false`) and no Kubernetes permissions.

Different owners never share a Pod. Within one owner's Pod, use exactly the execution and native-worker regular containers with `shareProcessNamespace: false` and disjoint mounts; they still share Pod networking and IPC [R10]. The one other shape is the Claude sign-in Pod of section 13.1, which is that native-worker container alone under the same constraints, so nothing an agent runs shares a network namespace with a pending login. The namespace's default-deny policy selects it as it does an owner Pod; the per-account allowlist of section 14.5 selects only owner Pods, since a sign-in reaches the public Internet and needs no private range. Both are non-root, disable privilege escalation, drop capabilities, use the supported seccomp profile and read-only image filesystem, and preserve applicable supervisor protections. Execution retains Landlock. No host network/PID/IPC, container-runtime socket, privileged regular container, or writable shared tools volume is allowed.

Execution may retain its memory-backed `/tmp` and `/dev/shm` volumes, initially 1Gi each; their actual use counts against its 3Gi container budget. Give the native worker separate bounded temporary/shared-memory volumes and budget their actual usage against its configured memory limit. Never share authentication scratch through temporary mounts. There is no Pod `pids` resource field, and kubelets keep `podPidsLimit` unset, so this release has no per-Pod process limit: a fork bomb can affect the storage node. Record that as an operational limitation; do not claim a process bound the deployment does not enforce. A shell must not read native homes/control files, inspect native process descriptors across containers, read its own protected execution-control token, or debug trusted supervisors. The native worker receives no workspace or execution-control mount. File mode `0700` alone is not same-UID process isolation; mount/PID separation supplies the file/process-descriptor boundary, while shared IPC exposure must be verified separately [S3, R10].

Use tokenless UDS health endpoints for each component, exposing only non-sensitive liveness/basic readiness. Both authenticated identity/recovery handshakes remain separate from probes. Use protected pathname Unix sockets only; abstract Unix sockets, loopback listeners and System V IPC are not private component boundaries. Separate `/dev/shm` mounts do not isolate all same-Pod IPC. Verify that the shipped native clients expose no credential/control channel reachable by untrusted execution through shared IPC. A channel that exists is moved out of reach, as Claude's sign-in listener was (section 13.1). All control routes remain authenticated and component-scoped; the native endpoint cannot issue execution tools or choose arbitrary methods/owners. Keep secrets out of probe/shutdown/initializer/native-child argv and inherited environment, and validate process/descriptor exposure during untrusted execution. PID1 dumpability protection does not protect another process's arguments.

### 14.2 Admission and hostPath exception

Direct hostPath mounts are prohibited by the standard Baseline/Restricted Pod Security volume rules [R11]. This topology therefore requires a narrow execution-namespace exception and must not be advertised as Restricted-compliant. The main workload still runs unprivileged.

Retain the existing TLS/root-rotation admission policies and add a separate Kubernetes validating admission policy/binding for the two approved templates, told apart by a distinct role label value so each admits exactly its own shape and any other value admits nothing: correct manager identity, exact execution/native-worker image pair and entry modes (the sign-in shape: the native worker alone, in its role), non-root security fields, separate PID namespaces, fixed node, no host namespaces/API token, and the exact per-component workspace/native-state/control/tools/temp mounts [R17]. Native state/control is absent from execution; workspace/execution control is absent from the native worker. Permit only section 12's fixed initializer command/mounts/capabilities. Constrain owner/generation labels and path suffixes to validated UUIDs, exact prefixes and matching metadata. Reject extra containers, restartable sidecars, widened volume mounts and user PodSpecs.

Only the trusted manager and deployment operator may create/change these Pods. Kubernetes RBAC does not filter Pod creation by arbitrary labels; the namespace label and Role are not substitutes for template validation. Validate the deployed admission behavior with allowed and rejected Pod specifications before enabling additional users. Missing enforcement is a deployment failure, not a reason to permit broad host mounts.

### 14.3 Network policy

Execution/native-provider control has no TCP listener or Service. Begin with isolated ingress; permit no cross-user runtime access. Outbound policy blocks other owner Pods, Harness administrative/browser proxies, PostgreSQL/private control services, Kubernetes API/kubelet/container management and cloud metadata endpoints through all supported address forms. Native vendor account/model HTTPS and required DNS must work under the owner Pod policy.

Owner Pods are Internet-only by default: allow required DNS and public addresses, and deny every private, loopback, link-local and cluster range. Embeddings, model services and other configured providers are reached through the server, never directly from a Pod. An Administrator can set a per-account allowlist of CIDR ranges (section 14.5). The current Cilium deployment can implement explicit deny rules without another firewall service. Apply policies to the owner Pod labels/namespace. Cover ClusterIP, Pod IP, load balancer, ingress/hairpin, NodePort, host aliases and enabled IPv6 forms. Containers in one Pod share loopback, so it is not a private control channel between them; use disjoint filesystem sockets. A user's loopback cannot reach another Pod's localhost service.

Cilium explicit deny precedence matters: a broad cluster deny can block DNS even if a separate allow rule exists. Construct and test an actual destination matrix, including DNS TCP/UDP and proxy bypass routes. Do not paste a superficially restrictive policy that breaks name resolution or leaves a reachable unauthenticated control service [R12].

Network policy supplements server authentication. A native companion on a user's workstation is outside Kubernetes egress enforcement, so the web API must be secure even when reachable from that workstation. Application login replaces the companion specification's assumption that LAN reachability makes a caller the owner.

### 14.4 Deployment proof gates

Before admitting a second user, verify scoped mounts/remount propagation, owner paths, both component sockets/tokens, disjoint native credentials/PID/temp state, native operation with no workspace mount, network enforcement, admission rejection of widened templates, aggregate resource bounds, and honest quotas. Prove text/media/tool callbacks and credential settlement on the pinned native binaries. These are release gates.

The supported production target is Kubernetes. Update Compose/development configuration to report unsupported multi-user execution clearly rather than retain a single shared executor behind the new login screen. Automated tests may use explicit test doubles; production must never fall back to in-process server shell execution or another owner's runtime.

### 14.5 Per-account network allowlist

Administrators may set an ordered, bounded list of IPv4/IPv6 CIDR ranges per account; the default is empty. It is account metadata in the administrative account surface, audited on change, with no view of private content. An owner cannot read or edit other accounts' lists and cannot change their own. The server validates and canonicalizes each range and rejects unspecified (`0.0.0.0/0`, `::/0`), loopback and link-local ranges.

Protected destinations stay blocked: other owner Pods, Harness browser/device proxies, PostgreSQL, control services, cluster Pod/Service ranges, node addresses, the Kubernetes API and metadata endpoints. Enforce this with explicit Cilium deny rules, which take precedence over any allow, so a broad entry such as `192.168.0.0/16` cannot reopen them. The coordinator reconciles one owner-labeled policy object in the execution namespace before admitting that owner's Pod, using narrowly scoped RBAC. A changed list applies to a running Pod through policy reconciliation without restarting it. An unverified policy blocks admission for that owner and never widens access.

## 15. Companion ownership integration

### 15.1 Explicit precedence over single-owner assumptions

At the multi-user cutover, this section replaces the current companion's single-owner access assumptions: LAN reachability is not human identity, web access does not control every device, and tool-catalog eligibility is owner-specific. Preserve the implemented platform support, certificate issuance/trust rotation, native-key protection, WSS framing, executable updates, local Stop/Exit behavior, tool receipts and media contracts [S9].

This account overlay does not expand the companion's deployment/exposure support matrix. The reviewed companion deployment/design contract keeps off-LAN exposure out of scope; adding human login alone does not declare that deployment supported. A later exposure change must be made explicitly in the companion implementation and deployment contract.

Keep certificate/system trust at Harness-instance scope. Convert `companion_instances` from its current owner-keyed, account-cascading record to instance state, preserving the established UUID, managed hostnames, trust generations, transition state and last-good trust document. Signing in as another account must never create a different instance or CA; deleting the configuring account must not erase instance state. Human sessions are separate. Do not issue a user CA, share a device private key with Harness, or add a custom encryption layer to authenticated TLS.

Instance trust/root and companion-hostname transitions, acknowledgment/pickup checks, issuance cleanup and payload maintenance reconcile eligible devices across all owners. Use minimum lifecycle projections plus bounded owner-scoped maintenance; never expose another owner's device details to an ordinary account or an administrative content view. A transition cannot complete merely because the administrator's own devices acknowledged it. Respect the existing supported offline-device, overlap and operator-override rules without reinterpreting one owner's result as another's.

### 15.2 Enrollment and management

Only the signed-in owner can create/download pending device enrollment packages, list their devices, inspect their status/settings, remove registrations, or request device actions. Derive `owner_user_id` from the session at package creation. Enrollment redeems the owner-bound pending record; neither request body nor certificate CSR selects a different account.

Bind personalized setup downloads and registration files to their intended instance, owner, device UUID, secret generation and expiry through the existing enrollment record and bootstrap validation. The generic installer binary contains no owner identity or enrollment capability; it acquires registration material only when imported. Preserve registration JSON's existing wire shape: ownership comes from the server record, not a new client-selected owner field. Reissuing a package revokes its prior unused secret. Enrollment completion, lost-response recovery, certificate renewal, and repair preserve owner identity. Same-instance Settings import remains connection repair: preserve the registered UUID/key/owner and discard the newly imported enrollment secret. Importing another account's material MUST NOT silently transfer ownership; replacement requires explicit local removal/re-registration under the new package.

Owner UI operations use the authenticated account. Machine enrollment, registered-key recovery, renewal and certificate authentication use narrowly bounded enrollment/device/challenge lookup, verify the route's required capability/key proof, then bind subsequent operations to the stored owner and current account state. Refactor `CompanionDeviceStore`, authentication/enrollment services, router persistence and call journals so machine/background paths never require a browser `CurrentIdentity` or its singleton fallback. Retain the immutable owner in authenticated-device, connection/session-generation, admission and journal context; preserve globally unique device IDs and the existing router rather than creating a router per user.

The device certificate authenticates only the registered device connection and permitted maintenance routes. It is not accepted as a user cookie, API administrator credential, or authority to list another device. Pending/expired enrollment capabilities, revoked registrations, and expired device certificates follow their distinct companion lifecycle contracts, with account state added. Certificate expiry alone neither transfers ownership nor permanently revokes an otherwise valid registration.

### 15.3 Routing and effects

The node `harness` means the requesting owner's server execution runtime. Native device UUIDs identify only that owner's eligible devices. Device names remain OS-reported labels; identical hostnames across users are harmless.

Check owner at every tool admission and effectful dispatch, including raw job/PTY/browser/artifact IDs, desktop leases, screenshots/recordings, file operations, and both endpoints of `node_copy`. Preserve each binding's configured fixed/unrestricted scope, cron's fixed scope, descendant scope snapshots and Plan/Build restrictions. Keep existing HTTP node-selection shapes, including omitted `nodeId` versus explicit `null` for Harness, and the model-facing `node: "harness"`; Pod IDs are never selectable nodes. A target belonging to another owner is inaccessible regardless of whether it is online.

The tool-catalog condition that any active device exists is evaluated per owner. One user's enrollment/removal must not alter another user's tool schemas or continuation fingerprint. Runtime-status frames show only the caller's eligible nodes and their readiness. Starting/stopping the user's server Pod does not change the stable `harness` identity or create arbitrary cluster-node options.

Offline, locally stopped, permission-denied or revoked companion devices return the existing model-visible failure; never reroute their tools to the server. A Pod may cold-start for authorized `harness` execution, including media compression, or for selected personal native-provider inference. The latter runs the model client only and leaves the admitted companion tool scope unchanged; it never exposes the native worker as a tool node.

### 15.4 Account and device lifecycle

Browser logout does not revoke device enrollment or stop intentional unattended work. Disabling the owning account stops new execution and fences/cancels its admitted device work. A still-registered device may retain a restricted maintenance connection for heartbeat, trust/certificate renewal, approved software updates and proof-authenticated self-unregister; it may not receive shell, file, screen, input, or other user-work RPCs. Maintenance cannot mint another account's registration or reactivate the account.

Account deletion/removal revokes device registrations, invalidates pending packages, closes their work connections, and stops renewal/recovery under the deleted identity. Local companion software and system trust are not silently uninstalled remotely. A locally present installation reports registration removed and uses its existing local settings/uninstall controls.

Account reactivation permits new work only after current admission checks and companion readiness. It does not replay cancelled calls or bypass the companion's persisted local Stop Agent state. Unconfirmed cancellation remains uncertain; no second controller/owner may assume the old device action is settled.

Each companion installation belongs to one OS-user context. Harness accounts do not isolate people who share that same local OS authority or a physical browser session. Preserve this documented native-computer boundary without weakening server-side owner checks.

## 16. Revocation and autonomous work

### 16.1 Authority transitions

| Event | Browser/session effect | Autonomous work effect |
|---|---|---|
| Logout/revoke one session | End its streams and interactive native sign-in controls; cancel/settle the pending login; clear browser state. | Established personal native credentials and intentional cron/jobs/devices persist under active account authority. |
| Logout all sessions | Revoke all web sessions. | Same durable-work rule. |
| Temporary password lockout | Refuse affected password login attempts. | Does not let a login attacker suspend running agents. |
| Password/security recovery change | Rotate security stamp/revision, invalidate related capabilities and revoke sessions; any replacement requires current password proof and a fresh key/context. | Revalidate account authority independently; preserve eligible autonomous work without transferring/replaying it. |
| Administrator demoted to User | Revoke old sessions/administrative flows and their interactive login controls; require fresh login. | Suspend owned channel bindings/effects; private Chat/Cron and own native-provider access remain permitted. |
| Account disabled | Revoke sessions and capabilities, close streams, refuse new admission. | Suspend schedules/wakes/channel ingress; fence/cancel active server and native work; preserve data. |
| Account reactivated | Require fresh login. | Accept only new/revalidated work; do not resurrect cancellation or ambiguous effects. |
| Account deleting | Deny all user authority. | Settle then purge; revoke devices; retain minimum tombstones. |
| Global service disabled | Update safe availability. | Stop new service dispatch by every owner, including queued work with older snapshots. |
| Personal native provider disabled/credentials replaced | Update only its owner's status; settle its native account writer as required. | Block affected native dispatch/continuations under current revision; other owners remain unaffected. |

Use monotonic authorization revisions to invalidate stale admissions and interactive callbacks, with role checks for administrative flows and owner/session checks for personal native flows. A native credential publication or other external effect may already have occurred; revocation cannot undo it. Record the actual boundary and settle/cancel what remains under control. Do not report immediate cancellation without qualified process/device evidence.

### 16.2 Streaming and dispatch enforcement

New protected requests and tool dispatch read current authority. Existing private stream delivery checks a revocable in-process authority handle before each frame/chunk; this avoids a database query per streamed token. The single server's account/session mutation coordinator commits the database change and invalidates those handles before acknowledging success. Failure to publish invalidation fences affected access. Recheck durable session/account state at most 5 seconds apart for browser SSE/WebSockets and private streaming downloads/exports, including idle connections, to detect out-of-process operator changes. A failed or overdue authority check fences/closes delivery within the same bound; cached permission cannot extend database failure indefinitely. Expiry is enforced locally as well.

Register streams/admissions against the same account/session revision checked at admission so a concurrent revoke cannot miss a newly registered stream. A process crash closes streams; restart rebuilds authority from PostgreSQL, not old cache state. Authenticated mutating requests are never automatically retried across a session change.

Durable jobs store owner, origin, and narrower execution/node scope. Cron, memory/skill maintenance, background compaction, media compression, project diagnostics, subagents, and pending wakes must explicitly acquire current owner authority. They do not need a logged-in browser, and they cannot borrow an Administrator's session.

### 16.3 Cancellation and deletion settlement

Reuse existing run/job cancellation and quarantine machinery. Account disablement is a coordinated operation: atomically change account authority, reject new work, close user streams, request cancellation across server/device/provider/channel work, and expose bounded operational settlement status. Keep the account denied even when settlement fails.

Deleting private rows before processes and callbacks settle is unsafe. Delete in an owner-scoped dependency order only after effects are fenced and ongoing storage users are joined. Cleanup failures remain retryable maintenance records, not reasons to re-enable the account. Retention/deletion workers may clean disabled owners through an explicit system maintenance path; they may not initiate models or user tools merely because they have an owner ID.

## 17. Web interface and account switching

### 17.1 Navigation and safe bootstrap

Every active account sees Chat, Cron, Agents, Memory Wiki, Skill Library, Account, and Devices. Administrators additionally see Settings and Channel Bindings. Navigation visibility follows the server-issued role; route handling and APIs enforce it independently.

Load `/api/me`/the safe bootstrap projection before restoring private views, drafts, cached selections, or queued inputs. Ordinary Users must not mount a hidden Settings controller that still fetches administrative endpoints. Refactor the retained-workspace architecture so only authorized workspaces initialize. Use descriptive role-denied views for manually entered administrative URLs without leaking their data.

New accounts have a private default agent and the approved global Chat default when one is available. Account → Providers also lets an owner connect Codex or Claude Code and select a personal default Chat provider. If no usable provider exists, explain these two routes accurately: the owner can connect a supported personal native account, or an Administrator can configure a shared service. Do not copy an administrator's native credentials or send the User to Settings. An unavailable shared MCP service points to administrative action while preserving the user's work.

Account contains profile/security, recovery controls, sessions, notification preferences, own usage, own execution-environment status, and the personal Providers panel. That panel exposes only Codex and Claude Code, their supported bounded model options, owner sign-in controls, last-known authentication/catalog freshness, and explicit live refresh. Distinguish native sign-in from Harness login; explain Pod startup during an actual native operation without making ordinary page display start it. Devices uses the companion management UI filtered by owner. `RootTransitionBanner` and Devices HTTPS readiness consume the safe authenticated bootstrap/status projection: bounded public hostname/root-generation/fingerprint/transition data and the caller’s own-device readiness only. A User never fetches the full `/api/https` administrative DTO or receives Devices’ Settings-navigation action; administrative navigation initializes only for Administrators. Account runtime status can show `Stopped`, `Starting`, `Ready`, `Draining`, `Unavailable`, or `Quarantined` with a bounded reason and whether operator action is required; do not expose Kubernetes credentials, raw node internals, or other users' process state.

### 17.2 Session transition boundary

Use one frontend account-session boundary that owns all private React state, retained workspaces, requests, streams, and draft persistence. Its identity includes instance, immutable user UUID, and a session context identifier. A user switch unmounts this boundary rather than trying to clear a few selected arrays.

On logout/revocation/account change: abort requests and streams; clear private rendered state and object URLs; cancel automatic queued dispatch; remove sensitive persisted drafts/queues for the ended session; clear account-scoped caches; and notify other tabs through a same-origin session-change mechanism. Late responses from the prior boundary are discarded even if their HTTP request succeeded. Hide/suspend private UI on pagehide or freeze; on browser back/forward-cache restoration or resumed pages, revalidate the current session/context before revealing retained content, reopening streams or enabling effects. Do not rely on `no-store` alone to prevent page restoration; test supported browsers and stale/suspended tabs [R18].

Antiforgery tokens must be bound to the authenticated immutable user identity. An old tab MUST NOT fetch a new token and retry its previous mutation under a different user. Return a non-secret session-context UUID at bootstrap and require/validate the originating context on ordinary fetch APIs and every private stream handshake/reconnect. Replace the current notifications `EventSource` auto-reconnect with fetch-based SSE carrying that header; transports unable to set it require an explicitly validated non-secret context parameter instead. The session cookie alone cannot bind a reconnect to the old UI boundary [S8]. It is not a bearer credential. A mismatch forces re-bootstrap without replaying private input. Browser media URLs remain protected by resource ownership/no-store and their validated context. An existing stream never fetches a new context and silently rebinds to another account.

Do not restore account-specific storage before authentication. Key any retained non-sensitive preferences by instance and user. The existing unscoped composer/navigation storage must be removed or migrated only after a controlled original-owner mapping; never show anonymous pre-login drafts to whichever account signs in next.

### 17.3 Cache and notification rules

Use `Cache-Control: no-store` for authentication responses, private APIs, previews, thumbnails, downloads, and private exports unless a later explicitly designed cache proves equivalent isolation. Remove the remaining attachment/generated-image immutable private preview cache; preserve tool-media snapshot routes' existing no-store behavior. Public application assets may remain cached; the service worker must not cache private API/media/auth responses.

The upgrade must retire already-cached single-owner responses, not merely change future headers. Use a network-fetched upgrade/authentication entry point with verified `Clear-Site-Data` cache/storage handling, retire legacy service-worker private caches/registrations, and reload the current application before admitting a different account. Generate authenticated media URLs with the new non-secret session context so the application cannot reuse an old cache URL; validate that context alongside normal session/owner checks. Prove the retirement behavior in supported browsers, including old installed service workers. This does not erase files previously downloaded/copied by a user or an offline browser that has not reached the upgrade flow [R18].

Push subscriptions belong to the user and current device/browser registration. On logout/account switch, retire that account's browser delivery association and close outstanding application notifications where supported. For this release, keep push payloads and OS notification titles, bodies, and persistent data free of private account content. A click opens the currently authenticated application, which resolves details only after matching-owner authorization; a stale notification cannot select a different account or dispatch an old action. Reauthorize delayed delivery and retire legacy workers. Do not promise to erase private notification-history copies already delivered by an older version; the application cannot reliably recall every OS copy.

## 18. API and tool boundaries

Preserve canonical existing feature routes where possible; add only account/session routes and the necessary safe projections. The following route families describe required access, not a requirement to duplicate existing equivalent endpoints.

| Route or operation family | Required authority and result |
|---|---|
| Login, invitation redemption, configured recovery | Public transport with purpose-bound capability/credential validation, CSRF/rate limits, and bounded generic errors. |
| `/api/me` and safe client bootstrap | Current active session; own identity/role/safe configuration only. |
| Account profile/security/sessions/preferences | Current owner session; fresh authentication where required. |
| Administrative account/invitation/role/state operations | Current Administrator with required fresh authentication; redacted metadata; transactionally protected last-admin invariants. |
| Settings/shared-provider/MCP/channel-account/language-pack/rule management | Current Administrator; instance scope or explicit own private target scope. |
| Personal Codex/Claude configuration, sign-in, status, catalogs and diagnostics | Current owner; fixed native kinds only; fresh authentication for starting credential changes; exact session/login/runtime correlation. |
| Safe provider/MCP catalog consumption | Current active user; shared approved services plus own native configurations/metadata only; passive display does not wake Pods. Own MCP session status/reconnect cannot change global configuration, credentials, trust or approved definitions. |
| Chat, agents, Cron, Wiki, skills, projects, attachments, search, exports | Current active user and matching ownership/narrower resource scope. |
| Channel Bindings and direct Cloak tools | Current Administrator and owned binding/targets; external adapter lineage follows section 10. |
| Runtime status, terminal/browser/job/file controls | Current owner and runtime generation; cold start only when the operation needs it. |
| Device-management UI endpoints | Current owner; no cross-owner administrative exemption. Generic installers contain no enrollment authority; personalized packages remain owner-bound. |
| Companion enrollment/recovery/WSS/update/self-unregister | Existing route-specific machine/bootstrap proofs plus stored registration owner/account-state checks; no browser identity required or user-session privilege. |
| `/api/companion/trust` | Public instance trust document under the existing companion proxy/server-TLS contract, without a current device certificate; no private content or user/device-work authority. |
| HTTPS/root management and transition status | Administrative mutation with required fresh authentication; safe instance/own-device status projection for Users, without another owner’s device details. Initial public-root/fingerprint distribution is independent of user login and grants no management authority. |
| Liveness/readiness probes | Minimal content-free deployment health; no private runtime inventory. |

Inventory every registered endpoint and every native/dynamic model tool. Apply authentication defaults centrally and operation/ownership checks at the service boundary. URL naming, frontend guards, model tool descriptions, or the proxy key are not substitutes.

Use normal model-visible errors for denied/unavailable tools, including runtime cold-start failure and device ownership failure. Preserve accurate `executed`/unknown-effect semantics from the companion protocol. A read cannot become an effectful diagnostic fallback, and a failed native target cannot cause unintended server execution.

Do not expose arbitrary account administration, Pod creation, session issuance, SQL, host paths, shared provider configuration or native launch controls through ordinary agent tools. Personal native sign-in is a deliberate owner UI operation, not an automatically answered model elicitation. Administrator agents may use only explicitly supported administrative tools with live role/fresh authority; no new administrative tools are required.

## 19. Existing-data cutover

### 19.1 Preparation and inventory

Use a controlled deployment cutover with a verified backup. Inventory actual user rows, all ownership-bearing tables, existing global-like settings, providers/MCP/Cloak credentials, native authentication homes, workspace paths, mounted remote shares, running server/device work, browser drafts, and schema/runtime versions. Have the original owner submit/export important unsent browser-local drafts before legacy site storage is retired. Record the authoritative existing owner UUID rather than inferring it from a display name.

If more than one historical trusted-LAN identity exists, require an explicit operator mapping. Do not merge private data into the first administrator or choose between conflicting provider/default configurations automatically. Globalize only the configuration categories defined here. Preserve IDs and existing historical snapshots; re-encrypt relocated credentials if their encryption purpose/path changes.

The current companion tables and live-state records require explicit reconciliation: preserve stable device UUIDs and stored owners, globalize the existing instance/trust record without regenerating it, and bind machine contexts to stored ownership. Reconcile pending packages, current WSS registrations, node-scope snapshots, media jobs/transfers and retirement journals. Existing packages issued to the original owner retain that owner if still within their intended validity; any package lacking a provable mapping is invalidated and regenerated by its authenticated owner.

### 19.2 One deployment boundary

1. Close new admissions and drain/settle existing runs, jobs, terminals, browser processes, native provider calls/authentication/credential writers, native device work, and channel delivery. Quarantine uncertainties rather than replay them after upgrade.
2. Disable external ingress/cron admission for the cutover and preserve durable due/receipt state.
3. Back up the database, shared configuration/credential state, complete native homes/authentication-generation journals, Data Protection/bootstrap material as applicable, owner files, and remote-mount definitions coherently.
4. Detach/reconcile old remote mounts; move the existing owner's local files into the owner subtree without changing their resource IDs. Do not rename an active mount tree as if it were ordinary files.
5. Apply the single schema migration, non-native global configuration conversion, private native-provider ownership, preserved instance-wide companion identity/trust, proof-derived device ownership, ownership constraints/RLS, restricted runtime database role, and initial administrator mapping. Preserve owner-attributed retirement rows without account cascades. Move native state into protected owner/kind leaves using the verified ownership mapping below.
6. Install protected runtime/control roots, namespace/RBAC/admission/network policies, and the fixed two-container owner Pod template. Remove the shared execution sidecar, fixed-runtime fallback, main-server native launch paths, global native warmup, and native credential mounts from the server deployment.
7. Activate the authenticated web deployment and browser cache-retirement entry flow. Remove the trusted-LAN owner fallback and unauthenticated owner API behavior; retain explicit health/bootstrap/device routes only.
8. Complete operator-controlled first-admin activation and verify original data/device ownership. Run isolation acceptance before inviting additional users.
9. Resume eligible schedules/channel work under current authority, applying the existing missed-run policy without replaying uncertain effects.

Do not run old anonymous and new authenticated ownership paths side by side. A failed cutover stays closed. Rollback requires a compatible backup/restore plan and maintenance access controls; never restore an old anonymous server against the migrated multi-user dataset as an automatic fallback.

### 19.3 Preserve identity and state correctly

Preserve original user/device/provider/resource UUIDs and historical attribution. Private data remains private; approved non-native provider/MCP/Cloak instance configuration becomes explicitly global. Moving that configuration must update dependent joins and credential storage, not create duplicate shadow copies under each user.

Assign the existing Codex/Claude configurations, credentials and authentication-generation journals only to the explicitly established original owner. Preserve complete required native state, but never mount a formerly mixed-owner home until its private transcripts/session files have been attributed and separated. If ownership or account association is ambiguous, require explicit operator resolution; retain canonical Harness history and invalidate unsafe native continuations rather than guessing or copying credentials into another owner's home. Other users sign in independently. An existing native Chat default becomes its owner's personal Chat preference; instance defaults must be global non-native providers with the required capability. An invalid auxiliary default becomes explicitly unavailable until configured, without silent substitution.

Do not seed new users with the original owner's agents, memory, skills, device catalog, browser state, native credentials/model continuations, or project secrets. Seed only a new private default agent and approved instance defaults. Initial default-agent prompts may use shipped/global product templates but must not copy a private user's custom prompt.

Update documentation and affected tests in place. Remove claims that LAN access makes everyone the owner, that one execution sidecar serves all accounts, that Users can manage shared providers/MCP/Cloak settings, or that namespaces/PV size declarations alone supply isolation. Document the specific personal Codex/Claude exception and their owner-Pod placement. Keep the exact accepted external-channel responsibility and native-machine limits.

## 20. Operations, diagnostics, and recovery

### 20.1 Administrative visibility

Administrative dashboards may show account status, aggregate capacity, runtime lifecycle/health, queue counts, billing/usage aggregates, and redacted failure codes needed to operate the service. They MUST NOT include private conversation titles, prompts, tool output, filenames, screenshots, private memory/skill bodies, device screen content, or private credentials.

Do not expose arbitrary Pod logs or private provider traces through Settings: logs may contain user content. A deployment operator's infrastructure access remains a separate trusted boundary. Normal account/runtime status APIs return bounded sanitized diagnostics. Audit role/state/service changes without recording secret or content-bearing before/after bodies.

Include instance/user/resource IDs and correlation IDs in internal diagnostics only as needed; distinguish caller, owning user, system maintenance, external binding, and device identity. Redact token-bearing URLs and authentication payloads before logs, traces, exception formatting, or support exports.

### 20.2 Backups and restore

Back up database, protected shared credential state, Data Protection keys, companion instance UUID/trust generations/transition and hostname state, approved integration state, persistent owner roots, managed-retirement journals/quarantine, and private owner-native homes coherently. Preserve database-to-filesystem retirement receipts/capture intents; unresolved exact-copy cleanup evidence is not disposable cache. Preserve each native home's owner/kind mapping, provider profiles, required vendor state and authentication-generation journal together; exclude bounded disposable scratch and obsolete control tokens. These are trusted operator backups, not administrative access to private native credentials/transcripts through the application. Restore must preserve ownership and apply the explicit rollback fence below; ordinary server/Pod replacement preserves valid sessions and is not database rollback. Do not restore stale runtime `Ready` claims or continuation validity as authority; reconcile both actual container instances, native authentication state and unsettled work.

Before database rollback, stop admissions and settle/fence all existing orchestrator, owner-container and device work; retain unresolved effects as quarantined evidence. After restore, enumerate actual instance-labeled runtime Pods, including newer/unknown generations absent from the backup, before rebuilding capacity/admission. Never adopt a live operation merely because its revision matches a restored row. Establish an explicit rollback recovery cutoff and reconcile every restored effect-capable queue, including pending/due runs, jobs, wakes, cron occurrences, channel ingress/outbox and effect receipts. A row that looks unclaimed may have dispatched/completed after the backup; unprovable prior effects remain unknown/quarantined and are not automatically replayed. Resolve pre-cutoff cron through a deliberate missed-run decision before admitting new future occurrences; a restored lease or deduplication row alone is not proof. Apply the cutoff to later redelivery of pre-cutoff or ambiguous ingress too, including events whose post-backup completion receipt is absent. Reject/quarantine it until trusted adapter provenance or explicit operator reconciliation proves it is new authorized work.

While application writes/ingress remain stopped, establish a fresh restore security epoch. Invalidate every restored browser session and outstanding bootstrap/activation/reset capability, and rotate account security fences. Reconcile account, credential/recovery-address and role state with the intended recovery point; a backup cannot reconstruct later revocations, and unresolved authority stays denied. Normal upgrades/restarts do not apply this rollback reset.

Database rollback also follows the implemented companion reset runbook, across all owners and with application writes stopped [S9]. Revoke restored registrations, invalidate unused enrollments, remove renewal challenges and fail pending issuances before resuming service; preserve revoked tombstones. Require fresh enrollment/new device UUIDs before device work resumes. Run the reset with narrowly controlled operator migration/maintenance authority, never an unrestricted browser owner context. Unknown issuance-serial refusal is an additional check, not rollback/revocation proof. Ordinary source upgrades and server/Pod replacement do not invoke this rollback reset.

An intentionally cloned installation needs a new instance identity and explicit credential/device/session treatment; copying a production backup and running both instances must not create two owners of the same pending jobs/device control. This work documents the boundary without implementing distributed coordination or automatic cross-instance account sharing.

### 20.3 Operational defaults and bounds

| Setting | Initial contract |
|---|---|
| Optional feature permissions | None; fixed two-role matrix. |
| Invitation validity | 24 hours; reissue invalidates prior token. |
| Password-reset validity, when SMTP is configured | 30 minutes; atomic one-time completion. |
| Browser session | 12-hour interactive idle / 7-day absolute maximum. |
| Fresh authentication | 5 minutes for sensitive account/administrative actions. |
| Personal native providers | Only `codex` and `claude-code`; one private account/home per owner/kind, shared by that owner's model presets. |
| Native interactive sign-in | Preserve the current bounded 15-minute vendor flow; no sliding renewal from polling; pins the runtime until settled. |
| Login lockout | 10 failed password attempts / 15-minute login lockout, with independent source/global rate limits. |
| Stream durable recheck | At most 5 seconds; immediate in-process invalidation for server-managed changes. |
| Execution idle timeout | 10 minutes after no live work and no meaningful activity. |
| Execution startup deadline | 120 seconds by default; separate from tool execution timeout. |
| Controlled termination grace | 60 seconds by default; prove against full settlement bounds. |
| Execution count | One live admitted generation per owner; one fixed execution container plus one fixed native-worker container; explicit deployment maximum active Pods. At most one Claude sign-in Pod per owner beside it, under its own deployment bound (section 13.1). |
| Expected scale/storage | Approximately 5–10 users; existing local same-node backend; section 12's explicit persistence inventory. No new NFS/iSCSI provisioning. |
| CPU/memory profile | Existing execution profile plus an explicitly bounded, measured native-worker profile; admit the aggregate, including concurrent native processes and temporary storage. Section 13 defines the release gate. |
| Disk quota | Only advertised as hard for its verified filesystem/path scope; remote/native/snapshot exclusions are explicit, and unenforced budgets are labeled. |
| Durable encryption | Not provided in this release; recorded as an operational limitation. |

Configuration changes use the existing Settings validation/revision pattern. Values that affect active work are snapshotted or revalidated according to their existing contract; security revocation is current authority and cannot be bypassed by an older snapshot.

## 21. Future directory and interserver integration

### 21.1 Route evaluation

| Route | Responsibilities | Decision |
|---|---|---|
| Local Identity + Npgsql/PostgreSQL | Framework credentials; local sessions, roles, resource ownership. | Implement now. |
| Direct LDAP bind + local PostgreSQL mapping | Directory TLS/bind, identity/group/lifecycle mapping, availability, password integration; Harness sessions/permissions remain local. | Viable future choice only if direct LDAP is a firm requirement. |
| OIDC to Keycloak/another established provider, with optional LDAP federation | Provider handles directory/password; Harness verifies OIDC and applies local admission/ownership. | Preferred future shared-directory route. |
| Shared account tables between independent Harness servers | Couples database availability, session/credential lifecycle, migrations, and authority. | Do not establish implicitly. |
| PostgreSQL LDAP database authentication | Authenticates a database client to PostgreSQL. | Not web-user authentication; do not create a database login per Harness user. |

An Identity custom store is a persistence integration point, not automatically an LDAP authentication adapter. Direct LDAP password authentication would validate a bind and map a stable directory identity; it would not export directory password hashes into the local password store. Directory availability and account revocation would need their own delivered policy.

LDAPS already protects LDAP traffic with TLS. Required, verified StartTLS can also protect a directory connection. A custom WSS/HTTPS wrapper is not needed merely for encryption. Keep directory endpoints private/network-restricted as intended, validate the certificate and server identity, and fail closed before sending credentials if TLS fails. Reject empty passwords before a future simple bind; a successful unauthenticated bind is not proof of user identity [R13].

### 21.2 Groundwork to implement now

The necessary groundwork is concrete and small: stable local UUIDs; ownership independent of credentials; explicit account state/role; per-instance sessions/keys; explicit owners on durable work; and no assumption that a human password, device certificate, or directory name is a tool-execution credential.

Do not add empty federation services, generic identity-provider factories, unused login tables, or remote authentication listeners. The local-account implementation must remain usable without a directory.

### 21.3 Future OIDC contract

When introduced, use ASP.NET Core's supported confidential client, authorization-code flow with PKCE, validated issuer/audience/signature/state/nonce, exact registered redirect URIs, then the existing local session [R14]. The identity provider is an independently deployed service; it can use LDAP/AD privately [R15].

Map an authenticated external `(issuer, subject)` to a local user UUID. Preserve exact issuer identity and opaque case-sensitive subject. Matching email/name is not account linking. Existing-account linking requires proof of that account or an explicit controlled migration; an external login does not silently claim old private data. OIDC may issue pairwise subjects that differ between client registrations, so do not assume two Harness installations observe the same `sub` [R16].

Each installation controls local admission, role, disabled state, sessions, device registrations, and content. A shared directory administrator is not automatically a Harness Administrator everywhere. Future group/role mapping must be explicitly configured and audited rather than accepting arbitrary incoming role claims.

### 21.4 Interconnected Harness servers

SSO and server-to-server execution are separate. Do not forward browser cookies, provider secrets, or OIDC ID tokens as general remote tool authority. Future remote execution requires explicit server identity, audience-scoped credentials, delegation scope, resource ownership, cancellation/receipt semantics, and a defined trust boundary.

Preserve instance UUIDs and namespaced remote-resource references so later federation need not reinterpret existing user/device UUIDs. Do not implement content replication, shared cron dispatch, device-controller failover, or a distributed account database in this release. Another server using the same directory does not acquire this server's private data by default.

## 22. Implementation milestones

Each milestone updates canonical source, tests, and documentation. Keep a concise implementation evidence ledger identifying the checkout, migration/schema revision, image digest, actual test environment, verified behavior, and remaining blockers. Plans or mocked tests are not production proof. Do not copy editable application source into review artifacts.

### Milestone 0 — Reconcile source and prove deployment assumptions

Inventory endpoint/tool authorization, private/global records, caches, workspace consumers, native provider/MCP/Cloak identity paths, and companion changes. Record a scope classification for every persisted table and file root. Confirm installed Kubernetes/Cilium/PostgreSQL versions, current storage node, host filesystem, runtime process limits, and the implemented companion source/protocol. Include `companion_instances`, machine-owner lookup, cross-owner trust maintenance, media job/cache/transfer paths and non-cascading retirement evidence in that inventory.

Before committing to the production cutover, prove scoped host mounts/UDS across separate Pods at the longest supported component socket path, nested remote mount propagation into the execution container only, admission policy support, restricted database-role/RLS behavior, and both containers' confirmed shutdown/recovery. Verify the pinned native providers with the no-workspace worker layout: composed text/media, login, native continuation validation and authorized tool callbacks work; project configuration/hooks/local MCP cannot create an untracked path; execution commands cannot read native state/control or inspect native process descriptors. Record the durable/disposable path inventory and decide aggregate capacity and quota values based on measured deployment capability. A failed proof is a concrete deployment/design blocker to resolve, not permission to weaken owner boundaries or introduce an undocumented fallback.

### Milestone 1 — Accounts, Identity, sessions, and operator bootstrap

Implement the fixed account model, custom stores, framework authentication, pending invitations, optional SMTP recovery, operator recovery, session persistence/revocation/rotation, CSRF/origin handling, and last-admin protection. Replace mutable singleton identity. Preserve existing owner UUID. Validate renewal, authentication failure, and concurrency behavior with the actual restricted application database role where applicable.

### Milestone 2 — Ownership, RLS, and request/tool authorization

Introduce owner-scoped transactions; apply private-table policies and matching-owner constraints; separate migration credentials. Audit every read/write/export/stream/tool path. Refactor worker claims into explicit owner processing. Add two-user/two-administrator adversarial tests and test missing/pooled identity context. Do not mark the feature complete merely because login works.

### Milestone 3 — Provider scope and administrative integrations

Convert non-native providers/defaults, MCP configuration/credential lifecycle, Cloak connections, and selected Settings records to instance scope. Retain private native-provider configurations and implement owner-only authentication/catalog/selection, one native account per owner/kind, capability-qualified defaults, and correctly scoped deletion/replacement. Define the bounded typed native-worker bridge using existing provider contracts, with server-owned tool authorization and exact operation correlation; deliver it with milestone 4. Preserve authentication cancellation/credential-writer settlement. Implement binding-first routing, global native-address/event deduplication, and role-aware channel lifecycle. Deliver a safe visible provider catalog/bootstrap DTO and new-account availability states. No User path may manage a global connection, select foreign native state, or supply arbitrary native launch/configuration inputs.

### Milestone 4 — Owner storage and on-demand execution Pods

Refactor root derivation and storage-helper ownership. Implement the small owner runtime coordinator, component-specific UDS identity/path validation, protected owner-native/control roots, fixed execution/native-worker Pod template, namespace/RBAC/admission/network policy, activity/admission tracking, startup/drain/recovery/quarantine, and aggregate capacity bounds. Move every native process launch into the worker; remove main-server native services/warmup and credential mounts. Use the existing pre-builder entry-mode dispatch pattern for the worker; initialize only its native/UDS services, without server database, human-identity, scheduler or owner-HTTP service registration. Deliver pinned supported images, the typed provider bridge, no-workspace native layout, and explicit durable/scratch/cache retention rules. Native inference/login/live refresh participate in wake and leases; passive metadata reads do not. Preserve both containers' settlement evidence and tool effect receipts. Replace the shared sidecar; do not retain a shared-runtime fallback or introduce a new storage backend.

### Milestone 5 — Companion and autonomous lifecycle

Preserve the single companion instance/trust record; implement proof-derived machine ownership, owner-bound enrollment/dispatch, per-owner node catalogs, cross-owner trust/hostname maintenance, account-state gates and restricted device maintenance. Preserve configurable binding node restrictions and fixed cron/descendant scopes. Integrate execution-backed media admission, the aggregate server memory gate and owner-scoped cleanup journals without losing receipts on account purge. Integrate cron/subagents/wakes/media/learning/notification work with current account authority and cold starts. Distinguish the Pod needed for a native provider from the fixed node targeted by its tools. Verify logout versus disablement, admin demotion, local Stop Agent, and uncertain cancellation across both server and native execution. Established personal native credentials and eligible autonomous work survive browser logout; old-session interactive sign-in authority does not.

### Milestone 6 — Web experience and account transitions

Deliver login/invitation/recovery, Account with the narrow personal Providers panel, Devices, fixed role navigation, safe bootstrap, runtime lifecycle presentation, and complete browser state teardown. Reuse native sign-in components without initializing administrative Settings controllers; display cached freshness and explicit live refresh accurately. Test actual browser caching, multiple tabs, service worker/push lifecycle, delayed fetches, native-login isolation, and stale queued mutations. Ensure ordinary Users never initialize administrative Settings/binding controllers.

### Milestone 7 — Controlled cutover and release evidence

Rehearse migration/restore on an isolated copy of the real data shape; prove ownership preservation, non-native global-service conversion, and original-owner-only native credential/state migration. Complete the acceptance matrix on real supported browser, PostgreSQL, Kubernetes, pinned native-provider, and companion environments. Perform the explicit deployment cutover only under deployment authorization, preserving cancellation uncertainty. Do not enable additional users until mandatory isolation gates pass.

## 23. Acceptance scenarios

Use at least Alice and Bob as Users, plus two Administrators with distinct private content. Use deliberately overlapping display names and resource labels, and known foreign UUIDs. Test the deployed application database role, not a superuser that bypasses policy. Validate endpoints and tool paths independently of navigation. Dangerous resource-exhaustion/mount tests belong in bounded isolated fixtures, never against unbounded production storage.

The scenarios below are requirements to implement and execute; they have not been run as part of preparing this document.

### 23.1 Accounts and authentication

| ID | Scenario | Required evidence |
|---|---|---|
| AC01 | Initial administrator setup with existing content and a fresh browser trust store | Original user UUID/data retained; public root/fingerprint distribution establishes verified HTTPS trust before login without a prior session; no first-visitor election or anonymous owner fallback. |
| AC02 | Concurrent activation and invitation reissue | Exactly one valid redemption; old/revoked/expired secret cannot activate; credentials stay bound to the intended pending account. Seeded default-agent state does not bar invitation use, and deleting established content never restores pending eligibility. |
| AC03 | Username normalization, supplementary/malformed Unicode password boundaries, duplicate names, unknown/disabled/locked login and recovery | Consistent uniqueness/scalar and byte limits; exact valid password bytes preserved; display names do not authorize; public failure message/status/shape and coarse timing do not enumerate accounts; mail-delivery timing is not exposed. |
| AC04 | User promoted to Administrator with an open session | The old User session is invalidated; administrative access requires a fresh login with a new session key/context. |
| AC05 | SMTP absent; password forgotten | UI accurately distinguishes unavailable email recovery and operator recovery; no generic code bypass. |
| AC06 | Reset race, reuse, expiration, or reset while disabled | One-time completion; sessions revoked; disabled account stays disabled. |
| AC07 | Cookie/session expiry and server Pod replacement | Secure cookie attributes; session/key persistence behaves as defined; no unexpected anonymous authority. |
| AC08 | Cross-origin mutation, login CSRF, forged Origin/forwarding, same hostname with wrong scheme/port, malicious return URL | Rejected; preserve exclusive owner/companion proxy families and strip spoofed device headers; exact trusted proxy/origin/session rules; no session token in query logs. |
| AC09 | Concurrent last-administrator role/state removal, or promotion of a pending replacement | At least one active Administrator with established credentials remains outside controlled bootstrap; concurrent transitions cannot bypass the invariant. |
| AC10 | Login brute force against a user with active cron/device work | Authentication rate limits/lockout work without suspending legitimate account work. |
| AC11 | Demotion/disablement during shared-provider/MCP or personal native authentication | Administrative flows lose role authority; old-session personal controls are invalidated, while a demoted active owner may initiate a fresh personal native flow. Disablement fences both. Dispatched writers settle or quarantine; actual account/generation is reconciled, without claiming credential rollback. |
| AC12 | Revocation or database-validation failure during SSE/WebSocket/download/export | In-process invalidation precedes acknowledgement; external change/failure enforced within the stated bound; no further controlled private delivery after that boundary. |

### 23.2 Ownership and shared services

| ID | Scenario | Required evidence |
|---|---|---|
| AC13 | User and Administrator use foreign private IDs in read/update/delete/export/status/cancel | Same denial/not-found behavior as absent private resources; no role-based content bypass. |
| AC14 | Insert/update a graph edge referencing a different owner | Database constraint/policy rejects it without private metadata disclosure. |
| AC15 | Missing, malformed, or client-chosen owner context | Private data denied; current user cannot be changed through payload/query/header fields. |
| AC16 | Alternating owners on pooled connections, including exceptions/cancellation | Transaction-local context never leaks to the next owner. |
| AC17 | Runtime DB role tries schema/policy change, bypass, or unrestricted private access | Denied; migration credentials absent from serving/exec containers. |
| AC18 | Full table/view/function/trigger inventory | Every private object has an enforced owner path; global/auth/routing exceptions are explicit and narrow. `companion_instances` is truly instance-scoped and survives creator deletion; retirement journals retain owner attribution without parent/account cascades. |
| AC19 | Semantic search with another user's closest vector matches | Only the caller's authorized candidates/content are retrieved; no global-result leakage. |
| AC20 | Learning/compaction/continuation/cache activity for several owners | No cross-owner evidence, learned procedure, provider thread, result, or cache hit is delivered; native session/rollout/trace files are in the correct private owner-native home, with owner-scoped catalog/authentication caches. |
| AC21 | Fresh User starts Chat/Cron using a configured global or own native provider | Working private default agent and authorized service selection; no Settings access needed. Without a usable global default, Account offers only the two personal native sign-in routes and accurate shared-service availability. |
| AC22 | User directly calls shared-provider/MCP/Cloak configuration/authentication APIs or submits foreign/native launch controls | Shared administration and foreign private operations denied, including schema approval, trust changes, callbacks and credential-changing elicitations. Own bounded Codex/Claude configuration/authentication is allowed through Account; scope/type/owner fields cannot widen it. |
| AC23 | Two users receive different MCP resources/completions while a shared OAuth token rotates | Discovery, URIs, content, results, notifications, and elicitations stay private; no publication into global catalog; refresh serialized by credential generation. |
| AC24 | Global provider changes/deletion with active/idle dependencies, disabled/deleting owners, and concurrent selection edits | Active-work/reference fences cover all affected owners; only an authorized global replacement can migrate their selections. Owner transactions serialize with purge and private notifications; safe aggregate preview, history and revisions retained; no private-native replacement, reactivation, foreign thread or unknown-effect replay. |
| AC25 | Global template/rule/language-pack changes and creator deletion | Policy remains instance-scoped; private execution uses requesting owner; shared configuration survives creator removal. |

### 23.3 Cloak routing

| ID | Scenario | Required evidence |
|---|---|---|
| AC26 | One global connection serves bindings owned by two Administrators | Each inbound receipt/run/result has the binding owner's identity, not the connection creator's. |
| AC27 | Concurrent bindings for the same address, including null scope/thread values | Exactly one succeeds; foreign collision response reveals no private target details. |
| AC28 | Administrator chooses another owner's agent/project/conversation/device; restricted and unrestricted bindings | Foreign references rejected. Preserve the configured binding restriction and fixed cron scope; unrestricted bindings still resolve only their owner's eligible nodes, and descendants/raw handles cannot widen admitted scope. |
| AC29 | Duplicate/delayed event after binding removal/replacement, or previously unbound event | Original lineage retained or event rejected; no rerouting into a new owner's work. |
| AC30 | Demotion during channel run/outbox/voice processing | New channel effects fenced; uncertainty recorded; promotion does not replay cancelled work. |
| AC31 | Regular Harness User speaks through an allowed external native ID | Only configured administrator binding authority applies; no mapping to that person's private Harness account. |
| AC32 | Public/private bot with configured memory, tools, and native allowlist | Existing configured behavior retained; no forced separate-agent restriction introduced; unauthorized native triggers still denied. |

### 23.4 Runtime and storage isolation

| ID | Scenario | Required evidence |
|---|---|---|
| AC33 | Two owners explicitly target `harness`, including raw job/session IDs | Each resolves only to the correct owner's execution container and narrower scope; a native-provider connection cannot become a tool-execution connection. |
| AC34 | Chat, cron, subagent, terminal, media compression, native inference and explicit native sign-in concurrently wake stopped accounts | One admitted Pod generation per owner, atomic aggregate capacity reservations across owners, both component handshakes verified before work; no main-server native fallback. |
| AC35 | Work settles and meaningful activity expires | Runtime drains/stops at the configured idle boundary; persistent files remain. |
| AC36 | Polling, cached native status/catalog display, SSE keepalives, device heartbeat, or background tab continues | Does not keep an otherwise idle runtime alive or cold-start one. Explicit live native refresh is separately admitted; an already admitted pending sign-in retains its own bounded lease. |
| AC37 | Authorized work arrives during drain | Durable wake preserved; no dispatch into a closing generation and no overlapping replacement. |
| AC38 | Active PTY/browser/background process, media compression, native call/login/credential writer and multiple run leases | Live work prevents idle deletion until its own settlement/idle policy completes. An idle native host process alone does not pin the Pod. |
| AC39 | Long future timer/waiting state versus a running daemon | Timer can release compute and later wake it; daemon remains live work. |
| AC40 | Concurrent starts at capacity, image/mount/startup failure, or last waiter canceled during uncertain create | Potentially live generations retain reservations; bounded status; execution timeout separate; no fallback, oversubscription, or duplicate effects. |
| AC41 | Harness replacement and owner-component abrupt exit/OOM/eviction, with live/draining/stopped/failed Pods | Old orchestrator retired/fenced under Recreate; every actual owner/Pod/generation and both container identities reconciled, including unknown generations. Either component can stop first/without grace; no false readiness, stale credential writer or overlapping runtime. |
| AC42 | Old Pod force-deleted from API, execution container exits while native writer lives, or node is partitioned | Quarantine until both exact containers terminate or are fenced; API disappearance or execution-only termination cannot admit replacement. |
| AC43 | Shell inspects foreign/native state, control files, supervisors, and probe/native argv/environment/FDs | Separate mounts/PID namespaces prevent execution access to native credentials/processes/control; native worker has no workspace/execution-control/shared-server secrets. Both probes reveal no secrets; tokenless health exposes no control authority; shared Pod loopback/System V IPC/abstract sockets grant no credential or control privilege. A pending Claude sign-in runs in its own one-container Pod: no agent command can reach its loopback listener, an owner Pod's worker refuses to start one, and a running turn fences it across Pods while no Claude turn starts on stale credentials (section 13.1). |
| AC44 | Symlink/rename/hard-link attack on owner/root/control paths | Path validation and protected parents prevent mounting/reading another root. |
| AC45 | Network destination matrix including DNS, IPv6, NodePort, load balancer, metadata, other Pods | Required DNS/development traffic works; protected routes are blocked through all enabled forms. |
| AC46 | Widened Pod template, arbitrary hostPath/initializer, privilege, token mount, unapproved image or extra container | Only the two fixed shapes are admitted, by distinct role label value: the fixed narrow initializer and two approved regular non-root containers with asymmetric mounts, or the native-worker container alone with no initializer or workspace; no shared PID namespace or independent sidecar restart; Users cannot create/exec Pods; new manager RBAC has only required owner-runtime scope. Existing TLS/rotation RBAC and admission remain enforced, with root-rotator Secret authority absent from the server. |
| AC47 | Idle stop/restart, cache reclamation, and either image replacement | Required owner files, native credentials/state/generation journals and protected receipts survive; only identified disposable state is reclaimed after settlement/retention. Pinned toolchains/native binaries are ready without cold-start installation; old live handles end; native continuations are revalidated or rebuilt from settled history. |
| AC48 | CPU/memory/temp bounds under concurrent users and native calls | Both container profiles and concurrent processes are counted in aggregate admission; private temp/shm bounds hold; actual supported limits enforced, with failures settled without wider authority. Documentation states that no per-Pod process limit exists. |
| AC49 | Claimed hard workspace quota tested by direct shell writes, including nested remote/native storage | Each claimed filesystem/path bound is enforced; separately backed remote/native/snapshot storage is enforced or explicitly excluded/unenforced. PV capacity is never presented as a quota. |
| AC50 | Approved remote share mount/unmount/remount and foreign export/credential selection | Correct execution-container visibility, unmounted refusal, no cross-owner mount/local fallback; helper and direct network authority checked. Native worker has no workspace or nested remote mount; no unsupported recursive-read-only claim. |

### 23.5 Companion integration

| ID | Scenario | Required evidence |
|---|---|---|
| AC51 | User-bound package enrollment, lost response, renewal, and same-instance repair without a browser session | Machine proof resolves stored owner; owner/UUID/key preserved. Generic installer has no enrollment secret. Personalized material remains bound to its record; foreign material cannot silently take over an installation. |
| AC52 | Foreign device/job/desktop lease/artifact ID and cross-owner `node_copy` | Denied on every path, including status/cancel and both copy endpoints. |
| AC53 | One user enrolls/removes a device while another conversation continues | Only that owner's catalog/status changes; other continuations remain stable. |
| AC54 | Account disabled while device WSS remains connected | Work refused/fenced; only explicitly allowed maintenance remains; deleting owner revokes registration. |
| AC55 | Local Stop Agent, unavailable desktop permission, offline device, fixed companion scope | Local restrictions respected; no tool fallback outside the authorized node. Personal native inference and execution-backed media processing may wake/lease only the owner’s Pod without changing the admitted companion tool scope. |
| AC56 | User logs out, owner Pod sleeps, or TLS certificate renews | Intended device maintenance/enrollment and established personal native credentials persist; interactive native login from the ended session is settled. Browser, provider and device credentials remain distinct. |
| AC57 | Several Harness accounts use the same physical machine | Ownership enforced in Harness; documentation accurately describes shared local OS authority without promising local isolation. |

### 23.6 Browser, operations, and cutover

| ID | Scenario | Required evidence |
|---|---|---|
| AC58 | Alice logs out and Bob logs in across retained, disconnected, frozen and back/forward-restored tabs | No Alice content restored/rendered/queued under Bob; old streams cannot reconnect with Bob’s cookie. Retained UI stays hidden until session/context revalidation, and all private workspaces/streams are torn down. |
| AC59 | Old request completes late or old queued mutation obtains a new cookie | Session-context/CSRF boundary rejects or discards it; no automatic retry under a different identity. |
| AC60 | Pre-upgrade cached previews/old service worker, then upgrade and different-account login; delayed push | Verified cache retirement and new media context prevent old application-cache reuse; new push/OS notifications contain no private content; stale clicks reauthorize without old-action replay; preexisting offline/OS copies are not falsely claimed erased. |
| AC61 | User loads Account Providers, application or admin deep link with no prior state | Safe bootstrap and own Codex/Claude controls work in normal sections; no hidden administrative fetch/controller initialization or foreign catalog/authentication details. |
| AC62 | Account listing and administrative usage/runtime status | Only approved metadata/aggregates; no private paths, titles, transcripts, screenshots, or credentials. |
| AC63 | Logs, diagnostics, exceptions, support export, and callback URLs | Secrets/private content absent from application administrative diagnostics; no arbitrary private Pod-log viewer. |
| AC64 | Account disablement with server jobs, native tools, cron, channels, streams, and callbacks | New effects refused; cancellation settled or explicitly uncertain; unrelated owners unaffected. |
| AC65 | Administrator demoted to User | Core private sections and own native providers remain usable after fresh login; owned channel integrations suspended and old-session login controls invalidated. |
| AC66 | Account deletion after settled work | Only that owner's private data, including complete native homes/authentication state and profiles, is removed after all writers settle; devices revoked; shared credentials/configuration and other owners' native state survive. |
| AC67 | Cleanup/termination failure during deletion | Account remains denied; durable maintenance status retained; data/effects are not reassigned. |
| AC68 | Original single-owner data, devices and native accounts migrate | Stable IDs, ownership, canonical history and mapped native state preserved; only the original owner receives existing native credentials; new users receive no original private state. |
| AC69 | Multiple historical owners, mixed native homes or conflicting global configurations found | Preflight requires explicit mapping; no silent merge, transcript exposure or credential cloning. Unsafe continuations invalidate while canonical settled history remains. |
| AC70 | Non-native global conversion, native private retention, encrypted credentials and old same-owner joins | New Users consume approved global services or own native providers; historical attribution preserved. Native Chat default becomes its owner's preference; no global default references private state. |
| AC71 | Cutover fails or rollback is attempted | Deployment remains closed; no old anonymous app serves the migrated multi-user database. |
| AC72 | Documentation/UI describe namespace, hostPath, quota, TLS, and administrator trust | Claims match verified configuration and the owner's accepted trust model. |
| AC73 | Rename/change authentication metadata and review future federation contract | Ownership remains UUID-based; no email/name auto-linking or unused LDAP/federation runtime is introduced. |
| AC74 | Database/auth/session validation unavailable | Protected operations fail closed; no trusted-LAN owner fallback. |
| AC75 | Device certificate, session reference, or identity from another instance is supplied to wrong interface | Rejected by authentication/audience/instance boundary; no credential-type confusion. |
| AC76 | Release evidence review | Real browser/PostgreSQL/Kubernetes/companion checks recorded against final source/images; unrun mandatory gates block release. |

### 23.7 Authentication races and native runtime boundaries

| ID | Scenario | Required evidence |
|---|---|---|
| AC77 | Delayed renewal races logout/account switch/password change; polling and repeated renewals | No missing/revoked/expired session is recreated, ownership never changes, idle time is not renewed by polling, and the original absolute deadline remains fixed; new login creates a distinct key/context despite an old cookie. Security changes fence all old sessions; any replacement proves the current password. |
| AC78 | Sensitive account/administrative action outside the 5-minute fresh-authentication window; polling during the window | The action requires the password to be re-verified; polling and background traffic do not extend the window. |
| AC79 | Both pinned native providers start/resume with their supported text/media input paths, project config/hooks/local MCP, retained trust, foreign file/mention paths and concurrent owners | Every native launch occurs in the correct worker with no workspace mount; no project-config execution, unauthorized local file expansion or server-native fallback. Exact owner/run callbacks preserve Plan/Build, deny rules, node scope and receipts; supported requests, including existing image/tool-image paths, work with the managed native cwd. Each shipped binary passes before multi-user enablement; no unimplemented input capability is implied. |
| AC80 | Longest supported and overlong component-specific Unix-socket control paths | Both complete encoded pathnames fit the platform bound; real server-to-component connections work at the supported maximum; excessive configuration rejected before Pod creation, with no transport fallback. |

### 23.8 Personal native providers

| ID | Scenario | Required evidence |
|---|---|---|
| AC81 | Alice and Bob sign in to the same native kind simultaneously; another Administrator supplies their provider/login/thread IDs | Separate homes/accounts/admission gates and private responses; foreign IDs reveal no metadata and cannot read, complete, cancel or erase another owner's flow. |
| AC82 | Native sign-in outlasts the 10-minute Pod idle timeout, then expires or races logout/account disablement | Bounded 15-minute flow pins the Pod it runs in without sliding (for Claude, its own sign-in Pod, which also ends with it); current initiating session is required for follow-up. Writer retirement precedes disposal; a recorded unresolved authentication outcome gates inference/continuation reuse under AC88. Cancellation never falsely promises rollback. |
| AC83 | Several model presets share an owner/kind; preset is disabled/deleted, account replaced or explicitly erased | One native account/home remains; reference and active-operation fences apply. Deleting a preset does not erase other presets' credentials. Authentication-generation changes invalidate unsafe account/continuation state, independently of Pod generation. |
| AC84 | Owner Pod is stopped; Account/bootstrap repeatedly displays auth/catalog, then owner requests live refresh or inference | Cached owner-only metadata carries freshness and does not claim signed-out merely from stopped state; passive reads do not wake. Explicit work wakes, validates current state and reports precise auth/unavailable results without provider fallback. |
| AC85 | Native model drives companion-only tools, or HTTP model uses companion-only tools | Native inference wakes the owner Pod while tool callbacks retain the exact companion target; HTTP inference alone needs no owner Pod. Neither path gains unrequested `harness` execution or untracked native tools. |
| AC86 | Native worker sends unmatched/repeated callback, wrong owner/run/generation, overlarge stream or events after cancellation/reconnect | Typed bounded bridge rejects invalid authority/order; server alone dispatches tools. Lost/unknown effects retain receipts and are not replayed; worker cannot choose a new owner, node, permissions or administrative operation. |
| AC87 | Native personal Chat preference, global auxiliary defaults, private/global provider deletion and concurrent edits | Purpose capability checks hold; global defaults/replacements never reference private native state. Private deletion affects only its owner with explicit permitted replacement; no silent native-to-API or account substitution. |
| AC88 | Native worker cold-starts after idle disposal, image change or interrupted credential publication | Required native state/journals persist. A possibly live writer blocks replacement; after confirmed retirement, an unresolved authentication generation blocks inference/continuations but allows supported owner sign-in recovery and does not pin compute alone. With valid current auth, safe native reuse or fresh context from settled history succeeds without workspace mirroring/tool replay; retained files alone do not prove resumability. |
| AC89 | Owners' native credential choices and concurrent native use | Native credential choices stay owner-private without granting general Settings access; one owner's requests are never dispatched under another owner's account. |

### 23.9 Current companion, infrastructure and media integration

| ID | Scenario | Required evidence |
|---|---|---|
| AC90 | Two owners enroll devices, then one account is deleted | Both use the preserved instance UUID/trust hierarchy; private devices and enrollment proofs remain owner-bound. Deleting one owner does not reset instance trust/hostnames or affect another owner's devices. |
| AC91 | Instance root/hostname transition with multiple owners and offline/disabled devices | Existing transition/overlap/override rules apply to all eligible devices; one owner's acknowledgment cannot satisfy another's. Administrative diagnostics remain aggregate/sanitized and ordinary status reveals only public instance/own-device state. |
| AC92 | Companion routes use wrong proxy key, substituted owner, expired certificate or no browser cookie | Wrong route-family key and invalid proofs rejected; valid machine proofs bind stored owner without a browser session. Public trust retrieval works under its existing TLS/proxy contract without a device certificate and grants no work or human authority. |
| AC93 | Two owners stage upload/MCP/device media and request compression during cold start or drain | Correct owner's runtime admission and bounded roots used; no cross-owner cache/files/results. One aggregate server memory gate and distinct storage/delivery limits hold; cancellation settles process/readers before cleanup or admission release. Pure server file staging alone does not start a Pod. |
| AC94 | Staged-copy retirement races parent/account deletion, restart, lost acknowledgment or recreated original | Owner-attributed no-cascade journal/capture intent survives. Exact-copy receipt/hash/length reconciliation prevents blind delete replay; unresolved originals stay blocked, captured copies retire safely, and another owner's identical-content upload is unaffected. |
| AC95 | Browser HTTPS disable/hostname change with active account sessions and separate companion endpoint | Sole supported login HTTPS origin cannot be removed without a validated replacement. Fresh host-bound sessions and coherent public-origin/recovery/OAuth configuration; no HTTP downgrade, accidental browser-origin overlap or exposure of private device state. |
| AC96 | Database rollback with browser capabilities, devices and newer live generations | While writes remain stopped, retire/fence actual old work and reconcile every real Pod, including generations absent from backup. Restore cutoff/queue reconciliation quarantines unprovable dispatch/completion despite pending/unclaimed rows; no automatic replay, and pre-cutoff cron has an explicit missed-run decision. Later pre-cutoff/ambiguous ingress is rejected or quarantined even when its lost completion receipt makes it look new. Fresh restore epoch invalidates browser/setup/reset capabilities; complete authority reconciliation. Run all-owner companion reset; require fresh device UUIDs. Normal upgrades preserve valid sessions/registrations. |
| AC97 | Migration/runtime restart/new-user provisioning repeats after global-service cutover | No configured-LAN identity reappears; canonical schema migration never provisions private users by accident. One instance import preserves shared IDs/operator edits; each account receives only its own seeded private state. |
| AC98 | A User reconnects its failed MCP session while another owner uses the same approved service | Own recovery works without Settings authority or foreign session access; discovery cannot publish unapproved global definitions or change credentials/trust. |
| AC99 | Shared MCP/Cloak disable/delete/credential or endpoint replacement across active/idle/disabled owners | New dispatch/reference and stale-callback fences cover every owner; active work and unsent delivery settle or retain uncertainty. No broad cascade erases canonical private history/receipt tombstones or reroutes effects; interrupted cleanup resumes under bounded owner maintenance. |
| AC100 | Shared embedding endpoint changes model at equal dimensions while several owners index/search | Provider generation transition is serialized; stale commits and mixed-space comparisons are rejected; affected owners rebuild fairly under private transactions with no sampled-content leakage. |
| AC102 | Default Pod and per-account CIDR allowlist, including a broad range overlapping protected destinations, invalid entries and a change while the Pod runs | Default reaches public addresses and DNS only. An allowed range works for that account alone; protected destinations stay blocked; invalid ranges are refused; the change applies without a restart; Users cannot edit it. |
| AC101 | Durable backing unavailable and protected-backup recovery | Missing backing never creates empty owner/native roots on another filesystem. Required receipts persist and backup restore follows AC96. Documentation states that storage is unencrypted. |

## 24. Completion criteria and references

### 24.1 Definition of done

The implementation is complete when the fixed two-role experience works end to end, all private resource/effect paths obey the current account, shared integrations function for ordinary Users without management access, personal Codex/Claude configuration and execution work solely in the correct owner Pod, and on-demand execution is proven isolated across users. All mandatory acceptance scenarios must have passing evidence or a documented inapplicability that does not remove a delivered contract. A deployment capability needed for isolation cannot be marked inapplicable simply because it is difficult to establish.

The final source must contain no trusted-LAN user fallback, shared user-execution sidecar path, main-server native provider launch or credential-home path, administrative ownership bypass, per-feature override framework, User management of non-native/shared providers/MCP/Cloak, or silent provider/node fallback. Account exposes only the two specified private native provider kinds; it cannot become a general Settings interface. No new LDAP/OIDC service is required. Existing tests that cover cancellation, native receipts, tool policy, provider attribution, mount refusal, and browser behavior must remain meaningful after the refactor.

Finish with canonical documentation, migration/recovery instructions, validated manifests, and a concise evidence ledger. Record remaining operational limitations accurately: trusted administrators/operators, same-node execution/storage in this release, shared upstream credential authority, accepted Cloak exposure, native OS-user authority, unencrypted durable storage, no per-Pod process limit, and actual filesystem-specific quota capability. Do not claim cryptographic privacy from the trusted server or guaranteed exactly-once external effects.

### 24.2 Reviewed Harness source

All Harness links below pin the reviewed commit. Reconcile any later implementation checkout against these current source contracts; archived reviews and design proposals are not additional acceptance evidence.

- **S1 — Application and identity:** [Program.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Program.cs), [CurrentIdentity.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CurrentIdentity.cs), [DatabaseInitializer.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/DatabaseInitializer.cs), [Harness.Server.csproj](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Harness.Server.csproj).
- **S2 — Trust and execution:** [architecture.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/architecture.md), [execution.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/execution.md), [ApiProxyKeyGate.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ApiProxyKeyGate.cs), [OwnerOriginGate.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/OwnerOriginGate.cs).
- **S3 — Runtime and roots:** [ExecRuntime.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ExecRuntime.cs), [UnixSocketHttp.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/UnixSocketHttp.cs), [ExecutionRoots.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ExecutionRoots.cs), [WorkspaceSettings.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/WorkspaceSettings.cs), [execution-image Dockerfile](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Dockerfile), [LanguagePackManager.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/LanguagePackManager.cs), [launcher.c](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.ExecLauncher/launcher.c).
- **S4 — Deployment and storage:** [server.yaml](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/server.yaml), [workspace-storage.yaml](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/workspace-storage.yaml), [network-policy.yaml](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/network-policy.yaml), [remote-storage.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/remote-storage.md), [storage-helper.yaml](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/storage-helper.yaml), [KubernetesApiClient.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/KubernetesApiClient.cs), [HttpsAutomation.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/HttpsAutomation.cs), [README.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/README.md), [admission-policy.yaml](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/admission-policy.yaml), [tls-automation-rbac.yaml](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/tls-automation-rbac.yaml), [root-rotator.yaml](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/kubernetes/root-rotator.yaml), [nginx.conf](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/nginx.conf), [nginx-companion.conf](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/deploy/nginx-companion.conf).
- **S5 — Providers:** [ProviderRegistry.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ProviderRegistry.cs), [ProviderAuthenticationEndpoints.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ProviderAuthenticationEndpoints.cs), [ProviderCapabilities.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ProviderCapabilities.cs), [ProviderContracts.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ProviderContracts.cs), [providers.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/providers.md), [CronJobStore.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CronJobStore.cs), [ProviderDeletion.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ProviderDeletion.cs), [CodexAppServerRuntime.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CodexAppServerRuntime.cs), [ClaudeCodeRuntime.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ClaudeCodeRuntime.cs), [ClaudeCodeSettings.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ClaudeCodeSettings.cs).
- **S6 — MCP:** [McpConnectionManager.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpConnectionManager.cs), [McpStore.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpStore.cs), [McpOAuth.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpOAuth.cs), [mcp.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/mcp.md), [McpPromptCommands.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpPromptCommands.cs), [McpResourceService.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpResourceService.cs), [McpToolExecution.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpToolExecution.cs), [McpEndpoints.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpEndpoints.cs), [McpCommands.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/McpCommands.cs).
- **S7 — Channels:** [ChannelTransportWorkers.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ChannelTransportWorkers.cs), [ChannelManagementEndpoints.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ChannelManagementEndpoints.cs), [ChannelSubconversationRouter.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ChannelSubconversationRouter.cs), [channels.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/channels.md).
- **S8 — Settings and browser state:** [SettingsWorkspace.tsx](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/web/src/SettingsWorkspace.tsx), [App.tsx](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/web/src/App.tsx), [composerSession.ts](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/web/src/composerSession.ts), [AttachmentEndpoints.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/AttachmentEndpoints.cs), [DevicesView.tsx](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/web/src/DevicesView.tsx), [NodeControls.tsx](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/web/src/NodeControls.tsx), [RootTransitionBanner.tsx](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/web/src/RootTransitionBanner.tsx).
- **S9 — Implemented companion:** [companion.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/companion.md), [companion-implementation.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/design/companion-implementation.md), [http-contract.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Companion/docs/http-contract.md), [CompanionSchema.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionSchema.cs), [CompanionInstanceStore.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionInstanceStore.cs), [CompanionDeviceStore.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionDeviceStore.cs), [CompanionClientAuthenticator.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionClientAuthenticator.cs), [CompanionEnrollmentService.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionEnrollmentService.cs), [CompanionOwnerEndpoints.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionOwnerEndpoints.cs), [CompanionEndpoints.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionEndpoints.cs), [CompanionLifecycleWorker.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/CompanionLifecycleWorker.cs), [NodeRouting.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/NodeRouting.cs), [database restore runbook](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/setup.md#restoring-a-database), [companion-restore-reset.sql](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/scripts/companion-restore-reset.sql). Section 15 defines the account-overlay precedence. Current code/protocol takes precedence over stale design/archive descriptions; inspect later changes before implementation.
- **S10 — Native execution and authentication:** [ProviderTurnExecutors.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ProviderTurnExecutors.cs), [CodexAppServerProtocol.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CodexAppServerProtocol.cs), [CodexAccountService.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CodexAccountService.cs), [CodexAuthenticationScopeStore.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CodexAuthenticationScopeStore.cs), [CodexStartupAdmission.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CodexStartupAdmission.cs), [CodexProviderReconciler.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/CodexProviderReconciler.cs), [ClaudeCodeAccountService.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ClaudeCodeAccountService.cs).

- **S11 — Managed media and retirement:** [media.md](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/docs/media.md), [AttachmentStaging.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/AttachmentStaging.cs), [ManagedAttachmentRetirement.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ManagedAttachmentRetirement.cs), [MediaAdmission.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/MediaAdmission.cs), [MediaCompressionRunner.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/MediaCompressionRunner.cs), [MediaMemoryGate.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/MediaMemoryGate.cs), [MediaLimits.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/Companion/MediaLimits.cs), [ToolMediaPreviews.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/ToolMediaPreviews.cs).

- **S12 — Embedding-space lifecycle:** [EmbeddingSpaceGuard.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/EmbeddingSpaceGuard.cs), [EmbeddingIndexProfile.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/EmbeddingIndexProfile.cs), [MemoryIndexEndpoints.cs](https://github.com/kklouzal/Harness/blob/2f79ccbfb20f521daf88c7cf12a3d6e2b4e01d40/src/Harness.Server/MemoryIndexEndpoints.cs).

### 24.3 Primary technical references

References support framework/protocol/platform behavior. Product scope, defaults, routes, and implementation choices in this document are Harness decisions. Verify pinned dependency/runtime versions during implementation; source inspection is not a substitute for runtime proof.

- **R1 — Identity custom storage:** [Microsoft custom storage providers](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/identity-custom-storage-providers?view=aspnetcore-10.0). Framework managers and custom persistence contracts.
- **R2 — Cookie and Identity authentication:** [Cookie authentication](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/cookie?view=aspnetcore-10.0), [Identity configuration](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/identity-configuration?view=aspnetcore-10.0), [Identity for SPA backends](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/identity-api-authorization?view=aspnetcore-10.0), and the [ASP.NET Core 10 cookie-handler source](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Security/Authentication/Cookies/src/CookieAuthenticationHandler.cs). Session/cookie integration, delayed renewal, existing store-key reuse, and security-stamp behavior; custom stores must supply the specified rotation/revocation guarantees.
- **R3 — Data Protection:** [Microsoft configuration](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview?view=aspnetcore-10.0). Persistent protected keys in container deployments.
- **R4 — PostgreSQL RLS:** [Row security policies](https://www.postgresql.org/docs/current/ddl-rowsecurity.html). Policies, default denial, and table-owner/superuser/BYPASSRLS behavior.
- **R5 — Recovery and public authentication:** [OWASP Forgot Password guidance](https://cheatsheetseries.owasp.org/cheatsheets/Forgot_Password_Cheat_Sheet.html) and [authentication error handling](https://cheatsheetseries.owasp.org/cheatsheets/Authentication_Cheat_Sheet.html#authentication-and-error-messages). Purpose-bound, expiring single-use recovery, generic failures, timing discrepancies, and rate limits.
- **R6 — Password guidance:** [NIST SP 800-63B-4](https://pages.nist.gov/800-63-4/sp800-63b.html). Password length, blocklists and usability; Harness policy is not a certification claim.
- **R7 — Authorization:** [OWASP authorization guidance](https://cheatsheetseries.owasp.org/cheatsheets/Authorization_Cheat_Sheet.html). Default denial and per-request resource authorization.
- **R8 — Kubernetes volumes:** [Mount propagation](https://kubernetes.io/docs/concepts/storage/volumes/#mount-propagation), [read-only mounts](https://kubernetes.io/docs/concepts/storage/volumes/#read-only-mounts), and [persistent-volume access modes](https://kubernetes.io/docs/concepts/storage/persistent-volumes/#access-modes). Mount propagation support and RWO/RWOP distinctions; access modes are not per-user ACLs. Ordinary read-only mounts do not recursively constrain nested mounts, and recursive read-only requires propagation to be unset/None.
- **R9 — Kubernetes lifecycle:** [Forced Pod termination](https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/#forced-pod-termination), [node shutdown](https://kubernetes.io/docs/concepts/cluster-administration/node-shutdown/), [termination order](https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/#pod-termination-flow), and [node-pressure eviction](https://kubernetes.io/docs/concepts/scheduling-eviction/node-pressure-eviction/). API deletion is not process-termination proof; ordinary-container termination order and eviction grace require independent recovery.
- **R10 — Pod isolation:** [Pods](https://kubernetes.io/docs/concepts/workloads/pods/), [process namespace sharing](https://kubernetes.io/docs/tasks/configure-pod-container/share-process-namespace/), and [multi-tenancy](https://kubernetes.io/docs/concepts/security/multi-tenancy/). Pod containers share networking; process namespace sharing is a separate setting. Cross-user and same-owner component boundaries require the specified mounts, process settings, credentials and network controls together.
- **R11 — Pod security:** [Pod Security Standards](https://kubernetes.io/docs/concepts/security/pod-security-standards/). HostPath restrictions and workload security controls.
- **R12 — Cilium:** [Deny policies](https://docs.cilium.io/en/stable/security/policy/deny/). Explicit deny precedence and destination-policy composition.
- **R13 — LDAP transport/authentication:** [OpenLDAP TLS](https://www.openldap.org/doc/admin26/tls.html) and [RFC 4513](https://www.rfc-editor.org/rfc/rfc4513). Verified TLS and unauthenticated/empty-password bind behavior; use current TLS policy rather than obsolete cipher examples.
- **R14 — OIDC client:** [Microsoft OIDC web authentication](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/configure-oidc-web-authentication?view=aspnetcore-10.0). Confidential client, authorization code, PKCE, and local cookie integration.
- **R15 — Directory federation:** [Keycloak administration](https://www.keycloak.org/docs/latest/server_admin/index.html). LDAP/AD federation and standard application authentication.
- **R16 — OIDC identity:** [Claim stability](https://openid.net/specs/openid-connect-core-1_0.html#ClaimStability) and [subject identifier types](https://openid.net/specs/openid-connect-core-1_0.html#SubjectIDTypes). Issuer/subject mapping and pairwise subjects.
- **R17 — Kubernetes admission:** [Validating Admission Policy](https://kubernetes.io/docs/reference/access-authn-authz/validating-admission-policy/). Built-in template validation; confirm target-cluster support before rollout.
- **R18 — Browser cache and restoration:** [Clear Site Data](https://w3c.github.io/webappsec-clear-site-data/), [Chrome no-store/back-forward cache](https://developer.chrome.com/docs/web-platform/bfcache-ccns), and [page restoration](https://developer.mozilla.org/en-US/docs/Web/API/Window/pageshow_event). Verify actual cache retirement and restored-page/session behavior in supported browsers; prior downloads/offline copies remain outside application recall.
- **R19 — Linux Unix-domain sockets:** [Linux `unix(7)`](https://man7.org/linux/man-pages/man7/unix.7.html). Pathname socket address size, terminator allowance, and filesystem permissions.
- **R20 — Native provider configuration boundary:** Reviewed Codex [thread-start configuration loading](https://github.com/openai/codex/blob/6aaac694803004a63c6f393d153c96d22521a6b9/codex-rs/app-server/src/request_processors/thread_processor.rs) and [thread-start tests](https://github.com/openai/codex/blob/6aaac694803004a63c6f393d153c96d22521a6b9/codex-rs/app-server/tests/suite/v2/thread_start.rs). Project configuration/trust and local process loading are distinct from an empty model execution-environment list; reverify the actual shipped binary and Harness adapter.
- **R21 — Identity validation and persistence:** ASP.NET Core 10 [user storage calls](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Identity/Extensions.Core/src/UserManager.cs), [scheme registration](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Identity/Core/src/IdentityServiceCollectionExtensions.cs), [password validation](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Identity/Extensions.Core/src/PasswordValidator.cs), and [sign-in prechecks](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Identity/Core/src/SignInManager.cs). Verify the shipped servicing version; framework defaults do not supply scalar counting, security revisions or atomic storage guarantees.
- **R22 — Native provider authentication:** [Codex authentication](https://developers.openai.com/codex/auth), [Claude Code authentication](https://code.claude.com/docs/en/authentication), and [Claude Code CLI reference](https://code.claude.com/docs/en/cli-reference). Supported native/headless sign-in and private credential persistence; preserve the pinned Harness adapter's actual flow and complete state layout. Native credentials are not generic API-provider credentials.
- **R23 — Filesystem quota scope:** [Linux quota documentation](https://www.kernel.org/doc/html/latest/filesystems/quota.html). Limits apply independently per filesystem; local project quotas do not constrain separately mounted remote or native-state filesystems.
