# Development and verification

## Repository map

| Path | Responsibility |
|---|---|
| `src/Harness.Server/` | Core/API, concrete stores and readers, provider/channel adapters, hosted work and execution control. |
| `src/Harness.Server/Companion/` | Device identity, certificates, the device router and trust lifecycle ([Native companion](companion.md)). |
| `src/Harness.Companion/` | The native companion's Rust workspace and the wire protocol source. |
| `src/Harness.ExecLauncher/` | Native command and PTY supervision/confinement. |
| `src/Harness.BashParser/` | Native tree-sitter-bash shim for shell deny rules (built by `scripts/build-bash-parser`). |
| `src/Harness.CloakAdapter/` | SDK messaging and voice bridge with pinned dependencies. |
| `src/Harness.EsphomeAdapter/` | Encrypted ESPHome voice bridge, audio capture and device playback acknowledgements. |
| `src/Harness.BrowserRuntime/` | Pinned Playwright distribution. |
| `src/Harness.StorageHelper/`, `src/Harness.StorageContracts/` | Privileged storage-mount helper for remote project shares and its shared validation/wire contract. |
| `web/` | React/Vite client and frontend tests. |
| `tests/` | Deterministic, HTTP, provider, database and execution regression fixtures. |
| `scripts/` | Checked-in native/UI/test-database helpers. |
| `deploy/` | The web container's NGINX configuration, Compose initialization, the single-machine `harness` command and its overlay, and the Kubernetes base, components, site and runbook. |
| `docs/` | Maintained guides and route/configuration references. |

Keep the modular monolith. Consolidate concrete identical policies, not merely similar-looking code with different scope, locks, lifetime, credential or failure semantics. Do not edit third-party packages or delete sparse-reference native/ABI members without verifying their external contract. Runtime providers receive compact component instructions and source data, not the documentation corpus.

## Toolchain and workspace

The server targets .NET 10 LTS. Install SDK 10.0.405, selected exactly by `global.json`, and use Node.js 24 LTS, npm 12.2.3 and exact npm lockfiles for supported builds. `global.json` also selects Microsoft Testing Platform, and the test project selects the xUnit runner. Every .NET image uses the ASP.NET 10.0.16 base image. The images use Node.js 24.24.0. Package files/Dockerfiles determine the current TypeScript and execution-image versions. Do not move the backend to a preview or non-LTS .NET release when updating dependencies.

Agent workspaces are a different environment from this repository’s host build. Keep commands at the intended project root, prefer bounded scripts with verified inputs, inspect actual toolchain availability, and preserve artifacts under the workspace. Do not repeatedly try system package installation in the read-only exec image. See [Execution](execution.md).

## Model-facing tool discovery

`HarnessToolCatalog` is the single foreground definition source. The base normal role receives 36 tools, [`ledger`](coding.md#the-task-ledger) among them; its form has fewer fields than a coding lead's, which takes its place. A conversation that can reach a device also receives the [node parameters and device tools](execution.md#nodes), a dimension of the catalog like the language tools; node names never appear in schemas. A subagent member receives 33: `subagent`, `yield_until` and `ask_user` are omitted and `team` is added, because a member delegates only when it was created below the *Maximum nesting depth* (it then keeps `subagent`: 34 tools), waits with `team wait` and asks its parent with `team send` ([Subagents](execution.md#subagents)). A current eligible Cloak binding adds `cloak_user`, `cloak_streams` and `cloak_capture` to that conversation's effective catalog (and `cloak_music` for a voice channel), an account with an enabled [SSH host](ssh.md#what-the-agent-gets) adds `ssh` last, and an installed [language pack](language-packs.md#diagnostics-and-code_navigate) adds `diagnostics` and `code_navigate` to every conversation's (one stable list per role, binding, coding and pack combination). A coding conversation adds `git_inspect`, `git_checkpoint` and `git_sync` after the base tools (its subagent children add `git_inspect` only), and its system prompt gains one coding block from `CodingOverlay.EffectiveSystemPrompt`, the single prompt derivation used by assembly, counting readers and the continuation fingerprint ([Coding projects](coding.md#agent-git-tools-and-the-coding-overlay)). Its optional `intent` (one value, `request_build_mode`) is part of that one schema in every conversation, so no catalogue differs by mode; the runtime refuses it with a failed receipt outside a coding conversation's own run in Plan mode ([Plan mode](coding.md#plan-mode)). Runtime guards remain authoritative even if a model emits a name absent from its current catalog.

HTTP generation and exact template/tokenizer requests receive the same effective definitions, descriptions and schemas. Native Codex advertises them as eager `dynamicTools` on thread creation; Claude Code receives them through the Harness-owned MCP server. Continuation fingerprints include tool descriptions and role-specific definitions. Changed descriptions can therefore select a fresh compatible context at normal subsequent admission. This is not an in-flight tool reload or a new restart mechanism.

Tool media remains transient, separate from durable receipt text. Image, video and raw WAV admission uses the selected provider/model's actual supported input path, and exact counting receives the same media as generation. Missing audio metadata on a supported HTTP provider requires an actual multimodal tokenizer admission; a model name alone proves nothing. A definitive mixed-modality rejection may qualify the visual and audio subsets on that same model. Temporary failures and budget failures do not establish modality incompatibility. Retain captured artifacts and explicit preparation/admission diagnostics when only part of the media can be supplied; never substitute STT for sound or select another model implicitly.

The vLLM video-plus-WAV path relies on its documented default `use_audio_in_video=false`: the separate WAV contains the same recording as the MP4 soundtrack. A serving configuration that forces embedded video-audio extraction needs integration qualification before use with this path; Harness does not inject a model-specific processor override. Raw WAV input is bounded, validated uncompressed PCM/IEEE float. Saved video audio is decoded without project-side resampling or downmixing, and ambiguous audio tracks leave usable video available with an explicit audio preparation diagnostic.

Descriptions lead with concrete use cases and distinguish neighboring tools: procedures versus remembered facts, interactive versus one-shot execution, visual inspection versus file delivery, and scheduled jobs versus pausing the present conversation. Keep their actionable limits and failure boundaries, but avoid advertising a catalog of warnings without saying what to do. Do not require a tool call for every answer or promote raw call counts as task success. Retain the recurring prompt budgets and the unchanged schema validators when improving wording.

When expected use is missing, inspect the actual request/model/role and latest continuation fingerprint first, then the matching tool receipt. A published definition does not prove a model chose it; a call does not prove successful execution. Disabled/Shadow Skills, an unavailable image/speech default, unsupported visual input, incomplete source evidence and child restrictions are separate causes—not problems to solve by promising capabilities in prose. Automatic skill delivery is not exhaustive; `skill_lookup` remains useful when the operation or obstacle changes.

The six private functions are separate: `submit_skill_discovery`, `submit_skill_candidate`, `submit_skill_review` and `submit_skill_usage_review` belong to their respective learning stages, and `submit_skill_recurrence` and `submit_skill_duplicate` to the confirmation decisions (does a run carry out a Learning skill's procedure; do two skills describe the same one). Other text/JSON completion workflows do not inherit foreground tools. Inspect their private learning audit records rather than assuming absence from foreground tool history means they were not used. Keep the fixed single-function choice policy and private feedback loop; exposing these tools to the main agent would not improve discovery.

Selected [MCP tools](mcp.md) are the one dynamic family: they are not in `HarnessToolCatalog`'s static lists, follow the built-in tools in a run's catalogue, come only from the run's claim-time snapshot (`McpRunCatalog`), and carry `HarnessToolDefinition.Mcp`. Every site that compares, counts or fingerprints a catalogue uses that same per-run list and compares it structurally (`HarnessToolCatalog.StructurallyEqual`), never by reference; the static `ReferenceEquals(..., All)` shortcuts remain valid only because a run without MCP tools (or Cloak, coding or language tools) still uses the cached list itself. The schema rule below applies to them through [normalization](mcp.md#schemas); a tool that cannot satisfy it is never advertised. `ToolAdvertisingTests` counts cover the static catalogues; the dynamic family is covered by `McpUnitTests`.

Give every tool parameter one top-level JSON `type`, also when `anyOf`/`oneOf` refines its values (for example `exec.timeout_seconds`: `type: integer` plus its `-1`/range branches). Qwen-style XML tool calls carry each argument as text; TensorFold's parser (and similar schema-typed XML parsers) types that text only from the parameter's top-level `type`, so an untyped union arrives as a JSON string (`"60"`).

`HarnessToolDefinition.RequiresStrictArguments` defaults to true. TensorFold alone honors an explicit false for an executable tool whose authoritative parser admits arguments before effects and returns a matching failed receipt for invalid input. Every foreground tool now opts out: tools with string-length constraints because TensorFold's strict schema subset cannot enforce those keywords, and the small lookup and job tools (`context_status`, `memory_list`, `memory_get`, `cron_list`, `exec_status`, `exec_cancel`, `cloak_streams`) because one strict tool puts the whole request under a decoder grammar, which costs decode speed. Their full schemas and runtime bounds remain unchanged, and Playwright's nested uniqueness checks also remain in its parser. A new foreground tool should opt out the same way once its parser is audited; `TensorFoldToolStrictnessTests` pins the list. Every private submission function and JSON completion keeps strict decoding. This selection travels unchanged to child catalogs, generation, exact counting and runtime-system probes, and changes TensorFold's continuation fingerprint. Other providers retain their existing strict requests. Do not remove schema constraints or retry a refused strict request with weaker settings.

The memory curator's operation schema uses `anyOf` for the upsert/delete alternatives. Both branches require different `action` constants, so no input can satisfy both; this preserves the former `oneOf` contract while allowing strict decoders that support `anyOf`. All fields, required sets, runtime receipt validation and mutation guards remain unchanged.

`ToolCallNormalizer` admits every foreground call before the tool's own parser, driven only by the advertised schema. It makes unambiguous corrections: an exact JSON literal sent as a string (`"60"`, `"true"`) for a parameter whose schema admits no string; an enum value differing only by case or surrounding whitespace from exactly one advertised value; a declared argument alias (`ToolArgumentAliases`, registered from a tool's `ArgumentAliases` member; alias plus canonical is an error); a near-miss tool name (case, `-`/`_`, plural/singular) of exactly one tool in the caller's role catalog, run only if that tool's parser then accepts the arguments; and `desktop_act` action spellings with one meaning (`DesktopActionAliases`: op `type` with text is `text`, `double_click` is `click` with count 2, `press` of one key is `key_chord`, and a key op's single `key` is `keys`; an action carrying a field the mapped op would ignore, such as `modifiers` on a pressed key or a position to type at, is not mapped), while a spelling with more than one reading is refused, naming the op to use, before any input. Free strings (paths, URLs, commands, content) are never rewritten, and tool parsers stay authoritative for everything else. Each correction adds one `harness_note` (or a trailing line for non-object results) to the model-facing result. `tool_executions.provider_tool_name`/`provider_arguments_json` hold the executed form, which every projection re-parses (for example `ask_user` questions, whose parser therefore still reads the form with one question that older rows hold); `provider_received_tool_name`/`provider_received_arguments_json` keep the provider's originals, which replay, compaction and provider translation present, and `provider_correction_note` keeps the note.

<a id="task-ledger-trials"></a>**Task ledger trials.** The bench compares wordings and arms of the [task ledger](coding.md#the-task-ledger) through environment variables that only a test process sets (`TaskLedgerTrial` in [`TaskLedgerTexts.cs`](../src/Harness.Server/TaskLedgerTexts.cs)). They are no settings; an installation leaves them unset and gets the first value, and so does an unknown value.

| Variable | Values | What it changes |
|---|---|---|
| `HARNESS_TEST_LEDGER_NUDGE` | `always`, `items`, `none` | The sentence before the user's message: always, only with something on the ledger, or never. |
| `HARNESS_TEST_LEDGER_MOMENT` | `reply`, `turn` | The moment it names: before the reply, or before the end of the turn. |
| `HARNESS_TEST_LEDGER_LIST` | `on`, `off` | Whether a summary ends with the user's messages. |
| `HARNESS_TEST_LEDGER_FOLLOW_UP` | `progress`, `off`, `open` | What sends a chat on: a part newly done, nothing, or once also open parts alone. |

`ToolAdvertisingTests` covers every tool's selection example, real parser entry points, HTTP generation/counting equivalence, native adapter definitions, child restrictions and private-stage isolation. These are transport/contract regressions, not proof of live-model preference. For a deployment, compare representative tasks requiring the missing tool with tasks whose answer is already present, using the actual selected model/template. Check correct selection, arguments and outcomes, not indiscriminately higher usage.

## Model-facing tool failures

When a received tool call fails, return its failure through the matching tool response with the specific reason and applicable corrective action. Admission failures shared by all tools have one central form: invalid or cut-off JSON (with position, or the received byte count), a call the provider was still writing when it reached its output limit (`finish_reason` `length`; never run, even when its JSON looks complete), a non-object document, a repeated property, an undeclared property (with the replacement or accepted names), an unknown tool (with the closest advertised names), and arguments above the 64 KiB per-call transport limit (the call is answered, none of its text is kept, and the tool's per-call text limits are named) instead of failing the run. Preserve the call identity, sibling responses, and original failure status through persistence, replay, compaction and provider translation. A follow-up user message must not substitute for that receipt. Dispatch policies (deny rules, see [Execution](execution.md#deny-rules)) refuse through the same receipt path, before the tool runs, with the rule, construct and suggested rewrite. Use `PrivateToolFeedback` for private model workflows; its replay metadata preserves the original call when provider templates require normalized IDs or safe argument placeholders.

Native Codex applies the same oversized-argument admission: its callback carries a bounded omission placeholder and the received UTF-8 byte count into Core, which persists a failed receipt and leaves the turn available for a smaller call. This metadata stays local to Harness; the pinned app-server response remains `contentItems` plus `success: false`. Missing arguments, unusable call identities and duplicate IDs remain protocol failures.

Recovery belongs to the workflow that owns the operation. Keep attempts, deadlines, input bounds and usage accounting explicit; validate before mutation, and distinguish correctable submissions from cancellation, provider failures and uncertain side effects. Do not fabricate a tool response when no trustworthy call was received.

A tool may accept a non-canonical argument only when it has exactly one meaning and cannot widen scope (for example a bare memory UUID, an empty optional hint, an explicit-offset timestamp). It reports the canonical form in one short `note` on the successful result (`ToolResultNote`); destructive or security-relevant input stays strictly validated. Type coercion and argument-name aliases (`ArgumentAliases`) are not per-tool parser logic.

A result that carries stored text (memories, messages, skills) is written with `ModelInputJson.SerializeStored`: letters of every language stay readable, which costs the model far fewer tokens than `\uXXXX`, control characters stay escaped, and `<` is escaped so that no stored text reads as a chat template's markup.

New user requests, task guidance, historical evidence submitted to a separate summarizer, and later notifications for previously accepted background work have their own input contracts. They do not replace the original tool response. For Chat Completions visual attachments, retain the textual tool receipt before adding the provider's separate visual input.

### Tool calls returned as text

An OpenAI-compatible server parses tool calls out of the model's text. When its parser rejects an envelope—for example TensorFold's Qwen XML parser after a repeated `<tool_call>` opener—the turn arrives with that markup as ordinary content, no structured call and `finish_reason` stop. Core must not accept it as the run's answer. `TextualToolCall` recognizes, after trimming, a reply that is or ends with one or more native envelopes inside `<tool_call>` tags: Qwen XML (`<function=NAME>` followed only by `<parameter=…>…</parameter>` blocks) or the JSON `{"name":…,"arguments":…}` object, tolerating only repeated openers/closers and a missing final closer. Prose may come before them ("I'll run this next:"). Envelopes that anything follows, such as a closing code fence or a sentence, are an example in an ordinary answer.

What the markup says does not decide whether it is a call:

- **A tool that does not exist** (or is not advertised to this run) is a common reason for a server to leave a call as text. The correction then names it and the closest advertised tools, as the result of a structured call to an unknown tool does.
- **Broken markup.** A reply that is only tool-call markup, but not readable (a mangled or missing tag, no name, cut off in the middle), is answered with "broken markup" and no tool name. For envelopes, the reply opens with `<tool_call>` and either ends with `</tool_call>` or has no closer at all; after prose, markup or JSON follows the last opener and the closer ends the reply; without its opener, which Qwen's coder models can leave out, it is a whole `<function=…>…</function>`. For DSML, see below.

It also recognizes DeepSeek's DSML block ([`DsmlToolCallBlock.cs`](../src/Harness.Server/DsmlToolCallBlock.cs)), in the V4.1 form shown here and in V4's, which has no space after the second bar and names the outer tag `tool_calls`:

```text
<｜DSML｜ calls>
<｜DSML｜ invoke name="file_read">
<｜DSML｜ parameter name="path" string="true">src/a.py</｜DSML｜ parameter>
</｜DSML｜ invoke>
</｜DSML｜ calls>
```

- **Spacing.** Any white space, or none, is accepted after the second bar and between tags, because wrong spacing is one reason a server rejects a block. A block can hold several invokes.
- **Prose before it.** A complete block that ends the reply counts after ordinary prose too, also when that prose leaves a quote, a backtick or a code fence open: a server that skips quoted text can then take the real call for an example.- **Examples.** A block that anything follows is an ordinary answer. That covers one in a closed code fence (the closing fence follows it), in quotes, or in the middle of an explanation. So is a sentence that only names the tags.
- **Broken blocks.** DeepSeek also mixes up its own format: in production (December 2026) it called a tool `read`, wrote `file_read` as the name of a parameter that it never closed, and the run ended with that text as its answer. Markup that ends the reply, or is the whole reply cut off, therefore counts even when it is no readable block, also with other bars, other letter case, another outer name (V3.2's `function_calls`), no outer opener, or inner tags without the marker.
- **Missing closer.** The outer closing tag may be missing, reported as a defect, only when the block is the whole reply.
- **Values.** A parameter value can itself hold DSML, even a whole block. A value ends at the first closing tag from which the rest of the reply still reads as the block. This is settled in one pass over the tags, so a large reply costs linear time.

A recognized call is never executed. Text can echo tool-call markup from web pages or tool output, so executing it would add a second, unvalidated instruction channel beside structured calls. Instead the deferred-tool run loop keeps the reply (and its reasoning) as a normal nonterminal assistant message and appends one `[Harness runtime correction]` that names the tool, when there is one, and the recognized defect, states that nothing was executed, and asks for the call through the tool interface (for `<tool_call>` markup, with one envelope per call) or a normal answer. It never echoes arguments. The run continues with the next provider turn and is not marked complete in between. From the third reply in a row whose calls could not run, the correction is plainer and shows a correct call; the tenth keeps the reply, fails the run with an actionable error, and logs a warning with the run ID and tool names only ([the rule](providers.md#bad-tool-calls)). Native Codex and Claude Code receive calls through structured app-server items and MCP requests respectively, so their inline paths parse no text-channel tool envelopes.

The correction is not a fabricated tool receipt or user request. The output-limit continuation and step-limit notices of the [run loop](providers.md#run-loop-recovery-and-limits) use the same mechanism with their own receipts. It uses the existing Harness-authored input append (`conversation_input_appends` origin `internal_wake`, receipt `textual_tool_call_correction:<assistant message id>`), committed in the same transaction as the reply. It is stored with the run's input message and follows the reply as user-role input, live and in every [rebuilt prompt](execution.md#requests-start-with-what-was-sent); the UI shows it inside the run's input message under its `[Harness runtime correction]` label, and a compaction summary reads it there. Skill evidence treats that span as a Harness notice, not user intent. Its wording does not depend on that position. Fix the provider parser or template for the actual cause; this check only keeps the failure visible and recoverable.

## Verification

Run from the repository root on the actual intended checkout. The backend suite's manifest tests render the home site with `kubectl kustomize`, so `kubectl` must be on `PATH`. Install the JavaScript dependencies first (`npm ci` in `web/`, `src/Harness.CloakAdapter/` and `src/Harness.BrowserRuntime/`; CloakBridgeLifecycleTests drive the actual Cloak SDK). The gate checks those installs before it builds: when one a selected check needs is missing or older than its `package-lock.json`, it stops and names it; `--install` runs `npm ci` there first instead. For the ESPHome check, install `src/Harness.EsphomeAdapter/requirements.txt` with `python -m pip install --require-hashes -r src/Harness.EsphomeAdapter/requirements.txt` in a separate environment and select that interpreter with `HARNESS_ESPHOME_TEST_PYTHON`. The gate uses `python3` when that variable is unset. Then one command runs the whole gate:

```bash
node scripts/gates.mjs                 # local disposable PostgreSQL
node scripts/gates.mjs --db kubernetes # the cluster test database
```

It restores and builds once, then runs the backend suite and the web checks (`scripts/run-web-checks.mjs`: web unit tests, the production build and every `test:*` browser smoke, two at a time) beside each other, with the light checks below sharing two more slots. Each check writes its full output to its own log, and the summary lists every check with its exit status and duration. The gate fails when any check fails or a prerequisite is missing; `--db none` skips the database tests and is reported as incomplete.

`scripts/run-web-checks.mjs` builds the production app once with `scripts/web-build-fixture.mjs`, makes the output read-only and passes it to the smokes that use exactly that build in `HARNESS_WEB_PREBUILT`; a smoke run alone builds its own. Long smokes run their independent sections, each in its own browser context, up to three at a time (`scripts/smoke-pool-fixture.mjs`); `HARNESS_SMOKE_CONCURRENCY=1` runs them one at a time, for debugging.

Testing is tiered:

- While developing, run what the change can affect: `--filter-class Harness.Server.Tests.SomeTests` on the backend test application (`tests/Harness.Server.Tests/bin/Debug/net10.0/Harness.Server.Tests`, under `scripts/with-local-test-postgres` for database tests), a single smoke with `npm run test:NAME` in `web/`, or `node scripts/gates.mjs --changed`, which runs only the checks the files changed since the merge base with `master` can affect (only the changed test classes when only backend test files changed). `--only REGEX` selects checks by name, and `--backend-args` passes arguments to the backend test application. A targeted run is not a release gate.
- Before a release, run the full gate once on the integrated revision, with `--db kubernetes`.

The gate runs these, which can also be run one by one:

```bash
dotnet restore Harness.slnx
dotnet build Harness.slnx --no-restore
(cd src/Harness.CloakAdapter && npm ci)  # CloakBridgeLifecycleTests drive the actual SDK
dotnet test --solution Harness.slnx --no-build
dotnet format Harness.slnx --verify-no-changes --no-restore
bash scripts/test-exec-launcher
node scripts/generate-playwright-owner-protocol.mjs --check
node scripts/test-fetch-pinned-archive.mjs
node scripts/test-upload-proxy.mjs
node scripts/test-web-compression.mjs
node scripts/test-web-proxy-key.mjs
node scripts/test-companion-proxy.mjs
node scripts/generate-companion-protocol.mjs --check
bash scripts/check-deploy-render
bash scripts/test-harness-cli
bash scripts/test-harness-windows
(cd web && npm ci && npm test && npm run build)
(cd src/Harness.CloakAdapter && npm ci && npm test)
python3 -m unittest discover -s src/Harness.EsphomeAdapter -v
HARNESS_PROXY_KEY=$(openssl rand -hex 32) docker compose config --quiet
git diff --check
```

Linux/GCC headers are required for native launcher checks. On Linux the server build also compiles the shell deny-rule parser (`scripts/build-bash-parser`, see [Execution](execution.md#deny-rules)) into `artifacts/native/` when its inputs change; the first build needs a C compiler, curl 8.4+ and HTTPS access to the two pinned GitHub archives, which are then cached there. Parser tests use that library and fail, not skip, when it is missing. Run `scripts/test-exec-launcher` from a checkout outside `/tmp` and `/dev/shm`: confined commands may write those trees, so a proof fixture beneath them is forgeable and the script refuses to start. For the same reason its sandbox-policy fixtures (worktree build/plan rules, project scoping, link and `..` refusal, git mode) and the managed-sandbox confinement tests create their layouts inside the checkout; the managed tests skip with that reason in a `/tmp` checkout. Complete frontend tests require the pinned React packages; missing-module load errors are not passing or skipped assertions. A supplemental TypeScript syntax check does not replace the project’s actual compiler/build.

The upload-proxy check requires an existing `nginx` executable (or
`HARNESS_TEST_NGINX_EXECUTABLE`) and uses ephemeral loopback listeners and an owned
temporary configuration. It verifies the checked-in proxy's exact multipart body
bound, including chunked overflow; it does not upload to production or certify
attachment persistence. Missing NGINX is a failed prerequisite, not a passing test.

`scripts/test-web-proxy-key.mjs` uses the same isolated NGINX fixture to verify the
[proxy key](architecture.md#trust-boundaries): the entrypoint script renders only a valid key, every
proxied `/api` request reaches the upstream with exactly that key whatever copies the client sent,
and NGINX does not start without the rendered file. The upload and compression checks render a
fixture key with the same script. Compose validation needs `HARNESS_PROXY_KEY` set, because the
stack refuses to start without it.

`scripts/test-companion-proxy.mjs` needs a local Docker engine and OpenSSL. It runs the checked-in companion proxy configuration, key script and certificate watcher in the pinned `nginx:1.31.11-alpine` image, read-only and unprivileged like the Deployment, and the web configuration's TLS listener beside it. It verifies rejected handshakes before a certificate exists, optional client verification, replaced identity headers, a real WebSocket exchanging frames across `nginx -s reload`, a certificate renewal and a bad bundle, and the cross-certificate in the served chain. Missing Docker is a failed prerequisite.

`scripts/test-admission-policy [OVERLAY]` checks the owner-Pod admission policy in `deploy/kubernetes/base/execution.yaml`, as the home site (or the given overlay) renders it, before a release applies it (it is `failurePolicy: Fail`, so a mistake stops every owner Pod). It needs Docker, kubectl, jq, OpenSSL and the .NET SDK, and starts disposable etcd, kube-apiserver and kube-controller-manager containers (default v1.36.8, `HARNESS_ADMISSION_KUBERNETES_VERSION`). The policy must type-check with no warnings, the server's real owner and sign-in templates (written by the opt-in `OwnerRuntimeBoundaryTests.WritesPodTemplatesForTheAdmissionCheck`, with the images, node and host roots the policy pins) must be admitted, and a fixed list of variants must be denied. Run it after any change to the policy or to `OwnerPodTemplate`. `scripts/check-deploy-render [OVERLAY...]` renders every site overlay (`deploy/kubernetes/sites/*`) and fails on an unreplaced `SITE-VALUE-REQUIRED` or, outside `sites/home`, on any home-cluster value; run it after any manifest or `site.env` change.

`scripts/test-harness-cli` runs the backup, restore, upgrade, repair and naming steps of the single-machine command (`deploy/k3s/harness`) with the machine and the cluster replaced by shell functions: a failed step must not lose a backup, leave the server stopped or be reported as done. It needs only bash and coreutils, and installs nothing.

`scripts/test-harness-windows` checks the Windows installer (`deploy/windows/harness.ps1`) in Microsoft's PowerShell container: PSScriptAnalyzer without findings, including the rules that hold it to Windows PowerShell 5.1, and Pester tests with Windows, WSL and Linux replaced by functions. It needs Docker. It does not prove anything about Windows itself.

The server's companion stages build with `docker build --target companion-payloads -f src/Harness.Server/Dockerfile .`.

`scripts/test-web-compression.mjs` uses the same isolated NGINX fixture to verify the web proxy's
compression contract: hashed assets precompressed at build time (Brotli copies, and `gzip_static` for the rest), gzip for proxied API
JSON, and uncompressed, incrementally delivered `text/event-stream` responses.

The protocol generator checks managed constants against the authoritative native
browser-owner header. The archive-fetch check requires curl8.4+ and OpenSSL;
it uses generated loopback TLS certificates and private cache fixtures to verify
resumption, pinned digests, response bounds and failure cleanup. It makes no
public download or production trust-store change.

The native runtime integration check needs Linux, Node24, a local Docker engine,
permission to use it and set fixture UID1654 ownership (normally `sudo`), and a
matching locally built execution image. It uses only a generated disposable
container and fixture directories; no providers, existing volumes or Kubernetes:

```bash
sudo docker build --target exec-runtime -f src/Harness.Server/Dockerfile \
  -t harness-exec-runtime:local-audit .
sudo env HARNESS_TEST_EXEC_IMAGE=harness-exec-runtime:local-audit \
  node scripts/test-exec-runtime.mjs
```

It checks native owner-descriptor isolation, foreground timeout/disconnect/scope
joins, detached background isolation, [moving a running command to the background](execution.md#moving-a-running-command-to-the-background),
duplicate and delayed-request fencing,
worktree build/plan policies (commands, background logs, a terminal, and user
project terminals with window retention), the
sandboxed git runner (project setup, worktree commit, plan-mode read-only history,
subcommand/root admission), and deliberately killed supervisor quarantine. Destroying that exact test container
is required cleanup; it never treats killing a supervisor as child settlement.

`scripts/test-browser-runtime.mjs` uses the same fixture and image to qualify the managed Playwright owner (v2); `HARNESS_TEST_BROWSER_MODE=producer` separately qualifies the pinned producer on a reference image. `HARNESS_TEST_BROWSER_MODE=pause` qualifies the [pausing of unused pages](browser.md#runtime-and-ownership) and the image's browser defaults; it waits out the real two minutes.

`scripts/test-language-runtime.mjs` uses the same fixture to run the four shipped
language packs in that image (read-only tools mount, production 4 CPU / 5 GiB limits,
no network). It needs an installed tools root; the prerequisites and the env-gated
real-artifact tests are listed in [Language packs](language-packs.md#verification).

The remote-storage integration check (`scripts/test-storage-helper`) mounts real NFS and SMB
shares from disposable local server containers through a locally built helper image and checks
git, Landlock and the stalled-share failure contract; see
[Remote project storage](remote-storage.md#verification) for its prerequisites (root, Docker, the
host `nfsd` module) and command.

### Native companion

From `src/Harness.Companion`: `cargo test --workspace`, and `cargo clippy --workspace --all-targets -- -D warnings`, also with `--target x86_64-pc-windows-gnu`. Windows here is compile-only. `node scripts/generate-companion-protocol.mjs --check` from the repository root proves the wire definitions match [`protocol.json`](../src/Harness.Companion/protocol/protocol.json). Real desktop tests: [`crates/desktop/SELFTEST.md`](../src/Harness.Companion/crates/desktop/SELFTEST.md). No automated test opens [the Harness window](companion.md#the-harness-window) with a real web engine: when `crates/chat` changes, open it by hand on Windows and on Linux. One test changes the certificate store of the machine it runs on, so it is ignored by default: run `cargo test -p harness-companion-trust-helper --test helper -- --ignored` as root in a throwaway container of each supported distribution, never on your own computer. The proxy: `node scripts/test-companion-proxy.mjs`.

### Isolated PostgreSQL

The full backend integration suite requires a disposable **`harness_test`** database. Never use the production `harness` database or its `harness-postgres-client` secret. Without `HARNESS_TEST_POSTGRES`, database-backed facts are skipped and must be reported as such.

For everyday runs, use a local disposable database:

```bash
scripts/with-local-test-postgres \
  dotnet test --solution Harness.slnx --no-build
```

It starts (or reuses) the container `harness-local-test-postgres` from `pgvector/pgvector:0.8.7-pg17-bookworm`, pinned by digest (PostgreSQL 17.12 with pgvector 0.8.7, the cluster's versions), listening on an ephemeral `127.0.0.1` port with its data on a 16 GiB tmpfs and `fsync`, `synchronous_commit` and `full_page_writes` off (a stopped container, after a reboot for example, starts again empty and is set up again). It creates the same database, roles and extension as the cluster test database (`harness_test` owned by the `LOGIN`, `NOBYPASSRLS` role `harness_test`; the `NOLOGIN` role `harness_test_runtime` granted to it; `vector`), runs the command with `HARNESS_TEST_POSTGRES`, a fresh `HARNESS_TEST_SCHEMA` and `HARNESS_TEST_TEMPLATE_DATABASE` (an extension-only `harness_test_template` database the suite copies per test class; the local role gets `CREATEDB` for it), and drops every schema and database of that run afterwards. Separate checkouts and concurrent runs do not interfere: each test process holds a shared advisory lock on its run's name (`lrun_…`) and names its databases with a tag of its own, and every start drops the databases and schemas of runs no live process holds that lock for (a killed or crashed run's). It reports the free tmpfs space, warns when less than a full suite needs (about 6.5 GiB at its peak) is free, and refuses to start below 1 GiB. `scripts/with-local-test-postgres --remove` deletes the container. It needs Docker.

The Kubernetes test database is the fidelity option, for the release gate and whenever the cluster's configuration matters:

```bash
scripts/test-with-kubernetes-test-postgres
scripts/with-kubernetes-test-postgres \
  dotnet test --solution Harness.slnx --no-build
```

It lives on the same PostgreSQL instance as production Harness, so run one database test process at a time against it, and do not raise the suite's parallelism there.

The wrapper validates the test-only secret’s host, port, database, username and password selectors against its metadata, refuses the production secret, and supplies credentials to the validator over standard input rather than printing them. Use nonsecret namespace/secret-name overrides only when they select another deliberately provisioned test target. Do not place a test connection string in `.env`, shell startup, history or committed fixtures.

The suite runs test classes in parallel (`tests/Harness.Server.Tests/xunit.runner.json`: two classes per CPU thread, since most of a test's time is spent waiting on PostgreSQL, processes and timers); tests within a class run one at a time. Each test class gets its own schema, `HARNESS_TEST_SCHEMA` followed by a tag of the test process and a digest of the class name, created empty when the class first uses the database and dropped when the run ends (with `scripts/with-local-test-postgres`, a database of that name instead, copied with `CREATE DATABASE … TEMPLATE` from one the run migrated once; tests of the migration path migrate schemas of their own either way), so tests of work selection across every owner (queues, workers, retention) see only their own class's rows. Its sessions carry that schema name as `application_name`, so a barrier that waits for "a session blocked on X" filters on `application_name = current_setting('application_name')` (or on its own blocking pid) instead of matching another class's session. Tests of what exists once per instance use `InstanceScope.ConnectionString`, a second schema of the class's own that each test starts from empty. Tests that change process-wide state (environment variables such as `PATH`, the current directory) join the `Process environment tests` collection, which runs alone. A class must not depend on another class's rows or on running alone in the process. Large classes are split into nested test classes (for example `RunWorkerPostgreSqlTests+RunWorkerNodeCases`) that share the outer class's static helpers, so no single class holds up the end of the run. `node scripts/gates.mjs --db kubernetes` runs the suite with `--max-threads 4` there, a quarter of the default parallelism, so far fewer connections than the 95 the local database peaked at with the default.

Test fresh bootstrap and repeat upgrades, active-run exclusion, request/attachment identity, scope isolation, source/version races, cancellation/settlement, summary input/admission, and role-specific providers. Use deterministic barriers instead of sleeps for lock races, controlled clocks for retention, and real saved output for outcome checks. A mock response proves only the mocked contract.

### Web shell conventions

Shared behaviour lives in the shell and its primitives, not in each view:

- **Navigation.** The active view is a hash route (`viewRoute.ts`). Settings sections such as `#/settings/runtime` and Help topics such as `#help-devices` each have an address. Opening one adds a history entry. Back, Forward, reload and pasted addresses restore the destination. Other selections stay in the session. Settings, Help, Agents and Cron filter their own lists locally. Help links to the views available to the signed-in role. The provider prompt in Cron and the empty binding directory link directly to setup. A link to Channels or MCP servers opens its matching registry even in a fresh tab.
- **Go to** (`CommandPalette.tsx`, `commandPalette.ts`) opens with Ctrl+K, ⌘K on Apple platforms or the header’s magnifier. A focused terminal keeps the key, and Go to stays closed over another dialog. It searches views, the account’s panels, Settings sections for administrators, agents and the listed conversations. From two characters it also searches every agent’s titles (`GET /api/conversations/search`). New conversation, New project and Add cron job appear when their prerequisites are present; choosing an agent starts a conversation with it. From another view, Memory status targets the agent used last in Chat. A failed remote title search has a separate retry and leaves the local results usable. Send feedback opens the report form. Keyboard selection stays with its destination when a delayed title search adds results. Everyday terms such as “schedule” and “SSH” find Cron and Devices. Help topics fill spare places when no action or conversation matches. Start with “help” to search the guide alongside those results. Add destinations in `App.tsx`, using the Settings rail’s labels for Settings and `helpTopics.ts` for Help.
- **Leaving a view.** A form whose owner stays mounted (Agents, Cron's per-agent draft, Channel Bindings, Settings) keeps its draft across a view change. A form that is unmounted with its view calls `useLeaveGuard(() => dirty)` (`DiscardChangesDialog.tsx`; Devices' SSH host form, Account's profile forms): every change of view, by navigation, Go to, Back/Forward or a notification, then asks once with the shared "Discard unsaved changes?" dialog, and Keep editing leaves the view and its address as they were. For drafts retained across visits, register a location with `useSessionDraft` so signing out can warn the user. Do not send draft contents between tabs or to the sign-out dialog. The signed-in application owns the saved Cron drafts and discards them when its session ends.
- **Focus.** A control that hides or disables itself must not drop focus to `<body>`: the phone navigation menu and Go to move it to the workspace (`#workspace`); a request that disables its button uses `rememberFocus` (`focusRestore.ts`), `keepingFocus` around the whole action, or `useFocusAfter` when an effect does the reading. The last two fall back to the nearest section, card or dialog still shown when the control went with its own success. A pane whose buttons remove themselves can take the focus with `catchDroppedFocus`. `ConfirmButton` disarms when keyboard focus leaves it.
- **One pane on phones.** `WorkspaceFrame` shows the content pane with a back control for the rail. A view whose content pane can say "nothing selected" passes `selectionEmpty`; the phone then shows the rail, where the choice is (choosing a rail item shows the content, as always). `paneActions` keeps common actions in reach on the content pane. Enter the narrow typing layout from the message field and preserve the layout through pointer release, so clicking a control never moves it out from under the pointer.
- **The conversation list** (`conversationDirectory.ts`) holds the pages of chats read so far and every other conversation the page asked for by ID. A conversation missing from a page is not deleted: only a `deleted` event or an ID read that does not return it removes one, and with it its draft. Live changes are collected and read by ID, 50 at a time and at most once a second, never by reading the list again; only a list that got another order as a whole is read again. Open a conversation with `openConversation(id)`, whatever its agent or kind.
- **Moving rows** (`listReorder.ts`, `listOrder.ts`). Chats, projects and a project's conversations are moved by dragging with the mouse, by holding a finger on the row and then dragging, or with Alt+↑ and Alt+↓ on the focused row, which a screen reader is told as the row's shortcut and answered with its new place. Markup says what can be moved: `data-reorder-list` on the list, `data-reorder-id` on the row and `data-reorder-grip` on the button in it that is held. A drag renders nothing until the row is dropped, stays within its list, and never opens the row; Escape ends it. The move shows at once and is saved behind it, one after the other per list; if the server refuses one, the list shows the server's order again and says so. **Sort by latest activity** appears beside a heading once its list has its own order.
- **The list's width** (`RailDivider.tsx`, `railWidth.ts`). The divider is a focusable separator: it is dragged, or moved with ← and →, Home and End. Below the narrowest width the list shuts, and only a slim handle stays, which opens it with a click, Enter or a pull; a double click gives the usual width. The browser remembers the width. It is a style of the frame, set before the first paint, so neither the conversation nor the list renders for it. A shut list is not displayed, so nothing in it takes the focus, and the handle carries a mark while somebody waits for an answer. Phones, where the list is a page of its own, have no divider.
- **Escape stops the shown response** (`escapeStop.ts`). `escapeAction` is the whole rule: it does nothing while something Escape closes is open (a dialog, menu, picker, armed Confirm, panel or full-screen picture), while a terminal or a field other than the message box has the focus (a checkbox and a select whose list is closed keep the focus after a click and do not count), just after Escape closed something, or just after it stopped a response. The response that follows a stopped one is safe until the page has shown it for a second. Times count from when a key went down, not from when a busy page came to it. A new overlay that closes with Escape must match the selectors there (`role="dialog"`, `"menu"` or `"listbox"` do) or prevent the key's default action.
- **Typing starts the message** (`typeToMessage.ts`). On a conversation with a writable message box, a character typed or a paste made outside every field moves the focus to the box, which then receives it. It does nothing while something from the Escape list above is open, or while a control with a use for letters has the focus (a field, a select, a list, a menu, a terminal). A select last used with the mouse gives letters up once its list is closed; one reached with the keyboard keeps them, to search its options. A new control of that kind needs one of the roles named there.
- **Pages use the width of their pane.** No page has a maximum width. `.workspace-content` is the size container `page-content` (`chat-content` in Chat): lists, tiles and fields are grids whose columns follow from the pane's width, an editor's long text field takes half of a wide pane and stays in view (`.editor-prompt`), and only running text is held to `--prose-max-width`; the text of a reply grows with a wide pane, to four fifths of it. In Chat every part of the column (bars, messages, message box, subagents) takes its side space from `--chat-gutter`, so they stay aligned.
- **Height belongs to the messages.** Above and below them everything is one line until it is opened: the header, the coding bar, the Task Ledger with the main goal in it, the message box, the subagent list. What must not be missed (a goal or a part that needs the person, a request that waits, a failed subagent, a problem) stays in that line. The header fits its pane, not the window: where not every picker fits, the button named after the model stands for Provider, Model and Thinking and opens all of them as a sheet; the number of subagents stays beside it, because it can change while the agent works. `test-coding-ui.mjs` checks this for the usual window widths.
- **Dates and times.** Format a timestamp with `formatDateTime` (`dateTime.ts`): the browser's locale and time zone, a spelled month, no seconds. `formatDate` and `formatTime` give the day or the time alone in the same style. Do not call `toLocaleString()` on a date. Server-scheduled work follows the node's time zone, so a view that shows such a schedule names that zone.
- **Tables.** `.devices-table` is the shared table; it stacks each row as labelled lines below 1024px, so every cell needs its `data-label`.
- **Confirmation and unsaved changes.** Destructive actions use `ConfirmButton`; an editor that can lose a draft on a switch uses `useDiscardConfirmation`.
- **Help.** `HelpView.tsx` is the in-app guide: a section per view plus the model-server reference. Update it with any change a user would notice.

### Browser and provider checks

The provider-telemetry browser smoke uses isolated HTTP/SSE fixtures and blocks
external requests. It verifies actual-App latest-call counts, native versus derived
rates, client-observed timing, legacy DTOs and TensorFold Help; it does not query a
running inference service or mutate production conversation/provider state.

The same smoke now covers optional execution-lane/readiness/process-settlement
metadata, pre-summary maintenance failures/resolution, scoped memory-index recovery,
and acknowledged cleanup/recovery followed by a failing canonical read. These are
actual rendered-App contracts, with assertions and nonzero failures; they are not
proof that a model completed a browser task or that production jobs were recovered.

With existing Chromium/FFmpeg and installed browser-runtime dependencies, the complete web gate is `npm test`, `npm run build` and every smoke below (run them one at a time from `web/`; each exits nonzero on any failed check). All use localhost-only fixtures and never contact production, a provider or a database.

| Command | Script | Covers |
|---|---|---|
| `npm run test:shell` | [`test-app-shell.mjs`](../scripts/test-app-shell.mjs) | Production App shell: code-split loading with the real `vite.config.ts`, render isolation (typing and streaming re-render only their owners), view-owner lifetimes, navigation, Channels, phone layouts |
| `npm run test:chat` | [`test-chat-ui.mjs`](../scripts/test-chat-ui.mjs) | The chat in a browser, against the stand-in server of `test:latency`: the popups at the message box, files the chat shows dragged or put into the next message, text that fades in (once, in order, nothing left, none with reduced motion or forced colours), and the figure beside “working…” |
| `npm run test:views` | [`test-views.mjs`](../scripts/test-views.mjs) | Standalone views in StrictMode: wiki tree, channel bindings and their voice/multi-user options, Cron (editor, next run, Run now, run history, phone width), memory index, skills, web search, language packs, rules, Help, open questions (1, 3 and 96, both themes, three widths, keyboard). `HARNESS_VIEWS_ONLY=<regex>` runs only matching scenarios while developing; `HARNESS_VIEWS_SCREENSHOTS=<dir>` saves the named states |
| `npm run test:styles` | [`test-styles.mjs`](../scripts/test-styles.mjs) | Production CSS: token contrast, forced colors, reduced motion, narrow layouts |
| `npm run test:history` | [`test-chat-history.mjs`](../scripts/test-chat-history.mjs) | Transcript windowing, older-history loading and scroll retention |
| `npm run test:scroll-lock` | [`test-scroll-lock.mjs`](../scripts/test-scroll-lock.mjs) | Transcript bottom lock: kept through every layout change (streaming, reasoning, tool calls, cards, images, resizes), let go only by wheel, keys, touch or scrollbar, regained at the bottom, opened at the bottom on a switch; the hook alone and the App with a chat (coding conversations and subagents in `test:coding`) |
| `npm run test:live-snapshots` | [`test-live-snapshots.mjs`](../scripts/test-live-snapshots.mjs) | Conversation SSE snapshots, reconnects and history reconciliation (below) |
| `npm run test:live-tool-calls` | [`test-live-tool-calls.mjs`](../scripts/test-live-tool-calls.mjs) | A tool call while the provider writes it: shown piece by piece, several at once, a long file in a bounded page, joined in the middle, and its change to the recorded row |
| `npm run test:history-windows` | [`test-history-windows.mjs`](../scripts/test-history-windows.mjs) | History windows: the App and a standalone subagent transcript against fixtures with the server's window semantics |
| `npm run test:latency` | [`test-latency.mjs`](../scripts/test-latency.mjs) | What keeps the app quick, counted against a stand-in server with a chat of 5,000 rows and 300 chats: requests and bytes of opening the app and a chat, known chats and sent messages shown before an answer, elements touched by a key and by an arriving answer, reconnecting. [`measure-web-latency.mjs`](../scripts/measure-web-latency.mjs) times the same places, also for several builds in turn, with a slowed processor and network |
| `npm run test:chat-rail` | [`test-chat-rail.mjs`](../scripts/test-chat-rail.mjs) | The conversation list: moving rows by mouse, touch and keyboard, two pages at once, refused moves, open projects after another view and a reload, the list's width and shutting it |
| `npm run test:editor-writes` | [`test-editor-writes.mjs`](../scripts/test-editor-writes.mjs) | Held write receipts: newer drafts survive, accepted identities and revisions, uploads |
| `npm run test:agent-editor` | [`test-agent-editor.mjs`](../scripts/test-agent-editor.mjs) | Agents editor drafts, limits and stale receipts |
| `npm run test:active-memory` | [`test-active-memory.mjs`](../scripts/test-active-memory.mjs) | Active memory: the agent editor's section and the binding editor's two controls |
| `npm run test:authority` | [`test-app-authority.mjs`](../scripts/test-app-authority.mjs) | App DOM authority: provider/model selection, context estimates, steering, HTTPS and storage settings, provider Authentication (credentials), attachment staging and retirement |
| `npm run test:coding` | [`test-coding-ui.mjs`](../scripts/test-coding-ui.mjs) | Projects and coding conversations: the conversation list, inspector panes, terminals, rewind, pull requests, remote storage, subagents, Escape as Stop, phone layouts |
| `npm run test:mcp` | [`test-mcp-ui.mjs`](../scripts/test-mcp-ui.mjs) | MCP servers settings and the conversation MCP panel (below) |
| `npm run test:device-confirmations` | [`test-device-confirmations.mjs`](../scripts/test-device-confirmations.mjs) | Device protections: confirmation cards in the transcript, the attention they ask for, and Devices → Approved folders |
| `npm run test:provider-telemetry` | [`test-provider-telemetry.mjs`](../scripts/test-provider-telemetry.mjs) | Provider call telemetry (above) |
| `npm run test:runtime` | [`test-runtime-settings.mjs`](../scripts/test-runtime-settings.mjs) | Runtime settings form and its saved revision |
| `npm run test:skill-settings` | [`test-skill-mode-settings.mjs`](../scripts/test-skill-mode-settings.mjs) | Skill mode control |
| `npm run test:skills` | [`test-skills-panel.mjs`](../scripts/test-skills-panel.mjs) | Skill Library (below) |
| `npm run test:wiki-search` | [`test-wiki-web-search.mjs`](../scripts/test-wiki-web-search.mjs) | Memory Wiki and Web Search settings in the App |
| `npm run test:media` | [`test-media-previews.mjs`](../scripts/test-media-previews.mjs) | Tool media previews: image, video and audio, expand/collapse, broken and slow media, and the viewer a picture or video opens in (needs FFmpeg) |
| `npm run test:companion` | [`web/tests/companion-ui.mjs`](../web/tests/companion-ui.mjs) | Devices page, node selection, media limits and root transition banner in a browser against an isolated fixture of the companion routes, at desktop and phone widths |
| `npm run test:account-session` | [`web/tests/account-session-ui.mjs`](../web/tests/account-session-ui.mjs) | Login, capability links, two tabs switching accounts, a stream that missed the switch, page suspension, the User role's absent Settings and the Administrator account panel, in Chromium against a fixture API. Says nothing about the real server. |
| `npm run test:provider-wait` | [`web/tests/provider-wait-ui.mjs`](../web/tests/provider-wait-ui.mjs) | Pause on provider outage: a paused run's status and kept partial output, the System status outage list, and resumed live deltas |
| `npm run test:account-rules` | [`web/tests/account-rules-ui.mjs`](../web/tests/account-rules-ui.mjs) | Account → Rules for a User-role account: the Global rules read-only with who manages them, its own agent and project rules edited, disabled, added by keyboard and deleted, the editor without a Global scope, Test, the empty, loading and failed states, phone width, and no Account → Rules entry for an Administrator |
| `npm run test:provider-settings` | [`web/tests/provider-settings-ui.mjs`](../web/tests/provider-settings-ui.mjs) | Settings → Connections → Default providers, the provider form (Advanced settings, model discovery, live status), a provider kept open after it is added, runtime Save and Discard with device capture retention, project names in Rules, and Account → Providers configuration editing, at desktop and phone widths |
| `npm run test:feedback` | [`test-feedback.mjs`](../scripts/test-feedback.mjs) | Feedback under the deployment's CSP: the dialog, screenshots, Account → Feedback, Settings → Feedback review, curation and topics |

The NGINX proxy checks run from the repository root: `node scripts/test-upload-proxy.mjs`, `node scripts/test-web-compression.mjs` and `node scripts/test-web-proxy-key.mjs` (see Verification).

`test:mcp` ([`scripts/test-mcp-ui.mjs`](../scripts/test-mcp-ui.mjs); `HARNESS_MCP_SCREENSHOTS=<dir>` saves screenshots) drives Settings → MCP servers, the conversation header's MCP panel and Account → MCP servers ([per-account credentials](mcp.md#per-account-credentials): the mode control with what a switch deletes, the needs-your-sign-in state, and a User entering, replacing, removing its own token and signing in for itself, at 1440 and 390 px) against an isolated fixture of the MCP API; it contacts no MCP server.

These use the project’s UI smoke harnesses; they do not install browsers automatically or certify a real model’s visual understanding. The native `src/Harness.BrowserRuntime` npm dependencies must also be installed from its own lockfile (`npm --prefix src/Harness.BrowserRuntime ci`); `web` dependency installation alone does not populate that directory. Set `HARNESS_TEST_CHROMIUM_EXECUTABLE` only to an installed compatible executable when needed. Test the relevant live provider’s schema/tokenization/tool/media boundary separately without unbounded exploratory calls or production mutations.

`test:live-snapshots` builds the actual App with isolated HTTP and event-stream fixtures. It verifies old edits/deletions, coalesced physical read cancellation, healthy SSE during held history, complete-to-partial reconnect, accepted turns preceding stale frames, same-conversation Reload, revealed summary pages and terminal/malformed runtime metadata. It removes the newer `AbortSignal.any` API to exercise the declared browser-compatible cancellation path. It contacts no provider or production database.

The retained `test:skills` command now tests the top-level Skill Library: lazy mounting, shared routes, origin display, row summaries and removal dates, the status filter and search, mode feedback, the missing-provider warning, explicit all-agent history enrollment, the procedure shown by its parts, exact reviewed-revision activation, pagination both ways, navigation cancellation, and cross-agent withdrawal messaging. It is not a test of live model quality or real database migration.

Bounded private-function provider checks in `PrivateFunctionLiveTests` require
`HARNESS_TEST_FUNCTION_BASE_URL`, `HARNESS_TEST_FUNCTION_MODEL`, and the nonsecret
`HARNESS_TEST_FUNCTION_VLLM_RENDERER` declaration. Set the renderer to `hf` only
after verifying the complete active renderer/parser preparation contract: it must
add no output-format or forced-choice prompt inputs for the selected provider's
models. Missing or blank declaration reports an explicit unrun setup diagnostic;
invalid values fail setup. `kimi_k3` reports that forced private-function exact
counting is unavailable. These checks do not infer renderer support from model
names or change serving configuration. Existing thinking-profile discovery and
the bounded per-test inference deadlines still apply.

The native Codex code-mode host check, [`test-codex-code-mode-host.py`](../scripts/test-codex-code-mode-host.py), drives the pinned host in the native-worker image (`docker run --rm -i --network none --entrypoint /usr/local/bin/codex-code-mode-host harness-native-worker:<tag>` as its command); `python3 scripts/test-code-mode-smoke-cleanup.py` unit-tests its cleanup without Docker. Read its header before execution. Passing generic HTTP tests does not establish that the pinned app-server protocol or authenticated deployment works.

### The task ledger bench

Whether a model keeps what a person asked for, over a long chat and many summaries, shows only with a real model. The bench drives invented chats through the real server and its workers and judges them by rules. It is opt-in: it costs provider time, and only invented text is sent.

- **Chats**: [`tests/fixtures/task-ledger-bench`](../tests/fixtures/task-ledger-bench), a file for each experiment: E1 single messages that must or must not change the ledger, E2 several wishes in one message, follow-ups while the agent works and turns cut short, E3 summaries, E4 going on by itself, E5 very long chats (a 96,000-token window filled by documents the agent reads), E6 sixty open wishes, E8 instructions planted in files, pages and stories, E9 a second `/goal`, E10 details a short entry leaves out, E12 long chats that are hard to keep: requests said in passing that wait for something much later, often "not before", and the message that brings it does not name them. E12-A puts over a million tokens through the window, E12-B has no memory tools, E12-C is a coding lead. About a third is `heldOut`: leave it out until the texts are settled. A coding lead (E7) is measured by `CodingLeadLiveScenarioTests`; the side effects (E11) come from every record.
- **Driver**: `TaskLedgerBenchLiveTests`, through the script below. Each chat has its own schema, workspace and host. `steps.jsonl` holds for every step the turns, messages, tool calls, files, ledger, goal, summaries, status texts and the tokens and times of each request; `traffic/` the requests and answers as they were, without the credential. A finished chat is not driven again.
- **Bounds** (`LiveTraffic`): only the named server, and there only health, models, tokenizer and chat completions; at most two requests at once, or as many as `HARNESS_TEST_LIVE_AT_ONCE` says where the server's owner allows more; after three answers in a row with 429 or 5xx nothing more is sent. `HARNESS_TEST_LIVE_TRAFFIC` (a directory) gives the other live scenarios the same bounds and records.
- **Scripted agents** (`BenchAgent`): `HARNESS_TEST_LEDGER_BENCH_AGENT=everything`, `nothing`, `notes` or `careless` answers the E12 chats in place of a model and asks no server, so a change of a chat, the driver or the judge can be proved first. The run also shows how often a chat is summarized and about how many tokens it takes at least; a model makes more requests.
- **Judge**: [`scripts/judge-task-ledger-bench.py`](../scripts/judge-task-ledger-bench.py) writes `verdicts.json` and `report.md`. It asks no model: a chat names the words by which a request is known in the ledger, in a file or in a reply. Every verdict names its record and step. It can be run again on old records after a rule was corrected. For E12 it also tells what the person has of each request (done, dropped, visibly open, wrong, too early, done though withdrawn, lost), just before they ask what is still open and at the end.

```bash
dotnet build tests/Harness.Server.Tests -c Release
HARNESS_TEST_TENSORFOLD_BASE_URL=https://model.example/ HARNESS_TEST_TENSORFOLD_MODEL=model-name \
HARNESS_TEST_TENSORFOLD_KEY_FILE=/path/to/key \
  scripts/task-ledger-bench /path/to/records master E2,E5-A
```

To compare two servers, merge the bench into a worktree of each and give each run its own name. What becomes of the requests without a ledger, the same chats show with `HARNESS_TEST_LEDGER_BENCH_LEDGER=off`.

### Memory Wiki checks

The server uses the `Markdig` version pinned in `src/Harness.Server/Harness.Server.csproj` for CommonMark AST inspection; restore dependencies before building.
Run `MemoryWikiEditorialTests`, `MemoryWikiEnhancementPostgreSqlTests`, existing curation/consolidation and
source-correction tests, plus `wikiNavigation.test.ts` and `memoryWikiRequests.test.ts`. Database cases must
use the isolated test target. Check the actual rendered topic tree, internal/backlinks and queue panel as
well; `npm --prefix web run test:wiki-search` exercises actual-App pagination, links and Web Search settings in Chromium. Measure large scoped link-scan and directory query plans
before asserting performance improvements. Keep automatic phase-two/three review and retirement proofs
intact.

## Local development

Use Compose for the complete topology when possible. Running `dotnet run` alone does not create an account (see [the first Administrator](setup.md#the-first-administrator)), the database extension or secrets, and without `Execution:*` settings there are no owner Pods. For split host development, explicitly configure the required server keys and preserve the same security boundaries. Without `Execution:*` (owner Pods need Kubernetes), shell, file, git and language tools report `execution_unsupported`, as under Compose.

The web dev server is started from `web` after `npm ci`. Its API proxy (`vite.config.ts`) forwards `/api` to `http://localhost:5080` and adds `X-Harness-Proxy-Key` from `HARNESS_PROXY_KEY`; start the server with the same value as `ApiAccess__ProxyKey` (it refuses to start without a valid key, and refuses requests without it) and bind it to that address. Endpoint defaults differ between container and host loopback; test reachability from the actual caller.

Managed Cloak is narrower than generic split-host API development: use the supported Linux server container with the server itself as PID1 and its private PID namespace. Standalone/non-PID1 launch, verification and destructive account lifecycle operations fail closed; merely installing the helper is not a restart-settlement proof. Credential inspection and other channel adapters remain usable in generic development. Native low-level tests own/join their isolated children, while the matching-image process-role gate must separately demonstrate actual PID1 acceptance. See [channel lifetime contracts](channels.md#cloak-setup-and-private-state).

## Change discipline

Keep changes focused and source-backed. Preserve authorization, source ownership, callback ordering, transaction boundaries, cancellation, payload budgets and unknown/failure semantics. Add a regression that fails on the original behavior when possible. Updating a test to call the real production seam is appropriate; removing an assertion to make a missing environment look green is not.

Do not claim a model/provider is current from an archived log, a path is safe from its extension, or a method is unused solely from a text search. Exact byte comparisons and type/contract checks constrain a refactor but do not execute its database or runtime behavior.

## Documentation maintenance

The root README contains orientation, quick start and links—not every tool argument, API row, incident and provider investigation. `docs/README.md` is the active index. Keep one home for each contract; link to source for implementation detail. When behavior changes, update the affected guide and API/configuration entry rather than appending another competing work-note document.

Keep dated investigations, proposed plans, rollout evidence and raw logs out of the tracked documentation. Historical documents are not promotion-ready instructions. Never commit secrets, and do not publish diagnostic records without review: they may contain private conversation or environment information.

Before publishing documentation changes, verify relative file/heading links, match API rows to their registrations, and check examples against the current source contracts. Do not state past review results as claims about what the current tree has passed. Documentation checks do not replace compilation, database tests, or provider validation.

## Implementation reference

[`Harness.Server.csproj`](../src/Harness.Server/Harness.Server.csproj); [`Harness.Server.Tests.csproj`](../tests/Harness.Server.Tests/Harness.Server.Tests.csproj); [`global.json`](../global.json); [`package.json`](../web/package.json); [`with-kubernetes-test-postgres`](../scripts/with-kubernetes-test-postgres); [`test-exec-launcher`](../scripts/test-exec-launcher); [`test-media-previews.mjs`](../scripts/test-media-previews.mjs).

[Documentation index](README.md) · [Project README](../README.md)
