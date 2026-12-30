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

`deploy/windows/harness.ps1` puts the same single machine inside Windows 11 Pro, Enterprise or Education: a Hyper-V virtual machine with Ubuntu 24.04, in which the unchanged Linux installer runs over SSH. The script owns only what Windows has to do: the checks, the virtual machine, its network, its address and the copies of the backups. The guide is [Installing on Windows](../install-windows.md).

**Status.** The guest side ran from start to finish under QEMU/KVM, with the Hyper-V commands replaced by QEMU ones. Hyper-V itself, the external switch and the start with Windows have not been tried on a Windows computer.

**Disk image.** The official cloud image (qcow2), from a dated release directory that Ubuntu keeps, is downloaded, checked against a pinned SHA-256 and unpacked by PowerShell itself: version 3, zlib, no backing file, anything else is refused. The unpacked disk has a pinned checksum too. A 512-byte VHD footer makes it a fixed VHD, which `Convert-VHD` and `Resize-VHD` turn into a growing VHDX. What was not chosen:

| Alternative | Why not |
|---|---|
| Publishing a disk image of our own | About 600 MB to host, sign and rebuild for every Ubuntu fix |
| Ubuntu's Azure VHD | Larger to download, 30 GiB unpacked, and set up for Azure (its kernel and agent) |
| Ubuntu's OVA or VMDK | `Convert-VHD` does not read them |
| qemu-img, or WSL | More software to install |

To move to a newer image: take a newer dated directory under `https://cloud-images.ubuntu.com/releases/noble/`, check the signature of its `SHA256SUMS`, and set `$ImageUrl`, `$ImageBytes` and `$ImageSha256`. For `$DiskSha256`, use `qemu-img convert -O raw <image> disk.raw && sha256sum disk.raw`. A newer image is optional, because the first start installs all updates.

**First start.** The script writes a small ISO 9660 disc named `CIDATA` with cloud-init's files. It is ejected and deleted afterwards, because it carries the machine's SSH host key. A systemd service in the guest updates Ubuntu, installs `linux-cloud-tools-virtual` (which reports the address to Windows and has to match the running kernel), restarts if needed, and then switches cloud-init off. That last file is also the sign that the first start is done, so an interruption at any point is continued by running `install` again.

**Access.** Both SSH keys, the user's and the guest's host key, are made on the Windows computer; the host key is known before the first connection. There is no password. `vm` and `backups` under `C:\Program Files\Harness` are open to Administrators and SYSTEM only. Secure Boot is on, with Microsoft's UEFI certificate authority.

**Address.** The guest is on the LAN through an external switch, because phones and other computers must reach it. Its MAC address is derived from the Windows installation, so a DHCP reservation survives a reinstall. Wired adapters are chosen on their own; Wi-Fi only by name.

## Out of scope

Access from outside the LAN, arm64, and more than one node.
