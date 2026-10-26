import { isRecord } from './jsonValues.ts'
export type AssistantDelta = {
  conversationId: string
  runId: string
  sequence: number
  text: string | null
  reset: boolean
  complete: boolean
  reasoning?: boolean
}

export type PartialAssistant = {
  runId: string
  sequence: number
  content: string
  suppressed: boolean
}

type DurableAssistantMessage = { role: 'user' | 'assistant'; runId: string | null }
type AssistantRunState = {
  id: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
}


export function isAssistantDelta(
  value: unknown,
  conversationId: string,
): value is AssistantDelta {
  if (!isRecord(value) || value.conversationId !== conversationId ||
      typeof value.runId !== 'string' || value.runId.length === 0 ||
      typeof value.sequence !== 'number' || !Number.isSafeInteger(value.sequence) ||
      value.sequence < 0 ||
      (value.text !== null && typeof value.text !== 'string') ||
      typeof value.reset !== 'boolean' || typeof value.complete !== 'boolean' ||
      (value.reasoning !== undefined && typeof value.reasoning !== 'boolean')) return false
  // A completion is always a reset. It normally carries no text; a subscriber whose queue
  // overflowed receives the completion with the full retained snapshot as its text.
  return !value.complete || value.reset
}

export function reconcilePartialAssistant(
  partial: PartialAssistant | null,
  messages: readonly DurableAssistantMessage[],
  runs: readonly AssistantRunState[],
): PartialAssistant | null {
  if (!partial) return null
  const run = runs.find((candidate) => candidate.id === partial.runId)
  if (run?.status === 'failed' || run?.status === 'cancelled') return null
  if (run?.status !== 'succeeded') return partial
  return messages.some((message) =>
    message.role === 'assistant' && message.runId === partial.runId
  ) ? null : partial
}

/** The in-progress text a live tail shows: the reconciled partial unless it is suppressed or blank; else null. */
export function visiblePartialText(
  partial: PartialAssistant | null,
  messages: readonly DurableAssistantMessage[],
  runs: readonly AssistantRunState[],
): string | null {
  const visible = reconcilePartialAssistant(partial, messages, runs)
  return visible && !visible.suppressed && visible.content.trim().length > 0 ? visible.content : null
}

export function retainPartialAssistantForRun(
  partial: PartialAssistant | null,
  runId: string,
): PartialAssistant | null {
  return partial?.runId === runId ? partial : null
}

export function applyAssistantDelta(
  current: PartialAssistant | null,
  delta: AssistantDelta,
  forceReset = false,
): PartialAssistant | null {
  if (forceReset || delta.reset) {
    if (typeof delta.text === 'string') {
      return {
        runId: delta.runId,
        sequence: delta.sequence,
        content: delta.text,
        suppressed: false,
      }
    }
    if (delta.complete) {
      if (!current || current.runId !== delta.runId) return null
      if (current.suppressed) return current
      if (delta.sequence !== current.sequence + 1) {
        return { runId: delta.runId, sequence: delta.sequence, content: '', suppressed: true }
      }
      return current
    }
    return {
      runId: delta.runId,
      sequence: delta.sequence,
      content: '',
      suppressed: delta.sequence !== 0,
    }
  }

  if (typeof delta.text !== 'string') return null
  if (!current || current.runId !== delta.runId) {
    return { runId: delta.runId, sequence: delta.sequence, content: '', suppressed: true }
  }
  if (delta.sequence <= current.sequence || current.suppressed) return current
  if (delta.sequence !== current.sequence + 1) {
    return { runId: delta.runId, sequence: delta.sequence, content: '', suppressed: true }
  }
  return {
    ...current,
    sequence: delta.sequence,
    content: current.content + delta.text,
  }
}
