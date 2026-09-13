# Memory, Wiki and attachment indexing

## Explicit memory tools

The model-facing contract uses neutral `memory:<uuid>` references, content and actual edit receipts; it does not expose database tiers or provider/index internals. Every operation is scoped by the server-derived owner and agent. The owner-wide Skill Library shares procedures, not these factual pages, requests, evidence or workspaces.

| Tool | Behavior |
|---|---|
| `memory_search` | Bounded relevant recall; default four results, maximum twelve. |
| `memory_get` | Resolve a known current/legacy reference into the neutral result or explicit missing/suppressed receipt state. |
| `memory_edit` | Queue `remember`, `revise` or `forget` with 1–32,768 trimmed Unicode scalar values. |
| `memory_list` | Recent bounded entries, snippets and curation status without another model call. |

An explicit remember is durably saved and immediately eligible for lexical recall and direct retrieval. Bounded ranking does not guarantee inclusion in every search; use the acknowledged ID to verify that save. Revisions and forgetting require asynchronous curation, so a queued acknowledgement is not a completed mutation.

The current lexical path ranks Wiki pages and eligible explicit remembers in one database snapshot rather than letting a separate first tier always crowd out fresh requests. Message recall combines configured semantic indexing with lexical and recency signals and diversity bounds. Exact duplicates and suppressed content are excluded. The joint lexical query gives identical Wiki/explicit-recall bodies one result slot before applying the limit; separate stored identities and curator page evidence remain intact. This is exact text deduplication, not semantic merging or a guarantee of completeness. Completed write receipts can remain readable while their original content is no longer eligible for recall; `curated` means reconciliation completed, not that the request was retained verbatim.

## Curation

One worker resolves the memory-curator default, falling back to compaction and then chat. It claims lease-safe ordered batches per owner/agent, retrieves relevant allowed pages/sources, and asks for bounded changes. Replacement/deletion of existing pages and suppression of recall records use only supplied version-matched identities. A new page uses a create-only upsert with both existing identity fields null; Core checks path collisions. Upserts supply the complete replacement page and must retain unaffected valid knowledge. Page changes, suppression and queue completion commit together. Before any write, Core rechecks **all** supplied existing page identities/versions and exact supplied recall content, including context that was only read rather than directly changed. Stale context rejects the whole proposed batch without creating a derived page, suppressing newer content or marking the queued edits complete. Source locks and short transactions are acquired only after inference; no database lock is held over a model call.

Opposite actions remain ordered; deduplication does not turn remember and forget into the same request. A delayed or still-owned earlier explicit edit cannot be skipped to run a later one in that agent. Claims serialize only briefly on the agent row, recheck the current ready prefix and revoke expired ownership before starting another batch; other ready agents remain eligible. Within an admitted mixed batch, explicit requests still have final authority over dreamed material. Pending/failed status is observable. The worker waits 15 minutes after completing its sweep; this is not a guaranteed end-to-end curation deadline. Provider availability, other maintenance and retries also affect when work completes.

Forgetting changes future recall eligibility, not the source conversation transcript. Suppression remains effective if indexing finishes later. A direct receipt lookup does not resurrect suppressed text.

## Message and attachment indexing

Only eligible durable user/assistant messages are embedded; reasoning, tool records and compaction summaries are excluded. Source hashes plus provider/model/dimension/index-version metadata identify stale vectors. PostgreSQL’s `vector` extension must already be available through privileged deployment setup, not application-role self-installation.

Messages with attachments share one semantic source projection. Safe text MIME types contribute a bounded **strict UTF-8** prefix. Binary formats contribute filename, media kind/type, size and integrity metadata; Core does not infer image content, transcribe audio or perform OCR merely to index an attachment. A partial prefix is labeled and is not proof of complete file contents. Edits/deletions and projection-version changes can invalidate derived rows without changing neutral source identity unnecessarily.

After embedding, publication locks and rechecks the index-job lease in a short transaction. A superseded worker cannot publish using an older visibility snapshot or delete the new worker’s lease. Existing source/hash/provider checks remain separate. Failure diagnostics are made persistence-safe without rewriting source facts; an invalid character in a provider error must not strand index, curation or maintenance ownership.

The actual extraction allowlist lives in the shared SQL expression, not a second C# mirror. Attachment metadata in a model prompt is also distinct from opening the file or supplying its pixels. See [Media](media.md).

## Dreaming

Dreaming derives candidate durable knowledge from conversation-scoped original input and successful assistant output. Core supplies `origin` separately from the model-facing `role`: initial delegated tasks, scheduled prompts and internal continuation turns are not newly authored human requests. Child assistant output remains a report, not independent corroboration or a user correction. A dreamed `revise` or `forget` must include supplied direct-human evidence; orchestration-role user messages alone cannot authorize those actions. Nonhuman content may still supply genuinely durable context for a `remember` under the normal review policy. Current and frozen-page readers retain that provenance through subsequent stages; no prior curated page or receipt is silently rewritten or remapped. It is not the procedural skill miner. Complete pages can be eligible while a conversation remains active; the final partial tail waits **168 elapsed idle hours**. Relevant source/attachment changes restart the idle clock before eligibility is frozen.

A run freezes page membership and cutoff. Three fixed reviews cover stable facts/preferences/relationships, then decisions/commitments/lessons after 24 hours, then corrections/contradictions/omissions after another 24 hours. Exact input admission uses at most 66% of remaining context after the fixed prompt and 16,384-token completion reserve. Source fragments and per-stage cursors survive restart; new evidence waits for a later frozen run rather than being spliced into an accepted proof.

Curator and Dream/consolidation JSON is checked for decoded NUL and malformed Unicode in keys and values before returning mutations. Invalid model-authored facts are rejected, not silently repaired or truncated; ordinary accents, supplementary characters, newlines and literal escape text remain valid.

Generated memory candidates remain hidden until ordinary curation accepts them; direct user memory requests keep their separate immediate semantics. The existing drain has no arbitrary successful-call ceiling, so a large eligible corpus can consume meaningful provider work. Bounded failures and cooldowns are not a promise of zero maintenance cost.

## Conservative Wiki consolidation

A separate deletion-only workstream uses frozen Wiki revisions. It removes exact duplicates deterministically and uses bounded neighborhood comparisons for supported redundancy, retaining ambiguous, contradictory, complementary or changed information. Oversized pages require complete excerpt coverage before deletion. Page revisions and progress are rechecked atomically.

The daily allowance adapts from six to at most 24 provider calls per agent, with a separate 2,048-page cap for database-only routing/deduplication work. The eight strongest candidates enter a comparison; exact admission uses a 4,096-token completion reserve. Changed pages lead; unchanged pages rotate through a longer assurance pass. Pending curation and processing Dream work take priority under the existing overdue-work rules. Optional semantic neighborhood routing here belongs to factual Wiki maintenance—**not** skill retrieval.

## Retention and forgetting

The 120-day storage floor is eligibility, not universal automatic deletion. Canonical transcripts, attached database bytes and Wiki pages remain until the applicable explicit owning-resource deletion. A delivered workspace copy is ordinary agent file data; deleting its conversation does not silently remove a path still used by the agent.

Unattached staged uploads, eligible old channel caches, retired payloads and proven-cold reconstructible vectors have their own conditions. Cold-vector retirement requires completed source reviews/curation and a later completed consolidation proof; it retains source identity and can schedule replacement indexing if that proof becomes stale. Failed/unresolved work is not treated as successfully consolidated merely because it is old.

Storage maintenance handles up to 100 items per class every six hours, with a five-minute failed-class retry. Autovacuum, database backups and PVC snapshots remain operator responsibilities. Skills use a separate usage-renewed inactivity clock, described in [Goals and skills](goals-and-skills.md#retention-and-withdrawal).

## Read-only Wiki interface

The agent’s Wiki view lists/searches/renders scoped normalized Markdown pages and manually refreshable maintenance status. It is not another mutation API: edits flow through memory requests and curation. Route/page changes clear stale UI state. Search uses the backend’s 200-Unicode-scalar query bound without splitting supplementary characters. Provider failures and skipped work remain visible instead of claiming all knowledge is current. **Refresh pages** reloads the current list and its selected page; **Refresh maintenance** remains separate. The list displays at most 50 results and says so at that boundary—refine the query to locate other pages. A failed load is not an empty-library result. Aborted/stale list, page and maintenance responses cannot replace the current view or set an error for a later selection.

## Implementation reference

[`MemoryTools.cs`](../src/Harness.Server/MemoryTools.cs); [`MemoryMaintenanceStore.cs`](../src/Harness.Server/MemoryMaintenanceStore.cs); [`MemoryCuratorWorker.cs`](../src/Harness.Server/MemoryCuratorWorker.cs); [`MemoryWikiEndpoints.cs`](../src/Harness.Server/MemoryWikiEndpoints.cs); [`AttachmentIndexProjection.cs`](../src/Harness.Server/AttachmentIndexProjection.cs); [`AttachmentSql.cs`](../src/Harness.Server/AttachmentSql.cs); [`StorageGovernance.cs`](../src/Harness.Server/StorageGovernance.cs).

[Documentation index](README.md) · [Project README](../README.md)
