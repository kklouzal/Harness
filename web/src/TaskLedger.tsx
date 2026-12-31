// The task ledger above the transcript: one line until opened, then the lead's goal and parts with where each stands.
// Read-only: the lead keeps the ledger with its own tool (docs/coding.md#the-task-ledger).
import { memo, useId, useLayoutEffect, useRef } from 'react'
import { formatDateTime } from './dateTime.ts'
import { Icon } from './icons.tsx'
import { SubagentLink, type SubagentLinks } from './SubagentLink.tsx'
import { taskLedgerContinuationText, taskLedgerHighlights, taskLedgerPartLabel, taskLedgerProgress, type TaskLedger } from './taskLedger.ts'

/** Changes only with durable snapshots, so streamed text never renders it again: every prop must stay stable between them. */
export const TaskLedgerPanel = memo(function TaskLedgerPanel({ ledger, links, open, setOpen }: {
  ledger: TaskLedger
  links: SubagentLinks
  open: boolean
  setOpen: (open: boolean) => void
}) {
  const bodyId = useId(), body = useRef<HTMLDivElement>(null)
  // What the user must decide may be far down a long list: opening shows the first such part, or at least its note.
  useLayoutEffect(() => {
    const list = body.current, part = list?.querySelector('li[data-state="blocked"]')
    if (!list || !part) return
    const frame = list.getBoundingClientRect(), own = part.getBoundingClientRect()
    const note = part.querySelector('.task-ledger-note')?.getBoundingClientRect() ?? own
    if (own.bottom > frame.bottom) list.scrollTop += Math.max(own.top - frame.top, note.bottom - frame.bottom)
  }, [open])
  const continued = taskLedgerContinuationText(ledger)
  return (
    <section className={`task-ledger${open ? ' open' : ''}`}>
      <button aria-controls={open ? bodyId : undefined} aria-expanded={open} className="task-ledger-toggle" onClick={() => setOpen(!open)} type="button">
        <Icon name="chevronRight" />
        <strong>Task ledger</strong>
        {/* One line: what does not fit is cut off as a whole item, least urgent first. */}
        <span className="task-ledger-line">
          <span className="task-ledger-progress">{taskLedgerProgress(ledger.parts)}</span>
          {taskLedgerHighlights(ledger.parts).map(({ state, text }) => <span className="task-ledger-state" data-state={state} key={state}>
            <span className="visually-hidden">, </span>{text}</span>)}
        </span>
      </button>
      {open && <div aria-label="Task ledger" className="task-ledger-body" id={bodyId} ref={body} role="region" tabIndex={0}>
        <p className="task-ledger-goal">{ledger.goal}</p>
        {continued && <p className="task-ledger-continued">{continued}</p>}
        <ol>
          {ledger.parts.map((part) => <li data-state={part.state} key={part.id}>
            <p className="task-ledger-title">{part.title}</p>
            <div className="task-ledger-meta">
              <span className="task-ledger-state" data-state={part.state}>{taskLedgerPartLabel(part, ledger.parts)}</span>
              {part.agents.length > 0 && <span className="visually-hidden">Subagents:</span>}
              {part.agents.map((handle) => <SubagentLink key={handle} label={handle} links={links} selector={{ subagentIds: [handle] }} />)}
            </div>
            {part.note && <p className="task-ledger-note">{part.note}</p>}
            {part.doneWhen && <p><span className="task-ledger-label">Done when:</span> {part.doneWhen}</p>}
          </li>)}
        </ol>
        <small>Last changed by the agent: {formatDateTime(ledger.updatedAt)}</small>
      </div>}
    </section>
  )
})
