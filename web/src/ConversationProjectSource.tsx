import { useEffect, useId, useRef, useState, type KeyboardEvent } from 'react'
import { api, failureText } from './appApi.ts'
import type { Agent, Conversation } from './appTypes.ts'
import { codingPaths, decodeProjectSources, MAX_PROJECT_NAME_LENGTH, workspaceFilePath, type ProjectDraft, type ProjectSource, type ProjectSources } from './codingApi.ts'
import type { Loadable } from './codingHooks.ts'
import { useFocusAfter } from './focusRestore.ts'
import { conversationPagePath } from './conversationDirectory.ts'
import { decodeConversationPage } from './workspaceContracts.ts'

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

const readChats = async (agentId: string, before: string | null, signal: AbortSignal) =>
  decodeConversationPage(await api<unknown>(conversationPagePath({ agentId, before, limit: 100 }), { signal }), agentId)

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
  // The agent's chats come in pages, the newest activity first: a chat that becomes a project is usually a recent one.
  const [older, setOlder] = useState<{ cursor: string; loading: boolean; error: string | null } | null>(null)
  const listRead = useRef<AbortSignal | null>(null)
  const [roots, setRoots] = useState<RootChoices>({})
  const [added, setAdded] = useState<string[]>([])
  const [typed, setTyped] = useState('')
  const [typedError, setTypedError] = useState<string | null>(null)
  const [listAttempt, setListAttempt] = useState(0)
  const [sourcesAttempt, setSourcesAttempt] = useState(0)
  const errorId = useId()
  // Reading again removes the button that asked for it: focus then goes to the last choice above it that can be made.
  const selects = useRef<HTMLDivElement>(null)
  const focusAfterRead = useFocusAfter(conversations.status === 'loading' || sources?.status === 'loading')
  const readAgain = (read: (next: (attempt: number) => number) => void) => {
    focusAfterRead(() => [...selects.current?.querySelectorAll<HTMLElement>('select:enabled') ?? []].at(-1))
    read(attempt => attempt + 1)
  }
  const { conversationAgentId: agentId, conversationId } = draft

  useEffect(() => {
    if (!agentId) return
    const abort = new AbortController()
    listRead.current = abort.signal
    setConversations({ status: 'loading' })
    setOlder(null)
    readChats(agentId, null, abort.signal).then(page => {
      if (abort.signal.aborted) return
      setConversations({ status: 'loaded', value: page.conversations })
      if (page.nextCursor !== null) setOlder({ cursor: page.nextCursor, loading: false, error: null })
    }).catch(failure => {
      if (!abort.signal.aborted) setConversations({ status: 'failed', error: failureText(failure, 'The conversations could not be read.') })
    })
    return () => abort.abort()
  }, [agentId, listAttempt])
  const readOlder = () => {
    const signal = listRead.current
    if (!older || older.loading || !signal) return
    setOlder({ ...older, loading: true, error: null })
    readChats(agentId, older.cursor, signal).then(page => {
      if (signal.aborted) return
      // One that moved up between the pages is already listed.
      setConversations(current => current.status !== 'loaded' ? current : { status: 'loaded',
        value: [...current.value, ...page.conversations.filter(item => !current.value.some(listed => listed.id === item.id))] })
      setOlder(page.nextCursor === null ? null : { cursor: page.nextCursor, loading: false, error: null })
    }).catch(failure => {
      if (!signal.aborted) setOlder({ ...older, loading: false, error: failureText(failure, 'Older conversations could not be read.') })
    })
  }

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
  }, [conversationId, sourcesAttempt])

  const projectName = (id: string) =>
    (conversations.status === 'loaded' && conversations.value.find(item => item.id === id)?.title || '').slice(0, MAX_PROJECT_NAME_LENGTH)
  // Another conversation, or none ('') of another agent. The project is named after it, until the user types a name.
  const choose = (id: string, agent: Partial<ProjectDraft> = {}) => set({ ...agent, conversationId: id, conversationPaths: [], conversationRoot: null,
    ...(draft.name === '' || draft.name === projectName(conversationId) ? { name: projectName(id) } : {}) })
  const files = sources?.status === 'loaded' ? sources.value : null
  // A path the user typed is listed with the proposed ones, where it is seen, also when it is one of the others.
  const suggested = files?.entries.filter(entry => entry.suggested) ?? []
  const others = files?.entries.filter(entry => !entry.suggested && !added.includes(entry.path)) ?? []
  const choosePaths = (paths: string[], choices = roots) => { if (files) set(chosen(paths, files, choices)) }
  const toggle = (path: string, on: boolean) =>
    choosePaths(on ? [...draft.conversationPaths, path] : draft.conversationPaths.filter(item => item !== path))
  const add = () => {
    try {
      const path = workspaceFilePath(typed)
      if (path === '') { setTypedError('Enter a file or folder of the workspace.'); return }
      if (!suggested.some(entry => entry.path === path) && !added.includes(path)) setAdded([...added, path])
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
  const only = files && rootCandidate(draft.conversationPaths, files)?.path
  const chooseRoot = (path: string, on: boolean) => {
    const choices = { ...roots, [path]: on }
    setRoots(choices)
    choosePaths(draft.conversationPaths, choices)
  }

  return <>
    <div className="dialog-grid" ref={selects}>
      <label>Agent
        <select onChange={event => choose('', { conversationAgentId: event.target.value, defaultAgentId: event.target.value })} required value={agentId}>
          {!agents.some(agent => agent.id === agentId) && <option value="">Choose an agent</option>}
          {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
        </select></label>
      <label>Conversation
        <select disabled={conversations.status !== 'loaded'} onChange={event => choose(event.target.value)} required value={conversationId}>
          <option value="">{conversations.status === 'loading' ? 'Loading…' : conversations.status === 'loaded' && conversations.value.length === 0
            ? 'This agent has no chats' : 'Choose a conversation'}</option>
          {conversations.status === 'loaded' && conversations.value.map(item => <option key={item.id} value={item.id}>{item.title}</option>)}
        </select></label>
      {older && <small className="dialog-grid-wide">The newest chats are listed. <button className="link-button" onClick={readOlder} type="button">
        {older.loading ? 'Loading older conversations…' : 'Show older conversations'}</button>{older.error && <span role="alert"> {older.error}</span>}</small>}
      <small className="dialog-grid-wide">The conversation moves here with its messages and attachments and leaves the agent’s chats. The agent’s
        other conversations and its workspace stay as they are.</small>
    </div>
    {([[conversations, setListAttempt], [sources, setSourcesAttempt]] as const).map(([state, read], index) => state?.status === 'failed'
      && <p className="error" key={index} role="alert">{state.error}{' '}
        <button className="link-button" onClick={() => readAgain(read)} type="button">Try again</button></p>)}
    {sources?.status === 'loading' && <p className="muted" role="status">Looking for the files this conversation worked on…</p>}
    {files?.refusal && <p className="coding-notice warning compact" role="alert">{files.refusal}{' '}
      <button className="link-button" onClick={() => readAgain(setSourcesAttempt)} type="button">Check again</button></p>}
    {files && !files.refusal && <fieldset className="choice-group workspace-files">
      <legend>Files to copy into the project</legend>
      {suggested.length + added.length > 0
        ? <ul>{suggested.map(entry => row(entry.path, entry.kind, sourceReason(entry)))}{added.map(path =>
          row(path, files.entries.find(entry => entry.path === path)?.kind ?? null, 'Added by you'))}</ul>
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
