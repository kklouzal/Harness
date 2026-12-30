// The agent editor's Heartbeat card (docs/execution.md#agent-heartbeat): a prompt the agent runs by itself at an interval,
// saved through its own route, so saving it never touches the agent and saving the agent never touches it. Mount it with
// `key={agentId}`. It renders inside the agent form: no control submits, and none takes part in that form's validation.
import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import {
  HEARTBEAT_PROMPT_MAX_LENGTH,
  decodeHeartbeatView,
  heartbeatDraft,
  heartbeatIsActive,
  heartbeatIsSettling,
  heartbeatNextText,
  heartbeatOutcome,
  heartbeatRequest,
  heartbeatStatus,
  sameHeartbeatDraft,
  type HeartbeatDestination,
  type HeartbeatDraft,
  type HeartbeatField,
  type HeartbeatUnit,
  type HeartbeatView,
} from './agentHeartbeat.ts'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { openCronHistory } from './cronHistoryLink.ts'
import { CRON_DAY_NAMES, CRON_EVERY_DAY, cronChannelLabel, cronDeliveryText, decodeCronDeliveryChannels, formatCronTime, formatCronTimeWithInstance, type CronDeliveryChannel } from './cronJobs.ts'
import { focusIfDropped, keepingFocus } from './focusRestore.ts'
import { isEnabledChatProvider, type ProviderPluginDescriptor, type ProviderRecord } from './providerRegistry.ts'
import { decodeProviderModelCatalog, providerModelLabel, type ProviderModelCatalog } from './providerSelection.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible, statusPollDelay } from './visiblePolling.ts'

const DAY_LABELS = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'] as const
/** The section sits inside the agent's form, whose first field is the agent's name: focus stays in the section. */
const inSection = { formField: false, preventScroll: true }
const POLL = { activeMs: 5_000, idleMs: 60_000 }

/** Unsaved edits, and the revision they were made on (null: before the first save). */
export type HeartbeatEdits = { fields: HeartbeatDraft; revision: number | null }

export function AgentHeartbeat({ agentId, edits, onEdits, onSaved, providers, providerPlugins }: {
  agentId: string
  edits: HeartbeatEdits | null
  onEdits: (next: HeartbeatEdits | null) => void
  /** These edits are saved. Called also when the card is gone by then, as after a change of view. */
  onSaved: (saved: HeartbeatEdits) => void
  providers: readonly ProviderRecord[]
  providerPlugins: readonly ProviderPluginDescriptor[]
}) {
  const id = useId()
  const path = `/api/agents/${encodeURIComponent(agentId)}/heartbeat`
  const [view, setView] = useState<HeartbeatView | null>(null)
  const viewRef = useRef(view)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [refused, setRefused] = useState<{ field: HeartbeatField; error: string } | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [busy, setBusy] = useState<'save' | 'run' | 'stop' | null>(null)
  const busyRef = useRef(false)
  const mountedRef = useRef(true)
  const pollRef = useRef<ReturnType<typeof pollWhileVisible> | null>(null)
  const [catalog, setCatalog] = useState<{ providerId: string; value: ProviderModelCatalog | null; error: string | null } | null>(null)
  const [catalogAttempt, setCatalogAttempt] = useState(0)
  const [channels, setChannels] = useState<CronDeliveryChannel[] | null>(null)
  const [channelsError, setChannelsError] = useState(false)

  const eligible = useMemo(() => providers.filter((provider) => isEnabledChatProvider(provider, providerPlugins)), [providers, providerPlugins])
  const defaultProviderId = (eligible.find((provider) => provider.isDefaultChat) ?? eligible[0])?.id ?? ''
  const heartbeat = view?.heartbeat ?? null
  const saved = heartbeatDraft(heartbeat, defaultProviderId)
  const draft = edits?.fields ?? saved
  const open = view !== null && (heartbeat !== null || edits !== null || draft.enabled)
  const models = catalog?.providerId === draft.providerId && catalog.value?.availability === 'available' ? catalog.value.models : null
  const model = models?.find((item) => item.id === draft.model) ?? (draft.model ? null : models?.find((item) => item.isDefault) ?? models?.[0]) ?? null
  const modelId = draft.model || model?.id || ''
  const modelsError = catalog?.providerId !== draft.providerId ? null
    : catalog.error ?? (catalog.value?.availability === 'unavailable' ? catalog.value.error ?? 'The provider’s models could not be read.' : null)
  const active = heartbeatIsActive(heartbeat)
  const changedElsewhere = edits !== null && heartbeat !== null && edits.revision !== heartbeat.revision

  function show(next: HeartbeatView) {
    viewRef.current = next
    setView(next)
  }
  const change = (next: Partial<HeartbeatDraft>) => {
    const fields = { ...draft, ...next }
    setStatus(null); setRefused(null); setError(null)
    onEdits(sameHeartbeatDraft(fields, saved) ? null : { fields, revision: edits ? edits.revision : heartbeat?.revision ?? null })
  }

  // Read now, soon while a beat runs or waits, else just after the next one is due and at least once a minute.
  useEffect(() => {
    mountedRef.current = true
    const controller = new AbortController()
    const read = async () => {
      if (busyRef.current) return
      try {
        const next = decodeHeartbeatView(await api<unknown>(path, { signal: controller.signal }), agentId)
        if (controller.signal.aborted || busyRef.current) return
        show(next); setLoadError(null)
      } catch (reason) {
        if (!controller.signal.aborted) setLoadError(failureText(reason, 'The heartbeat settings could not be read.'))
      }
    }
    const nextDelay = () => {
      const current = viewRef.current?.heartbeat ?? null
      return statusPollDelay({ ...POLL, active: heartbeatIsSettling(current), nextDueAt: current?.nextRunAt ? Date.parse(current.nextRunAt) : null, now: Date.now() })
    }
    pollRef.current = pollWhileVisible(read, nextDelay, controller.signal)
    return () => { mountedRef.current = false; controller.abort(); pollRef.current = null }
  }, [agentId, path])

  useEffect(() => {
    const providerId = draft.providerId
    if (!open || !providerId) return
    const controller = new AbortController()
    setCatalog(null)
    api<unknown>(`/api/providers/${encodeURIComponent(providerId)}/models${draft.model ? `?model=${encodeURIComponent(draft.model)}` : ''}`, { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setCatalog({ providerId, value: decodeProviderModelCatalog(value), error: null }) })
      .catch((reason: unknown) => { if (!controller.signal.aborted) setCatalog({ providerId, value: null, error: failureText(reason, 'The provider’s models could not be read.') }) })
    return () => controller.abort()
    // The list follows the provider; the chosen model only names itself in the read.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, draft.providerId, catalogAttempt])

  useEffect(() => {
    if (!open) return
    const controller = new AbortController()
    api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/cron-delivery-channels`, { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) { setChannels(decodeCronDeliveryChannels(value)); setChannelsError(false) } })
      .catch(() => { if (!controller.signal.aborted) setChannelsError(true) })
    return () => controller.abort()
  }, [agentId, open])

  /** One write at a time. Its failure is shown here; reading resumes when it ends. */
  async function write(kind: NonNullable<typeof busy>, work: () => Promise<string>, failure: string) {
    if (busyRef.current) return
    busyRef.current = true
    setBusy(kind); setError(null); setStatus(null); setRefused(null)
    let read = true
    try {
      const done = await work()
      if (mountedRef.current) setStatus(done)
      read = kind !== 'save'
    } catch (reason) {
      if (mountedRef.current) setError(failureText(reason, failure))
      read = !(reason instanceof ApiError) || reason.status === 409 || reason.status === 404
    } finally {
      busyRef.current = false
      if (mountedRef.current) {
        setBusy(null)
        if (read) void pollRef.current?.refreshNow()
        else pollRef.current?.reschedule()
      }
    }
  }

  const save = keepingFocus(async () => {
    if (!edits || busyRef.current) return
    const request = heartbeatRequest({ ...draft, model: modelId }, heartbeat?.revision ?? null)
    if ('error' in request) {
      setRefused(request)
      document.getElementById(`${id}-${request.field}`)?.focus()
      return
    }
    await write('save', async () => {
      const next = decodeHeartbeatView(await api<unknown>(path, jsonRequest(request.body, 'PUT')), agentId)
      if (mountedRef.current) show(next)
      onSaved(edits)
      return 'Saved.'
    }, 'The heartbeat could not be saved.')
  }, inSection)
  const actions = useRef<HTMLDivElement>(null)
  // Run now and Stop replace each other: focus goes to whichever is there.
  const refocus = () => focusIfDropped(() => actions.current?.querySelector<HTMLElement>('button:enabled'))
  const runNow = () => void write('run', async () => {
    await api<void>(`${path}/run`, { method: 'POST' })
    return 'Started.'
  }, 'The heartbeat could not be started.').finally(refocus)
  const stop = () => void write('stop', async () => {
    await api<void>(`/api/cron-jobs/${encodeURIComponent(heartbeat!.jobId)}/cancel`, { method: 'POST' })
    return 'Stopping.'
  }, 'The heartbeat could not be stopped.').finally(refocus)
  // Enter in a field saves the heartbeat, never the agent around it.
  const saveOnEnter = (event: KeyboardEvent<HTMLElement>) => {
    if (event.key !== 'Enter' || !(event.target instanceof HTMLInputElement) || event.nativeEvent.isComposing) return
    event.preventDefault()
    void save()
  }

  const problem = (field: HeartbeatField) => refused?.field === field
    ? <small className="field-error" id={`${id}-${field}-error`} role="alert">{refused.error}</small> : null
  const described = (field: HeartbeatField, help?: string) => [refused?.field === field ? `${id}-${field}-error` : null, help].filter(Boolean).join(' ') || undefined
  const chip = view && heartbeatStatus(heartbeat)
  const next = heartbeat && heartbeatNextText(heartbeat, (value) => formatCronTimeWithInstance(value, view!.timeZone))
  const outcome = heartbeat && heartbeatOutcome(heartbeat)
  const lastRun = heartbeat?.lastRun ?? null
  const delivery = lastRun && heartbeat && (heartbeat.conversationId || heartbeat.deliveryBinding || lastRun.delivery === 'unavailable') ? cronDeliveryText(lastRun, true) : null
  const offered = channels?.filter((channel) => channel.unavailable === null) ?? []
  const binding = heartbeat?.deliveryBinding
  const zone = view?.timeZone ? view.timeZone.replaceAll('_', ' ') : 'the instance’s time zone'

  return <section aria-labelledby={`${id}-title`} className={`${workspaceClasses.surface} agent-heartbeat`} id="agent-heartbeat" onKeyDown={saveOnEnter} tabIndex={-1}>
    <WorkspaceSurfaceHeader
      description="The agent checks on something by itself and reports only when there is news. Every check (a beat) starts with a fresh context, so it stays small."
      meta={<span aria-live="polite">{busy === 'save' ? 'Saving…' : status ?? (edits ? 'Unsaved changes' : '')}</span>}
      title={<>Heartbeat{chip && <span className={`status-chip ${chip.tone}`}>{chip.label}</span>}</>}
      titleId={`${id}-title`}
    />
    {loadError && <div className="error" role="alert"><span>{loadError}</span><button onClick={() => void pollRef.current?.refreshNow()} type="button">Retry</button></div>}
    {!view && !loadError && <p className="muted" role="status">Loading the heartbeat…</p>}
    {view && <label className="checkbox-label">
      <input checked={draft.enabled} disabled={busy === 'save'} onChange={(event) => change({ enabled: event.target.checked })} type="checkbox" aria-describedby={`${id}-enabled-help`} />
      <span>Run the heartbeat<small id={`${id}-enabled-help`}>{next ?? 'Off by default. Each beat uses the provider like a message you send. It waits while the provider is busy, and missed beats are not made up.'}</small></span>
    </label>}
    {open && <fieldset className="agent-heartbeat-fields" disabled={busy === 'save'}>
      <legend className="visually-hidden">Heartbeat settings</legend>
      {changedElsewhere && <div className="warning-notice" role="status"><p>The heartbeat changed since you started editing. Saving replaces that change.</p>
        <button className="secondary-button" onClick={() => { onEdits(null); setRefused(null) }} type="button">Discard my edits</button></div>}
      <div className="agent-heartbeat-prompt">
        <label htmlFor={`${id}-prompt`}>Heartbeat prompt</label>
        <textarea aria-describedby={described('prompt', `${id}-prompt-help`)} aria-invalid={refused?.field === 'prompt'} id={`${id}-prompt`} maxLength={HEARTBEAT_PROMPT_MAX_LENGTH}
          onChange={(event) => change({ prompt: event.target.value })} placeholder="Check the build server for failed builds. Tell me which failed and why." rows={6} value={draft.prompt} />
        {problem('prompt')}
        <small id={`${id}-prompt-help`}>What to look at in each beat. The agent sees this and its last report. If there is nothing new, it stays quiet and you get no notification.</small>
      </div>
      <div className="agent-heartbeat-grid">
        <div className="agent-heartbeat-group">
          <label htmlFor={`${id}-every`}>Run every</label>
          <div className="agent-heartbeat-every">
            <input aria-describedby={described('every')} aria-invalid={refused?.field === 'every'} autoComplete="off" id={`${id}-every`} inputMode="numeric" maxLength={5} onChange={(event) => change({ every: event.target.value })} type="text" value={draft.every} />
            <select aria-label="Interval unit" onChange={(event) => change({ unit: event.target.value as HeartbeatUnit })} value={draft.unit}>
              <option value="minutes">minutes</option><option value="hours">hours</option><option value="days">days</option>
            </select>
          </div>
          {problem('every')}
        </div>
        <div aria-describedby={described('hours', `${id}-hours-help`)} aria-label="Active hours" className="agent-heartbeat-group" role="group">
          <span className="agent-heartbeat-label">Active hours <span className="agent-field-hint">optional</span></span>
          {/* Part of no form: a half-typed time must not keep the agent around it from being saved. */}
          <div className="agent-heartbeat-hours">
            <input aria-invalid={refused?.field === 'hours'} aria-label="From" form={`${id}-none`} id={`${id}-hours`} onChange={(event) => change({ from: event.target.value })} type="time" value={draft.from} />
            <span aria-hidden="true">to</span>
            <input aria-invalid={refused?.field === 'hours'} aria-label="Until" form={`${id}-none`} onChange={(event) => change({ until: event.target.value })} type="time" value={draft.until} />
          </div>
          {problem('hours')}
          <small id={`${id}-hours-help`}>Empty means all day. Times are in {zone}; a window can end the next morning.</small>
        </div>
      </div>
      <fieldset aria-describedby={described('days')} className="cron-weekdays">
        <legend>Days</legend>
        <div className="cron-weekday-toggles">
          {CRON_DAY_NAMES.map((name, index) => <label key={name}><input aria-label={DAY_LABELS[index]} checked={(draft.days & (1 << index)) !== 0} id={index === 0 ? `${id}-days` : undefined}
            onChange={(event) => change({ days: event.target.checked ? draft.days | (1 << index) : draft.days & ~(1 << index) & CRON_EVERY_DAY })} type="checkbox" /><span aria-hidden="true">{name}</span></label>)}
        </div>
        {problem('days')}
      </fieldset>
      <div className="agent-heartbeat-grid">
        <label>Provider
          <select onChange={(event) => change({ providerId: event.target.value, model: '', reasoningEffort: null })} value={draft.providerId}>
            {!draft.providerId && <option disabled value="">No chat provider</option>}
            {draft.providerId && !eligible.some((provider) => provider.id === draft.providerId) && <option value={draft.providerId}>{providers.find((provider) => provider.id === draft.providerId)?.name ?? heartbeat?.providerName ?? 'Saved provider'} (unavailable)</option>}
            {eligible.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}
          </select></label>
        <label>Model
          <select aria-describedby={described('model')} aria-invalid={refused?.field === 'model'} disabled={!models} id={`${id}-model`} onChange={(event) => change({ model: event.target.value, reasoningEffort: null })} value={modelId}>
            {!model && <option value={draft.model}>{draft.model || (modelsError ? 'Unavailable' : draft.providerId ? 'Loading models…' : 'Choose a provider first')}{draft.model && models ? ' (unavailable)' : ''}</option>}
            {models?.map((item) => <option key={item.id} value={item.id}>{providerModelLabel(item)}</option>)}
          </select></label>
        <label>Thinking
          <select disabled={!model?.supportedReasoningEfforts?.length} onChange={(event) => change({ model: modelId, reasoningEffort: event.target.value || null })} value={draft.reasoningEffort ?? ''}>
            <option value="">Provider default</option>
            {draft.reasoningEffort && !model?.supportedReasoningEfforts?.includes(draft.reasoningEffort) && <option value={draft.reasoningEffort}>{draft.reasoningEffort}</option>}
            {model?.supportedReasoningEfforts?.map((effort) => <option key={effort} value={effort}>{effort}</option>)}
          </select></label>
      </div>
      {problem('model')}
      {modelsError && <div className="agent-heartbeat-row"><small className="field-error">{modelsError}</small>
        <button className="secondary-button" onClick={() => setCatalogAttempt((value) => value + 1)} type="button">Retry models</button></div>}
      <label>Send reports to
        <select aria-describedby={`${id}-destination-help`} onChange={(event) => change({ destination: event.target.value as HeartbeatDestination })} value={draft.destination}>
          <option value="none">Run history only</option>
          {(view.conversations.length > 0 || heartbeat?.conversationId) && <optgroup label="Conversations">
            {heartbeat?.conversationId && !view.conversations.some((item) => item.id === heartbeat.conversationId) && <option value={`conversation:${heartbeat.conversationId}`}>{heartbeat.conversationTitle || 'Saved conversation'}</option>}
            {view.conversations.map((item) => <option key={item.id} value={`conversation:${item.id}`}>{item.title || 'Untitled conversation'}</option>)}
          </optgroup>}
          {(offered.length > 0 || binding) && <optgroup label="Channels">
            {binding && !offered.some((channel) => channel.id === binding.id) && <option value={`binding:${binding.id}`}>{cronChannelLabel(binding)}{channels ? ' (unavailable)' : ''}</option>}
            {offered.map((channel) => <option key={channel.id} value={`binding:${channel.id}`}>{cronChannelLabel(channel)}</option>)}
          </optgroup>}
        </select>
        <small id={`${id}-destination-help`}>{offered.some((channel) => draft.destination === `binding:${channel.id}` && channel.memoryLookupsBlocked)
          ? 'Other people read this channel and it does not allow memory lookups, so the heartbeat cannot use the agent’s memory either.'
          : 'You get a notification for each report. Every beat stays in Run history for 30 days.'}</small>
      </label>
      {heartbeat?.conversationMissing && draft.destination === 'none' && <p className="muted">The conversation chosen for reports was deleted. Reports stay in Run history until you choose another place.</p>}
      {channelsError && <small className="muted" role="status">The agent’s channels could not be read. The saved choice is kept.</small>}
    </fieldset>}
    {error && <p className="error" role="alert">{error}</p>}
    {open && <div className="agent-heartbeat-actions" ref={actions}>
      <button className="primary-button" disabled={!edits || busy !== null} onClick={() => void save()} type="button">{busy === 'save' ? 'Saving…' : 'Save heartbeat'}</button>
      {heartbeat && (active
        ? <button className="secondary-button" disabled={busy !== null || Boolean(lastRun?.cancellationRequestedAt)} onClick={stop} type="button">{busy === 'stop' || lastRun?.cancellationRequestedAt ? 'Stopping…' : 'Stop'}</button>
        : <button className="secondary-button" disabled={busy !== null || edits !== null} onClick={runNow} title={edits ? 'Save your changes first' : 'Run one beat now, also while the heartbeat is off'} type="button">{busy === 'run' ? 'Starting…' : 'Run now'}</button>)}
      {heartbeat && lastRun && <button className="secondary-button" onClick={() => void openCronHistory(heartbeat.jobId, agentId)} type="button">Run history</button>}
    </div>}
    {heartbeat && <div aria-label="Last beat" className="agent-heartbeat-last" role="group">
      <p><strong>Last beat</strong>{lastRun
        ? <><span className={`job-status ${lastRun.status}`}>{lastRun.timedOutAt ? 'timed out' : lastRun.status}</span><time dateTime={lastRun.startedAt ?? lastRun.scheduledFor}>{formatCronTime(lastRun.startedAt ?? lastRun.scheduledFor)}</time></>
        : <span className="muted">None yet</span>}</p>
      {outcome && ('report' in outcome ? <pre tabIndex={0} aria-label="Last report">{outcome.report}</pre> : <p className="muted">{outcome.note}</p>)}
      {lastRun?.error && <p className="job-error">{lastRun.error}</p>}
      {delivery && 'report' in (outcome ?? {}) && <small>{delivery}</small>}
    </div>}
  </section>
}
