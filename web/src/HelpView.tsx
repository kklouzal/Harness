import {
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
} from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { KeyboardScrollable } from './messageBody.ts'

const vllmCore = `--enable-prefix-caching
--enable-prompt-tokens-details
--enable-per-request-metrics
--enable-auto-tool-choice
--tool-call-parser <model-specific-parser>
--reasoning-parser <model-specific-parser>
--max-model-len <actual-context-window>`

const llamaCore = `--jinja
--ctx-size <total-context-across-slots>
--parallel 2
--kv-unified-per-slot <per-slot-context>
--no-kv-unified
--reasoning-format deepseek
--metrics`

const tensorFoldCore = `python3 /opt/harness/tensorfold_harness.py serve <model-path>
--host 0.0.0.0
--port 8888
--context <actual-context-window>
--vision
--vision-max-images 50
--thinking`

function HelpNavigation() {
  return (
    <WorkspaceRail labelledBy="help-title">
      <WorkspaceHeader eyebrow="Reference" title="Help" titleId="help-title" />
      <nav aria-label="Help topics" className={`${workspaceClasses.list} help-navigation`}>
        <a className={workspaceClasses.row} href="#provider-setup"><span><strong>Provider setup</strong><small>Shared requirements</small></span></a>
        <a className={workspaceClasses.row} href="#vllm-launch"><span><strong>vLLM</strong><small>Flags and feature gates</small></span></a>
        <a className={workspaceClasses.row} href="#llama-launch"><span><strong>llama.cpp</strong><small>Flags, slots, and cache lanes</small></span></a>
        <a className={workspaceClasses.row} href="#tensorfold-launch"><span><strong>TensorFold</strong><small>Setup, flags, and tokenizer requirements</small></span></a>
        <a className={workspaceClasses.row} href="#reasoning-controls"><span><strong>Reasoning</strong><small>Effort and token budgets</small></span></a>
        <a className={workspaceClasses.row} href="#telemetry"><span><strong>Telemetry</strong><small>Cache and provider metrics</small></span></a>
        <a className={workspaceClasses.row} href="#maintenance-status"><span><strong>Maintenance</strong><small>Failures, recovery, and execution status</small></span></a>
      </nav>
    </WorkspaceRail>
  )
}

export function HelpView() {
  return (
    <WorkspaceFrame labelledBy="help-title" railLabel="Help topics" view="help" rail={<HelpNavigation />}>
      <WorkspaceContent label="Harness help">
        <WorkspaceHeader eyebrow="Provider compatibility" title="Run providers with full Harness support" titleId="help-content-title" meta="Use flags supported by the exact server build and parsers appropriate for the served model." />
        <WorkspaceBody as="article" className="help-content" labelledBy="help-content-title" scrollFocusable>
          <section className={workspaceClasses.surface} id="provider-setup">
            <WorkspaceSurfaceHeader title="Provider setup contract" description="Harness probes capabilities, but server launch policy still controls what is available." />
            <p>Serve the OpenAI-compatible API at the Base URL configured in Settings. The model catalog, health endpoint, exact tokenizer/template endpoint, chat completions, and any embedding endpoint you select must be reachable from Harness.</p>
            <p>Set the runtime context limit to the capacity that the server can actually sustain. Harness uses provider metadata for admission and compaction; a larger advertised value cannot create KV capacity.</p>
            <p>Tool and reasoning parsers are model-specific. An incorrect parser can return HTTP success while producing unusable tool calls or reasoning blocks.</p>
          </section>

          <section className={workspaceClasses.surface} id="vllm-launch">
            <WorkspaceSurfaceHeader title="vLLM generation server" description="Full chat, tool, reasoning, cache reuse, and telemetry support." />
            <KeyboardScrollable as="pre" label="vLLM launch flags"><code>{vllmCore}</code></KeyboardScrollable>
            <dl className="help-flag-list">
              <div><dt><code>--enable-prefix-caching</code></dt><dd>Enables engine-owned automatic prefix reuse. Harness does not send llama.cpp cache fields to vLLM.</dd></div>
              <div><dt><code>--enable-prompt-tokens-details</code></dt><dd>Adds cached-token details to OpenAI usage responses so Harness can record cache reads.</dd></div>
              <div><dt><code>--enable-per-request-metrics</code></dt><dd>Adds request timing and throughput metrics consumed by Harness telemetry.</dd></div>
              <div><dt><code>--enable-auto-tool-choice</code> and <code>--tool-call-parser</code></dt><dd>Required for automatic Harness tool selection. Choose the parser documented for the model.</dd></div>
              <div><dt><code>--reasoning-parser</code></dt><dd>Required when the model emits reasoning that should be separated from answer content.</dd></div>
              <div><dt><code>--max-model-len</code></dt><dd>Must describe the deployed runtime limit. Size KV memory and batching for that value.</dd></div>
            </dl>
            <p><code>--enable-tokenizer-info-endpoint</code> is optional. Harness can probe <code>/tokenize</code> without it; enabling it exposes tokenizer and template metadata and can make discovery more direct.</p>
            <p>Structured-output backend settings, multimodal limits, chunked prefill, speculative decoding, KV dtype, and sampling defaults depend on the model and hardware. They are deployment choices rather than universal Harness requirements.</p>
          </section>

          <section className={workspaceClasses.surface} id="llama-launch">
            <WorkspaceSurfaceHeader title="llama.cpp generation server" description="Full chat and tool support with isolated foreground and maintenance cache lanes." />
            <KeyboardScrollable as="pre" label="llama.cpp launch flags"><code>{llamaCore}</code></KeyboardScrollable>
            <dl className="help-flag-list">
              <div><dt><code>--jinja</code></dt><dd>Required for tool-aware model chat templates and template arguments.</dd></div>
              <div><dt><code>--ctx-size</code></dt><dd>Total runtime context across slots. With two isolated slots, reserve enough KV capacity for both.</dd></div>
              <div><dt><code>--parallel 2</code>, <code>--kv-unified-per-slot</code>, and <code>--no-kv-unified</code></dt><dd>Provide one fixed slot for main conversations and one for goal, compaction, memory, skill, and subagent work. Harness discovers <code>total_slots</code> from <code>/props</code> and assigns <code>id_slot</code>.</dd></div>
              <div><dt><code>--reasoning-format deepseek</code></dt><dd>Separates parsed reasoning into <code>reasoning_content</code>. Use the format supported by the model/build if it differs.</dd></div>
              <div><dt><code>--metrics</code></dt><dd>Enables Prometheus server metrics. The <code>/slots</code> endpoint must also remain enabled for slot inspection.</dd></div>
            </dl>
            <p>Harness sends <code>cache_prompt</code> per request. <code>--cache-ram 0</code> and <code>--no-cache-idle-slots</code> are appropriate when fixed live slots are the cache authority; they are not required for every deployment.</p>
            <p><code>--flash-attn</code>, KV types, batch sizes, GPU layers, speculative decoding, and model-specific media projection are performance and model compatibility choices.</p>
          </section>

          <section className={workspaceClasses.surface} id="tensorfold-launch">
            <WorkspaceSurfaceHeader title="TensorFold generation server" description="Configure the TensorFold plugin and check the capabilities of the installed server build." />
            <p>Select <strong>TensorFold</strong> in Settings. The Base URL can be the server root or its <code>/v1</code> API URL, such as <code>http://192.168.1.50:8888/v1</code>. Discover models and select the served model name.</p>
            <KeyboardScrollable as="pre" label="TensorFold launch command"><code>{tensorFoldCore}</code></KeyboardScrollable>
            <dl className="help-flag-list">
              <div><dt><code>--context</code></dt><dd>Sets the context capacity the server serves; Harness reads that configured value from the server. Reserve memory for the actual workload and concurrency.</dd></div>
              <div><dt><code>--thinking</code>, <code>--reasoning-effort</code>, and <code>--thinking-budget</code></dt><dd>Set the server's reasoning defaults, which a request can override. Effort accepts low, medium, high, and xhigh. Harness sends no budget for unrestricted reasoning, so the launch value applies, and disables thinking for its zero budget.</dd></div>
              <div><dt><code>--vision</code> and <code>--vision-max-images</code></dt><dd>Enable visual input for a supported model and set its image limit. The audited Flash-Next CUDA frontend supports image and video data URLs; video requires PyAV and retains native clip/frame limits. Optional <code>--vision-urls</code> enables public HTTP(S) media retrieval.</dd></div>
              <div><dt>Flash-Next CUDA prefix reuse</dt><dd>TensorFold keeps shared checkpoints keyed by exact token prefixes. Eviction, available memory, media input, and draft behavior constrain reuse. Foreground and background work share this cache.</dd></div>
              <div><dt>Backend-specific cache flags</dt><dd><code>--prompt-cache-gib</code>, <code>--spill-gib</code>, <code>--snapshot-dir</code>, and <code>--max-snapshots</code> configure MLX only. <code>--checkpoint-slots</code> does not configure the Flash-Next CUDA checkpoint cache.</dd></div>
            </dl>
            <p>Harness needs exact prompt counting and the template's thinking facts from <code>/v1/tokenize</code>, which the launcher in the TensorFold fork (<code>deploy/gb10/tensorfold_harness.py</code>) adds using native model, tool, template, and image/video preparation. TensorFold finds the chat template and other metadata stored with the model; <code>--chat-template</code> is only an override.</p>
            <p>JSON-schema output, including Memory Wiki curation, requires the optional grammar dependency in the server image. No launch flag enables the tokenizer or installs grammar support. Tool calling and required private-function submissions use the native API.</p>
            <p>TensorFold reports cached input tokens and native prefill/decode timings after each call; servers with stats v2 also report time to first token, queue time and request preparation. Those final metrics are separate from live progress, which foreground turns request with <code>return_progress</code> and which a server without it ignores. Its prompt cache is controlled by the engine; Harness's background reuse switches do not disable it per request. vLLM's auto-tool-choice, parser, and token-metrics launch flags do not apply.</p>
            <p>Harness marks goal, compaction, memory, skill-learning, private-submission and subagent requests <code>priority: "background"</code>, so TensorFold serves foreground conversation turns first. Background replies stay identical, but can take longer while foreground work runs. When TensorFold reports statistics, skill learning, idle goal observation and memory work also wait while it is busy, for at most ten minutes per job type before one job is sent anyway.</p>
          </section>

          <section className={workspaceClasses.surface} id="reasoning-controls">
            <WorkspaceSurfaceHeader title="Reasoning controls" description="Harness keeps prompt measurement and generation on the same request contract." />
            <p>For vLLM and llama.cpp, Harness probes known effort values through tokenizer/template rendering and only offers stable, distinct values for the selected model. A selected value is sent as top-level <code>reasoning_effort</code> during exact counting and generation.</p>
            <p>Normal conversations use <code>-1</code> for an unrestricted reasoning token budget. Goal, compaction, memory, and skill requests use their bounded runtime policy. Harness translates the shared budget to <code>thinking_token_budget</code> for vLLM and <code>thinking_budget_tokens</code> for llama.cpp.</p>
            <p>TensorFold uses the launcher's exact tokenizer for the same rendering probes and sends <code>reasoning_effort</code> with both counting and generation. Only stable, distinct renderings are offered; protocol names that the model maps to the same effort do not create extra choices. Its request budget field is <code>thinking_budget</code>.</p>
          </section>

          <section className={workspaceClasses.surface} id="telemetry">
            <WorkspaceSurfaceHeader title="Cache and request telemetry" description="Telemetry absence is reported as unknown rather than zero." />
            <p>vLLM needs <code>--enable-prompt-tokens-details</code> for cached-token usage and <code>--enable-per-request-metrics</code> for per-request timings. llama.cpp reports request usage in its OpenAI response and exposes server counters with <code>--metrics</code>.</p>
            <p>TensorFold supplies <code>usage.prompt_tokens_details.cached_tokens</code> and native <code>tensorfold.prefill_s</code> and <code>decode_s</code> values. Its native <code>decode_tps</code> is optional. Harness converts reported seconds to milliseconds and shows the counts and timings from the latest provider call, separately from totals accumulated across a run.</p>
            <p>Client-observed TTFT measures time from Harness dispatching the request to the first meaningful text, reasoning, or tool-call output. It includes network and provider waits and is separate from a provider's native TTFT. Derived input/output rates are backend-computed phase averages using that same call's counts and positive phase durations; derived input excludes cached tokens. They remain separate from native rates and are omitted when the required counts or durations are unavailable.</p>
            <p>Cached tokens still occupy the context window. Cache reuse improves latency; it does not change admission or compaction arithmetic.</p>
          </section>

          <section className={workspaceClasses.surface} id="maintenance-status">
            <WorkspaceSurfaceHeader title="Maintenance and execution status" description="Accepted work and absent metrics are not proof of success." />
            <p>Chat reports context-maintenance failures even when prompt measurement fails before a summary record can be created. The original context remains authoritative; a resolved notice is separate from an active error. TensorFold fragment planning uses native-template-valid windows containing a retained real user query, while final admission still measures the complete request exactly.</p>
            <p>The Runtime inspector separates finite jobs from indefinite services, shows queue capacity, and distinguishes dispatch from application readiness. Verify a server's HTTP endpoint before browser navigation. A cancelled or failed command can still hold capacity until owned processes are confirmed stopped; Confirm stopped processes retries cleanup, never the command.</p>
            <p>Memory Wiki → Memory status lists, under Conversation search index, the messages set aside after indexing failures, separately from Wiki curation. Large llama.cpp projections use bounded native-token windows without silently clipping the source to fit. Correct the cause before selecting failed sources for recovery. An acknowledged recovery schedules work; refresh failures must not cause automatic write replay.</p>
            <p>Memory Wiki → Memory status shows when Dreaming next reviews each conversation and why not sooner, the memory request queue and Wiki consolidation. You can send a request to remember, correct or forget something there or from any Wiki page; the curator applies it. The queue keeps curation requests pending, without spending their attempt budget, while the curator provider is unavailable; they retry at most every 15 minutes until it recovers. Other curation failures end after five attempts. <strong>Requeue failed curation requests</strong> schedules up to 100 of them with a fresh budget in their original order; recall-suppressed or already-active duplicates stay failed. Acknowledgement is not completion.</p>
          </section>
        </WorkspaceBody>
      </WorkspaceContent>
    </WorkspaceFrame>
  )
}
