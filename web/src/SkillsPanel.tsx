import { useEffect, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import { workspaceClasses } from './viewArchitecture.ts'

type SkillMode = 'disabled' | 'shadow' | 'active'
type SkillSummary = { id: string; title: string; status: string; revision: number; retirementReason: string | null }
type SkillPage = { skills: SkillSummary[]; hasMore: boolean; nextCursor: string | null }
type MiningStatus = { pending: number; completed: number; failed: number; stale: number; calls: number; promptTokens: number | null; completionTokens: number | null; unknownUsageCalls: number; lastFailure?: string | null }
type SkillDetail = { id: string; revision: number; status: string; body: string; validation: string }

export function SkillsPanel({ agentId }: { agentId: string }) {
  const [open, setOpen] = useState(false)
  const [mode, setMode] = useState<SkillMode | null>(null)
  const [skills, setSkills] = useState<SkillSummary[]>([])
  const [mining, setMining] = useState<MiningStatus | null>(null)
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [after, setAfter] = useState<string | null>(null)
  const [detail, setDetail] = useState<{ id: string; value: SkillDetail } | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const request = useRef<AbortController | null>(null)
  const path = `/api/agents/${encodeURIComponent(agentId)}/skills`
  useEffect(() => () => { request.current?.abort(); request.current = null }, [])

  async function perform(action: (signal: AbortSignal) => Promise<void>) {
    request.current?.abort()
    const controller = new AbortController()
    request.current = controller
    setBusy(true)
    setError(null)
    setNotice(null)
    try { await action(controller.signal) }
    catch (failure) {
      if (!controller.signal.aborted && request.current === controller)
        setError(failure instanceof Error ? failure.message : 'Could not update skills.')
    } finally {
      if (request.current === controller) setBusy(false)
    }
  }

  async function load(signal: AbortSignal, cursor: string | null = null) {
    const [settings, list, status] = await Promise.all([
      api<{ mode: SkillMode }>('/api/skills/settings', { signal }),
      api<SkillPage>(path + (cursor ? `?after=${encodeURIComponent(cursor)}` : ''), { signal }),
      api<MiningStatus>(`${path}/mining`, { signal }),
    ])
    if (signal.aborted) return
    setMode(settings.mode)
    setMining(status)
    setSkills(list.skills)
    setNextCursor(list.hasMore ? list.nextCursor : null)
    setAfter(cursor)
    setDetail(null)
  }

  return <details className={workspaceClasses.surface} open={open} onToggle={(event) => {
    const expanded = event.currentTarget.open
    setOpen(expanded)
    if (expanded && !busy) void perform(load)
  }}>
    <summary><strong>Learned skills</strong></summary>
    {open && <div aria-busy={busy}>
      <p>Learn reusable procedures from this agent’s settled conversation evidence. Guidance does not replace your instructions or prove that a task succeeded.</p>
      {error && <p className="error" role="alert">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      <label htmlFor="skill-mode">Skill use across all agents</label>
      <select id="skill-mode" disabled={busy || mode === null} value={mode ?? 'disabled'} onChange={(event) => {
        const nextMode = event.target.value as SkillMode
        void perform(async (signal) => {
          const settings = await api<{ mode: SkillMode }>('/api/skills/settings', { ...jsonRequest({ mode: nextMode }, 'PUT'), signal })
          if (!signal.aborted) setMode(settings.mode)
        })
      }}>
        <option value="disabled">Disabled — no new learning or guidance</option>
        <option value="shadow">Shadow — learn without new guidance</option>
        <option value="active">Active — learn and use skills</option>
      </select>
      <div className={workspaceClasses.toolbar}>
        <button type="button" disabled={busy || mode === null || mode === 'disabled'} onClick={() => void perform(async (signal) => {
          const enrolled = await api<number>(`${path}/mine`, { method: 'POST', signal })
          if (!signal.aborted) setNotice(enrolled === 0 ? 'No additional conversation scopes were eligible for historical mining.' : `${enrolled.toLocaleString()} conversation scopes queued for mining. Refresh to check progress.`)
          await load(signal)
        })}>Mine past conversations</button>
        {mining != null && mining.failed > 0 && <button type="button" disabled={busy || mode === null || mode === 'disabled'} onClick={() => void perform(async (signal) => {
          const retried = await api<number>(`${path}/mining/retry`, { method: 'POST', signal })
          if (!signal.aborted) setNotice(`${retried.toLocaleString()} held mining packets queued for another attempt.`)
          await load(signal)
        })}>Retry held mining</button>}
        <button type="button" disabled={busy} onClick={() => void perform(load)}>Refresh</button>
      </div>
      <p className="muted">Mining uses provider resources and may take time. Previously delivered guidance remains until normal context compaction; deleting a skill withdraws it.</p>
      {mining && <p role="status">
        Mining: {mining.pending.toLocaleString()} pending · {mining.completed.toLocaleString()} completed · {mining.failed.toLocaleString()} failed · {mining.stale.toLocaleString()} invalidated/superseded.
        {' '}Learning call attempts: {mining.calls.toLocaleString()}.
        {mining.promptTokens != null && <> Input tokens: {mining.promptTokens.toLocaleString()}.</>}
        {mining.completionTokens != null && <> Output tokens: {mining.completionTokens.toLocaleString()}.</>}
        {mining.unknownUsageCalls > 0 && <> Usage unavailable for {mining.unknownUsageCalls.toLocaleString()} calls.</>}
      </p>}
      {mining?.lastFailure && <p className="error">Last mining failure: {mining.lastFailure}</p>}
      {mode !== null && skills.length === 0 && <p>No learned skills for this agent yet.</p>}
      <ul>{skills.map((skill) => <li key={skill.id}>
        <strong>{skill.title}</strong> · revision {skill.revision} · {skill.status}
        {skill.retirementReason && <p>{skill.retirementReason}</p>}
        <div className={workspaceClasses.toolbar}>
          <button type="button" disabled={busy} onClick={() => void perform(async (signal) => {
            const value = await api<SkillDetail>(`${path}/${encodeURIComponent(skill.id)}`, { signal })
            if (!signal.aborted) setDetail({ id: skill.id, value })
          })}>Read skill</button>
          {skill.status !== 'retired' && <button type="button" disabled={busy} onClick={() => void perform(async (signal) => {
            await api<void>(`${path}/${encodeURIComponent(skill.id)}/retire`, { method: 'POST', signal })
            if (!signal.aborted) {
              setSkills((current) => current.map((item) => item.id === skill.id ? { ...item, status: 'retired' } : item))
              setDetail(null)
              setNotice('Skill retired from future selection.')
            }
            await load(signal)
          })}>Retire</button>}
          <button type="button" disabled={busy} onClick={() => {
            if (!window.confirm(`Permanently delete “${skill.title}” and withdraw its guidance? Active runs using it will stop.`)) return
            void perform(async (signal) => {
              await api<void>(`${path}/${encodeURIComponent(skill.id)}`, { method: 'DELETE', signal })
              if (!signal.aborted) {
                setSkills((current) => current.filter((item) => item.id !== skill.id))
                setDetail(null)
                setNotice('Skill deleted and its guidance withdrawn.')
              }
              await load(signal)
            })
          }}>Delete</button>
        </div>
        {detail?.id === skill.id && <div>
          <p>Revision {detail.value.revision} · validation: {detail.value.validation}</p>
          <pre style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{detail.value.body}</pre>
          {mode === 'active' && detail.value.id === skill.id && detail.value.status === 'shadow' && <button type="button" disabled={busy} onClick={() => void perform(async (signal) => {
            await api<void>(`${path}/${encodeURIComponent(skill.id)}/activate`, {
              ...jsonRequest({ expectedRevision: detail.value.revision }), signal,
            })
            if (!signal.aborted) {
              setSkills((current) => current.map((item) => item.id === skill.id ? { ...item, status: 'active', revision: detail.value.revision } : item))
              setDetail(null)
              setNotice('Reviewed skill activated for future tasks.')
            }
            await load(signal)
          })}>Activate reviewed skill</button>}
        </div>}
      </li>)}</ul>
      {(after || nextCursor) && <div className={workspaceClasses.toolbar}>
        <button type="button" disabled={busy || !after} onClick={() => void perform(load)}>First page</button>
        <button type="button" disabled={busy || !nextCursor} onClick={() => {
          if (nextCursor) void perform((signal) => load(signal, nextCursor))
        }}>Next page</button>
      </div>}
    </div>}
  </details>
}
