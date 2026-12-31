# Native desktop companion: server side

A companion is a native program on a Harness account's Windows or Linux desktop that connects outbound to its parent Harness over WSS, so tools can run on that computer. It also opens [Harness in a window of its own](#the-harness-window) and [tells the person of finished turns](#notifications). This guide covers what the server provides: device identity, certificates, the reverse proxy, the device router, updates and root lifecycle. The authoritative design is [the implementation specification](design/companion-implementation.md); the wire shapes are [`src/Harness.Companion/docs/http-contract.md`](../src/Harness.Companion/docs/http-contract.md) and [`protocol.json`](../src/Harness.Companion/protocol/protocol.json). Node routing, tools and the Devices page build on this.

**A signed-in account's web access means command execution on every computer that account enrolled**, as the enrolling user, and on no other account's. [Trust boundaries](architecture.md#trust-boundaries) states this and its other consequences plainly.

Device registrations, enrollments, issuances, challenges and calls each belong to one account, the one that created the enrollment. Owner routes act on the signed-in account's own, and another account's ID answers as one that does not exist. A device has no browser session: its enrollment secret, renewal proof or certificate finds one registration by its globally unique ID, and everything after that happens as the owner stored there, which no request can name. A run's tools see the devices of the run's owner. Two accounts' computers can share a hostname. The instance's own identity, hostnames and trust belong to no account, so another account signing in changes none of them, and deleting whoever configured them leaves them in place. Its one UUID is `harness_instance.instance_id`.

Every statement runs in its owner's transaction under row-level security. The exceptions are six narrow `SECURITY DEFINER` functions in [`CompanionSchema`](../src/Harness.Server/Companion/CompanionSchema.cs): one finds a device's owner for a machine route, whose proof is then checked in that owner's transaction, and the others give lifecycle maintenance counts and account IDs across owners. None returns a device's details.

**Account state.** A disabled account's device keeps its heartbeat, certificate and trust renewal, updates and self-unregister, and receives no work. Disabling closes its connection, which makes the device cancel what it owns, as any lost connection does; it reconnects fenced, and the router refuses every call except `process.cancel`, `desktop.release` and `recording.stop` with `account_disabled`. Running device jobs are cancelled from their rows, and the account can gain no new registration. The device job supervisor applies each account's durable state every 2 seconds, and [`CompanionDeviceManagement`](../src/Harness.Server/Companion/CompanionDeviceManagement.cs) applies a change at once when the account lifecycle reports it. Reactivating permits new work only: nothing refused or cancelled is sent again, and a device's Stop Agent stays until a person changes it there. Deleting an account revokes its registrations and unredeemed setups, and its connected devices are told `registration_removed`. Local software stays installed.

The first release supports the Kubernetes deployment only, because device issuance needs cert-manager. Elsewhere `GET /api/devices/support` reports the feature unavailable with the reason.

## Topology

```text
Companion ──TLS 1.3, optional client certificate──▶ harness-companion-proxy (NGINX, its own address)
          ──plain HTTP + identity headers + companion key──▶ server:8080 /api/companion/*

Browser ──HTTP or HTTPS──▶ harness-web (NGINX) ──owner key──▶ server:8080 /api/*
```

## The companion proxy

`harness-companion-proxy` runs the `harness-web` image with its own main configuration, [`deploy/nginx-companion.conf`](../deploy/nginx-companion.conf). It holds only `harness-companion-proxy-key` and the `harness-companion-tls` leaf, never the owner key. NGINX terminates the TLS, so it sets `X-Harness-Client-Verify` and `X-Harness-Client-Cert` from the real session on every request, replacing anything the client sent: there is no forwarding hop to protect. Verification is optional at the proxy, because enrollment and expired-device recovery must work with no client certificate. Session resumption is off, so every connection performs full verification. Renewal challenges are therefore unauthenticated, and the server keeps at most 16 outstanding per device for 120 seconds each, so the proxy allows 4 a minute after a burst of 4 from one address (at most 12 outstanding) and refuses more with the companion's `overload` error body: nobody can exhaust a device's challenges from a single address.

The server's [gate](../src/Harness.Server/ApiProxyKeyGate.cs) has exclusive families: `/api/companion` and everything under it, matched on the decoded path without regard to case, needs the companion key and nothing else admits it; every other route needs the owner key. Only the companion family reads the identity headers ([`CompanionClientAuthenticator`](../src/Harness.Server/Companion/CompanionClientAuthenticator.cs)). The forwarded leaf is public data, so these rules are the entire defense against impersonating a device without its key.

The web proxy answers `~* ^/api/companion(/|$)` with 404 in any case or percent-encoding, and clears both identity headers on every `/api/` request.

### Certificate pickup

[`deploy/nginx-tls-watcher.sh`](../deploy/nginx-tls-watcher.sh) starts from the image's entrypoint. It renders `/run/harness-tls/tls-active.conf` before NGINX starts, checks the kubelet-refreshed Secret and trust bundle every 60 seconds, runs `nginx -t`, and reloads on a change. Before a certificate exists the TLS port uses `ssl_reject_handshake`, and the Pod stays healthy. A bad bundle fails `nginx -t`: the previous files return, the old configuration keeps serving, and the failure is logged. Inputs that failed are tried again at every check: `nginx -t` also fails while cluster DNS does not know the server, as it may when a machine starts, and then a good certificate would never be served. Readiness does not depend on the watcher. A reload leaves established WebSockets on old workers, so no worker shutdown timeout is set: one would drop sockets and cancel device jobs. The served chain is the leaf followed by any cross-certificates, and the same script serves the browser listener on `harness-web`.

`scripts/test-companion-proxy.mjs` runs the real configuration and scripts in the pinned NGINX image.

## Persistent records

All are in [`CompanionSchema`](../src/Harness.Server/Companion/CompanionSchema.cs). Every table but `companion_instances` carries `owner_user_id`; that one holds a single row for the instance and refers to no account. A database from before accounts has its owner-keyed row converted in place, with everything it held and its UUID moved to `harness_instance`, and the migration refuses more than one such row, because which instance identity to keep is an operator's decision:

| Table | Holds |
|---|---|
| `companion_instances` | The instance's one row: managed and companion hostnames (and the previous companion name during a change), active trust generation, transition state, the last good trust document |
| `companion_devices` | One row per identity: state `pending`, `active` or `revoked`; reported host facts; registered key; credential, trust and server-certificate evidence; update and stop state; cached capability summary. Revoked rows are tombstones |
| `companion_enrollments` | One setup: hash of its secret, expiry, digest of the last download, and the bound operation, key and exact CSR |
| `companion_issuances` | One result per operation, unique across devices: the CSR, issuer generation, serial, chain, validity, and whether its CertificateRequest was deleted |
| `companion_renewal_challenges` | One-time proofs, bound to device, key, operation, audience and CSR digest; at most 16 outstanding per device |
| `companion_device_calls` | Harness's side of a device call's journal: reservation before sending, request digest, outcome (13.3). |
| `companion_device_outputs` | Device captures on Harness, for their 7-day expiry (16.4). |
| `device_approved_folders`, and `companion_devices.approved_folders_revision` | A device's [approved folders](#device-protections): path, how it was added (`default`, `user` or `confirmation`) and when. The revision advances with every change and is 0 until the list is first written, so the defaults are written only once and an edit from a stale read is refused |
| `device_action_confirmations`, and `user_notification_events.device_confirmation_id` | One device call waiting for, or answered by, the owner's [confirmation](#device-protections): conversation, run, tool execution, device, summary, findings, status and the folders an answer granted; and the `needs_input` notification it sent |
| `conversation_node_state`, and `conversations.default_node_id`, `channel_bindings.node_id`, `channel_bindings.node_restricted`, `cron_jobs.node_id`, `runs.default_node_id`, `runs.node_scope`, `exec_jobs.device_id`, `exec_jobs.device_job_id` | Node selection, for node routing |

## Enrollment and issuance

`POST /api/devices/enrollments` allocates pending UUIDs; nothing is registered by generating a package. The generic installer, `GET /api/devices/installers/{platform}/{architecture}`, is the same binary with no trailer, over HTTPS, and asks for a registration file when run. `GET .../setup` streams the prebuilt binary followed by the trailer of the contract, stored nowhere. Because only a hash is stored, each download generates a fresh secret and replaces the hash, in the transaction that records the SHA-256 of exactly those bytes, so the digest can be compared from another computer; it refuses once an operation is bound. The registration file route is the same JSON without a binary. Setup material needs HTTPS: only NGINX's truthful `$scheme`, forwarded as `X-Forwarded-Proto`, counts, which is `https` only on `harness-web`'s own TLS listener ([Browser HTTPS](../deploy/kubernetes/sites/home/README.md#browser-https)); the managed hostname in `Host` does not, because `http://<hostname>` reaches port 80 too.

Use **Discard** next to a generated file or under **Unused setups** to invalidate that setup. Discard can stop a registration in progress. If the device has already registered, Discard leaves it connected. To revoke a registered computer, select it under **All devices** and confirm **Remove registration**.

Opening a setup file with no arguments shows a wizard: a welcome page saying which Harness this connects to and what that allows, with Next and Exit; a progress page of the real steps, each on screen for at least 0.7 seconds; and a finish page pointing at the Devices page and the tray icon. Exit changes nothing. `setup` or any option runs the same install with no window, as does a session with no display or a machine where the window cannot open.

Where plain setup would refuse because this computer is registered with another Harness or its registration was removed, the wizard instead says so and offers the replacement that `--replace` makes (spec 7.3: a deliberate replacement is an explicit install action): **Replace** stays disabled, and Enter does nothing, until the person ticks "Replace this computer's registration with the Harness below", which is never preselected. The replacement keeps every check `--replace` has (an expired file is refused). Without the window there is no choice to make, so the refusal stands; every other refusal is shown as before.

A registration file used over an existing identity is a repair, whether imported in Settings or chosen in the generic installer: choosing one needs no elevation and nothing proves who wrote it. So before anything changes, Harness at the file's address must answer for this instance over TLS under a root this instance already had, not merely one the platform store holds; an unreachable address, or a computer where none of this instance's roots is installed (`trust_repair_required`), is refused and nothing changes. Then it changes only the addresses: its roots and trust generation are taken only when the generic installer's elevated trust step, where a person confirms the fingerprints, has just installed them. A setup file's own trailer is what Harness served it with, so a setup file in repair mode takes its addresses, roots and trust generation without that proof, and is what repairs a computer whose every known root has rotated away; after a hostname move that keeps the root, a registration file still repairs.

cert-manager copies a CSR's subject, SANs and extensions into its template, so the CSR is the identity request. [`ValidateDeviceCsr`](../src/Harness.Server/Companion/CompanionCertificates.cs) requires exactly: subject `CN=harness-device-<uuid>`, one extension holding exactly one URI SAN `urn:uuid:<uuid>`, no other attribute, P-256, ECDSA with SHA-256, and a valid signature, with no trailing bytes.

[`CompanionEnrollmentService`](../src/Harness.Server/Companion/CompanionEnrollmentService.cs) binds the enrollment and operation in one transaction, then creates or reads the CertificateRequest named `harness-device-<operation>`. `AlreadyExists` means an earlier attempt got that far, so a crash anywhere resumes. It polls for up to 8 seconds, otherwise answering a retryable `issuance_pending`, and validates what came back before committing. The commit rechecks revocation under the device lock, so a device removed while cert-manager was signing cannot return. A bound operation may finish after the secret's deadline; another key, CSR or operation under that enrollment is `enrollment_conflict`. Issuance is limited to 12 new operations per device per day.

## Linux desktops

One Linux binary runs on Ubuntu 26.04 and on an up-to-date Arch Linux. Only what was tested is listed here and on **Devices → Add device**:

| Desktop | Tested on | How |
|---|---|---|
| KDE Plasma on X11 | Ubuntu 26.04, Plasma 6.6 | The X11 test suite, on Xvfb and `xorgxrdp` |
| KDE Plasma on Wayland | Ubuntu 26.04, Plasma 6.6 | The portal test suite against that KWin |
| KDE Plasma on Wayland | Arch, Plasma 6.8 | The portal test suite against that KWin, and a full session in a virtual machine |
| GNOME | Arch, GNOME 51 | A full session in a virtual machine |
| Hyprland | Arch, Hyprland 0.57 | A full session in a virtual machine |
| Sway | Arch, Sway 1.12 | A full session in a virtual machine |

A full session means: setup with the password window, the root in the system store and the browser policies, starting at sign-in, the desktop's own permission window, screenshots, clicks, scrolling, typing, paste, a recording, locking and unlocking while an agent types, and an update. Each ran with one screen on a virtual graphics card, in December 2026. Arch on real hardware, and several screens there, have not been tried. Chromium was tried on Arch: the policy alone and the system store alone each made it trust Harness.

### Before setup on Arch

**Add device** shows these steps with a Linux installer. Install PipeWire, WirePlumber, polkit, the portal of the desktop, and WebKitGTK for [the Harness window](#the-harness-window), then sign in again:

| Desktop | Packages besides `pipewire wireplumber polkit xdg-desktop-portal webkitgtk-6.0` | Also needed |
|---|---|---|
| KDE Plasma | `xdg-desktop-portal-kde` | |
| GNOME | `xdg-desktop-portal-gnome` | |
| Hyprland | `xdg-desktop-portal-hyprland hyprpolkitagent` | `systemctl --user enable --now hyprpolkitagent`, and the startup line below |
| Sway | `xdg-desktop-portal-wlr slurp polkit-kde-agent` | Both startup lines below. A Sway configuration of your own must also set the session's environment, as Arch's `/etc/sway/config` does |

Setup needs a program that shows the password window. Without one it does not wait: it installs everything but the root, and says how to finish. Hyprland and Sway do not start programs at sign-in by themselves, so the companion needs a line there.

In `~/.config/hypr/hyprland.lua`:

```lua
hl.on("hyprland.start", function () hl.exec_cmd("$HOME/.local/share/harness-companion/harness-companion launcher") end)
```

In `~/.config/sway/config`:

```text
exec /usr/lib/polkit-kde-authentication-agent-1
exec ~/.local/share/harness-companion/harness-companion launcher
```

Uninstalling the companion does not touch these files, so delete its line there afterwards.

Distributions built on Arch, such as EndeavourOS, CachyOS and Manjaro, have the same packages and certificate tool. The same steps should work there, but none was tried. One that holds updates back can be too old: the companion needs glibc 2.43 or newer. Its Hyprland may also be older than 0.57 and still read `hyprland.conf`. Then do not create a `hyprland.lua`, because Hyprland would read only that file and drop your settings. Put this into `hyprland.conf` instead:

```text
exec-once = $HOME/.local/share/harness-companion/harness-companion launcher
```

### Screen, mouse and keyboard

The companion looks at what the desktop offers and takes the first that fits:

1. **The desktop asks for all of it** (KDE Plasma, GNOME): one permission window covers the screen, mouse, keyboard and clipboard.
2. **The desktop asks only for the screen** (Hyprland, Sway): agents see the screen that was shared. Mouse and keyboard then need **Direct control**.
3. **Neither**: screenshots and recordings only. An action answers `capability_missing` and says why.

**Direct control** exists because Hyprland and Sway let every program of the signed-in person use the mouse and keyboard without asking. So the companion asks instead:

- It is off until somebody at that computer turns it on in the companion's **Settings**. Harness and its agents cannot turn it on, and there is no request they could send for it. An agent is told that a person has to do it.
- It works only while the screen is shared. When the sharing ends, control ends with it.
- **Turn Off Direct Control** stands beside **Stop Agent**, and works at once, also in the middle of typing.
- It covers the companion's own mouse, keyboard and clipboard. A command that an agent runs on that computer is a program of the signed-in person too, and Hyprland and Sway would let it do the same.
- A locked screen, approved folders and confirmations apply as everywhere. A write to the configuration of Hyprland or Sway asks first, since a line there starts programs.

The choice is kept across sign-ins, updates and repairs, and is stored on that computer only. Registering the computer as a new device turns it off again, and so does uninstalling.

A permission that was remembered lasts until it is revoked in the desktop's settings or the companion is uninstalled. Ending the sharing from the desktop's own panel stops an agent at once, but its next use starts the sharing again without asking. **Stop Agent** is what keeps agents out until somebody at the computer chooses **Resume Agent**.

### The glow on a screen in use

While an agent works on a screen, a soft light lies along that screen's edges. It comes and goes in 0.3 seconds.

- **It starts** with the agent's first screenshot, mouse action, key or recording, on that screen only. Holding the desktop without using it shows nothing. Keys go to the window in front, so they light the screen the agent looked at last.
- **It stays** for 30 seconds after the last use, so it does not flicker while the model decides what to do next. A recording counts as use for as long as it runs. An agent that thinks for longer, or does other work meanwhile, lets it fade, and its next use brings it back.
- **It ends at once** when the agent's turn is over, on **Stop Agent**, when the connection to Harness is lost, when the screen can no longer be used, and when the companion quits. The check for a locked screen runs every two seconds. If the companion crashes, the desktop removes the glow together with the program.
- **It never gets in the way.** It takes no clicks, no keys and no focus, and it is in no window list. Screen corners and edges react as always.
- **It comes and goes without a fade** when animations are switched off in the desktop's settings.
- **To turn it off**, choose **Turn Off Screen Glow** in the companion's menu, or clear the box in its **Settings**. It is on at first. The choice is kept on that computer.

What an agent's screenshots and recordings show of it, and what else differs:

| Desktop | In the agent's screenshots |
|---|---|
| Windows 10 2004 and later, Windows 11 | Nothing: Windows leaves it out |
| Older Windows 10 | The faint light |
| KDE Plasma 6.6 and later, on Wayland | Nothing: Plasma leaves it out |
| Older Plasma, Hyprland, Sway | The faint light |
| GNOME | The faint light. GNOME has no layer for such surfaces, so XWayland draws it, and hides it while the overview is open. Without XWayland there is no glow |
| X11 with a compositing manager | The faint light |
| X11 without one, where nothing can be translucent | A plain line, 3 pixels wide |

The light covers at most half of what is under it, at the very edge, and less than a tenth 15 pixels further in, so what is there stays readable. An agent's first screenshot is taken before it appears.

The glow is a few small still pictures. It is drawn again only while it fades, and while nothing shows it takes no memory, thread or connection.

### What differs between desktops

- **GNOME types only what the current keyboard layout has.** Other characters are refused before anything is typed, and the agent is told to paste. An input method such as IBus is refused in the same way.
- **KDE Plasma asks twice in the beginning**: at the first use, and once more after the next sign-in, when it knows the companion by name.
- **GNOME ends the sharing when the screen locks**, and gives it back without asking after unlocking. If the lock comes while an agent is typing, GNOME 51's own sharing program can crash. No program can share the screen then, and the companion says that the desktop portal is unavailable until you sign out and in again.
- **GNOME and Sway show no tray menu.** There the companion's own small window stays open with the same actions. **Exit** there quits the companion.
- **A paste puts the copied text back** afterwards, as plain text. On Hyprland and Sway the companion then holds that text, so without a clipboard manager it is gone when direct control ends.
- **A lock is noticed** through the desktop's own signal, logind, Hyprland's lock signal, or a running `swaylock`, `hyprlock`, `gtklock` or `waylock`. When none of these can answer, the companion says that it does not know, never that the screen is unlocked. Another lock program on Sway goes unnoticed.
- **Changing a screen's scale while sharing** can put the pointer in the wrong place until the screen is shared again, on every Wayland desktop. Sign in again after such a change.

## The Harness window

**Open Harness** in the tray menu shows Harness's web interface in a window of its own, at Chat. A click on the tray icon, the entry in the Start menu or application menu, and starting the companion again do the same. At sign-in to the computer the companion only takes its place in the tray.

It is the web interface itself, at the browser address of this Harness, so chat and coding conversations and everything else work as in a browser.

- **Sign in once.** The window has its own sign-in, apart from the browser's, and keeps it when it closes. The device's certificate never signs anybody in. **Account** lists the window as "Harness Companion on Windows" or "on Linux". Uninstalling removes the sign-in, and so does opening the window after the computer was registered with another Harness.
- **Only Harness opens inside.** Links elsewhere open in the default browser. That includes the sign-in page of a tool server: when Harness is not signed in in that browser, use **Paste the address instead**.
- **Certificates are checked as everywhere.** With a certificate that cannot be verified the window shows an error and no way around it.
- **Downloads, uploads, copy and paste work.** A camera, a location and whatever else a page can ask a browser for is refused.
- **Closing it frees its memory.** The companion stays in the tray. A message that was typed and not sent is lost, as when a browser tab closes. The page asks first when a queued message or a chosen file would be lost.
- **It remembers its size.** Where a window appears is up to the desktop.
- **An update waits for it.** A new version of the companion is installed once the window is closed. After a day it is installed anyway, and the window opens again where it was.

The window needs the system's own web engine:

| System | Needs | Notes |
|---|---|---|
| Windows | WebView2 Runtime | Part of Windows 11 |
| Ubuntu | `libwebkitgtk-6.0-4` | Part of the Ubuntu and Xubuntu desktops; not of Kubuntu |
| Arch Linux | `webkitgtk-6.0` | |

Without it Harness opens in the default browser, a notification says why the first time, and **Settings** keeps saying it. Everything else in the companion works.

The window is a second process of the same program, started when it opens and gone when it closes ([`crates/chat`](../src/Harness.Companion/crates/chat/src/lib.rs)). The page cannot call it. The companion learns the open conversation from the page's address, and asks for another one with one event ([`companionWindow.ts`](../web/src/companionWindow.ts)).

## Notifications

The companion shows a notification of the desktop when a turn is complete, when one failed or was cancelled, and when an agent waits for an answer or an approval. It has the conversation's title and nothing of its text. A click opens the Harness window at that conversation. On Windows that also works after **Exit**: the click starts the companion.

- **Settings** in the companion has a switch for all of them and one for each kind. They are on at first, and count for this computer only.
- **Nothing is shown while the Harness window has the focus**: the page then says it itself. A newer notification of a conversation replaces the one before it.
- **After time offline there is at most one**: "While this computer was offline: 3 turns are complete." It counts the last 24 hours, and only questions that still wait. If only one thing happened, that one is shown as usual.
- **A browser on the same computer** with [desktop notifications](notifications.md) switched on shows its own beside these. Switch one of the two off.
- What a locked screen shows, for how long and with what sound is the desktop's decision. Some small Linux desktops, such as Hyprland and Sway, need a notification program like `mako` or `dunst`; without one nothing is shown.

They are the same events as the ones of the browser, from [`UserNotifications.cs`](../src/Harness.Server/UserNotifications.cs). The publisher hands each one to the device router, which sends it to the connected companions of the conversation's owner and to no one else, in one frame that needs no answer. A disabled account's or a revoked device receives none, and neither does a companion from before them, which does not name the `notifications` capability. Nothing waits for a device. The companion keeps the number of the last event it was told and names it when it connects; the server then counts what came after it, in the owner's transaction, and answers with that one event or one count. The frames are in the [contract](../src/Harness.Companion/docs/http-contract.md#notifications). None of this calls a model.

## Renewal proof

One protocol covers routine renewal and expired-certificate recovery, keeping the registered key. `Microsoft.IdentityModel.JsonWebTokens` verifies the compact JWS (ES256, `typ` `harness-device-renewal+jwt`): the key comes only from the device row, `jwk`, `jku`, `x5c`, `x5u`, `x5t`, `crit` and `b64` headers are refused before verification, and every claim is compared with the stored challenge after it. The digest of the submitted CSR bytes must equal both the stored and signed digests, the CSR must pass the exact profile, and its key must be the registered one. Consuming the challenge and creating the issuance row are one transaction that rechecks active registration. A fresh challenge for an existing operation retrieves its immutable result; a changed CSR under it is `renewal_conflict`. Lost keys require new enrollment.

The library was selected because it is Microsoft's maintained JOSE implementation, handles the raw R‖S encoding, and validates `typ` and `alg` against explicit lists. Its signature provider cache is disabled for these keys: a cached provider would keep a disposed `ECDsa`.

## Device authentication

Before an upgrade or update download, on every request: the companion key; `X-Harness-Client-Verify: SUCCESS` and exactly one forwarded leaf; the leaf's signature against an accepted device-CA *public key* (which survives that CA's renewal, and refuses a foreign CA or a leaf issued directly by a root); validity against server time; `clientAuth` and not a CA; exactly one device URI SAN; an active registration with that exact key; and the serial in the issuance records, which catches a device newer than a restored database.

## The device router

[`ICompanionDeviceRouter`](../src/Harness.Server/Companion/CompanionDeviceRouter.cs) is the internal service for reaching devices:

| Member | Use |
|---|---|
| `IsOnline`, `GetPresence`, `ListOnline`, `HasCapability` | Online state and capabilities, from the live session |
| `CallAsync(deviceId, new CompanionCall(method, params, timeout, runId, origin, callId), token)` | Sends a call with a deadline and awaits its terminal outcome. Cancelling the token sends `cancel` and waits briefly for the device's own result |
| `InspectCallAsync(deviceId, callId, token)` | `call.inspect`, for a call with no terminal result after a reconnect |
| `ReadArtifactRangeAsync`, `DownloadArtifactAsync` | Device to server: one acknowledged range, or the whole artifact with its digest verified. An acknowledgment follows the write to the destination, so a slow consumer slows the device |
| `UploadArtifactAsync` | Server to device: `artifact.write_begin`, chunks under the connection's 4 MiB credit, `artifact.write_end` |
| `SubscribeEvents(capacity)` | `CompanionDeviceConnected`, `CompanionDeviceDisconnected`, `CompanionDevicePresenceChanged`, `CompanionJobStateChanged`, `CompanionDesktopLost`. Bounded: the oldest drop and are counted; `process.inspect` stays authoritative |
| `CloseDevice` | Refuses and closes a session (revocation) |

`CompanionCallOutcome.Status` is the wire's `ok`, `error`, `cancelled` or `unknown`. The router adds `device_offline` (never sent), `overload` and `request_too_large` (refused before any effect; size is checked on the encoded frame) and `outcome_unknown` (sent, with no terminal result). `Error.MayHaveExecuted` is true for an effectful method in that last case. Nothing here repeats a call.

Each [session](../src/Harness.Server/Companion/CompanionDeviceSession.cs) has one reader that never waits on a consumer or the database, and one writer that always sends control frames before artifact chunks, one chunk at a time. Frames are validated against their limits and a violation ends the connection. At most one session exists per device: a new connection pings the old one with a 5-second deadline. A reply refuses the newcomer with temporary `identity_conflict`; silence retires the old generation, whose delayed close cannot touch its successor. Heartbeats run every 10 seconds with a 30-second liveness deadline, and a session ends when its certificate expires. `device_state` frames update presence and persist through a small bounded queue, so a database outage cannot stall heartbeats.

## Payloads

The image's stages `companion-linux` and `companion-windows` build the pinned toolchain's payloads; `scripts/build-companion-payload-manifest` lays them out under `/opt/harness/companion/<version>/` with `manifest.json`. The version is the semantic version plus a hash of the source tree including the lockfile, so a Harness release that does not touch the companion causes no updates. [`CompanionPayloadStore`](../src/Harness.Server/Companion/CompanionPayloadStore.cs) carries exactly one version, the one offered, and missing payloads are a reported state. Packages are unsigned, and first-install authenticity is the trusted LAN; [the specification](design/companion-implementation.md#62-establishing-initial-trust) says what that does and does not establish.

## Hostnames

`PUT /api/https` takes `companionHostname`: omitted keeps it, `null` clears it. A change puts both names on `harness-companion-tls` and publishes the new URL in `welcome` and the trust document. Each companion verifies and moves on its own, then acknowledges; the old name leaves when every active device of every account has acknowledged, or after 30 days. A connected companion learns the change from its hourly trust refresh (tried again after 10 minutes when it fails), since `welcome` comes only at a session's start; a new name in `welcome` brings that refresh forward. Refreshes run one at a time, so an answer that arrives late cannot undo a newer one. It saves a verified name at once, so a later reconnect cannot strand it, and reconnects through it as soon as it is idle. Until then Settings and the Devices page say the move is waiting. Running work can hold the reconnect for 7 days. New work is then refused with `device_updating`, which is retryable, and about 70 minutes later the reconnect happens anyway. A job ended by it is reported like any lost connection: `interrupted`, with its partial output kept and nothing replayed. A device offline past the 30 days uses a registration file, and so does one that could not verify the new name by then: its live session keeps running, since only a handshake reads the certificate, and its next reconnect fails on the name. The name lives only in the certificate, so no proxy change is needed.

## Trust lifecycle

`harness-trust-bundle` is a ConfigMap of public data: `trust.json`, `client-roots.pem` and `cross-certificates.pem`, always rendered together. [`CompanionLifecycleWorker`](../src/Harness.Server/Companion/CompanionLifecycleWorker.cs) creates generation 1 from the two public certificates projected into the Pod, follows the bundle into memory and PostgreSQL, so a restart during an API outage keeps its trust state, and runs cutover at its scheduled date. At cutover it records the new generation first, moves both leaf Certificates, and waits for each to report a new revision and Ready. It then publishes: only the new device CA authenticates, the proxy's client roots hold only the new root, and the served chain gains the cross-certificate. If a leaf cannot be issued within 15 minutes, the issuer and generation return, the phase is `blocked`, the current chain keeps serving, nothing is removed, and it retries hourly. The HTTPS builders read the persisted generation, so a `PUT /api/https` after a cutover cannot recreate a superseded root.

During staging, a device that has acknowledged the successor root gets its next leaf from the staged device CA; every other device keeps renewing normally.

## Root rotator

[`RootRotator`](../src/Harness.Server/Companion/RootRotator.cs) runs as the daily CronJob `harness-root-rotator`, in a mode of the server image that returns before the web host reads any configuration. It has its own ServiceAccount with no Secret `get` at all, its [admission policies](../deploy/kubernetes/base/root-rotator.yaml) pin each object it may create, its network reaches only the Kubernetes API, and its token is a 15-minute projection. It reads the active root's `notAfter` from the public bundle and starts 730 days before it, or when `HARNESS_ROTATE_NOW=true` on a one-off Job:

1. Generates the new key in memory, builds a CSR with `.NET`'s `CertificateRequest` carrying `urn:harness:root:<instance>:<n>`, and has the current root sign it through `harness-cross-g<n>`. It self-signs the new root, taking the key identifier from that cross-certificate, because cert-manager chooses its own and a leaf names its issuer's. It checks the same subject, key and identifier and a direct signature.
2. Writes both public certificates to the bundle's `pending` record, which nothing serves.
3. Creates the Secret `harness-local-ca-g<n>`, type `kubernetes.io/tls`, with exactly `tls.crt` and `tls.key`, which is all cert-manager's CA Issuer reads.
4. Creates the root's Issuer, `harness-device-ca-g<n>` and `harness-device-issuer-g<n>`, and checks the device CA's signature against the recorded root. That is what proves a Secret it cannot read holds the right key.
5. In one write, moves the record into the generations with the device CA and the schedule, which starts staging.

**A killed Job.** A dry-run create says whether the Secret exists, with no right to read it. With no Secret, the key is gone and nothing depended on it: an earlier run's request and record are replaced, with a new key. With the Secret and a record carrying the active root's signature, it resumes at step 4. With a Secret and no such record, which only an administrator or a stolen token can leave, it stops, publishes nothing, and says to delete that Secret. A record with the active root's signature also tells the next daily run to finish, even if only a person's one-off Job asked. The server can write the bundle, but cannot forge that signature, so it cannot start a transition this way.

A later root is no Certificate, so it is never renewed: nothing could carry a renewed root to a device. `GET /api/https` reads its validity from the bundle.

**A new transition.** One generation is staged at a time, and nothing else waits. Once a transition has cut over, a due or requested one starts at once: the previous one's cleanup comes forward, because nothing can use those objects since cutover, and its step stays published for offline devices until its old root expires, with cross-certificates chaining back to it. During a stage, `HARNESS_ROTATE_NOW=true` with `HARNESS_ROTATOR_STAGE_SECONDS` brings the cutover forward if that is sooner. At generation 9, the end of the names the Role and policies provision, nothing starts: the active root stays in force, cleanup still runs, and Settings shows why. A release must extend the list.

After cutover, at `cleanup_at` or when the next transition starts, it issues the signed retirement `urn:harness:retire:<instance>:<sha256-of-old-root>` from the new root, with a throwaway key, and deletes the old generation's Issuers, Certificates and then the Secrets holding its keys. A step stops being published only when its old root has expired.

Deleting a CA key is separated between two identities. The rotator's Role can delete the exact old-root and old-device-CA Secret names and their generations' Certificates and Issuers, and the policy `harness-root-rotator-secrets` admits that only for a generation older than the root `harness-companion-tls` has actually been issued from (its `issuerRef`, with `Ready` for that spec). Only the server can patch that Certificate, at cutover. So a stolen rotator token can delete only what is already retired, and a compromised server cannot delete any.

What that token can still do, stated plainly. It can read no key. It can ask the root `harness-companion-tls` is on for a CA certificate with its own key, under the next generation's cross-certificate name, because that is the request a transition needs and cert-manager's approver cannot tell the two apart. That is close to the root key for as long as the token lasts: it signs anything a device or browser with that root trusts. It can also store the next root's Secret, stopping the next transition until an administrator deletes it; rewrite the bundle's schedule, which the server's reconciler obeys; and delete what is older than that root. It cannot read, replace or delete an active key, move a leaf, or start a generation other than the next: `harness-root-rotator-next-generation` pins that, on the same Certificate. The token lasts at most 15 minutes, in a short-lived Pod with no ingress. Closing the rest takes a CertificateRequest approver, a cluster-wide change that adds a second party to something meant to need nobody. Arming the policy from the server was rejected: the likeliest route to this token runs through the server, and it would give the server a say in starting a rotation.

The policy fails closed: with no such Certificate or no Ready condition it refuses, for everyone, on those exact Secret names and nothing else, because the API server looks up the parameter before it checks who is asking. To delete the namespace, delete the binding first. In code the rotator also refuses to act without a bundle or to touch the active or staged generation.

Cleanup publishes the signed retirement first, so a refused delete holds back nothing helpers wait for. A refusal fails the run with `Cleanup is blocked`, which Settings shows, and the next daily run tries again; a run that gets through clears it. No companion hostname means no leaf, so nothing is deleted until one is saved.

The parameter is that Certificate and not `harness-trust-bundle` because of Kubernetes 1.36.6: built-in kinds share an informer started with the first policy's own context, so removing the last such policy freezes that informer until the API server restarts (`policy_source.go`, `informerFactory.Start(instanceContext.Done())`). A custom resource gets its own informer each time.

Failures appear in the bundle's `rotator` field and in `GET /api/https`.

Limits to state plainly: a root change caused by a leaked root key is not protected by this, because whoever holds that key can sign cross-certificates too. Browsers and phones without a companion cannot be reached: they keep working through the cross-certificate until the old root expires and need the new root by hand before then. The rotator is the one automated process that ever holds a new root's key, in memory until its Secret exists.

## Nodes

Conversations, bindings and cron jobs select where tools run: see [Nodes](execution.md#nodes) for routing and policy, and [the API](api.md#nodes) for the routes. `NodeResolver` is a pure function of the call's argument, the run's snapshot and the device list. `NodeRunSession` holds what lasts for one run: desktop ownership, terminals and recordings. `DesktopTurns` lets an agent and its subagents take turns at a device's desktop. `DeviceCallRunner` is the only path for an effectful device call.

## Device protections

A device has no sandbox, so Harness asks the owner before a device call it judges likely to do harm by accident ([design](design/device-protections.md)). They are guardrails against accidents, not a security boundary against a hostile model.

- **Where.** `NodeRunSession` classifies each device call after routing and the [policy chain](execution.md#nodes), and before `DeviceCallRunner` journals or sends anything: the command of `exec` and of an `exec_interactive` start, each line later submitted to a device terminal (its text up to a newline, even when the newline comes in a later call; keys without a newline are not analysed), and the destination of `file_edit`, `file_create` and a `node_copy` onto a device. `DeviceActionPolicy` decides from the device's OS, shell, working directory (unknown in a terminal after a `cd`, so a relative target there asks), home and approved folders. The standard temp variables name the OS temp folder of the defaults: `%TEMP%`, `%TMP%`, `$env:TEMP` and `$env:TMP` on Windows (`<home>\AppData\Local\Temp`), `$TMPDIR`, `$TEMP` and `$TMP` on Linux and macOS (`/tmp`; macOS `$TMPDIR` is under `/private/var/folders`), so `Remove-Item $env:TEMP\build -Recurse` runs without asking. A POSIX one may be unset, which leaves the rest of the path at the root, so both values are checked: `rm -rf "${TMPDIR:-/tmp}/build"` runs, `rm -rf "$TMPDIR/build"` asks about `/build`, and `rm -rf "$TMPDIR"/*` is catastrophic. They are not trusted in a terminal's later lines or in a command that may set them, and a `..` that leaves the temp folder asks. `%APPDATA%`, `%LOCALAPPDATA%` and `%PROGRAMDATA%` (and their `$env:` forms) are read the same way, as `<home>\AppData\Roaming`, `<home>\AppData\Local` and `C:\ProgramData`. Likewise `~`, `$HOME`, `%USERPROFILE%` and `$env:USERPROFILE` are not trusted in a command that may set `HOME` or `USERPROFILE`, so a delete target written with them asks. A write through any of these variables where it is not trusted is also read with the variable's usual value, which it may still hold, and asks when that is a protected file (`echo calc > "%APPDATA%\…\Startup\x.cmd"` in a terminal's later line). Aliases are read where they are defined and where they are used: the text of a Bash or zsh `alias` (or a `BASH_ALIASES[x]=…` assignment), and any `Set-Alias`/`New-Alias` (or `New-Item`/`Set-Item` on the `Alias:` drive) or `doskey` macro, asks when it mentions a recognised command (`alias x=rm`), and a literal alias text is analysed as code; a later use in the same command or in a terminal's later line is also read with the alias's text in its place, so after `alias x='bash -c'`, `x 'rm -rf ~/Documents'` asks, and a use of an alias whose text is only known at run time asks. Bash brace lists are expanded (more than 32 values ask), and a wildcard's folder is taken after `..` is applied (`~/Harness/*/../../x` is `~/x`). `forfiles /c` is read as the command it runs for each file under `/p`, a program started in another directory (`env -C`, `start /d`, `-WorkingDirectory` of `Start-Process` or `pwsh`) is read there, and `Start-Process` of a program known only at run time is unreadable, like `& $x`.
- **Terminal lines.** A line is read as the terminal's line editor builds it: Backspace and Delete erase a character, Ctrl+U the line and Ctrl+W a word, and Ctrl+C and Ctrl+O end it. A line that keeps other control keys or escape sequences (arrows, history) is only scanned for command names, one with a Tab is read as written and scanned for them as well, since the word it completes is not the one that runs, and one longer than 4,096 characters asks as unreadable, as does a line a Bash or zsh terminal would replace by history expansion (`!!`, `!rm`, `^a^b`). A line that starts another shell (`powershell` in a `cmd` terminal, `wsl`) makes the lines after it be read with that shell too. What the line runs after an editing key the analyser does not apply, or an arrow-key history recall, is not seen: a server cannot tell a shell's recall from a full-screen program's arrow keys.
- **What runs is what was classified.** The working directory, shell and destination path the policy saw are the ones the call is dispatched with, even when the conversation's directory changes while its card waits.
- **What asks.** A delete outside the device's approved folders (`delete_outside_folders`, including targets it cannot resolve); a catastrophic command (`catastrophic`: critical-path deletes, disks and boot, elevation, recovery and keys, power, unreadable commands); and a write to a protected or system path (`protected_path`: system folders, shell profiles, `~/.ssh`, autostart and similar files that run code later; also a file tool's path the policy cannot place, such as `\\?\GLOBALROOT\…`). Shell writes are redirections, `tee`, `Set-Content`/`Add-Content`/`Clear-Content`/`Out-File`/`Tee-Object`, and the destinations of `cp`, `mv`, `install`, `ln`, `Copy-Item`, `Move-Item`, `New-Item`, `copy`, `xcopy`, `move` and `robocopy`. Everything else is dispatched as before. Other ways of deleting (programs, scripts, `mv`, `rsync --delete`, `robocopy /mir`, `git clean`), desktop control and reads are not checked.
- **Approved folders.** A device's own list, edited in **Devices → (device) → Approved folders** ([API](api.md#devices)). Harness writes the defaults (`<home>/Harness` and the OS temp folders) once, when the device first reports its home and OS; the owner can remove them and they do not come back. At most 64. A root, the home folder or one above it, a system folder or anything in it, and a protected location can never be approved (`DeviceActionPolicy.IsApprovableFolder`), from the editor or a card. Each change advances the list's revision, and an edit names the revision it read, so a folder a card added meanwhile is never lost. Nothing is created on the device when the list is written. The first `node_copy`, `file_create` or `file_edit` into an approved folder that is missing creates it and the folders below it on the way to the file (`create_under` in `file.write` and `artifact.write_begin`): never its parent, never a folder outside it, also not through a link. A companion older than this answers `path_not_found`, and the receipt says to create the folder with `exec`.
- **The card.** A call that asks becomes a pending `device_action_confirmations` row and a card in the transcript (the conversation snapshot's `deviceConfirmations`), one per call listing every finding (at most eight: past that, the eighth says how many more there are, so the card offers no scope that would cover them). The owner can approve it once; for this conversation (later deletes on the same device inside the deepest folder offered for each target run without asking until the conversation ends; the card names those folders, and always keeps the deepest); add one of the offered folders (each ancestor of the target below its root, never a root or the home itself) to the device's approved folders; or deny it. A card with a `catastrophic` or `protected_path` finding offers only once and deny. A subagent's call, at any depth, is asked in the conversation of the main agent it works for, where the owner is: the card names the subagent, is in the subagent's own transcript too, and an approval for this conversation counts for the main agent and all its subagents. In a text channel the card is also presented where the run's message came from (for a subagent, the message its main agent answers), and answered like an [MCP request for input](channels.md#device-confirmations); on a multi-user channel it is a notice that only the web UI can answer.
- **Not run.** The call waits up to `Companion:ConfirmationTimeoutSeconds` (default 300, 30–900); the card counts down, and unanswered it declines by itself. A declined or expired card, a run nobody attends (a scheduled run or a subagent of one, refused at once with no card), a ninth pending card in one conversation and a stopping server all end the call with a failed receipt, `status: "refused"`, `executed: false`, a `confirmation_declined`, `confirmation_expired`, `confirmation_unavailable` or `confirmation_limit` code, an error that says what the user can approve, and `confirmation: {status, finding_count, findings}` (`finding_count` counts every finding, also those the card did not list). Nothing was journaled or sent. Cancelling the run cancels the wait; cards a previous server left pending are closed at startup.
- **Attention.** A waiting card sends the owner a `needs_input` notification (its in-page toast says the agent needs approval) and is counted in the attention state, as an `ask_user` question is ([Notifications](notifications.md)): the web UI counts it in the navigation badge and the tab title and lists its conversation under **Needs approval** in the conversation rail.
- **The model** learns each device's approved folders and these rules from the [node notice](execution.md#nodes).

## Errors

Companion routes answer the contract's error body, `{ "code", "message", "retryable", "retry_after_seconds" }`. Owner routes add `code` to the usual `{ "error" }`: `https_required`, `setup_invalid`, `setup_expired`, `setup_unavailable`, `enrollment_conflict`, `enrollment_revoked`, `payload_missing`, `not_found`, `device_os_unknown`, `revision_conflict`, `device_removed`, `confirmation_closed`, `folder_limit`, and the origin gate's `host_refused`, `cross_origin_refused` and `host_check_unavailable`.

## Verification

See [Development](development.md#verification).

[Documentation index](README.md)
