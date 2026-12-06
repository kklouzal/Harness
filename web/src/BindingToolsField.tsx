// The binding editor's Tools section (docs/design/ssh-implementation.md section 7): every built-in tool, on unless an
// Administrator switched it off for this binding.
import { useId } from 'react'
import { bindingDisabledTools, groupBindingTools, type BindingTool } from './channelManagement.ts'

export function BindingToolsField({ tools, error, retry, disabled, onChange, help, readOnly = false }: {
  /** Null until the catalog loads, or when it could not be read (`error`). */
  tools: BindingTool[] | null
  error: string | null
  retry: () => void
  /** The switched-off tool names. */
  disabled: readonly string[]
  onChange: (disabled: string[]) => void
  help?: string
  readOnly?: boolean
}) {
  const id = useId()
  const set = (names: readonly string[], on: boolean) => {
    const next = new Set(disabled)
    for (const name of names) if (on) next.delete(name); else next.add(name)
    onChange(tools ? bindingDisabledTools([...next], tools) : [...next])
  }
  return <fieldset aria-describedby={`${id}-help`} className="channel-binding-tools" disabled={readOnly}>
    <legend>Tools</legend>
    <small id={`${id}-help`}>{help ?? 'Switch off tools this channel’s agent should not have. They are left out of its tool list and refused if it tries them anyway. MCP tools are not listed here: the conversation’s MCP selection controls them.'}</small>
    {error && <div className="error" role="alert"><span>The tool list could not be read: {error} Saving keeps this binding’s current tools.</span><button onClick={retry} type="button">Retry</button></div>}
    {!tools && !error && <p className="muted" role="status">Loading tools…</p>}
    {tools && <>
      <p className="muted channel-binding-tools-count" role="status">{tools.length - bindingDisabledTools(disabled, tools).length} of {tools.length} tools on</p>
      {groupBindingTools(tools).map(({ group, tools: members }) => {
        const names = members.map((tool) => tool.name)
        const off = names.filter((name) => disabled.includes(name)).length
        return <fieldset className="channel-binding-tool-group" key={group}>
          <legend>{group}</legend>
          <div className="channel-binding-tool-group-actions">
            <button aria-label={`Switch on all ${group} tools`} disabled={off === 0} onClick={() => set(names, true)} type="button">All on</button>
            <button aria-label={`Switch off all ${group} tools`} disabled={off === names.length} onClick={() => set(names, false)} type="button">All off</button>
          </div>
          {members.map((tool) => <label className="checkbox-label" key={tool.name}>
            <input checked={!disabled.includes(tool.name)} onChange={(event) => set([tool.name], event.target.checked)} type="checkbox" />
            <span>{tool.label}<small><code>{tool.name}</code></small></span>
          </label>)}
        </fieldset>
      })}
    </>}
  </fieldset>
}
