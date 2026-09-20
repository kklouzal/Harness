import {
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
} from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'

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

function HelpNavigation() {
  return (
    <WorkspaceRail labelledBy="help-title">
      <WorkspaceHeader eyebrow="Reference" title="Help" titleId="help-title" />
      <nav aria-label="Help topics" className={`${workspaceClasses.list} help-navigation`}>
        <a className={workspaceClasses.row} href="#provider-setup"><span><strong>Provider setup</strong><small>Shared requirements</small></span></a>
        <a className={workspaceClasses.row} href="#vllm-launch"><span><strong>vLLM</strong><small>Flags and feature gates</small></span></a>
        <a className={workspaceClasses.row} href="#llama-launch"><span><strong>llama.cpp</strong><small>Flags, slots, and cache lanes</small></span></a>
        <a className={workspaceClasses.row} href="#reasoning-controls"><span><strong>Reasoning</strong><small>Effort and token budgets</small></span></a>
        <a className={workspaceClasses.row} href="#telemetry"><span><strong>Telemetry</strong><small>Cache and provider metrics</small></span></a>
      </nav>
    </WorkspaceRail>
  )
}

export function HelpView() {
  return (
    <WorkspaceFrame labelledBy="help-title" view="help" rail={<HelpNavigation />}>
      <WorkspaceContent label="Harness help">
        <WorkspaceHeader eyebrow="Provider compatibility" title="Run providers with full Harness support" meta="Use flags supported by the exact server build and parsers appropriate for the served model." />
        <WorkspaceBody as="article" className="help-content">
          <section className={workspaceClasses.surface} id="provider-setup">
            <WorkspaceSurfaceHeader title="Provider setup contract" description="Harness probes capabilities, but server launch policy still controls what is available." />
            <p>Serve the OpenAI-compatible API at the Base URL configured in Settings. The model catalog, health endpoint, exact tokenizer/template endpoint, chat completions, and any embedding endpoint you select must be reachable from Harness.</p>
            <p>Set the runtime context limit to the capacity that the server can actually sustain. Harness uses provider metadata for admission and compaction; a larger advertised value cannot create KV capacity.</p>
            <p>Tool and reasoning parsers are model-specific. An incorrect parser can return HTTP success while producing unusable tool calls or reasoning blocks.</p>
          </section>

          <section className={workspaceClasses.surface} id="vllm-launch">
            <WorkspaceSurfaceHeader title="vLLM generation server" description="Full chat, tool, reasoning, cache reuse, and telemetry support." />
            <pre><code>{vllmCore}</code></pre>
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
            <pre><code>{llamaCore}</code></pre>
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

          <section className={workspaceClasses.surface} id="reasoning-controls">
            <WorkspaceSurfaceHeader title="Reasoning controls" description="Harness keeps prompt measurement and generation on the same request contract." />
            <p>For vLLM and llama.cpp, Harness probes known effort values through tokenizer/template rendering and only offers stable, distinct values for the selected model. A selected value is sent as top-level <code>reasoning_effort</code> during exact counting and generation.</p>
            <p>Normal conversations use <code>-1</code> for an unrestricted reasoning token budget. Goal, compaction, memory, and skill requests use their bounded runtime policy. Harness translates the shared budget to <code>thinking_token_budget</code> for vLLM and <code>thinking_budget_tokens</code> for llama.cpp.</p>
          </section>

          <section className={workspaceClasses.surface} id="telemetry">
            <WorkspaceSurfaceHeader title="Cache and request telemetry" description="Telemetry absence is reported as unknown rather than zero." />
            <p>vLLM needs <code>--enable-prompt-tokens-details</code> for cached-token usage and <code>--enable-per-request-metrics</code> for per-request timings. llama.cpp reports request usage in its OpenAI response and exposes server counters with <code>--metrics</code>.</p>
            <p>Cached tokens still occupy the context window. Cache reuse improves latency; it does not change admission or compaction arithmetic.</p>
          </section>
        </WorkspaceBody>
      </WorkspaceContent>
    </WorkspaceFrame>
  )
}
