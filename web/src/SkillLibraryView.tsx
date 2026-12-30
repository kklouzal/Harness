import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { useDiscardConfirmation, useLeaveGuard } from './DiscardChangesDialog.tsx'
import { AcknowledgedResponseError, ApiError, api, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceBody, WorkspaceContent, WorkspaceFrame, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'
import { isRecord } from './jsonValues.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { formatDate } from './dateTime.ts'
import { SkillModeControl, type SkillMode } from './SkillModeSettings.tsx'
import {
  canActivateSkill, decodeMiningStatus, decodeSkillDetail, decodeSkillMode, decodeSkillPage, describeMiningFailure, describeMiningRetry, describeSkillRetention,
  documentFromForm, emptySkillForm, emptySkillPageMessage, formFromDocument, libraryListPath, librarySkillPath, MINING_STALE_MEANING, miningIsMoving, noSkillFilter,
  SKILL_BODY_MAX_BYTES, SKILL_CARD_ABOVE_BYTES, SKILL_GONE_NOTICE, skillIsGone, SKILL_LIBRARY_PATH, skillNeighbour, skillParts, SKILL_QUERY_MAX_LENGTH, skillStatusLabels, skillStatusMeaning, decodeSkillOutcomes, describeSkillOutcome, describeSkillReport, type SkillOutcomes,
  skillSaveReceipt, skillTextSegments, validateSkillForm, type MiningStatus, type SkillCounts, type SkillDetail, type SkillFilter, type SkillForm, type SkillLibraryRequest,
  type SkillOrigin, type SkillStatus, type SkillSummary,
} from './skillLibrary.ts'

// Mining endpoints acknowledge with a bare JSON count.
function decodeQueuedCount(value: unknown): number {
  if (!Number.isSafeInteger(value) || (value as number) < 0) throw new Error('Invalid Skill Library mining response.')
  return value as number
}

const validationLabels: Record<string, string> = {
  user_authored: 'Written by you.',
  evidence_reviewed: 'Checked against the conversations it was learned from; it has not been re-run as a test.',
  execution_tested: 'Tested by running it.',
  transfer_tested: 'Tested on a different task.',
}

const retirementLabels: Record<string, string> = {
  operator: 'Retired by you.',
  source_corrected: 'Retired because a source conversation was corrected.',
  privacy: 'Retired for privacy.',
  inactivity: 'Retired after a period without use.',
  unused: 'Retired because agents never used it in its first 30 days; Restore brings it back.',
  duplicate: 'Retired as a duplicate of another skill, which took its wording as aliases; Restore brings it back.',
}

const statusTones: Record<SkillStatus, string> = { active: 'tone-positive', shadow: 'tone-info', retired: '' }
// Your own skills are never shadow skills.
const statusFilters: Record<SkillOrigin, readonly (SkillStatus | null)[]> = { user: [null, 'active', 'retired'], learned: [null, 'active', 'shadow', 'retired'] }
const tabLabels: Record<SkillOrigin, string> = { user: 'Mine', learned: 'Learned' }
const TAB_KEY = 'harness.skill-library.tab'
function rememberedTab(): SkillOrigin {
  try { return window.localStorage.getItem(TAB_KEY) === 'learned' ? 'learned' : 'user' } catch { return 'user' }
}
function rememberTab(tab: SkillOrigin) {
  try { window.localStorage.setItem(TAB_KEY, tab) } catch { /* A remembered tab is a convenience. */ }
}
const MINING_POLL_MS = 20_000
const SEARCH_DELAY_MS = 300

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
const NEW_SKILL_ID = 'skill-library-new'
const readButtonId = (skillId: string) => `skill-read-${skillId}`
const tabId = (tab: SkillOrigin) => `skill-library-tab-${tab}`
const fieldId = (key: string) => `skill-form-${key}`

/** A skill being written (id null) or edited from `revision`. */
type Editor = { id: string | null; revision: number | null; form: SkillForm; initial: SkillForm; submitted: boolean }

/** The form for one of your own skills: one box per part, its purpose under it, and the size of the text agents receive. */
function SkillEditor({ editor, busy, onChange, onSave, onCancel }: {
  editor: Editor; busy: boolean
  onChange: (form: SkillForm) => void; onSave: () => void; onCancel: () => void
}) {
  const { errors, bytes, tooLarge } = validateSkillForm(editor.form)
  const shownErrors = editor.submitted ? errors : {}
  const title = editor.id === null ? 'New skill' : 'Edit skill'
  return <form aria-labelledby="skill-editor-title" className="skill-editor" noValidate onSubmit={event => { event.preventDefault(); onSave() }}>
    <h3 id="skill-editor-title" tabIndex={-1}>{title}</h3>
    <p className="muted">Write the method the way learned skills are written; agents receive it in the same shape. {editor.id === null
      ? 'It is yours: it is never removed automatically, and learning never changes it.' : 'Saving keeps the earlier revision in the history and gives agents the new text from now on.'}</p>
    {skillParts.map(part => {
      const id = fieldId(part.key)
      const error = shownErrors[part.key]
      const props = {
        id, value: editor.form[part.key], disabled: busy, required: part.required,
        'aria-describedby': `${id}-help${error ? ` ${id}-error` : ''}`, 'aria-invalid': error ? true : undefined,
        onChange: (event: { target: { value: string } }) => onChange({ ...editor.form, [part.key]: event.target.value }),
      }
      return <div className="skill-editor-field" key={part.key}>
        <label htmlFor={id}>{part.label}{part.required ? '' : <span className="muted"> (optional)</span>}</label>
        {part.multiline ? <textarea {...props} rows={part.list ? 4 : 3} /> : <input {...props} maxLength={part.max} type="text" />}
        <p className="skill-editor-help" id={`${id}-help`}>{part.help}</p>
        {error && <p className="error" id={`${id}-error`}>{error}</p>}
      </div>
    })}
    <p aria-live="polite" className={`skill-editor-size${tooLarge ? ' error' : ''}`} id="skill-editor-size" tabIndex={-1}>
      {bytes.toLocaleString()} of {SKILL_BODY_MAX_BYTES.toLocaleString()} bytes{tooLarge ? ': shorten it to save.' : ''}
    </p>
    {bytes > SKILL_CARD_ABOVE_BYTES && !tooLarge && <p className="skill-editor-help">A skill over 8 KiB is not sent to agents by itself. They get a short card and read the text when they need it. When you attach it to a message, it is sent whole if it fits.</p>}
    <div className={workspaceClasses.toolbar}>
      <button disabled={busy} type="submit">{busy ? 'Saving…' : 'Save skill'}</button>
      <button disabled={busy} onClick={onCancel} type="button">Cancel</button>
    </div>
  </form>
}

export function SkillLibraryView({ request: send = api, onContextChange }: { request?: SkillLibraryRequest; onContextChange?: () => void }) {
  const [mode, setMode] = useState<SkillMode | null>(null)
  const [pendingMode, setPendingMode] = useState<SkillMode | null>(null)
  const [skills, setSkills] = useState<SkillSummary[]>([])
  const [counts, setCounts] = useState<SkillCounts | null>(null)
  const [mining, setMining] = useState<MiningStatus | null>(null)
  const [outcomes, setOutcomes] = useState<SkillOutcomes | null>(null)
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
  const [tab, setTab] = useState<SkillOrigin>(rememberedTab)
  const [originCounts, setOriginCounts] = useState<Record<SkillOrigin, number> | null>(null)
  const [editor, setEditor] = useState<Editor | null>(null)
  const { confirmDiscard, dialog, dismiss } = useDiscardConfirmation()
  const dirty = editor !== null && skillParts.some(({ key }) => editor.initial[key] !== editor.form[key])
  useLeaveGuard(() => dirty, dismiss)
  const editorOpen = editor !== null
  useLayoutEffect(() => {
    if (editorOpen) document.getElementById('skill-editor-title')?.focus()
  }, [editorOpen])
  const current = useRef<AbortController | null>(null)
  const completedMining = useRef<number | null>(null)
  const requestedQuery = useRef('')
  const shown = useRef({ after, filter, tab })
  shown.current = { after, filter, tab }

  // Every control is disabled while a request runs, which drops the keyboard focus from the one that started it.
  // When the request ends the focus returns to that control, or, when it is gone or unavailable by then (a deleted
  // row, a Retire control on a now retired skill, Next page on the last page), to the first of `fallbackIds` that is.
  const focusAfter = useRef<{ element: Element | null; fallbackIds: readonly string[] } | null>(null)
  useLayoutEffect(() => {
    if (busy) return
    const wanted = focusAfter.current
    focusAfter.current = null
    // Focus elsewhere means the person moved on meanwhile; it is theirs.
    // A null element asks for the first usable fallback (a row that a save created).
    if (!wanted || wanted.element !== null && (!(wanted.element instanceof HTMLElement) || wanted.element === document.body)
      || document.activeElement !== document.body) return
    const usable = (element: HTMLElement | null) => element !== null && element.isConnected && !(element as HTMLButtonElement).disabled
    const target = wanted.element instanceof HTMLElement && usable(wanted.element) ? wanted.element
      : wanted.fallbackIds.map(id => document.getElementById(id)).find(usable)
    // After deleting the last unfiltered row there is no search field to return to.
    if (target) target.focus()
    else if (wanted.fallbackIds.includes(SEARCH_ID)) document.getElementById(tabId(tab))?.focus()
  }, [busy, tab])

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
  // `pageTab` is the tab (Mine or Learned) the page belongs to.
  const load = useCallback(async (signal: AbortSignal, cursor: string | null = shown.current.after, pageFilter: SkillFilter = shown.current.filter,
    pageTrail?: (string | null)[], pageTab: SkillOrigin = shown.current.tab) => {
    const [settings, response, status, outcomeData] = await Promise.all([
      send<unknown>(`${SKILL_LIBRARY_PATH}/settings`, { signal }),
      send<unknown>(libraryListPath(cursor, pageFilter, pageTab), { signal }),
      send<unknown>(`${SKILL_LIBRARY_PATH}/mining`, { signal }),
      // Outcome numbers are an addition: the list stands without them.
      send<unknown>(`${SKILL_LIBRARY_PATH}/outcomes`, { signal }).then(decodeSkillOutcomes).catch(() => null),
    ])
    const list = decodeSkillPage(response, cursor)
    const selectedMode = decodeSkillMode(settings)
    const miningStatus = decodeMiningStatus(status)
    if (signal.aborted) return
    setOutcomes(outcomeData)
    setMode(selectedMode); setMining(miningStatus); setSkills(list.skills); setCounts(list.counts ?? null); setOriginCounts(list.originCounts ?? null)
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
    if (busy || editorOpen || query === filter.query || query === requestedQuery.current) return
    const timer = window.setTimeout(() => showFirstPage({ status: shown.current.filter.status, query }), SEARCH_DELAY_MS)
    return () => window.clearTimeout(timer)
  }, [busy, editorOpen, queryText, filter.query, showFirstPage])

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

  const chooseTab = (next: SkillOrigin) => {
    if (busy || next === tab) return
    confirmDiscard(dirty, () => {
      // Keep the old tab, its rows and any editor together until the new page is ready.
      void perform(async signal => {
        try { await load(signal, null, noSkillFilter, [], next) }
        catch (failure) {
          focusAfter.current = { element: null, fallbackIds: [tabId(tab)] }
          throw failure
        }
        if (signal.aborted) return
        rememberTab(next); setTab(next); setQueryText(''); setEditor(null)
        focusAfter.current = { element: null, fallbackIds: [tabId(next)] }
      })
    })
  }
  const own = tab === 'user'

  // Opens the form for a new skill, or for a skill of your own at its latest revision.
  const openEditor = (skill: SkillSummary | null) => {
    if (skill === null) {
      setEditor({ id: null, revision: null, form: emptySkillForm, initial: emptySkillForm, submitted: false }); setDetail(null); setNotice(null); setError(null)
      return
    }
    void perform(signal => onSkill(signal, async () => {
      const value = decodeSkillDetail(await send<unknown>(librarySkillPath(skill.id), { signal }), skill.id)
      if (signal.aborted) return
      if (!value.document) throw new Error('This skill has no parts to edit.')
      const form = formFromDocument(value.document)
      setEditor({ id: skill.id, revision: value.revision, form, initial: form, submitted: false }); setDetail(null)
    }), 'content', [readButtonId(skill.id)])
  }
  const saveEditor = () => {
    if (busy || !editor) return
    const checked = validateSkillForm(editor.form)
    if (Object.keys(checked.errors).length > 0 || checked.tooLarge) {
      setEditor({ ...editor, submitted: true })
      const first = skillParts.find(part => checked.errors[part.key])
      window.setTimeout(() => document.getElementById(first ? fieldId(first.key) : 'skill-editor-size')?.focus())
      return
    }
    const written = documentFromForm(editor.form)
    const editing = editor
    void perform(async signal => {
      let saved: unknown
      try {
        saved = editing.id === null
          ? await send<unknown>(SKILL_LIBRARY_PATH, { ...jsonRequest({ document: written }), signal })
          : await send<unknown>(librarySkillPath(editing.id), { ...jsonRequest({ document: written, expectedRevision: editing.revision }, 'PUT'), signal })
      } catch (failure) {
        const newer = failure instanceof ApiError && failure.code === 'skill_revision_conflict' && isRecord(failure.details) ? failure.details.revision : null
        // The editor keeps the text and takes the revision it would replace: only a further Save replaces it. The
        // same revision means that the skill was retired, which the server's own message covers.
        if (typeof newer === 'number' && newer !== editing.revision) {
          setEditor(open => open && { ...open, revision: newer })
          throw new Error(`This skill was changed elsewhere after you opened it. Your text is kept here: save again to replace revision ${newer}, or choose Cancel to read it.`)
        }
        if (!(failure instanceof AcknowledgedResponseError) || failure.status !== (editing.id === null ? 201 : 200)) throw failure
      }
      onContextChange?.()
      if (signal.aborted) return
      const receipt = skillSaveReceipt(saved, editing.id)
      setEditor(null)
      setNotice({ text: !receipt ? 'The server acknowledged the save, but its receipt was unreadable. Check Mine before saving again.'
        : editing.id === null ? `Skill “${written.title}” saved in Mine.`
          : receipt.changed ? `Skill “${written.title}” saved as a new revision.` : 'Nothing changed, so no revision was saved.', place: 'content' })
      await load(signal, editing.id === null ? null : shown.current.after, editing.id === null ? noSkillFilter : shown.current.filter,
        editing.id === null ? [] : undefined, 'user')
      if (editing.id === null) setQueryText('')
      focusAfter.current = { element: null, fallbackIds: [...(receipt ? [readButtonId(receipt.id)] : []), NEW_SKILL_ID] }
    }, 'content', [NEW_SKILL_ID])
  }

  const filtered = filter.status !== null || filter.query !== ''
  const total = counts ? counts.active + counts.shadow + counts.retired : null
  const showFilters = mode !== null && (total !== 0 || filtered || queryText !== '' || after !== null || skills.length > 0)
  const learningOff = mode === 'disabled'
  const miningBlocked = busy || mode === null || learningOff
  const messages = (place: Place) => <>
    {error?.place === place && <p className="error" role="alert">{error.text}</p>}
    {notice?.place === place && <p className="skill-library-notice" role="status">{notice.text}</p>}
  </>
  const now = Date.now()

  return <WorkspaceFrame labelledBy="skill-library-title" railLabel={own ? 'Using skills' : 'Library controls'} view="skill-library" rail={
    <WorkspaceRail label="Skill Library controls">
      <WorkspaceHeader eyebrow="Shared across your agents" title="Skill Library" titleId="skill-library-title" />
      <WorkspaceBody>
        {own ? <>
          <p>Save a procedure once and use it with any of your agents. Only you can edit or remove skills in Mine.</p>
          <p className="muted">Use Skills above the message box to attach a skill in any mode. While skill use is Active (Learned tab), agents also pick your skills by themselves when they fit the task.</p>
          <p className="muted">To save your own copy of a learned skill, choose Keep on the Learned tab.</p>
          {messages('rail')}
        </> : <>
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
        {outcomes && <section aria-labelledby="skill-outcomes-title" className="skill-library-mining">
          <h3 id="skill-outcomes-title">How skills are doing</h3>
          {describeSkillReport(outcomes.report).map(line => <p key={line} className="muted">{line}</p>)}
        </section>}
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
        </>}
      </WorkspaceBody>
    </WorkspaceRail>
  }>
    <WorkspaceContent label="Shared procedures">
      {dialog}
      <WorkspaceHeader title="Reusable procedures" eyebrow="For all your agents"
        meta={total === null || total === 0 ? undefined : `${plural(total, own ? 'skill of yours' : 'learned skill', own ? 'skills of yours' : 'learned skills')}${counts && counts.shadow > 0 ? ` · ${counts.shadow.toLocaleString()} waiting for activation` : ''}`}
        actions={<>
          {own && <button className="primary-button" id={NEW_SKILL_ID} type="button" disabled={busy || editor !== null} onClick={() => openEditor(null)}>New skill</button>}
          <button type="button" disabled={busy || editor !== null} onClick={() => void perform(signal => load(signal))}>Refresh</button>
        </>} />
      <WorkspaceBody>
        <div aria-busy={busy}>
          <div aria-label="Skills" className="skill-library-tabs" role="tablist" onKeyDown={event => {
            if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight' && event.key !== 'Home' && event.key !== 'End') return
            event.preventDefault()
            const next: SkillOrigin = event.key === 'Home' ? 'user' : event.key === 'End' ? 'learned' : tab === 'user' ? 'learned' : 'user'
            chooseTab(next)
          }}>
            {(['user', 'learned'] as const).map(value => <button aria-controls="skill-library-panel" aria-selected={tab === value} id={tabId(value)} key={value}
              disabled={busy} role="tab" tabIndex={tab === value ? 0 : -1} type="button" onClick={() => chooseTab(value)}>
              {tabLabels[value]}{originCounts && <span className="count-badge">{originCounts[value].toLocaleString()}</span>}
            </button>)}
          </div>
          <div aria-labelledby={tabId(tab)} id="skill-library-panel" role="tabpanel">
          {editor ? <>
            {messages('content')}
            <SkillEditor busy={busy} editor={editor} onCancel={() => confirmDiscard(dirty, () => {
              const id = editor.id
              setEditor(null)
              window.setTimeout(() => document.getElementById(id ? readButtonId(id) : NEW_SKILL_ID)?.focus())
            })} onChange={form => setEditor(current => current && { ...current, form })} onSave={saveEditor} />
          </> : <>
          {showFilters && <form className="skill-library-filter" role="search" onSubmit={event => {
            event.preventDefault()
            // Starting a read abandons the request in progress, which may be a save; the typed text is searched
            // for by itself once that request ends.
            if (!busy) showFirstPage({ status: filter.status, query: queryText.trim() })
          }}>
            <label className="visually-hidden" htmlFor={SEARCH_ID}>Search skills</label>
            <input id={SEARCH_ID} type="search" maxLength={SKILL_QUERY_MAX_LENGTH} placeholder="Search titles and summaries"
              value={queryText} onChange={event => setQueryText(event.target.value)} />
            <div aria-label="Show" className="skill-library-statuses" role="group">
              {statusFilters[tab].map(value => <button key={value ?? 'all'} type="button" aria-pressed={filter.status === value} disabled={busy}
                onClick={() => { if (filter.status !== value) showFirstPage({ status: value, query: queryText.trim() }) }}>
                {value === null ? 'All' : skillStatusLabels[value]}
                {counts && <span className="count-badge">{(value === null ? total! : counts[value]).toLocaleString()}</span>}
              </button>)}
            </div>
            {(filtered || queryText.trim() !== '') && <button type="button" disabled={busy}
              onClick={() => { setQueryText(''); showFirstPage(noSkillFilter) }}>Clear search and filter</button>}
          </form>}
          {messages('content')}
          {newResults && <p className="skill-library-notice" role="status">Mining finished more conversations. Refresh to see any new skills.</p>}
          {mode !== null && mode !== 'active' && counts !== null && counts.active > 0 && (own
            ? <p className="muted" role="status">Skill use is {mode === 'disabled' ? 'Disabled' : 'Shadow'}: agents pick no skills by themselves, but a skill you attach to a message is still delivered with it.</p>
            : <p className="storage-warning" role="status">Skill use is {mode === 'disabled' ? 'Disabled' : 'Shadow'}, so agents receive no skills by themselves, including the active ones below. Set skill use to Active to supply them; a skill attached to a message is delivered in any mode.</p>)}
          {mode === null && !error && <p className="muted" role="status">Loading the Skill Library…</p>}
          {mode !== null && skills.length === 0 && <div className={workspaceClasses.empty}>
            <p>{emptySkillPageMessage(after, refreshNeeded, filtered, tab)}</p>
            {!refreshNeeded && after === null && !filtered && own && <p className="muted">Choose <strong>New skill</strong> to save instructions for a task you repeat. Attach them in Chat using <strong>Skills</strong> above the message box.{originCounts && originCounts.learned > 0 && ' You can also choose Keep on the Learned tab.'}</p>}
            {!refreshNeeded && after === null && !filtered && !own && <p className="muted">{learningOff
              ? 'Skill use is Disabled. In the library controls, choose Shadow to learn procedures without changing what agents see, or Active to learn and use them.'
              : 'Skills appear here as your agents finish work worth repeating. You can also mine past conversations from the library controls.'}</p>}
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
                {skill.origin === 'user' ? 'Written by you' : `Learned by ${skill.originAgentName ?? 'a removed agent'}`} · revision {skill.revision}
                {skill.revisedAt !== undefined && <> · updated {formatDate(skill.revisedAt)}</>}
                {skill.lastUsedAt !== undefined && skill.status !== 'shadow' && <> · {skill.lastUsedAt === null ? 'never used' : `last used ${formatDate(skill.lastUsedAt)}`}</>}
              </p>
              {skill.retirementReason && <p className="skill-library-note">{retirementLabels[skill.retirementReason] ?? `Retired: ${skill.retirementReason.replaceAll('_', ' ')}.`}</p>}
              {retention && <p className={`skill-library-note${retention.soon ? ' skill-library-expiring' : ''}`}>{retention.text}.</p>}
              {skill.origin === 'user' && <p className="skill-library-note">Never removed automatically.</p>}
              {describeSkillOutcome(outcomes?.skills.get(skill.id)) && <p className="skill-library-note">{describeSkillOutcome(outcomes?.skills.get(skill.id))}.</p>}
              {outcomes?.skills.get(skill.id)?.verdict === 'not_helpful' && <p className="skill-library-note">You marked it not helpful.</p>}
              <div className={workspaceClasses.toolbar}>
                {open
                  ? <button aria-controls={`skill-detail-${skill.id}`} aria-expanded="true" aria-label={`Hide ${skill.title}`} id={readButtonId(skill.id)} type="button" disabled={busy} onClick={() => setDetail(null)}>Hide</button>
                  : <button aria-expanded="false" aria-label={`Read ${skill.title}`} id={readButtonId(skill.id)} type="button" disabled={busy} onClick={() => void perform(signal => onSkill(signal, async () => {
                    const value = decodeSkillDetail(await send<unknown>(librarySkillPath(skill.id), { signal }), skill.id)
                    if (!signal.aborted) setDetail(value)
                  }))}>Read</button>}
                {skill.origin === 'user' && skill.status !== 'retired' && <button aria-label={`Edit ${skill.title}`} disabled={busy} type="button"
                  onClick={() => openEditor(skill)}>Edit</button>}
                {skill.origin === 'learned' && skill.retirementReason !== 'source_corrected' && skill.retirementReason !== 'privacy' &&
                  <button aria-label={`Keep ${skill.title}`} disabled={busy} type="button" title="Copy this skill into Mine, where it is never removed automatically and learning never changes it."
                    onClick={() => void perform(signal => onSkill(signal, async () => {
                      const kept = await send<unknown>(librarySkillPath(skill.id, 'keep'), { method: 'POST', signal })
                      onContextChange?.()
                      if (signal.aborted) return
                      await load(signal)
                      setNotice({ text: (kept as { created?: unknown }).created === false
                        ? `“${skill.title}” is already in Mine.`
                        : `Kept: a copy of “${skill.title}” is now in Mine, where it is never removed automatically.`, place: 'content' })
                    }), 'content', [readButtonId(skill.id), SEARCH_ID])}>Keep</button>}
                {skill.origin === 'learned' && skill.status === 'active' && outcomes?.skills.get(skill.id)?.verdict !== 'not_helpful' &&
                  <button aria-label={`Not helpful: ${skill.title}`} disabled={busy} type="button" title="Stop giving this skill to agents; it goes back to Learning."
                    onClick={() => void perform(signal => onSkill(signal, async () => {
                      await send<unknown>(librarySkillPath(skill.id, 'verdict'), { ...jsonRequest({ verdict: 'not_helpful' }, 'PUT'), signal })
                      onContextChange?.()
                      if (signal.aborted) return
                      await load(signal)
                      setNotice({ text: `“${skill.title}” is no longer given to agents; it is back to Learning.`, place: 'content' })
                    }), 'content', [readButtonId(skill.id), SEARCH_ID])}>Not helpful</button>}
                {skill.status === 'retired' && (skill.origin === 'user' ? skill.retirementReason === 'operator' : skill.retirementReason === 'unused' || skill.retirementReason === 'duplicate') &&
                  <button aria-label={`Restore ${skill.title}`} disabled={busy} type="button" onClick={() => void perform(signal => onSkill(signal, async () => {
                    await send<void>(librarySkillPath(skill.id, 'restore'), { method: 'POST', signal })
                    onContextChange?.()
                    if (signal.aborted) return
                    await load(signal)
                    setNotice({ text: `“${skill.title}” is active again.`, place: 'content' })
                  }), 'content', [readButtonId(skill.id), SEARCH_ID])}>Restore</button>}
                {/* A learned skill's retirement cannot be undone from this view, so it confirms like deletion. */}
                {skill.status !== 'retired' && <ConfirmButton confirmLabel="Confirm retire" disabled={busy} label={`Retire ${skill.title}`}
                  message={skill.origin === 'user'
                    ? `Retire “${skill.title}”? Agents stop receiving it and it can no longer be attached to messages; Restore brings it back.`
                    : `Retire “${skill.title}”? It stops being selected for all your agents and cannot be reactivated here; it stays listed as retired.`}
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
          </>}
          </div>
        </div>
      </WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame>
}
