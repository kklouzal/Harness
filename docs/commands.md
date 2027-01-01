# Commands and templates

Harness has one server-side command registry for the web composer and channel adapters. A command is either a **control** command, which acts immediately and replies (`/stop`, `/model`), or a **turn** command, which becomes the user's next turn (`/init`, every template). Both surfaces resolve names through the same registry, check the same availability, and run the same handlers. Source: [`CommandRegistry.cs`](../src/Harness.Server/CommandRegistry.cs), [`BuiltInCommands.cs`](../src/Harness.Server/BuiltInCommands.cs), [`CommandTemplates.cs`](../src/Harness.Server/CommandTemplates.cs), [`CommandExpansion.cs`](../src/Harness.Server/CommandExpansion.cs).

## Built-in commands

| Command | Kind | Effect |
|---|---|---|
| `/new` | control | Web: opens a new conversation for the same agent with the current provider, model, thinking level and number of subagents; the old one is kept. Channel: rotates the binding's conversation (see [Channels](channels.md#inbound-text-threads-and-controls)). |
| `/stop`, `/cancel` `[all]` | control | Cancels the conversation's queued or running response, as **Stop** and Escape do. When nothing is active it stops pending autonomous follow-ups (timers, job wakes) without stopping processes. Its subagents go on, and the reply says how many still work; the agent reads their reports with your next message ([After a Stop](execution.md#after-a-stop)). `/stop all` stops them too, at every depth. |
| `/model [exact-model-id]` | control | Lists the provider's models, or selects one exactly and resets thinking to the provider default. Refused while work is queued or running. |
| `/think [level\|default]` | control | Lists or selects the current model's thinking level; `default` clears the saved level. |
| `/status` | control | Conversation, provider, model, thinking and run state (with a provider pause), how many background commands are still running (the ones a channel `/new` waits for), a pending compaction, and a coding conversation's branch and mode. |
| `/help` | control | The commands available in this conversation, including its templates. |
| `/compact` | control | Starts the same manual compaction as the Compact button (idle conversations only). On the web, a compaction that ends without a summary (nothing eligible, not needed, could not run, failed) is reported in a notice with the reason. |
| `/btw <question>` | control | Answers a side question from the conversation's current context without adding anything to it ([below](#side-questions)). |
| `/mcp [on\|off\|tools\|tool\|status\|reconnect …]` | control | Lists this conversation's [MCP servers](mcp.md#the-mcp-command) and switches servers or single tools on and off, also [while the agent works](mcp.md#changes-during-a-run), or reconnects a server. |
| `/init [focus]` | turn | Asks the agent to inspect the workspace and create or improve the root `AGENTS.md` (build/test commands, layout, conventions, gotchas), using only facts it verified. The prompt matches how [project instructions](context.md#project-instructions) are delivered. |
| `/goal [text\|pause\|resume\|stop]` | turn | Gives the conversation a goal that the agent works on until it is met ([below](#goals)). Without an argument it shows the goal and the [task ledger](coding.md#the-task-ledger). |

In a coding conversation (not its subagent transcripts), including one created by a [coding binding](channels.md#coding-bindings) on Cloak, the coding module adds these control commands ([Coding projects](coding.md)):

| Command | Effect |
|---|---|
| `/plan [cancel]` | Plan mode; refused while a turn is active or a subagent is still working (`/stop all` ends both); with running background commands or open Build-mode terminals it needs `cancel`, which cancels the commands and closes the terminals. |
| `/build` | Build mode. |
| `/undo` | Undoes the newest committed turn still in the conversation: rewinds files and conversation to the state before it (files only when only the branch creation precedes it). A sync or milestone the user made outside a turn belongs to no turn and is kept: when one lies between that state and the undone turn, the files and branch go to the newest such checkpoint (how they were when the undone turn started) instead, so the user's commit or rebase stays, and the transcript is rewound to the same turn as otherwise. When the user's own sync came after the turns (it is the newest change), the checkpoints before it name commits the rebase replaced: `/undo` then goes to the same turn as it is on the synced branch, so the base branch's changes stay under it and `/redo` returns the undone turn. Repeated, it steps back one turn each time (refused at the first committed turn, where `/redo` returns what was undone); turns an earlier rewind hid are never its target. |
| `/redo` | Redoes the last rewind until the next message (or until you sync or save a milestone). Rewinds redo newest first: after two `/undo`, one `/redo` returns the last undone turn (the earlier undo stays in effect, files and transcript alike) and a second returns everything. |
| `/checkpoints` | The ten newest checkpoints, the user's own syncs and milestones included. |
| `/diff` | A stat summary of the branch against its base. |

Built-in names and aliases are reserved: no template can replace them. In a delegated (subagent) transcript only `/stop`, `/status` and `/help` are available: its templates and MCP prompts are neither listed nor resolved (no template directory, execution root or prompt listing is read), and invoking one answers `unknown_command`. A subagent's MCP selection is its parent's; the MCP panel shows it read-only.

### Side questions

`/btw <question>` ([`SideQuestions.cs`](../src/Harness.Server/SideQuestions.cs)) asks the conversation's provider and model one bounded question about the conversation and replies with the answer. Nothing is stored in messages, tool history or any model context.

- **Request.** The request is the next turn's projection (`ConversationContextService.PrepareNextTurnAsync`, the same one the context estimate counts) with the question as its input. That projection holds the effective system prompt (`CodingOverlay.EffectiveSystemPrompt`), the visible transcript after the rewind mask and compaction projection, the retained status, project-instruction and coding frames, skill guidance, and the conversation's tools. The question is wrapped in a `[Harness side question]` block that asks for an answer from the conversation alone and names today's date. Instruction changes that the next turn would deliver are not included; the side answer sees what the model has already seen.
- **Prompt caches.** The tools are advertised exactly as in a run, with tool choice `auto`, prompt caching `PreferReuse` and the conversation's reasoning effort. The prompt is therefore the run's prompt plus one message, and the provider reuses and extends the conversation's cached prefix: llama.cpp's slot, vLLM's and TensorFold's prefix caches. Advertising no tools, or tool choice `none`, would change the rendered prefix: TensorFold renders no tools for `none`. A reply that calls a tool (structured or as text) is refused with `side_question_failed` and is never executed.
- **Bounds.** At most 4,096 completion tokens (less when the context has less room; below 256 the question is refused: compact first), and 100 seconds overall, which is below the channel inbox lease. An answer cut at the output limit is returned marked as cut.
- **When.** It is refused (`side_question_busy`) while the conversation has a queued or running turn, a pending compaction or a pending files-and-conversation rewind (the next turn applies its mask): that context is still changing, and the run owns the provider lane, so a concurrent request would contend with it or evict its cache on a single-slot server. Background commands do not block it. Only one side question per conversation runs at a time. It is a foreground request (`ForegroundConversation` lane) that the user is waiting for, so `BackgroundProviderLoadGate` (which defers only autonomous background work) does not apply.
- **Providers.** It works with providers whose prompts Harness assembles and measures and whose tool calls Harness executes: llama.cpp, vLLM and TensorFold. Codex and Claude Code keep the conversation in their own native thread. A side generation there would either add a turn to that thread or start a separate agent session with its own tools, so it is refused with `side_question_unavailable`.
- **Accounting.** Each call is one `side_question_calls` row: provider, model, surface, status `started` → `completed`/`failed`/`unknown`, failure code, prompt, completion and cached tokens. No question or answer text is stored. A row left `started` (a lost accounting write) becomes `unknown` after five minutes or at the next start. While a side question is in flight, its provider cannot be deleted.

On the web the answer is shown as a dismissible **side answer** above the composer, under its question, and never enters the transcript. On a channel it is the command's reply, prefixed "Side answer (not added to the conversation)". Channels run it beside their inbox loop, so other events are not held behind it.

### Goals

`/goal <text>` ([`ConversationGoals.cs`](../src/Harness.Server/ConversationGoals.cs), [`GoalCommands.cs`](../src/Harness.Server/GoalCommands.cs)) starts a turn with the goal (at most 4,000 characters) and the rule for ending it. While the goal is active, Harness sends the agent on whenever a turn ends before the goal is met.

- **How it ends.** The agent ends it in the last line of its reply: `Goal met: <what shows it>` or `Goal blocked: <what it needs from the user>`. Case and Markdown around the line do not matter; the reply is stored and shown as it was written. No other model judges the goal, so a goal met in its first turn costs no extra call.
- **How it goes on.** A turn that ends without that line gets one follow-up event (`[Harness goal]`), which repeats the goal and the rule. It is appended to the conversation and is itself the next working turn, so there is no separate check. It also names the open parts of the conversation's [task ledger](coding.md#the-task-ledger), which then sends no event of its own.
- **When it waits.** Nothing is sent while something else continues the conversation: a waiting message of the user, a subagent, a background command (also one that a restart then interrupts; not one without a time limit, such as a development server, whose end may never come), a timer, a wait or another event. Nor is anything sent while a question the agent asked is open; after your answer, or when you dismiss it, the goal goes on with the end of the next turn. The turn that this starts ends in the same way. The notice of a scheduled job is no turn, so it holds nothing up. A message of the user during a goal is an ordinary turn, after which the goal goes on.
- **When it pauses.** After Stop (also `/stop`), a failed turn, a turn cancelled because its channel message was deleted or its voice device ended it, a turn that used up its steps, two follow-ups in a row in which the agent did nothing, *Settings → Runtime → Goals* follow-ups for one goal (`goalMaximumFollowUps`, default 50), and in Plan mode. A turn that a restart interrupted and Harness resumes keeps the goal. The goal says why it paused. `/goal resume` goes on and counts from 0 again; `/goal pause` pauses it by hand: the running turn ends as usual.
- **Changing it.** `/goal <new text>` replaces the goal. If the earlier one was not finished, the next turn's [status](context.md#the-task-ledger-in-the-status) shows it to the agent once more, so that what you still want of it goes on the [task ledger](coding.md#the-task-ledger). While a turn runs, `/goal` and `/goal resume` take effect when it ends: the running turn was not given the goal, so its reply cannot end it. `/goal stop` ends the goal, and so do **Clear context** and a rewind past the turn that set it. A fork starts without one.
- **Where.** The web app and channel bindings used by one person. A channel for several people, a scheduled job's conversation and a subagent's transcript cannot have a goal. On a channel, `/goal` is message text, handled in order with the messages before it; a voice turn cannot set one, and follow-ups are not spoken.
- **Main goal.** While it is active, paused or blocked, the goal is the main goal of the conversation's [task ledger](coding.md#the-task-ledger). The status shows it again in your words when no copy is near, for example after a summary. The ledger tool can read it but not change it. `/goal` without text also lists the ledger: what is to do, what waits, the rules and what was closed last.
- **Prompts.** A goal changes no system prompt and no tool definition; every text it adds is a message at the end or stands in a turn's status, and later requests repeat it unchanged.
- **Notifications.** A turn that is followed by another sends none; the turn that ends or pauses the goal sends its usual one ([notifications](notifications.md)).

The web shows the goal as the main goal of the [Task Ledger](coding.md#the-task-ledger) above the transcript: its state and first words in the closed line, and, once that is opened, the whole text, how often the agent was sent on, and **Edit**, **Pause** or **Resume**, and **Stop goal** ([snapshot field `goal`](api.md#the-goal)).

## Templates

A template is a markdown file: optional frontmatter, then the prompt body.

```markdown
---
description: Review a pull request
argument-hint: <number> [focus]
---
Review pull request $1 with focus on $2.
Current branch: !`git branch --show-current`
```

**Sources and precedence** (highest first; a shadowed or invalid entry is listed as a diagnostic, never dropped silently):

1. Built-ins.
2. **Global** templates Administrators save in Settings → Commands, available to every account and run under the requesting account's permissions (`command_templates`, revisioned; see the [API](api.md#commands-and-templates)).
3. **MCP prompts** (`mcp`) of the servers that are on in the conversation, as `/<server>-<prompt>` ([MCP prompts](mcp.md#prompts)).
4. **Workspace** templates: `.harness/commands/*.md` in the conversation's execution root (the agent workspace, or a coding conversation's worktree, created first if it is still pending).
5. Read-only imports from the same root: `.opencode/command/*.md`, then `.claude/commands/*.md`.

Global templates outrank workspace files because the workspace is agent-writable and may come from a cloned repository: a file there must not silently replace a command the owner relies on. MCP prompts sit between them: an Administrator configured the server and the owner switched it on, so a workspace file cannot replace its prompts, while the global templates still win. A workspace that needs different behaviour uses another name.

**Files.** The command name is the file name without `.md`. Names are 1–32 lowercase letters, digits, `_` or `-`, starting with a letter or digit (Cloak's command grammar). Files are read with the file tools' confinement: beneath the root, no symbolic links, regular UTF-8 files of at most 32 KiB. Each directory is read non-recursively, at most 100 entries by name. Subdirectories, non-`.md` files, symbolic links, oversized or non-UTF-8 files, bad names and invalid frontmatter are reported in `GET /api/commands` diagnostics and in the composer menu.

**Frontmatter** is a strict YAML subset: `key: value` lines between `---` lines; blank and `#` lines are skipped; values are plain (a trailing ` #` starts a comment), `'single-quoted'` (`''` is a quote) or `"double-quoted"` (only `\"` and `\\` escapes). Multi-line, nested, flow and anchored values are rejected. Keys:

| Key | Value |
|---|---|
| `description` | 1–100 characters, shown in autocomplete and `/help`. |
| `argument-hint` | 1–100 characters, for example `<number> [focus]`. |
| `agent` | An agent name (exact) or ID of the owner. |
| `model` | An exact model ID from the conversation's provider catalog. |
| `subagent` | `true` or `false`. |

Unknown keys make a global or workspace template invalid. In imported files, unknown keys (Claude Code's `allowed-tools`, ...) are ignored with a warning, and OpenCode's `subtask: true` means `subagent: true`.

### Expansion

The body is scanned once; substituted text is never scanned again, so arguments cannot add placeholders or shell commands.

- **Arguments** are split on whitespace. A token that starts with `"` or `'` runs to the next matching quote that is followed by whitespace or the end, and the quotes are removed: `a "b c" 'it's'` is `a`, `b c`, `it's`. A quote anywhere else, or without such a closing quote, is an ordinary character (`don't` stays one token). There are no escapes.
- `$ARGUMENTS` is the whole argument text, trimmed.
- `$1` … `$99` is the n-th token; the highest-numbered placeholder in the template takes that token and all later ones, joined by single spaces. A missing token is empty. `$0`, `$100` and longer digit runs are literal text; `$5.00` is placeholder `$5` followed by `.00`.
- A body without placeholders that receives arguments gets them appended after a blank line.
- `` !`command` `` (one line, no backticks inside; at most 8 per template, 2,000 characters each) runs the command and is replaced by a delimited record on its own lines:

  ```text
  [Harness command output: `git branch --show-current` · exit 0]
  main
  [/Harness command output]
  ```

  The record names the command and its exit code, `timed out after N s`, `cancelled`, `could not run: …`, or `not run: the 60 s interpolation budget was used up`. Output is stdout followed by `[stderr]` and stderr, cut at 8,000 characters with the total byte counts stated. A non-zero exit is recorded, not an error.
- The turn starts with a header line naming the command and its source, for example `[Harness command /review · .harness/commands/review.md]`. The expanded turn (at most 60,000 characters) is the user message the transcript shows and the model receives.

### Shell interpolation

Interpolated commands run in the sandbox through the execution runtime, like the `exec` tool: the same Landlock confinement, environment (`HOME`, `TMPDIR`, `PATH` of the root) and working directory, with a 30 s timeout per command and 60 s for the whole template. Commands run one after another and share one foreground scope, which Harness always closes and joins afterwards; an unconfirmed settlement fails the command instead of admitting a turn. Cancelling the request (closing the page, a channel shutdown) cancels the running command.

Inside `` !`…` `` the placeholders are not substituted. The arguments are the shell's positional parameters (`"$1"`, `"$@"`) and `$ARGUMENTS` is a shell variable, so argument text is always data to the shell: quote them as in any script. Before anything runs, every interpolated command of the template is checked by the same dispatch policies as an `exec` call in that conversation's execution root ([deny rules](execution.md#deny-rules), and plan mode in coding conversations); one denial refuses the whole command with its reason and nothing runs.

Interpolation is not run while the conversation is busy (an active or queued run, pending compaction or a due internal wake), also for a template that runs in a [separate conversation](#agent-model-and-subagent), whose commands still run in this conversation's execution root: the web returns the turn-admission conflict, and a channel message waits in its queue and expands when the conversation is free. A retried web request with the same `requestId` returns the turn it already admitted without running the commands again; when two requests with one `requestId` race, both may run the commands, but only one turn (and for a separate-conversation template one conversation) is admitted; the other request returns that turn or a conflict.

### `agent`, `model` and `subagent`

Harness selects the provider model per conversation, and a model or agent change starts a new context window (dropping prompt caches and native threads), so templates do not switch for one turn and back:

- `model` switches the conversation's model, exactly like `/model` (thinking returns to the provider default), atomically with admitting the turn: a refused admission leaves the selection unchanged, and a selection changed meanwhile refuses the command. The model must be in the current provider's catalog. The switch persists; use `/model` to change back.
- A conversation belongs to one agent. A template whose `agent` names another agent, or that sets `subagent: true`, runs in a **new conversation** of that agent (or the same agent) with this conversation's provider and the template's model, leaving the current conversation's context untouched. Harness subagents are delegations owned by an active parent run, so a command cannot start one; the new conversation gives the same isolation, and the web opens it. Channel bindings show one conversation, so such templates are refused there with a reply, and a channel's `/help` leaves `subagent: true` templates out.

## Surfaces

**Web.** Typing `/` at the start of the composer opens the command menu (`GET /api/commands?conversation_id=`), re-read each time it opens so edited workspace files appear. Up/Down move, Tab completes the highlighted command, and Enter completes it too unless its name (or alias) is already typed in full, in which case Enter runs it; Escape closes. Submitting `/name args` runs the command when `name` is listed for the conversation (`POST /api/conversations/{id}/commands`); any other text, including other text that starts with `/`, is sent as a message. Commands do not take the composer's attachments and are not queued: a turn command while the conversation is busy returns `409`, and a queued message cannot be edited into a command. A turn command continues the context chosen under **Context to continue**, like a message. While a command runs, its notice offers **Cancel** (which aborts the request; a `/btw` in flight is cancelled on the server) and another command is refused with a note until it ends. A command turn can carry its own files (an MCP prompt's images and audio): the surface stages them through its attachment seam under the per-turn limits and admits them with the turn. MCP prompt commands show their server, description and argument hint, and complete argument values when the server offers completion. Replies appear as a dismissible notice kept per conversation (an answered `/btw` as a side answer), so a reply that arrives while another conversation is shown waits in its own; `/model` and `/think` update the header selection, `/new` and separate-conversation templates open the new conversation. Global templates are edited in Settings → Commands.

**Channels.** See [Channels](channels.md#inbound-text-threads-and-controls): control commands are a generic `command` event; turn commands, templates and MCP prompts are message text (processed beside the inbox loop, each bounded below its lease; `prompts/get` takes at most 30 s), and a prompt's files are staged under the inbound event with the message's own.

## Extending the registry

A feature module adds commands without editing the registry:

```csharp
internal sealed class PlanCommands(...) : ICommandModule
{
    public IEnumerable<CommandDefinition> Commands =>
    [
        new("plan", "Switch this coding conversation to plan mode", CommandKind.Control, PlanAsync,
            Availability: (route, surface, token) => IsCodingConversationAsync(route, token)),
    ];
}
// Program.cs
builder.Services.AddSingleton<ICommandModule, PlanCommands>();
```

- `CommandDefinition(Name, Description, Kind, Handler, Argument?, Aliases?, Availability?, HelpSummary?, Authorization, LongRunning)`: name and alias grammar as above, description 1–100 characters (it is also the native Cloak description), at most one free-text `CommandArgument(Name, Description, Hint)`. `LongRunning` (control commands only) marks a handler that calls a provider or runs worktree git or cleanup work (`/btw`; the coding `/plan`, `/undo`, `/redo`, `/diff`); it must bound itself below the channel inbox lease (two minutes), and channels run it beside their inbox loop. The registry validates every definition and rejects duplicate names or aliases at startup.
- `Availability(route, surface, token)` decides per conversation and surface (for example "coding conversations only"); unavailable commands are not listed and are refused when invoked.
- The handler receives a `CommandInvocation`: the authorized `CommandRoute` (owner, conversation, agent, provider and selection, label), the arguments, the surface's `ICommandRouteAuthority` (re-read it with `lockRows: true` inside a mutating transaction and compare it with the planned route), the channel origin and the request key. It returns a `CommandResult`: a reply (`Completed`/`Failed` with a stable disposition and message), `TurnRequested(CommandTurn)` for a turn the surface admits with its own provenance, or `Denied`. Tones derive from the disposition (`*_unavailable`/`*failed*` error; `*rejected*`/`*busy*`/`*changed*` warning).
- Built-ins are registered natively on Cloak (at most 40 names and aliases in total, within Cloak's 50-command cap).

Feature modules register their own commands: `/btw` is registered by `SideQuestionCommands`; `/pr` (open or update this coding conversation's pull request; available when its project has a GitHub upstream, see [GitHub upstream](upstream.md#pull-requests)) is registered by `UpstreamCommands`, and the coding commands above by `CodingCommands`. `/mcp` is registered by `McpCommands`.

[Documentation index](README.md)
