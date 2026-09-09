# Compaction output-budget incident — 2026-09-09

User authorized investigation, high-confidence remediation, validation, commit/push, rebuild and Kubernetes redeployment. Preserve production transcript and active work; no provider configuration changes without evidence.

Confirmed incident: Beginnings conversation ce5d5550-7631-4a0c-91fa-5f73cb971a65, compaction b2f01236-ff0a-46cd-9e0d-69decb7f4230, 17:46:23–17:47:07 UTC. Snapshot identifies **Qwen 3.8**, not Qwen 3.6. Finish reason output limit; prior verbatim context retained. Runtime targets archive4096/recent8192 characters; deployed compaction completion reserve1024 tokens and code hardcap4096. Goals' recently increased16384 budget does not affect this independent path. Main run ccd889fe-7951-4fec-822b-0a762688c03b was running at investigation start.

Pending: capture safe request/response evidence, choose target-aware bounded budget consistent with exact prompt admission and chunk reduction; improve safe exhaustion diagnostics; test reachable contracts, live validation, deploy and verify. No truncated summary will be accepted as complete; no blind retries.

## Policy and invariants

The provider’s complete reported context capacity remains authoritative. Exact source/prompt tokens plus the request’s generation allowance must fit; no fixed small input window is introduced. Source larger than available input room is handled by existing bounded fragment/reduction paths. Conversation allowance = max(1024, ceil(target UTF-16 characters ×1.15)): archive4096 →4711 tokens, recent8192 →9421, maximum32768 →37684. This is a bounded allocation, not a universal character/token conversion guarantee. Character targets remain in request instructions and Core's existing spill validation. No additional inference, alternate provider, truncated-completion acceptance or blind retry was added.

Compaction's existing request-level thinking=false policy remains unchanged. The output-token ceiling generally covers both generated reasoning and final text; it does not cap input tokens or create a separate reasoning workspace. Larger ceilings permit but do not force longer generation. Short tool-pair summaries retain their separate existing configured reserve/cap.

Exhaustion diagnostics now include requested completion limit, reported completion tokens, exact prompt tokens, requested character target and output character count, without source/summary text. Private replay input/summary stay under /tmp rather than repository evidence.

## Verification

Build and scoped formatting passed. Focused compaction suite:59/59 passed. Full backend suite:2265 passed,0failed,6opt-in live tests skipped;5m24s. New tests cover512/4096/8192/32768 character targets, exact-fit/one-token-short admission, a100000-token prompt within131072 provider capacity, safe output-limit diagnostics without a retry, fragmentation/consolidation and PostgreSQL atomicity. Small synthetic maintenance fixtures now identify a separate summarizer so their original foreground pressure and available summarizer input room remain unchanged.

Historical live replay was interrupted under severe GB10 memory pressure:116GiB/121GiB RAM used,18GiB swap used, three active Qwen3.8 requests, near-zero generation throughput and growing KV occupancy. This is separate from the proven1024-token limit defect. The test uses production projection, admission, adapter, and response validation; it performs no database writes. Pending live outcome/deployment evidence follows below.
