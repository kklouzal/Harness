import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceBody, WorkspaceContent, WorkspaceFrame, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { SkillModeControl, type SkillMode } from './SkillModeSettings.tsx'
import {
  canActivateSkill, decodeMiningStatus, decodeSkillDetail, decodeSkillMode, decodeSkillPage, describeMiningFailure, describeMiningRetry, describeSkillRetention,
  emptySkillPageMessage, libraryListPath, librarySkillPath, MINING_STALE_MEANING, miningIsMoving, noSkillFilter, SKILL_GONE_NOTICE, skillIsGone,
  SKILL_LIBRARY_PATH, skillNeighbour, SKILL_QUERY_MAX_LENGTH, skillStatusLabels, skillStatusMeaning, skillTextSegments, type MiningStatus, type SkillCounts, type SkillDetail, type SkillFilter,
  type SkillLibraryRequest, type SkillStatus, type SkillSummary,
} from './skillLibrary.ts'

// Mining endpoints acknowledge with a bare JSON count.
function decodeQueuedCount(value: unknown): number {
  if (!Number.isSafeInteger(value) || (value as number) < 0) throw new Error('Invalid Skill Library mining response.')
  return value as number
}

const validationLabels: Record<string, string> = {
  evidence_reviewed: 'Checked against the conversations it was learned from; it has not been re-run as a test.',
  execution_tested: 'Tested by running it.',
  transfer_tested: 'Tested on a different task.',
}

const retirementLabels: Record<string, string> = {
  operator: 'Retired by you.',
  source_corrected: 'Retired because a source conversation was corrected.',
  privacy: 'Retired for privacy.',
  inactivity: 'Retired after a period without use.',
}

const statusTones: Record<SkillStatus, string> = { active: 'tone-positive', shadow: 'tone-info', retired: '' }
const statusFilters: readonly (SkillStatus | null)[] = [null, 'active', 'shadow', 'retired']
const MINING_POLL_MS = 20_000
const SEARCH_DELAY_MS = 300

const formatDate = (time: number) => new Date(time).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })
const plural = (count: number, one: string, many = `${one}s`) => `${count.toLocaleString()} ${count === 1 ? one : many}`

function MiningFailure({ code }: { code: string }) {
  const described = describeMiningFailure(code)
  if (!described) return <p className="error">Last failure: {code}</p>
  return <>
    <p className="error">Last failure: {described.summary}{described.stage ? ` It happened while ${described.stage}.` : ''}</p>
    <details className="muted">
      <summary>Diagnostic code</summary>
      <code>{code}</code>
    </details>
  </>
}

function SkillText({ text }: { text: string }) {
  return <>{skillTextSegments(text).map((segment, index) => segment.code ? <code key={index}>{segment.text}</code> : segment.text)}</>
}

function SkillSection({ title, items, ordered = false }: { title: string; items: string[]; ordered?: boolean }) {
  if (items.length === 0) return null
  const List = ordered ? 'ol' : 'ul'
  return <>
    <h4>{title}</h4>
    <List>{items.map((item, index) => <li key={index}><SkillText text={item} /></li>)}</List>
  </>
}

/** The reviewed procedure as its parts; the exact text sent to agents stays available below it. */
function SkillBody({ detail }: { detail: SkillDetail }) {
  const document = detail.document
  if (!document) return <pre className="skill-library-raw">{detail.body}</pre>
  return <div className="skill-library-document">
    <p><SkillText text={document.summary} /></p>
    <h4>Use when</h4>
    <p><SkillText text={document.useWhen} /></p>
    <SkillSection title="Prerequisites" items={document.requires} />
    <SkillSection title="Procedure" items={document.procedure} ordered />
    <SkillSection title="Avoid" items={document.avoid} />
    <SkillSection title="Verification" items={document.verify} />
    <SkillSection title="Capability requirements" items={document.capabilityRequirements} />
    <details>
      <summary>Exact text agents receive</summary>
      <pre className="skill-library-raw">{detail.body}</pre>
    </details>
  </div>
}

type Place = 'rail' | 'content'
type Message = { text: string; place: Place }
const SEARCH_ID = 'skill-library-search'
const readButtonId = (skillId: string) => `skill-read-${skillId}`

export function SkillLibraryView({ request: send = api, onContextChange }: { request?: SkillLibraryRequest; onContextChange?: () => void }) {
  const [mode, setMode] = useState<SkillMode | null>(null)
  const [pendingMode, setPendingMode] = useState<SkillMode | null>(null)
  const [skills, setSkills] = useState<SkillSummary[]>([])
  const [counts, setCounts] = useState<SkillCounts | null>(null)
  const [mining, setMining] = useState<MiningStatus | null>(null)
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [after, setAfter] = useState<string | null>(null)
  // Cursors of the pages before the one shown, oldest first; the first page's cursor is null.
  const [trail, setTrail] = useState<(string | null)[]>([])
  const [filter, setFilter] = useState<SkillFilter>(noSkillFilter)
  const [queryText, setQueryText] = useState('')
  const [detail, setDetail] = useState<SkillDetail | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<Message | null>(null)
  const [notice, setNotice] = useState<Message | null>(null)
  const [refreshNeeded, setRefreshNeeded] = useState(false)
  const [newResults, setNewResults] = useState(false)
  const current = useRef<AbortController | null>(null)
  const completedMining = useRef<number | null>(null)
  const requestedQuery = useRef('')
  const shown = useRef({ after, filter })
  shown.current = { after, filter }

  // Every control is disabled while a request runs, which drops the keyboard focus from the one that started it.
  // When the request ends the focus returns to that control, or, when it is gone or unavailable by then (a deleted
  // row, a Retire control on a now retired skill, Next page on the last page), to the first of `fallbackIds` that is.
  const focusAfter = useRef<{ element: Element | null; fallbackIds: readonly string[] } | null>(null)
  useLayoutEffect(() => {
    if (busy) return
    const wanted = focusAfter.current
    focusAfter.current = null
    // Focus elsewhere means the person moved on meanwhile; it is theirs.
    if (!wanted || !(wanted.element instanceof HTMLElement) || wanted.element === document.body || document.activeElement !== document.body) return
    const usable = (element: HTMLElement | null) => element !== null && element.isConnected && !(element as HTMLButtonElement).disabled
    const target = usable(wanted.element) ? wanted.element
      : wanted.fallbackIds.map(id => document.getElementById(id)).find(usable)
    target?.focus()
  }, [busy])

  const perform = useCallback(async (action: (signal: AbortSignal) => Promise<void>, place: Place = 'content', fallbackIds: readonly string[] = []) => {
    current.current?.abort()
    const controller = new AbortController()
    current.current = controller
    focusAfter.current = { element: document.activeElement, fallbackIds }
    setBusy(true); setError(null); setNotice(null)
    try { await action(controller.signal) }
    catch (failure) {
      if (!controller.signal.aborted && current.current === controller)
        setError({ text: failure instanceof Error ? failure.message : 'Could not update the Skill Library.', place })
    } finally {
      if (current.current === controller) setBusy(false)
    }
  }, [])

  // Reads the mode, one page and the mining status. Without arguments it re-reads the page being shown.
  // `pageTrail` is the trail of the page being opened; it is adopted only when the page arrives.
  const load = useCallback(async (signal: AbortSignal, cursor: string | null = shown.current.after, pageFilter: SkillFilter = shown.current.filter,
    pageTrail?: (string | null)[]) => {
    const [settings, response, status] = await Promise.all([
      send<unknown>(`${SKILL_LIBRARY_PATH}/settings`, { signal }),
      send<unknown>(libraryListPath(cursor, pageFilter), { signal }),
      send<unknown>(`${SKILL_LIBRARY_PATH}/mining`, { signal }),
    ])
    const list = decodeSkillPage(response, cursor)
    const selectedMode = decodeSkillMode(settings)
    const miningStatus = decodeMiningStatus(status)
    if (signal.aborted) return
    setMode(selectedMode); setMining(miningStatus); setSkills(list.skills); setCounts(list.counts ?? null)
    setNextCursor(list.nextCursor); setAfter(cursor); setFilter(pageFilter); setDetail(null); setRefreshNeeded(false); setNewResults(false)
    if (pageTrail) setTrail(pageTrail)
    completedMining.current = miningStatus.completed
    requestedQuery.current = pageFilter.query
  }, [send])

  // A skill another tab or the retention sweep removed answers 404. That is not a failure of this request to
  // puzzle over: the list is read again and says so.
  const onSkill = useCallback(async (signal: AbortSignal, action: () => Promise<void>) => {
    try { await action() }
    catch (failure) {
      if (!skillIsGone(failure) || signal.aborted) throw failure
      await load(signal)
      if (!signal.aborted) setNotice({ text: SKILL_GONE_NOTICE, place: 'content' })
    }
  }, [load])

  // Mutations re-read the page being viewed (its cursor and filter), not the first page.
  // The view mounts only when selected from top navigation. Leaving it aborts
  // every outstanding read/mutation response, never changes conversation state.
  useEffect(() => {
    void perform(signal => load(signal, null, noSkillFilter))
    return () => { current.current?.abort(); current.current = null }
  }, [load, perform])

  const showFirstPage = useCallback((pageFilter: SkillFilter, fallbackIds: readonly string[] = [SEARCH_ID]) => {
    requestedQuery.current = pageFilter.query
    void perform(signal => load(signal, null, pageFilter, []), 'content', fallbackIds)
  }, [load, perform])

  // Typing searches after a short pause; Enter (the form) searches at once. A search that failed is
  // not repeated by itself: editing the text or pressing Enter tries again.
  useEffect(() => {
    const query = queryText.trim()
    if (busy || query === filter.query || query === requestedQuery.current) return
    const timer = window.setTimeout(() => showFirstPage({ status: shown.current.filter.status, query }), SEARCH_DELAY_MS)
    return () => window.clearTimeout(timer)
  }, [busy, queryText, filter.query, showFirstPage])

  // While mining can move (work in progress or conversations still to read) its counters follow along
  // quietly. Nothing else is touched, so an opened skill or an armed confirmation stays as it is; new results
  // are announced, not swapped in.
  const moving = miningIsMoving(mining, mode)
  useEffect(() => {
    if (!moving) return
    const controller = new AbortController()
    const timer = window.setInterval(() => {
      if (document.visibilityState !== 'visible') return
      void send<unknown>(`${SKILL_LIBRARY_PATH}/mining`, { signal: controller.signal }).then(value => {
        const status = decodeMiningStatus(value)
        if (controller.signal.aborted) return
        if (completedMining.current !== null && status.completed > completedMining.current) setNewResults(true)
        completedMining.current = status.completed
        setMining(status)
      }).catch(() => { /* The next tick or Refresh reports a lasting failure. */ })
    }, MINING_POLL_MS)
    return () => { controller.abort(); window.clearInterval(timer) }
  }, [moving, send])

  const filtered = filter.status !== null || filter.query !== ''
  const total = counts ? counts.active + counts.shadow + counts.retired : null
  const learningOff = mode === 'disabled'
  const miningBlocked = busy || mode === null || learningOff
  const messages = (place: Place) => <>
    {error?.place === place && <p className="error" role="alert">{error.text}</p>}
    {notice?.place === place && <p className="skill-library-notice" role="status">{notice.text}</p>}
  </>
  const now = Date.now()

  return <WorkspaceFrame labelledBy="skill-library-title" railLabel="Library controls" view="skill-library" rail={
    <WorkspaceRail label="Skill Library controls">
      <WorkspaceHeader eyebrow="Shared across your agents" title="Skill Library" titleId="skill-library-title" />
      <WorkspaceBody>
        <p>Procedures your agents worked out in past conversations. Every agent of yours can use them; memories and conversations stay with their own agent.</p>
        <SkillModeControl mode={pendingMode ?? mode} disabled={busy} onChange={nextMode => {
          setPendingMode(nextMode)
          void perform(async signal => {
            try {
              const settings = await send<unknown>(`${SKILL_LIBRARY_PATH}/settings`, { ...jsonRequest({ mode: nextMode }, 'PUT'), signal })
              onContextChange?.()
              const savedMode = decodeSkillMode(settings)
              if (signal.aborted) return
              setMode(savedMode); setNotice({ text: 'Skill mode saved.', place: 'rail' })
              // What waits to be read, and whether anything can move, depends on the mode.
              const status = decodeMiningStatus(await send<unknown>(`${SKILL_LIBRARY_PATH}/mining`, { signal }))
              if (!signal.aborted) { completedMining.current = status.completed; setMining(status) }
            } finally {
              setPendingMode(null)
            }
          }, 'rail')
        }} />
        {messages('rail')}
        <section aria-labelledby="skill-mining-title" className="skill-library-mining">
          <h3 id="skill-mining-title" tabIndex={-1}>Learning from conversations</h3>
          <p className="muted">New work is learned from automatically. Older conversations are read only when you ask, which uses the skill-learning provider.</p>
          {mining?.learningProviderReady === false && !learningOff &&
            <p className="storage-warning" role="status">No usable skill-learning provider is selected, so nothing can be learned. An Administrator chooses one in Settings → Connections.</p>}
          <div className={`${workspaceClasses.toolbar} skill-library-actions`}>
            <ConfirmButton confirmLabel="Confirm mining" disabled={miningBlocked}
              message="Read eligible past conversations of all your agents for reusable procedures? This uses the skill-learning provider."
              onConfirm={() => void perform(async signal => {
                const enrolled = decodeQueuedCount(await send<unknown>(`${SKILL_LIBRARY_PATH}/mine`, { method: 'POST', signal }))
                if (!signal.aborted) setNotice({ text: enrolled === 0 ? 'No further past conversations were eligible.' : `${plural(enrolled, 'past conversation')} queued for mining. Progress shows below.`, place: 'rail' })
                await load(signal)
              }, 'rail')}>Mine past conversations</ConfirmButton>
            {mining !== null && mining.failed > 0 && <button type="button" disabled={miningBlocked} onClick={() => void perform(async signal => {
              const retried = decodeQueuedCount(await send<unknown>(`${SKILL_LIBRARY_PATH}/mining/retry`, { method: 'POST', signal }))
              if (!signal.aborted) setNotice({ text: describeMiningRetry(retried, mining.failed), place: 'rail' })
              await load(signal)
            }, 'rail', ['skill-mining-title'])}>Retry failed</button>}
          </div>
          {learningOff && <p className="muted">Skill use is Disabled. Choose Shadow or Active above to learn from conversations.</p>}
          {mining && <>
            <dl aria-label="Mining progress" className="skill-library-progress">
              <div><dt>In progress</dt><dd>{mining.pending.toLocaleString()}</dd></div>
              <div><dt>Finished</dt><dd>{mining.completed.toLocaleString()}</dd></div>
              <div><dt>Failed</dt><dd>{mining.failed.toLocaleString()}</dd></div>
              <div title={MINING_STALE_MEANING}><dt>Out of date</dt><dd>{mining.stale.toLocaleString()}</dd></div>
            </dl>
            {mining.stale > 0 && <p className="muted">Out of date: {MINING_STALE_MEANING}</p>}
            {mining.waiting !== undefined && mining.waiting > 0 && <p className="muted" role="status">
              {plural(mining.waiting, 'conversation')} still to read{learningOff ? '; paused while skill use is Disabled'
                : mining.learningProviderReady === false ? '; waiting for a skill-learning provider' : ''}.
            </p>}
            {mining.calls > 0 && <p className="muted">
              {plural(mining.calls, 'provider call')}
              {mining.promptTokens !== null && <> · {mining.promptTokens.toLocaleString()} input tokens</>}
              {mining.completionTokens !== null && <> · {mining.completionTokens.toLocaleString()} output tokens</>}
              {mining.unknownUsageCalls > 0 && <> · usage not reported for {plural(mining.unknownUsageCalls, 'call')}</>}
            </p>}
          </>}
          {mining?.lastFailure && <MiningFailure code={mining.lastFailure} />}
        </section>
      </WorkspaceBody>
    </WorkspaceRail>
  }>
    <WorkspaceContent label="Shared procedures">
      <WorkspaceHeader title="Reusable procedures" eyebrow="For all your agents"
        meta={total === null ? undefined : `${plural(total, 'skill')}${counts && counts.shadow > 0 ? ` · ${counts.shadow.toLocaleString()} waiting for activation` : ''}`}
        actions={<button type="button" disabled={busy} onClick={() => void perform(signal => load(signal))}>Refresh</button>} />
      <WorkspaceBody>
        <div aria-busy={busy}>
          <form className="skill-library-filter" role="search" onSubmit={event => {
            event.preventDefault()
            // Starting a read abandons the request in progress, which may be a save; the typed text is searched
            // for by itself once that request ends.
            if (!busy) showFirstPage({ status: filter.status, query: queryText.trim() })
          }}>
            <label className="visually-hidden" htmlFor={SEARCH_ID}>Search skills</label>
            <input id={SEARCH_ID} type="search" maxLength={SKILL_QUERY_MAX_LENGTH} placeholder="Search titles and summaries"
              value={queryText} onChange={event => setQueryText(event.target.value)} />
            <div aria-label="Show" className="skill-library-statuses" role="group">
              {statusFilters.map(value => <button key={value ?? 'all'} type="button" aria-pressed={filter.status === value} disabled={busy}
                onClick={() => { if (filter.status !== value) showFirstPage({ status: value, query: queryText.trim() }) }}>
                {value === null ? 'All' : skillStatusLabels[value]}
                {counts && <span className="count-badge">{(value === null ? total! : counts[value]).toLocaleString()}</span>}
              </button>)}
            </div>
          </form>
          {messages('content')}
          {newResults && <p className="skill-library-notice" role="status">Mining finished more conversations. Refresh to see any new skills.</p>}
          {mode !== null && mode !== 'active' && counts !== null && counts.active > 0 &&
            <p className="storage-warning" role="status">Skill use is {mode === 'disabled' ? 'Disabled' : 'Shadow'}, so agents receive no skills, including the active ones below. Set skill use to Active to supply them.</p>}
          {mode === null && !error && <p className="muted" role="status">Loading the Skill Library…</p>}
          {mode !== null && skills.length === 0 && <div className={workspaceClasses.empty}>
            <p>{emptySkillPageMessage(after, refreshNeeded, filtered)}</p>
            {!refreshNeeded && after === null && !filtered && <p className="muted">{learningOff
              ? 'Skill use is Disabled. In the library controls, choose Shadow to learn procedures without changing what agents see, or Active to learn and use them.'
              : 'Skills appear here as your agents finish work worth repeating. You can also mine past conversations from the library controls.'}</p>}
            {!refreshNeeded && after === null && filtered && <button type="button" disabled={busy} onClick={() => { setQueryText(''); showFirstPage(noSkillFilter) }}>Clear search and filter</button>}
          </div>}
          <ul className="skill-library-list">{skills.map(skill => {
            const retention = describeSkillRetention(skill, now, formatDate)
            const open = detail?.id === skill.id
            return <li key={skill.id} className={workspaceClasses.surface}>
              <div className="skill-library-title">
                <h3>{skill.title}</h3>
                <span className={`tone-badge ${statusTones[skill.status]}`} title={skillStatusMeaning(skill.status, mode)}>{skillStatusLabels[skill.status]}</span>
              </div>
              {skill.summary && <p className="skill-library-summary">{skill.summary}</p>}
              <p className="skill-library-note">
                Learned by {skill.originAgentName ?? 'a removed agent'} · revision {skill.revision}
                {skill.revisedAt !== undefined && <> · updated {formatDate(Date.parse(skill.revisedAt))}</>}
                {skill.lastUsedAt !== undefined && skill.status !== 'shadow' && <> · {skill.lastUsedAt === null ? 'never used' : `last used ${formatDate(Date.parse(skill.lastUsedAt))}`}</>}
              </p>
              {skill.retirementReason && <p className="skill-library-note">{retirementLabels[skill.retirementReason] ?? `Retired: ${skill.retirementReason.replaceAll('_', ' ')}.`}</p>}
              {retention && <p className={`skill-library-note${retention.soon ? ' skill-library-expiring' : ''}`}>{retention.text}.</p>}
              <div className={workspaceClasses.toolbar}>
                {open
                  ? <button aria-controls={`skill-detail-${skill.id}`} aria-expanded="true" aria-label={`Hide ${skill.title}`} id={readButtonId(skill.id)} type="button" disabled={busy} onClick={() => setDetail(null)}>Hide</button>
                  : <button aria-expanded="false" aria-label={`Read ${skill.title}`} id={readButtonId(skill.id)} type="button" disabled={busy} onClick={() => void perform(signal => onSkill(signal, async () => {
                    const value = decodeSkillDetail(await send<unknown>(librarySkillPath(skill.id), { signal }), skill.id)
                    if (!signal.aborted) setDetail(value)
                  }))}>Read</button>}
                {/* Retirement cannot be undone from this view, so it confirms like deletion. */}
                {skill.status !== 'retired' && <ConfirmButton confirmLabel="Confirm retire" disabled={busy} label={`Retire ${skill.title}`}
                  message={`Retire “${skill.title}”? It stops being selected for all your agents and cannot be reactivated here; it stays listed as retired.`}
                  onConfirm={() => void perform(signal => onSkill(signal, async () => {
                    await send<void>(librarySkillPath(skill.id, 'retire'), { method: 'POST', signal })
                    onContextChange?.()
                    if (!signal.aborted) {
                      setSkills(items => items.map(item => item.id === skill.id ? { ...item, status: 'retired' } : item))
                      setDetail(null); setNotice({ text: 'Skill retired from future selection across all your agents.', place: 'content' })
                    }
                    await load(signal)
                  }), 'content', [readButtonId(skill.id), SEARCH_ID])}>Retire</ConfirmButton>}
                <ConfirmButton className="danger" confirmLabel="Confirm delete" disabled={busy} label={`Delete ${skill.title}`}
                  message={`Permanently delete “${skill.title}” from the shared library? Active runs using it will stop across all your agents.`}
                  onConfirm={() => void perform(signal => onSkill(signal, async () => {
                    await send<void>(librarySkillPath(skill.id), { method: 'DELETE', signal })
                    onContextChange?.()
                    if (!signal.aborted) {
                      setRefreshNeeded(true)
                      setSkills(items => items.filter(item => item.id !== skill.id))
                      setDetail(null); setNotice({ text: 'Skill deleted and its guidance withdrawn across all your agents.', place: 'content' })
                    }
                    await load(signal)
                  }), 'content', [...[skillNeighbour(skills, skill.id)].filter(id => id !== null).map(readButtonId), SEARCH_ID])}>Delete</ConfirmButton>
              </div>
              {open && <div className="skill-library-detail" id={`skill-detail-${skill.id}`}>
                <p className="skill-library-note">Revision {detail.revision}. {validationLabels[detail.validation] ?? `Validation: ${detail.validation.replaceAll('_', ' ')}.`}</p>
                <SkillBody detail={detail} />
                {canActivateSkill(mode, detail) && <button type="button" disabled={busy} onClick={() => void perform(signal => onSkill(signal, async () => {
                  await send<void>(librarySkillPath(skill.id, 'activate'), { ...jsonRequest({ expectedRevision: detail.revision }), signal })
                  onContextChange?.()
                  if (!signal.aborted) {
                    setSkills(items => items.map(item => item.id === skill.id ? { ...item, status: 'active', revision: detail.revision } : item))
                    setDetail(null); setNotice({ text: 'Reviewed skill activated for use across all your agents.', place: 'content' })
                  }
                  await load(signal)
                }), 'content', [readButtonId(skill.id), SEARCH_ID])}>Activate reviewed skill</button>}
                {detail.status === 'shadow' && mode !== null && mode !== 'active' &&
                  <p className="muted">Agents do not receive this skill yet. Set skill use to Active in the library controls, then activate it here.</p>}
              </div>}
            </li>
          })}</ul>
          {(trail.length > 0 || nextCursor) && <nav aria-label="Skill pages" className={`${workspaceClasses.toolbar} skill-library-pages`}>
            {trail.length > 1 && <button type="button" disabled={busy} onClick={() => showFirstPage(filter, ['skill-library-next', SEARCH_ID])}>First page</button>}
            <button id="skill-library-previous" type="button" disabled={busy || trail.length === 0} onClick={() => {
              void perform(signal => load(signal, trail.at(-1) ?? null, filter, trail.slice(0, -1)), 'content', ['skill-library-next', SEARCH_ID])
            }}>Previous page</button>
            <span className="muted">Page {trail.length + 1}</span>
            <button id="skill-library-next" type="button" disabled={busy || !nextCursor} onClick={() => {
              if (nextCursor) void perform(signal => load(signal, nextCursor, filter, [...trail, after]), 'content', ['skill-library-previous', SEARCH_ID])
            }}>Next page</button>
          </nav>}
        </div>
      </WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame>
}
