# Single-machine Harness on k3s: design

The `harness` command (`deploy/k3s/harness`) installs, checks, upgrades and repairs Harness on one Linux computer. The
user guide is [Installing on one machine](../install.md); this page records the design and the platform facts it rests
on.

Goal: installing, updating, upgrading and repairing are never the hard part of running Harness. There is one deployment
model, Kubernetes, at every size. A single machine runs k3s, not a separate Docker execution backend, so owner Pods,
network policy and admission policy behave the same as on a cluster.

## Platform facts (measured on Ubuntu 24.04, 4 vCPU, 8 GiB)

- k3s v1.36.8+k3s1 with `--flannel-backend=none --disable-network-policy --disable-kube-proxy --disable=traefik
  --disable=servicelb`, then cilium-cli 0.20.3 installing Cilium 1.19.12 (kube-proxy replacement, cluster pool
  10.42.0.0/16, `k8sServiceHost=127.0.0.1`). The node is Ready with CoreDNS running in about two minutes.
- **k3s ServiceLB must be disabled.** It writes the node's own address into a LoadBalancer Service's status. Cilium's
  kube-proxy replacement then treats the node address as a load-balancer address and drops every packet to a port
  without a service backend, which took SSH and the host's DNS replies down about 90 seconds after boot.
- **hostPort works** with Cilium. The web proxy publishes 80 and 443, and the companion proxy publishes 8443. A
  Deployment with a hostPort uses `strategy: Recreate`, because a rolling update's new Pod cannot bind a port the old
  one holds.
- **The server-egress deny holds:** a Pod with the server's labels is refused when it tries the web proxy through its
  Service, its Pod address or the node's hostPorts. The API server on 6443 and the Internet stay reachable.

## Release unit

Each release tag is the source commit's first 12 characters.

- Five images: `ghcr.io/kklouzal/harness-{server,web,exec-runtime,native-worker,storage-helper}:<tag>`. Each also has a
  moving tag, `stable`, that names the latest release.
- **Publishing:** the [Release images](../../.github/workflows/release-images.yml) workflow runs
  `scripts/release-images` for every push to master that changes more than documentation (a release anyone can name
  with `--to`) and, for a published GitHub Release, also moves `stable`, which every install and upgrade follows. The
  script also runs by hand.
- The server image carries `/app/deploy/`: the Kustomize base and components, the k3s scripts, the restore scripts,
  `COMMIT`, `RELEASE` and `COMMITTED_AT`. A release's manifests travel with its images.
- **Handoff:** the copy of `harness` someone downloaded may be older than the release it installs. After the platform
  steps it `exec`s the release's own copy, which then applies that release's manifests its own way. The command lock
  (file descriptor 9) is inherited across the `exec`.

## Host command

| Command | What it does |
|---|---|
| `install` | Preflight (Ubuntu or Debian amd64, systemd, memory, disk, free ports, no other Kubernetes), then k3s, Cilium and cert-manager at pinned, checksummed versions. Registry credentials go in `/etc/rancher/k3s/registries.yaml`, node-wide, because owner Pods carry no pull secrets. Then: fetch the release bundle, write `/etc/harness/site.env` (the answers and the registry), generate the Secrets, deploy PostgreSQL and Harness, configure HTTPS, and print the first Administrator's one-time link. Run again, it keeps the running release. |
| `doctor [--fix]` | Waits up to 5 minutes for parts that started that recently (with k3s after a boot, or as a new Pod), so that nothing is called broken or restarted while it starts. Checks platform health, rollouts, certificate expiry, that the web proxy answers HTTPS by the site's name with a certificate of the installed authority, that an account's execution Pod can start, that network policy is enforced (the server must not reach the web proxy), drift from the release (`kubectl diff`), the workspace-store markers, the machine's address, free disk, backup age and the mDNS announcements. `--fix` makes only safe repairs: restart, reapply, re-announce. Anything that touches data or certificates is reported with the command to run. |
| `upgrade [--to <tag>]` | Resolves `stable` or the given tag, hands off to the new release's script, pulls the images, stops the server, backs up, applies, waits for readiness. A stop or backup that fails starts the server again and changes nothing. A release committed before the installed one is refused before anything stops (`COMMITTED_AT`; one that carries none counts as older), because an older server may not read a newer database; when it is only `stable` that moved back, there is nothing to do. |
| `backup`, `restore` | The database dump plus the Secrets a restored database needs (credential key, CA keys, database logins), so devices that trust this Harness keep trusting it. The newest seven backups are kept; the one being restored is never pruned. `restore` runs the [restore fence and the companion reset](../setup.md#restoring-a-database) before the server starts, from the backup's release or, for one from before releases carried them, the running one. `--as-is` leaves them out, for a backup after which nothing ran. The backup is restored and fenced in a database of its own, which then takes the live one's place: a failure before that starts Harness again unchanged, a later one prints the command that goes back. It needs room for both until then. |
| `status`, `logs`, `admin`, `recover`, `login`, `uninstall` | Day-to-day operation. `uninstall` keeps the data unless told otherwise, stops the server before its backup so that nothing runs after it, and asks again when it cannot back up. |

## Manifests: one set, many sites

- `deploy/kubernetes/base/`: every manifest, with each site value written as the placeholder `SITE-VALUE-REQUIRED`.
- `deploy/kubernetes/components/site-values/`: Kustomize `replacements` fed from a `harness-site` ConfigMap, which is
  generated from `site.env` and never applied. Admission-policy CEL reads site values through policy `variables`,
  whose expressions are replaced whole.
- `deploy/kubernetes/components/single-node/`: hostPort proxies, in-cluster PostgreSQL (pgvector) with the migration
  and runtime roles, hostPath storage under `/srv/harness`, and the API server at the node's address.
- `deploy/kubernetes/sites/home/`: the original multi-node site. A change to the base is accepted only when this site's
  render matches its live cluster.
- `harness install` generates the single-machine overlay (`deploy/k3s/site-overlay`). `scripts/check-deploy-render`
  renders every site, including a generated single-machine one, and fails if a value from another site leaks into it.

## HTTPS before the first sign-in

Managed HTTPS needs an `https` public origin, and it is normally enabled from Settings by a signed-in Administrator.
On a fresh machine nobody can sign in yet, so the server has an operator mode,
`--configure-https --hostname <name> [--companion-hostname <name>]`. It saves the hostname through the same code path
as `PUT /api/https`. The installer runs it in the server's container and restarts the server. The default name is the machine's
`<hostname>.local`, announced over mDNS on the LAN interface only and over IPv4 only, because Harness serves only
there. The companion is published on port 8443, and its URLs carry the port (`HttpsAutomation:CompanionPort`).

## Windows

`deploy/windows/harness.ps1` puts the same single machine inside Windows 11, in the Windows Subsystem for Linux (WSL 2): an Ubuntu 24.04 of its own, in which the unchanged Linux installer runs over SSH. `Install-Harness.bat` is the file people double-click; it downloads `harness.ps1`, except in a copy of the repository, where it takes the one beside it. The guide is [Installing on Windows](../install-windows.md).

A Hyper-V virtual machine came first and was replaced before anyone used it: it needs Windows Pro and, for an address of its own, a network cable. Docker Desktop was not considered as a base, because Harness has no Docker execution backend.

**An account of its own.** WSL runs all distributions of one Windows account in one virtual machine with one network. A second Ubuntu there sets `net.ipv4.conf.all.rp_filter=2`, which breaks Cilium, and `wsl --shutdown` or a setting in the user's `.wslconfig` would stop or change Harness. So the distribution belongs to the local account `HarnessLinux`: random password that is not kept, hidden from the sign-in screen, the right to run batch jobs, and denied interactive, Remote Desktop and network sign-ins. The rights are set one by one through `LsaAddAccountRights`, never by importing a policy file, which would replace other accounts' entries.

**Always on.** The task *Harness* runs `harness.ps1 run-linux` as that account (S4U, so without a stored password) when Windows starts and every minute unless it still runs. It writes the account's `.wslconfig`, starts the distribution and stays in it, because WSL stops a distribution that nothing uses, services or not. The every-minute trigger is what brings Harness back when WSL was updated or killed; Task Scheduler's own "restart on failure" does not. `harness stop` disables the task, so stopped means stopped.

**Between the two.** An administrator cannot enter another account's distribution with `wsl.exe`, so every command goes over SSH, with a key made at install. The task writes the distribution's address and SSH host key to a file only Administrators and the account can write; the host key is checked from the first connection. Windows drives and Windows programs are switched off inside. That is tidiness, not a wall: root in that Linux can mount the drives again, with what the account may do in Windows, which is what any ordinary user may. The host name is fixed, because Kubernetes knows its node by it and the computer may be renamed.

**Network.** WSL's NAT mode, with Windows forwarding ports 80, 443 and 8443 (`netsh interface portproxy`) and a firewall rule for private and domain networks. Mirrored mode does not work: `127.0.0.1` there depends on a routing rule that Cilium removes whenever its agent starts, and the Linux installer refuses it. The distribution's address stays the same over restarts; `harness doctor` notices if it does not. NAT has three consequences:

- *Names.* Avahi in the distribution is heard only by this computer. The task *Harness name* answers mDNS on the real network, as `LOCAL SERVICE`, with the computer's present address, so a new DHCP address needs nothing. It says that there is no IPv6 address (NSEC), without which Apple devices wait, and answers one-shot queries directly, as Android sends them.
- *Addresses.* `HARNESS_LAN` tells the Linux installer the address and network other devices use. It becomes an allowed host and the network of voice devices (`VOICE_ALLOWED_NETWORKS`). It is a variable, not an option, so that an installed older `harness` ignores it.
- *One client address.* All devices look to Harness like one. Only the sign-in limits look at it: 60 attempts a minute for one address, 20 for one username. A household does not reach that, and it does not end anyone's session.

**Shared mounts.** WSL leaves `/` mounted private, and containers with bidirectional mounts then do not start. The Linux installer adds `harness-shared-mounts.service` wherever `/` is not shared, so it also works in a WSL someone set up by hand.

**WSL's version.** A WSL at least as new as the pinned one is used as it is. An older one is updated after a question, and a missing one is installed, both from Microsoft's package with a pinned SHA-256 (`msiexec`; no Store, no `wsl --install`, which behaves differently from version to version and wants a console). Only the optional feature *Virtual Machine Platform* is turned on; it is what needs the restart. Windows calls it enabled before that restart, so a registry key that Windows itself forgets at a restart remembers that one is due. A task that runs once at the next sign-in goes on with the install.

**First start.** The Ubuntu image is Canonical's own for WSL, also pinned. `ubuntu.wsl` is deleted when the first start is complete and before Harness is installed; while it is there, the next start makes the distribution anew, so an interruption at any point is continued by running `install` again, and a distribution with data in it is never replaced.

**Uninstall.** Everything goes at once except the profile folder of `HarnessLinux`: Windows keeps the profile of an account that worked in the background open until it restarts, with none of its programs left. A task that runs once as SYSTEM at the next start deletes it.

To move to a newer WSL or Ubuntu, change the URL and checksum at the top of `harness.ps1` and repeat a real installation.

| Alternative | Why not |
|---|---|
| Mirrored networking | See above; and hostPorts were reachable neither from the LAN nor from Windows without a second listener |
| The user's own WSL account | See *An account of its own* |
| SYSTEM instead of an account | WSL refuses to run for it |
| Publishing a WSL image of our own | About a gigabyte to host, sign and rebuild for every fix |

## Out of scope

Access from outside the LAN, arm64, and more than one node.
