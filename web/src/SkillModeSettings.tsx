import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react'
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
  const select = useRef<HTMLSelectElement>(null)
  const restoreFocus = useRef(false)
  const unavailable = disabled || mode === null
  // The field is disabled while its own change is saved, which drops the keyboard focus it had. It gets the focus
  // back when it is enabled again, unless the person has moved on meanwhile.
  useLayoutEffect(() => {
    if (unavailable || !restoreFocus.current) return
    restoreFocus.current = false
    if (document.activeElement === document.body) select.current?.focus()
  }, [unavailable])
  return <>
    <label htmlFor={id}>Skill use across all agents</label>
    <select id={id} ref={select} aria-describedby={`${id}-help`} disabled={unavailable} value={mode ?? 'disabled'} onChange={event => {
      restoreFocus.current = document.activeElement === event.target
      onChange(event.target.value as SkillMode)
    }}>
      <option value="disabled">Disabled</option>
      <option value="shadow">Shadow — learn only</option>
      <option value="active">Active — learn and use</option>
    </select>
    <p id={`${id}-help`} className="muted">Applies to all your agents at once. Disabled learns and supplies nothing. Skills learned in Shadow stay unused until you activate each one in the Skill Library. Guidance an agent already received stays in its conversation until that conversation is compacted.</p>
  </>
}

export type SkillModeSetting = {
  mode: SkillMode | null
  pendingMode: SkillMode | null
  busy: boolean
  error: string | null
  saved: boolean
  /** Reads the saved mode; skipped while a save is pending, whose response is newer. */
  load(): Promise<void>
  save(mode: SkillMode): Promise<void>
}

/**
 * The owner's skill mode and its requests, which live as long as the caller: unmounting the caller
 * aborts them. Settings keeps this in its always-mounted owner, so leaving or reopening the runtime
 * form neither aborts a pending save nor lets the reopened form's read replace that save's result.
 * A save invalidates every older read (generation), and reads started while it is pending are skipped.
 */
export function useSkillModeSetting(onContextChange?: () => void, request: typeof api = api): SkillModeSetting {
  const [mode, setMode] = useState<SkillMode | null>(null)
  const [pendingMode, setPendingMode] = useState<SkillMode | null>(null)
  const [busy, setBusy] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [saved, setSaved] = useState(false)
  const generation = useRef(0)
  const writePending = useRef(false)
  const lifetime = useRef<AbortController | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    return () => { controller.abort(); lifetime.current = null; writePending.current = false }
  }, [])

  async function perform(nextMode?: SkillMode) {
    const signal = lifetime.current?.signal
    if (!signal || writePending.current) return
    const write = nextMode !== undefined
    if (write) writePending.current = true
    const current = ++generation.current
    setBusy(true)
    setPendingMode(nextMode ?? null)
    setError(null)
    setSaved(false)
    try {
      const response = await request<unknown>('/api/skills/settings', {
        ...(write ? jsonRequest({ mode: nextMode }, 'PUT') : {}),
        signal,
      })
      if (write) onContextChange?.()
      const result = decodeSkillMode(response)
      if (signal.aborted || current !== generation.current) return
      setMode(result)
      setSaved(write)
    } catch (failure) {
      if (!signal.aborted && current === generation.current)
        setError(failure instanceof Error ? failure.message : 'Could not update skill mode.')
    } finally {
      if (write && lifetime.current?.signal === signal) writePending.current = false
      if (!signal.aborted && current === generation.current) {
        setBusy(false)
        setPendingMode(null)
      }
    }
  }

  return { mode, pendingMode, busy, error, saved, load: () => perform(), save: (next) => perform(next) }
}

/** Per-owner setting saved independently of the enclosing runtime settings form. Without `setting`,
 * the component owns its requests itself. */
export function SkillModeSettings({ onContextChange, setting }: { onContextChange?: () => void; setting?: SkillModeSetting } = {}) {
  const own = useSkillModeSetting(setting ? undefined : onContextChange)
  const { mode, pendingMode, busy, error, saved, load, save } = setting ?? own
  useEffect(() => {
    void load()
    // Each mount reads the saved mode once; `load` is a fresh closure per render of the owner.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  return <fieldset aria-busy={busy} className="settings-timeouts">
    <legend id="runtime-skills">Dynamic skills</legend>
    <SkillModeControl mode={pendingMode ?? mode} disabled={busy} onChange={nextMode => void save(nextMode)} />
    {busy && <p role="status">{pendingMode === null ? 'Loading skill mode…' : 'Saving skill mode…'}</p>}
    {saved && <p role="status">Skill mode saved.</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {error && <button type="button" disabled={busy} onClick={() => void load()}>Reload skill mode</button>}
  </fieldset>
}
