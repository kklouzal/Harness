import { useCallback, useEffect, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceBody, WorkspaceContent, WorkspaceFrame, WorkspaceHeader, WorkspaceRail, wrappingToolbarStyle } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { SkillModeControl, type SkillMode } from './SkillModeSettings.tsx'
import {
  canActivateSkill, decodeMiningStatus, decodeSkillDetail, decodeSkillMode, decodeSkillPage, emptySkillPageMessage, libraryListPath,
  librarySkillPath, SKILL_LIBRARY_PATH, type MiningStatus, type SkillDetail,
  type SkillLibraryRequest, type SkillSummary,
} from './skillLibrary.ts'

// Mining endpoints acknowledge with a bare JSON count.
function decodeQueuedCount(value: unknown): number {
  if (!Number.isSafeInteger(value) || (value as number) < 0) throw new Error('Invalid Skill Library mining response.')
  return value as number
}

// Server diagnostics are fixed codes (`category[:detail]; stage=…; reason=…`).
// Show what happened in words and keep the exact code available for support.
const miningFailureSummaries: Record<string, string> = {
  invalid_response: 'The learning provider returned a response that did not match the required format.',
  capacity_exceeded: 'The learning response exceeded its size bounds.',
  capacity_unavailable: 'The learning request did not fit the provider’s available capacity.',
  provider_context_unavailable: 'The provider’s context limits could not be determined.',
  provider_timeout: 'The learning provider timed out.',
  provider_transport: 'The learning provider could not be reached.',
  provider_unavailable: 'The learning provider was unavailable.',
  attempts_exhausted: 'Mining stopped after reaching its attempt limit.',
}

function describeMiningFailure(code: string): { summary: string; stage: string | null } | null {
  const summary = miningFailureSummaries[code.split(/[:;]/, 1)[0]!.trim()]
  if (!summary) return null
  return { summary, stage: /(?:^|;)\s*stage=([a-z_]+)/.exec(code)?.[1] ?? null }
}

const validationLabels: Record<string, string> = {
  evidence_reviewed: 'evidence reviewed',
  execution_tested: 'execution tested',
  transfer_tested: 'transfer tested',
}

const retirementLabels: Record<string, string> = {
  operator: 'Retired by you.',
  source_corrected: 'Retired because a source conversation was corrected.',
  privacy: 'Retired for privacy.',
  inactivity: 'Retired after a period without use.',
}

function MiningFailure({ code }: { code: string }) {
  const described = describeMiningFailure(code)
  if (!described) return <p className="error">Last mining failure: {code}</p>
  return <>
    <p className="error">Last mining failure: {described.summary}{described.stage ? ` Stage: ${described.stage}.` : ''}</p>
    <details className="muted">
      <summary>Diagnostic code</summary>
      <code>{code}</code>
    </details>
  </>
}

export function SkillLibraryView({ request: send = api, onContextChange }: { request?: SkillLibraryRequest; onContextChange?: () => void }) {
  const [mode, setMode] = useState<SkillMode | null>(null)
  const [pendingMode, setPendingMode] = useState<SkillMode | null>(null)
  const [skills, setSkills] = useState<SkillSummary[]>([])
  const [mining, setMining] = useState<MiningStatus | null>(null)
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [after, setAfter] = useState<string | null>(null)
  const [detail, setDetail] = useState<SkillDetail | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [refreshNeeded, setRefreshNeeded] = useState(false)
  const current = useRef<AbortController | null>(null)

  const perform = useCallback(async (action: (signal: AbortSignal) => Promise<void>) => {
    current.current?.abort()
    const controller = new AbortController()
    current.current = controller
    setBusy(true); setError(null); setNotice(null)
    try { await action(controller.signal) }
    catch (failure) {
      if (!controller.signal.aborted && current.current === controller)
        setError(failure instanceof Error ? failure.message : 'Could not update the Skill Library.')
    } finally {
      if (current.current === controller) setBusy(false)
    }
  }, [])

  const load = useCallback(async (signal: AbortSignal, cursor: string | null = null) => {
    const [settings, response, status] = await Promise.all([
      send<unknown>(`${SKILL_LIBRARY_PATH}/settings`, { signal }),
      send<unknown>(libraryListPath(cursor), { signal }),
      send<unknown>(`${SKILL_LIBRARY_PATH}/mining`, { signal }),
    ])
    const list = decodeSkillPage(response, cursor)
    const selectedMode = decodeSkillMode(settings)
    const miningStatus = decodeMiningStatus(status)
    if (signal.aborted) return
    setMode(selectedMode); setMining(miningStatus); setSkills(list.skills)
    setNextCursor(list.nextCursor); setAfter(cursor); setDetail(null); setRefreshNeeded(false)
  }, [send])

  // Mutations re-read the page being viewed (keyset cursor), not the first page.
  // The view mounts only when selected from top navigation. Leaving it aborts
  // every outstanding read/mutation response, never changes conversation state.
  useEffect(() => {
    void perform(load)
    return () => { current.current?.abort(); current.current = null }
  }, [load, perform])

  return <WorkspaceFrame labelledBy="skill-library-title" view="skill-library" rail={
    <WorkspaceRail label="Skill Library controls">
      <WorkspaceHeader eyebrow="Shared across your agents" title="Skill Library" titleId="skill-library-title" />
      <WorkspaceBody>
        <p>Reusable procedures learned from any of your agents are available to all of them. Facts and conversation history remain separately scoped.</p>
        <SkillModeControl mode={pendingMode ?? mode} disabled={busy} onChange={nextMode => {
          setPendingMode(nextMode)
          void perform(async signal => {
            try {
              const settings = await send<unknown>(`${SKILL_LIBRARY_PATH}/settings`, { ...jsonRequest({ mode: nextMode }, 'PUT'), signal })
              onContextChange?.()
              const savedMode = decodeSkillMode(settings)
              if (!signal.aborted) setMode(savedMode)
            } finally {
              setPendingMode(null)
            }
          })
        }} />
        <div className={`${workspaceClasses.toolbar} skill-library-actions`} style={wrappingToolbarStyle}>
          <ConfirmButton confirmLabel="Confirm mining" disabled={busy || mode === null || mode === 'disabled'}
            message="Enroll eligible past conversations across all your agents for skill mining? This uses the configured learning provider."
            onConfirm={() => void perform(async signal => {
              const enrolled = decodeQueuedCount(await send<unknown>(`${SKILL_LIBRARY_PATH}/mine`, { method: 'POST', signal }))
              if (!signal.aborted) setNotice(enrolled === 0 ? 'No additional conversation scopes were eligible for historical mining.' : `${enrolled.toLocaleString()} conversation ${enrolled === 1 ? 'scope' : 'scopes'} queued for mining. Refresh to check progress.`)
              await load(signal, after)
            })}>Mine past conversations</ConfirmButton>
          {mining !== null && mining.failed > 0 && <button type="button" disabled={busy || mode === null || mode === 'disabled'} onClick={() => void perform(async signal => {
            const retried = decodeQueuedCount(await send<unknown>(`${SKILL_LIBRARY_PATH}/mining/retry`, { method: 'POST', signal }))
            if (!signal.aborted) setNotice(`${retried.toLocaleString()} held mining ${retried === 1 ? 'packet' : 'packets'} queued for another attempt.`)
            await load(signal, after)
          })}>Retry held mining</button>}
          <button type="button" disabled={busy} onClick={() => void perform(load)}>Refresh</button>
        </div>
        <p className="muted">Mining is explicit for old history and uses provider resources. Switching to Active does not automatically activate existing shadow revisions. Retiring a procedure blocks future retrieval; deletion withdraws it across all agents.</p>
        {mining && <p role="status">
          Mining: {mining.pending.toLocaleString()} pending · {mining.completed.toLocaleString()} completed · {mining.failed.toLocaleString()} failed · {mining.stale.toLocaleString()} invalidated/superseded.
          {' '}Learning call attempts: {mining.calls.toLocaleString()}.
          {mining.promptTokens !== null && <> Input tokens: {mining.promptTokens.toLocaleString()}.</>}
          {mining.completionTokens !== null && <> Output tokens: {mining.completionTokens.toLocaleString()}.</>}
          {mining.unknownUsageCalls > 0 && <> Usage unavailable for {mining.unknownUsageCalls.toLocaleString()} {mining.unknownUsageCalls === 1 ? 'call' : 'calls'}.</>}
        </p>}
        {mining?.lastFailure && <MiningFailure code={mining.lastFailure} />}
      </WorkspaceBody>
    </WorkspaceRail>
  }>
    <WorkspaceContent label="Shared procedures">
      <WorkspaceHeader title="Reusable procedures" eyebrow="Owner-wide library" />
      <WorkspaceBody>
        <div aria-busy={busy}>
          {error && <p className="error" role="alert">{error}</p>}
          {notice && <p role="status">{notice}</p>}
          {mode === null && !error && <p className="muted" role="status">Loading the Skill Library…</p>}
          {mode !== null && skills.length === 0 && <p>{emptySkillPageMessage(after, refreshNeeded)}</p>}
          <ul className="skill-library-list">{skills.map(skill => <li key={skill.id} className={workspaceClasses.surface}>
            <h3>{skill.title}</h3>
            <p className="skill-library-note">Revision {skill.revision} · {skill.status} · Learned by {skill.originAgentName ?? 'a removed agent'}</p>
            {skill.retirementReason && <p className="skill-library-note">{retirementLabels[skill.retirementReason] ?? `Retired: ${skill.retirementReason.replaceAll('_', ' ')}.`}</p>}
            <div className={workspaceClasses.toolbar}>
              {detail?.id === skill.id
                ? <button aria-controls={`skill-detail-${skill.id}`} aria-expanded="true" type="button" disabled={busy} onClick={() => setDetail(null)}>Hide skill</button>
                : <button aria-expanded="false" type="button" disabled={busy} onClick={() => void perform(async signal => {
                  const value = decodeSkillDetail(await send<unknown>(librarySkillPath(skill.id), { signal }), skill.id)
                  if (!signal.aborted) setDetail(value)
                })}>Read skill</button>}
              {/* Retirement cannot be undone from this view, so it confirms like deletion. */}
              {skill.status !== 'retired' && <ConfirmButton confirmLabel="Confirm retire" disabled={busy} label={`Retire ${skill.title}`}
                message={`Retire “${skill.title}”? It stops being selected for all your agents and cannot be reactivated here; it stays listed as retired.`}
                onConfirm={() => void perform(async signal => {
                  await send<void>(librarySkillPath(skill.id, 'retire'), { method: 'POST', signal })
                  onContextChange?.()
                  if (!signal.aborted) {
                    setSkills(items => items.map(item => item.id === skill.id ? { ...item, status: 'retired' } : item))
                    setDetail(null); setNotice('Skill retired from future selection across all your agents.')
                  }
                  await load(signal, after)
                })}>Retire</ConfirmButton>}
              <ConfirmButton className="danger" confirmLabel="Confirm delete" disabled={busy} label={`Delete ${skill.title}`}
                message={`Permanently delete “${skill.title}” from the shared library? Active runs using it will stop across all your agents.`}
                onConfirm={() => void perform(async signal => {
                  await send<void>(librarySkillPath(skill.id), { method: 'DELETE', signal })
                  onContextChange?.()
                  if (!signal.aborted) {
                    setRefreshNeeded(true)
                    setSkills(items => items.filter(item => item.id !== skill.id))
                    setDetail(null); setNotice('Skill deleted and its guidance withdrawn across all your agents.')
                  }
                  await load(signal, after)
                })}>Delete</ConfirmButton>
            </div>
            {detail?.id === skill.id && <div id={`skill-detail-${skill.id}`}>
              <p>Revision {detail.revision} · validation: {validationLabels[detail.validation] ?? detail.validation.replaceAll('_', ' ')}. Review is not a new execution or transfer test.</p>
              <pre style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{detail.body}</pre>
              {canActivateSkill(mode, detail) && <button type="button" disabled={busy} onClick={() => void perform(async signal => {
                await send<void>(librarySkillPath(skill.id, 'activate'), { ...jsonRequest({ expectedRevision: detail.revision }), signal })
                onContextChange?.()
                if (!signal.aborted) {
                  setSkills(items => items.map(item => item.id === skill.id ? { ...item, status: 'active', revision: detail.revision } : item))
                  setDetail(null); setNotice('Reviewed skill activated for use across all your agents.')
                }
                await load(signal, after)
              })}>Activate reviewed skill</button>}
            </div>}
          </li>)}</ul>
          {(after || nextCursor) && <div className={workspaceClasses.toolbar}>
            <button type="button" disabled={busy || !after} onClick={() => void perform(load)}>First page</button>
            <button type="button" disabled={busy || !nextCursor} onClick={() => {
              if (nextCursor) void perform(signal => load(signal, nextCursor))
            }}>Next page</button>
          </div>}
        </div>
      </WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame>
}
