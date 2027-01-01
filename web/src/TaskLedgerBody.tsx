// The opened Task Ledger (TaskLedger.tsx). The user changes the main goal here. The agent keeps the rest with its own tool, so
// Correct writes a message to it instead: the list and what the agent was told never disagree.
import { useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { ConversationGoalSection } from './ConversationGoal.tsx'
import { formatDateTime } from './dateTime.ts'
import type { ConversationGoal } from './goal.ts'
import { SubagentLink } from './SubagentLink.tsx'
import type { TaskLedgerActions } from './TaskLedger.tsx'
import type { TaskLedger, TaskLedgerPart } from './taskLedger.ts'
import { taskLedgerContinuationText, taskLedgerCorrectionText, taskLedgerPartLabel } from './taskLedgerText.ts'
import { onPhone } from './viewSwitches.ts'

/** Closed parts listed until the user asks for all of them. */
const CLOSED_SHOWN = 10

/** Nobody has to be asked, and nothing but the work itself is missing: also a lead's part that other parts come before. */
const isToDo = ({ state }: TaskLedgerPart): boolean => state !== 'done' && state !== 'dropped' && state !== 'blocked' && state !== 'rule'

export function TaskLedgerBody({ ledger, goal, goalEnded, id, draft, setDraft, setOpen, links, runGoal, busy, runActive, questionOpen, showMessage, prepareMessage }:
  TaskLedgerActions & {
    ledger: TaskLedger | null
    goal: ConversationGoal | null
    /** The main goal was stopped or dismissed: the focus leaves its section, which goes. */
    goalEnded: () => void
    id: string
    draft: string | null
    setDraft: (draft: string | null) => void
    setOpen: (open: boolean) => void
  }) {
  const body = useRef<HTMLDivElement>(null)
  const lead = ledger?.kind === 'lead'
  // What the user must decide may be far down a lead's long list: opening shows the first such part, or at least its note.
  useLayoutEffect(() => {
    const list = body.current, part = lead && list?.querySelector('li[data-state="blocked"]')
    if (!list || !part) return
    const frame = list.getBoundingClientRect(), own = part.getBoundingClientRect()
    const note = part.querySelector('.task-ledger-note')?.getBoundingClientRect() ?? own
    if (own.bottom > frame.bottom) list.scrollTop += Math.max(own.top - frame.top, note.bottom - frame.bottom)
  }, [])
  // On a phone the panel covers what either button leads to.
  const leave = (action: () => void) => {
    if (onPhone()) setOpen(false)
    action()
  }
  // A part is named by its place ("Waiting for parts 2 and 3"), so a lead's parts are numbered through all sections.
  const parts = ledger?.parts.filter((part) => part.state !== 'rule') ?? []
  const row = (part: TaskLedgerPart) => <li data-state={part.state} key={part.id} value={lead && part.state !== 'rule' ? parts.indexOf(part) + 1 : undefined}>
    <div className="task-ledger-item">
      <div>
        <p className="task-ledger-title">{part.title}</p>
        {lead && (isToDo(part) || part.agents.length > 0) && <div className="task-ledger-meta">
          {/* The heading says it of the others. */}
          {isToDo(part) && <span className="task-ledger-state" data-state={part.state}>{taskLedgerPartLabel(part, parts)}</span>}
          {part.agents.length > 0 && <span className="visually-hidden">Subagents:</span>}
          {part.agents.map((handle) => <SubagentLink key={handle} label={handle} links={links} selector={{ subagentIds: [handle] }} />)}
        </div>}
        {part.note && <p className="task-ledger-note">{part.note}</p>}
        {part.doneWhen && <p><span className="task-ledger-label">Done when:</span> {part.doneWhen}</p>}
      </div>
      <div className="task-ledger-actions">
        {part.messages.length > 1 && <span aria-hidden="true">Show message</span>}
        {part.messages.map((message, index) => <button aria-label={`Show message${part.messages.length > 1 ? ` ${index + 1} of ${part.messages.length}` : ''}: ${part.title}`}
          className="link-button" key={message} onClick={() => leave(() => showMessage(message))} type="button">{part.messages.length > 1 ? index + 1 : 'Show message'}</button>)}
        <button aria-label={`Correct: ${part.title}`} className="link-button" onClick={() => leave(() => prepareMessage(taskLedgerCorrectionText(part)))}
          title="Starts a message to the agent about this. You finish and send it." type="button">Correct</button>
      </div>
    </div>
  </li>
  const inState = (state: TaskLedgerPart['state']) => ledger?.parts.filter((part) => part.state === state) ?? []
  const continued = lead && taskLedgerContinuationText(ledger)
  return (
    <div aria-label="Task Ledger" className="task-ledger-body" id={id} ref={body} role="region" tabIndex={0}>
      {goal ? <ConversationGoalSection busy={busy} draft={draft} ended={goalEnded} goal={goal} questionOpen={questionOpen} run={runGoal} runActive={runActive} setDraft={setDraft} />
        : ledger?.goal && <section><h3>Goal</h3><p className="task-ledger-goal">{ledger.goal}</p></section>}
      {continued && <p className="task-ledger-continued">{continued}</p>}
      <Parts numbered={lead} parts={parts.filter(isToDo)} row={row} title="To do" />
      <Parts numbered={lead} parts={inState('blocked')} row={row} title={lead ? 'Needs you' : 'Waiting'} />
      <Parts parts={inState('rule')} row={row} title="Rules" />
      <Parts limit={CLOSED_SHOWN} numbered={lead} parts={inState('done')} row={row} title="Done" />
      <Parts limit={CLOSED_SHOWN} numbered={lead} parts={inState('dropped')} row={row} title="Dropped" />
      {ledger && <small>
        {ledger.earlier > 0 && `${ledger.earlier} more ${ledger.earlier === 1 ? 'was' : 'were'} done or dropped earlier. `}
        Last changed by the agent: {formatDateTime(ledger.updatedAt)}</small>}
    </div>
  )
}

/** One section of the ledger; absent without parts. With a limit, the last ones until the user asks for all. */
function Parts({ title, parts, row, numbered = false, limit = Infinity }: {
  title: string
  parts: readonly TaskLedgerPart[]
  row: (part: TaskLedgerPart) => ReactNode
  numbered?: boolean
  limit?: number
}) {
  const headingId = useId(), [all, setAll] = useState(false)
  if (parts.length === 0) return null
  const List = numbered ? 'ol' : 'ul'
  const shown = all ? parts : parts.slice(-limit)
  return (
    <section aria-labelledby={headingId}>
      <h3 id={headingId}>{title} <span>{parts.length}</span></h3>
      {parts.length > limit && <button aria-expanded={all} className="link-button" onClick={() => setAll(!all)} type="button">
        {all ? `Show the last ${limit}` : `Show all ${parts.length}`}</button>}
      <List>{shown.map(row)}</List>
    </section>
  )
}
