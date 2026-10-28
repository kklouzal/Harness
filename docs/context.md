# Context, token accounting and compaction

## Distinguish the measurements

| Measurement | Meaning |
|---|---|
| Stored context estimate | Scope-selected durable history plus the eligible goal/retained-skill projection and the runtime-status and project-instruction frames retained in the current window. It excludes the next run's own new frames and is not live native-provider occupancy. |
| Candidate estimate | Current context with the draft included. Its difference includes template-boundary effects, not just draft text tokens. |
| Provider-reported occupancy | The last current-context measurement actually reported by that provider. It may be unavailable for opaque native history. |
| Cumulative usage | Work billed/reported across responses; not current occupied context. |
| Cache reads/writes | Provider-reported reuse/activity; cached input still occupies context. |
| Native byte pressure | Explicitly labeled UTF-8 projected-history pressure when no exact tokenizer is available. It is not a token estimate. |
| Transport byte pressure | Explicitly labeled UTF-8 size of a deferred request against the conversation text bound. It is a transmission safety net, not a token estimate; exact token usage governs automatic maintenance. |

The UI does not clamp an oversized stored-history percentage to hide overflow. It distinguishes raw remaining capacity from configured completion headroom. Its token metrics and local elapsed timer are not fabricated prefill/generation measurements. Invalid or unavailable measurements remain explicitly unavailable.

Scope/history/summary reads share a coherent database snapshot, which ends before remote tokenization. Exact candidate and admission requests use the actual provider template/options. The final model request includes all required live input, goal/skill guidance and completion allowance; a preliminary estimate is not permission to exceed that limit.

The browser labels a completed count as a stored-context snapshot. Exact comparisons of observed message/attachment/tool content, summary/goal state and selected provider/model/reasoning/system-prompt/settings invalidate old results immediately; an identical durable SSE snapshot does not start another count. Pending responses retain their captured source and draft identity. This is not an instantaneous server revision: private retained-skill delivery, another tab's unobserved changes and independently changed provider runtime metadata are not all represented by browser state. Refreshing obtains another snapshot; admission still measures the actual request.

## `context_status`

`context_status({})` returns current supported context information. Use it when the task needs that information, not on every tool call. Native Codex uses its latest provider report where available, including its applicable automatic-compaction threshold; Harness does not substitute cumulative tokens or a guessed capacity.

For providers that support the status block, Harness adds `[Harness context status]` once per run (again only after that run adopts a context replacement), at that run's durable input message. Verified late-system support permits a system carrier immediately before that input; otherwise the block prefixes it. The probe is cached by relevant provider identity. The optional block is omitted if its overhead would break actual admission.

The block is recorded as a runtime-status frame (never as message content) before the request is sent, and every later rebuild renders it unchanged at its run's input: tool iterations, non-compacting checkpoints, restarts and later runs keep the exact prefix the provider already processed. Frames belong to the retained-skill window (active compaction, provider configuration and reasoning effort). Adopting a compaction or switching provider/model/effort retires them, so they are never summarized and compaction savings honestly include their removal. A run that cannot record its frame (lost execution authority) sends no status. The pinned native Codex path does not receive the block.

Live provider load (TensorFold's server statistics) is never added to the block: the block is persisted and replayed unchanged, so a load reading would be stale at once and gives the model nothing to act on. Operators see it in the System status menu instead.

A compact execution-capacity line in that block reports visible cgroup CPU, memory and PID ceilings from the sidecar. They are shared ceilings, not free resources or a safe concurrency count. The bounded local read is cached for up to 30 seconds and uses a one-second fetch deadline; unsupported/unreadable values remain unknown. It creates no model call.

## Project instructions

Harness delivers the user's project instructions from the agent workspace to every run, including subagent children (they share the workspace) and isolated Cron occurrences. In each directory the instruction file is `AGENTS.md`; `CLAUDE.md` is read only when no `AGENTS.md` entry exists there. An `AGENTS.md` that exists but cannot be delivered (a symlink, a directory, invalid UTF-8, a NUL character, a read failure) does not fall back to `CLAUDE.md`. Reads use the file tools' confinement: beneath the workspace root, no symlinks, regular files only. The root is a parameter of [`ProjectInstructions.cs`](../src/Harness.Server/ProjectInstructions.cs), so a later project worktree can replace the agent workspace.

**Root file.** At run admission Harness reads the workspace root's file and records a typed frame at the run's durable input, before the first request. The frame uses the runtime-status frame window, anchor and retirement rules (above) and always prefixes the user carrier, inside any status. Its header names the source and its authority: the user's project instructions, below the agent's system prompt and Harness rules. The frame is never message content, so it is not copied into history and Harness summarizers never receive it.

- One baseline per context window, replayed unchanged by every later rebuild, tool iteration and run.
- A later run whose file now reads differently records an *update* frame at its own input carrying the new content in full; earlier frames stay as sent. A removed file records a short update saying the earlier instructions no longer apply. An unchanged file records nothing.
- The change key is what would be delivered (bounded text, omitted byte count, diagnostic or absence), so edits past the bound are not a change.
- A changed file is noticed at the next run, or after a context replacement within the run, not between tool iterations of a running request.
- Adopting a compaction or switching provider/model/effort starts a new window: that run records a fresh baseline at its retained input and the old frames retire. Restarted and resumed work reuses the recorded frame.
- An unreadable or invalid file produces a short `[Harness project instructions unavailable]` frame naming the reason, never silence.
- Instructions do not change the system prompt, so continuation fingerprints and the cached prefix are unaffected by edits to the file.

**Nested files.** When `file_read`, `file_edit`, `file_create` or `file_list` succeeds on a path below a subdirectory with its own instruction file (searching from that directory, or the listed directory itself, up to but excluding the root), the result gains a `project_instructions` object: a note on authority and a `files` array of `path`, `applies_to`, `content` (or `error`), `omitted_bytes` when cut and `changed` when it replaces an earlier delivery. The touched file itself is not repeated. Directories that are not the user's project are skipped together with everything below them: any `.git` or `node_modules` directory, any other repository (a directory with its own `.git` file or directory, such as a submodule or nested clone), and any directory the workspace's `.gitignore` files ignore (same supported subset as `file_search`, evaluated from the root down, with the same 256 KiB per file and 4 MiB total bounds), so a vendored package's `AGENTS.md` is never delivered as the user's instructions. An instruction file hidden by a read deny rule is not delivered either. Delivery is recorded per scope and directory against that tool result: the file is due again only when that result no longer renders verbatim (a tool-pair summary replaced it or a compaction covered it) or the file reads differently. Results retained after compaction keep their delivery. A removed nested file is not announced.

**Bounds.** Each file delivers at most 32 KiB of UTF-8 text (32,768 bytes), cut at a code-point boundary, and a stripped byte-order mark is not text. The bound carries a substantial engineering policy whole (about 8–11k tokens at the measured 3–4 bytes per token) while keeping a pathological file from consuming the context. Truncation is explicit: the frame states the omitted byte count and points to `file_read`. Nested text appended to one tool result is also bounded to 32 KiB; files beyond it wait for a later touch.

**Native providers.** Native Codex receives the frame in its user input: in the history of a new thread and in the single input of a resumed one, while the update path keeps the thread. Codex's own working-directory `AGENTS.md` discovery is disabled (`project_doc_max_bytes = 0`) so the content arrives once, with these update semantics. Native Claude Code receives the same user input; its own discovery stays disabled (`--setting-sources=` and an explicit system prompt). Nested results reach both through their Harness tool callbacks. Provider-internal opaque compaction can drop earlier user input that Harness cannot observe; a thread created before this release may also hold Codex's earlier copy of the file once.

**Coding notices.** A coding conversation's mode notice, files-only rewind notes and (on a fork's first turn) where the fork started are a third frame kind (`coding_frames`) at the same anchor and window, recorded after the instruction frame so it wraps it; reload folds the frames in recording order. Plan mode is therefore announced again in every new window (after each compaction). See [Coding projects](coding.md#plan-mode).

## Automatic maintenance

Default maintenance consideration begins at 70% of measured context capacity, with a protected recent suffix of 32,768 tokens capped at 25% of live capacity. These are consideration/protection settings, not the model’s maximum or a guarantee that a summary can be produced.

For deferred providers, maintenance is considered before the initial request and between completed model/tool iterations, including a long active run. It preserves the current task, pending calls, linked sibling results, newest iteration and recent suffix. The recent suffix is normally chosen in whole runs; a completed run that would carry it past that 25% cap, or one that begins the remaining history when whole runs leave nothing eligible, is divided at its model/tool iterations like a long active run, so its earlier iterations stay compactable. Planning uses bounded atom costs and measured suffixes before assembling an oversized full request. The final admission count remains authoritative.

Tool-pair summaries retain paired calls/results and linked assistant text. They use a short output allowance and are saved only when their measured projection offers sufficient savings. Whole-conversation compaction maintains archive and recent slots before the remaining verbatim suffix. Older summaries enter the archive; the newly selected prefix produces the recent slot. Both must succeed and pass source/projection checks before the new cutoff is committed.

History loaders (run context, context estimate, conversation and tool-pair maintenance) read the metadata of every visible row, so grouping, validation and the cut are computed over the whole history, but read the payload (content, arguments, results, reasoning references) only for rows that can follow the active compaction's cutoff. A row is left without payload only when its group provably starts strictly before the cutoff group (`CompactedHistoryPayload`); the projection refuses to return such a row. Load cost therefore follows the retained window, not the compacted prefix. The bound is stored once per active compaction (`conversation_compaction_payload_floors`, kept by a trigger on `execution_scopes.active_compaction_id` and backfilled at startup); a compaction without a stored row has the same bound computed at load.

Fragment planning is not an additive exact-token accounting contract. Native-template-valid measurement windows contain the smallest eligible retained real user query; TensorFold excludes user-shaped tool-response wrappers that its Qwen template does not treat as a query. Marginal window weights guide bounded prefix selection only. Complete original, candidate and receipt-bearing request measurements remain authoritative for admission and acceptance, with unchanged headroom and protected suffix constraints. Missing valid anchors or rejected native measurements fail explicitly, without invented user input or a synthetic zero count.

Maintenance failures before summary creation are retained per execution scope/kind and shown in Chat, with phase/provider, bounded diagnostic and repeated-failure count. Resolution is version-checked so a concurrent newer failure cannot be cleared. Publication also verifies the full counted context, relevant provider/settings and exact tool-source snapshot: steering or changed evidence invalidates the candidate, leaving the prior authoritative projection intact. Successful publication is not relabeled failed because an auxiliary diagnostic read/write later fails.

Malformed/non-object historical tool arguments use the same explicit, provenance-
preserving replay projection as live correction and generation. Paired measurement
windows include the original argument evidence; call-weight windows keep their
deliberately empty result. Expanded replay content counts against the existing UTF-8
limits. Published pair summaries use derived summary arguments, never resurrecting
retired raw arguments. Original database receipts are unchanged.

Conversation output allowance derives from the configured UTF-16 character targets, including the 15% character spill margin and minimum allocation. It is not a claim that one character equals one token. Requests are admitted against the summarizer’s actual capacity, splitting bounded inputs where necessary. Incomplete output or a completed summary above its spill ceiling fails; no material tail is silently clipped and partial summary chunks do not replace history. Existing source history and the previous active projection remain intact on failure. Optional thinking follows runtime `compactionEnableThinking` (off by default), with matching counting/generation options. Foreground maintenance counts the immutable run's selected reasoning mode, including its null/default mode; idle ordinary maintenance counts the current conversation selection. Only the defined explicit transient rejections receive their bounded retry.

Native Codex may perform its own internal reduction. Harness does not interrupt arbitrary native callbacks on a usage signal: that signal does not prove all siblings settled or media was consumed. Opaque provider-internal summaries and retention are not fully controllable by Harness.

## `context_compact`

```json
{"hint":"Preserve the migration identifier, unresolved failure and required next verification."}
```

The hint is optional; `{}` is valid. An empty, whitespace-only or `null` hint carries no priority and is treated as omitted; the result's `note` says so. A supplied hint must be at most 1,024 Unicode scalar values. It can prioritize supported details but adds no new fact, permission, memory entry or guarantee of verbatim preservation.

Request compaction as the final tool in a provider segment. Earlier accepted work must settle at the existing safe boundary. The explicit request bypasses the automatic trigger, not integrity checks: current inputs, pending work, newest iteration and the protected suffix still constrain eligibility. Native continuation uses its established acknowledgement/drain transition before adopting rebuilt context. It is not a general task-reexecution system.

Outcomes distinguish `compacted`, `not_needed`, `no_eligible_history`, `deferred`, and `failed`. A queued/deferred request is not completed compaction. Unchanged successful no-op evaluation is reused at the same boundary; a different hint alone does not force another identical planning/generation pass. New completed work can make reevaluation appropriate. Failures leave the previous authoritative projection intact.

The Chat action for an idle ordinary conversation admits manual compaction through a hosted owner before expensive preparation. At most **four** distinct owner/conversation operations are admitted, with no waiting queue; a duplicate receives HTTP 409 and occupied/stopping capacity receives HTTP 503 before another preparation starts. HTTP 202 acknowledges process-local admission, not completion or a durable restart queue. The usual idle/source/provider/settings checks still govern publication. Shutdown cancels and joins every admitted operation; a failed required interruption/failure write is observed as a hosting fault, not ordinary cancellation or a silently released slot. Four is a bounded admission contract, not a measured safe provider-throughput claim.

Before/after usage uses the same canonical projection and units. A receipt is a description of committed historical state, not current free space; its overhead is included in acceptance where required. Tool results are not rerun when history is reassembled. A normal native terminal after an established, fully drained checkpoint can win the interrupt race; a terminal response with no such proof is not a successful compaction acknowledgement.

## Goals, skills and summary input

The goal ledger is bounded current-task guidance; it is not copied into canonical user history. Meaningful user constraints and actual task outcomes remain source evidence even when projection changes.

Goal analysis follows runtime `goalLedgerEnableThinking` (off by default) and uses its provider's context capacity with response headroom, within Harness's normal transport bounds. Ordinary evidence batches stay small; required ledger state and requested historical support can use more space. Looking up a goal/detail alias also retrieves its available supporting evidence within the observation's scope and chronological frontier.

Retracted progress is hidden from ordinary observer prompts. Satisfied and cancelled goals are compact outcome records in both the observer view and the main-agent projection (see [closed-goal retention](goals-and-skills.md#closed-goal-retention)), so completed work does not accumulate against the ledger budget. An explicit historical detail or goal lookup can reveal those details and their available support for the current observation only; it does not reactivate the detail or persist the expanded prompt view.

`goalLedgerMaxTokens` is a target, with a 25% spillover ceiling (16,384/20,480 by default). Above the target, the observer prioritizes consolidating superseded progress while preserving obligations and uncertainty. Before an observer update is saved, the main provider counts the candidate ledger's actual supported typed carrier when exact counting exists. Native continuation without exact counting uses the explicitly labeled UTF-8 byte safety policy described in [live delivery](goals-and-skills.md#live-delivery-during-a-long-task); it does not claim a tokenizer result. A candidate above spillover gets the shared budget of up to two corrective continuations. An unmeasurable candidate or unsuccessful correction leaves the previous ledger and pending evidence intact; no partial JSON or silent truncation is applied. Counting occurs outside database locks, followed by source/revision validation. The response token allowance is separate from this ledger-size budget.

During a deferred run, appending a goal notice does not rewrite the original runtime-status system/user envelope. The status remains a dated snapshot; whole-request admission, including the appended guidance and any retained media, is still current. An adopted context replacement creates the new status snapshot. Safe automatic maintenance can occur at completed tool-group or turn boundaries; the current task, pending work and recent suffix remain protected, rather than making the entire multi-hour run categorically uncompactable.

Full goal snapshots and incremental goal notices have typed provenance. Actual admission and before-compaction accounting include retained frames; after an adopted replacement, one current snapshot is included outside the summaries. Pending optional notices do not force compaction. Native opaque compaction is only a retention-uncertainty event, not proof of goal-free summarization or reclaimed space.

**Harness-owned summarizers do not receive identified skill bodies or managed goal-guidance frames.** Filtering happens before generation, including replacing procedural lookup bodies with metadata-only paired receipts. It is not a prompt telling the summarizer to ignore a manual. Results, user requirements, diagnostics and independently authored task content must not be discarded merely because they resemble procedural text.

Skills are additive. Existing delivered text can remain until an ordinary context replacement is adopted; a goal change does not force compaction, steering or a new native thread. At an adopted Harness compaction, stale managed fragments can be omitted and needed skills remain verbatim outside summaries. A skipped/failed compaction cannot claim bytes were removed. Opaque provider-internal reduction cannot be certified skill-free solely from a notification.

## Media and preservation limits

`media_view` delivers typed live visual input; persisted JSON receipts are not the pixels. Visual transport, native occupancy and normal text accounting have distinct bounds. Existing safe-boundary logic must preserve pending live media without substituting a caption or rereading a mutable file. See [Media](media.md).

Summaries are lossy. These tools do not add an unlimited original-history reader, extend raw-payload retention or guarantee every old identifier remains available. Preserve critical facts through concise task evidence and appropriate hints, verify outputs, and re-read actual sources when available rather than repeatedly compacting to lower a percentage.

## Transport bounds and diagnostics

A deferred provider's conversation transcript is limited to **8 MiB** of aggregate UTF-8 text; its serialized chat and exact prompt-measurement requests to **32 MiB**; and a visual request to 60 MiB, which adds the unchanged 28 MiB encoded-media allowance. These limits are sized for the largest supported window, 1,048,576 tokens. The text limit can bind before that window only above 8 bytes per token. Measured Qwen-family transcripts used about 2–4.3 bytes per token, and no single sampled file exceeded 6.6. Native continuation keeps its 1 MiB transcript limit, matching its single history-injection message. Private/auxiliary inputs (summary chunks, goal observation, memory curation, run steering) keep their 1 MiB text and 4 MiB request limits. The text scope excludes framing/tool-argument structures accounted by their own checks.

The byte limit is a transport safety net, not the compaction policy. With exact token metrics, automatic maintenance compares measured tokens with the provider window, using the trigger percentage and response headroom. Before counting, a `utf8_bytes` measurement against the 8 MiB limit applies the same percentage, so history is reduced before it can no longer be sent. A compaction started this way is measured and recorded in UTF-8 bytes against that 8 MiB maximum. Native storage pressure keeps its 1 MiB maximum. Whole-context measurement accepts larger responses (32 MiB) so maintenance can choose a smaller admissible prefix. A multi-MiB prefix is summarized in fragments that each fit the summarizer's own 1 MiB source and token limits. Summary admission and final generation enforce their separate limits. Protected input that exceeds capacity fails explicitly rather than being silently cut. Prefill of a near-full 1,048,576-token request, or of the fragments summarizing it, is correspondingly slow.

Actual errors remain bounded and content-safe. Snapshot changes, token-count failures and invalid structured responses are separate diagnostics. A successful metadata endpoint is not proof of exact-count support, and a stored deployment log is not an execution of this source’s tests.

## Rewind

A files-and-conversation rewind (a coding conversation's checkpoint rewind; creation, refusal while work runs, file restore and redo belong to the projects module) is pending until the next turn is admitted, so redo stays possible until then. Admission — web, Cloak, channel and command turns all use `ConversationTurnAdmissionService.AdmitInTransactionAsync` — makes it final in the turn's own transaction, under the conversation row lock that rewind creation and redo also take:

- Runs after the target in its execution scope are hidden whole (`runs.transcript_hidden_by`), later run-less messages individually (`messages.transcript_hidden_by`). A target rewound to a tool-group boundary keeps only its prefix (`runs.visible_through_sequence`): its messages, tool rows and reasoning with a greater `run_sequence` are hidden. A point that splits a tool group, lies inside an earlier rewind's hidden part, targets a hidden or active run is a broken invariant and fails the admission.
- The active compaction rolls back along `parent_compaction_id` to the newest succeeded one whose cutoff is still visible (none if no such one); a rolled-back context reset no longer bounds goal evidence. The native continuation is cleared, so the next native turn starts a fresh thread from the whole visible transcript.
- As for a context reset, the goal ledger is deleted and `evidence_epoch` advances (a later observation never re-imports a recorded ledger update observed in a hidden or partly hidden turn), which also stales in-flight goal and skill-learning work. `autonomous_epoch` advances as for Stop: pending timers, job-completion and subagent-report wakes and running subagents of the scope lose their authority — including those of still-visible turns. The admitted turn carries the new epoch.
- Skill deliveries anchored in hidden rows are dropped so the same guidance can be delivered again.

While a rewind is pending, wake turns and scheduled (cron) occurrences of the conversation are held (they would continue the rewound timeline on restored files; a held occurrence runs once the rewind is applied or redone); a due held wake does not make the next user turn wait. A context reset is refused until the rewind is applied or redone. A conversation compaction records its pending row under the conversation lock only if the evidence epoch it loaded is still current, so a rewind applied while it measured refuses it before any summarizer sees the hidden source (and once pending, admission waits for it). Answering a question asked in a hidden turn is refused as stale; applying the rewind also removes such pending questions and their notifications, whichever execution scope's turn applied it.

Hidden rows are never deleted. One predicate (`TranscriptVisibility`) excludes them from every model-facing reader before compaction projection: the run's provider context, context estimates and exact counts, conversation and tool-pair compaction, goal observation, skill learning, memory dreaming (including pages paginated before the rewind: applying the rewind invalidates an unfinished dream page with a hidden member whole, like a content change, discarding its uncurated candidates before the curator can apply them; a chunk already in flight fails its currency check and is not recorded; its visible members are paged again), message recall (`memory_search`, `memory_get`), and the model's `subagent_status` and job lists. The UI and REST/SSE readers return them flagged `rewound` and Chat collapses them. What a rewind does not retract: memory, Wiki pages, curated dream candidates, dream pages that finished all review stages, and skills already derived from hidden turns (explicit, owner-visible state; message index rows stay but are not recalled), messages already delivered to Cloak or other channels, and effects of tools outside the restored files.

### Edit and resend

`POST /api/conversations/{id}/edit-turn` (the web's **Edit** on a user message) returns the conversation to just before one of its turns and sends the edited text as the new turn, in one transaction under the conversation row lock: if the admission is refused, nothing is rewound. The rewind hides the edited turn itself along with everything after it (`PendingConversationRewind.HidesTarget`: the target run is hidden whole, no visible-through point is allowed), so later run-less messages created after that turn's message are hidden too and a compaction cut at or after it rolls back. The admission applies it exactly where it applies a pending rewind, with the same effects listed above. The edited turn must be a settled, visible user turn of the ordinary context. The request is refused while the conversation has an active or queued turn, a running or process-unsettled background command or an unsettled subagent, and while a compaction is pending. The edited text carries no attachments.

A [combined voice turn](channels.md#voice-turn-coalescing) hides the voice turn it supersedes with the same mechanism (`PendingConversationRewind.Supersede`), applied by its own admission. That rewind is narrower: its target must be the conversation's latest run, must not have run a tool with side effects and must not be followed by a context reset (a reset is never undone by a supersede; the next utterance is then its own turn after the reset), and only that run is hidden. Later run-less messages stay visible, the goal ledger is kept (the evidence epoch still advances, as at a context reset) and the autonomous epoch is not advanced, so earlier turns' wakes and background jobs survive. A compaction cut inside the hidden run still rolls back, the native continuation is cleared, and skill deliveries and pending questions of the hidden run are dropped. Each supersede is recorded in `channel_voice_supersedes`.

- **Coding conversations** restore files first ([Coding projects](coding.md#checkpoints-turn-commits-and-rewinds)), record a files-and-conversation rewind that hides the turn, and let the admission apply it.
- **Other conversations** have no files to restore and no redo window. Their transcript-only rewind is passed to the admission directly and recorded as applied in `conversation_rewinds` (target, applying run). That row is what `transcript_hidden_by` names.

A retried request (same `requestId`) returns the turn it already admitted without rewinding again.

In Chat, **Edit** appears on each visible turn-opening user message while the conversation is idle (no active or queued turn, no pending compaction, no queued messages). It puts the message text into the composer. A banner then says what sending hides, that a coding conversation's files are restored, and that the original attachments are not sent again. **Rewind & send** submits the edit, and **Cancel edit** restores the previous draft.

### Side questions

`/btw` ([Commands](commands.md#side-questions)) sends the projection the context estimate measures, the next turn's request with the question as its input, and stores nothing in the transcript.

## Implementation reference

[`TranscriptVisibility.cs`](../src/Harness.Server/TranscriptVisibility.cs); [`ConversationTurnEdit.cs`](../src/Harness.Server/ConversationTurnEdit.cs); [`ConversationContextService.cs`](../src/Harness.Server/ConversationContextService.cs); [`SideQuestions.cs`](../src/Harness.Server/SideQuestions.cs); [`ConversationCompactionMaintenance.cs`](../src/Harness.Server/ConversationCompactionMaintenance.cs); [`ToolPairCompactionMaintenance.cs`](../src/Harness.Server/ToolPairCompactionMaintenance.cs); [`ProviderCompactionService.cs`](../src/Harness.Server/ProviderCompactionService.cs); [`ContextTools.cs`](../src/Harness.Server/ContextTools.cs); [`RuntimeContextStatus.cs`](../src/Harness.Server/RuntimeContextStatus.cs); [`RuntimeStatusFrames.cs`](../src/Harness.Server/RuntimeStatusFrames.cs); [`ProjectInstructions.cs`](../src/Harness.Server/ProjectInstructions.cs).

[Documentation index](README.md) · [Project README](../README.md)

## Browsing long conversations

The chat window initially renders history from the most recent completed summarization boundary through the latest output. Scrolling upward to the top, or choosing **Load older history**, reveals one earlier summary section while keeping the current message in place. Pending and failed summarizations do not shorten the visible history. Conversations with no completed boundaries retain all available history.

Returning to the bottom releases the older rendered sections again. An unanswered question stays mounted until resolved so an unsent answer is preserved. New summaries advance the window while following live output; browsing older messages pins the current section until returning to the bottom. Switching conversations resets the window. Older summary records are fetched in bounded pages when needed, including conversations with more than 50 summaries; errors leave the current section visible and can be retried.

This is a presentation window: it does not delete stored messages or change model context. Message data still loads through the existing history endpoints for actions and live reconciliation; the window reduces mounted components, markdown rendering, and page layout work.

Current-boundary labels follow live activity information rather than delayed history responses. When a bounded live snapshot cannot establish an older summary’s current activity, the history labels its status unavailable instead of asserting it is current or inactive.
