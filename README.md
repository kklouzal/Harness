<p align="center">
  <img src="docs/assets/banner.png" alt="Harness: the self-hosted runtime for AI agents that do real work" width="100%">
</p>

<p align="center">
  <a href="https://github.com/kklouzal/Harness/actions/workflows/release-images.yml"><img alt="Release images" src="https://img.shields.io/github/actions/workflow/status/kklouzal/Harness/release-images.yml?branch=master&style=flat-square&label=images"></a>
  <a href="LICENSE"><img alt="License: Apache 2.0" src="https://img.shields.io/badge/license-Apache%202.0-5dd7c1?style=flat-square"></a>
  <a href="https://github.com/kklouzal/Harness/pkgs/container/harness-server"><img alt="Container images on GHCR" src="https://img.shields.io/badge/registry-ghcr.io-5dd7c1?style=flat-square&logo=github"></a>
  <img alt="Linux amd64" src="https://img.shields.io/badge/platform-linux%20amd64-5dd7c1?style=flat-square&logo=linux&logoColor=white">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10%20LTS-5dd7c1?style=flat-square&logo=dotnet&logoColor=white">
  <img alt="Kubernetes" src="https://img.shields.io/badge/runs%20on-k3s%20%7C%20Kubernetes-5dd7c1?style=flat-square&logo=kubernetes&logoColor=white">
</p>

<p align="center">
  <a href="#install-in-one-command"><b>Install</b></a> ·
  <a href="#a-tour"><b>Tour</b></a> ·
  <a href="#what-you-get"><b>Features</b></a> ·
  <a href="#how-it-works"><b>Architecture</b></a> ·
  <a href="docs/README.md"><b>Documentation</b></a>
</p>

---

**Harness** turns the language models you run, whether on your own GPU or a hosted service, into agents that get things done. They run shell commands and keep their files in a sandbox of their own. They work on your code in git branches, drive a browser, operate your desktop, remember what they learn, and keep going while you are away. Everything lives on hardware you control. Every account's data is private to it, and every account's commands run in an isolated container that cannot touch the rest of your network.

It is one self-contained server with a polished web app, not a framework to assemble. Install it on a Linux machine with one command, open it from any device on your network, and start working.

<p align="center">
  <img src="docs/assets/screenshots/chat.png" alt="An agent inspects its sandbox with a shell command, writes a report file and summarizes the results" width="88%">
</p>

## Why Harness

- 🧠 **Bring your own models.** llama.cpp, vLLM and TensorFold servers on your network, plus the native Codex and Claude Code agents. Each background job (summaries, memory, skill learning) can use its own model.
- 🛡️ **Real isolation, not a prompt.** Each account's agents run in their own Kubernetes Pod. Network policy blocks them from your LAN, the database and Harness itself, and an admission policy refuses any Pod that tries to escape its confinement.
- 🔁 **Durable by design.** Conversations, tool results, jobs, timers and schedules are recorded in PostgreSQL as they happen, so a restart loses nothing that was done. When a model server goes down, work pauses and then resumes on its own once the server is back.
- 👥 **Made for households and small teams.** Local accounts with private ownership of everything they create, Administrators who manage the instance without reading anyone's content, and HTTPS with your own certificate authority.
- 🖥️ **Your computers as tools.** The native companion for Windows and Linux lets agents run commands, move files and see and operate the desktop of computers you enroll, over mutually authenticated TLS. It also opens Harness in its own window and tells you when a turn is done. SSH hosts work too.
- 🧰 **Batteries included.** Shell and terminals, files, git, a real browser, web search and fetch, MCP servers, voice, image and audio generation, all through a compact, measured tool catalog.

## Install in one command

On an always-on x86-64 machine running Ubuntu 22.04+ or Debian 12/13, with 8 GiB of memory (16 GiB is comfortable) and 40 GiB free under `/srv`:

```bash
curl -fsSLO https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/k3s/harness
sudo bash harness install
```

That's all. The installer sets up a small Kubernetes (k3s) with Cilium networking, cert-manager, PostgreSQL, Harness and HTTPS. It asks a few questions, and at the end it prints the address to open and a one-time sign-in link for your Administrator account. The first install takes 15 to 30 minutes, most of it downloading.

From then on, one command looks after it:

```bash
sudo harness doctor          # check everything; --fix repairs what is safe to repair
sudo harness upgrade         # move to the newest release, with a backup first
sudo harness backup          # back up the database and its keys
sudo harness restore <dir>   # put a backup back
```

**On Windows 11 Pro or Enterprise**, one PowerShell script does the same in a virtual machine: see [Installing on Windows](docs/install-windows.md).

The [installation guide](docs/install.md) covers trusting the certificate on each device, every command, and troubleshooting. Already running a Kubernetes cluster? Harness's manifests are plain Kustomize: see [Deploying to a cluster](deploy/kubernetes/README.md).

## A tour

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/coding.png" alt="A coding project: the agent works on its own branch, with checkpoints and a live diff">
      <p><b>Coding projects.</b> Every coding conversation gets its own git branch and worktree. Harness checkpoints the work as it goes, commits each turn, lets you rewind to any checkpoint, and opens GitHub pull requests. Language servers give agents real diagnostics and code navigation.</p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/providers.png" alt="Settings: one provider assigned to chat, compaction, memory curation and skill learning">
      <p><b>A model for every job.</b> Point chat, summaries, memory curation, skill learning, embeddings, speech, images and music at whichever servers suit them. A job with no capable provider is switched off and says so; nothing quietly falls back to another model.</p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/memory.png" alt="The Memory Wiki: three remembered facts curated into one page about a NAS">
      <p><b>Memory that improves.</b> Agents keep explicit memories. A curator distills them into a browsable Wiki, and "dreaming" consolidates them overnight. Recurring procedures become shared skills.</p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/usage.png" alt="Usage: calls by purpose, and recent calls with cache hits, first-token time and decode speed">
      <p><b>Know what it costs.</b> Token usage, generation speed and estimated cost for every call, per account and per provider. Prompt-cache hits are counted separately, so local and hosted models compare fairly.</p>
    </td>
  </tr>
</table>

## What you get

| Area | Included |
|---|---|
| **Models** | llama.cpp, vLLM, TensorFold, native Codex and Claude Code; separate defaults for chat, compaction, memory, skills, embeddings, reranking, speech, images and audio. A missing capability is reported, never silently swapped for another model. |
| **Agents and work** | Durable transcripts, new chats branched from any earlier message, cancellation, parallel read-only tool calls, background jobs, timers, Cron schedules, subagent teams, and automatic pause and resume when a model server goes down. |
| **Workspace tools** | Shell commands and interactive terminals, confined file operations, Playwright browser sessions, web search (Brave) and page fetch, attachments, and persistent per-agent files. |
| **Coding** | Per-conversation branches and worktrees, checkpoints and rewinds, local or NFS/SMB project storage, GitHub upstream and pull requests, language packs with diagnostics, slash commands and templates. |
| **Integrations** | Remote MCP servers (tools, prompts and resources) with OAuth, SSH hosts, the desktop companion, ESPHome voice satellites, the Cloak chat and voice channel, and web push notifications. |
| **Knowledge** | Explicit memory, a curated Wiki, dreaming consolidation, active memory recall with reranking, and a shared Skill Library. |
| **Media** | Speech in and out, image generation, music and sound effects, and image and video input for models that accept them. |
| **Operations** | Local accounts and roles, row-level security in PostgreSQL, managed HTTPS with a private CA, per-call usage and cost accounting, the in-app Feedback button, and the `harness` command for install, doctor, upgrade, backup and restore. |

## How it works

```mermaid
flowchart LR
  subgraph LAN["Your network"]
    B["Browsers and phones"]
    C["Desktop companion<br/>(Windows / Linux)"]
    M["Model servers<br/>llama.cpp · vLLM · TensorFold"]
  end
  subgraph K["k3s or Kubernetes"]
    W["Web proxy<br/>NGINX + React app"]
    CP["Companion proxy<br/>mTLS"]
    S["Harness server<br/>ASP.NET Core"]
    DB[("PostgreSQL<br/>+ pgvector")]
    subgraph O["One Pod per account"]
      E["Execution<br/>shell · git · browser"]
    end
  end
  B -- HTTPS --> W --> S
  C -- "WSS + client cert" --> CP --> S
  S --> DB
  S -- "runs tools in" --> E
  S -- "OpenAI-compatible API" --> M
```

- **The server** is one ASP.NET Core application. It owns accounts, agents, transcripts, the run loop, tools and every scheduling decision. Models supply inference only; they never own state.
- **Owner Pods** run each account's commands on demand, with that account's files and nothing else. Network policy (Cilium) allows them DNS and the public Internet only, and a validating admission policy pins every owner Pod to its exact, confined shape.
- **PostgreSQL** holds everything durable, with row-level security behind the application's own ownership checks.
- **The web app** is React and TypeScript, served by an NGINX proxy that is the API's only front door.

Read the [architecture guide](docs/architecture.md) for ownership, trust boundaries and persistence in depth.

## Security model

Harness is built for a network you control: your home, lab or office. Accounts are private from each other, and agents' commands are confined to their own Pod with no route to your LAN. Administrators and whoever operates the machine are trusted, and exposing Harness to the Internet is out of scope. Container confinement is strong but is not virtual-machine isolation. Review the [deployment boundary](docs/setup.md#deployment-boundary) before you give agents real credentials, and report vulnerabilities privately as described in [SECURITY.md](SECURITY.md).

## Documentation

| Start here | Then |
|---|---|
| [Installing on one machine](docs/install.md) · [on Windows](docs/install-windows.md) | [Providers](docs/providers.md) · [Configuration](docs/configuration.md) · [Accounts](docs/accounts.md) |
| [Architecture](docs/architecture.md) | [Execution and owner Pods](docs/execution.md) · [Context and compaction](docs/context.md) |
| [Coding projects](docs/coding.md) | [GitHub upstream](docs/upstream.md) · [Remote storage](docs/remote-storage.md) · [Language packs](docs/language-packs.md) |
| [Memory and Wiki](docs/memory.md) | [Skill Library](docs/skills.md) · [Usage](docs/usage.md) |
| [Desktop companion](docs/companion.md) | [SSH hosts](docs/ssh.md) · [MCP servers](docs/mcp.md) · [Browser automation](docs/browser.md) |
| [Channels and voice](docs/channels.md) | [Voice devices](docs/voice-devices.md) · [Media](docs/media.md) · [Notifications](docs/notifications.md) |
| [HTTP and event API](docs/api.md) | [Development](docs/development.md) · [Commands and templates](docs/commands.md) |

The [documentation index](docs/README.md) lists every guide.

## Building from source

Harness targets **.NET 10 LTS** (SDK 10.0.405, pinned in `global.json`) and **Node.js 24 LTS**.

```bash
dotnet build Harness.slnx
dotnet test --solution Harness.slnx            # database tests need an isolated test PostgreSQL
(cd web && npm ci && npm test && npm run build)
node scripts/gates.mjs --db local              # the full verification gate used for every release
```

Container images are built from a clean `git archive` by [`scripts/release-images`](scripts/release-images), which the [Release images](.github/workflows/release-images.yml) workflow runs for every push to master that changes more than documentation; publishing a GitHub Release moves `stable` to it. [Development](docs/development.md) covers the repository layout, test isolation and the complete verification procedure.

## Contributing

Issues and pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) first: it covers how changes are verified and what a good pull request includes.

## License

Harness is licensed under the [Apache License 2.0](LICENSE). Redistributions and derivative works must keep the copyright and attribution in [NOTICE](NOTICE).

Copyright © 2026 [kklouzal](https://github.com/kklouzal).
