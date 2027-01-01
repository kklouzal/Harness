# Installing Harness on one machine

One Linux computer runs all of Harness: its own small Kubernetes (k3s), its database, and the web app every device on your network opens. It does everything a cluster installation does, [coding](#coding) included. The `harness` command installs, checks, upgrades, backs up and repairs it. (For Windows, see [Installing Harness on Windows](install-windows.md); for a multi-node cluster, [Deploying Harness to a Kubernetes cluster](../deploy/kubernetes/README.md).)

## What you need

- A 64-bit x86 (amd64) computer running Ubuntu 22.04 or later, or Debian 12 or 13, that stays on: 8 GiB of memory or more (16 GiB is comfortable), and 40 GiB free under `/srv`. Harness keeps everything in `/srv/harness`; put a big disk there if you have one.
- Nothing else using ports 80, 443, 6443 or 8443, and no other Kubernetes on it.
- In a WSL 2 you set up yourself it works too, with WSL's usual networking (`networkingMode=nat`) and no other Linux running beside it. Opening it from other devices is then up to you; put the address and network they use in front: `sudo HARNESS_LAN=192.168.1.20/24 bash harness install`. [The Windows installer](install-windows.md) does all of this.
- A fixed address on your network for the machine is best: set a DHCP reservation in your router.

## Install

```bash
curl -fsSLO https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/k3s/harness
sudo bash harness install
```

It asks for the machine's address, the name to open Harness at (default `<machine>.local`, which other devices find on their own), an optional local model server, and a username for your Administrator account. Harness's images are public on GitHub's container registry, so no account or token is needed. (A fork installs with `sudo HARNESS_REGISTRY=<its registry> bash harness install`, and gives the token when asked if its images are private; later commands keep to that registry.) Then it installs everything; the first install takes 15 to 30 minutes, most of it downloading. At the end it prints:

1. the address of the Harness certificate authority (see [Trust](#trust));
2. the address to open, `https://<name>/`;
3. a one-time sign-in link for your Administrator account. Open it on a device that already trusts the certificate authority and choose a password.

`harness` is installed as `/usr/local/bin/harness`; from then on just run `sudo harness <command>`.

## Trust

Harness serves HTTPS with a certificate from its own certificate authority, created on your machine. Each device that opens Harness must trust it once. Download it from `http://<name>/api/https/ca-certificate` (plain `http`, on purpose), then:

- **Windows**: open the file → *Install Certificate* → *Local Machine* → *Place all certificates in the following store* → *Trusted Root Certification Authorities*. Restart the browser.
- **macOS**: open the file (Keychain Access adds it to *login*), double-click it → *Trust* → *When using this certificate: Always Trust*.
- **iPhone / iPad**: open the link in Safari → *Allow*; *Settings → General → VPN & Device Management* → install the profile; then *Settings → General → About → Certificate Trust Settings* → turn it on.
- **Android**: *Settings → Security → More security settings → Encryption & credentials → Install a certificate → CA certificate*, and pick the file. (Menu names vary by maker.)
- **Linux**: `sudo cp harness-ca.crt /usr/local/share/ca-certificates/ && sudo update-ca-certificates`. On Arch Linux: `sudo cp harness-ca.crt /etc/ca-certificates/trust-source/anchors/ && sudo update-ca-trust`. Firefox keeps its own list: *Settings → Privacy & Security → Certificates → View Certificates → Authorities → Import*.

Computers with the [Harness companion](companion.md) keep this trust up to date by themselves. The companion reaches Harness at `https://companion.<name>:8443`.

`<name>.local` needs mDNS, which Windows 10+, macOS, iOS and most Linux have; some Android versions do not. If a device cannot find `<name>.local`, give Harness a name in your router's DNS instead, pointing at the machine's address, and install again with `--hostname` that name.

## Everyday commands

| Command | What it does |
|---|---|
| `sudo harness status` | the running release, where to open it, what is running, the latest backup |
| `sudo harness doctor` | checks everything: k3s, networking and its policies, the database, the server, the certificate, whether Harness answers at its address over HTTPS, whether agents can run commands and work on code, the disk, backups. `--fix` repairs what is safe to repair |
| `sudo harness upgrade` | moves to the newest release: stops the server, backs up, then starts the new one. If the backup fails, nothing changes and the server starts again. `--to <release>` picks one; an older one than is installed is refused, because the database only moves forward (to go back, restore the backup from before the upgrade) |
| `sudo harness backup` | backs up the database and its keys now, to `/var/lib/harness/backups` (the newest 7 are kept) |
| `sudo harness restore <backup>` | puts a backup back, including the release it was taken on (backs up the current state first). Work that was waiting in it does not run, everyone signs in again and each computer is added again; `--as-is` skips that when nothing ran since the backup ([below](#going-back-to-a-backup)). On a new machine, or after `uninstall`, install first, then restore; the machine keeps the name you gave it at install |
| `sudo harness admin <name>` | creates the first Administrator on an empty instance and prints a sign-in link |
| `sudo harness recover <username>` | prints a new sign-in link, valid for an hour, when the first one expired or a password is lost. It ends that account's sessions and its old password |
| `sudo harness login` | sets the token for a private registry (not needed for the public images) |
| `sudo harness logs [server\|web\|postgres\|companion]` | the last lines of a part's log |
| `sudo harness uninstall` | removes Harness and k3s; keeps `/srv/harness` and the backups unless `--purge`. It stops the server and backs up first, and asks again if it cannot |

A backup holds the keys that decrypt saved credentials and sign-ins: keep copies somewhere safe, and only where you would keep passwords. A reinstall creates new keys, so after `uninstall` (which leaves a `before-uninstall` backup) install again and restore that backup with `--as-is`.

### Going back to a backup

A backup holds what was waiting when it was taken, and Harness cannot know what happened after it. So `sudo harness restore <backup>` assumes all of it may already have happened:

- Queued turns, commands and unsent channel replies end with a note instead of running. Their messages stay in the conversations.
- A scheduled job skips what came due since and goes on at its next time. A one-time job that came due moves a year out: run it again or delete it.
- Everyone signs in again, and each computer is added again on the Devices page: a sign-in or a computer removed since the backup would otherwise be back.
- An account disabled, deleted or given another role since the backup is as it was then; check *Settings → Accounts*.

`sudo harness restore --as-is <backup>` changes nothing in the backup. Use it only when nothing ran after it was taken: moving to a new machine with a `before-uninstall` backup, or undoing a restore that failed (the command prints the exact line). A schedule or reply that did run since then runs again.

## When something is wrong

Run `sudo harness doctor`. Every problem it finds comes with what to run next; `sudo harness doctor --fix` restarts what has stopped and puts back a configuration that has drifted from the release. After a restart of the machine, Harness needs a few minutes: doctor waits up to 5 minutes for parts that are still starting before it judges them. If an upgrade goes wrong, `harness upgrade` printed the backup it took: `sudo harness restore <that backup>` returns to the release and data from before it ([what that means](#going-back-to-a-backup)).

If downloads fail with `lookup ghcr.io: Try again` while the machine otherwise reaches the internet, its DNS server mishandles IPv6 (AAAA) lookups for names that have none. `harness` sets k3s up to cope with that. An older installation gets that setting from the current script, once: `curl -fsSLO https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/k3s/harness && sudo bash harness upgrade`. Pointing the machine at another DNS server (for example `DNS=1.1.1.1` in `/etc/systemd/resolved.conf`, then `sudo systemctl restart systemd-resolved`) helps as well.

## Coding

Coding works on this installation as it does on a cluster, with nothing to turn on: add a [model](#models), open *Chat* and choose *New* beside *Projects*. A project starts empty, from an agent's files, or as a clone from GitHub ([coding projects](coding.md)).

Each account's commands, terminals, browser and git run in a container of that account's own, which starts when work needs it and stops when it has been idle. Two things to know on one machine:

- **Memory.** One account's container may use up to 6 GiB while it builds or tests something, beside the server and the database. 8 GiB is enough for chat and light coding; 16 GiB or more is better for builds and tests, and for several people coding at once.
- **`sudo harness doctor`** checks that such a container can start. If one is already running, it leaves that one alone; otherwise it starts one for a few seconds under an account ID that nobody has, and removes it again.

If the Projects list says that the server runs with Docker Compose, the server's configuration has lost its execution settings: `sudo harness doctor --fix` puts them back.

## Models

Harness talks to AI models through providers. An Administrator adds the shared ones under *Settings → Providers*: a [llama.cpp, vLLM or TensorFold](providers.md) server that you or someone else runs, by its address, with a password or token if it needs one. Everyone can also sign in to their own Codex (ChatGPT) or Claude Code account under *Account → Providers*. Other hosted APIs are not supported, including ones that call themselves OpenAI-compatible: a provider's type tells Harness how to count tokens, read limits and continue a reply, and those APIs offer no such calls. If you named a llama.cpp server at install, it is already there as the default.

How many conversations and subagents work at once follows what each model server says it serves. For one that does not say, set [*Requests at once*](providers.md#runs-at-once) on the provider.
