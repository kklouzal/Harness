// Settings → Runtime → Subagents: the instance-wide subagent limits (Administrators; docs/execution.md#subagents).
import { useEffect, useState, type FormEvent } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { decodeSubagentSettings, subagentLimits, subagentSettingsError, type SubagentLimit, type SubagentSettings } from './subagentSettings.ts'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { workspaceClasses } from './viewArchitecture.ts'

const PATH = '/api/settings/subagents'
type Draft = Record<SubagentLimit, string>
const draftOf = (settings: SubagentSettings): Draft =>
  Object.fromEntries(subagentLimits.map(limit => [limit.key, String(settings[limit.key])])) as Draft

export function SubagentSettingsForm() {
  const [saved, setSaved] = useState<SubagentSettings | null>(null)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [busy, setBusy] = useState(true)
  const [status, setStatus] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  // Offered after a failed load, and after a save refused because another Administrator saved first: reads the limits again.
  const [reloadOffered, setReloadOffered] = useState(false)
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    const controller = new AbortController()
    setBusy(true); setError(null); setReloadOffered(false)
    api<unknown>(PATH, { signal: controller.signal }).then(value => {
      const settings = decodeSubagentSettings(value)
      setSaved(settings); setDraft(draftOf(settings))
    }).catch((reason: unknown) => {
      if (controller.signal.aborted) return
      setError(failureText(reason, 'The subagent settings could not be loaded.')); setReloadOffered(true)
    }).finally(() => { if (!controller.signal.aborted) setBusy(false) })
    return () => controller.abort()
  }, [attempt])
  useReportUnsavedChanges('subagents', draft !== null && saved !== null && JSON.stringify(draft) !== JSON.stringify(draftOf(saved)))
  const invalid = draft ? subagentSettingsError(draft) : null
  // As the runtime form above it: nothing to save or discard until a limit differs from the saved one.
  const dirty = Boolean(draft && saved && subagentLimits.some(limit => draft[limit.key] !== String(saved[limit.key])))
  const save = async (event: FormEvent) => {
    event.preventDefault()
    if (!draft || !saved || invalid) return
    setBusy(true); setError(null); setStatus(null)
    try {
      const body = { ...Object.fromEntries(subagentLimits.map(limit => [limit.key, Number(draft[limit.key])])), revision: saved.revision }
      const settings = decodeSubagentSettings(await api<unknown>(PATH, jsonRequest(body, 'PUT')))
      setSaved(settings); setDraft(draftOf(settings)); setStatus('Saved.')
    } catch (reason) {
      setError(failureText(reason, 'The subagent settings could not be saved.'))
      setReloadOffered(reason instanceof ApiError && reason.status === 409)
    } finally { setBusy(false) }
  }
  return (
    <form aria-labelledby="subagent-settings-title" className={`${workspaceClasses.surface} ${workspaceClasses.form} settings-form`} noValidate onSubmit={save}>
      <WorkspaceSurfaceHeader description="Limits for every agent's subagents. They apply to the next delegation, start or wait."
        meta="Delegation" title="Subagents" titleId="subagent-settings-title" />
      {busy && !draft && <p className="muted" role="status">Loading subagent settings…</p>}
      {draft && subagentLimits.map(limit => <div key={limit.key} style={{ display: 'contents' }}>
        <label htmlFor={`subagent-${limit.key}`}>{limit.label}</label>
        <div className="settings-input-suffix"><input aria-describedby={`subagent-${limit.key}-help`} disabled={busy} id={`subagent-${limit.key}`}
          max={limit.maximum} min={limit.zeroAllowed ? 0 : limit.minimum} step="1" type="number" value={draft[limit.key]}
          onChange={event => { setDraft({ ...draft, [limit.key]: event.target.value }); setStatus(null); if (!reloadOffered) setError(null) }} /><span>{limit.unit}</span></div>
        <small id={`subagent-${limit.key}-help`}>{limit.help}</small>
      </div>)}
      {draft && invalid && <p className="field-error" role="alert">{invalid}</p>}
      {error && <p className="error" role="alert">{error}</p>}
      {reloadOffered && <div className="form-actions"><button className="secondary-button" disabled={busy} onClick={() => { setStatus(null); setAttempt(value => value + 1) }} type="button">
        {draft ? 'Reload saved limits' : 'Retry'}</button></div>}
      {status && <p className="workspace-success" role="status">{status}</p>}
      {draft && <div className="form-actions"><button disabled={busy || Boolean(invalid) || !dirty} type="submit">{busy ? 'Saving…' : 'Save subagent limits'}</button>
        <button aria-describedby="subagent-settings-title" className="secondary-button" disabled={busy || !dirty} onClick={() => { if (saved) setDraft(draftOf(saved)); setStatus(null); if (!reloadOffered) setError(null) }} type="button">Discard changes</button></div>}
    </form>
  )
}
