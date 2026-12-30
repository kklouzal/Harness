import { useLayoutEffect, useRef, useState, type SelectHTMLAttributes } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { rememberFocus } from './focusRestore.ts'
import { Icon } from './icons.tsx'
import { subagentNumberFromOption, subagentNumberOptions } from './subagentNumber.ts'

/** A choice of how many subagents may be at work at the same time. With `agentNumber` null follows the agent. */
export function SubagentNumberSelect({ agentNumber, value, onChange, ...select }: {
  agentNumber?: number
  value: number | null
  onChange: (value: number | null) => void
} & Omit<SelectHTMLAttributes<HTMLSelectElement>, 'value' | 'onChange'>) {
  return <select {...select} onChange={(event) => onChange(subagentNumberFromOption(event.target.value))} value={value ?? ''}>
    {subagentNumberOptions(agentNumber).map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
  </select>
}

type Observed = { conversationId: string; number: number | null }

/** The shown conversation's own number: read with its live state, changed here, also while a turn runs. */
export function useConversationSubagentNumber(conversationId: string | null) {
  const [observed, observe] = useState<Observed | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const generation = useRef(0)
  useLayoutEffect(() => {
    // A save of the conversation shown before says nothing about this one.
    generation.current += 1
    setSaving(false)
    setError(null)
  }, [conversationId])

  async function choose(number: number | null) {
    if (!conversationId || saving) return
    const isCurrent = latestRequestGuard(generation)
    const restoreFocus = rememberFocus()
    setSaving(true)
    setError(null)
    try {
      await api(`/api/conversations/${encodeURIComponent(conversationId)}/subagent-number`, jsonRequest({ number }, 'PUT'))
      if (isCurrent()) observe({ conversationId, number })
    } catch (failure) {
      if (isCurrent()) setError(failureText(failure, 'The number of subagents could not be changed.'))
    } finally {
      if (isCurrent()) {
        setSaving(false)
        restoreFocus()
      }
    }
  }
  return { number: observed?.conversationId === conversationId ? observed.number : undefined, observe, saving, error, choose: (number: number | null) => void choose(number) }
}

/** The header's Subagents field, beside Provider, Model and Thinking. Unlike those it can change while a turn runs. */
export function ConversationSubagentsField({ state, agentNumber }: { state: ReturnType<typeof useConversationSubagentNumber>; agentNumber: number }) {
  return <label className="conversation-selection-field" htmlFor="conversation-subagents"
    title="How many subagents may work at the same time in this conversation. The first choice follows the agent’s own setting. The agent reads a change with your next message; subagents already at work go on.">
    <Icon name="agent" /><span>Subagents</span>
    <SubagentNumberSelect agentNumber={agentNumber} aria-describedby={state.error ? 'conversation-subagents-error' : undefined}
      disabled={state.number === undefined || state.saving} id="conversation-subagents" onChange={state.choose} value={state.number ?? null} />
  </label>
}
