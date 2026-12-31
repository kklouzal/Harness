// The questions an agent asked with ask_user. The open ones are answered in one place, between the transcript and the
// message box, so they stay on screen whatever is sent or loaded meanwhile. The transcript keeps a record of each call
// where it was asked (QuestionRecord.tsx).
import { memo, useId, useLayoutEffect, useMemo, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import { useAccountSession } from './AccountSessionContext.ts'
import { scopedStorage, type ScopedStorage } from './accountStorage.ts'
import { ConfirmButton } from './AppPrimitives.tsx'
import { COMPOSER_MAX_LENGTH, shouldSubmitComposerKey } from './appState.ts'
import type { UserQuestion } from './appTypes.ts'
import { answerMessage, answersExcess, questionAnswer, type QuestionEntry, type QuestionTool } from './askUser.ts'
import { formatDateTime } from './dateTime.ts'
import { Icon } from './icons.tsx'
import { readQuestionDraft, writeQuestionDraft, type QuestionDraft } from './questionDrafts.ts'
import { questionHeading } from './QuestionRecord.tsx'

/**
 * A one-step answer a surface offers for one question, beside its choices: a coding conversation's
 * "Switch to Build" for a Plan-mode request (`ask_user` intent `request_build_mode`).
 */
export type QuestionAction = { questionId: string; label: string; detail: string; busy: boolean; run: () => void }

/** Where entered answers wait until they are sent (questionDrafts.ts). */
export function useQuestionStorage(): ScopedStorage {
  const { session } = useAccountSession()
  return useMemo(() => scopedStorage(() => window.sessionStorage, session.scope), [session.scope])
}

type FormProps = {
  /** The call whose answer would directly follow it: a single question is then answered in the bare words. */
  directId: string | null
  /** Answers on their way to the server. */
  sentIds: ReadonlySet<string>
  /** Those of them that failed and wait in the message queue below for the person to send them again or drop them. */
  failedIds?: ReadonlySet<string>
  /** Why nothing can be answered right now, in a few words. */
  locked: string | null
  /** When the agent gets an answer given now, while it works. */
  note: string | null
  action: QuestionAction | null
  onAnswer: (executionId: string, content: string) => boolean
  onDismiss: (executionId: string) => Promise<void>
}

/** The open ask_user calls, oldest first. Hiding the panel keeps what was entered; a new question shows it again. */
export const OpenQuestions = memo(function OpenQuestions({ tools, agentName, ...form }: FormProps & {
  tools: readonly QuestionTool[]
  agentName: string | null
}) {
  const [open, setOpen] = useState(true)
  const newest = tools.at(-1)?.id
  const [seen, setSeen] = useState(newest)
  if (seen !== newest) {
    setSeen(newest)
    setOpen(true)
  }
  const id = useId()
  if (tools.length === 0) return null
  const heading = questionHeading(tools.reduce((count, tool) => count + tool.questions.length, 0), agentName)
  return (
    <section aria-labelledby={`${id}-heading`} className="open-questions">
      <h3 id={`${id}-heading`}>
        <button aria-controls={`${id}-forms`} aria-expanded={open} onClick={() => setOpen(!open)}
          title={open ? 'Hide the questions and read on; what you entered is kept' : 'Show the questions'} type="button">
          <Icon name="chevronRight" /><span>{heading}</span>
          <small>{open ? 'Hide' : 'Answer'}</small>
        </button>
      </h3>
      <div className="open-questions-forms" hidden={!open} id={`${id}-forms`}>
        {tools.map((tool) => <QuestionForm key={tool.id} tool={tool} {...form} />)}
      </div>
    </section>
  )
})

const touch = () => typeof window.matchMedia === 'function' && window.matchMedia('(pointer: coarse)').matches

/** One call: its only question, or its questions one at a time and then an overview, from which they are sent. */
function QuestionForm({ tool, directId, sentIds, failedIds, locked, note, action, onAnswer, onDismiss }: FormProps & { tool: QuestionTool }) {
  const { questions } = tool
  const storage = useQuestionStorage()
  const [draft, setDraft] = useState(() => readQuestionDraft(storage, tool.id, questions))
  const [dismissing, setDismissing] = useState(false)
  // A question opened from the overview leads back to it.
  const [fromOverview, setFromOverview] = useState(false)
  const form = useRef<HTMLFormElement>(null)
  const moved = useRef<{ typing: boolean } | null>(null)
  const id = useId()
  const several = questions.length > 1
  const overview = several && draft.step === questions.length
  const sent = sentIds.has(tool.id)
  const quick = action?.questionId === tool.id ? action : null
  const busy = dismissing || sent || locked !== null || quick?.busy === true
  const answers = questions.map((question, index) => questionAnswer(question, draft.entries[index]!))
  const answered = answers.filter((answer) => answer !== null).length
  const message = answerMessage(questions, draft.entries, tool.id === directId)
  const typed = draft.entries.some((entry) => entry.text.trim())

  const change = (next: QuestionDraft) => {
    setDraft(next)
    writeQuestionDraft(storage, tool.id, next)
  }
  const go = (step: number, returns = false) => {
    moved.current = { typing: document.activeElement instanceof HTMLTextAreaElement }
    setFromOverview(returns)
    change({ ...draft, step })
  }
  // The next question's first control has the focus, so the whole call is answered without leaving the keyboard. A
  // text box is not focused on a touch screen unless its keyboard is already up.
  useLayoutEffect(() => {
    const move = moved.current
    const card = form.current
    if (!move || !card) return
    moved.current = null
    const target = card.querySelector<HTMLElement>(overview ? 'button[type="submit"]' : 'fieldset input:checked')
      ?? card.querySelector<HTMLElement>('fieldset input, fieldset textarea')
    ;(target instanceof HTMLTextAreaElement && touch() && !move.typing ? card : target ?? card).focus({ preventScroll: true })
    const scroller = card.parentElement
    if (scroller) scroller.scrollTop += card.getBoundingClientRect().top - scroller.getBoundingClientRect().top
  }, [draft.step, overview])

  const submit = (event: FormEvent) => {
    event.preventDefault()
    if (busy) return
    if (several && !overview) {
      go(fromOverview ? questions.length : draft.step + 1)
      return
    }
    if (message === null) return
    const keyboard = document.activeElement?.matches(':focus-visible') === true && !touch()
    if (!onAnswer(tool.id, message)) return
    // The form goes away with the focused button: a keyboard goes on in the message box.
    const next = keyboard ? document.getElementById('message') : null
    ;(next ?? form.current)?.focus()
  }

  async function dismiss() {
    if (busy) return
    setDismissing(true)
    form.current?.focus()
    try { await onDismiss(tool.id) } finally { setDismissing(false) }
  }

  const status = failedIds?.has(tool.id) ? 'Your answer was not sent. Retry, edit or delete it in the list below.' : sent ? 'Sending your answer…' : dismissing ? 'Dismissing…' : quick?.busy ? 'Switching to Build…'
    : locked ?? 'Waiting for your answer'
  const question = questions[draft.step]
  const last = draft.step === questions.length - 1
  const skips = several && !overview && !fromOverview && answers[draft.step] === null
  return (
    <form aria-describedby={`${id}-status`} className="ask-user-form" onSubmit={submit} ref={form} tabIndex={-1}>
      <p className="ask-user-status" id={`${id}-status`}>
        <span role="status">{status}</span>
        <span className="ask-user-time"> · <time dateTime={tool.completedAt ?? tool.requestedAt}>{formatDateTime(tool.completedAt ?? tool.requestedAt)}</time></span>
        {several && <> · {answered} of {questions.length} answered</>}
      </p>
      {several && <progress aria-hidden="true" max={questions.length} value={answered} />}
      {question
        ? <QuestionFields disabled={busy} entry={draft.entries[draft.step]!} key={question.id} question={question}
          position={several ? `Question ${draft.step + 1} of ${questions.length}` : null}
          change={(entry) => change({ ...draft, entries: draft.entries.map((item, index) => index === draft.step ? entry : item) })} />
        : <>
          <p className="ask-user-prompt" id={`${id}-overview`}>Check your answers{answered < questions.length ? `. ${questions.length - answered} skipped` : ''}</p>
          <ol className="ask-user-overview">
            {questions.map((item, index) => <li key={item.id}>
              <button disabled={busy} onClick={() => go(index, true)} title="Change this answer" type="button">
                <span>{index + 1}. {item.prompt}</span>
                <span className={answers[index] === null ? 'ask-user-skipped' : undefined}>{answers[index] ?? 'Skipped'}</span>
              </button>
            </li>)}
          </ol>
        </>}
      {quick && <div className="ask-user-actions ask-user-quick-action">
        {typed
          ? <ConfirmButton className="primary-button" confirmLabel="Confirm approval" disabled={busy}
            message="Approve the plan and switch to Build without sending your typed answer?" onConfirm={quick.run}>{quick.label}</ConfirmButton>
          : <button className="primary-button" disabled={busy} onClick={quick.run} type="button">{quick.busy ? 'Switching…' : quick.label}</button>}
        <small>{quick.detail}</small>
      </div>}
      {answered > 0 && message === null && <p className="error" role="alert">
        {several ? 'Your answers together are' : 'Your answer is'} too long for one message ({COMPOSER_MAX_LENGTH.toLocaleString()} characters).
        Shorten what you typed by {answersExcess(answers).toLocaleString()} or more.</p>}
      <div className="ask-user-actions">
        <button aria-describedby={overview ? `${id}-overview` : undefined} className={`ask-user-submit${skips ? ' secondary-button' : ''}`} disabled={busy || (!several || overview) && message === null} type="submit">
          {!several ? 'Send answer' : overview ? 'Send answers' : fromOverview ? 'Back to overview' : skips ? 'Skip' : last ? 'Check answers' : 'Next'}
        </button>
        {several && draft.step > 0 && !fromOverview && <button className="secondary-button" disabled={busy} onClick={() => go(draft.step - 1)} type="button">Back</button>}
        {several && !overview && !fromOverview && !last && answered > 0 && <button className="secondary-button" disabled={busy}
          onClick={() => go(questions.length)} title="See all answers and send them; unanswered questions are skipped" type="button">Overview</button>}
        {typed || answered > 1
          ? <ConfirmButton className="ask-user-dismiss" confirmLabel="Confirm dismissal" disabled={busy} message={`Dismiss ${several ? 'these questions' : 'this question'} without sending what you entered?`}
            onConfirm={() => void dismiss()}>Dismiss</ConfirmButton>
          : <button className="secondary-button ask-user-dismiss" disabled={busy} onClick={() => void dismiss()} title="Close without answering" type="button">Dismiss</button>}
      </div>
      {note && !sent && <p className="ask-user-hint">{note}</p>}
    </form>
  )
}

/** One question's choices and the box for the user's own words, which every question has. */
function QuestionFields({ question, entry, position, disabled, change }: {
  question: UserQuestion
  entry: QuestionEntry
  position: string | null
  disabled: boolean
  change: (entry: QuestionEntry) => void
}) {
  const text = useRef<HTMLTextAreaElement>(null)
  const several = question.allowMultiple
  // Where one choice is allowed, the own words are one more choice.
  const own = question.choices.length > 0 && !several
  const box = (label: string) => <textarea aria-label={label} disabled={disabled} maxLength={COMPOSER_MAX_LENGTH}
    onChange={(event) => change({ ...entry, text: event.target.value, ...(own ? { own: true, choices: [] } : {}) })}
    onKeyDown={(event: KeyboardEvent<HTMLTextAreaElement>) => {
      if (!shouldSubmitComposerKey(event.key, event.shiftKey, event.nativeEvent.isComposing, event.nativeEvent.keyCode)) return
      event.preventDefault()
      event.currentTarget.form?.requestSubmit()
    }}
    placeholder="Type your answer…" ref={text} rows={question.choices.length === 0 ? 3 : 1} value={entry.text} />
  return (
    <fieldset disabled={disabled}>
      <legend className="ask-user-prompt">{position && <small>{position} </small>}{question.prompt}</legend>
      {question.choices.length === 0 ? box('Your answer') : <>
        <p className="ask-user-hint">{several ? 'Choose one or more, and add your own words if you like.' : 'Choose one, or answer in your own words.'}</p>
        <div className="ask-user-choices">
          {question.choices.map((choice) => (
            <label className="ask-user-choice" key={choice.id}>
              <input
                checked={entry.choices.includes(choice.id)}
                name={`ask-user-${question.id}`}
                onChange={(event) => change(several
                  ? { ...entry, choices: event.target.checked ? [...entry.choices, choice.id] : entry.choices.filter((id) => id !== choice.id) }
                  : { ...entry, choices: [choice.id], own: false })}
                type={several ? 'checkbox' : 'radio'}
                value={choice.id}
              />
              <span>
                <strong>{choice.label}</strong>
                {choice.description && <small>{choice.description}</small>}
              </span>
            </label>
          ))}
          <div className="ask-user-choice ask-user-own">
            {own ? <label>
              {/* A press goes on in the box; the arrow keys only pass over it. */}
              <input checked={entry.own} name={`ask-user-${question.id}`} onChange={() => change({ ...entry, own: true, choices: [] })}
                onClick={(event) => { if (event.detail > 0) text.current?.focus() }} type="radio" value="own" />
              <strong>My own answer</strong>
            </label> : <strong aria-hidden="true">In your own words</strong>}
            {box(own ? 'My own answer' : 'In your own words')}
            {own && !entry.own && entry.text.trim() && <small>Kept, but not sent while another answer is chosen.</small>}
          </div>
        </div>
      </>}
    </fieldset>
  )
}
