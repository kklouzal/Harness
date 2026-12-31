// The goal above the transcript (docs/commands.md, Goals): what it is, where it stands, and the buttons that do what /goal does.
import { memo, useId, useRef, useState, type FormEvent } from 'react'
import { goalFollowUpText, goalStatusText, isGoalText, MAXIMUM_GOAL_CHARACTERS, type ConversationGoal } from './goal.ts'
import { Icon } from './icons.tsx'

/** `run` sends /goal with these arguments; true once the server accepted it. */
export const ConversationGoalBar = memo(function ConversationGoalBar({ goal, runActive, questionOpen, busy, run }: {
  goal: ConversationGoal
  runActive: boolean
  /** The agent asked the user something and waits for the answer. */
  questionOpen: boolean
  busy: boolean
  run: (argument: string) => Promise<boolean>
}) {
  const textId = useId(), edit = useRef<HTMLButtonElement>(null)
  const [open, setOpen] = useState(false)
  const [draft, setDraft] = useState<string | null>(null)
  const followUps = goalFollowUpText(goal)
  const close = () => {
    setDraft(null)
    edit.current?.focus()
  }
  const save = async (event: FormEvent) => {
    event.preventDefault()
    if (draft === null || !isGoalText(draft)) return
    // A refused goal stays in the form, to be sent again.
    if (await run(draft.trim())) close()
  }
  return (
    <section aria-label="Goal" className="goal-bar" data-status={goal.status}>
      <div className="goal-bar-line">
        <button aria-controls={textId} aria-expanded={open} className="goal-bar-toggle" onClick={() => setOpen(!open)} type="button">
          <Icon name="chevronRight" />
          <strong>Goal</strong>
          <span className="goal-bar-status" role="status">{goalStatusText(goal, runActive, questionOpen)}</span>
          {!open && <span className="goal-bar-summary">{goal.text}</span>}
        </button>
        <div className="goal-bar-actions">
          {followUps && <small className="goal-bar-follow-ups">{followUps}</small>}
          <button aria-expanded={draft !== null} disabled={busy && draft === null} onClick={() => draft === null ? setDraft(goal.text) : close()} ref={edit} type="button">Edit</button>
          {goal.status === 'active'
            ? <button disabled={busy} onClick={() => void run('pause')} title="This turn ends as usual, and the agent is not sent on (/goal pause)." type="button">Pause</button>
            : goal.status !== 'met' && <button disabled={busy} onClick={() => void run('resume')} title="The agent goes on with this goal (/goal resume)." type="button">Resume</button>}
          <button disabled={busy} onClick={() => void run('stop')} title="The conversation goes on without this goal (/goal stop)." type="button">
            {goal.status === 'met' ? 'Dismiss' : 'Stop goal'}</button>
        </div>
      </div>
      <div hidden={!open} id={textId}><p className="goal-bar-text">{goal.text}</p></div>
      {goal.reason && <p className="goal-bar-reason">{goal.reason}</p>}
      {draft !== null && <form className="goal-bar-form" onSubmit={(event) => void save(event)}>
        <textarea aria-label="Goal" autoFocus maxLength={MAXIMUM_GOAL_CHARACTERS} onChange={(event) => setDraft(event.target.value)} readOnly={busy}
          onKeyDown={(event) => {
            if (event.key !== 'Escape' || event.nativeEvent.isComposing) return
            // Leaves the edit, and nothing else.
            event.preventDefault()
            event.stopPropagation()
            close()
          }} rows={3} value={draft} />
        <div>
          <button disabled={busy || !isGoalText(draft)} type="submit">Set goal</button>
          <button className="secondary-button" onClick={close} type="button">Cancel</button>
          <small>The agent {runActive ? 'goes on with it when this turn ends' : 'starts on it at once'}.</small>
        </div>
      </form>}
    </section>
  )
})
