# Harness Companion — Implementation Specification

**Purpose:** Implement native Windows and Linux companions that connect outbound to their parent Harness, run tools on the user's computer as selectable **nodes**, and keep their identity, trust and own software current with minimal user intervention. macOS is deferred; see [Appendix A](#appendix-a-macos-deferred) for what keeps it easy to add.

**Status:** Reconciled on 2026-11-02 against Harness source `6810b900` and the live deployment, using the owner's decisions recorded in section 1.1. Section 24 lists what still needs the owner and what has not been verified. Each milestone 0 gate in section 20 must pass before work depends on it.

**Normative language:** MUST identifies a required behavior. SHOULD identifies a default that may change only for a documented technical reason. Numbers in the defaults table are chosen product defaults, not requirements imposed by TLS or model providers.

## Contents

1. [Scope and fixed decisions](#1-scope-and-fixed-decisions)
2. [Implementation approach and components](#2-implementation-approach-and-components)
3. [User experience](#3-user-experience)
4. [Identity and persistent records](#4-identity-and-persistent-records)
5. [Certificate hierarchy and defaults](#5-certificate-hierarchy-and-defaults)
6. [Bootstrap and installer generation](#6-bootstrap-and-installer-generation)
7. [Enrollment transaction](#7-enrollment-transaction)
8. [Reverse proxy, HTTPS and device connection contracts](#8-reverse-proxy-https-and-device-connection-contracts)
9. [Certificate renewal and expired-device recovery](#9-certificate-renewal-and-expired-device-recovery)
10. [System trust and root lifecycle](#10-system-trust-and-root-lifecycle)
11. [Platform integration and privilege separation](#11-platform-integration-and-privilege-separation)
12. [Companion lifecycle](#12-companion-lifecycle)
13. [Wire protocol and execution guarantees](#13-wire-protocol-and-execution-guarantees)
14. [Desktop operations](#14-desktop-operations)
15. [Processes, input and device files](#15-processes-input-and-device-files)
16. [Recording, artifacts and model-sized media](#16-recording-artifacts-and-model-sized-media)
17. [Nodes and tool routing](#17-nodes-and-tool-routing)
18. [Automatic updates, removal and uninstall](#18-automatic-updates-removal-and-uninstall)
19. [Errors and diagnostics](#19-errors-and-diagnostics)
20. [Implementation sequence](#20-implementation-sequence)
21. [Acceptance tests](#21-acceptance-tests)
22. [Completion criteria](#22-completion-criteria)
23. [Primary references](#23-primary-references)
24. [Open items](#24-open-items)
25. [Appendix A: macOS (deferred)](#appendix-a-macos-deferred)

## 1. Scope and fixed decisions

Implement:

- A Harness Devices page listing registered companions.
- A generated, preconfigured installer for each supported platform.
- Generic installation and already-installed registration using the same enrollment backend.
- A native desktop companion whose tray menu has **Open Harness**, **Activity**, **Settings**, **Stop Agent** and **Exit**, with an icon showing what the agent is doing. A desktop that shows no tray menu gets the same actions in a small window.
- Automatic launch at the enrolling user's graphical sign-in.
- Outbound WSS through Harness's own NGINX reverse proxy with device certificate authentication.
- System-wide installation of the existing Harness root, supported-browser trust integration, and automatic root replacement with staged propagation.
- Locally generated device private keys; automatic certificate issuance, renewal, and recovery after client-leaf expiry, using cert-manager as the signer. Every renewal reaches everything that needs it without a person (section 10.2).
- Automatic companion updates distributed by the parent Harness.
- Node selection for tools: a conversation default in the web UI, a per-binding option for Cloak channels, and an optional per-call choice.
- Local screenshots, pointer/keyboard operations, shell/process execution, file access and bounded recording.
- Media limits that follow the selected provider and model, with compression when the result is still usable and a loud refusal when it is not.
- CSRF and DNS-rebinding protection for the owner API.
- Reliable cancellation, reconnect, revocation, and artifact transfer.

### 1.1 Fixed product decisions

| Topic | Required behavior |
| --- | --- |
| Platforms | Windows x64 and Ubuntu 26.04 LTS x86-64 first; an up-to-date Arch Linux x86-64 runs the same Linux binary. macOS is out of the first release and MUST remain cheap to add (Appendix A). |
| Device name | Use the OS-reported computer name/hostname. Do not require a user-entered name. |
| Device identity | Use an opaque stable UUID independent of hostname, IP, certificate serial, and connection. |
| Access to devices | Whoever can use the Harness web UI can use every device. No per-agent or per-device grant exists. A Cloak binding or cron job is bound to the one node selected for it, changeable only in the web UI (section 17). |
| Accounts | Login comes later and tenants will never exist. Device tables carry `owner_user_id` like every other table, so login needs no device schema change. |
| HTTPS | A reverse proxy in front of Harness is the standard deployment and provides HTTPS. That proxy is NGINX, in Harness's own image. The server itself does not terminate TLS (section 8). |
| Trusted Harness CA | Install the public root system-wide; also integrate supported browsers that need separate configuration. |
| Certificate issuer | cert-manager holds the CA keys and signs. Harness validates requests and never reads a CA private key. Certbot/public-CA automation is outside this implementation. |
| Device private key | Generate on the client in the enrolling user's context; never send it to Harness. |
| Certificate-generation UI | No “Generate device certificate” button. Certificates are implementation details. |
| Manual registration | Import a Harness registration file through generic setup or Settings. |
| Runtime privileges | The companion and its updates run as the enrolling user and never elevate. Setup and trust removal elevate through the narrow step in section 11.1, and the small trust helper is the only thing that later runs with machine rights, without network or shell access. |
| Code signing | None is available, and signing with the Harness root was evaluated and not adopted (section 6.3). Packages are labeled unsigned and first-install authenticity rests on the trusted LAN, stated plainly (section 6.2). |
| Execution default | Tools run on Harness unless a node is explicitly selected. No silent fallback exists in either direction. Every node failure is reported to the model, which decides what to do (section 17.4). |
| Hostnames | The browser and companion DNS names are both configured in Settings → HTTPS. Neither is hard-coded. |
| Exit | Stop control and owned work, preserve enrollment and trust, remain stopped until launch/sign-in. The Start menu or application menu entry is how a person launches it. |
| Stop Agent | Stop all agent work on this device immediately and refuse new work until the user chooses **Resume Agent**, while staying connected (section 3.3). |
| Root replacement | Fully automatic, including when to start, through a tightly locked-down in-cluster job (section 10.3). |

Do not add a second identity provider, browser extension, localhost control server, custom encryption scheme, per-command approval system, or broad Harness security redesign for this work. (Superseded for devices on 2026-11-07: the owner asked for [device protections](device-protections.md), which confirm risky device calls.)

Support actual user-desktop operation. Do not imply that the companion controls login screens, arbitrary elevated windows, other OS users' desktops, or protected content merely because it is online.

### 1.2 Security boundary

Harness has one trusted-LAN identity and no login. Anyone who can reach the web proxy, including over plain HTTP at the LoadBalancer address, is the owner (`docs/architecture.md`). With this feature:

- **Web UI access means command execution on every enrolled computer**, as the enrolling user. The Devices page, `docs/setup.md` and `docs/architecture.md#trust-boundaries` MUST say so.
- **A command running on a device can reach the owner API over the LAN.** On Harness, a Cilium policy keeps agent commands away from the web proxy. A device has no such policy, so an agent on a device can call the plain-HTTP owner API and act on Harness and on other devices. Treat a prompt injection on one device as reaching all of them until login exists. Document this; do not imply device isolation.
- **Screen contents leave the device.** Screenshots and recordings go to the conversation's model provider, which can be a cloud service, and are stored on Harness under section 16.4.
- **Enrolled computers trust an unconstrained root.** Anyone able to read the root key can impersonate any HTTPS site to those computers and can authorize a new root through the trust helper. Section 5.2 limits what the Harness server can get signed, and it cannot read that key, but this property remains.
- **Off-LAN use is out of scope.** Do not publish the companion endpoint or the owner API beyond the trusted LAN.

### 1.3 Deployment scope

The first release supports the Kubernetes deployment only, because device issuance needs cert-manager. On Compose or any deployment without it, the Devices page and `GET /api/devices/support` report the feature unavailable with the reason, as `GET /api/https` already does for managed HTTPS. Do not add a second signer speculatively.

## 2. Implementation approach and components

### 2.1 Repository integration

Harness is a .NET 10 modular monolith with a React web app, PostgreSQL schema in `DatabaseInitializer`, and one server replica using the `Recreate` strategy. Add to it directly:

1. Harness code goes in `src/Harness.Server` and `web/src`. Schema changes are additive and idempotent in `DatabaseInitializer`.
2. The companion is a new Rust workspace at `src/Harness.Companion`. Pin the toolchain and dependencies. Keep provider SDKs and model-specific prompting on Harness.
3. Wire schemas have one authoritative source that generates the C# and Rust definitions, with a `--check` mode in the verification path, following `scripts/generate-playwright-owner-protocol.mjs`.
4. Extend `HttpsAutomation` for the new fixed-name cert-manager objects and the companion hostname rather than creating a second reconciler. Extend `DeploymentConfigurationTests` to lock the new boundary in.
5. Record the UI toolkit, cryptographic backend and encoder choices in `docs/architecture.md`, add a `docs/companion.md`, and add the new build and test commands to `docs/development.md`.

### 2.2 Responsibilities

| Component | Owns |
| --- | --- |
| Harness device management | Pending enrollment, registered/revoked identities, status, setup generation, update offers |
| Harness certificate requests | Validating CSRs, creating cert-manager CertificateRequests, persisting results |
| Harness device router | Authenticated connection selection, request IDs, desktop ownership, job/result routing |
| Harness node routing | Resolving a tool call's target node, policy, and receipts |
| cert-manager | CA keys, signing, renewal of the CA and server certificates |
| Harness NGINX | TLS termination, optional client-certificate verification, WebSocket proxying, picking up renewed certificates |
| Trust helper | Applying a root change to the machine, only when the current root authorizes it (section 10.3) |
| Root rotator | Deciding when to replace a root and producing the new root's authorization, with its own locked-down identity (section 10.3) |
| Native companion | User-session UI, device key, WSS, capabilities, desktop/process/file/media operations |
| Companion launcher | Starting the current version, health check and rollback after an update |
| Platform package tooling | Prebuilt payloads and personalized setup artifacts |

These are logical responsibilities, not a requirement to deploy separate network services, except the companion proxy in section 8.2.

Use one desktop application. The only code with machine rights is the trust step and trust helper in section 11.1; neither may expose an elevated shell, arbitrary file writes, arbitrary certificate import, or desktop-control RPC, and no resident privileged service exists.

### 2.3 Platform support contract

The release manifest MUST declare each supported OS minimum, CPU architecture, desktop backend, and browser combination. Do not offer unbuilt or untested targets in the download selector.

First-release test machines, which set what may be advertised:

| Machine | Target | Desktop backend |
| --- | --- | --- |
| Dev-01 | Ubuntu 26.04.1 LTS x86-64 | KDE Plasma 6.6, **both** the X11 session (`plasmax11`, reached through xrdp/xorgxrdp) and the Wayland session (`plasma`) |
| Owner's Windows workstation | Latest Windows 11 x64, with Smart App Control disabled; exact build recorded when tested | Interactive desktop session |

Linux supports both X11 and Wayland in the first release. A Linux desktop is advertised only once it has been tested: Plasma on Ubuntu and Arch, and GNOME, Hyprland and Sway on Arch. [Linux desktops](../companion.md#linux-desktops) says what was tested on each and how. Advertised browsers are Chrome on Dev-01, Chromium on Arch, and Edge and Chrome on Windows; Firefox is not advertised until tested.

Keep capture, input, key storage, startup, trust installation and self-update behind one small interface each, so that adding a platform adds implementations rather than changing callers. The language and wire protocol do not change between platforms. Unsupported OS/backend features are reported through capabilities and actionable errors.

## 3. User experience

### 3.1 Harness Devices page

Show all registered devices. There is one owner and no tenant filtering.

Required columns:

- System device name.
- Platform.
- Online/offline status.
- Last seen, or “Never connected.”
- Registered date.
- Companion version and update state.
- Remove registration action.

Show architecture, certificate state, and stable device ID in details or diagnostics. Use server UTC timestamps, localized by the frontend.

Use **Add device** to select platform/architecture and generate the configured installer. Within the same flow provide **Already installed? Download registration file**. Both produce enrollment material for the same backend; there is no separate certificate-export feature.

The page MUST state the section 1.2 consequences in plain words where the owner adds a device.

Setup material contains a secret, so generating and downloading it requires HTTPS. On the plain-HTTP address the page explains this, links to the HTTPS address, and still offers the public root certificate with its SHA-256 fingerprint.

The flow shows the installer's SHA-256 digest and the root fingerprint, so the owner can compare them from a computer that already trusts Harness (section 6.2). It also explains the Windows warning for an unsigned file, without suggesting that the warning is meaningless.

Pending setup packages are not registered online devices. A pending/expired setup may appear in the Add device flow without cluttering the registered-device list, with its expiration.

Removal revokes the identity as specified in section 18. A simple confirmation may identify the specific computer; do not introduce a new multi-step approval workflow.

### 3.2 Installation and manual setup

Configured installation supplies endpoint, trust, and enrollment configuration automatically. Its normal flow is download, run as the desktop user, follow a short wizard that says where this computer will connect and what that allows, approve the OS elevation prompt for the root, then connect. The wizard shows each real step for at least a moment, so an instant install is still readable. Run with arguments, or with no display, setup has no window. Windows shows an unsigned-publisher warning on the first download only (sections 6.2 and 18.1).

A generic installer asks for a registration file. An installed companion accepts the same file from Settings. The file includes the Harness addresses, so ordinary users do not assemble hostname, port, keys, or PEM chains.

For an existing same-instance identity, Settings import defaults to **repair the connection**: validate the complete file, apply its current origin information, preserve the installed device UUID and private key, and run registered-key recovery if needed. This also works when the installed leaf has expired, and the file's own enrollment expiry does not block repair, because repair never redeems its credential; discard that unused local credential. If the file names a root the machine does not already trust, and no cross-certificate from an installed root authorizes it, Settings does not apply it: it shows the fingerprint and directs the user to run a fresh installer from the Add device flow (section 10.4). Replacing the registration is a separate explicit Settings/install choice. A new installation without a usable existing key follows enrollment normally, and there an expired file is rejected.

If installation is temporarily offline, finish local installation when possible and report enrollment pending. Resume with the persisted transaction when connectivity returns and its enrollment remains usable.

### 3.3 Companion UI

**Tray menu:** **Open Harness**, **Activity**, **Settings**, **Stop Agent** (or **Resume Agent**), **Turn Off Screen Glow** (or **Turn On Screen Glow**), and **Exit**. While direct control is on, **Turn Off Direct Control** stands beside **Stop Agent**.

**Tray icon** shows at a glance what the agent is doing, with the same text in its tooltip:

| Icon state | Meaning |
| --- | --- |
| Idle | Connected, no agent work |
| Working | Running a command or file operation |
| Controlling | An agent owns the desktop, or a recording is running. Distinct from Working, because it means the screen is in use, and input where the desktop takes it. |
| Stopped | The user chose Stop Agent |
| Disconnected | Not connected, with the reason in the tooltip |

**The glow** lights the edges of each screen an agent uses, for 30 seconds after its last use there. [The guide](../companion.md#the-glow-on-a-screen-in-use) says when it comes and goes and what screenshots show of it. The desktop lease does not decide this: Harness keeps the lease alive for the whole run, also while the agent does other work.

**Stop Agent** is for a person who wants this to stop now. It immediately stops agent work, using the same cancellation as Exit steps 2–4 in section 12.4: queued input, batches, recording and owned jobs, with held input released and desktop ownership ended. The companion stays connected and running, reports the state to Harness, and refuses all new work until the user chooses **Resume Agent**. The state persists across restarts, so a restart cannot quietly hand control back. Models receive `device_stopped_by_user` (section 17.4), so they find out and can tell the user. The Devices page and Node dropdown show it. Only the local user can resume; Harness has no command for it.

**Activity** is a read-only window showing what the agent is doing, live:

- Current state, and the agent and conversation responsible.
- The work in progress: command with its working directory, file path, desktop action summary, or recording.
- Live output of running jobs, bounded to their last 64 KiB.
- The last 200 events with time and result.

It has no controls beyond closing and scrolling, because Stop Agent is the only intervention. Harness supplies the agent and conversation names in an `origin` field on each call (section 13.1). Activity data lives in memory only. It is not written to disk or included in diagnostics exports, which continue to exclude raw commands. Typed text appears truncated to its first 80 characters.

**Settings** displays:

- Current system computer name.
- Harness URL and instance identity.
- Registration and connection state.
- Last useful error and a retry action.
- Certificate expiry, pending trust maintenance and any root transition.
- Registration-file import.
- Start-at-sign-in preference.
- The switch for the glow, and those for notifications (section 3.4).
- Why Harness opens in the browser, when it could not open in its own window.
- Desktop permission/readiness state, with relevant OS-settings actions.
- **Direct control**, only on a Wayland desktop that asks nobody before a program uses the mouse and keyboard (section 11.3): one switch with a plain explanation, off until a person at the device turns it on.
- Companion version, update state, and a diagnostics copy/export action that excludes secrets.

Launching the application again, or clicking the tray icon, opens Harness (section 3.4). On a desktop without a tray host, or whose bar shows icons but no menus (Sway's), normal launch must expose all of the menu's actions and the status in a window; the process must not become invisible and uncontrollable.

### 3.4 The Harness window and notifications

Asked for by the owner on 2026-12-30. [The guide](../companion.md#the-harness-window) says what a person sees; these are the decisions.

**The window shows the web interface itself.** There is no second chat client. It opens at the managed browser address, never the companion's, and only that origin opens inside: http, https and mail links elsewhere go to the person's own programs, and any other scheme is refused. The person signs in there as in a browser. The device certificate MUST NOT become an account session: that would let whoever holds a device's key read the account.

**It is a process of its own,** the same binary in the role `chat-window`, started when a person opens Harness and gone when they close it. A web engine cannot be unloaded from a running process, and a crash in one ends its process. The companion holds about 16 MB, and the window's memory exists only while it is open. The two talk in lines of JSON over the child's standard input and output.

**The page has no way into native code.** The companion reads the address, which names the open conversation, and dispatches one event to change it. The page knows the window by `HarnessCompanion/<version>` in the user agent. Of what a page can ask for, the clipboard is allowed, and the microphone after a question to the person; the web interface does not ask for it today.

**The system's web engine, not a bundled one:**

| | Windows | Linux |
| --- | --- | --- |
| Engine | WebView2 Runtime, called through `webview2-com`, with Microsoft's loader in the binary | WebKitGTK 6.0 (GTK 4), opened at run time |
| Why | With `wry`, a program built for `x86_64-pc-windows-gnu` needs the loader's DLL beside it to start, and the companion is one file | Linking would keep the companion from starting where WebKitGTK is missing, and `wry` links GTK 3 and WebKitGTK 4.1. Version 6.0 is on the same desktops, and its page sandbox is on by default |
| Missing | The default browser opens, and a notification says why once | The same |

TLS is validated by the engine against the system store, where setup put the root. A certificate error has no way around it.

**Notifications are the events of `UserNotifications`,** the same as Web Push, over the device's own connection as the additive capability `notifications`. They go only to the owner's enabled, connected devices. A device that was away gets at most one: the single event it missed, or a count. The conversation's title goes to the desktop and no text of the conversation does. On Windows they carry the AppUserModelID `Harness.Companion`, registered for the user, and a click opens the per-user scheme `harness-companion:` with the conversation's ID. A web page can open that scheme too, so all it can do is open Harness, at one of the person's own conversations.

**The focused window suppresses them,** since the page shows its own there.

## 4. Identity and persistent records

### 4.1 Identity rules

One registration identifies one companion installation in one OS user context. Several users on one machine may have separate device UUIDs and the same displayed hostname. The system root installation can be shared.

Read the platform's actual computer name at enrollment and reconnect; periodically refresh it. Renaming updates the label without changing identity. Never use hostname or a hardware serial number as an authentication credential.

Allocate the device UUID when creating a pending setup package. Include it in the bootstrap configuration. This makes lost enrollment responses recoverable using the already-known UUID.

### 4.2 Logical records

Integrate these fields into the existing database through `DatabaseInitializer` rather than creating a new storage service. Every table carries `owner_user_id`.

**Harness instance**

- Stable instance UUID and configured browser and companion origins.
- Trust generation, starting at 1 for the existing root.
- Root-transition state: phase, generation, start and scheduled cutover, and failure reason.

CA keys are not Harness records. They live in Kubernetes Secrets the server cannot read, so no new credential key is required. cert-manager owns generation 1's and every device CA's; the root rotator stores a later root's (section 10.3).

**Device**

- Device UUID; owner association.
- State: pending, active, or revoked.
- Current reported hostname, OS, architecture, and companion version.
- Node label: the hostname, with a short device-ID suffix only while another active device has the same name.
- Registered public key/SPKI digest and key identifier.
- Registered timestamp; last-seen timestamp; revoked timestamp.
- Current credential associations and acknowledged trust generation.
- Separate successor-root-installed and successor-credential-in-use acknowledgments during a root transition.
- The server certificate serial and expiry the device last saw, which prove propagation actually happened.
- Update state and last update error.
- Whether the user has stopped the agent on this device.
- Current connection generation and capability summary, as ephemeral/cache state.

**Enrollment**

- Enrollment UUID and assigned device UUID.
- Hash of the random enrollment secret; expiry; creation time.
- SHA-256 of the most recent setup download.
- State: pending, redeeming, completed, expired, or revoked.
- Bound public-key digest, exact CSR digest, and enrollment operation UUID.
- Persisted issuance result and its credential serial/chain.

**Issuance/recovery**

- Device UUID and operation UUID.
- CSR digest, registered key identity, challenge expiry/consumption.
- Issued serial, chain, issuer key identifier, validity, and terminal result.
- Unique operation binding to prevent repeated issuance for identical retries.

**Node selection**

- `conversations.default_node_id`: null means Harness.
- `channel_bindings.node_id`: null means Harness.
- `cron_jobs.node_id`: null means Harness.
- `runs.default_node_id` and `runs.node_scope`: snapshots taken at run claim, as `runs.multi_user_channel` already is.
- `exec_jobs.device_id`, null for Harness, plus the device job ID. Interactive sessions are rows too, carrying the same pair and their terminal size. Status, tails, history and wakes read these, and a device job has no sidecar slot or Landlock domain. Device jobs count against the device's 4-job limit only.
- `conversation_node_state` (conversation, device, working directory): the per-conversation device `cwd` of section 15.4.

These values reference the device row, and stay in place when a device is revoked (section 17.2). Revoked rows are tombstones and are never deleted while referenced.

**Local companion**

- Harness instance/origins and assigned device/enrollment IDs.
- Key-store handle or protected key reference.
- Enrollment secret, until enrollment completes or its result is confirmed unreachable; retries need it.
- Exact pending CSR and operation UUID.
- Current certificate chain and trust generation.
- Last authenticated registration state.
- Bounded execution journal, artifact metadata, and active-job records.
- Installed, previous and pending versions, plus any version locally marked bad.
- Whether the agent is stopped.

**Machine trust ledger**

A machine-wide file written only by the trust step and trust helper (`%ProgramData%\Harness Companion\trust-ledger.json` on Windows, `/var/lib/harness-companion/trust-ledger.json` on Linux), readable by all local users:

- Instance identity, trust generation and helper contract version.
- Exact root fingerprints and store/policy entries installed.
- Whether each entry predated this product.

Per-user installs cannot see one another, so the ledger does not count local users of the root. Section 18.3 handles that honestly.

### 4.3 Durability

Use transactions, uniqueness constraints, atomic credential-file replacement, and restricted file/IPC permissions. Preserve state through application upgrades and container replacement.

Keep revoked-device tombstones even when the page hides the record. Unknown or revoked UUIDs must not be recreated merely because a CA-signed certificate is presented.

A database cannot detect wholesale rollback using only state rolled back with it, and Harness keeps no external revocation evidence. Therefore the supported restore procedure, documented in `docs/setup.md`, is:

1. Restore the database with application writes stopped.
2. Run the documented reset, which revokes all active devices and invalidates all unused setup credentials.
3. Re-enroll each computer.

A restored registration is only trusted again through fresh enrollment. Do not claim that copying a stale backup into place preserves revocation. As an independent check, the connection route MUST reject a leaf whose serial is absent from the issuance records, which catches a device that is newer than the restored database, and report it as `registration_required`.

## 5. Certificate hierarchy and defaults

### 5.1 Hierarchy

cert-manager v1.20.2 is already deployed and owns `harness-local-ca`. Keep that root, so that no existing browser or phone has to re-trust anything.

| Object | Kind | Required profile |
| --- | --- | --- |
| `harness-local-ca` | Existing root; trust generation 1 | Self-signed `CN=Harness Local CA`, CA:TRUE with no path length, P-256, valid to 2046-09-01, `rotationPolicy: Never`. Its renewal time is 2046-05-29. |
| `harness-tls` | Existing browser leaf | `serverAuth`, DNS SAN of the browser hostname, 825 days, issued directly by the root. Unchanged. |
| `harness-device-ca` | New Certificate | CA:TRUE, issued by the root, P-256, duration 8760h, renewBefore 2160h, `rotationPolicy: Never`. |
| `harness-device-issuer` | New CA Issuer | Reads the `harness-device-ca` Secret. |
| `harness-companion-tls` | New Certificate | `serverAuth`, DNS SAN of the configured companion hostname, issued by the root, same lifecycle as `harness-tls`. Its Secret is mounted only by `harness-companion-proxy`. |
| `harness-trust-bundle` | New ConfigMap | Public data only: every accepted root and device-CA certificate, any cross-certificates, and the transition schedule. Mounted by the proxy and read by the server, which can `get` it by this fixed name without any Secret access. |
| Device leaf | One CertificateRequest per operation | CA:FALSE, `digital signature` + `client auth`, 2160h, URI SAN `urn:uuid:<device_uuid>`, locally generated public key. |

cert-manager's Certificate API has no path-length field, and its template code passes no value, so the issuing CA cannot carry the path length 0 originally specified. The section 5.2 admission policy provides the equivalent control over what the server can request.

Because `harness-device-ca` keeps its key across renewals, identify the accepted device issuer by public key, not by the bytes of one CA certificate.

Certificate subjects are descriptive; the device URI SAN and registered public key determine identity. Use one unambiguous device URI, reject malformed or duplicate identity values, and never authorize a client by Common Name alone.

The server reads none of these keys: its Role has no Secret access and only `tls.crt` of the root is projected into it (`DeploymentConfigurationTests` enforces this). Add a projection of `tls.crt` from `harness-device-ca`. `HttpsAutomation` copies these two public certificates into `harness-trust-bundle` as generation 1, and from then on the server reads every root and device-CA certificate from that bundle. The device private key remains with its companion. Never put a CA private key or a reusable device private key in a downloadable setup package.

Hostname verification remains mandatory. Do not fall back to Common Name matching, arbitrary server-certificate acceptance, or disabled verification. [R2]

### 5.2 Issuing device certificates

Harness issues through a cert-manager `CertificateRequest` in namespace `harness`:

- **Name:** derived deterministically from the operation UUID. An `AlreadyExists` result means the earlier attempt succeeded far enough; read it rather than creating another. This is the issuance reconciliation that section 7 requires.
- **Spec:** the device CSR, `issuerRef` `harness-device-issuer`, `duration: 2160h`, `isCA: false`, `usages: [digital signature, client auth]`.
- **Approval:** cert-manager's default approver approves requests for its own issuer types, as the existing `harness-tls-1` request shows.
- **Result:** poll `Ready`, persist the certificate and chain in the issuance record, then delete the CertificateRequest. If cert-manager is unavailable, return a retryable `issuance_pending` and keep the operation open.

cert-manager copies the CSR's subject, SANs and extensions into its template (`CertificateTemplateFromCSR`). **The CSR is therefore the identity request, and Harness MUST validate it exactly before submitting it:** subject exactly `CN=harness-device-<device_uuid>`, exactly one URI SAN equal to the device's URN, no other SAN or extension, a P-256 key, and a valid signature. Reject anything else. The device builds its CSR from the UUID in its configuration. Harness cannot rewrite a CSR that the device signed.

Add to the `harness-tls-automation` Role: `create`, `get` and `delete` on `certificaterequests`, plus fixed-name verbs for the new Issuer, Certificates and the `harness-trust-bundle` ConfigMap.

**Limiting what the server can get signed.** Without a control, a compromised server could put any HTTPS name in a CSR and read the certificate from the request status, holding the key itself, and every enrolled computer would trust it. Today's Role also grants unscoped `create` on `issuers`, `certificates` and `ingresses`, which Kubernetes cannot scope by name. A `ValidatingAdmissionPolicy` bound to the `harness-server` ServiceAccount (Kubernetes v1.36.6 provides this API) MUST therefore enforce, on create and update:

| Resource | Allowed from this ServiceAccount |
| --- | --- |
| `certificaterequests` | `issuerRef` a generation of `harness-device-issuer`, kind `Issuer`, group `cert-manager.io`; `isCA` false; `usages` exactly the two above; duration at most 2160h |
| `certificates` | Only generation 1's fixed names, each with exactly its section 5.1 `isCA`, usages, duration, `rotationPolicy`, `commonName` and Secret name, and no IP or URI SANs or other SAN kinds. Only the two leaf Certificates may vary: their DNS names, one each or two on the companion leaf during a hostname change, and their issuer, among generations of `harness-local-ca`. The server cannot create or patch any later generation's CA. |
| `issuers` | Only the fixed names, each with its fixed Secret or self-signed spec |
| `ingresses` | Only `harness`, with its fixed backend and TLS Secret, until milestone G removes it and this Role's Ingress verbs |

**What remains.** A compromised server can still point a leaf Certificate at one attacker-chosen hostname, because choosing the hostname is what `PUT /api/https` does. The key stays in a Secret it cannot read, and only the proxy serves it, so this does not hand the attacker a usable impersonation key. Do not claim the policy removes this. The policy applies to this ServiceAccount only; cert-manager's own requests are unaffected. The root rotator has its own identity and narrower policy (section 10.3).

### 5.3 Initial defaults

| Setting | Default |
| --- | --- |
| Root | Existing, valid to 2046-09-01 |
| Device issuing CA lifetime | 1 year; cert-manager renews with 90 days remaining, keeping its key |
| Device leaf lifetime | 90 days, clipped by the signer to the issuer's validity |
| Leaf renewal threshold | 30 days remaining |
| Device key | ECDSA P-256, with ES256 for the renewal proof |
| Enrollment secret | 32 CSPRNG bytes; single use; expires after 24 hours |
| Renewal challenge | 32 CSPRNG bytes; expires after 120 seconds |
| Root transition window | 365 days by default; plan it at least 730 days before root expiry |
| Trust helper run | At boot and hourly |
| Proxy certificate check | Every 60 seconds |
| Heartbeat / offline threshold | 10 seconds / 30 seconds |
| Reconnect backoff | 1–30 seconds, exponential with jitter; reset after 60 seconds healthy |
| Control message limit | 256 KiB UTF-8 JSON |
| Binary artifact chunk | At most 256 KiB |
| Outstanding artifact bytes | At most 4 MiB per connection |
| Concurrent desktop owners | 1 per interactive desktop |
| Concurrent managed process jobs | 4 per device initially |
| Recording | At most 60 seconds, 15 fps, 1920×1080, no audio; byte cap from section 16.3, at most 256 MiB |
| Device artifact storage / retention | 1 GiB total; 24 hours maximum |
| Harness copy of device captures and compressed media | 7 days (sections 16.3–16.4) |
| Compression limits | At most 3 attempts, 120 seconds and one job at a time; floors in section 16.3 |
| Managed process runtime | Default 120 seconds; configured maximum 1 hour |
| Process start argv + environment additions | At most 64 KiB encoded |
| Desktop ownership keepalive / expiry | 10 seconds / 120 seconds while WSS is live |
| RPC timeout and admission lifetime | Default 15 seconds; maximum 120 seconds; separate from background-job runtime |
| Pending native calls | At most 32; reject additional work with overload |
| Desktop batch | At most 64 actions; total duration at most the call's RPC timeout |
| Click count | 1–3 |
| Drag path / duration | At most 1,024 points / 10 seconds |
| Continuous agent-held key/button | At most 10 seconds, including separate down/up actions |
| Single wait action | At most 30 seconds |
| Text in one desktop batch | At most 61,440 UTF-8 bytes in total (section 15.3) |
| Text typed as keystrokes before switching to paste | 4 KiB, adjusted by the milestone 0 measurement |
| Terminal input in one `exec_interactive` call | 16 KiB, unchanged |
| Process input/output wire chunk | At most 64 KiB raw bytes |
| Retained process output | Default 8 MiB; maximum 32 MiB, combined stdout/stderr |
| Concurrent recording | 1 per desktop owner |
| Cancellation / shutdown | 3-second graceful phase; 5-second total local deadline |
| Update check | At connect and every 6 hours |
| Update health deadline / drain trigger | 120 seconds / 2 hours after download while continuously busy |

These defaults are centrally defined, validated, and advertised where relevant. Do not scatter magic numbers or silently raise requested resource limits. Quotas are operational limits, not a filesystem sandbox.

Process output, screenshots, recordings, and temporary artifacts count toward the same local storage quota. Keep compact execution-journal metadata separately bounded by admission/retention policy; never evict a required duplicate record to admit more effects. If durable state cannot be stored, reject new effectful work.

Use sensible library TLS 1.3 settings and leave 0-RTT early data disabled. Ordinary TLS supplies transport encryption and integrity; do not add a second custom stream cipher. [R1]

## 6. Bootstrap and installer generation

### 6.1 Bootstrap manifest

Use one JSON registration format for generated setup and manual import.

~~~json
{
  "schema": 1,
  "instance_id": "harness-instance-uuid",
  "device_id": "pending-device-uuid",
  "enrollment_id": "enrollment-uuid",
  "harness_url": "https://harness.example.com",
  "companion_url": "https://harness-companion.example.com",
  "control_url": "wss://harness-companion.example.com/api/companion/connect",
  "trust_generation": 1,
  "root_certificates_pem": ["<public-root-pem>"],
  "enrollment_secret": "<base64url-random-secret>",
  "expires_at": "2026-11-03T18:00:00Z"
}
~~~

The example date is not a deployment default. Generate actual server timestamps. `harness_url` is shown to the user; all device traffic uses `companion_url` and `control_url`.

Validate fields, bounded certificate sizes/counts, expected instance, URLs, expiry, and format. Reject embedded credentials in URLs, unsupported schemes, and silent redirects to a different enrollment authority. The setup credential is a secret; the public root is not.

Reject an expired file when first importing new enrollment material. Once an enrollment operation has been durably created, retain its UUID, key, secret and exact CSR across the deadline. The client may retry that exact operation after expiry so Harness can decide whether a valid binding already exists: an existing binding may finish; a new binding is rejected. Manifest expiry must not erase identity or transaction state. An expired file remains usable for same-instance repair (section 3.2).

Never log the enrollment secret, put it into browser query strings, or include it in model-visible data. Deliver setup artifacts with private/no-store cache handling. Generate them only over HTTPS (section 8.5).

### 6.2 Establishing initial trust

A fresh computer cannot authenticate its first private CA solely by accepting whatever CA is supplied over an unverified connection. Harness has no code-signing identity today, so the first-release arrangement is:

**First-install authenticity is the trusted LAN.** The owner downloads the installer from their own Harness over the LAN. This is the same boundary that already makes anyone on that LAN the owner. It is not cryptographic proof, and a machine able to intercept that download could substitute the file, which gets the elevation prompt. The product MUST describe it this way, and MUST NOT present a click-through of a browser warning or an unsigned-publisher warning as verification.

Reduce the exposure with:

- HTTPS for the download. A browser that already trusts the root authenticates the file through TLS.
- The installer's SHA-256 digest and the root fingerprint on the Add device page, so they can be compared from a computer that already trusts Harness, such as the owner's phone. This check is optional and documented.
- An integrity digest in the manifest trailer. It detects corruption only, since an attacker can recompute it.

A registration file carries the same limits. Applied to an existing installation, it can never add a root by itself (section 3.2).

When a signing identity is obtained later, this arrangement is replaced: a signed installer plus a registration file authenticated by the signed code. Section 6.3 keeps that path open. A CA fingerprint alone verifies only that CA. It does not bind the enrollment token or origin in the rest of the file. A signature from the same previously unknown CA inside the bundle does not solve initial trust.

### 6.3 Packaging contract

Prebuild native payloads per release/platform/architecture. **The release build runs in the server image's Dockerfile and bakes the payloads into the server image** under `/opt/harness/companion/<version>/`, with a manifest of versions, digests, platforms, OS minimums and protocol range. That is how Harness can serve its own companions without packaging hosts, a CI system or external storage. Windows payloads are cross-compiled from Linux; milestone 0 proves this.

Personalization is a packaging operation that needs no toolchain on the server:

- **Setup artifact:** the prebuilt companion binary, which doubles as its own installer, followed by a trailer holding the registration JSON, its length and a digest. Harness assembles it by streaming bytes at download time, which suits the server's read-only root filesystem and takes no job queue. It is stored nowhere, so there are no generation states or artifact cleanup.
- **Windows:** `HarnessCompanionSetup-<version>-x64.exe`. A per-user install to `%LOCALAPPDATA%\Programs\Harness Companion`.
- **Linux:** `harness-companion-setup-<version>-x86_64`, run by the desktop user after `chmod +x`, with the exact command on the page. A per-user install to `~/.local/share/harness-companion`. The original `.deb` plan is dropped: dpkg runs as root with no desktop user, and files it owns could not be updated without a privileged updater.

A per-user installer answers who enrolls: the user who runs it. It generates the key, enrolls, and registers startup in that context, and elevates only for `trust-apply`, which is skipped when the ledger already shows this root installed.

The generic installer is the same binary without a trailer, and asks for a registration file.

**One binary, several roles.** In the first release a payload is exactly one executable, and it acts as installer, launcher and app according to its command line, with the trust helper embedded. Only a setup binary the user ran directly can perform `trust-apply` (section 11.1). Install copies it to the install root as the launcher and to a version slot as the app. The manifest carries a `format` field (`executable`) so a platform can later define an archive or bundle. If an encoder has to be bundled, milestone 0 changes this to an archive format and records why.

Packages are labeled unsigned on the page and in their file metadata. Consequences to document:

- Windows SmartScreen warns on a downloaded unsigned file, and the UAC prompt shows an unknown publisher. Both happen at first install only: the updater's files carry no Mark-of-the-Web and need no elevation.
- Windows Smart App Control, where enabled, blocks unsigned executables without positive reputation regardless of how they arrived. It is disabled on the first-release workstation. On another machine the product MUST report the block rather than suggest it should work. [R22]
- Antivirus software may flag an unsigned binary that captures the screen and injects input. Milestone 0 tests this on the Windows workstation.

**Signing with the Harness root: evaluated, not adopted.** Installing the root does make Windows accept a signature chaining to it, so this is technically possible, but it does not help here:

- The first install, where the warning appears, runs before the root is installed.
- After that, nothing needs it. Updates run unelevated with no Mark-of-the-Web. Installing the root is expected to clear UAC's "unknown publisher" label but not SmartScreen reputation, which private roots do not build. [R22]
- It would add a key to protect. The signing key would have to reach the release build, whereas today no process outside cert-manager holds a Harness CA-issued signing key.
- It would make the root a code-signing authority on every enrolled machine, and section 5.2's policy would have to permit that usage.

If milestone 0 shows Defender blocking the unsigned binary and a local signature fixes it, this decision reopens with that evidence. Appending a trailer would invalidate an Authenticode signature, so any signed release MUST switch to the signed generic installer plus registration file, which already exists for that reason.

## 7. Enrollment transaction

Route names below are canonical for this feature. Do not create duplicate route families.

### 7.1 Owner-side setup creation

`POST /api/devices/enrollments` is an owner API route, protected by the proxy key and the origin gate of section 8.5, and refused unless the request arrived over HTTPS.

Input: target platform/architecture and setup delivery kind.

Output: assigned pending device/enrollment UUIDs, expiry, and download information.

Allocate the pending UUIDs. Do not mark the device registered merely because a package was generated.

Harness stores only a hash of the 32-byte secret, so it cannot put the same secret in a later download. `GET /api/devices/enrollments/{id}/setup` therefore generates a fresh secret each time, replaces the stored hash, records the digest of what it streamed, and refuses once an operation is bound. The secret never appears in a URL. The recorded digest appears on the pending setup in the Add device flow from any browser, which is what makes the comparison in section 6.2 possible from another computer.

### 7.2 Client enrollment

`POST /api/companion/enroll` uses validated server HTTPS and the enrollment secret; it does not require a client certificate.

Request contains:

- Instance/device/enrollment IDs.
- Stable operation UUID.
- Enrollment secret.
- CSR DER encoded for JSON.
- OS-reported name, platform, architecture, and application version.

Before this request, the client MUST durably save its generated key, assigned UUIDs, enrollment secret, exact CSR bytes, and operation UUID.

Server processing:

1. Check instance, pending record, credential hash, and current enrollment state. Require an unexpired secret for the first binding; a previously bound transaction may finish only under its exact persisted operation/key/CSR, even if the initial redemption deadline has since passed.
2. Verify the CSR signature and exact profile (section 5.2). Do not trust arbitrary subject/privilege attributes requested by a CSR.
3. Atomically bind the enrollment and operation to its UUID, SPKI digest, and CSR digest.
4. Create or read the operation's CertificateRequest and persist one certificate result. The deterministic name provides recovery across a crash between issuance and database commit.
5. Commit the active device registration and server registration timestamp.
6. Return the certificate chain, serial/validity, instance/device IDs, current trust generation, and endpoint configuration.

Do not blindly issue a new unrelated identity after every timeout.

### 7.3 Retry rules

- Same operation and exact bound CSR/key: return the same successful registration/result.
- Same enrollment with another key/CSR or conflicting operation: reject with an enrollment conflict.
- Lost response after successful registration: retry the transaction or use the assigned device UUID and registered-key recovery.
- Token expired before any operation was bound: require a newly generated setup package.
- An operation bound while the token was valid may finish idempotently after its expiry. Expiry cannot permanently strand a committed binding; revocation still blocks completion.
- Token expiry after completed enrollment does not revoke that registered device.
- Revoked registration: deny retry/recovery; do not reactivate from old setup material.
- Preserve an existing valid installed identity if an imported package is invalid, expired, or for another instance. A deliberate replacement enrollment is an explicit Settings/install action.

The client validates returned instance/device identity, matching public key, chain, usages, and validity, then atomically installs the credential and clears the consumed secret. Only a successful authenticated WSS session is “Connected.”

## 8. Reverse proxy, HTTPS and device connection contracts

### 8.1 Current topology

The Harness server listens on plain HTTP 8080 behind a ClusterIP. Browsers reach it two ways, and both pass through NGINX in the web Pod, which adds `X-Harness-Proxy-Key`:

- HTTPS: ingress-nginx at its LoadBalancer address (`harness.example.lan`) → `harness-web`. Milestone G moves this to `harness-web` itself.
- Plain HTTP: the `harness-web-lan` LoadBalancer address.

Agent commands share the server Pod's network, so a connection to port 8080 proves nothing, and a Cilium policy keeps that Pod away from the web proxy and ingress addresses. The rules below preserve all of this.

### 8.2 Companion path

**NGINX terminates the companion's TLS directly.** Harness's own NGINX has every capability needed, so the companion does not depend on ingress-nginx:

~~~
Companion ──TLS 1.3, optional client certificate──▶ harness-companion-proxy (NGINX), LoadBalancer on its own address
          ──plain HTTP + identity headers + companion key──▶ server:8080 /api/companion/*
~~~

Why not ingress-nginx, which could also do this through its client-certificate annotations:

- It is retired upstream, with no further security fixes announced, and this path would make it a security component. It is also shared with other services of the cluster it was designed on. [R20]
- Its authentication applies per host and needs a second proxy hop to carry identity safely. Terminating in Harness's NGINX means NGINX itself sets the identity headers from the real TLS session, so there is no forwarding hop to protect.
- Harness's NGINX is pinned in its image and rebuilt with each release, so fixes arrive through Harness's normal process.

**Reverse proxy contract.** Harness depends on these properties, and the first release implements them with NGINX. The proxy MUST:

1. Terminate TLS for the companion hostname with a certificate chaining to a Harness root.
2. Request client certificates optionally, verify any presented certificate against the accepted roots, and reject a presented certificate that fails.
3. Set the verification-result and client-certificate headers itself on every request, replacing anything the client sent.
4. Proxy WebSocket upgrades, and keep them open while traffic flows every 10 seconds.

**`harness-companion-proxy`.** A new one-replica Deployment using the `harness-web` image, with a new `harness-companion-proxy-key` Secret and its own `default.conf`. It holds only the companion key, never the owner key, and is not restarted by web-only releases. `deploy/nginx-proxy-key.sh` is parameterized for header name and variable. Its Service is a LoadBalancer on port 443, on a dedicated address in the site manifest (`COMPANION_ADDRESS`), which no other Service uses. Add this address and Deployment to the `harness-server-egress` deny lists, as the other proxy addresses are.

~~~nginx
server {
    listen 8443 ssl;
    ssl_protocols TLSv1.3;
    ssl_certificate     /run/harness-tls/server-chain.pem;   # leaf, then any cross-certificates
    ssl_certificate_key /run/harness-tls/server.key;
    ssl_client_certificate /run/harness-tls/client-roots.pem;
    ssl_verify_client optional;
    ssl_verify_depth 2;
    ssl_session_tickets off;
    ssl_session_cache off;
    client_max_body_size 256k;

    location /api/companion/ {
        proxy_pass http://server:8080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
        proxy_set_header Host $host;
        proxy_set_header X-Harness-Client-Verify $ssl_client_verify;
        proxy_set_header X-Harness-Client-Cert $ssl_client_escaped_cert;
        include /run/harness-companion-key.conf;   # X-Harness-Companion-Proxy-Key
        proxy_buffering off;
        proxy_read_timeout 60s;
    }
    location / { return 404; }
}
~~~

A plain port 8081 answers `location = /healthz` for probes. The companion sends its leaf and the device CA as its TLS chain. Session resumption is off, so every connection performs full verification.

**Picking up renewed certificates automatically.** The Pod mounts the `harness-companion-tls` Secret and `harness-trust-bundle` ConfigMap as optional volumes, which the kubelet refreshes. A small watcher started by the image's entrypoint checks them every 60 seconds, builds the files under `/run/harness-tls` in a memory-backed volume, runs `nginx -t`, and runs `nginx -s reload` when they changed. A reload leaves established WebSockets running on old workers until they close, which happens at the next credential renewal at the latest, and reloads are rare, so no worker shutdown timeout is set: one would drop sockets and cancel device jobs. Readiness does not depend on the watcher, so a bad bundle cannot take the only replica out of service: the old configuration keeps serving and the watcher logs the failure. Before a certificate first exists, which is normal until a hostname is saved, the TLS port uses `ssl_reject_handshake on` and the Pod stays healthy.

The existing web `server` block gains `location ~* ^/api/companion(/|$) { return 404; }`, case-insensitive because NGINX's plain prefix match is case-sensitive while ASP.NET route matching is not, and its `location /api/` clears both identity headers on every request. Otherwise `/api/Companion/connect` would pass on the plain-HTTP address with the owner key and a forged identity.

**Server gate.** `ApiProxyKeyGate` gains a second key, with exclusive route families:

| Route | Key required | Other key |
| --- | --- | --- |
| `/api/companion/*` | `X-Harness-Companion-Proxy-Key` | The owner key does not admit it |
| All other `/api/*` except the two health probes | `X-Harness-Proxy-Key` | The companion key does not admit it |

The gate classifies the decoded path case-insensitively (`OrdinalIgnoreCase`), unlike the existing exact probe comparison, and treats `/api/companion` itself as part of the family. Only the companion family reads the identity headers. The forwarded leaf is public data, so these rules are the entire defense against impersonating a device without its key. A stolen device credential therefore reaches only the companion routes through this path. Section 1.2 covers what a device can still reach as a LAN host.

An agent command that reaches the proxy, despite the Cilium policy, is an ordinary TLS client without a device key, and NGINX overwrites any identity header it sends, so it gets no more than the LAN does.

The server adds `app.UseWebSockets()`, scoped in effect to `/api/companion/connect`.

**Configurable DNS name.** Settings → HTTPS gains a **Companion hostname** field beside the existing Hostname, normalized by the same rules (DNS names only, as `NormalizeHostname` rejects IPs). `PUT /api/https` gains it as a second field, and `GET /api/https` reports the address its DNS record must point to, as it does for the ingress today. It has no default. Omitted, it stays unchanged, so an older page saving only the browser hostname cannot remove it. An explicit `null` clears it: the Devices page reports the feature unavailable, and existing devices show unreachable. `DELETE /api/https` removes the leaf Certificates and any Ingress, and retains the roots and the device CA for trust continuity, as it already does for the root. For example `harness-companion.example.lan`, with an A record for the companion proxy's address.

NGINX does not name the hostname in its configuration. Only the certificate does, so changing it needs no proxy change.

**Changing the companion hostname propagates automatically:**

1. Harness adds the new name to `harness-companion-tls`, which then carries both, and publishes the new `companion_url` in `welcome` and the trust route.
2. Each connected companion verifies the new address, with full TLS checks, and persists it only on success. It then reconnects through it and acknowledges. Until then it keeps using the old one, and reports a failure such as missing DNS in Settings and on the Devices page.
3. Harness removes the old name when all active devices have acknowledged, or after 30 days. A device offline past that uses a registration file (section 10.4). Devices reach the same proxy address either way.

### 8.3 Authentication matrix

| Route | Authentication |
| --- | --- |
| Devices page, `/api/devices/*`, node selection | Owner API: proxy key, origin gate; HTTPS for setup material |
| `/api/companion/enroll` | Companion key, server HTTPS, enrollment credential |
| `/api/companion/certificate-challenges` | Companion key, server HTTPS; challenge issuance for a registered device |
| `/api/companion/certificate-renewals` | Companion key, server HTTPS, signed registered-key proof |
| `/api/companion/trust` | Companion key, server HTTPS; public metadata |
| `/api/companion/connect` | Companion key, verified device certificate and active registration before WSS upgrade |
| `/api/companion/updates/*` | Companion key, verified device certificate and active registration. Expired-leaf devices renew first. |

Enrollment and recovery requests omit client certificates and must keep working without one, which is why verification is optional at the proxy.

### 8.4 TLS checks

Validate chain, intended purpose, validity, and configured DNS identity. Configure the native verifier to consume the installed platform trust and reload its state after trust changes. Do not rely exclusively on bundled public Mozilla roots. [R1–R2, R9]

The proxy's verification and the application both enforce device identity: a valid CA signature is not permission for a removed device to reconnect. Do not trust a JSON-supplied device ID or browser Origin as device authentication.

Before accepting a WSS upgrade or an update download, the server MUST, on every request:

1. Require the companion key and `X-Harness-Client-Verify: SUCCESS`, and parse exactly one forwarded leaf.
2. Verify the leaf's signature against an accepted `harness-device-ca` generation's public key, its validity against server time, and its `clientAuth` usage. It MUST NOT accept a leaf from any other issuer, including a root directly.
3. Extract the device UUID from the single URI SAN, require an active same-instance registration, and compare the leaf's SPKI with the registered public key.
4. Require the leaf's serial to be in the issuance records.

These per-request checks are what enforce revocation and expiry, since a CA signature alone cannot; session resumption is also off. Do not claim certificate expiry or deletion automatically terminates an established socket; section 18.2 closes sessions on removal, and section 8.6 reconnects before expiry.

Assign each accepted connection a new session UUID. Associate it with the verified device before processing tool messages.

### 8.5 Owner API request protection

Harness has no cookies or sessions, yet the browser's network position is still ambient authority: a page from another site can send requests to the LAN address, and a rebinding domain can read responses. Add an origin gate beside `ApiProxyKeyGate`, covering all owner `/api/*` routes except the health probes:

1. **Host allowlist on every request.** The hostname in `Host`, ignoring any port, MUST be in `ApiAccess:AllowedHosts` or equal the managed HTTPS hostname. This stops DNS rebinding, including reads. NGINX already forwards `Host`, without the port. The default allowlist is `localhost`, `127.0.0.1` and `[::1]`, which keeps the documented loopback `curl` checks, the Vite dev proxy and default Compose working. `compose.yaml` exposes the setting for a LAN bind, and tests set their own host. A Kubernetes site adds its plain-HTTP address (`ALLOWED_HOSTS` in its `site.env`), so that address always remains a way in to repair a wrong hostname.
2. **Cross-site refusal on unsafe methods** (`POST`, `PUT`, `PATCH`, `DELETE`). If `Sec-Fetch-Site` is present, it MUST be `same-origin` or `none`. If it is absent, as it is on the plain-HTTP origin, then the hostname of an `Origin` header, when present, MUST equal the hostname in `Host`; ports are ignored, because `Host` has none by this point and `Origin` may. A request with neither is a non-browser client and is admitted as it is today. [R23]
3. **Cross-site refusal on `/api/devices/*` reads**, because the setup download carries a secret.
4. Refuse with a stable `cross_origin_refused` code, and log at a bounded rate as `ApiProxyKeyGate` does.

No antiforgery token is needed: nothing is authenticated by a cookie, and all web requests are same-origin `fetch` calls through `api()`. No current route receives a cross-site unsafe request; the MCP OAuth callback is a `GET`. Milestone A confirms this against the full route list.

**Where the managed hostname comes from.** `GET /api/https` reads it from the Kubernetes API with a timeout, which is not usable per request. The server persists the hostname in PostgreSQL on `PUT` and `DELETE`, backfills it from status at startup when the API is reachable, and loads it into memory, invalidating on those mutations. An API outage therefore never produces `host_refused`.

When login arrives, this gate stays in place.

**HTTPS requirement.** NGINX forwards `X-Forwarded-Proto: $scheme`, which is `http` for every request while the ingress terminates TLS, so the server cannot use it yet. Until milestone G, routes that generate setup material require the hostname in `Host` to equal the persisted managed HTTPS hostname. The plain-HTTP address does not satisfy this. A client forging `Host` only exposes its own download, and the rule's purpose is to keep an honest owner off plaintext. Milestone G makes `$scheme` truthful, since NGINX then terminates TLS itself, and the rule switches to it, because `http://<hostname>` would otherwise satisfy the `Host` check on port 80.

### 8.6 Handshake and liveness

The companion sends `hello` with its supported protocol range, reported hostname, OS/architecture/version, capabilities, limits, current desktop readiness, available shells, credential/trust generation, and the serial and expiry of the server certificate it just validated. Harness derives identity from the authenticated connection.

Harness returns the session UUID, the selected protocol revision, negotiated limits, heartbeat settings, an update offer if one applies, the current companion URL, and the current trust generation with any transition. Reject unsupported protocol revisions or required capabilities explicitly. Harness supports its current and previous protocol revision, so one release always overlaps with updating companions (section 18.1).

Both peers use heartbeats every 10 seconds and enforce a 30-second liveness deadline. Timestamp last-seen on the server. On server restart, connected state is rebuilt through authentication rather than restoring cached “online” flags.

An old connection's delayed close callback MUST compare session generation before updating current status.

If a device already has a live session, the server immediately pings the old session with a 5-second deadline. No reply: retire its generation and admit the replacement, which keeps reconnect after sleep fast. A reply: reject the new connection with `identity_conflict` and keep the existing one. `identity_conflict` is temporary, retried with the normal backoff, and shown in Settings. Do not treat differing hostnames as proof that either connection is legitimate.

Renew/reconnect before a connection's authenticated credential reaches its validity limit. After credential replacement, schedule a reconnect so the actual session uses current credentials. For planned maintenance, stop new admission and drain current work within existing job limits while the old credential remains valid; cancel any remainder before the deadline. A required validity deadline takes precedence over draining. Revocation closes live sessions independently.

**Harness restarts cancel device work.** The server uses the `Recreate` strategy, so a release closes every connection, which section 12.3 treats as control-connection loss. Managed jobs and desktop ownership end, and each conversation sees the same honest interruption report it gets for background work today. This is accepted for the first release.

## 9. Certificate renewal and expired-device recovery

### 9.1 Server and issuer lifecycle

cert-manager renews `harness-tls`, `harness-companion-tls` and `harness-device-ca` on its own schedule, with no involvement from Harness or companions. Section 10.2 shows how each renewal reaches its consumers.

If cert-manager is down, existing connections keep working until their leaves expire, and device renewal returns `issuance_pending`. `GET /api/https` and the Devices page report the state from the Certificate objects. Do not add a second path to a signer.

A device's stored chain contains the device CA as it was at issuance. Because that CA renews well before expiry with the same key, the chain stays valid until the device's next renewal, and every renewal returns the current chain.

### 9.2 One device renewal protocol

Use the same proof protocol for normal renewal and expired-client-leaf recovery. Routine renewal retains the registered device key. Enrollment remains active until explicitly revoked, independently of the current leaf's expiry.

The following is an application-specific challenge protocol using standard JWS/ES256, not OAuth. Use maintained JOSE libraries; do not implement cryptographic algorithms. [R5–R7]

**Challenge request**

`POST /api/companion/certificate-challenges` over validated server-authenticated HTTPS.

Input: instance UUID, device UUID, operation UUID, SHA-256 of exact CSR DER.

Check active registration and current registered key. Create and persist a 32-byte random nonce with a 120-second expiry, bound to:

- Instance/device/key.
- Operation UUID.
- Exact renewal endpoint audience.
- Purpose `renew-device-certificate`.
- CSR DER SHA-256.
- One-time challenge identifier.

Return the protected-header/payload material or equivalent unambiguous signing input. The client validates its expected instance, operation, audience, purpose, and CSR digest before signing.

**Renewal request**

`POST /api/companion/certificate-renewals` contains the CSR and compact JWS.

Require protected `alg=ES256`, explicit `typ=harness-device-renewal+jwt`, and a device key identifier. Signed claims include the challenge identifier/nonce, instance, device, operation, audience, purpose, CSR digest, and server-issued expiry.

The verifier:

1. Selects the authoritative public key from the active device registry.
2. Rejects supplied `jwk`, `jku`, `x5c`, or other caller-supplied key-discovery inputs.
3. Requires the configured algorithm, type, audience, and all bound claim values.
4. Verifies the signature through the JOSE library.
5. Checks challenge expiry using server time.
6. Decodes the submitted CSR DER, recomputes its SHA-256 digest, and requires equality with both the stored challenge digest and the signed digest claim. Verifies the CSR signature and exact profile (section 5.2), and requires its public key to equal the registered device key.
7. Atomically binds/consumes the valid challenge for its issuance operation, rechecking active registration and challenge freshness; rechecks active registration again when committing issuance.
8. Persists one issuance result per device/operation/request digest, through the CertificateRequest flow in section 5.2.
9. Returns the certificate chain and metadata for that existing device ID.

Use JOSE's required signature encoding; platform ECDSA encodings must be converted through supported library adapters. Do not assume DER and raw R/S signatures are interchangeable.

A fresh challenge for the same operation allows retrieval of an already-issued result after a lost response. A changed CSR under the same operation is a conflict. Scope and bound challenge storage, expiry cleanup, issuance rate, and response sizes.

An idempotent issuance result is immutable. If a recovered result has itself expired or uses a chain retired by current policy, finish reconciling that operation and start a new renewal operation UUID with the same registered key. Do not reissue under the old operation or loop forever rejecting its cached expired certificate. Apply this rule to a lost initial-enrollment response followed by a long offline period as well.

### 9.3 Recovery guarantees

An expired client certificate remains invalid for the control WSS connection. A TLS client that omits it reaches the recovery routes through the optional verification. Recovery succeeds because the server verifies a fresh proof using the still-registered public key, over a separately valid server HTTPS connection.

Removal denies challenge/issuance/recovery. Lost device private keys require new enrollment. A renewal proof using the old key must not silently authorize arbitrary key replacement.

Check renewal on startup/resume/network restoration and a periodic timer. Verify and atomically install replacement credentials before retiring working data. Show clock-related errors clearly; do not disable validity checks to accommodate a bad clock.

Automatic device-key rotation is not required for the initial implementation. If added, use a persisted, authenticated old-key/new-key transition with new-key possession proof and confirmation before retirement. Do not disguise a key change as an ordinary renewal.

## 10. System trust and root lifecycle

### 10.1 Ownership

Install the public Harness root system-wide and integrate supported browser stores/policies. Identify owned entries by exact certificate fingerprint and instance, not only by display name.

The trust step takes its fingerprint from the authenticated local configuration, never from a user-selected or network-supplied value at elevation time. Apply changes transactionally where the OS permits; preserve an existing usable path after a partial failure.

`GET /api/companion/trust` returns public data:

- Instance UUID, trust generation and current companion URL.
- Phase: stable, staging, cutover, cleanup, or blocked.
- Accepted roots and their fingerprints, and any cross-certificates.
- Transition start and scheduled cutover.
- Active and staged device-CA generations.
- Roots to retire.

Reject lower generations, including in old setup packages.

### 10.2 What propagates, and how

Nothing here needs a person, except browsers and phones without a companion, which cannot be reached.

| Item | Renewed by | Reaches its consumer through | Evidence |
| --- | --- | --- | --- |
| Device leaf | Companion, at 30 days remaining | Proof protocol, then reconnect with the new leaf | Serial and expiry on the Devices page |
| Device CA | cert-manager; same key | Server: identified by public key, from the bundle. Companions: the chain returned at each renewal. | `harness-device-ca` status |
| Companion server leaf | cert-manager | Proxy watcher reload | Each `hello` reports the certificate actually presented |
| Browser leaf | cert-manager | The serving proxy | `GET /api/https` |
| Companion hostname | Owner, in Settings | Section 8.2 steps | Device acknowledgment |
| Companion software | Parent Harness release | Section 18.1 | Version on the Devices page |
| Root | The root rotator, on schedule | Section 10.3 | Per-device acknowledgments |
| Browsers and phones **without a companion** | Cannot be automatic | Keep working through the cross-certificate until the old root expires; the owner re-trusts by hand before then, with a year or more of notice | Web UI banner |

Server, device-CA and device-leaf renewal under the installed root does not reinstall that root. A browser continues trusting the server after ordinary leaf renewal without user action.

The server cannot reach the proxy, so it detects a stale proxy from evidence: if the certificate serial devices report in `hello` still differs from the Certificate's status some time after renewal, Settings warns that the proxy has not loaded it. Failures of device renewal, updates and the transition appear on the Devices or Settings page. A proxy failure with no device connected appears only in the proxy's log.

### 10.3 Root replacement

The live root is valid until 2046-09-01, but **the machinery ships in the first release, including the trust helper in every first install**, so a later root change needs no reinstall and no person on any companion. No root is replaced now. A full rehearsal runs in milestone E, with a compressed window and a throwaway root, not the live one.

**The security problem.** Applying a root to a machine's trust store unattended is exactly what a compromised server would like to do. So the helper does not trust Harness for this. **A new root is accepted only with a cross-certificate proving that a root already installed on that machine authorized it.** The server cannot read a root key, section 5.2's policy refuses it CA requests, and it cannot start a Pod to act as the rotator, so a compromised server can neither forge one nor have one signed.

**Trust helper.** A second, small executable, embedded in the setup binary and installed by `trust-apply` to an administrator-only location (`%ProgramFiles%\Harness Companion\trust-helper.exe`, `/usr/local/lib/harness-companion/trust-helper`):

- Runs as a one-shot with machine rights at boot and hourly: a SYSTEM scheduled task on Windows, a hardened systemd timer on Linux. There is no resident process.
- Has no network code, accepts no paths or certificates from its command line, and starts no shell of its own. On Linux it runs the tool that exists, by absolute path with a clean environment: `/usr/sbin/update-ca-certificates` on Ubuntu, `/usr/bin/update-ca-trust` on Arch. Each is itself a script, so the sandbox allows the paths that these tools need on Ubuntu 26.04 and Arch, rather than only the CA directory.
- **Reads from a spool it never modifies.** The user-level companion fetches the trust document over its authenticated connection and creates its own file in a machine-wide spool directory, where each user can create files and remove only their own (sticky on Linux, `CREATOR OWNER` on Windows). The helper enumerates at most 256 files, newest first; opens each without following links; requires a regular file of at most 64 KiB; reads it into memory; and closes it. It never deletes or writes there, because doing so with machine rights in a user-writable directory is a known route to arbitrary deletion. The companion removes its own file once the ledger shows it applied. A spent file is harmless, since its generation is no longer higher.
- **Validates everything before acting.** Instance and generation come only from signed data: a URI SAN `urn:harness:root:<instance>:<generation>` in the cross-certificate. For each step in the document, in order:
  - The generation is exactly one above the ledger's, or the previous step's.
  - The new root is self-signed, valid now, and a P-256 CA.
  - The cross-certificate is CA:TRUE, has the new root's exact subject and key, and has the instance from the ledger.
  - The cross-certificate is **directly** signed by a root that is installed on this machine or validated in the previous step. There is no path building, so nothing issued beneath a root can authorize another root.
  - Being installed is what authorizes. An installed root that predates this product can authorize; being owned governs only removal.
- Adds the validated roots to the machine store, updates the ledger, and exits. Because the document carries every still-published step, a device that missed several generations applies them in order.
- **Trusts the ledger only as the machine's own.** On Windows, where ProgramData lets any user create files, its folder is created with its owner and permissions in one step; the ledger and its lock must belong to SYSTEM or Administrators and be neither a link nor a second name for another file, and nobody else may write the ledger or add to its folder (a machine-owned file that users may write elsewhere on the volume could be moved in, and narrowed after they wrote it); and an install over an existing folder closes the folder first, by itself, then refuses, naming it, any entry an ordinary user made, any file someone else may write (judged by the permissions it came with, before the folder's own are passed on to it), and any file at all if users could add to the folder. A folder refused for that is left as it was found, so its ledger stays refused until an administrator removes what was named. The ledger stays readable by all local users: the companion and an unelevated setup read it, so a user can also hold it open and make the next ledger write fail until they let go; that fails closed, and the message says another program has the trust ledger open and to close it and run setup again. A `pending` entry only records intent: the helper installs it when the spooled document validates it again, and `trust-apply` only the roots it carries.
- **Removes a root only when it has expired, or with a signed retirement:** a leaf directly signed by a newer installed root, with URI SAN `urn:harness:retire:<instance>:<sha256-of-old-root>`, which the rotator produces. It requires a successor to be installed and the old root to be owned, and never removes the last root. A superseded root being removed early could break a device still connecting through it, so removal never rests on unsigned input.
- **Removes only roots it marked.** Every root the helper or `trust-apply` adds carries a mark that only machine rights can set, and expiry, retirement and `trust-remove` take a certificate out of the store only when it carries that mark **and** the ledger lists it as owned. The ledger alone, which a file planted in an earlier release's folder could have shaped (above), can therefore never remove a root this product did not install. On Windows the mark is a private property of the certificate in LocalMachine ROOT, stored under the machine's registry; a certificate added by something else first keeps none. On Linux it is the file name, `harness-companion-<sha256>.crt` in root's CA directory, which every release wrote; removal takes only the file named for that certificate. A listed owned root without the mark stays in the store, and the ledger keeps it as not owned (`trust-remove`) or drops it (expiry, retirement); the helper's output counts it as kept.
  - **Roots installed before marks existed** (by earlier Windows releases) carry none. While no certificate in the store carries a mark, the first marking step (`trust-apply`, the scheduled run or `trust-remove`) marks every owned, installed root its ledger lists as an earlier release's, before it adds a mark of its own, so these stay removable through the ledger as before; otherwise an upgrade would strand them. Once a mark exists nothing more is adopted, so an unmarked certificate that a ledger entry names later is never removed. The limit: a ledger an earlier release already accepted with a planted entry cannot be told apart from its own, so that entry is adopted with the rest, as before this change.
- **Is never replaced by the updater,** which would hand the server a way to run code with machine rights. Its contract is deliberately small and frozen. If it ever must change, Settings says so (`trust_helper_outdated`), and the user runs a freshly downloaded installer.

**Root rotator.** Replacement starts itself. A daily Kubernetes CronJob, `harness-root-rotator`, runs a rotation mode of the server image, holding none of the server's configuration, secrets or volumes:

- **Identity.** Its own ServiceAccount, separate from the server's. The server's Role cannot create Pods, Jobs or tokens, so it cannot become the rotator. Agent commands never see its token, since the token exists only in the rotator's short-lived Pod.
- **Rights.** It reads no key, ever: its Role has no Secret `get`. The current root signs through cert-manager. It can create only the next root's Secret, of type `kubernetes.io/tls` with exactly `tls.crt` and `tls.key`, and only that generation's cross-certificate request, where "next" is one past the root `harness-companion-tls` has actually been issued from, which only the server can move. It can create and delete only its generation objects and its named CertificateRequests, and patch `harness-trust-bundle`. Its own admission policies pin each to its exact form. Network access is limited to the Kubernetes API, and its token is its own 15-minute projection, not the default mount that Kubernetes extends to a year.
- **When.** It starts a transition 730 days before the active root expires, by reading that root's `notAfter`, or when asked (below). It does nothing on other days, and a failed run resumes on the next.
- **Failure.** A failed Job is reported through the bundle's status and shown on the Settings page. The server warns from 730 days before expiry if no transition has begun.
- **Out-of-schedule rotation.** After a suspected problem, an administrator can run `kubectl create job --from=cronjob/harness-root-rotator` with `HARNESS_ROTATE_NOW=true`. Settings has no such button, because the server must not be able to cause one. This does not wait for the old root's expiry. With the previous transition cut over, it brings that transition's cleanup forward and stages the next generation at once. With a stage running, it brings that stage's cutover forward to `HARNESS_ROTATOR_STAGE_SECONDS` from now, if that is sooner, and never later: one generation is staged at a time. A device that has not yet applied a root at cutover still validates through the cross-certificates and catches up.
- **Generations.** The rotator's Role and policies name generations 2 to 9. At the end of that list a due or requested transition does not start: the active root stays in force, cleanup still runs on its date, and the run fails with a message Settings shows. A release must extend the list. On schedule that is more than a century away; each out-of-schedule rotation uses one generation.

**A transition.** The rotator:

1. Generates the new key in memory, builds a CSR with it, including the URI SAN above, has the current root sign it through a CertificateRequest with `isCA: true`, and deletes the request. The result is the cross-certificate. It self-signs the new root with the key and the cross-certificate's key identifier, since a leaf names its issuer's identifier and a client going through the cross-certificate compares them.
2. Writes both public certificates to `harness-trust-bundle`'s `pending` record, which is not trust data: nothing serves it.
3. Creates the Secret `harness-local-ca-g<n>` holding the key and the root. From here the key is out of the rotator's reach too.
4. Creates that root's Issuer, `harness-device-ca-g<n>` and `harness-device-issuer-g<n>`, and checks the device CA's signature against the recorded root. Nothing else can sign under it, so this proves the unreadable Secret holds the right key.
5. In one write, moves the record into the bundle's generations with the device CA and the schedule, and removes it.

From there the server's reconciler runs staging and cutover. Settings shows progress and any failure.

A later root is not a cert-manager Certificate. Nothing could carry a renewed root to a device, and the rotator starts a transition long before one expires, so cert-manager's renewal gave nothing; its Issuer needs only those two keys. The root's validity and its warning come from the bundle.

**A killed Job.** It learns whether the Secret exists from a dry-run create, the one thing it can ask with no right to read. Nothing depends on a key until step 4 has seen it sign:

| Killed after | Left behind | Next run |
| --- | --- | --- |
| Generating the key | Nothing | Starts over |
| The cross-certificate request | A request naming a key that no longer exists | Deletes it, and starts over with a new key |
| Writing the record, before the Secret | A record, no Secret. The key is gone. | No Secret: the record is void. Starts over, and replaces it |
| Creating the Secret | Secret and record agree | Resumes at step 4 |
| Step 4 | Those, and some objects with fixed names | Resumes at step 4; the objects answer `AlreadyExists` |
| Publishing | The transition is staged | Reports the stage in progress |

A record carrying the active root's signature means a transition began, so the next daily run finishes it, even when only a person's one-off Job asked. The server can write the bundle, but it cannot forge that signature, so a record is not its button: a record without one starts nothing. A Secret with no valid record, which only an administrator or a stolen token can leave, stops the transition with a message saying to delete that Secret; nothing is published.

**`HttpsAutomation` follows the active generation.** Its builders today apply root objects and a constant `issuerRef` on every `PUT /api/https`, which after a cutover would move `harness-tls` back to the old root, and after cleanup would recreate a root nothing trusts. They MUST read the active generation from persisted state, and never apply a superseded root. `GetCaCertificateAsync` and `GetStatusAsync` read from the bundle for the same reason.

**Stage** (default 365 days):

- Accept registered clients under both device-CA generations, and the proxy's client-roots file contains both roots. The server certificate stays on the old root.
- Companions fetch the trust document at connect and hourly, and write it to the spool. The helper applies it. The app then updates per-user browser stores it owns, and acknowledges **successor root installed** when the ledger shows it.
- Harness then issues that device's next leaf from the new device CA, even if not yet due, and the device acknowledges **successor credential in use** after using it.
- New setup packages carry both roots.
- The web UI shows a banner for the year, with the new root's download and fingerprint, naming what cannot be automatic: browsers and phones without a companion. `GET /api/https/ca-certificate` takes a generation.

A device still pending must not lose its old-root connection or ordinary renewal during staging.

**Cut over** at the scheduled date:

- The reconciler records the new active generation, patches `harness-companion-tls` and `harness-tls` to issue from the new root, and waits for each to be Ready. The Secrets keep their names, so serving software only reloads.
- The proxy serves the new leaf **plus the cross-certificate**. A client that trusts only the old root can still build a path through it.
- New issuance uses only the new generation, and old device-CA leaves stop being accepted. Removal/revocation checks stay independent of this.
- If issuance fails, report the transition blocked, restore `issuerRef` and the active generation, and keep the current chain. Never delete old trust before a usable replacement is active.

**Cleanup** also runs itself, 365 days after cutover or at the old root's expiry, whichever is first, or as soon as the next transition starts. That is safe from cutover on: old-generation device leaves stopped working then, leaves moved to the new root, and a client trusting only the old root keeps validating through a cross-certificate that needs no key. The rotator issues the signed retirement from the new root, valid as long as cert-manager allows under it, removes the old objects, and stops publishing that step's document only when the old root has expired. The helper and app then remove their exact owned entries. On the default schedule, the old root expires at about that time anyway.

**Offline devices need no reinstall.** A device returning after cutover still trusts the old root, so it validates the server through the cross-certificate, or a chain of them when it missed several generations. It can recover its credential with the proof protocol, whose route needs no client certificate. It then fetches the trust document, and the helper applies each new root in order. This works as long as its step is still published and the old root has not expired. After that, it needs section 10.4.

**What a stolen rotator token can still do.** Read no key. It can ask the root the server's certificate is on for a CA certificate with a key of its own, under the next generation's cross-certificate name, because the design needs exactly that request and cert-manager's approver cannot tell it from the real one. That certificate signs anything a device or browser with that root will trust, so while the token lasts it is nearly as strong as the root key. It can also store the next root's Secret, which stops the next real transition until an administrator deletes it; rewrite the bundle's schedule, which the server's reconciler obeys; and delete what is older than the root that certificate is on. It cannot read, replace or delete an active key, move a leaf, create a Pod or Job, or touch another Secret. The token lives at most 15 minutes, in a Pod with no ingress that exists for seconds a day. Closing the rest needs a second party on every CA request, which means a CertificateRequest approver in cert-manager, a cluster-wide change, and a person or another identity on a process that is meant to need neither.

**Limits to state plainly:**

- A root change caused by a **leaked root key** is not protected by this. Whoever holds the key can sign cross-certificates too. Then every computer needs section 10.4's installer.
- Browsers and phones without a companion cannot be reached. With milestone G they get the cross-certificate on the browser path, so nothing breaks at cutover, and they need the new root by the time the old one expires. The web UI's banner and download make that one small manual step for those devices only.
- The rotator is the one automated process that ever holds a new root's key, in memory until the Secret holds it. That is why it runs separately, accepts nothing from the server without the active root's signature, and has pinned policies.
- `harness-local-ca` has `rotationPolicy: Never` and a renewal time of 2046-05-29, and its transition MUST finish before then. A later root has no renewal at all, and its transition MUST finish before it expires; the rotator starts 730 days ahead, and Settings warns from then. Root-expiration treatment differs across trust implementations; do not rely on a platform ignoring or universally rejecting an expired trust anchor. [R3–R4]

### 10.4 Trust repair

A device whose trust is intact but whose address or credentials are stale uses the Settings registration-file import of section 3.2, which needs no elevation.

A device that needs a root no installed root has authorized needs **a freshly downloaded installer**, run by the user, in repair mode. It shows the new root's fingerprint in its elevated step, and the digest and fingerprint on the Add device page can be compared as in section 6.2. It preserves the existing UUID/key on the same instance, ignores the file's new enrollment, rejects trust-generation rollback, and then uses registered-key recovery. A removed identity remains removed; trust repair does not reactivate it.

Do not silently accept a new root, disable TLS validation, or claim unlimited automatic recovery from arbitrarily obsolete trust.

## 11. Platform integration and privilege separation

### 11.1 Runtime identity and key storage

The enrolling OS user owns the desktop process and device key. They run setup themselves, and only the trust step elevates, so an administrator approving that prompt does not become the enrolling identity.

**Which binary may elevate is the critical rule.** The updater and any agent command running as this user can replace the version slots, so a later elevation prompt must never run one of them, or a server compromise could turn into machine rights through an ordinary-looking prompt.

- `trust-apply` runs only from a setup binary the user just downloaded and ran, at first install or in repair (section 10.4). It takes the certificate from that binary's own trailer, changes only that certificate in the machine root store and the machine-wide browser policy entries owned by this product, installs the trust helper (section 10.3), updates the ledger, and exits. If a registration-file install has no trailer, it shows the certificate's fingerprint in the elevated step for confirmation.
- `trust-remove` runs only from the administrator-only helper binary. It removes owned entries and, if chosen, the helper itself. It adds nothing.

Apart from these and the helper's scheduled run, nothing runs with machine rights, and per-user browser stores are handled afterwards, unelevated. The product never raises any other elevation prompt. If the user declines, connection stays blocked with `trust_approval_required`, and Settings tells them to run the setup file again, since an installed companion cannot raise that prompt itself.

Use protected native key storage where practical:

- Windows: CNG persisted keys, with appropriate per-user access; TPM support may be optional.
- Linux: a supported desktop secret store or a protected application identity store for the advertised environment. Check availability on Plasma over xrdp, where a secret-service session may not be unlocked at login. An owner-only file key is the documented lesser fallback if none is available; report which one is in use.

A key-store backend must expose signing without transmitting the private key to Harness. Hardware-backed support is optional. Do not log key material, inherit enrollment secrets into shell jobs, or deliberately expose them through model context or tool results.

Document the actual credential-store guarantees of each platform. Do not claim OS storage is a sandbox against unrestricted code running with that same user identity. Agent commands on a device run as that user, and can use its key.

### 11.2 Windows

- Install the root in **Local Machine → Trusted Root Certification Authorities** through native APIs, in the elevated step, with the helper's mark (section 10.3). The trust helper is a scheduled task running as SYSTEM.
- Run the tray, capture, input, and process tools in the interactive user session.
- Register per-user startup using the supported mechanism (`HKCU\...\Run`), an uninstall entry under `HKCU`, and a shortcut in the user's Start menu folder that runs the launcher, so the companion can be started again after Exit. None needs elevation. If the shortcut cannot be made, setup finishes and says so.
- Use Job Objects to track and cancel owned process trees, and ConPTY for `exec_interactive`.
- A non-elevated process cannot drive elevated windows or the UAC secure desktop; report that as a capability limit.
- Do not claim an ordinary service provides access to the user's interactive desktop. [R12]

### 11.3 Linux

- Use the distribution's system CA mechanism, elevated through `pkexec`: `/usr/local/share/ca-certificates` and `update-ca-certificates` on Ubuntu, `/etc/ca-certificates/trust-source/anchors` and `update-ca-trust` on Arch. The tool and its folder that exist decide, never the distribution's name. The trust helper is a systemd timer and one-shot service with strict sandboxing, as section 10.3 limits it.
- Use XDG autostart for user-session startup, and an entry in the user's XDG applications directory that runs the launcher, so the companion can be started again after Exit. If the entry cannot be made, setup finishes and says so. Hyprland and Sway start nothing from XDG autostart, so the Devices page gives the line for their own configuration.
- **X11 is supported** on Plasma. Capture through XShm and inject through XTEST, and verify both on `xorgxrdp` specifically, since that is one test session.
- **Wayland is supported** through `xdg-desktop-portal` and PipeWire. Select the path from what the session offers at runtime, never from the desktop's name:
  1. The RemoteDesktop portal, with ScreenCast: capture, input and clipboard in one grant (Plasma, GNOME).
  2. The ScreenCast portal alone, with the compositor's virtual keyboard, virtual pointer and data-control protocols (Hyprland, Sway): **direct control**.
  3. The ScreenCast portal alone: capture and recording. Input answers `capability_missing`.
- **The first desktop use on each machine shows the desktop's permission dialog**; a person must approve it. The state is `permission_required` until then, and the restore token persists the grant. Handle portal permission restoration only when granted; do not treat a restore token as universally valid forever.
- **Direct control is a person's decision at the device.** No dialog of the desktop's covers it, so it is off until somebody turns it on in the companion's own Settings. No message from Harness can turn it on or ask for it, no protocol field reports a request for it, and the setting stays on the device. It works only while the ScreenCast grant lasts, and turning it off takes effect before the next key or click. A repair keeps it; registering as a new device, or uninstalling, turns it off.
- **A lock is refused from every source that can report one**: the screen saver interface, logind's `LockedHint`, Hyprland's lock signal, and a known lock program running. When none answers, the state is unknown and said to be unknown. It is never reported as unlocked. Only the desktop's own lock screen (Plasma, GNOME) settles it with "unlocked": elsewhere another program such as hypridle can answer the screen saver interface without knowing every lock. The state is asked before every key, click and scroll, not once per text.
- **Text that a desktop cannot type is refused, not lost.** GNOME types only what its current layout has, so the error names the character and points to paste.
- Chrome on Dev-01 reads its roots from enterprise policy or the user's NSS database. Milestone 0 selects the mechanism that needs no manual step on Chrome 156, preferring the machine-wide `CACertificates` policy, which the trust step and helper can maintain.
- Preserve existing administrator/browser policies and account for package confinement. Detect the actual supported browser trust layout; do not assume one hard-coded NSS location. [R8]
- Resolve per-user browser stores/profiles in the enrolling user's context, not the elevated step's. Preserve file ownership and permissions.
- Verify the install directory is not on a `noexec` mount, because the installer and updater both execute from it.

A Linux tray is not universal. Use StatusNotifierItem where available, on both sessions, and provide the same actions through normal application launch when no tray host exists. [R14]

### 11.4 Browser trust and trust cleanup

Verify the advertised browser/OS combinations. Chromium-based browsers have platform-specific local-root behavior. Native TLS must independently use the intended trust configuration. [R8–R9]

Prefer mechanisms that follow the machine: on Windows, Edge and Chrome read the machine store, and on Linux, machine-wide policy that the helper maintains. Later roots then reach browsers with no per-browser work. Maintain a provenance ledger for installed roots and browser policy/database changes. Browser policy removal is not always equivalent to removal of a root already imported into a profile. Verify actual cleanup rather than merely deleting a policy entry.

The application should report “browser restart required” or pending OS trust approval where necessary.

## 12. Companion lifecycle

### 12.1 States

Use explicit states:

- Unconfigured.
- Trust/setup authorization pending.
- Registering with Harness (enrollment pending).
- Registered and connecting.
- Connected.
- Reconnecting.
- Certificate renewal/recovery pending.
- Update draining.
- Trust update pending.
- Agent stopped by the user. Independent of connectivity.
- Registration removed.
- Trust/bootstrap repair required.
- Exiting.

Connectivity and tool readiness are separate properties. A missing capture permission must not be reported as a generic TLS/network problem.

A locked, switched-away, or unavailable interactive desktop makes desktop tools unavailable while the device may remain online. End its desktop ownership and capture/recording; require a new acquisition and screenshot after readiness returns. Managed shell jobs may continue while WSS remains healthy.

### 12.2 Startup order

1. Enforce one instance per enrolled OS user across that user's graphical sessions.
2. Load protected configuration and identity.
3. Resume incomplete local enrollment/credential transactions.
4. Check that required trust is installed, and spool any pending trust document.
5. Renew/recover the client certificate if needed.
6. Connect and exchange capabilities.
7. Report update health to the launcher (section 18.1).
8. Begin heartbeats and tool dispatch.

First startup may complete enrollment instead of renewal. Do not start control before registration and TLS verification succeed.

A second graphical session must not concurrently reuse the identity. Report that the companion is running in another session; automatic cross-session takeover is outside the initial implementation.

### 12.3 Disconnection policy

For the initial implementation, a confirmed control-connection loss cancels active desktop operations, ends desktop ownership, stops recording, and cancels managed process jobs. Retain partial results and durable status for reconciliation.

Network cancellation does not undo previous effects. A process or application intentionally detached from management may continue; report the precise owned-work guarantee.

A server or proxy replacement is such a loss, so it ends the device's jobs: the next server lifetime reads how each ended and reports it interrupted, with its partial output, and nothing is replayed (A43). An interactive session is run-scoped as on Harness and also ends with its run, closed by the run or, from its row, by the server once the run is over. Between those rules and a start with no answer being asked about by call, no terminal is left running where nothing can reach it.

On reconnect, obtain a new session UUID, refresh observations, and query uncertain call/job status. Do not replay stale input or restart uncertain commands automatically.

### 12.4 Exit

Orderly Exit:

1. Atomically stop accepting work and reconnect attempts.
2. Cancel queued input, active desktop batches, and recording.
3. Release keys/buttons the agent holds.
4. Cancel owned jobs under one shared deadline: allow a 3-second graceful phase, then terminate owned process groups/jobs where supported, with a 5-second total local shutdown limit.
5. Close WSS, the Harness window and local UI/tray resources.
6. Exit without waiting indefinitely for the network.

Preserve local identity, startup registration, and system/browser trust.

Cancel jobs concurrently rather than adding a grace period per job. Stop recording frame acquisition immediately; allow encoder finalization during the graceful phase, then force-stop owned encoders where supported. Persist partial/unknown outcomes and exit without waiting for remote acknowledgment.

Do not configure a watchdog or updater to restart an intentional Exit. The launcher exits after handing off and does not monitor the running app.

## 13. Wire protocol and execution guarantees

### 13.1 Framing

Use UTF-8 JSON for bounded control messages and binary WebSocket messages for artifact chunks. TLS protects both. Do not base64-expand large recordings inside JSON.

Every call is routed over the already authenticated device connection. The payload cannot override the authenticated device.

Example call:

~~~json
{
  "protocol": 1,
  "type": "call",
  "session_id": "current-session-uuid",
  "call_id": "unique-call-uuid",
  "run_id": "harness-run-uuid",
  "origin": {"agent": "Claudia", "conversation": "Fix the build"},
  "method": "desktop.perform",
  "expires_at": "2026-11-02T18:01:00Z",
  "timeout_ms": 15000,
  "params": {
    "desktop_session_id": "desktop-owner-uuid",
    "frame_id": "captured-frame-uuid",
    "actions": [
      {"op": "click", "x": 420, "y": 270, "button": "left", "count": 1},
      {"op": "text", "text": "Hello"},
      {"op": "key_chord", "keys": ["ENTER"]}
    ]
  }
}
~~~

Terminal response:

~~~json
{
  "protocol": 1,
  "type": "result",
  "call_id": "unique-call-uuid",
  "status": "error",
  "error": {
    "code": "display_changed",
    "message": "The display layout changed after the referenced capture.",
    "may_have_executed": false
  }
}
~~~

`origin` is display data for the Activity window only and never affects behavior.

Terminal statuses: `ok`, `error`, `cancelled`, `unknown`. Include structured results on success and partial progress where relevant.

Other message types cover hello/welcome, heartbeat/ack, cancellation, job/output events, device state changes such as Stop Agent, notifications (section 3.4), and artifact headers/chunks. Freeze the selected schema in the generated definitions and reject unknown required fields/revisions rather than silently misinterpreting them.

Harness MUST check the encoded size of a call against the control-message limit before sending it, and fail the tool call with `request_too_large` before any effect. JSON escaping makes the encoded size larger than the argument bytes.

### 13.2 Admission and time

Require valid session, call ID, supported method, unexpired admission deadline, and bounds before starting an operation.

The admission deadline equals the call's RPC timeout: `expires_at` is at most `timeout_ms` after sending. Use wall-clock time for admission expiry and monotonic time for runtime/lease deadlines. The two clocks may disagree by up to 300 seconds either way (the bound credentials use): an admitted call gets its full `timeout_ms` from receipt, so a fast device clock neither refuses calls nor shortens them. Queueing consumes the operation's timeout; do not reset the timer on each queue check. Reject badly inconsistent clock/deadline state (more than that tolerance) with a useful diagnostic that says how far off this computer's clock is.

The outer RPC timeout covers admission, queueing, and that method's execution/response. A method that returns a background-job handle defines a separate job runtime. Cancellation is best effort once an effect has begun: report actual completion/partial progress, and do not turn an already completed result into a claim that the effect was undone.

The server supplies the session and run association. This is routing/scheduling state, not a new user approval system.

### 13.3 Durable duplicate suppression

For effectful calls, persist the call ID, stable request digest, method, admission expiry, execution state, terminal result metadata, and retained artifact references.

States: accepted, started, completed, error, cancelled, unknown.

Atomically reserve the call ID and commit its immutable request digest and admission expiry before execution. Commit `started` before attempting an external side effect. If journal persistence fails, do not execute. Concurrent duplicates resolve through the same unique record.

- Same ID and same semantic request: return existing state/result.
- Same ID with changed method/arguments: reject `duplicate_id_conflict`.
- A duplicate must not create another process or repeat an input batch.
- A started operation with no trustworthy final outcome after a crash becomes `unknown` unless it can be reconciled reliably.
- Expired/evicted output produces `result_expired`, not re-execution.
- Retain duplicate records at least until the request can no longer be admitted.
- Use a status query for previous calls after reconnect; do not resend an old-session effectful call under a new session.

After restart, cancel an `accepted` operation that never reached `started` without executing it. A `started` operation without a reliably recoverable outcome becomes `unknown`. Do not drain a persisted input/process queue automatically. A retry cannot extend the original admission expiry, and Harness never recycles a historical call ID as a new request.

Define the digest over method, normalized JSON arguments, run/desktop ownership, and execution settings using a deterministic serializer. Session routing metadata is handled separately; this digest is for conflict detection, not a cryptographic authentication substitute.

An artifact upload's `write_begin` and `write_end` are effectful, and the device journals them, but Harness keeps no row for them. A row exists to stop a retry becoming a second effect, and these cannot be retried into one: a transfer has one UUID, the device forgets it at `write_end`, and a repeat of the tool call starts a new transfer that a file already there refuses, or its expected digest does. An unanswered `write_end` is asked about by `call.inspect`, on the same connection or after a reconnect, and otherwise is `outcome_unknown` like any other call. An upload that ended before its `write_end` was sent wrote nothing, and its error says so. The publish itself is atomic, so a file is either whole or absent.

There is a crash window between an external effect and recording its result. This design provides duplicate suppression with explicit uncertainty, not exactly-once side effects, which matches `docs/architecture.md`.

**Unknown outcomes in a conversation.** When a device-targeted call has no terminal result, Harness runs `call.inspect` when the device is reachable. If the outcome is still unknown, or the device stays unreachable past the call's deadline, the tool receipt reports `outcome_unknown` with `executed: "unknown"`, as section 17.4 specifies. **The run continues, and the model decides**: it can tell the user, wait, or inspect the device later. Harness never repeats the call. This intentionally differs from the stop-the-run rule for uncertain sidecar acknowledgements, which exists because Harness must prove that its own processes are settled before continuing. A device's work cannot block anything on Harness, and a stopped run could not tell anyone what happened. The conversation is not quarantined, and the model's next run sees the device's current state in the status frame.

### 13.4 Scheduling

Do not run encoding, screen capture, or blocking child-process reads on the networking/heartbeat event loop. Bound all queues and prioritize cancellation/control over media output.

Reject overload explicitly. Never accumulate unbounded stale desktop actions while a model or network is slow.

## 14. Desktop operations

### 14.1 Ownership across observation and action

A mutex around individual clicks is insufficient: another agent could change the UI between an earlier screenshot and a later click.

Use one owner for the interactive desktop spanning the screenshot → model → action loop:

- `desktop.acquire` returns a `desktop_session_id` bound to run and current device session. Harness calls it on a run's first desktop tool use.
- `desktop.keepalive` refreshes ownership every 10 seconds while the model is reasoning, carrying the same session/run binding. It cannot extend an individual operation's timeout.
- `desktop.release` ends ownership, at run end or when the model finishes early.
- Lost control connection, run completion, lease expiry, Stop Agent, Exit, or revocation releases ownership and cleans up held input.
- Another run receives `desktop_busy` immediately, naming the conversation holding the desktop. There is no server queue: it would hide a wait the model can reason about, and needs its own bounds and cancellation. The model decides whether to wait with existing tools or do something else. Within one conversation, an agent and its subagents take turns instead (since 2026-12-30, [execution](../execution.md#nodes)).

`desktop.capture`, `desktop.perform`, and `recording.start` require a current `desktop_session_id` matching the authenticated session and run. Frames belong to that ownership and become invalid when it ends. `desktop.describe` does not require ownership.

On release, lease expiry, run completion, disconnect, desktop unavailability, or revocation, reject further operations from that owner, cancel its pending/active input, release held input, and stop acquiring recording frames before granting another owner. Encoder finalization may finish under its bounded shutdown deadline.

Serialize desktop work within that ownership. Independent shell jobs may run up to their limit; shell programs that alter the desktop are not magically isolated from it.

Ownership coordinates agents; it does not block the human's physical keyboard or mouse. Treat unexpected UI changes as requiring fresh observations.

### 14.2 Methods

- `desktop.describe`: displays, geometry generation, readiness, supported input features.
- `desktop.acquire` / `desktop.keepalive` / `desktop.release`.
- `desktop.capture`: selected display/crop and requested image bounds.
- `desktop.perform`: ordered bounded action batch and optional post-action capture.

Return capture metadata:

~~~json
{
  "frame_id": "frame-uuid",
  "display_id": "display-id",
  "display_generation": 17,
  "captured_at": "2026-11-02T18:00:00Z",
  "width": 1600,
  "height": 900,
  "mime_type": "image/png",
  "artifact_id": "artifact-uuid"
}
~~~

Use pixels in the exact returned screenshot as the native coordinate space. Retain its mapping to OS input units, including crop, resize, scaling, display rotation, and origin. Harness requests image bounds that fit the selected model's image limits (section 16.3), and the model acts in that image's coordinates.

Coordinate-bearing actions reference the captured frame. Reject changed/unknown geometry and out-of-range coordinates before input; never silently clamp. Handle secondary displays left of or above the primary and mixed-DPI layouts.

Revalidate frame ownership and display generation immediately before each coordinate-bearing action. A layout change between two actions stops the remainder and returns partial progress, even when the batch passed initial validation.

A frame ID establishes geometry, not a guarantee that application contents never changed. The model still needs fresh observations.

### 14.3 Actions

| Action | Contract |
| --- | --- |
| Move | Screenshot x/y coordinates |
| Click | x/y, button, click count, optional modifiers |
| Pointer down/up | Button; optional x/y moves to frame coordinates first, otherwise use current pointer position |
| Drag | Ordered path, button, bounded duration, optional modifiers |
| Scroll | Location; positive horizontal means right, positive vertical means down; explicit pixels or wheel-ticks units |
| Text | Literal Unicode string; no implicit Enter; `method` of section 15.3 |
| Key chord | Normalized supported key names |
| Key down/up | Physical/logical named key events with tracked ownership |
| Hold | Key/chord and bounded duration |
| Wait | Bounded, cancellable duration |

A string such as “CTRL+A” in a text action is literal text. Shortcuts use key actions. Do not convert every Unicode character into a guessed physical keycode; handle layout/IME limitations explicitly. Paste behavior is in section 15.3.

Advertise supported scroll units. Do not assume one wheel tick always equals a fixed pixel count in every application.

Prevalidate the whole batch's schema, bounds and total duration, including waits, holds, drags and an allowance for typed text. Reject a batch that cannot finish within its RPC timeout. Execute in order, stop on the first runtime failure, and return per-action progress plus failing index. Do not continue after permission/display failures.

Input submission is not proof that the target application completed the intended task. Return a fresh screenshot after a short action group when requested.

Track agent-held input and release it on graceful cancellation. Bound holds so an interrupted run cannot intentionally leave a key held indefinitely. Hard-kill cleanup limitations must be tested and documented.

The 10-second continuous-hold limit applies to separate key/button down/up actions as well as explicit hold/drag actions. Release automatically on expiry and report it. Keep supported key names, button values, and scroll units in the generated schema/capabilities.

## 15. Processes, input and device files

### 15.1 Methods

- `process.start`: executable, argv, device working directory, environment additions, runtime/output limits, optional PTY size.
- `process.inspect`: state, exit result, retained output by byte offset, termination reason.
- `process.stdin`: bounded input for a live job, up to one wire chunk per call, and explicit EOF/close.
- `process.resize`: PTY jobs only.
- `process.cancel`: cancel the managed job/process group.
- `file.stat`, `file.read` (by range), `file.list`, `file.search`, `file.write` (atomic, with optional expected SHA-256).
- `call.inspect`: reconcile previously submitted operations.

Example start parameters:

~~~json
{
  "executable": "<resolved-device-shell-path>",
  "args": ["<interpreter-specific-arguments>"],
  "cwd": "<absolute-device-project-path>",
  "env": {},
  "runtime_timeout_ms": 120000,
  "output_limit_bytes": 8388608
}
~~~

### 15.2 Process behavior

Resolve and advertise installed interpreters; do not assume PowerShell 7, Bash, or a particular path exists. Harness's exec routing selects the requested host interpreter and represents commands correctly for it.

Spawn with an executable and argument array. Use shell interpretation when the model requests a shell command, not merely as a way to concatenate process-launch arguments.

Run as the companion user without implicit elevation. The working directory and paths belong to that device. Do not fall back to the server container when a device is offline or lacks a tool.

Return a job handle promptly. Stream stdout/stderr with stream identity and monotonic offsets; report loss/truncation rather than hiding it. Bound memory and on-disk output.

The envelope `timeout_ms` bounds `process.start` until the job-handle response; `runtime_timeout_ms` starts at successful spawn and bounds the job itself. Persist the job handle and call-to-job association before returning success. Cancelling a completed start RPC does not cancel its job; use `process.cancel(job_id)`.

Retain an active job's call-to-job association until terminal status even after the original admission deadline, so a lost start response remains reconcilable while the job runs.

`process.inspect` accepts optional stdout/stderr byte offsets and a bounded output-byte count. Return retained chunks, next offsets, earliest retained offsets, truncation flags, and status. Offsets count raw bytes. Use base64 for bounded binary-safe output/input fields in JSON; decode text incrementally in Harness rather than treating each chunk as a complete UTF-8 string.

After the retention cap, continue draining stdout/stderr and discard excess bytes with explicit truncation. Stopping pipe reads can block the child. Retained output remains retrievable by offset after reconnect until its stated expiry, even when disconnect cancelled the job.

Distinguish running, exited, timed out, cancelled, failed-to-start, and unknown. Report exit code/signal and partial output.

Use Windows Job Objects or the relevant Unix process-group/job mechanisms for owned work. Do not confuse a recycled PID with the original job. Cancellation failure is reported; never claim that all external effects or deliberately detached work were undone.

### 15.3 Text and process input sizing

**The original 64 KiB value was arbitrary.** It was a round product default, and nothing in Harness, the OS or the protocol requires it. It also could not work, because a model's whole tool call, including JSON overhead, is capped at 65,536 bytes. These are the sizes chosen, each for its own reason:

| Layer | Size | Why |
| --- | --- | --- |
| Model tool arguments, whole JSON | 65,536 bytes | Existing `HarnessProviderLimits.MaxToolArgumentsBytes` |
| Text in one desktop batch | **61,440 bytes** | The most that fits in one call: `FileTools.MaxCallTextBytes`, which leaves the same 4 KiB for overhead. It approaches the 64 KiB target, and there is no reason to go lower. |
| Terminal input in one `exec_interactive` call | **16 KiB, unchanged** | See below |
| Wire `process.stdin` and output chunks | **64 KiB raw** | About 87 KiB of base64, comfortably within a control message. The wire keeps the original figure, so the companion needs no protocol change if a tool limit ever moves. |
| Wire control message | 256 KiB | Section 5.3. A 61,440-byte batch that fit through the tool-argument cap encodes to at most about 184 KiB of JSON, so it fits. |

**Why terminal input stays at 16 KiB.** It is the tool's existing limit on both nodes, and its one schema and description are shared with Harness. Raising it brings nothing: it is keystrokes into a terminal, where a canonical-mode line is limited to about 4 KiB regardless, `input_hex` doubles the size in the tool arguments, and `exec.command` has the same 16,384-byte limit. Bulk data belongs in a file: `node_copy` then `command < file`, or `file_create` at up to 61,440 bytes per call.

**How text is entered.** Keystroke injection is reliable at small sizes, but at 61,440 bytes it risks dropped events and would strain the 120-second RPC. So a text action takes `method: auto | type | paste`:

- `auto` types up to the 4 KiB threshold and pastes above it.
- `paste` sets the clipboard, sends the platform's paste chord, and restores the previous clipboard when safe, reporting if it could not. Text on the clipboard is visible to clipboard managers. An application may refuse paste, so `method: type` is available, and the model verifies with a fresh screenshot as always.
- `type` is prevalidated against the RPC timeout, using the platform's measured rate from milestone 0.

Larger input goes across several calls, in order, or by file. Harness does not split a model's input silently: a call over a limit fails with the limit named, so the model knows what happened.

Output limits reuse the existing tools' values: `exec` previews and spill markers, and `exec_interactive` results.

### 15.4 Local files and projects

A path on the companion is not available inside the server container, and vice versa. Harness must route file tools to the selected node (section 17).

A working directory is not a sandbox. Do not add a misleading “workspace-only” claim around unrestricted shell execution. Relative device paths resolve against the per-conversation node directory that `exec`'s `cwd` set, initially the user's home.

Use artifact transfers for screenshots, recordings, and files moved with `node_copy`. Do not expose arbitrary local paths as downloadable artifact handles.

## 16. Recording, artifacts and model-sized media

### 16.1 Recording

Methods:

- `recording.start`: display/crop, bounded duration, fps, dimensions, byte cap.
- `recording.inspect`.
- `recording.stop`: stop and finalize.
- `artifact.read` and `artifact.delete`.
- `artifact.write`: for pushing a file to the device, using the same framing and flow control in reverse.

Recording is a background job. It may run while the same desktop owner performs input. It must not block heartbeats, cancellation, screenshots, or shell status.

Default maximums are in section 5.3. No audio capture initially.

Use native capture APIs appropriate to the OS. Output MUST be an MP4, Matroska or WebM container with one video stream, because `media_view` accepts only those. Select the encoder in milestone 0 per platform: a system encoder where available, or a bundled one with its redistribution notices resolved. Do not assume the system already has FFmpeg, even though Dev-01 happens to have it.

Always enforce time and storage bounds locally. Finalize the container before reporting a complete artifact. Interrupted recordings are explicitly partial or failed. Stop owned encoder processes on cancel, disconnect, revocation, and Exit.

### 16.2 Artifacts and flow control

Artifacts have opaque UUIDs, MIME type, byte size, creation/expiry times, completeness state, and a content digest.

Transfer metadata in bounded JSON and content in binary chunks with artifact ID, offset, and expected length. Keep a bounded number of outstanding bytes; apply backpressure and prioritize control messages between chunks. Validate offsets, sizes, ownership, and final digest.

Make `artifact.read` a bounded range read: artifact UUID, offset, and a requested byte count no larger than one chunk. Announce the transfer UUID and range metadata, send the bytes, and finish the RPC after acknowledgment; Harness requests further ranges as needed. This avoids giving an entire video one RPC deadline. Use SHA-256 for the complete immutable artifact digest.

Each binary message is independently framed: protocol version (1 byte), transfer UUID (16 bytes), unsigned byte offset (8 bytes, big-endian), payload length (4 bytes, big-endian), then payload. Payload is at most 256 KiB; the fixed header adds 29 bytes. Require the declared length to match the message and its accepted read range before allocation/processing.

Acknowledgments name the transfer and advance through contiguous bytes actually received; reject an acknowledgment beyond bytes sent. The 4 MiB connection limit counts sent but unacknowledged artifact payload. Bound queued transport writes separately: submit at most one bounded artifact chunk, await transport progress, then check pending control/cancellation before submitting another. Do not enqueue the entire credit window into an unbounded socket/library queue.

Binary offsets and acknowledgment `next_offset` values are absolute offsets within the artifact. Initialize the acknowledged position to the requested range start; advance monotonically no farther than the end of bytes sent for that range. Duplicate acknowledgments never return credit twice. The range RPC deadline includes acknowledgment completion. If it expires with unacknowledged payload, end the connection through ordinary loss/reconnect handling so stale credit cannot accumulate.

Abandon transfer instances on disconnect. Retained immutable artifacts can be read again by offset through a newly authenticated connection. A connection too slow to satisfy liveness fails through the ordinary reconnect policy.

Do not base64-wrap a whole video in a control message. Do not allocate memory based on an unbounded declared length. Streaming must tolerate a slow consumer and disk exhaustion without hanging the control plane. A chunk the device's disk refuses is acknowledged like any other, its temporary file goes at once, and `write_end` answers `file_io_error`: one full disk fails one upload, not the connection and every job on it.

An upload cancelled part-way is aborted with `artifact.write_abort`, and none of its chunks still queued on Harness is sent after that.

Clean up expired artifacts and enforce the total quota. Artifact read failures after expiry must not restart the operation that created the artifact.

### 16.3 Media limits that follow the model

Today, every media input has one fixed 25 MiB ceiling (`AttachmentLimits.MaxFileBytes`), and each request has a 28 MiB encoded-media group budget. A 256 MiB recording could not reach any model. Replace the fixed ceiling with a value resolved per provider and model:

~~~
effective_limit(provider, model, modality) =
    min(adapter/model limit, operator override on the provider, deployment ceiling)
~~~

- **Adapter/model limit.** Each provider adapter declares its media limits next to its existing `SupportsImageToolResults` / `SupportsVideoToolResults` capabilities, using model-reported values where the provider exposes them. Where a provider publishes no limit, the value is unset.
- **Operator override.** A new provider configuration field sets the limit for a local server whose real capacity only its operator knows. This field is part of `ConfigurationJson`, so changing it starts a new continuation, as any provider configuration change does.
- **Default when nothing is known:** 25 MiB, today's value.
- **Deployment ceiling:** 256 MiB initially, matching the recording maximum. Milestone E measures it against the server's 4 GiB memory limit, because base64 and request assembly multiply it in memory, and lowers it if needed.

Apply this to:

- `media_view`, the MCP and resource live-supply paths, web uploads, and channel inbound media. `AttachmentLimits.MaxFileBytes` and its users split into the deployment ceiling and a per-model admission check. Files that are never sent to a model as media keep their current limit.
- The per-request encoded-media budget, which scales with the effective limit using the existing base64 formula.
- `MaxTurnBytes` (150 MiB before this change, below the ceiling; now twice the ceiling, 512 MiB) and the `message_attachments.byte_length` CHECK, which derives from the file limit. Uploads are stored as `bytea`, so the milestone E measurement includes reading and writing them.
- Kestrel's default 30,000,000-byte request limit, which no setting raises today: the upload endpoint sets its own limit through `IHttpMaxRequestBodySizeFeature`, as other endpoints do.
- `client_max_body_size` in `deploy/nginx.conf` and `proxy-body-size` in `HttpsAutomation`, which become the ceiling plus multipart overhead. The existing regression test against `AttachmentLimits.MaxMultipartBytes` follows.
- NGINX request buffering. It is on by default and would spool an upload to the web Pod's `/var/cache/nginx`, a 32 MiB `emptyDir`. Set `proxy_request_buffering off` for the upload route, and verify the ingress does not need the same, rather than enlarging a volume.
- The web composer, which gets limits from the provider model catalog. It accepts a file over the model's limit up to the deployment ceiling, says it will be compressed if still usable, and refuses anything over the ceiling before upload.

Rules:

- `media_view`'s description MUST NOT contain a number that varies, since descriptions are in the continuation fingerprint. It says limits follow the model, and the refusal states the actual limit.
- Selection can change after a file is staged. Re-check at model admission, and compress or refuse as below.
- A file over the limit is compressed if the result is still usable, and otherwise refused loudly (below). `docs/media.md` currently promises no transcoding, and changes with this.
- Native Codex and Claude Code accept images only, and llama.cpp admits images and video only when its server states the modality and can count it. Where a model cannot take images, `desktop_view` saves the capture and reports that the model cannot see it, and the desktop loop is unavailable in practice. Status MUST make that clear rather than let a model act blind.

**Compression when a file is over the selected model's limit.** The owner's rule is: compress if still usable, otherwise reject loudly.

| Kind | What compression may do | Usable floor | Never |
| --- | --- | --- | --- |
| Image | Re-encode, then downscale | Longest side at least 1,024 pixels, or the source's if smaller | Upscale, crop |
| Video | Lower bitrate, then resolution and frame rate | Shortest side at least 480 pixels and at least 5 fps, or the source's if lower | Trim. A video over the 120-second limit stays refused. |
| WAV audio | Downmix, resample | Mono 16 kHz PCM | Trim |
| Any other file | Nothing; it is not sent to a model as media | | |

These floors are chosen product defaults, in the central defaults. Compression also fixes dimensions over the current per-side and megapixel limits, since downscaling does not lose the file's meaning.

- **Where it runs.** In the exec sidecar, because decoding an untrusted video in full is riskier than the existing inspection, the sidecar holds no server secrets, and it keeps the work off the server container's voice CPU budget. No existing route fits: sidecar roots are agent, worktree or project setup, and an agent root would give hostile media that whole workspace. So this adds a **new root kind in the launcher**, a per-job media scratch directory outside every agent root, with a Landlock domain limited to it, network denied by Landlock where the node's kernel supports that plus `-protocol_whitelist file` as `VideoMediaReader` already uses, and its own memory and CPU limit (a cgroup if feasible, otherwise `-threads` and `-max_alloc`), because the sidecar's 2 CPUs and 3 GiB are shared with agent commands.
- **Bounds.** One job at a time across the server, at most 3 attempts stepping toward the floors, and a 120-second deadline, cancelled with its run. The model's turn waits, and the web UI shows compression in progress. A failed or unsettled job maps to `media_unusable_after_compression`; it MUST NOT take the foreground stop-the-run path that an agent command's uncertain settlement takes in `RunWorker`.
- **Verification.** The output passes the existing inspection, fits the limit, and meets the floors, or it is not used.
- **Original preserved.** The stored file does not change. The derived copy goes in a server-owned directory beside the workspaces and outside every agent root, because a Plan worktree is read-only and an agent could overwrite a file in its own root. The digest and limit are its cache key, and it is verified again on every use. A new retention service sweeps it after 7 days, and under a 2 GiB quota, oldest first; the same service owns the expiry in section 16.4.
- **Honest receipts.** A receipt states `compressed: true` with original and sent sizes and dimensions, so the model knows it may be missing detail. Compression applies to admission, not to desktop frames: `desktop_act` coordinates come only from `desktop_view`, which is fitted at capture.
- **Loud rejection.** If no attempt is usable, or the deadline passes, the tool or turn fails with `media_unusable_after_compression`, naming the file, the limit and the floor reached. This goes to the model as a tool result and to the web UI or channel as a visible error. A model with no path for the modality gets `model_lacks_modality` immediately, since compression cannot help. Nothing is dropped or truncated silently.

A file above the deployment ceiling is refused at upload, before any of this.

**Fitting device media to the model:**

- `desktop.capture` requests image bounds within the selected model's byte and pixel limits, downscaling on the device. The frame's coordinate mapping covers this.
- `recording.start` sets `byte_cap = min(256 MiB, effective video limit)`, and the encoder targets a bitrate from the cap and requested duration. At the cap, recording stops and finalizes as complete-to-that-point, and says so.
- If the current model has no video path, the recording is still allowed, up to the default limit. The receipt says the model cannot view it, and it remains available in the UI and to `attach_file`. Do not extract frames.

### 16.4 Media on Harness

Device captures are stored under the conversation root at `.harness/device-output/<execution>/`, following the MCP precedent `.harness/mcp-output/<execution>/`. They are supplied live through the existing media path and budget, and `media_view` can reopen them.

A successful capture would otherwise add to `tool_media_previews` indefinitely, and in a desktop loop that means many full-screen images in PostgreSQL. So device-capture files and their previews expire after 7 days (a runtime setting), and an expired preview shows as unavailable, as a pre-snapshot call does today. Diagnostics never contain screen content.

**Previews do not follow the raised ceiling.** `media_view` saves the whole file as its preview, and that table's 25 MiB CHECK stays. A larger file is viewed normally by the model, but its receipt says no preview was saved, and the UI offers the file itself. Otherwise each viewed large file would stay in PostgreSQL indefinitely.

## 17. Nodes and tool routing

### 17.1 Terminology and catalog

A **node** is where a tool executes: `harness`, the existing server-side execution sidecar, or one enrolled device. Provider-specific adapters are not needed: Harness tools are provider-neutral function definitions, and Codex's native computer use stays disabled (`CodexAppServerRuntime`). The same catalog serves every provider.

| Tools | Node behavior |
| --- | --- |
| `exec`, `exec_interactive` | Optional `node`. Device targets also accept `shell` and `cwd`, which are refused on Harness, where Bash at the workspace root is unchanged. |
| `exec_status`, `exec_cancel`, `exec_history` | No new parameter: the job or session ID already identifies its node. |
| `file_read`, `file_list`, `file_search`, `file_edit`, `file_create` | Optional `node`. Same content limits on both. Edits run on Harness as hash-checked read and write. |
| `node_copy` (new) | Moves one file between any two nodes permitted by the run's scope, through artifacts, within device artifact and storage limits. |
| `desktop_view`, `desktop_act`, `desktop_record` (new) | Device only. Optional `node`. If the call resolves to Harness, it fails with `node_required`. |
| Everything else, including `media_view`, `attach_file`, `git_*`, `diagnostics`, `code_navigate`, `playwright_*`, `web_*`, memory, cron, Cloak | Harness only; no `node` parameter. |

Each tool stays within the 640-token / 2,560-byte budget, which tests enforce.

**The catalog must not follow online state.** A catalog change alters the continuation fingerprint, which starts a new Codex thread and drops prompt caches. So:

- `HarnessToolCatalog.ForConversation` gains one more dimension, **node tools**, which appear when the conversation can reach a device: for a web or coding conversation, when any **active** device exists; for a bound or cron conversation, from the claim-time snapshot, when its fixed node is a device, an unrestricted binding following the web rule; for a subagent, by its parent's rule. Pending setups do not count, so an abandoned one changes nothing. A conversation fixed to Harness has no `node` parameters or device tools at all. The catalog changes only at owner events: the first completed enrollment, last removal, or changing a binding's or job's node. For unbound conversations it is checked at the same points as the language-tools dimension. Language packs set the precedent: such a change resets continuations once, including where a mid-run refresh or compaction sees it, and no run snapshot is added.
- Node names never appear in schemas. The admission-time runtime status frame (`RuntimeStatusFrames`) lists the available nodes with online state, default node and scope. A node going offline mid-window produces an explicit tool error, not a catalog change.
- This follows the existing rule that a denied tool stays advertised and its calls are refused.

### 17.2 Choosing the node

Resolution for each node-capable tool call:

1. An explicit `node` argument, if the run's scope permits it. Otherwise the call fails with `node_not_permitted`.
2. Otherwise the run's default node: the snapshot taken at claim.
3. A conversation with no selection defaults to `harness`.

**Sources of the default,** where the first matching row wins, resolved and snapshotted at run claim:

| Conversation | Default node set by | Scope of explicit `node` |
| --- | --- | --- |
| Subagent | Inherits its parent run's default and scope | Same as parent |
| Coding conversation | Harness for commands and files, since its worktree and git tools live there. The dropdown, named **Device**, chooses the device for everything else (since 2026-12-30; before, it was disabled). | Any device; Plan mode only for reading |
| Cloak-bound, including voice and sub-conversations | New binding option in Channel Bindings: **Tools run on**, default Harness | **None: fixed to the binding's node**, unless the owner turns off **Restrict to this node only**, then any device |
| Cron job's conversation | New option on the job in the Cron view, default Harness | **None: fixed to the job's node** |
| Web | **Node** dropdown in the conversation header, next to Provider, Model and Thinking | Any device |

**A binding or cron job is bound to its selected node**, except a binding whose owner has turned off **Restrict to this node only**, added 2026-11-04 at the owner's request, where the node is only the default and any device can be named. That option is on for every binding until the web UI turns it off. Only the web UI can change it, in the binding's or job's settings. Node-capable tools always run on that node, a different `node` value is refused even if it names Harness, and `node_copy` may only move files between that node and Harness, whose storage holds the conversation. Tools with no node concept, such as memory and `media_view`, keep running on Harness. This is also what keeps a binding safe: a web user chose to be on the LAN, but a Cloak participant did not get that decision. Without it, anyone on a Harness-bound binding's allowlist could tell the model to use the owner's desktop. Selecting a device on a `multi_user` binding shows a warning that everyone allowed on the binding can then run commands on that computer, and turning off **Restrict to this node only** on one warns the same for every device.

`cron_edit`, Cloak channel commands and all other model- or channel-facing paths get no node field, so neither a model nor a channel participant can change a default or scope.

**Dropdown behavior:** It follows the existing `conversation-selection-field` pattern, also while a run is active (since 2026-12-30): a run keeps the snapshot it was claimed with, so a change is safe and counts from the next one. It is saved through `PUT /api/conversations/{id}/node-selection`. Options are Harness and all active devices with their state, plus the current selection if it is revoked. In a bound or cron conversation it is read-only and shows the configured node. On phones it follows the existing header layout. The dropdown is hidden only when no active device exists and the selection is Harness, so a conversation left pointing at a removed device can always be changed.

**No silent fallback.** A selected node that is offline, revoked or lacking a capability fails the call with the errors of section 17.4. A revoked device stays selected and displayed as removed until the owner changes it, because switching a conversation to Harness on its own would run commands somewhere nobody chose. If it was the last device, the catalog no longer has `node`, and tool calls keep failing with `registration_removed`, whose message says the owner must change the selection. Only the owner can clear it.

### 17.3 Policy

Every node-targeted call passes `ToolCallPolicyChain` before dispatch, and the receipt names the node:

- **`project_storage`** applies only to Harness targets.
- **`plan_mode`** currently allows unknown tool names, and relies on Landlock to stop `exec` writing. Plan mode exists only in coding conversations, and a device has no Landlock. So in Plan mode, a device target is allowed only for what reads (since 2026-12-30; before, every one was refused): `file_read`, `file_list`, `file_search`, `desktop_view`, `desktop_record`, and `node_copy` from a device into the plans folder. `exec`, `exec_interactive`, file changes, `desktop_act` and other copies are refused. `exec_status`, `exec_cancel` and `exec_history` keep their existing behavior for a job started earlier in Build. The new tools MUST be listed explicitly, with a test that a new device tool cannot default to allowed.
- **Deny rules:** `tool` rules apply on every node. `shell` rules parse Bash only, and treat anything else as opaque, which is refused while any rule applies. Global defaults are seeded, so PowerShell on a device would always be refused. `path` rules are workspace-root-relative, and have no meaning on a device. Therefore **`shell` and `path` rules apply to Harness targets only**, and a device has no command or path rule in the first release. (Since 2026-11-07 a device has its own command and path checks instead, the [device protections](device-protections.md).) Settings → Rules and `docs/execution.md` MUST say so, because users could otherwise assume the seeded force-push rule covers a device. Deny rules are documented guardrails rather than the security boundary, and that remains true.
- **Landlock and the sidecar sandbox** do not exist on a device. Commands run with the user's full authority.

`docs/architecture.md` states that each conversation executes in one server-resolved root, and `docs/execution.md` builds on it. Both need an explicit exception for node-targeted calls.

### 17.4 Model-facing errors and behavior

**Every node failure is a normal tool result delivered to the model, so it can act on it:** tell the user, wait with `yield_until`, try another permitted node, or do something else. These failures do not stop the run, retry on their own, or fall back to another node. They use the existing failed-receipt path, for HTTP providers and native Codex/Claude Code callbacks alike, and the model-facing content follows the shape of today's `{"status":"refused",...}` receipts:

~~~json
{
  "status": "node_unavailable",
  "code": "device_offline",
  "node": "workstation",
  "executed": false,
  "retryable": true,
  "last_seen": "2026-11-02T18:00:00Z",
  "available_nodes": ["harness"],
  "error": "Node workstation is offline, last seen 4 minutes ago. Nothing was run. Tell the user, try again later, or use another permitted node."
}
~~~

- `executed` is `false` or `"unknown"`, and is what tells the model whether repeating a call is safe. For `"unknown"`, the message tells it to inspect first and not to assume either way.
- `retryable` is true for temporary states (`device_offline`, `desktop_busy`, `device_updating`, `identity_conflict`, `overload`) and false for ones the model cannot fix by waiting (`device_stopped_by_user`, `registration_removed`, `node_not_permitted`, `node_required`, `node_unknown`, `capability_missing`, `permission_required`). Messages for the second group say what the owner must do. For `device_stopped_by_user`, the message says a person stopped the agent on purpose, and the model should tell them rather than try another route to that computer.
- `available_nodes` lists only nodes the run's scope permits, so a fixed conversation never learns of other devices through it.
- Error text stays within the existing 1,000-character bound.
- A background job or interactive session whose device disconnects is reported the same way through the existing `exec_status` and wake paths, with its partial output, and with `steer_on_complete` honored.
- Offline state in the status frame is a hint from run admission. The call's result is the authority.
- In a channel, the model's reply is how a participant finds out, and the error tells it to say so plainly.

Screenshot frame dimensions and transformations are consistent between the tool and native backend. A JSON path to an image is not a visual observation: transfer image bytes, and supply them through the existing `HarnessImageInput` path.

Desktop tools return receipts with partial progress, cancellation and errors explicitly. A desktop action receipt treats on-screen content as untrusted data, as `media_view` does.

Video input is a separate capability, handled by section 16.3. Do not place video bytes in a screenshot-only tool result.

The existing Playwright integration controls the server's browser runtime. Native desktop input can operate the user's visible browser. Optional local Playwright/CDP integration is separate work; do not expose a public debugging port or assume the server's Playwright session controls the local browser. [R16]

## 18. Automatic updates, removal and uninstall

### 18.1 Automatic updates

Companions update themselves from their parent Harness, with no user action and no elevation.

**Source of updates.** The server image contains the payloads and their manifest (section 6.3). Harness offers exactly one version per platform/architecture: the one it carries.

**Versioning.** The companion version is its semantic version plus a hash of its source tree, including the lockfile. A Harness release that does not touch the companion source carries the same version, so several Harness releases a day do not churn every computer.

**Parent's version is authoritative.** The companion moves to whatever its parent offers, including a lower version after a Harness rollback. There is no anti-downgrade check, because that would strand a device after a legitimate rollback.

**Routes,** with a verified device certificate:

- `GET /api/companion/updates/manifest?platform=&arch=`: offered version, SHA-256, size, protocol range, OS minimum.
- `GET /api/companion/updates/{version}/{platform}/{arch}`: the payload, with range support.

These two routes use HTTPS rather than the WSS protocol, and their shape is **frozen permanently**. A companion too old to speak the current protocol can still update itself, which makes `protocol_unsupported` recoverable.

**Authenticity.** Mutual TLS to the configured origin, plus the manifest digest. There is deliberately no separate update-signing key: Harness can already run any command as this user through tools, so a key held by Harness would protect nothing, and a user-level update grants nothing beyond that. **This argument holds only while updates never elevate. That is a hard invariant.** An updater MUST NOT touch the system root store or the trust helper, or run anything elevated. Root changes reach machines only through section 10.3's cross-certificate rule. When a code-signing identity exists, the updater additionally requires the same publisher on the new binary.

**Sequence:**

1. Check at connect and every 6 hours. `welcome` also carries the offer, so a Harness release is noticed on the reconnect it causes.
2. If the offered version differs from the installed one and is not locally marked bad, download in the background to a staging directory, with bounded disk use, resumable by range and counted separately from the artifact quota. Reject a digest, size or platform mismatch.
3. Write the payload into a new versioned slot under the install directory, and make it runnable.
4. Wait for idle: no managed jobs, no desktop owner, no recording, no artifact on its way in or out, for 60 seconds. If the device stays busy for 2 hours after download, enter **Update draining**: reject new work with a retryable `device_updating`, and let current work finish within its own limits (a managed job runs at most 1 hour; an upload under way may still publish). An open Harness window holds the update for at most a day, because a message not yet sent would be lost with it; then the window closes with the old version and opens again with the new one.
5. Set the pending version, start the launcher, and exit normally under the section 12.4 steps.
6. The launcher starts the pending version and waits up to 120 seconds for its authenticated `Connected` report. Success: the pending version becomes current, and the old one is kept as previous. Failure, crash, or timeout: the launcher restores the previous version, marks the new one bad, and the device reports `update_failed` with the reason once connected.

A Harness outage must not cause a false rollback. The new version reports health to the launcher as either `Connected` or a clean "server unreachable" after loading its identity and configuration; both count as healthy. A crash, a failure to start, no report by the deadline, or a server rejection of its credentials or protocol counts as bad. Keep exactly two slots.

**Launcher.** The copy of the binary at the install root, which startup entries point to, run in its launcher role. It starts the current version, performs the check above only for a pending version, then exits. It never monitors the running app and never restarts it, so an intentional Exit stays stopped. Its behavior is kept deliberately small and stable, and the update flow replaces it only when the manifest says its contract changed, using rename-aside, since Windows cannot overwrite a running executable.

**Rules:**

- A stopped companion does not update. Exit stays Exit, and a later launch applies any pending update once connected and idle.
- A version that is ready but that Harness no longer offers is not installed, and a drain for it ends.
- An update never interrupts running work except under draining's rule above.
- Upgrade preserves device ID, local key, enrollment, trust generation, and the enrolling user's startup choice.
- Each OS user on a machine has their own install and updates independently.
- Failed checks and downloads retry with backoff and are reported, never silently repeated forever at full rate.
- The Devices page shows each device's version and update state, including `update_failed`.
- An updater-launched binary may behave differently from a browser download on Windows: SmartScreen's reputation check applies to files with Mark-of-the-Web, but Smart App Control and antivirus do not depend on it. If a slot cannot run, report `update_blocked` and stay on the current version. Do not remove the mark or otherwise attempt to bypass protection. [R22]

**Protocol compatibility.** Harness accepts its current and previous protocol revision. A protocol change therefore ships in a Harness release that still accepts the old revision. Companions update, and the old revision is removed in a later release. A deployment test enforces the overlap. A companion beyond the window gets `protocol_unsupported`, shows it in Settings, and updates by the frozen routes.

**Harness rollback.** Schema, cert-manager objects, the proxy Deployment, the LoadBalancer and the policy are additive, and rolling server and web images back leaves them in place. With a release predating this feature, companions see their routes unavailable and retry with backoff, no state is lost, and they resume once it returns.

**One exception:** older code's schema initialization adds a 25 MiB CHECK on attachments and stops startup when a row exceeds it. Rolling back past the media-ceiling change therefore first requires removing larger attachments before the old image starts, which is a production write needing the owner's authorization. The implementation limits the size by a trigger rather than a wider CHECK, so no constraint has to be rewritten by hand. The original multi-node site's runbook (`deploy/kubernetes/sites/home/README.md`) states exactly what holds.

### 18.2 Remove registration

Owner action:

1. Commit revoked state and a durable tombstone.
2. Reject subsequent renewal/recovery/enrollment retries for that identity.
3. Cancel/invalidate queued work.
4. Close active sessions and invoke normal owned-work cancellation.
5. Reject reconnect/resumption under any previously issued certificate.
6. Invalidate associated unused setup material.

Do not rely on certificate expiration or a CRL to enforce this application registration decision. Selections that reference the device behave as section 17.2 requires.

The companion displays registration removed, and stops automatic re-enrollment attempts and update checks. A new enrollment gets a new UUID.

Remote removal does not uninstall the application or automatically remove browser trust. Browser access and trust in the server are separate from the removed device identity.

### 18.3 Uninstall

- Stop the companion and owned work.
- Remove startup, the menu entry, all version slots, the launcher, the desktop's remembered screen permission, and app-owned data. The trust helper belongs to the machine and goes only with `trust-remove`.
- Remove the uninstalling user's device identity and app-owned temporary data.
- Preserve user projects and files created or modified during agent tasks.
- Attempt remote revocation when possible, but local uninstall must not depend on server availability.
- Offer removal of Harness trust, saying plainly that other users of this computer and their browsers may still rely on it, so the choice is the user's. This elevates once, through the helper's `trust-remove`.
- Preserve roots that predated this product or are owned by another deployment.
- Remove only exact owned trust/policy/database entries, and only roots carrying the helper's mark (section 10.3); account for browser profile imports.
- Report pending or declined OS trust-removal authorization.
- Remove the trust helper with the trust, under the same choice.

## 19. Errors and diagnostics

Use stable machine-readable error codes with concise user-readable messages. At minimum distinguish:

| Category | Examples |
| --- | --- |
| Bootstrap | setup_expired, setup_invalid, wrong_instance, https_required |
| Enrollment | enrollment_conflict, enrollment_revoked, registration_required, issuance_pending |
| Credentials | key_unavailable, certificate_invalid, certificate_expired, clock_error |
| Trust | server_untrusted, hostname_mismatch, trust_approval_required, trust_repair_required, trust_helper_outdated, root_transition_blocked |
| Connection | server_unreachable, protocol_unsupported, identity_conflict (temporary), registration_removed |
| Update | update_failed, update_blocked, device_updating (temporary) |
| Node routing (model-facing, section 17.4) | device_offline, device_stopped_by_user, capability_missing, node_not_permitted, node_required, node_unknown |
| Owner API | cross_origin_refused, host_refused |
| Desktop | permission_required, no_interactive_desktop, desktop_busy, display_changed, coordinates_invalid |
| Jobs | executable_missing, cwd_invalid, job_limit, output_truncated, termination_failed |
| Calls | request_expired, request_too_large, duplicate_id_conflict, cancelled, outcome_unknown, result_expired, overload |
| Media | artifact_expired, storage_limit, recording_failed, media_incomplete, media_unusable_after_compression, media_over_ceiling, model_lacks_modality |

Use retries for temporary connectivity only. Permanent registration/trust/permission errors should not become infinite silent retry loops.

Record bounded diagnostics: instance/device/session/call IDs, operation names, timestamps, error codes, certificate serial/expiry, versions and trust revision. Exclude private keys, enrollment secrets, proof tokens, raw command contents by default, screen content, and environment secrets.

A diagnostics export should show enough metadata to distinguish browser trust, native TLS trust, expired device identity, clock problems, absent desktop permissions and update state.

## 20. Implementation sequence

Complete dependency-ordered milestones; retain one canonical implementation.

### Milestone 0 — Proofs before dependence

Each is a real, recorded demonstration. Those that touch the cluster use a temporary namespace or host, need the owner's authorization, and are cleaned up afterwards.

- cert-manager v1.20.2 signs a P-256 CSR with a URI SAN through a CA Issuer. The leaf has the requested usages, and `AlreadyExists` on a repeated name behaves as section 5.2 assumes.
- The admission policy refuses every out-of-profile request from the ServiceAccount.
- A CertificateRequest for `harness-device-issuer` from a Secret-less ServiceAccount works with the auto-approver.
- A cross-certificate from a CertificateRequest with `isCA: true` has the same subject and key identifier as the self-signed successor, and path building through it works in rustls, Windows and OpenSSL. If cert-manager cannot produce it, section 10.3 reopens.
- NGINX 1.31.8, with the block of section 8.2: a device leaf with its chain is verified, no certificate gives `NONE`, a foreign certificate is refused, and client-sent identity headers are replaced.
- The watcher reloads on a renewed certificate and on a changed trust bundle, with no dropped WebSockets, and starts cleanly before any certificate exists.
- A WebSocket survives the proxy under 10-second heartbeats for hours.
- The companion address is free outside Kubernetes, and Cilium gives it to the Service. The server Pod cannot reach it.
- Plasma Wayland on Dev-01: portal capture, input and clipboard with a real or virtual session, and whether a restore token avoids repeat prompts.
- Which mechanism makes Chrome 156 trust the root on Dev-01 with no manual step.
- The trust helper applies a test root as SYSTEM and as root, refuses every invalid document, and works with a spool writable by users. On Ubuntu 26.04, list the paths `update-ca-certificates` and its hooks write.
- The new media root kind: Landlock confines ffmpeg to its scratch directory in the sidecar, and network denial works on this node's kernel.
- Keystroke and paste text entry rates on both platforms, which set the section 15.3 threshold.
- A Rust companion cross-compiled for Windows from the Docker build runs on the workstation, showing a tray, capturing the screen and injecting input.
- The same on Dev-01's Plasma X11 session over xrdp, including a usable key store and an encoder choice.
- A setup binary with a trailer runs on both, and on Windows the warning behavior and Defender result are recorded.

**Gate:** No unresolved assumption about signing, proxying, issuance or root replacement. Any failed proof reopens section 5 or 8 before later work.

### Milestone A — Contracts and owner API

- Generated wire schemas, errors, limits and persistence migrations.
- `ApiProxyKeyGate` second key, the origin gate, and `AllowedHosts`.
- The companion proxy, LoadBalancer, cert-manager objects, Settings → HTTPS companion hostname, RBAC, admission policy and network policy, with `DeploymentConfigurationTests` updated.

**Gate:** The owner API behaves unchanged for same-origin use, cross-site and rebinding requests are refused, and A08, A49, A50 and A51's request cases pass. A51's setup-download case passes in milestone B.

### Milestone B — Enrollment and renewal

- Setup creation, personalized download, manifest validation, and enrollment.
- Local key storage and transaction recovery.
- Root installation, browser trust and **the trust helper** on both platforms. It ships in every install from the start, because adding it later would need an elevation on every machine.
- Registered-key certificate renewal and expiry recovery.

**Gate:** Fresh install, lost enrollment response, revoked identity, wrong hostname, and expired-client recovery pass.

### Milestone C — Native lifecycle, device management and updates

- Tray with state icons, Activity, Settings, Stop Agent and Exit, and per-user sign-in startup.
- Authenticated WSS, capabilities, heartbeat, reconnect, and online state.
- Device list/details/removal.
- Duplicate-session handling and companion hostname propagation.
- **Automatic updates and the launcher, early,** so every later companion change can be delivered through them and the path is exercised throughout development.

**Gate:** Sleep, disconnect, Exit, Stop Agent, rename, duplicate hostname, removed-device reconnect, and update success, rollback and protocol-window behavior are correct.

### Milestone D — Host tools and node routing

- Process jobs, output, stdin, PTY, timeouts, cancellation, and device file methods.
- Durable duplicate suppression and unknown-outcome reporting.
- Node resolution, tool catalog dimension, status frame, dropdown, binding and cron options, policy chain changes, and the model-facing errors of section 17.4.
- Desktop ownership, captures, coordinate mapping, input, and cancellation.

**Gate:** Real local project execution and complete screenshot/action/screenshot loops work on each advertised desktop backend, through a real provider, selected by dropdown and by binding.

### Milestone E — Media and lifecycle completion

- Bounded recording/artifacts/backpressure, and `node_copy`.
- Per-model media limits across all named surfaces, with the memory measurement, and compression with its floors, launcher root kind and retention service.
- The root transition reconciler, generation-aware `HttpsAutomation`, the root rotator with its RBAC and policy, and a full rehearsal with a throwaway root and compressed window on both test machines.
- Trust cleanup, uninstall, diagnostics, restore runbook.

**Gate:** Recording cannot starve control, oversize media is compressed or loudly refused, the ceiling is measured, and the rehearsal needs no human action at all.

### Milestone F — Release validation

- Execute the acceptance matrix against packaged artifacts, not only debug binaries.
- Preserve concise evidence for each supported platform/browser/backend.
- Confirm generated downloads contain the correct configuration and no shared private keys.
- Publish operator setup and user recovery instructions consistent with actual behavior.
- Update `docs/` for everything named in sections 1.2, 8, 16.3 and 17.3.
- Do not advertise unvalidated architectures or browser packages.

### Milestone G — Browser HTTPS on Harness NGINX

Owner-confirmed, and independent of the companion. This removes ingress-nginx from Harness entirely, since Harness then relies on one reverse proxy it ships and patches itself. Matrix still uses that controller, which remains a separate matter. Serving TLS on the new address ships first; the Ingress is removed only after the owner has moved the DNS record, so the browser path is never without a working route.

- `harness-web` gains a TLS listener using the `harness-tls` Secret and the same watcher, with `harness-web-lan` adding port 443. Port 80 stays for LAN recovery.
- The owner moves the browser hostname's DNS record from the ingress controller's address to `harness-web-lan`'s.
- `HttpsAutomation` stops managing the Ingress, and the Role and admission policy lose their Ingress verbs. `proxy-body-size` becomes NGINX's setting.
- Browsers and phones get the cross-certificate chain during a root transition.

**Gate:** A browser on the new address sees the same certificate, and rollback (restoring DNS and the Ingress) is tested and recorded.

## 21. Acceptance tests

Use real OS integration tests for capture/input, key stores, installers, and browser trust. Use protocol/state-machine tests for failure injection and race conditions. Do not substitute implementation-mirroring unit tests for the integration guarantees. Platform rows apply to Windows x64 and Dev-01's Ubuntu 26.04 Plasma X11 session.

| ID | Scenario | Required result |
| --- | --- | --- |
| A01 | New configured installation | Trust authorized, local key created under correct user, one registration, connected |
| A02 | Generic installer and Settings import | Same backend and manifest; no manual key/certificate assembly |
| A03 | Repair file naming an unknown root without a valid cross-certificate | Not applied; directed to a fresh installer; existing identity intact |
| A04 | Lost enrollment/renewal response, including return after its cached leaf expires | Same UUID/key preserved; immutable result reconciled, fresh renewal operation when necessary |
| A05 | Crash before/after token binding or issuance, including expiry during a bound operation | Resumable exact transaction; expired unbound token rejected; no consumed-token dead end; repeated issuance reads the same CertificateRequest |
| A06 | Consumed setup on another computer | Different key rejected; no cloned identity |
| A07 | Expired old installer over valid install | Valid installed identity/trust preserved; actionable setup error for enrollment; repair still possible |
| A08 | Browser access before and after client certificates exist | No client-certificate request or chooser on the browser hostname |
| A09 | Missing/wrong/revoked certificate, foreign CA, leaf from the root directly, wrong registry key, unknown serial, or ambiguous device SAN | Upgrade denied before any tool dispatch |
| A10 | Wrong DNS name or unknown server root | Connection denied; no insecure retry |
| A11 | Duplicate hostname and later rename | Distinct UUIDs remain distinct; name update preserves registration; node labels stay unambiguous |
| A12 | Sleep, broken Wi-Fi, server restart | Same device reconnects within the 5-second probe when the old session is dead; status accurate |
| A13 | Old socket closes after replacement | New session remains online |
| A14 | Simultaneous identity use | Live session answering the probe survives; new session gets temporary `identity_conflict`; replacement permitted after old session ends |
| A15 | Device leaf expires while offline | Registered-key recovery obtains fresh credential; no expired-cert control access |
| A16 | Recovery proof wrong nonce/audience/CSR/key, substituted CSR bytes, or replay | Rejected; actual CSR digest checked; no identity/key substitution |
| A17 | Revocation races with issuance | Commit check prevents revival; all subsequent access denied |
| A18 | CSR with extra SAN, extra extension, wrong subject or wrong key type | Rejected by Harness before a CertificateRequest exists |
| A19 | `harness-device-ca` renews while leaves exist | Old and new leaves both connect; next renewal returns the current chain |
| A20 | ServiceAccount requests a CA, a `serverAuth` leaf, another issuer, or an over-long duration | Refused by the admission policy |
| A21 | cert-manager unavailable during enrollment and renewal | `issuance_pending` is retried; existing connections unaffected; completes after return |
| A22 | Fresh installer in repair mode on a device with a lost trust path | Same-instance repair preserves UUID/key, ignores new enrollment token, then recovers credentials |
| A23 | Supported browsers on both platforms | Private HTTPS trusted after setup, including relevant profiles |
| A24 | Native TLS with installed root | Companion uses/reloads intended platform trust, not only bundled public roots |
| A25 | Existing browser policy and UAC/pkexec approved by a different administrator | Unrelated policy preserved; correct enrolling user's stores updated; identity stays with the desktop user |
| A26 | Root uninstall, including helper removal | Exact owned entries removed where authorized; shared/preexisting roots retained |
| A27 | Two conversations use one desktop; owner releases/expires during recording | Ownership spans reasoning; second gets immediate `desktop_busy`; frames/input invalidated and capture stops before next owner |
| A28 | Mixed DPI, negative display origin, rotation, crop/resize | Correct physical target and reverse mapping |
| A29 | Geometry changes after capture or between two batch actions | No action uses stale mapping; remaining batch stops with partial progress |
| A30 | Unicode/emoji/layout/IME and shortcuts | Literal text and keys remain distinct; unsupported cases explicit |
| A31 | Cancel during drag/key hold/wait | Batch stops; tracked input released; no indefinite hold |
| A32 | Host and container contain same path | Selected node executes; no fallback in either direction |
| A33 | Missing shell/cwd and process failure | Correct host diagnostic; no substitute execution |
| A34 | Child continues writing beyond output cap, then reconnect | Pipes keep draining; bounded output/truncation; retained bytes recoverable by offset |
| A35 | Concurrent duplicate, lost response, or admission-journal write failure | No duplicate effect; durable reservation precedes effects; persistence failure executes nothing |
| A36 | Same call ID with altered request | Explicit conflict |
| A37 | Crash after accepted, or after side effect before final persistence | Unstarted work cancelled; unreconciled started work unknown; neither automatically repeated |
| A38 | Cancel/Exit/disconnect with four jobs plus recording | Shared 3-second grace/5-second shutdown deadline; partial/termination outcomes accurate |
| A39 | 60-second recording and slow transfer | Input/heartbeat/cancellation remain responsive within limits |
| A40 | Disk full or encoder failure | Partial/failure status; usable control connection; bounded cleanup |
| A41 | Exit during work, then launcher/update activity | Local shutdown deadline met; control remains stopped until launch/sign-in |
| A42 | Update while idle | New version connected; keys, registration, trust generation and startup preference preserved; no elevation prompt |
| A43 | Server and proxy Pod replacement, including a release | Same registry, consumed setup and revocations; device work reported interrupted; devices reconnect |
| A44 | Database restored from a stale backup, then the runbook | Registrations and unused setup credentials invalid; re-enrollment works; a leaf newer than the database is refused |
| A45 | Tampered manifest trailer; substituted installer | Corruption detected; a digest comparison on the page reveals substitution. The test records that an unverified substitute is *not* detected, as section 6.2 states |
| A46 | No tray host, missing permission, lock/unlock, second graphical session | All tray actions reachable; accurate online/readiness; no concurrent reuse of identity |
| A47 | Unsupported protocol/oversized or malformed messages | Bounded rejection; no tool side effect or uncontrolled allocation |
| A48 | Uninstall while offline | Local removal completes; server record remains manageable; user projects preserved |
| A49 | Forged identity headers from the LAN, directly to the companion proxy, through the plain web proxy (including mixed-case and percent-encoded `/api/Companion/connect`), and from an agent command in the server Pod | Replaced at the companion proxy; 404 on the web proxy; no route from the Pod; the companion key absent at the server |
| A50 | Companion key on an owner route; owner key on a companion route | Both refused |
| A51 | Cross-site `POST` on HTTPS and on the plain-HTTP origin, DNS-rebinding `Host`, setup download over plain HTTP; same-origin use on a non-default port; loopback `curl`; Kubernetes API outage | Cross-site cases refused with stable codes; web UI, Compose and non-browser clients unaffected; outage causes no `host_refused` |
| A52 | New Harness release with a new companion version | Companions update unattended; Harness release without companion changes causes none |
| A53 | New version crashes at start or cannot run | Launcher restores previous version; `update_failed` shown; no retry loop on that version |
| A54 | Update available during a running job, and continuously busy device | Job finishes first; draining after the trigger; `device_updating` is retryable |
| A55 | Companion outside the protocol window | `protocol_unsupported`, then updates through the frozen routes and connects |
| A56 | Harness rolled back to a lower companion version, and to a release predating the feature | Companion moves to the offered version; backoff with no state loss in the second case |
| A57 | Exit with a pending update | Stays stopped; applies only after a later launch |
| A57a | Certificate renewed under a live connection; companion hostname changed in Settings, with and without its DNS record | Proxy reloads with sockets intact and `hello` reports the new certificate; companions move only after verifying; missing DNS is reported, and the old name keeps working |
| A58 | Conversation dropdown set to a device | `exec` and file tools run there without `node`; explicit `node: harness` still reaches Harness; selection locked during a run |
| A59 | Binding or cron job left at Harness | No device tools or `node` parameter are advertised; a raw call naming a device gets `node_not_permitted`; no channel command or `cron_edit` can change it |
| A60 | Binding or cron job set to a device, including voice and multi-user | Tools run there; warning shown for multi-user; another device and `harness` are refused as `node`; changing it in the web UI takes effect at the next run |
| A61 | Selected device offline or revoked, from each provider path | The model receives the section 17.4 receipt, the run continues, and its reply can report the problem; no Harness execution; selection displayed as removed |
| A62 | Device comes online and goes offline during a conversation | Tool catalog and continuation fingerprint unchanged; status frame updates at next run |
| A62a | Node failure with an unknown outcome, and a background job's device disconnecting | `executed: "unknown"` reaches the model; nothing is repeated; the job reports partial output through `exec_status` and its wake |
| A63 | Plan mode with device tools | Only what reads is allowed on a device, and a copy from it into the plans folder; commands, changes, input and copies onto it are refused; existing job status still works; a new device tool without a policy entry fails a test |
| A64 | Seeded deny rules, PowerShell on Windows | Runs on the device; same rule still refuses on Harness; receipt names the node |
| A65 | Device unreachable during a foreground call | `outcome_unknown` to the model after a `call.inspect` attempt; run continues; conversation not quarantined |
| A66 | Model with a 10 MiB video limit, and one with no video path | Recording capped and viewable in the first; clear receipt in the second; no frames extracted |
| A67 | Model switched after staging a large file; upload over the selected model's limit; upload over the ceiling | Compressed for the model if usable, with honest receipt and original kept; refused before upload over the ceiling |
| A67a | File that cannot meet its floors, or whose compression times out; hostile media file | `media_unusable_after_compression` to the model and in the UI; nothing sent or dropped silently; hostile input stays confined to the sidecar scratch |
| A68 | File at the deployment ceiling through every proxy, into `bytea` storage and into a provider request | Accepted within the server's memory and the proxies' disk limits, with the measurement recorded; no preview saved above 25 MiB |
| A69 | Device capture retention | File and preview expire on schedule; expired preview shows unavailable; other media unaffected |
| A70 | Terminal input over 16 KiB; desktop text over 61,440 bytes; 60 KiB of text with `auto`, `paste` and `type` | Over-limit calls refused with the limit named and nothing partly done; large text pasted with clipboard restored; `type` refused if it cannot finish in time |
| A71 | Full root transition with a throwaway root and compressed window, started by the rotator's schedule | No human action at any point; root, new credentials and acknowledgments on both; old-root client authentication ends at cutover; no reinstall |
| A72 | Device offline through the whole transition, returning after cutover | Validates through the cross-certificate, recovers its credential, helper applies the new root, no reinstall |
| A73 | Helper offered: no valid cross-certificate; a lower, equal or skipped generation; unsigned generation claims; a cross-certificate signed by the device CA rather than a root; unsigned retirement; a symlink or link swap in the spool; an oversized file. A compromised server trying to get a CA from cert-manager | All refused, with no store change and nothing deleted through the spool; the policy refuses the request |
| A73a | Replaced version slot, or an agent command, trying to obtain elevation; `PUT /api/https` after cutover | No elevation path exists from a slot; the leaf stays on the new generation and no superseded root reappears |
| A73b | Device that missed two generations | Applies both steps in order, with no reinstall. A second real transition starts without waiting for the first root's expiry |
| A76 | Rotator: run on a day with nothing due; killed mid-transition at each step; asked for any root's key, a Secret beyond the next generation, or an unpinned object; server ServiceAccount trying to create a Job, read a root, or start a transition through the bundle | No-op; resumes correctly with the one key that exists, and nothing published depends on a lost one; all refused |
| A77 | Stop Agent during a job, a recording and desktop control; then a new call; then restart; then Resume Agent | Work stops within the shutdown deadline, held input released, the model gets `device_stopped_by_user`, the state survives restart, Resume restores service |
| A78 | Tray icon and Activity window across idle, command, desktop control, recording, stopped and disconnected states | Icon and live view accurate on all backends; Activity has no controls; nothing from it reaches disk or diagnostics |
| A79 | Capture, input, text and paste on both X11 and Wayland, including portal denial and restore after restart | Same tool behavior; `permission_required` until approved; a granted token avoids a repeat prompt |
| A74 | Cutover whose new certificate cannot be issued | Blocked, reported, old chain still serving, no trust removed |
| A75 | Leaked-root procedure | Fresh installer in repair mode, fingerprint shown in the elevated step, identity preserved |
| A80 | One web conversation on Harness asked to do something on each of the owner's computers, with one of them online and then offline; the same request in a cron or binding conversation | The model reaches each device by its own `node` choice, in its own shell, with no node named in the prompt and the default unchanged; offline gives `device_offline`, the rest is done and the person is told; a bound or cron conversation reaches only its fixed node, unless a binding's owner turned off **Restrict to this node only** |
| A81 | Exit, then start the companion from the Start menu or the application menu | The entry is there after setup and repair, shows the icon, starts the companion, opens Harness while it runs, and is gone after uninstall |
| A82 | Open Harness, sign in, close the window, open it again; then without the web engine | The window shows Chat and is still signed in; no window process is left while it is closed; without the engine the browser opens and the reason is told once |
| A83 | A turn ends with the Harness window focused, behind another window, minimized and closed, and while the computer is offline; a click on each notification | Nothing from the desktop while focused; otherwise one notification, whose click shows that conversation; after time offline at most one |

Exercise timing/race cases with deterministic fault injection around commits, writes, socket replacement, and process completion. Broaden tests only to resolve a concrete failure or validate an advertised platform.

## 22. Completion criteria

The implementation is complete when:

- All fixed user-facing decisions in section 1 are present.
- Each advertised platform has a real packaged, validated installation path.
- The bootstrap arrangement is documented truthfully and the unsigned state is visible.
- System-wide and supported-browser trust are verified.
- Routine renewal, expired-client recovery, companion updates, hostname changes and root replacement all propagate automatically, with what cannot be automatic stated.
- Device removal blocks connections, renewal, recovery, updates and stale work.
- Exit actually stops tool control while preserving future launch.
- Native tools operate against the selected node with correct coordinates, process lifecycle, cancellation, and bounded media transfer.
- Tools default to Harness, and node selection works through the dropdown, the binding option, cron and the `node` argument, with no fallback. Bindings and cron jobs stay bound to their node. Node failures reach the model.
- Media limits follow the selected model, oversized media is compressed if usable or loudly refused, and real observations reach the model through its supported path.
- Owner API CSRF and rebinding protection are active.
- Identity survives upgrade/restart; the restore procedure is documented and tested.
- No hidden Certbot dependency, certificate-generation UI, shared device key, insecure TLS bypass, elevated updater, CA key on the server, root accepted without authorization from the installed root, or automatic execution-target fallback was introduced.
- Acceptance evidence is attached to the project and remaining unsupported environments are explicitly excluded from the release selector.

## 23. Primary references

References ground protocol/platform behavior. Product defaults and route names in this document are Harness design decisions. R20–R24 were checked on 2026-11-02. R1–R19 are carried over from the original draft and were not re-checked; verify them when their area is implemented.

- **R1 — TLS 1.3:** [RFC 8446](https://www.rfc-editor.org/rfc/rfc8446.html). Endpoint authentication, client certificates, traffic protection, resumption, and early-data replay considerations.
- **R2 — Server identity verification:** [RFC 9525](https://www.rfc-editor.org/rfc/rfc9525.html). DNS/IP service identity and hostname matching.
- **R3 — X.509 PKI:** [RFC 5280](https://www.rfc-editor.org/rfc/rfc5280.html). CA/leaf profiles, certification paths, validity, and authenticated trust-anchor distribution.
- **R4 — CA hierarchy and rotation:** [Smallstep production guidance](https://smallstep.com/docs/step-ca/certificate-authority-server-production/). Intermediate chain continuity and root migration.
- **R5 — Certificate requests:** [RFC 2986](https://www.rfc-editor.org/rfc/rfc2986.html). PKCS #10 request structure and proof through request signatures.
- **R6 — Signed renewal messages:** [RFC 7515](https://www.rfc-editor.org/rfc/rfc7515.html) and [RFC 8725](https://www.rfc-editor.org/rfc/rfc8725.html). JWS and strict algorithm/type/audience/key validation.
- **R7 — Renewal precedent:** [Smallstep certificate renewal](https://smallstep.com/docs/step-cli/reference/ca/renew/). Alternative authentication when ordinary mTLS is unavailable; after-expiry renewal is an explicit policy.
- **R8 — Browser trust:** [Chromium Root Store FAQ](https://chromium.googlesource.com/chromium/src/+/main/net/data/ssl/chrome_root_store/faq.md), [Chromium Linux certificate management](https://chromium.googlesource.com/chromium/src/+/main/docs/linux/cert_management.md), [Mozilla CA setup](https://support.mozilla.org/en-US/kb/setting-certificate-authorities-firefox), and [Firefox certificate policy](https://firefox-admin-docs.mozilla.org/reference/policies/certificates/).
- **R9 — Native trust integration:** [rustls-native-certs](https://github.com/rustls/rustls-native-certs) and its platform-verifier guidance. Platform trust loading/reloading must be deliberate.
- **R10 — macOS distribution (deferred):** [Notarization](https://developer.apple.com/documentation/security/notarizing-macos-software-before-distribution) and [custom notarization workflows](https://developer.apple.com/documentation/security/customizing-the-notarization-workflow).
- **R11 — Windows package integrity:** [MSIX chain of trust](https://devblogs.microsoft.com/insidemsix/msix-chain-of-trust/) and [Windows Installer digital signatures](https://learn.microsoft.com/en-us/windows/win32/msi/digital-signatures-and-windows-installer).
- **R12 — Interactive session and startup:** [Windows interactive services](https://learn.microsoft.com/en-us/windows/win32/services/interactive-services), [Windows Run keys](https://learn.microsoft.com/en-us/windows/win32/setupapi/run-and-runonce-registry-keys), [XDG autostart](https://specifications.freedesktop.org/autostart/latest/), and [Apple Service Management](https://developer.apple.com/documentation/servicemanagement/smappservice).
- **R13 — macOS root-trust authorization (deferred):** [Apple trust-settings documentation](https://developer.apple.com/documentation/security/sectrustsettingscopytrustsettings(_:_:_:)) and [Apple DTS clarification](https://developer.apple.com/forums/thread/671582). Use the current macOS 11+ GUI-authorization rule; older root-bypass wording is not the implementation contract.
- **R14 — Desktop integration:** [Qt tray availability documentation](https://doc.qt.io/qt-6/qsystemtrayicon.html), [XDG Remote Desktop portal](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.RemoteDesktop.html), [Apple screen-recording permissions](https://support.apple.com/guide/mac-help/control-access-screen-system-audio-recording-mchld6aa7d23/mac), and [Apple Accessibility permissions](https://support.apple.com/guide/mac-help/allow-accessibility-apps-to-access-your-mac-mh43185/mac). These references do not mandate Qt.
- **R16 — Browser runtime connection:** [Playwright BrowserType](https://playwright.dev/docs/api/class-browsertype). Remote browser connection is explicit.
- **R17 — WebSocket framing and liveness:** [RFC 6455](https://www.rfc-editor.org/rfc/rfc6455.html).
- **R18 — Forwarded client identity:** [RFC 9440](https://www.rfc-editor.org/rfc/rfc9440.html). Verified client identity must travel through a protected, trusted forwarding boundary. Harness's identity headers are its own form rather than RFC 9440's fields, and section 8.2 defines the protected boundary.
- **R20 — ingress-nginx:** [annotations](https://kubernetes.github.io/ingress-nginx/user-guide/nginx-configuration/annotations/) and [retirement notice](https://www.kubernetes.io/blog/2025/11/11/ingress-nginx-retirement/). Considered for the companion path and not used.
- **R21 — cert-manager issuance:** [CertificateRequest](https://cert-manager.io/docs/usage/certificaterequest/) and [`certificatetemplate.go` at v1.20.2](https://raw.githubusercontent.com/cert-manager/cert-manager/v1.20.2/pkg/util/pki/certificatetemplate.go). Default approval, and what is copied from the CSR.
- **R22 — Windows reputation controls:** [SmartScreen reputation](https://learn.microsoft.com/windows/apps/package-and-deploy/smartscreen-reputation), [SmartScreen application reputation explained](https://textslashplain.com/2023/08/23/smartscreen-application-reputation-in-pictures), and [code signing options](https://learn.microsoft.com/windows/apps/package-and-deploy/code-signing-options). The effect of a private root on UAC and SmartScreen comes from secondary sources and is tested in milestone 0.
- **R23 — Cross-origin request protection:** [Fetch Metadata `Sec-Fetch-Site`](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Sec-Fetch-Site). Section 8.5's plain-HTTP behavior is proved by A51 rather than assumed.
- **R24 — NGINX TLS:** [ngx_http_ssl_module](https://nginx.org/en/docs/http/ngx_http_ssl_module.html). `ssl_verify_client optional`, `$ssl_client_verify`, `$ssl_client_escaped_cert`, chains in `ssl_certificate`, `ssl_reject_handshake`. Verification failure behavior under `optional` is proved in milestone 0.
- **R25 — Web view and notifications:** [WebView2 distribution](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution), [WebKitGTK 6.0](https://webkitgtk.org/reference/webkitgtk/stable/), [Application User Model IDs](https://learn.microsoft.com/en-us/windows/win32/shell/appids), the [toast schema](https://learn.microsoft.com/en-us/uwp/schemas/tiles/toastschema/element-toast), and the [desktop notifications specification](https://specifications.freedesktop.org/notification-spec/latest/). Read on 2026-12-30.

The original R15 (OpenAI computer-use guide) is removed, because Harness keeps provider-neutral tools and disables native computer use. R19 (apt-secure) is removed with the `.deb` plan.

## 24. Open items

### 24.1 Needed from the owner

| ID | Item | Status |
| --- | --- | --- |
| Q1 | Move the browser hostname's DNS record from the ingress controller's address to `harness-web-lan`'s when milestone G's TLS listener is live | Done 2026-11-04 |
| Q2 | Run the Windows acceptance items on the workstation, since it is not reachable from Dev-01 | Needed to verify Windows |
| Q3 | Approve the Plasma Wayland portal dialog once, if milestone 0 cannot exercise it in a virtual session | Possibly needed |

Defaults the owner may override at any time: 7-day retention for Harness copies of device captures and compressed media, the compression floors in section 16.3, and `shell`/`path` deny rules not covering devices.

### 24.2 Not yet verified

- Every item in milestone 0, including cert-manager's behavior with a URI SAN and as a cross-signer, NGINX's verification and reload behavior, Wayland, and the helper. Their design comes from documentation and source reading, not a run.
- R1–R19 and the platform API claims in sections 11 and 14. Nothing has run on Windows or a Linux desktop for this feature.
- Whether ingress-nginx v1.15.1 is the last upstream release. Sources say there have been no releases since March 2026, but none names the tag.
- Per-provider media limits. Most are expected to start at the 25 MiB default until a real limit is known or set.
- `.NET` memory cost at the 256 MiB ceiling.

## Appendix A: macOS (deferred)

macOS is out of the first release. No code targets it. These constraints keep adding it cheap, and nothing in the first release may break them:

- **No Windows- or Linux-only assumption in shared contracts.** Wire schemas, manifests, the `platform` values and capabilities treat the platform as open-ended. The Harness side has no platform-specific behavior beyond labels and manifests.
- **Interfaces, not conditionals.** Capture, input, key storage, startup, trust installation and self-update each sit behind the small interface of section 2.3. macOS adds one implementation of each.
- **Rust dependencies** that support macOS are preferred, when otherwise equal.
- **Registration-file path.** Personalization by trailer would break a signature, so macOS uses the signed generic installer plus registration file, which already exists.
- **Updates swap a slot.** The updater's unit is an opaque platform-defined payload, so it can be an entire `.app` bundle.

What macOS will require when added:

- **An Apple Developer ID and notarization are effectively prerequisites.** Gatekeeper rejects unsigned downloads, and Screen Recording and Accessibility grants attach to code identity, so an unsigned updating app would lose them each time. Keep bundle identity and signing identity stable across updates. [R10]
- Install the CA in the System keychain with appropriate explicit TLS trust, through supported GUI trust APIs. On unmanaged macOS, a privileged daemon does **not** provide a supported way to silently bypass root-trust approval, so the section 10.3 helper cannot work there unattended. Root additions/removals may require user interaction: the state is **Trust update pending**, the old path keeps working during staging, and readiness is not reported until it is approved. Do not change the authorization database to suppress required approvals. [R13]
- Use a supported login-item mechanism for the user's application. [R12]
- Obtain and report required Screen Recording and Accessibility permissions. [R14]
- Keychain/Security key facilities with noninteractive use for routine signing.
- Tests: root approval declined or deferred, browser trust, and permission persistence across an update, on Apple Silicon first.
