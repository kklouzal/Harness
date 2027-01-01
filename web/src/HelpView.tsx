import { useLayoutEffect, useState } from 'react'
import { focusableByScript } from './focusRestore.ts'
import { guideTopics, helpTopics, providerTopics, type HelpTopicId } from './helpTopics.ts'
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
--reasoning-format deepseek`

const tensorFoldCore = `python3 /opt/harness/tensorfold_harness.py serve <model-path>
--host 0.0.0.0
--port 8888
--context <actual-context-window>
--vision
--vision-max-images 50
--thinking`

const helpSearch = helpTopics.map(topic => ({
  id: topic.id, group: 'Help' as const, label: topic.title, detail: topic.summary, keywords: 'keywords' in topic ? topic.keywords : '',
}))

type HelpNavigationProps = {
  topic: HelpTopicId | null
  open: (topic: HelpTopicId) => void
}

function HelpNavigation({ topic: selected, open }: HelpNavigationProps) {
  const [query, setQuery] = useState('')
  const matches = new Set(filterPaletteItems(helpSearch, query, helpSearch.length).map(topic => topic.id))
  const guides = guideTopics.filter(topic => matches.has(topic.id))
  const references = providerTopics.filter(topic => matches.has(topic.id))
  const link = (topic: typeof helpTopics[number]) =>
    <a aria-current={selected === topic.id ? 'true' : undefined} className={workspaceClasses.row} href={`#${topic.id}`} key={topic.id}
      onClick={event => {
        // This link has a real destination for Copy link and Open in new tab.
        // A normal activation hands focus to its heading, including on phones.
        event.stopPropagation()
        if (event.button !== 0 || event.metaKey || event.ctrlKey || event.altKey || event.shiftKey) return
        event.preventDefault()
        open(topic.id)
      }}><span><strong>{topic.title}</strong><small>{topic.summary}</small></span></a>
  return (
    <WorkspaceRail labelledBy="help-title">
      <WorkspaceHeader eyebrow="Reference" title="Help" titleId="help-title" />
      <label className="rail-search">
        <span className="visually-hidden">Filter help topics</span>
        <input type="search" placeholder="Filter help topics" maxLength={128} autoComplete="off"
          value={query} onChange={event => setQuery(event.target.value)}
          onKeyDown={event => {
            if (event.key !== 'Enter' || event.nativeEvent.isComposing || matches.size !== 1) return
            const match = guides[0] ?? references[0]
            if (match) { event.preventDefault(); open(match.id) }
          }} />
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
  chat: 'Talk with your agents, or work with one on a coding project.',
  cron: 'Prompts an agent runs on a schedule.',
  agents: 'Each agent’s name, system prompt, step limit, number of subagents and active memory.',
  devices: 'Connect computers, SSH hosts and voice satellites.',
  'memory-wiki': 'The pages an agent has remembered, with their upkeep.',
  'skill-library': 'Procedures learned from past work or written by you, shared by all your agents.',
  'channel-bindings': 'Which Cloak channels reach which agent, who may talk and the voice options.',
  settings: 'Providers, accounts, limits, rules and the other configuration shared by everyone.',
  usage: 'Tokens, speed, failures and estimated cost of the provider calls made for you, including the System work Harness does in the background; Administrators also see every account and the whole Harness.',
  account: 'Your profile, password, sessions, own providers and tool-server sign-ins, rules, notifications, storage use and feedback.',
  help: 'This guide.',
}

export function HelpView({ administrator, topic, revision, open }: HelpNavigationProps & { administrator: boolean; revision: number }) {
  const shortcut = paletteShortcutLabel(applePlatform)
  useLayoutEffect(() => {
    if (!topic && !revision) return
    const section = document.getElementById(topic ?? 'help-start')
    if (!section) return
    const opener = document.activeElement
    let left = false
    // A history traversal finishes its own fragment handling after popstate,
    // which otherwise sends focus back to the body. Respect a newer choice.
    const frame = requestAnimationFrame(() => {
      const active = document.activeElement
      if (active && active !== opener && active !== document.body && active.id !== 'workspace') return
      const heading = focusableByScript(section.querySelector('h3'))
      heading?.focus({ preventScroll: true })
      const show = () => section.scrollIntoView({ block: 'start', behavior: 'instant' })
      show()
      // After a reload the text above wraps anew when its font arrives, which moves the topic out of view.
      if (document.fonts.status === 'loading') void document.fonts.ready.then(() => { if (!left && document.activeElement === heading) show() })
    })
    return () => { left = true; cancelAnimationFrame(frame) }
  }, [topic, revision])
  return (
    <WorkspaceFrame contentRevision={revision} labelledBy="help-title" railLabel="Help topics" view="help"
      rail={<HelpNavigation topic={topic} open={open} />}>
      <WorkspaceContent label="Harness help">
        <WorkspaceHeader eyebrow="Guide and reference" title="Using Harness" titleId="help-content-title" meta="What each view is for and how to work in it, then the launch reference for model servers." />
        <WorkspaceBody as="article" className="help-content" labelledBy="help-content-title" scrollFocusable>
          <section className={workspaceClasses.surface} id="help-start">
            <WorkspaceSurfaceHeader title="Getting around" description="Switch views, search, check system status or send feedback from the top bar." />
            <h4>Send your first message</h4>
            <ol>
              <li>Open <strong>Chat</strong>. On a phone, use the menu beside the Harness logo.</li>
              <li>Select <strong>New</strong> beside <strong>Chats</strong>, choose an agent and select <strong>Start chat</strong>. With one agent the chat starts at once.</li>
              <li>Type your message and select <strong>Send</strong> or press <kbd>Enter</kbd>.</li>
            </ol>
            <h4>Find a view or conversation</h4>
            <p>Open <strong>Go to</strong> with the magnifier or <kbd>{shortcut}</kbd>. Type a few letters, use the arrow keys to choose a result and press <kbd>Enter</kbd>.</p>
            <p>Try “schedule” for Cron, “SSH” for Devices or “help voice” for the channel guide. You can bookmark or share the link to a Help topic.</p>
            <dl className="help-flag-list help-term-list">
              {workspaceViewIds.map((view) => <div key={view}>
                <dt>{view === 'help' || !administrator && administrativeViewIds.includes(view)
                  ? workspaceViews[view].label
                  : <a href={viewRouteHash(view)}>{workspaceViews[view].label}</a>}
                  {administrativeViewIds.includes(view) && <small> Administrators</small>}</dt>
                <dd>{viewPurposes[view]}</dd>
              </div>)}
            </dl>
            <p>Go to searches views, agents, your Account panels and your conversations. Choosing an agent starts a new conversation with it. Administrators can find Settings sections here.</p>
            <p>You can start a <strong>New conversation</strong> or a <strong>New project</strong>, open the current agent’s <strong>Memory status</strong>, <strong>Add cron job</strong> or <strong>Send feedback</strong> from the results.</p>
            <h4>Return to your work</h4>
            <p>On a phone, the back button at the top of the page opens its list of conversations, jobs or sections. Use the button with the current view’s name to switch views.</p>
            <p>Browser Back and Forward revisit views, Settings sections and Help topics. Reloading restores the current view and conversation. Harness remembers each agent’s last Wiki page.</p>
            <h4>Check status or report a problem</h4>
            <p>Open <strong>System status</strong> for the API, database, and default provider and model for new chats. If a provider is down, check the number of paused conversations and the next connection attempt. Conversations resume automatically when the provider returns.</p>
            <p>Use <strong>Feedback</strong> at the right of the top bar to send administrators a problem, idea or question, optionally with a screenshot. Track it in Account → Feedback.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-chat">
            <WorkspaceSurfaceHeader title="Chat" description="Each conversation keeps its own provider, model, thinking level and number of subagents." />
            <h4>Start or find a conversation</h4>
            <p>The list on the left holds everything in one place. <strong>Projects</strong> holds your coding conversations, each under its project. <strong>Chats</strong> holds the chats with all your agents, the latest first, with the agent’s name under the title. Select a conversation to open it. <strong>Show older</strong> lists earlier chats.</p>
            <p><strong>New</strong> beside <strong>Chats</strong> asks which agent to talk with. The one you used last is already chosen, so <kbd>Enter</kbd> starts the chat. Your first message becomes the title unless you type one. On a phone, <strong>New chat</strong> above the messages does the same. Use <strong>Manage selected</strong> to rename or delete the open conversation.</p>
            <p>The search box looks through titles, agent names and messages for all your words, in any order. If that is not enough, choose <strong>Find related messages</strong> under the results: it also finds messages with only some of the words or a similar meaning. This sends your text to the embedding provider, typing never does. A message result briefly highlights the matching message. <strong>Jump to latest</strong> returns to the newest message and follows new output again.</p>
            <p>A conversation moves to the top when a turn starts, even from another tab, device or channel, unless you gave the list your own order. A badge marks conversations linked to Cloak. Messages you type here stay out of that channel.</p>
            <h4>Arrange the list</h4>
            <ul>
              <li>Drag a chat, a project or a project’s conversation to where you want it. On a touchscreen, hold it for a moment first. With the keyboard, focus it and press <kbd>Alt</kbd>+<kbd>↑</kbd> or <kbd>Alt</kbd>+<kbd>↓</kbd>.</li>
              <li>Your order is the same on all your devices. New chats and projects come in at the top. <strong>Sort by latest activity</strong>, at the right of the heading, goes back to the automatic order.</li>
              <li>Harness remembers which projects you opened and closed in this browser.</li>
              <li>Drag the line between the list and the conversation to change the list’s width, or focus the line and use the arrow keys. Double-click it for the usual width. Drag it all the way to the left to close the list. The handle that stays opens it again, and shows a dot when an agent waits for you.</li>
            </ul>
            <h4>Write and edit</h4>
            <ul>
              <li>Press <kbd>Enter</kbd> to send or <kbd>Shift</kbd>+<kbd>Enter</kbd> for a new line. Choose <strong>Attach files</strong>, drop files anywhere on the conversation, or paste a file into the box.</li>
              <li>To send a picture, video, clip or file that is already in the chat again, drag it into the message box, or choose <strong>Attach</strong> beside or below it. The files of a subagent go to your message for the main agent.</li>
              <li>Click a picture or video to see it large. <strong>Actual size</strong> shows every pixel of a big picture. Press <kbd>Esc</kbd> or click beside the picture to close.</li>
              <li><strong>Copy</strong> copies a message’s Markdown source. Each code block has its own copy button.</li>
              <li><strong>Edit</strong> puts a message back in the box. Sending the edit hides the original message and everything after it, then continues from there.</li>
            </ul>
            <p>Use the controls beside the title for the provider, model and thinking level. Where there is no room for them, choose the button with the model’s name: it opens all of them. If the list fails to load, choose <strong>Reload models</strong>.</p>
            <p><strong>MCP</strong> shows how many tool servers are on in this conversation and opens a switch for each. A switch acts at once and only here. After a change the model reads the conversation again once, which costs tokens. <strong>Choose single tools</strong> opens the tools of each server. You can filter them by name there. Clear the filter to select all tools or none.</p>
            <p>You can change <strong>MCP</strong> at any time, also while the agent or its subagents work. A tool you switch off stops at once: a call already sent completes, and the next one is refused. A tool you switch on reaches the agent at its next step. With Codex and Claude Code it comes with the next turn, and a running subagent gets it with its next task. A server that an Administrator switched off is shown as off; what you chose for it is kept.</p>
            <p>While the agent works, a small cat beside its name shows what it is doing: reading, thinking, using a tool or waiting for subagents. If your device is set to reduce motion, the cat holds still and new text appears without fading in.</p>
            <h4>Send another message while the agent works</h4>
            <ul>
              <li><strong>Queue</strong> adds a separate turn. You can edit or delete a waiting message until it is sent.</li>
              <li><strong>Steer</strong> gives the first waiting message to the running agent at its next step. A command, picture or video that has taken 5 seconds moves to the background, so the agent does not make you wait for it. Until the agent has the message, it stands at the end of the chat as waiting, and <strong>Take back</strong> returns it to the queue. Afterwards it stays in the chat where the agent got it. Messages with files always wait for their own turn.</li>
              <li><strong>Run in background</strong> appears on a command, picture or video that takes a while. The agent goes on without waiting for it and gets the result when it ends. The agent can also start such work in the background itself, or end its turn until the result is there. A picture or video made in the background comes with the agent’s next reply.</li>
              <li>With Claude Code, <strong>Interrupt</strong> stops the work and sends that message as the next turn.</li>
              <li><strong>Stop</strong> or <kbd>Esc</kbd> ends the current run. What the agent did and wrote so far stays in the conversation, and it goes on from there after your next message. The next queued message follows. Only the agent on the screen stops: its subagents go on. When viewing a subagent, <kbd>Esc</kbd> and <strong>Stop subagent</strong> stop only that subagent, and <strong>Stop main</strong> stops only the main agent. <strong>Stop all</strong> in the list of subagents stops everybody.</li>
            </ul>
            <p>Up to 20 messages per conversation wait on the server, in order, across tabs and devices. They still run if you close the page. Additional messages wait in this tab for room.</p>
            <p>Editing a queued message keeps its place in line. If it changes in another tab, select <strong>Review the current message</strong> to compare it with your text. <strong>Use text as draft</strong> keeps your text without sending it or moving the queued files and skills. <strong>Cancel edit</strong> leaves the queue alone.</p>
            <h4>Handle questions and pauses</h4>
            <p>When an agent asks questions, they open above the message box, and Chat shows a count. Choose an answer or type your own, and skip what you do not want to answer. You can keep chatting meanwhile: the questions stay until you answer or dismiss them. When a device requests approval, look for a card in the conversation. A device request nobody answers within 5 minutes declines by itself, and nothing is run.</p>
            <p>When the queue is on hold and no work is running, <strong>Clear context</strong> and <strong>Compact</strong> leave the queue intact. This can also happen if a deletion stops work and then fails. Editing an earlier message puts the edit first. Deleting the conversation discards the queue after showing how many messages will be lost.</p>
            <p>The title shows when work is running, waiting to start, paused for a provider or compacting. <strong>Paused until</strong> shows an agent’s timer and reason. Choose <strong>Cancel</strong> to prevent that timer from resuming the conversation.</p>
            <h4>Keep requests and rules in a long conversation</h4>
            <p>The agent notes what you asked for and have not got yet, and the rules you set, on the <strong>Task Ledger</strong>. They stay there when older messages are summarized, so your requests are not forgotten in a long conversation. What the agent does at once needs no entry.</p>
            <p>The Task Ledger is one line above the messages, and is there once something is on it. Open it to read everything:</p>
            <ul>
              <li><strong>Main goal</strong> is what you set with <code>/goal</code>, in your words. Only you change it. When you set a new one, the agent keeps what still matters of the old one as an entry.</li>
              <li><strong>To do</strong> is what the agent can work on. <strong>Waiting</strong> needs something first: an answer from you, or something that has not happened yet. <strong>Rules</strong> hold until you change them.</li>
              <li><strong>Done</strong> and <strong>Dropped</strong> show what was closed last, so you can check it.</li>
              <li><strong>Show message</strong> goes to the message an entry comes from.</li>
              <li><strong>Correct</strong> starts a message to the agent about an entry. Finish it, for example with “drop this” or “this is not done yet”, and send it. You can also just tell the agent without opening the ledger.</li>
            </ul>
            <p>In a coding conversation, the main agent can go on with the next entry by itself. This uses tokens without a new message from you, and <strong>Stop</strong> ends it. Administrators turn that or the whole ledger off in Settings → Runtime → Task Ledger. Channels with several people, home voice devices, scheduled jobs and subagents have no Task Ledger.</p>
            <h4>Manage context and display options</h4>
            <p>The line at the message box shows how much of the model’s context the conversation uses. Harness summarizes older history as context fills. A divider stays in the chat where that happened; open it to read the summary the agent works with. <strong>Compact</strong> summarizes it now. <strong>Clear context</strong> starts with empty model context, empties the Task Ledger, closes the agent’s open questions and keeps your messages on screen. On a phone, both actions are under <strong>Context</strong> beside Send.</p>
            <p>To give the conversation more room, choose the arrow at the top right of the conversation: it puts the provider, model, thinking, subagents, node and MCP controls away and brings them back. <strong>Stop</strong> stays, and so does <strong>MCP</strong> while a server needs your attention. After a reply, <strong>Usage</strong> at the end of the line at the message box does the same for token counts and speeds; on a phone they are away until you ask for them. This browser remembers both choices.</p>
            <p>Open the gear beside <strong>Skills</strong> to change what you see.</p>
            <ul>
              <li><strong>Expand Tools</strong> opens tool groups, which start collapsed. Where the provider sends it, a tool call appears while the agent still writes it; open it to follow the command or file.</li>
              <li><strong>Expand Reasoning</strong> shows the model’s thinking.</li>
              <li><strong>Show Injections</strong> shows remembered facts, status and instructions Harness added to the prompt.</li>
            </ul>
            <h4>Let a long command run in the background</h4>
            <p>While the agent waits for a command such as a build, choose <strong>Run in background</strong> below it. This also works for commands on a device or on SSH hosts, for MCP calls, and in a subagent’s view. The command keeps running and is not restarted. The agent goes on with other work or ends its turn, and gets the result when the command ends, which also wakes a conversation that is not working. <strong>Stop</strong> does not end a command in the background: choose <strong>Cancel</strong> on it. The context cannot be cleared until it has ended.</p>
            <p>In <strong>Agents → Long commands</strong> you can have an agent’s commands move there by themselves after a number of seconds. This is experimental and off unless you enter a number.</p>
            <p>Open <strong>Runtime</strong> to inspect and stop commands and terminals. While the phone keyboard is up, <strong>More</strong> brings back navigation, the Task Ledger, display controls and Runtime. Leaving the message box also restores them.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-commands">
            <WorkspaceSurfaceHeader title="Slash commands" description="Type / at the start of a message; a menu lists what this conversation offers. The same commands work from a Cloak channel." />
            <dl className="help-flag-list">
              <div><dt><code>/new</code></dt><dd>Starts a new conversation with the same agent, provider, model, thinking level and number of subagents. The old one is kept.</dd></div>
              <div><dt><code>/stop</code>, <code>/cancel</code></dt><dd>Cancels the queued or running response. With nothing running, stops pending follow-ups such as timers. Subagents go on; <code>/stop all</code> stops them too.</dd></div>
              <div><dt><code>/model [id]</code></dt><dd>Lists the provider’s models, or selects one by its exact ID.</dd></div>
              <div><dt><code>/think [level|default]</code></dt><dd>Lists or sets the thinking level of the current model.</dd></div>
              <div><dt><code>/status</code></dt><dd>The conversation’s provider, model, thinking level and whether anything is running.</dd></div>
              <div><dt><code>/help</code></dt><dd>The commands available in this conversation, including its templates.</dd></div>
              <div><dt><code>/compact</code></dt><dd>Summarizes older history now, like the Compact button.</dd></div>
              <div><dt><code>/btw question</code></dt><dd>Answers a side question from the conversation as it stands, without adding the question or the answer to it. Not available with Codex or Claude Code.</dd></div>
              <div><dt><code>/goal text</code></dt><dd>Gives the agent a goal and keeps it working until the goal is met. <code>/goal</code> alone shows it; <code>/goal pause</code>, <code>/goal resume</code> and <code>/goal stop</code> change it.</dd></div>
              <div><dt><code>/mcp …</code></dt><dd>Lists this conversation’s MCP servers and switches servers or single tools on and off, also while the agent works.</dd></div>
              <div><dt><code>/init [focus]</code></dt><dd>Asks the agent to inspect the workspace and write or improve its <code>AGENTS.md</code>.</dd></div>
              <div><dt><code>/plan</code>, <code>/build</code></dt><dd>Coding conversations: Plan mode reads and proposes without changing files; Build mode makes the changes.</dd></div>
              <div><dt><code>/undo</code>, <code>/redo</code></dt><dd>Coding conversations: take back the newest turn’s file changes and messages, or restore them.</dd></div>
              <div><dt><code>/checkpoints</code>, <code>/diff</code></dt><dd>Coding conversations: the newest checkpoints, and a summary of the branch’s changes.</dd></div>
            </dl>
            <h4>Work towards a goal</h4>
            <p>Write <code>/goal</code> and what should be done at the end, for example <code>/goal All tests pass and the README explains the new option</code>. When the agent stops before that, Harness sends it on. The agent ends the goal itself with a last line that says what met it, or what it needs from you.</p>
            <p>The goal is the main goal of the <strong>Task Ledger</strong> above the messages. Open it to edit, pause, resume or stop the goal. <strong>Stop</strong> and a failed turn pause it. It also pauses when the agent was sent on 50 times. Each time uses tokens without a new message from you. Administrators change the number in Settings → Runtime → Goals.</p>
            <h4>Add a custom command</h4>
            <p>A command template is a Markdown file. Its text becomes the message, with <code>$ARGUMENTS</code>, <code>$1</code> and <code>$2</code> filled from what follows the command name.</p>
            <p>Administrators manage shared templates in Settings → Commands. Projects can store their own in <code>.harness/commands/</code>. Prompts from connected MCP servers appear in the same menu.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-coding">
            <WorkspaceSurfaceHeader title="Coding" description="Work with an agent on a Git repository managed by Harness." />
            <h4>Choose a project and branch</h4>
            <p>In Chat, select <strong>New</strong> beside <strong>Projects</strong>. Create an empty project, copy an agent’s workspace or clone a GitHub repository. Store it on the server or a network share. Open the project under <strong>Projects</strong> and select <strong>New conversation</strong> there. Each coding conversation has its own branch and working folder.</p>
            <p>Coding works on a one-machine installation (k3s) and on Kubernetes clusters. A server that runs with Docker Compose has no execution environments, so it offers Chat only.</p>
            <p>The bar above the messages shows the branch and its state. Use <strong>Plan</strong> to read and propose changes without editing files. Switch to <strong>Build</strong> to carry them out. Harness commits file changes to the conversation’s branch when a turn finishes.</p>
            <p>The project’s files, commands and git stay on Harness. To let the agent use one of your computers as well, for its screen, its files or a test there, choose it under <strong>Device</strong> above the messages. In Plan mode the agent can only look at a device: it cannot run commands, change files or use the mouse and keyboard there.</p>
            <h4>Follow a long task</h4>
            <p>In a coding conversation, the <strong>Task Ledger</strong> above the messages also holds the parts of the task and which subagents work on them. Open it to read each part, or choose a subagent’s name to see its work. A part under <strong>Needs you</strong> says what you must decide or provide. Answer in a message.</p>
            <p>When the agent stops with parts it could go on with and nobody is working, Harness sends it back to work, at most three times in a row without progress. This uses tokens without a new message from you. Administrators change the number or turn the ledger off in Settings → Runtime → Task Ledger.</p>
            <h4>Review or restore changes</h4>
            <ul>
              <li><strong>Changes</strong> compares the branch with its base.</li>
              <li><strong>Checkpoints</strong> restores files alone or files together with the conversation. <strong>Save milestone</strong> commits any outstanding changes as a named checkpoint.</li>
              <li><strong>Files</strong> lets you browse the project. <strong>Problems</strong> lists diagnostics from installed language packs. Choose a position to open the file at that line.</li>
              <li>Open <strong>Terminal</strong> or <strong>Runtime</strong> in the inspector to work with commands.</li>
            </ul>
            <p>When the base branch advances, <strong>Sync with …</strong> asks before rebasing your commits. If they conflict, the branch stays unchanged and the notice offers a request for the agent to resolve them. With a GitHub upstream configured, the bar can open a pull request.</p>
            <h4>Find unfinished work</h4>
            <p>The list marks conversations as <strong>Working</strong> or <strong>Needs input</strong>. <strong>Show finished</strong> includes merged and abandoned conversations. This browser remembers the choice.</p>
            <p>Before deleting a project, review the confirmation for what you’ll lose and what stays. If you confirm, Harness deletes the project’s conversations one by one.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-teams">
            <WorkspaceSurfaceHeader title="Subagents" description="An agent can hand parts of a task to a team of subagents it starts itself." />
            <p>In a coding conversation, the main agent leads. It splits larger work into parts, gives them to subagents, then checks and combines the results. It makes small changes itself. In a chat, the agent decides when a subagent helps.</p>
            <p>Each member’s row shows its state and token use. Open it to read the transcript, then choose <strong>Back to Main</strong> to return. Only the main conversation takes your messages. <strong>Team messages</strong> shows what members sent each other.</p>
            <p>Choose <strong>Subagents</strong> above the rows to close the list and give the messages its room. One line stays: it says how many members work, wait and are done, and keeps a button for a member that failed. This browser remembers your choice.</p>
            <p><strong>Stop subagent</strong> stops that member only. Subagents it started go on. The agent that gave it the work learns that you stopped it and may continue it later. An ended row shows who stopped it or which time or token limit it reached.</p>
            <p><strong>Stop main</strong> stops the main agent and leaves its subagents at work. The main agent then waits for you: it reads their reports with your next message. <strong>Stop all</strong>, or <code>/stop all</code>, stops the main agent and every subagent that still works.</p>
            <p><strong>You decide how many work at the same time.</strong> Set the number of subagents for an agent in <strong>Agents</strong>, or for one conversation in its <strong>Subagents</strong> field at the top. <strong>Automatic</strong> lets the agent decide. With <strong>None</strong> it does all the work itself. A number from 1 to 32 is the most that may be at work at once, counting subagents of subagents. You can change it while the agent works: subagents already at work go on, and the agent reads the new number with your next message.</p>
            <p>The <strong>turn budget</strong> covers the whole team. Once it runs out, all members stop and no others start. As many subagents work at once as the provider serves; the others wait for a place. Administrators set limits in Settings → Runtime → Subagents. Ended members retire after the configured inactivity period (one hour by default). Each row shows when, and Harness keeps the transcript.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-agents">
            <WorkspaceSurfaceHeader title="Agents and memory" description="An agent is a name, a system prompt and its own memory and workspace." />
            <h4>Configure an agent</h4>
            <p>In <strong>Agents</strong>, edit the name, system prompt, step limit, number of subagents and when long commands move to the background. Voice channels use the gender setting to distinguish speech about the agent from speech addressed to it. Choose <strong>New chat</strong> to start a conversation with this agent.</p>
            <p><strong>Instruction files</strong> previews the workspace instructions for each run. Harness reads <code>AGENTS.md</code>, falling back to <code>CLAUDE.md</code>. Subagents use <code>SUBAGENTS.md</code> when present. Coding conversations use the project’s files.</p>
            <p>Deleting an agent removes its conversations, history, memory, cron jobs and channel bindings. Your skills stay in the Skill Library.</p>
            <h4>Let the agent check on something</h4>
            <p>Under the system prompt, turn on <strong>Run the heartbeat</strong>, write what the agent should look at and choose how often. Each check (a beat) starts with a fresh context. If there is nothing new, the agent stays quiet and you get no notification.</p>
            <ul>
              <li>Reports stay in <strong>Run history</strong>. You can also send them to one of the agent’s conversations or channels.</li>
              <li>Set <strong>Active hours</strong> and <strong>Days</strong> to limit when it runs. The times are on the server’s clock.</li>
              <li>A beat uses your provider like a message does. It waits while the provider is busy, and missed beats are not made up.</li>
              <li>After five failures in a row, Harness switches the heartbeat off and tells you once.</li>
              <li><strong>Run now</strong> tries the saved heartbeat, even while it is off.</li>
            </ul>
            <h4>Check what the agent recalls</h4>
            <p><strong>Active memory</strong> looks up relevant facts before each reply. <strong>Try a message</strong> previews the results without saving a message. <strong>Calibrate now</strong> requests the weekly threshold adjustment when the compaction model is idle. Only one request can wait at a time. Choose <strong>Withdraw request</strong> to cancel it before it starts.</p>
            <p>Agents update the <strong>Memory Wiki</strong> when asked to remember something. <strong>Dreaming</strong> also reviews finished conversations at midnight in the server’s time zone. It reads full batches nightly and the remainder after eight quiet hours.</p>
            <h4>Find a Wiki page</h4>
            <p>Type some words in <strong>Search pages</strong> and press <kbd>Enter</kbd>. You get the pages that contain all of them, in any order. Under <strong>Related pages</strong> you also get up to eight pages on a similar subject. A search you send goes to the embedding provider, typing never does.</p>
            <h4>Correct or forget a memory</h4>
            <ol>
              <li>Open <strong>Memory status</strong> in the Wiki list, or choose <strong>Open Memory status</strong> in the agent’s Active memory section. It shows the time zone, what Dreaming will read next, memory requests, Wiki consolidation, recent changes and the conversation search index.</li>
              <li>Choose <strong>Send a request</strong> or use <strong>Correct or forget something on this page</strong> under an article. Describe what to remember, change or forget.</li>
              <li>The agent’s curator edits the pages. Follow progress in <strong>Recent requests</strong>. Failed requests appear in the navigation count and under <strong>Memory requests failed</strong> in Chat. Select one to return to Memory status and requeue it.</li>
            </ol>
            <h4>Restore a Wiki page</h4>
            <p>Choose <strong>Page history</strong> under the article to see its earlier versions. <strong>Recent Wiki changes</strong> lists edits newest first and identifies the curator, consolidation or restore that made each change. <strong>View change</strong> shows additions (+) and removals (−).</p>
            <p><strong>Restore this version</strong> asks for confirmation, then restores the page to its state before that change, including a deleted page at its old path. The current version stays in history so you can undo the restore. Choose <strong>Load restored page</strong> when you are ready to leave the article you were reading.</p>
            <p>Harness keeps earlier versions for 30 days. A version that could contain something you asked to forget is kept for only seven days after that request. Restoring it requires another confirmation because it can bring the forgotten information back.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-skills">
            <WorkspaceSurfaceHeader title="Skill Library" description="Save a procedure once and share it across your agents." />
            <h4>Write or attach a skill</h4>
            <p>Choose <strong>Mine → New skill</strong> to write a skill one part at a time. On the <strong>Learned</strong> tab, choose <strong>Keep</strong> to copy a procedure into Mine. Only you can remove your copies.</p>
            <p>Use <strong>Skills</strong> beside the gear in Chat to attach up to three skills to a message. Attached skills travel with that message in any mode.</p>
            <p>A skill you write can hold up to 64 KiB of text. A skill over 8 KiB is not sent to agents by itself: they get a short card and read the text when they need it. If you attach it, it is sent whole when it fits in the model’s context. Otherwise the agent gets the card and reads the skill part by part.</p>
            <h4>Choose how agents learn</h4>
            <ul>
              <li><strong>Disabled</strong> turns off automatic learning and selection.</li>
              <li><strong>Shadow</strong> learns procedures for review. Agents leave those skills unused until you activate them.</li>
              <li><strong>Active</strong> enables learning and automatic selection. Review and activate skills learned in Shadow separately.</li>
            </ul>
            <p>Ask the agent to make a skill from work it just completed or from a procedure you describe. It drafts the skill in the background and publishes it as active when skill use is Active.</p>
            <p>Dreaming also looks for methods in tool use, role-play, writing, research and planning. Harness checks suggestions against the work’s records before adding a skill. Facts and preferences belong in memory.</p>
            <h4>Manage saved skills</h4>
            <p>Search by words in the title or summary, in any order, and filter by status. Retiring a skill stops its use. Use <strong>Restore</strong> for your own manually retired skills and for learned skills retired as unused or duplicates. Deleting a skill removes it and can stop active runs using it.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-cron">
            <WorkspaceSurfaceHeader title="Cron" description="Schedule a prompt for one run or a repeating task." />
            <h4>Create a schedule</h4>
            <ol>
              <li>Choose an agent above the job list and select <strong>Add cron job</strong>. Enter the prompt, provider, model and maximum run duration.</li>
              <li>Pick <strong>Every so often</strong> for a recurring interval, or <strong>At a time of day</strong> for selected weekdays on the server’s clock. Check the time zone shown. A <strong>one-shot</strong> job runs only once.</li>
              <li>Use <strong>continuous</strong> history so runs see earlier work, or <strong>isolated</strong> to start fresh each time. Choose where to deliver the results and select <strong>Save job</strong>.</li>
            </ol>
            <h4>Check or change a run</h4>
            <p>Open a job to edit its schedule, cancel an active run or delete the job. For an interval schedule, you can set the date and time of the <strong>Next run</strong>.</p>
            <ul>
              <li><strong>Run now</strong> runs the saved job once without changing its schedule. Resume a paused job first.</li>
              <li><strong>Run history</strong> shows each reply and action. Answer any question from a run here.</li>
              <li><strong>Pause</strong> prevents new runs. The current run finishes, and <strong>Resume</strong> skips missed runs.</li>
              <li><strong>On hold</strong> means the provider is disabled. Enable it or choose another.</li>
              <li><strong>Heartbeat</strong> is the agent’s own check. Change it in the agent’s settings.</li>
            </ul>
            <h4>Deliver results</h4>
            <p>Every run stays in <strong>Run history</strong>. Under <strong>Deliver results to</strong>, choose <strong>Nowhere</strong> to keep results there, or choose one of the agent’s named Cloak text channels or threads.</p>
            <p>For a job created in a conversation or Cloak text exchange, <strong>Where it was created</strong> can return the result there, including to the original direct message. This is the default for eligible jobs created by an agent. Jobs added in the editor have no such origin.</p>
            <p>The named channel list explains why forums, direct messages and voice rooms are unavailable as choices. Harness never speaks scheduled results into a voice session.</p>
            <p>A channel binding receives at most one scheduled message every five minutes. If a multi-user binding forbids memory lookups, that restriction also applies to jobs posting there.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-devices">
            <WorkspaceSurfaceHeader title="Devices and SSH" description="Places other than the Harness server where your agents can run commands." />
            <h4>Connect a computer</h4>
            <p>Choose <strong>Add device</strong> and read the access notice before installing the Harness companion. A registered computer lets conversations run commands, read and write files and, where available, see and control its desktop. Choose where tools run with the node selector in Chat, also while a reply is being written: the change counts from the next message. In a coding conversation the project stays on Harness, and <strong>Device</strong> chooses the computer the agent uses besides it.</p>
            <p>On Arch Linux, <strong>Add device</strong> lists what to install first. On Hyprland and Sway, agents can see the screen you share, but use the mouse and keyboard only after someone at that computer turns on <strong>Direct control</strong> in the companion’s Settings. It can be turned off there at any time.</p>
            <p>While an agent looks at a computer’s screen or uses its mouse or keyboard, a soft glow lights the edges of that screen. To turn it off, choose <strong>Turn Off Screen Glow</strong> in the companion’s menu.</p>
            <p>A device asks before deleting outside <strong>approved folders</strong>, writing to protected or system files, or running commands that could damage the system. Review the card in Chat. A subagent’s request appears in the conversation you started. These checks help prevent accidents. Commands still run with the installer’s permissions.</p>
            <h4>Use Harness from the companion</h4>
            <p>Click the companion’s tray icon, or choose <strong>Open Harness</strong> in its menu, to open Harness in its own window. Sign in there once. When you close the window, the companion stays in the tray, and a message you have not sent is lost.</p>
            <p>The companion also tells you when a turn is complete or has failed, and when an agent needs you. Click a notification to open its conversation. Choose which ones you get in the companion’s <strong>Settings</strong>. If this browser shows notifications on the same computer too, turn one of the two off.</p>
            <h4>Cancel setup or revoke access</h4>
            <p>Use <strong>Discard</strong> to cancel an unused setup. If registration has finished, open <strong>All devices</strong> and select the computer. Check <strong>Used by</strong> before choosing <strong>Remove registration</strong>. Conversations, bindings and cron jobs set to that computer will lose access.</p>
            <h4>Connect an SSH host</h4>
            <p>Add or generate a key in <strong>SSH keys</strong>, install its public half on the server or network device, and choose <strong>Test connection</strong>. Confirm the host’s key before Harness can run commands there.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-channels">
            <WorkspaceSurfaceHeader title="Channels" description="Talking to an agent from Cloak, in text or by voice. Administrators set this up." />
            <h4>Connect a Cloak channel</h4>
            <ol>
              <li>In <strong>Settings → Channels</strong>, configure the Cloak account Harness uses. <strong>What failed</strong> lists recent delivery failures without message text. You can dismiss them there.</li>
              <li>In <strong>Channel Bindings</strong>, connect one channel to one agent. Choose who can talk to it, which provider and model answer, and which tools it may use.</li>
              <li>For voice, set when the agent listens and what stops it speaking. Use <strong>Join voice</strong> to bring the bot into the room.</li>
            </ol>
            <h4>If the bot cannot join voice</h4>
            <p>Check that the bot is a member of the Cloak server and can see the room. If it was removed, add it back before retrying. Harness requests the server’s channel list to find the room’s group. A missing or hidden room leaves the current connection in place during a manual move.</p>
            <p>Each Cloak account can occupy one voice room at a time. Joining a different room leaves the old one first.</p>
            <p>Set <strong>Voice follow target</strong> in Settings → Channels to follow a user into discovered rooms with enabled voice bindings. Speaker permissions still decide who can trigger a reply. Manual moves and moderator removals take precedence over automatic following.</p>
            <h4>Decide when the agent replies</h4>
            <p>In a group channel, <strong>Require the agent to be addressed</strong> accepts direct name calls. In text it also accepts bot mentions and replies. “Claudia, …”, “Hey Claudia …” and “…, Claudia?” call the agent. “Tell Claudia …” and “Claudia’s idea” leave it quiet.</p>
            <p><strong>Sidechat reply decisions</strong> starts off. With both <strong>Multi-user channel</strong> and <strong>Require the agent to be addressed</strong> enabled, Sidechat can decide which other messages deserve a reply. Direct calls, text mentions and replies still work.</p>
            <h4>Inspect a conversation</h4>
            <p>Use <strong>Open chat</strong> or <strong>Open voice transcript</strong> on the binding. Slash commands work as messages in the channel. For bindings with one conversation, <strong>Start fresh</strong> starts another and keeps the old conversation.</p>
            <p>In a group, <strong>Show channel chatter</strong> displays messages that never reached the agent as gray bubbles in time order. It starts on and this browser remembers the choice. New messages appear as they arrive. When retention removes text, a notice takes its place.</p>
            <p>Harness marks messages carried into an addressed turn. The <strong>Live</strong> line explains each decision, including replies. Open it for any available Sidechat outcome, model revision, probability and inference time.</p>
            <h4>Check voice activity</h4>
            <p><strong>Recent voice activity</strong> shows who was heard and what happened to each utterance and reply, without recording the words in the activity list. It shows the number of parts, the longest pause in each reply and how many replies had an audible pause over the past 30 days.</p>
            <p>Voice replies play sentence by sentence as the agent writes. Claude Code and Codex begin speech after the run ends. For a reply with several sentences, waiting for the second before playing the first helps avoid an early pause.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-usage">
            <WorkspaceSurfaceHeader title="Usage" description="Review provider calls, tokens, speed, failures and estimated costs." />
            <h4>Compare work</h4>
            <p>Choose a range from 24 hours to a year, or enter your own dates. Narrow the report to a provider or kind of work.</p>
            <ul>
              <li><strong>You</strong> covers chats, subagents, cron jobs and side questions.</li>
              <li><strong>System</strong> covers background work such as compaction, memory upkeep and Dreaming.</li>
            </ul>
            <p>Every chart has a table view. You can compare cached input reads and writes, other input and output tokens, call outcomes and estimated cost. The speed charts show prefill and decode rates, including the slowest and fastest call in each period.</p>
            <h4>Read the cost estimate</h4>
            <p>Under <strong>Pricing</strong>, set prices for your providers in USD per million tokens. Administrators set shared prices. A call’s cost is fixed when recorded, so price changes apply only to later calls.</p>
            <p><strong>Recent calls</strong> shows up to 100 calls from the selected range within the past 90 days. Totals and charts cover the selected range, including older usage when individual calls are no longer listed. Deleting the account deletes its usage. Administrators can also see each account’s totals, individual reports and the whole Harness.</p>
            <p>For storage used by conversations, files and Wiki pages, open <strong>Account → Storage usage</strong>.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-account">
            <WorkspaceSurfaceHeader title="Account" description="Manage your profile, sign-ins, preferences and notifications." />
            <h4>Profile and security</h4>
            <p>Edit your display name or change your password. Use 15 to 128 characters. A long phrase works well. Changing the password signs you out everywhere. <strong>Sessions</strong> lets you sign out individual browsers. Signing out clears unsent drafts across all tabs of that browser. Check your other tabs first.</p>
            <p>If you forget your password, use the sign-in page to request a link at your confirmed recovery address. If email recovery is unavailable, ask the person who operates Harness for a recovery link.</p>
            <p>Under <strong>Appearance</strong>, select <strong>Dark</strong> (the default), <strong>Light</strong> or <strong>System</strong> to follow this device’s color scheme. Each browser keeps its own choice.</p>
            <h4>Identify yourself in Cloak</h4>
            <p>Enter your own <strong>Cloak user id</strong> in Profile and security. It contains 32 hexadecimal digits, with or without hyphens. Saving may require your password. Each ID can belong to one account on this Harness. Save the field empty to unlink it.</p>
            <p>For channel bindings you own, Harness recognizes your linked ID and gives your own messages the same authority for memory as a private chat. Without a linked ID, or when a turn contains another speaker’s words too, Harness treats the turn as coming from a participant.</p>
            <h4>Providers, tool access and rules</h4>
            <ul>
              <li><strong>Providers</strong> connects your own Codex or Claude Code subscription for your account alone. Edit each configuration’s name, model, timeout and enabled state. Choose the default for new conversations here.</li>
              <li><strong>MCP servers</strong> holds your sign-in or token for servers that require individual credentials. Your agents use only yours for these servers.</li>
              <li>{administrator ? <>Open <strong>Settings → Rules</strong> to manage personal and global rules.</> : <>Open <strong>Account → Rules</strong> to see global rules and add your own rules for agents and projects.</>} You can test a call here. A refusal in any scope wins.</li>
            </ul>
            <h4>Notifications and feedback</h4>
            <p>Turn on alerts for questions, finished turns and failures under <strong>Notifications</strong>. Use <strong>Send test notification</strong> to check this browser. Receiving alerts with the page closed requires the trusted HTTPS address. A computer with the Harness companion can show them without a browser.</p>
            <p><strong>Feedback</strong> shows what you sent to administrators and the status of each report.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-admin">
            <WorkspaceSurfaceHeader title="Administration" description="Settings and Channel Bindings, for accounts with the Administrator role." />
            <h4>Set up a new Harness</h4>
            <ol>
              <li>Choose <strong>Add provider</strong> in Settings → Providers. Connections also offers it on a new installation. <strong>Discover models</strong> lists models the server offers.</li>
              <li>Under <strong>Use for</strong>, tick everything this llama.cpp, vLLM or TensorFold server should do: conversations, embeddings for memory search, and reranking, which scores what active memory and memory search find. A server with several models can use its own model for each. Harness finds out the embedding dimensions itself, and the provider’s live status shows whether the server really does what you ticked.</li>
              <li>Harness uses the first chat-capable provider for new conversations. To change it, open <strong>Connections → Default providers</strong>. You can also assign providers for compaction, memory, embeddings, speech and other tasks.</li>
              <li>Harness runs as many conversations and subagents at once as the provider says it serves. If it does not say, or you may use only part of it, set <strong>Requests at once</strong> on the provider. After a provider limits its rate, Harness sends less until it accepts more.</li>
              <li>A provider’s <strong>Timeout</strong> is how long it may send nothing, at most 24 hours. A long reply is not cut off while the model writes. Raise it for a server that is silent while it reads a long prompt or writes a tool call.</li>
              <li>Open <strong>Chat</strong> and select <strong>New</strong> beside <strong>Chats</strong>. Each account starts with an agent called Assistant. Rename it or create another in <strong>Agents</strong>. If all agents were deleted, Chat directs you there.</li>
            </ol>
            <p>Only administrators can add shared providers. Other users can ask an administrator or connect their own Codex or Claude Code subscription in Account.</p>
            <h4>Manage accounts</h4>
            <p>In <strong>Accounts</strong>, create an account and give the person its one-time activation link to choose a password. You can change roles, disable or delete an account, or sign it out everywhere.</p>
            <p>Open <strong>Audit</strong> to see who changed what, without private content. Filter by area or account. For password recovery by email, configure mail, enter a test address and choose <strong>Send test message</strong>.</p>
            <h4>Find a setting</h4>
            <p>Use the search field in <strong>Settings</strong> to search by section, provider or model. Try “timeouts” for Runtime. At the foot of the list, switch between Providers, Channels and MCP servers.</p>
            <ul>
              <li><strong>Providers</strong> shows outages and the next connection attempt. Waiting conversations resume when the provider returns.</li>
              <li><strong>Runtime</strong> sets limits for context, commands, terminals, subagents and goals, and turns the Task Ledger on or off. <strong>Rules</strong> restricts tool calls and commands. <strong>Storage</strong> explains what Harness retains and for how long.</li>
              <li><strong>MCP servers</strong> connects tools using either one shared credential or each person’s credentials from Account → MCP servers. The switch beside a server turns it off for every account without losing its settings or what each conversation chose.
                For a shared sign-in, reopen the waiting page to continue. Restart replaces the pending attempt. Cancel sign-in keeps existing access.
                Sign out removes the shared tokens and closes every account’s connections to that server.</li>
              <li><strong>Web Search</strong> and <strong>eBay</strong> hold the keys for web and listing searches.</li>
              <li><strong>Feedback</strong> lets administrators read, answer and sort reports. The count shows how many await review.</li>
            </ul>
            <p>To enable eBay search, create a production keyset at developer.ebay.com. Harness keeps no eBay user data, so use the account-deletion notification opt-out. Save the Client ID and Client Secret, enable the service and choose <strong>Test connection</strong>. Search becomes available to agents after setup.</p>
          </section>

          <section className={workspaceClasses.surface} id="help-keyboard">
            <WorkspaceSurfaceHeader title="Keyboard and times" description="Use Tab to move between controls and Shift+Tab to move back." />
            <dl className="help-flag-list help-term-list">
              <div><dt><kbd>{shortcut}</kbd></dt><dd>Open Go to from anywhere. In a terminal the key stays with the terminal.</dd></div>
              <div><dt><kbd>Enter</kbd> / <kbd>Shift</kbd>+<kbd>Enter</kbd></dt><dd>In the message box: send, or start a new line.</dd></div>
              <div><dt><kbd>/</kbd></dt><dd>At the start of a message: open the command menu. <kbd>↑</kbd> <kbd>↓</kbd> choose, <kbd>Tab</kbd> completes, <kbd>Enter</kbd> completes or, once the name is typed in full, runs the command; <kbd>Esc</kbd> closes.</dd></div>
              <div><dt>Any letter</dt><dd>On a conversation, with the keyboard in no field: start writing. The character goes into the message box, and so does what you paste.</dd></div>
              <div><dt><kbd>Esc</kbd></dt><dd>Close the open dialog, menu or status panel, or take back an armed Confirm. While you edit a message, cancel the edit. With nothing open and the message box or the page in use, stop the running response. In a terminal the key stays with the terminal.</dd></div>
              <div><dt><kbd>Tab</kbd> from the top</dt><dd>The first stops are <strong>Skip to workspace</strong> and, in a conversation, <strong>Skip to message composer</strong>.</dd></div>
            </dl>
            <p>For a destructive action, the first press shows <strong>Confirm</strong> and <strong>Cancel</strong>. Choose Confirm to proceed. Moving away with the keyboard cancels the confirmation.</p>
            <p>Harness asks before leaving a form that would lose unsaved changes. Agent, cron and binding editors and the provider and runtime forms in Settings keep your drafts while you visit another view.</p>
            <p>Dates and times are shown in this browser’s time zone and language. Work the server schedules by the clock, such as nightly Dreaming, follows the server’s time zone, which can differ.</p>
          </section>

          <section className={workspaceClasses.surface} id="provider-setup">
            <WorkspaceSurfaceHeader title="Provider setup contract" description="Harness probes capabilities, but server launch policy still controls what is available." />
            <p>Serve the OpenAI-compatible API at the Base URL configured in Settings. The model catalog, health endpoint, exact tokenizer/template endpoint, chat completions, and any embedding or reranking endpoint you select must be reachable from Harness.</p>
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
              <div><dt><code>--parallel 2</code>, <code>--kv-unified-per-slot</code>, and <code>--no-kv-unified</code></dt><dd>Provide one fixed slot for main conversations and one for compaction, memory, skill, and subagent work. Harness discovers <code>total_slots</code> from <code>/props</code> and assigns <code>id_slot</code>. With more than two slots it assigns none, and llama.cpp chooses.</dd></div>
              <div><dt><code>--reasoning-format deepseek</code></dt><dd>Separates parsed reasoning into <code>reasoning_content</code>. Use the format supported by the model/build if it differs.</dd></div>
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
            <p>Harness marks compaction, memory, skill-learning, private-submission and subagent requests <code>priority: "background"</code>, so TensorFold serves foreground conversation turns first. Background replies stay identical, but can take longer while foreground work runs. When TensorFold reports statistics, skill learning and memory work also wait while it is busy, for at most ten minutes per job type before one job is sent anyway.</p>
          </section>

          <section className={workspaceClasses.surface} id="reasoning-controls">
            <WorkspaceSurfaceHeader title="Reasoning controls" description="Harness keeps prompt measurement and generation on the same request contract." />
            <p>llama.cpp lists the effort values its loaded chat template renders distinctly, and Harness offers those for the selected model, with <code>off</code> only when the template has a <code>none</code> level. vLLM advertises none, so its choices come from the provider's thinking override. A selected value is sent as <code>reasoning_effort</code> during exact counting and generation.</p>
            <p>Normal conversations use <code>-1</code> for an unrestricted reasoning token budget. Compaction, memory, and skill requests use their bounded runtime policy. Harness translates the shared budget to <code>thinking_token_budget</code> for vLLM and <code>thinking_budget_tokens</code> for llama.cpp.</p>
            <p>TensorFold uses the launcher's exact tokenizer to render each value it advertises and sends <code>reasoning_effort</code> with both counting and generation. Only stable, distinct renderings are offered; protocol names that the model maps to the same effort do not create extra choices. Its request budget field is <code>thinking_budget</code>.</p>
          </section>

          <section className={workspaceClasses.surface} id="telemetry">
            <WorkspaceSurfaceHeader title="Cache and request telemetry" description="Telemetry absence is reported as unknown rather than zero." />
            <p>vLLM needs <code>--enable-prompt-tokens-details</code> for cached-token usage and <code>--enable-per-request-metrics</code> for per-request timings. llama.cpp reports request usage in its OpenAI response and exposes server counters with <code>--metrics</code>.</p>
            <p>TensorFold supplies <code>usage.prompt_tokens_details.cached_tokens</code> and native <code>tensorfold.prefill_s</code> and <code>decode_s</code> values. Its native <code>decode_tps</code> is optional. Harness converts reported seconds to milliseconds and shows the counts and timings from the latest provider call, separately from totals accumulated across a run.</p>
            <h4>Time to first token</h4>
            <p>TTFT is observed by Harness from the moment it sends the request until the first meaningful text, reasoning or tool-call output arrives. It includes network and provider delays. Chat shows this measurement for the latest call, alongside token counts and rates.</p>
            <h4>Reading the rates</h4>
            <p>The input and output phase averages are backend-computed from the same call’s token counts and positive phase durations. The input average excludes cached tokens.</p>
            <p>A plain input or output rate appears only when the provider reports it. Missing counts or durations leave the corresponding value blank.</p>
            <p>Cached tokens still occupy context. Reuse can reduce latency. Admission and compaction calculations stay the same.</p>
          </section>

          <section className={workspaceClasses.surface} id="maintenance-status">
            <WorkspaceSurfaceHeader title="Maintenance and execution status" description="Check the outcome of a request and find the next recovery step." />
            <h4>Context and execution</h4>
            <p>Chat reports maintenance errors even if prompt measurement fails before a summary exists. The original context remains authoritative. Resolved notices appear separately from active errors.</p>
            <p>TensorFold plans fragments in windows that satisfy the native template and retain a real user query. Final admission measures the complete request exactly.</p>
            <p><strong>Runtime</strong> separates finite jobs from long-running services and shows queue capacity. Dispatch can precede application readiness. Check a server’s HTTP endpoint before opening its page.</p>
            <p>Cancelled or failed commands can hold capacity until their processes have stopped. <strong>Confirm stopped processes</strong> retries cleanup without running the command again.</p>
            <h4>Memory and search</h4>
            <p>In <strong>Memory Wiki → Memory status</strong>, the Conversation search index lists messages set aside after indexing failures. Large llama.cpp projections use bounded native-token windows to preserve the source. Fix the cause before selecting failed sources for recovery.</p>
            <p>An acknowledged recovery is scheduled. If the following refresh fails, check the status before requesting recovery again.</p>
            <p>Memory status also shows the next Dreaming review for each conversation, the reason for any wait, the memory request queue and Wiki consolidation. Ask the curator to remember, correct or forget something here or on a Wiki page.</p>
            <ul>
              <li>When the curator provider is unavailable, requests stay pending without spending their attempt budget. They retry at most once every 15 minutes until it recovers.</li>
              <li>Other curation failures stop after five attempts. <strong>Requeue failed curation requests</strong> schedules up to 100 in original order with fresh budgets. Recall-suppressed or already-active duplicates stay failed.</li>
            </ul>
          </section>
        </WorkspaceBody>
      </WorkspaceContent>
    </WorkspaceFrame>
  )
}
