import { useEffect, useId, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import { decodeSkillMode } from './skillLibrary.ts'

export type SkillMode = 'disabled' | 'shadow' | 'active'

/** `mode` is the value to display: callers pass a requested mode while its save is pending. */
export function SkillModeControl({ mode, disabled, onChange }: {
  mode: SkillMode | null
  disabled: boolean
  onChange: (mode: SkillMode) => void
}) {
  const id = useId()
  return <>
    <label htmlFor={id}>Skill use across all agents</label>
    <select id={id} aria-describedby={`${id}-help`} disabled={disabled || mode === null} value={mode ?? 'disabled'} onChange={event => onChange(event.target.value as SkillMode)}>
      <option value="disabled">Disabled — no new learning or guidance</option>
      <option value="shadow">Shadow — learn without new guidance</option>
      <option value="active">Active — learn and use skills</option>
    </select>
    <p id={`${id}-help`} className="muted">Applies immediately to all your agents. Active mode does not activate existing shadow skills; review and activate those individually in the Skill Library. Previously delivered guidance remains until normal context compaction.</p>
  </>
}

/** Per-owner setting saved independently of the enclosing runtime settings form. */
export function SkillModeSettings({ onContextChange }: { onContextChange?: () => void } = {}) {
  const [mode, setMode] = useState<SkillMode | null>(null)
  const [pendingMode, setPendingMode] = useState<SkillMode | null>(null)
  const [busy, setBusy] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [saved, setSaved] = useState(false)
  const request = useRef<AbortController | null>(null)

  async function perform(nextMode?: SkillMode) {
    request.current?.abort()
    const controller = new AbortController()
    request.current = controller
    setBusy(true)
    setPendingMode(nextMode ?? null)
    setError(null)
    setSaved(false)
    try {
      const response = await api<unknown>('/api/skills/settings', {
        ...(nextMode === undefined ? {} : jsonRequest({ mode: nextMode }, 'PUT')),
        signal: controller.signal,
      })
      if (nextMode !== undefined) onContextChange?.()
      const result = decodeSkillMode(response)
      if (controller.signal.aborted || request.current !== controller) return
      setMode(result)
      setSaved(nextMode !== undefined)
    } catch (failure) {
      if (!controller.signal.aborted && request.current === controller)
        setError(failure instanceof Error ? failure.message : 'Could not update skill mode.')
    } finally {
      if (!controller.signal.aborted && request.current === controller) {
        setBusy(false)
        setPendingMode(null)
      }
    }
  }

  useEffect(() => {
    void perform()
    return () => { request.current?.abort(); request.current = null }
  }, [])

  return <fieldset aria-busy={busy} className="settings-timeouts">
    <legend>Dynamic skills</legend>
    <SkillModeControl mode={pendingMode ?? mode} disabled={busy} onChange={nextMode => void perform(nextMode)} />
    {busy && <p role="status">{pendingMode === null ? 'Loading skill mode…' : 'Saving skill mode…'}</p>}
    {saved && <p role="status">Skill mode saved.</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {error && <button type="button" disabled={busy} onClick={() => void perform()}>Reload skill mode</button>}
  </fieldset>
}
