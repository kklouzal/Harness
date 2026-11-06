# SSH hosts and per-binding tools — Implementation Specification

**Purpose:** Let each account register the SSH hosts its agents may reach (Devices → SSH), with keys Harness holds, and give agents one `ssh` tool that lists those hosts and runs a command on one or many of them. Separately, give Administrators a per-binding **Tools** section to switch individual tools off for a Cloak channel binding.

**Status:** Owner decisions of 2026-11-06 (section 1.1). Ledger: `review/ssh-20261106/ledger.md`.

**Normative language:** MUST is required; SHOULD is a default that changes only for a recorded reason.

## 1. Scope

### 1.1 Owner decisions

| ID | Decision |
|---|---|
| OD1 | The agent never handles keys or SSH options. It sees an inventory (names, addresses, users, platforms, tags, notes) and asks Harness to run a command on named hosts, tags or all. |
| OD2 | A dedicated `ssh` tool, not SSH hosts as exec nodes: fleets ("all the mikrotiks") need one call with per-host results, network appliances have no POSIX shell or files, and the tool works whatever node the conversation uses. |
| OD3 | The `ssh` tool is available to Cloak channel bindings like any other tool. |
| OD4 | Each channel binding gets an Administrator-only **Tools** section: every tool listed with a checkbox, all on by default. Harness stores the tools switched off, so tools added later start on. |
| OD5 | SSH connections leave from the owner's execution Pod, so the cluster's network policy (namespace policy plus the account's allowlist) bounds reach exactly as it bounds `exec`. The private key never enters the Pod: Harness runs the SSH protocol and the Pod relays only the encrypted TCP stream. |

### 1.2 Out of scope

Password authentication, agent forwarding, port forwarding, PTY/interactive sessions, background SSH jobs, file transfer (a later `copy` action over SFTP), jump hosts, SSH certificates, hardware keys, SSH hosts as exec nodes, and `git` over SSH from the workspace.

## 2. Components

```text
model ──ssh tool──▶ RunWorker ──▶ SshService (server)
                                   │  SSH.NET client, key decrypted in memory, pinned host key
                                   ▼
                     SshProxyRelay: SOCKS5 on 127.0.0.1:<ephemeral>, one-time ticket per connection
                                   │  HTTP/1.1 Upgrade on the owner's control socket
                                   ▼
          owner Pod sidecar: GET /v1/tcp-relay ── TCP connect (Pod DNS + Cilium policy) ──▶ host:22
```

- **SSH.NET 2026.0.0** (MIT): maintained, targets `net10.0`, ed25519/ECDSA/RSA (rsa-sha2) keys and host keys, curve25519/ML-KEM key exchange. It connects only through its own TCP socket or a SOCKS4/5/HTTP proxy, so the relay is presented as a loopback SOCKS5 proxy. The sidecar image runs the same assembly and gains the dependency without using it.
- **Loopback relay.** One listener per server process, bound to `127.0.0.1` on an ephemeral port, started on first use. A connection MUST authenticate with SOCKS5 username/password, where the username is a ticket ID and the password 32 random bytes (base64url), compared in constant time. A ticket is single-use, expires 30 s after issue, and is bound to one owner runtime, host and port; the CONNECT destination MUST equal the ticket's. The relay never resolves names itself.
- **Sidecar route.** `GET /v1/tcp-relay?host=&port=&connectTimeoutMs=` with `Connection: Upgrade`, `Upgrade: harness-tcp-relay`, under the existing bearer-token middleware. The sidecar validates the host (a DNS name of at most 253 characters or an IP literal) and port, resolves through the Pod's resolver, connects within the timeout (at most 30 s), and only then answers `101` and pumps bytes both ways until either side closes. A failure answers `502` with `{code, message}`, where `code` is `dns_failed`, `refused`, `timed_out`, `unreachable` or `invalid_target`; above 32 open relays it answers `503` `overload`. `ExecRuntimeClient.ControlProtocolVersion` becomes 4, so a Pod on an older image fails its identity check instead of returning 404s.
- **Lease.** The tool uses the run's retained runtime lease, like `exec`, so the Pod stays up while the run is active. The Devices **Test** action takes a lease of the new purpose `OwnerRuntimePurpose.Ssh` for its duration. Without owner Pods (Compose), SSH reports `execution_unsupported`.

## 3. Records

Both tables are private owner tables under row-level security (`RowLevelSecurity.OwnerColumnTables`). `DatabaseInitializer.SchemaVersion` becomes 3.

```sql
ssh_keys(id uuid PK, owner_user_id uuid NOT NULL REFERENCES users ON DELETE CASCADE,
  name text NOT NULL,                         -- 1-64 characters, unique per owner (case-insensitive)
  algorithm text NOT NULL,                    -- ssh-ed25519 | ssh-rsa | ecdsa-sha2-nistp256/384/521
  public_key text NOT NULL,                   -- "<type> <base64>", no comment
  fingerprint text NOT NULL,                  -- SHA256:<base64, no padding>
  private_key bytea NOT NULL,                 -- CredentialProtector, AD "harness:ssh-key:v1:<id>"
  origin text NOT NULL,                       -- generated | imported
  created_at timestamptz NOT NULL, UNIQUE(id, owner_user_id))

ssh_hosts(id uuid PK, owner_user_id uuid NOT NULL REFERENCES users ON DELETE CASCADE,
  name text NOT NULL,                         -- ^[a-z0-9][a-z0-9._-]{0,62}$, unique per owner
  address text NOT NULL, port integer NOT NULL DEFAULT 22, username text NOT NULL,
  key_id uuid NOT NULL, FOREIGN KEY (key_id, owner_user_id) REFERENCES ssh_keys(id, owner_user_id) ON DELETE RESTRICT,
  platform text NOT NULL,                     -- linux | routeros | windows | other
  tags text[] NOT NULL DEFAULT '{}',          -- each ^[a-z0-9][a-z0-9._-]{0,31}$, at most 16
  notes text NOT NULL DEFAULT '',             -- at most 2,000 characters, shown to the agent
  enabled boolean NOT NULL DEFAULT true,
  host_key_algorithm text, host_key bytea, host_key_fingerprint text, pinned_at timestamptz,
  mismatch_fingerprint text, mismatch_at timestamptz,   -- last different key seen by a call
  last_status text, last_checked_at timestamptz,
  revision bigint NOT NULL DEFAULT 1, created_at, updated_at, UNIQUE(id, owner_user_id))
```

The stored private key is the encrypted UTF-8 JSON `{"pem": "...", "passphrase": null | "..."}`, which SSH.NET's `PrivateKeyFile` reads. Generated keys are PKCS#8 PEM (Ed25519, the default) or PKCS#1 PEM (RSA 3072, for appliances that predate Ed25519, such as RouterOS before 7.12). Imported keys are any format SSH.NET reads, validated and fingerprinted on import. Their passphrase is kept encrypted with them, and an encrypted key without its passphrase is refused. Private keys are never returned, logged or sent to the sidecar.

Limits: 64 keys and 256 hosts per owner, enforced under a `FOR NO KEY UPDATE` lock on the owner's `users` row. Deleting a key that hosts use answers `409 key_in_use` with their names. Changing a host's address or port clears its pin; changing user, key, platform, tags, notes or enabled keeps it.

## 4. Pinning and the Test action

`POST /api/devices/ssh/hosts/{id}/test` with an optional `acceptFingerprint`:

1. Harness connects through the Pod and reads the host key.
2. If the host is unpinned or the key differs from the pin, and `acceptFingerprint` does not equal the observed fingerprint, Harness disconnects before authenticating. It returns `{hostKey: {algorithm, fingerprint}, pinned, matches: false}`, and the page asks the person to compare the fingerprint with the host's own (`ssh-keygen -lf`, or `/ip ssh print` on RouterOS).
3. With a matching `acceptFingerprint`, it pins the key in the same transaction that reads the host's revision. It then authenticates and reports `auth: ok | refused`. A refusal shows the public key line to install.

Calls connect with `HostKeyAlgorithms` restricted to the pinned key's family, so a library preference change cannot present a different key. A call that sees another key fails with `host_key_changed` and records `mismatch_fingerprint`/`mismatch_at`, which the page shows. Nothing ever re-pins automatically.

## 5. The `ssh` tool

Present in a run's catalog when the owner has at least one enabled host and the binding has not switched it off. It is evaluated at the same points as the node tools, so the catalog changes only at owner events. It is placed after the device tools and before MCP tools, and children receive it.

Arguments (action-specific fields only; any other field is refused, naming the accepted ones):

| Field | Actions | Meaning |
|---|---|---|
| `action` | all | `list` or `run` |
| `match` | list | optional: a host name, `tag:<tag>`, hostname or IP |
| `targets` | run | 1–64 strings: host names, `tag:<tag>`, `all`, or an exact registered address |
| `command` | run | 1–16,384 characters, sent unchanged to the host's login shell (RouterOS CLI on RouterOS) |
| `timeout_seconds` | run | per host, integer 1–900, default 60 |

**Target resolution** happens before anything connects. An address resolves only when exactly one host has it, with a `note`. An unknown or ambiguous target refuses the whole call with `executed: false`, listing candidates. Duplicates collapse, and the set is bounded at 64 hosts. A disabled or unpinned host appears in the results as `unavailable`, with its reason and `executed: false`.

**Execution.** At most 8 hosts at a time per call, and 16 open sessions per owner across calls. Each host: connect (15 s, covering relay, key exchange and authentication), one exec channel with no PTY, read stdout and stderr concurrently until exit or timeout, then disconnect. Nothing is retried. Cancelling the run closes every session.

**Results** (at most 64 KiB in all, split evenly across hosts with at least 2 KiB each; within a host three quarters go to stdout; truncation keeps the head and tail with a marker and reports total bytes):

```json
{"summary":{"total":2,"ok":1,"failed":1},
 "results":[
  {"host":"mikrotik-core","target":"admin@172.16.8.1:22","status":"ok","executed":true,"exit_code":0,
   "stdout":"...","stderr":"","duration_ms":812},
  {"host":"mikrotik-shed","target":"admin@172.16.9.4:22","status":"unreachable","executed":false,"retryable":true,
   "error":"Could not connect to 172.16.9.4:22 from the execution environment (timed out). Nothing was run. Tell the user, or try again later."}]}
```

`status` is one of:

| Status | `executed` | Meaning |
|---|---|---|
| `ok` | `true` | The command ran; `exit_code` or `exit_signal` reports how it ended |
| `timed_out` | `true` | The command started and did not finish in time; the channel was closed, and the process may continue on the host |
| `unavailable` | `false` | The host is disabled or not pinned |
| `unreachable` | `false` | DNS, refused, timed out or no route, from the Pod. Cilium drops a denied address silently, so a timeout says it may also mean the account's network allowlist does not include the address |
| `host_key_changed` | `false` | |
| `auth_refused` | `false` | The error names the key and says to install its public key |
| `ssh_failed` | `false` | Protocol or negotiation failure, or an unexpected Harness failure for this host (which never fails the whole call); `"unknown"` when that happened after the command was sent |
| `execution_unavailable` | `false` | No Pod: capacity, an inactive account or no owner runtimes |
| `connection_lost` | `"unknown"` | The connection dropped after the command was sent |
| `cancelled` | `"unknown"` | Cancelled after the command was sent |

**`list`** returns at most 100 hosts: name, target, platform, tags, notes (cut to 500 characters), state (`ready`, `not_pinned` or `disabled`), last status and time, plus tag counts and `truncated`. It never connects and never starts a Pod.

**Policy.** The tool passes the dispatch chain like every tool. Plan mode refuses `run` and allows `list`. `tool` deny rules apply. The new binding-tools policy (section 7) applies.

**Inventory frame.** `[Harness SSH hosts]` is a runtime frame recorded at the run's durable input when the run has the tool. Like `[Harness nodes]`, it is recorded only when its content changed in the context window, in its own table `ssh_frames` (frame kind 5). It lists up to 40 hosts as `- name: user@address:port, platform, tags a/b (not pinned|disabled)`; above that it gives counts per tag and says to use `list`. Notes are left out, so the frame stays small; `list` returns them.

## 6. Devices page

The rail gains an **SSH** group: **SSH keys**, one row per host, and **Add SSH host**. Routes, owner-scoped with `404` for another owner's IDs:

| Route | Body | Result |
|---|---|---|
| `GET /api/devices/ssh` | — | `{available, unavailableReason, keys[], hosts[]}` |
| `POST /api/devices/ssh/keys` | `{name, generate: {algorithm: "ed25519"\|"rsa"}}` or `{name, import: {privateKey, passphrase?}}` | key |
| `PATCH /api/devices/ssh/keys/{id}` | `{name}` | key |
| `DELETE /api/devices/ssh/keys/{id}` | — | `204`, or `409 key_in_use` |
| `POST /api/devices/ssh/hosts` | host fields | host |
| `PUT /api/devices/ssh/hosts/{id}` | host fields, `expectedRevision` | host, or `409 revision_conflict` |
| `DELETE /api/devices/ssh/hosts/{id}` | — | `204` |
| `POST /api/devices/ssh/hosts/{id}/test` | `{acceptFingerprint?}` | section 4 |

`available` is false while the credential key cannot be loaded (`credential_storage_unavailable`) or the deployment has no owner Pods. A key response carries `id`, `name`, `algorithm`, `publicKey`, `fingerprint`, `origin`, `createdAt` and the names of the hosts using it. The page offers the public key with platform-specific install steps (`~/.ssh/authorized_keys` with `restrict`; RouterOS `/user ssh-keys import`). Key and host lifecycle events are recorded as `ssh.*` account audit events, carrying identifiers only.

## 7. Per-binding tools

- `channel_bindings.disabled_tools text[] NOT NULL DEFAULT '{}'`: at most 128 names, each a known built-in tool name when written. Unknown stored names are ignored when read.
- `runs.disabled_tools text[]` is snapshotted at claim with `COALESCE`, like `node_scope`, by `harness_run_disabled_tools`:
  - a subagent child takes its parent run's snapshot;
  - a bound conversation, or a sub-conversation of one, takes its binding's set;
  - everything else gets `'{}'`.
- The catalog (`ConversationToolCatalog.RefreshAsync`/`ResolveAsync` and compaction maintenance) removes those tools, and the compaction publication fingerprint includes the set.
- The dispatch chain gains `channel_tools`, after `project_storage`. It refuses a call to a switched-off tool, because name resolution falls back to every known tool: `{"status":"refused","policy":"channel_tools","error":"<tool> is switched off for this channel by an Administrator."}`.
- `GET /api/channel-bindings/tools` (Administrator) lists each tool with its group and a short label, from one server table that a test keeps equal to the known tools. The binding editor renders grouped checkboxes inside the existing form and save, which carries `disabledTools` with the binding revision.
- MCP tools are not in this list; the binding conversation's MCP selection already controls them.

## 8. Verification

- Unit tests: argument parsing and refusals, target resolution, the result budget, key generation and import round-trips (fingerprints equal `ssh-keygen -lf`), the relay's ticket authentication and single use, tool advertisement within 2,560 bytes, and the tool-label table equal to the known tools.
- Integration tests: an unprivileged OpenSSH `sshd` on a loopback port, driven through the real relay and a real sidecar `/v1/tcp-relay` host. They cover pinning, a mismatch, auth refused, exit codes, signals, timeouts, truncation, cancellation and fleet concurrency.
- PostgreSQL tests:
  - store CRUD, limits and key-in-use;
  - row-level security between two owners;
  - binding `disabled_tools` validation, snapshot, child inheritance, catalog removal and dispatch refusal.
- Web: decoders and views with unit and browser scripts, and the binding Tools section.
- Production: one real host through the deployed Pod.
