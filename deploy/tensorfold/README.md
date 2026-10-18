# TensorFold for Harness

Foreground tool requests select decoder enforcement per tool. Tools with independently validated string-length constraints use `strict: false`, keeping their complete advertised schemas and Harness's pre-execution parsers; compatible tools retain `strict: true`. Private goal and skill submission functions and structured JSON completions always request strict enforcement. TensorFold must enforce an explicit strict request or refuse it before generation; Harness does not retry with weaker settings. Generation and native token counting carry the same selection.

Deploy this consumer policy before switching to the enforcing TensorFold runtime.
The [2026-10-18 release receipt](../../review/tensorfold-strictness-release-20261018/release-receipt.json)
records the paired rollout: the older all-strict catalog returned HTTP 400 for
`exec.command` length constraints; the corrected catalog returned HTTP 200.
The same existing conversation's read-only context estimate recovered from
upstream HTTP 400 to HTTP 200 with 9,110 prompt tokens. Historical failed runs
were retained.

Harness adds a native `tensorfold` provider. Configure its Base URL as
`http://192.168.1.50:8888/v1` and select `Qwen3.8-Flash-Next` through model discovery.
See [provider contracts and flags](../../docs/providers.md#tensorfold).

The initially audited TensorFold 0.6.1 CUDA base image lacked two prerequisites:
generation-free token counting and the optional JSON-schema grammar dependency.
The [owned launcher](../../scripts/tensorfold_harness.py) and
[derivative Dockerfile](Dockerfile) supply these without editing installed
TensorFold source or changing model, precision, concurrency, or cache settings.

## Build

From the Harness repository root on the GB10 Docker host, verify that the
existing image ID is present, then bind the local build name to that exact image:

```bash
docker image inspect sha256:c701ad0b594e129dfb5b295b2945aaf723c614cc6a9e3bd76b698564e601bef8
docker tag sha256:c701ad0b594e129dfb5b295b2945aaf723c614cc6a9e3bd76b698564e601bef8 harness-tensorfold-base:c701ad0b594e
docker build -f deploy/tensorfold/Dockerfile -t harness-tensorfold:20261005-candidate .
```

The base retains the site's maintained native SSD reader and CUDA/Torch stack.
Only `xgrammar==0.2.8` is installed with `--no-deps`; its dependencies already
exist in this inspected base. A different base requires independent dependency,
native-preparation, grammar, and inference checks. If publishing the base, use
its registry manifest digest through `TENSORFOLD_BASE_IMAGE`; an image
configuration digest is not a registry manifest digest.

An isolated build on GB10 produced image
`sha256:67d8a210ff82ffdd1263e6d0a63577ec37d189ee145ff7bd5e3aff53588b19e1`.
The artifact is present as `harness-tensorfold:20261005-candidate`. Native CPU
verification covers exact text/tool/image/video/schema prompt preparation and
strict grammar matching; see the [audit evidence](../../review/tensorfold-20261005/api-audit.md).

## Container launch change

Preserve the existing container's GPU, network, IPC, resource limits, environment,
model/cache mounts, restart policy, and all existing `serve MODEL` options.
The derivative image has the compatibility launcher as its entrypoint, so its
command starts with `serve MODEL`, **without the preceding `tensorfold` token**.
Use `--thinking-budget 0`, which is already the native default, so Harness can
select a budget independently for each request. The complete preserved example
is in [the provider guide](../../docs/providers.md#tensorfold).

The site recipe at `/home/kklouzal/services/qwen3.8-flash-next/recipe/start.sh`
constructs a `tensorfold serve` command. An image-name substitution alone does
not select the new command correctly. Use a project-owned launch override with
`serve MODEL` or replace the executable in an owned deployment definition;
do not modify the recipe's vendor code to accommodate the image.

The initial integration's candidate-image verification did not itself replace the
running inference container or deploy Harness. The subsequent 2026-10-06 audit
confirmed the running container uses the owned counting launcher. Source-only
remediation does not restart it or redeploy Harness. Keep the actual current
image and launch definition as rollback inputs for any later container change.

## Verification

```bash
curl --fail http://192.168.1.50:8888/health
curl --fail http://192.168.1.50:8888/v1/models
curl --fail http://192.168.1.50:8888/v1/tokenize \
  -H 'Content-Type: application/json' \
  -d '{"model":"Qwen3.8-Flash-Next","messages":[{"role":"user","content":"Harness compatibility probe."}]}'
```

The counting reply must include `harness_tokenizer_version: 1`, the exact model
identity, a positive runtime `context_length`, and a nonnegative integer `count`.
Its `capabilities` also reports the initialized native template's canonical
`reasoning_efforts`. Canonical efforts exclude protocol aliases and
`none`; a configured server effort is reported only when it resolves to a
canonical value. Replay fields and reasoning-preservation promises remain absent
when the native App does not expose authoritative facts. Thinking controls and
default-thinking promises are also absent: forwarding a keyword to Jinja does
not prove that the active template consumes it or supports turning thinking off.

The optional `chat_template_sha256` hashes the effective UTF-8 template source,
preferring `chat_template.jinja` over `tokenizer_config.json` as the native loader
does. The launcher verifies that this source compiles to the active Jinja root
and block code with matching defaults and referenced execution bindings before
reporting the hash. `provenance.template_identity` labels
it `equivalent_active_compilation`: it does not claim original captured file
bytes, since the native loader discards those bytes. Changed or unavailable
source leaves the fingerprint absent. Tokenizer provenance instead hashes its
loaded serialization, so later file changes cannot masquerade as loaded state.
Loaded Python preparation/check/generation code has optional bytecode hashes,
labeled `python_runtime_bytecode` with Python and marshal format versions.
These distinguish installed implementations; they do not identify engine state
or promise equivalent behavior across builds. Non-Python code remains unknown.
Metadata is resolved once during handler setup; changing template/model state
requires native reinitialization. No model generation is used for discovery.

Run the local CPU boundary tests with Python and Jinja2:

```bash
python3 -m unittest discover -s tests/Harness.TensorFoldBridge.Tests -v
```

In an installed TensorFold 0.6.1 environment, the following CPU probe creates
only an isolated tiny tokenizer/template fixture, forbids generation, and needs
no real-model cache or weights:

```bash
python3 tests/Harness.TensorFoldBridge.Tests/native_metadata_probe.py scripts/tensorfold_harness.py
```

After applying the launch change, verify the provider's exact admission,
streaming tools, private goal/skill functions, thinking controls, schema output,
cache telemetry, and media against that deployed instance.

The reusable opt-in production-transport tests are
`TensorFoldLiveProviderTests`; set `HARNESS_TEST_TENSORFOLD_BASE_URL` and
`HARNESS_TEST_TENSORFOLD_MODEL` explicitly. They exercise real chat and private
function transport and do not certify admission without the tokenizer launcher.

## Flash Next CUDA cache and statistics

The current TensorFold 0.6.1 parallel CUDA engine retains eight shared exact-prefix
checkpoints, with memory-pressure eviction. No per-request `cache_prompt` switch,
Flash Next `--checkpoint-slots` capacity setting or CUDA disk-snapshot/spill path is
implemented. `--prompt-cache-gib`, `--snapshot-dir`, `--max-snapshots` and
`--spill-gib` are MLX controls; adding them does not tune this deployment.
`--vision` alone does not disable text caching, but visual requests and requests
disabling drafts bypass reuse. Keep required context/goal/skill semantics intact;
changes in early prompt history and competing requests can reduce hits.

Completed responses report cached-token usage and native prefill/decode durations.
Parallel CUDA omits native `decode_tps` and per-response TTFT. Harness's source
enhancement displays exact same-call counts, separately labeled derived phase-average
rates and client-observed first-output timing; these are not native engine metrics
or cumulative run throughput. See the [statistics contract](../../docs/providers.md#tensorfold).
Source development does not rebuild or restart this container or redeploy Harness.
