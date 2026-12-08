# Deploying Harness to a Kubernetes cluster

These are the Kustomize manifests for running Harness on your own multi-node cluster. For one Linux computer, use [Installing on one machine](../../docs/install.md) instead: the `harness` command installs k3s and renders these same manifests for you. What the server needs from any deployment (providers, PostgreSQL, volumes, upgrades) is in [Setup and operations](../../docs/setup.md) and [Configuration](../../docs/configuration.md).

## Layout

| Directory | What it holds |
|---|---|
| `base/` | Every manifest every site deploys: the `harness` namespace with the server, web proxy and companion proxy, the `harness-execution` namespace and the admission policy for owner Pods, the `harness-storage` namespace with the storage-mount helper, the daily root-rotator CronJob, the cert-manager RBAC and admission policies, and the Cilium network policies. Each value only a site knows is the placeholder `SITE-VALUE-REQUIRED`, so the base cannot be applied on its own. |
| `components/site-values/` | Kustomize `replacements` that write a site's values into the base. They read a ConfigMap named `harness-site`, which the site overlay generates from its `site.env` and marks `config.kubernetes.io/local-config`, so it is never applied. Each `site.env` key fills every field that must agree with it, such as an image and the admission policy that pins it. A missing key or field fails the render. |
| `components/single-node/` | What `harness install` adds for one machine: in-cluster PostgreSQL with pgvector and its two logins, hostPath volumes under `/srv/harness`, the web and companion proxies on the machine's own address through hostPorts, and the API server at the node's address. A multi-node site does not use it. |
| `sites/home/` | The original multi-node site, kept as a worked example of a real cluster: its `site.env`, its storage, its LoadBalancer Services and the network-policy denies it adds. Its [runbook](sites/home/README.md) covers secrets, provisioning, HTTPS, the companion, and upgrades in detail; its names and addresses are that site's own. |

## Prerequisites

- **Kubernetes with `ValidatingAdmissionPolicy`.** The owner-Pod policy is `failurePolicy: Fail`, so a mistake there stops every owner Pod. The original site runs v1.36.6, and the single-machine installer pins k3s v1.36.7. The released images are amd64.
- **Cilium as the CNI.** The base contains three `CiliumNetworkPolicy` objects: `harness-server-egress`, a deny-only policy that keeps the server Pod from reaching the web and companion proxies; `harness-owner-pods`, which limits owner Pods to DNS and the public Internet; and the root rotator's own policy. The server-egress policy relies on Cilium's kube-proxy replacement translating a Service address to its backend before egress policy applies, so its endpoint rule covers ClusterIP and LoadBalancer connections (`base/network-policy.yaml`). Both reference deployments run Cilium 1.19 with kube-proxy replacement. With another configuration, check the deny yourself: the server Pod must not reach the web proxy by any address.
- **cert-manager**, already installed. Harness creates its private CA, device CA and certificates through it once a hostname is saved in Settings.
- **PostgreSQL with pgvector.** The `vector` extension must already be installed in the database by a privileged user; Harness's roles only check for it. Two logins are needed: one that owns the schema, for the `migrate-schema` init container, and a runtime login that owns nothing and is subject to row-level security.
- **One storage node.** The server, the storage-mount helper and every owner Pod run on the same node (`STORAGE_NODE`), which keeps the workspaces, native-provider homes and language-pack tools on a local filesystem under host directories (`HOST_WORKSPACE_ROOT`, `HOST_NATIVE_ROOT`, `HOST_TOOLS_ROOT`). Owner Pods mount these directories as hostPath volumes, so the server's volume for each must be the same directory. The storage helper runs privileged in `harness-storage`, so Pod Security admission must allow that namespace's `privileged` label. The server mounts the node's `/etc/localtime` for its time zone.
- **A way in from your network** for the web proxy (ports 80 and 443) and the companion proxy (443). The base Services are ClusterIP; the original site adds LoadBalancer Services with Cilium LB IPAM addresses.
- **The images**, from one release: `harness-server`, `harness-web` (also run by the companion proxy), `harness-exec-runtime`, `harness-native-worker` and `harness-storage-helper`. Releases are published at `ghcr.io/kklouzal/harness-<role>:<tag>`, where the tag is the source commit's first 12 characters. Owner Pods carry no image pull secrets (the admission policy refuses them), so every node must be able to pull or already hold the owner images.

## Your own site overlay

1. Create `deploy/kubernetes/sites/<name>/`. Either copy `sites/home/` and replace its values, or start from a `kustomization.yaml` that lists `../../base` as a resource, `../../components/site-values` as a component, and generates `harness-site` from `site.env` exactly as `sites/home/kustomization.yaml` does (`disableNameSuffixHash: true` and the `local-config` annotation).
2. Write `site.env` with every key `components/site-values` reads (`key=value`, no quotes). `sites/home/site.env` lists them all:
   - images and source commits: `SERVER_IMAGE`, `ROTATOR_IMAGE`, `WEB_IMAGE`, `COMPANION_PROXY_IMAGE`, `STORAGE_HELPER_IMAGE`, `EXEC_IMAGE`, `NATIVE_IMAGE`, `SERVER_SOURCE_COMMIT`, `WEB_SOURCE_COMMIT`;
   - storage: `STORAGE_NODE`, `HOST_WORKSPACE_ROOT`, `HOST_NATIVE_ROOT`, `HOST_TOOLS_ROOT`;
   - remote project storage: `CLUSTER_NETWORKS` (your pod and service networks, which no share may be in) and `NODE_ADDRESSES` (every node's address);
   - the root rotator: `ROTATOR_NODE`, and that node's API server as `ROTATOR_API_BASE_URL` and `ROTATOR_API_ADDRESS`;
   - the server: `API_BASE_URL` (the API server it uses for HTTPS automation and owner Pods), `WEB_ADDRESS` and `COMPANION_ADDRESS` (the proxies' external addresses), `ALLOWED_HOSTS` (host names or addresses the owner API accepts besides the managed HTTPS hostname), `PUBLIC_ORIGIN` (the origin browsers use), `VOICE_ALLOWED_NETWORKS` and `VOICE_PLAYBACK_BASE_URL` ([Voice devices](../../docs/voice-devices.md));
   - first-start provider seeds: `LLAMACPP_BASE_URL`, `LLAMACPP_MODEL`, `COMPACTION_BASE_URL`, `COMPACTION_MODEL`, `GOAL_LEDGER_BASE_URL`, `GOAL_LEDGER_MODEL`, `EMBEDDINGS_BASE_URL`, `EMBEDDINGS_MODEL`, `EMBEDDINGS_DIMENSIONS`. These only seed providers on a fresh database; afterwards Settings → Providers is authoritative ([Configuration](../../docs/configuration.md)). The single-machine overlay leaves them empty when there is no model server, and then also blanks `GoalLedger__RequestTimeoutSeconds` (`deploy/k3s/site-overlay`).
3. Add what is the site's own:
   - PersistentVolumes and claims for the server's five claims, `harness-workspaces`, `harness-channel-state`, `harness-web-search-state`, `harness-tools` and `harness-storage-credentials`, on the storage node. Keep the base's claim names, as `components/single-node/storage.yaml` does, or patch the server's claim names to yours, as `sites/home/server-storage.yaml` does.
   - The front doors: for example a LoadBalancer Service for the web proxy (`sites/home/web-lan.yaml`) and a patch that makes the companion proxy's Service one (`sites/home/companion-proxy-lan.yaml`).
   - Network-policy denies for your front doors and nodes: append the proxies' external addresses (and any reverse proxy in front of them) to `harness-server-egress`, and your front doors, PostgreSQL and node addresses to `harness-owner-pods`'s CIDR deny list, as the patches in `sites/home/kustomization.yaml` do.
4. Create the namespace's Secrets before the first apply: `harness-postgres-migration` and `harness-postgres-runtime` (keys `host`, `port`, `database`, `username`, `password`), `harness-proxy-key`, `harness-companion-proxy-key`, `harness-upstream-credential-key`, and optionally `harness-web-push`. The original site's runbook gives commands that keep the values off disk ([Prepare operational secrets](sites/home/README.md#prepare-operational-secrets), [Native companion](sites/home/README.md#native-companion), [GitHub upstream credential key](sites/home/README.md#github-upstream-credential-key)).
5. Create the host directories on the storage node, with their `.harness-backing` markers, as described in [Provisioning owner Pods](sites/home/README.md#provisioning-owner-pods). The server and the helper create nothing beneath a root without its marker.
6. Render, check, diff and apply the overlay, never a base file:

   ```bash
   kubectl kustomize deploy/kubernetes/sites/<name>
   scripts/check-deploy-render deploy/kubernetes/sites/<name>
   scripts/test-admission-policy deploy/kubernetes/sites/<name>
   kubectl diff -k deploy/kubernetes/sites/<name>
   kubectl apply -k deploy/kubernetes/sites/<name>
   ```

   `scripts/check-deploy-render` fails a render that leaves a `SITE-VALUE-REQUIRED` and, for any overlay other than `sites/home`, one that still holds the original site's node names, addresses or host names. Without arguments it checks every `sites/*` overlay and a generated single-machine one. `scripts/test-admission-policy` runs the owner-Pod admission policy, as your overlay renders it, against disposable Kubernetes control-plane containers; it needs Docker, kubectl, jq, OpenSSL and the .NET SDK ([Development](../../docs/development.md)).
7. Create the first Administrator with the server's `--bootstrap-admin` ([The first Administrator](../../docs/setup.md#the-first-administrator)), then save a hostname under Settings → Managed HTTPS.

For an upgrade, set the new release's images and source commits in `site.env`, take a database backup, and apply the overlay again after `kubectl diff -k`; a schema change needs the backup to go back ([Upgrades and recovery](../../docs/setup.md#upgrades-and-recovery)).
