# The original multi-node site: runbook

This is the runbook of the original multi-node site, the cluster Harness was first deployed on, and an example of a real cluster deployment. Its node names (`k8s-wk-01`, `k8s-cp-01`, `k8s-cp-03`), addresses, host names, model servers, image tags and rollout history are specific to that site: do not copy them without checking them against your own cluster. For the layout of the manifests and how to write your own site overlay, see the [Kubernetes deployment guide](../../README.md); for one machine, [Installing on one machine](../../../../docs/install.md); for portable setup and feature contracts, the [documentation index](../../../../docs/README.md). Paths such as `sites/home/site.env` and `base/server.yaml` below are relative to `deploy/kubernetes/`.

The manifests define one Harness server Pod and one web replica in namespace `harness`, and namespace `harness-execution`, where the server creates one on-demand Pod per owner and, during a Claude sign-in, a one-container sign-in Pod beside it ([Owner Pods](../../../../docs/execution.md#owner-pods)). The images each workload runs and the source commits stamped on the server and web are recorded in `sites/home/site.env`; verify the intended source/image identity before deployment. The kustomization intentionally does not deploy PostgreSQL, DNS, cert-manager, ingress-nginx, or secret values. Harness creates its fixed-name private-CA, device-CA and leaf Certificate resources only after a hostname is saved in Settings. It also deploys `harness-companion-proxy` and the daily `harness-root-rotator` CronJob, the admission policies that limit what the server and the rotator can get signed, and the Service address below.

## Layout

- `base/`: what every Harness site deploys, with no site value. Each site value is a `SITE-VALUE-REQUIRED` placeholder, so a base file cannot be applied on its own.
- `components/site-values/`: writes the overlay's `site.env` entries into the base (Kustomize `replacements`), including the owner-Pod admission policy's pinned images, node and host roots, which are policy variables.
- `sites/home/`: this cluster. `site.env` holds every site value and is the release record: the image each workload runs and the server and web source commits. It also holds this cluster's storage (`worker-storage.yaml`, and the retained `k8s-cp-03` pairs in `workspace-storage.yaml` and `storage-credentials.yaml`), `harness-web-lan` (`web-lan.yaml`), the companion proxy's LoadBalancer address and the CIDR and ingress-controller denies it adds to the network policies.

File names below are in `base/` unless they are this cluster's own. Apply the rendered overlay, never a base file, and check it first; `-l <label>` limits the apply to a subset:

```bash
scripts/check-deploy-render
kubectl diff -k deploy/kubernetes/sites/home
kubectl apply -k deploy/kubernetes/sites/home
```

## Assumptions

- The five images the manifests name ([Build, distribute, and deploy](#build-distribute-and-deploy)) have been imported into the `k8s.io` containerd namespace on all schedulable nodes.
- PostgreSQL is reachable at `postgres-pgvector.data-services.svc.cluster.local:5432`; the Secrets `harness-postgres-migration` and `harness-postgres-runtime` ([Provisioning owner Pods](#provisioning-owner-pods)) provide `host`, `port`, `database`, `username`, and `password` keys selecting database `harness`, and the deployment assembles each connection string from them. The target database must already have the `vector` extension installed by a privileged database migration; the non-superuser Harness role only verifies that prerequisite at startup.
- llama.cpp is reachable from pods at `http://192.168.1.250:18080/` and serves `/models/gemma-4-E2B-it-qat-UD-Q4_K_XL.gguf`.
- The OpenAI-compatible embedding endpoint is separately reachable at `http://192.168.1.250:18081/`, serves `embeddinggemma2`, and returns 768-dimensional vectors. These settings seed the default embedding provider on a fresh database only; afterwards the provider registry (Settings → Providers) is authoritative.
- Compaction uses its own `Compaction__*` settings even when their current values match `LlamaCpp__*`. `Compaction__BaseUrl` must point to a generation-capable llama.cpp endpoint (currently port `18080`), never the embeddings endpoint on port `18081`.
- Node `k8s-wk-01` has space for the workspace, channel, web-search, storage-credential, tools and native trees under `/srv/harness`. Size the backing filesystem for the measured data and growth. The installed language packs use about 1 GiB, and upgrades need room for two versions during publication. The five static hostPath PVs in `sites/home/worker-storage.yaml` pin the server to the worker and use `Retain`.
- Codex CLI `0.180.0` and Claude Code `2.1.358` are pinned in the native-worker image only. Each owner's worker mounts its own `/srv/harness/native/<owner>` at `/var/lib/harness/native`, created by the server with mode `0700`, UID/GID `1654`; the server image has neither CLI.
- Cloak's official Bot SDK is pinned in the server image and runs under the bundled Node runtime. `/var/lib/harness/channels` is a dedicated persistent mount owned by UID/GID `1654` with mode `0700`; it contains write-only bot tokens and SDK E2EE identity/conversation keys. Owner Pods do not mount it. Treat `/srv/harness/channels` as credential-bearing backup material, allow server egress to the hosted or configured self-hosted Cloak WebSocket endpoint, and keep the server Deployment at one replica until cross-instance account leases are implemented.
- `172.16.8.18` is either free in the Cilium LB pool or already assigned only to the canonical `harness/harness-web-lan` Service immediately before apply. The deployment requests it with `io.cilium/lb-ipam-ips`.
- The web image's NGINX config resolves the Compose hostname `server:8080`; the internal Service intentionally keeps that name. `publishNotReadyAddresses` lets NGINX start before the database readiness check succeeds.
- The cluster CNI is Cilium (1.19 here: kube-proxy replacement with per-packet load balancing, `enable-non-default-deny-policies: "true"`), which enforces the deny-only `harness-server-egress` CiliumNetworkPolicy (`network-policy.yaml`). It keeps the server Pod's own outbound requests (MCP servers, provider endpoints) from reaching the web proxy: the `harness-web` Pods, the `ingress-nginx` controller Pods (labels `app.kubernetes.io/name: ingress-nginx`, `app.kubernetes.io/component: controller`), the LoadBalancer addresses `172.16.8.17` and `172.16.8.18`, and the NodePort range on every node. The server needs none of them today (no MCP server, channel or provider endpoint is published through that ingress controller); all its other egress is unaffected. A service published only through this ingress controller is unreachable from Harness, so publish an MCP server or other dependency another way. Update the policy when either address, the ingress controller's labels or the NodePort range changes ([Trust boundaries](../../../../docs/architecture.md#trust-boundaries)).
- `172.16.8.19` is free in the Cilium LB pool or assigned only to `harness/harness-companion-proxy`, and that address and `172.16.8.18` are on the `harness-server-egress` deny lists ([Native companion](../../../../docs/companion.md)).
- Kubernetes provides `ValidatingAdmissionPolicy` (v1.36.8 here). The policies are cluster-scoped objects, each bound to the namespace it guards (`harness`, or `harness-execution` for owner Pods) and matching one ServiceAccount.
- Web Push is optional and disabled when the `harness-web-push` Secret is absent. Native browser notifications require a secure origin; the retained plain-HTTP LoadBalancer remains useful for health/recovery but does not satisfy that browser requirement.
- cert-manager must already exist. Only the server container receives a short-lived projected service-account token. Its namespaced Role can create Issuer and Certificate objects because Kubernetes cannot name-scope `create`; all reads, patches, and deletions are restricted to Harness's fixed resource names. Owner Pods receive neither that token nor any Kubernetes API permission.
- This site's server uses `https://172.16.0.12:6443/` on `k8s-cp-03` for managed HTTPS and owner Pod operations. Before moving the server, a probe Pod on `k8s-wk-01` reached that endpoint with the projected CA and the Harness service account. Other deployments retain the generic in-cluster default unless they configure a verified HTTPS API origin. The October 6 audit recorded earlier service-VIP timeouts.
- The interactive server container mounts `/tmp` from its own `1Gi` memory-backed `emptyDir`. Each owner's execution container separately mounts two `1Gi` memory-backed `emptyDir` volumes at `/tmp` and `/dev/shm`. The server has a `4608Mi` memory limit (including headroom for [Sidechat](../../../../docs/channels.md#sidechat-reply-decisions)) and the execution container a `5Gi` limit (with a `2Gi` request), preserving command headroom because memory-backed volume use counts against the writing container. These volumes survive a restart of their respective container within the same Pod, but Kubernetes removes them when the Pod is removed or replaced. Agent commands cannot access the server's `/tmp`; execution `/tmp` is volatile and shared by commands in that container, so `TMPDIR` and `TMUX_TMPDIR` remain the private, persistent `<workspace>/.tmp` defaults (`<workspace>` is documentation notation, not an exported variable). Native exec output beyond each 65,536-byte inline stream preview is preserved beneath that workspace PVC. The static NGINX web container has no command-execution surface or interactive tooling, so it does not carry the added tools or a separate `/tmp` mount.

## Time zone

**The instance's time zone** is one zone, shared by the model's status snapshot, the `yield_until` reply, Dreaming's and consolidation's local days, and commands' `TZ`. It is `HARNESS_EXEC_TIME_ZONE` when that variable is set for the server (an operator's deliberate choice, in `server.yaml`), otherwise the server process's own zone, which is the node's (below). The execution image carries a default (`America/Phoenix`); when the instance's zone is another one, the server names it on each owner Pod's execution container as `HARNESS_EXEC_TIME_ZONE`, which the admission policy admits there as a zone name and nowhere else, so a command's `date` agrees with what the model was told. A Pod of an instance in the default zone carries no such variable and is unchanged. A node zone file that matches no named zone (`Local`) cannot be given to commands: the server shows its UTC offset and commands keep the image's zone; set `HARNESS_EXEC_TIME_ZONE` on the server to name one. Running owner Pods keep the zone they started with until they are replaced.

The server container uses the node's time zone: the `node-localtime` volume mounts the node's `/etc/localtime` (hostPath, type `File`, read-only) at `/etc/harness/localtime`, and `TZ` names that file. Dreaming and Wiki consolidation start at the instance zone's midnight ([Dreaming](../../../../docs/memory.md#dreaming)), and the status snapshot and yield reply show it; nothing else in the server or the child processes that inherit its environment (the Cloak supervisor, ffprobe) depends on its local zone, since timestamps are stored as `timestamptz`. Mounting over the image's `/etc/localtime` does not work: it is a symlink to `/usr/share/zoneinfo/UTC`, so the runtime places the mount on that zoneinfo file and .NET still reports UTC (checked with the aspnet 10.0.14 image). With the mount and `TZ`, .NET identifies the node's zone by finding a zoneinfo file with the same content: `America/Phoenix` for this site, but a backward-compatibility link for some zones (`GB`, `Asia/Calcutta`) and `Local` for a file matching none (all checked with that image). Maintenance status therefore names the zone through the image's tzdata link table (`Europe/London`, `Asia/Kolkata`) or, for `Local`, by its UTC offset; `ProcessTimeZoneTests` runs the zone-dependent cases in a child process with `TZ` naming a zone file. The file is read when the server starts, so after changing a node's time zone restart the server Pod; a node without `/etc/localtime` keeps the Pod from starting rather than silently running in UTC. The namespace has no Pod Security labels and the server already uses hostPath volumes; the hostPath-restricting admission policy (`harness-owner-pods`) covers only owner Pods in `harness-execution`. The other Pods keep UTC: the web and companion proxies are static NGINX, the storage helper and the root rotator do no local-time work (the rotator's CronJob schedule is interpreted by the controller manager), and owner Pods give commands `TZ` from `HARNESS_EXEC_TIME_ZONE`.

## Native provider state

Harness uses .NET 10 LTS and SDK 10.0.405, and every .NET image uses the ASP.NET 10.0.16
base image. See the [server Dockerfile](../../../../src/Harness.Server/Dockerfile)
and [storage helper Dockerfile](../../../../src/Harness.StorageHelper/Dockerfile) for the pinned versions.

Each owner's native accounts and sessions live beneath `/srv/harness/native/<owner>` (`codex/`, `claude/`), mounted
only in that owner's native-worker container ([Native worker](../../../../docs/execution.md#owner-pods)). The earlier
`harness-codex-home` and `harness-claude-home` volumes are gone from these manifests. At cutover the original owner's homes move into that owner's leaf, unread: `/srv/harness/codex` to `/srv/harness/native/<owner>/codex`, and `/srv/harness/claude` to `/srv/harness/native/<owner>/claude` (spec 19.3); every other owner signs in. Everything must be owned by `1654:1654`, and `<owner>`, `codex`, `claude`, `claude/config`, `claude/tmp` and, where they exist, `codex/work`, `claude/work` and either home's `.harness` must be exactly mode `0700`: otherwise the worker exits at start, failing the start of the owner's Pod, or Claude refuses to run, until it is corrected (rehearsed in staging). Old session files stay. Resuming one natively is unproved (they were recorded under another working directory); a conversation that cannot resume rebuilds from settled history. The old volumes stay until the owner deletes them.

When the native runtime reports its generic permanent refresh failure, that owner's Codex account needs a fresh sign-in:
open Harness provider authentication and use Codex **Connect/Reconnect**. Removing a saved provider does not reset the
owner's native account. The runtime does not report whether the refresh token expired, was reused or was revoked; do not
infer it. The explicit read-only `POST /api/provider-plugins/codex/authentication/diagnostics` operation runs in the caller's own
worker, uses the real idle/exclusive native fence and completes only after qualified retirement, or reports
unavailable/quarantine. Never run a competing app-server against a native home for diagnosis.

Both CLIs are the unmodified official releases, checked against pinned archive and binary SHA-256 hashes during the image
build. Do not copy another host's credentials into provider configuration.

Provider settings exposes connect/reconnect without removing a configured provider. Claude's browser authorization flow
accepts its complete code through the temporary UI field and forwards it to the owned native CLI. Removing provider
configuration keeps the owner's native account. Both native providers expose explicit login cancellation and contain
uncertain cleanup before another login can be admitted.

## Provider authentication API

The provider-neutral [authentication API](../../../../docs/api.md#providers-and-defaults)
provides passive status, an explicit live refresh, challenge creation, bounded polling, code submission
where supported, and explicit cancellation. Codex uses a device code; Claude Code
uses a browser authorization code. Polling reports `pending`, `succeeded`, or
`failed`; settled `cancelled` and `expired` polling/code responses use HTTP 410
with an explicit status. Unknown sessions use 404 and uncertain cleanup uses 503.
Settled outcomes refresh actual native account status before reconciliation.
Responses use `no-store` and never expose credentials or protocol diagnostics.
Native account files stay in the owner's native home, which only that owner's worker mounts.

The server's Cloak bridge pins Bot SDK 0.7.1, LiveKit rtc-node 1.2.4, and
rtc-ffi-bindings 0.18.0. Package installation does not patch vendor files.
The bundled first-party `voice-engine.mjs` is required beside `bridge.mjs`; its
version/layout guards reject unsupported voice runtime changes. See the
[Cloak integration and documented upstream limits](../../../../docs/channels.md#known-upstream-limits)
before changing those pins. Build/test success is not a live encrypted-audio test.

## Provisioning owner Pods

The server, the storage helper and every owner Pod run on the same storage node, `k8s-wk-01`. The operator provisions the host paths. The manifests use hostPath type `Directory` so a missing store stops the Pod. On `k8s-wk-01`, as root, once the real filesystem is mounted:

```bash
install -d -o root -g 1654 -m 1770 /srv/harness/workspaces /srv/harness/workspaces/users
install -d -o 1654 -g 1654 -m 0700 /srv/harness/native
touch /srv/harness/workspaces/.harness-backing /srv/harness/native/.harness-backing
```

The marker files say the store is really there: the server and the storage helper create nothing beneath a root without one, so an unmounted disk reads as unavailable and never as an owner with no files. Do not create them anywhere but on the backing filesystem. `/run/hc` (the short control root, so every socket path fits in 107 bytes) is tmpfs and is created for the server.

Two new Secrets in `harness`, each with keys `host`, `port`, `database`, `username`, `password`: `harness-postgres-migration` for the `migrate-schema` init container (owns the schema, used for nothing else), and `harness-postgres-runtime` for the serving connection (a login for `Database__RuntimeRole`, `harness_runtime`, which row-level security applies to; it must not own tables or bypass RLS). `Accounts__PublicOrigin` must be the origin browsers use.

The storage helper is required, not optional, wherever owner Pods run: an owner's root-owned directories can only be removed through it, so an account purge stays blocked with `storage_unavailable` until the helper of the same release is running. Apply the helper (`kubectl apply -k deploy/kubernetes/sites/home -l app.kubernetes.io/component=storage-helper`) with each release, even when its own files look unchanged.

The admission policy in `execution.yaml` and the variables `Execution__ExecutionImage` and `Execution__NativeImage` in `server.yaml` pin the owner images; both come from `EXEC_IMAGE` and `NATIVE_IMAGE` in `sites/home/site.env`, which a release sets with the other images it rebuilt. Build `--target native-worker` with the other images and import both owner images on `k8s-wk-01`. `DeploymentConfigurationTests` checks that `Execution__Node`, the admission policy, the active PVs and the helper agree.

`execution.yaml`'s admission policy admits exactly two shapes, told apart by the `harness.kklouzal.com/role` label: `owner` and `native-sign-in`. `Execution__MaximumSignInPods` (default 2) bounds concurrent sign-in Pods apart from `Execution__MaximumActivePods`; each is 1 CPU and 1 GiB, so raise it only with node memory to spare. To see one: `kubectl -n harness-execution get pods -l harness.kklouzal.com/role=native-sign-in`.

Before admitting a second user, prove what these manifests cannot: mounts and propagation, network matrix, admission rejections for both shapes and quotas on the real node (spec 14.4). Cutover of existing data is a separate procedure (spec 19). The first Administrator comes from the operator's `--bootstrap-admin` ([Setup](../../../../docs/setup.md#the-first-administrator)). A `harness-identity` Secret from before accounts existed is no longer read, and can be deleted after cutover.

## Agent execution runtime and package lifetime

Foreground and durable background commands are sent over a per-generation Unix socket to that owner's execution container. The server writes a random control token per component into the generation's control leaf; it is neither inherited by commands nor mounted beneath a Landlock-allowed path. The execution container has no native state, database credentials, Kubernetes service-account token, or access to the server's separate `/tmp`. It and its commands run as UID/GID `1654`, with every Linux capability dropped and a read-only container root outside its workspace, `/tmp`, and `/dev/shm` mounts. The image includes Node.js 24.24.0, `build-essential` (`gcc`, `g++`, and `make`), CMake, GDB with gdbserver, Valgrind, strace, ccache, `pkg-config`, Bash, Git with LFS, GitHub CLI, curl, wget, jq, ripgrep, fd, fzf, Python 3 with venv support, Rust and Go toolchains (with rust-analyzer and gopls), a headless JDK, SQLite, FFmpeg, tmux, rsync, patch, file/process/socket tools, DNS/TCP diagnostics, less, tree, `xxd`, `unzip`, `zip`, `xz`, `zstd`, the OpenSSH client, and exact-version Playwright CLI with bundled headless Chromium, and esbuild 0.28.2. The native `playwright_page` tool and the advanced `playwright-cli` escape hatch both execute inside this same container; see [Browser automation](../../../../docs/browser.md) for their bounded contract and Chromium sandbox tradeoff.

Commands receive `LANG`/`LC_ALL` and `TZ` from `HARNESS_EXEC_LOCALE` and `HARNESS_EXEC_TIME_ZONE`, which the execution image sets to `en_US.UTF-8` and `America/Phoenix`; the admission policy gives owner Pods no other environment, except the instance's time zone name when it differs from the image's ([Time zone](#time-zone)), so another locale means another image. The locale must exist in the image and the time zone must resolve beneath the installed IANA zoneinfo database; malformed values or an unavailable time zone fail the runtime's startup. Containers share the node's kernel clock, so node NTP synchronizes absolute time but cannot supply either locale or time-zone policy.

The workspace PVC remains the sole persistent agent filesystem. Source, build artifacts, `$HOME`, `$TMPDIR`, and workspace-local tools therefore survive Pod replacement. The server and owner Pods intentionally mount that store at different roots; when a workspace is accessed, Harness converts absolute `.tools/bin` links into a UUID workspace's `.tools` tree to relative links so those shims do not retain either container's mount prefix. Runtime package installation is intentionally unsupported. Add common dependencies to the `exec-runtime` image and install occasional dependencies beneath the workspace with a workspace-owned bootstrap script. Do not mount `/usr`, `/etc`, `/var/lib/dpkg`, or the whole container root on a PVC.

### Optional agent-scoped GitHub authentication

The image includes the official `gh` client, but Harness does not provision a
GitHub credential. After the agent has run once and created its workspace, an
operator may store a fine-grained, repository-scoped token in that agent's
persistent `$HOME`. Read the token without placing it in shell history or a
process argument, and send it to `gh` only on standard input:

```bash
read -rp 'Harness agent UUID: ' HARNESS_GITHUB_AGENT_ID
read -rp 'Harness owner UUID (the Pod must be running): ' HARNESS_OWNER_ID
HARNESS_EXEC_POD=$(kubectl -n harness-execution get pods -l harness.kklouzal.com/owner="$HARNESS_OWNER_ID" -o jsonpath='{.items[0].metadata.name}')
kubectl -n harness-execution exec "$HARNESS_EXEC_POD" -c exec -- \
  chmod 0700 "/workspaces/$HARNESS_GITHUB_AGENT_ID/.home"
read -rsp 'Fine-grained GitHub token: ' HARNESS_GITHUB_TOKEN && printf '\n'
printf '%s' "$HARNESS_GITHUB_TOKEN" | kubectl -n harness-execution exec -i "$HARNESS_EXEC_POD" -c exec -- \
  env HOME="/workspaces/$HARNESS_GITHUB_AGENT_ID/.home" \
  gh auth login --hostname github.com --git-protocol https --with-token
unset HARNESS_GITHUB_TOKEN
kubectl -n harness-execution exec "$HARNESS_EXEC_POD" -c exec -- \
  env HOME="/workspaces/$HARNESS_GITHUB_AGENT_ID/.home" \
  gh auth setup-git --hostname github.com
kubectl -n harness-execution exec "$HARNESS_EXEC_POD" -c exec -- \
  env HOME="/workspaces/$HARNESS_GITHUB_AGENT_ID/.home" \
  gh auth status --hostname github.com
unset HARNESS_EXEC_POD HARNESS_GITHUB_AGENT_ID
```

Grant only the repositories and permissions that agent needs, prefer short
expiry, and retain a revocation path. On this headless image `gh` may store the
token unencrypted beneath `.home/.config/gh`; the workspace backup is therefore
credential-bearing. Never put the token in a Kubernetes Secret, manifest,
image, Harness message, command argument, or logged environment variable.
Shells and Chromium for the same agent can read the same workspace, so use a
separate uncredentialed agent for hostile browsing. `gh` plus `exec` is the
supported surface for pull requests, issues, reviews, and CI; Harness does not
advertise redundant native `github_*` tools.

The supervisor starts each command through a statically linked launcher beneath immutable `/app`; the launcher applies Landlock and signal scoping before it executes an installed binary. Landlock limits each command's persistent writable access to its selected workspace, separately permits non-executable writes to the bounded volatile `/tmp` and `/dev/shm`, and excludes other workspaces, system-tree mutation, and runtime control files. The runtime runs in the owner's own Pod, apart from the server; Kubernetes applies the default seccomp profile, drops every capability, and mounts no credential-bearing volumes.

Because image layers are cached and the base image tag is mutable, an ordinary rebuild can retain an earlier base digest or cached package-install layer. To resolve current package versions from the current base repositories, rebuild with a base pull and without the build cache (for example, Docker's `--pull --no-cache` options). This improves freshness, not byte-for-byte reproducibility; pinning a base digest and package versions would be required for that different goal.

## Prepare operational secrets

Create the namespace, then the two PostgreSQL Secrets described under [Provisioning owner Pods](#provisioning-owner-pods), `harness-postgres-migration` and `harness-postgres-runtime`, from the database administrator's two logins. Do not write decoded values to disk or source control:

```bash
kubectl apply -f deploy/kubernetes/base/namespace.yaml
```

Create the web proxy key. The server and the web container both read it from the `harness-proxy-key` Secret (key `proxy-key`); neither starts without it, and only those two containers receive it ([Trust boundaries](../../../../docs/architecture.md#trust-boundaries)). The key stays on standard input; `kubectl create` refuses to replace an existing Secret, so rerunning this cannot silently rotate the key:

```bash
(
  set -o pipefail
  openssl rand -hex 32 | tr -d '\n' \
    | jq -Rs '{
        apiVersion: "v1", kind: "Secret",
        metadata: { name: "harness-proxy-key", namespace: "harness" },
        type: "Opaque",
        stringData: { "proxy-key": . }
      }' \
    | kubectl create -f -
)
```

To rotate it, replace the Secret's value the same way (`kubectl replace -f -`), then restart both Deployments (`kubectl -n harness rollout restart deployment/harness-server deployment/harness-web`); requests proxied between the two restarts are rejected.

Generate a stable VAPID key pair if closed-page browser notifications are
required. This pipeline sends the private scalar directly to the Kubernetes API
without writing it to disk or placing it in a command argument. Back up the
resulting Secret through the cluster's approved secret-backup path; replacing
the key pair invalidates existing browser subscriptions.

```bash
node -e '
  const { generateKeyPairSync } = require("node:crypto");
  const { publicKey, privateKey } = generateKeyPairSync("ec", { namedCurve: "P-256" });
  const pub = publicKey.export({ format: "jwk" });
  const priv = privateKey.export({ format: "jwk" });
  const rawPublic = Buffer.concat([
    Buffer.from([4]), Buffer.from(pub.x, "base64url"), Buffer.from(pub.y, "base64url")]);
  process.stdout.write(JSON.stringify({
    publicKey: rawPublic.toString("base64url"), privateKey: priv.d }));
' | jq '{
  apiVersion: "v1", kind: "Secret",
  metadata: { name: "harness-web-push", namespace: "harness" },
  type: "Opaque",
  stringData: {
    "public-key": .publicKey,
    "private-key": .privateKey,
    "subject": "https://harness.kklouzal.com"
  }
}' | kubectl apply -f -
```

## Private voice satellite

The site server manifest allows the reserved Echo2 address `192.168.251.183/32` on TCP 6053. Echo2 fetches playback audio from `https://harness.ad.kklouzal.com/` on TCP 443. Preserve these server settings when updating this installation. For another site, set its own approved device networks and reachable HTTPS origin. See [Voice devices](../../../../docs/voice-devices.md) for pairing and playback checks.

## HTTPS and browser notifications

Web Push, service workers, and persistent browser notifications require a
trustworthy HTTPS origin. Open **Settings → Managed HTTPS**, enter one DNS
hostname, and save. Harness uses the installed cert-manager controller to:

1. Bootstrap a private ECDSA Harness CA on first use.
2. Issue an ECDSA server certificate containing only the configured DNS SAN.
3. Renew the 825-day server certificate when 95 days remain, rotating the leaf
   key while keeping the private CA stable.

`harness-web` serves that certificate itself on port 443, reloading on renewal.
Point the hostname to the `harness-web-lan` LoadBalancer at `172.16.8.18`. Download
the public CA from Settings over the recovery HTTP address, install it as a
trusted root on each client, then open the displayed HTTPS URL. A browser-warning
bypass is not an equivalent trust configuration and may not enable secure-context
features. CA installation is deliberately never automated by a website. The CA
private key remains in the `harness-local-ca` Kubernetes Secret and is never
returned by the API, mounted into either Harness container, or written to source
control.

Disabling managed HTTPS removes the leaf Certificate but retains the
CA so a later hostname remains trusted. The fixed-name `harness-tls` Secret stays,
because cert-manager does not delete issued Secrets by default, so `harness-web` keeps
serving that certificate on port 443, unrenewed, until it expires or a hostname is saved
again. Port 80 at `172.16.8.18` redirects pages to HTTPS and keeps
health and the CA download.

After the CA is trusted and the HTTPS page is
open, grant notification permission explicitly in **Settings → Desktop
notifications**. The server sends one notification-only reminder 900 seconds
after an unanswered `ask_user`; it never wakes the LLM.

Browser site permission and operating-system notification policy are separate.
On Edge/Windows, push subscription can be rejected even with website permission
granted and an activated service worker when Windows notifications are disabled.
Check Windows notification settings and any controlling organizational policy;
Harness cannot override a GPO. Setup errors identify the failing stage so a
browser push-registration rejection is not mistaken for a Harness server failure.

## Native companion

See [Native companion](../../../../docs/companion.md) for how this fits together, and [Trust boundaries](../../../../docs/architecture.md#trust-boundaries) for what it means: **web UI access means command execution on every enrolled computer.**

Before the first release containing it, create the companion proxy's key. The server reads it from this Secret and the proxy adds it to every request; no other Pod receives it:

```bash
kubectl -n harness create secret generic harness-companion-proxy-key \
  --from-literal=proxy-key="$(openssl rand -hex 32)"
```

Apply the additions in this order: the Secret, then the kustomization's `tls-automation-rbac.yaml`, `admission-policy.yaml`, `root-rotator.yaml`, `network-policy.yaml`, then the server and web images, then `companion-proxy.yaml`. `companion-proxy.yaml` and `root-rotator.yaml` take their images from `COMPANION_PROXY_IMAGE` and `ROTATOR_IMAGE` in `sites/home/site.env`; a release that selects images must select them there too, because images older than this feature have neither the proxy's configuration nor the rotator mode. Everything is additive, and rolling server and web images back leaves it in place: companions see their routes unavailable and retry with backoff. Then:

1. Create an A record for the companion hostname, here `harness-companion.ad.kklouzal.com`, pointing at `172.16.8.19`.
2. Save it as **Companion hostname** in Settings → HTTPS, or `PUT /api/https` with `companionHostname`. Harness creates `harness-device-ca`, `harness-device-issuer` and `harness-companion-tls`. Within a minute or two the kubelet projects the device CA, the server creates `harness-trust-bundle`, and the proxy's watcher loads both.
3. `GET /api/devices/support` reports `available` once that is done.

The proxy starts cleanly before any of this: its TLS port rejects handshakes and its probes stay green. A wrong bundle or certificate appears only in its log, as `harness-tls-watcher` failures, while the old configuration keeps serving. Settings warns when online devices report an older certificate than the Certificate's status.

**Root rotation** needs no action and no root is due for decades. The CronJob is pinned to `k8s-cp-01`, because on this cluster a Pod reaches only its own node's API address, and `HARNESS_ROTATOR_API_BASE_URL` names that node's. To rotate after a suspected problem, an administrator runs a Job from the CronJob with the flag set, since Settings has no such button by design:

```bash
kubectl -n harness create job --from=cronjob/harness-root-rotator harness-rotate-now --dry-run=client -o json \
  | jq '.spec.template.spec.containers[0].env += [{"name":"HARNESS_ROTATE_NOW","value":"true"}]' \
  | kubectl apply -f -
```

This does not wait for any root's expiry. Once the previous transition has cut over, the old root's cleanup comes forward and the next generation is staged at once, with a 365-day stage. Add `{"name":"HARNESS_ROTATOR_STAGE_SECONDS","value":"<seconds>"}` for a shorter one; run the Job that way during a stage to bring its cutover forward. A device not ready at cutover still validates through the cross-certificates. If the Job is killed once it has recorded the new root, the next daily run finishes it; killed before that, it has changed nothing but the old root's cleanup, so run it again. If Settings says a root's Secret exists with no valid record, delete that Secret (`kubectl -n harness delete secret harness-local-ca-g<n>`, never one the bundle lists) and the next run starts that generation again. At generation 9 nothing starts, and a release must extend the rotator's Role, policies and `MaximumGeneration`.

**Check that the rotator's delete policy is in force** after applying `root-rotator.yaml`. This must say the request is invalid, naming `harness-root-rotator-secrets`, whether or not a companion hostname has been saved:

```bash
kubectl -n harness delete secret harness-local-ca --dry-run=server \
  --as=system:serviceaccount:harness:harness-root-rotator
```

Why that policy's parameter is a Certificate and not `harness-trust-bundle`: on Kubernetes 1.36.6, a ValidatingAdmissionPolicy with a ConfigMap parameter can go on reading a frozen copy of ConfigMaps once the last such policy in the cluster has been removed, until that API server restarts. Built-in kinds share one informer, and the first such policy's own context is what starts it, so its removal stops the informer and a later policy cannot start it again (`policy_source.go`, `informerFactory.Start(instanceContext.Done())`). With `parameterNotFoundAction: Allow` that silently lets everything through, which is what happened here. A custom resource gets its own informer each time, so Harness uses no built-in kind as a policy parameter, and `DeploymentConfigurationTests` holds it to that. No restart is needed for Harness's sake; anything else on the cluster using a ConfigMap parameter is exposed to this.

With no companion hostname, so no `harness-companion-tls` to read, this policy also refuses an administrator on those exact CA Secret names, and it never applies to any other Secret. `harness-root-rotator-next-generation`, on the same parameter, likewise refuses to create a later root's Secret or cross-certificate request, so no rotation can start without a companion hostname, and Settings says so. To delete the namespace, delete the binding `harness-root-rotator-secrets` first. If Settings shows `Cleanup is blocked`, the retirement has been published and only the old keys remain; the next daily run tries again once the Certificate is Ready on the new root.

A leaked root key is not protected by this: whoever holds it can sign cross-certificates too, and every computer then needs a freshly downloaded installer. After a transition's cleanup the rotator deletes the retired generation's Secrets as well, which its policy admits only below the root the companion's server certificate was issued from ([Root rotator](../../../../docs/companion.md#root-rotator)). See [Restoring a database](../../../../docs/setup.md#restoring-a-database) for the restore runbook.

**Rolling back to a release that predates the companion** (written for `65bcd87dc6dc`, before multi-user accounts; going back across a schema version since then means restoring that release's backup, see [Release notes](#release-notes)) means the server and web images alone: the schema, proxy, policies and CAs stay, companions back off and return when it does. What this has been run for: production's `65bcd87dc6dc` on a migrated database and forward again. What holds:

- With no attachment over 25 MiB, rolling back needs no database change. The new tables and columns are ignored. `message_attachments` limits its size by a trigger that release ignores. It adds its own 25 MiB CHECK, which the next forward start replaces.
- With an attachment over 25 MiB, that release's start fails adding its CHECK and keeps failing. The check runs before it serves anything, so nothing is damaged. It starts only after those rows are gone, which is a production write that needs the owner's authorization and loses those files from their conversations. Save what matters first:

  ```sql
  SELECT id, conversation_id, original_file_name, byte_length FROM message_attachments WHERE byte_length > 26214400;
  ```

- Forward again needs nothing done by hand.
- Not supported: rolling back past a completed root transition, because that release's HTTPS code applies generation 1's objects again. Not run: a rollback with a device job running, or to a release older than `65bcd87dc6dc`.

## Browser HTTPS

`harness-web` serves the `harness-tls` certificate itself on `harness-web-lan`'s port 443, reloading on renewal, with port 80 kept for the CA download and health, redirecting pages to HTTPS. During a root transition it adds the cross-certificate to the chain. Its TLS responses carry `Strict-Transport-Security: max-age=31536000`, without `includeSubDomains` or `preload`; port 80 never sends it. `proxy-body-size` is NGINX's own setting. Harness manages no Ingress; ingress-nginx stays in the cluster for Matrix.

This site moved off the Harness-managed Ingress on 2026-11-04, and the Ingress mode was removed on 2026-11-07: since the 2026-11-05 releases the web proxy redirects every page on port 80 and the server refuses owner routes not forwarded as HTTPS, so traffic through an Ingress to port 80 no longer worked. A deployment still running a release that manages the Ingress follows that release's runbook to move first. The server ignores the old `HttpsAutomation__ManageIngress` and `HttpsAutomation__IngressClassName` keys.

## Build, distribute, and deploy

`sites/home/site.env` records the image each workload runs. The companion proxy runs the same web image with its own configuration. These are recorded image selections, **not** proof that the current source is built or deployed. For an update, select one release whose five images are all published (`ghcr.io/kklouzal/harness-<role>:<tag>`, the tag being the source commit's first 12 characters; the Release images workflow publishes them for every push to `master` that changes more than documentation), and update the image entries and source commits in `sites/home/site.env` consistently before applying it. Do not label new source with an old release tag merely to reuse these examples.

The nodes pull the images from the registry without a pull secret. Pull them before stopping the server, so the outage does not include the download: the server, `exec-runtime`, `native-worker` and storage-helper images on `k8s-wk-01`, the server image on the rotator's node, and the web image on every node that may run a web proxy. For an unpublished build, use the server Dockerfile’s default `final` stage for the server, its `exec-runtime` and `native-worker` targets for the two containers of an owner Pod, and `web/Dockerfile` for the web image; then save, copy, and import the images with `ctr -n k8s.io images import`, and verify the imports on every eligible node. Exact transfer commands depend on operator access and are intentionally not automated here.

An owner Pod of the previous release keeps its images: the new server adopts it when both releases speak the same protocol versions, and the owner moves to the new images only after it has stopped for idleness. To move at once, while nothing runs in it, delete the Pod (`kubectl -n harness-execution delete pod <name>`); its open browsers and terminals end. The coordinator proves the end within a minute, and the next tool call starts a Pod with the new images.

The 2026-10-18 storage cleanup
removed 1,362 unused image references and six verified import archives,
with an observed 245.94 GiB increase in available space across the three nodes.
Current workload and retained ReplicaSet images were preserved. All nodes were
Ready without disk pressure afterward; no new unhealthy active pods were observed.

Before apply, recheck that the requested LAN IP is free or belongs only to the
canonical Harness Service. A different owner is a hard stop:

```bash
(
  if ! HARNESS_LAN_IP_CONFLICTS="$(
    set -o pipefail
    kubectl get svc -A -o json \
      | jq -r '
          .items[]
          | select(
              (.spec.loadBalancerIP == "172.16.8.18")
              or any(.status.loadBalancer.ingress[]?; .ip == "172.16.8.18"))
          | select(
              (.metadata.namespace != "harness")
              or (.metadata.name != "harness-web-lan"))
          | "\(.metadata.namespace)/\(.metadata.name)"
        '
  )"; then
    echo 'Could not verify ownership of 172.16.8.18; stop before applying.' >&2
    exit 1
  elif [ -n "$HARNESS_LAN_IP_CONFLICTS" ]; then
    printf '172.16.8.18 is owned by a different Service; stop before applying:\n%s\n' \
      "$HARNESS_LAN_IP_CONFLICTS" >&2
    exit 1
  fi
  echo '172.16.8.18 is free or owned only by harness/harness-web-lan; continue.'
)
```

For an initial installation, create the host directories on `k8s-wk-01` as root (`install -d -m 1770 -g 1654 /srv/harness/workspaces`, `install -d -m 0700 /srv/harness/channels`, `install -d -m 0700 /srv/harness/web-search`, `install -d -m 0700 /srv/harness/storage-credentials`, and `install -d -m 0755 /srv/harness/tools`). The init container uses UID/GID `1654` for these mounts, with the workspace root at `root:1654` mode `1770`. Keep the native, channel-state, web-search and storage-credential directories private and back them up as credential-bearing state. For a routine release, apply the reviewed Deployment objects with the existing PV/PVC identities and bindings. [Remote storage layout](../../../../docs/remote-storage.md#layout-the-share-is-the-project-directory)

The first release with the web proxy key needs the `harness-proxy-key` Secret ([Prepare operational secrets](#prepare-operational-secrets)) before the Deployments, and the network policy, which takes effect without a restart: `kubectl -n harness get secret harness-proxy-key` must succeed, then apply the overlay's network policy (`kubectl diff -k`, then `kubectl apply -k deploy/kubernetes/sites/home`).

```bash
# With the release's images and source commits in sites/home/site.env: the diff must show only the intended
# image, annotation and manifest changes, and no storage object.
scripts/check-deploy-render
kubectl diff -k deploy/kubernetes/sites/home
kubectl apply -k deploy/kubernetes/sites/home
kubectl -n harness rollout status deployment/harness-server --timeout=5m
kubectl -n harness rollout status deployment/harness-web --timeout=5m
kubectl -n harness get pods,pvc,svc
curl --fail http://172.16.8.18/api/health/live
curl --fail http://172.16.8.18/api/health/ready
```

After that first release, confirm the boundaries with read-only requests: from a LAN workstation `curl -s -o /dev/null -w '%{http_code}\n' http://172.16.8.18/api/me` prints the `https_required` refusal's status, and the same request to `https://harness.ad.kklouzal.com/api/me` prints `401`, because the proxy's key admits the route and no session exists. A direct request to the server without the key is refused by the proxy-key gate. Owner Pods have no route to any of these addresses; see docs/execution.md#owner-pods.

For initial installation with absent namespace/storage, after the prerequisites
are satisfied, `kubectl apply -k deploy/kubernetes/sites/home` creates the full resource set.
Check `kubectl diff -k` first: an update must not change existing storage.

Open <https://harness.ad.kklouzal.com/> from a LAN workstation that trusts the CA. The server uses `Recreate`, so an update never runs two database run workers concurrently and causes a brief outage.

## Moving the existing cp-03 installation to the worker

The five original `k8s-cp-03` PV/PVC pairs in `sites/home/workspace-storage.yaml` and `sites/home/storage-credentials.yaml` are retained rollback storage. This cluster leaves the alpha `MutablePVNodeAffinity` feature disabled. The separate prebound pairs in `sites/home/worker-storage.yaml` preserve the original identities and give the worker its own local backing. Apply only the worker storage file at this step.

Verify the existing images and API/database reachability from `k8s-wk-01`. With the server and owner runtimes quiesced, finish and verify the copy of all six trees, including `/srv/harness/native`, preserving ownership, modes, extended attributes and `.harness-backing` markers. Recreate the runtime socket directories through the existing Pod initialization. Coordinate the server claim references and `Execution__Node`, the owner admission policy and the helper placement as one cutover. Verify the worker server Pod, the helper socket, HTTPS and an owner runtime before returning the service to use.

Keep the source PV/PVC pairs and their files intact through the rollback window. Before returning to the source after the worker has accepted writes, quiesce again and synchronize the worker changes back. Then restore the original server claims, owner placement and helper placement together.

## Brave Web Search state

The server-only `harness-web-search-state-wk-01` PV/PVC in `sites/home/worker-storage.yaml` uses `/srv/harness/web-search`. Apply the storage definition before the updated server deployment and adapt the path and node for another site. The permission initializer and server mount it. Verify that the server image supports this feature before activation. Enter keys through **Settings → Web Search**. [Feature and storage guide](../../../../docs/web-search.md)

## Remote project storage

Optional per-project NFS/SMB shares ([contract and measurements](../../../../docs/remote-storage.md)) add
three things: the privileged storage-mount helper DaemonSet (`storage-helper.yaml`, namespace
`harness-storage`, pinned to `k8s-wk-01`, host network, Unix socket in `/run/harness-storage`), the
server-only SMB credential volume (`sites/home/worker-storage.yaml`, `/srv/harness/storage-credentials`),
and `mountPropagation: HostToContainer` on the workspace mounts of the server (`server.yaml`) and of
each owner Pod's execution container (its template), so shares mounted later appear in both without a restart. Local projects need
none of it; without the helper every remote project is offline.

Rollout, from one verified checkout (the propagation change needs one server restart; the server
uses `Recreate`, so schedule it: it interrupts live voice sessions):

1. Build `harness-storage-helper:<tag>` with
   `docker build -f src/Harness.StorageHelper/Dockerfile -t harness-storage-helper:<tag> .` beside
   the other images, import it on `k8s-wk-01`, and set `STORAGE_HELPER_IMAGE` in
   `sites/home/site.env`.
2. On `k8s-wk-01`, verify `findmnt -o TARGET,PROPAGATION /` and
   `findmnt -T /srv/harness/workspaces -o TARGET,PROPAGATION` both report `shared`.
   Confirm `modinfo -F filename nfs nfsv4 cifs` succeeds, then run `install -d -m 0700 /srv/harness/storage-credentials`.
3. Confirm the cluster's Pod Security admission allows the `harness-storage` namespace label
   `pod-security.kubernetes.io/enforce: privileged` (Bidirectional propagation requires a
   privileged container). Nothing else in `harness` becomes privileged.
4. Verify the `harness-storage-credentials-wk-01` claim is already bound, then run
   `kubectl apply -k deploy/kubernetes/sites/home -l app.kubernetes.io/component=storage-helper` and
   `kubectl -n harness-storage rollout status daemonset/harness-storage-helper --timeout=2m`.
   On the node, `ls -l /run/harness-storage` must show `helper.sock` (`0660 root:1654`) and `token`
   (`0640 root:1654`). The helper takes ownership of `/srv/harness/workspaces`
   and, once provisioned, `users` at start, and each owner's directory and `projects` at that owner's first mount: all become `root:1654` mode `1770` (`stat -c '%a %U:%G'` shows
   `1770 root:1654`; the server's init container sets the same on the workspace root), which
   [Remote storage](../../../../docs/remote-storage.md) explains. Existing agent workspaces and local
   projects keep their `1654` ownership.
5. Apply the reviewed server Deployment (this is the one restart), then
   `kubectl -n harness rollout status deployment/harness-server --timeout=5m` and the health checks
   from [Build, distribute, and deploy](#build-distribute-and-deploy).
6. Verify propagation: `grep ' /var/lib/harness/workspaces ' /proc/self/mountinfo` in the `server`
   container and `grep ' /workspaces ' /proc/self/mountinfo` in a running owner Pod's `exec` container (via `kubectl exec`)
   both show a `master:` field.

Shares are mounted on the node, not in a Pod: restarting or updating the helper keeps them, and
the server's monitor remounts every remote project after a node reboot. Before deleting the helper
DaemonSet, unmount remote projects (or detach them on the node with `umount -f -l
/srv/harness/workspaces/users/<owner>/projects/<project-id>`); their mount points stay as root-owned `0000`
directories so nothing writes a local copy.

## GitHub upstream credential key

Project upstream tokens, [SSH private keys](../../../../docs/ssh.md), MCP credentials, the recovery SMTP password and the sign-in key ring (Data Protection keys) are stored encrypted in PostgreSQL under a key that only the server container mounts, from the Secret `harness-upstream-credential-key` (file `credential-key`, mode `0440`, group `1654`). The volume is marked optional, but the manifest always sets the key path, so the Secret is required: without it no one can sign in. Create it once before the first sign-in; never commit it to this manifest:

```bash
kubectl -n harness create secret generic harness-upstream-credential-key \
  --from-literal=credential-key="$(openssl rand -base64 32)"
```

Back the key up with the database: replacing it ends every session and makes saved credentials unreadable until they are entered again ([Credential key](../../../../docs/configuration.md#credential-key)). The server needs outbound HTTPS to `github.com` and `api.github.com`. See the [feature guide](../../../../docs/upstream.md).

## MCP server egress

[MCP servers](../../../../docs/mcp.md) are reached from the server container only (never from an owner Pod), with the destination guard described there: public addresses, or loopback/RFC 1918/unique-local addresses for a server with "Allow private network address". Allow the server Pod egress to the configured MCP endpoints (HTTPS, or the LAN ports of private servers) and, for OAuth servers, to their authorization servers (metadata, registration and token endpoints); no new containers, volumes or Secrets are needed. Their static headers, OAuth tokens and pre-registered clients are encrypted with the same [credential key](#github-upstream-credential-key), so provision it before saving an MCP credential or signing in. OAuth sign-in uses the managed HTTPS hostname's `/api/mcp/oauth/callback` as its redirect URI (or `Mcp:OAuth:RedirectUri`, see [MCP OAuth](../../../../docs/configuration.md#mcp-oauth)); `harness-web` proxies it like the rest of `/api`, because the server refuses requests that did not come through the web proxy (see [trust boundaries](../../../../docs/architecture.md#trust-boundaries)).

## Language-pack tools volume

The `harness-tools-wk-01` PV/PVC in `sites/home/worker-storage.yaml` uses `/srv/harness/tools` on `k8s-wk-01`. The permission initializer makes it `1654:1654` mode `0755`. The server mounts it read/write at `/var/lib/harness/tools` (`Tools__RootPath`). Each owner Pod mounts it **read-only** at `/opt/harness-tools` in the execution container, where the command sandbox grants read and execute for the language servers, formatters and toolchains. Install packs from **Settings → Language packs**. The server verifies each artifact's size and SHA-256, extracts it into `.staging/` on the same volume and publishes it by rename. The volume holds only verified upstream release files. Apply the server and exec images built from the same commit because the execution runtime's language endpoints and the server's language tools ship together. [Language packs](../../../../docs/language-packs.md)

## Voice milestone upgrade (schema 54)

Quiesce the existing server and verify a restorable database backup before applying the matching migration, server and web release. The migration records optional evidence from Cloak when a voice turn finishes before a particular queued reply starts. Historical events retain their original decisions. Older ESPHome registrations on ineligible conversations must be retargeted before reactivation. Verify that existing eligible devices reconnect and keep their credentials and private conversations. See [Voice devices](../../../../docs/voice-devices.md).

## Sidechat cutover (schema 52)

Deploy the server and web images from the same reviewed release. Schema 52 requires the new server, and the web image expects the new binding settings and Chatter response. Record the currently deployed image digests and database schema version before the cutover.

Pause ingress and let active runs, owner jobs, and channel deliveries settle. Stop the serving process and quiesce any other application database writers before taking and verifying a restorable backup. Run the schema migration with the release's migration credentials. It keeps canonical messages, conversation destinations, and recorded reply decisions. Existing non-null Audience thresholds become Sidechat enablement. The numeric thresholds and Audience score diagnostics are removed. The final server image carries the pinned Sidechat models. The independent Audience reference, including its weight-fetch instructions, remains available at commit `9761417a` for historical replay.

Verify schema 52, both application images, channel admission and Chatter before reopening traffic. To return to the previous release, restore the matching pre-cutover database and both prior application images. An image-only rollback leaves an incompatible schema. If the new release has taken writes or delivered replies, preserve that database and account for those effects before authorizing a restore. A pre-cutover backup alone would discard newer writes. Use forward recovery when the newer state must be retained.

## Release notes

What each recent rollout applied.

The fourth 2027 rollout, of `16a3b57b388d`, applied the server (also the root rotator's) and web. The execution runtime, the native worker, the companion proxy and the storage helper kept their images, because nothing they do changed. The images were on their nodes before the server was stopped, and a dump was taken before the new version. Schema version 78: a goal gets two columns for the one it replaced, and the last turn of each conversation without a Task Ledger (several people, home voice, scheduled jobs) says so. A schema-77 image refuses a version-78 database: to go back, stop the server, restore the dump and apply the previous manifests. The system prompt and the `ledger` tool changed, so each conversation reads its whole prompt again at its next turn. A page that was open during the rollout needs one reload.

The third 2027 rollout, of `59dad7a105e3`, applied the server (also the root rotator's) and web. The execution runtime, the native worker, the companion proxy and the storage helper kept their images, because nothing they do changed. The images were on their nodes before the server was stopped, and a dump was taken before the new version. The schema stays at 77, so the manifests of `93a4010e8d11` are enough to go back. With a default for reranking, each `memory_search` sends up to 20 memories and 20 messages to that provider. Neither the system prompt nor a tool definition changed. A page that was open during the rollout needs one reload.

The second 2027 rollout, of `93a4010e8d11`, applied the server (also the root rotator's) and web. The execution runtime, the native worker, the companion proxy and the storage helper kept their images, because nothing they do changed. The images were on their nodes before the server was stopped, and a dump was taken before the new version. Schema version 77: messages whose vectors had been deleted after 120 days become index jobs under their old memory IDs, and the table that listed them is dropped. Summaries get the empty column `payload_pruned_at`, which databases from before September lacked: without it no conversation could be branched here. Those messages, and texts that were given up before, are indexed in the background once the embedding server answers; stored vectors stay. Active memory's thresholds move to the common name of their models. A schema-76 image refuses a version-77 database: to go back, stop the server, restore the dump and apply the previous manifests. Neither the system prompt nor a tool definition changed. A page that was open during the rollout needs one reload.

The first 2027 rollout, of `8d24fedcc6af`, applied the server (also the root rotator's), the native worker and web. The execution runtime, the companion proxy and the storage helper kept their images, because nothing they do changed. The images were on their nodes before the server was stopped, and a dump was taken before the new version. Schema versions 73 to 76 come in one step: conversations that were stopped, provider timeouts up to a day, several purposes for one provider, and the own order of the lists. No table is rewritten and no stored vector changes. A schema-72 image refuses a version-76 database: to go back, stop the server, restore the dump and apply the previous manifests. Neither the system prompt nor a tool definition changed. A page that was open during the rollout needs one reload.

The fourth 2026-12-31 rollout, of `6ff559166bf3`, applied the server (also the root rotator's), the execution runtime, the native worker and web. The companion proxy and the storage helper kept their images, because nothing they do changed. The images were on their nodes before the server was stopped, and a dump was taken before the new version. Schema versions 70 to 72 come in one step: the one look for background work with its indexes, the checkpoints of project branches, and the triggers of what was learned from a call. Tables that kept the space of rows long gone are rewritten once. A schema-69 image refuses a version-72 database: to go back, stop the server, restore the dump and apply the previous manifests. The tool definitions did not change. The system prompt of project conversations no longer names the git branch, so each of them reads its whole prompt again at its next turn; other conversations do not.

The third 2026-12-31 rollout, of `5aee2d9de672`, applied only the server image (also the root rotator's); everything else kept its release, because no other image's behavior changed. The server reads the model server's answers under its old name, TensorFold, and its new one, ProviderOne, so the model server can be renamed later. The image was on its nodes before the server was replaced, and no run was active. No schema change, so no dump was taken: to go back, apply the previous manifests.

The second 2026-12-31 rollout, of `977dabbe666e`, applied the server (also the root rotator's), the native worker and web. The execution runtime, the companion proxy and the storage helper kept their images, because nothing they do changed. The images were on their nodes before the server was stopped, and a dump was taken before the new version. Schema versions 66 to 69 come in one step: open questions of several per call, branches of conversations, calls that end the turn until their result is there, and the word search over messages. No table is rewritten. A schema-65 image refuses a version-69 database: to go back, stop the server, restore the dump and apply the previous manifests. The server and the native worker speak worker protocol 5, so they are only used together. The API's `question` became `questions`, so a page that was open during the rollout needs one reload. The tool definitions changed once, so each conversation reads its whole prompt again at its next turn.

The 2026-12-31 rollout, of `a542af0403da`, applied the server (also the root rotator's) and web. The execution runtime, the native worker, the companion proxy and the storage helper kept their images, because nothing they do changed. The server was stopped and a dump taken before it. No schema change came with it, so an image of `5bbe40aa2bc4` runs on the same database: to go back, apply the previous manifests. The companion payload is new, so each device updates once. Neither the tool definitions nor the system prompt changed, so no conversation reads its prompt again because of it.

The third 2026-12-30 rollout, of `5bbe40aa2bc4`, applied the server (also the root rotator's) and web. The execution runtime, the native worker, the companion proxy and the storage helper kept their images, because nothing they do changed. The server was stopped and a dump taken before it. Schema version 65 cleans the wording of the stored Wiki pages once (docs/memory.md "Page wording"). Each changed page keeps its earlier version in the page history, and no model review runs because of it; only the changed search passages are embedded again. A schema-64 image refuses a version-65 database: to go back, stop the server, restore the dump and apply the previous manifests. The tool definitions and the system prompt did not change.

The second 2026-12-30 rollout, of `9ed832eb63d6`, applied the server (also the root rotator's), the execution runtime, the native worker, web and the companion proxy. The storage helper kept its image, because its sources did not change. The server was stopped and a dump taken before it. No schema change came with it, so an image of `1ee06ce47874` runs on the same database: to go back, apply the previous manifests. Neither the tool definitions nor the system prompt changed, so no conversation reads its prompt again because of it.

The 2026-12-30 rollout of `1ee06ce47874` applied the server (also the root rotator's), the execution runtime, the native worker, web and the companion proxy. The storage helper kept its image, because its sources did not change. The server was stopped and a dump taken before it. Schema version 64 adds the number of subagents, devices of subagents and projects, the places of steered messages and summaries in the transcript, and a subagent's wait for a command that moved to the background. "Allow no other device" is switched off for channel bindings that have a project, which keeps what they did before. A schema-63 image refuses a version-64 database: to go back, stop the server, restore the dump and apply the previous manifests. The companion payload is new, so each device updates once. The tool definitions changed once, so each conversation reads its whole prompt again at its next turn.

The second 2026-12-29 rollout, of `48482fc5b286`, applied the server (also the root rotator's), the execution runtime, the native worker, web and the companion proxy. The storage helper kept its image, because its sources did not change. The server was stopped and a dump taken before it. Schema version 63 adds the agent heartbeat, conversation goals, commands moved to the background, automatic subagent limits, skills up to 64 KiB, whole subagent reports and a revision of each conversation's MCP selection. A schema-62 image refuses a version-63 database: to go back, stop the server, restore the dump and apply the previous manifests. The companion payload is new, so each device updates once. `GET /api/agents/{id}/conversations` is gone, so a page that was open during the rollout needs one reload. The tool definitions changed once, so each conversation reads its whole prompt again at its next turn.

The 2026-12-29 rollout of `8467261796e1` applied every image, because the base images and all packages are new. The server was stopped and a dump taken before it, and no schema change came with it. While the server was down, `data-services/postgres-pgvector` moved from the floating `pgvector/pgvector:pg17` (PostgreSQL 17.10) to `pgvector/pgvector@sha256:b513c48566e4777cd3370451400000c78eda6a08131d68f4c31d4a76f27bd8fd` (17.12 with pgvector 0.8.7, on the same Debian release, so no index needs a rebuild). The companion payload is new, so each device updates once. All nine language packs have a new version, which an Administrator installs under Settings → Language packs. Earlier the same day the cluster itself was updated: Kubernetes 1.36.8, Cilium 1.19.12 and cert-manager v1.21.4. To go back, stop the server and apply the previous manifests. The database image can stay.

The 2026-12-24 rollout of `278795ecabf1` applied the server (also the root rotator's), the execution runtime, the native worker and web. The companion proxy and the storage helper kept theirs, because their sources did not change. Schema version 61 adds three columns to `coding_conversations` and version 62 `messages.delivered_inputs`; no other row changes. The server was stopped and a dump taken before it. The companion payload is new, so each device updates once. The execution containers now delete the browser tool's own auto-named files after seven days, those from before the rollout included. A schema-60 image refuses a version-62 database; to go back, stop the server, run `ALTER TABLE messages DROP COLUMN delivered_inputs; ALTER TABLE coding_conversations DROP COLUMN moved_from_chat_at, DROP COLUMN moved_root, DROP COLUMN chat_files_carried_at; UPDATE harness_schema_version SET version=60;` and apply the previous image entries, whose migration restores its own functions. No restore is needed. A chat that became a project's conversation meanwhile stays one.

The second 2026-12-24 rollout, of `aff9c0947f5a`, applied the server (also the root rotator's), the execution runtime, the native worker and web. The companion proxy and the storage helper kept theirs, because their sources did not change. The execution container's CPU limit rose from 2 to 4 in the owner Pod template and in the admission policy, which pin each other: the new server's Pods are refused by the old policy and the old server's by the new one, so both change in one apply and both go back together. The execution runtime carries Blender and the image programs, about 2.2 GB more on its node. No schema change: to go back, stop the server and apply the previous manifests.

The third 2026-12-24 rollout, of `ee1df56300bd`, applied only the server image (also the root rotator's); everything else kept its release, because no other image's behavior changed. The new server deletes saved command and MCP output 30 days after its last write, for the first time as soon as it is ready; those files are not in the database backup. No schema change: to go back, apply the previous manifests.

The 2026-12-23 rollout of `b3cec607adc7` applied the images built from the server's sources: the server (also the root rotator's), the execution runtime and the native worker. Web, the companion proxy and the storage helper kept theirs, because their sources did not change. Schema version 60 adds the table `tool_result_notes` and changes no other row. The server was stopped and a dump taken before it. A schema-59 image refuses a version-60 database; to go back, stop the server, run `DROP TABLE tool_result_notes; UPDATE harness_schema_version SET version=59;` and apply the previous image entries. No restore is needed.

The 2026-12-22 rollout of `ed4d39d1198c` applied every image: the server and the execution runtime of this release share the browser limits, and the execution runtime pauses unused browsers. The schema version stays 59 and no migration runs; the server was stopped and a dump taken as a precaution. Each provider now runs as many turns at once as its server reports places for, at least `RunWorker:ConcurrencyPerProvider`. To go back, apply the previous image entries; no database restore is needed.

The 2026-12-22 rollout of `0eda043f66aa` applied every image: the server, web and native worker of this release only work together. Schema version 59 removes the goal ledger's tables, columns and settings and adds `task_ledger_revisions` and two runtime settings; no other row changes. The server was stopped and a dump taken before it. A schema-58 image refuses a version-59 database: to go back, stop the server, restore that dump (later work is lost) and apply the previous image entries and manifests, which still have the `GoalLedger__*` variables.

The 2026-12-22 web rollout of `4f6a9ca2225f` applied only the web Deployment and its two Services' source annotations: since `ee49b0d4483f` nothing else that runs here changed (the server image differs only in the installer bundle it carries). No stop and no dump: the old Pod serves until the new one is ready. To go back, apply the previous web image entry.

The 2026-12-22 rollout of `ee49b0d4483f` applied every image, the first here from the registry instead of a local import. The schema version stays 58: the server was stopped and a dump taken as a precaution, and the migration only replaces two stored functions and the goal retry triggers. To go back, apply the previous image entries; no database restore is needed.

The 2026-11-04 rollout of `97c7ad051779` applied the companion additions and the server and web Deployments, in the order given under [Native companion](#native-companion), and did not apply the storage helper: its source is unchanged, so its live DaemonSet still retains `d8ea6d9a1e4e`. The 2026-11-02 existing-installation rollout of `65bcd87dc6dc` changes only the server and web Deployments (including the server init and execution containers). All four artifacts are available on all three nodes; the storage-helper source is unchanged, so its live DaemonSet retains `d8ea6d9a1e4e` until a future apply selects the checked-in tag. The rollout preserves all seven current PVC/PV bindings.

The 2026-11-05 rollout of `7ca026b8bd02` applied the rotator, server, web and companion proxy; its schema change adds one column, and the storage helper was selected but not applied because its source is unchanged.

The 2026-11-05 rollout of `0103a060b707` applied the rotator, server, web and companion proxy, for new companion payloads; the storage helper was selected but not applied because its source is unchanged.

The multi-user release `2e1218f15342` is a cutover (spec 19), not a rollout: storage moved to `k8s-cp-03`, and everything in this directory is applied, including the storage helper, whose route a purge needs. The web image was then rolled alone, first to `6ece90dae8b0` (empty 202 replies) then to `c8a0b256e926` (password confirmation runs the action), and then to `08205be5f7c4` (account IDs for operator recovery); the server, helper and Pod images stay `2e1218f15342`. The end-to-end audit release `172126afb9e7` is a rollout of every image, with schema version 2: the server is stopped, the owner takes a dump, then the manifests are applied (the migration runs in the server's init container). Going back needs that dump restored. The SSH hosts release `6524cc4e7f4d` is the same kind of rollout with schema version 3 and control protocol 4 (owner Pods are replaced on their next lease): the server is stopped, a dump is taken, then the manifests are applied. Going back to `172126afb9e7` needs that dump restored.
Schema version 4 (whole-project audit 2026-11-06; first released as `cdde405e6729` on 2026-11-07, where `pre-v4.dump` was taken; later releases on schema version 4 need no new dump) is the same kind of rollout: stop the server, take the dump (with the server stopped), then apply. Its migration drops five unread columns, nine superseded or duplicate indexes and six duplicate constraints, and builds nine indexes, on the tables in place, and replaces the attachment-retirement identity trigger's function so a capture intent whose move provably never happened can be released (rows already blocked as `capture_unconfirmed` still need the operator path in docs/media.md); it needs only schema version 3, which production runs. Going back to `6524cc4e7f4d` needs that dump restored, because `6524cc4e7f4d` refuses schema version 4.
That rollout applied the two complete Deployment objects, whose server-side diff was images and source annotations only, so their annotations again name the running source.

Schema version 5 (whole-project audit 2026-11-06) is the same kind of rollout: stop the server, take the dump (with the server stopped), then apply. Its migration builds four partial foreign-key indexes on `channel_outbox` and `conversation_wakes` (tens of milliseconds at tens of thousands of rows; they make conversation deletion about ten times faster), drops `conversations_id_owner_agent_idx` (a copy of a constraint's index) unless a foreign key is bound to it, adds two columns to `providers` for a shared provider's optional encrypted credential (`credential_kind`, default `none`, and `credential_ciphertext`; existing rows get no credential), adds four owner-lister functions for the background workers and replaces the skill withdrawal trigger's function (run lock order). It needs schema version 4, which `cd74b445abdd` runs, and refuses any other version. Going back to a schema-4 release needs that dump restored, because a schema-4 server refuses schema version 5.

Schema version 6 (music and sound-effect generation; first released as `4ca19cc9ee06` on 2026-11-08) is the same kind of rollout: stop the server, take a dump (`pre-v6.dump`, with the server stopped), then apply. Its migration adds two nullable default columns with foreign keys to `provider_defaults` (`default_music_generation_provider_id`, `default_sound_effect_generation_provider_id`), a check that private rows hold neither, and both columns in the scope-validation trigger; existing rows are unchanged. A schema-5 image refuses a version-6 database: to go back, restore `pre-v6.dump`, or run the down-migration (`SchemaVersionSixPostgreSqlTests.RestoreSchemaFiveSql`, which loses only the two audio default selections) and then deploy the schema-5 image.

Schema version 7 (pause on provider outage; first released as `4a9ca5b5ff5f` on 2026-11-09) is the same kind of rollout: stop the server, take a dump (`pre-v7.dump`, with the server stopped), then apply. Its migration adds the `provider_outages` table and the `runs.provider_wait_*` columns with their partial indexes; existing rows are unchanged. A schema-6 image refuses a version-7 database: to go back, stop the server, delete any provider-outage notices still posted in Cloak, then restore `pre-v7.dump` or run the down-migration (`SchemaVersionSevenPostgreSqlTests.RestoreSchemaSixSql`) and deploy the schema-6 image; runs paused at that moment then fail on startup with their usual recovery wake.

Schema version 8 (active memory, `docs/design/active-memory.md`; first released as `de73c02d6267` on 2026-11-09) is the same kind of rollout: stop the server, take a dump (`pre-v8.dump`, with the server stopped), then apply. Its migration adds the agent and binding active memory settings (off by default; the binding check refuses active memory on a multi-user binding or one without `memory_search`), the Wiki passage index with its jobs (every existing page is queued, and the index worker builds and embeds the passages after start), a stored full-text vector on `agent_memories` (a rewrite of that table under the migration's lock), the per-message note table, stored thresholds and calibration runs, and the instance reranking default. The embedding fingerprint policy also changes (task formats), so after start the index worker rebuilds every message, Wiki-page and passage vector; conversation recall covers only the rebuilt part until it finishes. A schema-7 image refuses a version-8 database: to go back, stop the server, restore `pre-v8.dump`, or run the down-migration (`SchemaVersionEightPostgreSqlTests.RestoreSchemaSevenSql`) followed by the schema-7 image's migration job (which restores the schema-7 fingerprint functions; vectors embedded with task prefixes are then rebuilt again), and deploy the schema-7 image. After the upgrade, add the dev-01 reranker in Settings (type llama.cpp, Use for Reranking, base URL `http://192.168.1.250:18082/`, model `qwen3-reranker`; the container is `~/services/qwen3-reranker` on dev-01; schema 9 converts one added as the former llama.cpp reranker type) and make it the Reranking default; active memory itself stays off until an agent or binding turns it on. The built-in thresholds are keyed by the providers' configured **model** fields (not what the servers report; llama.cpp echoes any name): the default embedding provider must have model `embeddinggemma2` with both embedding formats blank, and the reranker `qwen3-reranker` (or another usual name of the same model, `docs/memory.md#when-a-message-gets-a-note`), or the profile is uncalibrated and active memory injects nothing until weekly calibration fits it. Check this right after the upgrade, before turning active memory on: a model rename changes the embedding fingerprint, so doing it while the format rebuild is starting costs no second rebuild. Then each agent's Active memory report shows the profile as calibrated (`built_in`).

Schema version 9 (the reranker becomes a llama.cpp **Use for: Reranking** provider, `docs/providers.md#reranking`; first released as `b298879608a3` on 2026-11-09) is a data-only migration with a version bump, because neither image can serve the other's rows: a schema-8 image does not know the `reranking` Use for value, and a schema-9 image no longer has the `llama.cpp-reranker` type. Stop the server, take a dump (`pre-v9.dump`, with the server stopped), then apply. Its migration changes every `llama.cpp-reranker` provider to type `llama.cpp` and adds `"useFor": "reranking"` to its configuration; the id, name, base URL, model, timeout, enabled state, order and credential are unchanged, so the instance reranking default still names it and the active memory profile (keyed by the reranker's model, `reranker:qwen3-reranker`) keeps its thresholds. Nothing else changes. A schema-8 image refuses a version-9 database: to go back, stop the server, restore `pre-v9.dump` or run the down-migration (`SchemaVersionNinePostgreSqlTests.RestoreSchemaEightSql`, which turns every llama.cpp Reranking provider back into a `llama.cpp-reranker` with only its base URL as configuration), and deploy the schema-8 image.

Schema version 10 (user feedback and its curation, `docs/feedback.md`, `docs/design/feedback.md`; first released as `893dd14551fa` on 2026-11-09) is the same kind of rollout: stop the server, take a dump (`pre-v10.dump`, with the server stopped), then apply. Its migration adds eight tables: `feedback` and `feedback_screenshots` (PNG bytes stored in the database, at most 16 of 1 MiB per submission), and the curation tables `feedback_review_messages`, `feedback_curation_jobs`, `feedback_topics`, `feedback_topic_versions`, `feedback_topic_members` and `feedback_embeddings`, with their row-level security policies: a submitter reads and creates only their own feedback, an active Administrator reads all of it and changes its review state and note, only an active Administrator reads or writes any curation row, and no owner transaction deletes feedback (account deletion cascades, and the trigger `feedback_redact_deleted` then removes text derived from the deleted feedback from topic versions). It also adds `provider_defaults.default_feedback_curation_provider_id` (with its foreign key and the check that a personal row holds none); it starts unset, so no curation runs until an Administrator chooses a Feedback curation provider in Settings → Providers. Nothing existing changes. The server image now carries a read-only copy of the deployed source (server, web client, Cloak adapter and docs, about 20 MB) at `/usr/share/harness/source`, whose commit `git archive` writes into the build (export-subst): build from the release's git archive as usual, or the snapshot records no commit. The same release's `server.yaml` gives the server `Harness__SourceCommit` from the Pod template's `harness.openclaw.dev/source-commit` annotation (the downward API), which feedback records as the Harness version; keep that annotation equal to the deployed source. A schema-9 image refuses a version-10 database: to go back, stop the server, restore `pre-v10.dump`, or run the down-migration (`SchemaVersionTenPostgreSqlTests.RestoreSchemaNineSql`, which drops the eight tables, the redaction function and the provider default and so deletes every submission, review and topic), and deploy the schema-9 image.

Schema versions 11 to 14 (subagent teams releases 1-4 and multi-user memory lookups: `docs/execution.md#subagents`, `docs/design/subagents.md`; first released as `57c2a777979d`) ship as one release from schema 10, the same kind of rollout: stop the server, take one dump (`pre-v14.dump`, with the server stopped), then apply. The migration runs the four steps in order.

- **Schema 11** (teams, release 1). Its migration adds `team_members`, `team_messages`, `team_message_deliveries`, `team_waits` (owner row-level security like every private table) and the instance row `subagent_settings` (defaults: 4 active subagents per agent, 32 per parent run, 60-minute activations, retirement after 60 idle minutes, 60-minute longest wait), the wake kinds `agent_message` and `team_wait`, and turns `subagent_tasks` into the per-run activation table (`member_id`, `ended_waiting`; its `title` and `creation_tool_id` move to the member, and one child conversation may now have several task rows). Every existing child becomes a member (handle `task-N`) marked for retirement: a finished one retires at the first subagent sweep after start, an in-flight one continues and retires once it has reported; transcripts are kept. Channel bindings that switched `subagent_create` off get `subagent` and `team` off instead.
- **Schema 12** (multi-user memory lookups): the per-binding *Allow memory lookups* setting (off for every binding: the safe default) and the claim-time tool exclusions of a multi-user conversation; active memory stays refused on multi-user bindings unless lookups are allowed.
- **Schema 13** (teams, releases 2 and 3: siblings, the board, budgets, nesting). Its migration adds `team_messages.kind` (existing member tasks become `task`) and `.number` (board posts, unique per team), `team_board_reads` (owner row-level security), `team_members.delegates`, `team_waits.on_children` (and makes its `tool_execution_id` nullable for implicit waits), five `subagent_settings` columns (defaults reproduce release 1: depth 1, 8 active per team, 200 messages per turn, 20 per member run, no token budget), the functions `harness_activation_live`, `harness_team_turn_start`, `harness_team_turn_tokens` and the trigger `runs_member_waits_for_children`. With the defaults nothing behaves differently until an administrator raises the depth or sets budgets.
- **Schema 14** (teams, release 4: isolated worktree members). Its migration widens `project_branches` (sub-branch names `harness/sub/<stem>/<handle>`, status `parked`, `source_conversation_id`, `squashed_commit`, `unmerged`, `reminded_at`, `discarded_at`) and `coding_conversations` (`sync_operation` `squash`, `sync_source_conversation_id`, `sync_source_commit`), and adds `team_notices` (owner row-level security) and the wake kind `team_notice`; no existing row changes. The sandboxed git runner gains `cherry-pick` and `merge-tree`; both the server and the execution runtime (`harness-exec-runtime`) validate the list, so release both images together, as every release does.

A schema-10 image refuses a version-14 database. To go back, stop the server and restore `pre-v14.dump`, or run the down-migration chain `SchemaVersionElevenPostgreSqlTests.RestoreSchemaTenSql`, which runs schema 14's, 13's, 12's and 11's steps in that order (`SchemaVersionFourteenPostgreSqlTests.RestoreSchemaThirteenSql`: drops notices and their wakes, forgets a squash merge in progress, deletes isolated members' branch records, which makes them shared members that retire at the next sweep, their git branches and worktree directories staying on disk until maintenance removes worktree directories no branch record owns; `SchemaVersionThirteenPostgreSqlTests.RestoreSchemaTwelveSql`: deletes nested members with their conversations, board posts, read positions and implicit waits and resets the new settings; `SchemaVersionTwelvePostgreSqlTests.RestoreSchemaElevenSql`: forgets which bindings allowed lookups; the schema-11 step: keeps each member's first run as its schema-10 task, deletes members that never started, drops every message, wait and setting). Each step leaves the functions that embed the wake predicates consistent for the next. Then run the schema-10 image's migration job (it rewrites every function the chain left) and deploy the schema-10 image.

Schema version 15 (subagents plan-conformance audit fixes; first released as `24c174c45bce`) is the same kind of rollout: stop the server, take a dump (`pre-v15.dump`, with the server stopped), then apply. Its migration adds one nullable column (`team_members.retire_deferred_at`, the inactivity sweep's deferral mark) and rewrites `harness_team_turn_start` (same result, newest-first with a limit), the wake predicates embedded in `harness_owners_with_goal_evidence` and `harness_owners_with_subagent_work`, and moves members' background-job notices that schema 14 had routed to a parent and that are still undelivered back to the member (a retired member's are deleted). A schema-14 image refuses a version-15 database: to go back, stop the server, restore `pre-v15.dump` or run the down-migration (`SchemaVersionFifteenPostgreSqlTests.RestoreSchemaFourteenSql`, which restores the functions' schema-14 text and drops that column; members' notices stay with the member, which schema 14's reconcile pass routes to the parent), run the schema-14 image's migration job and deploy the schema-14 image. `RestoreSchemaTenSql` now starts with this step.

Schema version 16 (voice stop words per binding, [docs/channels.md](../../../../docs/channels.md#voice-stop-word)) is the same kind of rollout: stop the server, take a dump (`pre-v16.dump`, with the server stopped), then apply. Its migration adds one nullable column, `channel_bindings.voice_stop_phrases` (`text[]`, with a check: only on a voice binding, 1 to 16 non-empty entries); every existing binding has none, which is the default list `stop`, so voice behaves as before until an Administrator sets a list. A schema-15 image refuses a version-16 database: to go back, stop the server, restore `pre-v16.dump` or run the down-migration (`SchemaVersionSixteenPostgreSqlTests.RestoreSchemaFifteenSql`, which drops the column, so every binding is back on `stop`), run the schema-15 image's migration job and deploy the schema-15 image. `RestoreSchemaFourteenSql`, and so `RestoreSchemaTenSql`, now starts with this step.

Schema version 17 (the name requirement on group text bindings, [docs/channels.md](../../../../docs/channels.md#only-when-addressed)) is the same kind of rollout: stop the server, take a dump (`pre-v17.dump`, with the server stopped), then apply. Its migration replaces the check that allowed `channel_bindings.require_agent_name` only on voice bindings with one that allows it on any group binding, and adds three nullable columns and two partial indexes: `channel_inbound_events.context_event_id` (the event whose turn carried an unaddressed message as context) with two partial indexes (`channel_inbound_events_unaddressed_idx`, `channel_inbound_events_context_idx`), and `failure_dismissed_at` on `channel_inbound_events` and `channel_outbox` (a failure dismissed from the Channels page). No existing row changes, so every binding behaves as before until an Administrator turns the option on. A schema-16 image refuses a version-17 database: to go back, stop the server, restore `pre-v17.dump` or run the down-migration (`SchemaVersionSeventeenPostgreSqlTests.RestoreSchemaSixteenSql`, which turns the requirement off on text bindings, so they answer every message again, and drops the columns, so carried and dismissed marks are lost), run the schema-16 image's migration job and deploy the schema-16 image. `RestoreSchemaFifteenSql`, and so every earlier down-migration, now starts with this step.

Schema version 18 (pause, calendar schedules and result delivery for cron jobs, [docs/execution.md](../../../../docs/execution.md#results-of-a-scheduled-job)) is the same kind of rollout: stop the server, take a dump (`pre-v18.dump`, with the server stopped), then apply. Its migration adds nullable or defaulted columns only, so no existing row changes and every existing job runs as before (interval schedule, not paused, no origin, no delivery): `cron_jobs.paused_at`, `local_time`, `weekdays`, `origin_conversation_id`, `origin_event_id` (both `ON DELETE SET NULL`, each with a partial index) and `deliver_to_origin`; `cron_job_runs.delivery`, `delivery_detail` and `delivered_at`; and on `channel_outbox` a nullable `source_cron_run_id` (unique, `ON DELETE CASCADE` to the run) while `source_event_id` becomes nullable, with a check that a row names exactly one of the two. `harness_copy_channel_lineage` gains a branch for a row without a source event: it takes the lineage of its binding's current route and its account's current connection; `harness_memory_lookups_blocked` also covers the conversation of a job that delivers to a multi-user binding. A schema-17 image refuses a version-18 database: to go back, stop the server, restore `pre-v18.dump` or run the down-migration (`SchemaVersionEighteenPostgreSqlTests.RestoreSchemaSeventeenSql`: it deletes the channel messages of scheduled results, which schema 17 cannot represent, restores the lineage function and the `NOT NULL`, and drops the columns, so paused jobs run again, calendar jobs fall back to their stored interval from their next run, and origins and delivery records are lost; notices already shown in web conversations stay as transcript messages), run the schema-17 image's migration job and deploy the schema-17 image. `RestoreSchemaSixteenSql`, and so every earlier down-migration, now starts with this step.

Schema version 19 ("Calibrate now" for active memory, [docs/memory.md](../../../../docs/memory.md#weekly-calibration)) is the same kind of rollout: stop the server, take a dump (`pre-v19.dump`, with the server stopped), then apply. Its migration adds one nullable column, `agents.active_memory_calibration_requested_at` (an owner's pending request for a calibration; null everywhere after the migration), and replaces `harness_owners_with_active_memory()` so the calibration worker also visits an owner with such a request. No existing row changes and weekly calibration behaves as before. A schema-18 image refuses a version-19 database: to go back, stop the server, restore `pre-v19.dump` or run the down-migration (`SchemaVersionNineteenPostgreSqlTests.RestoreSchemaEighteenSql`, which restores the function and drops the column, so a pending request is lost and nothing else), run the schema-18 image's migration job and deploy the schema-18 image. `RestoreSchemaSeventeenSql`, and so every earlier down-migration, now starts with this step.

Schema version 20 (the user's own sync and milestones, [docs/coding.md](../../../../docs/coding.md#checkpoints-turn-commits-and-rewinds)) is the same kind of rollout: stop the server, take a dump (`pre-v20.dump`, with the server stopped), then apply. Its migration replaces one check on `coding_checkpoints` (only the branch start had no run) with `coding_checkpoints_run_check`: the branch start has no run, a step and a turn commit have one, and a `sync` or `milestone` checkpoint may have none (the ones the user makes with **Sync with <base>** and **Save milestone**). No column, index or row changes. A schema-19 image refuses a version-20 database: to go back, stop the server, restore `pre-v20.dump` or run the down-migration (`SchemaVersionTwentyPostgreSqlTests.RestoreSchemaNineteenSql`, which deletes the run-less sync and milestone checkpoints, because the old check cannot hold them, together with the rewinds recorded to them; their commits stay in the branches, only those restore points are lost), run the schema-19 image's migration job and deploy the schema-19 image. `RestoreSchemaEighteenSql`, and so every earlier down-migration, now starts with this step.

Schema version 21 (the conversation list: creation times and live list changes, [docs/api.md](../../../../docs/api.md)) is the same kind of rollout: stop the server, take a dump (`pre-v21.dump`, with the server stopped), then apply. Its migration adds one nullable column, `conversations.created_at` (`timestamptz`, default `clock_timestamp()` for new rows; every existing conversation keeps null and is listed after the dated ones until it has a turn), the function `harness_notify_conversation_directory` and two row triggers on `conversations` (`conversations_directory_membership` after insert or delete, `conversations_directory_listing` after a change of title, provider, model or thinking level) that announce the change with `pg_notify` on the channel `harness_conversation_directory` (identifiers only). The server keeps one more database connection that listens on that channel (`ConversationDirectoryListener`, as `RunCancellationListener` does for its own). It also builds `messages_content_search_idx`, a GIN index on `to_tsvector('simple', left(content, 100000))` of `messages` (the first 100,000 characters of each message, so no message can exceed the size limit of a text-search vector), which message search reads: the build takes about 46 s per 150,000 messages of 1,500 characters and blocks writes to `messages` while it runs (the server is stopped during the migration; the migration job's statements have no client-side time limit, so watch the `migrate-schema` container's log rather than expect a timeout). It also adds the server-side message queue ([docs/api.md](../../../../docs/api.md#the-message-queue)) to `run_steering_requests`: the column `attachment_ids` (`uuid[]`, not null, default empty; a metadata-only change), the value `queued` in the disposition check (the check is replaced, which validates the existing rows), the partial index `run_steering_requests_pending_queue_idx`, a new body for the function `promote_pending_run_steering()` behind the existing trigger `runs_promote_pending_steering`, and a second deferred trigger for the same function on `pending_user_questions` (`pending_user_questions_release_turn_queue`, after delete: it sends on a queue that was held for a question). No existing row changes. A schema-20 image refuses a version-21 database: to go back, stop the server, restore `pre-v21.dump` or run the down-migration (`SchemaVersionTwentyOnePostgreSqlTests.RestoreSchemaTwentySql`, which drops the triggers, the function, the column and the index, so creation times are lost, and which deletes the messages still waiting in the queue, since schema 20 cannot hold them, and drops the question trigger, before it restores schema 20's check and promotion function; let the queues drain or tell their owners first), run the schema-20 image's migration job and deploy the schema-20 image. `RestoreSchemaNineteenSql`, and so every earlier down-migration, now starts with this step.

Schema version 22 (the Accounts list's last sign-in read) is the same kind of rollout: stop the server, take a dump (`pre-v22.dump`, with the server stopped), then apply. Its migration adds one partial index, `account_audit_events_sign_in_idx` on `account_audit_events (target_user_id, at DESC) WHERE action = 'session.login'`, so `GET /api/admin/accounts` reads each account's newest sign-in from the index instead of walking the audit backwards (the whole table for an account that never signed in). No table, column or row changes, and building it takes well under a second at this deployment's audit size. A schema-21 image refuses a version-22 database: to go back, stop the server, restore `pre-v22.dump` or run the down-migration (`SchemaVersionTwentyTwoPostgreSqlTests.RestoreSchemaTwentyOneSql`, which drops the index; nothing is lost), run the schema-21 image's migration job and deploy the schema-21 image. `RestoreSchemaTwentySql`, and so every earlier down-migration, now starts with this step.

Schema version 23 (per-account MCP credentials, [docs/mcp.md](../../../../docs/mcp.md#per-account-credentials)) is the same kind of rollout: stop the server, take a dump (`pre-v23.dump`, with the server stopped), then apply. Its migration adds `mcp_servers.credential_mode` (`shared` for every existing server, so none changes behaviour), the table `mcp_account_credentials` with its sequence `mcp_account_credential_generations`, index and owner row-level-security policy, and two `SECURITY DEFINER` functions (`harness_mcp_account_credential_count`, `harness_mcp_clear_account_credentials`); `harness_mcp_run_tools` is replaced so a per-account server's tools reach only an account that has its own credential. No existing row changes. A schema-22 image refuses a version-23 database: to go back, stop the server, restore `pre-v23.dump` or run the down-migration (`SchemaVersionTwentyThreePostgreSqlTests.RestoreSchemaTwentyTwoSql`, which drops every account's own MCP credential with the table and the mode, so a server that was per-account reads as shared with no credential until an Administrator enters one or signs in), run the schema-22 image's migration job and deploy the schema-22 image. `RestoreSchemaTwentyOneSql`, and so every earlier down-migration, now starts with this step.

Schema version 24 (the agent is told of the user's own sync or milestone, [docs/coding.md](../../../../docs/coding.md#checkpoints-turn-commits-and-rewinds)) is the same kind of rollout: stop the server, take a dump (`pre-v24.dump`, with the server stopped), then apply. Its migration adds the nullable column `coding_checkpoints.noted_at` and, in the same step and only then, marks the syncs and milestones users already made outside a turn as noted, so no conversation is told of an old one; no other row changes. A schema-23 image refuses a version-24 database: to go back, stop the server, restore `pre-v24.dump` or run the down-migration (`SchemaVersionTwentyFourPostgreSqlTests.RestoreSchemaTwentyThreeSql`, which drops the column and loses nothing else), run the schema-23 image's migration job and deploy the schema-23 image. `RestoreSchemaTwentyTwoSql`, and so every earlier down-migration, now starts with this step.

Schema version 25 (the conversation list follows new turns, [docs/api.md](../../../../docs/api.md)) is the same kind of rollout: stop the server, take a dump (`pre-v25.dump`, with the server stopped), then apply. Its migration adds the function `harness_notify_conversation_activity` and one row trigger on `runs` (`runs_directory_activity`, after insert) that announces each new run with `pg_notify` on the existing channel `harness_conversation_directory` (the owner, the conversation and the run's start; no content), which the server passes to the owner's open pages so the conversation moves to the top of their list. No table, column, index or row changes, and no new connection. A schema-24 image refuses a version-25 database: to go back, stop the server, restore `pre-v25.dump` or run the down-migration (`SchemaVersionTwentyFivePostgreSqlTests.RestoreSchemaTwentyFourSql`, which drops the trigger and the function; nothing is lost), run the schema-24 image's migration job and deploy the schema-24 image. `RestoreSchemaTwentyThreeSql`, and so every earlier down-migration, now starts with this step.

Schema version 26 (channel names in a binding's detail, [docs/channels.md](../../../../docs/channels.md#channel-names)) is the same kind of rollout: stop the server, take a dump (`pre-v26.dump`, with the server stopped), then apply. Its migration adds two nullable columns, `channel_bindings.native_conversation_name` and `native_conversation_name_observed_at`, with a check that they are set together and that a name is 1 to 500 characters and not blank. No existing row changes: every binding starts without a name and gains it when it is next opened, saved or seen in a directory read. A schema-25 image refuses a version-26 database: to go back, stop the server, restore `pre-v26.dump` or run the down-migration (`SchemaVersionTwentySixPostgreSqlTests.RestoreSchemaTwentyFiveSql`, which drops both columns and loses only the stored names), run the schema-25 image's migration job and deploy the schema-25 image. `RestoreSchemaTwentyFourSql`, and so every earlier down-migration, now starts with this step.

Schema version 27 (skills you write yourself and skills attached to a message, [docs/skills.md](../../../../docs/skills.md#your-own-skills)) is the same kind of rollout: stop the server, take a dump (`pre-v27.dump`, with the server stopped), then apply. Its migration adds `skills.origin` (`learned` for every existing skill; `user` for one the owner writes, which has no creation agent and is never shadow, `skills_origin_check`), widens `skill_revisions_validation_check` with `user_authored`, and adds the table `message_skill_attachments` (owner row security), the column `run_steering_requests.skill_ids`, the function `harness_attach_message_skills` and the row trigger `run_steering_requests_skills_delivered`. No existing row changes beyond the new default. A schema-26 image refuses a version-27 database: to go back, stop the server, restore `pre-v27.dump`, or run the down-migration (`SchemaVersionTwentySevenPostgreSqlTests.RestoreSchemaTwentySixSql`), which deletes the owners' own skills and every attachment (schema 26 has no place for them; learned skills, messages and queued messages stay) and the deletion records (`skill_source_tombstones` and `skill_revision_tombstones` rows with a `user:` evidence key) of every own skill, which only own skills ever had and nothing in schema 26 reads, then run the schema-26 image's migration job and deploy the schema-26 image. `RestoreSchemaTwentyFiveSql`, and so every earlier down-migration, now starts with this step.

Schema version 28 (a retried turn is compared with the skills it sent, and channel-name reads that found no name are not repeated for a minute) is the same kind of rollout: stop the server, take a dump (`pre-v28.dump`, with the server stopped), then apply. Its migration adds three nullable columns: `runs.request_skill_ids` (`uuid[]`, the skills a turn's request sent, set from now on for a turn sent with a request ID through `/turns`, `/queue` or Edit and resend; a retry with the same request ID is compared with it), and `channel_bindings.native_conversation_name_miss` and `native_conversation_name_missed_at` (why and when the last channel-name read found no current name, `offline` or `unlisted`, with a check that they are set together). No existing row changes: an earlier run has no recorded skills, and a retry of it is compared with its message's attachments as before; every binding starts without a miss. A schema-27 image refuses a version-28 database: to go back, stop the server, restore `pre-v28.dump` or run the down-migration (`SchemaVersionTwentyEightPostgreSqlTests.RestoreSchemaTwentySevenSql`, which drops the three columns and the check; only the recorded skills and the misses are lost), run the schema-27 image's migration job and deploy the schema-27 image. `RestoreSchemaTwentySixSql`, and so every earlier down-migration, now starts with this step.
