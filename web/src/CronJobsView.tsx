import { FormEvent, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Icon } from './icons.tsx'
import { catchDroppedFocus, keepFocusInSection, keepingFocus } from './focusRestore.ts'
import { NodeSelectField } from './NodeControls.tsx'
import { nodeOptionLabel, nodeWriteField } from './nodes.ts'
import { openAgentHeartbeat } from './agentEditorLink.ts'
import { AcknowledgedResponseError, ApiError, jsonRequest, type ApiResponseAcknowledgement } from './appApi.ts'
import {
  CRON_MAXIMUM_DURATION_SECONDS,
  CRON_MAXIMUM_INTERVAL_SECONDS,
  CRON_DAY_NAMES,
  CRON_EVERY_DAY,
  CRON_WEEKDAYS,
  acknowledgedCronJobPath,
  cronAgentRequestIsCurrent,
  cronCadenceText,
  cronChannelLabel,
  cronDeliveryText,
  cronDestinationText,
  cronJobDelivers,
  cronJobIsActive,
  cronJobIsSettling,
  cronJobStatus,
  cronNextRunText,
  cronPromptPreview,
  cronScheduleSummary,
  decodeCronDeliveryChannels,
  decodeCronJob,
  decodeCronJobs,
  decodeCronRuns,
  durationParts,
  durationSeconds,
  formatCronTime,
  formatCronTimeWithInstance,
  localDateTimeInputValue,
  mergeCronJobSnapshot,
  validateCronDuration,
  validateCronNextRun,
  type CronDeliveryChannel,
  type CronJob,
  type CronRunSummary,
  type DurationParts,
} from './cronJobs.ts'
import {
  canonicalReasoningEffort,
  decodeProviderModelCatalog,
  deriveProviderSelection,
  providerModelLabel,
  type ConversationProviderSelection,
  type ProviderModelCatalog,
} from './providerSelection.ts'
import {
  isEnabledChatProvider,
  type ProviderPluginDescriptor,
  type ProviderRecord,
} from './providerRegistry.ts'
import {
  AgentSelector,
  ConfirmButton,
  CountBadge,
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceEmptyState,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
} from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { captureEditRevision, latestRequestGuard, type EditRevision } from './appState.ts'
import { pollWhileVisible, statusPollDelay } from './visiblePolling.ts'
import { SubagentTranscript, type TranscriptSubject } from './SubagentViews.tsx'
import { useDiscardConfirmation } from './DiscardChangesDialog.tsx'
import { useStableCallback } from './workspaceControls.ts'

/**
 * An unsaved editor draft, kept per agent while this view is not showing it. The view unmounts when the user goes to
 * another workspace and resets when the agent changes; without this either one discarded a half-written prompt silently.
 * It lives for the page's lifetime only (a reload starts clean) and is restored when its agent's jobs are next shown, for
 * an edit only while the job still has the revision the draft was based on.
 */
type KeptCronDraft = {
  mode: 'create' | 'edit'; jobId: string | null; revision: number | null
  prompt: string; cadence: DurationParts; maximumDuration: DurationParts; isolated: boolean; oneShot: boolean
  nodeId: string | null; nextRun: string; nextRunEdited: boolean; selection: ConversationProviderSelection | null
  scheduleKind: ScheduleKind; localTime: string; weekdays: number; destination: CronDestination
}
/** "Deliver results to": nowhere (Run history only), where the job was created, or a chosen channel binding. */
type CronDestination = 'none' | 'origin' | `binding:${string}`
const destinationOf = (job: CronJob): CronDestination =>
  job.deliveryBinding ? `binding:${job.deliveryBinding.id}` : job.deliverToOrigin ? 'origin' : 'none'
const destinationBinding = (destination: CronDestination) => destination.startsWith('binding:') ? destination.slice('binding:'.length) : null
type ScheduleKind = 'interval' | 'calendar'
export type CronDrafts = Map<string, KeptCronDraft>

/** The job's private conversation, shown read-only as SubagentTranscript shows a subagent's. */
const RUN_HISTORY: TranscriptSubject = { noun: 'scheduled job', viewing: 'Run history:', bannerLabel: 'Run history', backLabel: 'Back to schedule',
  transcriptLabel: 'Scheduled job transcript', answers: true }
const cronOriginName = (job: CronJob) => job.origin?.title
  ? `${job.origin.kind === 'conversation' ? 'the conversation' : 'the channel'} “${job.origin.title}”`
  : job.origin?.kind === 'conversation' ? 'the conversation that created it' : 'the channel that created it'
const DEFAULT_CADENCE_SECONDS = 86_400
const rowNextRun = (value: string) => new Date(value).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })

// Poll often only while an occurrence is queued, running or about to be admitted; otherwise re-read
// shortly after the earliest scheduled run, and at least once a minute.
const CRON_ACTIVE_POLL_MS = 10_000
const CRON_IDLE_POLL_MS = 60_000

function cronPollDelay(jobs: readonly CronJob[], now: number): number {
  const due = jobs.map((job) => Date.parse(job.nextRunAt)).filter(Number.isFinite)
  return statusPollDelay({
    active: jobs.some(cronJobIsSettling),
    nextDueAt: due.length ? Math.min(...due) : null,
    now,
    activeMs: CRON_ACTIVE_POLL_MS,
    idleMs: CRON_IDLE_POLL_MS,
  })
}

type ApiRequest = <T,>(path: string, init?: RequestInit, onAcknowledged?: (receipt: ApiResponseAcknowledgement) => void) => Promise<T>
type AgentSummary = { id: string; name: string }

type Props = {
  /** Owned by the signed-in application. A new session must never inherit this session's prompts. */
  keptCronDrafts: CronDrafts
  /** Where a missing chat provider can come from depends on the role (spec 17.1). */
  administrator: boolean
  agent: AgentSummary | null
  /** With `onSelectAgent`, the agents the rail's selector offers; Cron keeps its own choice of agent. */
  agents?: readonly AgentSummary[]
  loadingAgents?: boolean
  /** The agent list failed to load: no agent is shown, and none is missing. */
  agentsLoadFailed?: boolean
  onSelectAgent?: (agentId: string) => void
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  request: ApiRequest
  onOpenAgents: () => void
  openSetup: (target: 'account' | 'connections') => void
  /** Opens the Add cron job form once (the "Go to" action); `onCreateHandled` then clears the request. */
  createRequested?: boolean
  onCreateHandled?: () => void
  /** Shows this job's run history. The token distinguishes repeated requests for the same job. */
  showHistory?: { jobId: string; token: number } | null
  /** The request was honoured, so the owner can drop it (a later visit to Cron then opens as usual). */
  onHistoryShown?: () => void
}

const FULL_DAY_NAMES = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'] as const

/** The newest runs of a job with what became of each reply, above its transcript in Run history. */
function CronRunList({ job, request }: { job: CronJob; request: ApiRequest }) {
  const [runs, setRuns] = useState<CronRunSummary[] | null>(null)
  const [runAttempt, setRunAttempt] = useState(0)
  const [failed, setFailed] = useState<string | null>(null)
  // Read again when the latest run starts, ends or has its delivery decided.
  const latest = `${job.lastRun?.id ?? ''}:${job.lastRun?.status ?? ''}:${job.lastRun?.delivery ?? ''}`
  useEffect(() => {
    const controller = new AbortController()
    void request<unknown>(`/api/cron-jobs/${encodeURIComponent(job.id)}/runs`, { signal: controller.signal }).then((value) => {
      if (controller.signal.aborted) return
      setRuns(decodeCronRuns(value))
      setFailed(null)
    }).catch((reason) => {
      if (!controller.signal.aborted) setFailed(reason instanceof Error ? reason.message : 'The run list could not be loaded.')
    })
    return () => controller.abort()
  }, [job.id, latest, request, runAttempt])
  if (failed) return <div className="error workspace-feedback" role="alert"><span>{failed}</span>
    <button type="button" onClick={() => { setRunAttempt(value => value + 1); setRuns(null); setFailed(null) }}>Retry run list</button>
  </div>
  if (!runs) return <p className="muted" role="status">Loading run list…</p>
  if (runs.length === 0) return null
  return (
    <details className="cron-run-list" open={runs.length <= 3}>
      <summary>{runs.length === 50 ? 'Latest 50 runs' : runs.length === 1 ? '1 run' : `${runs.length} runs`}{cronJobDelivers(job) ? ' and where each result went' : ''}</summary>
      <p className="muted">{cronDestinationText(job)}</p>
      <ol aria-label="Runs, newest first">
        {runs.map((run) => {
          const delivery = cronDeliveryText(run, cronJobDelivers(job))
          return (
            <li key={run.id}>
              <span className={`job-status ${run.status}`}>{run.timedOut ? 'timed out' : run.status}</span>
              <span>{formatCronTime(run.startedAt ?? run.scheduledFor)}</span>
              {(delivery || run.error) && <small>{[run.error, delivery].filter(Boolean).join(' · ')}</small>}
            </li>
          )
        })}
      </ol>
    </details>
  )
}

function DurationFields({
  id,
  label,
  value,
  errorId,
  onChange,
}: {
  id: string
  label: string
  value: DurationParts
  errorId?: string | undefined
  onChange: (value: DurationParts) => void
}) {
  return (
    <fieldset aria-describedby={errorId} aria-invalid={Boolean(errorId)} className="cron-duration-fields">
      <legend>{label}</legend>
      <label htmlFor={`${id}-days`}>Days<input id={`${id}-days`} min="0" step="1" type="number" value={value.days} onChange={(event) => onChange({ ...value, days: Number(event.target.value) })} /></label>
      <label htmlFor={`${id}-hours`}>Hours<input id={`${id}-hours`} max="23" min="0" step="1" type="number" value={value.hours} onChange={(event) => onChange({ ...value, hours: Number(event.target.value) })} /></label>
      <label htmlFor={`${id}-minutes`}>Minutes<input id={`${id}-minutes`} max="59" min="0" step="1" type="number" value={value.minutes} onChange={(event) => onChange({ ...value, minutes: Number(event.target.value) })} /></label>
      <label htmlFor={`${id}-seconds`}>Seconds<input id={`${id}-seconds`} max="59" min="0" step="1" type="number" value={value.seconds} onChange={(event) => onChange({ ...value, seconds: Number(event.target.value) })} /></label>
    </fieldset>
  )
}

export function CronJobsView({
  keptCronDrafts,
  administrator,
  agent,
  agents,
  loadingAgents = false,
  agentsLoadFailed = false,
  onSelectAgent,
  providers,
  providerPlugins,
  request,
  onOpenAgents,
  openSetup,
  createRequested = false,
  onCreateHandled,
  showHistory = null,
  onHistoryShown,
}: Props) {
  const [jobs, setJobs] = useState<CronJob[]>([])
  const [jobQuery, setJobQuery] = useState('')
  const searchTerm = jobQuery.trim().toLocaleLowerCase()
  const visibleJobs = useMemo(() => searchTerm ? jobs.filter(job =>
    job.prompt.toLocaleLowerCase().includes(searchTerm) || cronJobStatus(job).toLocaleLowerCase().includes(searchTerm)
  ) : jobs, [jobs, searchTerm])
  const [selectedJobId, setSelectedJobId] = useState<string | null>(null)
  const [editRevision, setEditRevision] = useState<EditRevision | null>(null)
  const [formMode, setFormMode] = useState<'closed' | 'create' | 'edit' | 'heartbeat'>('closed')
  // A heartbeat is shown, not edited: its settings are the agent's.
  const editorOpen = formMode === 'create' || formMode === 'edit'
  const [prompt, setPrompt] = useState('')
  const [selection, setSelection] = useState<ConversationProviderSelection | null>(null)
  const [cadence, setCadence] = useState<DurationParts>(() => durationParts(DEFAULT_CADENCE_SECONDS))
  const [maximumDuration, setMaximumDuration] = useState<DurationParts>({ days: 0, hours: 1, minutes: 0, seconds: 0 })
  const [isolated, setIsolated] = useState(false)
  const [oneShot, setOneShot] = useState(false)
  const [nodeId, setNodeId] = useState<string | null>(null)
  // The next run as a datetime-local value; sent only after the user changed it (empty: the server's rule).
  const [nextRun, setNextRun] = useState('')
  const [nextRunEdited, setNextRunEdited] = useState(false)
  // A calendar schedule (time of day on chosen weekdays, in the instance's time zone) in place of the cadence.
  const [scheduleKind, setScheduleKind] = useState<ScheduleKind>('interval')
  const [localTime, setLocalTime] = useState('09:00')
  const [weekdays, setWeekdays] = useState(CRON_WEEKDAYS)
  // Where each run's reply goes, and the agent's channels that can take it (read while the editor is open).
  const [destination, setDestination] = useState<CronDestination>('none')
  const [deliveryChannels, setDeliveryChannels] = useState<CronDeliveryChannel[] | null>(null)
  const [deliveryAttempt, setDeliveryAttempt] = useState(0)
  const [deliveryChannelsError, setDeliveryChannelsError] = useState<string | null>(null)
  // The job whose run history is shown in the editor's place (the editor's own state, a draft included, stays as it is).
  const [contentRevision, setContentRevision] = useState(0)
  const [historyJobId, setHistoryJobId] = useState<string | null>(null)
  // Whether the open editor holds edits that were not saved (a new job counts once anything was entered).
  const [dirty, setDirty] = useState(false)
  const { confirmDiscard, dialog: discardDialog } = useDiscardConfirmation()
  const draftAtRisk = dirty && editorOpen
  // The current draft when it is worth keeping, read by the agent effect's cleanup (leaving the view or the agent).
  const keptDraftRef = useRef<KeptCronDraft | null>(null)
  const pendingRestoreRef = useRef<KeptCronDraft | null>(null)
  const [catalog, setCatalog] = useState<ProviderModelCatalog | null>(null)
  const [catalogLoading, setCatalogLoading] = useState(false)
  const [catalogAttempt, setCatalogAttempt] = useState(0)
  const [catalogError, setCatalogError] = useState<string | null>(null)
  // A pristine required prompt is not yet an error: report it after an edit or
  // a save attempt. Values that can only become invalid by editing report at once.
  const [promptEdited, setPromptEdited] = useState(false)
  const [saveAttempted, setSaveAttempted] = useState(false)
  const [loading, setLoading] = useState(false)
  const [saving, setSaving] = useState(false)
  const [unconfirmedWrite, setUnconfirmedWrite] = useState(false)
  const [mutation, setMutation] = useState<{ jobId: string; action: 'run' | 'pause' | 'resume' | 'cancel' | 'delete' } | null>(null)
  const busy = saving || mutation !== null
  const selectedAction = mutation?.jobId === selectedJobId ? mutation.action : null
  const [loadError, setLoadError] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const catalogGeneration = useRef(0)
  const defaultSelectionOnCatalog = useRef(false)
  const selectedJobIdRef = useRef<string | null>(null)
  const jobsRef = useRef<CronJob[]>([])
  const currentAgentIdRef = useRef<string | null>(agent?.id ?? null)
  const currentAgentGenerationRef = useRef(0)
  const editorGenerationRef = useRef(0)
  const draftGenerationRef = useRef(0)
  const loadGenerationRef = useRef(0)
  const selectedJob = jobs.find((job) => job.id === selectedJobId) ?? null
  const historyJob = historyJobId === null ? null : jobs.find((job) => job.id === historyJobId) ?? null
  keptDraftRef.current = dirty && (formMode === 'create' || formMode === 'edit') && (formMode === 'create' || editRevision !== null) ? {
    mode: formMode, jobId: formMode === 'edit' ? editRevision!.id : null, revision: formMode === 'edit' ? editRevision!.revision : null,
    prompt, cadence, maximumDuration, isolated, oneShot, nodeId, nextRun, nextRunEdited, selection,
    scheduleKind, localTime, weekdays, destination,
  } : null
  const eligibleProviders = useMemo(() => providers.filter(provider => isEnabledChatProvider(provider, providerPlugins)),
    [providerPlugins, providers])
  const selectedModel = catalog?.availability === 'available'
    ? catalog.models.find((model) => model.id === selection?.model) ?? null
    : null
  const calendar = scheduleKind === 'calendar'
  const cadenceError = calendar ? null : validateCronDuration(cadence, CRON_MAXIMUM_INTERVAL_SECONDS, 'Cadence')
  const maximumDurationError = validateCronDuration(
    maximumDuration, CRON_MAXIMUM_DURATION_SECONDS, 'Maximum duration')
  const selectionLoading = selection !== null && catalogLoading
  const selectionError = !selection
    ? 'Select a provider and model.'
    : catalogLoading
      ? null
      : catalog === null
        ? catalogError ?? 'Provider models are unavailable.'
      : catalog.availability !== 'available'
        ? catalog.error ?? 'Provider models are unavailable.'
        : !selectedModel
          ? 'Select an available model.'
          : selection.reasoningEffort
              && !selectedModel.supportedReasoningEfforts?.includes(selection.reasoningEffort)
            ? 'Select a thinking level supported by this model.'
            : null
  const selectionErrorTarget = selection && catalog?.availability === 'available'
    ? !selectedModel
      ? 'cron-model'
      : selection.reasoningEffort
          && !selectedModel.supportedReasoningEfforts?.includes(selection.reasoningEffort)
        ? 'cron-thinking'
        : 'cron-provider'
    : 'cron-provider'
  const promptError = prompt.trim() === ''
    ? 'Prompt is required.'
    : prompt.length > 20_000
      ? 'Prompt must not exceed 20,000 characters.'
      : null
  const shownPromptError = promptEdited || saveAttempted ? promptError : null
  // Every job carries the instance's zone; a new job borrows it from any listed one.
  const instanceZone = selectedJob?.instanceTimeZone ?? jobs.find((job) => job.instanceTimeZone)?.instanceTimeZone ?? null
  const browserZone = Intl.DateTimeFormat().resolvedOptions().timeZone
  const invalidTime = calendar && !/^([01]\d|2[0-3]):[0-5]\d$/.test(localTime)
  const noWeekdays = calendar && weekdays === 0
  const calendarError = invalidTime ? 'Enter a time of day.' : noWeekdays ? 'Choose at least one day.' : null
  // A calendar schedule sets its own next run.
  const nextRunError = nextRunEdited && !calendar ? validateCronNextRun(nextRun, Date.now()).error : null
  // Until the user edits it, the field follows the saved job (a run while the editor is open moves its next run).
  const shownNextRun = nextRunEdited || formMode !== 'edit' || !selectedJob || selectedJob.oneShotAdmitted ? nextRun
    : localDateTimeInputValue(selectedJob.nextRunAt)
  const formError = promptError ?? cadenceError ?? calendarError ?? nextRunError ?? maximumDurationError
    ?? (selectionLoading ? 'Provider models are still loading.' : selectionError)

  useEffect(() => {
    selectedJobIdRef.current = selectedJobId
  }, [selectedJobId])

  useEffect(() => {
    jobsRef.current = jobs
  }, [jobs])
  // A run the user asked for (Run now), seen by the read after that request and not by a poll: the armed poll would keep
  // its idle delay (up to a minute) while the row says a run is waiting or queued, so it is rearmed with the short one.
  const pollRef = useRef<ReturnType<typeof pollWhileVisible> | null>(null)
  const settling = jobs.some(cronJobIsSettling)
  useEffect(() => {
    if (settling) pollRef.current?.reschedule()
  }, [settling])

  useLayoutEffect(() => {
    const agentId = agent?.id ?? null
    if (currentAgentIdRef.current !== agentId) {
      currentAgentIdRef.current = agentId
      currentAgentGenerationRef.current += 1
    }
  }, [agent?.id])

  useEffect(() => {
    loadGenerationRef.current += 1
    setJobs([])
    setJobQuery('')
    editorGenerationRef.current += 1
    setEditRevision(null)
    setSelectedJobId(null)
    setFormMode('closed')
    setHistoryJobId(null)
    setSaving(false)
    setUnconfirmedWrite(false)
    setLoading(false)
    setMutation(null)
    setLoadError(null)
    setError(null)
    setNotice(null)
    setDirty(false)
    if (!agent) return
    const agentId = agent.id
    const kept = keptCronDrafts.get(agentId) ?? null
    keptCronDrafts.delete(agentId)
    // A new job's draft returns at once; an edit waits for the list, which says whether its job is unchanged.
    if (kept?.mode === 'create') restoreDraft(kept)
    pendingRestoreRef.current = kept

    const controller = new AbortController()
    let announceLoading = true
    const refresh = async () => {
      const isCurrent = latestRequestGuard(loadGenerationRef, controller.signal)
      if (announceLoading) setLoading(true)
      announceLoading = false
      try {
        const loaded = decodeCronJobs(await request<unknown>(
          `/api/agents/${encodeURIComponent(agent.id)}/cron-jobs`, { signal: controller.signal }), agent.id)
        if (!isCurrent()) return
        setJobs(current => mergeCronJobSnapshot(current, loaded))
        jobsRef.current = loaded // read by the next poll delay before the commit
        setLoadError(null)
        const restore = pendingRestoreRef.current
        if (restore?.mode === 'edit') {
          pendingRestoreRef.current = null
          const job = loaded.find((item) => item.id === restore.jobId)
          if (job && job.revision === restore.revision && !cronJobIsActive(job)) restoreDraft(restore)
          else setNotice(job ? 'This job changed while you were away, so your unsaved edits to it were not restored.'
            : 'The job you were editing no longer exists; your unsaved edits to it were dropped.')
        }
        if (selectedJobIdRef.current
            && !loaded.some((job) => job.id === selectedJobIdRef.current)) {
          editorGenerationRef.current += 1
          setSelectedJobId(null)
          setFormMode('closed')
        }
      } catch (reason) {
        if (isCurrent()) {
          announceLoading = true
          setLoadError(reason instanceof Error ? reason.message : 'Scheduled jobs could not be loaded.')
        }
      } finally {
        if (!controller.signal.aborted && isCurrent()) setLoading(false)
      }
    }
    pollRef.current = pollWhileVisible(refresh, () => cronPollDelay(jobsRef.current, Date.now()), controller.signal)
    return () => {
      controller.abort()
      // Leaving this agent's jobs (another workspace, another agent): the unsaved draft waits for the return. An edit
      // whose restore is still pending (the list had not loaded yet) is kept as it was.
      const draft = keptDraftRef.current ?? pendingRestoreRef.current
      if (draft) keptCronDrafts.set(agentId, draft)
    }
  }, [agent?.id, request, keptCronDrafts])

  useEffect(() => {
    const generation = ++catalogGeneration.current
    setCatalog(null)
    setCatalogLoading(false)
    setCatalogError(null)
    if (!editorOpen || !selection?.providerId) return
    const providerId = selection.providerId
    const model = selection.model
    const controller = new AbortController()
    setCatalogLoading(true)
    void request<unknown>(`/api/providers/${encodeURIComponent(providerId)}/models?model=${encodeURIComponent(model)}`, {
      signal: controller.signal,
    }).then((value) => {
      if (controller.signal.aborted || generation !== catalogGeneration.current) return
      const loaded = decodeProviderModelCatalog(value)
      if (loaded.providerId !== providerId) throw new Error('Provider model catalog returned for an unexpected provider.')
      setCatalog(loaded)
      if (loaded.availability !== 'available') return
      if (defaultSelectionOnCatalog.current) {
        setSelection(deriveProviderSelection(loaded, null))
        defaultSelectionOnCatalog.current = false
      } else {
        setSelection((current) => {
          if (!current || current.providerId !== providerId || current.model !== model) return current
          const reasoningEffort = canonicalReasoningEffort(
            loaded.models.find((item) => item.id === model), current.reasoningEffort)
          return reasoningEffort === current.reasoningEffort ? current : { ...current, reasoningEffort }
        })
      }
    }).catch((reason) => {
      if (!controller.signal.aborted && generation === catalogGeneration.current) {
        setCatalogError(reason instanceof Error ? reason.message : 'Provider models could not be loaded.')
      }
    }).finally(() => {
      if (!controller.signal.aborted && generation === catalogGeneration.current) {
        setCatalogLoading(false)
      }
    })
    return () => controller.abort()
  }, [editorOpen, formMode, request, selection?.providerId, selection?.model, catalogAttempt])

  // The agent's channels a job can post its results to, read while the editor is open.
  useEffect(() => {
    setDeliveryChannels(null)
    setDeliveryChannelsError(null)
    if (!editorOpen || !agent) return
    const controller = new AbortController()
    void request<unknown>(`/api/agents/${encodeURIComponent(agent.id)}/cron-delivery-channels`, { signal: controller.signal }).then((value) => {
      if (!controller.signal.aborted) setDeliveryChannels(decodeCronDeliveryChannels(value))
    }).catch((reason) => {
      if (!controller.signal.aborted) setDeliveryChannelsError(reason instanceof Error ? reason.message : 'The channels could not be loaded.')
    })
    return () => controller.abort()
  }, [agent?.id, editorOpen, request, deliveryAttempt])

  // A restored new-job draft is the editor's own from the render that shows it (until then the cleanup above keeps it).
  useEffect(() => {
    if (dirty && pendingRestoreRef.current?.mode === 'create') pendingRestoreRef.current = null
  }, [dirty])

  function restoreDraft(draft: KeptCronDraft) {
    setContentRevision(value => value + 1)
    editorGenerationRef.current += 1
    setUnconfirmedWrite(false)
    setEditRevision(draft.mode === 'edit' ? { id: draft.jobId!, revision: draft.revision! } : null)
    setSelectedJobId(draft.jobId)
    setPrompt(draft.prompt)
    setCadence(draft.cadence)
    setMaximumDuration(draft.maximumDuration)
    setIsolated(draft.isolated)
    setOneShot(draft.oneShot)
    setNodeId(draft.nodeId)
    setNextRun(draft.nextRun)
    setNextRunEdited(draft.nextRunEdited)
    setScheduleKind(draft.scheduleKind)
    setLocalTime(draft.localTime)
    setWeekdays(draft.weekdays)
    setDestination(draft.destination)
    setPromptEdited(true)
    setSaveAttempted(false)
    setSelection(draft.selection)
    defaultSelectionOnCatalog.current = false
    setHistoryJobId(null)
    setFormMode(draft.mode)
    setDirty(true)
    setNotice('Your unsaved changes were kept while you were away. Save the job, or choose another to discard them.')
  }

  // A requested run history opens once its job is listed (the first load after the request, or at once).
  const shownHistoryToken = useRef<number | null>(null)
  useEffect(() => {
    if (!showHistory || shownHistoryToken.current === showHistory.token || !jobs.some((job) => job.id === showHistory.jobId)) return
    shownHistoryToken.current = showHistory.token
    setHistoryJobId(showHistory.jobId)
    // On a phone the frame may be showing the job list (nothing was selected): the history is the content to show.
    setContentRevision((count) => count + 1)
    onHistoryShown?.()
  }, [jobs, onHistoryShown, showHistory])

  // Back to schedule: the keyboard position returns to the control that opened the history.
  const returnFromHistory = useRef(false)
  function closeHistory() {
    returnFromHistory.current = true
    // Opened from a notification, the history's job may not be the one in the editor: Back shows that job's schedule,
    // unless an unsaved draft of another job is waiting there.
    if (historyJob && selectedJobId !== historyJob.id && !draftAtRisk) openEdit(historyJob)
    else setHistoryJobId(null)
  }
  useEffect(() => {
    if (historyJobId !== null || !returnFromHistory.current) return
    returnFromHistory.current = false
    document.getElementById('cron-run-history')?.focus()
  }, [historyJobId])

  // The open job was saved elsewhere (another tab, the agent's schedule tool). An untouched form follows it; edits are
  // kept, and replace that change only once the person says so (the notice above the form).
  const changedElsewhere = formMode === 'edit' && !saving && !unconfirmedWrite && selectedJob !== null
    && editRevision?.id === selectedJob.id && selectedJob.revision > editRevision.revision
  const followSaved = changedElsewhere && !dirty && historyJobId === null
  useEffect(() => {
    if (followSaved && selectedJob) openEdit(selectedJob)
    // The change is what opens it again, not a new openEdit.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [followSaved])

  // A saved-away edit still needs protection while we check its job revision.
  // A confirmed New job takes its place even if that read returns much later.
  function chooseCreate() {
    confirmDiscard(draftAtRisk || pendingRestoreRef.current !== null, openCreate)
  }

  const requestCreate = useStableCallback(() => {
    // Without an agent or a provider the rail's disabled button and its note explain why nothing opened.
    if (agent && eligibleProviders.length > 0) chooseCreate()
    onCreateHandled?.()
  })
  useEffect(() => { if (createRequested) requestCreate() }, [createRequested, requestCreate])

  function openCreate() {
    pendingRestoreRef.current = null
    setContentRevision(value => value + 1)
    setJobQuery('')
    editorGenerationRef.current += 1
    setUnconfirmedWrite(false)
    setEditRevision(null)
    const provider = eligibleProviders.find((item) => item.isDefaultChat) ?? eligibleProviders[0]
    setSelectedJobId(null)
    setPrompt('')
    setCadence(durationParts(DEFAULT_CADENCE_SECONDS))
    setMaximumDuration({ days: 0, hours: 1, minutes: 0, seconds: 0 })
    setIsolated(false)
    setOneShot(false)
    setNodeId(null)
    setNextRun('')
    setNextRunEdited(false)
    setScheduleKind('interval')
    setLocalTime('09:00')
    setWeekdays(CRON_WEEKDAYS)
    setDestination('none')
    setHistoryJobId(null)
    setDirty(false)
    setPromptEdited(false)
    setSaveAttempted(false)
    setSelection(provider ? { providerId: provider.id, model: provider.model, reasoningEffort: null } : null)
    defaultSelectionOnCatalog.current = Boolean(provider)
    setFormMode('create')
    setError(null)
    setNotice(null)
  }

  function openEdit(job: CronJob) {
    editorGenerationRef.current += 1
    setUnconfirmedWrite(false)
    setEditRevision(captureEditRevision(job))
    setSelectedJobId(job.id)
    setPrompt(job.prompt)
    setCadence(durationParts(job.intervalSeconds))
    setMaximumDuration(durationParts(job.maxRunDurationSeconds))
    setIsolated(job.isolated)
    setOneShot(job.oneShot)
    setNodeId(job.nodeId ?? null)
    setNextRun('')
    setNextRunEdited(false)
    setScheduleKind(job.localTime && job.weekdays ? 'calendar' : 'interval')
    setLocalTime(job.localTime ?? '09:00')
    setWeekdays(job.weekdays ?? CRON_WEEKDAYS)
    setDestination(destinationOf(job))
    setHistoryJobId(null)
    setDirty(false)
    setPromptEdited(false)
    setSaveAttempted(false)
    setSelection({
      providerId: job.providerId,
      model: job.selectedModel,
      reasoningEffort: job.reasoningEffort,
    })
    defaultSelectionOnCatalog.current = false
    setFormMode(job.kind === 'heartbeat' ? 'heartbeat' : 'edit')
    setError(null)
    setNotice(null)
  }

  function chooseProvider(providerId: string) {
    const provider = eligibleProviders.find((item) => item.id === providerId)
    setSelection(provider ? {
      providerId: provider.id,
      model: provider.model,
      reasoningEffort: null,
    } : null)
    defaultSelectionOnCatalog.current = Boolean(provider)
    setError(null)
  }

  function chooseModel(modelId: string) {
    if (!catalog || catalog.availability !== 'available') return
    const model = catalog.models.find((item) => item.id === modelId)
    if (!model || !selection) return
    setSelection({
      providerId: selection.providerId,
      model: model.id,
      reasoningEffort: null,
    })
    setError(null)
  }

  async function refreshJobs(agentId: string, agentGeneration: number): Promise<boolean> {
    if (!cronAgentRequestIsCurrent(
      agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
      return false
    }
    const isCurrent = latestRequestGuard(loadGenerationRef)
    let loaded: CronJob[]
    try {
      loaded = decodeCronJobs(await request<unknown>(`/api/agents/${encodeURIComponent(agentId)}/cron-jobs`), agentId)
    } catch (reason) {
      // A poll may replace this refresh while it is in flight. Its older
      // failure must not overwrite the result of that newer read.
      if (!isCurrent() || !cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) return false
      throw reason
    }
    if (!cronAgentRequestIsCurrent(
      agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
      return false
    }
    if (isCurrent()) {
      setJobs(current => mergeCronJobSnapshot(current, loaded))
      setLoadError(null)
      setLoading(false)
    }
    return true
  }

  async function refreshAfterMutation(agentId: string, agentGeneration: number, success: string) {
    // A successful write and a failed read are different outcomes. Preserve the
    // accepted identity/revision and success receipt; never suggest repeating a
    // schedule creation merely because its follow-up list request failed.
    try {
      await refreshJobs(agentId, agentGeneration)
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        const detail = reason instanceof Error ? reason.message : 'Scheduled jobs could not be loaded.'
        setLoadError(`${success} The job list could not be refreshed: ${detail}`)
      }
    }
  }

  async function save(event: FormEvent) {
    event.preventDefault()
    if (!agent || busy || unconfirmedWrite || (selectedJob && cronJobIsActive(selectedJob))) return
    if (formMode === 'edit' && !editRevision) return
    if (formError || !selection) {
      setSaveAttempted(true)
      setError(formError ?? 'Select a provider and model.')
      const targetId = promptError
        ? 'cron-prompt'
        : cadenceError
          ? 'cron-cadence-days'
          : calendarError
            ? invalidTime ? 'cron-local-time' : 'cron-day-0'
          : nextRunError
            ? 'cron-next-run'
          : maximumDurationError
            ? 'cron-duration-days'
            : selectionErrorTarget
      window.requestAnimationFrame(() => document.getElementById(targetId)?.focus())
      return
    }
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    const editorGeneration = editorGenerationRef.current
    const draftGeneration = draftGenerationRef.current
    // The API requires an interval even for a calendar. A partial edit of the
    // hidden interval must neither prevent saving nor overwrite its stored value.
    const intervalSeconds = calendar ? selectedJob?.intervalSeconds ?? DEFAULT_CADENCE_SECONDS : durationSeconds(cadence)!
    const maxRunDurationSeconds = durationSeconds(maximumDuration)!
    // Checked against the clock of this click: the render's check may be older than the minute the time names.
    const chosenNextRun = nextRunEdited && !calendar ? validateCronNextRun(nextRun, Date.now()) : null
    if (chosenNextRun?.error) {
      setSaveAttempted(true)
      setError(chosenNextRun.error)
      window.requestAnimationFrame(() => document.getElementById('cron-next-run')?.focus())
      return
    }
    const nextRunAt = chosenNextRun?.instant ?? null
    const body = {
      prompt,
      intervalSeconds,
      maxRunDurationSeconds,
      isolated,
      oneShot,
      ...nodeWriteField(nodeId, formMode === 'edit' ? selectedJob?.nodeId ?? null : null),
      providerId: selection.providerId,
      model: selection.model,
      reasoningEffort: selection.reasoningEffort,
      expectedRevision: formMode === 'edit' ? editRevision!.revision : null,
      ...(nextRunAt ? { nextRunAt } : {}),
      schedule: scheduleKind,
      ...(calendar ? { localTime, weekdays } : {}),
      // An edit names the destination in full (a chosen channel, else where the job was created or nowhere); a new job
      // has no origin, so only a chosen channel is sent.
      ...(formMode === 'edit'
        ? { deliverToOrigin: destination === 'origin', deliveryBindingId: destinationBinding(destination) }
        : destinationBinding(destination) ? { deliveryBindingId: destinationBinding(destination) } : {}),
    }
    loadGenerationRef.current += 1
    setSaving(true)
    setError(null)
    setNotice(null)
    try {
      const receipt: { value: ApiResponseAcknowledgement | null } = { value: null }
      let received = false
      let recoveredReceipt = false
      let recoveryJobs: CronJob[] | null = null
      let recoveryGeneration: number | null = null
      let saved: CronJob
      const expectedWriteRevision = formMode === 'edit' ? editRevision!.revision + 1 : 0
      try {
        const value = await request<unknown>(formMode === 'edit'
          ? `/api/cron-jobs/${encodeURIComponent(editRevision!.id)}`
          : `/api/agents/${encodeURIComponent(agentId)}/cron-jobs`, jsonRequest(body, formMode === 'edit' ? 'PUT' : 'POST'),
        acknowledgement => { receipt.value = acknowledgement })
        received = true
        let expectedId = formMode === 'edit' ? editRevision!.id : undefined
        if (formMode === 'create' && receipt.value?.status === 201 && receipt.value.location !== null) {
          const location = acknowledgedCronJobPath(receipt.value.location)
          if (!location) throw new Error('The created job resource URL was not an owned Cron identity.')
          expectedId = location.split('/').at(-1)
        }
        saved = decodeCronJob(value, agentId, expectedId, expectedWriteRevision)
      } catch (cause) {
        if (!received && !(cause instanceof AcknowledgedResponseError)) throw cause
        if (!cronAgentRequestIsCurrent(
          agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) return
        const acknowledgement = receipt.value ?? (cause instanceof AcknowledgedResponseError ? cause : null)
        const path = formMode === 'edit'
          ? `/api/cron-jobs/${encodeURIComponent(editRevision!.id)}`
          : acknowledgement?.status === 201 ? acknowledgedCronJobPath(acknowledgement.location) : null
        let confirmed: CronJob | null = null
        let confirmationFailure: string | null = null
        if (path) {
          try {
            recoveryGeneration = ++loadGenerationRef.current
            // Location identifies the resource. The supplied API reads jobs
            // through this agent-scoped list, not a per-job GET endpoint.
            const loaded = decodeCronJobs(await request<unknown>(`/api/agents/${encodeURIComponent(agentId)}/cron-jobs`), agentId)
            const id = path.split('/').at(-1)!
            recoveryJobs = loaded
            confirmed = decodeCronJob(loaded.find(job => job.id === id), agentId, id, expectedWriteRevision)
          } catch (failure) {
            confirmationFailure = failure instanceof Error ? failure.message : 'The canonical job could not be read.'
          }
        }
        if (!confirmed) {
          const message = `Scheduled job ${formMode === 'edit' ? 'update' : 'creation'} was acknowledged, but its identity or current revision could not be verified. Review the refreshed job list and select the intended job before saving again.${confirmationFailure ? ` Readback failed: ${confirmationFailure}` : ''}`
          if (editorGeneration === editorGenerationRef.current && cronAgentRequestIsCurrent(
            agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
            if (formMode === 'create' && draftGeneration === draftGenerationRef.current) {
              setFormMode('closed'); setPrompt(''); setEditRevision(null); setSelectedJobId(null)
            } else setUnconfirmedWrite(true)
            setError(message)
          }
          // Cache publication is not permission to rebase the retained draft.
          // A later external revision remains visible, without becoming this
          // editor's expectedRevision for another full write.
          if (recoveryJobs && recoveryGeneration === loadGenerationRef.current && cronAgentRequestIsCurrent(
            agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current))
            setJobs(current => mergeCronJobSnapshot(current, recoveryJobs!))
          if (!path) await refreshAfterMutation(agentId, agentGeneration, message)
          else if (recoveryGeneration === loadGenerationRef.current && cronAgentRequestIsCurrent(
            agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current))
            setLoadError(`The acknowledged job could not be reconciled from its agent's list: ${confirmationFailure ?? 'Its identity was unavailable.'}`)
          return
        }
        saved = confirmed
        recoveredReceipt = true
      }
      if (!cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) return
      if (recoveryJobs && recoveryGeneration === loadGenerationRef.current) {
        setJobs(current => mergeCronJobSnapshot(current, recoveryJobs!))
        jobsRef.current = recoveryJobs
        setLoadError(null)
      } else setJobs((current) => current.some((job) => job.id === saved.id)
        ? current.map((job) => job.id === saved.id && job.revision <= saved.revision ? saved : job)
        : [...current, saved])
      const success = (formMode === 'edit' ? 'Scheduled job updated.' : 'Scheduled job created.')
        + (recoveredReceipt ? ' The initial receipt was invalid or unreadable; the saved job was verified by its resource identity.' : '')
      if (editorGeneration === editorGenerationRef.current) {
        if (draftGeneration === draftGenerationRef.current) {
          openEdit(saved)
          setNotice(success)
        } else {
          setEditRevision(captureEditRevision(saved))
          setSelectedJobId(saved.id)
          setFormMode('edit')
          setNotice(`${success} Newer edits remain unsaved.`)
        }
      }
      if (!recoveredReceipt) await refreshAfterMutation(agentId, agentGeneration, success)
    } catch (reason) {
      if (editorGeneration === editorGenerationRef.current && cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : 'Scheduled job could not be saved.')
        // The job may have changed elsewhere: reading it now shows that above the form, not at the next poll.
        if (reason instanceof ApiError && reason.status === 409) await refreshJobs(agentId, agentGeneration).catch(() => {})
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setSaving(false)
        setLoading(false)
      }
    }
  }

  async function runNow(job: CronJob) {
    if (busy || !agent) return
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    loadGenerationRef.current += 1
    setMutation({ jobId: job.id, action: 'run' })
    setError(null)
    setNotice(null)
    try {
      await request(`/api/cron-jobs/${encodeURIComponent(job.id)}/run`, { method: 'POST' })
      if (!cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) return
      const success = job.oneShot
        ? 'Run requested. It starts within a few seconds; this one-shot job is removed 3 days after it finishes.'
        : 'Run requested. It starts within a few seconds; the schedule is unchanged.'
      setNotice(success)
      await refreshAfterMutation(agentId, agentGeneration, success)
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : 'The run could not be requested.')
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setMutation(null)
        setLoading(false)
      }
    }
  }

  async function setPaused(job: CronJob, paused: boolean) {
    if (busy || !agent) return
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    loadGenerationRef.current += 1
    setMutation({ jobId: job.id, action: paused ? 'pause' : 'resume' })
    setError(null)
    setNotice(null)
    try {
      await request(`/api/cron-jobs/${encodeURIComponent(job.id)}/${paused ? 'pause' : 'resume'}`, { method: 'POST' })
      if (!cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) return
      const success = paused
        ? 'Job paused. Nothing runs until it is resumed; a run in progress finishes.'
        : 'Job resumed. Runs missed while it was paused are skipped.'
      setNotice(success)
      await refreshAfterMutation(agentId, agentGeneration, success)
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : paused ? 'The job could not be paused.' : 'The job could not be resumed.')
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setMutation(null)
        setLoading(false)
      }
    }
  }

  async function cancel(job: CronJob) {
    if (busy || !agent) return
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    loadGenerationRef.current += 1
    setMutation({ jobId: job.id, action: 'cancel' })
    setError(null)
    setNotice(null)
    try {
      await request(`/api/cron-jobs/${encodeURIComponent(job.id)}/cancel`, { method: 'POST' })
      if (!cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) return
      const success = job.oneShot
        ? 'Cancellation requested for the one-shot job. No recurring cadence is created.'
        : 'Cancellation requested. Future cadence remains active.'
      setNotice(success)
      await refreshAfterMutation(agentId, agentGeneration, success)
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : 'Scheduled run could not be cancelled.')
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setMutation(null)
        setLoading(false)
      }
    }
  }

  async function remove(job: CronJob) {
    if (busy || !agent) return
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    const editorGeneration = editorGenerationRef.current
    loadGenerationRef.current += 1
    setMutation({ jobId: job.id, action: 'delete' })
    setError(null)
    setNotice(null)
    try {
      await request(`/api/cron-jobs/${encodeURIComponent(job.id)}`, { method: 'DELETE' })
      if (!cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) return
      setJobs((current) => current.filter((item) => item.id !== job.id))
      if (editorGeneration === editorGenerationRef.current && selectedJobIdRef.current === job.id) {
        editorGenerationRef.current += 1
        setSelectedJobId(null)
        setFormMode('closed')
        setDirty(false)
      }
      const success = 'Scheduled job and its execution history deleted.'
      setNotice(success)
      await refreshAfterMutation(agentId, agentGeneration, success)
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : 'Scheduled job could not be deleted.')
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setMutation(null)
        setLoading(false)
      }
    }
  }

  // A form this long keeps its place: with the control gone, focus stays in its section instead of the first field.
  const inPlace = { formField: false } as const
  return (
    <>{discardDialog}<WorkspaceFrame
      labelledBy="cron-title"
      railLabel="Cron jobs"
      contentRevision={contentRevision}
      feedback={(loadError || error || notice) && <>
        {loadError && <div className="error workspace-feedback" role="alert">
          <span>{loadError}</span>
          <button disabled={loading} onClick={keepFocusInSection(async () => { await pollRef.current?.refreshNow() })} type="button">
            {loading ? 'Refreshing…' : 'Retry loading jobs'}
          </button>
        </div>}
        {error && <p className="error workspace-feedback" role="alert">{error}</p>}
        {notice && <p className="workspace-success workspace-feedback" role="status">{notice}</p>}
      </>}
      selectionEmpty={formMode === 'closed' && historyJobId === null}
      view="cron"
      rail={(
      <WorkspaceRail label="Cron jobs">
        <WorkspaceHeader
          actions={<CountBadge count={jobs.length} label={`${jobs.length} cron ${jobs.length === 1 ? 'job' : 'jobs'}`} />}
          eyebrow={agents && onSelectAgent ? 'Scheduled prompts' : agent ? `Agent · ${agent.name}` : 'No agent selected'}
          title="Cron jobs"
          titleId="cron-title"
        />
        {agents && onSelectAgent && <AgentSelector agents={agents} id="cron-agent" loading={loadingAgents} onSelect={onSelectAgent} selectedAgentId={agent?.id ?? null} />}
        <button aria-describedby={agent && eligibleProviders.length === 0 ? 'cron-provider-required' : undefined} className="rail-action" disabled={!agent || eligibleProviders.length === 0} onClick={chooseCreate} type="button">
          <span className="rail-action-icon" aria-hidden="true"><Icon name="plus" /></span>
          <span><strong>Add cron job</strong><small>Schedule an agent prompt</small></span>
          <span className="row-arrow" aria-hidden="true">›</span>
        </button>
        {agent && eligibleProviders.length === 0 && <p className="muted setup-hint" id="cron-provider-required">
          Connect your own Codex or Claude Code in <button className="link-button" type="button" onClick={() => openSetup('account')}>Account → Providers</button>
          {administrator ? <>, or enable a shared chat-capable provider in <button className="link-button" type="button" onClick={() => openSetup('connections')}>Settings</button>, </>
            : ', or ask an Administrator to set up a shared chat service, '}before scheduling jobs.
        </p>}
        {agent && (jobs.length > 1 || jobQuery) && <div className="cron-job-search">
          <label htmlFor="cron-job-search">Find a job</label>
          <input id="cron-job-search" type="search" maxLength={500} value={jobQuery}
            onChange={event => setJobQuery(event.target.value)} placeholder="Prompt or status" />
        </div>}
        <div className={workspaceClasses.list} aria-busy={loading}>
          {!agent && (agentsLoadFailed
            ? <WorkspaceEmptyState description="The agent list could not be read. Check your connection and choose Retry loading agents." headingLevel="h3" title="Agents could not be loaded" />
            : <WorkspaceEmptyState description="Create an agent to manage its cron jobs." headingLevel="h3" title="No agent selected"><button onClick={onOpenAgents} type="button">Go to Agents</button></WorkspaceEmptyState>)}
          {agent && loading && jobs.length === 0 && <p className="muted" role="status">Loading cron jobs…</p>}
          {agent && !loading && !loadError && jobs.length === 0 && <p className="muted">No cron jobs yet.</p>}
          {searchTerm && jobs.length > 0 && <p className="muted" role="status">{visibleJobs.length === 0
            ? 'No jobs match this search.' : `Showing ${visibleJobs.length} of ${jobs.length} jobs`}</p>}
          {visibleJobs.map((job) => (
            <button aria-current={job.id === (historyJobId ?? selectedJobId) ? 'true' : undefined} className={`${workspaceClasses.row} cron-job-row`} key={job.id} onClick={() => confirmDiscard(draftAtRisk, () => openEdit(job))} type="button">
              <span><strong>{job.kind === 'heartbeat' ? 'Heartbeat' : cronPromptPreview(job.prompt)}</strong><small>{cronJobStatus(job)}</small><small>{cronScheduleSummary(job, rowNextRun)}{job.node?.id ? ` · on ${nodeOptionLabel(job.node)}` : ''}</small></span>
            </button>
          ))}
        </div>
      </WorkspaceRail>
      )}
    >
      <WorkspaceContent label="Cron job editor">
        {historyJob?.conversationId ? (
          <div className="cron-history" onClick={catchDroppedFocus}>
            <SubagentTranscript active assistantName={agent?.name ?? null} back={closeHistory} coding={false}
              conversationId={historyJob.conversationId} details={{ title: historyJob.kind === 'heartbeat' ? 'Heartbeat' : cronPromptPreview(historyJob.prompt, 60), status: null, error: null, waiting: 'unknown' }}
              expandReasoningBlocks={false} expandTools={false} key={historyJob.conversationId} showInjections={false} subject={RUN_HISTORY}
              summary={<CronRunList job={historyJob} request={request} />} />
            <p className="subagent-read-only" role="note">{historyJob.kind === 'heartbeat'
              ? 'The beats of the last 30 days, oldest first, and the last report. Each one started fresh. Change the heartbeat in the agent’s settings.'
              : 'Every run of this job, oldest first. It takes no messages here, except the answer to a question it asked; change its prompt or schedule under Back to schedule.'}</p>
          </div>
        ) : loading && jobs.length === 0 && formMode === 'closed' ? (
          <WorkspaceEmptyState description="Getting the schedules for this agent." title="Loading cron jobs…" />
        ) : formMode === 'closed' && agent && !jobs.length && !loadError && eligibleProviders.length > 0 ? (
          <WorkspaceEmptyState title="No cron job selected" description="Have this agent run a prompt once or repeat it at a time you choose.">
            <button onClick={chooseCreate} type="button"><Icon name="clock" />Schedule a prompt</button>
          </WorkspaceEmptyState>
        ) : formMode === 'heartbeat' ? selectedJob && (
          <>
            <WorkspaceHeader
              actions={<>
                {cronJobIsActive(selectedJob) && <button className="secondary-button" disabled={busy || Boolean(selectedJob.lastRun?.cancellationRequestedAt)} onClick={() => void keepingFocus(cancel, inPlace)(selectedJob)} type="button">{selectedAction === 'cancel' || selectedJob.lastRun?.cancellationRequestedAt ? 'Cancelling…' : 'Cancel run'}</button>}
                <button onClick={() => openAgentHeartbeat(selectedJob.agentId)} type="button">Open agent settings</button>
              </>}
              eyebrow={cronJobStatus(selectedJob)}
              meta={cronNextRunText(selectedJob, (value) => formatCronTimeWithInstance(value, selectedJob.instanceTimeZone))}
              title="Heartbeat"
            />
            <WorkspaceBody className="cron-editor-body">
              <section aria-labelledby="cron-heartbeat-title" className={workspaceClasses.surface}>
                <WorkspaceSurfaceHeader description={`${agent?.name ?? 'The agent'} checks this by itself and reports only when there is news. It is changed in the agent’s settings, not here.`}
                  meta={cronCadenceText(selectedJob)} title="Prompt" titleId="cron-heartbeat-title" />
                <pre className="cron-heartbeat-prompt" tabIndex={0}>{selectedJob.prompt}</pre>
                <p className="muted">{selectedJob.providerName} · {selectedJob.selectedModel}{selectedJob.reasoningEffort ? ` · ${selectedJob.reasoningEffort}` : ''}</p>
              </section>
              <section aria-labelledby="cron-last-run-title" className={`${workspaceClasses.surface} cron-last-run`}>
                <WorkspaceSurfaceHeader
                  actions={<>
                    {selectedJob.lastRun && <span className={`job-status ${selectedJob.lastRun.status}`}>{selectedJob.lastRun.timedOutAt ? 'timed out' : selectedJob.lastRun.status}</span>}
                    {selectedJob.conversationId && selectedJob.lastRun && <button className="secondary-button" id="cron-run-history" onClick={() => setHistoryJobId(selectedJob.id)} type="button">Run history</button>}
                  </>}
                  description={selectedJob.lastRun ? <>Started {formatCronTime(selectedJob.lastRun.startedAt ?? selectedJob.lastRun.scheduledFor)}</> : 'No beat has run yet.'}
                  title="Latest run"
                  titleId="cron-last-run-title"
                />
                {selectedJob.held === 'provider' && !selectedJob.pausedAt && <p className="job-error">On hold: its provider is disabled or no longer used for chat.</p>}
                {selectedJob.lastRun?.error && <p className="job-error">{selectedJob.lastRun.error}</p>}
                <p className="muted cron-delivery">{cronDestinationText(selectedJob)}</p>
                {selectedJob.lastRun && cronDeliveryText(selectedJob.lastRun, true) && <p className="muted cron-delivery">{cronDeliveryText(selectedJob.lastRun, true)}</p>}
              </section>
            </WorkspaceBody>
          </>
        ) : formMode === 'closed' ? (
          <WorkspaceEmptyState
            description={agent ? 'Choose a job or add one from the list.' : agentsLoadFailed ? 'The agent list could not be read. Check your connection and choose Retry loading agents.' : 'Create an agent in Agents first.'}
            title={agent ? 'No cron job selected' : agentsLoadFailed ? 'Agents could not be loaded' : 'No agent selected'}
          />
        ) : (
          <form className="cron-editor" noValidate onChangeCapture={() => { draftGenerationRef.current += 1; setNotice(null); setDirty(true) }} onSubmit={(event) => void keepingFocus(save, inPlace)(event)}>
            <WorkspaceHeader
              actions={<>
                {selectedJob && cronJobIsActive(selectedJob) && <button disabled={busy || Boolean(selectedJob.lastRun?.cancellationRequestedAt)} onClick={() => void keepingFocus(cancel, inPlace)(selectedJob)} type="button">{selectedAction === 'cancel' || selectedJob.lastRun?.cancellationRequestedAt ? 'Cancelling…' : 'Cancel run'}</button>}
                <button aria-describedby={selectedJob && cronJobIsActive(selectedJob) ? 'cron-active-note' : undefined} disabled={busy || unconfirmedWrite || Boolean(selectedJob && cronJobIsActive(selectedJob))} type="submit">{saving ? 'Saving…' : 'Save job'}</button>
              </>}
              eyebrow={formMode === 'create' ? 'New schedule' : selectedJob ? cronJobStatus(selectedJob) : 'Schedule unavailable'}
              meta={selectedJob ? cronNextRunText(selectedJob, (value) => formatCronTimeWithInstance(value, selectedJob.instanceTimeZone)) : undefined}
              title={formMode === 'create' ? 'Add cron job' : 'Edit cron job'}
            />
            <WorkspaceBody className="cron-editor-body with-prompt">
              {changedElsewhere && dirty && <section aria-label="Changed elsewhere" className="warning-notice" onClick={catchDroppedFocus}>
                <p role="alert">This job was changed elsewhere after you opened it, so saving your edits is refused. They are kept here.</p>
                <div className="settings-actions">
                  <button onClick={() => { setEditRevision(captureEditRevision(selectedJob)); setError(null); document.getElementById('cron-prompt')?.focus() }} type="button">Keep my edits and replace that change</button>
                  <button className="secondary-button" onClick={() => { openEdit(selectedJob); document.getElementById('cron-prompt')?.focus() }} type="button">Discard my edits and show it</button>
                </div>
              </section>}
              {selectedJob && cronJobIsActive(selectedJob) && <p className="muted" id="cron-active-note">A run of this job is queued or in progress. Changes can be saved, and the job deleted, after it finishes or is cancelled.</p>}
              {selectedJob && <section aria-labelledby="cron-last-run-title" className={`${workspaceClasses.surface} cron-last-run`}>
                <WorkspaceSurfaceHeader
                  actions={<>
                    {selectedJob.lastRun && <span className={`job-status ${selectedJob.lastRun.status}`}>{selectedJob.lastRun.status === 'running' && selectedJob.lastRun.timedOutAt ? 'timing out' : selectedJob.lastRun.status === 'running' && selectedJob.lastRun.cancellationRequestedAt ? 'cancelling' : selectedJob.lastRun.timedOutAt ? 'timed out' : selectedJob.lastRun.status}</span>}
                    <button aria-describedby={selectedJob.held === 'provider' ? 'cron-held-note' : selectedJob.pausedAt ? 'cron-paused-note' : dirty ? 'cron-saved-note' : undefined} className="secondary-button" disabled={busy || cronJobIsActive(selectedJob) || selectedJob.pending || Boolean(selectedJob.oneShotAdmitted) || selectedJob.held === 'provider' || Boolean(selectedJob.pausedAt)} onClick={() => void keepingFocus(runNow, inPlace)(selectedJob)} title={selectedJob.pausedAt ? 'Resume the job to run it' : selectedJob.oneShot ? 'Run the saved job now instead of at its scheduled time' : 'Run the saved job once without changing the schedule'} type="button">{selectedAction === 'run' ? 'Requesting run…' : 'Run now'}</button>
                    {!selectedJob.oneShotAdmitted && <button aria-pressed={Boolean(selectedJob.pausedAt)} className="secondary-button" disabled={busy} id="cron-pause" onClick={() => void keepingFocus(setPaused, inPlace)(selectedJob, !selectedJob.pausedAt)} title={selectedJob.pausedAt ? 'Runs start again from the next scheduled time' : 'Stops new runs until the job is resumed; nothing is deleted'} type="button">{selectedAction === 'pause' ? 'Pausing…' : selectedAction === 'resume' ? 'Resuming…' : selectedJob.pausedAt ? 'Resume' : 'Pause'}</button>}
                    {selectedJob.conversationId && selectedJob.lastRun && <button className="secondary-button" id="cron-run-history" onClick={() => setHistoryJobId(selectedJob.id)} type="button">Run history</button>}
                  </>}
                  description={selectedJob.lastRun ? <>Scheduled {formatCronTime(selectedJob.lastRun.scheduledFor)}</> : 'This job has not run yet.'}
                  title="Latest run"
                  titleId="cron-last-run-title"
                />
                {dirty && <p className="muted" id="cron-saved-note">Run now uses the saved job. Save your changes first to include them.</p>}
                {selectedJob.held === 'provider' && <p className="job-error" id="cron-held-note">On hold: this job’s provider is disabled or no longer used for chat. Enable it or choose another provider below and save the job.</p>}
                {selectedJob.lastRun && <dl className="job-metadata"><div><dt>Started</dt><dd>{selectedJob.lastRun.startedAt ? formatCronTime(selectedJob.lastRun.startedAt) : 'Waiting'}</dd></div><div><dt>Completed</dt><dd>{selectedJob.lastRun.completedAt ? formatCronTime(selectedJob.lastRun.completedAt) : 'Not yet'}</dd></div></dl>}
                {selectedJob.lastRun?.error && <p className="job-error">{selectedJob.lastRun.error}</p>}
                {selectedJob.pausedAt && <p className="muted" id="cron-paused-note">Paused {formatCronTime(selectedJob.pausedAt)}. No runs start until it is resumed.</p>}
                <p className="muted cron-delivery">{cronDestinationText(selectedJob)}</p>
                {selectedJob.lastRun && cronDeliveryText(selectedJob.lastRun, cronJobDelivers(selectedJob)) && <p className="muted cron-delivery">{cronDeliveryText(selectedJob.lastRun, cronJobDelivers(selectedJob))}</p>}
              </section>}
              <section aria-labelledby="cron-prompt-title" className={`${workspaceClasses.surface} editor-prompt`}>
                <WorkspaceSurfaceHeader description="Sent as a user turn in this job’s private execution history." meta={`${prompt.length.toLocaleString()} / 20,000`} title="Prompt" titleId="cron-prompt-title" />
                <label className="visually-hidden" htmlFor="cron-prompt">Scheduled prompt</label>
                <textarea aria-describedby={shownPromptError ? 'cron-prompt-error' : undefined} aria-invalid={Boolean(shownPromptError)} id="cron-prompt" maxLength={20_000} required rows={10} value={prompt} onChange={(event) => { setPrompt(event.target.value); setPromptEdited(true); setError(null) }} />
                {shownPromptError && <small className="field-error" id="cron-prompt-error">{shownPromptError}</small>}
              </section>
              <section aria-labelledby="cron-provider-title" className={`${workspaceClasses.surface} cron-provider-controls`}>
                <WorkspaceSurfaceHeader description="Provider, model, and thinking are snapshotted when each run is queued." title="Provider" titleId="cron-provider-title" />
                <label>Provider<select aria-describedby={selectionError ? 'cron-provider-error' : undefined} aria-invalid={selectionError !== null && selectionErrorTarget === 'cron-provider'} disabled={saving} id="cron-provider" value={selection?.providerId ?? ''} onChange={(event) => chooseProvider(event.target.value)}><option disabled value="">Select provider</option>{selection && !eligibleProviders.some((provider) => provider.id === selection.providerId) && <option value={selection.providerId}>{providers.find((provider) => provider.id === selection.providerId)?.name ?? selectedJob?.providerName ?? 'Saved provider'} (unavailable)</option>}{eligibleProviders.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}</select></label>
                <label>Model<select aria-describedby={selectionError ? 'cron-provider-error' : undefined} aria-invalid={selectionError !== null && selectionErrorTarget === 'cron-model'} disabled={saving || catalogLoading || catalog?.availability !== 'available'} id="cron-model" value={selection?.model ?? ''} onChange={(event) => chooseModel(event.target.value)}>{selection && !selectedModel && <option value={selection.model}>{selection.model}{catalogLoading ? ' (loading…)' : ' (unavailable)'}</option>}{catalog?.availability === 'available' && catalog.models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}</select></label>
                <label>Thinking<select aria-describedby={selectionError ? 'cron-provider-error' : undefined} aria-invalid={selectionError !== null && selectionErrorTarget === 'cron-thinking'} disabled={saving || !selectedModel?.supportedReasoningEfforts?.length} id="cron-thinking" value={selection?.reasoningEffort ?? ''} onChange={(event) => { if (selection) setSelection({ ...selection, reasoningEffort: event.target.value || null }); setError(null) }}><option value="">Provider default</option>{selectedModel?.supportedReasoningEfforts?.map((effort) => <option key={effort} value={effort}>{effort}</option>)}</select></label>
                {selectionLoading && <small className="muted" role="status">Loading provider models…</small>}
                {selectionError && <small className="field-error" id="cron-provider-error">{selectionError}</small>}
                {selection && selectionError && catalog?.availability !== 'available' && <button type="button" disabled={saving}
                  onClick={() => { document.getElementById('cron-provider')?.focus(); setCatalogAttempt(value => value + 1) }}>Retry models</button>}
              </section>
              <section aria-labelledby="cron-node-title" className={workspaceClasses.surface}>
                <WorkspaceSurfaceHeader description="Where this job’s commands and file tools execute." title="Node" titleId="cron-node-title" />
                <NodeSelectField assignment={{ nodeId: selectedJob?.nodeId ?? null, node: selectedJob?.node ?? null }} disabled={saving} id="cron-node" onChange={(value) => { setNodeId(value); draftGenerationRef.current += 1; setNotice(null); setError(null); setDirty(true) }} request={request} value={nodeId} />
              </section>
              <section aria-labelledby="cron-timing-title" className={`${workspaceClasses.surface} cron-timing-controls`} onClick={catchDroppedFocus}>
                <WorkspaceSurfaceHeader description={calendar
                  ? 'Runs at a time of day on the chosen days, by the instance’s clock; the time stays the same across daylight-saving changes.'
                  : 'Runs repeat at the cadence, counted from the next run. Without a next run time, the first run is due one cadence after creation or a cadence change.'} title="Timing" titleId="cron-timing-title" />
                <fieldset className="cron-schedule-kind">
                  <legend>Schedule</legend>
                  <label><input checked={!calendar} disabled={saving} name="cron-schedule-kind" onChange={() => { setScheduleKind('interval'); setError(null) }} type="radio" value="interval" /> Every so often</label>
                  <label><input checked={calendar} disabled={saving} name="cron-schedule-kind" onChange={() => { setScheduleKind('calendar'); setError(null) }} type="radio" value="calendar" /> At a time of day</label>
                </fieldset>
                {calendar && <>
                  <label className="cron-next-run" htmlFor="cron-local-time">Time
                    <input aria-describedby={invalidTime ? 'cron-calendar-error cron-local-time-help' : 'cron-local-time-help'} aria-invalid={invalidTime} disabled={saving} id="cron-local-time" required type="time" value={localTime}
                      onChange={(event) => { setLocalTime(event.target.value); setError(null) }} />
                    <small id="cron-local-time-help">{instanceZone ? `The instance’s time zone (${instanceZone})` : 'The instance’s time zone'}, where the agent reads its clock{instanceZone && browserZone !== instanceZone ? `; your browser is in ${browserZone}` : ''}.</small>
                  </label>
                  <fieldset aria-describedby={noWeekdays && !invalidTime ? 'cron-calendar-error' : undefined} aria-invalid={noWeekdays} className="cron-weekdays">
                    <legend>Days</legend>
                    <div className="cron-weekday-toggles">
                      {CRON_DAY_NAMES.map((name, index) => (
                        <label key={name}><input id={`cron-day-${index}`} aria-label={FULL_DAY_NAMES[index]} checked={(weekdays & (1 << index)) !== 0} disabled={saving} onChange={(event) => { setWeekdays(event.target.checked ? weekdays | (1 << index) : weekdays & ~(1 << index)); setError(null) }} type="checkbox" /><span aria-hidden="true">{name}</span></label>
                      ))}
                    </div>
                    <div className="cron-weekday-shortcuts">
                      <button className="secondary-button" disabled={saving || weekdays === CRON_WEEKDAYS} onClick={() => { setWeekdays(CRON_WEEKDAYS); draftGenerationRef.current += 1; setNotice(null); setError(null); setDirty(true) }} type="button">Weekdays</button>
                      <button className="secondary-button" disabled={saving || weekdays === CRON_EVERY_DAY} onClick={() => { setWeekdays(CRON_EVERY_DAY); draftGenerationRef.current += 1; setNotice(null); setError(null); setDirty(true) }} type="button">Every day</button>
                    </div>
                  </fieldset>
                  {calendarError && <small className="field-error" id="cron-calendar-error">{calendarError}</small>}
                </>}
                {!calendar && <DurationFields errorId={cadenceError ? 'cron-cadence-error' : undefined} id="cron-cadence" label="Run every" value={cadence} onChange={(value) => { setCadence(value); setError(null) }} />}
                {!calendar && cadenceError && <small className="field-error" id="cron-cadence-error">{cadenceError}</small>}
                {!calendar && <label className="cron-next-run" htmlFor="cron-next-run">Next run
                  <input aria-describedby={nextRunError ? 'cron-next-run-error cron-next-run-help' : 'cron-next-run-help'} aria-invalid={Boolean(nextRunError)} disabled={saving || Boolean(selectedJob?.oneShotAdmitted)} id="cron-next-run" type="datetime-local" value={shownNextRun}
                    onChange={(event) => { setNextRun(event.target.value); setNextRunEdited(true); setError(null) }} />
                  <small id="cron-next-run-help">{selectedJob?.oneShotAdmitted ? 'This one-shot job has already run.'
                    : `Your browser’s time zone (${Intl.DateTimeFormat().resolvedOptions().timeZone}). For a daily job at 9:00, set a 1-day cadence and the next 9:00 here.${formMode === 'create' ? ' Empty: one cadence from now.' : ' Changing only the cadence moves it to one cadence from now.'}`}</small>
                </label>}
                {nextRunError && <small className="field-error" id="cron-next-run-error">{nextRunError}</small>}
                <DurationFields errorId={maximumDurationError ? 'cron-duration-error' : undefined} id="cron-duration" label="Maximum run duration" value={maximumDuration} onChange={(value) => { setMaximumDuration(value); setError(null) }} />
                {maximumDurationError && <small className="field-error" id="cron-duration-error">{maximumDurationError}</small>}
                <label className="cron-option-control" htmlFor="cron-isolated">
                  <input aria-describedby="cron-isolated-help" aria-labelledby="cron-isolated-label" checked={isolated} disabled={saving} id="cron-isolated" onChange={(event) => setIsolated(event.target.checked)} type="checkbox" />
                  <span><strong id="cron-isolated-label">Isolated</strong><small id="cron-isolated-help">Start every occurrence with a fresh model context. Prior runs remain available as job history but are not sent to the provider.</small></span>
                </label>
                <label className="cron-option-control" htmlFor="cron-one-shot">
                  <input aria-describedby="cron-one-shot-help" aria-labelledby="cron-one-shot-label" checked={oneShot} disabled={saving} id="cron-one-shot" onChange={(event) => setOneShot(event.target.checked)} type="checkbox" />
                  <span><strong id="cron-one-shot-label">One-shot</strong><small id="cron-one-shot-help">Run once at its first due time. This job and its private execution history are removed 3 days after it finishes.</small></span>
                </label>
                <p className="muted">{oneShot ? calendar ? 'Runs once, at the next chosen day and time.' : 'Cadence is retained only if this job is changed back to recurring before it runs.' : 'A running job never overlaps itself. At most one missed occurrence waits; additional missed occurrences are skipped.'}</p>
              </section>
              <section aria-labelledby="cron-results-title" className={workspaceClasses.surface}>
                <WorkspaceSurfaceHeader description="Where each run’s reply goes. Every run stays in this job’s Run history either way." title="Results" titleId="cron-results-title" />
                {(() => {
                  const origin = formMode === 'edit' ? selectedJob?.origin ?? null : null
                  const chosenId = destinationBinding(destination)
                  const offered = deliveryChannels?.filter((channel) => channel.unavailable === null) ?? []
                  const chosen = offered.find((channel) => channel.id === chosenId) ?? null
                  // The job's current channel, when it is not offered now (disabled, moved): kept, and marked.
                  const saved = formMode === 'edit' && selectedJob?.deliveryBinding && !offered.some((channel) => channel.id === selectedJob.deliveryBinding!.id)
                    ? selectedJob.deliveryBinding : null
                  // The agent's other bindings are listed, unselectable, with why (a forum, a direct message, a voice channel …).
                  const notOffered = deliveryChannels?.filter((channel) => channel.unavailable !== null && channel.id !== saved?.id) ?? []
                  const help = destination === 'origin'
                    ? origin?.kind === 'channel'
                      ? 'The reply is posted in the channel where the job was created. A run that fails repeatedly reports once; a reply of exactly NO_REPLY posts nothing.'
                      : 'The reply appears in the conversation where the job was created, as a scheduled-job notice. A run that fails repeatedly reports once; a reply of exactly NO_REPLY adds nothing.'
                    : chosenId
                      ? `The reply is posted in that channel as one message, at most one every five minutes (only the newest waiting result is posted). A run that fails repeatedly reports once; a reply of exactly NO_REPLY posts nothing.${chosen?.memoryLookupsBlocked ? ` This multi-user channel does not allow memory lookups, so this job’s runs cannot look up the agent’s memory either.${isolated ? '' : ' A continuous job keeps its earlier runs’ replies in its history, and a run can repeat them there; choose Isolated to start every run fresh.'}` : ''}`
                      : origin?.kind === 'voice'
                        ? 'Every run stays in Run history. This job was created in a voice session, which scheduled results are never spoken into.'
                        : 'Every run stays in Run history; nothing is posted anywhere.'
                  return <>
                    <label className="cron-destination" htmlFor="cron-destination">Deliver results to
                      <select aria-describedby={notOffered.length > 0 ? 'cron-destination-help cron-destination-not-offered' : 'cron-destination-help'} disabled={saving} id="cron-destination" value={destination}
                        onChange={(event) => { setDestination(event.target.value as CronDestination); setError(null) }}>
                        <option value="none">Nowhere (Run history only)</option>
                        {origin && origin.kind !== 'voice' && <option value="origin">Where it was created: {cronOriginName(selectedJob!)}{origin.available ? '' : ' (unreachable)'}</option>}
                        {saved && <option value={`binding:${saved.id}`}>{cronChannelLabel(saved)} (unavailable)</option>}
                        {offered.map((channel) => <option key={channel.id} value={`binding:${channel.id}`}>{cronChannelLabel(channel)}</option>)}
                        {notOffered.map((channel) => <option disabled key={channel.id} value={`binding:${channel.id}`}>{cronChannelLabel(channel)} (not available)</option>)}
                      </select>
                      <small id="cron-destination-help">{help}</small>
                    </label>
                    {notOffered.length > 0 && <div className="cron-destination-not-offered" id="cron-destination-not-offered">
                      <small className="muted">Not offered:</small>
                      <ul>{notOffered.map((channel) => <li key={channel.id}><small className="muted">{cronChannelLabel(channel)}: {channel.unavailable}</small></li>)}</ul>
                    </div>}
                    {deliveryChannels === null && !deliveryChannelsError && <small className="muted" role="status">Loading this agent’s channels…</small>}
                    {deliveryChannelsError && <small className="muted" role="status">This agent’s channels could not be loaded ({deliveryChannelsError}); the saved choice is kept.</small>}
                    {deliveryChannelsError && <button type="button" disabled={saving}
                      onClick={() => { document.getElementById('cron-destination')?.focus(); setDeliveryAttempt(value => value + 1) }}>Retry channels</button>}
                    {deliveryChannels && offered.length === 0 && <small className="muted">This agent has no enabled text channel binding to post results to.</small>}
                    {destination === 'origin' && origin && !origin.available && <p className="job-error">{origin.kind === 'channel'
                      ? 'That channel can no longer be reached (its binding was removed, disabled or moved), so results stay in Run history.'
                      : 'That conversation no longer exists, so results stay in Run history.'}</p>}
                    {saved?.unavailable && chosenId === saved.id && <p className="job-error">{saved.unavailable} Results stay in Run history until it can be reached.</p>}
                  </>
                })()}
              </section>
              {selectedJob && <section className="danger-zone"><div><strong>Delete cron job</strong><p>Removes the schedule and its private execution history. Active jobs must be cancelled or allowed to finish first.</p></div><ConfirmButton key={selectedJob.id} className="danger-button" confirmLabel="Confirm delete" disabled={cronJobIsActive(selectedJob) || busy}
                message="Delete this scheduled job and its execution history? This cannot be undone."
                onConfirm={() => void keepingFocus(remove, inPlace)(selectedJob)}>{selectedAction === 'delete' ? 'Deleting…' : 'Delete cron job'}</ConfirmButton></section>}
            </WorkspaceBody>
          </form>
        )}
      </WorkspaceContent>
    </WorkspaceFrame></>
  )
}
