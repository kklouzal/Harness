# Compaction output-budget incident — 2026-09-09

## Outcome

Fixed and deployed source `514012b` with manifests `f9811dc`. All changes were committed and pushed before rollout. Server 2/2 and web 1/1 are ready with zero restarts. The failed historical source subsequently produced a complete, coherent summary using Qwen 3.8 in 30.703 seconds. No provider container restart or provider settings change was needed.

## Root cause and evidence

“Beginnings” conversation `ce5d5550-7631-4a0c-91fa-5f73cb971a65`, compaction `b2f01236-ff0a-46cd-9e0d-69decb7f4230`, failed at 17:46:23–17:47:07 UTC. Its provider snapshot identifies **Qwen 3.8**, not Qwen 3.6. The recorded failure is output-token exhaustion; the verbatim source was retained.

Harness requested a recent summary of up to 8,192 characters but allowed only 1,024 generated tokens. Kubernetes explicitly configured that reserve; the previous code also imposed a separate 4,096-token ceiling. Neither followed the conversation character target. The earlier increase to the goal-analysis budget did not affect compaction. A 1,024-token response can summarize some sources, but it cannot reliably accommodate the configured larger summary size.

This incident selected one historical run, `2613a441-6b5d-4eb2-bcf9-d02b6d941bd8`, with two messages and one tool result. It was not a 100K-token summarization request: the recorded source projection was 2,446 tokens, while the full foreground context was 187,115 tokens and its protected suffix was 178,179 tokens. Those foreground measurements must not be confused with the summarizer's prompt size.

## Remediation and invariants

Conversation generation now reserves `max(1024, ceil(target UTF-16 characters × 1.15))` tokens: archive 4,096 → 4,711; recent 8,192 → 9,421; maximum target 32,768 → 37,684. This is a bounded allowance, not a universal character/token conversion guarantee. It permits longer generation without requiring the model to consume the entire allowance.

The provider's full reported context capacity remains authoritative. Exact prompt tokens plus the generation allowance must fit that capacity; no small fixed input window was introduced. Existing bounded fragmentation and consolidation handle oversized sources. Recent, archive, fragment and reduction requests share the same target-derived policy. Short tool-pair summaries retain their independent configured reserve and ceiling.

The character target remains in the request instructions and Core's existing 15% spill ceiling. Request-level `max_tokens` bounds generated output. Compaction's existing request-level `thinking=false` policy remains unchanged; a token ceiling generally covers generated reasoning as well as final text when reasoning is enabled, rather than creating a separate reasoning workspace.

Incomplete completions remain failures. No truncated completion is newly accepted and no blind retry was added. Exhaustion diagnostics include requested completion limit, reported completion tokens, exact prompt tokens, target characters and returned character count without source or response text. The README also corrects stale retry documentation: only explicit transient HTTP 429/503 rejection permits one retry.

## Verification

- Build and scoped formatting passed with zero warnings/errors; `git diff --check` passed.
- Focused compaction suite: **59 passed**, zero failed/skipped.
- Full backend suite: **2,265 passed**, zero failed, six opt-in live tests skipped; 5m 24s.
- New coverage includes 512/4,096/8,192/32,768-character targets, recent/archive exact-fit and one-token-short admission, admission of a 100,000-token prompt within a 131,072-token window, safe exhaustion diagnostics without repeated generation, fragment reduction, cancellation and PostgreSQL atomicity. The 100K test is an admission-contract test with controlled metrics, not a live 100K inference benchmark.
- Small synthetic maintenance fixtures now identify a separate summarizer, preserving their original foreground pressure and summarizer input room under the larger output reserve.
- One post-rollout historical replay passed through production projection, exact admission, provider adapter and response validation. Manual comparison confirmed coherent preservation of the game proposal, technical stack, milestones and pending questions. The summary is 2,364 UTF-8 bytes; its hash and UTF-16 length are in the safe evidence artifact. This is bounded semantic evidence, not a guarantee of every future summary.

## Live contention and deployment

The initial replay was stopped with exit 143 under severe GB10 pressure: approximately 116 GiB of 121 GiB RAM and 18 GiB swap used, three active Qwen 3.8 requests, near-zero generation throughput and growing KV occupancy. It produced no recorded test result and is not counted as a pass. This operational pressure was separate from the confirmed output-budget defect. After the authorized Harness restart, the provider reported zero active requests and zero active KV usage; the corrected-budget replay then passed in about 31 seconds. No provider launch parameter was changed; concurrency-related memory pressure remains an operational observation, not a proven container misconfiguration.

The user explicitly authorized interrupting active Harness work. The active Beginnings run and its persistent preview HTTP server were interrupted by the Recreate rollout. Their transcript/workspace remained persistent. The prior run retains a shutdown cleanup diagnostic; the new worker performs startup execution-runtime recovery before admitting work. No production conversation was manually compacted or rewritten for this test.

All three images were imported on all three schedulable nodes. Codex host JavaScript/callback/shutdown smoke passed. Kubernetes server-side dry run passed, the pre-apply diff contained only image/revision metadata, LAN IP ownership was verified, and post-apply diff is empty. Liveness, database readiness, execution connectivity, served HTML and all nine referenced assets passed; all PVCs remain Bound. Startup logs contain no failure/critical/unhandled-exception markers. Goal status and skill settings are unchanged.

Evidence: [compaction-output-budget-2026-09-09](evidence/compaction-output-budget-2026-09-09/), including full compressed backend output, failed/interrupted trials, successful replay and deployment logs. Private source and summary text were kept outside the repository under `/tmp`; only hashes, numeric metadata and review conclusions are committed.
