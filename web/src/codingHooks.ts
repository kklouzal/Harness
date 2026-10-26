import { useCallback, useEffect, useMemo, useReducer, useRef, useState } from 'react'
import { ApiError, api, jsonRequest } from './appApi.ts'
import {
  codingPaths, decodeCodingConversations, decodeCodingState, decodeModeResult, decodeProjects, decodePullRequestOpened,
  decodePullRequestRead, decodeRedoOutcome, decodeRewindOutcome, decodeUpstream, runningJobsRefusal,
  type CodingCheckpoint, type CodingConversation, type CodingMode, type CodingProject, type CodingSnapshot, type CodingState,
  type PullRequest, type RewindScope, type UpstreamView,
} from './codingApi.ts'
import { createContentLoader, type ContentLoader } from './contentLoader.ts'
import { effectiveMode, modeSwitchReducer, reconcilePendingRewind, type PendingRewind } from './codingModel.ts'
import { pollWhileVisible } from './visiblePolling.ts'

const isAbort = (failure: unknown) => failure instanceof DOMException && failure.name === 'AbortError'
export const failureText = (failure: unknown, fallback: string) => failure instanceof Error ? failure.message : fallback

export type Loadable<T> = { status: 'loading' } | { status: 'loaded'; value: T } | { status: 'failed'; error: string }

/**
 * The owner's projects and the conversations of each expanded project, for the Coding rail and
 * its dialogs. Reads start only while `enabled` (Coding mode is shown); each project's list read
 * supersedes (aborts) the previous one for that project.
 */
export function useCodingProjects(enabled: boolean) {
  const [projects, setProjects] = useState<Loadable<CodingProject[]> | null>(null)
  const [conversations, setConversations] = useState<Record<string, Loadable<CodingConversation[]>>>({})
  const [upstreams, setUpstreams] = useState<Record<string, Loadable<UpstreamView>>>({})
  const projectRead = useRef<AbortController | null>(null)
  const conversationReads = useRef(new Map<string, AbortController>())
  const upstreamReads = useRef(new Map<string, AbortController>())

  const reloadProjects = useCallback(() => {
    projectRead.current?.abort()
    const controller = new AbortController()
    projectRead.current = controller
    setProjects(current => current?.status === 'loaded' ? current : { status: 'loading' })
    api<unknown>(codingPaths.projects, { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setProjects({ status: 'loaded', value: decodeProjects(value) }) })
      .catch(failure => {
        if (!controller.signal.aborted) setProjects({ status: 'failed', error: failureText(failure, 'Projects could not be loaded.') })
      })
  }, [])

  const reloadConversations = useCallback((projectId: string) => {
    conversationReads.current.get(projectId)?.abort()
    const controller = new AbortController()
    conversationReads.current.set(projectId, controller)
    setConversations(current => current[projectId]?.status === 'loaded' ? current : { ...current, [projectId]: { status: 'loading' } })
    api<unknown>(codingPaths.conversations(projectId), { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return
        setConversations(current => ({ ...current, [projectId]: { status: 'loaded', value: decodeCodingConversations(value, projectId) } }))
      })
      .catch(failure => {
        if (controller.signal.aborted) return
        setConversations(current => ({ ...current, [projectId]: { status: 'failed', error: failureText(failure, 'Conversations could not be loaded.') } }))
      })
      .finally(() => { if (conversationReads.current.get(projectId) === controller) conversationReads.current.delete(projectId) })
  }, [])

  const reloadUpstream = useCallback((projectId: string) => {
    upstreamReads.current.get(projectId)?.abort()
    const controller = new AbortController()
    upstreamReads.current.set(projectId, controller)
    api<unknown>(codingPaths.upstream(projectId), { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setUpstreams(current => ({ ...current, [projectId]: { status: 'loaded', value: decodeUpstream(value, projectId) } })) })
      .catch(failure => {
        if (!controller.signal.aborted)
          setUpstreams(current => ({ ...current, [projectId]: { status: 'failed', error: failureText(failure, 'The GitHub upstream could not be read.') } }))
      })
      .finally(() => { if (upstreamReads.current.get(projectId) === controller) upstreamReads.current.delete(projectId) })
  }, [])

  useEffect(() => {
    if (enabled && projects === null) reloadProjects()
  }, [enabled, projects, reloadProjects])

  useEffect(() => () => {
    projectRead.current?.abort()
    for (const controller of conversationReads.current.values()) controller.abort()
    for (const controller of upstreamReads.current.values()) controller.abort()
  }, [])

  /** A create or settings save returned the project: show it without a list read. */
  const upsertProject = useCallback((project: CodingProject) => setProjects(current => {
    const items = current?.status === 'loaded' ? current.value.filter(item => item.id !== project.id) : []
    return { status: 'loaded', value: [...items, project].sort((left, right) => left.name.localeCompare(right.name)) }
  }), [])

  const removeProject = useCallback((projectId: string) => {
    setProjects(current => current?.status === 'loaded'
      ? { status: 'loaded', value: current.value.filter(item => item.id !== projectId) } : current)
    setConversations(({ [projectId]: _removed, ...rest }) => rest)
  }, [])

  const setUpstream = useCallback((projectId: string, view: UpstreamView) =>
    setUpstreams(current => ({ ...current, [projectId]: { status: 'loaded', value: view } })), [])

  return useMemo(() => ({ projects, conversations, upstreams, reloadProjects, reloadConversations, reloadUpstream, upsertProject,
    removeProject, setUpstream }), [conversations, projects, reloadConversations, reloadProjects, reloadUpstream, removeProject, setUpstream,
    upsertProject, upstreams])
}

export type CodingProjects = ReturnType<typeof useCodingProjects>

/** Per-row branch details of the Coding rail (ahead/behind and pull request). */
export type CodingRowDetails = { ahead: number; behind: number; pullRequest: PullRequest | null | 'unavailable' }

/**
 * Reads rail-row details for conversations other than the selected one (whose live state the
 * header already holds). GET .../coding runs git, so rows are read one at a time per batch with
 * at most two batches in flight, and keyed by the branch's last activity: a row is read again
 * only after its conversation changed. A failed pull-request read leaves that part unavailable.
 */
export function createCodingRowLoader(): ContentLoader<CodingRowDetails> {
  return createContentLoader<CodingRowDetails>({
    read: async (keys, signal) => {
      const rows: { id: string; value: CodingRowDetails | null }[] = []
      for (const key of keys) {
        const conversationId = key.slice(0, key.indexOf('|'))
        try {
          const state = decodeCodingState(await api<unknown>(codingPaths.coding(conversationId), { signal }), conversationId)
          let pullRequest: CodingRowDetails['pullRequest'] = 'unavailable'
          try {
            pullRequest = decodePullRequestRead(await api<unknown>(codingPaths.pullRequest(conversationId), { signal }), conversationId)
          } catch (failure) {
            if (isAbort(failure)) throw failure
          }
          rows.push({ id: key, value: state.git ? { ahead: state.git.ahead, behind: state.git.behind, pullRequest } : null })
        } catch (failure) {
          if (isAbort(failure)) throw failure
          rows.push({ id: key, value: null })
        }
      }
      return rows.filter(row => row.value !== null).map(row => ({ id: row.id, ...row.value }))
    },
    decodeRow: row => typeof row.id === 'string' && typeof row.ahead === 'number' && typeof row.behind === 'number'
      ? { id: row.id, value: { ahead: row.ahead, behind: row.behind, pullRequest: row.pullRequest as CodingRowDetails['pullRequest'] } }
      : null,
  })
}

export const codingRowKey = (conversation: CodingConversation) => `${conversation.conversationId}|${conversation.lastActivityAt}`

/**
 * Live coding state of the selected coding conversation: the SSE snapshot (`snapshot`) plus the
 * git view (GET .../coding, re-read when the snapshot changes), its pull request and the
 * user's mode, rewind and pull-request actions. Every read and action belongs to one
 * conversation: switching aborts reads and ignores late results.
 */
export function useCodingConversation({ conversationId, agentId, snapshot, upstream }: {
  conversationId: string | null
  agentId: string | null
  snapshot: CodingSnapshot | null
  upstream: UpstreamView | null
}) {
  const [state, setState] = useState<{ conversationId: string; value: CodingState | null; error: string | null } | null>(null)
  const [pullRequest, setPullRequest] = useState<{ conversationId: string; value: PullRequest | null; error: string | null } | null>(null)
  const [confirmedMode, setConfirmedMode] = useState<{ conversationId: string; mode: CodingMode; revision: number } | null>(null)
  const [modeSwitch, dispatchModeSwitch] = useReducer(modeSwitchReducer, { status: 'idle' })
  const [pendingRewind, setPendingRewind] = useState<PendingRewind | null>(null)
  const [action, setAction] = useState<{ kind: 'rewind' | 'redo' | 'pull-request'; error: string | null; busy: boolean } | null>(null)
  /** Bumped after this tab changed the branch (rewind, redo) so panes re-read. */
  const [revision, setRevision] = useState(0)
  const conversationRef = useRef(conversationId)
  conversationRef.current = conversationId
  const snapshotKey = snapshot
    ? [snapshot.latestCheckpoint?.id ?? '', snapshot.modeRevision, snapshot.redoAvailable, snapshot.syncOperation ?? '', snapshot.worktreeState].join('|')
    : null

  // Conversation switches drop the previous conversation's local state.
  const [owner, setOwner] = useState(conversationId)
  if (owner !== conversationId) {
    setOwner(conversationId)
    setPendingRewind(null)
    setAction(null)
    dispatchModeSwitch({ type: 'dismiss' })
  }

  useEffect(() => {
    if (!conversationId || snapshotKey === null) return
    const controller = new AbortController()
    // Snapshot frames arrive in bursts while a run works; one read follows the burst.
    const timer = window.setTimeout(() => {
      api<unknown>(codingPaths.coding(conversationId), { signal: controller.signal })
        .then(value => setState({ conversationId, value: decodeCodingState(value, conversationId), error: null }))
        .catch(failure => {
          if (!controller.signal.aborted)
            setState(current => ({ conversationId, value: current?.conversationId === conversationId ? current.value : null,
              error: failureText(failure, 'The branch state could not be read.') }))
        })
    }, state?.conversationId === conversationId ? 400 : 0)
    return () => { window.clearTimeout(timer); controller.abort() }
    // The read follows the snapshot key and the tab's own changes, not every render of `state`.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [conversationId, snapshotKey, revision])

  const upstreamConfigured = upstream?.configured === true
  const readPullRequest = useCallback(async (id: string, signal: AbortSignal) => {
    try {
      const value = decodePullRequestRead(await api<unknown>(codingPaths.pullRequest(id), { signal }), id)
      if (!signal.aborted) setPullRequest({ conversationId: id, value, error: null })
    } catch (failure) {
      if (!signal.aborted) setPullRequest(current => ({ conversationId: id, value: current?.conversationId === id ? current.value : null,
        error: failureText(failure, 'The pull request could not be read.') }))
    }
  }, [])

  // GitHub state changes without a snapshot (review, merge): poll while shown, as the server does.
  const latestCheckpointId = snapshot?.latestCheckpoint?.id ?? null
  useEffect(() => {
    if (!conversationId || !upstreamConfigured) return
    const controller = new AbortController()
    pollWhileVisible(() => readPullRequest(conversationId, controller.signal), () => 60_000, controller.signal)
    return () => controller.abort()
  }, [conversationId, upstreamConfigured, latestCheckpointId, readPullRequest])

  const redoAvailable = snapshot?.redoAvailable ?? false
  const hasSnapshot = snapshot !== null
  useEffect(() => {
    if (conversationId && hasSnapshot) setPendingRewind(current => reconcilePendingRewind(current, conversationId, redoAvailable))
  }, [conversationId, redoAvailable, hasSnapshot])

  const confirmed = confirmedMode?.conversationId === conversationId ? confirmedMode : null
  const shown = snapshot ? effectiveMode(snapshot, confirmed) : null
  // Identity follows the values, so memoized controls keep their props between snapshot frames.
  const mode = useMemo(() => shown ? { mode: shown.mode, revision: shown.revision } : null, [shown?.mode, shown?.revision])

  const setMode = useCallback(async (target: CodingMode, cancelRunning = false) => {
    if (!conversationId || !mode) return
    dispatchModeSwitch({ type: 'request', target, cancelRunning })
    try {
      const result = decodeModeResult(await api<unknown>(codingPaths.mode(conversationId),
        jsonRequest({ mode: target, revision: mode.revision, cancelRunning }, 'PUT')))
      if (conversationRef.current !== conversationId) return
      setConfirmedMode({ conversationId, ...result })
      dispatchModeSwitch({ type: 'succeeded' })
    } catch (failure) {
      if (conversationRef.current !== conversationId) return
      const busy = failure instanceof ApiError && failure.status === 409 ? runningJobsRefusal(failure.details) : null
      dispatchModeSwitch(busy ? { type: 'running_jobs', ...busy } : { type: 'failed', message: failureText(failure, 'The mode could not be changed.') })
    }
  }, [conversationId, mode])

  const rewind = useCallback(async (checkpoint: CodingCheckpoint, scope: RewindScope) => {
    if (!conversationId) return false
    setAction({ kind: 'rewind', error: null, busy: true })
    try {
      const outcome = decodeRewindOutcome(await api<unknown>(codingPaths.rewind(conversationId),
        jsonRequest({ checkpointId: checkpoint.id, scope })), checkpoint.id, scope)
      if (conversationRef.current !== conversationId) return false
      setPendingRewind({ conversationId, outcome })
      setAction(null)
      setRevision(value => value + 1)
      return true
    } catch (failure) {
      if (conversationRef.current === conversationId)
        setAction({ kind: 'rewind', error: failureText(failure, 'The rewind failed.'), busy: false })
      return false
    }
  }, [conversationId])

  const redo = useCallback(async () => {
    if (!conversationId) return
    setAction({ kind: 'redo', error: null, busy: true })
    try {
      decodeRedoOutcome(await api<unknown>(codingPaths.redo(conversationId), { method: 'POST' }))
      if (conversationRef.current !== conversationId) return
      setPendingRewind(null)
      setAction(null)
      setRevision(value => value + 1)
    } catch (failure) {
      if (conversationRef.current === conversationId) setAction({ kind: 'redo', error: failureText(failure, 'Redo failed.'), busy: false })
    }
  }, [conversationId])

  const openPullRequest = useCallback(async () => {
    if (!conversationId || !agentId) return false
    setAction({ kind: 'pull-request', error: null, busy: true })
    // The body links back to this conversation through the notification route (App).
    const conversationUrl = `${window.location.origin}/?agent=${encodeURIComponent(agentId)}&conversation=${encodeURIComponent(conversationId)}#/chat`
    try {
      const opened = decodePullRequestOpened(await api<unknown>(codingPaths.pullRequest(conversationId),
        jsonRequest({ conversationUrl })), conversationId)
      if (conversationRef.current !== conversationId) return false
      setPullRequest({ conversationId, value: opened.pullRequest, error: null })
      setAction(null)
      return true
    } catch (failure) {
      if (conversationRef.current === conversationId)
        setAction({ kind: 'pull-request', error: failureText(failure, 'The pull request could not be opened.'), busy: false })
      return false
    }
  }, [agentId, conversationId])

  const dismissModeSwitch = useCallback(() => dispatchModeSwitch({ type: 'dismiss' }), [])
  const dismissAction = useCallback(() => setAction(null), [])
  const current = <T extends { conversationId: string }>(value: T | null) => value?.conversationId === conversationId ? value : null
  return {
    state: current(state),
    pullRequest: current(pullRequest),
    mode,
    modeSwitch,
    dismissModeSwitch,
    setMode,
    pendingRewind: current(pendingRewind),
    action,
    dismissAction,
    rewind,
    redo,
    openPullRequest,
    revision,
  }
}

export type CodingConversationState = ReturnType<typeof useCodingConversation>
