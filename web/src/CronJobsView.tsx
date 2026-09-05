import { FormEvent, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import {
  CRON_MAXIMUM_DURATION_SECONDS,
  CRON_MAXIMUM_INTERVAL_SECONDS,
  cronAgentRequestIsCurrent,
  cronJobIsActive,
  cronJobStatus,
  cronPromptPreview,
  durationParts,
  durationSeconds,
  formatCronDuration,
  validateCronDuration,
  type CronJob,
  type DurationParts,
} from './cronJobs.ts'
import {
  decodeProviderModelCatalog,
  deriveProviderSelection,
  providerModelLabel,
  type ConversationProviderSelection,
  type ProviderModelCatalog,
} from './providerSelection.ts'
import {
  providerSupportsPurpose,
  type ProviderPluginDescriptor,
  type ProviderRecord,
} from './providerRegistry.ts'
import { workspaceClasses } from './viewArchitecture.ts'

type ApiRequest = <T,>(path: string, init?: RequestInit) => Promise<T>
type AgentSummary = { id: string; name: string }

type Props = {
  agent: AgentSummary | null
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  request: ApiRequest
  onOpenAgents: () => void
}

const jsonRequest = (body: unknown, method: 'POST' | 'PUT'): RequestInit => ({
  method,
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify(body),
})

function DurationFields({
  id,
  label,
  value,
  onChange,
}: {
  id: string
  label: string
  value: DurationParts
  onChange: (value: DurationParts) => void
}) {
  return (
    <fieldset className="cron-duration-fields">
      <legend>{label}</legend>
      <label htmlFor={`${id}-days`}>Days<input id={`${id}-days`} min="0" step="1" type="number" value={value.days} onChange={(event) => onChange({ ...value, days: Number(event.target.value) })} /></label>
      <label htmlFor={`${id}-hours`}>Hours<input id={`${id}-hours`} max="23" min="0" step="1" type="number" value={value.hours} onChange={(event) => onChange({ ...value, hours: Number(event.target.value) })} /></label>
      <label htmlFor={`${id}-minutes`}>Minutes<input id={`${id}-minutes`} max="59" min="0" step="1" type="number" value={value.minutes} onChange={(event) => onChange({ ...value, minutes: Number(event.target.value) })} /></label>
    </fieldset>
  )
}

export function CronJobsView({
  agent,
  providers,
  providerPlugins,
  request,
  onOpenAgents,
}: Props) {
  const [jobs, setJobs] = useState<CronJob[]>([])
  const [selectedJobId, setSelectedJobId] = useState<string | null>(null)
  const [formMode, setFormMode] = useState<'closed' | 'create' | 'edit'>('closed')
  const [prompt, setPrompt] = useState('')
  const [selection, setSelection] = useState<ConversationProviderSelection | null>(null)
  const [cadence, setCadence] = useState<DurationParts>({ days: 1, hours: 0, minutes: 0 })
  const [maximumDuration, setMaximumDuration] = useState<DurationParts>({ days: 0, hours: 1, minutes: 0 })
  const [isolated, setIsolated] = useState(false)
  const [oneShot, setOneShot] = useState(false)
  const [catalog, setCatalog] = useState<ProviderModelCatalog | null>(null)
  const [catalogLoading, setCatalogLoading] = useState(false)
  const [loading, setLoading] = useState(false)
  const [saving, setSaving] = useState(false)
  const [mutatingJobId, setMutatingJobId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const catalogGeneration = useRef(0)
  const defaultSelectionOnCatalog = useRef(false)
  const selectedJobIdRef = useRef<string | null>(null)
  const currentAgentIdRef = useRef<string | null>(agent?.id ?? null)
  const currentAgentGenerationRef = useRef(0)
  const selectedJob = jobs.find((job) => job.id === selectedJobId) ?? null
  const eligibleProviders = useMemo(() => providers.filter((provider) => {
    const plugin = providerPlugins.find((item) => item.type === provider.type)
    return provider.enabled && Boolean(plugin && providerSupportsPurpose(plugin, 'chat'))
  }), [providerPlugins, providers])
  const selectedModel = catalog?.availability === 'available'
    ? catalog.models.find((model) => model.id === selection?.model) ?? null
    : null
  const cadenceError = validateCronDuration(cadence, CRON_MAXIMUM_INTERVAL_SECONDS, 'Cadence')
  const maximumDurationError = validateCronDuration(
    maximumDuration, CRON_MAXIMUM_DURATION_SECONDS, 'Maximum duration')
  const selectionError = !selection
    ? 'Select a provider and model.'
    : catalogLoading
      ? 'Loading provider models…'
      : catalog === null
        ? 'Provider models are unavailable.'
      : catalog.availability !== 'available'
        ? catalog.error ?? 'Provider models are unavailable.'
        : !selectedModel
          ? 'Select an available model.'
          : selection.reasoningEffort
              && !selectedModel.supportedReasoningEfforts?.includes(selection.reasoningEffort)
            ? 'Select a thinking level supported by this model.'
            : null
  const formError = prompt.trim() === ''
    ? 'Prompt is required.'
    : prompt.length > 20_000
      ? 'Prompt must not exceed 20,000 characters.'
      : cadenceError ?? maximumDurationError
        ?? selectionError

  useEffect(() => {
    selectedJobIdRef.current = selectedJobId
  }, [selectedJobId])

  useLayoutEffect(() => {
    const agentId = agent?.id ?? null
    if (currentAgentIdRef.current !== agentId) {
      currentAgentIdRef.current = agentId
      currentAgentGenerationRef.current += 1
    }
  }, [agent?.id])

  useEffect(() => {
    setJobs([])
    setSelectedJobId(null)
    setFormMode('closed')
    setSaving(false)
    setMutatingJobId(null)
    setError(null)
    setNotice(null)
    if (!agent) return

    const controller = new AbortController()
    let timer: number | null = null
    const refresh = async (announceLoading: boolean) => {
      if (announceLoading) setLoading(true)
      try {
        const loaded = await request<CronJob[]>(
          `/api/agents/${encodeURIComponent(agent.id)}/cron-jobs`, { signal: controller.signal })
        if (controller.signal.aborted) return
        setJobs(loaded)
        if (selectedJobIdRef.current
            && !loaded.some((job) => job.id === selectedJobIdRef.current)) {
          setSelectedJobId(null)
          setFormMode('closed')
        }
      } catch (reason) {
        if (!controller.signal.aborted) {
          setError(reason instanceof Error ? reason.message : 'Scheduled jobs could not be loaded.')
        }
      } finally {
        if (!controller.signal.aborted) {
          setLoading(false)
          timer = window.setTimeout(() => void refresh(false), 10_000)
        }
      }
    }
    void refresh(true)
    return () => {
      controller.abort()
      if (timer !== null) window.clearTimeout(timer)
    }
  }, [agent?.id, request])

  useEffect(() => {
    const generation = ++catalogGeneration.current
    setCatalog(null)
    setCatalogLoading(false)
    if (formMode === 'closed' || !selection?.providerId) return
    const controller = new AbortController()
    setCatalogLoading(true)
    void request<unknown>(`/api/providers/${encodeURIComponent(selection.providerId)}/models`, {
      signal: controller.signal,
    }).then((value) => {
      if (controller.signal.aborted || generation !== catalogGeneration.current) return
      const loaded = decodeProviderModelCatalog(value)
      setCatalog(loaded)
      if (loaded.availability !== 'available') {
        setError(loaded.error ?? 'Provider model catalog is unavailable.')
        return
      }
      if (defaultSelectionOnCatalog.current) {
        setSelection(deriveProviderSelection(loaded, null))
        defaultSelectionOnCatalog.current = false
      }
    }).catch((reason) => {
      if (!controller.signal.aborted && generation === catalogGeneration.current) {
        setError(reason instanceof Error ? reason.message : 'Provider models could not be loaded.')
      }
    }).finally(() => {
      if (!controller.signal.aborted && generation === catalogGeneration.current) {
        setCatalogLoading(false)
      }
    })
    return () => controller.abort()
  }, [formMode, request, selection?.providerId])

  function openCreate() {
    const provider = eligibleProviders.find((item) => item.isDefaultChat) ?? eligibleProviders[0]
    setSelectedJobId(null)
    setPrompt('')
    setCadence({ days: 1, hours: 0, minutes: 0 })
    setMaximumDuration({ days: 0, hours: 1, minutes: 0 })
    setIsolated(false)
    setOneShot(false)
    setSelection(provider ? { providerId: provider.id, model: provider.model, reasoningEffort: null } : null)
    defaultSelectionOnCatalog.current = Boolean(provider)
    setFormMode('create')
    setError(null)
    setNotice(null)
  }

  function openEdit(job: CronJob) {
    setSelectedJobId(job.id)
    setPrompt(job.prompt)
    setCadence(durationParts(job.intervalSeconds))
    setMaximumDuration(durationParts(job.maxRunDurationSeconds))
    setIsolated(job.isolated)
    setOneShot(job.oneShot)
    setSelection({
      providerId: job.providerId,
      model: job.selectedModel,
      reasoningEffort: job.reasoningEffort,
    })
    defaultSelectionOnCatalog.current = false
    setFormMode('edit')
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
      reasoningEffort: model.defaultReasoningEffort ?? null,
    })
  }

  async function refreshJobs(agentId: string, agentGeneration: number): Promise<boolean> {
    const loaded = await request<CronJob[]>(
      `/api/agents/${encodeURIComponent(agentId)}/cron-jobs`)
    if (!cronAgentRequestIsCurrent(
      agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
      return false
    }
    setJobs(loaded)
    return true
  }

  async function save(event: FormEvent) {
    event.preventDefault()
    if (!agent || !selection || formError || saving) return
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    const intervalSeconds = durationSeconds(cadence)!
    const maxRunDurationSeconds = durationSeconds(maximumDuration)!
    const body = {
      prompt,
      intervalSeconds,
      maxRunDurationSeconds,
      isolated,
      oneShot,
      providerId: selection.providerId,
      model: selection.model,
      reasoningEffort: selection.reasoningEffort,
      expectedRevision: formMode === 'edit' ? selectedJob?.revision ?? null : null,
    }
    setSaving(true)
    setError(null)
    setNotice(null)
    try {
      const saved = formMode === 'edit' && selectedJob
        ? await request<CronJob>(`/api/cron-jobs/${encodeURIComponent(selectedJob.id)}`, jsonRequest(body, 'PUT'))
        : await request<CronJob>(`/api/agents/${encodeURIComponent(agentId)}/cron-jobs`, jsonRequest(body, 'POST'))
      if (!await refreshJobs(agentId, agentGeneration)) return
      openEdit(saved)
      setNotice(formMode === 'edit' ? 'Scheduled job updated.' : 'Scheduled job created.')
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : 'Scheduled job could not be saved.')
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setSaving(false)
      }
    }
  }

  async function cancel(job: CronJob) {
    if (mutatingJobId || !agent) return
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    setMutatingJobId(job.id)
    setError(null)
    setNotice(null)
    try {
      await request(`/api/cron-jobs/${encodeURIComponent(job.id)}/cancel`, { method: 'POST' })
      if (!await refreshJobs(agentId, agentGeneration)) return
      setNotice('Cancellation requested. Future cadence remains active.')
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : 'Scheduled run could not be cancelled.')
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setMutatingJobId(null)
      }
    }
  }

  async function remove(job: CronJob) {
    if (mutatingJobId || !agent || !window.confirm(
      `Delete this scheduled job and its execution history? This cannot be undone.`)) return
    const agentId = agent.id
    const agentGeneration = currentAgentGenerationRef.current
    setMutatingJobId(job.id)
    setError(null)
    setNotice(null)
    try {
      await request(`/api/cron-jobs/${encodeURIComponent(job.id)}`, { method: 'DELETE' })
      if (!await refreshJobs(agentId, agentGeneration)) return
      setSelectedJobId(null)
      setFormMode('closed')
      setNotice('Scheduled job and its execution history deleted.')
    } catch (reason) {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setError(reason instanceof Error ? reason.message : 'Scheduled job could not be deleted.')
      }
    } finally {
      if (cronAgentRequestIsCurrent(
        agentId, agentGeneration, currentAgentIdRef.current, currentAgentGenerationRef.current)) {
        setMutatingJobId(null)
      }
    }
  }

  return (
    <section aria-labelledby="cron-title" className={workspaceClasses.frame} data-view="cron">
      <aside className={`${workspaceClasses.pane} ${workspaceClasses.rail}`}>
        <header className={workspaceClasses.header}>
          <div className="workspace-heading-copy">
            <p className="eyebrow">{agent ? `Agent · ${agent.name}` : 'No agent selected'}</p>
            <h2 id="cron-title">Cron jobs</h2>
          </div>
          <span className="count-badge">{jobs.length}</span>
        </header>
        <button className="rail-action" disabled={!agent || eligibleProviders.length === 0} onClick={openCreate} type="button">
          <span className="rail-action-icon" aria-hidden="true">+</span>
          <span><strong>Add cron job</strong><small>Schedule an agent prompt</small></span>
          <span className="row-arrow" aria-hidden="true">›</span>
        </button>
        <div className={workspaceClasses.list} aria-busy={loading}>
          {!agent && <div className="empty-state padded"><p className="muted">Select an agent to manage its cron jobs.</p><button onClick={onOpenAgents} type="button">Go to Agents</button></div>}
          {agent && loading && jobs.length === 0 && <p className="muted" role="status">Loading cron jobs…</p>}
          {agent && !loading && jobs.length === 0 && <p className="muted">No cron jobs yet.</p>}
          {jobs.map((job) => (
            <button aria-current={job.id === selectedJobId ? 'true' : undefined} className={`${workspaceClasses.row} cron-job-row`} key={job.id} onClick={() => openEdit(job)} type="button">
              <span><strong>{cronPromptPreview(job.prompt)}</strong><small>{cronJobStatus(job)} · {job.isolated ? 'isolated' : 'continuous'} · {job.oneShot ? 'one-shot' : `every ${formatCronDuration(job.intervalSeconds)}`}</small></span>
            </button>
          ))}
        </div>
      </aside>
      <section className={`${workspaceClasses.pane} ${workspaceClasses.content}`}>
        {formMode === 'closed' ? (
          <div className="workspace-empty">
            <h2>{agent ? 'No cron job selected' : 'No agent selected'}</h2>
            <p className="muted">{agent ? 'Choose a job or add one from the list.' : 'Select an agent in the Agents tab first.'}</p>
          </div>
        ) : (
          <form className="cron-editor" onSubmit={save}>
            <header className={workspaceClasses.header}>
              <div className="workspace-heading-copy">
                <p className="eyebrow">{formMode === 'create' ? 'New schedule' : selectedJob ? cronJobStatus(selectedJob) : 'Schedule unavailable'}</p>
                <h2>{formMode === 'create' ? 'Add cron job' : 'Edit cron job'}</h2>
                {selectedJob && <p className="workspace-header-meta">Next run {new Date(selectedJob.nextRunAt).toLocaleString()}{selectedJob.pending ? ' · one occurrence waiting' : ''}</p>}
              </div>
              <div className={workspaceClasses.toolbar}>
                {selectedJob && cronJobIsActive(selectedJob) && <button disabled={mutatingJobId !== null || Boolean(selectedJob.lastRun?.cancellationRequestedAt)} onClick={() => void cancel(selectedJob)} type="button">{mutatingJobId === selectedJob.id || selectedJob.lastRun?.cancellationRequestedAt ? 'Cancelling…' : 'Cancel run'}</button>}
                <button disabled={saving || Boolean(formError) || Boolean(selectedJob && cronJobIsActive(selectedJob))} type="submit">{saving ? 'Saving…' : 'Save job'}</button>
              </div>
            </header>
            <div className="workspace-body cron-editor-body">
              {error && <p className="error" role="alert">{error}</p>}
              {notice && <p className="settings-success" role="status">{notice}</p>}
              <section className={workspaceClasses.surface}>
                <div className="surface-header"><div><strong>Prompt</strong><small>Sent as a user turn in this job’s private execution history.</small></div><span>{prompt.length.toLocaleString()} / 20,000</span></div>
                <label className="agent-visually-hidden" htmlFor="cron-prompt">Scheduled prompt</label>
                <textarea id="cron-prompt" maxLength={20_000} required rows={10} value={prompt} onChange={(event) => setPrompt(event.target.value)} />
              </section>
              <section className={`${workspaceClasses.surface} cron-provider-controls`}>
                <div className="surface-header"><div><strong>Provider</strong><small>Provider, model, and thinking are snapshotted when each run is queued.</small></div></div>
                <label>Provider<select disabled={saving} value={selection?.providerId ?? ''} onChange={(event) => chooseProvider(event.target.value)}><option disabled value="">Select provider</option>{eligibleProviders.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}</select></label>
                <label>Model<select disabled={saving || catalogLoading || catalog?.availability !== 'available'} value={selection?.model ?? ''} onChange={(event) => chooseModel(event.target.value)}>{selection && !selectedModel && <option value={selection.model}>{selection.model}{catalogLoading ? ' (loading…)' : ' (unavailable)'}</option>}{catalog?.availability === 'available' && catalog.models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}</select></label>
                <label>Thinking<select disabled={saving || !selectedModel?.supportedReasoningEfforts?.length} value={selection?.reasoningEffort ?? ''} onChange={(event) => selection && setSelection({ ...selection, reasoningEffort: event.target.value || null })}><option value="">Provider default</option>{selectedModel?.supportedReasoningEfforts?.map((effort) => <option key={effort} value={effort}>{effort}</option>)}</select></label>
                {selectionError && <small className="field-error">{selectionError}</small>}
              </section>
              <section className={`${workspaceClasses.surface} cron-timing-controls`}>
                <div className="surface-header"><div><strong>Timing</strong><small>The first run is due one cadence after creation or a cadence change; recurring runs continue at that cadence.</small></div></div>
                <DurationFields id="cron-cadence" label="Run every" value={cadence} onChange={setCadence} />
                {cadenceError && <small className="field-error">{cadenceError}</small>}
                <DurationFields id="cron-duration" label="Maximum run duration" value={maximumDuration} onChange={setMaximumDuration} />
                {maximumDurationError && <small className="field-error">{maximumDurationError}</small>}
                <label className="cron-option-control" htmlFor="cron-isolated">
                  <input checked={isolated} disabled={saving} id="cron-isolated" onChange={(event) => setIsolated(event.target.checked)} type="checkbox" />
                  <span><strong>Isolated</strong><small>Start every occurrence with a fresh model context. Prior runs remain available as job history but are not sent to the provider.</small></span>
                </label>
                <label className="cron-option-control" htmlFor="cron-one-shot">
                  <input checked={oneShot} disabled={saving} id="cron-one-shot" onChange={(event) => setOneShot(event.target.checked)} type="checkbox" />
                  <span><strong>One-shot</strong><small>Run once at its first due time, then remove this job and its private execution history.</small></span>
                </label>
                <p className="muted">{oneShot ? 'Cadence is retained only if this job is changed back to recurring before it runs.' : 'A running job never overlaps itself. At most one missed occurrence waits; additional missed occurrences are skipped.'}</p>
              </section>
              {selectedJob?.lastRun && <section className={`${workspaceClasses.surface} cron-last-run`}>
                <div className="surface-header"><div><strong>Latest run</strong><small>Scheduled {new Date(selectedJob.lastRun.scheduledFor).toLocaleString()}</small></div><span className={`job-status ${selectedJob.lastRun.status}`}>{selectedJob.lastRun.status === 'running' && selectedJob.lastRun.timedOutAt ? 'timing out' : selectedJob.lastRun.status === 'running' && selectedJob.lastRun.cancellationRequestedAt ? 'cancelling' : selectedJob.lastRun.timedOutAt ? 'timed out' : selectedJob.lastRun.status}</span></div>
                <dl className="job-metadata"><div><dt>Started</dt><dd>{selectedJob.lastRun.startedAt ? new Date(selectedJob.lastRun.startedAt).toLocaleString() : 'Waiting'}</dd></div><div><dt>Completed</dt><dd>{selectedJob.lastRun.completedAt ? new Date(selectedJob.lastRun.completedAt).toLocaleString() : 'Not yet'}</dd></div></dl>
                {selectedJob.lastRun.error && <p className="job-error">{selectedJob.lastRun.error}</p>}
              </section>}
              {selectedJob && <section className="cron-danger-zone"><div><strong>Delete cron job</strong><p>Removes the schedule and its private execution history. Active jobs must be cancelled or allowed to finish first.</p></div><button className="danger-button" disabled={cronJobIsActive(selectedJob) || mutatingJobId !== null} onClick={() => void remove(selectedJob)} type="button">{mutatingJobId === selectedJob.id ? 'Deleting…' : 'Delete cron job'}</button></section>}
            </div>
          </form>
        )}
      </section>
    </section>
  )
}
