# Beginnings slow tool progression — 2026-09-09

**Current decision (2026-09-10):** user requested complete removal of deterministic promise detection and corrective retries. The buffered-required transport workaround described below is superseded and removed from the pending implementation. Earlier investigation and verification remain historical evidence. Qwen strict-tool enforcement remains disabled as separately authorized.


Read-only investigation of Test1/Beginnings (`ce5d5550-7631-4a0c-91fa-5f73cb971a65`), active run `600a0785-9edb-45e6-aadb-9126f7424847`. No provider restart, inference probe, configuration change, or production data mutation. Objective: attribute end-to-end waiting without interrupting the run; no performance improvement claimed.

## Findings and evidence

- At 23:30 UTC the run was still running, started 21:45:38. Main and goal provider: GB10 Qwen 3.8, `http://192.168.1.50:18080/`, configured model `unsloth/Qwen3.8-27B-NVFP4`.
- All six foreground tool executions in this run succeeded. Their execution durations were approximately 11–54 ms. Last tool completed 23:04:40.696863 UTC. The visible lack of progress is not an executing shell/file operation.
- Eight goal observations succeeded, consuming approximately 42–166 seconds each. Last completed 23:05:22.348045 UTC. These are awaited as explicitly requested; they are additional latency, not the current long stall.
- Main generation previously spent 1,433.85 seconds producing 26,761 tokens (70,664 characters of persisted reasoning), then 460.93 seconds producing 6,402 tokens. Long reasoning is independently contributing to delay.
- Earlier large prompts were 182,324 and 189,086 tokens with approximately 291 and 281 seconds to first token. Compaction at 22:02:03 failed after 630 seconds with provider_timeout; a later compaction at 22:20:48 succeeded at 22:25:09, reducing context 190,807 -> 40,930 tokens. Subsequent main prompts were 41,268, 51,070 and 62,885 tokens.
- Provider logs show one running request, zero waiting. Generation dropped from about 13–14 tokens/s at 23:06–23:08 to about 1 token/s by 23:18 and remained near that rate through 23:30. GPU samples: 0% utilization, 14–17 W; provider container approximately 100% CPU (one core). No container restart.
- A bounded 10-second, 49 Hz perf sample of Qwen 3.8 engine PID 2889264 collected 567 samples, zero lost. **98.59% inclusive sampled CPU cycles were under `xgrammar::GrammarMatcher::Impl::FillNextTokenBitmask`; 81.73% under `xgrammar::EarleyParser::Advance`.** This directly identifies CPU grammar-mask calculation as the current bottleneck, starving GPU work. It is not just a speculative memory-pressure explanation.
- Installed vLLM version `0.27.1+aeon.sm121a.dspark`; qwen3_coder tool parser, xgrammar backend, MTP with three speculative tokens. Installed `vllm/envs.py` defaults `VLLM_ENFORCE_STRICT_TOOL_CALLING=True`; no environment override is set. `parser/abstract_parser.py::_apply_structural_tag` applies constraints even for auto tool selection, and `tool_parsers/abstract_tool_parser.py::get_structural_tag` gates this on that environment setting. Harness ordinary requests send tools and tool_choice, not a separate structured-output constraint.
- Host also has only about 4.3 GiB available RAM, 17 GiB swap occupied. The short vmstat sample showed almost no current swapping. This is a separate capacity concern; evidence does not identify swapping as the immediate bottleneck.
- Provider log also records an XGrammar FSM advance error at 22:56:39 and a stop-token matcher warning at 22:54:08. Goal observations nevertheless completed successfully. Do not equate these logged backend errors with a persisted failed goal observation.
- Harness stream timeout is an inactivity timeout: RunWorker resets its 600-second deadline on response bytes. Slow but continuing output therefore does not time out; this explains why the request remains running. No claim that a total-duration limit already exists.

## Remediation candidates / outstanding validation

1. First candidate: disable provider-wide automatic structural-tag enforcement with `VLLM_ENFORCE_STRICT_TOOL_CALLING=0`, retaining tool advertisement, native tool parsing and Harness argument/permission validation. This removes the identified auto-tool grammar path. It is a provider restart/configuration change and has NOT been applied. Verify representative long file-content calls and required/named hidden goal/skill calls before adopting: installed provider code still applies JSON-schema guidance for required/named selection, so this is not a promise to remove all constrained decoding. Do not edit installed dependencies in place.
2. Alternatively evaluate a maintained provider/XGrammar update that fixes this workload. Exact triggering grammar construct, asymptotic mechanism and MTP contribution are not yet isolated; profile proves the hot path, not which schema feature caused its state growth.
3. Separately evaluate an explicit reasoning/output budget and visible generation-phase/token-rate diagnostics. Preserve the user's desired capabilities and do not arbitrarily truncate file-writing calls. Keep awaited goal boundaries; their latency is real but moving them out of band would violate the accepted policy.
4. Review combined GB10 model/cache memory allocation after the grammar bottleneck is corrected. Do not claim a memory configuration fix from the present sample.

Evidence: [provider logs and CPU profile](evidence/slow-provider-2026-09-09/). Investigation complete; controlled candidate comparison and remediation remain unapplied.

## Authorized strict-tool change

User approved setting `VLLM_ENFORCE_STRICT_TOOL_CALLING=0` and requested information on further performance options. Scope: Qwen 3.8 only; preserve model/image, context size, MTP, caches, tools and other providers. Updated both persistent `launch.sh` and `launch-mtp.sh` under `gb10:/home/kklouzal/gb10-llm/deployments/qwen3.8-27b-nvfp4`; backups in `strict-tool-change-20260909`. Both scripts pass bash syntax. Recreated the container and verified environment value `0`. Startup and tool-contract verification pending. No other performance flags authorized/applied.

### Further tuning options (investigated, not applied)

- `--speculative-config` MTP draft count: currently 3; compare 1/2/3/4 and disabled on long-code and hidden structured workloads. Acceptance alone is not throughput; no higher count is assumed faster.
- `--max-num-batched-tokens`: currently 16384; compare 4096/8192 for interactive decode under concurrent long-prefill load. Smaller chunks can improve inter-token latency while worsening time to first token; retain full 262144 context.
- `--stream-interval`: default 1; 4 or 8 can amortize host/stream overhead at the cost of coarser visible updates. Installed scheduler exposes this flag.
- `--linear-backend`: current auto chooses FlashInferCutlassNvFp4LinearKernel. Installed kernel config also lists flashinfer_b12x and flashinfer_cutedsl. These are benchmark candidates, not verified faster/compatible replacements for every layer. No MoE tuning proposed for this dense 27B model.
- `--max-num-seqs`: currently 8. Lower admission can reduce concurrent memory pressure but queue subagents/hidden work; do not change without a concurrency workload. Explicit `--kv-cache-memory-bytes=9971302400` controls KV allocation, so increasing gpu-memory-utilization alone is not a KV-cache fix. Host memory capacity must be checked across colocated services.
- Already enabled: prefix caching, chunked prefill, FP8 KV, CUDA graphs (requested FULL_AND_PIECEWISE; startup resolves PIECEWISE with current MTP/FlashInfer combination), FlashInfer attention and autotuning. Installed async scheduler is enabled by default when compatible (MTP is in the supported type set); merely adding its flag is not a demonstrated new optimization.
- Request-level thinking/output budgets are a separate latency/quality decision; reducing context capacity or globally disabling reasoning is not included in the authorized change.

Primary references: https://docs.vllm.ai/en/latest/configuration/optimization/ ; https://docs.vllm.ai/en/latest/configuration/engine_args/ ; https://docs.vllm.ai/en/latest/features/speculative_decoding/ . Availability was checked against installed vLLM source, since upstream latest and this pinned build differ.

Startup at 23:41:59 confirms full-context KV concurrency 1.00x at 262144 tokens and downgrades CUDA graphs to PIECEWISE because FlashInfer with speculative decoding does not support FULL_AND_PIECEWISE. This strengthens the MTP on/off benchmark candidate; do not force an unsupported graph mode. Beginnings run ended on restart at 23:37:24 with `vLLM stream disconnected before it completed.` No automatic replay was requested/performed.

### Change verification results

- Provider health HTTP 200 after loading/compilation/autotuning/graph capture; environment 0 and runtime `envs.VLLM_ENFORCE_STRICT_TOOL_CALLING=False` verified. `supports_required_and_named=True` verified. Only Qwen 3.8 recreated; no Harness code or provider-role configuration changed.
- Auto streaming protocol fixture passed with an exact 24-line code string: 329 output tokens, 10.992 seconds total, first delta 1.062 seconds. This is a small cold-start protocol test, not a controlled before/after speedup or replay of Beginnings.
- Non-streaming required and named minimal receipts passed (0.96 and 0.70 seconds). Named finish_reason=stop with tool_calls is accepted by Harness OpenAiChatTransport.
- Non-streaming named submission using skill review schema structure passed in 2.15 seconds with exact expected arguments. Numeric interpolated schema bounds were resolved from source, string-length assertions removed as in the production lowering; descriptive length guidance was not copied. This verifies transport/schema shape, not real skill quality or a full goal/skill audit.
- **Outstanding provider defect:** streaming tool_choice=required with a multiline code string fails reproducibly. SSE carries error 500 `pop from empty list`; trace reaches `vllm/tool_parsers/streaming.py::extract_required_tool_call_streaming` -> `partial_json_parser/core/myelin.py::fix_fast`, `stack.pop()`. Two attempts failed, not silently retried in Harness. Ordinary auto and hidden non-streaming named paths passed, but Harness can use required selection after no-tool output, so this is a reachable limitation requiring remediation. No installed dependency edited and no claim of full regression success.
- Smoke script initially stopped on this required-stream failure; later small receipts and skill-schema check ran separately. The first local skill-schema extraction attempt failed before any provider call because C# interpolated numeric constants had not been substituted; corrected fixture passed. Evidence retains failing SSE and startup/parser logs.

Authorized flag change complete. Further performance flags are recommendations only. Outstanding streaming-required parser bug remains open; no unsupported workaround or unrelated launch changes applied.

## Authorized Harness routing remediation — 2026-09-10

User approved surgical routing: ordinary vLLM auto tool choice stays streaming; required corrective vLLM iterations use complete JSON replies. llama.cpp streaming and hidden named-function non-streaming paths unchanged. Preserve tools/messages/token admission, response bounds, usage/cache/metrics, failure propagation and cancellation. No provider setting or deployment changes in this implementation pass. Buffered corrective reasoning becomes visible after completion, and the existing provider inactivity timeout bounds the wait for its first response. No additional model call/retry is introduced.

Implementation: provider adapter selects transport mode; shared request serializer preserves tool_choice required; completed JSON parser reuses existing token usage/telemetry validators and field limits. Complete receipts validate before callbacks and existing durable tool admission. Output-limit receipts preserve reasoning/content and billed usage without executing partial tool calls. Focused protocol and routing tests plus integration review pending.

### Harness remediation verification complete

Related suite: **294 passed, 0 failed, 0 skipped**, 62.250 seconds, isolated PostgreSQL and controlled provider transports. Covers vLLM auto -> required/nonstream -> auto/stream with durable successful tool execution and terminal response; llama.cpp required remains SSE. Body-byte callbacks preserve inactivity accounting, cancellation during reads prevents publication, malformed/duplicate/truncated/oversized replies cannot admit tools, and output exhaustion retains partial text/reasoning/usage. Backend build: zero warnings/errors; scoped whitespace verification and git diff check passed.

A live multiline required-tool call to the strict-off Qwen 3.8 provider returned the exact 24-line string in 11.015 seconds with stream=false (337 completion tokens). This validates the previously failing request class; it is not a full provider benchmark or real goal-quality evaluation. No application tools were executed by this live fixture.

First related run: 293 passed/1 failed due to the existing llama-only tokenizer fixture omitting vLLM's count field. Fixture now supplies both count and tokens; final run above passed. An initial filter '*RunWorkerTests' matched no classes; final explicit '*RunWorker*' selection exercised the actual RunWorkerPostgreSqlTests class. No skipped tests counted as passes.

Evidence: [routing remediation](evidence/slow-provider-2026-09-09/harness-required-routing/manifest.json). Source changes remain local, not committed/pushed/deployed in this pass. The upstream streaming-required defect remains; Harness now avoids that combination for vLLM.

## Promise heuristic removal — current task

Remove phrase regexes, exact-output exception, retry budget, synthetic correction messages, forced required selection and native-continuation correction helper. Both deferred and native/inline terminal responses complete normally subject to existing structural/size checks. Keep native context-checkpoint continuation, compaction, cancellation and actual tool failure handling intact. Remove the entire uncommitted required/nonstream transport workaround and its dedicated tests. Goal/skill forced named-function submissions remain intact because they implement a distinct domain contract, not promise detection. No new LLM judge or substitute heuristic.

Pending verification: deferred llama/vLLM auto streaming one-request persistence across promise/deferred/quoted text; native terminal persistence without second request; existing worker/parser/provider/private-function tests; build and scoped format. No deployment in this task.

### Removal completed and verified

**290 related tests passed, zero failures/skips**, 65.524 seconds. Deferred llama.cpp and vLLM promise-like, deferred and quoted replies persist exactly after one streaming auto request; no synthetic messages or tools. Native continuation terminal promise likewise persists after one request. Existing tool loops, cancellation, context maintenance, native provider and private-function/goal correction coverage passed. Build passed with zero warnings/errors; scoped formatting verification and git diff check passed. Runtime source has no promise regex/correction/helper references, and no RunWorker path selects Required. Generic provider required-choice support remains an adapter contract, not a foreground policy; goal/skill named-function requests are unchanged.

The previous uncommitted vLLM buffered-required workaround was fully removed (transport, parser, bounded-reader hook, serializer changes and dedicated tests). Evidence from that superseded approach is retained only as historical audit data. Current implementation changes are RunWorker removal, replacement regression tests and current README/architecture documentation. No replacement heuristic or hidden model judge was introduced. Changes remain local, not committed/pushed/deployed.

Final evidence: [promise-removal manifest](evidence/slow-provider-2026-09-09/promise-removal/manifest.json).
