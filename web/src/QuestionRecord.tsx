import type { QuestionTool } from './askUser.ts'
import { formatDateTime } from './dateTime.ts'

export function questionHeading(count: number, agentName: string | null): string {
  if (count === 1) return agentName ? `Question from ${agentName}` : 'Assistant question'
  return agentName ? `${count} questions from ${agentName}` : `${count} assistant questions`
}

/** Where a call was asked in the transcript: while it is open its questions are answered below, afterwards they are listed. */
export function QuestionRecord({ tool, open, agentName, contextLabel, timestamp }: {
  tool: QuestionTool
  open: boolean
  agentName: string | null
  contextLabel?: string | null | undefined
  timestamp?: string | undefined
}) {
  const { questions } = tool
  const heading = questionHeading(questions.length, agentName)
  const list = <ol className="ask-user-record">{questions.map((question) => <li key={question.id}>
    <p className="ask-user-prompt">{question.prompt}</p>
    {question.choices.length > 0 && <ul>{question.choices.map((choice) => <li key={choice.id}>{choice.label}{choice.description && <small> — {choice.description}</small>}</li>)}</ul>}
  </li>)}</ol>
  return (
    <article aria-label={heading} className="ask-user-card" data-open={open || undefined}>
      <div className="ask-user-header">
        <strong>{heading}</strong>
        <span>
          {open ? 'Waiting for your answer below' : 'Closed'}
          {contextLabel && <> · {contextLabel}</>}
          {timestamp && <> · <time dateTime={timestamp}>{formatDateTime(timestamp)}</time></>}
        </span>
      </div>
      {!open && (questions.length === 1 ? list : <details><summary>Show the questions</summary>{list}</details>)}
    </article>
  )
}
