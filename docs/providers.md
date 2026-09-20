# Model providers

## Registry and capabilities

Settings manages owner-scoped provider records. A plugin defines its configuration fields and capability interfaces; Core owns admission, durable transcripts, tools, execution, continuations and failure handling. A declared feature, a successful metadata probe and a usable model are different things. Health checks do not generate content merely to claim a capability.

The shipped chat paths include llama.cpp, vLLM and native Codex. Installed descriptors also expose embeddings, speech and image-generation providers. Use the descriptor-driven Settings form rather than assuming every provider accepts the same endpoint, authentication or model fields.

A conversation selects a provider/model/thinking configuration. Admission snapshots that selection into the queued run, preserving historical attribution if the registry changes later. Missing/disabled selected providers reject new admission explicitly; a default change is not a silent reroute of existing conversations.

## Provider defaults

| Function | Actual resolution |
|---|---|
| New conversations | Explicit chat default. |
| Goal observation | Explicit goal-ledger default only. |
| Skill learning | Explicit skill-learning default only; independent of goals. |
| Compaction | Explicit compaction default, otherwise chat default. |
| Memory curation | Explicit memory-curator default, otherwise compaction, otherwise chat. |
| Embeddings | Explicit embedding default with matching declared dimensions. |
| Speech-to-text / text-to-speech | Independent explicit speech defaults. |
| Image generation | Explicit image-generation default; no chat fallback. |

On upgrade, the skill-learning selection can be seeded from the prior goal selection once; subsequent changes and explicit clears remain independent. Legacy environment sections are one-time imports, not ongoing settings overrides. See [Configuration](configuration.md).

## OpenAI-compatible transports

llama.cpp and vLLM adapters translate the shared transcript/tool catalogue into their supported chat APIs. Ordinary conversational generation streams with automatic tool selection. Goal/skill work uses non-streaming private function submissions; eligible goal observations can choose between their bounded helper and terminal submission. These functions are not added to the public agent catalogue.

The adapter validates tool-call identities, framing, finish reasons, usage, bounded text and valid Unicode before accepting output. Unknown tools or malformed arguments can become bounded tool errors; a malformed provider protocol is not silently repaired by a new conversation. Completed output is preserved at the appropriate durable boundary, including accepted prefixes when a later operation fails.

Exact prompt measurement is provider-specific. llama.cpp uses its template/tokenization facilities with the actual selected model and matching generation options; vLLM uses its supported model/tokenization contract. Training context size, another model’s metadata, byte length, or cumulative usage is not substituted for runtime capacity. Required measurement follows the configured timeout and cancellation; informational probes have their own short deadline.

## Native Codex

The shipped image pins `codex-cli 0.149.0`; authenticate through the supported provider UI and persist its private state. One authenticated app-server process is shared and kept warm, with thread-scoped routing for concurrent conversations. New threads receive developer instructions, dynamic tools and the appropriate canonical history; an established thread resumes with its new input rather than receiving the whole transcript again.

Continuation fingerprints include the relevant account, model, instructions, tool definitions and configuration. Durable account identity permits continuation across normal restarts; unidentifiable credential scope stays conservative. A failed/cancelled turn invalidates its continuation without necessarily killing a healthy shared transport. Logout, process exit or actual transport corruption has separate lifecycle handling.

Provider inactivity timeout pauses while Core owns a tool callback; caller cancellation still applies. Do not use this to infer an unlimited wall-clock runtime, guaranteed external cancellation, or exactly-once effects. Explicit `context_compact` uses the existing acknowledged checkpoint; ordinary skill/goal changes do not request a new thread or interrupt loop.

## Thinking controls

vLLM and llama.cpp discover thinking controls without generating responses. Harness can read
`/tokenizer_info` when vLLM explicitly enables that optional metadata endpoint, and reads `/props`
from llama.cpp. Discovery does not require vLLM's tokenizer-info endpoint: Harness also compares
short `/tokenize` or `/apply-template` renders directly. Both on and off
renders must repeat identically before a difference is accepted. Discovery tries known boolean
controls, metadata-supported effort controls, and the server's top-level `reasoning_effort`
control. An accepted probe establishes a rendering effect, not guaranteed model compliance.

For providers that accept request-level effort, model discovery separately probes `none`,
`minimal`, `low`, `medium`, `high`, `xhigh`, and `max`. Harness advertises only stable renderings
that differ from disabled mode and from already-advertised levels. The selected top-level
`reasoning_effort` is included in both exact prompt measurement and generation. Unsupported or
indistinguishable levels remain absent instead of being inferred from a protocol enum.

Discovery has a four-second total request budget, at most 256 cached provider/model/config
entries, and independent coordination across providers. Successful results are cached for
ten minutes and unknown results for one minute. An immutable provider snapshot pins its
result so counting and generation cannot change modes halfway through an operation;
new snapshots can refresh expired results. No generation probes or per-tool-iteration
metadata polling are used. Logs identify the discovered control and its source.

Effort-level discovery uses an independent cache with the same entry, timeout, and expiry
bounds. Selected effort is persisted with the conversation, so generation does not repeat
capability discovery on each turn.

Normal conversation generation and exact counting explicitly request on when a control
was discovered or configured. Hidden completion requests use their requested on/off value.
Unknown capability preserves the main provider default; explicit hidden requests retain
`enable_thinking` as an **unverified best-effort** request. Unknown never means unsupported,
and the absence of selectable effort levels does not establish that thinking cannot toggle.
Codex continues to use its model-advertised effort controls through its native protocol.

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
