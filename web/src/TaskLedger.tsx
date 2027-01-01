// The Task Ledger above the transcript: the user's main goal (/goal) and what the agent keeps (docs/coding.md#the-task-ledger).
// One line until it is opened; what it shows then is in a file of its own (TaskLedgerBody.tsx), fetched when it is needed.
import { memo, useId, useRef, useState } from 'react'
import { goalStatusText, type ConversationGoal } from './goal.ts'
import { Icon } from './icons.tsx'
import type { SubagentLinks } from './SubagentLink.tsx'
import { taskLedgerLine, type TaskLedger } from './taskLedger.ts'
import { LazyView, splitView } from './ViewLoading.tsx'

const TaskLedgerBody = splitView(() => import('./TaskLedgerBody.tsx').then((module) => module.TaskLedgerBody))

export type TaskLedgerActions = {
  links: SubagentLinks
  /** `/goal` with these arguments; true once the server accepted it. */
  runGoal: (argument: string) => Promise<boolean>
  /** A command of this conversation is being sent. */
  busy: boolean
  runActive: boolean
  /** The agent asked the user something and waits for the answer. */
  questionOpen: boolean
  /** Shows a message of this conversation in the transcript. */
  showMessage: (messageId: string) => void
  /** Puts a text into the message box and sends nothing. */
  prepareMessage: (text: string) => void
}

/** Changes only with durable snapshots, so streamed text never renders it again: every prop must stay stable between them. */
export const TaskLedgerPanel = memo(function TaskLedgerPanel({ ledger, goal, open, setOpen, ...actions }: TaskLedgerActions & {
  ledger: TaskLedger | null
  goal: ConversationGoal | null
  open: boolean
  setOpen: (open: boolean) => void
}) {
  const bodyId = useId(), toggle = useRef<HTMLButtonElement>(null)
  // The main goal being edited. It is kept here, so that closing the panel loses no text.
  const [draft, setDraft] = useState<string | null>(null)
  // Without the main goal this line stays only for what the agent keeps; the message box is beside it.
  const goalEnded = () => (ledger && (ledger.goal || ledger.parts.length > 0) ? toggle.current : document.getElementById('message'))?.focus()
  // What the agent needs or what met the goal says more than the goal itself.
  const start = goal ? (goal.status === 'blocked' || goal.status === 'met') && goal.reason || goal.text : ledger?.goal
  // A long one gives way to the message box, but not while the goal is being written in it.
  const long = draft === null && ((ledger?.parts.length ?? 0) > 3 || (goal?.text.length ?? 0) > 600)
  return (
    <section className={`task-ledger${open ? ' open' : ''}${long ? ' long' : ''}`} data-goal={goal?.status}>
      <button aria-controls={open ? bodyId : undefined} aria-expanded={open} className="task-ledger-toggle" onClick={() => setOpen(!open)}
        onFocus={TaskLedgerBody.prepare} onPointerEnter={TaskLedgerBody.prepare} ref={toggle} type="button">
        <Icon name="chevronRight" />
        <strong>Task Ledger</strong>
        {goal && <span className="task-ledger-goal-state" role="status">
          <span className="visually-hidden">, </span>Goal {goalStatusText(goal, true, false).toLowerCase()}</span>}
        {!open && start && <span className="task-ledger-start"><span><span className="visually-hidden">: </span>{start}</span></span>}
        {/* What does not fit is cut off as a whole item, the last one first. */}
        {ledger && <span className="task-ledger-line">
          {taskLedgerLine(ledger).map(({ state, text }) => <span className={state ? 'task-ledger-state' : 'task-ledger-progress'} data-state={state} key={text}>
            <span className="visually-hidden">, </span>{text}</span>)}
        </span>}
      </button>
      {open && <LazyView label="Task Ledger" wrap={(content) => <div className="task-ledger-body" id={bodyId}>{content}</div>}>
        <TaskLedgerBody {...actions} draft={draft} goal={goal} goalEnded={goalEnded} id={bodyId} ledger={ledger} setDraft={setDraft} setOpen={setOpen} />
      </LazyView>}
    </section>
  )
})
