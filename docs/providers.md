# Model providers

## Registry and capabilities

Settings manages owner-scoped provider records. A plugin defines its configuration fields and capability interfaces; Core owns admission, durable transcripts, tools, execution, continuations and failure handling. A declared feature, a successful metadata probe and a usable model are different things. Health checks do not generate content merely to claim a capability.

The shipped chat paths include llama.cpp, vLLM, TensorFold and native Codex. Installed descriptors also expose embeddings, speech and image-generation providers. Use the descriptor-driven Settings form rather than assuming every provider accepts the same endpoint, authentication or model fields.

A conversation selects a provider/model/thinking configuration. Admission snapshots that selection into the queued run, preserving historical attribution if the registry changes later. Missing/disabled selected providers reject new admission explicitly; a default change is not a silent reroute of existing conversations.

## Provider defaults

| Function | Actual resolution |
|---|---|
| New conversations | Explicit chat default. |
| Goal observation | Explicit goal-ledger default only. |
| Skill learning | Explicit skill-learning default only; independent of goals. |
| Compaction | Explicit compaction default, otherwise chat default. |
| Memory curation | Explicit memory-curator default, otherwise compaction, otherwise chat. |
| Embeddings | Explicit embedding default with matching declared dimensions; a verified change in the served model or width is adopted automatically and rebuilds every vector ([details](memory.md#served-embedding-space-changes)). |
| Speech-to-text / text-to-speech | Independent explicit speech defaults. |
| Image generation | Explicit image-generation default; no chat fallback. |

On upgrade, the skill-learning selection can be seeded from the prior goal selection once; subsequent changes and explicit clears remain independent. Legacy environment sections are one-time imports, not ongoing settings overrides. See [Configuration](configuration.md).

## OpenAI-compatible transports

llama.cpp, vLLM and TensorFold adapters translate the shared transcript/tool catalogue into their supported chat APIs. Ordinary conversational generation streams with automatic tool selection. Goal/skill work uses non-streaming private function submissions; eligible goal observations can choose between their bounded helper and terminal submission. These functions are not added to the public agent catalogue.

The adapter validates tool-call identities, framing, finish reasons, usage, bounded text and valid Unicode before accepting output. Unknown tools or malformed arguments can become bounded tool errors; a malformed provider protocol is not silently repaired by a new conversation. Completed output is preserved at the appropriate durable boundary, including accepted prefixes when a later operation fails.

A well-formed terminal turn with neither an answer nor a tool call—for example a thinking model that stops inside, or directly after, its reasoning—fails the run as an empty terminal response. Its usage and reasoning are saved first (`…after reasoning; partial output was saved.`). Harness does not retry, continue or reprompt that turn automatically.

A terminal turn whose whole content is tool-call markup naming an advertised tool—an envelope the server's parser rejected and returned as text—is not an answer either. Harness executes nothing from it, keeps the reply, and continues with a bounded runtime correction (at most two per run; a third fails the run). See [tool calls returned as text](development.md#tool-calls-returned-as-text).

Historical function arguments must be template-ready JSON objects (depth at most 32,
duplicate-free properties and persistable decoded text). Unsafe documents replay
as `{}` with explicit `harnessReplay` original-argument provenance and the unchanged
original result in `receivedResult`; raw stored arguments/results are never rewritten.
Live correction, resumed history, counting, generation and maintenance share this
projection. Valid object arguments, including schema-rejected calls, stay exact.
This prevents a rejected tool call from poisoning TensorFold's native chat template;
it does not authorize execution or replay of an external effect.

Exact prompt measurement is provider-specific. llama.cpp uses its template/tokenization facilities with the actual selected model and matching generation options; vLLM uses its supported model/tokenization contract. Training context size, another model’s metadata, byte length, or cumulative usage is not substituted for runtime capacity. Required measurement follows the configured timeout and cancellation; informational probes have their own short deadline.

For vLLM, exact counting with JSON output or required/named functions additionally
needs an explicitly verified preparation contract. Set the advanced `vllmRenderer`
field to `hf` only when the active renderer and parser use ordinary Hugging Face
preparation without adding output-format or forced-choice prompt inputs. The
declaration applies to every model selected through that provider. Blank values
remain unqualified. `kimi_k3` records native preparation; its affected counts stay
unavailable until shared native preparation is supported. Tokenizer class and
model names do not establish the active renderer. Ordinary auto-tool requests
without an output schema retain their existing path.

## TensorFold

Select **TensorFold** in Settings and enter the server root or OpenAI API base, for example
`http://192.168.1.50:8888/v1`. Discover models and select the served model name; this deployment
serves `Qwen3.8-Flash-Next`. TensorFold is a separate provider type (`tensorfold`), with its own
server contract. It can be selected independently for chat, Goal Ledger, skill learning,
compaction, and memory curation. Embeddings, speech, and image generation use their own providers.

The installed server audited for this integration is TensorFold **0.6.1**, commit
`17c73e189f5e6a5304cda7ea37f086f9c49b4788`. It supplies OpenAI chat/tool and structured-output
APIs and supports image and video data URLs when launched with `--vision` and a suitable model. The current
deployment already enables `--vision --vision-max-images 50 --thinking` and uses
`--context 1048576` (its `/health` reports `context_length` 1,048,576). Optional `--vision-urls` permits server-side retrieval of public HTTP(S)
image URLs; Harness's data URL input does not require it. Model/API support still governs the
available input modalities. The audited Flash-Next CUDA frontend accepts at most two video clips,
64 MiB per clip and 96 MiB total, sampling at 2 fps up to 256 frames. Video decoding requires
PyAV. These native limits apply during both exact counting and generation.
Harness also applies its 60 MiB serialized visual-request limit (the 32 MiB conversation request limit plus
28 MiB of encoded media, including data URL encoding), below the handler's 96 MiB request-body limit.

Stock TensorFold 0.6.1 has **no tool-aware tokenization or template API**: `/tokenize` and
`/v1/tokenize` are absent. No launch flag adds exact prompt counting. Harness supplies a
project-owned [compatibility launcher](../scripts/tensorfold_harness.py) that adds generation-free
`POST /v1/tokenize` using TensorFold's native preparation of the loaded model, tool definitions,
chat template, request options, and image/video expansion. It leaves installed TensorFold dependencies
unchanged and requires TensorFold 0.6.1 with the CUDA backend. Counting oversized history is
permitted so compaction can reduce it; image safety limits still apply. Missing required counting
is reported explicitly; an estimated count is not a substitute.

Install the launcher at `/opt/harness/tensorfold_harness.py` in a derivative container image.
Replace the `tensorfold` executable with `python3 /opt/harness/tensorfold_harness.py`, keeping the
existing `serve MODEL` arguments, mounted model path, and launch flags. The launcher requires
`--thinking-budget 0` (the existing server default) so each request can choose its own budget.
For example, replace `MODEL` below with the existing container's model path:

```bash
python3 /opt/harness/tensorfold_harness.py serve MODEL \
  --host 0.0.0.0 --port 8888 --name Qwen3.8-Flash-Next \
  --parallel 4 --context 1048576 --kv-dtype int8 \
  --mtp-drafts 4 --mtp-confidence .50 \
  --temperature 1 --top-p .95 --top-k 20 --max-tokens 32768 \
  --decode-share .5 --ple-on-ssd \
  --vision --vision-max-images 50 --thinking --thinking-budget 0
```

The audited container also lacks the optional `xgrammar` dependency needed to enforce JSON-schema
responses, including Memory Wiki curation. The [derivative Dockerfile](../deploy/tensorfold/Dockerfile)
installs supported pinned
grammar dependencies (`xgrammar==0.2.8`, within TensorFold's `>=0.2.8,<0.3` requirement), preserving
the TensorFold version/source and the existing CUDA stack, and installs the launcher as its entrypoint.
Build and verify that image before replacing a running container. No launch flag installs this dependency.
Required private-function submissions and ordinary tools use the native tool API and do not
depend on JSON-schema grammar support.

The launcher advertises the loaded template fingerprint, native thinking controls, canonical
efforts, and reasoning replay facts. Harness validates those model-specific capabilities
rather than treating arbitrary distinct template output as proof of a supported effort.
For the pinned Qwen3.8 Flash-Next contract, earlier `minimal`, `high`, and `max` values map to
canonical `low`, `xhigh`, and `xhigh`; the dropdown lists the canonical choices. Counting and
generation apply the same selected mode. Harness sends positive budgets as native
`thinking_budget`, maps its unrestricted `-1` to native `0`, and disables thinking when
Harness requests a zero budget.

TensorFold's prefix cache is engine-owned. Its API has no per-request reuse toggle, so Harness's
background reuse switches do not disable it. Native
`usage.prompt_tokens_details.cached_tokens` records cache reads. Harness reads
`tensorfold.prefill_s`, `decode_s`, and `decode_tps`, converting native seconds to milliseconds
for timing displays. The current parallel CUDA path omits `decode_tps`; native throughput
remains unknown when absent. Cache-read tokens still occupy context.

The latest-call display also records the same response's reported input, cached-input and
completion token counts. TensorFold terminal events supply statistics only after that model
call finishes; an active call has no native live progress/rate feed. Run token/cache totals
accumulate all model calls, while the displayed timing statistics describe only the latest
completed call. Never divide those run totals by the latest call's duration.

The provider request timeout is an inactivity deadline: every streamed byte resets it. The
audited TensorFold stream sends its role frame at once, then nothing while the request waits
for a lane or prefills its uncached prompt suffix, and nothing while it withholds reasoning
written after a `<tool_call>` opener inside a still-open think block. A silent phase longer
than the configured timeout (at most 600 seconds) fails the turn with its streamed partial
output saved; TensorFold does not log individual requests.

TensorFold parses tool calls from the model's text and keeps an envelope it cannot parse, or one
naming an unoffered tool, as ordinary content with finish reason stop. Its `<tool_call>` block
match is non-greedy, so a repeated opener (`<tool_call>\n<tool_call>\n<function=exec>…`, seen
in production with Qwen3.8 Flash on 2026-10-10) leaves a payload that no longer starts with
`<function=` and the whole call arrives as text. Harness does not execute such text; it applies
the bounded correction in [tool calls returned as text](development.md#tool-calls-returned-as-text).
Tolerating repeated openers belongs in TensorFold's parser (an upstream or maintained-fork change),
not in an in-place edit of the installed server.

Optional statistics with explicit provenance are kept separate from native fields:

- `derivedInputTokensPerSecond`: `(prompt_tokens - known cached_tokens) / prefill_s`.
- `derivedOutputTokensPerSecond`: `completion_tokens / decode_s`.
- `clientTimeToFirstTokenMilliseconds`: client-monotonic elapsed time from request dispatch
  (after template/control discovery) to the first nonempty validated content, reasoning, or
  tool-function name/argument delta, before subscriber callbacks. Role/ID-only/control
  chunks do not count. This includes network, queue and client parsing overhead, not the
  provider's own TTFT.

The API calculation uses double-precision `tokens * 1000 / reportedPhaseMilliseconds`
after the native seconds-to-milliseconds conversion. Both stored-value and frontend
coherence checks use that operation order; displayed rates are rounded for readability.

Derived rates require usage and native durations from the same terminal event and a positive
finite denominator and a finite representable result. Missing inputs, zero-duration phases
and an unrepresentable derived rate leave that rate unknown without discarding reported
counts/durations; known zero token counts remain zero. Completion usage includes provider-counted reasoning/stop
tokens, and parallel phase durations can include shared work, scheduling and replay. These
are labeled arithmetic phase averages, not GPU-exclusive speed or end-to-end throughput.
Native `decode_tps`, when supplied, retains its own meaning. Completion-limit failures retain
their validated final counts/timings; cancelled, disconnected or invalid streams do not
invent a complete response. Older persisted metrics without the optional fields remain valid.

For Flash Next on CUDA in TensorFold 0.6.1, prefix reuse is automatic for drafted text/tool
requests. Eight exact-token-prefix checkpoints are shared by all requests/purposes, with
memory-pressure eviction; a prompt can contribute multiple checkpoints. Reuse requires a
surviving complete matching checkpoint, not an arbitrary partially matching token prefix.
Visual requests and requests disabling drafts bypass this cache, and restarts discard it.
New human-turn runtime envelopes, changed tools/thinking/history and required compaction can
reduce reuse; ordinary tool exchanges retain their runtime envelope. A low hit count is not
proof that caching is disabled, and a high hit count does not establish workload performance.

Additional supported launch controls are:

| Flag | Behavior |
|---|---|
| `--thinking` / `--no-thinking` | Enable or disable the server's reasoning default. |
| `--reasoning-effort low\|medium\|high\|xhigh` | Set the default reasoning effort. |
| `--thinking-budget 0` | Required by the Harness launcher: native `0` is unlimited, and Harness selects the per-request budget. |
| `--prompt-cache-gib GiB` | MLX retained-prefix memory budget; not used by Flash Next CUDA 0.6.1. |
| `--checkpoint-slots N` | MLX checkpoint capacity and supported CUDA families such as Qwen3.8-27B; not wired into Flash Next CUDA 0.6.1's fixed eight-checkpoint cache. |
| `--snapshot-dir path\|none`, `--max-snapshots N` | MLX disk-snapshot persistence/startup loading; not available on Flash Next CUDA 0.6.1. |
| `--spill-gib GiB` | MLX disk spilling; not available on Flash Next CUDA 0.6.1. |
| `--vision-urls` | Permit public HTTP(S) image retrieval when needed. |

Tools and structured output are API features; vLLM-specific auto-tool-choice, parser, and
token-metrics flags are not TensorFold flags. Cache sizing, concurrency, KV dtype, speculative
decoding, and disk placement are deployment choices. Validate them against the served model and
hardware rather than treating them as client compatibility requirements. The web **Help** tab
also documents TensorFold setup and launch controls. Generic CLI acceptance does not prove
that a flag is implemented by the selected backend/model family. Adding the MLX-only cache
flags or `--checkpoint-slots` does not tune this site's Flash Next CUDA cache. Improving its
retention policy requires a supported upstream change or a deliberately maintained fork,
with correctness, memory/concurrency and representative cache/latency verification—not an
in-place edit of installed TensorFold dependencies.

## Native Codex

The shipped image pins `codex-cli 0.149.0`; authenticate through the supported provider UI and persist its private state. One authenticated app-server process is shared and kept warm, with thread-scoped routing for concurrent conversations. New threads receive developer instructions, dynamic tools and the appropriate canonical history; an established thread resumes with its new input rather than receiving the whole transcript again.

Native model defaults and selectable effort lists are independent. A visible text model can
have no selectable efforts while its native policy defaults to `none`, or use a default
outside its advertised choices. Harness keeps that model and exposes the catalog's
`defaultReasoningEffort` only when it names a selectable choice; otherwise that UI field is
null. **Provider default** still restores the native policy and does not invent a selectable
`none` or `off` level.

Image admission resolves the selected native model's declared input modalities before media
read or transmission, including hidden models when explicitly configured. Known text-only
models reject image input; a model with no declared text input rejects Harness chat admission,
and native video input is unsupported. Missing model metadata retains
transport capability without claiming a model capability, while malformed or unavailable
catalog metadata remains an explicit failure.

Continuation fingerprints include the relevant account, model, instructions, tool definitions and configuration. Durable account identity permits continuation across normal restarts; unidentifiable credential scope stays conservative. A failed/cancelled turn invalidates its continuation without necessarily killing a healthy shared transport. Logout, process exit or actual transport corruption has separate lifecycle handling.

Provider inactivity timeout pauses while Core owns a tool callback; caller cancellation still applies. Do not use this to infer an unlimited wall-clock runtime, guaranteed external cancellation, or exactly-once effects. Explicit `context_compact` uses the existing acknowledged checkpoint; ordinary skill/goal changes do not request a new thread or interrupt loop.

Device-code login has a 15-minute automatic lifetime even when nobody polls. Its owned expiry
task is joined on cleanup; cancellation callbacks run outside account/connection ownership
locks, and transport/process resources remain alive until their callbacks and outstanding IO
finish. Disposal is coalesced. Malformed turn metadata uses the existing bounded interrupt
request without claiming that an acknowledgement proves native settlement or killing unrelated
turns on the shared process.

Native JSON-RPC fields use the pinned protocol's exact names and JSON types. Duplicate or mixed
request/response envelopes fail closed; numeric strings are not token counts. Missing required
authentication flags and usage counters are invalid, not invented false/zero values. The pinned
optional `cacheWriteInputTokens` field retains its native zero default; absent optional context
occupancy remains unknown.

## Thinking controls

Thinking choices belong to the effective provider/model configuration. Chat, channel
bindings, and scheduled jobs request the model catalog with their selected model and refresh
it when that model changes. Catalog reads do not change the provider's saved default model.
Selection validation checks that model's advertised choices before saving.

Local discovery uses explicit native capability metadata, exact fingerprints of supported
pinned official templates, or a configured operator control. vLLM's optional
`/tokenizer_info`, llama.cpp's `/props`, and the TensorFold launcher's metadata supply the
effective template and server facts. Generation-free `/tokenize` or `/apply-template`
checks validate declared controls; distinct output alone does not establish an effort
contract. Unknown templates do not acquire guessed controls from a model name or a
protocol-wide enum.

A supported binary toggle advertises `off` and `on`. Graded models advertise only their
verified canonical efforts, with `off` only when disabling reasoning is supported.
The nullable catalog field `reasoningEffortAliases` records supported earlier spellings;
those aliases normalize to canonical values before a new selection is saved and are not
extra dropdown choices. Alias mappings are model/profile-specific: clients must read the
catalog rather than assume that `none`, `high`, or `max` has the same meaning everywhere.
Codex uses its native model catalog and effort controls through the pinned app-server
protocol.

A null thinking selection means **Provider default**: Harness omits an explicit thinking
control. Explicit selections use the model's declared wire control in both generation and
exact prompt measurement. The vLLM tokenizer receives the matching chat-template kwargs
rather than an ignored generation-only top-level field. Hidden completion requests likewise
use their requested supported on/off mode; an unknown explicit control fails rather than
sending an unverified best-effort `enable_thinking` field.

Discovery retains its four-second probe budget and at most 256 cached provider/model/config
entries. Results with known controls are cached for ten minutes and unknown results for one
minute; an immutable provider snapshot pins its resolved profile for the operation. No
model generation is used to discover capabilities. A metadata or template check establishes
the request contract, not a guarantee that a generated response will follow a selected
thinking level.

Settings exposes optional provider-wide overrides: `thinkingKeyword`, `thinkingOnValue`,
`thinkingOffValue`, and `thinkingTopLevel`. Values are JSON scalars entered as text: for
example `enable_thinking`, `true`, `false`; or top-level `reasoning_effort`, `"high"`, `"none"`.
The keyword and distinct on/off values must be supplied together. Top-level placement is
limited to recognized reasoning fields so overrides cannot replace model, messages, tools,
or token limits. Overrides apply to every model selected through that provider; use separate
provider entries when models need different overrides. Leave these fields blank for discovery.

## Prompt caching and accounting

Stable agent instructions and tool definitions are kept ahead of evolving history. Runtime status and goal/skill information are projected through the appropriate supported carrier, not inserted into stored user text.

llama.cpp receives its native prefix-reuse preference. Harness discovers `total_slots` from `/props`; with at least two slots it pins main conversations to `id_slot: 0` and goal-ledger, compaction, memory, skill-learning, and subagent generation to `id_slot: 1`. `cache_prompt` controls reuse within the selected slot and never provides slot isolation. vLLM cache behavior is engine-owned; Harness does not invent llama.cpp fields for it. Codex owns Responses cache keys and native settings; the app-server protocol does not expose arbitrary cache TTL/breakpoint controls to Harness. Keep the actual provider’s cache settings and metrics consistent with its version. Instance-specific launch fixes are historical records, not universal client parameters.

Cache-read/write and prompt/completion counts are recorded only where the provider reports them or the adapter has an exact documented translation. Cached tokens still occupy context. An absent metric is unknown, not zero. Prefix reuse is an optimization, not a correctness boundary or a reason to retain private/incorrect content indefinitely.

Exact prompt counting does not append a fabricated user query to make an invalid transcript
render. Native template rejection stays explicit. Maintenance's separately documented retained-user
measurement envelopes are relative planning weights; finalized full-context admission counts the
actual request unchanged.

For vLLM, launch with `--enable-prompt-tokens-details` to include cached-token details in usage,
and `--enable-per-request-metrics` for per-request timing metrics. The complete provider launch
matrix is also available in the web application's **Help** tab.

## Private goal and skill submissions

Goal observation terminates through `submit_goal_delta`. While supported current progress and its helper allowance are available, it also advertises `goal_summarize`: the request uses required selection from those two functions and disables parallel tool calls. Its paired result continues the same observation before final submission. Without eligible progress or after the allowance is consumed, the terminal function is forced by name. Learning still exposes exactly one of `submit_skill_discovery`, `submit_skill_candidate`, or `submit_skill_review` for its stage. Both exact counting and generation receive identical messages, schemas, tool choice and thinking policy. An unadvertised, missing or multiple call is rejected; models do not calculate database proof hashes or choose ownership.

Some engines treat named function choice or strictness as advisory. Harness still validates the returned arguments; a declared request capability does not guarantee model quality or grammar enforcement. The goal observer permits at most two corrective continuations shared by eligible submission/proposal errors. Its at-most-two nonterminal summary requests per evidence batch are separate, but use the same observation deadline. Skill learning likewise returns recoverable submission/validation failures as paired tool errors, within its remaining three-call stage allowance for the current evidence snapshot and one provider deadline per correction sequence. Every correction is recounted and admitted against foreground activity. Capacity declines, source races, incomplete output, and transport failures do not trigger semantic correction. Missing calls cannot receive a fabricated tool result.

Current operational diagnostics exclude arbitrary model/provider bodies. For parser incompatibility, inspect the pinned adapter contract and effective server configuration. Historic Qwen/Gemma whitespace, thinking, schema and parser investigations are available in the [archive](../review/documentation-history/README.md), not active instructions to change a live engine blindly.

## Removing a provider

Use the deletion preview. An owned, idle provider can be removed only after explicit default roles and active work that require it are resolved. Idle conversation selections move to the enabled chat default as documented by the confirmation flow; historical runs, observations and audit snapshots retain their recorded identity.

The delete request can carry the confirmed preview values so changes between preview and deletion fail rather than migrating an unexpected set of conversations. Source, scope and provider locks protect concurrent admission. A no-longer-current preview must be refreshed; it is not a request to force deletion. Disabling and deleting are different operations.

See the [API catalogue](api.md) for authentication, capability, model discovery, defaults, preview and removal routes.

## Implementation reference

[`ProviderRegistry.cs`](../src/Harness.Server/ProviderRegistry.cs); [`ProviderCapabilities.cs`](../src/Harness.Server/ProviderCapabilities.cs); [`ProviderContracts.cs`](../src/Harness.Server/ProviderContracts.cs); [`ProviderDeletion.cs`](../src/Harness.Server/ProviderDeletion.cs); [`CodexAppServerRuntime.cs`](../src/Harness.Server/CodexAppServerRuntime.cs); [`OpenAiCompatibleContextService.cs`](../src/Harness.Server/OpenAiCompatibleContextService.cs).

[Documentation index](README.md) · [Project README](../README.md)

Goal consolidation reuses the configured compaction provider as a tool-free plain-text writer. It does not use the conversation-summary truncation path or change any public tool or native thread. Complete oversized output returns with exact counts for the observer to split; the final ledger remains subject to its original field, scope and total-budget validators. See [reference-based progress consolidation](goals-and-skills.md#reference-based-progress-consolidation).

## Live internal goal input

Goal delivery uses the same model-specific role translation for counting and generation. The late-system probe includes both pre-user and post-tool-group positions; rejection falls back to user-role guidance without inventing assistant speech. Codex's supported active-turn steering carries internal advisory text under the expected turn ID, not a synthetic human request or restart fallback. Exact token measurement is never inferred from another model; the native fallback is an explicit byte safety policy. See [delivery state and cadence](goals-and-skills.md#live-delivery-during-a-long-task).

## Settings request ownership

Provider writes in one open Harness application are serialized independently of React's next render.
While a write is pending, its draft controls are disabled; closing the form or selecting another provider
remains possible. A late result belongs to the submitted editor, not a newly opened editor—even when the
same provider is closed and reopened. A missing edit target must not become an unintended create request.

A successful save is acknowledged before the ancillary registry/status refresh. A failed refresh does not
undo the save or require creating the provider again. Registry reads started before the write cannot replace
its newer view afterward. These are client-side presentation guarantees, not replacement database locks or
proof that an unacknowledged network request committed. Existing server ownership and lifecycle checks remain
in force across browsers and requests.

Native authentication status is associated with the exact app-server connection that produced it. Delayed
account/login results and captured logout callbacks from a replaced process must not authenticate, deauthenticate,
or retire the replacement process. Current-process logout still follows the existing retirement policy;
process reuse and admission continue to use the server's authentication evidence.
