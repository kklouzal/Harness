// The agent editor's Active memory section (docs/design/active-memory.md sections 2 and 10): the agent's three settings,
// saved on change through their own route, and the report of the last 7 days, the gate thresholds and the weekly
// calibrations, with revert and a manual override. Mount it with `key={agentId}` so another agent starts clean. It renders
// inside the agent form, so none of its controls submits: settings save on change and the override on its own button.
import { useEffect, useId, useRef, useState } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import {
  THRESHOLD_FIELDS,
  THRESHOLD_MODES,
  calibrationChangeText,
  calibrationInProgress,
  canRequestCalibration,
  calibrationReasonText,
  calibrationStatusLabels,
  decodeActiveMemoryPreview,
  decodeActiveMemoryView,
  firedRate,
  formatThreshold,
  nextCalibrationText,
  outcomeRows,
  parseThresholdDraft,
  percent,
  previewExplanation,
  profileSourceLabels,
  thresholdDraft,
  type ActiveMemoryPreview,
  type ActiveMemorySettingsValues,
  type ActiveMemoryThresholds,
  type ActiveMemoryView,
  type ThresholdDraft,
} from './activeMemory.ts'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { formatDateTime } from './dateTime.ts'
import { focusIfDropped, keepingFocus } from './focusRestore.ts'

const CALIBRATION_POLL_MILLISECONDS = 15_000

/** The section sits inside the agent's form, whose first field is the agent's name: focus stays in the section. */
const inSection = { formField: false, preventScroll: true }

const date = (value: string) => formatDateTime(value)

const settingRows: { key: keyof ActiveMemorySettingsValues; label: string; help: string }[] = [
  { key: 'enabled', label: 'Active memory', help: 'Off by default. Web conversations follow this setting; each channel binding has its own switch in Channel Bindings.' },
  { key: 'summarize', label: 'Summarize with model', help: 'The compaction model writes the note from the best matches. Off uses the single best match as it is, with stricter thresholds.' },
  { key: 'pastConversations', label: 'Include past conversations', help: 'Also search this agent’s earlier conversations, not only the Wiki.' },
]

function ThresholdTable({ thresholds, caption }: { thresholds: ActiveMemoryThresholds; caption: string }) {
  return <table className="devices-table active-memory-thresholds">
    <caption className="visually-hidden">{caption}</caption>
    <thead><tr><th scope="col">Mode</th>{THRESHOLD_FIELDS.map(({ field, label }) => <th key={field} scope="col">{label}</th>)}</tr></thead>
    <tbody>{THRESHOLD_MODES.map(({ mode, label }) => <tr key={mode}><th scope="row">{label}</th>
      {THRESHOLD_FIELDS.map(({ field, label: fieldLabel }) => <td data-label={fieldLabel} key={field}>{formatThreshold(thresholds[mode][field])}</td>)}</tr>)}</tbody>
  </table>
}

/** A dry run for one message with the agent's saved settings. A result belongs to the settings it ran with
 * (`settingsKey`): it is cleared when they change. */
function ActiveMemoryTry({ agentId, disabled, id, settingsKey }: { agentId: string; disabled: boolean; id: string; settingsKey: string }) {
  const [message, setMessage] = useState('')
  const [running, setRunning] = useState(false)
  const [result, setResult] = useState<{ key: string; preview: ActiveMemoryPreview } | null>(null)
  const [error, setError] = useState<string | null>(null)
  const generation = useRef(0)
  useEffect(() => () => { generation.current++ }, [])
  const shown = result?.key === settingsKey ? result.preview : null

  const run = keepingFocus(async () => {
    const text = message.trim()
    if (!text || running) return
    const current = ++generation.current
    setRunning(true); setError(null); setResult(null)
    try {
      const preview = decodeActiveMemoryPreview(await api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/active-memory/preview`, jsonRequest({ message: text })))
      if (current === generation.current) setResult({ key: settingsKey, preview })
    } catch (reason) {
      if (current === generation.current) setError(failureText(reason, 'The message could not be tried.'))
    } finally {
      if (current === generation.current) setRunning(false)
    }
  }, inSection)

  return <div aria-labelledby={`${id}-try-title`} className="active-memory-try" role="group">
    <h4 id={`${id}-try-title`}>Try a message</h4>
    <small id={`${id}-try-help`}>See what active memory would add to a message, with the settings saved above (it works while the switch is off). Nothing is recorded or sent to a conversation.</small>
    <div className="active-memory-try-row">
      <input aria-describedby={`${id}-try-help`} aria-label="Message to try" disabled={disabled || running} maxLength={4000} placeholder="My birthday?" value={message}
        onChange={(event) => { setMessage(event.target.value); setResult(null); setError(null) }}
        onKeyDown={(event) => { if (event.key === 'Enter' && !event.nativeEvent.isComposing) { event.preventDefault(); void run() } }} />
      <button disabled={disabled || running || !message.trim()} onClick={() => void run()} type="button">{running ? 'Trying…' : 'Try'}</button>
    </div>
    {error && <small role="alert">{error}</small>}
    {shown && <div aria-live="polite" className="active-memory-try-result">
      <p><strong>{previewExplanation(shown)}</strong></p>
      {shown.note && <pre>{shown.note}</pre>}
      {shown.candidates.length > 0 && <table className="devices-table active-memory-candidates">
        <caption className="visually-hidden">Best matches for the tried message</caption>
        <thead><tr><th scope="col">Match</th><th scope="col">{shown.reranked ? 'Reranker score' : 'Similarity'}</th><th scope="col">Shares a word</th><th scope="col">Passed</th></tr></thead>
        <tbody>{shown.candidates.map((candidate, index) => <tr key={index}>
          <td data-label="Match">{candidate.source}</td>
          <td data-label={shown.reranked ? 'Reranker score' : 'Similarity'}>{formatThreshold(candidate.score)}</td>
          <td data-label="Shares a word">{candidate.sharesWord ? 'Yes' : 'No'}</td>
          <td data-label="Passed">{candidate.passed ? 'Yes' : 'No'}</td>
        </tr>)}</tbody>
      </table>}
      <small>{shown.mode === 'summarize' ? 'With summary' : 'Without summary'}{shown.thresholds ? ` · thresholds ${THRESHOLD_FIELDS.map(({ field }) => formatThreshold(shown.thresholds![field])).join(' / ')}` : ''}{shown.background !== null ? ` · other matches at ${formatThreshold(shown.background)}` : ''} · {shown.milliseconds.toLocaleString()} ms</small>
    </div>}
  </div>
}

export type MemoryOverrideDraft = { profileKey: string; fields: ThresholdDraft }

export function AgentActiveMemory({ agentId, agentName, override, onOverride, openMemoryStatus }: {
  openMemoryStatus: (agentId: string) => void
  agentId: string
  agentName: string
  override: MemoryOverrideDraft | null
  onOverride: (next: MemoryOverrideDraft | null) => void
}) {
  const id = useId()
  const [view, setView] = useState<ActiveMemoryView | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)
  const [busy, setBusy] = useState(false)
  const busyRef = useRef(false)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const profile = view?.profile ?? null
  const baseline = thresholdDraft(profile?.thresholds ?? null)
  const changedModels = override !== null && override.profileKey !== profile?.key
  const draft = override && !changedModels ? override.fields : baseline
  const mountedRef = useRef(true)
  // Set on every mount: StrictMode's simulated unmount must not leave the section believing it is gone.
  useEffect(() => {
    mountedRef.current = true
    return () => { mountedRef.current = false }
  }, [])

  useEffect(() => {
    let current = true
    setLoadError(null)
    api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/active-memory`)
      .then((value) => { if (current) setView(decodeActiveMemoryView(value)) })
      .catch((reason: unknown) => { if (current) setLoadError(failureText(reason, 'Could not read the active memory settings.')) })
    return () => { current = false }
  }, [agentId, attempt])

  // Requesting disables Calibrate now and withdrawing removes Withdraw request: focus goes to the other one, which is then usable.
  const calibrationToolbar = useRef<HTMLDivElement>(null)
  const calibration = (method: 'POST' | 'DELETE', done: string) => {
    void write('/calibrate', { method }, done)
      .finally(() => focusIfDropped(() => calibrationToolbar.current?.querySelector<HTMLElement>('button:enabled')))
  }
  /** One write at a time; its response is the whole view again. */
  async function write(path: string, init: RequestInit, done: string, optimistic?: ActiveMemoryView) {
    if (busyRef.current || !view) return
    const previous = view
    busyRef.current = true
    // A toggle shows its new value while the save runs; a refusal puts the server's value back.
    if (optimistic) setView(optimistic)
    setBusy(true)
    setError(null)
    setStatus(null)
    try {
      const next = decodeActiveMemoryView(await api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/active-memory${path}`, init))
      if (!mountedRef.current) return
      setView(next)
      if (path === '/override' && init.method === 'PUT') onOverride(null)
      setStatus(done)
    } catch (reason) {
      if (!mountedRef.current) return
      if (optimistic) setView(previous)
      setError(failureText(reason, 'Could not change the active memory settings.'))
    } finally {
      busyRef.current = false
      if (mountedRef.current) setBusy(false)
    }
  }
  const mutate = keepingFocus(write, inSection)

  const saveSetting = (key: keyof ActiveMemorySettingsValues, value: boolean) => {
    if (!view) return
    const body = { enabled: view.enabled, summarize: view.summarize, pastConversations: view.pastConversations, [key]: value }
    void mutate('', jsonRequest(body, 'PUT'), 'Saved.', { ...view, [key]: value })
  }
  const parsedDraft = parseThresholdDraft(draft)
  // The section sits inside the agent form, so Enter in an override field saves the override, never the agent, and the
  // fields carry no native range constraints that would block the agent's own save (parseThresholdDraft checks them).
  const saveOverride = () => {
    if (!changedModels && 'thresholds' in parsedDraft)
      void mutate('/override', jsonRequest({ thresholds: parsedDraft.thresholds }, 'PUT'), 'Override saved.')
  }
  const rate = view ? firedRate(view.usage) : null
  const outcomes = view ? outcomeRows(view.usage.outcomes) : []
  const nextCalibration = view ? nextCalibrationText(view, Date.now()) : null
  const inProgress = view ? calibrationInProgress(view) : false
  // A requested or running calibration finishes by itself: re-read the report until its result is there. A write in
  // progress owns the view, so a tick during one is skipped.
  useEffect(() => {
    if (!inProgress || busy) return
    let pending: AbortController | null = null
    const timer = window.setInterval(() => {
      if (busyRef.current || pending) return
      const controller = new AbortController()
      pending = controller
      api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/active-memory`, { signal: controller.signal })
        .then((value) => { if (!controller.signal.aborted && !busyRef.current) setView(decodeActiveMemoryView(value)) })
        .catch(() => { /* The next tick, or the user's next action, reads it again. */ })
        .finally(() => { pending = null })
    }, CALIBRATION_POLL_MILLISECONDS)
    return () => { window.clearInterval(timer); pending?.abort() }
  }, [agentId, inProgress, busy])

  return <section aria-labelledby={`${id}-title`} className={`${workspaceClasses.surface} agent-active-memory`}>
    <WorkspaceSurfaceHeader
      description="Before the agent answers, Harness looks in its memory and, when something clearly relevant is found, adds one short hidden note to your message. Show Injections in Chat displays the notes. They come from the Wiki, and from past conversations only when included. In a multi-user channel, only when its binding allows memory lookups."
      meta={busy ? 'Saving…' : status ?? undefined}
      title="Active memory"
      actions={<button type="button" onClick={() => openMemoryStatus(agentId)} title={`Read and update memory requests for ${agentName}`}>Open Memory status</button>}
      titleId={`${id}-title`}
    />
    {loadError && <div className="error" role="alert"><span>Active memory could not be read: {loadError}</span><button onClick={() => setAttempt((value) => value + 1)} type="button">Retry</button></div>}
    {!view && !loadError && <p className="muted" role="status">Loading active memory…</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {view && <>
      <div className="active-memory-settings">
        {settingRows.map(({ key, label, help }) => <label className="checkbox-label" key={key}>
          <input aria-describedby={`${id}-${key}-help`} aria-label={label} checked={view[key]} disabled={busy} type="checkbox"
            onChange={(event) => saveSetting(key, event.target.checked)} />
          <span>{label}<small id={`${id}-${key}-help`}>{help}</small></span>
        </label>)}
      </div>
      {view.bindingsEnabled !== undefined && view.bindingsEnabled > 0 && <p className="muted">Also on in {view.bindingsEnabled} channel {view.bindingsEnabled === 1 ? 'binding' : 'bindings'} of this agent.</p>}

      <ActiveMemoryTry agentId={agentId} disabled={busy} id={id} settingsKey={`${view.summarize}:${view.pastConversations}:${profile?.version ?? ''}`} />

      <h4>Last 7 days</h4>
      <p className="active-memory-usage">
        {view.usage.evaluated.toLocaleString()} {view.usage.evaluated === 1 ? 'message' : 'messages'} evaluated · {view.usage.injected.toLocaleString()} {view.usage.injected === 1 ? 'note' : 'notes'} added · fired {percent(rate)}
      </p>
      {outcomes.length > 0 && <ul aria-label="Outcomes" className="active-memory-outcomes">
        {outcomes.map((row) => <li key={row.outcome}><span>{row.label}</span><strong>{row.count.toLocaleString()}</strong></li>)}
      </ul>}

      <h4>Thresholds</h4>
      <small>A note is added when the best match reaches the minimum score and stands out from the other matches by the minimum margin. A match that shares no word with the message must also reach the semantic bypass. “With summary” passes up to four matches to the compaction model; “without summary” uses the single best match, so it is stricter.</small>
      {!profile
        ? <p className="muted">No embedding provider is set, so active memory cannot run and has no thresholds. An Administrator sets it in Settings → Connections.</p>
        : <>
          <p className="active-memory-profile">
            {profileSourceLabels[profile.source]}{profile.version !== null && ` · version ${profile.version}`}{profile.pinned && <span className="status-chip checking">Pinned</span>}
            <small>Profile <code>{profile.key}</code></small>
          </p>
          {profile.thresholds
            ? <ThresholdTable caption={`Current thresholds for ${agentName}`} thresholds={profile.thresholds} />
            : <p className="muted">These models have no calibrated thresholds yet, so no notes are added until a calibration fits them (Calibrate now below runs one without waiting for the weekly schedule) or you set an override.</p>}
        </>}

      <h4>Calibrations</h4>
      <small>Once a week Harness samples recent messages and uses the configured providers to find matching notes. The compaction provider receives sample text and candidate passages to judge their relevance.</small>
      {nextCalibration && <p className="muted" role={inProgress ? 'status' : undefined}>{nextCalibration}</p>}
      {view.calibrationRequestedAt !== undefined && <div className={workspaceClasses.toolbar} ref={calibrationToolbar}>
        <button aria-describedby={`${id}-calibrate-help`} disabled={busy || !canRequestCalibration(view)} type="button"
          onClick={() => calibration('POST', 'Calibration requested.')}>Calibrate now</button>
        {/* A request that has not started can be taken back; a run in progress finishes by itself. */}
        {view.calibrationRequestedAt && view.calibrations[0]?.status !== 'running' && <button className="secondary-button" disabled={busy} type="button"
          onClick={() => calibration('DELETE', 'Calibration request withdrawn.')}>Withdraw request</button>}
        <small id={`${id}-calibrate-help`}>{view.profile === null
          ? 'Needs an embedding provider.'
          : 'Runs the weekly calibration now, also before active memory is switched on: about 500 short calls to the compaction model, when it is idle.'}</small>
      </div>}
      {view.calibrations.length === 0
        ? <p className="muted">No weekly calibration has run for this agent yet.</p>
        : <ul aria-label="Calibrations" className="active-memory-calibrations">{view.calibrations.map((run) => {
          const { report } = run
          const reason = calibrationReasonText(report.reason)
          return <li key={run.id}>
            <strong>{calibrationStatusLabels[run.status]}</strong> <span className="muted">{date(run.startedAt)}{run.completedAt && ` – ${date(run.completedAt)}`}</span>
            {(report.sampleSize !== null || report.judged !== null) && <small>
              {report.sampleSize !== null && `${report.sampleSize} messages sampled`}{report.sampleSize !== null && report.judged !== null && ' · '}{report.judged !== null && `${report.judged} judged`}{report.positives !== null && ` · ${report.positives} relevant`}
            </small>}
            {report.estimatedPrecision && <small>Estimated precision: without summary {percent(report.estimatedPrecision.strict)} · with summary {percent(report.estimatedPrecision.summarize)}</small>}
            {report.firedRate && <small>Would fire: without summary {percent(report.firedRate.strict)} · with summary {percent(report.firedRate.summarize)}</small>}
            {report.changes.length > 0 && <small>{run.status === 'applied' ? 'Changes' : 'Would change'}: {report.changes.map(calibrationChangeText).join('; ')}</small>}
            {reason && <small>{reason}</small>}
          </li>
        })}</ul>}

      {changedModels && <p className="storage-warning" role="status">
        Your unsaved override belongs to a different model configuration. Return to those models or
        {' '}<button type="button" disabled={busy} onClick={() => onOverride(null)}>Discard override draft</button>.
      </p>}
      {profile && <>
        <h4>Version history</h4>
        {profile.history.length === 0
          ? <p className="muted">No stored versions for these models yet.</p>
          : <table className="devices-table active-memory-history">
            <caption className="visually-hidden">Threshold versions for {agentName}</caption>
            <thead><tr><th scope="col">Version</th><th scope="col">Source</th><th scope="col">Thresholds (score / margin / bypass)</th><th scope="col">Saved</th><th scope="col"><span className="visually-hidden">Actions</span></th></tr></thead>
            <tbody>{profile.history.map((entry) => <tr key={entry.version}>
              <td data-label="Version">{entry.version}{entry.pinned && <span className="status-chip checking">Pinned</span>}</td>
              <td data-label="Source">{profileSourceLabels[entry.source]}</td>
              <td data-label="Thresholds">{THRESHOLD_MODES.map(({ mode, label }) => <small key={mode}>{label}: {THRESHOLD_FIELDS.map(({ field }) => formatThreshold(entry.thresholds[mode][field])).join(' / ')}</small>)}</td>
              <td data-label="Saved">{date(entry.createdAt)}</td>
              <td className="devices-actions" data-label="Actions">{entry.version === profile.version
                ? <span className="muted">Current</span>
                : <button aria-label={`Revert to version ${entry.version}`} disabled={busy} type="button"
                  onClick={() => void mutate('/revert', jsonRequest({ version: entry.version }), `Reverted to version ${entry.version}.`)}>Revert</button>}</td>
            </tr>)}</tbody>
          </table>}

        <div aria-labelledby={`${id}-override-title`} className="active-memory-override" role="group">
          <h4 id={`${id}-override-title`}>Manual override</h4>
          <small>Pins these thresholds for {agentName}: weekly calibration no longer changes them until the override is removed.</small>
          {override && !changedModels && <p role="status">Unsaved thresholds. Choose Save override to apply them separately from the agent settings.</p>}
          <div className="active-memory-override-grid">
            {THRESHOLD_MODES.map(({ mode, label: modeLabel }) => THRESHOLD_FIELDS.map(({ field, label }) => <label key={`${mode}-${field}`}>
              <span>{modeLabel}: {label.toLowerCase()}</span>
              <input aria-label={`${modeLabel}: ${label.toLowerCase()}`} disabled={busy || changedModels} inputMode="decimal" step="any" type="number" value={draft[mode][field]}
                onChange={(event) => {
                  const next = { ...draft, [mode]: { ...draft[mode], [field]: event.target.value } }
                  const dirty = THRESHOLD_MODES.some(({ mode }) => THRESHOLD_FIELDS.some(({ field }) =>
                    next[mode][field] !== baseline[mode][field]))
                  onOverride(dirty ? { profileKey: profile.key, fields: next } : null)
                }}
                onKeyDown={(event) => { if (event.key === 'Enter') { event.preventDefault(); saveOverride() } }} />
            </label>))}
          </div>
          {'error' in parsedDraft && <small role="alert">{parsedDraft.error}</small>}
          <div className={workspaceClasses.toolbar}>
            <button disabled={busy || changedModels || 'error' in parsedDraft} onClick={saveOverride} type="button">Save override</button>
            {override && !changedModels && <button disabled={busy} onClick={() => onOverride(null)} type="button">Reset to saved thresholds</button>}
            <button disabled={busy || !profile.pinned} type="button"
              onClick={() => void mutate('/override', { method: 'DELETE' }, 'Override removed.')}>Remove override</button>
          </div>
        </div>
      </>}
    </>}
  </section>
}
