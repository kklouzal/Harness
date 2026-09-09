# Qwen 3.6 provider investigation — 2026-09-09

## Scope and evidence

Read-only inspection of the live GB10 Qwen 3.6 container and deployed Harness goal request path (application commit `81dd001`). No provider restart, configuration change, production data mutation, or inference was performed in this investigation. Objective: distinguish serving defects, request-policy issues, and semantic model failures without spending inference tokens on an unisolated comparison.

Evidence: `evidence/qwen36-provider-investigation-2026-09-09/container.txt` preserves the actual launch arguments, container state and bounded incident logs; `sampling.txt` preserves a no-inference request-to-sampling experiment using the installed runtime. Earlier observed inference outcomes remain in `beginnings-remediation-2026-09-09.md` and its evidence directory.

## Findings

1. **Parser names are correct.** Installed vLLM is `0.27.1+aeon.sm121a.dspark`; the launch uses `qwen3` reasoning and `qwen3_coder` tools, matching [Qwen's model documentation](https://huggingface.co/Qwen/Qwen3.6-35B-A3B). Installed `vllm/config/speculative.py` explicitly accepts `mtp` and converts the older named MTP variants to it. The different spelling in the model README is not a configuration defect.

2. **The effective goal sampling policy is greedy with thinking enabled and a shared 4,096-token maximum.** `GoalLedgerObserver` supplies temperature zero and enables thinking. The installed request conversion produces temperature 0, top_p 1, top_k 0, presence_penalty 0, and no thinking-token budget. `SamplingParams.update_from_generation_config` subsequently changes EOS handling only. Thus the container's configured temperature 1 and presence penalty 1.5 are not the effective goal settings. Qwen's documented precise thinking preset uses temperature 0.6; that is a candidate for evaluation, not proof that it fixes these failures. Prior live evidence contains an actual 4,096-token exhaustion. No separate thinking budget allows reasoning to consume the shared allowance; raw output from that failure is unavailable, so the exact reasoning/output split is unproven. Avoid simply increasing all budgets.

3. **Provider structured-output enforcement logged real failures.** At 05:13:40 and 05:16:07 UTC, xgrammar reported failure to advance its FSM for requests `chatcmpl-a715a21439e0b8c2-b36150ef` and `chatcmpl-af933268361747d2-8214f112`, token 271. The installed tokenizer decodes 271 as two newlines. Installed `backend_xgrammar.py:accept_tokens` logs this when its matcher rejects a token. The container enables both MTP and xgrammar with `disable_any_whitespace=true`. Their interaction is a candidate cause; the logs do not establish which component caused it or link either request to a particular rejected goal proposal. HTTP 200 alone does not establish a valid response. The second error is after the original Beginnings run ended; do not attribute both to that run.

4. **Harness's goal schema is weaker than its application validator.** `PersistentGoalLedgerContract.BuildSchema` requires only `decision` at the root, and independently allows `operations`, `requests`, and `reason`. Descriptions express the conditional requirements, but JSON Schema does not enforce them. `Apply` rejects missing or extraneous fields for each decision. Forced tool calling therefore cannot prevent every shape rejection. This mismatch is proven from source; historical generic shape errors lack the argument bodies needed to prove it caused those particular failures. Candidate remediation: encode the mutually exclusive decision shapes in the advertised schema and verify compatibility with the actual provider. Preserve application validation.

5. **Inactive-focus rejection is semantic.** The previously recorded live tool-boundary goal proposal failed with `Primary focus g1 is not active.` Atomic validation retained the earlier valid state. A function schema cannot by itself prove that a referenced goal remains active after a batch of operations. There is insufficient evidence to blame the container for this proposal, or to claim a sampling change fixes it. Replay a bounded fixture through the actual validator before selecting a remedy; do not relax lifecycle invariants.

6. **No restart/OOM evidence.** Docker reports zero restarts and OOMKilled=false since startup at 03:26:48 UTC. Incident metrics show generation progressing and approximately 10% KV-cache usage. These observations do not exclude all resource stalls, but do not support memory exhaustion as the cause of the observed function/goal failures. No evidence currently isolates NVFP4 weights or FP8 KV cache as causal.

7. **Separate template rejection is a boundary-input failure.** The 14:42:48 stack ends with `TemplateError: No user query found in messages.` and `/tokenize` HTTP 400. This establishes the immediate cause of that request's rejection; the original request was not recovered, so whether it came from a diagnostic probe or regular application work is unresolved. It is not evidence that all ordinary Qwen chat requests have a broken template.

## Disposition and remaining experiments

- Inspection complete; no production changes selected from speculation.
- High-confidence Harness correction candidate: align advertised decision shapes with validation, with provider compatibility tests.
- Evaluate identical goal fixtures under the existing policy versus one changed reasoning/sampling setting at a time, using final applied goal state, output-limit rate, tokens and latency as outcomes. A simple successful new-goal call alone cannot validate the failed tool-boundary case.
- Isolate xgrammar enforcement with MTP enabled/disabled and then whitespace policy separately on a controlled serving instance or approved maintenance restart. Do not change all settings together or patch installed dependencies in place.
- Request-to-response correlation and safe rejected-argument evidence remain necessary to attribute the historical grammar errors precisely. Do not log private reasoning or credentials.

No inference benchmark or speculative-decoding A/B test was run. Existing successful Qwen summary and goal calls show that this is not a universally broken provider; they do not establish reliability for the failed cases.
