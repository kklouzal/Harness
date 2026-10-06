# TensorFold for Harness

Harness adds a native `tensorfold` provider. Configure its Base URL as
`http://192.168.1.50:8888/v1` and select `Qwen3.8-Flash-Next` through model discovery.
See [provider contracts and flags](../../docs/providers.md#tensorfold).

The audited running TensorFold 0.6.1 CUDA image has two missing prerequisites:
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

The integration work did not replace or restart the running inference container,
deploy Harness, or alter provider/default records. Keep the current image and
launch definition as rollback inputs when applying the container change.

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
After applying the launch change, verify the provider's exact admission,
streaming tools, private goal/skill functions, thinking controls, schema output,
cache telemetry, and media against that deployed instance.

The reusable opt-in production-transport tests are
`TensorFoldLiveProviderTests`; set `HARNESS_TEST_TENSORFOLD_BASE_URL` and
`HARNESS_TEST_TENSORFOLD_MODEL` explicitly. They exercise real chat and private
function transport and do not certify admission without the tokenizer launcher.
