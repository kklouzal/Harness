// The main goal at the top of the opened Task Ledger (docs/commands.md, Goals): what the user set with /goal, where it stands, and
// the buttons that do what /goal does.
import { useId, useRef, type FormEvent } from 'react'
import { focusIfDropped } from './focusRestore.ts'
import { goalFollowUpText, goalStatusText, isGoalText, MAXIMUM_GOAL_CHARACTERS, type ConversationGoal } from './goal.ts'

/** `run` sends /goal with these arguments; true once the server accepted it. `draft` is the text being edited, null while it is not.
 * `ended` is called when the goal was stopped or dismissed: this section, with the focus in it, goes with the next snapshot. */
export function ConversationGoalSection({ goal, runActive, questionOpen, busy, run, draft, setDraft, ended }: {
  goal: ConversationGoal
  runActive: boolean
  /** The agent asked the user something and waits for the answer. */
  questionOpen: boolean
  busy: boolean
  run: (argument: string) => Promise<boolean>
  draft: string | null
  setDraft: (draft: string | null) => void
  ended: () => void
}) {
  const headingId = useId(), edit = useRef<HTMLButtonElement>(null)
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
  // The pressed button is disabled while the command runs, and the other one takes its place.
  const change = async (argument: 'pause' | 'resume') => {
    await run(argument)
    focusIfDropped(() => edit.current)
  }
  const stop = async () => {
    if (!await run('stop')) { focusIfDropped(() => edit.current); return }
    setDraft(null)
    ended()
  }
  return (
    <section aria-labelledby={headingId} className="ledger-goal" data-status={goal.status}>
      <h3 id={headingId}>Main goal</h3>
      <span className="ledger-goal-status">{goalStatusText(goal, runActive, questionOpen)}</span>
      {followUps && <small>{followUps}</small>}
      <p className="task-ledger-goal">{goal.text}</p>
      {goal.reason && <p className="ledger-goal-reason">{goal.reason}</p>}
      <div className="ledger-goal-actions">
        <button aria-expanded={draft !== null} disabled={busy && draft === null} onClick={() => draft === null ? setDraft(goal.text) : close()} ref={edit} type="button">Edit</button>
        {goal.status === 'active'
          ? <button disabled={busy} onClick={() => void change('pause')} title="This turn ends as usual, and the agent is not sent on (/goal pause)." type="button">Pause</button>
          : goal.status !== 'met' && <button disabled={busy} onClick={() => void change('resume')} title="The agent goes on with this goal (/goal resume)." type="button">Resume</button>}
        <button disabled={busy} onClick={() => void stop()} title="The conversation goes on without this goal (/goal stop)." type="button">
          {goal.status === 'met' ? 'Dismiss' : 'Stop goal'}</button>
      </div>
      {draft !== null && <form className="ledger-goal-form" onSubmit={(event) => void save(event)}>
        <textarea aria-label="Main goal" autoFocus maxLength={MAXIMUM_GOAL_CHARACTERS} onChange={(event) => setDraft(event.target.value)} readOnly={busy}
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
}
