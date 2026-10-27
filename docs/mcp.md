# MCP servers

Harness is an MCP (Model Context Protocol) **client** for remote servers. The owner registers servers in **Settings → MCP servers**; each conversation chooses, server by server and tool by tool, which of their tools its agents may call. Every selected tool is an ordinary function tool in the run's catalogue, so HTTP providers, native Codex and Claude Code all call it through Harness's own admission, policies, persistence and audit. Harness runs no MCP server code: there are no stdio or local servers, and the CLIs' own MCP clients stay disabled.

This guide is the contract home. Routes are listed in the [API](api.md#mcp-servers); design rationale and the phase plan are in [`review/mcp-20261026/`](../review/mcp-20261026/MCP-DESIGN.md). Tools (M1), [prompts](#prompts) and [resources](#resources) (M3) are implemented; OAuth sign-in and elicitation (M2) are not yet, and a server with `authKind: oauth` reports `sign_in_required` without connecting.

## Protocol and SDK

Connections use the official C# SDK, `ModelContextProtocol.Core` (Apache-2.0), pinned to an exact version in [`Harness.Server.csproj`](../src/Harness.Server/Harness.Server.csproj). Only [`McpClientAdapter.cs`](../src/Harness.Server/McpClientAdapter.cs) touches it. The SDK negotiates both eras: it probes the 2026-07-28 `server/discover` and falls back to the `initialize` handshake (2025-xx Streamable HTTP), and with transport `auto` further to legacy HTTP+SSE; `streamable_http` and `sse` force one transport. The negotiated version is stored as the server's `protocolEra`; a server on an older revision is reconnected with that version pinned, so only a Test, a Reconnect or a failed pinned attempt probes again. Harness advertises no client capabilities: sampling, roots and logging are never offered. On 2026-07-28 servers that announce `tools.listChanged` or `prompts.listChanged`, the connection holds a `subscriptions/listen` stream for them; legacy sessions deliver list changes on their own stream. The server's `prompts`, `resources` and `completions` capabilities are recorded at each connection as `capabilities`. The SDK's logging is disabled because its diagnostics can contain request data.

## Network

Every connection is made by the Harness server process through the shared destination guard ([`GuardedConnector.cs`](../src/Harness.Server/GuardedConnector.cs), also used by [web_fetch](web-fetch.md)):

- each connection resolves the host once and is refused unless **every** resolved address is allowed, then connects to exactly an address that passed (no DNS rebinding between check and connect);
- `https` URLs need public addresses; with the server's **Allow private network address** (`allowPrivateNetwork`) loopback, RFC 1918, CGNAT (100.64/10) and IPv6 unique-local addresses are also allowed. Plain `http` is accepted only with the allowance and then reaches only those private addresses. Link-local (including 169.254.169.254), multicast, unspecified and reserved addresses are always refused;
- no proxy; HTTP/1.1 only (HTTP/3 would bypass the connect check);
- redirects are followed by Harness, hop by hop through the guard: same origin only (a cross-origin redirect is refused so credentials never reach another origin), at most five, `307`/`308` resend the request and `301`/`302`/`303` are followed only for `GET`;
- one response body, or one server-sent event of a stream, is limited to 32 MiB.

The same client serves OAuth discovery and tool icons once they exist (M2). In Kubernetes the server needs egress to the configured MCP endpoints ([runbook](../deploy/kubernetes/README.md#mcp-server-egress)).

## Credentials

`authKind` is `none`, `headers` (static request headers), `bearer` (a token sent as `Authorization: Bearer`, optionally with static headers) or `oauth` (M2). Credentials are write-only: the API accepts `credential: {action: keep|replace|remove, headers?, token?}` and returns only `{configured, headerNames}` (names only, for a headers credential). They are stored as AES-256-GCM ciphertext in `mcp_credentials`, bound to the server id and kind, under the operator credential key (`Upstream:CredentialKeyPath`, see [Configuration](configuration.md#credential-key)); switching to `none` or `oauth` deletes them. Header names that the transport owns (`Host`, `Content-Type`, `Accept`, `Mcp-*`, `Last-Event-ID`, hop-by-hop headers) are refused; values are printable ASCII up to 8,192 characters and tokens up to 16,384. Credentials are never logged, never put in URLs or arguments and never sent to the execution sidecar; connection errors are recorded with every credential value replaced by `[redacted]`.

## Storage

[`McpSchema.cs`](../src/Harness.Server/McpSchema.cs) owns the tables:

- `mcp_servers`: the owner-scoped registry. `name` (`^[a-z0-9][a-z0-9-]{0,31}$`, unique per owner) is the tool prefix and cannot change after creation; add a new server instead. Timeouts: connect 1–300 s (default 30), call 1–900 s (default 120); `resultModelBytes` 1,024–262,144 (default 32,768). Discovery state (`server_info`, `instructions` bounded to 2 KiB, `protocol_era`, `last_status`, `last_error`, `last_checked_at`) and `revision`.
- `mcp_server_tools`: one row per tool the server has ever advertised (see [Pinning and review](#pinning-and-review)).
- `mcp_tool_definitions`: the advertised form (name, labelled description, normalized schema) of every pinned definition, immutable and keyed by server, tool and definition hash, so a run's snapshot can be rebuilt exactly after later approvals.
- `mcp_server_prompts`: one row per prompt the server has listed, with its derived command name or the reason it is not offered (see [Prompts](#prompts)). `mcp_servers` also holds `offer_prompts`, `capabilities` and the resource counts of the last listing.
- `mcp_conversation_servers` and `mcp_conversation_tools`: per-conversation selections (a missing row is off).
- `runs.mcp_tools` and `runs.mcp_instructions`: the run snapshot.

## Pinning and review

A tool's **definition** is what the server advertised: name, title, description, input and output schemas and annotations, hashed (SHA-256) over canonical JSON so key order does not matter. The first definition seen is pinned immediately; a newly discovered tool is off by default everywhere. When a later listing advertises a different definition, the change is **held**: `pending_definition`/`pending_sha256` record it and the pinned definition stays the advertised one until the owner approves the pending one (`POST …/approve` with the reviewed `pendingSha256`; a definition that changed again after review is refused). A server that reverts the change clears the pending entry. A tool missing from a complete listing is marked `removed_at` and never advertised; if it returns with a different definition, that change is pending too. `read_only` is the owner's Plan-mode flag; it is pre-filled from `annotations.readOnlyHint` only when the server has **Trust annotations** (`trustAnnotations`). Listings are reconciled on every connection, on Refresh and after list-change notifications (debounced 250 ms).

## Naming

The model-facing name is `sanitize(server) + "__" + sanitize(tool)`, where `sanitize` maps every character outside `[A-Za-z0-9_-]` to `_`. Names longer than 50 characters keep their first 43 characters and gain `_` plus six hex characters of the SHA-256 of the original tool name, so Claude Code's `mcp__harness__` prefix stays within 64. Server names cannot contain `_` and no built-in tool name contains `__`, so the first `__` always ends the server prefix and an MCP name can never equal a built-in. Two tools whose names sanitize alike are refused, not overwritten: the first seen keeps the name and the other gets a `Name collision` `schemaError` (a database index enforces one advertised tool per name and owner). Near-miss name correction (case, `-`/`_`) does not apply to names containing `__`; the model is told the exact advertised name instead.

## Schemas

[`McpSchemaNormalizer`](../src/Harness.Server/McpSchemaNormalizer.cs) derives the advertised schema:

- the top level must be `type: object` (a missing `type` becomes `object`, missing `properties` becomes `{}`); top-level `anyOf`/`oneOf`/`allOf`/`not`/`if` are refused because strict function decoders reject them;
- every parameter gets exactly one top-level `type` (the XML tool-call parsers type arguments only from it): a type list loses `null`; a missing type is inferred from `enum`, `const` or the branches of `anyOf`/`oneOf`/`allOf` (`integer` with `number` is `number`). A parameter whose type cannot be inferred, or that admits several types, makes the tool non-advertisable;
- local `#/$defs/…` and `#/definitions/…` references are inlined (sibling keywords kept, at most eight nested references); remote references are never fetched and, like recursive references and `$dynamicRef`, make the tool non-advertisable; `$schema`, `$id`, `$anchor`, `$comment` and the definition tables are removed;
- the raw schema is limited to 256 KiB, the result to 64 KiB, nesting to 32 levels and 200 parameters; `required` must name declared parameters.

A tool that fails has `schemaError` set and is never advertised; other tools of the server are unaffected. Descriptions are bounded to 10,000 characters and labelled `[MCP server '<name>'; third-party description]`. MCP tools are sent with `RequiresStrictArguments: false` (Harness admission validates them before any request, and the server validates them again); the definition rules of [Development](development.md#model-facing-tool-discovery) otherwise apply unchanged. Each tool carries an approximate token estimate (UTF-8 bytes of its advertised definition / 4) shown per tool and per server.

## Selection

A conversation's selection is **materialized from the defaults when it is created**: a deferred trigger on `conversations` runs at commit, so every creation path (web, projects, channel routing and rotation, `/new`, Cron) copies the servers with **On by default** and, within them, the tools on by default. Later default changes never touch existing conversations, and conversations that existed before a server was added have it off. **Subagent children** have no rows: they use their parent's selection (read-only in the API) and their runs snapshot it.

`PUT /api/conversations/{id}/mcp` applies partial changes. Like model selection it is refused (`409`) while the conversation, or a subagent child using its selection, has queued or running work, so a snapshot never races a change. At most 256 MCP tools can be on in one conversation (switching tools off always works). The conversation SSE snapshot does not carry MCP state; the panel re-reads the endpoint.

## Run snapshot

When a run is claimed, `runs.mcp_tools` records the effective tools (server on, tool on, present, advertisable; at most 256, in name order) as `[{server_id, tool_name, harness_name, definition_sha256}]`, and `runs.mcp_instructions` the instructions of the servers that contribute tools. A run that already has a snapshot keeps it. The catalogue is fixed for the whole run: selection changes, approvals and server failures apply from the next run, so the tool list (and with it prompt caches and native threads) changes at most once per user action.

Every catalogue site reads the snapshot through [`McpRunCatalog`](../src/Harness.Server/McpSelection.cs): the run loop and its counting and runtime-system wrappers (installed whenever the run has MCP tools), admission, textual tool-call detection, runtime status, and maintenance (context status, tool-pair and conversation compaction) together with the compaction configuration fingerprint. Outside a run they use the conversation's latest claimed run. Catalogues are compared structurally, and without MCP tools every list, fingerprint and prompt is unchanged.

**Server instructions** are appended to the system prompt (through `CodingOverlay.EffectiveSystemPrompt`, the single derivation used by assembly, counting and the continuation fingerprint) as a delimited, labelled frame, `[MCP server instructions: third-party text …]` with one `<mcp_server name="…">` block per server, each bounded to 2 KiB; text that would close the frame is neutralized. They reach fingerprints only through the snapshot.

## Execution

A call is admitted against the advertised schema (`ToolCallNormalizer.Compile`): the shared corrections apply, then the call must be an object with every required parameter, no undeclared parameter when the schema is closed, and each value of its parameter's type (and in its `enum`/`const`). A refused call is a `malformed_arguments` receipt and nothing is sent. The dispatch policies then run ([order](execution.md#deny-rules)), and [`McpToolExecutor`](../src/Harness.Server/McpToolExecution.cs) calls the server:

- **Connections** are held by the server process, one per owner and server, opened lazily (or by Test/Reconnect) and replaced when the server's revision changes. A failed connect is retried after 1, 2, 4 and 8 s; five failures within ten minutes mark the server `failed` until the owner tests or reconnects it. At most eight calls per server are in flight.
- **Timeouts:** the call timeout restarts on every progress notification, but no call runs longer than 900 s. Cancelling the run cancels the call (closing the request stream on 2026-07-28; `notifications/cancelled` on legacy sessions).
- **No retries.** A call that times out or loses its connection after it may have been sent gets an `uncertain` receipt: "the outcome is uncertain: a remote request may have occurred". The same wording is used when the run is cancelled, fails, or the server restarts during the call. Failures before anything is sent (connection, backoff, missing credential, capacity) say that nothing was sent; a JSON-RPC error from the server is a failed receipt.
- MCP calls never change the workspace, so they do not trigger coding checkpoints.

## Results

The receipt is JSON: `{status: "succeeded"|"tool_error"|"failed"|"uncertain", server, tool, content, structured_content, source}`. `isError` results are `tool_error` and fail the call. Content maps as follows:

- `text` and `structuredContent` stay in the receipt;
- `resource_link` becomes its URI with name, title, description, MIME type and size;
- an embedded text resource keeps its text and URI;
- images, audio and embedded blobs are saved under the root's `.harness/mcp-output/<execution>/` (at most 32 MiB per result) and listed with their paths. One image (PNG/JPEG/WebP) or WAV audio is also supplied live when the selected model accepts that modality, through the same media path and budget as `media_view` (Codex accepts images only); the others stay files that `media_view` can open.

The model-facing receipt is limited to the server's `resultModelBytes`. When it does not fit, the full receipt is saved as `.harness/mcp-output/<execution>/result.json`, text items are shortened in order, structured content that does not fit is omitted, and the receipt says `truncated` with the `full_result` path. The `source` field labels the result as third-party data, not instructions.

## Policies

- **Project storage**, **Plan mode** and **deny rules** apply in that order, as for every tool ([Execution](execution.md#deny-rules)).
- **Plan mode** refuses an MCP tool unless the owner marked it read-only.
- **Deny rules:** a `tool` rule names a built-in tool exactly, or MCP tools as `<server>__<tool>` where `*` matches any characters (`github__*`, `*__delete_*`). MCP patterns are checked by form because servers add and rename tools; they can never match a built-in.
- There are no approval prompts: per-conversation selection, read-only flags, pinning and deny rules are the controls.

## Native providers

Native Codex receives MCP tools as root `dynamicTools` on thread creation; a changed snapshot changes the continuation fingerprint and starts a new thread. Claude Code receives them through the Harness-owned MCP server as `mcp__harness__<name>`: names stay within `[A-Za-z0-9_-]` and 50 characters, descriptions within 10,000 characters, and the 256-tool limit keeps every catalogue below Claude Code's 1,000. Media follows each adapter's limits (Codex: text and images; Claude Code: images up to its size limit, no audio or video).

## Prompts

A server's prompts are **slash commands** (command source `mcp`, [Commands](commands.md#templates)). Prompts are user-triggered, so they follow the server switch, not the per-tool selection: a prompt is a command in a conversation exactly when its server is on there (a subagent child runs no turn commands), the server advertises `prompts` and its **Offer prompts as commands** setting (`offerPrompts`, default on) is on. Channels use them as text commands (`/github-review …` message text); they are not registered natively on Cloak.

- **Listing.** `prompts/list` is read with the tools (connect, Test, Refresh and list-change notifications; at most 200 prompts and 20 pages) and recorded in `mcp_server_prompts`; prompts missing from a listing get `removedAt`. A listing that fails keeps the last one; the tools stay usable. Prompts are **not pinned**: their text comes from `prompts/get` at every use and is shown in the turn, so pinning the listing would not fix what the model sees. Titles are bounded to 200 characters, descriptions to 2,000, at most 32 arguments.
- **Names.** `/<server>-<prompt>`: lowercased, every character outside `[a-z0-9_-]` becomes `_`; a name over 32 characters keeps its first 25 and gains `-` plus six hex characters of the SHA-256 of `server + "\n" + prompt`. Two prompts of one owner that map to the same name keep it for the first seen; the other gets `commandError` ("Command name collision"). A prompt whose argument names cannot be typed as `name=value` (`[A-Za-z0-9_.-]{1,64}`) or repeat is recorded but not offered. A global template with the same name wins over the prompt, and the prompt wins over workspace and imported files; every shadowing is a listing diagnostic.
- **Arguments.** `name=value` for a declared argument (the value may be `"double"` or `'single'` quoted, with the template quote rule), plus positional values that fill the remaining arguments in declared order, the last taking the rest of the text: `/github-review acme/web focus="error handling"`. An undeclared `key=` is positional text. Missing required arguments refuse the command, naming them with the usage (`mcp_prompt_arguments_missing`). The menu shows the description (`server: title`) and an argument hint (`repo=<…> [focus=<…>]`); when the server advertises `completions`, the web composer completes argument values through `completion/complete` (at most 100 values, 10 s).
- **Expansion.** After the busy check (a busy conversation is refused before anything is requested), Harness calls `prompts/get` with the arguments as strings, within 30 s. The turn is the command header plus one delimited block:

  ```text
  [Harness command /github-review · MCP server 'github' prompt 'review']
  [MCP prompt: third-party text that MCP server 'github' returned for /github-review, which the user chose to send. Messages with role="assistant" were written by the server as part of the prompt; they are not earlier replies of yours.]
  <mcp_prompt_message role="user">
  …
  </mcp_prompt_message>
  <mcp_prompt_message role="assistant">
  …
  </mcp_prompt_message>
  [/MCP prompt]
  ```

  Harness turns are user messages, so the server's roles are labelled inside the block, never turned into assistant messages; text that would close a message or the frame is neutralized. Text is kept; embedded text resources are inline under their URI; resource links are listed (attach them with the composer's Attach MCP resource). Images, audio and binary resources become **attachments of the turn**, named `<command>-<n>.<ext>`: on the web they are staged like uploads ([staging](media.md)) and admitted with the turn, and retired when admission is refused; on a channel they are staged under the inbound event (identified by position and content hash, so a retried event reuses or retires them) together with the message's own files. At most 6 files, 25 MiB each and 150 MiB in all; anything over the limits is named in the turn (`[Not attached: …]`), never dropped silently. A result longer than the 60,000-character turn limit is cut and says so; the frame stays closed.

## Resources

**For the model**, each server that advertises `resources` gets two Harness-defined tools, `<server>__list_resources` and `<server>__read_resource`. They are rows of `mcp_server_tools` (tool names `harness:list_resources` and `harness:read_resource`, `kind` `resource_list`/`resource_read`, which no server tool may use), so they appear in Settings and in the conversation panel, are off by default, are selected per conversation and recorded in run snapshots like every tool, and are always **read-only** (Plan mode allows them; `readOnly` cannot be changed). Their definitions are Harness's own text and are re-pinned without review when Harness changes them; a server that stops advertising resources loses them.

- `list_resources {cursor?, templates?}` returns one page of the server's resources (or, with `templates: true`, its RFC 6570 templates with their variables) and `next_cursor`; entries that do not fit `resultModelBytes` are left out (`entries_omitted`) and the full page is saved under `.harness/mcp-output/<execution>/result.json`.
- `read_resource {uri}` maps the contents like a tool result ([Results](#results)): text inline, bounded; binary contents saved under `.harness/mcp-output/<execution>/`; an image or WAV audio supplied live when the model accepts it. Reads have no effects, so a timeout or a broken connection is a failure, not an uncertain outcome.

**For the user**, the composer's **Attach MCP resource** lists the resources and templates of the servers that are on in the conversation (`GET …/mcp/resources`, paginated, 30 s per page) and attaches one: Harness reads it (`resources/read`, 60 s; a template is expanded per RFC 6570 from the entered variables, with completion when offered) and stages each of its contents as an attachment of the next turn, with the upload path's limits and MIME classification (text as a UTF-8 file named from the URI). The stage is all or nothing. A `resource_link` in an MCP tool result has an **Attach** action in the transcript that does the same. Settings shows each server's prompts, its resource and template counts (at most 1,000 and 200 are counted) and the prompts switch.

## The `/mcp` command

`/mcp` is a control command on the web and on channels (one native Cloak command): `/mcp` lists servers with status and this conversation's state; `/mcp on|off <server>`, `/mcp tools <server>`, `/mcp tool <server> <tool> on|off`, `/mcp status <server>` and `/mcp reconnect <server>` (bounded to 90 s). Changes follow the API's rules, including the lock during queued or running work. See [Commands](commands.md).

## Verification

`McpUnitTests` (naming, normalization, admission, policies, receipts, native boundaries), `McpPromptResourceUnitTests` (command names, argument syntax, prompt rendering and its bounds, RFC 6570 expansion, resource tool definitions, listing bounds), `McpClientIntegrationTests` and `McpPromptResourceIntegrationTests` (the adapter against in-process 2026-07-28, 2025-11-25 and legacy SSE servers hosted with the SDK's server package: eras, pagination, every content kind, progress, cancellation, list changes, credential headers, the SSRF guard, prompts, resources, templates and completion), and the database-backed `McpApiPostgreSqlTests`, `McpPromptResourcePostgreSqlTests` (prompt listing, collisions, availability, precedence, expansion and media, resource tools, picker, attach, completion), `RunWorkerPostgreSqlTests` (`McpTools…`, `McpResourceTools…`, `Counting…`), `ChannelTransportPostgreSqlTests` (`ChannelMessagesRunMcpPrompts…`) and `SubagentStoreTests` (`SubagentChildrenUseTheParentsMcpSelectionReadOnly`). `McpWireContract` checks API responses the way the web decoders read them. These are protocol and integration tests against reference servers, not certification of any third-party server.

## Implementation reference

[`McpModels.cs`](../src/Harness.Server/McpModels.cs); [`McpSchema.cs`](../src/Harness.Server/McpSchema.cs); [`McpStore.cs`](../src/Harness.Server/McpStore.cs); [`McpSelection.cs`](../src/Harness.Server/McpSelection.cs); [`McpToolNaming.cs`](../src/Harness.Server/McpToolNaming.cs); [`McpSchemaNormalizer.cs`](../src/Harness.Server/McpSchemaNormalizer.cs); [`McpClientAdapter.cs`](../src/Harness.Server/McpClientAdapter.cs); [`McpHttp.cs`](../src/Harness.Server/McpHttp.cs); [`McpConnectionManager.cs`](../src/Harness.Server/McpConnectionManager.cs); [`McpToolExecution.cs`](../src/Harness.Server/McpToolExecution.cs); [`McpPrompts.cs`](../src/Harness.Server/McpPrompts.cs); [`McpPromptCommands.cs`](../src/Harness.Server/McpPromptCommands.cs); [`McpResources.cs`](../src/Harness.Server/McpResources.cs); [`McpResourceService.cs`](../src/Harness.Server/McpResourceService.cs); [`McpEndpoints.cs`](../src/Harness.Server/McpEndpoints.cs); [`McpCommands.cs`](../src/Harness.Server/McpCommands.cs); [`CredentialProtector.cs`](../src/Harness.Server/CredentialProtector.cs); [`GuardedConnector.cs`](../src/Harness.Server/GuardedConnector.cs).

[Documentation index](README.md) · [Project README](../README.md)
