# Harness

Harness is a self-hosted agent runtime built with ASP.NET Core, PostgreSQL, and a React web interface. It gives language-model providers a persistent execution environment: conversations, tools, per-agent workspaces, scheduled work, and durable records of what happened.

**Deploy it on a LAN you control.** Harness has local accounts with two roles and private ownership of every account's content, and each account's commands run in its own on-demand Pod. Administrators and the deployment operator are trusted, off-LAN exposure is out of scope, and neither container nor filesystem confinement is VM-grade isolation. Review the [deployment boundary](docs/setup.md#deployment-boundary) before using real credentials or sensitive data.

## What Harness provides

| Area | Capabilities |
|---|---|
| Model execution | Provider plugins for llama.cpp, vLLM, TensorFold, native Codex, and native Claude Code; independent provider defaults for background functions and media. |
| Durable work | Canonical transcripts, ordered tool results, cancellation, isolated scheduled occurrences, background jobs, timers, and bounded subagents. |
| Workspace tools | Shell commands, interactive terminals, confined file operations, Playwright browser sessions, and persistent per-agent files. |
| Intent and learning | Persistent hierarchical goals, explicit/factual memory, curated Wiki knowledge, and a shared **Skill Library** available to all your agents. |
| Interfaces and media | Web Chat, Cloak channel integration, attachments, speech, image generation, visual media input, and browser notifications. |
| Coding and integrations | Coding projects with per-conversation branches, worktrees, checkpoints and rewinds; local or NFS/SMB project storage; GitHub upstream and pull requests; language packs with diagnostics and navigation; remote MCP servers; slash commands and templates. |

Feature availability depends on configured providers and their verified capabilities. Goal observation, skill learning, and media are separately controlled; a missing capability is not silently replaced with another model or tool.

A speech provider can explicitly enable **Remove asterisks from speech text** when it reads `*` aloud.
This removes only ASCII asterisks from its outgoing speech request; other characters, native bracketed cues,
and the stored message remain unchanged. See [speech settings](docs/media.md#speech).

Background voice-follow roster polls wait outside Cloak's playback queue; membership changes stay ordered with playback. See [Channels](docs/channels.md#voice) for voice authorization and lifecycle behavior.

Ready voice replies use a local playback-readiness check and wake delivery after the reply commits. Independent inbox, text and voice wake signals prevent one worker from consuming another worker's notification; durable reconciliation and current-room checks remain in place.

## Start with Docker Compose

Use a Linux Docker host whose kernel permits the required Landlock confinement, Docker Compose, and a reachable compatible model endpoint. Run commands from the repository root. The example deliberately disables goal observation until its provider is configured; it does not change the Compose default.

```bash
export HARNESS_LLAMACPP_BASE_URL='http://host.docker.internal:8081/'
export HARNESS_LLAMACPP_MODEL='replace-with-your-loaded-model'
export HARNESS_COMPACTION_BASE_URL="$HARNESS_LLAMACPP_BASE_URL"
export HARNESS_COMPACTION_MODEL="$HARNESS_LLAMACPP_MODEL"
export HARNESS_GOAL_LEDGER_MODE='disabled'

# The web proxy key (docs/architecture.md#trust-boundaries); keep it in your approved secret store.
export HARNESS_PROXY_KEY="${HARNESS_PROXY_KEY:-$(openssl rand -hex 32)}"

docker compose config --quiet
docker compose up --build -d
curl --fail http://localhost:8080/api/health/live
curl --fail http://localhost:8080/api/health/ready

# The first Administrator: prints a one-time link to set a password (docs/setup.md#the-first-administrator).
docker compose run --rm server --bootstrap-admin --username admin
```

Open the printed link, sign in at **http://localhost:8080**, check the selected provider in Settings, and create an agent and conversation. Compose has no owner Pods, so shell, git and language tools report `execution_unsupported` ([deployment boundary](docs/setup.md#deployment-boundary)). `HARNESS_PORT` changes the published port; it is published on `127.0.0.1` unless `HARNESS_BIND_ADDRESS` says otherwise ([Compose network isolation](docs/setup.md#compose-network-isolation)). A ready database does not prove that a model can accept tools, count its prompt, or complete work.

The [setup guide](docs/setup.md) covers provider reachability, the initial `vector` extension, persistent volumes, upgrades, and shutdown. [Configuration](docs/configuration.md) distinguishes deployment values from one-time provider imports and settings already saved in PostgreSQL. The checked-in [Kubernetes runbook](deploy/kubernetes/README.md) is site-specific, not an assertion about the currently deployed release.

## Documentation

Start at the [documentation index](docs/README.md). The main references are:

| Task | Guide |
|---|---|
| Understand ownership, execution, and persistence | [Architecture](docs/architecture.md) |
| Configure providers and feature defaults | [Providers](docs/providers.md) and [configuration](docs/configuration.md) |
| Use commands, files, schedules, or subagents | [Execution](docs/execution.md) |
| Understand token accounting and summarization | [Context and compaction](docs/context.md) |
| Configure goals, procedural learning, or memory | [Goals and skills](docs/goals-and-skills.md), [memory](docs/memory.md) |
| Integrate channels, browsers, or media | [Channels](docs/channels.md), [browser automation](docs/browser.md), [media](docs/media.md) |
| Work on code projects or connect tools | [Coding projects](docs/coding.md), [remote storage](docs/remote-storage.md), [GitHub upstream](docs/upstream.md), [language packs](docs/language-packs.md), [MCP servers](docs/mcp.md), [commands](docs/commands.md) |
| Develop, test, or integrate the API | [Development](docs/development.md), [HTTP and event API](docs/api.md) |

## Build and verify

The backend targets **.NET 10 LTS**. Install the **10.0.403 SDK** selected by `global.json`, use **Node.js 24 LTS / npm 12.2.1** and exact npm lockfiles, and retain the selected Microsoft Testing Platform runner. The images use .NET 10.0.14 servicing releases and Node.js 24.22.1. The execution-image toolchain is distinct from the host development toolchain.

```bash
dotnet restore Harness.slnx
dotnet build Harness.slnx --no-restore
dotnet test --solution Harness.slnx --no-build
dotnet format Harness.slnx --verify-no-changes --no-restore
bash scripts/test-exec-launcher
(cd web && npm ci && npm test && npm run build)
(cd src/Harness.CloakAdapter && npm ci && npm test)
git diff --check
```

Database-backed tests require the **isolated `harness_test` database**, never the production database or its secret. Without that configuration, skipped database tests are not passing coverage. Follow the [complete verification procedure](docs/development.md#verification) for database, container, browser, and provider checks.

## Documentation and evidence policy

`README.md` is the entry point; `docs/` contains current feature and operating guides. Code, configuration, and tests determine the behavior of this source snapshot. A provider’s live configuration and actual deployment must still be checked in that environment.

Prior implementation proposals, incident records, deployment logs, and original documentation snapshots are preserved in the [indexed documentation archive](review/documentation-history/README.md). They are historical evidence, **not** additional active instructions or proof that the present source passed those earlier tests. The [review index](review/README.md) identifies package verification and historical reports; their checksums and test results apply only to the revisions each report names.

Brave-backed [`web_search`](docs/web-search.md) is available to parent and child agents after configuration in **Settings → Web Search**. Search starts disabled; the key stays in server-only state. [`web_fetch`](docs/web-fetch.md) reads one public page as markdown or text without configuration; private, loopback and link-local destinations are refused.
