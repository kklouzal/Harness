# Documentation

These guides describe the supplied Harness source, not a future implementation proposal or a live-deployment certification. Start with setup; use the feature guides for exact operating boundaries and the linked source for implementation detail.

| Guide | Contents |
|---|---|
| [Installing on one machine](install.md) | The `harness` command: install on one Linux computer (k3s), trust, doctor, upgrade, backup and restore. |
| [Setup and operations](setup.md) | Trust boundary, Compose startup, health, durable state, recovery, and upgrade precautions. |
| [Accounts](accounts.md) | Disabling, role changes, reactivation and deletion: what settles, in what order, what stays, and what a blocker means. |
| [Configuration](configuration.md) | Deployment keys, Compose overrides, one-time imports, runtime settings, and state paths. |
| [Architecture](architecture.md) | Components, ownership, execution scopes, persistence, provider contracts, and limitations. |
| [Providers](providers.md) | Plugins, independent defaults, native Codex, compatibility, caching, and removal. |
| [Execution](execution.md) | Owner Pods, shell/file/terminal tools, devices as nodes, deny rules, jobs, timers, Cron, subagents, and cleanup. |
| [Remote project storage](remote-storage.md) | Per-project NFS/SMB shares: layout, the storage-mount helper, validation, project creation, deletion and the offline gate, and the measured failure contract. |
| [Coding projects](coding.md) | Projects, per-conversation branches and worktrees, checkpoints, turn commits, rewinds, git tools, plan mode, and maintenance. |
| [Language packs](language-packs.md) | Pack format, installation onto the tools volume, language servers in the owner's execution container, diagnostics deltas, navigation and reported formatting. |
| [Context and compaction](context.md) | Exact versus estimated usage, protected history, summary admission, native checkpoints, and skill exclusion. |
| [Goals and Skill Library](goals-and-skills.md) | Incremental hierarchical intent, observer controls, procedural mining, delivery, and inactivity retention. |
| [Memory and attachments](memory.md) | Explicit memory, Wiki, indexing, dreaming, consolidation, and source retention. |
| [GitHub upstream and pull requests](upstream.md) | Optional per-project GitHub upstream, write-only tokens, confined server-side network git, pull requests, fast-forward-only sync and clone. |
| [MCP servers](mcp.md) | Remote MCP servers: registry, write-only credentials, the network guard, pinning and review, naming and schemas, per-conversation selection, run snapshots, execution, results and policies; prompts as slash commands and resources (tools and attachments). |
| [Commands and templates](commands.md) | Slash commands for web and channels, templates, argument expansion, sandboxed shell interpolation, and the registry extension API. |
| [Channels](channels.md) | Provider-neutral authorization/delivery contracts, Cloak operations, commands, and voice. |
| [Browser automation](browser.md) | Native Playwright actions, sessions, local pages, lifecycle, and security. |
| [Media](media.md) | Attachments, speech, image generation, image/video model input, and UI previews. |
| [Web Search](web-search.md) | Brave Web Search: instance-wide credentials, the agent tool, bounded evidence, caching, failure handling and private deployment state. |
| [eBay search](ebay.md) | `ebay_search`: the owner's eBay keyset (encrypted, write-only), the Browse API search and listing details, bounds, token handling and failures. |
| [Web Fetch](web-fetch.md) | Reading one public page as markdown or text: the private-network guard, redirect and size bounds, conversion, pagination and caching. |
| [Notifications](notifications.md) | Attention state, question reminders, Web Push setup, and troubleshooting. |
| [SSH hosts](ssh.md) | Devices → SSH: Harness-held keys, host-key pinning, the `ssh` tool's fleet runs and inventory frame, and the relay through the owner's Pod. |
| [Voice devices](voice-devices.md) | Devices → Voice: private ESPHome satellites with one agent conversation and per-binding tool controls. |
| [Native desktop companion](companion.md) | Device identity and certificates, the companion proxy, enrollment and renewal, the device router, updates, and root lifecycle. |
| [Usage](usage.md) | Token usage, speeds and estimated costs per account and provider; prices; the Administrators' view of every account. |
| [Feedback](feedback.md) | The Feedback button: categories, screenshots and their limits, diagnostic details, drafts; the Administrators' review with the curator model, the overview of topics, and account deletion. |
| [Development](development.md) | Repository map, supported toolchain, test isolation, and documentation maintenance. |
| [HTTP and event API](api.md) | Public route catalogue, request contracts, errors, and SSE integration. |

The implementation specifications behind the larger features, with their decisions and acceptance criteria, are in [`design/`](design/): [native companion](design/companion-implementation.md), [multi-user accounts](design/multi-user-implementation.md), [SSH hosts](design/ssh-implementation.md) and [feedback](design/feedback.md) (with its curation). The guides above are the current contract where the two differ.

The [Kubernetes runbook](../deploy/kubernetes/README.md) retains its deployment-specific paths and examples. Do not copy its site addresses, image tags, secret names, or old rollout assumptions without verification.

## Historical material

The [documentation archive](../review/documentation-history/README.md) contains the original README, all former `docs/` files, raw evidence, and the previous Kubernetes README. Its catalogue records original paths and hashes. It includes superseded plans and intermediate failures as well as successful records; none is a current deployment instruction merely because it exists.

Keep future incident logs and work ledgers out of this active guide tree. Update the relevant guide when behavior changes, record operational evidence separately, and link the two only where the historical record explains a current limitation.

[Project README](../README.md)
