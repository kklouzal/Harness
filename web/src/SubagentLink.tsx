// "Open subagent" on a parent transcript row (a subagent control or a report): resolves the children the row refers to
// when chosen (GET /api/conversations/{id}/subagents) and shows the one, or lets the user pick among several.
import { useEffect, useRef, useState } from 'react'
import { subagentStatusLabel, type Subagent } from './subagents.ts'

export type SubagentLinks = {
  resolve: (selector: { toolExecutionId: string } | { subagentIds: string[] }) => Promise<Subagent[]>
  open: (subagent: Subagent) => void
  /** Shows the team's board and messages; null while the team list (which has that tab) is on the page. Once every member
   * has retired the list is gone, and these links are the way back to what the team wrote. */
  showTeam: (() => void) | null
}

type LinkState =
  | { kind: 'idle' }
  | { kind: 'loading' }
  | { kind: 'choices'; items: Subagent[] }
  | { kind: 'empty' }
  | { kind: 'failed'; message: string }

export function SubagentLink({ label, links, selector }: {
  label: string
  links: SubagentLinks
  selector: { toolExecutionId: string } | { subagentIds: string[] }
}) {
  const [state, setState] = useState<LinkState>({ kind: 'idle' })
  const choices = useRef<HTMLUListElement>(null)
  const mounted = useRef(true)
  // Set on every mount: StrictMode mounts, unmounts and mounts again.
  useEffect(() => { mounted.current = true; return () => { mounted.current = false } }, [])
  useEffect(() => {
    if (state.kind === 'choices') choices.current?.querySelector('button')?.focus()
  }, [state.kind])
  const resolve = () => {
    setState({ kind: 'loading' })
    links.resolve(selector).then((items) => {
      if (!mounted.current) return
      if (items.length === 1) { setState({ kind: 'idle' }); links.open(items[0]!); return }
      setState(items.length === 0 ? { kind: 'empty' } : { kind: 'choices', items })
    }).catch((reason: unknown) => {
      if (mounted.current) setState({ kind: 'failed', message: reason instanceof Error ? reason.message : 'The subagent could not be found.' })
    })
  }
  return (
    <div className="subagent-link">
      {state.kind !== 'choices' && <button className="secondary-button" disabled={state.kind === 'loading'} onClick={resolve} type="button">
        {state.kind === 'loading' ? 'Opening…' : label}</button>}
      {state.kind !== 'choices' && links.showTeam && <button className="secondary-button" onClick={links.showTeam} type="button">Team messages</button>}
      {state.kind === 'choices' && <ul aria-label={label} ref={choices}>
        {state.items.map(item => <li key={item.id}>
          <button className="secondary-button" onClick={() => links.open(item)} type="button">
            <span className="subagent-handle">{item.handle}</span>{item.title} <span className={`subagent-status ${item.status}`}>{subagentStatusLabel(item.status)}</span>
          </button>
        </li>)}
      </ul>}
      {state.kind === 'empty' && <span role="status">No subagent is linked here; it may belong to a rewound turn.</span>}
      {state.kind === 'failed' && <span role="alert">{state.message}</span>}
    </div>
  )
}
