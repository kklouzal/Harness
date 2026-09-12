# Memory, Wiki and attachment indexing

## Explicit memory tools

The model-facing contract uses neutral `memory:<uuid>` references, content and actual edit receipts; it does not expose database tiers or provider/index internals. Every operation is scoped by the server-derived owner and agent.

| Tool | Behavior |
|---|---|
| `memory_search` | Bounded relevant recall; default four results, maximum twelve. |
| `memory_get` | Resolve a known current/legacy reference into the neutral result or explicit missing/suppressed receipt state. |
| `memory_edit` | Queue `remember`, `revise` or `forget` with 1–32,768 trimmed Unicode scalar values. |
| `memory_list` | Recent bounded entries, snippets and curation status without another model call. |

An explicit remember is durably saved and immediately eligible for lexical recall and direct retrieval. Bounded ranking does not guarantee inclusion in every search; use the acknowledged ID to verify that save. Revisions and forgetting require asynchronous curation, so a queued acknowledgement is not a completed mutation.

The current lexical path ranks Wiki pages and eligible explicit remembers in one database snapshot rather than letting a separate first tier always crowd out fresh requests. Message recall combines configured semantic indexing with lexical and recency signals and diversity bounds. Exact duplicates and suppressed content are excluded. Completed write receipts can remain readable while their original content is no longer eligible for recall; `curated` means reconciliation completed, not that the request was retained verbatim.

## Curation

One worker resolves the memory-curator default, falling back to compaction and then chat. It claims lease-safe ordered batches per owner/agent, retrieves relevant allowed pages/sources, and asks for bounded changes. Replacement/deletion of existing pages and suppression of recall records use only supplied version-matched identities. A new page uses a create-only upsert with both existing identity fields null; Core checks path collisions. Upserts supply the complete replacement page and must retain unaffected valid knowledge. Page changes, suppression and queue completion commit together.

Opposite actions remain ordered; deduplication does not turn remember and forget into the same request. Pending/failed status is observable. The worker waits 15 minutes after completing its sweep; this is not a guaranteed end-to-end curation deadline. Provider availability, other maintenance and retries also affect when work completes.

Forgetting changes future recall eligibility, not the source conversation transcript. Suppression remains effective if indexing finishes later. A direct receipt lookup does not resurrect suppressed text.

## Message and attachment indexing

Only eligible durable user/assistant messages are embedded; reasoning, tool records and compaction summaries are excluded. Source hashes plus provider/model/dimension/index-version metadata identify stale vectors. PostgreSQL’s `vector` extension must already be available through privileged deployment setup, not application-role self-installation.

Messages with attachments share one semantic source projection. Safe text MIME types contribute a bounded **strict UTF-8** prefix. Binary formats contribute filename, media kind/type, size and integrity metadata; Core does not infer image content, transcribe audio or perform OCR merely to index an attachment. A partial prefix is labeled and is not proof of complete file contents. Edits/deletions and projection-version changes can invalidate derived rows without changing neutral source identity unnecessarily.

The actual extraction allowlist lives in the shared SQL expression, not a second C# mirror. Attachment metadata in a model prompt is also distinct from opening the file or supplying its pixels. See [Media](media.md).

## Dreaming

Dreaming derives candidate durable knowledge from conversation-scoped original user input and successful assistant output. It is not the procedural skill miner. Complete pages can be eligible while a conversation remains active; the final partial tail waits **168 elapsed idle hours**. Relevant source/attachment changes restart the idle clock before eligibility is frozen.

A run freezes page membership and cutoff. Three fixed reviews cover stable facts/preferences/relationships, then decisions/commitments/lessons after 24 hours, then corrections/contradictions/omissions after another 24 hours. Exact input admission uses at most 66% of remaining context after the fixed prompt and 16,384-token completion reserve. Source fragments and per-stage cursors survive restart; new evidence waits for a later frozen run rather than being spliced into an accepted proof.

Generated memory candidates remain hidden until ordinary curation accepts them; direct user memory requests keep their separate immediate semantics. The existing drain has no arbitrary successful-call ceiling, so a large eligible corpus can consume meaningful provider work. Bounded failures and cooldowns are not a promise of zero maintenance cost.

## Conservative Wiki consolidation

A separate deletion-only workstream uses frozen Wiki revisions. It removes exact duplicates deterministically and uses bounded neighborhood comparisons for supported redundancy, retaining ambiguous, contradictory, complementary or changed information. Oversized pages require complete excerpt coverage before deletion. Page revisions and progress are rechecked atomically.

The daily allowance adapts from six to at most 24 provider calls per agent, with a separate 2,048-page cap for database-only routing/deduplication work. The eight strongest candidates enter a comparison; exact admission uses a 4,096-token completion reserve. Changed pages lead; unchanged pages rotate through a longer assurance pass. Pending curation and processing Dream work take priority under the existing overdue-work rules. Optional semantic neighborhood routing here belongs to factual Wiki maintenance—**not** skill retrieval.

## Retention and forgetting

The 120-day storage floor is eligibility, not universal automatic deletion. Canonical transcripts, attached database bytes and Wiki pages remain until the applicable explicit owning-resource deletion. A delivered workspace copy is ordinary agent file data; deleting its conversation does not silently remove a path still used by the agent.

Unattached staged uploads, eligible old channel caches, retired payloads and proven-cold reconstructible vectors have their own conditions. Cold-vector retirement requires completed source reviews/curation and a later completed consolidation proof; it retains source identity and can schedule replacement indexing if that proof becomes stale. Failed/unresolved work is not treated as successfully consolidated merely because it is old.

Storage maintenance handles up to 100 items per class every six hours, with a five-minute failed-class retry. Autovacuum, database backups and PVC snapshots remain operator responsibilities. Skills use a separate usage-renewed inactivity clock, described in [Goals and skills](goals-and-skills.md#retention-and-withdrawal).

## Read-only Wiki interface

The agent’s Wiki view lists/searches/renders scoped normalized Markdown pages and manually refreshable maintenance status. It is not another mutation API: edits flow through memory requests and curation. Route/page changes clear stale UI state. Search uses the backend’s 200-Unicode-scalar query bound without splitting supplementary characters. Provider failures and skipped work remain visible instead of claiming all knowledge is current.

## Implementation reference

[`MemoryTools.cs`](../src/Harness.Server/MemoryTools.cs); [`MemoryMaintenanceStore.cs`](../src/Harness.Server/MemoryMaintenanceStore.cs); [`MemoryCuratorWorker.cs`](../src/Harness.Server/MemoryCuratorWorker.cs); [`MemoryWikiEndpoints.cs`](../src/Harness.Server/MemoryWikiEndpoints.cs); [`AttachmentIndexProjection.cs`](../src/Harness.Server/AttachmentIndexProjection.cs); [`AttachmentSql.cs`](../src/Harness.Server/AttachmentSql.cs); [`StorageGovernance.cs`](../src/Harness.Server/StorageGovernance.cs).

[Documentation index](README.md) · [Project README](../README.md)
