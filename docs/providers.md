# Model providers

## Registry and capabilities

The provider kind fixes the scope. `codex` and `claude-code` are private to one owner, who configures and signs in to them in Account → Providers, whatever their role. Every other kind is a shared instance service that Administrators manage in Settings, with no owner; the account that created one is recorded as attribution only, so removing that account removes nothing. A client cannot choose a scope, and the schema enforces the rule (`providers_scope_by_kind`). Anyone may consume the fixed union of enabled shared services and their own native providers; a conversation, project or preference that names anything else fails exactly as an absent provider does. `GET /api/providers` is that union with no shared endpoint, configuration or credential; `GET /api/admin/providers` is the shared catalog in full.

A plugin defines its configuration fields and capability interfaces; Core owns admission, durable transcripts, tools, execution, continuations and failure handling. A declared feature, a successful metadata probe and a usable model are different things. Health checks do not generate content merely to claim a capability. When a shared HTTP provider's health check fails, `GET /api/providers/{id}/status` says why in `detail` (the address did not resolve, the connection was refused, TLS failed, no answer in time, or the HTTP status of `GET /health` with what to check; a server without that route is judged by `GET /v1/models`), in fixed wording that never repeats the server's response or the request.

The shipped chat paths include llama.cpp, vLLM, TensorFold, native Codex and native Claude Code. Installed descriptors also expose speech, image-generation and audio-generation ([Stable Audio](#stable-audio)) providers. Use the descriptor-driven Settings form rather than assuming every provider accepts the same endpoint, authentication or model fields.

A conversation selects a provider/model/thinking configuration. Admission snapshots that selection into the queued run, preserving historical attribution if the registry changes later. Missing/disabled selected providers reject new admission explicitly; a default change is not a silent reroute of existing conversations.

### Use for

llama.cpp, vLLM and TensorFold serve conversations, embeddings and reranking, and nothing a server reports reliably says which of them its model is for (a llama.cpp server started with `--embeddings --pooling mean` looks like any other). So each provider of these types has a **Use for** setting (configuration field `useFor`, a list of one or more values): **Conversations** (`conversations`: chat and the background work that runs on a chat model, which is compaction, memory curation, skill learning and feedback curation), **Embeddings** (`embeddings`: memory-search vectors) and **Reranking** (`reranking`: relevance scores for active memory and memory search, [Reranking](#reranking)), in any combination. The other types (Codex, Claude Code, speech, image and audio generation) have no setting. What a provider can be used for is its type's purposes narrowed by the setting, and that one rule (`ProviderPluginDescriptor.Supports(purpose, useFor)`, mirrored by the web's `providerSupportsPurpose`) decides everywhere: the provider pickers for conversations, projects, channel bindings, cron jobs and the personal Chat preference, the default-role buttons in Settings, and the server's checks when one is selected (a project's pin included), set as a default, admitted, woken or used as a removal's replacement. A provider without Conversations is therefore not offered for conversations, and only one with Embeddings or Reranking can be that default. It takes no chat prompts either, so its model list and capabilities (`GET /api/providers/{id}/capabilities`) never probe its chat template, thinking controls or prompt metrics.

A provider created without the field gets Embeddings when it is sent with embedding dimensions and Conversations otherwise; a `PUT` that omits it keeps the stored setting, so a client that does not know it cannot reroute work. The single word of an older client (`conversations`, `embeddings`, `reranking`, or `both` for the first two) is still read; answers always carry the list. Taking away a purpose the provider is a default for is refused with `409` and a message that names the role, as disabling a default is. Conversations, projects, channel bindings and cron jobs that select it are left as they are, also as with disabling: their next turn is refused until someone selects another provider, a cron job's occurrences wait (none is queued to fail), and a run already queued finishes on the snapshot it was admitted with. The setting is left out of every identity hash (continuations, skill-context windows, embedding-space fingerprints), so changing it rebuilds no vector and starts no new continuation.

Providers from before the setting get one from the migration job, once: one with embedding dimensions, or that is the embedding default, starts as Embeddings, and as Conversations too while anything selects it for conversation work (a default of that family, a personal Chat preference, a conversation, a project, or queued and running work); every other starts as Conversations. A row without the field (written by an older image after the migration) behaves as Conversations and Embeddings until the next migration settles it. Schema 75 turned the single words into lists in place.

### One provider for several purposes

One server can serve several models under one address, so a provider used for more than one purpose can name a model for each: the main **Model** is the conversations' one, and **Embedding model** (`embeddingModel`) and **Reranking model** (`rerankingModel`) appear in the form while their purpose is ticked beside another. An empty one means the main model, and with a single purpose the main model is the only one asked for. **Discover models** reads the server's list once and offers it in each of the fields. A saved change drops the model of a purpose that is no longer ticked.

Every embedding or reranking request, the check below, the vectors' identity, the active memory profile and the list of default roles use the model of their purpose, resolved in one place (`ProviderConfig.For`; in SQL `ProviderUsage.ModelSql`). So another main model leaves the vectors alone while the embedding model is named, and naming the main model there changes nothing. While it is empty, another main model is also another embedding model: the form of the embedding default says so before it is saved.

The same provider can hold the conversation, embedding and reranking defaults at once. Its conversations come first:

- Embedding and reranking requests take none of its [places](#runs-at-once), do not wait for a [rate limit](#rate-limits)'s turn and are not counted in the [usage statistics](usage.md). They are small, and active memory waits for them before a reply, as `memory_search` does for its result (at most 1 s for the reranking). A server that queues them behind a long prompt delays only them: active memory goes on without a note after its 2 to 3 s.
- They carry no [priority](#request-priority): the field belongs to TensorFold's chat requests, and the two routes follow the llama.cpp contract.
- An HTTP error of the embedding route (5xx, 429) holds only the memory indexing, for a minute, and pauses no conversation: the route can fail while the chat model answers. A server that cannot be reached at all is down for both, so that opens the provider's [outage](#provider-outages) as a failed conversation does. While an outage is open, whoever found it, indexing waits too. A failed reranking request never opens one.

### Embedding dimensions

Nobody has to know the length of an embedding model's vectors. Harness asks the server for one tiny vector and stores what comes back (`embeddingDimensions` of the provider; no configuration field):

- when a provider with Embeddings is added, or its base URL or embedding model is changed. A server that cannot be reached costs only its health check, and the provider is saved all the same;
- with every live status of the provider in Settings (opening it, **Refresh status**), which shows "768 dimensions, found automatically";
- when it becomes the embedding default. This asks first, and is refused with the reason when the server answers that it makes no embeddings, or cannot be asked while the number is unknown;
- at the first use, by the memory index's [verification](memory.md#served-embedding-space-changes), every minute while the number is unknown. Until then new messages wait to be indexed, and memory search goes by words.

The live status also sends one tiny reranking request when Reranking is ticked. Both results are in `GET /api/providers/{id}/status` for an Administrator (`purposes`, with `ready`, `refused` or `unavailable` and the reason in fixed wording): that the server has no such route, does not know the model, refuses the credential, or does not answer. Settings shows the same after a saved edit when the server refuses.

A later answer with another number means that another model answers under the same settings. Vectors of two models are never compared: when the provider is the embedding default its vectors are all [made again](memory.md#served-embedding-space-changes), and the provider's page says since when and from which number it changed, until someone changes its address or embedding model. An API client may still send `embeddingDimensions`; the measured number wins.

## Credentials

A shared HTTP provider (llama.cpp, vLLM, TensorFold, OpenAI speech-to-text and text-to-speech, AUTOMATIC1111, Stable Audio) can carry one credential, for a server behind authentication. Settings → Providers → Authentication sets it; `kind` is `none`, `basic` (username and password, sent as `Authorization: Basic`), `bearer` (a token sent as `Authorization: Bearer`, which is what vLLM's `--api-key` checks) or `headers` (static request headers, under the [MCP header rules](mcp.md#credentials): at most 32 unique HTTP-token names, values of 1–8,192 printable ASCII characters; `Host`, framing, hop-by-hop, proxy and content headers are refused; `Authorization` is allowed). A basic username is 1–256 characters without `:`, control characters or surrounding spaces, the password 1–4,096 characters without control characters, and a token 1–16,384 printable ASCII characters without spaces. A base URL never carries credentials (userinfo is refused).

Credentials are write-only. The API accepts `credential: {action: keep|replace|remove, kind?, username?, password?, token?, headers?}` on create and update (omitted means keep; values only with `replace`) and returns only `{configured, kind, username}`, where `username` is the basic username so an Administrator can recognise it (`null` when the stored credential cannot be decrypted). They are stored as AES-256-GCM ciphertext in `providers.credential_ciphertext`, bound to the provider id and kind, under the operator [credential key](configuration.md#credential-key); without the key a credential cannot be saved (`503 credential_storage_unavailable`), and while a stored one cannot be decrypted (no key, or another key) nothing is sent: the provider's requests fail as unavailable, and model discovery on its edit form names the reason and the fix (enter the credential again). A credential belongs to its base URL's origin (scheme, host and port): moving the base URL to another origin requires replacing or removing the credential.

Every request Harness makes to the provider carries it: chat and streaming, token counting and template preparation, model, health, properties and statistics probes, embeddings, speech, images, generated audio and reranking. It is added in one place, the provider HTTP client pipeline (`ProviderHttp`), and only to requests for the provider's current origin; a run that still names an earlier base URL sends none. Harness follows redirects itself with the platform's rules (at most 50; `300`/`301`/`302` turn a POST into a GET and `303` anything but HEAD, `307`/`308` resend; never HTTPS to HTTP) and refuses a redirect that would take the credential to another origin. Credentials are never logged (logged request headers are redacted), put in errors, snapshots, continuation fingerprints or context views, or shown to a model. Model discovery on the add/edit form uses a credential entered there, or, with `providerId`, the stored one when the base URL's origin is unchanged.

A base URL is the server address without `/v1`: Harness appends `/v1/...` itself, so a base whose path ends in `/v1` is refused for every HTTP kind except TensorFold, which accepts either form for every route.

## Provider defaults

| Function | Actual resolution |
|---|---|
| New conversations | The account's private Chat preference, otherwise the instance's Chat default. |
| Skill learning | Explicit skill-learning default only. |
| Compaction | Explicit compaction default, otherwise the instance's Chat default. Also summarizes [active memory](memory.md#active-memory) notes (thinking off, within the 3 s text / 2 s voice deadline active memory shares across its stages) and judges weekly active memory calibration as background work. |
| Memory curation | Explicit memory-curator default, otherwise compaction, otherwise the instance's Chat default. |
| Embeddings | Explicit embedding default, whose [dimensions](#embedding-dimensions) Harness finds out itself; a verified change in the served model or width is adopted automatically and rebuilds every vector ([details](memory.md#served-embedding-space-changes)). Its **embedding query format** and **embedding document format** (blank: EmbeddingGemma 2's task prefixes) shape what is embedded; changing either rebuilds every vector ([task formats](memory.md#embedding-task-formats)). |
| Speech-to-text / text-to-speech | Independent explicit speech defaults. |
| Image generation | Explicit image-generation default; no chat fallback. [Videos](media.md#video-generation) use it too, where its server can make them. |
| Music generation | Explicit music default only. |
| Sound-effect generation | Explicit sound-effect default, otherwise the music default when its type can make sound effects (Stable Audio music can); a sound-effect default that is set but disabled is an error, not a reason to fall back. |
| Reranking | Explicit reranking default only; without one, active memory's relevance gate decides on its embedding-only thresholds ([Reranking](#reranking)). |
| Feedback curation | Explicit feedback-curation default only; unset, no curation runs ([Feedback](feedback.md#curation-administrators)). It needs a type whose tool calls Harness runs itself (llama.cpp, vLLM, TensorFold; not native Codex or Claude Code) and Conversations among its uses. Settings warns when the provider's address is outside the local network, since every submission's text and screenshots are sent to it. Set with `PUT /api/providers/default-feedback-curation/{id}`, cleared with `DELETE /api/providers/default-feedback-curation`. |

There is one instance row of these defaults, and it names shared services only, with the capability its role needs. The only per-account row is the Chat preference, which may name any enabled service in the account's union. The preference is kept when an Administrator later disables that shared service or sets it to another [use](#use-for), as a conversation's selection is: it is never replaced by the instance default. A new conversation that would take it (a chat conversation, or a coding conversation of a project without a provider of its own) is refused at creation with `409 default_provider_unusable` and the fix ("Your default provider NAME is disabled. Choose another under Account → Providers."), and a conversation that already has it is refused at its next turn, until the person chooses again. `GET /api/account/providers` reports that state as `defaultChat.personalUnavailable` (the provider is then not among `options`), so Account → Providers can show it and offer the change; a preference for a provider that is being removed is ignored at once and cleared by the removal. Native sign-in implies no embedding, speech, image or compaction capability: those remain the instance's. Converting a single-owner database moves its shared defaults to the instance row and keeps a native Chat default as that owner's preference. A role whose old default was a native provider becomes explicitly unavailable, reported as `unavailableDefaultRoles`, with no fallback until an Administrator chooses one.

A new provider of a type that serves conversations starts with a [request timeout](#the-request-timeout) of 900 s (15 minutes) in the Add provider form (a slow local model can stay silent for minutes while it reads a long prompt), and so does a new Codex or Claude Code configuration (Codex sends nothing while the model writes a tool call); other types start at 120 s. The API has no default: a create names its timeout.

Settings → Connections → **Default providers** shows every role of that row with the provider that holds it and changes it in place (the same routes as the Set and Clear buttons on a provider's page). Each picker offers only enabled providers whose type and [Use for](#use-for) serve the role; an unset role says what happens without one, and an unavailable role says that nothing takes its place until one is chosen. Disabling a provider, or changing its Use for, while it holds a role is refused with `409` and a message that names the roles to move first.

The compaction, memory curation and sound effects pickers name their fallback instead of showing **None**. If a migrated role is unavailable, its picker shows **Unavailable**. An Administrator can explicitly restore a supported fallback there. When compaction is blocked, memory curation with no explicit provider also stays unavailable.

Choosing a feedback curation provider outside the local network opens a confirmation showing its saved name, model and destination. Cancel leaves the assignment unchanged. Both the role picker and provider detail use the saved provider, so save edits to its address before assigning it. If the destination changes before the server accepts the assignment, Harness refreshes the list and asks you to review the provider again.

Editing the model or endpoint of the current feedback curator also requires confirmation, even for a local address. Check the destination and model in the dialog before saving. Cancel keeps your edits. If another Administrator changed the assignment, model or destination in the meantime, the save is refused and the list is refreshed. Check the role and your draft before submitting again.

Environment sections are imported once for the instance by the migration job, into shared rows with stable identifiers; the flags in `provider_registry_imports` survive reruns, so operator edits stay, and no later account imports anything. See [Configuration](configuration.md).

## Stable Audio

Two provider types talk to Stable Audio 3 servers built on Gradio 6 (for example a Medium server at port 7862 and a Small-SFX server at 7861). **Stable Audio music** (`stable-audio-music`, Stable Audio 3 Medium) makes music and sound effects; **Stable Audio sound effects** (`stable-audio-sound-effects`, Small-SFX) makes sound effects only. Each has a base URL (the Gradio root), the request timeout and the optional [credential](#credentials); the model is fixed by the type (`stable-audio-3-medium`, `stable-audio-3-small-sfx`). Set them as the **music** and **sound-effect** defaults in Settings (`PUT /api/providers/default-music-generation/{id}`, `.../default-sound-effect-generation/{id}`); the agent tool [`generate_audio`](media.md#generated-audio) is offered only while one of them is configured and enabled.

The servers run their queue with `api_open=False`, so Harness speaks Gradio's queue protocol (`sse_v3`) as the official client (gradio_client 2.0.3, shipped with Gradio 6.3.0) does:

1. `GET /config`: the protocol must be `sse_v3`; the endpoint is the one dependency with `api_name` `generate`, its function index that dependency's `id` (else its position), never a hard-coded number. Its input and output counts must be the type's (music 11 inputs and 3 outputs, sound effects 3 and 2) and its first output an audio component, so a base URL pointing at the other server is refused before anything is queued.
2. A clip made from a [source](media.md#audio-sources) uploads it first, as gradio_client does: `POST {api_prefix}/upload` with one multipart part `files` (`source.wav`, the 44.1 kHz stereo 16-bit WAV Harness decoded, at most the clip's length: 67 MB for 380 s, far below the server's 300 MiB `max_file_size`). The answer must be a list of one server path to a `.wav` file, checked as a result path is (step 5); any other status is a failure that queues nothing.
3. `POST {api_prefix}/queue/join` with `fn_index`, a fresh random `session_hash` and the inputs: music sends the prompt, duration, seed (`-1` for random), 8 steps, guidance (1 unless asked), the negative prompt, the mode, the source and the variation fields: "New music" with no source and the server's defaults (strength 0.65, section 10–20 s); "Variation" with the uploaded file as Gradio file data (`{"path", "orig_name": "source.wav", "meta": {"_type": "gradio.FileData"}}`) and the strength; "Replace or extend a section" with the file and the section's start and end. Sound effects send prompt, duration and seed: Small-SFX takes no source, so a sound effect from a source needs a Stable Audio music provider as the sound-effect default (the music default, when no sound-effect default is set), and a sound-effect provider refuses a source before anything is sent. `503` is a full queue.
4. `GET {api_prefix}/queue/data?session_hash=…`, the session's event stream, until this event's `process_completed`. `estimation` (queue position), `process_starts`, `progress`, `log` and `heartbeat` are read and ignored (the position is logged at debug level); an unknown message type is ignored as newer than the client. A failure (`success: false`, which is how a `gr.Error` arrives) and `unexpected_error` end the generation with the server's message, bounded, on one line and quoted as provider data. A malformed event, an event for another request, partial-result messages, a stream that closes or ends first, or one over its bounds (1 MiB per event, 16 MiB per stream) is a protocol failure.
5. The result's `path` must be an absolute server path to a `.wav` file with no empty, `.` or `..` segments, backslashes or control characters. Harness downloads it from `{api_prefix}/file={path}` on the provider's own origin; the result's `url` field is never followed, and every Gradio request refuses a redirect to another origin, with or without a credential.
6. The WAV (at most 160 MiB: 380 s of 44.1 kHz stereo float32 is 134 MB) is validated as it streams in: PCM or IEEE float, 1–2 channels, 8–192 kHz, a declared and an actual length within 0.1 s of the requested duration, complete. Only after its header is validated does ffmpeg (in the server image) start, reading it from a pipe and writing Ogg Opus at 128 kb/s, so the WAV is never held. The encoded clip is at most 10 MiB (the Cloak attachment limit).

The music server's own source rules (its `service.py` and `native_runtime.py`, read from the running container on 2026-11-16): a mono or stereo WAV, 8–192 kHz, more than 0 and at most 380 seconds, finite samples, at most 300 MiB; in "Replace or extend a section" mode `0 <= start < end <= duration`. The model resamples the source to 44.1 kHz stereo and pads or cuts it to the clip's length (plus its own 6 s of padding), so audio past the clip's length is never used; Harness therefore sends at most that much, and checks that the source covers what the clip keeps of it before anything is uploaded ([Audio sources](media.md#audio-sources)).

The provider timeout covers the whole generation. A run cancelled or timed out before the result arrives sends `POST {api_prefix}/cancel` (best effort, 5 s) and closes the stream, which also removes a queued event; a generation already on the GPU may still finish there and its file stays in the server's library. Nothing is stored in Harness until the clip is complete and valid, and requests are never retried automatically.

Health is the music server's `GET /health` (`{"status":"ready"}`; `503` when its model failed). The sound-effect server has no such route, so a `404` there is judged by reading its configuration and finding its generate endpoint. A sound-effect provider whose `/health` answers is pointed at another server, so its configuration is read as well and a mismatch is unavailable. The whole check has three seconds (the provider's request timeout when shorter). An unavailable answer says why in Settings → Providers: the address was not reached (host name, connection, TLS), the step that did not answer in time (`GET /health` or `GET /config`), `401`/`403` (the credential), a `5xx` (the server runs but its model may not be loaded), a `/health` that reports another state than `ready`, a stored credential that cannot be read, an address that is not a Gradio server or not a Stable Audio one, and the other Stable Audio server ("This address is the Stable Audio music server, not the sound-effect server", and the reverse), with what to enter instead.

## Reranking

A reranker is a llama.cpp, vLLM or TensorFold provider with **Reranking** ticked under [Use for](#use-for), alone or [beside other purposes](#one-provider-for-several-purposes), whose server runs a cross-encoder model (for example Qwen3-Reranker-0.6B, alias `qwen3-reranker`). llama.cpp must be started with `--reranking`, and then only reranks. Two features ask it: active memory's relevance gate ([design](design/active-memory.md#6-reranker)) and `memory_search`, where it decides part of the result list ([one list of memories and messages](memory.md#one-list-of-memories-and-messages)). So **the reranking provider receives private text**: active memory sends the user's message and up to four found passages, and `memory_search` the agent's query and up to 24 found excerpts of saved memories and earlier messages. Choose a server that may read them. Both go on without the scores when there are none in time, and neither asks it where memory lookups are off. Schema 9 converted providers of the former `llama.cpp-reranker` type in place (same id, settings, credential and default). Set it as the **reranking** default in Settings (`PUT /api/providers/default-reranking/{id}`, cleared with `DELETE /api/providers/default-reranking`); like every auxiliary default it names a shared provider, and a personal row never holds one (`provider_defaults_private_no_reranking`).

Harness sends `POST {base}/v1/rerank` with `{"model", "query", "documents", "top_n"}`, one to 128 nonblank documents and `top_n` equal to their count, under the provider's request timeout. The three servers share this contract: the answer is `{"model", "object": "list", "usage", "results": [{"index", "relevance_score"}]}`, sorted by descending score and cut to `top_n` (vLLM repeats each document in it); Harness maps each score back to its document by `index`, so the scores come back in input order. A result list without exactly one entry for every index, an index or score that is not a number, a non-finite score, invalid JSON or a body more than 64 KiB larger than the request is a protocol failure, and an HTTP error is reported by its status alone. Scores are kept as sent: Qwen3-Reranker's are probabilities in [0, 1], other rerankers send unbounded logits. Models are the server's `GET /v1/models` and health its `GET /health`.

## OpenAI-compatible transports

llama.cpp, vLLM and TensorFold adapters translate the shared transcript/tool catalogue into their supported chat APIs. Ordinary conversational generation streams with automatic tool selection. Skill learning uses non-streaming private function submissions. These functions are not added to the public agent catalogue.

The adapter validates tool-call identities, framing, finish reasons, usage, bounded text and valid Unicode before accepting output. Unknown tools or malformed arguments can become bounded tool errors; a malformed provider protocol is not silently repaired by a new conversation. Completed output is preserved at the appropriate durable boundary, including accepted prefixes when a later operation fails.

A server can end an accepted stream with an error event instead of a finish reason (TensorFold sends `data: {"error":{...}}` and then `[DONE]`). Harness ends that turn as a provider failure whose message is the provider's own: its `message` (at most 512 characters), plus its `type` and `code` when present; other fields of the event are not kept. Output streamed before the event is saved as partial output. Any other non-null `error` value also ends the turn, with a generic provider-error message; an event that is not valid JSON is still a protocol failure.

A well-formed terminal turn with neither an answer nor a tool call—for example a thinking model that stops inside, or directly after, its reasoning—is an empty terminal response. When that turn produced reasoning and the provider accepts an explicit sampling seed (the OpenAI-compatible TensorFold, vLLM and llama.cpp adapters send it as `seed`), Harness retries the turn once, pending media included, with a seed derived from the run and its position: TensorFold otherwise derives the seed from the prompt and would repeat the identical reply. The stopped attempt's usage is billed; its reasoning is not added to the transcript, and a server warning records the retry (run ID, position, reasoning size and seed; never the reasoning text). If the retry also stops empty, or the turn had no reasoning, or the provider takes no seed (Codex, Claude Code), the run fails: usage and any reasoning are saved first (`…after reasoning; partial output was saved.`). Harness does not continue or reprompt the turn.

A terminal turn whose whole content is tool-call markup—a call the server's parser rejected and returned as text, whether it names a real tool or not—is not an answer either. Harness executes nothing from it, keeps the reply, and continues with a runtime correction. See [bad tool calls](#bad-tool-calls) and [tool calls returned as text](development.md#tool-calls-returned-as-text).

### The request timeout

A provider's **Timeout (seconds)**, 1–86,400 (24 hours), limits silence, not the length of a reply. Every sign of life starts it again: reply text, reasoning, a piece of a tool call, prompt progress, usage, an empty delta and an SSE comment such as `: keepalive`; with Codex and Claude Code, every message of the turn. A model that works for hours is not cut off while it sends something within the timeout. Requests without a stream (summaries, embeddings, speech, images, audio) give no such signs and must finish within it, the wait at the server included. Whether a failed request is repeated depends on its output, not on signs of life ([Run-loop recovery](#run-loop-recovery-and-limits)).

A server that sends keep-alives for ever is waited for until someone chooses **Stop**, which ends the request at once. A connection whose server vanished without closing it does not wait for the timeout: after 60 s without traffic Harness probes it (TCP keepalive) every 15 s, and four unanswered probes end it, so a run notices after about two minutes. A proxy between Harness and the server has limits of its own (nginx's `proxy_read_timeout` is 60 s unless set); a server that is silent for longer needs that limit raised as well.

### Streamed tool calls

Chat shows a tool call while the model writes it: the tool's name with the first piece, then its arguments as they come. Nothing runs before the call is complete and valid, and the transcript records only the complete call. Harness sends no extra request field for this; `"stream": true` is all a server gets.

What a server has to send are OpenAI's `delta.tool_calls` pieces: `index` in each, `id` and `function.name` as soon as they are known, then `function.arguments` in pieces that together are the JSON text. Several calls may take turns, by their `index`.

- A server that holds a call back until it is complete shows it only then. If it also sends nothing meanwhile, the request timeout runs. It should send an SSE comment or an empty delta (`{"choices":[{"index":0,"delta":{}}]}`) every 15 seconds or so; otherwise the timeout has to be longer than its longest call takes to write.
- Claude Code reports the pieces of a call, so its calls are shown the same way.
- Codex (its app-server protocol, 0.180.0) hands a call over when it is complete and reports nothing while the model writes it. Set its timeout longer than a large file takes to write.

### Tool advertisements

Every tool Harness defines stays within 640 tokens of tool advertisement: its name, description and parameter schema as the model receives them. That list is rendered once, at the start of the prompt, so it sits in the cached prefix. A tool that needs more is doing several jobs and is split, as the Playwright tools were. Tests enforce the budget as 2,560 serialized bytes per tool: 640 tokens at 4 bytes each, which stays under 640 tokens at the densest ratio measured with TensorFold's tokenizer (4.05 bytes per token). MCP tools are not Harness's to rewrite and are outside this budget. Descriptions are measured, not guessed.

### Leaked reasoning and control-token markup

Some Gemma 4 fine-tunes write their reasoning markup as text: a wrong or empty channel name, an unclosed channel, or Qwen's `</think>`. A server that splits reasoning only on the exact text `<|channel>thought` then returns the raw markup as the reply, and a server that tokenizes message text with special-token parsing turns literal control-token text in later requests back into real control tokens. Harness works around both at the llama.cpp and vLLM boundary ([`ReasoningMarkup.cs`](../src/Harness.Server/ReasoningMarkup.cs)). Every rule acts only on these exact signatures, so clean provider output and a server that later fixes its own parsing or escaping see no change. TensorFold handles both itself ([its contract](#tensorfold)), and native Codex and Claude Code never pass through this boundary.

The signatures are Gemma's channel, turn and think tokens: `<|channel>`, `<channel|>`, `<|turn>`, `<turn|>` and `<|think|>`. Gemma's tool-call tokens (`<|tool_call>`, `<|tool>`, `<|tool_response>`, `<|"|>` and their closers) are left alone: they bracket call payloads, and removing them would turn a call the server failed to parse into garbled prose. Harness's own [textual tool-call detection](development.md#tool-calls-returned-as-text) reads Qwen/JSON `<tool_call>` envelopes and DeepSeek's `<｜DSML｜ calls>` blocks, which none of these rules touch.

**Provider output.** The stream parser normalizes content as it arrives, so the live stream, the stored reply and reasoning, partial output after a failure, channel delivery (which projects the stored rows) and textual tool-call detection all see the same text. Plain non-streaming replies (summaries and other maintenance text) get the same rules; JSON-schema replies are data and are never rewritten.

- A `<|channel>NAME` line followed by text and `<channel|>` moves that text to the reasoning, after any reasoning the provider sent, separated by a blank line. NAME is a first line of at most 32 characters with no whitespace, and is dropped; a longer or spaced first line is kept as reasoning. A channel with only whitespace in it is dropped.
- A channel still open when the reply finishes (`stop` or `tool_calls`) is the reply: the opener and a completed NAME line are removed and the rest stays content. When the stream stops early (cancellation, a failure or the output limit), the open channel is kept as reasoning instead.
- Any other of the five tokens left in the content is removed. Text that a removal joins into a token is removed too, so normalizing again changes nothing.
- A line consisting only of `</think>` ends the reasoning when the response already carries reasoning (from the provider or a recovered channel): the text before it is appended to the reasoning and the text after it is the reply. It applies only when there is exactly one such line and no `<think>` before it; an inline mention is never a line of its own. Harness does not use "thinking was requested" as a signal, because it cannot establish that reliably for every model (the fine-tune's template matches no pinned profile); every observed occurrence carried provider reasoning.
- The provider's own reasoning loses any of the five tokens too, removed to a fixed point the same way, and a partial token at the end of a streamed delta is held until the next one. Reasoning that is only whitespace afterwards counts as none, and a response whose provider reasoning was only tokens still counts as carrying reasoning for the `</think>` rule. Unlike the reply, the provider's reasoning has no code-block or backtick exception: a token there is removed too. (A fine-tune can write a second `<|channel>` inside its thought channel, which the server then returns as reasoning text.)
- No rule applies inside a fenced code block (three or more backticks or tildes) or to a token written straight after a backtick, as in `` `<|channel>` ``. After a removal at the very start of the reply, its leading blank lines are dropped.

While streaming, Harness holds back only text that could still become a marker or be dropped: a partial token, an open channel's name line (at most 33 characters), a partial `<channel|>` inside a channel, and whitespace that may still be trimmed (a channel's leading whitespace, and leading spaces after a removal at the start). The rest is published as it arrives. An open channel streams live as reasoning. Two cases are corrected only in the stored turn, which replaces the live view when the run's state is saved: an unclosed channel at a normal finish becomes the reply, and the `</think>` rule runs on the finished content. Reasoning recovered from content counts towards the same 1 MiB reasoning limit as the provider's reasoning. A reply whose content is empty after normalization, such as an empty channel, is an ordinary empty terminal response (above).

**Requests.** Message text sent to these providers is made inert: a zero-width space (U+200B) is inserted after the `<` of each of the five exact tokens. This applies to system and runtime text, user messages, assistant history, tool-call arguments (including tokens spelled with JSON escapes, since the server decodes arguments before templating), tool results and replayed reasoning; tool definitions (names, descriptions and schemas) are sent unchanged. The model still sees the characters, but they can no longer encode as control tokens. System text is included because it carries project instructions, memory and skill text that Harness does not author, and Harness never relies on literal control tokens; thinking is switched by template arguments. Assistant history additionally goes through the provider-output rules before replay, so a stored leak is replayed as its visible reply. Recovered text is discarded, and replayed reasoning keeps following the provider's replay policy. Replay has no reliable record of whether the original response carried reasoning, so the `</think>` rule applies there on its structural signature alone; a reply that was already normalized is unchanged. Stored messages are never rewritten, and the web UI still shows a stored leak until it is edited or deleted.

Both request rules are pure functions of the stored message, applied in the single message translation that generation, exact prompt counting and capability probes share. The measured request is therefore the generated request, and a provider's cached prompt prefix stays stable from one request to the next.

### Run-loop recovery and limits

These apply to the deferred-tool loop that Harness runs for llama.cpp, vLLM and TensorFold. Native Codex and Claude Code run their own loops; the rule for [bad tool calls](#bad-tool-calls) covers them too.

<a id="bad-tool-calls"></a>**Bad tool calls.** A run does not end because the model wrote a tool call wrong ([`BadToolCalls.cs`](../src/Harness.Server/BadToolCalls.cs)). Nothing runs from such a call, the model is told what was wrong, and the run goes on:

| What the model wrote | What it is told |
|---|---|
| An unknown tool, arguments that are not JSON or do not fit the tool's schema, a call without a name | A failed result for that call which names the problem |
| A call as plain text | A `[Harness runtime correction]` message (above) |
| A call cut at the output limit | The cut-off result (below) |
| A call ID that an earlier call of the run already has, or none | Nothing: the call runs under an ID that Harness gives it, and its result carries that ID |

Harness counts replies in a row in which no call could run. A reply counts once, however many calls it holds, and one valid call starts the count again. From the third such reply on, the message is plainer and shows a correct call built from the tool's own schema, for example `{"command":"<command>"}` for `exec`. Its length stays the same after that. Ten such replies in a row end the run with an error that names the last problem. Each message is added after what was sent, so the cached prompt stays valid.

Claude Code and Codex answer some bad calls themselves, before Harness sees them: an unknown tool, or arguments that are not JSON. The model gets their words, not Harness's. Claude Code reports these calls, so they are in the transcript and count; Codex does not report them.

**Transient failures.** A provider call that fails before any output is retried: a connection failure, an inactivity timeout before any output (progress frames do not count as output), HTTP 5xx and HTTP 429. "Before any output" means no content, reasoning or tool-call start from that attempt was published, so nothing of it was saved or executed and the identical request is sent again. Up to three retries follow the first attempt, with exponential backoff (2 s doubling, at most 30 s) and equal jitter derived from the run, its output position and the attempt, so delays are reproducible from the run record. A timeout is retried once, since it has already waited a full request timeout. A provider `Retry-After` (seconds or HTTP date) is honoured when it is at most 60 s; a longer one ends the retries instead of retrying earlier than asked. The wait is cancellation-aware. Every retry logs a warning with the run ID, output position, failure kind and status, attempt and delay (never request text). When the retries are spent (or the provider asked for a longer wait) the run [pauses until the provider answers](#provider-outages) instead of failing. Other 4xx responses, protocol and schema failures, context admission refusals, output-limit stops and the provider's own stream error events are not retried. A stream that disconnects after output pauses the run with that output; any other failure after output keeps its partial output and fails as before.

**Provider outages.** See [provider outages](#provider-outages): a provider that stops answering pauses the run instead of failing it.

**Output-limit cut.** A response that ends with `finish_reason` `length` is recovered (`OutputLimitContinuation`), cut text at most twice per run:

- Cut in plain assistant text: the partial text is kept as a normal nonterminal assistant message, and a `[Harness output limit]` notice asks the model to continue from where it stopped. The notice is a Harness-authored input append (origin `internal_wake`, receipt `output_limit_continuation:<assistant message id>`), exactly like the [textual tool-call correction](development.md#tool-calls-returned-as-text). Text that is itself tool-call markup gets that correction instead, with the advice to write less in one call.
- Cut while writing tool calls: none of them runs, even one whose JSON looks complete. Each receives the central cut-off receipt (`… reached its output limit (finish_reason length) after N bytes of arguments … so the call was cut off and no tool ran. Resend it as one complete call, splitting long content across smaller calls.`) under its call ID, and the loop continues as after any tool group. It counts as a [bad tool call](#bad-tool-calls), so it does not end the run by itself.

A third cut of text, a cut inside reasoning only, or a cut on the run's final step-limit call fails the run: `…exhausted its completion-token budget (finish_reason 'length'); partial output was saved.`

**Step limit.** An agent can set `stepLimit`, the maximum number of provider calls one run may make (1–10,000; empty is unlimited, the default). It is copied onto each run when the run is admitted (`runs.step_limit`), so editing the agent changes later runs only. A step is one accepted provider response; transport retries and the empty-reasoning reseed repeat the same step. Before the last allowed call Harness appends a `[Harness step limit]` notice (Harness-authored input append, receipt `step_limit:<run id>`) asking for a summary of what was done, the current status and the next steps. The request otherwise keeps the same tool definitions and tool choice, so the provider's cached prefix stays valid. Tool calls in that final response are answered with failed receipts and never run. The run then ends with `stopReason` `step_limit`: it succeeds with the summary as its answer, or fails with an explicit step-limit error when the final response asked for tools. A final call that fails for another reason (provider failure, output limit, cancellation) ends the run as that failure, without the stop reason. Native Codex and Claude Code ignore the setting.

**Steering.** See [steering an active run](api.md#steering-an-active-run). These providers have no native steering; Harness delivers a steering request before the run's next request, moving a long running command to the background, or as the next turn if the run ends first.

Historical function arguments must be template-ready JSON objects (depth at most 32,
duplicate-free properties and persistable decoded text). Unsafe documents replay
as `{}` with explicit `harnessReplay` original-argument provenance and the unchanged
original result in `receivedResult`; raw stored arguments/results are never rewritten.
Live correction, resumed history, counting, generation and maintenance share this
projection. Valid object arguments, including schema-rejected calls, stay exact.
This prevents a rejected tool call from poisoning TensorFold's native chat template;
it does not authorize execution or replay of an external effect.

Exact prompt measurement is provider-specific. llama.cpp uses its template/tokenization facilities with the actual selected model and matching generation options, and its chat token counter when the prompt holds an image or video ([media](media.md#media_view)); vLLM uses its supported model/tokenization contract. Training context size, another model’s metadata, byte length, or cumulative usage is not substituted for runtime capacity. Required measurement follows the configured timeout and cancellation; informational probes have their own short deadline.

For vLLM, exact counting with JSON output or required/named functions additionally
needs an explicitly verified preparation contract. Set the advanced `vllmRenderer`
field to `hf` only when the active renderer and parser use ordinary Hugging Face
preparation without adding output-format or forced-choice prompt inputs. The
declaration applies to every model selected through that provider. Blank values
remain unqualified. `kimi_k3` records native preparation; its affected counts stay
unavailable until shared native preparation is supported. Tokenizer class and
model names do not establish the active renderer. Ordinary auto-tool requests
without an output schema retain their existing path.

## Provider outages

When a shared HTTP model provider (llama.cpp, vLLM, TensorFold) stops answering, work that needs it pauses and resumes by itself when it is back, instead of failing ([`ProviderOutage.cs`](../src/Harness.Server/ProviderOutage.cs), [`RunProviderPauses.cs`](../src/Harness.Server/RunProviderPauses.cs)). Nothing is added to the model's context or the transcript, and nothing is spoken.

**What counts as down.** One definition, `ProviderTransientRetry.Classify`: a connection failure, DNS failure or reset, a response that ended early, a timeout with no response, HTTP 5xx and HTTP 429, and a stream that disconnects after output. HTTP 503 with a `Retry-After` is a server at its limit (TensorFold with a full request queue), and counts everywhere as HTTP 429 does. A TLS, HTTP-protocol or proxy failure, a stored [credential](#credentials) that cannot be used, a redirect Harness refuses, any other 4xx (400, 401/403, 404, 413, 422), protocol and schema errors, context too long, output limits and the provider's own stream error event are not outages and fail exactly as before. A stream that stalls after output until its inactivity timeout is not an outage either: a model that stalls mid-turn (TensorFold withholding reasoning after a `<tool_call>` opener, for example) would stall again, so that failure stays a failure. Nor is a background completion (compaction, memory or skill work) refused with a 5xx other than 503: its generation may already have been spent, so the job keeps its own retry policy ([curation](memory.md#curation-retry-and-recovery), for example). Pre-turn requests keep their status: exact counting, model metadata and template requests refused with 5xx or 429, or unreachable, count as down, except a llama.cpp count of a prompt with an image or video refused with HTTP 500, which is how that server reports media it cannot decode ([media](media.md#media_view)). Thinking-profile discovery that cannot reach the provider at all now reports it instead of caching an unknown profile, so a run resumed right after an outage never runs on a degraded profile and another prompt prefix.

**Which work pauses.** Conversation runs and everything that runs as a run: subagents, wakes, scheduled (cron) runs and Cloak text and voice replies. A run pauses on its pre-turn provider calls (model metadata and thinking discovery, exact counting, completion admission) and on its generation call. For a failure before any output, the quick retries above come first; once they are spent, or the stream disconnected after output, the run pauses. Background model work defers instead of failing while its provider is down: skill learning, memory curation, Dreaming and Wiki consolidation (the background admission gate refuses dispatch to a provider that is down, with no 10-minute bound, and a job whose own call finds the provider down reports it and is deferred without spending an attempt or recording a hold), and memory indexing (a job waits for the outage's next attempt without spending one of its eight retries). A consolidation also embeds, but its embedding calls handle their own failures (that night's comparison falls back to wording), so a failure that ends a consolidation quantum is always the curator provider's. A provider that also chats is not down because its embedding route fails ([several purposes](#one-provider-for-several-purposes)). Compaction and skill guidance inside a run leave the previous context in place on failure, as before, and the run's own provider call then pauses the run. Manual compaction (a person waiting for its answer) fails as before. A background call's timeout is not an outage: background calls legitimately wait behind foreground work.

**Rate limits.** HTTP 429 (or 503 with a `Retry-After`) first makes Harness send less ([Rate limits](#rate-limits)); the run whose request was refused retries as above. While the server answers others, a refused run only waits for its turn again, and no outage opens. After 10 refusals in a row that request is taken to be refused for itself (one larger than the account's limit, for example), and its refusals count as failures like any other. A server that refuses everything, or asks for more than 60 s, is down for as long as it asked.

**Not paused.** Native Codex and Claude Code run their own tool loops in the owner's Pod: tools run inline during a native turn, so repeating the turn could repeat a tool, and most of their failures (process exit, sign-in) do not say whether the vendor is down. Their failures end the turn, a usage or rate limit in the vendor's own words; such a limit also holds back the account's queued subagents ([Rate limits](#rate-limits)). Speech-to-text, text-to-speech and image or audio generation are not paused: they are called by a person or tool waiting for an answer now, with their own failure messages, and a late transcription or clip is not wanted; they are unchanged. Their health checks (AUTOMATIC1111, Stable Audio, and the speech types' [`GET /v1/models`](media.md#speech)) only feed the status shown in Settings: an outage is opened by a failed conversation, background or embedding call, never by a status read, so no outage exists for these providers and nothing probes them on a schedule.

**One tracker per provider.** The first unit whose provider is down opens that provider's outage; every later one joins it (`ProviderOutageTracker`). A single prober per down provider retries on the schedule: after 30 s, 60 s, 90 s, then every 90 s, indefinitely, until the provider answers or is disabled, removed or edited (an edit or removal is probed at once). It keeps probing while nothing waits: a probe is one health request. A provider's `Retry-After` (up to one hour) can only move the next attempt later. The probe sends no generation: it reads the provider's registry row and calls its health route (`/health`, TensorFold's at its root; `/v1/models` where there is none), with a 10 s deadline. Paused runs and deferred jobs never call the provider themselves. A run that starts while its provider is down joins the outage without a request of its own, and no subagent's run starts then. A real request that fails again within two minutes of a recovery continues that outage's schedule instead of starting over at 30 s. Two providers down at once have two independent outages. The outage is recorded in `provider_outages` (provider, since, next attempt, failed attempts, failure; no private content), so its schedule and notice survive a restart; `GET /api/provider-outages` lists current outages and the caller's paused conversations.

**A paused run.** It stays `running` (its conversation stays busy, so a new message steers or queues exactly as for a running turn), but no worker holds it: the worker records `runs.provider_wait_since` and the pause state (`provider_wait_state`: the loop's counters, accumulated usage and the interrupted call's partial output) and lets the run go. Its interactive terminal sessions close and its owner-Pod lease is released, exactly as at the end of a run, because a pause can last hours and neither survives a restart; its coding turn is not committed and a subagent is not settled, because it has not ended. A restart leaves paused runs waiting (startup recovery fails only runs that were executing), restores their outages with the recorded schedule, and resumes a paused run whose outage record is already gone.

**Resume.** When the probe succeeds, each run paused for that provider becomes claimable again (`provider_wait_resume_at`), oldest first and spread 250 ms apart (at most 5 s); the provider's [places](#runs-at-once) bound how many run at once. A resumed run skips start-of-run maintenance and passive notices (they are not a new turn), rebuilds its context from durable history (its completed tool groups, frames and input are already there) and continues with its counters (step limit, corrections, output-limit recoveries, usage). Its first call is the interrupted one:

| Interrupted with | Resumed as |
|---|---|
| Nothing (pre-output, pre-turn) | the identical request |
| Reply text (no tool call started), provider can continue | the same messages plus the partial reply as the final assistant message, continued: the stored reply is the partial plus the continuation |
| Reply text, provider cannot continue | the identical request; the reply is regenerated and replaces the partial |
| Reasoning only | the identical request (no provider continues an open reasoning block) |
| A half-received tool call | the identical request: no tool ran, so nothing duplicates |

| Provider | Continuation | Why |
|---|---|---|
| vLLM | `continue_final_message: true`, `add_generation_prompt: false` | vLLM's documented chat extension. A refusal (HTTP 4xx) or a continuation that reports reasoning (a reasoning parser took the continued text for reasoning) falls back to regenerating; the refused attempt's usage is billed. |
| llama.cpp | regenerate | llama.cpp refuses an assistant prefill while thinking is enabled, and Harness cannot know the server's thinking default. |
| TensorFold | regenerate | TensorFold declares no continuation. Its replies are deterministic and cache-independent, so the regenerated reply is normally the reply that was interrupted. |
| Codex, Claude Code | not paused | see above |

The partial already shown stays on screen: while paused, the run's snapshot carries it (`providerWait.partialContent`, `partialReasoning`); on resume it is published again at once, a continuation streams after it, and a regenerated turn publishes nothing while it repeats what is shown and only what goes beyond it (it resets the live view if the regenerated text differs). The interrupted call reported no usage, so none is counted; only completed calls are. Accepted output, tool results and channel deliveries from before the pause are durable and never repeated. Media pixels a request carried for the first time (the result of the media view or screenshot just before) are not kept across a pause: the resumed request carries that tool result's text receipt only.

**Ending a pause.** Cancel, Stop, the voice stop word, account disablement, conversation deletion and a rewind or edit (refused while a turn is active, as for any running turn) end a paused run like any other; leaving `running` clears the pause, and Harness finishes the run's bookkeeping (coding turn commit, subagent settlement, wakes) without a worker. A provider disabled, retiring or removed while runs wait for it ends them with "The provider was disabled or removed while this run waited for it.", their partial output saved. An edited provider is probed at once: when its type and model are unchanged its paused runs resume on its new connection settings (base URL, request timeout, configuration); when it now serves another model or type they end with a clear failure, since the turn cannot continue on another model.

**Visibility.** The web transcript shows a live status row on a paused run: the provider, that it is not responding, how long it has been down and when the next attempt is; it clears on resume. The System status menu lists current outages. A Cloak-bound conversation gets one bot message in the bound channel (a voice channel's text chat for voice), posted once and removed when the run resumes or ends; it is never a transcript message ([channels](channels.md#provider-outages)).

## TensorFold

Select **TensorFold** in Settings and enter the server root or OpenAI API base, for example
`http://model-server.lan:8888/v1`. Discover models and select the served model name. TensorFold is a
separate provider type (`tensorfold`), with its own server contract. It can be selected
independently for chat, skill learning, compaction, and memory curation, and for
[embeddings and reranking](#one-provider-for-several-purposes) where the server has them: `POST /v1/embeddings` and
`POST /v1/rerank` with the requests and answers of llama.cpp. A server without such a route, or without the model, is named
as such in the provider's live status. An embedding input longer than the model takes is refused with the code
`context_length_exceeded`; Harness then [splits the text](memory.md#message-and-attachment-indexing), also when the server is registered as llama.cpp. With
vLLM it stays refused. Speech and image generation use their own providers.

The server is called **ProviderOne** since 2026-12-31. This provider type serves both: a server names itself
`tensorfold` or `providerone` in `/health`, in the `object` of its statistics (`….stats`) and in the block of each reply, and
Harness reads either name. Nothing has to be set again after the server is updated.

TensorFold supplies OpenAI chat/tool and structured-output APIs and supports image and video data
URLs when launched with `--vision` and a suitable model. Optional `--vision-urls` permits
server-side retrieval of public HTTP(S) image URLs; Harness's data URL input does not require it.
Model/API support still governs the available input modalities, and native clip, frame and size
limits apply during both exact counting and generation. Harness also applies its 60 MiB serialized
visual-request limit (the 32 MiB conversation request limit plus 28 MiB of encoded media, including
data URL encoding), below the handler's 96 MiB request-body limit.

TensorFold finds the chat template and other metadata stored with the model, and
`--chat-template` is only an optional override. Thinking and related launch flags are defaults that
a request can override.

Harness relies on TensorFold for the following. The launcher lives with the server, in
`deploy/gb10/tensorfold_harness.py` of the TensorFold fork.

- **Exact counting.** `POST /v1/tokenize` counts a native chat request without generating, using the
  loaded model, tool definitions, chat template, request options and media expansion. Oversized
  history can be counted so compaction can reduce it. The response must carry
  `harness_tokenizer_version: 1`, the model name, `context_length` and `count`. Missing required
  counting is reported explicitly; an estimated count is not a substitute.
- **Thinking facts for the loaded model.** Discovery reads the facts under `capabilities` (below)
  and checks the advertised selections with its own render probes. Harness does not read, hash or
  classify the chat template: the template is TensorFold's concern, and changing it changes nothing
  in Harness unless the advertised facts change. Without these facts, explicit thinking requests
  fail before generation (unless the provider configures a control) and reasoning is not
  [replayed](#reasoning-of-earlier-turns).
- **Clean replies.** Reasoning is separated however the model writes it, and `content` and
  `reasoning_content` carry no literal Gemma channel, turn or think tokens. Harness does not
  normalize TensorFold's output.
- **Inert request text.** Control-token text in messages, tool arguments, tool results and replayed
  reasoning is ordinary text to the server. Harness does not escape it for TensorFold.
- **Schema decoding with thinking.** `response_format` applies after reasoning closes, including
  when `thinking_budget` closes it.

The launcher advertises these facts in `capabilities` on each `/v1/tokenize` response; an omitted
or invalid fact is unknown, never guessed:

| Field | Type | Meaning when present | When omitted |
|---|---|---|---|
| `thinking_control` | `{keyword, on_value, off_value, top_level}` or `{supported: false}` | The request field that turns thinking on and off. `keyword` is `enable_thinking`, `thinking`, `enable_reasoning` or `reasoning_effort`; values are distinct JSON scalars; the required boolean `top_level` is `true` only for `reasoning_effort` with string values (sent as a request field), otherwise `false` (sent as a `chat_template_kwargs` entry). Gives the `off` and `on` choices. | No on/off control: explicit `off`/`on` requests fail. |
| `reasoning_efforts` | array of `minimal`, `low`, `medium`, `high`, `xhigh`, `max` | The canonical effort tiers, sent as top-level `reasoning_effort`. They replace `on` as choices (with `off` when `thinking_control` gives one). | No effort tiers. |
| `reasoning_effort_aliases` | object, earlier spelling → canonical choice | Spellings the server still accepts (for persisted selections); they normalize to the canonical choice and are not menu choices. Keys are effort names that are not themselves choices; a key or target that does not fit voids the whole object. | Only `none` → `off`, when `off` exists. |
| `reasoning_replay_field` | `reasoning_content` or `reasoning` | The assistant-message field that carries replayed reasoning. | Reasoning is not replayed, unless a render shows that the template keeps it; then it goes in `reasoning_content`. |
| `preserve_reasoning` | boolean | `true`: replay reasoning from every turn; `false`: only within the current user turn, unless the template has [a switch](#reasoning-of-earlier-turns) that keeps it. | Reasoning is not replayed, unless a render shows that the template keeps it. |
| `reasoning_with_tools` | boolean | `false`: a request with tools offers only the `off` choice. | Thinking is allowed with tools. |
| `structured_output`, `vision`, `video`, `audio` | boolean | `false` refuses JSON-schema output or that input before generation. | Not refused. |

Tool support is not a TensorFold capability field: a request with tools is refused only when a
provider's metadata says `chat_template_caps.supports_tools: false` (llama.cpp's `/props` form),
and `chat_template_caps.supports_parallel_tool_calls: false` makes Harness send
`parallel_tool_calls: false`. Harness validates the advertised selections with render probes
rather than treating arbitrary distinct template output as proof of a supported effort. Counting
and generation apply the same selected mode. Harness sends positive budgets as native
`thinking_budget`, sends no budget for its provider default `-1` so the launch value applies, and
sends only `enable_thinking: false` when Harness requests a zero budget.

TensorFold's prefix cache is engine-owned. Its API has no per-request reuse toggle, so Harness's
background reuse switches do not disable it. Native
`usage.prompt_tokens_details.cached_tokens` records cache reads. Cache-read tokens still occupy context.

Harness reads these keys of the per-request `tensorfold` (or `providerone`) block, converting native seconds to
milliseconds for timing displays:

| Key | Harness metric | TensorFold meaning |
|---|---|---|
| `prefill_s` | input processing | prompt prefill |
| `decode_s` | generation | decoding |
| `decode_tps` | native output rate | `(completion_tokens - 1) / decode_s` |
| `ttft_s` | TTFT | request arrival to the first generated token (stats v2) |
| `queue_s` | queue | lane submission to admission, including a memory hold (stats v2) |
| `prepare_s` | preparation | request arrival to finished template rendering, tokenization and media preprocessing (stats v2) |

The audited 0.6.x parallel CUDA path sends only `prefill_s` and `decode_s` (plus counters Harness
does not read); the other measurements remain unknown when absent, never zero. TensorFold's TTFT
starts at request arrival, unlike vLLM's per-request `time_to_first_token_ms`, which starts when the
request is scheduled. Other keys in the block, such as `stats_version`, are ignored.

The latest-call display also records the same response's reported input, cached-input and
completion token counts. TensorFold terminal events supply statistics only after that model
call finishes. Run token/cache totals accumulate all model calls, while the displayed timing
statistics describe only the latest completed call. Never divide those run totals by the latest
call's duration.

Foreground conversation turns also send `return_progress: true`. A TensorFold server that
implements it answers with llama.cpp-shaped `prompt_progress` events (`total`, `cache`,
`processed`, `time_ms`) while the request waits or prefills, and the chat shows them as
"Processing input · x / y tokens". Harness holds TensorFold progress to the llama.cpp contract:
`cache <= processed <= total`, never regressing, and only before generated output; a violation
fails the turn as a protocol error. The TensorFold 0.6.6 server ignores the field. Background
turns do not request progress, because a yielded background stream replays its prompt.

The provider request timeout is an inactivity deadline: every streamed byte resets it. The
TensorFold 0.6.6 stream sends its role frame at once and an SSE `: keepalive` comment
every 15 seconds while the request waits for a lane or prefills its uncached prompt suffix
(earlier audited releases sent nothing then). It sends nothing while it withholds reasoning
written after a `<tool_call>` opener inside a still-open think block. A silent phase longer
than the configured [timeout](#the-request-timeout) fails the turn with its streamed partial
output saved. Non-streaming maintenance calls have no such bytes: their timeout covers the
whole call, including any time queued behind foreground requests.

TensorFold parses tool calls from the model's text and keeps an envelope it cannot parse, or one
naming an unoffered tool, as ordinary content with finish reason stop. Its `<tool_call>` block
match is non-greedy, so a repeated opener (`<tool_call>\n<tool_call>\n<function=exec>…`, seen
in production with Qwen3.8 Flash on 2026-10-10) leaves a payload that no longer starts with
`<function=` and the whole call arrives as text. DeepSeek's DSML blocks can arrive the same way:
when the block is malformed or names an unoffered tool, or when an unclosed quote, backtick or code
fence in the prose before it makes the call look quoted. Harness does not execute such text; it applies
the bounded correction in [tool calls returned as text](development.md#tool-calls-returned-as-text),
which covers both formats, also when the call names an unoffered tool or is too broken to read.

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
finite denominator and a finite representable result. Harness streams with
`stream_options.include_usage`, so TensorFold sends usage in a separate final `choices: []` event.
Before stats v2 that event has no `tensorfold` block: streamed calls keep their native durations,
but the derived rates stay unknown. Stats v2 repeats the block on the usage event, which pairs them. Missing inputs, zero-duration phases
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
Changed tools/thinking/history and required compaction can reduce reuse; Harness runtime-status
frames are persisted with each run's input, so later runs replay them unchanged. Input delivered
into a running run (boundary event wakes, steering, textual tool-call corrections) is stored with that
run's input message and rendered [where it was sent](execution.md#requests-start-with-what-was-sent). A low hit count is not
proof that caching is disabled, and a high hit count does not establish workload performance.

Additional supported launch controls are:

| Flag | Behavior |
|---|---|
| `--thinking` / `--no-thinking` | Enable or disable the server's reasoning default. |
| `--reasoning-effort low\|medium\|high\|xhigh` | Set the default reasoning effort. |
| `--thinking-budget N` | Default reasoning budget, which a request can override; `0` means no limit. Harness sends a budget only for its bounded background work, and none for ordinary turns, so this value applies to them. |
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
flags or `--checkpoint-slots` does not tune the Flash Next CUDA cache. Improving its
retention policy requires a supported upstream change or a deliberately maintained fork,
with correctness, memory/concurrency and representative cache/latency verification—not an
in-place edit of installed TensorFold dependencies.

### Request priority

Harness sends `priority: "background"` on every TensorFold request whose Harness lane is not
the foreground conversation: skill learning, memory curation and
maintenance, compaction (including compaction inside a run and manual compaction), private
submissions, and subagent turns. Foreground conversation turns send no priority. TensorFold
queues a background request behind foreground ones; when every lane is busy and a foreground
request waits, the newest background stream gives up its lane and later replays from its
prompt, with an identical reply and no resent tokens. Flash Next finishes a background prefill
once it has started, and grammar-constrained or visual streams keep their lane. Background
work can therefore take longer under foreground load. llama.cpp and vLLM never receive the
field: vLLM's `priority` is an integer scheduling value, and llama.cpp has none (it uses the
separate slot pinning described below).

Every TensorFold request names the configured model. TensorFold answers an unknown model name
with HTTP 404, and model discovery already rejects a configured model that the server does not
list.

### Server statistics

Harness reads TensorFold's statistics snapshot, `GET /v1/stats` at the server root (schema
version 1), for three purposes: the System status menu, background admission (below) and the
number of [runs at once](#runs-at-once). The reader is pull-only; no timer polls the server.
Concurrent readers of one server share a single request with a 2-second deadline and a 64 KiB
response limit, and a result is reused for a time that depends on what it showed:

| Result | Meaning | Reused for |
|---|---|---|
| `available` | a schema-1 snapshot | 2 seconds |
| `unsupported` | HTTP 401, 403, 404, 405 or 501, or another `schema_version` | 5 minutes |
| `unavailable` | no response, a transport error or another HTTP error | 30 seconds |
| `invalid` | not JSON, too large, duplicate keys, no integer `schema_version`, another `object` type, or a known field with the wrong type or range | 30 seconds |

TensorFold releases before the statistics endpoint (including 0.6.6) answer 404,
so the System status menu says the server does not report them and Harness gates nothing; the
long reuse keeps the 404 probe out of TensorFold's request log except about every 5 minutes,
and only while something asks. Unknown
fields are ignored, and a field the server omits or sends as null stays unknown, never zero. A
change of result is logged once per server: missing or unreachable statistics at Information,
a rejected snapshot at Warning with a fixed reason, never the response body.

Harness reads the server version, backend, instance ID and start time; lanes; requests in
flight, running and waiting and whether one is held for memory; KV memory use and the
estimated free tokens; and prefix-cache entries, capacity and tokens. These are TensorFold's
independent, advisory readings, not one atomic snapshot, and TensorFold's own admission stays
authoritative. They are volatile operator state: Harness neither stores them nor adds them to
the agent's runtime status block. The System status menu shows them for the default chat
provider and rereads provider status each time the menu opens, with the time of the reading.

### Runs at once

Each model server has its own places for conversation runs ([`RunProviderPlaces.cs`](../src/Harness.Server/RunProviderPlaces.cs)),
so runs queued for one provider never hold up another's. Provider entries with the same type and
base URL are one server and share its places; so are an account's Codex providers, and its Claude
Code providers.

**Requests at once** (configuration field `requestsAtOnce`, optional) on a provider states its
number, 1–64, and comes before everything below; entries that share a server use the smallest one
set. Set it for a server that reports nothing, or to use only part of one. A change applies to the
next run that starts. Like Use for, it is left out of every identity hash. Without it:

| Provider | Runs at once |
|---|---|
| TensorFold | the lanes its statistics report (`limits.lanes`) |
| llama.cpp | the slots `/props` reports (`total_slots`) |
| vLLM | it reports no number, but what it runs and what waits (`/metrics`: `vllm:num_requests_running`, `vllm:num_requests_waiting`): `RunWorker:ConcurrencyPerProvider` more runs than it has while nothing waits, and no more while something does |
| Codex, Claude Code, a vLLM without those gauges | `RunWorker:ConcurrencyPerProvider` (default 4) |

Claude Code takes at most 8, because its sessions share the 1 GiB of the account's native
container (measured with Claude Code 2.1.358: six streaming sessions with 570 kB of context each
peaked at 239 MiB, before their tools' results); people's conversations beside them bring it to 12
at most.

`RunWorker:ConcurrencyPerProvider` is also the least a reporting server gets. A run is not always
generating, and a server with fewer lanes or slots queues the rest itself; with one run on a
one-slot server, one long coding task would keep every other conversation waiting.

- Subagents may fill a server, but do not keep other runs (people's conversations, the main
  agent's own turns, scheduled runs) waiting behind a whole team: up to
  `RunWorker:ConcurrencyPerProvider` of those (or Requests at once, when that is smaller) start
  whatever subagents hold. So a server can get that many runs more than its number.
- llama.cpp serves the requests that wait for a slot in the order they came. So a subagent's
  request waits in Harness while the runs' requests fill the slots (with exactly two slots, while
  another subagent uses [theirs](#prompt-caching-and-accounting)), and a person's request is the
  next one served. Waiting there does not use up the request timeout. Background jobs start by the
  same rule, and their requests fill slots too ([Background admission](#background-admission)).
- While TensorFold holds a request for memory, its lanes do not count: runs start as on a provider
  that does not report a number.
- `RunWorker:MaxConcurrency` (default 64) bounds the whole installation. Its last places (an eighth,
  at most `RunWorker:ConcurrencyPerProvider`) go only to servers below that number, so one large
  server cannot take them all; as many before them go to runs that are not a subagent's.

The [subagent limits](execution.md#subagents) are automatic by default, so these places decide how
many subagents work at once.

Harness reads the number in the background, only for a server that already runs
`RunWorker:ConcurrencyPerProvider` runs, at most every 5 seconds (30 after a failure; llama.cpp's
slots every 5 minutes), and not for a stated number, except TensorFold's memory hold; a server that stops answering keeps its last number while runs execute on
it. The log records each change. Within one provider, an account's runs start in the order they
were queued, except where the first rule above lets a later one start.

### Rate limits

A server that refuses a request for its rate (HTTP 429, or 503 with a `Retry-After`; for Codex and
Claude Code a usage limit, a rate limit or an overloaded service) gets an allowance, for every run
and provider entry on it:

- Refused once, it gets half the requests it had in progress, and never more than it let through.
  The refusals of one burst count as one.
- Nothing is sent before its `Retry-After` has passed (without one: 2 s, doubled for each further
  refusal in a row, at most 30 s). Codex and Claude Code: until the limit resets where they say
  when (Codex in its last notice of the account's used-up window), but at most an hour before one
  request asks again; else 1 minute, doubled up to 15.
- Each request that succeeds after that adds one, up to what the server let through; past that
  number only a minute after the refusal, so its limit is not tried again and again. Once the
  allowance reaches the server's number, or after 10 minutes without a request, it is gone.
- Runs that already execute take turns: each waits for its turn before it sends a request, and
  people's conversations and the main agent go before subagents. Queued subagents start only within
  the allowance. So runs that resume together after an outage do not return together.

A native turn is one request to Harness, whatever it does inside, so it is never held back: a
person sees what the vendor answers. The vendors' programs also retry on their own.
The log says when a limit starts. An allowance is not stored: after a restart the server is asked
again. Token counts and model lists sent before a turn are not held back, but a refusal of one
counts.

Background work (memory, skills, feedback) sends nothing while the server asks for a wait, and
otherwise lets the runs go first ([Background admission](#background-admission)). A background
request that is itself refused opens no outage and holds nobody else back, because the server may
go on serving people: only background work then waits, for the `Retry-After`, or else 1 minute,
doubled up to 15 for each further refusal.

### Background admission

Autonomous background work checks its provider's load just before it dispatches:
skill learning (each stage job), memory curation
(each claimed batch), memory maintenance (each Dreaming or consolidation quantum,
including a consolidation's embedding refresh), and feedback curation (each model request of a
curation job; a provider found down defers the whole job, which then starts again). Work that a run or a person is waiting for
is never gated: conversation turns, subagent turns, compaction inside a
run, and manual compaction.

TensorFold counts as busy when its statistics report any request in flight, running or waiting,
or a request held for memory (so a server with every lane running is busy too). Its schema does
not separate foreground from background requests, so every request counts, including Harness's
own background work and other clients'. A provider of any type counts as busy while its runs take
turns within a [rate limit](#rate-limits), or have as many requests in progress as its Requests at
once states. A llama.cpp server counts as busy while a subagent's request would wait for a slot
([Runs at once](#runs-at-once)), or one does; a background job's own request holds its slot against
subagents and other jobs until it is answered. Only what is listed above is checked: the further
requests of one stage, batch or quantum go when it makes them. A server without statistics, an
unusable reading, or a reading without load fields or slots admits the work.

A busy reading defers the job without consuming an attempt or recording an error: skill
learning and memory curation return the job or batch to pending for 30 seconds, and a maintenance
run is released for 30 seconds. Deferral is bounded per server and workload:
once a workload has been deferred continuously for 10 minutes, one job is admitted anyway and
the window restarts, so each workload still dispatches at least one job per 10 minutes under
sustained load. On TensorFold that job carries `priority: "background"`, so it still serves
foreground requests first. A gap of more than 2 minutes without a deferral ends the window.
The log records when deferral of a workload starts, when it resumes (with the time deferred),
and each bounded admission (a warning), not every recheck. The 10-minute bound is a policy
choice, not a measured throughput limit; the reading it acts on can be up to 2 seconds old.

## Native Codex

The native-worker image pins `codex-cli 0.180.0`, and each owner's worker runs it ([Native worker](execution.md#owner-pods)); each owner authenticates through the supported provider UI, and the private state persists in their native home. One authenticated app-server process per worker is shared lazily, with thread-scoped routing for concurrent conversations. New threads receive developer instructions, dynamic tools (including a run's selected [MCP tools](mcp.md#native-providers), whose changed snapshot starts a new thread) and the appropriate canonical history; an established thread resumes with its new input rather than receiving the whole transcript again. Codex's own `AGENTS.md` discovery is disabled; Harness delivers [project instructions](context.md#project-instructions) in the input instead.

Fresh thread setup allows the full serialized conversation envelope for instructions, tool definitions, history, and user input. Harness injects history in one request, preserving tool-call and result order. A resumed thread omits its old turns from the resume response. If the app-server definitively reports the saved thread missing before starting the turn, Harness clears that continuation and rebuilds once from the canonical history. A failed turn that already streamed output, reported usage, or admitted a callback follows ordinary failure handling.

The account settings and conversation picker use the last verified visible text catalog from the authenticated app-server. The authentication generation and native image identify that catalog. **Check now** requests a live refresh, and account replacement invalidates the previous generation's list. On turn admission, an explicit reasoning effort that disappeared from the selected model's current capabilities requires a new selection or **Provider default**.

Threads and turns run with no native execution environment, and the thread configuration turns
off native shell, exec, image viewing, browser, web search, plugin, agent, goal, planning,
user-input and permission-request tools. Since 0.164.0 the native `apply_patch` tool is offered to
every bundled model whether or not an environment exists, and 0.180.0 has no setting that
withdraws it. A call cannot run without an environment: Codex answers the model with a
"No execution environment is selected for this turn." error, changes no files and sends Harness no
request. Codex can also issue several dynamic-tool calls from one model response at once. Harness answers
them one at a time in arrival order, the same order the Harness transcript records.

GPT-6.2 and later also have a native tool that sends the user a message while the turn goes on
(`send_message_to_user_async`). Harness saves it as an assistant message, before any message
that still streams, and the turn stays open for tool calls and guidance. The `persistent`
effort of GPT-6.3 Astra is not among the selectable efforts: with it the model keeps working after its final
answer and may sleep for hours, which outlasts a Harness run.

Account → Providers offers sign-in even when Codex is already authenticated, and is the only place that offers it (spec 9.1). The native
device-code flow can replace expired access or choose another account without deleting
credentials. Starting a sign-in asks for the account password again when it was not confirmed in the last five
minutes; declining starts nothing, and the time spent typing it does not count against the request's timeout. A
pending sign-in stays with the page while other views are open: its status checks pause until Providers is shown
again, and only Cancel, its expiry or the end of the browser session (which the server settles) ends it. Removing a configured provider does not sign out the owner's account or
remove its private persistent state. Managed sign-in and accepted native execution are
mutually exclusive; ordinary conversations can still run concurrently.

Codex can report cancelled login before a detached credential-persistence task ends.
Harness protects that process from forced kill, closes its input gracefully, keeps output
and process ownership alive, and waits for normal exit zero and settled IO before publishing Cancelled or
Expired. A fresh process then reports actual account presence. Those states describe the
settled interaction; they do not promise credential rollback. Cancellation can race with a
native credential commit. Unknown retirement reports unavailable and quarantines the
writer instead of admitting a replacement. Aborting a browser poll only stops that poll.
The pinned 0.180.0 release also has a native 45-second stdio EOF watchdog. Its forced
nonzero exit cannot prove credential persistence completed and follows that unavailable,
unresolved-scope path; Harness does not disable or patch the vendor watchdog.

An owned, durable pending marker precedes managed login. Verified success waits for the
native account reload and commits a new authentication generation before reporting success.
The generation distinguishes same-email replacement accounts and survives ordinary process
or pod restart; scope version changes rebuild context from preserved canonical history.
Proven pre-spawn rejection preserves the old generation. Possible partial native persistence
keeps the managed continuation scope unresolved until a fresh verified sign-in. Account
status remains inspectable, while the picker requires a catalog verified under a resolved
generation. The metadata journal uses atomic
publication, file flush and Linux directory sync; it does not make the vendor's non-atomic
credential file safe against host loss. No native credential bytes are copied or restored.

The explicit Codex authentication diagnostic endpoint reserves the existing idle native
host and authentication inspection fence. It reads account metadata with `refreshToken:
false` before and after an owned 11-second interval, then closes input and joins normal
exit zero, actual native stderr EOF and all IO. Native stderr read failure marks capture
incomplete and keeps retirement unavailable; bounded diagnostic flags do not expose raw
stderr. Busy admission has no native effects; caller disconnects stop only
their wait. Uncertain retirement keeps the host quarantined. Ordinary status reads do not
add the 11-second observation interval and still require native stderr EOF on retirement.
The diagnostic performs no sign-in or model inference. Native startup can perform
its own automatic token refresh. The response contains account presence, authentication
requirement, whitelisted account type and fixed error/refresh classifications only. Null
account presence and absent diagnostic flags do not establish expired credentials or the
cause of a failure; native SQLite logging has no qualified shutdown-flush guarantee.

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

Continuation fingerprints include the relevant account, model, instructions, tool definitions and configuration. Durable account identity permits continuation across normal restarts; unidentifiable credential scope stays conservative. A failed turn, or a stopped one whose end the provider did not confirm, invalidates its continuation without necessarily killing a healthy shared transport ([after a Stop](execution.md#after-a-stop)). Logout, process exit or actual transport corruption has separate lifecycle handling: a connection whose transport failed is retired once its leases drain and replaced on the next acquisition, never leased again.

Every native server request is answered. A request goes to the turn that owns its thread; one that no turn owns (unscoped, or for a finished turn), one still queued when its turn stops, and one a turn took but could not finish are answered with a JSON-RPC error (`-32600`, not executed), so native never waits on an abandoned request. More than 64 refusals waiting for stdin fail the connection. Logout arrives as an `account/updated` notification through a bounded observer queue; after any dropped observer message, the next authenticated acquisition reads the account again instead of trusting its cached state.

Billed usage follows the growth of the thread's cumulative token total, so a repeated `thread/tokenUsage/updated` adds nothing. Usage the native provider reported before a turn failed, timed out or was cancelled is recorded for the run (Claude Code reports it in its failed `result` frame).

Provider inactivity timeout pauses while Core owns a tool callback; caller cancellation still applies. Do not use this to infer an unlimited wall-clock runtime, guaranteed external cancellation, or exactly-once effects. Explicit `context_compact` uses the existing acknowledged checkpoint; ordinary skill changes do not request a new thread or interrupt loop.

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

Local discovery uses explicit native capability metadata (TensorFold's launcher, above; vLLM's
optional `/tokenizer_info` `capabilities.audio`; llama.cpp's `/props` `chat_template_caps` and `modalities`) or a
configured operator control. Harness never reads, fingerprints or classifies a chat template or a
model name to decide behavior: the template is the provider's responsibility, so a provider's
template change does not change what Harness sends. Generation-free `/v1/tokenize` checks validate
TensorFold's declared selections; distinct output alone does not establish an effort contract.
llama.cpp's `/props` lists the efforts its loaded template renders distinctly in
`chat_template_caps.reasoning_effort_levels`. Harness offers `minimal` to `max` from that list as
they are, sent as top-level `reasoning_effort`, and `none` as `off`. The server has rendered each
one itself, so Harness does not probe them again; an unknown or repeated entry voids the whole list.
A model whose list has no `none` cannot stop thinking: it gets no `off` choice, and background work
that asks for thinking off fails unless the overrides below say what to send. The list names no plain
"on" either, so background work that asks for thinking on always needs the overrides. With them, the
override's `on` and `off` are offered beside the listed efforts. An older server without the list, and
vLLM, advertise no thinking controls, so their choices come only from the overrides.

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
entries. For a provider that has not answered since Harness started, a run waits up to a minute instead, once:
without the answer it would leave out [earlier reasoning](#reasoning-of-earlier-turns), and the server would read
the conversation again, now and once more after the answer. Runs that start meanwhile share that wait and its answer.
A conversation of a voice satellite or voice channel keeps the four seconds, and so do the pages.
Results with known controls are cached for ten minutes; unknown results, and a configured
override the server gave no answer to, for one minute; an immutable provider snapshot pins its resolved profile for the operation. No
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

### Reasoning of earlier turns

A chat template decides whether the model sees the reasoning of earlier turns. Many drop it at each new user message. The
prompt then differs from the cached one from the previous user message on, and the server reads everything after it again:
after a Stop, a normal end, a wake or a steering message. Harness therefore sends the reasoning of all turns
back wherever the server or its template keeps it, and sends the template's own switch when it has one:

| Provider | How Harness knows | What it sends |
|---|---|---|
| llama.cpp | `/props` says `chat_template_caps.supports_preserve_reasoning: true` | `reasoning_content`, and `chat_template_kwargs.preserve_reasoning: true`, which the server passes on under its template's own name |
| vLLM | `/tokenize` renders a short conversation whose earlier turn has reasoning, first as it is, then with the switches | `reasoning`, and when only the switches keep it `chat_template_kwargs` with `preserve_thinking: true` (Qwen 3.6, Gemma 4) and `clear_thinking: false` (GLM) |
| TensorFold | `preserve_reasoning: true`, or the same render through `/v1/tokenize` (a server says nothing when its template keeps reasoning only in requests with tools, as DeepSeek V4's does) | `reasoning_content` or the declared field, and the same switches when needed |

The check generates nothing and is part of the discovery above. A template that keeps reasoning only with a switch gets the
switch with every request, so the prompt stays the same from one request to the next. Gemma 4's switch keeps the reasoning of
steps with tool calls and still drops that of the reply after them, as its model card asks; the server then reads
only that reply again. The reasoning counts in the prompt
size, the context limit and compaction like everything else that is sent. It makes the prompt longer, but the server has it
cached. A template that drops earlier reasoning and has no switch still reads the turns after the previous user message
again. That is the template's rule, and Harness does not work around it.

### The date at the start of the prompt

Some chat templates write today's date at the start of every prompt. At midnight on the server's clock (often UTC) the
prompt then differs from its first line on, and the server reads each open conversation again in full. Harness gives such a template
the day the context window began, that is the day of its last compaction or else of its first message, in the
[instance time zone](../deploy/kubernetes/sites/home/README.md#time-zone). The date stays the same for as long as the window
lasts, and the model reads today's date in the [status](context.md#context_status) of each run. When the two differ, the status says so.

Harness looks for three arguments: `current_date` (Muse), `date_string` (Llama) and `conversation_start_date` (LLM-jp).

| Provider | How Harness knows |
|---|---|
| llama.cpp | The template in `/props` names one of the arguments, and `/apply-template` shows a date given with it. A sleeping server is not woken: its template alone answers |
| vLLM, TensorFold | The conversation rendered for the check above, or the prompt that comes with TensorFold's metadata, has the server's date in it; then one more render shows a date given with the arguments |

This generates nothing. It adds one request per discovery, only for a template that writes a date (or, on llama.cpp, names one of the arguments).
The argument goes out as `chat_template_kwargs` with every request of the conversation, counts included. A request without a
status in it keeps the server's date, because nothing else would tell the model what day it is.

Where Harness changes nothing:

- **The template writes the date and takes none.** gpt-oss, Solar Open, Hunyuan A13B and, with tools, LFM2.5-VL. The first request of a day
  reads the conversation again. A template file without the date, or with a fixed one, avoids that (`--chat-template-file` on
  llama.cpp, `--chat-template` on vLLM); for gpt-oss, vLLM also reads the date from `VLLM_SYSTEM_START_DATE`.
- **The date never changes.** Llama 3.1 and 3.3 write a fixed date on vLLM. llama.cpp sets it to today, so there Harness gives it the day.
- **No date, or only without a system message.** Qwen, Gemma, GLM, DeepSeek, Mistral Small, Granite. Harness always sends a system message.

## Prompt caching and accounting

Stable agent instructions and tool definitions are kept ahead of evolving history. Runtime status and skill information are projected through the appropriate supported carrier, not inserted into stored user text.

llama.cpp receives its native prefix-reuse preference. Harness discovers `total_slots` from `/props`; with exactly two slots it pins main conversations to `id_slot: 0` and compaction, memory, skill-learning, and subagent generation to `id_slot: 1`, so background work leaves the conversation's cached prefix alone. With more, it names no slot: pinned to two, runs would leave the others idle, and llama.cpp itself picks a free slot by the longest shared prefix. `cache_prompt` controls reuse within the selected slot and never provides slot isolation. vLLM cache behavior is engine-owned; Harness does not invent llama.cpp fields for it. Codex owns Responses cache keys and native settings; the app-server protocol does not expose arbitrary cache TTL/breakpoint controls to Harness. Keep the actual provider’s cache settings and metrics consistent with its version. Instance-specific launch fixes are historical records, not universal client parameters.

### What the server must keep

Harness [keeps the start of each request the same](context.md#when-does-the-model-read-the-conversation-again); how long the provider keeps what it has read is its own setting. This is what their documentation said in December 2026:

- **llama.cpp.** A slot holds one conversation. When another request takes the slot (another chat, a subagent, memory or skill work between two messages), a current server moves the conversation to its prompt store in memory and fetches it back later: `--cache-ram`, 8192 MiB by default. A long conversation can need several GiB, so give it more where you can. With `--cache-ram 0`, or a version without the store, that request costs the whole conversation at your next message: run two slots (`--parallel 2`), of which Harness keeps one for conversations.
- **vLLM.** `--enable-prefix-caching` makes sure that it keeps anything. It then keeps what it has read until the memory is needed, and drops the longest unused first; `--kv-offloading-size` adds a buffer in main memory.
- **DeepSeek.** The service keeps a request's text on disk and clears what is not used after hours to days.
- **Codex and Claude Code.** The vendors keep a conversation for minutes to hours after its last request; their programs decide which. After a longer pause it is read again once.

Cache-read/write and prompt/completion counts are recorded only where the provider reports them or the adapter has an exact documented translation. Cached tokens still occupy context. An absent metric is unknown, not zero. Prefix reuse is an optimization, not a correctness boundary or a reason to retain private/incorrect content indefinitely.

Exact prompt counting does not append a fabricated user query to make an invalid transcript
render. Native template rejection stays explicit. Maintenance's separately documented retained-user
measurement envelopes are relative planning weights; finalized full-context admission counts the
actual request unchanged.

For vLLM, launch with `--enable-prompt-tokens-details` to include cached-token details in usage,
and `--enable-per-request-metrics` for per-request timing metrics. The complete provider launch
matrix is also available in the web application's **Help** tab.

## Private skill submissions

Learning exposes exactly one function, forced by name, for its stage: `submit_skill_discovery`, `submit_skill_candidate`, `submit_skill_review` or `submit_skill_usage_review`, or for a confirmation decision `submit_skill_recurrence` or `submit_skill_duplicate`. Both exact counting and generation receive identical messages, schemas, tool choice and thinking policy. An unadvertised, missing or multiple call is rejected; models do not calculate database proof hashes or choose ownership.

Some engines treat named function choice or strictness as advisory. Harness still validates the returned arguments; a declared request capability does not guarantee model quality or grammar enforcement. Skill learning returns recoverable submission/validation failures as paired tool errors, within its remaining three-call stage allowance for the current evidence snapshot and one provider deadline per correction sequence. Every correction is recounted and admitted against foreground activity. Capacity declines, source races, incomplete output, and transport failures do not trigger semantic correction. Missing calls cannot receive a fabricated tool result.

Current operational diagnostics exclude arbitrary model/provider bodies. For parser incompatibility, inspect the pinned adapter contract and effective server configuration.

## Removing a provider

Use the deletion preview. A personal provider touches only its owner. An owned, idle provider can be removed only after explicit default roles and active work that require it are resolved. Idle conversation selections move to the enabled chat default as documented by the confirmation flow, and a coding project that names the provider as its default loses that provider and model pin; historical runs, observations and audit snapshots retain their recorded identity.

The delete request can carry the confirmed preview values so changes between preview and deletion fail rather than migrating an unexpected set of conversations. Source, scope and provider locks protect concurrent admission. A no-longer-current preview must be refreshed; it is not a request to force deletion. A removal that finds the provider already deleted by a concurrent removal answers `404` with an `error` saying it no longer exists, whatever preview values it carried and wherever between its reads and its fence the row went; the preview of such a provider is `404` too. Disabling and deleting are different operations.

Removing a shared provider reaches every account, including disabled and deleting ones, and an Administrator cannot finish another person's work. So an instance default role or a missing shared replacement refuses the request, and otherwise the request fences first: the provider is disabled and marked retiring, in the transaction that records `provider_retirements`, after which no reference anywhere can gain it. Each account is then visited in its own bounded transaction, serialized with account purge on the owner row: idle selections move to the approved shared replacement (the instance Chat default at the time, never a private provider), project pins and a personal preference naming it are cleared, and cron and binding revisions advance. An account with work still running is skipped until it settles, and nothing is reactivated or replayed. The approved replacement is used only while it can still take conversations (enabled, not itself being removed, and with a [Use for](#use-for) that serves them); otherwise the remaining selections stay where they are and the removal reports that an enabled default chat provider must be chosen before it is requested again. The answer is `204` when that finishes at once and `202 { status: "retiring", ownersPending }` otherwise, and `ProviderMaintenanceWorker` finishes it; the foreign key proves nothing still refers to the row before it goes. The preview shows Administrators counts only, never a private name or identifier.

See the [API catalogue](api.md) for authentication, capability, model discovery, defaults, preview and removal routes.

## Implementation reference

[`ProviderRegistry.cs`](../src/Harness.Server/ProviderRegistry.cs); [`ProviderCapabilities.cs`](../src/Harness.Server/ProviderCapabilities.cs); [`ProviderContracts.cs`](../src/Harness.Server/ProviderContracts.cs); [`ProviderDeletion.cs`](../src/Harness.Server/ProviderDeletion.cs); [`ProviderUsage.cs`](../src/Harness.Server/ProviderUsage.cs); [`LlamaCppRerankTransport.cs`](../src/Harness.Server/LlamaCppRerankTransport.cs); [`CodexAppServerRuntime.cs`](../src/Harness.Server/CodexAppServerRuntime.cs); [`OpenAiCompatibleContextService.cs`](../src/Harness.Server/OpenAiCompatibleContextService.cs).

[Documentation index](README.md) · [Project README](../README.md)

## Live internal input

Skill guidance uses the same model-specific role translation for counting and generation. The late-system probe includes both pre-user and post-tool-group positions; rejection falls back to user-role guidance without inventing assistant speech. Codex's supported active-turn steering carries internal advisory text under the expected turn ID, not a synthetic human request or restart fallback. Exact token measurement is never inferred from another model; the native fallback is an explicit byte safety policy. See [deferred and native input](skills.md#deferred-and-native-input).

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


## Native Claude Code

The native-worker image pins the unmodified official Linux x64 Claude Code CLI to
`2.1.358`, and each owner's worker runs it ([Native worker](execution.md#owner-pods)). Harness invokes `-p` with bidirectional `stream-json`; `-d` is a debugging
flag. The native CLI owns subscription authentication, token refresh and its private
persistent account/session state. This provider does not extract subscription OAuth
credentials for a generic Anthropic HTTP adapter.

Connect or reconnect the account in Account → Providers. Open the native HTTPS
sign-in link, complete sign-in in your browser, and paste the complete authorization
code into the temporary password field. Harness forwards it only to the owned native
login process, which runs in the owner's [Claude sign-in Pod](execution.md#claude-sign-in-pod).
The browser and server do not save it in provider configuration, application storage
or logs. Removing a provider keeps the owner's native account; all of that owner's
Claude Code provider configurations use that same account. Cancel waits for native
termination, and uncertain cleanup prevents a replacement writer. Pending login
expires after 15 minutes. The account's private state lives in the owner's native
home. Only the native-worker container of that owner's Pods mounts it; the server
mounts the parent directory to create and remove homes, and the execution container and
web container never see it.

Cancellation ends the sign-in interaction; it does not promise credential rollback.
The native CLI may publish credentials before a cancelled, expired or failed outcome.
Harness refreshes the actual account after every settled outcome. If publication was
possible without verified success, the account can still appear connected while its
execution scope remains unresolved. Complete a new sign-in before resuming execution
or an earlier continuation. Successful managed sign-in advances the scope even when
the email is unchanged. Manual native authentication outside Harness bypasses managed
admission and scope tracking; it requires the owner's Pods to be stopped first. A new
worker process never resumes an earlier process's native session: Claude's continuation
scope includes the worker process, because native account status does not prove a unique
account and organization, so the first turn after a Pod restart rebuilds the session from
the stored conversation.

The provider uses the selected model's native catalog entry to advertise effort
choices. Different models can expose different lists or no selectable effort;
**Provider default** omits an explicit override. Unknown custom model metadata does
not establish effort or image support. Catalog visibility does not prove the signed-in
account has model entitlement. Native failures remain visible.

Harness advertises only the selected Harness tool schemas through an SDK MCP server,
including a run's selected [MCP tools](mcp.md#native-providers) (as `mcp__harness__<server>__<tool>`; Claude Code's
own MCP client stays disabled, so remote servers are reached only through Harness). Descriptions reach the model whole up to
Harness's 10,000-character bound: the CLI would otherwise cut SDK-server tool descriptions at 4,096 characters, so the
process starts with `CLAUDE_CODE_MAX_MCP_DESCRIPTION_LENGTH=10000`. Native builtin tools, local hooks/plugins/skills, automatic memory and project
instruction discovery are disabled. Inputs are marked client-composed so native
slash-command and file-mention expansion cannot reinterpret Harness messages. Tool
calls preserve the native tool-use ID and execute through Harness's authorized
callback, including supported image results. Native session UUIDs provide continuation;
a failed turn publishes none, and a stopped one only when the
CLI confirms the interrupt and what its session holds ([after a Stop](execution.md#after-a-stop)). Native error results
must pass both result subtype and `is_error` validation; their reported usage is still
recorded. A context checkpoint sends its interrupt once. Tool-result echoes (`user`
frames under `--verbose`) are not retained and do not count against the native stream
bound, which covers only the frames a turn consumes. Concurrent account checks (one per
run) share the native status read in flight instead of queueing a read each.

Claude Code handles chat runs, including Harness subagent chat scheduled in the
background. These scheduler lanes use the same native request interface; they do
not imply separate vendor decoding or cache lanes. It does not advertise Harness's exact
prompt token-counting, arbitrary text-completion, embeddings, required tool choice or
private function submission interfaces. Native per-turn usage and context occupancy
are distinct measurements; cumulative native session usage is not added twice or
presented as exact prompt occupancy. Native CLI subscription eligibility, limits and
billing follow the signed-in account's actual plan.

Primary contracts: [CLI reference](https://code.claude.com/docs/en/cli-reference),
[authentication](https://code.claude.com/docs/en/authentication),
[native SDK hosting](https://code.claude.com/docs/en/agent-sdk/hosting), and
[using the SDK with a Claude plan](https://support.claude.com/en/articles/15036540-use-the-claude-agent-sdk-with-your-claude-plan).


## Sign in with ChatGPT investigation

OpenAI's current open-source Sign in with ChatGPT route can authorize eligible
Responses API requests against a ChatGPT plan. Codex is optional for that route.
It has its own dynamic app registration, account/workspace grant, stable host ID,
protected token ownership and refresh lifecycle. This release retains the existing
native Codex sign-in contract. It does not reuse native credentials as a direct
Responses bearer provider or claim Kubernetes hosting eligibility from the VM guide.
