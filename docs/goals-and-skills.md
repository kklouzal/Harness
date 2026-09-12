# Goal ledger and learned skills

Goals preserve intended outcomes. Skills preserve useful procedures. They share evidence and retrieval context but are neither the same data model nor a replacement for factual memory.

## Persistent goal state

Goals belong to an execution scope. A stable goal/detail identity survives refinement, reparenting, pause, completion and reopening. **Omission means unchanged**: the observer supplies typed changes, not a whole-ledger replacement. Parent relationships, explicit dependencies, constraint bindings and completion conditions describe independently achievable work without turning each tool call into a goal.

The four goal states are `active`, `paused`, `satisfied`, and `cancelled`; primary focus is separate. A successful command supports the property it actually checked, not arbitrary downstream completion. Assistant promises are not authorization. Pausing/cancelling an ancestor affects unfinished descendants; explicit contradictory updates are rejected. Completion of every child does not prove the parent’s remaining acceptance conditions. Source corrections preserve identities while marking affected support for review.

`goal_ledgers`, `goal_nodes`, `goal_history` and observation records retain canonical state, revisions, source proof, progress and attempts. Semantic revision and consumed-evidence progress are distinct. Empty changes can advance accepted evidence without changing prompt text. Stale/failed attempts cannot overwrite state or claim coverage. Historical state may be imported where identity/provenance is provable; this is not permission to launch inference across all old conversations at every startup. Available new evidence or foreground observation reconciles the applicable scope.

## Observer lifecycle and modes

Each invocation receives bounded persisted goals and new chronological evidence, with exactly one private `submit_goal_delta` function. There is no continuing hidden observer conversation and no ordinary execution tool. `apply`, `need_context` and `capacity_exceeded` are decisions inside that private submission. Core assigns IDs and validates the complete batch, scope, references, graph/state rules, source epoch and concurrent revisions before atomic persistence.

Observation is awaited before initial/deferred requests and at the defined native callback boundaries. Completed assistant output and acknowledged steering can request a coalesced background refresh. A two-second quiet window and ten-second normal arrival bound avoid one refresh per token; explicit tool-argument composition is treated separately. Reasoning is not evidence of tool composition or goal progress. A saved new view does not rewrite an in-flight native context.

Run-owned refreshes settle with the run. Idle catch-up waits for startup recovery and visits eligible dirty scopes without creating user turns. Failed unchanged generations are held; relevant new evidence/configuration can permit another attempt. Durable cursors, not transient notifications, establish coverage.

| Goal rollout | Behavior |
|---|---|
| `disabled` | No observer calls or guidance. |
| `shadow` | Same observation boundaries/cost, no injected goal guidance. |
| `active-canary` | Active for configured owner/conversation UUIDs; shadow elsewhere. |
| `active` | Observation and guidance for all owned conversations. |

Backend rollout defaults to disabled; supplied Compose seeds shadow unless overridden. The observer uses its explicit configured provider, not a chat fallback. One bounded corrective attempt is shared across rejected argument proposals and missing, multiple, or unadvertised tool calls. Feedback identifies schema fields, operation positions, and violated limits without echoing private content. Evidence validation reports all affected operation indices in one bounded response; goal/detail aliases are not event evidence. For historical consolidation, request backing events using need_context with detailRefs/goalRefs, then cite the returned event evidenceRef values. Context queries search saved goal outcomes by case-insensitive substring, not transcripts. Context evidenceRefs accepts source-event UUIDs only; aliases belong in goalRefs/detailRefs. Audit requests identify model versus Harness duplicate-goal recall. Each evidence batch allows two context requests, with outcomes retained in the prompt and audited separately in context_requests. Empty, already-supplied, nonexistent-alias, unavailable-reference and oversized recalls return actionable feedback; repeated identical lookups are not executed again. After two requests the model has a final opportunity to apply supported changes or decline; another context request ends the observation. Source changes, transport/storage failures and cancellation remain terminal. Valid capacity declines, output exhaustion, and provider/transport failures are not retried. Detail text allows up to 768 Unicode characters; other ordinary free-text fields retain their 500-character limit. These field limits are separate from the main-provider-counted ledger token budget. Unavailable/rejected observation records a durable warning and preserves accepted goals while otherwise valid main work follows its warning/hold policy. Cancellation, failed persistence and main-provider failures are not reclassified as harmless observer warnings.

The working projection is bounded independently of stored history. Runtime `goalLedgerMaxTokens` defaults to a 16,384-token target with a 25% spillover ceiling (20,480 by default). Observer proposals are measured by the main provider before saving; excess spillover uses the shared budget of up to two corrective continuations. See [goal context admission](context.md) for the separate observer workspace and ledger budgets. An empty/whitespace-only ledger costs zero without tokenizer calls. Audit attempt IDs are not injected just to make identical state change. The UI shows a stable hierarchy, focus, support-review notices and lazy paginated history; hidden/collapsed history is not deleted.

## Skills: controls and costs

Open **Learned skills** in the agent editor. The owner-wide mode starts **Disabled**; Shadow learns without delivery, and Active learns and supplies methods. Choose the explicit **skill-learning provider** in Settings independently of the goal provider. It must support private function submission, non-streaming completion and exact prompt metrics. There is no goal/chat/curator fallback.

**Mine past conversations** enrolls retained history for the selected agent. Cursors preserve that opt-in boundary across repeated requests/restarts; missing history cannot be recovered. New evidence is considered when idle or after the implemented 32 fully settled model/tool groups; unfinished siblings cannot be skipped as covered. Original background-job observations avoid requiring a status poll solely to obtain evidence.

One background worker performs bounded discovery, distillation and fresh evidence review. It can find up to four independent routines in a window. No-candidate discovery ends after one generation; a simple one-candidate path normally needs discovery, distillation and review. Additional bounded source expansion and transport attempts are explicitly accounted. The learner defers new work while a foreground call uses the same provider authority; foreground never waits for an already-running learner to be preempted.

Each stage reloads source identities/hashes, preserves its cursor/state and uses one of `submit_skill_discovery`, `submit_skill_candidate`, or `submit_skill_review`. Missing/wrong/multiple calls fail explicitly. Metadata reads and lexical comparisons add no generation. Held failures are visible; **Retry held mining** retries eligible failed packets after their cause is addressed rather than automatically repeating unchanged semantic failure forever.

## What learning may publish

A procedure captures the non-obvious method, prerequisites, sequence, applicability, pitfalls and verification that would remove future trial-and-error. It may be narrower than the original goal or useful in unrelated tasks. Several independent routines can come from one episode; none is required to match the goal title.

Preserve source-backed commands and important syntax. Do not save private constants, historical answer keys, unsupported causal claims or generic advice that discards the useful method. Useful setup can have occurred in a failed attempt. Reports and repeated orchestration receipts are not independent successful experiments. The candidate is compared with related existing skills and published as an immutable reviewed revision, retaining stable skill identity for refinements.

Reviews establish **`evidence_reviewed`**, not a new execution/transfer test. Proposed verification steps are not claims that those checks ran. The learner has no shell/browser/external research tools, helper packaging, generalized program synthesis, skill embeddings or model-training capability.

Shadow publication does not silently turn active on a mode change. The current UI explicitly allows **Activate reviewed skill** for the exact current, eligible, unexpired shadow revision after switching to Active; this reuses its recorded review without another model call. Retired/expired/stale revisions cannot use that shortcut.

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
