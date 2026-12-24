import { useEffect, useId, useState, type KeyboardEvent } from 'react'
import { api, failureText } from './appApi.ts'
import type { Agent, Conversation } from './appTypes.ts'
import { codingPaths, decodeProjectSources, workspaceFilePath, type ProjectDraft, type ProjectSource, type ProjectSources } from './codingApi.ts'
import type { Loadable } from './codingHooks.ts'
import { decodeConversations } from './workspaceContracts.ts'

/** What the conversation did with it, as the reason to take it or leave it. */
function sourceReason({ changedFiles, mentioned, otherConversations }: ProjectSource): string {
  const others = otherConversations === 1 ? 'another conversation' : `${otherConversations} other conversations`
  return [
    changedFiles > 0 ? `${changedFiles.toLocaleString()} ${changedFiles === 1 ? 'file' : 'files'} changed here` : mentioned ? 'Used by its commands' : '',
    otherConversations > 0 ? changedFiles > 0 || mentioned ? `also changed by ${others}` : `Changed by ${others}` : '',
  ].filter(Boolean).join(' · ')
}

/** Whether a path became the project's root by the user's choice; without one a listed folder does. */
type RootChoices = Record<string, boolean>

/** The only chosen entry, which may become the project's root unless it is a file. A typed path may be either: the server knows. */
function rootCandidate(paths: string[], sources: ProjectSources): { path: string; listed: boolean } | null {
  if (paths.length !== 1) return null
  const listed = sources.entries.find(entry => entry.path === paths[0])
  return listed?.kind === 'file' ? null : { path: paths[0]!, listed: listed !== undefined }
}

function chosen(paths: string[], sources: ProjectSources, roots: RootChoices): Pick<ProjectDraft, 'conversationPaths' | 'conversationRoot'> {
  const only = rootCandidate(paths, sources)
  return { conversationPaths: paths, conversationRoot: only && (roots[only.path] ?? only.listed) ? only.path : null }
}

/**
 * The fields of "One conversation of a chat agent": the chat, and which files of its agent's workspace come with it. The
 * agent's chats share that workspace, so Harness proposes the files this one worked on and the user decides.
 */
export function ConversationProjectSource({ agents, draft, set, sources, setSources }: {
  agents: readonly Agent[]
  draft: ProjectDraft
  set: (change: Partial<ProjectDraft>) => void
  /** The chosen conversation's files; null until one is chosen. */
  sources: Loadable<ProjectSources> | null
  setSources: (sources: Loadable<ProjectSources> | null) => void
}) {
  const [conversations, setConversations] = useState<Loadable<Conversation[]>>({ status: 'loading' })
  const [roots, setRoots] = useState<RootChoices>({})
  const [added, setAdded] = useState<string[]>([])
  const [typed, setTyped] = useState('')
  const [typedError, setTypedError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)
  const errorId = useId()
  const { conversationAgentId: agentId, conversationId } = draft

  useEffect(() => {
    if (!agentId) return
    const abort = new AbortController()
    setConversations({ status: 'loading' })
    api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/conversations`, { signal: abort.signal }).then(value => {
      // The newest first: a chat that became a project is one the user was just working in.
      const chats = decodeConversations(value, agentId).filter(item => item.projectId === null && item.parentConversationId === null)
        .sort((left, right) => (right.lastActivityAt ?? '').localeCompare(left.lastActivityAt ?? ''))
      if (!abort.signal.aborted) setConversations({ status: 'loaded', value: chats })
    }).catch(failure => {
      if (!abort.signal.aborted) setConversations({ status: 'failed', error: failureText(failure, 'The conversations could not be read.') })
    })
    return () => abort.abort()
  }, [agentId, attempt])

  useEffect(() => {
    if (!conversationId) { setSources(null); return }
    const abort = new AbortController()
    setSources({ status: 'loading' })
    setAdded([])
    api<unknown>(codingPaths.projectSources(conversationId), { signal: abort.signal }).then(value => {
      const read = decodeProjectSources(value, conversationId)
      if (abort.signal.aborted) return
      setSources({ status: 'loaded', value: read })
      setRoots({})
      set(chosen(read.entries.filter(entry => entry.suggested).map(entry => entry.path), read, {}))
    }).catch(failure => {
      if (!abort.signal.aborted) setSources({ status: 'failed', error: failureText(failure, 'The agent’s files could not be read.') })
    })
    return () => abort.abort()
    // One read per chosen conversation; `set` and `setSources` are the dialog's state setters.
  }, [conversationId, attempt])

  const chooseAgent = (id: string) =>
    set({ conversationAgentId: id, conversationId: '', conversationPaths: [], conversationRoot: null, defaultAgentId: id })
  const chooseConversation = (id: string) => {
    const previous = conversations.status === 'loaded' ? conversations.value.find(item => item.id === conversationId)?.title : undefined
    const title = conversations.status === 'loaded' ? conversations.value.find(item => item.id === id)?.title ?? '' : ''
    set({ conversationId: id, conversationPaths: [], conversationRoot: null,
      // Named after the conversation, until the user types a name of their own.
      ...(draft.name === '' || draft.name === previous?.slice(0, 100) ? { name: title.slice(0, 100) } : {}) })
  }
  const files = sources?.status === 'loaded' ? sources.value : null
  const choose = (paths: string[], choices = roots) => { if (files) set(chosen(paths, files, choices)) }
  const toggle = (path: string, on: boolean) =>
    choose(on ? [...draft.conversationPaths, path] : draft.conversationPaths.filter(item => item !== path))
  const add = () => {
    try {
      const path = workspaceFilePath(typed)
      if (path === '') { setTypedError('Enter a file or folder of the workspace.'); return }
      if (!files?.entries.some(entry => entry.path === path) && !added.includes(path)) setAdded([...added, path])
      if (!draft.conversationPaths.includes(path)) toggle(path, true)
      setTyped('')
      setTypedError(null)
    } catch (failure) { setTypedError(failureText(failure, 'Check the path.')) }
  }
  const row = (path: string, kind: ProjectSource['kind'] | null, reason: string) =>
    <li key={path}><label className="checkbox-label">
      <input checked={draft.conversationPaths.includes(path)} onChange={event => toggle(path, event.target.checked)} type="checkbox" />
      <span><code>{path}{kind === 'directory' && '/'}</code>{reason && <small>{reason}</small>}</span>
    </label></li>
  const suggested = files?.entries.filter(entry => entry.suggested) ?? []
  const others = files?.entries.filter(entry => !entry.suggested) ?? []
  const only = files && rootCandidate(draft.conversationPaths, files)?.path
  const chooseRoot = (path: string, on: boolean) => {
    const choices = { ...roots, [path]: on }
    setRoots(choices)
    choose(draft.conversationPaths, choices)
  }

  return <>
    <div className="dialog-grid">
      <label>Agent
        <select onChange={event => chooseAgent(event.target.value)} required value={agentId}>
          {!agents.some(agent => agent.id === agentId) && <option value="">Choose an agent</option>}
          {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
        </select></label>
      <label>Conversation
        <select disabled={conversations.status !== 'loaded'} onChange={event => chooseConversation(event.target.value)} required value={conversationId}>
          <option value="">{conversations.status === 'loading' ? 'Loading…' : conversations.status === 'loaded' && conversations.value.length === 0
            ? 'This agent has no chats' : 'Choose a conversation'}</option>
          {conversations.status === 'loaded' && conversations.value.map(item => <option key={item.id} value={item.id}>{item.title}</option>)}
        </select></label>
      <small className="dialog-grid-wide">The conversation moves here with its messages and attachments and leaves the agent’s chats. The agent’s
        other conversations and its workspace stay as they are.</small>
    </div>
    {[conversations, sources].map((state, index) => state?.status === 'failed' && <p className="error" key={index} role="alert">{state.error}{' '}
      <button className="link-button" onClick={() => setAttempt(attempt + 1)} type="button">Try again</button></p>)}
    {sources?.status === 'loading' && <p className="muted" role="status">Looking for the files this conversation worked on…</p>}
    {files?.refusal && <p className="coding-notice warning compact" role="alert">{files.refusal}{' '}
      <button className="link-button" onClick={() => setAttempt(attempt + 1)} type="button">Check again</button></p>}
    {files && !files.refusal && <fieldset className="choice-group workspace-files">
      <legend>Files to copy into the project</legend>
      {suggested.length + added.length > 0
        ? <ul>{suggested.map(entry => row(entry.path, entry.kind, sourceReason(entry)))}{added.map(path => row(path, null, 'Added by you'))}</ul>
        : <p className="muted">{files.entries.length === 0 ? 'The agent’s workspace has no project files.'
          : 'Harness found no files that belong to this conversation. Choose them below, or start with an empty project.'}</p>}
      {others.length > 0 && <details className="dialog-more">
        <summary>Other files in the workspace ({others.length}{files.truncated && '+'})</summary>
        <ul>{others.map(entry => row(entry.path, entry.kind, sourceReason(entry)))}</ul>
      </details>}
      <div className="workspace-file-add">
        <input aria-describedby={typedError ? errorId : undefined} aria-invalid={typedError !== null} aria-label="Another file or folder"
          onChange={event => { setTyped(event.target.value); setTypedError(null) }}
          onKeyDown={(event: KeyboardEvent) => { if (event.key === 'Enter') { event.preventDefault(); add() } }}
          placeholder="Another path, such as projects/site" spellCheck={false} value={typed} />
        <button className="secondary-button" onClick={add} type="button">Add</button>
      </div>
      {typedError && <p className="error" id={errorId} role="alert">{typedError}</p>}
      {only && <label className="checkbox-label dialog-checkbox">
        <input checked={draft.conversationRoot === only} onChange={event => chooseRoot(only, event.target.checked)} type="checkbox" />
        <span><strong>Make <code>{only}/</code> the project’s root folder</strong>
          <small>Off: the project contains <code>{only}</code> at that path, as the workspace does.</small></span>
      </label>}
      <small>Runtime, dependency and cache folders are never copied. Files your <code>.gitignore</code> ignores and files over 5 MiB are not part of the
        first commit.</small>
    </fieldset>}
  </>
}
