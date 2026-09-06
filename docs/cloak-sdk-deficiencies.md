# Cloak SDK integration findings

Audit target: `@cloak-software/bot-sdk` **0.5.0** (not 5.0), official documentation
and published npm artifacts inspected 2026-09-06. Voice runtime pins are
`@livekit/rtc-node` 0.13.31 and `@livekit/rtc-ffi-bindings` 0.12.60. No upstream
issues have been submitted automatically.

Evidence below distinguishes source inspection, isolated tests, and documented
backend limitations. It does not claim live end-to-end voice, provider delivery,
or exhaustive backend compatibility testing. Reproduction should use mocks or a
dedicated test server, never production conversations or private keys.

## Presence follow-up — investigation and requested functionality

### PR1 — Online presence discrepancy (reported symptom; upstream cause unconfirmed)

- **Observed:** User reports the bot continuously appears offline. Read-only live
  Harness runtime inspection on 2026-09-06 reports `ready`, a live account, and
  no current runtime error. The deployed bridge awaits `setStatus('online')`
  after login, before publishing ready. SDK 0.5.0 sends `[19, 1, true]` and
  requires a success acknowledgement. This is not a missing Harness status call.
- **Limit:** An accepted base-status write does not prove what another client's
  roster displays, nor exclude another session changing the stored status later.
  No backend presence store or observer-client trace was inspected.
- **Requested investigation:** Verify bot login/reconnect registers a live device,
  heartbeat/idle aggregation includes it, and roster/presence broadcasts agree.
  Supply a documented way to inspect effective self-presence and session activity.
  Do not recommend repeated base-status writes: official guidance says persist
  once and do not resend on timers or reconnect.
- **Priority:** Proposed P1 investigation for the requested online UX, not a
  proven SDK/backend defect or a production outage.

### PR2 — Custom status text has no supported SDK contract (feature blocker)

- SDK 0.5.0 and the official presence/profile guide expose five named presence
  states and avatar updates, but no custom-status text setter. npm still reports
  0.5.0 as latest at this follow-up check.
- **Harness requirement:** Set the bot's custom text to `Operating SkyNet..`,
  independently of its online state. This has not been applied.
- **Requested capability:** A documented, acknowledged custom-status setter or
  supported REST/raw contract, including text limits, clear semantics,
  persistence/expiry, reconnect behavior, permissions, and observer propagation.
  A raw-frame escape hatch without a documented operation is insufficient.
- **Classification:** Missing functionality blocking this requested feature,
  not a demonstrated regression. Proposed P1 feature priority for Harness.
- **Sources:** [Presence/profile guide](https://docs.cloak.chat/guides/typing-presence-and-profile),
  [Client API](https://docs.cloak.chat/api-reference/client), installed SDK declarations
  and `setStatus()` implementation. No vendor patch or speculative opcode used.

## Verified deficiencies

### V1 — LiveKit participant key setter omits its required key

- **Owner:** LiveKit runtime; Cloak integration/setup contract.
- **Evidence:** Published rtc-node 0.13.31 `dist/e2ee.js` and 0.13.34
  `dist/e2ee.cjs`, `KeyProvider.setKey(identity, keyIndex)`, construct a
  `SetKeyRequest` without `key`. The bindings' `proto/e2ee_pb.js` marks it required.
  [Cloak runtime documentation](https://docs.cloak.chat/voice/runtime) explicitly
  requires an installed-dependency patch. Version 0.13.34 is not a remedy.
- **Safe reproduction:** Encode `new SetKeyRequest({ participantIdentity: 'bot',
  keyIndex: 0 }).toBinary()` in an isolated test. Encoding fails before a room
  request is sent. Harness tests also decode the corrected request and verify
  the exact key bytes, identity, index, and room handle.
- **Impact:** The uncorrected setter cannot install participant frame keys.
- **Harness mitigation:** `voice-engine.mjs` uses Cloak's injected-engine seam and
  a per-room adapter. It sends the existing FFI request with the key populated;
  no vendor files or global prototypes are changed. Exact version pins and
  runtime guards fail closed. This still depends on the source-verified,
  TypeScript-private `roomHandle` field; it is not a stable public vendor API.
- **Requested fix:** Publish the corrected setter and a supported engine version;
  remove the patch prerequisite. Provide a public compatibility contract so
  downstream applications need no private-layout adapter.
- **Limit:** Correct serialization and lifecycle are tested, not human-audible
  interoperability on a live encrypted call.

### V2 — Initial voice subscriptions can precede receive-handler registration

- **Owner:** Cloak SDK 0.5.0, `dist/voice/media.js`, `VoiceMediaSession.attach()` /
  `wireReceive()`.
- **Evidence:** `room.connect()` completes before receive callbacks are installed;
  `wireReceive()` listens for future `trackSubscribed` events but does not seed
  its taps from already subscribed publications. Its `audio()` iterator replays
  existing taps, not previously missed native subscriptions. See the
  [audio contract](https://docs.cloak.chat/voice/audio).
- **Safe reproduction:** A fake room emits a subscription during `connect()` and
  retains that publication; attach, then read `audio()` without emitting another
  subscription. That earlier event cannot have reached the later callback.
- **Impact / mitigation:** Initial speakers can be absent. Harness retains its
  targeted unsubscribe/resubscribe refresh for configured allowed speakers.
- **Requested fix:** Register lifecycle hooks before connection where possible,
  or seed already subscribed audio tracks after installing hooks, deduplicating
  concurrent subscription events. Add a connect-time subscription regression.
- **Limit:** Source-verified ordering; no live acoustic reproduction in this audit.

### H1 — History pagination loses message identity at timestamp boundaries

- **Owner:** Cloak SDK/backend history cursor contract.
- **Evidence:** SDK 0.5.0 `dist/client.js`, `pageHistory()`, converts both `Date`
  and `Message` cursors to `createdAt.getTime()`. Subsequent pages use only the
  last timestamp; deduplication cannot recover unseen messages sharing that
  boundary. The [history documentation](https://docs.cloak.chat/guides/message-history)
  offers message cursors but these are not stable identity-bearing wire cursors.
- **Safe reproduction:** Mock pages with more than the 25-row continuation page
  size at one timestamp. An exclusive next timestamp skips remaining rows; an
  inclusive page that repeats the same rows hits the zero-new-rows stop condition.
- **Impact / mitigation:** Recovery cannot prove completeness at a saturated
  timestamp. Harness retains its conservative recovery warning rather than
  asserting no messages were missed.
- **Requested fix:** An opaque server cursor or stable `(timestamp, messageId)`
  continuation, plus explicit truncation/completeness metadata and boundary tests.
- **Limit:** The ambiguous cursor is source verified; exact live ordering depends
  on the backend. Resume support reduces reconnect recovery work but does not
  repair arbitrary history pagination.

### F1 — File-operation cancellation does not span the whole operation

- **Owner:** Cloak SDK 0.5.0, `dist/client.js`, `sendFiles()`, `sendFilesDM()`,
  `uploadAll()`, `sendWithRefs()`, and `deleteUploads()`.
- **Evidence:** File calls destructure `signal` away from the options passed to
  the final message send. Upload/grant work observes it, but the send queue and
  receipt are separate; `deleteUploads()` also supplies no signal. See
  [attachments](https://docs.cloak.chat/guides/file-attachments) and
  [receipt semantics](https://docs.cloak.chat/concepts/message-delivery).
- **Safe reproduction:** With mocked uploads complete, block the send queue and
  abort the file signal. Assert whether the final send is still queued or runs.
  Separately block cleanup's HTTP response and inspect cancellation propagation.
- **Impact / mitigation:** Upload deadlines and receipt deadlines are not an
  aggregate end-to-end cancellation guarantee. Harness supplies supported
  signals, bounds its own operations, and must not interpret a local timeout as
  proof that a message was not sent.
- **Requested fix:** Propagate cancellation/deadlines through queue acquisition,
  send, receipt, and bounded cleanup, distinguishing definitely unsent from
  indeterminate outcomes. Do not blindly retry an indeterminate send.
- **Limit:** Source-verified propagation gap; this audit did not stall a live
  server or test every transport timeout combination.

### F2 — Attachment rollback does not cover every definitely-unsent failure

- **Owner:** Cloak SDK and its rollback documentation.
- **Evidence:** SDK 0.5.0 `dist/client.js`, `sendWithRefs()`, deletes uploads only
  when the final send throws `CloakActionError`. Generic local validation/key
  failures after uploads do not enter that cleanup. `deleteUploads()` suppresses
  individual deletion failures. The [changelog](https://docs.cloak.chat/changelog)
  describes rollback on any failure more broadly than the implementation.
- **Safe reproduction:** Mock successful upload/grants, then make the final send
  reject with a local validation error before transmission; record DELETE calls.
  Contrast with an explicit action denial and an indeterminate receipt timeout.
- **Impact / mitigation:** Definitely-unsent operations can leave uploaded blobs.
  Harness validates outbound envelopes before upload and does not delete files
  after an indeterminate send, since those may belong to a delivered message.
- **Requested fix:** Validate early, track send commitment explicitly, roll back
  all definitely-unsent failures, and expose bounded cleanup failures. Document
  intentional retention for indeterminate outcomes rather than promising blanket
  rollback.
- **Limit:** Source-verified branch behavior; no production blob mutation performed.

### F3 — Raw transport-send errors lack delivery-certainty classification

- **Owner:** Cloak SDK 0.5.0, `dist/client.js`, `dispatchSend()`.
- **Evidence:** The `transport.send()` catch removes the receipt waiter and
  rethrows the raw exception. Unlike `CloakSendTimeoutError`, that exception has
  no contract proving whether any bytes reached the transport/server.
  [Error handling](https://docs.cloak.chat/guides/handling-errors)
- **Safe reproduction:** Mock `transport.send()` to reject before transmission
  and after accepting the frame; inspect the resulting public errors. Both can
  emerge through the same unclassified exception path.
- **Impact / mitigation:** Treating a generic exception as retryable risks a
  duplicate. Harness marks generic failures after SDK-call dispatch as
  indeterminate, while retaining typed explicit denials and known-local failures.
- **Requested fix:** Expose typed definitely-unsent versus indeterminate errors
  at this boundary, including cancellation and transport write failures.
- **Limit:** Source-verified error propagation; no live disconnect injection.

### H2 — Container point reads corrupt the parent route on returned messages

- **Owner:** Cloak SDK 0.5.0, `dist/client.js`, `fetchMessage()` and
  `decodeHistoryPage()`.
- **Evidence:** For a known thread/post ID, `fetchMessage(serverId, childId, id)`
  recognizes the child from its parent maps, but passes `childId` as the decoder's
  parent-channel argument. The decoded `threadParentId` / `forumChannelId` becomes
  the child itself. Message action closures then inherit that incorrect route.
  [Client reference](https://docs.cloak.chat/api-reference/client)
- **Safe reproduction:** Seed a distinct parent/child mapping with a mocked
  `resolveContainer()` response, return a point-read message, and assert both the
  decoded parent ID and the routes used by `reply()`, `react()`, and `editCard()`.
- **Impact / mitigation:** Point reads cannot safely replace bounded container
  history reads. Harness restricts this optimization to plain channels and DMs;
  threads/posts retain `fetchMessages(parent, { threadId/postId })` routing.
- **Requested fix:** Resolve and pass the actual mapped parent into the decoder,
  preserving the child separately. Test cold resolution and all message actions.
- **Limit:** Source-verified argument/data flow; no live remote edits or reactions
  were issued to reproduce the defect.

### H3 — A first DM interaction does not seed the known peer mapping

- **Owner:** Cloak SDK 0.5.0, `dist/client.js`, `handleInteractionPush()`.
- **Evidence:** The authenticated/decrypted DM interaction contains both its DM ID
  and user ID, but this path does not call `noteDmPeer()`. `fetchMessage(null,
  dmId, messageId)` rejects when that map is absent, despite the interaction
  already proving the peer. [DM contract](https://docs.cloak.chat/guides/direct-messages)
- **Safe reproduction:** Start with retained DM keys but no session peer map,
  deliver a valid DM interaction as the first event, then point-read its card.
- **Impact / mitigation:** Cold-start question recovery needs extra requests.
  Harness handles only this exact unknown-peer failure by making one bounded
  `fetchDmMessages(peer, { limit: 1 })` call to seed the SDK's public route, then
  repeats the point read once. It does not retry unrelated network failures.
- **Requested fix:** Record the authenticated DM/peer relationship when decoding
  a valid DM interaction; test interaction-first startup and persisted keys.
- **Limit:** Source-verified missing initialization, not a live restart test.

### V3 — Partial native voice connection failure can escape cleanup

- **Owner:** Cloak `dist/voice/media.js`, `VoiceMediaSession.attach()`, and pinned
  rtc-node `dist/room.js`, `Room.connect()`.
- **Evidence:** Cloak awaits connection before entering its setup cleanup block.
  The native room can allocate its handle, encryption manager and participants
  before a later ready-notification failure. That failure removes the FFI listener
  but does not itself disconnect the allocated room.
- **Impact / mitigation:** Failed setup can retain a native connection. Harness's
  injected room adapter now includes connection inside its cleanup boundary.
  Local fake-room tests verify disconnect after partial failure and preservation
  of both setup and cleanup errors.
- **Requested fix:** Make attachment own the room from allocation through every
  success/failure path, including failures thrown by `connect()` itself.
- **Limit:** Source and isolated lifecycle tests, not a live failure injection.

### V4 — Voice attachment has no effective caller cancellation contract

- **Owner:** Cloak `VoiceMediaSession.attach()` and rtc-node native connection.
- **Evidence:** Attachment exposes no AbortSignal; the pinned native connection
  awaits an FFI callback without a caller deadline. A Harness observation timeout
  therefore does not stop underlying setup. [Voice runtime](https://docs.cloak.chat/voice/runtime)
- **Impact / mitigation:** A stalled connection can hold serialized voice work.
  Harness bounds outstanding caller operations and terminates its owned child
  during shutdown; it does not race a timeout against unowned late setup.
- **Requested fix:** Cancellable join/attach/disconnect with bounded completion
  and guaranteed cleanup if native completion arrives after cancellation. Include
  stalled-callback, cancellation-before-connect and cancellation-after-allocation
  tests. A timeout rejection alone is insufficient.
- **Limit:** Source-verified absence of cancellation; no claim that every native
  network failure stalls, or that a local timeout stopped a remote operation.

### F4 — Attachment size checks occur after full-response allocation

- **Owner:** Cloak `downloadAttachment()`, REST `binary()`, and response contract.
- **Evidence:** The SDK buffers `arrayBuffer()` before decryption and return.
  The response interface exposes no bounded streaming read, and the client does
  not expose a supported REST fetch override for this path. Harness's 10 MiB
  plaintext check consequently runs after SDK allocation.
- **Impact / mitigation:** The accepted-file limit is not a peak-memory limit.
  Harness checks size before publication, authorizes before download, serializes
  native downloads and supplies a 90-second HTTP AbortSignal. Credential/key
  acquisition and aggregate operation lifetime remain separate from that signal.
- **Requested fix:** A documented `maxBytes` or bounded streaming API that checks
  ciphertext length and actual bytes before unbounded buffering, accounts for
  authenticated-encryption overhead, and cancels/releases the response on limit.
  Keep decryption and credential handling within the SDK.
- **Limit:** Source inspection, not a production memory-pressure experiment.
  Reimplementing SDK encryption or mutating its private REST client is not a
  suitable Harness workaround.

## Documented platform constraints to relay, not mislabel as SDK regressions

- **Voice decrypt observability:** No trustworthy per-participant missing-key or
  decrypt-failure signal is exposed. Harness must not claim successful attachment
  proves another participant can hear it. Request identity-scoped counters/events
  from the engine; do not invent retry or health signals from silence.
  [Runtime limitations](https://docs.cloak.chat/voice/runtime)
- **Backend capability gates:** Older backends lack authoritative container
  parents, typing routes, some DM operations, acceptance receipts, and resume.
  Inspect `capabilities()` instead of inferring routes from selection state.
  [Backend requirements](https://docs.cloak.chat/production/backend-requirements)
- **Member enumeration:** `fetchMembers()` is documented to time out on current
  backends. Use bounded `searchMembers()` for name lookup, not repeated full-list
  retries. [Known limitations](https://docs.cloak.chat/production/known-limitations)
- **Documentation clarity:** The known-limitations page's categorical typing
  null-route wording is qualified later by plan-136 support. State legacy versus
  capability-enabled behavior upfront. Similarly, receipt and rollback docs
  should distinguish definite failure, acceptance, and indeterminate outcomes.

## Integration lessons and additional developer requests

- **Receipt capability wording:** `sendAck: false` means no wire-4 dedicated
  acceptance frame, not no persistence receipts. Legacy server echoes and wire-3
  DM echoes still settle `ack: true`. Harness tests this explicitly. Document
  this distinction alongside the capability rather than encouraging consumers
  to discard working acknowledgement paths.
- **Missing-message semantics:** A point read's `CloakActionError` code `-5`
  means absent, not a transient failure. Harness now caches that negative result
  while retrying failed reads only on later human interaction. Document typed
  not-found and permission failures prominently for consumers replacing history
  reads with point reads.
- **Canonical identity guidance:** `dist/client.js` normalizes channel/user IDs
  by removing hyphens and lowercasing. Its declared `normId` is not exported at
  the package root, and the package's exports block that subpath. Other identities,
  including REST credentials, require verbatim dashed values. Publish a scoped
  identity-format contract/helper and make copy-ID output consistent with it.
  Harness deliberately matches exact opaque SDK-discovered route/sender IDs;
  it does not silently rewrite persisted authorizations or normalize every ID.
- **Backpressure and deadlines:** Harness now bounds serialized native commands
  at 64 and simultaneous question-history reads at 16. Overload is explicit and
  definitely undispatched. A bounded queue is not a deadline: previously accepted
  commands can outlive the host's wait. Ask for operation-wide SDK deadlines and
  typed commitment state, not automatic retries or arbitrary dropping of pending
  work. Security/session-maintenance work must not be discarded by a generic
  overload policy.
- **Interaction lifecycle:** Durable question identity prevents old cards from
  answering newer questions, independent of SDK caches. Cards may still look
  active after an answer in Web Chat; stale clicks are safely rejected. A native
  component-expiry/retirement facility would improve multi-surface UX without
  applications polling every outstanding card.
- **Live verification still needed:** Use an authorized test account to exercise
  encrypted DM/server/thread/forum receipts, replay, cold card interactions and
  audible two-way voice across advertised backend capabilities. These were not
  run against production during this review. Maintainers should add these to
  their SDK/backend compatibility matrix alongside isolated regressions.

## Harness remediations and capability coverage

Harness-only defects corrected during these reviews are not attributed to Cloak:
heuristic rejection settlement, stale-card admission, premature outbound/voice
spool deletion, late download orphan files, failed native-connect cleanup,
unbounded application command/history-read queues, repeated absent-card reads,
unverified cold-forum parent shortcuts, cross-route receipt head-of-line waiting,
late typing acknowledgement correlation, stale queued typing updates, and
cancellation/lock ownership during bridge registration. Existing recovery
fallbacks remain where advertised backend capabilities cannot replace them.

The reviews deliberately did not add unrestricted moderation tools, a new queue
service, automatic retries of uncertain sends, or a global ID migration. Those
would expand authority or change contracts without solving a verified requirement.

These categories describe applicability, not a promise that every SDK method
belongs in the agent tool catalog. Implementation and tests remain in the channel
adapter, bridge, and provider-neutral contracts.

Follow-up validation on 2026-09-06: 1,781 backend tests passed against the isolated
test database (none skipped), 146 bridge/voice tests passed, and 257 web tests passed.
The web production build, server Release publish, and Cloak adapter container
build succeeded. The container loaded the pinned native voice engine with
networking disabled; its bridge/engine files match the reviewed source hashes.
This verifies packaging and local behavior, not authenticated live delivery or
audible voice interoperability. No production restart or upstream issue submission
was performed.

| Surface | Harness treatment / boundary | Official contract |
| --- | --- | --- |
| Text, replies, mentions, receipts, reactions | Core channel delivery and explicit routing; receipt-aware outcome handling | [Messages](https://docs.cloak.chat/guides/sending-messages), [errors](https://docs.cloak.chat/guides/handling-errors) |
| Direct messages, threads, forums | Supported conversation/container lanes; older-backend limits remain explicit | [DMs](https://docs.cloak.chat/guides/direct-messages), [threads](https://docs.cloak.chat/guides/threads), [forums](https://docs.cloak.chat/guides/forums) |
| Encrypted attachments and cards | Preserve encryption, bounded content, and one logical multi-file message; encrypted file blobs are not public card-media URLs | [Files](https://docs.cloak.chat/guides/file-attachments), [cards](https://docs.cloak.chat/guides/rich-cards) |
| Commands, buttons, selects, modals | Existing command and human-response workflows; scope/identity checks and single response ownership | [Commands](https://docs.cloak.chat/guides/slash-commands), [components](https://docs.cloak.chat/guides/components), [modals](https://docs.cloak.chat/guides/modals) |
| Voice control, encrypted audio | Existing follow/join/listen/play workflows; authenticated key scope and connection reporter; no claim of decrypt health | [Joining](https://docs.cloak.chat/voice/joining), [keys](https://docs.cloak.chat/voice/keys), [audio](https://docs.cloak.chat/voice/audio) |
| Reconnect, history, keystore | Durable identity, awaited shutdown, bounded recovery, explicit ambiguous boundaries | [Lifecycle](https://docs.cloak.chat/concepts/connection-lifecycle), [keystore](https://docs.cloak.chat/concepts/keys-and-keystore) |
| Moderation, roles, channel administration, polls | Domain-specific/elevated operations, not automatically exposed as agent tools merely because SDK methods exist | [Moderation](https://docs.cloak.chat/guides/moderation), [roles](https://docs.cloak.chat/guides/members-and-roles), [polls](https://docs.cloak.chat/guides/polls) |
| Webhooks, raw frames, REST | No silent plaintext fallback or unrestricted raw protocol tool; REST is used only for supported scoped operations | [Encryption lanes](https://docs.cloak.chat/concepts/encryption-lanes), [REST](https://docs.cloak.chat/guides/rest-api) |
| Video publishing and group DMs | Unavailable to this bot integration; do not advertise speculative support | [Known limitations](https://docs.cloak.chat/production/known-limitations) |
