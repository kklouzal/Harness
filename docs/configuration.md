# Configuration

## Three different authorities

**Deployment configuration** controls process paths, startup imports and selected operating policies. ASP.NET Core accepts `Section:Key`; environment variables use `Section__Key`. `HARNESS_*` names below are host variables interpolated by `compose.yaml`, not arbitrary backend keys. Exporting an unknown host variable does not pass it into a container.

**Provider registry state** in PostgreSQL owns providers, role defaults and conversation selections after import. Complete legacy sections import once per owner; markers prevent restart from overwriting later edits. A section absent earlier can be imported later when complete. Use Settings/API to change an already imported record.

**Runtime Settings and feature controls** also persist independently. A settings save supplies the required core fields and current revision, not an arbitrary JSON patch. Omitted or null optional control fields retain their saved values. Skills mode is a separate owner-scoped database setting, also available in Settings → Runtime; it starts `disabled` and is changed through `/api/skills/settings`, not a fabricated `Skills__Mode` environment variable. The skill learner uses its explicit selected default and does not fall back to chat. Never assume a mode or provider fallback from an older implementation plan.

## Server keys and Compose overrides

| Key | Compose environment override | Meaning |
| --- | --- | --- |
| `ConnectionStrings:Postgres` | fixed to the Compose PostgreSQL service | PostgreSQL connection string; what Harness adds to it is under [Database connections](#database-connections) |
| `ConnectionStrings:PostgresMigration` | fixed to the Compose PostgreSQL service, `migrate-schema` only | the `--migrate` job's connection, as the role that owns the schema; falls back to `ConnectionStrings:Postgres`. Kubernetes gives it its own Secret, so the serving login cannot change the schema ([Private data](architecture.md#private-data)) |
| `ApiAccess:ProxyKey` | `HARNESS_PROXY_KEY` (required; also given to the web container) | web proxy key: every API request except the health probes must carry it as `X-Harness-Proxy-Key`; required, 32–512 characters of `A-Z a-z 0-9 + / = _ -` ([Trust boundaries](architecture.md#trust-boundaries)) |
| `ApiAccess:AllowedHosts` | `HARNESS_ALLOWED_HOSTS` (optional) | further hostnames the owner API accepts in `Host`, as a comma-, semicolon- or space-separated list or a configuration array. Loopback names and the managed HTTPS hostname are always accepted; add the address or name you use when binding Compose to a LAN address ([Trust boundaries](architecture.md#trust-boundaries)) |
| `ApiAccess:CompanionProxyKey` | direct backend key only | companion proxy key: the only key that admits `/api/companion/*`, sent as `X-Harness-Companion-Proxy-Key`, same alphabet as the web proxy key, and it must differ from it. Without it those routes refuse everything, which is every deployment without a companion proxy ([Native companion](companion.md#the-companion-proxy)) |
| `HttpsAutomation:CompanionExternalAddress` | direct backend key only | the address the companion hostname's DNS record must point to, reported by `GET /api/https` |
| `HttpsAutomation:CompanionPort` | direct backend key only | the port the companion proxy is reached on, default `443`; another port where it shares the browser hostname's address (single-machine install), and companion URLs then carry it |
| `HttpsAutomation:PublicDeviceCaCertificatePath` | direct backend key only | projected public device-CA certificate, default `/var/run/harness-device-ca/ca.crt`; read once, to create the trust bundle |
| `Companion:PayloadRoot` | direct backend key only | where companion payloads are baked, default `/opt/harness/companion` |
| `Companion:ConfirmationTimeoutSeconds` | direct backend key only | how long a [device confirmation](companion.md#device-protections) waits for the owner before it is declined by itself and the call is refused unrun, integer 30–900 (default 300) |
| `Accounts:PublicOrigin` | `HARNESS_PUBLIC_ORIGIN` (default `http://localhost:<HARNESS_PORT>`) | the one browser origin: its scheme and port are required of every session, and account links are built from it. `https`, or `http` on a loopback address only |
| `Database:RuntimeRole` | not set in Compose | the serving login's role, granted table rights without ownership by the schema path so row-level security binds it ([Private data](architecture.md#private-data)) |
| `RunWorker:MaxConcurrency` | `HARNESS_RUN_WORKER_MAX_CONCURRENCY` | the most conversation runs that execute at once in the whole installation, integer 1–64 (default 64). What each provider serves usually binds first ([runs at once](providers.md#runs-at-once)); lower it where the server has little memory. The database still enforces one active run per conversation |
| `RunWorker:ConcurrencyPerProvider` | `HARNESS_RUN_WORKER_CONCURRENCY_PER_PROVIDER` | runs that execute at once on a provider that neither states [Requests at once](providers.md#runs-at-once) nor reports how many requests it serves, and the least for one that reports it, integer 1–64 (default 4) |
| `ExecJobs:FiniteConcurrency` | direct backend key only | finite background slots, integer 1–32, default 2 |
| `ExecJobs:ServiceConcurrency` | direct backend key only | indefinite-service slots, integer 1–32, default 2; combined concurrency must not exceed 32 |
| `ExecJobs:MaxQueued` | direct backend key only | installation-wide waiting-job capacity, integer 1–4096, default 64 |
| `ExecJobs:MaxOutstandingPerOwner` | direct backend key only | queued plus unconfirmed dispatched leases per owner, integer 1–4096, default 16; cannot exceed queue plus combined slots |
| `LlamaCpp:BaseUrl` | `HARNESS_LLAMACPP_BASE_URL` | one-time default-chat registry import: absolute HTTP(S) base URL; a trailing slash is normalized; no query/fragment/user info |
| `LlamaCpp:Model` | `HARNESS_LLAMACPP_MODEL` | one-time default-chat registry import model |
| `LlamaCpp:RequestTimeoutSeconds` | `HARNESS_LLAMACPP_TIMEOUT_SECONDS` | one-time default-chat registry import inactivity timeout, integer 1–900 |
| `LlamaCpp:ReservedCompletionTokens` | `HARNESS_LLAMACPP_RESERVED_COMPLETION_TOKENS` | initial durable reserved context headroom, integer 1–131072 (default 4096); later Settings saves persist in PostgreSQL |
| `Compaction:BaseUrl` | `HARNESS_COMPACTION_BASE_URL` | optional one-time compaction-default import; absent/equivalent settings reuse chat, while a distinct endpoint/model/timeout creates a second record; a row whose [Use for](providers.md#use-for) excludes conversations (Embeddings, Reranking) is never reused |
| `Compaction:Model` | `HARNESS_COMPACTION_MODEL` | optional one-time compaction-default import model |
| `Compaction:RequestTimeoutSeconds` | `HARNESS_COMPACTION_TIMEOUT_SECONDS` | optional one-time compaction-default import timeout, integer 1–900 |
| `Compaction:TriggerPercentage` | `HARNESS_COMPACTION_TRIGGER_PERCENTAGE` | tool-pair and whole-conversation maintenance trigger, integer 1–100 (default 70); applied to measured tokens of the provider window, and to the separate UTF-8 transport safety net of the 8 MiB conversation text limit |
| `Compaction:ProtectedSuffixTokens` | `HARNESS_COMPACTION_PROTECTED_SUFFIX_TOKENS` | recent transcript suffix protected from tool-pair and whole-conversation summarization, capped at 25% of live measured capacity (less for a whole-conversation summary [on a small window](context.md#automatic-maintenance)), integer 1–1048576 (default 32768) |
| `Compaction:ReservedCompletionTokens` | `HARNESS_COMPACTION_RESERVED_COMPLETION_TOKENS` | short tool-pair summary output bound, integer 1–131072 (default 1024); capped at 4096 for upgrade compatibility. Conversation summaries have [their own output allowance](context.md) |
| `Compaction:ArchiveSummaryTargetCharacters` | `HARNESS_COMPACTION_ARCHIVE_SUMMARY_TARGET_CHARACTERS` | initial durable archive-summary target, integer 512–32768 (default 4096); later Settings saves persist in PostgreSQL |
| `Compaction:RecentSummaryTargetCharacters` | `HARNESS_COMPACTION_RECENT_SUMMARY_TARGET_CHARACTERS` | initial durable recent-summary target, integer 512–32768 and not smaller than the archive target (default 8192); later Settings saves persist in PostgreSQL |
| `Embeddings:BaseUrl` | `HARNESS_EMBEDDINGS_BASE_URL` | OpenAI-compatible embeddings endpoint base URL |
| `Embeddings:Model` | `HARNESS_EMBEDDINGS_MODEL` | embedding model identifier stored with each vector |
| `Embeddings:Dimensions` | `HARNESS_EMBEDDINGS_DIMENSIONS` | exact model output dimensions, integer 1–4096 |
| `Embeddings:RequestTimeoutSeconds` | `HARNESS_EMBEDDINGS_TIMEOUT_SECONDS` | embedding request timeout, integer 1–900 |
| `Workspaces:RootPath` | fixed to `/var/lib/harness/workspaces` in Compose | required absolute, non-filesystem-root directory; an operator-configured root symlink is accepted, but UUID-derived agent directories may not be symlinks |
| `Tools:RootPath` | `/var/lib/harness/tools` (Compose and Kubernetes set it explicitly) | absolute; the server-writable language-pack tools volume, mounted read-only into each owner Pod's execution container at `/opt/harness-tools`. Missing or unwritable, installs are refused and the rest of Harness runs. See [Language packs](language-packs.md). |
| `WebPush:PublicKey` | `HARNESS_WEB_PUSH_PUBLIC_KEY` | optional URL-safe base64 VAPID P-256 public key; configure all three Web Push values together |
| `WebPush:PrivateKey` | `HARNESS_WEB_PUSH_PRIVATE_KEY` | matching URL-safe base64 32-byte VAPID private scalar; server-only secret |
| `WebPush:Subject` | `HARNESS_WEB_PUSH_SUBJECT` | absolute `https:` or `mailto:` VAPID contact URI |
| `ProjectStorage:HelperSocketPath` | Kubernetes manifest only | absolute path of the [storage-mount helper](remote-storage.md) socket; default `/run/harness-storage/helper.sock`. Without a helper every remote project is offline; local projects are unaffected |
| `ProjectStorage:HelperTokenPath` | Kubernetes manifest only | absolute path of the helper's control token, re-read after a 401; default `/run/harness-storage/token` |
| `ProjectStorage:CredentialPath` | Kubernetes manifest only | server-only directory for SMB credentials (one 0600 file per project); default `/var/lib/harness/storage-credentials`; refused inside workspaces or shared control directories |
| `ProjectStorage:ProbeIntervalSeconds` | direct backend key only | remote-share probe interval, integer 2–300 (default 10); cached availability older than twice this is re-probed on demand. Also bounds how long a share stays mounted after an Administrator withdraws its [approved root](remote-storage.md#approved-roots) |
| `ProjectStorage:DeniedNetworks` | Kubernetes manifest only | comma-separated CIDRs no project share server may be in, besides the fixed loopback/link-local/unspecified/multicast/broadcast refusals ([Server addresses](remote-storage.md#server-addresses)); default `172.16.64.0/18,10.96.0.0/12` (the pod and service networks of the [original multi-node site](../deploy/kubernetes/sites/home/README.md); a site sets its own cluster's networks), `none` for no extra networks. Must equal the helper's `HARNESS_STORAGE_DENIED_NETWORKS` |
| `ProjectStorage:NodeAddresses` | Kubernetes manifest only | comma-separated cluster node LAN addresses no project share may use, empty by default; only an early field error, because the helper derives its own node's addresses and is authoritative ([Server addresses](remote-storage.md#server-addresses)) |
| `ProjectStorage:StallAbortSeconds` | direct backend key only | silence after which a remote share is force-detached so blocked operations fail, integer 10–600 (default 30) |
| `Upstream:CredentialKeyPath` | not in Compose by default | optional absolute path of the server-only key file that encrypts stored credentials (owners' GitHub upstream tokens and SSH keys, shared MCP server headers and tokens and each account's own for a per-account MCP server, shared HTTP provider credentials, the SMTP password, the eBay Client Secret) and the sign-in key ring; once set, sign-in needs the file; see [Credential key](#credential-key) |
| `Mcp:OAuth:RedirectUri` | direct backend key only | optional OAuth callback URL for [MCP sign-in](#mcp-oauth): absolute `https://`, or `http://` to a loopback host; overrides the managed HTTPS hostname |
| `Mcp:OAuth:ClientMetadataUrl` | direct backend key only | optional public `https://` URL (with a path) of Harness's OAuth client ID metadata document; unset (the default) disables CIMD |
| `Mcp:ElicitationTimeoutSeconds` | direct backend key only | how long an MCP request for input waits for the owner before it is declined, integer 30–900 (default 600) |
| `HttpsAutomation:Enabled` | Kubernetes manifest only | opt-in cert-manager reconciliation (browser HTTPS is served by `harness-web` itself); disabled outside a prepared Kubernetes deployment |
| `HttpsAutomation:ApiBaseUrl` | Kubernetes manifest only | Kubernetes API HTTPS origin; defaults to the in-cluster service |
| `HttpsAutomation:Namespace` | Kubernetes manifest only | namespace containing Harness and its fixed-name TLS resources; defaults to `harness` |
| `HttpsAutomation:TokenPath` | Kubernetes manifest only | absolute path to the server-only projected Kubernetes token |
| `HttpsAutomation:CaCertificatePath` | Kubernetes manifest only | absolute path to the Kubernetes API CA certificate |
| `HttpsAutomation:PublicCaCertificatePath` | Kubernetes manifest only | absolute path to the projection containing only the public Harness CA certificate |
| `HttpsAutomation:ExternalAddress` | Kubernetes manifest only | optional operator-facing DNS target shown in Settings |

## Durable Runtime Settings

| API field | Initial value | Accepted range / meaning |
|---|---:|---|
| `reservedCompletionTokens` | 4,096 | 1–131,072; headroom for actual prompt admission, not occupied input. |
| `foregroundExecTimeoutSeconds` | 900 | 1–86,400. |
| `backgroundExecTimeoutSeconds` | 3,600 | 1–604,800; a tool can explicitly request unlimited background duration where allowed. |
| `interactiveSessionLimit` | 3 | 1–8 per run; independent process-wide limits remain. |
| `archiveSummaryTargetCharacters` | 4,096 | 512–32,768. |
| `recentSummaryTargetCharacters` | 8,192 | 512–32,768 and at least the archive target. |
| `compactionEnableThinking` | `false` | Request optional thinking for conversation/tool summarization when supported. |
| `compactionPromptCaching` | `true` | Reuse matching conversation and tool-pair summary prefixes. |
| `memoryPromptCaching` | `true` | Reuse matching Memory Wiki curation and maintenance prefixes. |
| `skillLearningPromptCaching` | `true` | Reuse matching skill-learning prompt prefixes. |
| `deviceCaptureRetentionDays` | 7 | 1–365; how long device captures (`desktop_view`, `desktop_act`, `desktop_record` output) and their previews are kept ([media](media.md)). Settings → Runtime → Devices; a `PUT` that omits it keeps the stored value. |
| `taskLedgerEnabled` | `true` | The [task ledger](coding.md#the-task-ledger) of coding conversations, from each conversation's next turn. Settings → Runtime → Task ledger; a `PUT` that omits it keeps the stored value. |
| `taskLedgerMaximumContinuations` | 3 | 0–20; how many times in a row without progress a lead that stopped with parts left to go on with is sent on, which uses tokens without a message from the user. 0 never sends it on. Likewise optional in a `PUT`. |
| `goalMaximumFollowUps` | 50 | 1–500; how many times the agent is sent on for one [goal](commands.md#goals), counted from when it was set or resumed, before the goal pauses. Each time uses tokens without a message from the user. Settings → Runtime → Goals; optional in a `PUT`. |
| `revision` / request `expectedRevision` | Read current value | Optimistic concurrency; copy the current contract exactly rather than inventing an independent revision. |

The first reserved-headroom and summary-target values can be seeded from the deployment keys above. Later saves persist across restart. Thinking and prompt-prefix changes apply at new provider-call boundaries; in-flight calls retain their admitted options. Enabling thinking can consume response capacity and increase latency. It does not bypass existing output/context limits. Conversation summary output budgets derive from the configured targets, the size of a summary slot and actual provider headroom; the short tool-pair summary allowance is a separate limit. llama.cpp receives `cache_prompt` for prefix reuse. When `/props` advertises exactly two slots, Harness also sends main conversations to slot 0 and background generation to slot 1; slot placement is independent of these reuse controls. A one-slot server cannot isolate those lanes, and with more slots llama.cpp chooses the slot itself ([Prompt caching](providers.md#prompt-caching-and-accounting)). Engines with automatic global prefix caching, including vLLM and TensorFold, may not provide a request-level opt-out. TensorFold requires the [compatibility launcher and grammar dependencies](providers.md#tensorfold) for exact counting and schema-based background work; the launcher keeps the native server thinking budget at `0` while Harness selects each request's policy.

## Provider roles

[Providers](providers.md#provider-defaults) lists the actual default-resolution chains. The imported embeddings section becomes a provider whose [Use for](providers.md#use-for) is Embeddings; when it reuses the imported chat or compaction provider instead, that provider's becomes Both. Embedding dimension/model identity must match the endpoint; 768 in Compose is an example default, not a property of every embedding model. Factual indexing uses embeddings; procedural skill retrieval does not.

Image, music and sound-effect generation have no deployment keys: their providers and defaults exist only in the registry (Settings → Providers), and the music and sound-effect defaults are schema 6 columns (`provider_defaults.default_music_generation_provider_id`, `default_sound_effect_generation_provider_id`). Generated audio is encoded with the server image's `ffmpeg`; the server needs HTTP access to the Gradio servers' origins ([Stable Audio](providers.md#stable-audio)). Reranking has none either: its provider and default are registry entries, the default a schema 8 column (`provider_defaults.default_reranking_provider_id`, [Reranking](providers.md#reranking)).

## Container paths and toolchain

`Workspaces:RootPath` is the managed root: each owner's tree is `users/<owner>` beneath it, and `.harness-retirements` stays directly in it, outside every owner's tree (a remote project's copies are retired on its share instead, see [Media](media.md#retiring-staged-copies)). The server creates an owner's tree only when `.harness-backing` exists in the root and `users` is provisioned, so an unmounted store is unavailable rather than empty.

`Execution:*` configures owner Pods ([Owner Pods](execution.md#owner-pods)). With `Execution:Namespace` absent, as under Compose, execution reports unsupported. Otherwise `Node`, `ExecutionImage`, `NativeImage`, `HostWorkspaceRoot`, `HostNativeRoot`, `HostControlRoot`, `HostToolsRoot`, `ServerNativeRoot` and `ServerControlRoot` are required; `MaximumActivePods` (4), `MaximumSignInPods` (2), `IdleTimeoutSeconds` (600), `StartupDeadlineSeconds` (120) and `TerminationGraceSeconds` (60) are optional. Host paths are what Pods mount, the others what the server sees. A `ServerControlRoot` that would make any control socket's complete path longer than 107 bytes stops the server at start: there is no other transport.

Inside its Pod, an execution container always uses `/workspaces` and `/run/harness-exec/{runtime.sock,token}`; the server reaches them through its own view of that generation's control leaf. The server-only credential paths must lie outside the workspace, native-state and control roots, which is checked at start.

Commands get their `LANG`/`LC_ALL` and `TZ` from `HARNESS_EXEC_LOCALE` and `HARNESS_EXEC_TIME_ZONE`, which the execution image sets to `en_US.UTF-8` and `America/Phoenix`. The time zone is the **instance's time zone**, one zone for commands, the status snapshot, the `yield_until` reply and Dreaming's local days: `HARNESS_EXEC_TIME_ZONE` when set for the server, otherwise the server's own zone (in Kubernetes the node's); when it differs from the image's default the server names it on each owner Pod, which the admission policy admits ([deployment README](../deploy/kubernetes/sites/home/README.md#time-zone)). The admission policy allows owner Pods no other environment, so changing the locale means rebuilding that image; the locale and IANA zone must exist in it. Per-agent `$HOME`, `$TMPDIR` and `.tools` are persistent workspace directories; global `/tmp` and `/dev/shm` are bounded volatile mounts.

Native CLIs run only in each owner's native worker, at fixed image paths with versions pinned in code and checked at image build ([Native worker](execution.md#owner-pods)); the server has no native configuration, and Compose reports native providers unavailable. The Cloak bridge uses `Channels:Cloak:StatePath`, `NodeExecutablePath`, and `BridgeScriptPath`. These settings are implementation paths, not model-visible credentials. The [Dockerfile](../src/Harness.Server/Dockerfile) and package lockfiles are authoritative for shipped tool versions.

| Key | Default | Meaning |
| --- | --- | --- |
| `Channels:Cloak:StatePath` | `/var/lib/harness/channels/cloak` | private per-account bot tokens, identities and keystores |
| `Channels:Cloak:NodeExecutablePath` | `node` | Node runtime that runs the bridge; Core passes it `--expose-gc`, which the bridge requires ([channels](channels.md#outbound-attachment-limits)) |
| `Channels:Cloak:BridgeScriptPath` | `CloakAdapter/bridge.mjs` beside the server | bridge entry point |
| `Channels:Cloak:SupervisorExecutablePath` | `/usr/local/bin/harness-cloak-supervisor` | static supervisor that starts each bridge process |
| `Channels:Cloak:MediaRootPath` | `/tmp/harness-cloak-voice` | volatile per-account voice media spool |
| `Channels:Cloak:AuthenticationTimeoutSeconds` | `45` | deadline for verifying a submitted bot token, integer 5–300 |
| `Channels:Cloak:VoiceTurnDetection` | `live` | how voice decides a speaker has finished: `live`, `shadow` or `off` ([voice turn detection](channels.md#voice-turn-detection)) |
| `Channels:Activity:ProviderDelaySeconds` | `20` | how long a channel turn may wait on a silent provider before its activity indicator reports the delay, integer 5–300 |

`HARNESS_PORT` controls the external web port and `HARNESS_BIND_ADDRESS` (default `127.0.0.1`) the host address it is published on; neither is a server listener setting. Web Push requires all three VAPID values together. Kubernetes HTTPS keys in the table are not forwarded by the supplied Compose service. Add explicit deployment configuration rather than assuming a host environment override exists.

## Private ESPHome voice devices

| Key | Default | Purpose |
| --- | --- | --- |
| `VoiceDevices:AllowedNetworks` | Empty | Private IPv4 CIDRs approved for connections on TCP 6053. Use a reserved device address with a `/32` prefix for a single satellite. |
| `VoiceDevices:PlaybackBaseUrl` | Unset | LAN HTTPS origin the device uses to fetch reply audio. |
| `VoiceDevices:PythonPath` | `/opt/harness-esphome/bin/python` | Interpreter for the pinned ESPHome bridge environment. |
| `VoiceDevices:BridgePath` | `/opt/harness-esphome/bridge.py` | ESPHome bridge entry point. |

See [Voice devices](voice-devices.md) for Kubernetes and Compose settings, certificate trust, pairing and playback checks.

## Live voice context

Cloak voice context uses the following server deployment keys. Environment
variables replace each `:` with `__`; the supplied Compose file does not forward
arbitrary host variables. These settings apply to each active voice channel and
are independent of the binding's Allowed Users and agent-name trigger options.

| Key | Default | Accepted range | Meaning |
| --- | --- | --- | --- |
| `Channels:VoiceExpression:Endpoint` | unset | HTTP(S) URL | Complete URL of a self-hosted typed decision endpoint for opted-in Zonos voice replies. |
| `Channels:VoiceExpression:Variant` | `canonical` | `canonical` or `jev2` | Use the canonical question set or the Jev-Style 2B-v4 questions with calibrated, sparse expression selection. |
| `Channels:VoiceExpression:Model` | unset | model identifier | Optional model requested from the decision endpoint. The Jev2 variant requests `jev-style-2b-decision-v4`. |
| `Channels:VoiceExpression:DeadlineMilliseconds` | `1000` | `1`–`1000` | Deadline for optional context lookup and decision. |
| `Channels:VoiceExpression:MaxConcurrentDecisions` | `1` | `1` or `2` | Maximum locally outstanding requests to the decision backend. Further replies use the voice default. Cancelling a request can leave inference running on the backend. |
| `Channels:VoiceExpression:Calibration:Gain`, `:BiasMix`, `:Deadzone` | `1`, `0`, `0` | gain and mix `0`–`1`, deadzone `[0,1)` | Continuous adjustment for the canonical variant after mapping scores to native expression ranges. |
| `Channels:VoiceExpression:Calibration:Neutral:<control>` | `0` | Native range of the named control | Canonical-variant median output for the named control on the neutral part of the development set. |
| `Channels:VoiceContext:TranscriptRetentionMinutes` | `30` | `1`–`1440` | Recent transcript retention window. |
| `Channels:VoiceContext:DepartedParticipantRetentionMinutes` | `10` | `0`–`1440` | How long a departed participant remains in the live roster; zero removes it immediately. |
| `Channels:VoiceContext:MaxTranscriptsPerChannel` | `2000` | `1`–`100000` | Maximum retained transcript entries in one channel. |
| `Channels:VoiceContext:MaxTranscriptCharactersPerChannel` | `1000000` | `1`–`10000000` | Maximum retained transcript text, measured in UTF-16 characters. |
| `Channels:VoiceContext:MaxRetainedParticipants` | `10000` | `1`–`10000` | Maximum retained current and departed participant entries in one channel. |

The server validates these values when creating its context store. Participant
expiration also removes that participant's transcripts. Retention and transcript
capacity eviction remain visible in the context snapshot; exceeding participant
capacity retires the affected context with an explicit failure. These limits bound
retained application state; they do not promise a particular room size,
transcription throughput or native media memory use. Context lasts only for the
current listening session and is discarded when that session retires or the
server restarts. See [live voice context](channels.md#live-voice-context) for the
collection and response-authority contract.

## Logging

Every mode of the server image (the server, and an owner Pod's execution and native-worker containers) loads [`appsettings.json`](../src/Harness.Server/appsettings.json): Harness categories log at `Information`, while ASP.NET Core request/endpoint/result logging is limited to `Warning`. Kubelet and Docker rotate container logs by size, so per-request entries for health, readiness and owner Pod probes would otherwise displace actual warnings within hours. Outbound provider `HttpClient` start/end/failure entries stay at `Information` because they are the only log trace of some transport outages; durable run, maintenance and index records remain the authoritative failure state. Raise a category temporarily with the standard override, for example `Logging__LogLevel__Microsoft.AspNetCore=Information`, rather than editing the image.

## Database connections

Harness adds these settings to `ConnectionStrings:Postgres` ([`DatabaseConnections.cs`](../src/Harness.Server/DatabaseConnections.cs)). One that the connection string already has is left as it is.

| Setting | Why |
| --- | --- |
| `Options=-c jit=off -c random_page_cost=1.1` | PostgreSQL's defaults suit long reports on rotating disks. Harness's statements are short: compiling one took 18 ms where running it took 1.5. Options of your own are added after these, so `-c jit=on` turns it back on |
| `No Reset On Close=true` | a returned connection keeps its plans and is ready for the next request; the reset ran seven statements for each use. It is safe because every owner, lock and setting ends with its transaction; code that sets something for a whole session breaks this rule and `DatabaseConnectionsTests` |
| `Max Auto Prepare=128`, `Auto Prepare Min Usages=3` | a statement a connection runs for the third time is prepared and planned once. Costs a few megabytes of database memory for each connection. With a pooler in transaction mode in between (PgBouncer before 1.21), set `Max Auto Prepare=0` |
| `Maximum Pool Size=90` | stays below PostgreSQL's default of 100 connections, three of them reserved: a request at the limit waits for a free one instead of failing |

The database server itself needs no settings beyond PostgreSQL's defaults. A larger `shared_buffers` (512 MB instead of 128) saved about 2 % of the database's time on production-like data that fits into the machine's memory, and takes that memory from everything else on a small machine.

## Secrets and safe inspection

Provider/channel text and credential fields must decode to valid Unicode without NUL before normalization. Invalid JSON string escapes or field-name text receive ordinary bounded validation errors without echoing secret values. Valid credential whitespace and literal escape sequences are preserved; the system does not silently trim or repair an opaque token.

Do not put real provider tokens, channel key stores, connection strings, runtime control tokens or private VAPID material in docs, shell history or source control. Some workspace-based tools intentionally keep credentials in the agent’s private home; those backups are credential-bearing. `docker compose config` can expand secrets, so use `--quiet` for structural validation and redact inspected output.

A checked-in deployment describes desired values at its recorded point in history. Check the live service’s effective configuration separately; old incident logs or successful tests do not update a running model process.

## Settings refresh

A newer runtime-settings load or write supersedes older pending reads. A delayed success or failure cannot
replace the accepted settings or their revision. In-flight writes also prevent a
same-tick duplicate save and a competing reload in the same application instance. Server revision checks and
the actual subsequent-call activation policy remain unchanged.

## Web Search

`WebSearch:StatePath` / `WebSearch__StatePath` selects the server-only credential directory, default `/var/lib/harness/web-search`. The owner saves enablement, key, SafeSearch and locale defaults together through **Settings → Web Search**. This is independent of model-provider and runtime settings and starts disabled. Its persistent volume is mounted only in the server. See [Web Search](web-search.md) for storage, deployment, query and quota boundaries.

## MCP OAuth

[MCP sign-in](mcp.md#oauth) needs a callback address that the Administrator's browser can open. By default it is `https://<hostname>/api/mcp/oauth/callback` for the hostname configured in **Settings → HTTPS** (managed HTTPS, `HttpsAutomation`). Set `Mcp:OAuth:RedirectUri` to use another address: an absolute `https://` URL, or `http://` to a loopback host (for example `http://localhost:8080/api/mcp/oauth/callback`; when the browser cannot open that address, the owner pastes it into the sign-in dialog instead). Without either, sign-in is unavailable and the server shows why. The callback is the redirect URI registered with each authorization server (dynamic registration sends it as the only one), so a pre-registered client must list exactly this URL.

`Mcp:OAuth:ClientMetadataUrl` turns on the client ID metadata document (CIMD) for authorization servers that support it, ahead of dynamic registration: set it to a public HTTPS address that serves `GET /api/mcp/oauth/client-metadata` of this Harness (for example through a reverse proxy). Authorization servers must be able to fetch it, so it is off by default for LAN installations; a pre-registered client always takes precedence. Tokens and client secrets are encrypted with the [credential key](#credential-key); without it, sign-in cannot store tokens.

## Credential key

`Upstream:CredentialKeyPath` / `Upstream__CredentialKeyPath` names a file holding base64 of 32 random bytes (for example `openssl rand -base64 32`). Harness reads it once and uses it (`CredentialProtector`) to encrypt stored credentials (AES-256-GCM) in PostgreSQL: owners' project upstream tokens, owners' [SSH private keys](ssh.md), and shared [MCP server](mcp.md#credentials) static headers, bearer tokens, OAuth tokens and pre-registered OAuth clients, each account's own headers, token or OAuth tokens for a [per-account MCP server](mcp.md#per-account-credentials), and shared [HTTP provider credentials](providers.md#credentials), each bound to its project, key, server (and, for an account's own, the account) or provider, plus the account recovery SMTP password and the [eBay](ebay.md) Client Secret (bound to its Client ID). The name predates MCP; one key protects every credential kind. It also encrypts the Data Protection key ring that session tickets and antiforgery tokens depend on, which is stored in PostgreSQL (`data_protection_keys`): with the path set and the file absent, a new key ring key cannot be written and an existing one cannot be read, so sign-in and every signed-in request fail until the file is there. Without the path the key ring is stored unencrypted. The key never enters the database, the environment of child processes or an owner's execution container. The path must be outside `Workspaces:RootPath` and the execution-control directory, and the file must not be readable by other users; a symbolic link (a Kubernetes Secret mount) is followed. Without the path, upstreams still work for public repositories (fetch only), but tokens cannot be saved or used (`credentialStorageAvailable: false`, and a new token is refused before it reaches GitHub), MCP servers and HTTP providers can be saved only without a credential (`credential_storage_unavailable`), and SSH keys cannot be created (Devices → SSH says why). Replacing the key ends every session and makes saved tokens unreadable (`credential_key_changed`) until they are entered again; back the key up with the database if tokens should survive a restore. Kubernetes mounts it from the `harness-upstream-credential-key` Secret, which the manifest's key path makes required ([runbook](../deploy/kubernetes/sites/home/README.md#github-upstream-credential-key)); with Compose, bind-mount a private key file read-only into the server service and set the variable. The server needs outbound HTTPS to `github.com` and `api.github.com`. See [GitHub upstream and pull requests](upstream.md).

## Implementation reference

[`compose.yaml`](../compose.yaml); [`RuntimeSettings.cs`](../src/Harness.Server/RuntimeSettings.cs); [`ProviderRegistry.cs`](../src/Harness.Server/ProviderRegistry.cs); [`SkillStore.cs`](../src/Harness.Server/SkillStore.cs); [`Program.cs`](../src/Harness.Server/Program.cs).

[Documentation index](README.md) · [Project README](../README.md)
