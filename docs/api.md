# HTTP and event API

## Scope and errors

The route catalogue below is derived from the literal public `/api/` route registrations in the supplied server source. It is an integration reference, not a runtime-test record. Refer to versioned verification reports for executed checks and their limits. Internal execution-side socket endpoints are a different authenticated transport and are not public application routes.

JSON uses the configured camel-case web contract. The trusted-LAN identity is server-controlled; clients never choose an owner UUID. An absent or foreign owned resource normally returns `404`. Non-2xx API responses use a nonempty bounded `error` field, with specific conflict/status codes where the operation defines them. Model/provider bodies and credentials are not arbitrary diagnostics.

API responses carry `Cache-Control: no-store` unless the endpoint states its own policy (for
example immutable attachment content or event streams); owner data is not kept in browser or
intermediary caches.

Numeric JSON fields require number tokens of their declared integer/number type;
quoted numeric strings are rejected before mutation. Query-string selectors retain
their separate documented textual parsing contracts.

Create endpoints use their documented 201/202 semantics; duplicate request identity resolves existing work rather than running it again. The composer automatically waits only for recognized active-run/internal-wake contention. Provider, attachment, request-content, stale-question and scope-selection conflicts remain actionable errors—not generic retry instructions.

## Core request examples

A normal turn can include staged attachment IDs and an idempotency key:

```json
{"content":"Inspect the supplied file and report verified findings.","requestId":"inspection-001","attachmentIds":[]}
```

For a pending question use its actual `answerToQuestionId`; for a chosen isolated occurrence use the appropriate owned `resumeRunId`. Copy actual server IDs, not invented examples. Changing these selectors or the ordered attachments with a reused request identity is a conflict. A duplicate committed answer is resolved before checking whether the pending question still exists.

Runtime Settings requires the current expected revision and required setting fields. Its revision is the actual numeric wire contract; goal-history revisions/cursors use their own lossless representations. Skills mode is a separate `/api/skills/settings` request, not another property invented inside Runtime Settings.

Validation lengths differ by contract: several REST limits are UTF-16 characters, while model schemas use specified Unicode-scalar and aggregate-byte limits. Preserve the implementation’s bounds; a display counter is not validation. NUL/malformed Unicode is rejected at the relevant persistence boundary rather than silently rewriting user data.

## Route catalogue

Each entry links the concrete registration. Request/response descriptions summarize important behavior; read the linked handler/DTO for optional fields, complete response shape, limits and transactional details. This avoids maintaining a second hand-written copy of every C# record.

### Platform and settings

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/health/live` | — | Server liveness and runtime identity; no model generation. | [handler](../src/Harness.Server/Program.cs) |
| `GET /api/health/ready` | — | Database readiness; does not certify provider/execution success. | [handler](../src/Harness.Server/Program.cs) |
| `GET /api/https` | — | managed HTTPS support, hostname, certificate readiness/validity, renewal time, and public-CA availability | [handler](../src/Harness.Server/HttpsAutomation.cs) |
| `PUT /api/https` | `{ hostname }` | normalizes one DNS hostname and reconciles the fixed-name cert-manager private CA, 825-day leaf certificate, and ingress route | [handler](../src/Harness.Server/HttpsAutomation.cs) |
| `DELETE /api/https` | — | removes the managed route and leaf Certificate while retaining the private CA for trust continuity | [handler](../src/Harness.Server/HttpsAutomation.cs) |
| `GET /api/https/ca-certificate` | — | downloads only the public Harness CA certificate; `409` while issuance is pending | [handler](../src/Harness.Server/HttpsAutomation.cs) |
| `GET /api/me` | — | `{ id, displayName }` | [handler](../src/Harness.Server/Program.cs) |
| `GET /api/runtime` | — | Bounded server/exec lifecycle and capacity/status information; unavailable runtime data stays explicit. | [handler](../src/Harness.Server/Program.cs) |
| `GET /api/settings` | — | Durable runtime fields, including `goalLedgerMaxTokens`, `goalLedgerMode`, `goalLedgerEnableThinking` and `compactionEnableThinking`, and the current numeric `revision`. | [handler](../src/Harness.Server/Program.cs) |
| `PUT /api/settings` | Required runtime fields + `expectedRevision`; `goalLedgerMaxTokens?`, `goalLedgerMode?`, `goalLedgerEnableThinking?`, `compactionEnableThinking?` | Validated full update with a stale-revision conflict; omitted optional fields preserve saved values. See configuration ranges. | [handler](../src/Harness.Server/Program.cs) |
| `GET /api/storage` | — | owner-scoped logical counts/bytes, database size, dream backlog,120-day new-retirement floor, coherent eligible housekeeping counts, and additive `pendingManagedCopyRetirements`/`blockedManagedCopyRetirements` subset; no content bodies | [handler](../src/Harness.Server/StorageGovernance.cs) |

### Providers and defaults

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `PUT /api/conversations/{conversationId}/provider-selection` | `{ providerId, model, reasoningEffort }` | Validate the requested model's thinking choices and replace the owned idle conversation selection; advertised aliases are saved as their canonical effort. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/conversations/{conversationId}/provider/{providerId}` | empty | switches to an enabled owned provider (`204`); missing conversation/provider or not-owned resources return `404`; disabled providers or queued/running conversation work return `409` | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/provider-plugins` | — | installed runtime-plugin descriptors `[{ type, displayName, capabilities, configurationFields, capabilityNames, supportedPurposes }]`; drives provider configuration and workflow eligibility without a duplicated browser-side provider table | [handler](../src/Harness.Server/Program.cs) |
| `GET /api/provider-plugins/{providerType}/authentication` | — | capability-driven plugin authentication status; authenticated reads reconcile managed provider records | [handler](../src/Harness.Server/ProviderAuthenticationEndpoints.cs) |
| `GET /api/provider-plugins/codex/authentication/diagnostics` | — | idle Codex-only inspection; reads account presence/auth requirement/type before and after an owned 11-second interval, exports fixed diagnostic classifications, then joins protected native retirement; `429` busy, `503` unavailable, `Cache-Control: no-store` | [handler](../src/Harness.Server/CodexAuthenticationDiagnosticEndpoints.cs) |
| `POST /api/provider-plugins/{providerType}/authentication/login` | — | starts the plugin's interactive authentication flow and returns its bounded browser challenge | [handler](../src/Harness.Server/ProviderAuthenticationEndpoints.cs) |
| `POST /api/provider-plugins/{providerType}/authentication/login/{loginId}/code` | `{ authorizationCode }` | submits an ephemeral browser authorization code to its owned native login; maximum 4096 UTF-16 units and 16 KiB JSON body; invalid 400, unsupported 404; never persisted or logged | [handler](../src/Harness.Server/ProviderAuthenticationEndpoints.cs) |
| `GET /api/provider-plugins/{providerType}/authentication/login/{loginId}` | `waitSeconds?` | polls an opaque authentication session for up to 25 seconds | [handler](../src/Harness.Server/ProviderAuthenticationEndpoints.cs) |
| `DELETE /api/provider-plugins/{providerType}/authentication/login/{loginId}` | — | cancels and settles the owned native sign-in; returns terminal `cancelled`, `succeeded` or `failed`, with unknown sessions `404`, expired sessions `410` and unavailable cleanup `503` | [handler](../src/Harness.Server/ProviderAuthenticationEndpoints.cs) |
| `GET /api/provider/status` | — | `{ provider, model, status, contextMaximum, contextCapabilityStatus, compatibilityStatus, reservedCompletionTokens, exactPromptCountingStatus: "not_probed", providerRuntime }`; context maximum is nullable and never inferred from training context; status reads do not run exact-count requests. `providerRuntime` is null except for TensorFold, where it is `{ status: "available"\|"unsupported"\|"unavailable"\|"invalid", observedAt, serverVersion, backend, instanceId, startedAt, lanes, requestsInFlight, requestsRunning, requestsWaiting, heldForMemory, kvUsageRatio, kvFreeTokensEstimate, prefixCacheEntries, prefixCacheCapacity, prefixCacheTokens, backgroundDeferral }` from its [statistics](providers.md#server-statistics); every field but `status` and `observedAt` is null unless available, and unknown values stay null. `backgroundDeferral` is the current reason background work would wait, or null | [handler](../src/Harness.Server/Program.cs) |
| `GET /api/providers` | — | ordered owned `[{ id, ownerUserId, name, type, baseUrl, model, requestTimeoutSeconds, enabled, displayOrder, embeddingDimensions, configuration, isDefaultChat, isDefaultCompaction, isDefaultMemoryCurator, isDefaultEmbedding, isDefaultSpeechToText, isDefaultTextToSpeech, isDefaultGoalLedger, isDefaultImageGeneration, isDefaultSkillLearning }]`; typed transport fields remain compatibility projections of plugin-defined `configuration` | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/providers` | `{ name, type, model, requestTimeoutSeconds, enabled, displayOrder, configuration }` | created provider for an installed plugin; normalizes its descriptor-defined configuration and clamps insertion order; legacy `baseUrl`/`embeddingDimensions` inputs remain accepted; invalid fields return `400` | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-chat/{providerId}` | empty | selects an enabled owned chat default; `204`, `404` when absent/not owned, or `409` when disabled | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/default-compaction` | — | clears the explicit compaction default (`204`), causing compaction primitives to fall back to the chat default | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-compaction/{providerId}` | empty | selects an enabled owned explicit compaction default with the same statuses | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-embedding/{providerId}` | empty | selects an enabled owned embedding default that declares exact embedding dimensions | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/default-goal-ledger` | — | Clear the observer provider; observation has no chat fallback. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-goal-ledger/{providerId}` | — | Select an eligible explicit observer provider; independent of chat/skill learning. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/default-image-generation` | — | Clear the image default; no chat fallback. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-image-generation/{providerId}` | — | Select an eligible explicit image-generation default. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/default-memory-curator` | — | clears the explicit memory-curator default (`204`), causing curation to fall back to compaction, then chat | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-memory-curator/{providerId}` | empty | selects an enabled owned explicit memory-curator default with the same statuses | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/default-skill-learning` | — | clears skill learning's explicit provider (`204`); no goal/chat fallback; held mining is retried explicitly after selecting a provider | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-skill-learning/{providerId}` | empty | selects an enabled owned skill-learning default with prompt metrics, text completion and private function submission; independent of goal observation | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/default-speech-to-text` | — | clears the explicit STT default (`204`) | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-speech-to-text/{providerId}` | empty | selects an enabled owned provider advertising `speechToText` as the independent STT default | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/default-text-to-speech` | — | clears the explicit TTS default (`204`) | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/default-text-to-speech/{providerId}` | empty | selects an enabled owned provider advertising `textToSpeech` as the independent TTS default | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/reorder` | `{ providerIds }` | `204` when the unique IDs are the owner's complete provider set; malformed/duplicate/incomplete sets return `400`, and any absent/not-owned ID returns `404` | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/providers/{providerId}` | same full body as create | replaces editable fields and moves the provider; `204`, `404` when absent/not owned, or `409` when disabling a current default | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/providers/{providerId}` | optional confirmed-preview values | `204`; idle conversation selections migrate to the enabled chat default; explicit defaults and active work block removal with `409`, while historical snapshots remain intact; missing/not owned is `404`. See [provider removal](providers.md#removing-a-provider). | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/providers/{providerId}/authentication` | — | `{ authenticated, accountType, displayIdentifier, planType }` for providers advertising authentication; missing/not owned is `404`, unsupported or unavailable capability is `503` | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/providers/{providerId}/capabilities` | — | numeric declared/verified/unavailable/unverified flags plus corresponding `*CapabilityNames` arrays and notes; generation and embedding are never probed merely to claim availability | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/providers/{providerId}/deletion-preview` | — | Affected idle selections and current removal preconditions; confirm against this state before deletion. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/providers/{providerId}/models` | optional `model` query | Bounded model catalog with capabilities probed for the requested model, or the saved provider model when omitted; discovery does not change provider configuration. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/providers/model-catalog` | provider configuration form body | Discover models before saving a provider; probes the supplied model when present and uses the initial discovery placeholder only for an absent/empty model. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/providers/{providerId}/status` | — | `{ providerId, status, metadata }`, where metadata is nullable and, when the plugin advertises prompt metrics, contains `{ capability: { status, contextMaximum }, compatibility: { status, detail } }`; missing/not owned is `404` | [handler](../src/Harness.Server/FeatureEndpoints.cs) |

The model-catalog `model` query must occur once and contain 1–500 UTF-16 code units,
with no leading/trailing whitespace, NUL, or malformed Unicode. Invalid owned-provider
queries return `400`; absent/foreign providers return `404`. The query changes only the
capability-discovery snapshot, preserving the saved provider and the rest of the catalog.

Each model's nullable `supportedReasoningEfforts` lists its canonical selectable levels.
The optional nullable `reasoningEffortAliases` maps explicitly supported earlier values to
those levels; it does not add dropdown choices. Conversation, channel-binding, and cron
selection validate against the requested model and normalize advertised aliases before
saving. A null `reasoningEffort` selects the provider/model default. See
[thinking controls](providers.md#thinking-controls) for provider-specific discovery and
request behavior.

### Agents, conversations and runs

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/agents/{agentId}/memory-index` | — | Owned bounded queue counts and up to 100 quarantined sources with classified/current and historical attempts; does not expose source text. | [handler](../src/Harness.Server/MemoryIndexEndpoints.cs) |
| `POST /api/agents/{agentId}/memory-index/retry` | `{ sourceMessageIds }`, 1–100 distinct UUIDs | Atomic owner-scoped recovery of quarantined, unleased sources; schedules work, not indexing completion. `404` for missing/foreign selection, `409` for changed state or exhausted lifetime accounting. | [handler](../src/Harness.Server/MemoryIndexEndpoints.cs) |
| `GET /api/conversations/{conversationId}/maintenance-failures` | optional `runId` scope selector | Up to two bounded maintenance episodes for the selected owned execution scope, including pre-summary failures and resolution. | [handler](../src/Harness.Server/ConversationMaintenanceFailures.cs) |
| `POST /api/conversations/{conversationId}/exec-jobs/{jobId}/settle` | empty | Authenticated cancel/join and durable process-settlement confirmation, without command replay. Success `{ jobId, settlementConfirmed: true }`; `409` retains an unconfirmed capacity lease. Read the job afterward for canonical metadata. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/agents` | — | owned `[{ id, ownerUserId, name, systemPrompt, stepLimit }]`, ordered by name then ID | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/agents` | `{ name, systemPrompt, stepLimit? }` | created agent; name is trimmed, 1–100 chars; system prompt is required and 0–49,152 UTF-8 bytes (48 KiB; empty is allowed); `stepLimit` is omitted/`null` (unlimited) or 1–10,000 provider calls per run ([step limit](providers.md#run-loop-recovery-and-limits)) | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/agents/{agentId}` | `{ name, systemPrompt, stepLimit? }` | fully replaces the owned agent's editable fields using the same validation as create; an omitted `stepLimit` clears it to unlimited. Runs already admitted keep the limit they were admitted with. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/agents/{agentId}` | — | Deletes an owned agent and cascaded history after execution and managed-browser retirement. `204`; `409` for active/changed state; `503` for unavailable or unconfirmed cleanup. Refusals retain rows. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/agents/{agentId}/conversations` | — | owned conversations, ordered by title then ID | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/agents/{agentId}/conversations` | `{ title }` | created `{ id, ownerUserId, agentId, title, providerId, providerName }` using the current chat default; title is trimmed, 1–200 chars | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/conversations/{conversationId}` | `{ title }` | replaces the owned conversation title using create validation; identity, agent, provider selection, and history are unchanged | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `DELETE /api/conversations/{conversationId}` | — | Deletes an owned conversation and delegated history after exact-scope execution/browser retirement. Bound, active or changed state returns `409`; unavailable/unconfirmed cleanup returns `503`. Refusals retain rows. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/compactions` | optional `history=true`; `beforeId` owned UUID cursor; `succeededOnly=true` for success boundaries; `limit`1..50 (default50) | bounded chronological pages; default prioritizes active summaries, while success-only lookup is strictly chronological and can find latest/previous boundaries without scanning failed pages | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/conversations/{conversationId}/compactions` | empty | Admits manual compaction for an owned idle ordinary conversation. `202` acknowledges process-local admission, not completion; disabled provider, active work or duplicate compaction returns `409`; occupied or stopping admission returns `503`. Poll compaction history for the durable outcome. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/conversations/{conversationId}/context-reset` | empty | Moves the owned ordinary scope to an empty context boundary and clears its goal ledger while retaining the transcript. `200` returns `status: "cleared"` and `contextResetId`, or `status: "not_needed"` for an empty conversation; active runs, queued or process-unsettled jobs, or pending compaction return `409`, and a pending files-and-conversation rewind returns `409` with `code: "conversation_rewind_pending"` (send the next message or redo first). The reset boundary is the newest visible (not rewound) message. No provider generation runs inline. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/conversations/{conversationId}/context-estimate` | { candidateMessage?, resumeRunId? } | Read/measure the selected owned scope. Candidate uses the message validation contract; result may include current goal-budget information. Provider-count unavailability is explicit. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/events` | SSE; reconnect with the supported event cursor; optional `includeOutput=true` (default) or `false`; `liveWindow=true` opts into the bounded-window protocol | Bounded `conversation-state` snapshots and transient deltas/status; canonical reload/reset handles loss, not assumed durable event replay. With `includeOutput=false`, snapshot tool rows follow the tool-list rule below, including the recent-success inline window. | [handler](../src/Harness.Server/ConversationEvents.cs) |
| `GET /api/conversations/{conversationId}/execution-scopes` | — | Whether explicit selection is required and bounded provable occurrence/ordinary run selectors. | [handler](../src/Harness.Server/ExecutionScopeEndpoints.cs) |
| `GET /api/conversations/{conversationId}/messages` | — | Ordered canonical message read model, attachments and available usage fields. Rows hidden by an applied files-and-conversation rewind carry `rewound: true` (the field is absent otherwise; [rewind](context.md#rewind)). Shared REST/SSE reader definitions—not this short catalogue—define all fields. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/conversations/{conversationId}/messages` | `{ content }` | created `user` message; non-whitespace, at most 20,000 chars; `409` while a run is queued/running | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/reasoning-messages` | optional `includeContent=true` (default) or `false`; any other value is `400` | Ordered retained provider reasoning as its separate durable stream, with source/run ordering metadata. With `includeContent=false` each row has `contentBytes` (the text's UTF-8 octet count, 1–1,048,576) instead of `content`; the browser lists this form and reads text on demand. Rows are insert-only, so a row's text never changes; a later rewind can only add `rewound: true`. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/reasoning-messages/content` | `ids`: 1–32 distinct comma-separated hyphenated UUIDs (repeats collapse); malformed, empty or more than 32 is `400` | `[{ id, content }]` in `(created_at, id)` order for the listed rows of this owned conversation; IDs naming no such row (another conversation or owner, or none) are simply absent. `404` for a missing or foreign conversation. `Cache-Control: private, no-store`. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/runs` | — | ordered owned run records | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/runs/{runId}/interactive-sessions/{sessionId}/events` | `offset?` | on-demand, read-only terminal-output SSE over the process-local retained PTY buffer; validates ownership before runtime lookup, resumes from a 0–1 MiB byte cursor (or `Last-Event-ID`), and accepts no terminal input | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/tool-executions` | optional `includeOutput=true` (default) or `false`; any other value is `400` | ordered owned tool audit rows for the full REST transcript; successful `ask_user` rows include a validated neutral `question`, never raw provider arguments. With `includeOutput=false`, `succeeded` rows completed more than 120 s ago carry `stdoutBytes`/`stderrBytes` (UTF-8 octets) instead of `stdout`/`stderr`; every other status and recent completion keeps its output inline. A succeeded row's output is written once, at completion. Rewound rows carry `rewound: true`, here, in the per-run list and in SSE snapshots. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/tool-executions/output` | `ids`: 1–32 distinct comma-separated hyphenated UUIDs, as for reasoning content | `[{ id, stdout, stderr }]` in `(requested_at, id)` order for the listed rows of this owned conversation; other IDs are absent. `404` for a missing or foreign conversation. `Cache-Control: private, no-store`. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/conversations/{conversationId}/turns` | { content, requestId?, attachmentIds?, answerToQuestionId?, resumeRunId? } | Atomic message/run admission. Duplicate identity includes ordered attachments and binding selectors; conflicts do not silently create another turn. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/conversations/{conversationId}/edit-turn` | `{ runId, content, requestId? }` (content and request ID as for `/turns`; no attachments) | Edit and resend ([rewind](context.md#edit-and-resend)): hides the turn `runId` (a settled, visible user turn of the ordinary context) with everything after it and admits `content` as the new turn, atomically; a coding conversation's files are first restored to how they were when that turn started. `202 { message, run, restoredFiles, checkpointSequence }` (the last two `null` outside coding conversations); a repeated `requestId` returns the admitted turn without rewinding again. `400` invalid body; `404` conversation or turn; `409` `conversation_busy` (active or queued turn, running background command, unsettled subagent), `turn_not_editable` (hidden, still running, not a user turn, a scheduled occurrence's context, a delegated transcript, or a coding refusal such as a sync in progress) or the turn-admission conflicts of `/turns` (nothing is rewound then); `409` `edit_files_not_restored` in the rare case that files restored for a refused admission could not be put back (the message says where they are). | [handler](../src/Harness.Server/ConversationTurnEdit.cs) |
| `GET /api/runs/{runId}` | — | owned run record with timestamps, bounded failure text and `stopReason` (`step_limit` when the run ended at its agent's step limit, otherwise `null`) | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/runs/{runId}/cancel` | empty | terminal `cancelled` run; `409` if already terminal | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/runs/{runId}/steer` | { content, requestId, answerToQuestionId?, resumeRunId? } | `202 { disposition }`: `steered`, `pending`, `next_turn` (with `runId`) or `restart`; see [steering an active run](#steering-an-active-run). `409` `run_terminal`, `request_content_conflict` or `transcript_limit`. Bound question/occurrence replies are not arbitrary steering and must satisfy their admission checks. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/runs/{runId}/tool-executions` | — | ordered owned tool audit rows, including command, status, bounded stdout/stderr/error, exit code, timestamps, and the same optional validated `question` projection | [handler](../src/Harness.Server/FeatureEndpoints.cs) |

Deletion may close targeted managed browsers before a final state check detects new
work or a changed target: `409`/`503` does not promise those browsers stayed open.
Retrying the same exact DELETE reconciles retained cleanup and rechecks deletion
eligibility; it never replays the original tools. Confirmation covers the selected
owned managed resources, not model/agent task success or unrelated manually launched
targets. See [deletion recovery](execution.md#deletion-and-browser-retirement).

Compaction history pages are returned in ascending `(created_at, id)` order. Without query parameters, active summaries retain priority within the 50-record page. Use `history=true` for the newest chronological page, then `beforeId` set to the first record ID of each page to retrieve up to 50 strictly older records; an empty page marks the beginning. Cursor IDs must belong to the authorized conversation; unknown or foreign cursors return 404. The bounded live-window capability can also omit whole compaction records under the shared transport budget; its completeness flag describes that omission.

#### Run usage and latest-call statistics

REST run records and SSE `conversation-state` snapshots share the concrete
[run read model](../src/Harness.Server/ConversationReadModels.cs). `promptTokens`,
`completionTokens`, `cachedPromptTokens` and `cacheWritePromptTokens` accumulate
usage across that run's provider calls; absent values remain unknown. `providerMetrics`
instead describes the latest completed provider call, not the whole run.

Existing native timing/rate fields retain their provider-reported meanings. TensorFold
also maps the final response's exact `inputTokens`, `cachedInputTokens` and `outputTokens`
into that same-call metrics object, and can expose four optional, nullable extensions:

| Field | Provenance and scope |
|---|---|
| `derivedInputTokensPerSecond` | Same-terminal-event uncached input tokens divided by native prefill seconds; requires known cache count and positive finite duration. |
| `derivedOutputTokensPerSecond` | Same-terminal-event completion tokens divided by native decode seconds; requires positive finite duration. |
| `clientTimeToFirstTokenMilliseconds` | Client-monotonic elapsed time from dispatch after discovery/preparation to the first validated nonempty content/reasoning/tool-name/argument delta, before subscriber callbacks. Includes client/network/queue overhead; not native TTFT. |
| `inputPreparationMilliseconds` | Native TensorFold `prepare_s` (stats v2): request arrival to finished template rendering, tokenization and media preprocessing. |

Derived values are labeled phase averages, not measured GPU-exclusive or whole-run
throughput. Their double-precision API expression is `tokens * 1000 / phaseMilliseconds`
after native unit conversion; clients validate that same operation order rather than
combining rounded display labels or cumulative totals. Reported zero counts are retained;
missing inputs, zero-duration phases and
unrepresentable derived results do not fabricate a rate or discard reported counts/timings.
Old persisted JSON and DTOs without these extensions remain
valid. Final completion-limit statistics are retained with their failure, while cancelled,
disconnected or invalid streams do not manufacture complete terminal statistics. Native
TensorFold statistics arrive at call completion, not as a live per-token telemetry feed.
TensorFold stats v2 also fills the native `timeToFirstTokenMilliseconds` (from request arrival)
and `queueTimeMilliseconds`.
See the [TensorFold metric contract](providers.md#tensorfold) for interval and cache limits.

### Coding projects

Owner-scoped; see [Coding projects](coding.md). Service conflicts (active work, stale revisions, git refusals such as uncommitted changes) return `409` with an `error`; missing or foreign resources `404`; invalid input `400`. A request that needs the tree of a project whose [remote share](remote-storage.md) is offline returns `503 { error, code: "project_storage_offline" }` (any route, including conversation, upstream and attachment routes); nothing falls back to local storage.

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/projects` | — | owned `[{ id, name, defaultBranch, defaultAgentId, defaultProviderId, defaultModel, storageKind, storage, state, mainCommit, softQuotaBytes, language: { packs, formatOnEdit }, revision, createdAt, updatedAt }]` by name; `storageKind` is `local`, `nfs` or `smb`, `storage` the non-secret share settings `{ kind, server, export, share, subdirectory, options }` (null when local) | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `POST /api/projects` | `{ name, defaultBranch?, defaultAgentId?, defaultProviderId?, defaultModel?, import?: { agentId, path? }, clone?: { url, token? }, language?: { packs?, formatOnEdit? }, addDefaultIgnores? }` | `201 { project, import, omittedFiles }`. Name 1–100 characters, unique per owner (case-insensitive, else `409`); `defaultBranch` (default `main`) a simple branch name; `defaultModel` needs `defaultProviderId`. `import` copies that agent workspace directory (relative, no `..`; a link on the path is `400`); `import` reports copied files, directories, links, bytes and skipped entries. `clone` (exclusive with `import`) creates the project from a GitHub repository with its upstream configured (see [GitHub upstream](upstream.md)); upstream failures return its `code` and status. `storage?: { kind: local\|nfs\|smb, server, export (nfs), share (smb), subdirectory?, options?, credential?: { username, password, domain? } (smb, write-only) }` puts the project on a remote share: invalid settings are `400 { error, field: "storage.<field>" }`; the share is mounted and probed before any git, an incompatible share is `409` with the probe's reason, a non-empty share directory is `409`, an unreachable share or helper `503`. Seeds the project's default deny rules. `language` sets the [project language settings](language-packs.md#project-settings) (`packs` ≤ 16 distinct known pack ids or null for all installed, `formatOnEdit` boolean or null); `addDefaultIgnores: true` appends the applicable packs' default ignores to the new repository's `.gitignore` (`400` with `clone`). | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/projects/{projectId}` | — | one project | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `PUT /api/projects/{projectId}` | `{ revision, name, defaultAgentId?, defaultProviderId?, defaultModel?, softQuotaBytes?, storage?, storageCredential?: { action: keep\|replace, username?, password?, domain? }, language? }` | full replacement of the editable settings (an absent `language` leaves the language settings unchanged); stale `revision` is `409`; quota 1 MiB–1 PiB (default 10 GiB). Storage is fixed at creation: a `storage` that differs from the current settings is `409 { code: "storage_change_unsupported" }` (repeating them is accepted). `storageCredential` replaces an SMB project's credential (write-only; an offline project is remounted with it) | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `DELETE /api/projects/{projectId}` | — | `204`; deletes its rows (branches, checkpoints, rules) and directory; `409` while a channel binding targets the project (the error names up to three; remove the project from them or delete them first) or any conversation of the project still exists (delete conversations through their own settled deletion first). A remote project's share is unmounted (`409` and nothing deleted when that fails) and its content is left on the share; its SMB credential is deleted | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/projects/{projectId}/conversations` | — | live coding conversations `[{ conversationId, agentId, title, branchName, baseCommit, forkedFromCheckpointId, status, worktree: { state, error }, mode, modeRevision, syncOperation, lastActivityAt, createdAt }]`, newest first | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `POST /api/projects/{projectId}/conversations` | `{ title?, agentId?, forkFromCheckpointId? }` | `201 { conversation, worktreeError }`; agent defaults to the project's (else `400`); a fork starts at a checkpoint of any conversation of the project (its first turn is told where it started, [coding](coding.md#checkpoints-turn-commits-and-rewinds)); a failed worktree creation keeps the conversation `pending` for the next turn | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/projects/{projectId}/files` | `path?`, `ref?` | read-only directory listing at `ref` (default branch, a `harness/...` branch or a full commit hash): `{ commit, path, entries: [{ name, type, mode, size }], truncated }`, at most 1000 entries | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/projects/{projectId}/file` | `path`, `ref?` | `{ commit, path, size, binary, content, truncated }`; text up to 256 KiB, `content` null for binary | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/projects/{projectId}/storage` | `refresh?` | latest maintenance measurement `{ historyBytes, worktreeBytes, dependencyBytes, cacheBytes, worktrees, truncated, measuredAt }` (null before the first), live `snapshotCount`, `softQuotaBytes`, workspace `disk` (null for a remote project), open storage/maintenance `warnings`, and `location { kind, state: online\|offline\|unknown, reason, checkedAt, probeMilliseconds, source, settings, credential: { configured, username, domain } (smb), gitConfig, differences[] }`; `refresh=true` schedules a measurement now and re-probes a remote share | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/conversations/{conversationId}/coding` | — | `{ conversation, base, planPath, git: { head, ahead, behind, changed, changedTruncated, conflicts, invariantViolations }, gitError, latestCheckpoint, redoAvailable, diagnostics }`; runs the invariant guard | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `PUT /api/conversations/{conversationId}/coding/mode` | `{ mode: "plan"\|"build", revision?, cancelRunning? }` | `{ mode, revision }`; `409` while a turn is queued or running, on a stale revision, or (to plan) with running background commands or open Build-mode terminals unless `cancelRunning` (`runningJobs` and `openTerminals` list them; `cancelRunning` cancels the jobs and closes the terminals, and a terminal opened meanwhile refuses again) | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/conversations/{conversationId}/checkpoints` | `limit?` 1–200 (default 50), `before?` sequence | newest first `{ checkpoints: [{ id, sequence, kind, runId, runSequence, label, commit, filesChanged, insertions, deletions, omittedFiles, available, createdAt }], more }` | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/conversations/{conversationId}/checkpoints/{checkpointId}/diff` | `statOnly?`, `maxBytes?` (1–128 KiB) | the checkpoint's change against the previous checkpoint `{ checkpoint, from, diff, truncated }` | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/conversations/{conversationId}/diff` | `base?` (`base` default, `head` or a checkpoint ID), `path?`, `statOnly?`, `maxBytes?` | the working tree (untracked files included) against that base: `{ from, filesChanged, insertions, deletions, diff, truncated, omittedFiles }` | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `POST /api/conversations/{conversationId}/rewind` | `{ checkpointId, scope: "files"\|"files_and_conversation" }` | restores files now (safety point first; crossing branch commits resets the branch) and returns `{ rewindId, scope, state, checkpoint, restoredFiles, branchResetTo, conversationHiddenAtNextMessage }`; the transcript part applies at the next admitted turn; `409` with active work | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `POST /api/conversations/{conversationId}/rewind/redo` | — | `{ rewindId, state: "redone" }`; `409` when nothing is redoable (a turn was admitted, already redone, or the branch moved) | [handler](../src/Harness.Server/CodingEndpoints.cs) |
| `GET /api/conversations/{conversationId}/terminals` | — | the conversation's [project terminals](coding.md#project-terminals), oldest first: `[{ id, mode, readOnly, state: "starting"\|"open"\|"unsettled", createdAt, cleanupError, session }]`; `session` (`{ sessionId, status, exitCode, outputBytes, rows, columns, startedAt, completedAt, error }`, `status` as the terminal frames below) is present exactly while `state` is `open`; `503` before startup recovery completed or while the execution runtime is unreachable | [handler](../src/Harness.Server/CodingTerminals.cs) |
| `POST /api/conversations/{conversationId}/terminals` | `{ columns?, rows? }` (1–500, default 120 × 40) | `201` with the view: an interactive Bash in the live worktree under the conversation's current mode (Plan: read-only, `readOnly: true`); `404` for a conversation that is not a coding conversation; `409` for a merged, abandoned or worktree-less branch, at 2 open terminals, or when the runtime refuses the start (its process-wide PTY capacity, an image without window retention); `503` when its cleanup after a failed start is unconfirmed | [handler](../src/Harness.Server/CodingTerminals.cs) |
| `POST /api/conversations/{conversationId}/terminals/{terminalId}/input` | `{ data }`: base64 of 1–16,384 bytes | `204`; the bytes reach the PTY unchanged (keystrokes, pastes, control bytes; no line ending is added); `409` once the shell ended; deny rules do not apply | [handler](../src/Harness.Server/CodingTerminals.cs) |
| `POST /api/conversations/{conversationId}/terminals/{terminalId}/resize` | `{ columns, rows }` (1–500) | `204` | [handler](../src/Harness.Server/CodingTerminals.cs) |
| `DELETE /api/conversations/{conversationId}/terminals/{terminalId}` | — | `204` once the terminal's scope is fenced, closed and joined (not bound to the request); `503` when cleanup is unconfirmed (the terminal becomes `unsettled`, keeps blocking rewinds and is retried) | [handler](../src/Harness.Server/CodingTerminals.cs) |
| `GET /api/conversations/{conversationId}/terminals/{terminalId}/events` | `offset?` (or `Last-Event-ID`), 0–2^53−1 | the terminal's output SSE in the run observer's frames (`terminal-output`, `terminal-state`; `id` is the next offset). Offsets are absolute stream positions; only the newest 512 KiB–1 MiB are retained, and a frame whose `startOffset` exceeds the cursor reports that older output was dropped. `409` for an offset past the stream end; an attached stream keeps the terminal from idling out | [handler](../src/Harness.Server/CodingTerminals.cs) |

The `conversation-state` SSE snapshot of a coding conversation adds `coding: { projectId, projectName, branch, base, mode, modeRevision, worktreeState, syncOperation, checkpointCount, latestCheckpoint, redoAvailable, diagnostics, terminals }` (database-only, at most 10 open diagnostics; `terminals: [{ id, mode, createdAt, cleanupError }]`, the open or cleanup-unconfirmed project terminals, at most 2); it is absent for ordinary conversations. Opening and closing a terminal publishes a new snapshot.

### Goals and learned skills

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/skills` | `after?` UUID cursor | Shared owner catalog, 50 summaries/page plus `hasMore`/`nextCursor`; includes nullable `originAgentId` and `originAgentName`. No agent selector. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `GET /api/skills/{skillId}` | — | Latest retained owned skill revision/body with validation, lifecycle and nullable creation-agent provenance; shared across agents, not owners. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/skills/{skillId}/activate` | `{ expectedRevision }` | Activate the exact current eligible unexpired reviewed shadow revision only in Active mode; no automatic promotion on mode change. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/skills/{skillId}/retire` | — | Block future retrieval across all owned agents while retaining already-delivered bytes until the normal replacement boundary. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `DELETE /api/skills/{skillId}` | — | Delete the shared skill, withdraw retained procedures and recorded lookup bodies, and cancel affected active runs across the owner’s agents. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `GET /api/skills/mining` | — | Aggregate eligible mining progress and call/usage diagnostics over the current owner’s source scopes; no model call. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/skills/mining/retry` | — | Explicitly retry eligible held failures across the owner’s source scopes using the existing stage budgets and source guards. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/skills/mine` | — | Explicitly enroll eligible retained history across all owned agents when Skills is not Disabled; no synchronous generation or automatic migration enrollment. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `GET /api/agents/{agentId}/skills` | `after?` UUID cursor | Compatibility alias to the shared catalog after validating the supplied agent belongs to the owner; not an agent-isolated list. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/agents/{agentId}/skills/mine` | — | Explicit retained-history enrollment filtered to this owned source agent; other source agents are unaffected. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `GET /api/agents/{agentId}/skills/mining` | — | Compatibility view filtered to this owned source agent’s learning scopes, not the whole owner’s mining history. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/agents/{agentId}/skills/mining/retry` | — | Explicit retry filtered to this owned source agent’s eligible held learning packets. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `GET /api/agents/{agentId}/skills/{skillId}` | — | Owned-agent-checked alias for shared skill detail, including nullable originating-agent fields. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `DELETE /api/agents/{agentId}/skills/{skillId}` | — | Owned-agent-checked shared deletion with cross-agent withdrawal; the URL agent is not the stored skill’s access partition. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/agents/{agentId}/skills/{skillId}/activate` | `{ expectedRevision }` | Owned-agent-checked shared activation; exact revision, mode and eligibility requirements match the global route. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `POST /api/agents/{agentId}/skills/{skillId}/retire` | — | Owned-agent-checked retirement from the shared library; affects future selection for every owned agent. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `GET /api/conversations/{conversationId}/goals` | `runId?`, `after?`, `state?`, `limit?` (1–50) | Current persistent nodes in the selected owned scope; cursor remains scope-bound. | [handler](../src/Harness.Server/PersistentGoalEndpoints.cs) |
| `GET /api/conversations/{conversationId}/goals/{goalId}/history` | `runId?`, `after?`, `limit?` (1–50) | Bounded goal revisions and source references; cursor binds scope and goal. | [handler](../src/Harness.Server/PersistentGoalEndpoints.cs) |
| `GET /api/goal-ledger/status` | — | Effective runtime rollout/provider availability and observation status; no secret/provider body disclosure. | [handler](../src/Harness.Server/GoalLedgerEndpoints.cs) |
| `GET /api/skills/settings` | — | Owner-wide `mode`: disabled, shadow, or active. | [handler](../src/Harness.Server/SkillEndpoints.cs) |
| `PUT /api/skills/settings` | { mode } | Update the separate Skills mode; invalid modes return 400. | [handler](../src/Harness.Server/SkillEndpoints.cs) |

### Deny rules

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/rules` | — | `{ rules: [{ id, scope, projectId, agentId, kind, effect, access, pattern, note, enabled, position, defaultKey, source, revision, createdAt, updatedAt, validationError }], parser: { available, error }, knownTools }` for the owner, ordered global, project, agent, then position. `validationError` is set for a stored rule that no longer compiles (for example a removed tool); it does not apply. | [handler](../src/Harness.Server/DenyRuleEndpoints.cs) |
| `POST /api/rules` | `{ scope, agentId?, projectId?, kind, effect, access?, pattern, note?, enabled?, position? }` | `201` rule. `scope` `global` takes neither target, `agent` requires an owned `agentId` (else `404`), `project` requires `projectId`. `kind` `tool`/`shell`/`path`; `effect` `deny`/`allow`; `access` (`read`/`write`/`read_write`) only and always for path rules; `network` and `ask` are reserved and rejected. Invalid patterns return `400` with the parser's reason. Omitted `position` appends to the scope. At most 1,000 rules per owner (`409`). | [handler](../src/Harness.Server/DenyRuleEndpoints.cs) |
| `PUT /api/rules/{ruleId}` | Same fields + required `expectedRevision` | Full update; `409` when the revision is stale. Moving a rule to another scope without `position` appends it there. | [handler](../src/Harness.Server/DenyRuleEndpoints.cs) |
| `DELETE /api/rules/{ruleId}` | `expectedRevision?` (query) | `204`; `409` for a stale supplied revision; `404` when absent. Deleted defaults are not recreated. | [handler](../src/Harness.Server/DenyRuleEndpoints.cs) |
| `POST /api/rules/evaluate` | `{ agentId?, projectId?, command \| tool \| path + access }` (exactly one subject) | Runs nothing. Returns `{ allowed, analysed, denials, matches, commands, paths, opaque, parser }`: the decision, every matching rule (`definite`/`possible`), and, when shell analysis ran, the simple commands (`argv` with per-word `dynamic` flags and `origin`), path accesses and opaque constructs. Scripts are read from the agent's workspace; without an agent only global (and the given project's Settings) rules apply. | [handler](../src/Harness.Server/DenyRuleEndpoints.cs) |

Rule semantics, defaults and `.harness/rules` are described in [Execution](execution.md#deny-rules).

### Schedules and background jobs

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/agents/{agentId}/cron-jobs` | — | Owned agent schedules and current execution state. | [handler](../src/Harness.Server/CronJobEndpoints.cs) |
| `POST /api/agents/{agentId}/cron-jobs` | Schedule request; see `CronJobEndpoints` | Create a bounded scheduled task with provider/model/isolation/one-shot policy. | [handler](../src/Harness.Server/CronJobEndpoints.cs) |
| `GET /api/conversations/{conversationId}/exec-jobs` | Bounded filters/paging in `FeatureEndpoints` | Durable background-job metadata; listing alone does not acknowledge a completion notice. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `GET /api/conversations/{conversationId}/exec-jobs/{jobId}` | Status/tail options in `FeatureEndpoints` | Owned background-job detail and bounded available output. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `POST /api/conversations/{conversationId}/exec-jobs/{jobId}/cancel` | — | Request job cancellation under existing owner/scope/run controls. | [handler](../src/Harness.Server/FeatureEndpoints.cs) |
| `PUT /api/cron-jobs/{jobId}` | Full schedule update; see `CronJobEndpoints` | Update inactive eligible work; preserve scheduling and active-run guards. | [handler](../src/Harness.Server/CronJobEndpoints.cs) |
| `DELETE /api/cron-jobs/{jobId}` | — | Deletes eligible schedule/private history after execution and managed-browser retirement. Active/changed state returns `409`; unavailable/unconfirmed cleanup returns `503`, retaining rows for scoped reconciliation. | [handler](../src/Harness.Server/CronJobEndpoints.cs) |
| `POST /api/cron-jobs/{jobId}/cancel` | — | Request cancellation of current scheduled work; not a guarantee that every external effect is undone. | [handler](../src/Harness.Server/CronJobEndpoints.cs) |

### Attachments and media

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/attachments/{attachmentId}/content` | — | Owned retained attachment content with validated response type/download handling. | [handler](../src/Harness.Server/AttachmentEndpoints.cs) |
| `GET /api/attachments/{attachmentId}/preview` | — | Owned safe preview, not another provider request. | [handler](../src/Harness.Server/AttachmentEndpoints.cs) |
| `GET /api/conversations/{conversationId}/attachments` | — | Staged owned uploads available to that conversation. | [handler](../src/Harness.Server/AttachmentEndpoints.cs) |
| `POST /api/conversations/{conversationId}/attachments` | Bounded upload; see `AttachmentEndpoints` | Stage an attachment before turn admission; no automatic content inference. | [handler](../src/Harness.Server/AttachmentEndpoints.cs) |
| `DELETE /api/conversations/{conversationId}/attachments/{attachmentId}` | optional query `confirmMissingCopies=true` (defaultfalse) | Retire an eligible staged attachment before physical cleanup (`204`);503 may report confirmed retirement with pending exact-copy cleanup, or unconfirmed database outcome. Explicit same-ID reconciliation settles owned pending cleanup without replay/hash bypass. The separate missing-copy acknowledgement requires an already-retired receipt and both exact paths absent; no files are moved/deleted. Delivered data is ineligible. See [recovery](media.md#retiring-staged-copies). | [handler](../src/Harness.Server/AttachmentEndpoints.cs) |
| `GET /api/tool-executions/{toolExecutionId}/call` | — | One owned call's exact recorded Harness name/arguments, original received name/arguments where corrected, correction note, and explicit payload-retirement timestamp. A null received field means unchanged unless the payload was retired; null arguments are unavailable. Reading the audit does not execute the tool. Argument strings retain malformed JSON verbatim and obey the existing 1 MiB storage bound each. `404` for a missing or foreign row; `Cache-Control: private, no-store`. Web Chat loads these details only when “Inspect tool call” is expanded. | [handler](../src/Harness.Server/ToolCallDetails.cs) |
| `GET /api/tool-executions/{toolExecutionId}/image` | — | Exact retained generated-image preview when available; never regenerates or substitutes a changed file. | [handler](../src/Harness.Server/AttachmentEndpoints.cs) |
| `GET /api/tool-executions/{toolExecutionId}/media` | — | Small saved `media_view` metadata, loaded on demand. | [handler](../src/Harness.Server/ToolMediaPreviews.cs) |
| `GET /api/tool-executions/{toolExecutionId}/media/content` | `download?` | Exact saved preview bytes, range support and optional download; old unsaved snapshots remain unavailable. | [handler](../src/Harness.Server/ToolMediaPreviews.cs) |

### Memory Wiki

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/agents/{agentId}/memory-wiki` | `query?`, `limit?`; use `/directory` for cursor paging | Read-only curated-page index/search; query is at most 200 Unicode scalar values. | [handler](../src/Harness.Server/MemoryWikiEndpoints.cs) |
| `GET /api/agents/{agentId}/memory-wiki/directory` | `query?`, `after?`, `limit?` (default 50; 1–100) | Owned path-ordered metadata with opaque agent/query cursor, `hasMore`, and `nextCursor`; does not infer or mutate knowledge. | [handler](../src/Harness.Server/MemoryWikiEndpoints.cs) |
| `GET /api/agents/{agentId}/memory-wiki/pages/{pageId}/links` | — | Owned, version-labeled bounded backlinks, missing targets and AST lint; `incomplete` identifies limited coverage. | [handler](../src/Harness.Server/MemoryWikiEndpoints.cs) |
| `GET /api/agents/{agentId}/memory-wiki/maintenance` | — | Read-only curation readiness/outcomes plus Dream/consolidation progress, budgets and failures; no hidden generation. `curation.headLastError` is the ordered head's last coarse failure category and `curation.failedErrors` lists up to ten `{ error, count }` category groups of terminally failed requests (`error` is `null` when unrecognized); diagnostic suffixes are never exposed. | [handler](../src/Harness.Server/MemoryWikiEndpoints.cs) |
| `POST /api/agents/{agentId}/memory-wiki/curation/retry` | empty | Explicit owner-scoped requeue of up to 100 of the agent's terminally failed curation requests, oldest in queue order first: each returns to `pending`, due now, with a fresh attempt budget and its last error retained until a later attempt replaces it. Recall-suppressed remembers, explicit requests whose identical action/content is already active, and newer failed duplicates of an identical explicit request stay failed. `200 { requeued, remainingFailed }` acknowledges scheduling, not curation; no provider work runs inline and the client must not replay it automatically. `404` for a missing/foreign agent; `409` when nothing is eligible or an identical request became active concurrently. | [handler](../src/Harness.Server/MemoryWikiEndpoints.cs) |
| `GET /api/agents/{agentId}/memory-wiki/page` | `path` | Read an owned normalized Wiki path; no direct mutation. | [handler](../src/Harness.Server/MemoryWikiEndpoints.cs) |
| `GET /api/agents/{agentId}/memory-wiki/pages/{pageId}` | — | Read an owned Wiki page by stable identity. | [handler](../src/Harness.Server/MemoryWikiEndpoints.cs) |

### Commands and templates

Command semantics, template format, precedence and expansion are in [Commands and templates](commands.md).

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/commands` | `conversation_id` (required owned conversation UUID) | `{ commands: [{ name, description, argumentHint, source, kind, aliases, path }], diagnostics: [{ source, path, name, severity, message }] }`: the built-ins (registry order) and effective templates (by name) available in that conversation. `source` is `builtin`, `global`, `workspace`, `opencode` or `claude`; `kind` is `control` or `turn`; diagnostics list invalid, ignored and shadowed template files. `400` without a valid ID, `404` for a missing or foreign conversation. | [handler](../src/Harness.Server/CommandEndpoints.cs) |
| `POST /api/conversations/{conversationId}/commands` | `{ name, arguments?, requestId? }`; name or alias without `/`; arguments trimmed, at most 4,000 characters | `{ command, outcome, disposition, tone, message, conversation, turn }`. `200` `outcome: "reply"` for control results (soft failures included, with `tone` `info`/`success`/`warning`/`error`; `conversation` is the updated selection after `/model`/`/think`); `202` `"turn"` with the admitted `{ message, run }` (and the updated conversation when a template switched the model); `201` `"conversation"` for `/new`; `202` `"conversation"` with the new conversation and its turn for `agent`/`subagent` templates. An answered `/btw` is a `reply` with disposition `side_answer` (its message is the answer; [side questions](commands.md#side-questions)). `400` invalid body or arguments for a command without one (`command_arguments_rejected`); `404` conversation, or `unknown_command`; `409` `command_unavailable`, turn-admission codes as for `/turns` (`conversation_busy`, ...) or `selection_changed`; `422` with `code` `command_template_invalid`, `command_interpolation_denied`, `command_interpolation_failed`, `command_expansion_too_large`, `command_model_unavailable` or `command_agent_unavailable`. A `requestId` that already admitted a turn returns it without running the command again. | [handler](../src/Harness.Server/CommandEndpoints.cs) |
| `GET /api/command-templates` | — | The owner's global templates by name: `[{ id, name, content, revision, description, argumentHint, agent, model, subagent, createdAt, updatedAt }]`. | [handler](../src/Harness.Server/CommandEndpoints.cs) |
| `POST /api/command-templates` | `{ name, content }` | `201` validated template (content at most 32 KiB, parsed strictly); `400` with the parse diagnostic; `409` `command_name_reserved` (built-in name or alias), `command_name_conflict` or `command_template_limit` (200). | [handler](../src/Harness.Server/CommandEndpoints.cs) |
| `PUT /api/command-templates/{templateId}` | `{ name, content, expectedRevision }` | Revision-checked replacement (`revision` + 1); `409` `stale_revision`, reserved or conflicting names; `404` missing or foreign. | [handler](../src/Harness.Server/CommandEndpoints.cs) |
| `DELETE /api/command-templates/{templateId}` | `expectedRevision` query | `204`; `409` `stale_revision`; `404` missing or foreign. | [handler](../src/Harness.Server/CommandEndpoints.cs) |

### Projects: GitHub upstream and pull requests

Semantics, credentials and the network-git boundary are in [GitHub upstream and pull requests](upstream.md). Errors carry `{ error, code, retryAt? }`: `404` `project_not_found`/`not_coding_conversation`; `400` `invalid_request`/`invalid_settings`; `409` `settings_conflict`, `repository_change_blocked`, `upstream_history_mismatch`, `no_upstream`, `credential_missing`, `remote_branch_changed`, `remote_branch_diverged`, `pull_request_merged`, `project_offline`; `422` GitHub refusals (`credentials_rejected`, `permission_missing`, `repository_not_found`, `repository_moved`, `repository_empty`, `remote_ref_missing`, `credential_key_changed`, `no_commits`, ...); `429` `rate_limited` with `Retry-After`; `502` GitHub or network failures; `503` `credential_storage_unavailable`/`sandbox_unavailable`.

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/projects/{projectId}/upstream` | — | `{ projectId, configured, url, repositoryOwner, repositoryName, defaultBranch, branchPrefix, defaultBranchPrefix, autoUpdatePullRequests, fetchIntervalSeconds, credentialConfigured, credentialUsable, credentialUpdatedAt, credentialExpiresAt, credentialStorageAvailable, revision, lastFetch }`; never a token. `configured: false` with defaults when the project has no upstream. | [handler](../src/Harness.Server/UpstreamApi.cs) |
| `PUT /api/projects/{projectId}/upstream` | `{ expectedRevision (null to create), url, defaultBranch?, branchPrefix?, autoUpdatePullRequests, fetchIntervalSeconds (60–86400 or null), credentialAction? (keep\|replace\|remove), token? (replace only) }`, at most 16 KiB, unknown fields rejected | Verifies the repository (and token) with GitHub and, for a new repository or default branch, fetches that branch in a dry run (no ref moves) to check that it contains local main ([rule](upstream.md#settings)), then saves; revision + 1. A stale revision is `409`; changing the repository while a pull request is open is `409`; local main outside the default branch's history is `409` `upstream_history_mismatch`; an empty repository is `422` `repository_empty`, a chosen default branch that does not exist `422` `remote_ref_missing`. | [handler](../src/Harness.Server/UpstreamApi.cs) |
| `DELETE /api/projects/{projectId}/upstream` | `expectedRevision?` (query) | `204`; removes the settings, the encrypted token and all branch records. `409` stale revision; `404` no upstream. | [handler](../src/Harness.Server/UpstreamApi.cs) |
| `POST /api/projects/{projectId}/upstream/sync` | — | Fetches the default branch and fast-forwards local main: `{ status: up_to_date\|fast_forwarded\|diverged, upstreamCommit, localCommit, message }`. `diverged` is an invariant violation; local main is left untouched. | [handler](../src/Harness.Server/UpstreamApi.cs) |
| `GET /api/conversations/{conversationId}/pull-request` | — | `{ pullRequest }`: `null`, or `{ conversationId, projectId, remoteBranch, number, url, state (open\|closed\|merged), headCommit, mergeCommit, mergedAt, closedAt, pushedCommit, pushedAt, forcedAt, pendingCommit, pushError, pollError, mergeSettled }`. | [handler](../src/Harness.Server/UpstreamApi.cs) |
| `POST /api/conversations/{conversationId}/pull-request` | optional `{ conversationUrl }` (absolute http(s) link for the body) | Pushes the branch and opens or adopts its pull request: `{ pullRequest, created, push (created\|fast_forwarded\|forced\|up_to_date) }`. Idempotent; the same operation as `/pr`. | [handler](../src/Harness.Server/UpstreamApi.cs) |

### Channels and voice

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/channel-accounts` | — | ordered owned adapter accounts with bounded non-secret `configuration`, authentication state/label, optional Cloak voice-follow target, enabled state, revision, and binding count | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `POST /api/channel-accounts` | `{ name, type, configuration }` | creates a disabled account for an installed adapter; secret descriptor fields are rejected from generic configuration | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `PUT /api/channel-accounts/{accountId}` | `{ name, configuration, enabled, expectedRevision }` | revision-checked full account update; enabling requires ready authentication | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `DELETE /api/channel-accounts/{accountId}` | — | disables the account, asks the adapter to clear credentials, and removes its bindings while preserving canonical conversations/transcripts | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `GET /api/channel-accounts/{accountId}/authentication` | — | no-store, capability-driven bounded authentication status; credentials are never returned | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `PUT /api/channel-accounts/{accountId}/authentication` | `{ credentials }` | write-only descriptor-validated secrets passed directly to the adapter; Core persists only bounded status metadata | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `DELETE /api/channel-accounts/{accountId}/authentication` | — | clears adapter authentication and disables the account | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `GET /api/channel-accounts/{accountId}/runtime` | — | no-store owner-scoped process/identity/error state plus pending, failed, and indeterminate inbox/outbox counts; never returns credentials or crypto state | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `PUT /api/channel-accounts/{accountId}/voice-follow-target` | `{ userId: string\|null, expectedRevision }` | sets or clears one Cloak follow target without changing authentication; bindings remain the only rooms eligible for automatic voice joins | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `GET /api/channel-accounts/{accountId}/directory?scopeId=…` | — | no-store owned ready-account discovery; actual visible channel IDs/names/native types and bindability, max10,000; account/runtime authority rechecked after the adapter read; no voice membership change | [handler](../src/Harness.Server/ChannelDirectory.cs) |
| `GET /api/channel-accounts/{accountId}/directory/users?scopeId=…&query=…&channelId=…` | — | explicit nonblank name prefix1–256 UTF-16 units; optional exact visible channel scope; up to25 actual member profiles with stable native IDs, no enumeration or fabricated ID-to-name lookup | [handler](../src/Harness.Server/ChannelDirectory.cs) |
| `PUT /api/channel-bindings/{bindingId}/allowed-users` | `{ expectedRevision, allowedUsers: [{ nativeUserId, displayName?, enabled }] }` | owner/account/binding-locked ACL-only replacement, max1,000 entries; updates binding revision without touching native routing, title, agent, provider, model or canonical conversation; stale revision409 with no writes | [handler](../src/Harness.Server/ChannelBindingAccessEndpoints.cs) |
| `GET /api/channel-bindings/{bindingId}/voice/participants` | — | no-store owned ready/available Cloak voice binding; `{context:null|{sessionId,scopeId,conversationId,joinedAt,observedAt,participants}}` with current IDs/optional labels/mute/deafen flags only, excluding retained departures and transcripts | [handler](../src/Harness.Server/ChannelBindingAccessEndpoints.cs) |
| `GET /api/channel-bindings` | — | owned exact native-address bindings with text/voice channel mode, voice `requireAgentName` flag, text routing mode, attached agent, canonical/template conversation, coding `projectId`/`projectName` (both null without a project) and `attachDiff`, revision, and allowed native users | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `POST /api/channel-bindings` | `{ accountId, agentId, displayName, conversationKind, channelMode?, requireAgentName?, routingMode?, nativeScopeId?, nativeConversationId, nativeThreadId?, enabled, allowedUsers, providerId?, model?, reasoningEffort?, projectId?, attachDiff? }` | creates one exact binding; `channelMode` defaults to `text`, while `voice` requires one scoped group channel; voice-only `requireAgentName` defaults to false and gates transcribed speech on the attached agent's name; text `single` owns one canonical conversation and `subconversation` uses it as defaults for observed children; an empty allowed-user set starts no agent turns. `projectId` (a ready project of the owner, else `404`/`409`; text only, else `400`) makes a [coding binding](channels.md#coding-bindings): `agentId` stays required, and without a provider selection the conversation takes the project's pinned provider/model (`409` when that provider is disabled). `attachDiff` (default false) needs `projectId`. | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `PUT /api/channel-bindings/{bindingId}` | create body plus `expectedRevision` | revision-checked replacement; omitted `requireAgentName` preserves its existing voice value, changing to text clears it, and explicit true for a text binding is rejected; changing agent/topology retires active child mappings after active-work checks while preserving all conversations. `projectId` is replaced too (omitted or null removes it): changing it starts a fresh canonical conversation (a coding one for a single route) and retires child mappings, keeping earlier conversations and branches; omitted `attachDiff` keeps its value while a project stays set | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `DELETE /api/channel-bindings/{bindingId}` | — | removes external routing and its allowed-user rows while preserving the canonical conversation/transcript | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `POST /api/channel-bindings/{bindingId}/conversation` | `{ requestId, expectedRevision }` | atomically starts a fresh single-binding conversation (for a coding binding a new branch from the project's default branch); per-child bindings use `/new` inside the native child so the target is unambiguous | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `GET /api/channel-bindings/{bindingId}/voice` | — | no-store sanitized account voice membership and roster state; never returns media credentials | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `GET /api/channel-bindings/{bindingId}/voice/context` | — | no-store owned Cloak voice live context as `{ context: snapshot\|null }`; requires enabled authenticated account and enabled available voice binding; roster and chronological speaker-attributed transcripts remain scoped to the exact active room/session; does not start model work or add context to a prompt | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `POST /api/channel-bindings/{bindingId}/voice/join` | — | joins that voice binding unmuted and undeafened, leaving a different active voice room on the same account first | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `POST /api/channel-bindings/{bindingId}/voice/leave` | — | leaves the account's active voice membership; safe when already disconnected | [handler](../src/Harness.Server/ChannelManagementEndpoints.cs) |
| `GET /api/channel-plugins` | — | installed external-channel plugin descriptors `[{ type, displayName, capabilities, configurationFields, capabilityNames }]`; currently includes `cloak`, while Web Chat remains first-party and is not listed | [handler](../src/Harness.Server/Program.cs) |

### Attention and push

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `DELETE /api/conversations/{conversationId}/pending-question/{executionId}` | — | explicitly dismisses the exact owned pending question and any unsent notification retries; `204` or generic `404` | [handler](../src/Harness.Server/UserNotifications.cs) |
| `GET /api/notifications/events` | — | owned global SSE for attention-state refreshes and bounded in-app notification toasts; no provider work | [handler](../src/Harness.Server/UserNotifications.cs) |
| `GET /api/notifications/state` | — | durable owned pending-question attention state | [handler](../src/Harness.Server/UserNotifications.cs) |
| `GET /api/push/configuration` | — | non-secret Web Push availability, VAPID public key, and reminder interval | [handler](../src/Harness.Server/UserNotifications.cs) |
| `POST /api/push/subscriptions` | browser subscription plus preferences | upserts one validated owned browser endpoint; Web Push must be configured | [handler](../src/Harness.Server/UserNotifications.cs) |
| `DELETE /api/push/subscriptions/{subscriptionId}` | — | removes one exact owned browser subscription | [handler](../src/Harness.Server/UserNotifications.cs) |

## Steering an active run

`POST /api/runs/{runId}/steer` adds user input to a queued or running run. The request ID makes it idempotent: an identical retry returns the recorded outcome, the same ID with other content is `409 request_content_conflict`.

| Disposition | When | Client action |
|---|---|---|
| `steered` | Native Codex acknowledged it in the active turn, or a pending request was already delivered at a boundary | Done; it is in the run's input message. |
| `pending` | The provider's tool loop is Harness-owned (llama.cpp, vLLM, TensorFold): the request is durable and Harness delivers it after the current tool group's results are saved, before the next provider call | Done; Harness owns it from here. |
| `next_turn` | A pending request was still undelivered when the run ended (answer, failure, cancellation or restart recovery) and became the conversation's next queued turn | Done; `runId` is that turn. |
| `restart` | The provider has no steering boundary (native Claude Code), native steering was refused, or the run cannot fall back to an ordinary next turn (a scheduled invocation, an isolated occurrence or a delegated child): the run was cancelled | Send the content as the next turn. |

Delivered steering is user-authored input in the same run: it is appended to the run's input message as `[User steering follow-up]` with origin `user_steering` and the request ID as receipt, so replay, compaction, counting and goal/skill evidence treat it as user input. A pending request that the run never reaches becomes the next turn in the same commit that ends the run. Several pending requests become one turn: the first is its message (with its request ID, so sending it as an ordinary turn with that ID resolves the same run) and later ones are appended in order as steering. The run lock orders acceptance, delivery and the end of the run: a request either commits first (and is delivered or promoted) or sees the ended run and gets `409 run_terminal`, for the client to send as a new turn. Requests share the run's 1 MiB input capacity with pending native receipts and reserved wake steering (`409 transcript_limit` beyond it). A request ID already used by a turn of the conversation belongs to that turn: the same content returns `next_turn` with that run, other content is `409 request_content_conflict`.

Consequences worth knowing: the promoted turn is admitted directly, so it precedes internal wakes that are due at that moment (they reach it at its boundaries or follow it); an explicit Stop ends the run but the accepted instruction still becomes the next turn, like a message the composer had queued; and when a channel edit or delete of a running run's source message cancels that run, a pending Web steering request becomes the next turn ahead of the requeued edited message.

Native Claude Code keeps cancel-and-restart: its tools reach Harness through the Harness MCP server inside the CLI's own loop, so Harness has no point between tool results and the next model call at which it could add a user message. Putting user text into an MCP tool result would turn a tool receipt into a user-instruction channel, which tool results must never be.

## SSE and client reconciliation

The conversation stream carries bounded durable snapshots plus process-local assistant/reasoning/tool and usage events. Shared REST/SSE row readers keep the underlying message/run/tool shapes consistent. Snapshot contents include the relevant run/tool/job/compaction/goal state; a client must validate actual current fields rather than assume the historical minimal example is exhaustive.

`liveWindow=true` keeps at most 50 messages/reasoning rows, 100 recent runs plus the active run and referenced session-fallback identities, 100 tool receipts, and a 50-record summary window that can retain the additionally probed active anchor. Message/tool/summary text is budgeted using stored octet lengths before transfer; JSON escaping shares the 16 MiB frame ceiling. Only complete rows can leave a window. Reasoning rows carry `contentBytes` for by-ID loading; tool output follows `includeOutput` and its existing 120-second inline-success policy. The optional `coverage` object reports `messagesComplete`, `reasoningComplete`, `runsComplete`, `toolsComplete`, `compactionsComplete`, and their conjunction `historyComplete`; false never attests absence of historical rows.

After a partial durable window, `conversation-history-invalidated` carries `{conversationId}` even if visible fields were unchanged. The browser coalesces canonical history reads after the window, preserves newer local receipts and terminal phases, and keeps healthy live updates running during repair. A complete window that omits a known ID also requires canonical reconciliation before declaring deletion. Reconnects refresh history, and revealed older summaries retain their paging position. A failed repair is visible and retains previously observed data.

`conversation-interactive-sessions` carries `{conversationId,agentId,interactiveSessions}` when the 15-second session poll observes a change; it contains no transcript. Clients validate session/run ownership and fold this observation into any buffered baseline. Invalid live responses use bounded visible reconnect. Clients without `liveWindow=true` retain their existing DTO; an impossible legacy frame returns 413 before stream opening and asks the user to reload Harness.

Use exact item IDs, run sequence and supported event sequence/reset semantics. Created timestamps may carry sub-millisecond precision and trimmed fractional zeros; lexical string ordering or JavaScript milliseconds alone can misorder close events. A stale REST/SSE job snapshot must not regress a terminal job to running.

A reconnect or buffer gap requires canonical reconciliation. Durable rows, transient text segments, delivered provider output and UI rendering have separate lifetimes. A request cancelled by a selection/scope change must not update the newly selected conversation when its old response arrives.

Interactive-terminal SSE is read-only and uses its own bounded byte cursor; it cannot control the PTY or consume the model’s read cursor. The global notification stream recovers current pending attention separately. Neither is a guaranteed permanent event log.

## Integration safety

Use Settings/plugin descriptors for installed capabilities rather than hardcoding one provider’s fields in Core. Read deletion previews and current revisions before mutation. Required provider/channel mutation `enabled` and settings/channel non-nullable `expectedRevision` fields must be present: omitted fields are not implicit false or revision zero. Explicit false and zero remain valid where their contracts permit them. Stage only authorized bounded attachments and use their IDs at turn admission. Do not treat a command report, cache hit, sent channel receipt or successful health response as proof of a broader task outcome.

Tests belong against the disposable test environment. See [Development](development.md#verification) and the feature guides before automating side-effectful routes.

[Documentation index](README.md) · [Project README](../README.md)

## Goal-delivery metadata

The existing conversation-state response can include `goalLedger.delivery` with `status`, `windowId`, nullable `observedRevision` and `deliveredRevision` decimal strings, nullable `deliveredAt`, `retainedBytes`, `routineUsed`, `unit` (`tokens` or `utf8_bytes`) and `retentionUnknown`. These are delivery observations, not completion or new goal mutation APIs. The canonical goal update still has its own scope/revision/status. Pending/submitted state is not acknowledged delivery; uncertainty does not establish erased native history. No new HTTP route is added.

### Web Search settings

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/web-search/settings` | — | Owner-scoped defaults, configured-key flag, supported locales and actual last-observed status; never returns the key. | [handler](../src/Harness.Server/WebSearchEndpoints.cs) |
| `PUT /api/web-search/settings` | `{ expectedRevision, enabled, safeSearch, country, language, keyAction?, apiKey? }` | Atomic saved settings/key replacement; keep, replace and remove are explicit. Stale revisions conflict; no-store responses. | [handler](../src/Harness.Server/WebSearchEndpoints.cs) |
| `POST /api/web-search/test` | `{ expectedRevision }` | One fixed quota-consuming test of the saved key/defaults, even while agent searches are disabled. No test evidence is cached or published. | [handler](../src/Harness.Server/WebSearchEndpoints.cs) |

### Language packs

Installation-wide packs; see [Language packs](language-packs.md). Pack objects carry `id`, `language`, `version` (offered by this build), `summary`, `fileTypes`, `features {diagnostics, navigation, formatter, linters}`, `requires [{name, path}]`, `downloadBytes`, `components [{id, name, version, licence, licenceUrl, sourceUrl, bytes, sha256}]`, `defaultIgnores`, `notes`, `installed {version, installedAt, current}` or null, `operation {kind, version, startedAt, phase, component, bytesDone, bytesTotal}` or null (phases `queued`, `downloading`, `extracting`, `publishing`, `removing`), and `lastError {message, at}` or null.

| Method and path | Input | Behavior | Source |
|---|---|---|---|
| `GET /api/language-packs` | — | `{ toolsVolume {available, error}, packs [...] }`: every offered pack with its install state and live progress. | [handler](../src/Harness.Server/LanguagePackEndpoints.cs) |
| `POST /api/language-packs/{id}/install` | `{}` (the version is fixed by the build) | `202` with the pack once the operation is admitted; it then runs in the background. `404 unknown_pack`, `409 already_installed` / `operation_in_progress`, `503 tools_volume_unavailable`; any other body is `400`. | [handler](../src/Harness.Server/LanguagePackEndpoints.cs) |
| `DELETE /api/language-packs/{id}` | — | `202` with the pack; uninstall runs in the background. `404 not_installed`, `409 operation_in_progress`. | [handler](../src/Harness.Server/LanguagePackEndpoints.cs) |
| `GET /api/language-packs/runtime` | — | `{ status: "available" \| "unavailable", error, limits {maxSessions, memoryBudgetBytes, idleSeconds}, sessions [{packId, packVersion, root, agentId, state, rssBytes, startedAt, lastUsedAt, restarts, openDocuments, error}] }` from the execution sidecar (5 s bound); an unreachable sidecar is `unavailable`, not an HTTP error. | [handler](../src/Harness.Server/LanguagePackEndpoints.cs) |


Interactive authentication challenges include `flowKind`: `deviceCode` supplies a
nonempty `userCode`; `browserAuthorizationCode` supplies `userCode: null` and uses the
code-submission route. Both include an opaque login ID, HTTPS verification URL,
expiry and bounded polling guidance. DELETE returns `cancelled`, `succeeded` or
`failed` after native settlement; an authoritative expired session returns HTTP 410
with `{ status: "expired", expiresAt }`. Uncertain native cleanup returns 503 and
keeps replacement admission unavailable. Authentication responses use `no-store`.

The browser bounds start/cancel transport waits to 60 seconds as a diagnostic
resource limit. A timed-out request is an unknown outcome, not proof of native
cancellation. Known login receipts remain cancellable. If the server accepted start
but the receipt never reached the browser, the native session's 15-minute lifetime
remains the cleanup backstop.
