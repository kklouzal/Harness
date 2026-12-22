# Remote project storage

A coding project lives on the workspace disk by default. A project can instead live on a remote
**NFS** or **SMB** share that the user defines per project, within a root an Administrator approved
for that account ([Approved roots](#approved-roots); GAP report section 4.8): the whole
project then lives there, including `repo.git`, worktrees, plans, caches and per-worktree
dependency directories. This guide is the contract for that storage: the layout, the privileged
storage-mount helper, the server-side service the projects store uses, the failure contract with
its measured bounds, and the known differences of shares.

## Layout: the share is the project directory

The share is mounted **directly at the project directory**,
`<workspace root>/users/<owner-id>/projects/<project-id>` (host `/srv/harness/workspaces/users/<owner>/projects/<id>`, server
`Workspaces:RootPath/users/<owner>/projects/<id>`, that owner's execution container `/workspaces/projects/<id>`).

This is a recorded deviation from the report's wording (`/srv/harness/workspaces/remote/<project-id>`).
Mounting at `remote/<id>` would need a second layout everywhere a project path is derived, and
symbolic links cannot bridge the two (the launcher, `openat2` and the execution container refuse links). With
the share at the project path:

- `ExecutionRootLayout`, the execution container's root descriptors, the launcher's realpath prefix check
  (`/workspaces/projects/<descriptor's project>/`) and Landlock rules are unchanged: a remote
  worktree has exactly the paths of a local one. Landlock was verified on both share types
  (below).
- `openat2` with `RESOLVE_NO_XDEV` is applied only to agent-controlled components *inside* an
  execution root; the fixed layout components (`projects`, `<id>`, `worktrees`, `<c>`) are opened
  without it, so the mount point at `<id>` is crossed by the layout walk and never by a relative
  tool path. A share that itself contains nested exports (NFS `crossmnt`) would make those
  subdirectories refuse tool access with `EXDEV`; export a single filesystem.
- **No silent fallback.** The unmounted mount point is root-owned mode `0000`. While a share is
  absent (offline, detached, after a node reboot before remount), the server and the execution container (uid 1654)
  get `EACCES` at the project path instead of writing a local tree that would split the history.
  The helper refuses to mount over a project directory that already has local content.
- Renames between the share and local storage fail with `EXDEV`; temporary files must be created
  on the mount they are published into. The file tools and `node_copy` stage in
  `projects/<id>/worktrees/.harness-staging`, which is on the share
  ([file publication](execution.md#output-and-file-operations)), and retired attachment copies are
  quarantined in `projects/<id>/worktrees/.harness-retirements` beside it
  ([retiring staged copies](media.md#retiring-staged-copies)); the other stores write beside
  their target.
- **Workspace layout.** `mount.nfs`, `mount.cifs` and `umount` resolve the target by path, as
  root, in a separate process, so no directory on that path may be one the workspace user could
  rename or replace by a symbolic link between the helper's checks and the mount (that would mount
  a share over a directory of the helper's root filesystem). The workspace root, `users`, each
  owner's directory and that owner's `projects` are therefore `root:1654` mode `1770`: uid 1654 still
  creates and removes its own entries (agent workspaces, local projects), but the sticky bit stops it
  from renaming or removing anything root owns. The helper sets the workspace root and `users` on its
  open descriptors at start (the server's init container sets the same on the workspace root), and an
  owner's directory and `projects` whenever an operation for that owner finds them not yet secured (the
  owner Pod's initializer secures the same); every mount or unmount re-checks the whole chain and refuses with `workspace_unsafe` (503)
  otherwise, as it does when the backing marker `.harness-backing` is missing. Mount points are root-owned directories the helper created:
  an empty project directory it did not prepare (for example one uid 1654 created) is removed and
  created again instead of adopted, and ownership and mode are set on an open descriptor, never
  through a path.

## Components

| Component | Where | Role |
|---|---|---|
| Storage-mount helper (`src/Harness.StorageHelper`) | DaemonSet `harness-storage/harness-storage-helper` on the storage node | The only privileged component. Validates requests, runs `mount.nfs`/`mount.cifs`/`umount`/`statfs` probes in bounded child processes. |
| Validation contract (`src/Harness.StorageContracts`) | server and helper | One grammar and wire contract, enforced in both. |
| `ProjectStorage` (`src/Harness.Server/ProjectStorage.cs`) | server | Cached per-project availability, mount/unmount, compatibility, the stall watchdog (`ProjectStorageMonitor`). |
| `StorageHelperClient` | server | Typed client for the helper's Unix-socket protocol. |
| `ProjectStorageCredentialStore` | server | Write-only SMB credentials in a server-only volume. |

### Why a separate .NET helper

The helper needs an authenticated HTTP/JSON API, strict validation and bounded child processes.
.NET reuses the exec runtime's proven pattern (Kestrel on a Unix socket, bearer token compared in
constant time) and shares the validation code with the server, so there is one grammar. A C helper
would need a hand-written HTTP/JSON parser running as root. It is a separate assembly and image so
that only this small project, not the Harness server, runs privileged.

### Why privileged, host network, and its own namespace

- Kubernetes admits `mountPropagation: Bidirectional` only for privileged containers. A mount
  made in the helper must propagate to the host and from there into the server Pod, so
  Bidirectional is required. Measured locally: `CAP_SYS_ADMIN` alone is refused by the default
  AppArmor profile (`mount.nfs: access denied`); it mounts only with AppArmor unconfined, which is
  equivalent in privilege and still not admissible with Bidirectional.
- NFS and CIFS bind their transport to the network namespace of the mounting process. Measured:
  a share mounted from a container's own network namespace stopped working when that container
  exited (reads hung, `statfs` failed with `ENETUNREACH`). The helper therefore uses
  `hostNetwork: true` and `dnsPolicy: Default` (share hostnames resolve through the node's
  resolver); mounts survive helper restarts.
- The namespace `harness-storage` carries `pod-security.kubernetes.io/enforce: privileged`, so the
  `harness` namespace never has to admit privileged Pods.
- The helper has no network listener, no Service, no Kubernetes API token and no RBAC. It
  listens on `/run/harness-storage/helper.sock` (host directory shared with the server Pod only),
  directory `0750 root:1654`, socket `0660 root:1654`. At every start it writes a fresh 256-bit token
  to `/run/harness-storage/token` (`0640 root:1654`); the server re-reads it after a 401. Owner Pods
  mount neither.
- Mount options always include `nosuid,nodev`, so share content cannot carry privilege or devices.
  `noexec` is not set: agents build and run programs in their worktrees.

## Helper protocol

HTTP/1.1 + JSON (camelCase) over the socket; every request needs `Authorization: Bearer <token>`.
Requests are at most 16 KiB; unknown or duplicate JSON members are refused.

| Route | Result |
|---|---|
| `GET /v1/health` | `{protocolVersion: 2, status}` |
| `GET /v1/mounts` | every project mount in the helper's mount table, with its owner (no probes) |
| `GET /v1/owners/{owner}/mounts/{id}?probe=true` | `{projectId, mounted, fileSystemType, source, responsive, probeMilliseconds, detail}` |
| `POST /v1/owners/{owner}/mounts/{id}` `{settings, credential}` | mounts (idempotent for the same source), probes, returns the status |
| `POST /v1/owners/{owner}/mounts/{id}/compatibility` | the git compatibility report |
| `DELETE /v1/owners/{owner}/mounts/{id}?force=&removeMountPoint=` | `{projectId, wasMounted, forced, mountPointRemoved, detail}` |
| `POST /v1/owners/{owner}/retire` | `{ownerId, mountPointsRemoved}`: a purged account's root-owned skeleton removed by `rmdir` alone, refused while anything is mounted beneath it |

`{owner}` and `{id}` must be canonical lowercase UUIDs; the target path is computed from them and never
taken from a request. Errors are `{error, message, field?}` with codes `invalid_request` (400),
`mount_conflict` / `not_mounted` (409), `mount_failed` / `unmount_failed` / `probe_failed` (502),
`operation_blocked` / `workspace_unsafe` (503) and `operation_timeout` (504).

Mount state comes only from `/proc/self/mountinfo`, which never touches a share. Everything that
does touch a share runs in a child process with a deadline and is killed with SIGKILL (NFS and
CIFS waits are killable): mount 30 s, unmount 10 s per step, `statfs` probe 5 s, compatibility
probe 30 s. A child that survives SIGKILL fences its project (`operation_blocked`) until it exits,
so a stalled share cannot accumulate children. One mount, unmount or compatibility probe per project runs at a
time, and one `statfs` probe; a probe never queues behind a mount (a second one is answered as still running).
One force-detach attempt can run beside a blocked child to release its mount. Further attempts
return `operation_blocked` until it exits. The helper reconciles a failed or cancelled fresh mount
before releasing its project gate and reports any rollback failure.

- **Mount**: `mount.nfs <source> <target> -n -o <options>` or `mount.cifs ... -o <options>,credentials=<file>`,
  argv only, no shell. The result must be exactly one mount of the expected type at the target,
  otherwise it is detached and reported.
- **Unmount**: `umount -i -c <target>` (no helper programs, no path canonicalisation); if busy or
  blocked, `umount -i -c -f -l` (`MNT_FORCE|MNT_DETACH`). The detach takes effect at once; the
  umount child may block in superblock teardown on a silent server and is then killed, which does
  not undo the detach, so success is judged from the mount table.
- **Probe**: `stat --file-system` (statfs always asks the server; `stat` could be answered by the
  attribute cache).
- **Git compatibility probe**: runs as uid 1654 in the helper's mount namespace, where every owner's
  tree is visible, against a server the User controls, which can answer any name with a link or a
  referral. So it does nothing by path: every file is opened with `openat2` beneath its own probe
  directory's descriptor (`RESOLVE_BENEATH|RESOLVE_NO_SYMLINKS|RESOLVE_NO_XDEV`), and every other
  call names a single entry of that directory, which the kernel never follows. Cleanup removes only
  the names the probe created, then the directory. It runs no git.
- **Emptiness checks** (an existing project directory before mounting, a mount point before
  removing it) list the entry through a no-follow descriptor, never by path.
- **SMB credentials** go only through a `credentials=` file: created exclusively with mode 0600 in
  a root-owned 0700 tmpfs directory, removed after the attempt whatever the outcome (removal
  failures are reported), or at the next start when the helper was killed during it. The password
  never appears in argv, the environment, the option string or the mount table.

## Settings and validation

`RemoteStorageSettings` (wire form): `kind` (`nfs` | `smb`), `server`, `export` (NFS) or `share` (SMB),
optional `subdirectory`, `options` (`name` or `name=value`). SMB additionally needs a stored
credential (`username`, `password`, optional `domain`). Every field uses a positive grammar:

| Field | Grammar |
|---|---|
| `server` | DNS hostname (labels of `[a-z0-9-]`, not all-numeric TLD, at most 253), dotted-quad IPv4 (no octal or short forms), or IPv6 literal (NFS only; no zone). Which addresses are allowed: [Server addresses](#server-addresses). |
| `export` | `/` or an absolute path of components `[A-Za-z0-9._~+-]` (no `.`/`..`, no empty components), at most 1024. |
| `share` | one name of `[A-Za-z0-9._$-]`, at most 80 (subfolders go in `subdirectory`). |
| `subdirectory` | relative path with the export's component grammar. |
| SMB `username` | 1–256 characters, no control characters, no `, % / \ =`, no surrounding spaces. |
| SMB `password` | 1–512 characters without line breaks or NUL (any punctuation is fine). |

Options (at most 16, no duplicates) and what Harness always sets:

| Kind | Allowed (values) | Always set / defaults |
|---|---|---|
| NFS | `vers` (3, 4.1, 4.2), `hard`, `timeo` (10–600), `retrans` (1–10), `proto` (tcp), `nconnect` (1–16) | `vers=4.2,hard,proto=tcp,timeo=100,retrans=3,retry=0,nosuid,nodev`; NFSv3 adds `nolock` |
| SMB | `vers` (3, 3.0, 3.02, 3.1.1, 3.11), `seal`, `mfsymlinks`, `uid`/`gid` (1654 only), `file_mode`/`dir_mode` (octal, owner rw / rwx), `cache` (strict, none, singleclient), `echo_interval` (5–120) | `vers=3.1.1,mfsymlinks,uid=1654,gid=1654,file_mode=0770,dir_mode=0770,cache=strict,echo_interval=15,nosuid,nodev,nodfs` |

`soft` NFS mounts are refused: soft timeouts can drop writes that git believes made. NFSv3 uses
`nolock` because the helper runs no `rpc.statd`: byte-range locks are then local to the storage node, so a
v3 export must not be shared with other writers. `echo_interval` is an addition to the report's SMB
list, because it is what bounds an in-flight SMB operation on a silent server (below). Kerberos
(`sec=krb5`), SMB guest access and SMB over IPv6 literals are not supported.

### Server addresses

The helper mounts as root on the node's host network, so a share address could otherwise reach the
node itself or networks a pod cannot reach. A share server is refused when an address is
loopback (`127.0.0.0/8`, `::1`), link-local (`169.254.0.0/16`, `fe80::/10`), unspecified
(`0.0.0.0/8`, `::`), multicast (`224.0.0.0/4`, `ff00::/8`) or the broadcast address (IPv4-mapped
IPv6 is judged by its IPv4 address), belongs to a cluster **node**, or is inside a configured network
deny list.

Node addresses are not hardcoded. The helper runs with host networking, so at every mount it reads
its own interface addresses and refuses them: a share can never name the node it is mounted on. Other
nodes' addresses, which this node's interfaces do not expose, can be listed with
`HARNESS_STORAGE_NODE_ADDRESSES` on the helper and `ProjectStorage:NodeAddresses` on the server (the
server runs in a Pod and cannot see node addresses, so it checks only this list for an early field
error; the helper is authoritative). Both are comma- or space-separated canonical IP addresses
(for example `10.0.0.11,10.0.0.12,10.0.0.13`), empty by default. A failure to read the helper's
own interfaces refuses that mount (nothing is mounted), since the share cannot then be checked against them.

The network deny list holds the cluster's pod network (kube-controller-manager `--cluster-cidr`) and
service network (kube-apiserver `--service-cluster-ip-range`). Without a setting it is `172.16.64.0/18` and
`10.96.0.0/12`, the networks of the [original multi-node site](../deploy/kubernetes/sites/home/README.md); a site sets its own
(`CLUSTER_NETWORKS` in its `site.env`). It is set as
`ProjectStorage:DeniedNetworks` on the server and `HARNESS_STORAGE_DENIED_NETWORKS` on the helper
(the same comma-separated CIDRs; `none` for no extra networks). RFC 1918 LAN addresses outside those
networks and the node addresses (a NAS) are allowed.

- **Literal addresses** are checked by the shared grammar, so the project form reports the `server`
  field before anything is created.
- **Hostnames** are resolved by the helper (the node's resolver, 5 s deadline) once per mount. Every
  resolved address must pass; one refused address refuses the name. The helper then mounts by the
  chosen address literal (IPv4 first; NFS may use IPv6 as `[addr]:/path`; SMB needs an IPv4
  address), so a DNS answer cannot change between the check and the mount. mountinfo and the
  project's storage view show that address. A share mounted by name before this rule is still
  recognised as the same mount.
- The helper is authoritative: the server's check only gives early field errors.

SMB requires the share's direct server address. The fixed `nodfs` option prevents the kernel from
following DFS referrals to a different server. Existing SMB mounts pick up the option on remount.
NFSv4 approvals require trusted export servers. The kernel can follow referrals after the initial
mount address passes validation, so enforce destination restrictions for those connections on the
host network when the export server is outside the operator's trust boundary.

## Approved roots

Every mount comes from the same node, so the share authorizes the machine, not the account: NFS with
AUTH_SYS trusts the node, and an SMB credential is only as private as the share's own ACLs. Without
approval any User could name another account's export and see its files in their execution
container (spec 12.3). So an Administrator assigns each account its **remote roots** in Settings →
Accounts (`PUT /api/admin/accounts/{id}/remote-roots`, audited, with fresh authentication), and a
User reads their own (`GET /api/account/remote-roots`), which the project form shows.

A root is a kind (`nfs` or `smb`), a server, an export or share, and a subdirectory prefix (empty for
all of it), canonicalized by the same grammar as project settings (`RemoteStorageValidation.Locate`).
They live in `account_remote_roots`, account metadata without private content, removed with the
account.

- **A project must be within one of its owner's roots**: the same kind and server, and for NFS its
  path (export and subdirectory joined: NFS names one path, however it is split) equal to or below
  the root's on a `/` boundary; for SMB the same share and a subdirectory equal to or below the
  root's. Compared exactly, so a differently cased path is refused rather than assumed equal.
- **Two accounts' roots never overlap**: the same kind and server with one path containing the
  other is refused (`409 remote_root_overlap`), compared without case since the server may ignore it.
  Assignments take one advisory lock, so two concurrent ones cannot both pass. A root may contain
  another root of the same account.
- **Server identity is the canonical name** (lowercase hostname, canonical address, an IPv4-mapped
  IPv6 literal read as IPv4), not a resolved address. The helper resolves a hostname at each mount
  in the node's network, so an address the server resolved at assignment would be another
  resolver's answer at another time. A project must name its server exactly as approved, so a User
  cannot reach a root through an alias; two names of one server (`nas.lan` and its address) are
  the Administrator's to keep apart, by approving each server under one name. The same goes for one
  directory exported both by NFS and SMB, or by two exports or shares: Harness cannot see a server's
  internal mapping, so overlap is judged per kind, export and share.

Where it is checked: project creation refuses a location outside the owner's roots in the transaction
that stores the row, which share-locks the account row against a concurrent assignment, so nothing
is mounted, probed or stored (`400`, field `server`, `export`, `share` or `subdirectory`). Every
mount checks again (`ProjectStorage`): creation, discarding an unfinished creation, a credential
change (refused before anything is saved) and the monitor's remounts. When a root is withdrawn,
the next monitor pass (one probe interval, 10 s by default) unmounts every project it no longer
covers without probing it, force-detaching a busy share as the stall path does; the unmount reaches
the owner's execution container through mount propagation. Such a project stays offline with that
reason, refuses all tree access, and is not mounted again until a root covers it; its files stay
on the share and deleting it works as for any offline project. A share mounted between the check
and a withdrawal that commits during the mount is unmounted by the same pass. Stored settings that
cannot be read cannot be judged, so such a project is treated the same way.

The upgrade that introduced approvals made each existing remote project's exact location an approved
root of its owner, once (`harness_schema_migrations` `2026-11-05-remote-roots-from-projects`), so
existing projects kept working. Schema version 4 no longer carries that step: every deployed database
had already taken it.

## Projects integration

The projects module stores `storage_kind` (`local`, `nfs`, `smb`), the non-secret settings
(`projects.storage_settings`) and the git compatibility report probed at creation
(`projects.storage_compatibility`); the SMB password lives only in the credential store. The API
is in [HTTP and event API](api.md#coding-projects) (`storage` on `POST /api/projects`,
`storageCredential` on `PUT`, `location` on `GET .../storage`).

**Creation** (`CodingService.CreateProjectAsync`): the settings are validated before anything is
created, and the row is inserted only within the owner's [approved roots](#approved-roots); then the
SMB credential is stored, the share is mounted (`EnsureMountedAsync`), the share directory must be
empty (Harness never adopts or overwrites existing files, and the probe never writes beside someone's
content), and git compatibility is probed as uid 1654 (an unsupported share refuses the creation with
the probe's reason). Only then does git run: `init --bare`, then the probed
`core.symlinks`/`core.filemode`/`core.ignorecase` are set in `repo.git/config`, which every
worktree shares. Import and clone work on a share as on local storage. The compatibility report
is recorded only after the emptiness check, and it is what proves the share's project entries are
Harness's own: a creation that fails after it, or never finishes (a restart during setup; the
coding maintenance pass discards it after an hour), removes exactly what the project layout
creates (`repo.git`, `worktrees`, `caches`; `ExecutionRootLayout.ProjectEntries`), mounting the share with the
stored credential first when needed, then unmounts, so a retry on the same share starts empty. When
the share cannot be reached for that, the project stays `creating` and the maintenance pass retries.
A creation refused before its report is recorded (a non-empty or incompatible share) leaves the
share exactly as it was.

**Storage is fixed at creation.** Moving a repository with its worktrees, caches and checkpoint
refs between storages is not done in place; `PUT` with a different `storage` is refused with
`storage_change_unsupported` (create a new project by import or clone, then delete the old one).
The SMB credential can be replaced while the project is within its owner's approved roots; an
offline project is remounted with it at once.

**Deletion** never walks a remote project directory (it is a mount point; `DeleteTree` would walk
into the share): with no conversations left, the share is unmounted (a failed unmount refuses the
deletion and deletes nothing), the rows are deleted and the credential removed. The repository and
everything else on the share stay there for the user. Deleting a project that is still `creating`
first removes what its creation put on the share, as above; if the share cannot be mounted, the
deletion still proceeds and that content stays (logged).

**One gate for every server-side access to a tree** (`IProjectTreeGate`, implemented by
`ProjectStorage`; local projects pass at once, a project's kind is cached because it never
changes; a remote project must be mounted and have answered a probe within two probe intervals,
otherwise one bounded helper probe decides):

| Path | Where the gate applies | Refusal |
|---|---|---|
| Run start, background jobs, command templates, attachments, job-log readers, channel ingress | `ExecutionRootResolver.ResolveAsync` for a worktree root | the run fails with the storage reason; APIs return `503 project_storage_offline` |
| Lazy worktree creation | `CodingService.EnsureWorktreeAsync` (before any directory check) | offline, not a worktree diagnostic |
| Tool calls (file tools, `exec`, git tools, media, deny-rule file reads) | `ProjectStorageToolPolicy`, first in the dispatch chain; `ask_user` stays | refused receipt naming the reason |
| Snapshots, turn commits, rewinds/redo, checkpoints, diffs, files (also `ref=worktree` reads), coding state, branch counts, default-branch rename, git tools, sync | `GitEngine.RunAsync` and its server-side reads (invariant guard, sync state, `GitEngine.RequireProjectTreeAsync` before working-tree reads) | `503` / diagnostic / tool error; the conversation list keeps its rows with unknown counts |
| Maintenance (pack, reconcile, retention, reclaim, measure) | `CodingMaintenance.RunOneAsync` | deferred 15 minutes, no failure diagnostic |
| Upstream fetch, push, clone, pull requests | `UpstreamGitRunner.OpenRepositoryAsync` | upstream code `storage_offline` (`503`) |

Language servers (Phase 4) must take a worktree root from the resolver, or call the gate, before
opening files of a project.

The monitor (`ProjectStorageMonitor`) lists ready remote projects from the projects store every
probe interval, remounts them after restarts and node reboots, and force-detaches a silent share.
A failure of one project (an unreadable credential, settings that no longer validate, a helper
refusal) makes that project offline with its reason and backoff, never the whole pass. Stored
settings that cannot be read do not fail the listing either: that project alone is reported offline
("stored storage settings could not be read") and is not mounted, and a share already mounted for it
is unmounted, since its location cannot be checked against the approved roots. A project
whose mount point is being removed (deletion, failed setup) is not remounted by a pass that listed
it earlier; if it still exists two minutes later (its deletion was refused), monitoring resumes.
Concurrent availability checks of one project share a single helper probe, and a probe the helper
reports as still running leaves the last known state in place.

## Failure contract

A project whose share is unreachable is **offline**: runs, rewinds and PR actions are refused with
the status reason, and there is no fallback to local storage. The server never touches a share to
decide this: the monitor asks the helper every `ProjectStorage:ProbeIntervalSeconds` (10 s), and the
helper's probe runs in a killable child.

`hard` NFS mounts never time out by themselves: `timeo`/`retrans` only decide when the kernel
retransmits and logs "not responding", so they cannot bound a stall. The bound comes from the
watchdog: a share that stays silent for `ProjectStorage:StallAbortSeconds` (30 s) is force-detached
(`MNT_FORCE|MNT_DETACH`), which aborts in-flight NFS requests with `EIO`, so blocked threads in the
server and processes in the owner's execution container fail clearly instead of hanging. The share is remounted
automatically when it answers again (with backoff from 10 s to 5 minutes for repeated failures); **Check now**
(`GET .../storage?refresh=true`) probes at once and, for a share that is not mounted, tries the mount at once instead
of at the end of that backoff. While Harness itself left the share unmounted, request-path probes keep the reason it
published (the mount error, the detach) instead of replacing it with "The share is not mounted."

Measured with `scripts/test-storage-helper` (disposable local containers on Linux 7.0: kernel
nfsd with NFS traffic silently dropped at the server, Samba frozen with `docker pause`). The
script drives the helper directly, issuing the forced detach the watchdog would; the watchdog's
timing decisions are covered by `ProjectStorageTests` with a manual clock.

| | NFS v4.2 | SMB 3.1.1 |
|---|---|---|
| Probe of the silent share (child killed at 5 s) | unresponsive after 4.2–5.5 s; the helper kept answering other requests | unresponsive after about 5 s |
| Forced detach of the silent share | 20–279 ms | 13–150 ms |
| Operations blocked in the share when it was detached (`cat`, `touch`, `statfs`) | all failed within 10 ms of the detach (`EIO`) | not aborted by the detach; the blocked read failed after 61.5, 61.6, 82.9 and 104.3 s in four runs, 61.3 s in a fifth (`echo_interval=15`; 186 s at the kernel default of 60 s) |
| New access to the project path after the detach | refused (`EACCES` at the guard) | refused |
| After the server returned | remounted; data written before the stall and the git repository (`git fsck --strict`) intact | — |

**Residual risk.** An operation already inside a kernel call on a silent share blocks its thread
until the watchdog detaches the share (NFS: at most about probe interval + probe timeout + stall
bound ≈ 45 s with the defaults) or until CIFS gives up on the server (four to seven echo intervals:
measured 61.5–104.3 s with the default `echo_interval=15`; the detach does not abort in-flight CIFS
requests, and a smaller `echo_interval`, minimum 5, shortens this). Each such operation holds one
thread or process for that long; new operations are refused as soon as the project is offline.
A freshly restarted NFSv4 server holds new opens for its grace period (90 s by default); a
compatibility probe or mount during that window can time out and is reported as such.
A process holding an open file on a detached share keeps a detached reference; its next operation
blocks again (killable) until the server answers or the process is killed. Server code must not
keep long-lived handles into a remote tree.

## Known differences on a share

- Hard links cannot cross from local storage to the share; per-project caches live on the share
  with the project, so pnpm and uv still link within it where the share supports hard links.
- The Linux NFS client accepts no `renameat2` flags: `RENAME_NOREPLACE` fails with `EINVAL`
  (SMB supports it). Server code that must not replace a name keeps that guarantee another way
  there: a new file is published by a hard link from its staging name (the server refuses it
  with `EEXIST` when the name exists) and the staging name is removed; a retired attachment copy
  is captured by a plain rename into its quarantine after that entry is observed absent, which
  holds because no sandbox writes the quarantine and only the capture's owner creates the entry.
  A share without hard links would refuse every new-file publication instead of replacing, so
  the compatibility probe tries both (a `RENAME_NOREPLACE` rename and a hard link in its probe
  directory) and refuses a share that supports neither when the project is created.
- SMB: `mfsymlinks` stores symbolic links as small files the client interprets; the fixed
  `file_mode` makes every file executable to the workspace user and chmod is ignored, so git uses
  `core.filemode=false`; Samba and Windows shares are case-insensitive by default
  (`core.ignorecase=true`).
- Locking: git's `O_EXCL` lock files and atomic rename work on both (probed per project).
  NFSv3 byte-range locks are node-local (`nolock`). .NET `FileStream`s opened by path take an
  advisory `flock` to emulate `FileShare`, which NFSv4 turns into a LOCK request; a recently
  restarted server holds those for its lock grace period (measured 57 s). Server code reading a
  remote tree should use the handle-based `WorkspaceFileSystem` opens (no `flock`); the
  compatibility probe sets `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` because git takes no such locks.
- Language-server file watching was not verified on shares by this slice; inotify reports only
  changes made through this client, never changes made directly on the server.

## Verification

- `RemoteStorageValidationTests` (every field and injection attempt), `StorageHelperTests`
  (mount table, credential file lifecycle, mount/unmount orchestration with exact argv, blocked
  children, real bounded child processes, a stalled-probe seam, the git probe on tmpfs and the
  checkout's filesystem, protocol round trips over a Unix socket with token rotation),
  `ProjectStorageTests` (online/offline, stall watchdog, remount backoff, credential store) and
  `DeploymentConfigurationTests` (manifest contract).
- `scripts/test-storage-helper` mounts real NFS (v4.2, v3, subdirectory) and SMB (with a password
  containing `, = space ; $()`) shares in disposable containers, runs git and the Landlock
  launcher on them as uid 1654, restarts the helper, stalls both servers and checks the failure
  contract. It needs root, Docker, curl and jq and touches no cluster or existing volume:

  ```bash
  sudo docker build -f src/Harness.StorageHelper/Dockerfile -t harness-storage-helper:local .
  sudo env HARNESS_TEST_STORAGE_HELPER_IMAGE=harness-storage-helper:local \
    HARNESS_TEST_EXEC_IMAGE=harness-exec-runtime:<tag> scripts/test-storage-helper
  ```

Rollout steps are in the [Kubernetes runbook](../deploy/kubernetes/sites/home/README.md#remote-project-storage).
