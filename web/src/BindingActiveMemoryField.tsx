// The binding editor's Active memory controls (docs/design/active-memory.md section 2). A binding whose memory_search tool is
// switched off, or a multi-user binding that does not allow memory lookups, cannot have active memory: both controls are
// greyed out and shown as Off.
import { useId } from 'react'
import { bindingActiveMemoryAvailability, type BindingSummarize } from './activeMemory.ts'

export function BindingActiveMemoryField({ multiUser, allowMemoryLookups, disabledTools, activeMemory, summarize, onChange, disabled = false }: {
  multiUser: boolean
  allowMemoryLookups: boolean
  disabledTools: readonly string[]
  activeMemory: boolean
  summarize: BindingSummarize
  onChange: (value: { activeMemory: boolean; activeMemorySummarize: BindingSummarize }) => void
  disabled?: boolean
}) {
  const id = useId()
  const availability = bindingActiveMemoryAvailability({ multiUser, allowMemoryLookups, disabledTools })
  const unavailable = !availability.available
  return <fieldset aria-describedby={`${id}-help`} className="channel-binding-active-memory" disabled={disabled}>
    <legend>Active memory</legend>
    <small id={`${id}-help`}>Adds a short hidden note from the agent’s memory to a message when something relevant is found. Off by default.</small>
    {unavailable && <p className="muted" id={`${id}-reason`}>{availability.reason}</p>}
    <label><span>Active memory</span><select aria-describedby={unavailable ? `${id}-reason` : undefined} aria-label="Active memory" disabled={unavailable}
      value={unavailable || !activeMemory ? 'off' : 'on'}
      onChange={(event) => onChange({ activeMemory: event.target.value === 'on', activeMemorySummarize: summarize })}>
      <option value="off">Off</option>
      <option value="on">On</option>
    </select></label>
    <label><span>Summarize with model</span><select aria-describedby={unavailable ? `${id}-reason` : undefined} aria-label="Summarize with model" disabled={unavailable}
      value={unavailable ? 'off' : summarize}
      onChange={(event) => onChange({ activeMemory, activeMemorySummarize: event.target.value as BindingSummarize })}>
      <option value="agent">Use agent’s setting</option>
      <option value="on">On</option>
      <option value="off">Off</option>
    </select></label>
  </fieldset>
}
