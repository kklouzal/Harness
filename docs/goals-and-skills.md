# Goal ledger and learned skills

Goals preserve intended outcomes. Skills preserve useful procedures. They share evidence and retrieval context but are neither the same data model nor a replacement for factual memory.

## Persistent goal state

Goals belong to an execution scope. A stable goal/detail identity survives refinement, reparenting, pause, completion and reopening. **Omission means unchanged**: the observer supplies typed changes, not a whole-ledger replacement. Parent relationships, explicit dependencies, constraint bindings and completion conditions describe independently achievable work without turning each tool call into a goal.

The four goal states are `active`, `paused`, `satisfied`, and `cancelled`; primary focus is separate. A successful command supports the property it actually checked, not arbitrary downstream completion. Assistant promises are not authorization. Pausing/cancelling an ancestor affects unfinished descendants; explicit contradictory updates are rejected. Completion of every child does not prove the parent’s remaining acceptance conditions. Source corrections preserve identities while marking affected support for review.

`goal_ledgers`, `goal_nodes`, `goal_history` and observation records retain canonical state, revisions, source proof, progress and attempts. Semantic revision and consumed-evidence progress are distinct. Empty changes can advance accepted evidence without changing prompt text. Stale/failed attempts cannot overwrite state or claim coverage. Historical state may be imported where identity/provenance is provable; this is not permission to launch inference across all old conversations at every startup. Available new evidence or foreground observation reconciles the applicable scope.

## Observer lifecycle and modes

Each observation receives bounded persisted goals and new chronological evidence. `submit_goal_delta` is its terminal private submission; `apply`, `need_context` and `capacity_exceeded` remain decisions inside that call. When the current view contains supported progress, the observer can first call the private nonterminal `goal_summarize` helper and receive its result in the same observation. Exactly one advertised private action is accepted per model response, never parallel calls. There is no continuing hidden conversation between observations, no foreground execution tool, and no extra user turn. Only a valid final delta updates the ledger atomically after Core checks scope, references, state, evidence and concurrent revisions.

Observation is awaited before initial/deferred requests and at the defined native callback boundaries. Completed assistant output and acknowledged steering can request a coalesced background refresh. A two-second quiet window and ten-second normal arrival bound avoid one refresh per token; explicit tool-argument composition is treated separately. Reasoning is not evidence of tool composition or goal progress. A saved new view does not itself rewrite in-flight provider context. The separate delivery session coalesces accepted changes and offers them only at the supported boundaries described below.

Run-owned refreshes settle with the run. Idle catch-up waits for startup recovery and visits eligible dirty scopes without creating user turns. Failed unchanged generations are held; relevant new evidence/configuration can permit another attempt. Durable cursors, not transient notifications, establish coverage.

| Goal rollout | Behavior |
|---|---|
| `disabled` | No observer calls or new guidance. Already delivered history is not retroactively erased. |
| `shadow` | Same observation boundaries/cost, no new goal guidance. Fresh shadow contexts receive none; earlier Active-mode history follows its existing lifetime. |
| `active-canary` | Active for configured owner/conversation UUIDs; shadow elsewhere. |
| `active` | Observation and guidance for all owned conversations. |

Backend rollout defaults to disabled; supplied Compose seeds shadow unless overridden. Settings → Runtime can persist Disabled, Shadow or Active across the installation without a restart; until saved, deployment mode and canary selection remain authoritative. Thinking for goal analysis is independently selectable there and defaults off. The observer uses its explicit configured provider, not a chat fallback. The initial terminal submission plus at most two corrective submissions share one bounded allowance across rejected proposals and missing, multiple, or unadvertised calls. Successful helper execution is not a correction; it has a separate bounded request allowance. Feedback identifies schema fields, operation positions, and violated limits without echoing private content. A rejected decision applies none of its operations: the correction must submit the complete still-intended batch against the supplied ledger, retaining still-justified operations rather than assuming the earlier proposal was partially saved. Evidence validation reports all affected operation indices in one bounded response; goal/detail aliases are not event evidence. For historical consolidation, request backing events using need_context with detailRefs/goalRefs, then cite the returned event evidenceRef values. Context queries search saved goal outcomes by case-insensitive substring, not transcripts. Context evidenceRefs accepts source-event UUIDs only; aliases belong in goalRefs/detailRefs. Audit requests identify model versus Harness duplicate-goal recall. Each evidence batch allows two context requests, with outcomes retained in the prompt and audited separately in context_requests. Empty, already-supplied, nonexistent-alias, unavailable-reference and oversized recalls return actionable feedback; repeated identical lookups are not executed again. After two requests the model has a final opportunity to apply supported changes or decline; another context request ends the observation. Source changes, transport/storage failures and cancellation remain terminal. Valid capacity declines, output exhaustion, and provider/transport failures are not retried. Detail text allows up to 768 Unicode characters; other ordinary free-text fields retain their 500-character limit. These field limits are separate from the main-provider-counted ledger token budget. Unavailable/rejected observation records a durable warning and preserves accepted goals while otherwise valid main work follows its warning/hold policy. Cancellation, failed persistence and main-provider failures are not reclassified as harmless observer warnings.

The working projection is bounded independently of stored history. Runtime `goalLedgerMaxTokens` defaults to a 16,384 target with a 25% spillover ceiling (20,480 by default). When the main provider has exact counting, units are the measured token delta of the actual supported guidance carrier. A native-continuation provider without that capability uses an explicitly labeled UTF-8 byte safety ceiling with the same numeric target—not fabricated main-model tokens or the observer/summarizer tokenizer. This conservative fallback may admit less text than a 16,384-token allowance. A nonnative provider missing required exact metrics remains unavailable. Proposals are checked before saving; excess spillover uses the existing two corrective continuations. See [goal context admission](context.md) for the separate observer workspace and ledger budgets. An empty/whitespace-only ledger costs zero without tokenizer calls. Audit attempt IDs are not injected just to make identical state change. The UI shows a stable hierarchy, focus, support-review notices and lazy paginated history; hidden/collapsed history is not deleted.

## Live delivery during a long task

Canonical observation and foreground delivery are separate. One bounded `goal_guidance_contexts` record belongs to an immutable execution scope; it holds the current provider/context identity, retained managed frames, a single pending proposal, and acknowledged state. It is not a second source of task truth, user messages, execution evidence, or skill-learning material.

### Placement and boundaries

A full current snapshot establishes a new input window. Meaningful later changes are deterministic notices against the last acknowledged state: complete changed goal/detail values, selected focus and its restrictions, explicit lifecycle changes and withdrawals. Intermediate unsent revisions are coalesced. A bounded view omitting a goal does not imply cancellation; Core can attach an actual stored satisfied/cancelled transition for a previously delivered goal outside that view.

Deferred providers receive guidance after a complete tool-result group and before another model request. The actual model template is probed for both supported late-system placements. Fallback guidance uses an appropriate user-role input; beside a newly projected user message it is merged into that copy. Canonical user rows and assistant authorship remain unchanged. There is no extra request solely to announce the ledger.

Codex receives initial guidance through ordinary turn input. During an active native turn, the existing `turn/steer` transport targets the expected turn after known completed output/tool work has settled. Queued input, composing tools, incomplete assistant output, a pending terminal question/checkpoint and a `final_answer` phase suppress optional transmission. The human steering lane has priority; readiness is rechecked after short store work and immediately before writing. This cannot undo an already accepted provider step or guarantee control over an unobservable internal reasoning instruction boundary.

Guidance has its own typed Core origin and is never presented as an assistant conclusion, new human authorization, answer to a pending question or proof of success. Rejected/uncertain additive input does not restart or interrupt a healthy turn. Caller cancellation still propagates. A final answer does not gain a follow-up turn simply to receive a pending update.

### Cadence, budgets and failure behavior

| Boundary | Current rule |
|---|---|
| Unchanged semantic state | No delivery and no repeated token count. Observation progress can advance independently. |
| Focus identity, requirement, blocker/dependency, goal lifecycle or evidence-support changes | Eligible at the next safe boundary; bypass routine cooldown but not actual admission or safety limits. |
| Routine progress/focus wording | At least 60 seconds between acknowledged ordinary updates and at most 4,096 cumulative units per context window. |
| Exact-count provider | Routine units are the measured notice delta in a representative actual-role input; the complete request is counted separately before execution. |
| Native without exact counting | Routine units are explicitly UTF-8 bytes. Midturn input additionally needs current provider-reported occupancy plus a byte safety allowance for retained and proposed guidance and the response reserve; unknown telemetry defers. This is conservative admission, not an exact native tokenizer. |
| Hard retention | At most 128 frames, 131,072 UTF-8 bytes per frame and 262,144 retained frame bytes. These are independent safety bounds, not promises every valid ledger will fit every context. |
| Optional preparation/count failure | Bounded preparation and a 60-second repeated-count-failure backoff; no generative retry or forced compaction. |
| Unchanged final-admission rejection | No repeated recount while the same request footprint remains or grows. A meaningful ledger change, released live media, a smaller input, or an existing context replacement can make it eligible again. The footprint is a cheap opportunity check, not an exact token estimate. |
| Unacknowledged provider write | Keep possible occupancy, not a confirmed diff baseline; stop repeated uncertain notices within that invocation. |

A deferred incremental update preserves the earlier runtime-status envelope and its original user/system bytes. Exact admission still counts the retained request and new notice; only initial preparation or an actually adopted context rebuild creates a new runtime-status snapshot. The representative count for a post-tool notice uses a complete call/result group, matching the probed placement rather than assuming a prose-only assistant suffix is equivalent.

Cooldown checks run at real boundaries, not a timer that wakes an idle conversation. A progress allowance does not reset because another observation or native thinking-effort selection occurs. Window resets follow an actual provider/context identity change or adopted Harness context replacement; no ledger update creates a new native thread. A normal retention change can remove a deferred request's old anchor; the next real request then reconciles current state without reviving deleted history or resetting the progress allowance.

Acknowledged delivery retains the complete values previously supplied for goals now outside the bounded view; an unrelated newer delta must not forget those identities while their older guidance remains in context. Core can therefore still look up later canonical terminal transitions. It separately records which goals were in the last acknowledged view, so a reintroduced node receives its complete current section. Explicit withdrawals of older details are retained in that section and in opaque-compaction reconciliation snapshots; an omitted constraint must not remain active merely because a full snapshot replaced a delta. A whole omitted node is still not treated as withdrawn. This bounded, scope-owned bookkeeping is not another canonical ledger or an extra model prompt. Only acknowledgement advances it; a new context starts from its current snapshot, and ordinary absence never invents cancellation. Optional view metadata keeps previously stored delivery records readable.

Each proposed delivery rechecks run, owner, scope, source epoch, semantic goal revision and fully observed evidence. Short conditional versioned writes serialize against epoch invalidation; no model call occurs while holding the scope lock. Pending, submitted, acknowledged and unknown states are distinct. Ordinary generation success or native input acknowledgement can confirm reception, not that the model followed the advice or that the task succeeded. Store failure is not recorded as delivery success. A persisted pending audit alone is not transport acceptance: the session marks a notice eligible for transport only after its final freshness check returns. If that last check fails or throws, later provider output cannot acknowledge the unsent notice. If a receipt write fails after the provider may have received the input, Core retains those bytes without advancing the acknowledged semantic baseline. Preparation and final-admission fallbacks distinguish that retained input from a new, unsubmitted notice; an old immutable request's pending flag cannot by itself authorize erasing acknowledged guidance. Native resumed input still does not replay historical fragments merely because their local receipt is uncertain.

### Compaction and diagnostics

Harness-owned summaries never receive typed full snapshots or incremental goal notices. Filtering occurs before summary generation, regardless of wire role. The original user text, tool results, meaningful media/evidence and explicitly selected progress for private `goal_summarize` remain. Do not remove user text by matching a heading that merely resembles a guidance delimiter.

Before maintenance, estimates include retained guidance. After an actually adopted replacement, one current snapshot is counted and reinserted outside the summary. A no-op or failed maintenance attempt cannot claim the old guidance disappeared. Pending optional progress is excluded from compaction pressure selection and can be dropped for exact final admission; it does not cause its own compaction loop. A cached count is reused for that maintenance base only when the counted projection is identical. In particular, removing optional skills does not also remove pending goal text: a count that still contains the latter cannot be attached to a maintenance input from which both have been omitted. Protected history, live media and required response space still constrain whether anything will fit.

An opaque native `contextCompaction` event invalidates certainty about what remains. It does not prove the provider omitted goals from its summary, permit Core to erase old occupancy accounting, or reset routine quota. A later safe boundary can reconcile a current snapshot within those limits. The UI continues to identify uncertain retention even after an input acknowledgement.

Conversation snapshots expose optional `goalLedger.delivery`: semantic observed/acknowledged revisions as decimal strings, delivery status/time, window identity, retained bytes, routine usage/units and retention uncertainty. The inspector labels waiting, prepared, submitted, delivered and unavailable states; a fresh analyzed ledger is not automatically a delivered ledger. Older clients may omit this metadata. The composer invalidates its estimate on actual retained-context changes rather than every observer attempt. If a delivery record exists but retains zero bytes, it still keys the prospective full ledger, not the empty record's unchanged counters. No-data delivery metadata must not hide a meaningful pending snapshot change.

Rollout defaults are unchanged. After the supported .NET/database/provider tests pass, use `active-canary` for selected conversations and inspect both provider input and delivery receipts before broad Active mode. A successful byte-bound fallback, UI update, stored goal delta or historical test log is not a substitute for that live verification.

Sources: [GoalGuidance.cs](../src/Harness.Server/GoalGuidance.cs), [GoalGuidanceSession.cs](../src/Harness.Server/GoalGuidanceSession.cs), [GoalGuidanceStore.cs](../src/Harness.Server/GoalGuidanceStore.cs), [RunWorker.cs](../src/Harness.Server/RunWorker.cs), [CodexAppServerRuntime.cs](../src/Harness.Server/CodexAppServerRuntime.cs).

## Reference-based progress consolidation

The goal observer selects existing related progress using aliases, not copied text:

```json
{"detailRefs":["d12","d15","d18"]}
```

This is the argument object of **private `goal_summarize`**, not a public agent tool or HTTP route. It is available only in goal observation while eligible current progress exists and its allowance remains. The skill-discovery/candidate/review stages retain their own single submission function; the summarization model receives no tools.

Core resolves 1–16 distinct `dN` aliases from the current supplied view, all belonging to one goal. Retracted progress, unsupported items, arbitrary GUIDs, pending-support goals, other detail kinds and cross-goal groups are rejected without calling a model. Missing historical rows must first be retrieved with the existing `need_context`. Bound constraint references are checked for existence and type. A constraint explicitly retracted in canonical history is not an active restriction: it is excluded from the summary input without erasing its historical binding. An unavailable or incorrectly typed binding still rejects the selection. The resolved group may reference up to 32 original source events. Core obtains available backing evidence at the observation frontier for the observer; missing evidence is not invented, counted as read, or replaced by the summary itself.

The configured **Compaction provider** supplies the wording, using its existing registry fallback and the runtime compaction-thinking preference (off by default). There is no new provider setting. It receives only the selected progress text, contextual goal path and applicable non-progress restrictions. Core keeps revision/hash/UUID bookkeeping out of this prose-compression request. The prompt targets 400–500 Unicode characters and asks for at most 768, retaining uncertainty, pending checks and implementation-versus-verification distinctions.

**Complete summary output is never truncated to meet the field limit.** Core measures Unicode scalar characters, validates the bounded plain-text result, and returns wording, exact count, split/capacity metadata, source aliases, original evidence mappings and remaining helper allowance as a paired tool response to the same observer. The tool does not revise or retract anything.

| Returned length | Goal observer's final action |
|---|---|
| 1–768 Unicode characters | Normally one supported progress detail. |
| 769–1,536 | Organize into two coherent details, each comfortably below 768; keep qualifications with their claims. Raw capacity does not prove a semantically sound split. |
| 1,537–4,096 | Faithfully shorten into at most two entries or preserve the originals. No automatic truncation, recursive summarization or unbounded row expansion. |
| Empty, malformed, incomplete, unpersistable or above the transport-safety bound | Receive bounded failure feedback and preserve the originals. |

The final `submit_goal_delta` revises/adds the necessary progress and retracts only superseded entries in **one validated batch**. Constraints, acceptance criteria, blockers and goal state are not summarized away. The ordinary 768-character validator and measured whole-ledger token budget still apply. New progress that does not involve stored rows may also be expressed as two meaningful details; this feature does not remove field limits or guarantee every model proposal will be valid.

### Limits, failures and accounting

Each admitted evidence batch allows **two helper requests**, counting invalid requests and repeats. A repeated, successfully resolved set of the same rows within that batch reuses its first result regardless of argument order; it still consumes one helper request. Invalid arguments or unavailable preliminary row/context selections are not cached as resolved results: after a successful `need_context`, the remaining helper request can resolve that selection normally. Afterwards only the terminal function is advertised. Cache state is observation-local, not a permanent summary cache. Ordinary context lookups and the existing correction allowance remain separately bounded; all share the existing observation deadline. No worker, background conversation, recursive summary tree or extra retry service is introduced.

Optional source preparation and provider resolution share the helper's allowance of at most half the remaining observation time. Generation receives only the allowance left after preparation and cannot exceed the summary provider's own timeout. A preparation deadline becomes nonterminal unavailable feedback; caller cancellation remains cancellation. Mandatory audit/proof writes use the parent observation deadline because a storage failure or ambiguous commit cannot be hidden as a harmless compression timeout. This reserves time for the final decision against optional work, not a guarantee that storage or the final provider will succeed. Exact prompt admission reserves 2,048 summary output tokens; 64 KiB input, 64 KiB provider-response and 4,096-summary-character bounds contain work. Returned metadata has a separate 128 KiB byte bound covering the worst permitted provenance matrix and JSON Unicode escaping. These are ceilings, not generation targets. The actual returned prompt is counted again before the observer continues, without dropping previously observed evidence to make feedback fit.

Unavailable configuration, ordinary summary-provider failures, timeout, incomplete output or invalid selection returns nonterminal failure feedback when the observation can continue. The originals remain and other independently supported changes can be submitted. Caller cancellation, failed persistence or a changed state/source proof aborts the observation under its existing rules. Failed/oversized final deltas use the established correction policy; neither summarization nor the eventual split permits partial ledger commits.

`conversation_goal_ledger_updates.summary_requests` records at most two helper requests/results, state, selected provider snapshot, known usage and cache status. Only running requests block provider removal; terminal/history entries do not pin a provider indefinitely. Summary usage is recorded separately from goal-model usage, and cached results have no second summary bill. An internally consistent reported usage receipt is retained even when the returned text or function envelope is rejected; malformed usage arithmetic is not recorded as known cost. A lost/cancelled call with no valid receipt remains unknown, not zero. The additive column and bound are installed through normal idempotent database initialization.

Malformed helper arguments receive a valid observation-local call/result pair for the next tokenizer/template. Valid selections are serialized canonically; invalid selections use an explicitly invalid empty-array placeholder plus the original failure feedback, rather than returning malformed JSON to a template that must decode it before the observer can correct it. The placeholder is never submitted as a ledger mutation or treated as a successful helper call.

Private feedback is not stored as ordinary messages, tool executions, skill-learning evidence or independent task success. Existing conversation ownership and deletion apply to the observation audit. No change to public tools, skill delivery, foreground compaction or native continuation is needed for this helper.

## Skills: controls and costs

Open **Learned skills** in the agent editor. The owner-wide mode starts **Disabled**; Shadow learns without delivery, and Active learns and supplies methods. Choose the explicit **skill-learning provider** in Settings independently of the goal provider. It must support private function submission, non-streaming completion and exact prompt metrics. There is no goal/chat/curator fallback.

**Mine past conversations** enrolls retained history for the selected agent. Cursors preserve that opt-in boundary across repeated requests/restarts; missing history cannot be recovered. New evidence is considered when idle or after the implemented 32 fully settled model/tool groups; unfinished siblings cannot be skipped as covered. Original background-job observations avoid requiring a status poll solely to obtain evidence.

One background worker performs bounded discovery, distillation and fresh evidence review. It can find up to four independent routines in a window. No-candidate discovery ends after one generation; a simple one-candidate path normally needs discovery, distillation and review. Additional bounded source expansion and transport attempts are explicitly accounted. The learner defers new work while a foreground call uses the same provider authority; foreground never waits for an already-running learner to be preempted.

Each stage reloads source identities/hashes, preserves its cursor/state and uses one of `submit_skill_discovery`, `submit_skill_candidate`, or `submit_skill_review`. Missing/wrong/multiple calls fail explicitly. Metadata reads and lexical comparisons add no generation. Held failures are visible; **Retry held mining** retries eligible failed packets after their cause is addressed rather than automatically repeating unchanged semantic failure forever.

## What learning may publish

A procedure captures the non-obvious method, prerequisites, sequence, applicability, pitfalls and verification that would remove future trial-and-error. It may be narrower than the original goal or useful in unrelated tasks. Several independent routines can come from one episode; none is required to match the goal title.

Preserve source-backed commands and important syntax. Do not save private constants, historical answer keys, unsupported causal claims or generic advice that discards the useful method. Useful setup can have occurred in a failed attempt. Reports and repeated orchestration receipts are not independent successful experiments. The candidate is compared with related existing skills and published as an immutable reviewed revision, retaining stable skill identity for refinements.

Reviews establish **`evidence_reviewed`**, not a new execution/transfer test. Proposed verification steps are not claims that those checks ran. The learner has no shell/browser/external research tools, helper packaging, generalized program synthesis, skill embeddings or model-training capability.

The owner-wide dynamic-skills mode is available in Settings → Runtime and the agent’s Learned skills panel, and saves immediately. Shadow publication does not silently turn active on a mode change. The current UI explicitly allows **Activate reviewed skill** for the exact current, eligible, unexpired shadow revision after switching to Active; this reuses its recorded review without another model call. Retired/expired/stale revisions cannot use that shortcut.

## Delivery and lookup

Lexical retrieval returns at most three procedures, with no generative ranking or embedding call. **Automatic selection currently runs at ordinary run start and actual context rebuilds.** This documentation does not claim continuous mid-run goal-triggered reselection or a new native advisory transport that the source does not implement.

Typed guidance is anchored to the user input and mapped at the provider boundary; its order and immutable revisions persist. New-selection failure preserves already loaded guidance, while failure to load required retained guidance prevents a false complete prompt. The selection deadline is two seconds. The current query retains task terms and bounded current-goal context instead of allowing a long initial request to consume every character.

Automatic guidance has a 24 KiB window limit and at most 12 retained references. Where exact counting exists, cumulative new guidance is additionally bounded by the smaller of 4,096 tokens or 8% of context capacity while preserving completion headroom. Retained inactive text still occupies context. No skill event forces interruption, steering, compaction or a new native thread.

```json
{"query":"The operation, tool or format, and the current obstacle"}
```

`skill_lookup({})` uses current task context; an explicit query is at most 1,024 Unicode scalar values. Results contain whole procedures and immutable IDs/revisions within 32 KiB. Exact already-present deferred bodies may produce metadata-only `already_available`; summaries and opaque native history cannot prove presence. Successful lookup and qualifying usage commit together. Disabled, unavailable, no-match and budget failures are different outcomes.

Skills stay out of canonical user history, memory maintenance, goal evidence and Harness-owned summary inputs. At existing adopted compaction, stale managed bodies can be removed and needed methods remain verbatim. Native internal summarization is not made controllable by this local policy.

## Retention and withdrawal

Qualifying foreground use renews a stable skill’s inactivity clock. A successful explicit lookup qualifies, including a proven already-present result. Current-task selection that was actually delivered can qualify; browsing, background comparison, repeated accounting, incidental history carry-forward and compaction reinsertion do not. Current-need submissions are protected during their owning active invocation, with bounded cleanup on acceptance/failure/settlement/recovery.

Unused active, shadow and retired skills are purged after the implemented 120-day inactivity interval in the existing storage sweep. Obsolete revisions, terminal receipts and learning snapshots have bounded cleanup. Reviewed generic procedures can outlive routine source expiry; unavailable original evidence is not fabricated. Explicit privacy deletion or material source correction has stronger withdrawal rules regardless of recent use.

**Retire** prevents future retrieval while preserving already delivered bytes until normal context replacement. **Delete** removes stored revisions/references, redacts recorded lookup bodies and cancels runs retaining affected guidance under the existing privacy path. Neither operation erases data already processed by an external provider. A source correction invalidates affected procedure support and continuation; acknowledged new input is distinct from rewriting its old evidence.

The present anti-resurrection policy uses source-proof tombstones and can suppress all unchanged candidates with the same retired proof set. It remains a conservative implementation limitation, not proof that each possible method is independently retired. New supporting evidence permits reevaluation. Identical-body publication also does not imply a separate automatic evidence-merging subsystem.

## Implementation reference

[`PersistentGoalLedger.cs`](../src/Harness.Server/PersistentGoalLedger.cs); [`PersistentGoalStore.cs`](../src/Harness.Server/PersistentGoalStore.cs); [`GoalLedgerObserver.cs`](../src/Harness.Server/GoalLedgerObserver.cs); [`GoalLedgerTokenBudget.cs`](../src/Harness.Server/GoalLedgerTokenBudget.cs); [`SkillContextSession.cs`](../src/Harness.Server/SkillContextSession.cs); [`SkillLearningStore.cs`](../src/Harness.Server/SkillLearningStore.cs); [`SkillLearningWorker.cs`](../src/Harness.Server/SkillLearningWorker.cs); [`SkillStore.cs`](../src/Harness.Server/SkillStore.cs).

[Documentation index](README.md) · [Project README](../README.md)

Goal validation corrections continue within the same observation and timeout, retaining earlier feedback and the evidence snapshot. The initial submission plus at most two corrective submissions share a single budget across submission and proposal errors; context lookups retain their separate bound. Prose length failures include structured field, actual/maximum character counts and a conservative rewrite target. Progress aims for 400–500 characters while the hard detail limit remains 768. Rejected proposals remain atomic and audited (at most three); exhaustion preserves pending evidence and surfaces the failure.
