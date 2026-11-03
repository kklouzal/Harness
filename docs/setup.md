# Setup and operations

## Deployment boundary

Use a trusted LAN and a Linux container host with functioning Landlock support. Harness starts execution with a separate non-root sidecar, dropped capabilities, a read-only system tree, and an authenticated local control socket. Failure to establish confinement is an error, not permission to run unconstrained.

The configured identity key maps requests to one stable local user; it is not a browser login system. Protect the web service and ingress. The Compose database credentials and `local-user` fallback are development defaults, not an Internet deployment policy. Compose publishes the web port on `127.0.0.1` unless `HARNESS_BIND_ADDRESS` names another address; arrange host firewall or trusted ingress restrictions before publishing it on a reachable interface.

The server requires the web proxy key `HARNESS_PROXY_KEY` (Compose) or the `harness-proxy-key` Secret (Kubernetes); without it neither the server nor the web container starts. Generate it once with `openssl rand -hex 32` and keep it with your other deployment secrets; replacing it needs only a restart of both containers. See [Trust boundaries](architecture.md#trust-boundaries).

### Owner API hostnames

The owner API refuses any `Host` it does not know ([Trust boundaries](architecture.md#trust-boundaries)), which stops DNS rebinding. Loopback names always work. Binding Compose to a LAN address needs that address or name in `HARNESS_ALLOWED_HOSTS`, for example `HARNESS_BIND_ADDRESS=192.168.1.10 HARNESS_ALLOWED_HOSTS=192.168.1.10`.

### Compose network isolation

The `exec-runtime` service, where agent commands run, is on its own `execution` network: it has outbound access but no route to the `server`, `web` or `postgres` containers, by name or address (it reaches the server only through the shared control socket). This matters beyond the API: the Compose database password is a public default. The init container has no network. What Compose cannot isolate is the host itself: a port published on every interface (`HARNESS_BIND_ADDRESS=0.0.0.0`) is reachable from the execution network through its gateway address, and through it the web proxy and the owner API. Publish on loopback (the default) and reach it through a trusted reverse proxy or SSH forward, or add a host firewall rule (for example in Docker's `DOCKER-USER` chain) that drops traffic from the execution network to the published port. Services on the host or LAN, such as model endpoints, stay reachable from commands.

Commands have normal network access unless the operator restricts it externally. A model, repository, page, or document can contain untrusted instructions. Provider credentials and runtime-control state are not mounted into the command workspace, but credentials deliberately stored inside an agent’s workspace are accessible to that agent’s tools and browser.

## Compose startup

Follow the [root quick start](../README.md#start-with-docker-compose) and set the actual loaded model identifier and reachable base URL. Compose supplies `host.docker.internal:host-gateway`; the model service must listen where containers can reach it, not only on an unrelated loopback interface.

Set chat and compaction import values together when they should use the same service. The Compose overrides are independent; changing only `HARNESS_LLAMACPP_BASE_URL` does not rewrite `HARNESS_COMPACTION_BASE_URL`. Goal observation can remain disabled during initial setup. Configure a real embedding provider before expecting semantic message indexing. Exact prompt metrics and proper tools are required for the corresponding provider paths; an arbitrary API-compatible text endpoint is not sufficient.

The service dependency chain initializes workspace/control-volume ownership, starts the credential-separated execution runtime and PostgreSQL, then starts the server and web. PostgreSQL uses `pgvector/pgvector:pg18`; a privileged first-volume initialization script creates `vector`. Ordinary application startup does not install extensions.

For an older existing Compose volume that lacks the extension, back up the database, stop application writes and run the idempotent extension command through the already-privileged bootstrap role:

```bash
docker compose stop server
docker compose exec postgres sh -ceu \
  'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --set=ON_ERROR_STOP=1 --command="CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;"'
docker compose start server
```

First-init scripts do not rerun merely because an existing volume is restarted. Do not grant a production application role broad extension-management privileges to bypass a missing migration.

## Verify layers separately

```bash
curl --fail http://localhost:8080/api/health/live
curl --fail http://localhost:8080/api/health/ready
curl --fail http://localhost:8080/api/runtime
curl --fail http://localhost:8080/api/provider/status
docker compose ps
docker compose logs --tail=100 server exec-runtime
```

Liveness identifies the responding runtime. Readiness checks database availability. Runtime status exposes execution-side availability and lifecycle data. Provider status/capabilities diagnose model reachability and supported primitives; none of these is a substitute for a bounded real tool turn or the test suite. Keep diagnostics scoped and do not paste credential-bearing logs into public issues.

## Choose an agent in Chat

On **Chat**, use the **Agent** dropdown directly below **Conversations** to
switch agents and see their conversations. The **Agents** page manages agent
creation, editing and deletion; choosing an agent there does not change Chat or
discard its draft. Chat keeps its selection across view changes and same-tab
reloads, and returning to an agent reopens the conversation you last had open
with it. If its selected agent is deleted, Chat selects a remaining agent, or
shows the empty state when none remain. **Memory Wiki** has its own Agent
dropdown; see [Wiki navigation](memory.md#wiki-navigation-and-maintenance-status).

## Persistent state and backup

| Compose volume | Contents and handling |
|---|---|
| `postgres-data` | Canonical conversations, configuration, attachments, queues, goals, skills and memory. Use PostgreSQL-aware backup/restore. |
| `workspace-data` | Agent files, source, build output, private home/temp/tool directories and artifacts. May contain user-provisioned credentials. |
| `codex-data` | Native provider authentication/state. Back up privately; do not mount it in exec. |
| `channel-data` | Channel identity, credentials and encryption keys. Preserve account identity and key state together. |
| `exec-control` | Server/sidecar local socket and control token. Do not expose it to commands or treat it as user data. |

Keep the trusted-LAN identity key stable when restoring the database. Changing it selects a different user, not a rename. Changing display name alone updates that user. Preserve the persistent volumes and credential-bearing state according to the deployment’s backup policy; a copied transcript summary is not a backup of original files or keys.

```bash
docker compose down             # stops services; retains named volumes
```

`docker compose down --volumes` intentionally removes this project’s named volumes, including database and workspace state. Do not use it as an ordinary upgrade or troubleshooting step.

## Upgrades and recovery

Run [verification](development.md#verification) on the exact source and lockfiles first. Take backups, record the source/image identities, and quiesce active work where required. Bootstrap SQL is idempotent but still requires fresh/upgrade regression testing. Deployment environment imports are one-time seeds; changing them does not replace settings already edited in PostgreSQL.

Interrupted tools may have performed side effects. On restart, inspect durable output, job state, and files before retrying. The execution lifecycle can block a conversation when foreground cleanup cannot be confirmed. Restore or restart the failed execution runtime and then restart Harness through its normal recovery; do not manually clear a guard merely to make a queued run start.

A server restart ends process-local browser and PTY handles. Durable background queues and eligible wake receipts have their own recovery rules. See [Execution](execution.md#restarts-and-settlement).

### Restoring a database

A database cannot detect wholesale rollback using only state rolled back with it, and Harness keeps no external revocation evidence, so a restored device registration is trusted again only through fresh enrollment. Copying a stale backup into place does not preserve revocation. With companions enrolled:

1. Stop application writes (`kubectl -n harness scale deployment harness-server --replicas=0`, or stop the Compose `server` service) and restore the database.
2. Run the reset, which revokes all active devices and invalidates all unused setup credentials. It is idempotent and keeps revoked rows as tombstones: `psql "$CONNECTION_STRING" -v ON_ERROR_STOP=1 -f scripts/companion-restore-reset.sql`
3. Start Harness and re-enroll each computer from the Devices page. Each gets a new device UUID.

As an independent check, the connection route refuses a leaf whose serial is absent from the issuance records, which catches a device newer than the restored database, and reports `registration_required`. See [Native companion](companion.md).

## Retention and deletion

Storage governance enforces bounded cleanup with a 120-day age floor for eligible classes; it does not mean all data older than 120 days disappears. Canonical knowledge, source availability, published skills, temporary staged data and retired payloads have distinct rules.

Reviewed generic skills can survive routine cleanup of their original conversation; actual qualifying foreground use renews their inactivity clock. Browsing or maintenance does not. Explicit privacy deletion/correction can withdraw affected derivatives regardless of age. See [Memory](memory.md#retention-and-forgetting) and [Goals and skills](goals-and-skills.md#retention-and-withdrawal) before interpreting cleanup counts or deletion outcomes.

## Kubernetes and HTTPS

Native companions need this deployment, because cert-manager issues their certificates. **Web UI access means command execution on every enrolled computer, as the enrolling user**, and a command running on a device can reach the owner API over the LAN; read [Trust boundaries](architecture.md#trust-boundaries) before adding a device. Browser HTTPS is available both through the Ingress and on `harness-web`'s own TLS listener; the [runbook](../deploy/kubernetes/README.md#moving-browser-https-off-the-ingress) moves it.

The [Kubernetes runbook](../deploy/kubernetes/README.md) describes one site’s image distribution, secrets, PVCs, ingress and cert-manager setup. Its checked-in image tags are release records, not proof that the latest source is built or deployed. Verify/revise the intended image identities and site addresses before applying them.

Attachment uploads send one file per HTTP request. Both the web proxy and newly
configured managed HTTPS ingress allow the deployment ceiling of **256 MiB + 64 KiB multipart**
(268,500,992 bytes), for model media; anything else stops at 25 MiB in the server. The separate per-turn allowance is six files / 512 MiB.
An older managed Ingress may retain the former 11 MiB proxy limit: a source/image
upgrade alone does not change that existing resource. During an authorized upgrade,
save its existing hostname again in Settings → HTTPS to reconcile the annotation,
or have the operator align an externally managed proxy with this body limit.

Managed HTTPS is opt-in and requires the documented Kubernetes permissions/controllers. Its public-CA download does not expose the CA private key. Trust the issuing CA through the operating system/browser policy rather than treating a certificate-warning bypass as a secure-context configuration. Browser push requires the appropriate trustworthy origin and separate permission.

## Implementation reference

[`compose.yaml`](../compose.yaml); [`001-vector.sql`](../deploy/compose/postgres-init/001-vector.sql); [`ExecRuntime.cs`](../src/Harness.Server/ExecRuntime.cs); [`StorageGovernance.cs`](../src/Harness.Server/StorageGovernance.cs); [`RunExecutionSettlement.cs`](../src/Harness.Server/RunExecutionSettlement.cs).

[Documentation index](README.md) · [Project README](../README.md)
