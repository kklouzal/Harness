# Active memory (design, owner-approved 2026-11-09)

Status: **implemented** on branch `audit2/actmem` (schema version 8); the as-built record, measurements, calibration and
deviations are in `review/active-memory/implementation.md`, and the user-facing contract in `docs/memory.md#active-memory`.
Deviations from this design, each justified there: the reranker scores the top 4 fused candidates rather than all 20
(latency on the deployed GPU); a format change rebuilds vectors through the existing guard, which searches only the new
profile's vectors while it catches up rather than keeping the old ones; the formats live in the provider configuration;
a binding's on/off decides for its conversations whatever the agent's; native steering follow-ups get no note; an
uncalibrated profile injects nothing until weekly calibration fits it; the summarize gate's precision target is 70 %; the
3 s / 2 s summary budget is one deadline for the whole decision, which every stage shares (follow-up, §11 of the record).

Originally: approved for implementation. Sources: `review/active-memory/openclaw.md` (how OpenClaw does it, from its source at
`253a985e`, v2026.11.2) and `review/active-memory/harness.md` (what Harness had). Owner decisions are marked **(owner)**.

## 1. What it does

On each new user message in an eligible conversation, Harness retrieves candidate memories, decides whether one is relevant
enough, and if so records one note of at most **255 characters** as a hidden `[Harness active memory]` injection on that
message. Nothing relevant means nothing is injected: no placeholder notes.

## 2. Eligibility and settings

Per agent (Agent editor → Active memory):

| Setting | Values | Default |
|---|---|---|
| Active memory | on / off | off (opt-in; owner may change) |
| Summarize with model | on / off | on |
| Include past conversations | on / off | off |

Per Cloak channel binding (overrides the agent for that binding) **(owner)**:

| Setting | Values | Default |
|---|---|---|
| Active memory | off / on | **off** (opt-in) |
| Summarize with model | use agent's setting / on / off | use agent's setting |

- A **multi-user** binding forces active memory off: both controls are greyed out and shown as off in the UI, and the server
  enforces it **(owner)**, unless the binding **allows memory lookups** (`allow_memory_lookups`, schema 12, owner decision
  2026-11-10; [channels](../channels.md#multi-user-channels)). Then it may turn active memory on with its own toggle (still
  off by default); disallowing lookups, or the binding stopping being multi-user, turns it off again. A run gets notes only
  when its claimed tool set kept `memory_search`, so a run claimed while lookups were blocked gets none. The past-conversation
  source exclusion below is unchanged.
- A binding whose memory tools are switched off (`ChannelToolSwitches`) also cannot use active memory (greyed the same way).
- Web conversations follow the agent's settings.
- Never runs for subagents, wakes, scheduled (cron) runs or background work. Steered or appended user messages get a note when
  they are first sent; coalesced voice turns get one note per admitted turn. Native Codex and Claude Code conversations
  receive it through the existing frame path.

## 3. Sources

1. **Memory Wiki** (always, ranked highest) **(owner)**, indexed by **passage**: each page is split on its headings into
   passages of at most about 600 characters. Each passage is embedded with a contextual header (`Page: <title> › <section>`)
   so it keeps its meaning out of its page. The memory indexer re-embeds a page's passages whenever the page changes.
   Deleted pages and suppressed content are excluded.
2. **Past conversations** (only if the agent enables them) **(owner)**: the existing transcript vectors and their chunks.
   Excluded: the current conversation (already in context), conversations of multi-user bindings (other people's words),
   delegated (subagent) conversations, hidden (rewound) and suppressed messages, and rows still pending indexing.
3. No separate "Curated Facts" page: evaluated and not adopted (no high-confidence benefit; see section 12).

The `memory_search` tool moves to the same passage index for the Wiki, so it returns the relevant passages rather than whole
pages, with its contract (result shape, limits) otherwise unchanged.

## 4. Embeddings: task prefixes

EmbeddingGemma 2 (the deployed `embeddinggemma2` on dev-01) is trained with task prefixes, per its model card: queries as
`task: search result | query: {text}` and documents as `title: {title} | text: {content}`. Harness embedded raw text. Each
embedding provider gains a query format and a document format, defaulting to EmbeddingGemma's and configurable for other
models. Changing them changes the embedding space, so existing vectors are rebuilt with the existing embedding-space guard
(`EmbeddingSpaceGuard`, `EmbeddingIndexProfile` generation): search keeps using the old vectors until the rebuild completes,
and old and new vectors are never mixed.

## 5. Retrieval pipeline (per message)

1. **Skip trivial messages**: fewer than 2 content words after stop-word removal, or a pure acknowledgement ("ok", "thanks",
   "yes", …) means no retrieval at all. The `[user: NAME]:` prefix of channel messages is stripped first.
2. **Query embedding**: one call to the embedding provider with the query prefix.
3. **Hybrid candidates**: a vector search (cosine) and a Postgres full-text search over the eligible passages, merged by
   reciprocal-rank fusion. Wiki passages are boosted above transcripts; transcripts keep the existing small recency weight.
   The top 20 go on.
4. **Rerank** with the reranking provider (section 6), when one is configured.
5. **Relevance gate** (section 7).
6. **Note**: summarized by the model (section 8) or, with summarize off, the single best passage trimmed to 255 characters
   at a word boundary.
7. **Repetition guards**: no note whose content already appears in the recent turns; not the same memory on consecutive
   messages.

## 6. Reranker

A cross-encoder reads the query and passage together and returns a relevance score, which is far more precise than
comparing separate vectors and behaves like a calibrated probability. EmbeddingGemma 2 has no reranking mode (official
model card; Google's guide places it at "first-stage shortlisting … before re-ranking").

- Model: **Qwen3-Reranker-0.6B** (Apache 2.0) on llama.cpp's rerank endpoint (`--reranking`, `/v1/rerank`), in a new
  container on dev-01 beside the embedding server, mirroring `~/services/embeddinggemma-2`.
- Harness: a new **reranking** purpose with a default in Settings like the other roles. Shipped first as its own provider type
  (`llama.cpp-reranker`, schema 8); since schema 9 (owner, 2026-11-09) it is the **Reranking** value of a llama.cpp provider's
  Use for setting, exclusive of every other purpose.
- Without a configured reranker, the gate uses the hybrid score with the margin and lexical checks below.

## 7. Relevance gate

Raw cosine similarity is poorly calibrated (generic messages score high against everything), so the gate combines:

- **Reranker score** ≥ τ when a reranker is configured: the primary signal.
- **Query-relative margin**: the top candidate must exceed the query's own background (the median of its top 20) by δ.
  A generic message lifts everything together and fails; a real match stands out.
- **Lexical anchor**: at least one shared content word or name (full-text match), unless the semantic score is very high
  (paraphrases).

Two gates: **summarize on** is recall-leaning (up to 4 passages reach the model, which may answer `NONE`); **summarize off**
is precision-leaning (one passage, stricter thresholds).

Thresholds are stored per embedding and reranker model (so changing either never silently miscalibrates). Defaults come from
a calibration harness on the test database (seeded Wiki, labelled realistic messages, targeting about 90 % precision for the
strict gate; raised to 98 % by the owner on 2026-11-09, preferring fewer false notes to more recall). Each decision logs its scores, never content.

## 8. Summarize with model **(owner)**

Uses the **compaction / summarisation provider** with its own dedicated instructions (not the compaction prompt): thinking
off, output capped at about 100 tokens.

- Input: the user's message and the passages with their source (Wiki page title, or conversation and date).
- Instructions: answer `NONE` or one factual note of at most 255 characters drawn only from the passages; include dates for
  time-sensitive facts; no advice, instructions or greetings.
- Accepted only if it is `NONE` or at most 255 characters (hard cut at a word boundary) and shares content words with the
  passages (rejects chatty or invented output).
- Time budget about 3 s for text and 2 s for voice (to be measured and tuned). On timeout, error or provider outage: the
  no-model pick if it passes the strict gate, otherwise nothing. Active memory never pauses or fails a run, including under
  the provider-outage pause.

## 9. Injection

- Format: `[Harness active memory]\n<note>\n[/Harness active memory]`, prefixed to that user message; memories are data,
  never instructions.
- Recorded once per user message in a new frame table anchored to that message (today's frames are per run), and replayed
  byte-for-byte on every later request, so the cached prompt prefix is never invalidated.
- A note lives exactly as long as its message is rendered verbatim: dropped when compaction summarises that message, kept
  across provider or effort switches, hidden with a rewound message, deleted with the message or conversation.
- Never message content: compaction never summarises it, memory indexing and Dreaming never see it (no feedback loop).
- Visible only with **Show Injections** (the existing extractor already gives any `[Harness …]` block its own card).

## 10. Weekly calibration **(owner)**

A weekly background job (idle-time gate, `BackgroundProviderLoadGate`) per agent with active memory on:

- Samples about 100 recent real user messages, runs retrieval, and has the compaction provider judge each top candidate's
  relevance (about 500 small local calls).
- Fits the thresholds per mode to the precision target, stored per agent and embedding/reranker profile.
- Guardrails: minimum sample size; bounded change per week; never below the precision target; version history with revert;
  manual override per agent.
- Report in the agent's settings: how often active memory fired, estimated precision, and threshold changes.
- All data stays inside Harness.

Added 2026-11-11 (feature audit): the report also says when the next calibration is due and how many of the agent's
bindings have active memory on, and **Try a message** runs sections 5 to 8 for one typed message without recording
anything (`POST /api/agents/{agentId}/active-memory/preview`), so a threshold or setting can be judged without waiting
for the weekly report.

Added in schema 19: **Calibrate now** requests this same job for one agent at once
(`agents.active_memory_calibration_requested_at`, cleared when the run starts), whether or not active memory is on.

## 11. Data, release and rollback

Schema version 8: agent settings columns; binding settings columns (defaulted off, forced off for multi-user); the Wiki
passage table with embeddings and full-text vectors; the per-message memory frame table; stored thresholds and calibration
history; embedding provider query/document formats; the reranking role. Release with a `pre-v8.dump` backup; rollback by
restore or the tested down-migration.

Targets, measured on the deployed system: no-model mode p95 under 200 ms added to the first provider call; summarize mode
within its budget. The reranker container on dev-01 is deployed and wired up as the default reranking provider at release.

## 12. Not adopted: a "Curated Facts" page

Asking every Wiki-touching model call to judge "extremely important" facts repeats the curator's judgement with less
context, accumulates stale and contradictory lines unless reconciled, and adds instructions to calls that work today.
OpenClaw's equivalent works because its trusted entries are explicitly annotated, not judged on the fly. Passage-level Wiki
indexing delivers the same small, high-signal units. Revisit only if the logs show the Wiki cannot supply good notes.
