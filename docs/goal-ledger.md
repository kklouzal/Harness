# Goal ledger

When observation is enabled, Harness maintains persistent, evidence-backed goals and a bounded working view for the main model. This covers planning, exploration, coding, deferred work, and changes of intent. Casual conversation need not create a goal. The observer reads recorded evidence and proposes typed changes; it cannot answer the user or execute work. Its only tool is the private `submit_goal_delta` function, requested by named function choice for each observation and also required by the system prompt. No separate hidden observer conversation accumulates.

Canonical goals are not replaced by each model response. An omitted goal or detail stays unchanged. Stable identities preserve an outcome through refinement, deferral, reopening, and changes in its parent. The working view is selective context, not a lossless transcript or a claim that the observer understood every fact correctly. Newer user instructions remain authoritative.

## Scope and durable state

Each conversation has an ordinary execution scope. An isolated scheduled occurrence has its own scope, retained by its authorized continuation runs. A later isolated occurrence receives a different scope. Goal evidence, canonical state, working projections, provider continuation, and compaction state use this identity rather than inferring isolation from the latest run. Continuous jobs use ordinary conversation semantics. Legacy history whose occurrence cannot be established is marked unknown rather than mixed into a known scope.

PostgreSQL holds three distinct kinds of state:

- `goal_ledgers` owns the scope's focus, semantic revision, alias allocation, observation cursor, evidence epoch, progress revision, and dirty/observed generations.
- `goal_nodes` owns persistent goals and their details; `goal_history` retains changed node revisions and the observation responsible for them.
- `conversation_goal_ledger_updates` records observation attempts, validated operations, bounded rejected proposals and validation reasons, projection snapshots, source proof, provider/configuration identity, usage, and failures.

A successful observation commits node changes, history, projection, and coverage together. An empty operation list can acknowledge evidence without changing canonical goal revisions or the main-model text. Semantic state and observation progress therefore have separate revisions. A failed, cancelled, or stale attempt does not move the accepted cursor or replace canonical state. A repeated completion of an already successful attempt returns its saved result.

Legacy flat ledgers remain readable. Before serving requests, initialization imports available prior state once into persistent identities for ordinary and known isolated scopes with user evidence, including idle conversations and uninitialized ledger rows. It batches local scope reads and performs no provider calls; imported scopes remain eligible for background catch-up. A first successful initialization clears an earlier initialization failure hold so the imported scope can enter catch-up. Already initialized identities and failure holds are never reset by restart. A prior cursor establishes coverage only when its scope, evidence epoch, and source content hash still match. Missing trustworthy coverage requires replay instead of assuming that older evidence was consumed. Audit history remains available after provider removal; a configured default or pending observation still participates in provider-removal checks.

## Goal semantics

The observer uses compact scope-local aliases (`g1`, `d2`) instead of inventing UUIDs. Harness assigns durable IDs and monotonically allocated aliases. Schema version 4 accepts `apply`, `need_context`, or `capacity_exceeded`. These are arguments to one atomic submission, not separate independently committed tool actions. Adding, revising, moving, changing state and binding constraints remain distinct operation types. Harness validates the entire batch before allocating and persisting canonical state; missing, wrong or multiple submissions fail closed. An `apply` contains up to 64 typed operations, including adding or revising goals and details, changing state or focus, moving goals, and changing explicit constraint bindings. Each operation requires supplied evidence references and a reason. Empty `operations` means no semantic change.

Goals have an outcome and one of four states:

- `active`: the intent remains pursued; it need not be executing now.
- `paused`: deferred intent remains recorded.
- `satisfied`: completion is supported by evidence.
- `cancelled`: intent was abandoned or an invalid inference corrected.

Focus changes and run cancellation do not automatically cancel goals. Assistant plans and promises are not new user authorization or proof of completion. Tool success supports the operation actually checked, not arbitrary downstream claims. Partial event fragments, absent logs, and media filenames do not establish overall or visual success. The observer is instructed to distinguish typed internal lifecycle notices from user intent and to require both adoption and consumed content before treating a document as user requirements.

Typed details carry constraints, acceptance checks, progress, blockers, questions, or dependencies. Parent relationships form a bounded acyclic hierarchy. Children inherit ancestor constraints; moving a child preserves restrictions through explicit bindings unless a justified release removes them. Pausing or cancelling a parent propagates to unfinished descendants, while an explicitly contradictory child state rejects the update. A parent cannot be satisfied while descendants remain unfinished. Completing children does not automatically complete their parent. Dependency relationships are validated against the available goal graph, including cycles among goals newly asserted complete. Retracted constraints cannot gain new bindings, but existing bindings can be released. Retracted dependency details retain their history without pulling unused historical targets into the bounded working view.

True source edits invalidate evidence support and stale cached projections while preserving goal identities. Review status is distinct from goal state: changed support is not automatic cancellation or completion. Clearing pending goal support requires both outcome/authorization and lifecycle reassertion in the same delta; affected details require their own review. A newly asserted satisfied goal also requires supported, satisfied explicit prerequisites. New interpretation must still pass source, scope, epoch, and revision checks before committing. These checks enforce structure and consistency; they cannot prove a model's interpretation of arbitrary text.

## Observation and catch-up

Before the first main-provider request, Harness observes durable evidence before context maintenance can replace it with summaries. Before each subsequent deferred model request, Harness awaits observation of the complete tool group and any delivered boundary input. Native dynamic callbacks await observation before releasing ordinary tool results, including malformed-call receipts. Completed assistant messages and accepted steering can still request a coalesced background refresh while the provider is in flight; the next supported boundary remains a mandatory freshness check. The existing run-owned worker uses one pending flag: a two-second quiet window combines nearby events, with a ten-second bound for ordinary continuous arrivals. Explicit tool-composition activity suspends that window until arguments finish arriving. Native composition coverage depends on provider events; reasoning and arbitrary token traffic do not imply tool composition. Reasoning never enters goal observation.

Completed native assistant output is persisted before being removed from its provider buffer. New saved projections enter the main model only at actual request/checkpoint boundaries; an in-flight native request is not rewritten. Waiting at its tool callback does not itself inject a new projection; native context updates use existing checkpoints or subsequent turns, without rebuilding a thread after every tool. A terminal refresh incorporates the saved answer or durable failure, and its failure does not change the main run's outcome. Run-owned workers are cancelled and joined before terminal success is persisted. Finished one-shot conversations close observation admission once existing continuation safeguards permit cleanup; deletion waits for already-admitted attempts to settle, without requiring dirty or held generations to succeed. Their terminal history is not analyzed anew immediately before deletion.

Durable catch-up also operates without an active run. Message and tool evidence advances a scope's dirty generation. After database initialization and run/job recovery, the pending observer visits eligible dirty scopes whose conversations have no queued or running run. It makes one bounded observation at a time and rotates scopes rather than creating a second durable request queue. Successful partial batches remain eligible. A rejected foreground or background attempt records failure and holds its unchanged generation atomically, without marking evidence observed. Cancellation and stale epoch/progress/generation snapshots cannot hold newer work. An unchanged provider/configuration or interpretation failure is suppressed for that generation; new evidence or relevant configuration changes can make another attempt; repeating foreground observation alone does not bypass a hold. Provider names and display ordering do not retry held observations. Transient storage outages remain retryable with bounded backoff rather than holding the evidence generation. Unchanged message or tool writes do not schedule another observation. Restart recovery and durable cursors provide catch-up; transient notifications are not coverage proof.

Within the supported single Harness runtime, observations for one conversation are serialized, and unused lock entries are released. A refresh with no new evidence makes no generation call. An observation already in flight is not cancelled merely because another event arrives.

Each request carries the bounded canonical working view plus earliest unprocessed user/assistant messages and terminal tool evidence. Attachment metadata is included rather than attachment bytes. Owner and execution scope constrain evidence and requested history. A timestamp/kind/ID cursor and Unicode-character offset record progress. Oversized events resume chronologically from their remaining text; a full batch does not skip to the newest suffix.

Evidence writers and snapshots coordinate through conversation locks. Snapshot timestamp fencing prevents a late commit from falling behind the observation frontier. Tool execution timestamps keep their original meaning; separate metadata orders observation. Source fingerprints and the evidence epoch reject stale results after edits. Append-only steering and completion notices make their updated canonical contents eligible for observation without treating every append as a wholesale source correction.

Compacted tool payloads remain subject to the existing 120-day minimum raw-payload retirement policy. Partial tool observation requires its representation to remain stable until the remaining fragment is consumed. This is a coverage safeguard, not indefinite raw-history retention. Already retired payloads are represented by retained summaries and available metadata, not reconstructed original output.

## Bounds and provider cost

The observer working set includes unfinished goals, selected recent terminal goals, and required ancestors, constraints, and dependency targets. Explicit historical references or a focused query can expand it. A request that cannot resolve required relationships or fit the admitted bounds fails explicitly; it does not truncate canonical goals or replace them with a generic warning.

Current independent bounds include:

- up to 128 goals in the working projection, with a 48 KiB UTF-8 serialized projection limit;
- up to 1,024 working validation entities, counting goals, details, and constraint bindings, and a hierarchy depth limit of 12;
- up to 128 chronological evidence events per candidate batch, read in fragments of at most 16,384 Unicode characters;
- a 64 KiB observer input budget and a separate 64 KiB complete provider-response limit;
- up to 4,096 completion tokens, reduced to available provider capacity after configured context headroom; and
- at most eight generation calls in one wake-up, sharing one configured timeout and metadata lookup, including bounded context-expansion calls.

Canonical history is independent of the working projection; the 48 KiB limit does not delete historical goals. Legacy flat ledgers retain their old 4 KiB/32-goal decoding contract only for compatibility. They are not the new observer output format.

The request uses temperature zero, explicit thinking, prompt-cache preference, and the private `submit_goal_delta` function. Harness validates the submitted arguments. Only the explicit goal-ledger provider is used; there is no chat-provider fallback or automatic provider retry. Exact token admission uses that provider's context maximum and the user's configured headroom. Prompt fitting reduces evidence before generation, preserving required instructions and goal context.

`need_context` can request omitted goal/detail aliases, supplied evidence identities, or a focused historical query. At most two expansions are allowed for a batch, and each additional generation counts against the same eight-call limit. A request yielding no additional available information fails instead of spinning. Expansion remains scoped and bounded; it does not grant arbitrary tool access. If a later batch fails, earlier committed batches remain available and remaining evidence stays pending. Generated reasoning is neither injected nor saved as goal content.

## Main-model context and UI

Successful active state is prepended once to the active user message in a transient Harness envelope, preserving its conversation-derived authority. It is never written into `messages` or duplicated through the tool loop. Exact context admission and compaction pressure include this envelope. Audit-attempt numbers are not included in the rendered prompt, so acknowledging unchanged state does not needlessly alter its text.

The working projection renders compact goal/detail aliases, parent links, dependency targets, and bound constraints. Stable UUIDs remain available to the UI without consuming main-model prompt space. Chat shows a collapsible goal hierarchy, focus, a separate support-review notice, and the newest observation's status, provider/model, source anchor, and error. A saved projection is not a claim that every subsequent event was observed.

Chat lazily loads paginated goal history when expanded, retains a bounded navigation stack, and cancels stale page requests on scope changes or closure. A page can omit a goal's parent or constraint/dependency target and says so; compact references and inherited support uncertainty remain visible across pages. History availability does not pretend to be an exact omitted-goal count. Historical revision/evidence access is read-only through the API; the current UI's history list is not a full revision-diff editor.

The owned APIs are:

- `GET /api/conversations/{id}/goals?runId=&after=&state=&limit=`: current persistent nodes in the selected scope, with opaque pagination; `limit` is 1–50.
- `GET /api/conversations/{id}/goals/{goalId}/history?runId=&after=&limit=`: saved revisions and source references for an owned goal; `limit` is 1–50.
- `GET /api/goal-ledger/status`: non-secret rollout/provider status for the current owner.

List cursors bind to their scope; revision cursors also bind to the goal. Changing the selected occurrence cannot silently continue another scope's page. Revision numbers and cursor positions use lossless string representations at the API boundary where needed.

## Rollout and failures

`GoalLedger__Mode` accepts:

- `disabled`: no observer provider calls, projection injection, or goal-based admission blocking;
- `shadow`: the same observation barriers and boundary failure behavior as active mode, without main-model goal injection;
- `active-canary`: active behavior for UUIDs listed in `GoalLedger__CanaryOwnerIds` or `GoalLedger__CanaryConversationIds`, shadow elsewhere; and
- `active`: active behavior for every conversation.

Evidence generations and scope identity are durable database bookkeeping, even when observation is disabled. Enabling observation can catch up from available evidence.

Settings selects an explicit owner-default provider. Eligible enabled provider records must support prompt metrics, non-streaming completion, and private function submission. A complete startup import uses `GoalLedger__ProviderType`, `GoalLedger__BaseUrl`, `GoalLedger__Model`, and `GoalLedger__RequestTimeoutSeconds` without overwriting later registry choices.

In active and shadow behavior, initial, tool-boundary and explicit checkpoint admission still await goal analysis. Unavailable configuration, timeout, invalid operations or insufficient goal context fail the goal observation, not the main turn. Newly prepared main-model context omits an unavailable goal projection; canonical goals remain saved for inspection. The first goal failure in a run is retained in `runs.goal_ledger_error`, exposed in run responses and conversation snapshots, and shown as a visible transcript warning even if later goal analysis succeeds. A request already in flight retains its admitted snapshot. Terminal refresh failure likewise cannot change the completed main outcome. Caller cancellation and failures in main-provider execution or required primary storage still propagate. Failed attempts never claim that their evidence was incorporated.

Contract and integration tests check structural invariants, ownership, scope separation, coverage, budgets, and failure handling. They do not establish the observer model's semantic accuracy over every long conversation. Representative transcript review remains necessary; shadow mode alone cannot demonstrate an effect on the main model because it does not inject guidance.

Private submission uses the same function contract during exact prompt counting and generation, including its name, description and parameter schema. It adds no acknowledgment inference and is never exposed to the main agent. Provider eligibility requires `functionSubmission`, text completion and prompt metrics; ordinary structured JSON output alone is insufficient. Bounded submission errors retain any valid reported usage.

Provider-specific parsers may not enforce named choice or argument schemas. Harness rejects missing or malformed submissions rather than treating prose as a goal update; a compatible request interface does not prove semantic model reliability.

For detail relationships, an explicit `relatedGoalRef:null` means no linked goal and is legal for any detail kind. Only dependencies may name a nonnull related goal. On detail revision, omitting the field preserves the old relationship; explicit null clears it.

Failure holds are rechecked at serialized observation admission, before provider metadata, prompt counting, generation, or a new attempt. Repeating a boundary observation in active or shadow mode against unchanged held evidence omits goal guidance and retains a visible run warning without making another provider call or failing main work. Background observation selected before foreground work arrives defers without holding the evidence. New evidence or a goal-provider configuration change permits fresh admission through the existing generation mechanism.

A deterministic proposal validation error permits at most one correction call per observation, using the same evidence and ledger snapshot plus the rejected proposal and exact validation reason. Original prompt prefixes are retained for caching. Correction must fit the existing input bound, configured context headroom, response allowance and request deadline; evidence is never resized to make a correction fit. Failed and corrected proposals are revalidated against current transaction preconditions. Both rejected envelopes remain audit data, never applied operations or main-model guidance. First-pass success adds no calls. Provider protocol errors, output-limit failures, timeouts and stale snapshots do not trigger proposal correction. Known usage includes correction calls; missing usage remains unknown. An unsuccessful correction preserves the normal unchanged-input failure hold.
