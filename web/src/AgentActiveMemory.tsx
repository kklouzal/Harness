// The agent editor's Active memory section (docs/design/active-memory.md sections 2 and 10): the agent's three settings,
// saved on change through their own route, and the report of the last 7 days, the gate thresholds and the weekly
// calibrations, with revert and a manual override. Mount it with `key={agentId}` so another agent starts clean. It renders
// inside the agent form, so none of its controls submits: settings save on change and the override on its own button.
import { useEffect, useId, useRef, useState } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import {
  THRESHOLD_FIELDS,
  THRESHOLD_MODES,
  calibrationReasonText,
  calibrationStatusLabels,
  decodeActiveMemoryView,
  firedRate,
  formatThreshold,
  outcomeRows,
  parseThresholdDraft,
  percent,
  profileSourceLabels,
  thresholdDraft,
  type ActiveMemorySettingsValues,
  type ActiveMemoryThresholds,
  type ActiveMemoryView,
  type ThresholdDraft,
} from './activeMemory.ts'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { formatDateTime } from './dateTime.ts'

const date = (value: string) => formatDateTime(value)

const settingRows: { key: keyof ActiveMemorySettingsValues; label: string; help: string }[] = [
  { key: 'enabled', label: 'Active memory', help: 'Off by default. Web conversations follow this setting; each channel binding sets its own.' },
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

export function AgentActiveMemory({ agentId, agentName }: { agentId: string; agentName: string }) {
  const id = useId()
  const [view, setView] = useState<ActiveMemoryView | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)
  const [busy, setBusy] = useState(false)
  const busyRef = useRef(false)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [draft, setDraft] = useState<ThresholdDraft>(() => thresholdDraft(null))
  const mountedRef = useRef(true)
  // Set on every mount: StrictMode's simulated unmount must not leave the section believing it is gone.
  useEffect(() => {
    mountedRef.current = true
    return () => { mountedRef.current = false }
  }, [])

  function publish(next: ActiveMemoryView) {
    setView(next)
    setDraft(thresholdDraft(next.profile?.thresholds ?? null))
  }

  useEffect(() => {
    let current = true
    setLoadError(null)
    api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/active-memory`)
      .then((value) => { if (current) publish(decodeActiveMemoryView(value)) })
      .catch((reason: unknown) => { if (current) setLoadError(failureText(reason, 'Could not read the active memory settings.')) })
    return () => { current = false }
  }, [agentId, attempt])

  /** One write at a time; its response is the whole view again. */
  async function mutate(path: string, init: RequestInit, done: string, optimistic?: ActiveMemoryView) {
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
      publish(next)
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

  const saveSetting = (key: keyof ActiveMemorySettingsValues, value: boolean) => {
    if (!view) return
    const body = { enabled: view.enabled, summarize: view.summarize, pastConversations: view.pastConversations, [key]: value }
    void mutate('', jsonRequest(body, 'PUT'), 'Saved.', { ...view, [key]: value })
  }
  const parsedDraft = parseThresholdDraft(draft)
  // The section sits inside the agent form, so Enter in an override field saves the override, never the agent, and the
  // fields carry no native range constraints that would block the agent's own save (parseThresholdDraft checks them).
  const saveOverride = () => {
    if ('thresholds' in parsedDraft)
      void mutate('/override', jsonRequest({ thresholds: parsedDraft.thresholds }, 'PUT'), 'Override saved.')
  }
  const profile = view?.profile ?? null
  const rate = view ? firedRate(view.usage) : null
  const outcomes = view ? outcomeRows(view.usage.outcomes) : []

  return <section aria-labelledby={`${id}-title`} className={`${workspaceClasses.surface} agent-active-memory`}>
    <WorkspaceSurfaceHeader
      description="Notes are hidden memory hints added to this agent’s user messages when something relevant is found; Show Injections displays them. They come from the Wiki, and from past conversations only when included. Never in multi-user channels."
      meta={busy ? 'Saving…' : status ?? undefined}
      title="Active memory"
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

      <h4>Last 7 days</h4>
      <p className="active-memory-usage">
        {view.usage.evaluated.toLocaleString()} {view.usage.evaluated === 1 ? 'message' : 'messages'} evaluated · {view.usage.injected.toLocaleString()} {view.usage.injected === 1 ? 'note' : 'notes'} added · fired {percent(rate)}
      </p>
      {outcomes.length > 0 && <ul aria-label="Outcomes" className="active-memory-outcomes">
        {outcomes.map((row) => <li key={row.outcome}><span>{row.label}</span><strong>{row.count.toLocaleString()}</strong></li>)}
      </ul>}

      <h4>Thresholds</h4>
      {!profile
        ? <p className="muted">No embedding provider is set for embeddings, so active memory cannot run and has no thresholds.</p>
        : <>
          <p className="active-memory-profile">
            {profileSourceLabels[profile.source]}{profile.version !== null && ` · version ${profile.version}`}{profile.pinned && <span className="status-chip checking">Pinned</span>}
            <small>Profile <code>{profile.key}</code></small>
          </p>
          {profile.thresholds
            ? <ThresholdTable caption={`Current thresholds for ${agentName}`} thresholds={profile.thresholds} />
            : <p className="muted">These models have no calibrated thresholds yet, so no notes are added until the weekly calibration fits them or you set an override.</p>}
        </>}

      <h4>Calibrations</h4>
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
            {report.changes.length > 0 && <small>Changes: {report.changes.map((change) => `${change.mode} ${change.field} ${formatThreshold(change.from)} → ${formatThreshold(change.to)}`).join('; ')}</small>}
            {reason && <small>{reason}</small>}
          </li>
        })}</ul>}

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
          <div className="active-memory-override-grid">
            {THRESHOLD_MODES.map(({ mode, label: modeLabel }) => THRESHOLD_FIELDS.map(({ field, label }) => <label key={`${mode}-${field}`}>
              <span>{modeLabel}: {label.toLowerCase()}</span>
              <input aria-label={`${modeLabel}: ${label.toLowerCase()}`} disabled={busy} inputMode="decimal" step="any" type="number" value={draft[mode][field]}
                onChange={(event) => setDraft((current) => ({ ...current, [mode]: { ...current[mode], [field]: event.target.value } }))}
                onKeyDown={(event) => { if (event.key === 'Enter') { event.preventDefault(); saveOverride() } }} />
            </label>))}
          </div>
          {'error' in parsedDraft && <small role="alert">{parsedDraft.error}</small>}
          <div className={workspaceClasses.toolbar}>
            <button disabled={busy || 'error' in parsedDraft} onClick={saveOverride} type="button">Save override</button>
            <button disabled={busy || !profile.pinned} type="button"
              onClick={() => void mutate('/override', { method: 'DELETE' }, 'Override removed.')}>Remove override</button>
          </div>
        </div>
      </>}
    </>}
  </section>
}
