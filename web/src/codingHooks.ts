import { useCallback, useEffect, useLayoutEffect, useMemo, useReducer, useRef, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import {
  codingPaths, decodeCodingConversations, decodeCodingState, decodeModeResult, decodeProjects, decodePullRequestOpened,
  decodeMilestoneSaved, decodePullRequestRead, decodeRedoOutcome, decodeRewindOutcome, decodeStorageReport, decodeSyncResult, decodeUpstream, runningJobsRefusal,
  syncConflicts,
  type CodingCheckpoint, type CodingConversationRow, type CodingMode, type CodingProject, type CodingSnapshot, type CodingState,
  type PullRequest, type RewindScope, type StorageLocation, type UpstreamView,
} from './codingApi.ts'
import { confirmsModeChange, decodeExecutionEnvironment, effectiveMode, executionUnsupported, quarantineNotice, modeSwitchReducer, observeStorage, type MilestoneAction, type ProjectStorageView, type StorageObservation,
  type SyncOutcome } from './codingModel.ts'
import { hasOwnOrder, PROJECTS_LIST } from './listOrder.ts'
import { isStorageOffline } from './remoteStorage.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { retryWhileSettling } from './settlingRetry.ts'

type ExecutionCheck = { unsupported: boolean; quarantine: string | null; failed: boolean; retrying?: boolean }

/**
 * The signed-in application is keyed by session. Each visible Coding visit owns one passive
 * check, shared by the project controls and the inspector. A failed read cannot revoke a
 * known refusal. Checking availability never starts a runtime.
 */
export function useCodingExecution(enabled: boolean, inspection: string | null) {
  const [check, setCheck] = useState<ExecutionCheck | null>(null)
  const [visit, setVisit] = useState<{ refresh: (failure?: unknown) => void } | null>(null)

  useLayoutEffect(() => {
    if (!enabled) { setCheck(null); setVisit(null); return }
    let active = true
    let request: AbortController | null = null
    function refresh(failure?: unknown) {
      if (!active) return
      request?.abort()
      if (failure instanceof ApiError && failure.code === 'execution_unsupported') {
        setCheck({ unsupported: true, quarantine: null, failed: false })
        return
      }
      setCheck(previous => previous?.failed || previous?.unsupported ? { ...previous, retrying: true } : previous)
      const controller = new AbortController()
      request = controller
      // Bound the initial wait for project actions just like the other passive account reads.
      api<unknown>('/api/account/execution', { signal: controller.signal, timeoutMilliseconds: 60_000 })
        .then(value => {
          if (controller.signal.aborted) return
          const environment = decodeExecutionEnvironment(value)
          if (!environment) throw new Error('Invalid execution status.')
          setCheck({ unsupported: executionUnsupported(environment), quarantine: quarantineNotice(environment), failed: false })
        })
        .catch(() => {
          if (!controller.signal.aborted)
            setCheck(previous => ({ unsupported: previous?.unsupported ?? false, quarantine: null, failed: true }))
        })
    }
    setVisit({ refresh })
    return () => { active = false; request?.abort() }
  }, [enabled])
  const previousVisit = useRef<typeof visit>(null)
  useEffect(() => {
    if (enabled && visit && (visit !== previousVisit.current || inspection)) visit.refresh()
    previousVisit.current = visit
  }, [enabled, inspection, visit])

  return useMemo(() => ({ checking: check === null, retrying: check?.retrying === true, unsupported: check?.unsupported === true,
    quarantine: check?.quarantine ?? null, failed: check?.failed === true, refresh: visit?.refresh }), [check, visit])
}

export type CodingExecution = ReturnType<typeof useCodingExecution>

export type Loadable<T> = { status: 'loading' } | { status: 'loaded'; value: T } | { status: 'failed'; error: string }

/**
 * How often a project whose share is offline (or not yet checked) is read again: the server's
 * monitor probes every share every ProjectStorage:ProbeIntervalSeconds (10 s) and the storage
 * read returns that cached status, so polling faster would see nothing new.
 */
export const STORAGE_RECOVERY_POLL_MS = 10_000

/**
 * The owner's projects and the conversations of each expanded project, for the Projects section of the
 * conversation list and its dialogs. Reads start only while `enabled` (Chat is shown); each project's
 * list read supersedes (aborts) the previous one for that project.
 *
 * `storage` is what is known of each remote project's share (docs/remote-storage.md): a
 * `503 project_storage_offline` from any coding route (`reportStorageFailure`) or a storage read
 * marks it; while a share is not online its storage endpoint is read every
 * {@link STORAGE_RECOVERY_POLL_MS} (only while the page is visible and Chat is shown), and
 * the return to online bumps `recoveries`, which re-reads the conversation list and the views keyed on it.
 */
export function useCodingProjects(enabled: boolean) {
  const [projects, setProjects] = useState<Loadable<CodingProject[]> | null>(null)
  const [conversations, setConversations] = useState<Record<string, Loadable<CodingConversationRow[]>>>({})
  const [upstreams, setUpstreams] = useState<Record<string, Loadable<UpstreamView>>>({})
  const [storage, setStorage] = useState<Record<string, ProjectStorageView>>({})
  const projectRead = useRef<AbortController | null>(null)
  const conversationReads = useRef(new Map<string, AbortController>())
  /** By list, the places given while its read is out, whose answer may be older. */
  const placedMeanwhile = useRef(new Map<string, Map<string, number>>())
  const upstreamReads = useRef(new Map<string, AbortController>())
  const storageReads = useRef(new Map<string, { controller: AbortController; refresh: boolean; done: Promise<void> }>())
  const storagePolls = useRef(new Map<string, AbortController>())

  const reloadProjects = useCallback(() => {
    projectRead.current?.abort()
    const controller = new AbortController()
    projectRead.current = controller
    placedMeanwhile.current.delete(PROJECTS_LIST)
    setProjects(current => current?.status === 'loaded' ? current : { status: 'loading' })
    api<unknown>(codingPaths.projects, { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setProjects({ status: 'loaded',
        value: withPlaces(decodeProjects(value), project => project.id, placedMeanwhile.current.get(PROJECTS_LIST)) }) })
      .catch(failure => {
        // A list already shown stays: a failed background reread changes nothing, and the next change reads again.
        if (!controller.signal.aborted) setProjects(current => current?.status === 'loaded' ? current
          : { status: 'failed', error: failureText(failure, 'Projects could not be loaded.') })
      })
  }, [])

  const reloadConversations = useCallback((projectId: string) => {
    conversationReads.current.get(projectId)?.abort()
    const controller = new AbortController()
    conversationReads.current.set(projectId, controller)
    placedMeanwhile.current.delete(projectId)
    setConversations(current => current[projectId]?.status === 'loaded' ? current : { ...current, [projectId]: { status: 'loading' } })
    api<unknown>(codingPaths.conversations(projectId), { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return
        const rows = withPlaces(decodeCodingConversations(value, projectId), row => row.conversationId, placedMeanwhile.current.get(projectId))
        setConversations(current => ({ ...current, [projectId]: { status: 'loaded', value: rows } }))
      })
      .catch(failure => {
        if (controller.signal.aborted) return
        // As for the projects: rows already shown stay.
        setConversations(current => current[projectId]?.status === 'loaded' ? current
          : { ...current, [projectId]: { status: 'failed', error: failureText(failure, 'Conversations could not be loaded.') } })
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

  /** For what is only not known yet: the list and the open conversation both ask, and again until the answer is there. */
  const readUpstream = useCallback((projectId: string) => {
    if (!upstreamReads.current.has(projectId)) reloadUpstream(projectId)
  }, [reloadUpstream])

  const observe = useCallback((projectId: string, event: StorageObservation) =>
    setStorage(current => ({ ...current, [projectId]: observeStorage(current[projectId], event) })), [])

  /** A storage read made elsewhere (the settings' Storage tab, a created project) updates the shared state. */
  const storageObserved = useCallback((projectId: string, location: StorageLocation) => {
    if (location.kind !== 'local') observe(projectId, { type: 'location', location })
  }, [observe])

  /**
   * Reads the share's state; `refresh` (Check now) also asks the server to probe it now (no
   * measurement is scheduled) and is shown as `checking`. A read already in flight is joined, except
   * that a refresh replaces a plain read.
   */
  const checkStorage = useCallback((projectId: string, refresh = false): Promise<void> => {
    const running = storageReads.current.get(projectId)
    if (running && (running.refresh || !refresh)) return running.done
    running?.controller.abort()
    const controller = new AbortController()
    if (refresh) observe(projectId, { type: 'checking' })
    const done = api<unknown>(codingPaths.storage(projectId, refresh ? 'check' : null), { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) storageObserved(projectId, decodeStorageReport(value).location) })
      .catch(failure => {
        if (!controller.signal.aborted)
          observe(projectId, { type: 'read_failed', message: failureText(failure, 'The project storage could not be read.') })
      })
      .finally(() => { if (storageReads.current.get(projectId)?.controller === controller) storageReads.current.delete(projectId) })
    storageReads.current.set(projectId, { controller, refresh, done })
    return done
  }, [observe, storageObserved])

  /** True when `failure` is the project's storage refusal (`503 project_storage_offline`), which marks the project offline. */
  const reportStorageFailure = useCallback((projectId: string, failure: unknown) => {
    if (!isStorageOffline(failure)) return false
    observe(projectId, { type: 'refused', message: failure.message })
    return true
  }, [observe])

  // Bounded recovery polling: one poller per project whose share is not online, stopped when it
  // answers, when Chat is hidden and on unmount.
  const waiting = enabled ? Object.entries(storage).filter(([, view]) => view.state !== 'online').map(([id]) => id).sort().join(',') : ''
  useEffect(() => {
    const ids = new Set(waiting === '' ? [] : waiting.split(','))
    for (const [projectId, controller] of storagePolls.current)
      if (!ids.has(projectId)) { controller.abort(); storagePolls.current.delete(projectId) }
    for (const projectId of ids) {
      if (storagePolls.current.has(projectId)) continue
      const controller = new AbortController()
      storagePolls.current.set(projectId, controller)
      pollWhileVisible(() => checkStorage(projectId), () => STORAGE_RECOVERY_POLL_MS, controller.signal)
    }
  }, [checkStorage, waiting])

  // A share that answers again: the list's branch counts (unknown while offline) are read again.
  const recoveries = Object.entries(storage).map(([id, view]) => `${id}:${view.recoveries}`).join(',')
  const seenRecoveries = useRef(new Map<string, number>())
  useEffect(() => {
    for (const [projectId, view] of Object.entries(storage)) {
      const seen = seenRecoveries.current.get(projectId) ?? 0
      seenRecoveries.current.set(projectId, view.recoveries)
      if (view.recoveries > seen && conversations[projectId]) reloadConversations(projectId)
    }
    // Only a change of a recovery count re-reads; `storage` and `conversations` change far more often.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [recoveries])

  useEffect(() => {
    if (enabled && projects === null) reloadProjects()
  }, [enabled, projects, reloadProjects])

  useEffect(() => () => {
    projectRead.current?.abort()
    for (const controller of conversationReads.current.values()) controller.abort()
    for (const controller of upstreamReads.current.values()) controller.abort()
    for (const read of storageReads.current.values()) read.controller.abort()
    for (const controller of storagePolls.current.values()) controller.abort()
    upstreamReads.current.clear()
    storageReads.current.clear()
    storagePolls.current.clear()
  }, [])

  /** A create or settings save returned the project: show it without a list read, or read the list that was not there yet. */
  const listed = projects?.status === 'loaded'
  const upsertProject = useCallback((project: CodingProject) => {
    if (!listed) { reloadProjects(); return }
    setProjects(current => current?.status !== 'loaded' ? current : { status: 'loaded',
      value: [...current.value.filter(item => item.id !== project.id), withListFields(project, current.value)].sort((left, right) => left.name.localeCompare(right.name)) })
  }, [listed, reloadProjects])

  /** A turn started in one of the project's conversations: it moves up in the list without a read. */
  const stampProject = useCallback((projectId: string, at: string) => setProjects(current => {
    const project = current?.status === 'loaded' ? current.value.find(item => item.id === projectId) : undefined
    if (current?.status !== 'loaded' || !project || project.lastActivityAt !== null && Date.parse(project.lastActivityAt) >= Date.parse(at)) return current
    return { status: 'loaded', value: current.value.map(item => item === project ? { ...item, lastActivityAt: at } : item) }
  }), [])

  /** A turn of the listed conversation started at `at`: its row says Working and moves up, without a read. */
  const markWorking = useCallback((projectId: string, conversationId: string, at: string) => setConversations(current => {
    const list = current[projectId]
    const row = list?.status === 'loaded' ? list.value.find(item => item.conversationId === conversationId) : undefined
    const later = row !== undefined && Date.parse(at) > Date.parse(row.lastActivityAt)
    if (list?.status !== 'loaded' || !row || row.running && !later) return current
    return { ...current, [projectId]: { status: 'loaded', value: list.value.map(item => item === row
      ? { ...item, running: true, lastActivityAt: later ? at : item.lastActivityAt } : item) } }
  }), [])

  /** The places of rows in the person's own order (listOrder.ts): of the projects, or of the conversations of the project
   * `list`. One place for a list without such an order changes nothing: another device ordered it just now, and the list is
   * read again. */
  const placeRows = useCallback((list: string, positions: ReadonlyMap<string, number>) => {
    placedMeanwhile.current.set(list, new Map([...placedMeanwhile.current.get(list) ?? [], ...positions]))
    const placed = <T extends { position: number | null }>(rows: T[], id: (row: T) => string) =>
      !hasOwnOrder(rows) && positions.size < 2 ? rows : withPlaces(rows, id, positions)
    if (list === PROJECTS_LIST) setProjects(current => current?.status === 'loaded' ? { status: 'loaded', value: placed(current.value, project => project.id) } : current)
    else setConversations(current => {
      const rows = current[list]
      return rows?.status === 'loaded' ? { ...current, [list]: { status: 'loaded', value: placed(rows.value, row => row.conversationId) } } : current
    })
  }, [])

  const removeProject = useCallback((projectId: string) => {
    setProjects(current => current?.status === 'loaded'
      ? { status: 'loaded', value: current.value.filter(item => item.id !== projectId) } : current)
    setConversations(({ [projectId]: _removed, ...rest }) => rest)
    setStorage(({ [projectId]: _removed, ...rest }) => rest)
  }, [])

  /**
   * These conversations were deleted on the server: their rows leave the project's list in the commit that says so,
   * without waiting for the list read that follows.
   */
  const removeConversations = useCallback((projectId: string, conversationIds: readonly string[]) => setConversations(current => {
    const list = current[projectId]
    return list?.status === 'loaded'
      ? { ...current, [projectId]: { status: 'loaded', value: list.value.filter(item => !conversationIds.includes(item.conversationId)) } } : current
  }), [])

  const setUpstream = useCallback((projectId: string, view: UpstreamView) =>
    setUpstreams(current => ({ ...current, [projectId]: { status: 'loaded', value: view } })), [])

  return useMemo(() => ({ projects, conversations, upstreams, storage, reloadProjects, reloadConversations, reloadUpstream, readUpstream, upsertProject, stampProject, markWorking, placeRows,
    removeProject, removeConversations, setUpstream, checkStorage, storageObserved, reportStorageFailure }), [checkStorage, conversations, markWorking, placeRows, projects,
    readUpstream, reloadConversations, reloadProjects, reloadUpstream, removeConversations, removeProject, reportStorageFailure, setUpstream, stampProject, storage,
    storageObserved, upsertProject, upstreams])
}

export type CodingProjects = ReturnType<typeof useCodingProjects>

const withPlaces = <T extends { position: number | null }>(rows: T[], id: (row: T) => string, places: ReadonlyMap<string, number> | undefined): T[] =>
  places ? rows.map(row => places.has(id(row)) ? { ...row, position: places.get(id(row))! } : row) : rows

/** A single-project answer names neither the conversation count, the last activity nor the place: the listed ones stay. */
const withListFields = (project: CodingProject, listed: readonly CodingProject[]): CodingProject => {
  const known = listed.find(item => item.id === project.id)
  return known && project.conversationCount === null
    ? { ...project, conversationCount: known.conversationCount, lastActivityAt: known.lastActivityAt, position: known.position } : project
}

/** How the selected conversation's reads and actions report its project's storage (useCodingProjects). */
export type CodingStorageReporter = {
  /** True when `failure` was the storage refusal; the project is then shown offline. */
  report: (failure: unknown) => boolean
  /** The git view failed without a status (`gitError`): the storage may be why, so it is read. */
  suspect: () => void
}

/**
 * Live coding state of the selected coding conversation: the SSE snapshot (`snapshot`) plus the
 * git view (GET .../coding, re-read when the snapshot changes or the project's share answers
 * again: `storageRecoveries`), its pull request and the user's mode, rewind and pull-request
 * actions. Every read and action belongs to one conversation: switching aborts reads and ignores
 * late results.
 */
export function useCodingConversation({ conversationId, agentId, snapshot, runActive, upstream, storageRecoveries, storage, treeReadable }: {
  conversationId: string | null
  agentId: string | null
  snapshot: CodingSnapshot | null
  runActive: boolean
  upstream: UpstreamView | null
  storageRecoveries: number
  storage: CodingStorageReporter
  /** False while the project's tree may not be read (codingModel `treeWait`): the branch state is read once it may. */
  treeReadable: boolean
}) {
  const storageRef = useRef(storage)
  storageRef.current = storage
  const [state, setState] = useState<{ conversationId: string; value: CodingState | null; error: string | null } | null>(null)
  const [pullRequest, setPullRequest] = useState<{ conversationId: string; value: PullRequest | null; error: string | null } | null>(null)
  const [confirmedMode, setConfirmedMode] = useState<{ conversationId: string; mode: CodingMode; revision: number } | null>(null)
  const [modeSwitch, dispatchModeSwitch] = useReducer(modeSwitchReducer, { status: 'idle' })
  const modeRequest = useRef<{ canConfirm: boolean } | null>(null)
  useLayoutEffect(() => () => { modeRequest.current = null }, [conversationId])
  useLayoutEffect(() => {
    if (runActive && modeRequest.current) modeRequest.current.canConfirm = false
  }, [runActive])
  /** A rewind this tab redid: its banner hides at once, before the snapshot reports it gone. */
  const [redoneRewindId, setRedoneRewindId] = useState<string | null>(null)
  const [action, setAction] = useState<{ kind: 'rewind' | 'redo' | 'pull-request'; error: string | null; busy: boolean } | null>(null)
  /** The user's last "Sync with <base>" here: busy, then its outcome until dismissed. */
  const [syncOutcome, setSyncOutcome] = useState<SyncOutcome | null>(null)
  /** The user's last milestone save here. */
  const [milestone, setMilestone] = useState<MilestoneAction | null>(null)
  /** Bumped after this tab changed the branch (rewind, redo, sync, milestone) so panes re-read. */
  const [revision, setRevision] = useState(0)
  /** Bumped by Retry after the git view could not be read. */
  const [stateAttempt, setStateAttempt] = useState(0)
  const conversationRef = useRef(conversationId)
  conversationRef.current = conversationId
  /** Stops a rewind's or redo's settling retries when the conversation changes or the view unmounts. */
  const settlingRetries = useRef(new AbortController())
  useEffect(() => {
    const controller = new AbortController()
    settlingRetries.current = controller
    return () => controller.abort()
  }, [conversationId])
  const snapshotKey = snapshot
    ? [snapshot.latestCheckpoint?.id ?? '', snapshot.modeRevision, snapshot.pendingRewind?.rewindId ?? '', snapshot.mainCommit ?? '',
      snapshot.syncOperation ?? '', snapshot.worktreeState, snapshot.parkedBranches].join('|')
    : null

  // Conversation switches drop the previous conversation's local state.
  const [owner, setOwner] = useState(conversationId)
  if (owner !== conversationId) {
    setOwner(conversationId)
    setRedoneRewindId(null)
    setAction(null)
    setSyncOutcome(null)
    setMilestone(null)
    dispatchModeSwitch({ type: 'conversation_changed' })
  }

  useEffect(() => {
    if (!conversationId || snapshotKey === null || !treeReadable) return
    const controller = new AbortController()
    // Snapshot frames arrive in bursts while a run works; one read follows the burst.
    const timer = window.setTimeout(() => {
      api<unknown>(codingPaths.coding(conversationId), { signal: controller.signal })
        .then(value => {
          const decoded = decodeCodingState(value, conversationId)
          setState({ conversationId, value: decoded, error: null })
          if (decoded.gitError !== null) storageRef.current.suspect()
        })
        .catch(failure => {
          if (controller.signal.aborted) return
          storageRef.current.report(failure)
          setState(current => ({ conversationId, value: current?.conversationId === conversationId ? current.value : null,
            error: failureText(failure, 'The branch state could not be read.') }))
        })
    }, state?.conversationId === conversationId ? 400 : 0)
    return () => { window.clearTimeout(timer); controller.abort() }
    // The read follows the snapshot key and the tab's own changes, not every render of `state`.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [conversationId, snapshotKey, revision, storageRecoveries, stateAttempt, treeReadable])

  const upstreamConfigured = upstream?.configured === true
  const published = useRef(0)
  const readPullRequest = useCallback(async (id: string, signal: AbortSignal) => {
    const generation = published.current
    try {
      const value = decodePullRequestRead(await api<unknown>(codingPaths.pullRequest(id), { signal }), id)
      if (!signal.aborted && generation === published.current) setPullRequest({ conversationId: id, value, error: null })
    } catch (failure) {
      if (signal.aborted || generation !== published.current) return
      storageRef.current.report(failure)
      setPullRequest(current => ({ conversationId: id, value: current?.conversationId === id ? current.value : null,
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

  const snapshotRewind = snapshot?.pendingRewind ?? null
  const pendingRewind = snapshotRewind && snapshotRewind.rewindId !== redoneRewindId ? snapshotRewind : null

  const confirmed = confirmedMode?.conversationId === conversationId ? confirmedMode : null
  const shown = snapshot ? effectiveMode(snapshot, confirmed) : null
  // Identity follows the values, so memoized controls keep their props between snapshot frames.
  const mode = useMemo(() => shown ? { mode: shown.mode, revision: shown.revision } : null, [shown?.mode, shown?.revision])
  const observedMode = useRef(mode)
  useLayoutEffect(() => { observedMode.current = mode }, [mode])
  // The list was offered for the previous idle branch. Even a short intervening
  // turn withdraws the offer, and a later click must obtain a fresh list.
  if (modeSwitch.status === 'jobs' && (runActive || mode?.mode !== 'build' || modeSwitch.revision !== mode.revision))
    dispatchModeSwitch({ type: 'dismiss' })

  /** True when the server confirmed the switch. */
  const setMode = useCallback(async (target: CodingMode, cancelRunning = false) => {
    if (!conversationId || !mode || runActive || modeRequest.current || modeSwitch.status === 'pending') return false
    const confirmation = cancelRunning && target === 'plan' && modeSwitch.status === 'jobs' && modeSwitch.revision === mode.revision
      ? { expectedRunningJobs: modeSwitch.jobs, expectedOpenTerminals: modeSwitch.terminals } : null
    if (cancelRunning && !confirmation) return false
    const attempt = { canConfirm: true }
    modeRequest.current = attempt
    dispatchModeSwitch({ type: 'request', target, cancelRunning })
    const unconfirmed = 'The mode change could not be verified. Check the current mode before trying again.'
    try {
      const result = decodeModeResult(await api<unknown>(codingPaths.mode(conversationId),
        jsonRequest({ mode: target, revision: mode.revision, cancelRunning, ...confirmation }, 'PUT')))
      if (modeRequest.current !== attempt) return false
      if (!confirmsModeChange(mode, target, result, observedMode.current)) {
        dispatchModeSwitch({ type: 'failed', message: unconfirmed })
        return false
      }
      setConfirmedMode({ conversationId, ...result })
      dispatchModeSwitch({ type: 'succeeded' })
      return attempt.canConfirm
    } catch (failure) {
      if (modeRequest.current !== attempt) return false
      storageRef.current.report(failure)
      const busy = failure instanceof ApiError && failure.status === 409 ? runningJobsRefusal(failure.details) : null
      if (busy && attempt.canConfirm) dispatchModeSwitch({ type: 'running_jobs', revision: mode.revision, ...busy })
      else dispatchModeSwitch({ type: 'failed', message: busy ? 'A new turn started. Wait for it to finish and choose Plan again.'
        : failure instanceof ApiError ? failureText(failure, unconfirmed) : unconfirmed })
      return false
    } finally {
      if (modeRequest.current === attempt) modeRequest.current = null
    }
  }, [conversationId, mode, modeSwitch, runActive])

  const rewind = useCallback(async (checkpoint: CodingCheckpoint, scope: RewindScope) => {
    if (!conversationId) return false
    setAction({ kind: 'rewind', error: null, busy: true })
    try {
      // The banner follows the conversation state stream, which the rewind notifies.
      decodeRewindOutcome(await retryWhileSettling(() => api<unknown>(codingPaths.rewind(conversationId),
        jsonRequest({ checkpointId: checkpoint.id, scope })), settlingRetries.current.signal), checkpoint.id, scope)
      if (conversationRef.current !== conversationId) return false
      setAction(null)
      setRevision(value => value + 1)
      return true
    } catch (failure) {
      if (conversationRef.current === conversationId) {
        storageRef.current.report(failure)
        setAction({ kind: 'rewind', error: failureText(failure, 'The rewind failed.'), busy: false })
      }
      return false
    }
  }, [conversationId])

  const redo = useCallback(async () => {
    if (!conversationId) return
    setAction({ kind: 'redo', error: null, busy: true })
    try {
      const redone = decodeRedoOutcome(await retryWhileSettling(() => api<unknown>(codingPaths.redo(conversationId),
        { method: 'POST' }), settlingRetries.current.signal))
      if (conversationRef.current !== conversationId) return
      setRedoneRewindId(redone.rewindId)
      setAction(null)
      setRevision(value => value + 1)
    } catch (failure) {
      if (conversationRef.current !== conversationId) return
      storageRef.current.report(failure)
      setAction({ kind: 'redo', error: failureText(failure, 'Redo failed.'), busy: false })
    }
  }, [conversationId])

  /**
   * The user's sync (POST .../coding/sync): the server rebases the branch onto its base, or undoes the rebase and
   * names the conflicted files. Resolves when the outcome is known; it is shown from `syncOutcome`.
   */
  const sync = useCallback(async () => {
    if (!conversationId) return
    setSyncOutcome({ status: 'busy' })
    try {
      const result = decodeSyncResult(await retryWhileSettling(() => api<unknown>(codingPaths.sync(conversationId),
        { method: 'POST' }), settlingRetries.current.signal))
      if (conversationRef.current !== conversationId) return
      setSyncOutcome({ status: result.status })
      setRevision(value => value + 1)
    } catch (failure) {
      if (conversationRef.current !== conversationId) return
      storageRef.current.report(failure)
      const conflicts = syncConflicts(failure)
      setSyncOutcome(conflicts ? { status: 'conflicts', conflicts } : { status: 'failed', message: failureText(failure, 'The sync failed.') })
    }
  }, [conversationId])
  const dismissSync = useCallback(() => setSyncOutcome(current => current?.status === 'busy' ? current : null), [])

  /**
   * The user's milestone (POST .../checkpoints): commits what no turn has committed yet under `label`. True when a
   * checkpoint was recorded; nothing to save is the server's note, not a failure.
   */
  const saveMilestone = useCallback(async (label: string) => {
    if (!conversationId) return false
    setMilestone({ busy: true, error: null, note: null })
    try {
      const saved = decodeMilestoneSaved(await retryWhileSettling(() => api<unknown>(codingPaths.milestones(conversationId),
        jsonRequest({ label })), settlingRetries.current.signal))
      if (conversationRef.current !== conversationId) return false
      if (saved.status === 'no_changes') {
        setMilestone({ busy: false, error: null, note: `${saved.note} There is nothing to save.` })
        return false
      }
      setMilestone({ busy: false, error: null, note: `Saved as checkpoint #${saved.checkpoint.sequence}.` })
      setRevision(value => value + 1)
      return true
    } catch (failure) {
      if (conversationRef.current === conversationId) {
        storageRef.current.report(failure)
        setMilestone({ busy: false, error: failureText(failure, 'The milestone could not be saved.'), note: null })
      }
      return false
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
      // Do not let an older poll restore the pre-push state or its errors.
      published.current += 1
      setPullRequest({ conversationId, value: opened.pullRequest, error: null })
      setAction(null)
      return true
    } catch (failure) {
      if (conversationRef.current === conversationId) {
        storageRef.current.report(failure)
        setAction({ kind: 'pull-request', error: failureText(failure, 'The pull request could not be opened.'), busy: false })
      }
      return false
    }
  }, [agentId, conversationId])

  const dismissModeSwitch = useCallback(() => dispatchModeSwitch({ type: 'dismiss' }), [])
  // The pull-request dialog's close: a rewind or redo still settling (or its error) is not its to clear.
  const dismissPullRequestError = useCallback(() => setAction(current => current?.kind === 'pull-request' ? null : current), [])
  const retryState = useCallback(() => setStateAttempt(value => value + 1), [])
  const current = <T extends { conversationId: string }>(value: T | null) => value?.conversationId === conversationId ? value : null
  return {
    state: current(state),
    retryState,
    pullRequest: current(pullRequest),
    mode,
    modeSwitch,
    dismissModeSwitch,
    setMode,
    pendingRewind,
    action,
    dismissPullRequestError,
    rewind,
    redo,
    openPullRequest,
    sync,
    syncOutcome,
    dismissSync,
    saveMilestone,
    milestone,
    revision,
  }
}
