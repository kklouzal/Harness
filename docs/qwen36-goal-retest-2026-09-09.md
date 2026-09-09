# Qwen 3.6 goal retest — 2026-09-09

Scope: run local updated Harness provider adapter and goal validator against the existing Qwen 3.6 endpoint, without deployment or production conversation mutation. Preserve provider configuration. Record results and token usage; do not treat reconstructed fixtures as byte-identical historical replay.

Planned coverage: original opt-in deferred-goal fixture; reconstructed execution-success/pending-user-review boundary (previous inactive-focus failure); goal completion/focus cleanup; existing three-stage skill function fixture. Previous historical rejected argument bodies and full prompts are unavailable, so exact replay of the old output-limit and generic-shape failures is not possible from retained evidence.

## Results

Executed sequentially, 16:03:47–16:04:51 UTC, using the local build and production provider adapter. Build passed with zero warnings/errors. Provider model identity remained `unsloth/Qwen3.6-35B-A3B-NVFP4-Fast`, context 131072. Tests used the provider's production 600-second request timeout and a bounded 10-minute scenario deadline; none approached either.

| Scenario | Result | Prompt / completion tokens |
| --- | --- | --- |
| Deferred ORBIT goal | Failed: operations returned as string | 5581 / 930 |
| Runtime verification lifecycle | Failed at initial goal creation: operations returned as string | 5599 / 1081 |
| Skill discovery | Structurally valid | 1422 / 217 |
| Skill distillation | Structurally valid, semantically incorrect BOM removal | 1790 / 503 |
| Skill review | Approved incorrect procedure | 1710 / 192 |

Total: five generation calls, 16102 prompt tokens and 2923 completion tokens. No production conversation or skill records were created. No deployment, provider restart or configuration changes occurred.

### R1 — goal schema/parser incompatibility (new regression, confirmed)

Both goal responses supplied `operations` as a JSON-encoded string, not an array. Harness correctly rejected these with `Goal delta operation bound exceeded.` That diagnostic conflates wrong type with excessive count. Neither response exhausted output capacity.

Installed `find_tool_properties` reads only `parameters.properties`; it does not traverse root anyOf. `ParserEngine._fix_arg_types` returns arguments unchanged when that map is empty. The new schema has no root properties, explaining the observed loss of array conversion. The grammar-only tests from the preceding task did not exercise this conversion boundary. See `parser-source.txt` and full test outputs.

Next correction: retain the mutually exclusive decision validation while exposing a generated top-level property map for the parser, reusing the same field definitions. Verify the actual Qwen structural-tool and conversion path as well as JSON grammar; do not add permissive string-to-array recovery to Harness. If this provider cannot preserve the branch restrictions through its structural-tool path, use separately typed decision functions rather than claiming unsupported enforcement works.

The pending-review and approved-completion stages were not reached. Their prior failure remains unresolved; do not classify it as fixed or repeatably reproduced by this run.

### R2 — skill semantic fidelity and review false positive (confirmed)

The candidate says `str.removeprefix('ufeff')`, losing the Unicode escape needed to strip a BOM. A controlled Python execution preserved the BOM in the header with the generated literal, while the evidence's actual BOM prefix removal succeeded. The review nevertheless returned approved=true, sourceFidelity=true and outcomeSupported=true. The existing automated skill test checks acceptance, not execution of generated procedural details, so its pass is insufficient. See `skill-semantic-check.txt` and the complete skill test output. Root attribution between generation and string parsing is not established from these parsed arguments alone.

Next investigation: compare the evidence, raw generated parameter text and parsed result to identify where the escape is lost. Add an executable fixture oracle and an adverse review fixture; do not globally rewrite skill strings or regard schema validity as proof of technical correctness.

### Improvement assessment

No demonstrated material improvement in goal reliability. The 16384-token limit was not exercised: goal completions used 930 and 1081 tokens, then failed for type incompatibility. The earlier 4096-token exhaustion and inactive-focus failures cannot be declared resolved. Skills completed the three tool calls but failed a meaningful semantic correctness check. These results supersede any interpretation of the previous grammar-only pass as end-to-end provider compatibility.

Evidence: `evidence/qwen36-goal-retest-2026-09-09/`. Opt-in scenario code is retained in `PrivateFunctionLiveTests.cs`; all generation calls are explicit and bounded.
