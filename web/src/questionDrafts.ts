import type { ScopedStorage } from './accountStorage.ts'
import { EMPTY_ENTRY, type QuestionEntry } from './askUser.ts'
import type { UserQuestion } from './appTypes.ts'
import { COMPOSER_MAX_LENGTH } from './appState.ts'
import { isRecord } from './jsonValues.ts'

// What has been entered into open questions and not sent, per ask_user call. Kept like the message drafts
// (composerSession.ts): in the tab's session storage under the account, so it survives a reload, an update of the page
// and a look at another conversation, and leaves with the tab or the sign-in.

/** `step`: the question shown, or the number of questions for the overview before sending. */
export type QuestionDraft = { step: number; entries: QuestionEntry[] }

const KEY = 'harness.question-drafts.v1'
/** Calls kept at most: a question answered in another tab leaves its draft behind here. */
const MAX_CALLS = 40

type Stored = Record<string, unknown>

function readAll(storage: ScopedStorage): Stored {
  try {
    const value: unknown = JSON.parse(storage.getItem(KEY) ?? '{}')
    return isRecord(value) ? value : {}
  } catch { return {} }
}

function writeAll(storage: ScopedStorage, drafts: Stored): void {
  // Blocked or full storage: the open page still has what was entered.
  try { storage.setItem(KEY, JSON.stringify(drafts)) } catch { /* Not kept. */ }
}

/** The call's draft, limited to what its questions still allow. */
export function readQuestionDraft(storage: ScopedStorage, executionId: string, questions: readonly UserQuestion[]): QuestionDraft {
  const all = readAll(storage)
  const found = Object.hasOwn(all, executionId) ? all[executionId] : null
  const stored = isRecord(found) ? found : {}
  const rows: unknown[] = Array.isArray(stored.entries) ? stored.entries : []
  const entries = questions.map((question, index): QuestionEntry => {
    const row = rows[index]
    if (!isRecord(row)) return EMPTY_ENTRY
    const kept: unknown[] = Array.isArray(row.choices) ? row.choices : []
    const choices = question.choices.filter((choice) => kept.includes(choice.id)).map((choice) => choice.id)
    return { choices: question.allowMultiple ? choices : choices.slice(0, 1),
      text: typeof row.text === 'string' ? row.text.slice(0, COMPOSER_MAX_LENGTH) : '', own: row.own === true }
  })
  const step = questions.length > 1 && typeof stored.step === 'number' && Number.isInteger(stored.step)
    && stored.step >= 0 && stored.step <= questions.length ? stored.step : 0
  return { step, entries }
}

export function writeQuestionDraft(storage: ScopedStorage, executionId: string, draft: QuestionDraft): void {
  const { [executionId]: _previous, ...others } = readAll(storage)
  // The newest is last; the oldest are let go.
  writeAll(storage, Object.fromEntries([...Object.entries(others).slice(1 - MAX_CALLS), [executionId, draft]]))
}

export function removeQuestionDraft(storage: ScopedStorage, executionId: string): void {
  const all = readAll(storage)
  if (!Object.hasOwn(all, executionId)) return
  const { [executionId]: _removed, ...others } = all
  writeAll(storage, others)
}
