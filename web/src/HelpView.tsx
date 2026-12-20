import { useState } from 'react'
import {
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
} from './AppPrimitives.tsx'
import { administrativeViewIds, workspaceClasses, workspaceViewIds, workspaceViews, type WorkspaceViewId } from './viewArchitecture.ts'
import { filterPaletteItems, isApplePlatform, paletteShortcutLabel } from './commandPalette.ts'
import { viewRouteHash } from './viewRoute.ts'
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

/** The guide's topics in reading order; the rail and the article are both drawn from it, so they cannot disagree. */
const guideTopics = [
  { id: 'help-start', keywords: 'navigate search magnifier menu find dashboard setup', title: 'Getting around', summary: 'Views, search and status' },
  { id: 'help-chat', keywords: 'messages conversations files attachments upload paste queue queued answer edit resend clear compact skills gear reasoning injections tools', title: 'Chat', summary: 'Messages, files and context' },
  { id: 'help-commands', keywords: 'slash command templates autocomplete custom shortcuts', title: 'Slash commands', summary: 'Typed in the message box' },
  { id: 'help-coding', keywords: 'code git repository branch files terminal plan build rewind review pull request checkpoint', title: 'Coding', summary: 'Projects, changes and rewinds' },
  { id: 'help-teams', keywords: 'teammates tasks child messages delegation', title: 'Subagents', summary: 'Teams an agent starts' },
  { id: 'help-agents', keywords: 'system prompts memory wiki dreaming active remember forget skills learned', title: 'Agents and memory', summary: 'Prompts, Wiki and skills' },
  { id: 'help-cron', keywords: 'cron jobs daily interval schedule calendar time zone', title: 'Cron', summary: 'Scheduled prompts' },
  { id: 'help-devices', keywords: 'ssh companion install pairing register permissions folders satellite keys approvals', title: 'Devices and SSH', summary: 'Your computers and hosts' },
  { id: 'help-channels', keywords: 'cloak bindings channel bot accounts access users speech voice text replies forums', title: 'Channels', summary: 'Cloak text and voice' },
  { id: 'help-usage', keywords: 'metrics spending pricing reports per model provider tokens', title: 'Usage', summary: 'Tokens, speed and cost' },
  { id: 'help-account', keywords: 'theme appearance dark light password reset recovery email sessions desktop notifications feedback screenshot sounds personal login codex claude mcp', title: 'Account', summary: 'Sign-in, providers, notifications' },
  { id: 'help-admin', keywords: 'admin feedback smtp mail invitations access rules guardrails settings providers api keys search ebay tool servers mcp languages', title: 'Administration', summary: 'Accounts, providers and limits' },
  { id: 'help-keyboard', keywords: 'enter tab escape shortcuts ctrl command hotkeys time zone', title: 'Keyboard and times', summary: 'Shortcuts and how times are shown' },
] as const

const providerTopics = [
  { id: 'provider-setup', title: 'Provider setup', summary: 'Shared requirements' },
  { id: 'vllm-launch', title: 'vLLM', summary: 'Flags and feature gates' },
  { id: 'llama-launch', title: 'llama.cpp', summary: 'Flags, slots, and cache lanes' },
  { id: 'tensorfold-launch', title: 'TensorFold', summary: 'Setup, flags, and tokenizer requirements' },
  { id: 'reasoning-controls', title: 'Reasoning', summary: 'Effort and token budgets' },
  { id: 'telemetry', title: 'Telemetry', summary: 'Cache and provider metrics' },
  { id: 'maintenance-status', title: 'Maintenance', summary: 'Failures, recovery, and execution status' },
] as const

const helpSearch = [...guideTopics, ...providerTopics].map(topic => ({
  id: topic.id, group: 'Help' as const, label: topic.title, detail: topic.summary, keywords: 'keywords' in topic ? topic.keywords : '',
}))

function HelpNavigation() {
  const [query, setQuery] = useState('')
  const matches = new Set(filterPaletteItems(helpSearch, query, helpSearch.length).map(topic => topic.id))
  const guides = guideTopics.filter(topic => matches.has(topic.id))
  const references = providerTopics.filter(topic => matches.has(topic.id))
  const link = (topic: { id: string; title: string; summary: string }) =>
    <a className={workspaceClasses.row} href={`#${topic.id}`} key={topic.id}><span><strong>{topic.title}</strong><small>{topic.summary}</small></span></a>
  return (
    <WorkspaceRail labelledBy="help-title">
      <WorkspaceHeader eyebrow="Reference" title="Help" titleId="help-title" />
      <label className="rail-search">
        <span className="visually-hidden">Filter help topics</span>
        <input type="search" placeholder="Filter help topics" maxLength={128} autoComplete="off"
          value={query} onChange={event => setQuery(event.target.value)} />
      </label>
      <nav aria-label="Help topics" className={`${workspaceClasses.list} help-navigation`}>
        {query.trim() && <p role="status" className={matches.size ? 'visually-hidden' : 'muted'}>
          {matches.size ? `${matches.size} matching ${matches.size === 1 ? 'topic' : 'topics'}` : 'No topics found. Try another word or clear the search.'}
        </p>}
        {guides.length > 0 && <p className="eyebrow help-navigation-group">Using Harness</p>}
        {guides.map(link)}
        {references.length > 0 && <p className="eyebrow help-navigation-group">Running model servers</p>}
        {references.map(link)}
      </nav>
    </WorkspaceRail>
  )
}

const applePlatform = typeof navigator !== 'undefined' && isApplePlatform(navigator.platform)

/** The views in navigation order with what each is for; the two administrative ones say so. */
const viewPurposes: Record<WorkspaceViewId, string> = {
  chat: 'Talk to an agent. Chat mode holds ordinary conversations; Coding mode holds conversations that work in a project.',
  cron: 'Prompts an agent runs on a schedule.',
  agents: 'Each agent’s name, system prompt, step limit and active memory.',
  devices: 'Computers running the Harness companion, and SSH hosts, where your agents can run tools.',
  'memory-wiki': 'The pages an agent has remembered, with their upkeep.',
  'skill-library': 'Procedures learned from past work or written by you, shared by all your agents.',
  'channel-bindings': 'Which Cloak channels reach which agent, who may talk and the voice options.',
  settings: 'Providers, accounts, limits, rules and the other configuration shared by everyone.',
  usage: 'Tokens, speed, failures and estimated cost of the provider calls made for you, including the System work Harness does in the background; Administrators also see every account and the whole Harness.',
  account: 'Your profile, password, sessions, own providers and tool-server sign-ins, rules, notifications, storage use and feedback.',
  help: 'This guide.',
}

export function HelpView({ administrator }: { administrator: boolean }) {
  const shortcut = paletteShortcutLabel(applePlatform)
  return (
    <WorkspaceFrame labelledBy="help-title" railLabel="Help topics" view="help" rail={<HelpNavigation />}>
      <WorkspaceContent label="Harness help">
        <WorkspaceHeader eyebrow="Guide and reference" title="Using Harness" titleId="help-content-title" meta="What each view is for and how to work in it, then the launch reference for model servers." />
        <WorkspaceBody as="article" className="help-content" labelledBy="help-content-title" scrollFocusable>
          <section className={workspaceClasses.surface} id="help-start">
            <WorkspaceSurfaceHeader title="Getting around" description="Switch views, search, check system status or send feedback from the top bar." />
            <p>To get started, open <strong>Chat</strong>, choose an agent, then select <strong>Start a conversation</strong>. Type a message and press <kbd>Enter</kbd>. Use <kbd>{shortcut}</kbd> to find a view or return to a conversation. On a phone, use the menu beside the Harness logo to switch views.</p>
            <dl className="help-flag-list help-term-list">
              {workspaceViewIds.map((view) => <div key={view}>
                <dt>{view === 'help' || !administrator && administrativeViewIds.includes(view)
                  ? workspaceViews[view].label
                  : <a href={viewRouteHash(view)}>{workspaceViews[view].label}</a>}
                  {administrativeViewIds.includes(view) && <small> Administrators</small>}</dt>
                <dd>{viewPurposes[view]}</dd>
              </div>)}
            </dl>
            <p><strong>Go to</strong> (the magnifier, or <kbd>{shortcut}</kbd>) is one search over the views, your Account panels, Settings sections for Administrators, your agents and your conversations: the current agent’s at once, and from two typed characters the titles of every agent’s. It also offers <strong>New conversation</strong>, <strong>Add cron job</strong> and <strong>Send feedback</strong>. Type a few letters, move with the arrow keys and press Enter.</p>
            <p>On a phone the views are behind the button that names the current one, and a view shows one pane at a time: the page you opened, with a back control at the top that shows its list (conversations, jobs, sections) again.</p>
            <p>The browser’s Back and Forward buttons move between views and between Settings sections, and each has its own address, which you can bookmark. A reload reopens the view you were in with the same agent and conversation. Each agent remembers the conversation and Wiki page you last had open.</p>
            <p>The <strong>status</strong> pill shows whether Harness and its database answer and which provider and model new conversations use by default. Open it for details, including any provider that is down and the conversations waiting for it; they continue by themselves when it returns.</p>
            <p><strong>Feedback</strong>, at the right end, sends a problem, idea or question to the Administrators, with an optional screenshot. Account → Feedback shows what you sent and its status.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-chat">
            <WorkspaceSurfaceHeader title="Chat" description="One agent at a time; each conversation keeps its own provider, model and thinking level." />
            <p>Choose the agent above the conversation list. <strong>Start a conversation</strong> opens the message box for a new chat, titled later from its first message; <strong>New conversation</strong> at the bottom of the list starts one with a title you type, and <strong>Manage selected</strong> renames or deletes. The list is ordered by latest activity. <strong>Search titles and messages</strong> finds a conversation of any of your agents by its title or by words in its messages; a message result opens its conversation at that message, marked for a moment, with <strong>Jump to latest</strong> to return to the newest ones. A conversation moves to the top of the list as soon as a turn starts in it, also from another tab, another device or a channel. A conversation that a Cloak channel is bound to carries a badge; what you type here is not sent to that channel.</p>
            <p>The settings by the title control the provider, model and thinking level. On a phone, tap the model name to open them. If the model list fails to load, <strong>Reload models</strong> asks the current provider again. <strong>MCP</strong> chooses the tool servers this conversation may use.</p>
            <p>Write in the message box. <kbd>Enter</kbd> sends and <kbd>Shift</kbd>+<kbd>Enter</kbd> starts a new line. <strong>Attach files</strong>, or paste a file, to send it with the message.</p>
            <p>While the agent works, <strong>Queue</strong> saves your message for a separate turn. Messages run in the order you sent them. The server keeps the queue, so the messages are sent even when this page is closed, and every tab and device shows the same list, where each waiting message can be edited or deleted until it is sent. A conversation holds at most 20 waiting messages on the server; further ones wait in this tab and join as the earlier ones are sent. While the queue waits for your answer with nothing working, a 21st message is refused until you answer or delete one.</p>
            <p><strong>Steer</strong> is the other choice for the first waiting message: it goes into the work that is running now (the agent reads it at its next pause) instead of waiting for a turn of its own; a message with files always waits. With Claude Code the button reads <strong>Interrupt</strong>: it stops the work and sends the message as the next turn. <strong>Stop</strong> ends the work in progress, and the next queued message follows it.</p>
            <p>When the agent ends its work with a question for you, the queue waits: those messages were written before the question, so they are sent, in order, only after you answer or dismiss it. While messages wait like that with nothing working (for your answer, or because a deletion stopped the work and was then refused), <strong>Clear context</strong> and <strong>Compact</strong> still work and leave them waiting, and editing an earlier message sends them after the edited one. Deleting the conversation stops the work and discards its queued messages; the confirmation says how many.</p>
            <p>The title shows the current state: working, waiting to start, paused for a provider that is not responding, or compacting. When the agent has set a timer to continue later, the conversation shows <strong>Paused until</strong> with the time and the reason; <strong>Cancel</strong> beside it removes the timer, and nothing then resumes the conversation by itself.</p>
            <p>Every message has <strong>Copy</strong>, which copies its Markdown source, and every code block has its own. When you have scrolled up, <strong>Jump to latest</strong> returns to the newest message and follows new output again.</p>
            <p><strong>Edit</strong> on one of your messages puts it back in the box; sending it hides that message and everything after it and continues from there.</p>
            <p>When an agent asks you something, or a device asks before a risky change, a card appears in the conversation and the Chat entry shows a count. The agent waits for your answer.</p>
            <p>The line under the message box shows how much of the model’s context the conversation uses. Older history is summarized automatically when it fills; <strong>Compact</strong> does that now, and <strong>Clear context</strong> starts the model’s context empty while keeping the messages on screen. On a phone, tap <strong>Context</strong> beside Send to see both actions. The gear beside Skills opens conversation display options. <strong>Expand Tools</strong> opens the tool groups, which start collapsed. <strong>Expand Reasoning</strong> opens the model’s thinking, and <strong>Show Injections</strong> shows what Harness added to the prompt (remembered facts, status, instructions). While you type on a phone with the keyboard up, the top bar, the Runtime strip and the way back to the list step aside for the conversation; <strong>More</strong> beside the message box shows them again, and so does leaving the message box.</p>
            <p><strong>Runtime</strong>, at the right edge, lists the commands and terminals the conversation started, with their output and a way to stop them.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-commands">
            <WorkspaceSurfaceHeader title="Slash commands" description="Type / at the start of a message; a menu lists what this conversation offers. The same commands work from a Cloak channel." />
            <dl className="help-flag-list">
              <div><dt><code>/new</code></dt><dd>Starts a new conversation with the same agent, provider, model and thinking level. The old one is kept.</dd></div>
              <div><dt><code>/stop</code>, <code>/cancel</code></dt><dd>Cancels the queued or running response. With nothing running, stops pending follow-ups such as timers.</dd></div>
              <div><dt><code>/model [id]</code></dt><dd>Lists the provider’s models, or selects one by its exact ID.</dd></div>
              <div><dt><code>/think [level|default]</code></dt><dd>Lists or sets the thinking level of the current model.</dd></div>
              <div><dt><code>/status</code></dt><dd>The conversation’s provider, model, thinking level and whether anything is running.</dd></div>
              <div><dt><code>/help</code></dt><dd>The commands available in this conversation, including its templates.</dd></div>
              <div><dt><code>/compact</code></dt><dd>Summarizes older history now, like the Compact button.</dd></div>
              <div><dt><code>/btw question</code></dt><dd>Answers a side question from the conversation as it stands, without adding the question or the answer to it. Not available with Codex or Claude Code.</dd></div>
              <div><dt><code>/mcp …</code></dt><dd>Lists this conversation’s MCP servers and switches servers or single tools on and off.</dd></div>
              <div><dt><code>/init [focus]</code></dt><dd>Asks the agent to inspect the workspace and write or improve its <code>AGENTS.md</code>.</dd></div>
              <div><dt><code>/plan</code>, <code>/build</code></dt><dd>Coding conversations: Plan mode reads and proposes without changing files; Build mode makes the changes.</dd></div>
              <div><dt><code>/undo</code>, <code>/redo</code></dt><dd>Coding conversations: take back the newest turn’s file changes and messages, or restore them.</dd></div>
              <div><dt><code>/checkpoints</code>, <code>/diff</code></dt><dd>Coding conversations: the newest checkpoints, and a summary of the branch’s changes.</dd></div>
            </dl>
            <p>Templates add commands of your own: a markdown file whose text becomes the message, with <code>$ARGUMENTS</code>, <code>$1</code>, <code>$2</code> replaced by what you type after the name. Administrators manage the shared ones under Settings → Commands; a project can carry its own in <code>.harness/commands/</code>. Prompts offered by a connected MCP server appear in the same menu.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-coding">
            <WorkspaceSurfaceHeader title="Coding" description="Chat → Coding: conversations that work in a git repository Harness manages." />
            <p>A <strong>project</strong> is a repository: empty, copied from an agent’s workspace or cloned from GitHub, stored on the server or on a network share. Every coding conversation gets its own branch and working folder, so conversations never overwrite each other.</p>
            <p>The bar above the messages shows the branch and its state and switches between <strong>Plan</strong> and <strong>Build</strong>. In Plan mode the agent reads and proposes and changes no files; switch to Build to let it carry the plan out. When the base branch has moved on, <strong>Sync with …</strong> rebases the conversation’s commits onto the latest base once you confirm; when they conflict nothing changes, and the notice offers a request for the agent to resolve them. The inspector beside the conversation has <strong>Changes</strong> (the diff against the base), <strong>Checkpoints</strong> (restore the files, or the files and the conversation, to an earlier point; <strong>Save milestone</strong> there commits the changes no turn has committed yet under a name you give, as a checkpoint of your own), <strong>Files</strong>, <strong>Problems</strong> (diagnostics from the installed language packs; a position opens the file at that line), <strong>Terminal</strong> and <strong>Runtime</strong>.</p>
            <p>Each finished turn that changed files is committed to the conversation’s branch. With a GitHub upstream configured on the project, the bar also opens a pull request for the branch. In the project list a conversation shows <strong>Working</strong> while a turn runs and <strong>Needs input</strong> when the agent waits for your answer; <strong>Show finished</strong> above the list shows or hides merged and abandoned conversations, and this browser remembers the choice. Deleting a project that still has conversations asks once, says what is lost and what stays, and then deletes them one by one.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-teams">
            <WorkspaceSurfaceHeader title="Subagents" description="An agent can hand parts of a task to a team of subagents it starts itself." />
            <p>The team is listed under the conversation, one row per member with its state and token use. An ended member’s row says why it stopped (stopped by you, token budget used up, time limit, stopped by its parent). Open a member to read its transcript; it takes no messages from you, and <strong>Back to Main</strong> returns. <strong>Stop subagent</strong> stops only that member’s current run: the main agent is told you stopped it and can continue it later. <strong>Team messages</strong> shows what the members sent each other.</p>
            <p>The team heading shows the <strong>turn budget</strong>, the tokens the team has used out of what one turn may spend; when it is used up the members stop and no more are started. An Administrator sets the limits under Settings → Runtime → Subagents. An ended member retires after the inactivity time set there (an hour by default), and its row says when; its transcript is kept.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-agents">
            <WorkspaceSurfaceHeader title="Agents and memory" description="An agent is a name, a system prompt and its own memory and workspace." />
            <p><strong>Agents</strong> edits the name, the gender (used only to tell when people in a voice channel talk <em>about</em> the agent), the system prompt and the step limit, and <strong>Open chat</strong> goes to that agent’s conversations. <strong>Instruction files</strong>, below the system prompt, shows without editing what every run also receives from the agent’s workspace: its <code>AGENTS.md</code> (or <code>CLAUDE.md</code> when there is none), and for subagents <code>SUBAGENTS.md</code> instead when there is one (coding conversations get their project’s own files instead). <strong>Active memory</strong> looks up relevant remembered facts before each reply; <strong>Try a message</strong> shows what it would add for a message of yours without recording anything, and <strong>Calibrate now</strong> runs the weekly fitting of its thresholds as soon as the compaction model is idle (one request at a time; <strong>Withdraw request</strong> takes it back before it starts). Deleting an agent removes its conversations and history, its memory, its Cron jobs and its channel bindings; skills stay in the Skill Library.</p>
            <p><strong>Memory Wiki</strong> shows the pages an agent keeps. Agents write to it when asked to remember something, and nightly <strong>Dreaming</strong> reads finished conversations: full batches every night, and the rest of a conversation once it has been quiet for 8 hours, and files what is worth keeping. Dreaming starts at midnight in the server’s time zone, which <strong>Memory status</strong> names.</p>
            <p><strong>Memory status</strong>, in the Wiki’s list, has five parts: Dreaming (which conversations wait and when they are next read), Memory requests, Wiki consolidation, Recent Wiki changes and the Conversation search index, each showing what is waiting and what failed. To change what an agent remembers, use <strong>Send a request</strong> there, or <strong>Correct or forget something on this page</strong> under an article: you say what to remember, correct or forget, the agent’s curator edits the pages, and <strong>Recent requests</strong> shows what happened to it. A request that failed is also counted in the navigation badge and listed in the Chat conversation list under <strong>Memory requests failed</strong>; choosing it opens that agent’s Memory status, where you can requeue it. Pages are not edited by hand.</p>
            <p><strong>Recent Wiki changes</strong> lists every change to a page, newest first, with who made it (the curator, consolidation or a restore). <strong>View change</strong> shows what it removed (−) and added (+); <strong>Restore this version</strong> asks first, then writes the page back as it was before that change (a deleted page comes back under its path). The current version stays in the history, so a restore can itself be undone. Earlier versions are kept 30 days; a version that may still hold something you asked to forget is kept only 7 days after the forget, and restoring it asks once more because it puts that knowledge back in the Wiki.</p>
            <p><strong>Skill Library</strong> holds procedures learned from finished work, shared by all your agents. <strong>Disabled</strong> neither learns nor uses them, <strong>Shadow</strong> learns without using them, and <strong>Active</strong> does both. A skill learned in Shadow stays unused until you read and activate it; retiring one stops its use, and deleting removes it. The list can be searched by title and summary and narrowed to active, learning or retired skills. The <strong>Mine</strong> tab holds skills you write yourself with <strong>New skill</strong>, one box per part, and learned ones you <strong>Keep</strong>; nothing removes them but you. Choose <strong>Skills</strong> beside the gear in the message box to attach up to three skills. Each travels with the message in any mode. To have one made from a conversation, ask the agent to make a skill of what it just did, or to do something you describe: it is drafted in the background and published active when skill use is Active. Nightly Dreaming also takes a last look at conversations for methods worth a skill, in tool work or in prose such as role-play, writing, research or planning (facts and preferences stay in memory); what it points out is checked against the work's records like anything else, so it never adds a skill by itself. A learned skill retired as a duplicate of another can be brought back with <strong>Restore</strong>.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-cron">
            <WorkspaceSurfaceHeader title="Cron" description="A prompt sent to an agent on a schedule, without you." />
            <p>Choose the agent at the top of the list, then <strong>Add cron job</strong>: the prompt, the provider and model, the schedule and the longest one run may take. The schedule is <strong>Every so often</strong> (a cadence) or <strong>At a time of day</strong> on the days you choose, such as weekdays at 9:00, by the server’s clock. A <strong>one-shot</strong> job runs once. A <strong>continuous</strong> job keeps one history across its runs, so each run sees the earlier ones; an <strong>isolated</strong> job starts every run fresh.</p>
            <p>The list shows each job’s state and schedule. Open a job to change it, set the <strong>Next run</strong> of an Every so often job to a date and time of your choosing, cancel a run in progress or delete it. <strong>Run now</strong> runs the saved job once without changing its schedule (not while it is paused), and <strong>Run history</strong> shows what its runs said and did; if a run asked a question you answer it there. <strong>Pause</strong> stops new runs until <strong>Resume</strong>: a run in progress finishes, and runs missed meanwhile are skipped. A job whose provider is disabled is <strong>on hold</strong> until the provider is enabled or another is chosen. Times name their time zone.</p>
            <p><strong>Deliver results to</strong> says where each run’s reply goes: <strong>Nowhere</strong> (Run history only), <strong>where it was created</strong> (a job an agent creates for you in a conversation or a Cloak text channel starts that way), or one of the agent’s Cloak text channels or threads, by name (its forums, direct messages and voice channels are listed with why they cannot take results). A channel gets at most one scheduled message every five minutes, and a multi-user channel that does not allow memory lookups also keeps the job’s runs from looking up the agent’s memory. Results are never spoken into a voice session. Every run stays in Run history either way.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-devices">
            <WorkspaceSurfaceHeader title="Devices and SSH" description="Places other than the Harness server where your agents can run commands." />
            <p><strong>Add device</strong> gives you an installer for the Harness companion. Discard cancels an unused setup. If the computer has already registered, use <strong>Remove registration</strong> on its device page to revoke access. Once a computer is registered, a conversation can run commands on it, read and write its files and, where a desktop is available, see and control the screen. Choose where a conversation’s tools run with the node selector in Chat. A device’s page lists under <strong>Used by</strong> the conversations, channel bindings and cron jobs set to it, which stop working if you remove it.</p>
            <p>A device asks you before deleting outside its <strong>approved folders</strong>, before writing to system or protected files and before commands that could break the system. The request appears as a card in the conversation. This is a guard against accidents, not a sandbox: read what Add device says before installing.</p>
            <p><strong>SSH</strong> hosts are servers and network devices reached with a key Harness keeps. Add or generate a key, install its public half on the host, then use <strong>Test connection</strong> to confirm the host’s own key. Nothing runs on a host until that is done.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-channels">
            <WorkspaceSurfaceHeader title="Channels" description="Talking to an agent from Cloak, in text or by voice. Administrators set this up." />
            <p>Settings → Channels holds the Cloak account Harness signs in with, and lists under <strong>What failed</strong> the recent messages that could not be delivered (never their text), with a button that dismisses them. <strong>Channel Bindings</strong> then connects one Cloak channel to one agent: who is allowed to talk to it, which provider and model answer, which tools are on, and for voice channels when the agent listens and what stops it speaking. A voice binding also lists <strong>Recent voice activity</strong>: who was heard and what became of it and of each reply, never what was said. A voice reply is spoken while it is written (with Claude Code or Codex, once the run has ended), sentence by sentence (its first sentence waits until the next is ready, so the reply does not stall right after it starts); the activity shows how many parts each reply had and the longest pause between them, and how many replies of the last 30 days had a pause you could hear. In a group text or voice channel, <strong>Require the agent to be addressed</strong> lets name calls through, plus bot mentions and replies in text. <strong>Sidechat reply decisions</strong> can also let other messages through on a multi-user binding. A name counts when it calls the agent: at the start (“Claudia, …”), after a greeting (“Hey Claudia …”), or after a comma at the end (“…, Claudia?”); talking about it (“tell Claudia…”, “Claudia’s idea”) does not wake it.</p>
            <p><strong>Sidechat reply decisions</strong> is off by default. On a <strong>Multi-user channel</strong> with <strong>Require the agent to be addressed</strong> enabled, it lets Sidechat decide which other messages warrant a reply. Direct name calls, text mentions and replies still work.</p>
            <p>In a bound channel the slash commands above work as messages. <strong>Open chat</strong> on a binding (<strong>Open voice transcript</strong> on a voice binding) shows the same conversation here, and <strong>Start fresh</strong>, on a binding with one conversation, gives the channel a new one while keeping the old.</p>
            <p>In a conversation of a Cloak channel with several people, <strong>Show channel chatter</strong> below the message box shows the messages that did not reach the agent as gray bubbles at their time. Harness remembers this setting in your browser, and it starts on. A message carried into an addressed turn is marked. The <strong>Live</strong> line shows whether Harness responded or ignored the message and why, including below messages sent to the agent. Open the line when Sidechat details are available to see its outcome, model revision and any recorded probability or inference time. New messages appear as they arrive, and messages removed by retention show that their text is no longer kept.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-usage">
            <WorkspaceSurfaceHeader title="Usage" description="What the provider calls made for you used: tokens, speed, failures and estimated cost." />
            <p>Choose a range (the last 24 hours to a year, or your own dates) and narrow it to one provider or one kind of work. <strong>You</strong> is your own work: chats, subagents, cron jobs and side questions. <strong>System</strong> is what Harness does for you in the background, such as compaction, memory upkeep and Dreaming. The charts show tokens by type (input read from or written to a prompt cache, the rest of the input, and output), prefill and decode speed with each period’s slowest and fastest call, calls by outcome and estimated cost; each has a table view.</p>
            <p>Estimated cost comes from the prices under <strong>Pricing</strong>, in USD per million tokens, which you set for your own providers and an Administrator for shared ones. A call’s cost is fixed when it is recorded, so a price change applies only to later calls. Each call is kept for 90 days and its totals for good, so <strong>Recent calls</strong> covers only the last 90 days while the totals and charts cover any range. Administrators also see every account’s totals, can open any account’s report, and can see the whole Harness. This is not Account → Usage, which shows what you store.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-account">
            <WorkspaceSurfaceHeader title="Account" description="Everything that belongs to you rather than to the whole Harness." />
            <p><strong>Profile and security</strong> changes your display name and password (15 to 128 characters; a long phrase works well); a new password signs you out everywhere. If you forget it, the sign-in page sends a reset link to your confirmed recovery address, or tells you to ask the person who operates this Harness. Its <strong>Appearance</strong> sets this browser’s colours: <strong>Dark</strong> (the default), <strong>Light</strong>, or <strong>System</strong>, which follows the device’s light or dark setting as it changes. <strong>Sessions</strong> lists the browsers you are signed in from and signs any of them out.</p>
            <p><strong>Cloak user id</strong>, under Profile and security, is your own Cloak account’s user id (32 hexadecimal digits, with or without hyphens; saving may ask for your password). Harness uses this to recognise you in group channels; your statements there then carry owner authority for memory, as in a private chat with your agent. Without it you are a participant like anyone else. Each id belongs to one account of this Harness; save the field empty to remove it.</p>
            <p><strong>Providers</strong> signs in your own Codex or Claude Code subscription, which only your account can use, lets you <strong>Edit</strong> each configuration’s name, model, timeout and whether it is enabled, and chooses the provider new conversations start with. <strong>MCP servers</strong> holds your own sign-in or token for each tool server an Administrator set to per-account credentials; your agents reach such a server only with yours.</p>
            <p><strong>Rules</strong> shows the Global rules, which an Administrator manages, and lets you add rules for your own agents and projects and test a call against them. Yours can refuse more, never less: a refusal in any scope wins over an allowance elsewhere. An Administrator has the same editor under Settings → Rules.</p>
            <p><strong>Notifications</strong> turns on browser notifications for questions, finished turns and failures; <strong>Send test notification</strong> checks that this browser shows them. They work with the page closed only over the trusted HTTPS address. <strong>Usage</strong> shows what your conversations, files and Wiki pages store, and <strong>Feedback</strong> what you sent to the Administrators and its status.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-admin">
            <WorkspaceSurfaceHeader title="Administration" description="Settings and Channel Bindings, for accounts with the Administrator role." />
            <p><strong>Accounts</strong> creates an account and shows a one-time link with which the person chooses a password; it also changes roles, disables or deletes an account and signs one out everywhere. The audit below it records who changed what, never content, and can be narrowed by area and account. With mail settings saved, people can reset a forgotten password by email, and <strong>Send a test message to</strong> checks the settings.</p>
            <p><strong>First steps on a new Harness.</strong> Chat says so while nothing can answer: add a provider (the model server Harness talks to) with <strong>Add provider</strong> under Settings → Providers (Connections offers it too while there is none), where <strong>Discover models</strong> lists what the server offers. The first provider that can chat is used for new conversations straight away; later ones are chosen under <strong>Default providers</strong>. Every account starts with an agent named Assistant, which you can rename or add to under Agents. Then <strong>Start a conversation</strong> in Chat (if every agent was deleted, Chat sends you to Agents first). A User cannot add shared providers: they see whom to ask, and can sign in to their own Codex or Claude Code under Account.</p>
            <p>Use <strong>Find settings and providers</strong> to search by section, provider name or model. For example, search for <strong>timeouts</strong> to open Runtime.</p>
            <p><strong>Providers</strong>, beside Channels and MCP servers at the foot of the Settings list, holds the providers; <strong>Connections</strong> shows under <strong>Default providers</strong> which provider does each job (chat, compaction, memory, embeddings, speech and the others). A provider that stops responding is shown as not responding with the time of the next attempt; conversations waiting for it continue by themselves. <strong>Runtime</strong> holds the limits for context, commands, terminals and subagents, <strong>Rules</strong> what tools and commands may never do, and <strong>Storage</strong> what is kept and for how long. <strong>MCP servers</strong> connects tool servers, each with one shared credential or with per-account credentials that everyone enters under Account → MCP servers. <strong>Web Search</strong> and <strong>eBay</strong> hold the keys for the agents' web search and eBay listing search: for eBay, create a production keyset at developer.ebay.com (opting out of account-deletion notifications, since Harness keeps no eBay user data), paste its Client ID and Client Secret, enable it and use <strong>Test connection</strong>; until then agents are not offered eBay search. <strong>Feedback</strong> is where Administrators read, answer and sort what people sent; its entry shows how many wait for review.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-keyboard">
            <WorkspaceSurfaceHeader title="Keyboard and times" description="Every control is reachable with Tab; these keys do more." />
            <dl className="help-flag-list help-term-list">
              <div><dt><kbd>{shortcut}</kbd></dt><dd>Open Go to from anywhere. In a terminal the key stays with the terminal.</dd></div>
              <div><dt><kbd>Enter</kbd> / <kbd>Shift</kbd>+<kbd>Enter</kbd></dt><dd>In the message box: send, or start a new line.</dd></div>
              <div><dt><kbd>/</kbd></dt><dd>At the start of a message: open the command menu. <kbd>↑</kbd> <kbd>↓</kbd> choose, <kbd>Tab</kbd> completes, <kbd>Enter</kbd> completes or, once the name is typed in full, runs the command; <kbd>Esc</kbd> closes.</dd></div>
              <div><dt><kbd>Esc</kbd></dt><dd>Close the open dialog, menu or status panel, or take back an armed Confirm.</dd></div>
              <div><dt><kbd>Tab</kbd> from the top</dt><dd>The first stops are <strong>Skip to workspace</strong> and, in a conversation, <strong>Skip to message composer</strong>.</dd></div>
            </dl>
            <p>A button that deletes or cannot be undone asks twice in place: the first press turns it into <strong>Confirm</strong> beside a Cancel, and the second does it; moving away with the keyboard takes the Confirm back. Where leaving a form would lose unsaved changes, Harness asks first; the agent, cron and binding editors and the provider and runtime forms in Settings keep what you typed while you look at another view.</p>
            <p>Dates and times are shown in this browser’s time zone and language. Work the server schedules by the clock, such as nightly Dreaming, follows the server’s time zone, which can differ.</p>
          </section>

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
            <p>Harness needs exact prompt counting and the loaded model's thinking facts from <code>/v1/tokenize</code>, which the launcher in the TensorFold fork (<code>deploy/gb10/tensorfold_harness.py</code>) adds using native model, tool, template, and image/video preparation. TensorFold finds the chat template and other metadata stored with the model; <code>--chat-template</code> is only an override.</p>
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
            <p>The chat box shows the latest provider call on three lines: token counts, timings, and rates. Its TTFT is observed by Harness, from dispatching the request to the first meaningful text, reasoning, or tool-call output; it includes network and provider waits, and a provider's own TTFT is not shown. The input and output phase averages are backend-computed from that same call's counts and positive phase durations; the input phase average excludes cached tokens. A plain input or output rate appears only when the provider reports one, and each value is omitted when its counts or durations are unavailable.</p>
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
