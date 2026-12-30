# SSH hosts

An account can register the SSH hosts its agents may reach on **Devices → SSH**: Linux servers, network appliances such as MikroTik routers, NAS boxes and Windows machines with OpenSSH. Agents then use one tool, `ssh`. With it they list those hosts, or run one command on named hosts, a tag or all of them, and they get one result per host. Agents never see a private key, an SSH option or a host-key prompt. The design and its decisions are in [the implementation specification](design/ssh-implementation.md).

## What the person sets up

**Keys.** Harness generates the key; Ed25519 is the default. RSA 3072 is offered for appliances that predate Ed25519, such as RouterOS before 7.12. An existing private key can be imported instead, in OpenSSH, PEM, PKCS#8 or PuTTY format, with its passphrase. The exception is Ed25519 in PKCS#8: the library Harness uses (SSH.NET 2026.0.1) derives the wrong key from that format, so the import is refused. Convert it first with `ssh-keygen -p -f <file>`.

How Harness handles key material:

- Private keys are encrypted with the [credential key](configuration.md#credential-key), bound to the key's ID. They are never returned, logged or sent to the execution container.
- The page shows each key's public line and fingerprint, and how to install it:
  - Linux: `~/.ssh/authorized_keys`, ideally with a `restrict` prefix;
  - RouterOS: `/user ssh-keys import`;
  - Windows OpenSSH: `administrators_authorized_keys`.
- A key that hosts use cannot be deleted until they have another key.

Without the credential key, which is the optional `harness-upstream-credential-key` Secret in Kubernetes, the page lists what exists but cannot create keys, and the reason is shown.

**Hosts.** Each host has these fields:

- A name, which is what the agent uses: lowercase letters, digits, `.`, `_` and `-`.
- An address and port.
- A user name.
- Its key.
- A platform: `linux`, `routeros`, `windows` or `other`.
- Up to 16 tags, such as `mikrotik`.
- Notes the agent can read, up to 2,000 characters.
- An enabled switch.

An account holds at most 64 keys and 256 hosts.

**Confirming the host key.** A host cannot be used until its host key is pinned:

1. **Test** connects from the account's execution environment and shows the key the host presents.
2. The person compares it with the host's own. On Linux that is `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`; on RouterOS it is `/ip ssh print`.
3. **Trust this key** pins exactly that fingerprint.
4. Harness then authenticates with the host's key and reports `ok` or `refused`. It runs no command.

Pinning rules:

- Changing a host's address or port clears its pin, because the identity being reached changed.
- Calls only accept the pinned key's algorithm family.
- A host that later presents a different key fails every call with `host_key_changed`. The Devices page shows the new fingerprint until the person accepts it with Test.
- Nothing re-pins automatically.

## What the agent gets

The `ssh` tool is in a run's catalog when the account has at least one enabled host, unless an Administrator switched it off for the channel binding ([per-binding tools](channels.md#tools-per-binding)). It is placed after the device tools, and subagents receive it too.

| Action | Fields | Result |
|---|---|---|
| `list` | optional `match`: a name, `tag:<tag>`, hostname or IP | Up to 100 hosts: `name`, `target` (`user@address:port`), `platform`, `tags`, `notes` (500 characters), `state` (`ready`, `not_pinned` or `disabled`), last status and time, plus tag counts. It never connects or starts a Pod. |
| `run` | `targets` (1–64: host names, `tag:<tag>`, `all`, or an exact registered address), `command` (up to 16,384 characters, sent unchanged to the host's login shell), `timeout_seconds` (1–900, default 60, per host) | `{summary {total, ok, failed}, notes?, results [...]}` |

Every target must resolve before anything connects:

- An address resolves only when exactly one host has it, and the result's `notes` say which host it was.
- An unknown or ambiguous target refuses the whole call with `executed: false` and suggestions.
- A disabled or unpinned host is reported as `unavailable`, not skipped.

A call that takes long can [move to the background](execution.md#moving-a-running-command-to-the-background), for a user's click or the agent's setting: it goes on, and the agent gets this result when it ends.

Hosts run up to 8 at a time per call, and an account can have at most 16 sessions open across calls. Each host gets one exec channel with no PTY, and its stdout and stderr are read together. The output budget is about 64 KiB shared across hosts, with at least 2 KiB each, so a call to more than about 30 hosts returns more; every result stays below the 1 MiB tool-result bound. Within a host's share, stdout gets three quarters, and long output keeps its head and tail with a marker and the total byte count. Nothing is retried.

| `status` | `executed` | Meaning |
|---|---|---|
| `ok` | `true` | The command ran; `exit_code` or `exit_signal` says how it ended |
| `timed_out` | `true` | It did not finish in time; the channel was closed, and the process may continue on the host |
| `unavailable` | `false` | Disabled, or the host key is not confirmed |
| `unreachable` | `false` | DNS failed, the connection was refused or timed out, or there is no route, from the execution environment. A silent timeout can also mean the account's network allowlist does not include the address |
| `host_key_changed` | `false` | The host presented another key; only the person can accept it |
| `auth_refused` | `false` | The host refused the key; the error names the key to install |
| `ssh_failed` | `false` | Protocol or negotiation failure, or an unexpected Harness failure, before the command was sent. An unexpected failure after sending reports `"unknown"` |
| `key_unavailable` | `false` | The stored key cannot be read (no credential key, or the key changed) |
| `execution_unavailable` | `false` | The account's execution environment could not start |
| `connection_lost`, `cancelled` | `"unknown"` | The connection ended after the command was sent |

The `[Harness SSH hosts]` runtime frame tells a model that has no memory of these hosts that they exist. It is recorded at the run's input when the run has the tool, and only when its content changed in the context window, as the [node list](execution.md#nodes) is.

- It lists up to 40 enabled hosts by name, target, platform and tags, and flags unconfirmed keys. Notes come from `list`.
- When more hosts exist, or the listing would exceed 6,000 characters, it gives counts per tag instead.

**Policy.**

- Plan mode refuses `run` and allows `list`.
- `tool` deny rules apply to `ssh`.
- `shell` and `path` rules do not, because the command runs on another system.
- A host runs commands with whatever authority its user has there. Restrict the account on the host (a dedicated user, `restrict`, `sudo` rules) when an agent should be able to do less.

## How the connection is made

```text
SshService (server: key, pin) ── SSH.NET ── SOCKS5 on 127.0.0.1 (one-time ticket)
   ── HTTP/1.1 Upgrade on the owner's control socket ──▶ execution container GET /v1/tcp-relay ── TCP ──▶ host:port
```

The TCP connection leaves from the account's execution Pod, so the cluster's network policy decides what SSH can reach: the namespace policy plus the Administrator's [per-account allowlist](api.md#platform-and-settings), exactly as for `exec`. The Pod sees only encrypted bytes.

SSH.NET accepts no custom transport, only a proxy, so the server presents the relay as a loopback SOCKS5 proxy. Each connection must present a single-use ticket, which is a random user and a 32-byte password compared in constant time. The ticket expires after 30 seconds and is bound to one runtime, host and port, and a CONNECT to any other destination is refused. The execution container route resolves the name through the Pod's resolver. It connects within the requested deadline (at most 30 seconds), and only then answers `101` and copies bytes. It allows at most 32 open relays. `ExecRuntimeClient.ControlProtocolVersion` is 4 for this route.

A run's tool calls use the run's retained execution lease, as `exec` does. Test takes its own lease. Deployments without owner Pods (Compose) report SSH unavailable.

**Measured cost** (loopback sshd, Release build):

- The relay adds about 1.2 ms per connection at p50 (2 ms at p90) to a connect, `true` and close cycle of about 26 ms.
- Bulk stdout drops from about 337 to about 286 MiB/s.
- The cost is per SSH round trip through two local copies.

## Records

`ssh_keys` and `ssh_hosts` are private owner tables under row-level security, and a host's key must be its owner's own. `ssh_frames` holds the inventory frame. A host's `last_status`, `last_checked_at` and `mismatch_*` columns are observations, which change no revision. Key and host creation, deletion and pinning are `ssh.*` account audit events carrying identifiers only. The routes are in [the API](api.md#ssh-hosts).

## Verification

| Test class | Covers |
|---|---|
| `SshKeysTests` | Generated keys and fingerprints against `ssh-keygen`, encrypted imports, refusals, the capture budget |
| `SshToolTests` | Arguments, target resolution, listing, the frame and its bound, the binding tool catalog, the dispatch refusal |
| `SshIntegrationTests` | A real unprivileged OpenSSH server through the real relay and execution container's route: exit codes, signals, stderr, a changed host key, auth refused, refused and unresolvable targets, timeouts, cancellation, an unexpected per-host failure, head and tail truncation, RSA host keys, ticket misuse, a wrong destination, a wrong control token |
| `SshPostgreSqlTests` | Store rules and isolation between owners under the restricted role, and the Devices API end to end with Test and pinning |
| `RunWorkerPostgreSqlTests` (`Ssh…`, `SwitchedOff…`, `ASubagentChild…`) | The run loop against a real sshd: catalog placement, the frame, fleet results, a changed host key recorded, switched-off tools, subagent inheritance |

`SshRelayBenchmark` is opt-in (`HARNESS_SSH_BENCH=1`).

[Documentation index](README.md)
