# Channel adapters and the Cloak implementation

## Current contract

Harness ships Cloak as its first external channel adapter. The same boundary is intended for Discord, Slack, Telegram, Matrix, and later adapters:

> Harness owns agents, authorization, canonical conversations, turns, runs, and durable delivery state. An adapter owns native authentication, connection lifecycle, encryption, identifiers, command registration, and message projection.

Web Chat is not an adapter. It reads the canonical PostgreSQL records and remains the lossless source of truth. A channel is a deliberately lossy external ingress/projection: reasoning, tools, live deltas, and Web-only turns are not mirrored merely because they exist in the canonical transcript.

The installed `cloak` descriptor advertises inbound/outbound text for direct and server-channel conversations, outbound server-channel typing and activity reactions, authentication, and runtime health. It does not claim threads, replies, history import, message edits/deletes, inbound or agent-selected reactions, file transfer, read receipts, streaming, voice, webhooks, or administrative actions. Cloak SDK 0.2.1 requires a server cursor for typing and rejects reactions on direct messages, so Harness correctly limits both presentation features to server channels.

## Attachment boundary

Core now owns durable message attachments independently of any channel provider. The Web composer uploads one bounded multipart file at a time, stages it against the exact owned conversation, and submits only opaque attachment IDs with the normal turn. Admission locks and claims those rows in the same transaction as the user message and queued run; an idempotent retry must preserve both text and ordered IDs. Core classifies each attachment as `file`, `image`, `video`, or `audio`, keeps immutable canonical bytes for safe Web download, and gives the selected agent a writable `inbox/<attachment-id>/<safe-name>` workspace copy plus a generated kind/MIME/integrity manifest. Common safe image types render inline and common audio/video types use native controls; unsafe or browser-unsupported media remains downloadable. Limits are eight files per turn, 10 MiB per file, and 25 MiB aggregate.

The channel contract deliberately separates that storage policy from native transport. The directional `IChannelInboundAttachmentsCapability` and `IChannelOutboundAttachmentsCapability` contracts move typed `file`/`image`/`video`/`audio` streams to or from opaque `ChannelAttachmentReference`/`ChannelAttachmentReceipt` values and are validated against the corresponding advertised flags at startup. Encryption, wrapped keys, permission grants, native token syntax, media presentation, and remote retention remain adapter responsibilities.

Cloak intentionally does not advertise either attachment flag today. Its public bot SDK 0.2.1 says file upload is closed to bots, does not expose a supported bot download helper, and documents REST credentials as server-disabled. The bridge recognizes first-party `[file:<id>:<name>]` message tokens only to infer a conservative media kind from the safe filename extension and replace the token with an explicit unavailable notice; it never pretends the bytes were received. Once Cloak ships its bot file APIs, the adapter can supply its authoritative MIME/kind metadata and implement the existing neutral stream seam without changing Core attachment ownership or the Web contract.

## Core vocabulary and authority

- A **channel plugin** is a compiled-in type such as `cloak`.
- A **channel account** is one owner-scoped authenticated bot installation of that type.
- A **native address** is an opaque `(scope?, conversation, thread?)` tuple. For Cloak, a group address is `(serverId, channelId, null)` and a DM is `(null, dmId, null)`.
- A **binding** maps exactly one native address to one Harness agent and one currently active Harness conversation.
- An **allowed user** is an exact, opaque native user ID on one binding. Labels are presentation only.
- An **inbox event** is a native occurrence durably received before policy evaluation.
- An **outbox item** is one durable projection of a completed channel-originated Harness turn.

PostgreSQL is authoritative for owners, accounts, bindings, allowlists, agents, conversations, runs, canonical messages, and delivery bookkeeping. Cloak is authoritative for its identity, membership, permission grants, native IDs/times, E2EE key state, connection state, and any eventual rejection. Native display names never authorize anything.

Provider, model, and thinking-level selection belongs to the binding's active canonical conversation, not to the channel adapter. The Channels form configures that conversation when a route is created or edited; Web Chat may later change the same selection. A channel-side or management-side `/new` rotation atomically copies the active conversation's latest selection into its replacement, while the preserved prior conversation retains its own selection and transcript.

## Provider-neutral plugin boundary

`IChannelPlugin` supplies a validated descriptor. `ChannelAdapterCatalog` snapshots all installed plugins at startup and rejects duplicate types, unknown flags, invalid field schemas, missing binding guidance, and descriptor/interface drift. Secret descriptor fields can only cross the no-store, write-only authentication endpoint; they never enter generic JSON configuration or API reads.

The descriptor also translates Core's stable binding fields into provider terminology for each supported conversation kind. It supplies provider-specific labels, requiredness, placeholders, and help for display labels, scope/conversation/thread IDs, and allowed user IDs. The web UI renders that metadata without branching on adapter type, so a Discord adapter can say server/channel, Slack can say workspace/channel, and Cloak can say server/channel/DM while Core continues to store only opaque normalized addresses.

Transport execution is separate from discovery:

- `ChannelInboundEnvelope` carries a bounded event key/kind, direct-or-group kind, opaque address, sender/message/group IDs, text, and optional native time.
- `IChannelRuntimeTransport.SendAsync` receives a stable Core delivery ID and normalized target.
- `IChannelOutboundTypingIndicatorsCapability.SetTypingAsync` receives a stable processing indicator and desired boolean state; Core owns when an authorized turn is active while each adapter translates provider TTL, throttling, and routing semantics.
- `IChannelOutboundReactionsCapability.SetTurnActivityAsync` receives the exact source-message target plus a semantic phase, provider-delay flag, and active-subagent count. Core never chooses provider emoji or reaction APIs; each adapter owns that translation and reconciliation.
- `ChannelSendResult` distinguishes `Retryable` (known not to have reached the wire), `Indeterminate` (possibly on wire), `Rejected`, and `Failed`.
- `ChannelRuntimeTransportCatalog` requires exact agreement between outbound descriptors and installed runtime transports without exposing Cloak types to inbox/outbox Core code.

Webhook, long-poll, gateway, and SDK-sidecar lifecycle APIs intentionally do not appear on `IChannelPlugin`. Each adapter supervises its actual topology while calling the same normalized Core stores.

## Cloak protocol boundary

Harness pins the official ESM `@cloak-software/bot-sdk` package at `0.2.1` under Node 24.13.1. A narrow JSON-lines bridge runs as a child process per enabled account. The token is written once over redirected stdin; it is not an argument, environment variable, database value, or log field. The bridge accepts only startup, send, typing, activity, and stop messages and emits only bounded normalized lifecycle, inbound, send-result, typing-result, activity-result, and rejection messages.

The SDK—not Harness—implements Cloak authentication, AES-256-GCM/HPKE encryption, server key epochs, DM keys, reconnect, and wire framing. Harness never handles ciphertext or reimplements crypto. An undecryptable SDK message has empty content and is dropped; ciphertext is never substituted as user text.

The default hosted endpoint is the SDK default (`wss://cloak.expatiate.net:2001`). A self-hosted `wss://` gateway can be configured. Plain `ws://` is rejected unless `allowInsecure` is explicitly enabled for local development, because the bot token crosses that connection.

The bridge declares `view_text`, `message_send`, `reaction_add`, and `message_read_history`. A declaration is not a grant: a Cloak administrator still approves permissions per server, and the server remains authoritative if permissions change. SDK permission updates are tracked per observed server and the first missing grant is surfaced as a runtime warning without pretending that other servers are unusable. History permission is used only to relocate an exact admitted source message after a bridge/Harness restart so stale bot-owned activity reactions can be reconciled; Harness still does not import channel history or enumerate members.

For Cloak bindings, a server channel uses the exact `serverId` and parent `channelId` carried by `messageCreate`; a direct message has no server and uses `dmId`, which Cloak also exposes as `channelId`. A forum binding also uses the parent forum `channelId`: individual post IDs are discovered from the live message container field and must not be entered into the binding form. Allowed senders use exact `authorId` values. Channel, server, and user names remain display-only and never authorize or route traffic; a channel `groupId` is not the channel ID and is not part of a Harness binding.

The pinned SDK documents its high-level channel creation/selection API only for text channels. Cloak's first-party client protocol nevertheless defines forum channels as type `4`, a forum-post entry operation (`751`), and an additive live-message container ID. Harness uses the SDK's documented `raw` escape hatch only for that narrow adapter-owned gap. The opcode and validation live in the Cloak bridge, never Core; all other SDK authentication, selection, encryption, message, typing, and reaction operations remain mapped SDK calls. This is deliberately covered by adapter tests because raw frames do not carry the SDK's compatibility guarantee.

## Authentication, identity, and keys

A Cloak token has `botId.tokenId.secret` shape and is shown once by Cloak. Authentication starts a verification bridge and requires a successful SDK login before Harness marks the account authenticated. The token-derived bot ID is compared with any stored identity before login, and the verified SDK identity is compared again afterward. A different bot cannot reuse an existing account's keystore; deleting the channel account is the explicit destructive reset.

Each account owns this private state beneath `Channels:Cloak:StatePath`:

```text
<owner UUID N>/<account UUID N>/
  token          # write-only credential, mode 0600
  identity.json  # bounded non-secret bot identity metadata, mode 0600
  keys.json      # SDK-owned E2EE keystore, mode 0600
```

Directories are mode `0700`; writes of Harness-owned files are temporary-file + flush + atomic replace. The keystore exists before first login because Cloak identity publication is server-side write-once and SDK shutdown flushes keys. Clearing authentication removes the token first and preserves identity/keys for safe reauthentication. Deleting the channel account purges its exact state directory. Changing gateway configuration disables the account and clears its old credential, preventing a status refresh from authenticating stale credentials against a new endpoint.

An enabled account must be disabled before its token can be replaced. This prevents two live SDK processes from touching the same durable E2EE keystore during credential verification. Explicitly clearing authentication first commits the disabled/unconfigured database state and then removes the adapter credential, so routing remains fail-closed even if filesystem cleanup reports an operational error.

This directory is credential-bearing state. Back it up together, restore it privately, never mount it into the command-execution sidecar, and never copy one account's keys to another account. Loss may make old encrypted traffic undecryptable and may conflict with Cloak's published bot identity.

## Connection lifecycle

The hosted runtime starts one bridge for every enabled authenticated Cloak account after database initialization. Account revision/authentication changes stop or restart only that process. The SDK performs normal reconnects; Harness reports `starting`, `ready`, `reconnecting`, `error`, or `stopped` in `channel_account_runtime` and exposes bounded diagnostics in the Channels view.

Process startup and exit use bounded exponential backoff with jitter rather than a tight restart loop. A ready event observed during the startup handoff is retained, so a fast connection cannot leave outbound delivery falsely disabled. Authentication and account deletion explicitly stop the process, and application shutdown gives the SDK time to destroy and flush the keystore before killing a stuck child.

The current deployment intentionally has one Harness server replica. Before enabling multiple replicas, add a database-backed exclusive runtime lease per account; SDK reconnect alone is not a cross-instance ownership mechanism.

## Inbound behavior

The SDK's `messageCreate` event is a firehose for visible server channels and DMs; there is no per-channel subscription. The bridge:

1. ignores the bot's own messages;
2. ignores empty/undecryptable text;
3. prevents a registered command from also becoming a user turn;
4. maps the stable native message UUID to `eventKey = message:<messageId>`;
5. preserves server/channel/DM/user/message/group IDs as opaque strings; and
6. durably inserts the normalized event before Core processes it.

The inbox uniqueness key `(owner, account, eventKey)` is the final deduplication authority. A leased worker rechecks, in one transaction, that the account is enabled/authenticated, the exact address has one enabled binding, the binding kind matches, the attached conversation still exists, and the exact native user is enabled. Default deny is absolute: an empty allowlist admits nobody; names do not match IDs. A single-conversation binding requires an exact thread match. A sub-conversation binding requires a non-null native child ID beneath the exact configured container and never admits a parent-level message by accident.

Denied events retain their deduplication/audit metadata but their message body and sender display label are redacted after the decision. Admitted messages call the same `ConversationTurnAdmissionService` as the Web turn endpoint, so ownership, provider eligibility/snapshotting, request idempotency, one-active-run locking, run wakeup, and UI notification cannot drift. If a run is already active, the event remains pending and is retried instead of being dropped.

Harness does not import or search Cloak history. The agent receives the admitted channel message as a normal canonical user turn and therefore sees prior canonical Harness conversation context, including earlier admitted channel turns and Web Chat activity. It does not gain ambient access to unobserved or denied Cloak messages.

### Forum post isolation

`routing_mode` is a Core-owned policy with two values: `single` and `subconversation`. It does not encode “Cloak forum,” “Discord thread,” or any other provider term. The adapter emits a provider-native child as `ChannelNativeAddress.ThreadId`; Core authorizes the parent container and sender, then lazily creates one durable `channel_binding_subconversations` row for that child under a binding lock. The new conversation clones the binding template's agent/provider/model/thinking selection and is titled with bounded parent/post identity so it is immediately visible and recognizable in Web Chat.

Each post thereafter resolves to that exact child conversation. Runs, transcript, provider selection, cancellation, `/status`, typing, source-message reactions, terminal output, and delivery all carry the post ID. `/new` atomically replaces only that post mapping and retains both the old post transcript and every sibling mapping. `/model` and `/think` change only the current post. Editing the binding's provider/model/thinking changes defaults for future posts, not existing post conversations. Changing its agent or native topology removes active mappings only after proving no child has active work; the mapped conversations and transcripts remain ordinary retained Web Chat conversations.

The Channels form exposes this as **Channel format** only when an adapter advertises sub-conversation support. Cloak offers **Text channel — one conversation** and **Forum — one conversation per post**. A forum form asks only for server and parent forum channel IDs. Its normal binding-level “Start fresh” action is hidden because rotation without a post would be ambiguous; users invoke `/new` in the intended post. “Open defaults” opens the template conversation, while observed post conversations appear in Web Chat under the selected agent.

## Channel controls

The bridge registers `/new`, `/stop`, `/cancel`, `/model`, `/think`, `/status`, and `/help` before SDK login. Structured server invocations use the SDK command registry; exact case-insensitive DM text uses the same parser because Cloak does not dispatch registered commands in DMs. Cloak translates syntax into bounded semantic inbox kinds, then Core rechecks the exact account, address binding, and allowed user before acting. Commands never become transcript messages.

- `/new` starts a fresh canonical conversation while retaining the prior one.
- `/stop` and `/cancel` cancel the current queued/running response and pending/running tools. Cancelled channel turns do not later emit a generic failure response.
- `/model` shows the current model and a bounded live catalog. `/model <exact-model-id>` changes it only while idle, resets thinking to the model's advertised default, and clears an incompatible native continuation.
- `/think` shows current and supported levels. `/think <exact-level>` selects one; `/think default` restores the model's advertised default. Changes are idle-only.
- `/status` reports the binding label, provider, model, thinking, and queued/running/idle state without probing the provider.
- `/help` lists these controls.

Catalog failures, concurrent selection changes, busy conversations, and invalid exact values receive bounded replies without partial updates. Future adapters can map their own native interaction mechanisms to these same Core operations.

### `/new` conversation rotation

The command becomes a `start_fresh` inbox event, never transcript text.

Core rechecks the same account/address/user authorization under lock. It rejects rotation while the current conversation has active runs or background jobs, otherwise creates an ordinary conversation by copying the active conversation's provider/model/thinking selection and atomically moves either the single binding or the addressed sub-conversation mapping. Concurrent/redelivered copies converge on one result. The old conversation and transcript remain visible in Web Chat. Harness atomically finalizes the inbound command and creates its channel-native confirmation (or bounded busy/provider-unavailable response), so a crash cannot retain a terminal command without its durable response.

The management-side “Start fresh” action calls the same service with owner, binding revision, and a stable request ID.

## Typing indicators

An authorized message begins one Core processing indicator only after the inbox event and queued run commit atomically. Denied, malformed, busy, and control-command events never trigger typing. A provider-neutral reconciler derives desired typing state from admitted channel events whose runs are still `queued` or `running`; it refreshes active state every four seconds and is also woken immediately by admission and terminal outbox projection. That database-derived reconciliation restores indicators after a process reconnect or Harness restart without persisting misleading ephemeral state.

The Cloak adapter translates `true`/`false` into SDK `sendTyping()` calls for server channels. For a forum post it first enters the exact post, then performs the mapped typing operation. Cloak routes typing through the sender's selected channel cursor, so the bridge serializes post selection, typing, reactions, and message sends through the same local action chain. Repeated `true` refreshes the client-side indicator before Cloak clients expire it at roughly ten seconds; `false` clears it promptly when the run finishes. The SDK has no positive display acknowledgement, so typing remains best-effort: an indicator failure is logged but never changes the durable run or response outcome. Direct-message turns continue normally without a typing indicator because the pinned SDK exposes no DM-safe typing target.

## Turn activity reactions

Core derives one semantic activity snapshot for each admitted source message. Its mutually exclusive phase precedence is queued/seen, compaction, active Core tools, streamed response, then provider thinking. Unusual provider silence is an independent overlay after `Channels:Activity:ProviderDelaySeconds`; it applies while awaiting provider progress before or during a streamed answer, but never while a Core tool or compaction owns the time. Active subagents are tracked by stable provider-native IDs in a set, so duplicate lifecycle events cannot inflate the count and late/duplicate stops cannot underflow it. Provider adapters that do not report subagent lifecycle simply retain a count of zero.

Cloak translates the snapshot into bot-owned reactions on the admitted user message:

- 👀 seen/queued
- 🧠 thinking
- 🛠️ calling Core tools
- 🗜️ compacting context
- ✍️ responding or awaiting outbound dispatch
- ⏳ provider progress has been silent beyond the configured threshold
- 1️⃣ through 9️⃣ for that many active subagents; ten or more is 9️⃣ plus ➕, and zero removes the count reaction

Phase, delay, and count reactions may coexist. The bridge diffs the desired set and uses the SDK message `react()`/`unreact()` operations rather than accumulating new reactions. Live source messages remain in a bounded process cache. After restart, the bridge performs one bounded `fetchMessages` lookup around the event's native timestamp (or in the newest window when an older payload omitted time), requires the exact message ID, and removes any stale Harness-owned activity emoji before applying the desired set.

PostgreSQL stores only a cleanup-required bit on the admitted event, not ephemeral UI state. The reconciler rebuilds phase from durable run, tool, compaction, and outbox rows while provider silence, streamed-response state, and subagent membership remain bounded process-local observations. It wakes on ingress/run/delivery changes and also checks once per second. The cleanup bit is set before any nonempty adapter update and cleared only after the empty state succeeds, so process restarts retry stale-reaction removal. Adapter failures use bounded per-message exponential backoff and never alter run, tool, compaction, or delivery truth. Cloak direct messages continue normally without reactions because the SDK rejects DM reaction operations.

The local Codex adapter understands the app-server's typed subagent and collaboration lifecycle items and forwards stable start/stop membership into this contract. Harness's current isolated Codex thread configuration still disables multi-agent execution; this instrumentation is active for any provider/runtime that emits the lifecycle without silently enabling a broader provider capability.

## Outbound behavior and delivery truth

Only terminal results of turns that originated from a channel inbox event are projected back to that address. A turn started in Web Chat is canonical and visible there but does not unexpectedly broadcast to Cloak. Successful runs project their final durable assistant message and failed runs project a bounded generic failure. Cancelled runs produce no terminal answer because the explicit cancellation command already receives confirmation. Reasoning, tool arguments/results, provider errors, and transient deltas are never sent.

Projection is asynchronous and idempotent in PostgreSQL: one source inbox event can produce one outbox row. A worker records an attempt before invoking the account's runtime. Only failures explicitly known not to have crossed the wire retry, at most eight times with bounded exponential backoff and jitter; unexpected transport exceptions become indeterminate. Responses too large for Cloak's 1 MiB wire frame are split on Unicode boundaries into chunks of at most 512 KiB of plaintext; one Core delivery still covers the ordered sequence.

Cloak `send()`/`sendDM()` resolves when the frame is written, not when accepted or delivered. Harness therefore records a successful local dispatch as `indeterminate`, never `delivered`. A later `sendRejected` is correlated only when recent routing evidence identifies exactly one Harness delivery; ambiguous attribution fails closed and does not alter another item. Silence is not an acknowledgement.

An expired `sending` lease is converted to `indeterminate` rather than retransmitted: the old worker may have placed the frame on the wire. Likewise, if a later chunk of a multi-part response fails after any earlier chunk was dispatched, the whole result is indeterminate/possibly partial. These choices prefer honest uncertainty over visible duplicates. The Channels UI shows pending/failed/indeterminate counts and refreshes runtime state every five seconds.

## Durable tables

- `channel_accounts`: owner, type, non-secret configuration, authentication metadata, enabled state, revision.
- `channel_bindings`: exact native address, kind, one agent, one active canonical conversation, enabled state, revision.
- `channel_binding_subconversations`: exact native child ID and its current ordinary Harness conversation; deletion of a mapping never deletes that conversation.
- `channel_allowed_users`: exact native user ID, optional label, enabled state.
- `channel_conversation_rotations`: idempotent old/new conversation receipts.
- `channel_inbound_events`: normalized durable receipt, lease/disposition, binding/conversation/run linkage, and activity-reaction cleanup intent.
- `channel_outbox`: exact target/content and queued/sending/indeterminate/rejected/failed lifecycle.
- `channel_delivery_attempts`: one bounded outcome per attempt.
- `channel_account_runtime`: current process/identity/error timestamps for operations.

Composite foreign keys preserve owner scope; account/binding deletion cascades routing/transport records but not canonical conversations. A currently bound canonical conversation cannot be deleted accidentally.

## Setup and operations

1. Create a Cloak bot/token using Cloak's bot tooling and retain the token until authentication succeeds.
2. In Harness → Channels, add a Cloak account. Leave Gateway URL empty for hosted Cloak, or enter the exact self-hosted `wss://` endpoint.
3. Submit the token through Authenticate, then enable the account.
4. Add a direct or group binding using exact IDs observed/provided by Cloak. A text channel uses server ID + channel ID; a forum uses server ID + the parent forum channel ID and **Forum — one conversation per post**; a DM uses the DM conversation ID and no scope.
5. Select one Harness agent and enter every allowed native user ID. No wildcard exists.
6. Confirm runtime is `ready`; test a normal message plus `/status`, `/new`, and `/cancel`; inspect failed/unknown counters rather than assuming remote delivery.

Cloak login code `-2` is treated as a credential rejection and returns a validation error; transport, runtime, and SDK-version failures remain temporary service errors. Authentication tokens are write-only and are never included in API reads or diagnostic logs.

Configuration keys:

- `Channels:Cloak:StatePath` (default `/var/lib/harness/channels/cloak`)
- `Channels:Cloak:NodeExecutablePath` (default `node`)
- `Channels:Cloak:BridgeScriptPath` (default published `CloakAdapter/bridge.mjs`)
- `Channels:Cloak:AuthenticationTimeoutSeconds` (default 45, range 5–300)
- `Channels:Activity:ProviderDelaySeconds` (default 20, range 5–300)

Compose mounts `channel-data` at `/var/lib/harness/channels`. Kubernetes uses the Retain `harness-channel-state` PV/PVC at `/srv/harness/channels`. The image pins Node and the SDK dependency. Egress to the configured Cloak WebSocket endpoint must be allowed.

## Voice boundary and future work

Cloak's current SDK exposes a voice control plane plus an optional media layer, but Harness does not advertise or render voice bindings yet. Voice is not another text routing mode and will not reuse forum post rows. A correct provider-neutral design needs separate directional capabilities for join/leave, inbound audio, outbound audio, participant state, and interruption; explicit `voice_listen` consent; short-lived media credentials that are never logged; speaker attribution; transcription/TTS boundaries; reconnect and barge-in behavior; and a clear retention policy for audio versus canonical text. The Channels UI will show Voice only after an adapter implements those contracts end to end. Until then it stays absent rather than presenting a nonfunctional option.

## Deliberately unsupported today

- Cloak history import/search, attachment transfer, embeds, webhooks, REST, voice media, member enumeration, and moderation
- channel edits/deletes, inbound or agent-selected reactions, ordinary reply threads, read receipts, and live text streaming
- mention-only invocation and finer per-user tool permissions
- fan-out of Web-originated turns or one canonical turn to multiple bindings
- automatic channel/user discovery and cross-channel identity linking
- multiple active Harness server replicas for persistent gateway accounts
- runtime-loaded third-party adapter binaries

## Authoritative Cloak references

Implementation decisions are based on Cloak's official [quickstart](https://docs.cloak.chat/quickstart), [installation](https://docs.cloak.chat/install), [bot model](https://docs.cloak.chat/concepts/how-bots-work), [encryption lanes](https://docs.cloak.chat/concepts/encryption-lanes), [message delivery](https://docs.cloak.chat/concepts/message-delivery), [keys and keystore](https://docs.cloak.chat/concepts/keys-and-keystore), [connection lifecycle](https://docs.cloak.chat/concepts/connection-lifecycle), [permissions](https://docs.cloak.chat/concepts/permissions), [channels and groups](https://docs.cloak.chat/guides/channels-and-groups), [raw frames](https://docs.cloak.chat/guides/raw-frames), [sending](https://docs.cloak.chat/guides/sending-messages), [direct messages](https://docs.cloak.chat/guides/direct-messages), [typing and presence](https://docs.cloak.chat/guides/typing-presence-and-profile), [slash commands](https://docs.cloak.chat/guides/slash-commands), [voice overview](https://docs.cloak.chat/voice/overview), [voice runtime](https://docs.cloak.chat/voice/runtime), [known limitations](https://docs.cloak.chat/production/known-limitations), [types](https://docs.cloak.chat/api-reference/types), [events](https://docs.cloak.chat/api-reference/events), [client API](https://docs.cloak.chat/api-reference/client), the official SDK [README](https://unpkg.com/@cloak-software/bot-sdk@0.2.1/README.md), the first-party [upload implementation](https://github.com/CloakSoftware/cloak/blob/main/apps/desktop/src/core/common/uploadService.js), the first-party [forum and REST protocol definitions](https://github.com/CloakSoftware/cloak/blob/main/packages/protocol/src/serverProtocol.ts), and [developer terms](https://docs.cloak.chat/legal/developer-terms).
