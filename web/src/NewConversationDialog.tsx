import { useId, useState, type FormEvent } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import type { Agent } from './appTypes.ts'
import { Icon } from './icons.tsx'
import { keepingFocus } from './focusRestore.ts'
import { useDialogDraft } from './useDialogDraft.ts'

/**
 * New conversation: which agent it is with, and a title for someone who wants one. The agent used last is chosen and
 * focused, so Enter starts the chat. With a single agent Chat creates the conversation without asking.
 */
export function NewConversationDialog({ agents, initialAgentId, lastAgentId, create, close }: {
  agents: readonly Agent[]
  initialAgentId: string
  /** The agent used last, which the list marks. */
  lastAgentId: string | null
  /** Null once the conversation exists, else why there is none. */
  create: (agentId: string, title: string) => Promise<string | null>
  close: () => void
}) {
  const [agentId, setAgentId] = useState(initialAgentId)
  const [title, setTitle] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const { leave, dialog } = useDialogDraft(() => title.trim() !== '')
  const formId = useId()
  const hasAgent = agents.some((agent) => agent.id === agentId)
  async function submit(event: FormEvent) {
    event.preventDefault()
    if (busy || !hasAgent) return
    setBusy(true)
    setError(null)
    const refusal = await create(agentId, title)
    setBusy(false)
    if (refusal === null) close()
    else setError(refusal)
  }
  return <><Dialog busy={busy} onClose={() => leave(close)} size="small" title="New conversation"
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" disabled={busy || !hasAgent} form={formId} type="submit">{busy ? 'Starting…' : 'Start chat'}</button>
    </>}>
    <form className="dialog-form" id={formId} onSubmit={(event) => void keepingFocus(submit, { preventScroll: true })(event)}>
      <fieldset className="choice-group agent-choices" disabled={busy}>
        <legend>Agent</legend>
        {agents.map((agent) => <label className="choice-card" key={agent.id}>
          <input checked={agent.id === agentId} data-autofocus={agent.id === initialAgentId || undefined} name="agent" onChange={() => setAgentId(agent.id)} type="radio" value={agent.id} />
          <Icon name="agent" />
          <strong>{agent.name}</strong>
          {agent.id === lastAgentId && <small>last used</small>}
        </label>)}
      </fieldset>
      <label>Title (optional)
        <input disabled={busy} maxLength={200} onChange={(event) => setTitle(event.target.value)} placeholder="Uses your first message" value={title} /></label>
      {error && <p className="error" role="alert">{error}</p>}
    </form>
  </Dialog>{dialog}</>
}
