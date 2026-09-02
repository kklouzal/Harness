# Channel adapters and the Cloak implementation

## Current contract

Harness ships Cloak as its first external channel adapter. The same boundary is intended for Discord, Slack, Telegram, Matrix, and later adapters:

> Harness owns agents, authorization, canonical conversations, turns, runs, and durable delivery state. An adapter owns native authentication, connection lifecycle, encryption, identifiers, command registration, and message projection.

Web Chat is not an adapter. It reads the canonical PostgreSQL records and remains the lossless source of truth. A channel is a deliberately lossy external ingress/projection: reasoning, tools, live deltas, and Web-only turns are not mirrored merely because they exist in the canonical transcript.

The installed `cloak` descriptor advertises inbound/outbound text, replies, mentions, and attachments for direct and server-channel conversations; inbound server-message edits/deletes; outbound account presence; outbound top-level server-channel typing and server-message activity reactions; voice-session control; authentication; and runtime health. Its voice control reports media readiness separately because received and published audio are runtime properties, not generic message capabilities. It does not claim history import, outbound edit/delete, inbound or agent-selected reactions, read receipts, streaming, webhooks, or administrative actions. Cloak SDK 0.3.1 routes messages and reactions through native threads, rejects reactions on direct messages, and exposes typing only for the selected top-level server channel. Harness therefore skips typing for direct messages and threaded turns rather than leaking a thread's activity into its parent.

## Attachment boundary

Core now owns durable message attachments independently of any channel provider. The Web composer uploads one bounded multipart file at a time, stages it against the exact owned conversation, and submits only opaque attachment IDs with the normal turn. Admission locks and claims those rows in the same transaction as the user message and queued run; an idempotent retry must preserve both text and ordered IDs. Core classifies each attachment as `file`, `image`, `video`, or `audio`, keeps immutable canonical bytes for safe Web download, and gives the selected agent a writable `inbox/<attachment-id>/<safe-name>` workspace copy plus a generated kind/MIME/integrity manifest. Common safe image types render inline and common audio/video types use native controls; unsafe or browser-unsupported media remains downloadable. Limits are eight files per turn, 10 MiB per file, and 25 MiB aggregate.

The channel contract deliberately separates that storage policy from native transport. `IChannelInboundAttachmentsCapability` downloads an opaque native reference into a caller-owned stream. Outbound typed `file`/`image`/`video`/`audio` streams are part of the same durable `ChannelDelivery` as its text because providers such as Cloak atomically upload, grant, and send rather than returning a reusable upload receipt; `IChannelOutboundAttachmentsCapability` advertises support for that delivery path. Encryption, wrapped keys, permission grants, native token syntax, media presentation, and remote retention remain adapter responsibilities.

Cloak's inbound bridge uses the SDK's canonical parser for first-party `[file:<id>:<name>]` message tokens, normalizes opaque native IDs and safe display names, and downloads only after Core has matched an enabled binding and authorized the exact sender. Each file then enters the same owner/agent/conversation-scoped canonical store, workspace materialization, atomic turn-admission, replay-deduplication, and size limits used by Web uploads. Duplicate native IDs fail closed rather than leaking an unparsed file token into model input. A terminal download, limit, route, or provider-admission failure immediately removes every exact unclaimed row and managed copy already staged for that receipt; failed cleanup remains discoverable by age-based storage governance. The adapter never exposes a Cloak file token or REST credential to Core. SDK 0.3.1's bot REST credential lane can still be disabled by the Cloak server, so every ready bridge performs a bounded capability probe and surfaces an operational warning; unavailable downloads retry finitely and fail the ingress honestly rather than admitting a turn with imaginary bytes.

For outbound delivery, Core snapshots canonical attachments from a successful run's terminal assistant message into the same outbox claim as its text; generic failed-run notices never leak partial artifacts. The adapter writes each bounded stream to a private `0600` spool, and the bridge verifies that exact regular file beneath its private media root before calling the SDK's `sendFile`/`sendFileDM`. The first file carries the native reply, mention, and first bounded text chunk; additional files are follow-up native messages. If the provider-neutral receipt lacks the timestamp Cloak needs for a true reply, delivery safely degrades to an ordinary addressed message while retaining the user mention. A failure before the bridge command is known-local, a failure after any file/text dispatch is indeterminate, and no fake provider receipt is fabricated. Cloak's per-server `upload_file` grant and bot REST availability are surfaced as runtime warnings. Core has no implicit path scraper: a producer must explicitly associate an artifact with the terminal assistant message before it is eligible for this route.

## Native message mutations

The provider-neutral `ChannelMessageMutationEnvelope` contains only an observation key, edit/delete kind, native message ID, route hint, replacement text, and the authoritative replacement attachment descriptors. Cloak's SDK edit/delete hooks do not include an author, so Core never trusts the event for authorization: it correlates it to exactly one immutable original receipt under the same owner/account/address and records the decision in `channel_message_mutations`. Ambiguous or unknown IDs fail closed. Cloak exposes no native edit revision, so every live edit observation has a distinct bounded key—this preserves a legitimate B → C → B sequence—while Core compares the current text and attachment set to make a retransmitted identical observation a no-op. Repeated deletes share a deterministic key.

An edit received before admission changes the durable inbox text and attachment set; admission locks and rereads that row so a worker cannot submit stale content. Renamed or reclassified descriptors sharing a native file ID retire the stale staged metadata before re-download. A delete before admission marks the row ignored and any concurrently staged attachments are discarded. Message receipts from one exact native route are head-of-line guarded, so retry delay cannot let a later receipt overtake an earlier one. An admitted queued edit changes the canonical user message before the worker can load it, while a queued delete uses the shared durable cancellation transition. A running text-only edit updates canonical text and enters Core's ordered provider-neutral steering lane; Codex translates it to `turn/steer` with the exact active turn precondition and Core waits for provider acknowledgment. An attachment-set change, provider rejection, unsupported provider, or completion race cancels the obsolete run, marks its user turn superseded, returns exact retained attachments to staging, increments the source revision, and re-admits the edited receipt ahead of later route messages. A running delete uses the same durable cancellation transition and in-memory cancellation coordinator as Web and `/cancel`. Terminal runs are retained as historical facts and otherwise-late native mutations are recorded as too late.

## Core vocabulary and authority

- A **channel plugin** is a compiled-in type such as `cloak`.
- A **channel account** is one owner-scoped authenticated bot installation of that type.
- A **native address** is an opaque `(scope?, conversation, thread?)` tuple. For Cloak, a group address is `(serverId, channelId, null)` and a DM is `(null, dmId, null)`.
- A **binding** maps exactly one native address to one Harness agent and one currently active Harness conversation. Its orthogonal `channel_mode` is `text` or `voice`; text-only `routing_mode` remains `single` or `subconversation`.
- An **allowed user** is an exact, opaque native user ID on one binding. Labels are presentation only.
- An **inbox event** is a native occurrence durably received before policy evaluation.
- An **outbox item** is one durable projection of a completed channel-originated Harness turn.

PostgreSQL is authoritative for owners, accounts, bindings, allowlists, agents, conversations, runs, canonical messages, and delivery bookkeeping. Cloak is authoritative for its identity, membership, permission grants, native IDs/times, E2EE key state, connection state, and any eventual rejection. Native display names never authorize anything.

Provider, model, and thinking-level selection belongs to the binding's active canonical conversation, not to the channel adapter. The Channels form configures that conversation when a route is created or edited; Web Chat may later change the same selection. A channel-side or management-side `/new` rotation atomically copies the active conversation's latest selection into its replacement, while the preserved prior conversation retains its own selection and transcript.

## Provider-neutral plugin boundary

`IChannelPlugin` supplies a validated descriptor. `ChannelAdapterCatalog` snapshots all installed plugins at startup and rejects duplicate types, unknown flags, invalid field schemas, missing binding guidance, and descriptor/interface drift. Secret descriptor fields can only cross the no-store, write-only authentication endpoint; they never enter generic JSON configuration or API reads.

The descriptor also translates Core's stable binding fields into provider terminology for each supported conversation kind. It supplies provider-specific labels, requiredness, placeholders, and help for display labels, scope/conversation/thread IDs, and allowed user IDs. The web UI renders that metadata without branching on adapter type, so a Discord adapter can say server/channel, Slack can say workspace/channel, and Cloak can say server/channel/DM while Core continues to store only opaque normalized addresses.

Adapters whose provider can authoritatively enumerate channel types expose `IChannelBindingDiscoveryCapability` and mark that behavior in their binding presentation. The management API then ignores client-suggested topology and persists only the adapter-resolved stable `routing_mode`/`channel_mode`. Adapters without discovery retain the explicit provider-neutral format control.

Transport execution is separate from discovery:

- `ChannelInboundEnvelope` carries a bounded event key/kind, direct-or-group kind, opaque address, sender/message/group IDs, text, optional native time, optional replied-to metadata, normalized mentions, and opaque attachment references.
- `IChannelRuntimeTransport.SendAsync` receives a stable Core delivery ID, normalized target, optional native reply target, normalized mention targets, and bounded outbound attachment streams.
- `IChannelInboundAttachmentsCapability.DownloadAsync` transfers one authorized native attachment into a caller-owned bounded stream; Core owns storage and admission while the adapter owns native access and decryption.
- `IChannelOutboundTypingIndicatorsCapability.SetTypingAsync` receives a stable processing indicator and desired boolean state; Core owns when an authorized turn is active while each adapter translates provider TTL, throttling, and routing semantics.
- `IChannelOutboundPresenceCapability` declares that an adapter publishes account availability from its connection lifecycle. Presence is deliberately account-wide and never overloaded with per-conversation turn phases.
- `IChannelOutboundReactionsCapability.SetTurnActivityAsync` receives the exact source-message target plus a semantic phase, provider-delay flag, and active-subagent count. Core never chooses provider emoji or reaction APIs; each adapter owns that translation and reconciliation.
- `IChannelVoiceControlCapability` exposes sanitized join, leave, session, and participant state without exposing provider media credentials. It does not imply inbound or outbound audio.
- `ChannelSendResult` distinguishes `Retryable` (known not to have reached the wire), `Indeterminate` (possibly on wire), `Rejected`, and `Failed`.
- `ChannelRuntimeTransportCatalog` requires exact agreement between outbound descriptors and installed runtime transports without exposing Cloak types to inbox/outbox Core code.

Webhook, long-poll, gateway, and SDK-sidecar lifecycle APIs intentionally do not appear on `IChannelPlugin`. Each adapter supervises its actual topology while calling the same normalized Core stores.

## Cloak protocol boundary

Harness pins the official ESM `@cloak-software/bot-sdk` package at `0.3.1` under Node 24.13.1. A narrow JSON-lines bridge runs as a child process per enabled account. The token is written once over redirected stdin; it is not an argument, environment variable, database value, or log field. The bridge accepts only startup, channel-discovery, send (including private outbound file spools), attachment-download, typing, activity, voice-control, and stop messages and emits only bounded normalized lifecycle, topology, attachment-capability, inbound, message-mutation, operation-result, participant-state, and rejection messages. Attachment results omit file listings and credentials; voice results omit the LiveKit URL, token, group ID, and encryption material.

The SDK—not Harness—implements Cloak authentication, AES-256-GCM/HPKE encryption, server key epochs, DM keys, reconnect, and wire framing. Harness never handles ciphertext or reimplements crypto. An undecryptable SDK message has empty content and is dropped; ciphertext is never substituted as user text.

The default hosted endpoint is the SDK default (`wss://cloak.expatiate.net:2001`). A self-hosted `wss://` gateway can be configured. Plain `ws://` is rejected unless `allowInsecure` is explicitly enabled for local development, because the bot token crosses that connection.

The bridge declares `view_text`, `message_send`, `upload_file`, `send_in_thread`, `reaction_add`, `message_read_history`, `commands`, `voice_connect`, and `voice_speak`. A declaration is not a grant: a Cloak administrator still approves permissions per server, and the server remains authoritative if permissions change. SDK permission updates are tracked per observed server; the first missing grant is surfaced as a runtime warning without pretending that other servers are unusable. `upload_file` is declared for the consent screen, but a server that withholds it can still use inbound files and ordinary text; only outbound files fail until it grants it. History permission is used for exact source-message reaction reconciliation and bounded delivery recovery in explicitly configured forum parents; Harness does not expose ambient channel history to the agent or enumerate members. Harness requests only its implemented publish-side voice permission; it remains deafened and does not request or claim receive-audio readiness until the SDK exposes a supported participant-audio hook.

For Cloak bindings, a top-level server channel uses its exact `serverId` and `channelId`; on every create or edit Harness calls the SDK's server-authoritative `fetchChannels()`, requires that exact channel to be visible, and derives text, forum, or voice topology from `ChannelType`. Calendar, board, ticket, and unknown numeric types are rejected explicitly. The remote lookup occurs before the database transaction and the account revision is rechecked under lock before saving. A direct message has no server and uses `dmId`, which Cloak also exposes as `channelId`. A threaded message carries its child ID in both `channelId` and `threadId`, while `threadParentId` identifies the parent channel stored in the binding. Individual thread/post IDs are discovered from messages and must not be entered into the binding form. Allowed senders use exact `authorId` values. Channel, server, and user names remain display-only and never authorize or route traffic; a channel `groupId` is not the channel ID and is not part of a Harness binding.

The SDK owns native text-thread discovery, addressing, sending, commands, and reactions. Harness maps `threadParentId` plus `threadId` directly into its neutral parent/child address and sends through the parent channel with the SDK's `{ threadId }` option. If a threaded event lacks a resolvable parent, the bridge fails closed instead of guessing a route. Cloak's independent `threadUpdate` activity signal performs a bounded public-SDK history lookup at the exact fresh activity timestamp. Harness also probes only configured forum parents with `fetchThreads()` so a future supported SDK can feed the same provider-neutral per-post routing. Cloak Bot SDK 0.3.1 currently documents forum channels only as channel metadata: its own send error says forums are outside the SDK, it emits none of `messageCreate`, `threadUpdate`, or `thread_created` for forum posts, and `fetchThreads()` rejects a forum parent with opcode 778 code -3, “not a text channel.” Harness classifies that exact verdict, stops retrying the unsupported target, and exposes a durable adapter-runtime warning. It never falls back to raw opcodes or provider crypto. Once Cloak exposes forum delivery/history through its public SDK, the bounded recovery lane polls the active 50-post page every two seconds, starts with a one-hour restart lookback, advances cursors only through rows actually returned, and never discovers an unconfigured parent. The durable native message key and bounded bridge cache make live and recovery lanes converge without duplicate turns.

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

The hosted runtime starts one bridge for every enabled authenticated Cloak account after database initialization. Account revision/authentication changes stop or restart only that process. After the initial runtime login, the bridge awaits one SDK `setStatus('online')` operation before reporting ready. Cloak persists that account-level base status, and `online` is its only value that defers the displayed state to live-session activity, so a disconnected Harness process naturally appears offline. Verification logins never write the base status, reconnects do not redundantly rewrite it, and no timer or turn activity can leave the account pinned away, busy, do-not-disturb, or invisible. The SDK performs normal reconnects; Harness reports `starting`, `ready`, `reconnecting`, `error`, or `stopped` in `channel_account_runtime` and exposes bounded diagnostics in the Channels view.

Process startup and exit use bounded exponential backoff with jitter rather than a tight restart loop. The failure count resets only after the bridge crosses the post-presence ready boundary, not when its process merely spawns. A ready event observed during the startup handoff is retained, so a fast connection cannot leave outbound delivery falsely disabled. Authentication and account deletion explicitly stop the process. Every orderly stop leaves an active voice room before destroying the SDK, flushing its keystore, and closing the child; the supervisor kills only a child that exceeds that bounded shutdown window.

Cloak login codes `-2` (revoked token) and `-12` (SDK below the backend minimum) are terminal, including when they arrive from the SDK's reconnect loop. The bridge remains as a non-ready sentinel instead of exiting into Harness's ordinary restart backoff. A revoked token atomically invalidates/disables the matching account revision and removes only the unusable token; identity metadata and E2EE keys remain for safe same-bot reauthentication. An outdated-SDK sentinel remains in error until a deployment replaces the SDK. Transient disconnects continue through the SDK's own reconnect loop.

The current deployment intentionally has one Harness server replica. Before enabling multiple replicas, add a database-backed exclusive runtime lease per account; SDK reconnect alone is not a cross-instance ownership mechanism.

### Native topology maintenance

Cloak `guildCreate`/`guildDelete`, `serverUpdate`/`serverDelete`, `channelCreate`/`channelUpdate`/`channelDelete`, `groupCreate`/`groupUpdate`/`groupDelete`, and `threadUpdate`/`threadDelete` events are normalized into a small provider-neutral topology vocabulary and inserted into `channel_topology_events`. A leased worker applies them idempotently with a stable observation time and ignores older or equal observations. Channel or scope disappearance marks matching bindings and child routes natively unavailable without deleting configuration, canonical conversations, or transcripts. Recovery is hierarchical: a scope create/update restores only routes disabled by that scope, while a more-specific channel or thread deletion remains unavailable until its matching create/update arrives. Ingress and routing require current native availability, while management keeps the route visible with the last reason and observation time. Group events are durably acknowledged for upkeep without inventing a route mapping from Cloak's independent group identity. Unknown or malformed lifecycle events fail closed at the adapter boundary.

## Inbound behavior

The SDK's `messageCreate` event is a firehose for visible server channels and DMs; there is no per-channel subscription. The bridge:

1. ignores the bot's own messages;
2. ignores empty/undecryptable text;
3. prevents a registered command from also becoming a user turn;
4. maps the stable native message UUID to `eventKey = message:<messageId>`;
5. preserves server/channel/DM/user/message/group IDs as opaque strings;
6. preserves bounded replied-to identity/content and normalized user/role/everyone/here mentions;
7. extracts bounded first-party attachment references while keeping remote bytes outside Core until authorization;
8. drops content that exceeds Core's 20,000-character ingress contract after attachment tokens are normalized;
9. drops and safely logs malformed identity, timestamp, reply, mention, attachment, or thread topology for that event without terminating the account bridge; and
10. durably inserts the normalized event before Core processes it.

The inbox uniqueness key `(owner, account, eventKey)` is the final deduplication authority. A leased worker rechecks, in one transaction, that the account is enabled/authenticated, the exact address has one enabled binding, the binding kind matches, the attached conversation still exists, and the exact native user is enabled. Default deny is absolute: an empty allowlist admits nobody; names do not match IDs. A single-conversation binding requires an exact thread match. A sub-conversation binding requires a non-null native child ID beneath the exact configured container and never admits a parent-level message by accident.

Denied events remain bounded audit records until the storage-governance safety floor, but attachments are never downloaded for denied senders. After that floor, duplicate plaintext, reply context, mention targets, attachment names, display labels, and errors are pruned while the minimal native event/address tombstone remains for replay protection. After authorization, referenced files are deduplicated by source event plus native file ID, streamed through Core's per-file and aggregate bounds, persisted canonically, and admitted atomically with the same turn. Admitted messages call the same `ConversationTurnAdmissionService` as the Web turn endpoint, so ownership, provider eligibility/snapshotting, request idempotency, one-active-run locking, run wakeup, attachment claiming, and UI notification cannot drift. If a run is already active, the event remains pending and is retried instead of being dropped. A bounded native-reply quote is included in the canonical user content so a provider-neutral agent can understand what the sender answered; the structured native identity remains on the inbox receipt rather than becoming a provider SDK object.

Harness does not import Cloak history as agent context. Its forum reconciliation reads only a short delivery window under explicitly configured forum parents and submits each recovered row through the identical binding, sender-allowlist, and durable deduplication gates as a live event. The agent receives only admitted channel messages as normal canonical user turns and therefore sees prior canonical Harness conversation context, including earlier admitted channel turns and Web Chat activity. It does not gain ambient access to unobserved or denied Cloak messages.

### Forum and thread isolation

`routing_mode` is a Core-owned policy with two values: `single` and `subconversation`. It does not encode “Cloak forum,” “Discord thread,” or any other provider term. The adapter emits a provider-native child as `ChannelNativeAddress.ThreadId`; Core authorizes the parent container and sender, then lazily creates one durable `channel_binding_subconversations` row for that child under a binding lock. The new conversation clones the binding template's agent/provider/model/thinking selection and is titled with bounded parent/post identity so it is immediately visible and recognizable in Web Chat.

Each post thereafter resolves to that exact child conversation. Runs, transcript, provider selection, cancellation, `/status`, typing, source-message reactions, terminal output, and delivery all carry the post ID. `/new` atomically replaces only that post mapping and retains both the old post transcript and every sibling mapping. `/model` and `/think` change only the current post. Editing the binding's provider/model/thinking changes defaults for future posts, not existing post conversations. Changing its agent or native topology removes active mappings only after proving no child has active work; the mapped conversations and transcripts remain ordinary retained Web Chat conversations.

The Channels form does not ask a Cloak user to duplicate the native channel format. It asks only for the exact server and channel IDs and verifies the format with Cloak when saved. Text channels use one conversation and voice channels enable voice control automatically. Harness retains the provider-neutral one-conversation-per-post model for configured forums, but SDK 0.3.1 cannot currently deliver or read those posts; the Channels runtime reports that limitation instead of pretending the binding works. Once the SDK supports forum traffic, a forum's normal binding-level “Start fresh” action remains hidden because rotation without a child would be ambiguous; users invoke `/new` in the intended post. “Open defaults” opens the template conversation, while observed child conversations appear in Web Chat under the selected agent.

## Channel controls

The bridge registers `/new`, `/stop`, `/cancel`, `/model`, `/think`, `/status`, and `/help` before SDK login and declares Cloak's `commands` permission alongside the capabilities used for messaging, threads, reactions, history, and voice membership. Structured server invocations use the SDK command registry; exact case-insensitive DM text uses the same parser because Cloak does not dispatch registered commands in DMs. A known command with invalid arguments maps to the authorized help response instead of becoming ordinary model input (the SDK emits `messageCreate` before `commandError` and leaves `msg.command` unset on parse failure). Cloak translates valid syntax into bounded semantic inbox kinds, then Core rechecks the exact account, address binding, and allowed user before acting. Commands never become transcript messages.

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

The Cloak adapter translates `true`/`false` into SDK `sendTyping()` calls only for top-level server channels. SDK 0.3.1 has no direct-message or thread-scoped typing operation, so threaded and direct-message turns continue normally without an indicator rather than showing misleading activity in a parent channel. Repeated `true` refreshes the top-level indicator before Cloak clients expire it at roughly ten seconds; `false` clears it promptly when the run finishes. The SDK has no positive display acknowledgement, so typing remains best-effort: an indicator failure is logged but never changes the durable run or response outcome.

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

Phase and delay reactions accumulate as the turn progresses, while the count is a mutually replaceable group; the final empty activity snapshot removes every reaction the live bridge knows it applied. Each successful or already-converged SDK `react()`/`unreact()` operation is checkpointed in the bounded process cache immediately. A failed operation whose remote result is ambiguous retains its add/remove direction: accumulated phase and delay adds are retried across later phases, while a superseded uncertain counter add is removed and an uncertain removal is re-added if that reaction becomes desired again. Throttles and disconnects therefore resume from the partial result instead of replaying the whole update or leaving duplicate/missing counters.

PostgreSQL stores only a cleanup-required bit on the admitted event, not ephemeral UI state. The reconciler rebuilds phase from durable run, tool, compaction, and outbox rows while provider silence, streamed-response state, and subagent membership remain bounded process-local observations. It wakes on ingress/run/delivery changes and also checks once per second. The cleanup bit is set before any nonempty adapter update and cleared only after the empty state succeeds, so process restarts retry stale-reaction removal. After restart or history recovery, the bridge treats the bot-owned reaction state as unknown: nonterminal updates remove all reserved counters and legacy raw-Unicode reactions before applying the current state, while terminal updates remove every reserved mapped and legacy ID. Those removals use the same per-operation checkpoints, so throttled cleanup advances across retries. Adapter failures use bounded per-message exponential backoff and never alter run, tool, compaction, or delivery truth. SDK 0.3.1 returns authoritative thread history, so both parent and thread reaction targets can be recovered after restart. A cached row with a mismatched identity or missing SDK timestamp is replaced through one authoritative history lookup; an exact target absent from that bounded result, or still lacking the timestamp required by Cloak reactions, is terminal rather than retried forever. Cloak direct messages continue normally without reactions because the SDK rejects DM reaction operations.

The local Codex adapter understands the app-server's typed subagent and collaboration lifecycle items and forwards stable start/stop membership into this contract. Harness's current isolated Codex thread configuration still disables multi-agent execution; this instrumentation is active for any provider/runtime that emits the lifecycle without silently enabling a broader provider capability.

## Outbound behavior and delivery truth

Only terminal results of turns that originated from a channel inbox event are projected back to that address. A turn started in Web Chat is canonical and visible there but does not unexpectedly broadcast to Cloak. Successful runs project their final durable assistant message and failed runs project a bounded generic failure. Cancelled runs produce no terminal answer because the explicit cancellation command already receives confirmation. Reasoning, tool arguments/results, provider errors, and transient deltas are never sent.

Projection is asynchronous and idempotent in PostgreSQL: one source inbox event can produce one outbox row. The outbox derives its native reply target and group-user mention from that immutable source receipt and snapshots attachment bytes from the exact terminal assistant message before committing its `sending` claim. Cloak sends the first response chunk (or first file-with-text) as a true reply and prepends the SDK's native user-mention pill; later chunks/files remain in the same native destination without repeating the reply notification or ping. Direct-message responses use the reply target without a redundant mention. A worker records an attempt before invoking the account's runtime. Only failures explicitly known not to have crossed the wire retry, at most eight times with bounded exponential backoff and jitter; unexpected transport exceptions become indeterminate. Responses too large for Cloak's 1 MiB wire frame are split on Unicode boundaries into chunks of at most 512 KiB of plaintext; one Core delivery still covers the ordered sequence.

Cloak `send()`/`sendDM()` resolves when the frame is written, not when accepted or delivered. Harness therefore records a successful local dispatch as `indeterminate`, never `delivered`. A later `sendRejected` is correlated only when recent routing evidence identifies exactly one Harness delivery; ambiguous attribution fails closed and does not alter another item. Silence is not an acknowledgement.

An expired `sending` lease is converted to `indeterminate` rather than retransmitted: the old worker may have placed the frame on the wire. Likewise, if a later chunk of a multi-part response fails after any earlier chunk was dispatched, the whole result is indeterminate/possibly partial. These choices prefer honest uncertainty over visible duplicates. The Channels UI shows pending/failed/indeterminate counts and refreshes runtime state every five seconds.

## Durable tables

- `channel_accounts`: owner, type, non-secret configuration, authentication metadata, enabled state, revision.
- `channel_bindings`: exact native address, kind, one agent, one active canonical conversation, enabled state, revision.
- `channel_binding_subconversations`: exact native child ID and its current ordinary Harness conversation; deletion of a mapping never deletes that conversation.
- `channel_topology_events`: durable normalized provider lifecycle observations, leases, retries, and terminal upkeep state.
- `channel_allowed_users`: exact native user ID, optional label, enabled state.
- `channel_conversation_rotations`: idempotent old/new conversation receipts.
- `channel_inbound_events`: normalized durable receipt, native reply/mention/attachment metadata, lease/disposition, binding/conversation/run linkage, and activity-reaction cleanup intent.
- `channel_message_mutations`: idempotent native edit/delete receipt, exact correlated source/run, and applied/ignored/failed disposition.
- `channel_outbox`: exact target/content/terminal-assistant attachment source and queued/sending/indeterminate/rejected/failed lifecycle.
- `channel_voice_outbox`: voice-turn response text and queued/playing/played/skipped/indeterminate playback lifecycle.
- `channel_delivery_attempts`: one bounded outcome per attempt.
- `channel_account_runtime`: current process/identity/error timestamps for operations.

Composite foreign keys preserve owner scope; account/binding deletion cascades routing/transport records but not canonical conversations. Canonical attachments already admitted to transcript messages also remain: deleting or pruning their channel receipt detaches that receipt while retaining the bounded native attachment ID as provenance. A currently bound canonical conversation cannot be deleted accidentally. Applied topology observations and applied/ignored message-mutation observations are housekeeping receipts rather than transcript evidence and are deleted in bounded batches only after the 120-day safety floor; failed observations retain their diagnostics.

## Setup and operations

1. Create a Cloak bot/token using Cloak's bot tooling and retain the token until authentication succeeds.
2. In Harness → Channels, add a Cloak account. Leave Gateway URL empty for hosted Cloak, or enter the exact self-hosted `wss://` endpoint.
3. Submit the token through Authenticate, then enable the account.
4. Add a direct or group binding using exact IDs observed/provided by Cloak. A text channel uses server ID + channel ID; a forum/thread parent uses server ID + parent channel ID and **Forum / threads — one conversation per post**; a voice channel uses server ID + voice channel ID and **Voice channel — media foundation**; a DM uses the DM conversation ID and no scope.
5. Select one Harness agent and enter every allowed native user ID. No wildcard exists.
6. Confirm runtime is `ready` with no attachment-capability warning; test a normal message, reply, mention, bounded attachment, `/status`, `/new`, and `/cancel`; inspect unavailable routes plus maintenance/failed/unknown counters rather than assuming remote delivery.

Cloak login code `-2` is treated as a credential rejection during verification and as durable invalid authentication at runtime. Code `-12` remains an operational deployment error, while transport failures remain retryable. Authentication tokens are write-only and are never included in API reads or diagnostic logs.

Configuration keys:

- `Channels:Cloak:StatePath` (default `/var/lib/harness/channels/cloak`)
- `Channels:Cloak:NodeExecutablePath` (default `node`)
- `Channels:Cloak:BridgeScriptPath` (default published `CloakAdapter/bridge.mjs`)
- `Channels:Cloak:MediaRootPath` (default `/tmp/harness-cloak-voice`; private ephemeral voice, inbound-download, and outbound-upload spools)
- `Channels:Cloak:AuthenticationTimeoutSeconds` (default 45, range 5–300)
- `Channels:Activity:ProviderDelaySeconds` (default 20, range 5–300)

Compose mounts `channel-data` at `/var/lib/harness/channels`. Kubernetes uses the Retain `harness-channel-state` PV/PVC at `/srv/harness/channels`. The image pins Node, Cloak SDK 0.3.1, and `@livekit/rtc-node` 0.13.31; its reproducible install applies Cloak's shipped per-participant E2EE patch and the final server image includes FFmpeg. Egress to the configured Cloak WebSocket and LiveKit endpoints must be allowed.

## Voice control and media boundary

Voice is an independent `channel_mode`, not a text routing mode, and never reuses forum-post rows. A voice binding is a scoped group channel with one canonical Harness conversation for its admitted transcript. Text ingress and outbox routing explicitly exclude voice bindings, so ordinary channel messages cannot masquerade as audio or accidentally project text into a voice room.

Channels can create a voice binding, manually join or leave it, and inspect the sanitized eventually-consistent participant roster. There is at most one active voice membership per channel account; joining another binding leaves the prior room first. Changing, disabling, or deleting the binding that owns the live membership leaves it before committing the mutation, so direct API clients cannot orphan the bot in an unrepresented room. Harness joins unmuted but deafened, requests `voice_connect` and `voice_speak`, attaches Cloak's encrypted LiveKit publisher, and never returns or logs the SDK's short-lived LiveKit credential. Membership is process-local and is not automatically restored after a bridge restart or moderator disconnect.

Provider registration has neutral `speechToText` and `textToSpeech` purposes, independent owner defaults, bounded stream contracts, and a single provider orchestration service. The installed `openai-speech-to-text` plugin sends bounded multipart `file`, `model`, optional `language`, and JSON response-format fields to `POST /v1/audio/transcriptions`. The installed `openai-text-to-speech` plugin sends bounded JSON `model`, `input`, `voice`, and `response_format: "wav"` fields to `POST /v1/audio/speech`, then streams at most 25 MiB of audio to a caller-owned destination. Both accept a descriptor-validated `baseUrl`; TTS additionally requires `defaultVoice`. Their transport shapes follow OpenAI's official [transcription](https://developers.openai.com/api/reference/resources/audio/subresources/transcriptions/methods/create/) and [speech](https://developers.openai.com/api/reference/resources/audio/subresources/speech/methods/create/) contracts while keeping provider SDK types out of Core.

These providers can serve Chatterbox, Parakeet, Moonshine, or another compatible local server without a provider-specific Core branch. Outbound media is complete: a joined session attaches the SDK's E2EE publisher, terminal voice responses enter a separate durable playback ledger, the default TTS provider writes a bounded file in the account's private ephemeral spool, and the bridge uses FFmpeg plus Cloak's `VoicePlayer` to publish it. The API reports `publishReady` and `canSpeak: true` only after that media attachment succeeds.

Inbound media is intentionally one SDK hook short. Harness already has a bounded non-blocking utterance queue, exact speaker authorization before STT, raw-file cleanup, voice-mode transcript admission, LLM execution, and response projection. Cloak SDK 0.3.1 does not expose subscribed remote audio tracks through `VoiceMediaSession`, and its documentation explicitly ships no recorder/file sink/transcription helper. Harness therefore remains deafened and reports `canListen: false`; it does not capture participant audio. Once Cloak exposes a supported receive/utterance callback, that callback need only spool one bounded audio file and emit the existing `voice_utterance` bridge envelope. Interruption/barge-in policy remains a later behavior decision rather than being guessed here.

## Deliberately unsupported today

- Cloak history import/search, automatic agent artifact selection, embeds, webhooks, general-purpose REST, inbound voice capture/barge-in, server member enumeration, and moderation
- outbound channel-message edits/deletes, inbound or agent-selected reactions, read receipts, and live text streaming
- mention-only invocation and finer per-user tool permissions (native inbound/outbound mention metadata is supported)
- fan-out of Web-originated turns or one canonical turn to multiple bindings
- automatic channel/user discovery and cross-channel identity linking
- multiple active Harness server replicas for persistent gateway accounts
- runtime-loaded third-party adapter binaries

## Authoritative Cloak references

Implementation decisions are based on Cloak's official [quickstart](https://docs.cloak.chat/quickstart), [installation](https://docs.cloak.chat/install), [bot model](https://docs.cloak.chat/concepts/how-bots-work), [encryption lanes](https://docs.cloak.chat/concepts/encryption-lanes), [message delivery](https://docs.cloak.chat/concepts/message-delivery), [keys and keystore](https://docs.cloak.chat/concepts/keys-and-keystore), [connection lifecycle](https://docs.cloak.chat/concepts/connection-lifecycle), [permissions](https://docs.cloak.chat/concepts/permissions), [channels and groups](https://docs.cloak.chat/guides/channels-and-groups), [threads](https://docs.cloak.chat/guides/threads), [sending](https://docs.cloak.chat/guides/sending-messages), [direct messages](https://docs.cloak.chat/guides/direct-messages), [typing and presence](https://docs.cloak.chat/guides/typing-presence-and-profile), [slash commands](https://docs.cloak.chat/guides/slash-commands), [voice overview](https://docs.cloak.chat/voice/overview), [voice audio](https://docs.cloak.chat/voice/audio), [voice runtime](https://docs.cloak.chat/voice/runtime), [known limitations](https://docs.cloak.chat/production/known-limitations), [types](https://docs.cloak.chat/api-reference/types), [events](https://docs.cloak.chat/api-reference/events), [client API](https://docs.cloak.chat/api-reference/client), the official SDK [README](https://unpkg.com/@cloak-software/bot-sdk@0.3.1/README.md), and [developer terms](https://docs.cloak.chat/legal/developer-terms).
