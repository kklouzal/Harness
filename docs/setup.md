# Setup and operations

## Deployment boundary

Use a LAN you control and a Linux container host with functioning Landlock support. In Kubernetes, Harness runs each owner's commands in that owner's own on-demand Pod, non-root, with dropped capabilities, a read-only system tree and authenticated local control sockets ([Owner Pods](execution.md#owner-pods)). Failure to establish confinement is an error, not permission to run unconstrained.

**Compose has no execution.** Commands, terminals, the browser, git and language servers need a Kubernetes deployment, which is a cluster or the [one-machine installer](install.md) (k3s); under Compose those tools and coding projects report `execution_unsupported`, and nothing runs on the server instead. Compose remains for the web interface, chat with HTTP providers and development.

Every API route but the probes and the sign-in routes needs a signed-in session ([Accounts](accounts.md)). Sessions exist only on `Accounts:PublicOrigin`, which is `https` except on a loopback address. Compose defaults to `http://localhost:<port>` and terminates no TLS. To reach it from another machine, give the web container a certificate and publish its TLS port 8443 ([an override that does](voice-devices.md#compose-development)), and set `HARNESS_PUBLIC_ORIGIN` to that `https` address. Its port 80 serves pages only to a loopback name and sends any other to HTTPS, so a TLS proxy of your own has to forward to port 8443 too. The Compose database credentials are development defaults, and Compose's server logs in as the schema owner, so row-level security does not bind it there: use Kubernetes for more than one person. Compose publishes the web port on `127.0.0.1` unless `HARNESS_BIND_ADDRESS` names another address.

The server requires the web proxy key `HARNESS_PROXY_KEY` (Compose) or the `harness-proxy-key` Secret (Kubernetes); without it neither the server nor the web container starts. Generate it once with `openssl rand -hex 32` and keep it with your other deployment secrets; replacing it needs only a restart of both containers. See [Trust boundaries](architecture.md#trust-boundaries).

### Owner API hostnames

The owner API refuses any `Host` it does not know ([Trust boundaries](architecture.md#trust-boundaries)), which stops DNS rebinding. Loopback names always work. Under Compose, any other name or address you open Harness at needs to be in `HARNESS_ALLOWED_HOSTS`, for example `HARNESS_PUBLIC_ORIGIN=https://192.168.1.10:8443 HARNESS_ALLOWED_HOSTS=192.168.1.10`.

In Kubernetes, commands reach only DNS and the public Internet unless an Administrator allows more for an account. A model, repository, page, or document can contain untrusted instructions. Provider credentials and runtime-control state are not mounted into the command workspace, but credentials deliberately stored inside an agent’s workspace are accessible to that agent’s tools and browser.

## The first Administrator

There is no first-visitor election: the operator creates the first Administrator with the server image, under its ordinary runtime database login, and gets a one-time link valid for an hour. Until then the sign-in page says that this Harness has no accounts yet and names the command. A refused command says which argument was wrong (the username rule, a target that is not an account ID).

- **A new, empty instance:** `--bootstrap-admin --username <name> [--display-name <name>]`. Refused once any account exists.
- **An account left `pending` by the multi-user upgrade:** the existing owner keeps its UUID and data. Find it with `SELECT id FROM users` as the migration role, then `--bootstrap-admin --target <uuid> --username <name>`. It keeps the owner's display name unless you add `--display-name`. (Schema version 5 upgrades only from schema version 4; a single-owner database has to pass through earlier releases first.)

Under Compose: `docker compose run --rm server --bootstrap-admin --username admin`. In Kubernetes, run the same arguments as a one-off Pod with the server's image and environment. Trust the public root first on any browser that will use HTTPS.

Administrators invite everyone else from Settings → Accounts. If every recovery method is lost, `--recover-account --target <uuid>` ends that account's sessions and old password and prints a new link. Neither command is reachable from the API or an agent tool.

## Compose startup

From the repository root, on a Linux Docker host, with the model identifier your server has loaded and an address containers can reach:

```bash
export HARNESS_LLAMACPP_BASE_URL='http://host.docker.internal:8081/'
export HARNESS_LLAMACPP_MODEL='replace-with-your-loaded-model'
export HARNESS_COMPACTION_BASE_URL="$HARNESS_LLAMACPP_BASE_URL"
export HARNESS_COMPACTION_MODEL="$HARNESS_LLAMACPP_MODEL"
# Keep this key with your other deployment secrets.
export HARNESS_PROXY_KEY="${HARNESS_PROXY_KEY:-$(openssl rand -hex 32)}"

docker compose up --build -d
docker compose run --rm server --bootstrap-admin --username admin
```

Open the printed link, choose a password and sign in at `http://localhost:8080` (`HARNESS_PORT` changes the port). Compose supplies `host.docker.internal:host-gateway`; the model service must listen where containers can reach it, not only on an unrelated loopback interface.

Set chat and compaction import values together when they should use the same service. The Compose overrides are independent; changing only `HARNESS_LLAMACPP_BASE_URL` does not rewrite `HARNESS_COMPACTION_BASE_URL`. Configure a real embedding provider before expecting semantic message indexing. Exact prompt metrics and proper tools are required for the corresponding provider paths; an arbitrary API-compatible text endpoint is not sufficient.

The service dependency chain initializes workspace-volume ownership, starts PostgreSQL, applies the schema (`migrate-schema`), then starts the server and web. PostgreSQL uses `pgvector/pgvector:1.0.0-pg18-trixie`; a privileged first-volume initialization script creates `vector`. Ordinary application startup does not install extensions.

A volume first started before 2026-12-08 comes from the same image on Debian 12, whose C library sorts some text differently. PostgreSQL then warns of a collation version mismatch. Back up the database, stop the server and rebuild the indexes once:

```bash
docker compose stop server
docker compose exec postgres sh -ceu \
  'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --set=ON_ERROR_STOP=1 --command="REINDEX DATABASE \"$POSTGRES_DB\";" --command="ALTER DATABASE \"$POSTGRES_DB\" REFRESH COLLATION VERSION;" --command="ALTER EXTENSION vector UPDATE;"'
docker compose start server
```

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
docker compose ps
docker compose logs --tail=100 server
```

Liveness identifies the responding runtime. Readiness checks database availability. The other diagnostics need a signed-in session, so read them in the app rather than with `curl`: runtime status (`GET /api/runtime`, Administrator only) exposes execution-side availability and lifecycle data. Provider status/capabilities diagnose model reachability and supported primitives; none of these is a substitute for a bounded real tool turn or the test suite. Keep diagnostics scoped and do not paste credential-bearing logs into public issues.

## Start and find conversations in Chat

**Chat** lists the conversations of all your agents on the left. **New** beside
**Chats** asks which agent to chat with; the one you used last is already
chosen, so Enter is enough. With one agent the conversation starts at once.
**New** beside **Projects** starts work on code ([Coding](coding.md)). Projects
are listed above the chats, each with its coding conversations. The conversation
you choose decides whether the page shows the coding tools.

Chats are ordered by their latest activity, each with its agent's name; **Show
older** loads more. To give chats, projects or a project's conversations an
order of your own, drag a row (on a touchscreen, hold it first), or focus it and
press **Alt+↑** or **Alt+↓**. The order is the same on all your devices, new
conversations come in at the top, and **Sort by latest activity** beside the
heading goes back. Drag the line beside the list to make it wider or narrower;
far to the left it shuts, and the handle that stays opens it again. The search box finds a conversation by its title, its agent
or the words of a message, in any order; **Find related messages** also looks for some of the words and for the meaning. Press **Esc** to stop the response you see, as
**Stop** does. Subagents go on; **Stop all** in their list stops them too. With the keyboard in no field, start typing or paste: the text
goes into the message box. Chat keeps the open conversation across view changes and
same-tab reloads.

Files go into the message box by **Attach files**, by pasting or by dropping them, also
pictures and files that the chat itself shows ([attach a file again](media.md#attach-a-file-again)).
The **MCP** button above the chat switches tool servers on and off for this conversation
([MCP](mcp.md#selection)). While the agent works, a small cat shows what it is doing, and
new text fades in letter by letter. Both hold still when the device asks for reduced motion.

The **Agents** page manages agent creation, editing and deletion. Choosing an
agent there does not change Chat or discard its draft, and **New chat** in the
editor's header starts a conversation with that agent. Deleting an agent
removes its conversations from the list. **Memory Wiki** has its own Agent
dropdown; see [Wiki navigation](memory.md#wiki-navigation-and-maintenance-status).

The editor holds the agent's name, optional [gender](api.md#agent-gender) (Not set,
Female (she/her) or Male (he/him); the
[Sidechat reply decisions](channels.md#sidechat-reply-decisions) uses it in voice channels to
tell talk about the agent from talk to it), system prompt (up to 48 KiB) and optional
[step limit](providers.md#run-loop-recovery-and-limits), and its
[Active memory](memory.md) settings. An `AGENTS.md` in the agent's workspace is
delivered to every run as well ([project instructions](context.md#project-instructions));
the system prompt takes precedence where they conflict. Names need not be
unique, but agent lists show names only, so the editor points out a name
another agent already has. Deleting an agent removes everything stored under
it: its conversations and their history, its memory (wiki pages and saved
memories), its Cron jobs and its channel bindings; shared skills stay in the
Skill Library. Deletion is refused while one of its conversations has an active
run or an unsettled background job.

## Persistent state and backup

| Compose volume | Contents and handling |
|---|---|
| `postgres-data` | Canonical conversations, configuration, attachments, queues, skills and memory. Use PostgreSQL-aware backup/restore. |
| `workspace-data` | Per-owner trees under `users/`, with a `.harness-backing` marker the server requires before creating one. Agent files, source, build output, private home/temp/tool directories and artifacts. May contain user-provisioned credentials. |
| `channel-data` | Channel identity, credentials and encryption keys. Preserve account identity and key state together. |
| `web-search-data` | Web search settings and key ([not encrypted](web-search.md#persistent-state-and-deployment)). |
| `tools-data` | Installed language packs. Rebuilt by installing them again. |

Preserve the persistent volumes and credential-bearing state according to the deployment’s backup policy; a copied transcript summary is not a backup of original files or keys.

```bash
docker compose down             # stops services; retains named volumes
```

`docker compose down --volumes` intentionally removes this project’s named volumes, including database and workspace state. Do not use it as an ordinary upgrade or troubleshooting step.

## Upgrades and recovery

Run [verification](development.md#verification) on the exact source and lockfiles first. Take backups, record the source/image identities, and quiesce active work where required. Bootstrap SQL is idempotent but still requires fresh/upgrade regression testing. Deployment environment imports are one-time seeds; changing them does not replace settings already edited in PostgreSQL.

Interrupted tools may have performed side effects. On restart, inspect durable output, job state, and files before retrying. The execution lifecycle can block a conversation when foreground cleanup cannot be confirmed. Restore or restart the failed execution runtime and then restart Harness through its normal recovery; do not manually clear a guard merely to make a queued run start.

A server restart ends process-local browser and PTY handles. Durable background queues and eligible wake receipts have their own recovery rules. See [Execution](execution.md#restarts-and-settlement).

### Restoring a database

On a single machine, `sudo harness restore` does steps 1 to 3 and 5 ([Going back to a backup](install.md#going-back-to-a-backup)). Anywhere else they are the operator's.

A database cannot detect wholesale rollback using only state rolled back with it, and Harness keeps no external revocation evidence, so everything in a restored database is treated as possibly stale. Ordinary upgrades and server replacement never do this; valid sessions and registrations survive those.

1. Stop application writes and admissions (`kubectl -n harness scale deployment harness-server --replicas=0`, or stop the Compose `server` service). Stop device and owner-Pod work first where you can: what keeps running stays unknown.
2. Restore the database, with the rest of the backup set in section 20.2 of the [multi-user design](design/multi-user-implementation.md#202-backups-and-restore).
3. Run the fence and the companion reset, in either order, with the **migration role**: row-level security would hide every other owner's rows from anything else, and both scripts refuse to run under it. Both are safe to repeat. `PGTZ` is the instance's time zone, in which the fence finds the next run of a schedule set to a time of day; without it that one run comes at the database's.
   ```
   PGTZ="$INSTANCE_TIME_ZONE" psql "$MIGRATION_CONNECTION_STRING" -v ON_ERROR_STOP=1 -f scripts/restore-fence.sql
   psql "$MIGRATION_CONNECTION_STRING" -v ON_ERROR_STOP=1 -f scripts/companion-restore-reset.sql
   ```
4. Reconcile accounts by hand against what happened after the backup: a role, a disablement, a recovery address or a deletion made since then is not in the restored state. Use `--recover-account` and the account routes once Harness is up; until then, keep any account in doubt disabled with `UPDATE users SET state='disabled' WHERE id=...`. A deletion made after the backup has to be requested again, since its rows are back while its files are gone. An account created after the backup is the reverse: its rows are gone and its files stay under `workspaces/users/<uuid>` and `native/<uuid>` for you to remove.
5. Start Harness. Startup reconciliation lists actual Pods, deletes any no row claims, and proves each restored generation ended before admitting anything.
6. Sign in again and add each computer again from the Devices page (Add device, then run the new setup file with `--replace`: in a terminal or Command Prompt, type the file's path, a space and `--replace`; opening the file by double-click passes no option, and its setup window offers the replacement only when the computer is registered with another Harness or its registration was removed). Each gets a new device UUID.

What the fence does (`harness_instance.restore_epoch` advances and `recovery_cutoff` records when):

- Every browser session and outstanding invitation, setup or email capability ends, and every security stamp rotates, which voids reset tokens.
- Restored `Ready` runtime rows stop being authority over any Pod.
- Queued and running runs, tools, jobs, compactions and pending elicitations are failed with a message saying whether they ran is unknown. None is replayed, and a message waiting behind one of them stays in its conversation as a turn that did not run. Open questions stay open (in a backup from before schema 66, one that was holding such a message closes). Pending wakes and provider continuations end with an autonomous epoch.
- Cron: each recurring job skips what was due and keeps its phase, or its time on its chosen weekdays. A result with no delivery decision yet is not sent. A one-shot that was due may have fired after the backup, so it moves a year out for its owner to reschedule or remove.
- Channels: unsent delivery fails, a send in progress becomes unknown, and every route and connection generation ends. A later redelivery from before the cutoff, or with no date, is refused even with its receipt lost to the rollback.

As an independent check, the connection route refuses a leaf whose serial is absent from the issuance records, which catches a device newer than the restored database, and reports `registration_required`. See [Native companion](companion.md).

## Retention and deletion

Deleting an account is its own flow, with what stays behind listed in [Accounts](accounts.md#deletion).

Storage governance enforces bounded cleanup with a 120-day age floor for eligible classes; it does not mean all data older than 120 days disappears. Canonical knowledge, source availability, published skills, temporary staged data and retired payloads have distinct rules.

Reviewed generic skills can survive routine cleanup of their original conversation; actual qualifying foreground use renews their inactivity clock. Browsing or maintenance does not. Explicit privacy deletion/correction can withdraw affected derivatives regardless of age. See [Memory](memory.md#retention-and-forgetting) and [Learned skills](skills.md#retention-and-withdrawal) before interpreting cleanup counts or deletion outcomes.

## Kubernetes and HTTPS

Native companions need this deployment, because cert-manager issues their certificates. **A signed-in account's web access means command execution on every computer that account enrolled, as the enrolling user**, and a command running on a device can reach the web API over the LAN and use any browser session stored on that computer; read [Trust boundaries](architecture.md#trust-boundaries) before adding a device. `harness-web` serves browser HTTPS on its own TLS listener ([runbook](../deploy/kubernetes/sites/home/README.md#browser-https)); Harness manages no Ingress.

The [Kubernetes deployment guide](../deploy/kubernetes/README.md) describes the manifests and how to write a site overlay. The [original multi-node site's runbook](../deploy/kubernetes/sites/home/README.md) describes that site’s image distribution, secrets, PVCs and cert-manager setup. Its checked-in image tags are release records, not proof that the latest source is built or deployed. Verify/revise the intended image identities and site addresses before applying them.

Attachment uploads send one file per HTTP request. The web proxy allows the deployment ceiling of **256 MiB + 64 KiB multipart**
(268,500,992 bytes), for model media; anything else stops at 25 MiB in the server. The separate per-turn allowance is six files / 512 MiB.
Have the operator align any externally managed proxy in front of it with this body limit.

`Accounts:PublicOrigin` and the managed browser hostname name one origin. `DELETE /api/https` refuses (`public_origin_required`) while that hostname is the only browser HTTPS origin, and `PUT /api/https` refuses a hostname the configured origin does not name (`public_origin_mismatch`): to rename, change the setting and restart, then set the hostname, and sign in again at the new origin.

Managed HTTPS is opt-in and requires the documented Kubernetes permissions/controllers. Its public-CA download does not expose the CA private key. Trust the issuing CA through the operating system/browser policy rather than treating a certificate-warning bypass as a secure-context configuration. Every response on the TLS listener carries `Strict-Transport-Security: max-age=31536000` (one year, without `includeSubDomains` or `preload`, because other services may share the parent domain); plain HTTP never carries it. A browser that has seen it goes to HTTPS for that hostname by itself and offers no click-through past a certificate error, so trust the CA before opening the page; the CA download on port 80 stays reachable by address. Browser push requires the appropriate trustworthy origin and separate permission.

## Implementation reference

[`compose.yaml`](../compose.yaml); [`001-vector.sql`](../deploy/compose/postgres-init/001-vector.sql); [`ExecRuntime.cs`](../src/Harness.Server/ExecRuntime.cs); [`StorageGovernance.cs`](../src/Harness.Server/StorageGovernance.cs); [`RunExecutionSettlement.cs`](../src/Harness.Server/RunExecutionSettlement.cs).

[Documentation index](README.md) · [Project README](../README.md)
