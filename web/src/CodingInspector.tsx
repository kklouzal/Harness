import { createContext, memo, useContext, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import { api } from './appApi.ts'
import {
  codingPaths, decodeCheckpointDiff, decodeCheckpointPage, decodeCodingDiff, decodeFileContent, decodeFileListing,
  type CheckpointDiffBase, type CodingCheckpoint, type CodingDiagnostic, type CodingDiff, type CodingMode, type CodingTerminalEntry,
  type FileContent, type FileEntry, type FileListing, type FileSource, type InvariantViolation, type PendingRewindView, type RewindScope,
} from './codingApi.ts'
import {
  changeSummary, checkpointDiffCaption, checkpointGroupTitle, checkpointLabel, diffBlocks, groupCheckpoints, joinPath, orderEntries,
  rewindSummary, type CheckpointGroup, type ProjectStorageView,
} from './codingModel.ts'
import { failureText, type Loadable } from './codingHooks.ts'
import { parseGitPatch, splitPath, type ParsedPatch, type PatchFile } from './gitPatch.ts'
import { Dialog, SegmentedControl } from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { CodingIssues, StorageOfflineNotice } from './CodingBar.tsx'
import { FileDiffView } from './ToolCallDetails.tsx'
import { KeyboardScrollable } from './messageBody.ts'
import { Icon, type IconName } from './icons.tsx'
import { TerminalPane } from './CodingTerminals.tsx'

export type CodingInspectorTab = 'changes' | 'checkpoints' | 'files' | 'terminal' | 'runtime'

const tabs: readonly { id: CodingInspectorTab; label: string; icon: IconName }[] = [
  { id: 'changes', label: 'Changes', icon: 'diff' },
  { id: 'checkpoints', label: 'Checkpoints', icon: 'checkpoint' },
  { id: 'files', label: 'Files', icon: 'folder' },
  { id: 'terminal', label: 'Terminal', icon: 'console' },
  { id: 'runtime', label: 'Runtime', icon: 'terminal' },
]

type CodingInspectorProps = {
  open: boolean
  toggle: () => void
  tab: CodingInspectorTab
  setTab: (tab: CodingInspectorTab) => void
  conversationId: string
  projectId: string
  branch: string
  base: string
  checkpointCount: number
  /** Changes whenever the branch may have changed: new checkpoints, rewinds and redos. */
  refreshKey: string
  activeRunId: string | null
  runtimeCount: number
  runtime: ReactNode
  violations: readonly InvariantViolation[]
  diagnostics: readonly CodingDiagnostic[]
  pendingRewind: PendingRewindView | null
  rewindAction: { kind: string; busy: boolean; error: string | null } | null
  rewind: (checkpoint: CodingCheckpoint, scope: RewindScope) => Promise<boolean>
  redo: () => void
  fork: (checkpoint: CodingCheckpoint) => void
  pullRequestOpen: boolean
  /** The conversation's mode, for the Terminal pane (new terminals in Plan mode are read-only). */
  mode: CodingMode
  /** The snapshot's open project terminals. */
  terminals: readonly CodingTerminalEntry[]
  /** The project's share (null on the workspace disk). While it is offline, panes that read the tree wait for it. */
  storage: ProjectStorageView | null
  checkStorage: () => void
  /** Marks the project offline when a read was refused for its storage (`503 project_storage_offline`). */
  reportStorageFailure: (failure: unknown) => boolean
}

/** Every pane's read reports a storage refusal here, so the inspector shows the offline state instead of the error. */
const StorageReport = createContext<(failure: unknown) => boolean>(() => false)

/** A pane read's failure: reported to the project's storage state, then shown as the pane's error. */
function useReadFailure() {
  const report = useContext(StorageReport)
  return (failure: unknown, fallback: string) => { report(failure); return failureText(failure, fallback) }
}

/**
 * The chat inspector of a coding conversation: Changes (diff against the base or the last turn
 * commit), Checkpoints (turns and tool-group snapshots, both rewinds, redo), Files (read-only
 * browser of the live working tree, the branch or the base), Terminal (the user's shells in the
 * worktree) and the existing Runtime panel. Panes read over REST on
 * demand and abort their reads when they close or the conversation changes. On narrow layouts
 * an open inspector takes the content pane's place (styles.css).
 */
export const CodingInspector = memo(function CodingInspector(props: CodingInspectorProps) {
  const { open, toggle, tab, setTab, checkpointCount, runtimeCount, conversationId } = props
  const tabRefs = useRef(new Map<CodingInspectorTab, HTMLButtonElement>())
  const baseId = useId()
  const counts: Partial<Record<CodingInspectorTab, number>> = { checkpoints: checkpointCount, terminal: props.terminals.length,
    runtime: runtimeCount }
  const issues = props.violations.length + historyDiagnostics(props.diagnostics).length
  const offline = props.storage?.state === 'offline' ? props.storage : null
  const onTabKey = (event: KeyboardEvent<HTMLButtonElement>) => {
    const index = tabs.findIndex(item => item.id === tab)
    const next = event.key === 'ArrowRight' ? (index + 1) % tabs.length : event.key === 'ArrowLeft' ? (index + tabs.length - 1) % tabs.length
      : event.key === 'Home' ? 0 : event.key === 'End' ? tabs.length - 1 : null
    if (next === null) return
    event.preventDefault()
    setTab(tabs[next]!.id)
    tabRefs.current.get(tabs[next]!.id)?.focus()
  }
  return (
    <aside aria-label="Coding inspector" className={`jobs-inspector coding-inspector${open ? ' open' : ' collapsed'}`}>
      <header className="jobs-inspector-header coding-inspector-header">
        {open && <button aria-label="Back to the conversation" className="coding-inspector-back" onClick={toggle} type="button">
          <Icon name="back" /><span>Conversation</span></button>}
        {open && <div aria-label="Inspector panes" className="coding-inspector-tabs" role="tablist">
          {tabs.map(item => <button
            aria-controls={`${baseId}-${item.id}`}
            aria-selected={tab === item.id}
            id={`${baseId}-tab-${item.id}`}
            key={item.id}
            onClick={() => setTab(item.id)}
            onKeyDown={onTabKey}
            ref={element => { if (element) tabRefs.current.set(item.id, element); else tabRefs.current.delete(item.id) }}
            role="tab"
            tabIndex={tab === item.id ? 0 : -1}
            type="button"
          >
            <Icon name={item.icon} /><span className="coding-tab-label">{item.label}</span>
            {counts[item.id] ? <><span aria-hidden="true" className="coding-tab-count">{counts[item.id]}</span>
              <span className="visually-hidden">, {counts[item.id]}</span></> : null}
            {item.id === 'checkpoints' && issues > 0 && <span className="visually-hidden">, {issues} {issues === 1 ? 'issue' : 'issues'}</span>}
            {item.id === 'checkpoints' && issues > 0 && <Icon className="coding-tab-warning" name="warning" />}
          </button>)}
        </div>}
        <button
          aria-expanded={open}
          aria-label={open ? 'Collapse the coding inspector' : `Inspector ${checkpointCount} checkpoints, open the coding inspector`}
          className="jobs-inspector-toggle"
          onClick={toggle}
          type="button"
        >{open ? '›' : <span>Inspector <b>{checkpointCount}</b></span>}</button>
      </header>
      {open && <div aria-labelledby={`${baseId}-tab-${tab}`} className="jobs-inspector-body coding-pane" id={`${baseId}-${tab}`}
        key={`${conversationId}:${tab}`} role="tabpanel">
        <StorageReport.Provider value={props.reportStorageFailure}>
          {offline && tab !== 'runtime' && <div className="coding-pane-content storage-offline-pane">
            <StorageOfflineNotice check={props.checkStorage} compact storage={offline} />
            {(tab === 'changes' || tab === 'files') && <p className="muted pane-status">
              {tab === 'changes' ? 'Changes are read from the worktree on the share.' : 'Files are read from the share.'} This pane
              loads again when the share answers.</p>}
          </div>}
          {tab === 'changes' && !offline && <ChangesPane {...props} />}
          {tab === 'checkpoints' && <CheckpointsPane {...props} />}
          {tab === 'files' && !offline && <FilesPane {...props} />}
          {tab === 'terminal' && <TerminalPane conversationId={conversationId} mode={props.mode} offline={offline !== null}
            reportStorageFailure={props.reportStorageFailure} terminals={props.terminals} />}
          {tab === 'runtime' && props.runtime}
        </StorageReport.Provider>
      </div>}
    </aside>
  )
})

// Changes ------------------------------------------------------------------------------------

type LoadedDiff = { diff: CodingDiff; patch: ParsedPatch }

function ChangesPane({ conversationId, base, refreshKey }: CodingInspectorProps) {
  const [against, setAgainst] = useState<'base' | 'head'>('base')
  const [attempt, setAttempt] = useState(0)
  const [data, setData] = useState<Loadable<LoadedDiff>>({ status: 'loading' })
  const readFailure = useReadFailure()
  useEffect(() => {
    const controller = new AbortController()
    // Checkpoints arrive in bursts while a turn runs; one read (it captures the worktree) follows them.
    const timer = window.setTimeout(() => {
      api<unknown>(codingPaths.diff(conversationId, against), { signal: controller.signal })
        .then(value => {
          const diff = decodeCodingDiff(value)
          setData({ status: 'loaded', value: { diff, patch: parseGitPatch(diff.diff, diff.truncated) } })
        })
        .catch(failure => { if (!controller.signal.aborted) setData({ status: 'failed', error: readFailure(failure, 'The diff could not be read.') }) })
    }, data.status === 'loaded' ? 800 : 0)
    return () => { window.clearTimeout(timer); controller.abort() }
    // Re-read on the branch's changes, the chosen base and explicit refreshes only.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [against, attempt, conversationId, refreshKey])
  const loaded = data.status === 'loaded' ? data.value : null
  return <div className="coding-pane-content">
    <div className="coding-pane-toolbar">
      <SegmentedControl label="Compare" onChange={value => { setAgainst(value); setData({ status: 'loading' }) }} options={[
        { value: 'base', label: `Since ${base}`, title: `Everything this branch changed since it left ${base}` },
        { value: 'head', label: 'Uncommitted', title: 'Changes after the latest turn commit' },
      ]} value={against} />
      <button aria-label="Refresh changes" className="icon-button" onClick={() => setAttempt(value => value + 1)} title="Refresh" type="button">
        <Icon name="refresh" /></button>
    </div>
    {data.status === 'loading' && <p className="muted pane-status" role="status">Reading the working tree…</p>}
    {data.status === 'failed' && <PaneError message={data.error} retry={() => setAttempt(value => value + 1)} />}
    {loaded && <>
      <p className="diff-summary" role="status">
        {loaded.diff.filesChanged === 0 ? (against === 'base' ? `No changes against ${base}.` : 'Nothing changed since the latest turn commit.')
          : <><strong>{loaded.diff.filesChanged} {loaded.diff.filesChanged === 1 ? 'file' : 'files'} changed</strong>
            <span className="file-diff-added">+{loaded.diff.insertions}</span><span className="file-diff-removed">−{loaded.diff.deletions}</span></>}
      </p>
      {loaded.diff.omittedFiles.length > 0 && <p className="coding-notice warning compact">
        {loaded.diff.omittedFiles.length} large untracked {loaded.diff.omittedFiles.length === 1 ? 'file is' : 'files are'} left out of
        checkpoints and this diff: {loaded.diff.omittedFiles.join(', ')}</p>}
      <PatchFileList conversationId={conversationId} against={against} patch={loaded.patch} truncated={loaded.diff.truncated} />
    </>}
  </div>
}

function PatchFileList({ patch, truncated, conversationId, against }: {
  patch: ParsedPatch
  truncated: boolean
  /** With a conversation, files the bounded patch lost can be read one at a time. */
  conversationId?: string
  against?: 'base' | 'head'
}) {
  const shown = new Set(patch.files.map(file => file.path))
  const missing = truncated ? patch.statPaths.filter(entry => entry.path === null || !shown.has(entry.path)) : []
  return <>
    {patch.files.length > 0 && <ul className="diff-file-list">
      {patch.files.map(file => <li key={file.path}><PatchFileRow file={file} /></li>)}
    </ul>}
    {truncated && <p className="coding-notice warning compact">The patch is larger than 128 KiB; it was cut
      {missing.length > 0 ? `, and ${missing.length} more ${missing.length === 1 ? 'file is' : 'files are'} listed without their diff.` : '.'}</p>}
    {missing.length > 0 && <ul className="diff-file-list">
      {missing.map(entry => <li key={entry.label}>{entry.path !== null && conversationId && against
        ? <LazyPatchFile against={against} conversationId={conversationId} path={entry.path} />
        : <div className="diff-file-static"><code>{entry.label}</code><small>Name shortened by git; not loadable here.</small></div>}</li>)}
    </ul>}
  </>
}

const statusLetters: Record<PatchFile['status'], { letter: string; label: string }> = {
  added: { letter: 'A', label: 'Added' }, deleted: { letter: 'D', label: 'Deleted' }, modified: { letter: 'M', label: 'Modified' },
  renamed: { letter: 'R', label: 'Renamed' }, copied: { letter: 'C', label: 'Copied' }, mode: { letter: 'T', label: 'Mode changed' },
}

function PatchFileRow({ file }: { file: PatchFile }) {
  const [open, setOpen] = useState(false)
  const { directory, name } = splitPath(file.path)
  const status = statusLetters[file.status]
  return <details className="diff-file" onToggle={event => setOpen(event.currentTarget.open)} open={open}>
    <summary>
      <span className={`diff-status diff-status-${file.status}`} title={status.label}>
        <span aria-hidden="true">{status.letter}</span><span className="visually-hidden">{status.label}:</span>
      </span>
      <span className="diff-file-path" title={file.oldPath ? `${file.oldPath} → ${file.path}` : file.path}>
        {directory && <span className="diff-file-directory">{directory}</span>}<span className="diff-file-name">{name}</span>
        {file.oldPath && <span className="diff-file-directory"> ← {file.oldPath}</span>}
      </span>
      {file.binary ? <span className="diff-file-stat muted">binary</span> : <span className="diff-file-stat">
        <span className="file-diff-added">+{file.diff.added}</span><span className="file-diff-removed">−{file.diff.removed}</span>
        <span aria-hidden="true" className="diff-blocks">{diffBlocks(file.diff.added, file.diff.removed).map((block, index) =>
          <i className={block} key={index} />)}</span>
      </span>}
    </summary>
    {open && (file.binary ? <p className="muted diff-file-note">Binary file changed; no text diff.</p>
      : file.diff.lines.length === 0 ? <p className="muted diff-file-note">{file.status === 'renamed' ? 'Renamed without content changes.' : 'No content changes.'}</p>
        : <FileDiffView diff={file.diff} />)}
  </details>
}

function LazyPatchFile({ conversationId, against, path }: { conversationId: string; against: 'base' | 'head'; path: string }) {
  const [state, setState] = useState<Loadable<PatchFile | null> | null>(null)
  const readFailure = useReadFailure()
  useEffect(() => {
    if (state?.status !== 'loading') return
    const controller = new AbortController()
    api<unknown>(codingPaths.diff(conversationId, against, { path }), { signal: controller.signal })
      .then(value => { const diff = decodeCodingDiff(value); setState({ status: 'loaded', value: parseGitPatch(diff.diff, diff.truncated).files[0] ?? null }) })
      .catch(failure => { if (!controller.signal.aborted) setState({ status: 'failed', error: readFailure(failure, 'The diff could not be read.') }) })
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [against, conversationId, path, state?.status])
  if (state?.status === 'loaded' && state.value) return <PatchFileRow file={state.value} />
  return <div className="diff-file-static">
    <code>{path}</code>
    {state === null && <button className="secondary-button" onClick={() => setState({ status: 'loading' })} type="button">Load diff</button>}
    {state?.status === 'loading' && <small role="status">Loading…</small>}
    {state?.status === 'failed' && <small className="field-error">{state.error}</small>}
    {state?.status === 'loaded' && <small>No changes.</small>}
  </div>
}

function PaneError({ message, retry }: { message: string; retry: () => void }) {
  return <div className="pane-error" role="alert"><p>{message}</p><button className="secondary-button" onClick={retry} type="button">Retry</button></div>
}

// Checkpoints --------------------------------------------------------------------------------

function CheckpointsPane({ conversationId, refreshKey, activeRunId, violations, diagnostics, pendingRewind, rewindAction, rewind, redo,
  fork, pullRequestOpen, storage }: CodingInspectorProps) {
  // Checkpoint rows are database records and stay listed; restoring, forking and diffs need the share.
  const offline = storage?.state === 'offline'
  const [loaded, setLoaded] = useState<{ items: CodingCheckpoint[]; more: boolean } | null>(null)
  const items = loaded?.items ?? null
  const more = loaded?.more ?? false
  const [status, setStatus] = useState<{ loading: boolean; error: string | null }>({ loading: true, error: null })
  const [attempt, setAttempt] = useState(0)
  const [olderRead, setOlderRead] = useState<number | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  const [confirm, setConfirm] = useState<{ checkpoint: CodingCheckpoint; scope: RewindScope } | null>(null)

  useEffect(() => {
    const controller = new AbortController()
    setStatus(current => ({ ...current, loading: true }))
    api<unknown>(codingPaths.checkpoints(conversationId), { signal: controller.signal })
      .then(value => {
        const page = decodeCheckpointPage(value)
        // The newest page replaces its range; earlier pages stay (checkpoint rows are never removed),
        // and so does what their own read said about older ones.
        setLoaded(current => {
          const floor = page.checkpoints.at(-1)?.sequence ?? Infinity
          const older = (current?.items ?? []).filter(item => item.sequence < floor)
          return { items: [...page.checkpoints, ...older], more: older.length > 0 ? current!.more : page.more }
        })
        setStatus({ loading: false, error: null })
      })
      .catch(failure => { if (!controller.signal.aborted) setStatus({ loading: false, error: failureText(failure, 'Checkpoints could not be read.') }) })
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt, conversationId, refreshKey])

  useEffect(() => {
    if (olderRead === null) return
    const controller = new AbortController()
    api<unknown>(codingPaths.checkpoints(conversationId, olderRead), { signal: controller.signal })
      .then(value => {
        const page = decodeCheckpointPage(value)
        setLoaded(current => ({ items: [...(current?.items ?? []).filter(item => item.sequence >= olderRead), ...page.checkpoints], more: page.more }))
        setOlderRead(null)
      })
      .catch(failure => {
        if (controller.signal.aborted) return
        setStatus(current => ({ ...current, error: failureText(failure, 'Earlier checkpoints could not be read.') }))
        setOlderRead(null)
      })
    return () => controller.abort()
  }, [conversationId, olderRead])

  const groups = useMemo(() => groupCheckpoints(items ?? []), [items])
  const runActive = activeRunId !== null
  const history = historyDiagnostics(diagnostics)
  return <div className="coding-pane-content">
    {pendingRewind && <div className="coding-notice info" role="status">
      <p>{rewindSummary(pendingRewind)}</p>
      <div className="coding-notice-actions">
        <button className="secondary-button" disabled={rewindAction?.busy || offline} onClick={redo} type="button"><Icon name="redo" />Redo</button>
      </div>
    </div>}
    {rewindAction?.error && rewindAction.kind === 'redo' && <p className="coding-notice danger compact" role="alert">{rewindAction.error}</p>}
    {(violations.length > 0 || history.length > 0) && <CodingIssues diagnostics={history} gitError={null} violations={violations} />}
    {runActive && <p className="muted pane-status">Rewinds are available once the current turn finishes.</p>}
    {offline && <p className="muted pane-status">Rewinds, forks and checkpoint diffs are available again when the share answers.</p>}
    {status.error && <PaneError message={status.error} retry={() => setAttempt(value => value + 1)} />}
    {items === null && status.loading && <p className="muted pane-status" role="status">Loading checkpoints…</p>}
    {items?.length === 0 && <p className="muted pane-status">No checkpoints yet. Harness records one after every tool step that changes files,
      and commits each finished turn.</p>}
    <ol className="checkpoint-timeline">
      {groups.map(group => <CheckpointGroupView group={group} key={group.key} activeRunId={activeRunId} conversationId={conversationId}
        offline={offline} runActive={runActive} selected={selected} select={id => setSelected(current => current === id ? null : id)}
        request={(checkpoint, scope) => setConfirm({ checkpoint, scope })} fork={fork} />)}
    </ol>
    {more && <button className="secondary-button load-earlier" disabled={olderRead !== null}
      onClick={() => setOlderRead(items?.at(-1)?.sequence ?? null)} type="button">
      {olderRead !== null ? 'Loading…' : 'Load earlier checkpoints'}</button>}
    {confirm && <RewindDialog action={rewindAction} checkpoint={confirm.checkpoint} close={() => setConfirm(null)}
      pullRequestOpen={pullRequestOpen} rewind={rewind} scope={confirm.scope} />}
  </div>
}

/** Diagnostics about this branch's history; storage and maintenance ones belong to the project (coding bar, settings). */
const historyDiagnostics = (diagnostics: readonly CodingDiagnostic[]) =>
  diagnostics.filter(item => item.kind !== 'storage_warning' && item.kind !== 'maintenance_failed')

const kindTone: Record<CodingCheckpoint['kind'], string> = { base: 'info', snapshot: 'step', turn: 'turn', milestone: 'milestone', sync: 'sync' }

function CheckpointGroupView({ group, activeRunId, conversationId, runActive, offline, selected, select, request, fork }: {
  group: CheckpointGroup
  activeRunId: string | null
  conversationId: string
  runActive: boolean
  offline: boolean
  selected: string | null
  select: (id: string) => void
  request: (checkpoint: CodingCheckpoint, scope: RewindScope) => void
  fork: (checkpoint: CodingCheckpoint) => void
}) {
  const title = checkpointGroupTitle(group, activeRunId)
  const summary = group.turn ?? (group.items.length === 1 ? group.items[0]! : null)
  const time = group.items[0]!.createdAt
  const lone = group.runId === null && group.items.length === 1 ? group.items[0]! : null
  // A checkpoint outside any run (the branch start, a user milestone) is its own timeline entry.
  if (lone) return <li className="checkpoint-group lone" data-kind={lone.kind}>
    <span aria-hidden="true" className={`checkpoint-dot ${kindTone[lone.kind]}`} />
    <ol className="checkpoint-items">
      <CheckpointItem checkpoint={lone} conversationId={conversationId} fork={fork} group={group} key={lone.id} offline={offline}
        open={selected === lone.id} request={request} runActive={runActive} title={title} toggle={() => select(lone.id)} />
    </ol>
  </li>
  return <li className="checkpoint-group" data-kind={group.turn ? 'turn' : group.items[0]!.kind}>
    <div className="checkpoint-group-header">
      <span aria-hidden="true" className={`checkpoint-dot ${kindTone[group.turn?.kind ?? group.items[0]!.kind]}`} />
      <div>
        <strong>{title}</strong>
        <small><time dateTime={time}>{new Date(time).toLocaleString()}</time>
          {summary ? <> · {changeSummary(summary)}</> : <> · {group.items.length} {group.items.length === 1 ? 'step' : 'steps'}</>}</small>
      </div>
    </div>
    <ol className="checkpoint-items">
      {group.items.map(checkpoint => <CheckpointItem checkpoint={checkpoint} conversationId={conversationId} fork={fork} group={group}
        key={checkpoint.id} offline={offline} open={selected === checkpoint.id} request={request} runActive={runActive}
        toggle={() => select(checkpoint.id)} />)}
    </ol>
  </li>
}

function CheckpointItem({ checkpoint, group, conversationId, open, toggle, runActive, offline, request, fork, title }: {
  checkpoint: CodingCheckpoint
  offline: boolean
  group: CheckpointGroup
  /** A lone entry's heading replaces the in-group label. */
  title?: string
  conversationId: string
  open: boolean
  toggle: () => void
  runActive: boolean
  request: (checkpoint: CodingCheckpoint, scope: RewindScope) => void
  fork: (checkpoint: CodingCheckpoint) => void
}) {
  const detailsId = useId()
  const label = title ?? checkpointLabel(checkpoint, group)
  return <li className="checkpoint-item" data-open={open || undefined}>
    <button aria-controls={detailsId} aria-expanded={open} className={`checkpoint-row${title ? ' lone' : ''}`} onClick={toggle} type="button">
      <span aria-hidden="true" className={`checkpoint-dot small ${kindTone[checkpoint.kind]}`} />
      <span className="checkpoint-row-copy">
        <strong>{label} <span className="checkpoint-sequence">#{checkpoint.sequence}</span></strong>
        <small><time dateTime={checkpoint.createdAt}>{new Date(checkpoint.createdAt).toLocaleTimeString()}</time> · {changeSummary(checkpoint)}
          {!checkpoint.available && ' · pruned'}</small>
      </span>
      <Icon className="checkpoint-chevron" name="chevronDown" />
    </button>
    {open && <div className="checkpoint-details" id={detailsId}>
      {checkpoint.omittedFiles.length > 0 && <p className="coding-notice warning compact">Left out (large untracked files): {checkpoint.omittedFiles.join(', ')}</p>}
      <div className="checkpoint-actions">
        {checkpoint.kind !== 'base' && <button className="primary-button" disabled={runActive || offline || !checkpoint.available}
          onClick={() => request(checkpoint, 'files_and_conversation')} type="button"><Icon name="rewind" />Rewind files &amp; conversation</button>}
        <button className="secondary-button" disabled={runActive || offline || !checkpoint.available} onClick={() => request(checkpoint, 'files')}
          type="button">Rewind files only</button>
        <button aria-haspopup="dialog" className="ghost-button" disabled={offline || !checkpoint.available} onClick={() => fork(checkpoint)} type="button">
          <Icon name="branch" />Fork new conversation</button>
      </div>
      {!checkpoint.available && <p className="muted">This snapshot was pruned by retention; it can no longer be restored.</p>}
      {checkpoint.kind === 'base' && <p className="muted">The branch start belongs to no turn, so only its files can be restored.</p>}
      {checkpoint.kind !== 'base' && checkpoint.available && !offline && <CheckpointDiff checkpoint={checkpoint} conversationId={conversationId} />}
    </div>}
  </li>
}

function CheckpointDiff({ conversationId, checkpoint }: { conversationId: string; checkpoint: CodingCheckpoint }) {
  const [data, setData] = useState<Loadable<{ patch: ParsedPatch; truncated: boolean; base: CheckpointDiffBase }>>({ status: 'loading' })
  const [attempt, setAttempt] = useState(0)
  const readFailure = useReadFailure()
  useEffect(() => {
    const controller = new AbortController()
    setData({ status: 'loading' })
    api<unknown>(codingPaths.checkpointDiff(conversationId, checkpoint.id), { signal: controller.signal })
      .then(value => {
        const diff = decodeCheckpointDiff(value, checkpoint.id)
        setData({ status: 'loaded', value: { patch: parseGitPatch(diff.diff, diff.truncated), truncated: diff.truncated, base: diff.base } })
      })
      .catch(failure => { if (!controller.signal.aborted) setData({ status: 'failed', error: readFailure(failure, 'The checkpoint diff could not be read.') }) })
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt, checkpoint.id, conversationId])
  if (data.status === 'loading') return <p className="muted pane-status" role="status">Loading the diff…</p>
  if (data.status === 'failed') return <PaneError message={data.error} retry={() => setAttempt(value => value + 1)} />
  // A turn commit (or milestone) is compared with the branch tip before it, so its diff is the whole
  // turn and matches its stats; a step is compared with the checkpoint before it.
  return <div className="checkpoint-diff">
    <p className="checkpoint-diff-caption">{checkpointDiffCaption(data.value.base, checkpoint.kind, null)}</p>
    {data.value.patch.files.length === 0 && !data.value.truncated
      ? <p className="muted">No file changes.</p>
      : <PatchFileList patch={data.value.patch} truncated={data.value.truncated} />}
  </div>
}

function RewindDialog({ checkpoint, scope: initialScope, pullRequestOpen, action, rewind, close }: {
  checkpoint: CodingCheckpoint
  scope: RewindScope
  pullRequestOpen: boolean
  action: { kind: string; busy: boolean; error: string | null } | null
  rewind: (checkpoint: CodingCheckpoint, scope: RewindScope) => Promise<boolean>
  close: () => void
}) {
  const [scope, setScope] = useState(initialScope)
  const busy = action?.kind === 'rewind' && action.busy
  const choice = (value: RewindScope, title: string, text: string) => <label className="choice-card">
    <input checked={scope === value} data-autofocus={scope === value ? true : undefined} disabled={busy} name="rewind-scope"
      onChange={() => setScope(value)} type="radio" />
    <span><strong>{title}</strong><small>{text}</small></span>
  </label>
  return <Dialog busy={busy} description={`${checkpointKindName(checkpoint)} #${checkpoint.sequence} · ${new Date(checkpoint.createdAt).toLocaleString()}`}
    onClose={close} size="small" title="Rewind to this checkpoint"
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" disabled={busy} onClick={() => void rewind(checkpoint, scope).then(done => { if (done) close() })} type="button">
        {busy ? 'Rewinding…' : scope === 'files' ? 'Rewind files' : 'Rewind files & conversation'}</button>
    </>}>
    <fieldset className="choice-group" disabled={busy}>
      <legend>What to rewind</legend>
      {checkpoint.kind !== 'base' && choice('files_and_conversation', 'Files and conversation',
        'Restores the files this conversation changed after this point. The later messages stay visible until you send your next message; then they are hidden from the transcript and from the model. Until then, Redo undoes the rewind.')}
      {choice('files', 'Files only',
        'Restores the files and keeps the whole transcript. A note in the transcript tells the agent that the files changed underneath it.')}
    </fieldset>
    <p className="muted dialog-note">A safety point is saved first, so Redo always works. Only files this conversation changed are restored;
      rewinding across a turn commit resets the branch to that commit and keeps the previous tip for Redo.
      {pullRequestOpen && ' The open pull request is force-updated (with a lease) the next time the branch is pushed.'}</p>
    {action?.kind === 'rewind' && action.error && <p className="error" role="alert">{action.error}</p>}
  </Dialog>
}

const checkpointKindName = (checkpoint: CodingCheckpoint) => ({ base: 'Branch start', snapshot: 'Tool step', turn: 'Turn commit',
  milestone: 'Milestone', sync: 'Sync' })[checkpoint.kind]

// Files --------------------------------------------------------------------------------------

type FilesAt = 'worktree' | 'branch' | 'base'

const sourceKey = (source: FileSource) => 'worktree' in source ? `worktree:${source.worktree}` : `ref:${source.ref}`

function FilesPane({ projectId, conversationId, branch, base }: CodingInspectorProps) {
  const [at, setAt] = useState<FilesAt>('worktree')
  const source: FileSource = at === 'worktree' ? { worktree: conversationId } : { ref: at === 'branch' ? branch : base }
  const key = sourceKey(source)
  const [generation, setGeneration] = useState(0)
  const [selected, setSelected] = useState<string | null>(null)
  /** The file last viewed: All files puts focus back on it (or on its top folder) in the re-read tree. */
  const [returnTo, setReturnTo] = useState<string | null>(null)
  return <div className="coding-pane-content files-pane">
    <div className="coding-pane-toolbar">
      <SegmentedControl label="Files at" onChange={value => { setAt(value); setSelected(null); setReturnTo(null) }} options={[
        { value: 'worktree', label: 'Working tree', title: 'The files on disk now, including changes not yet committed' },
        { value: 'branch', label: 'This branch', title: `${branch} at its latest turn commit` },
        { value: 'base', label: base, title: `The project's ${base} branch` },
      ]} value={at} />
      <button aria-label="Refresh files" className="icon-button" onClick={() => setGeneration(value => value + 1)} title="Refresh" type="button">
        <Icon name="refresh" /></button>
    </div>
    {selected === null
      ? <FileTree branch={branch} focusPath={returnTo} key={`${key}:${generation}`} open={setSelected} projectId={projectId} source={source} />
      : <FileViewer back={() => { setReturnTo(selected); setSelected(null) }} key={`${key}:${generation}:${selected}`} path={selected}
        projectId={projectId} source={source} />}
  </div>
}

function useListing(projectId: string, source: FileSource, path: string, enabled: boolean) {
  const [state, setState] = useState<Loadable<FileListing>>({ status: 'loading' })
  const [attempt, setAttempt] = useState(0)
  const readFailure = useReadFailure()
  useEffect(() => {
    if (!enabled) return
    const controller = new AbortController()
    setState({ status: 'loading' })
    api<unknown>(codingPaths.files(projectId, path, source), { signal: controller.signal })
      .then(value => setState({ status: 'loaded', value: decodeFileListing(value, path, source) }))
      .catch(failure => { if (!controller.signal.aborted) setState({ status: 'failed', error: readFailure(failure, 'The folder could not be read.') }) })
    return () => controller.abort()
    // The source is identified by its key; its object is recreated on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt, enabled, path, projectId, sourceKey(source)])
  return { state, retry: () => setAttempt(value => value + 1) }
}

function FileTree({ projectId, source, branch, focusPath, open }: {
  projectId: string
  source: FileSource
  branch: string
  /** Focused once the root is listed: the entry for this path, or the top folder that holds it. */
  focusPath: string | null
  open: (path: string) => void
}) {
  const { state, retry } = useListing(projectId, source, '', true)
  const root = useRef<HTMLDivElement>(null)
  const focused = useRef(false)
  useEffect(() => {
    if (state.status !== 'loaded' || focusPath === null || focused.current) return
    focused.current = true
    const top = focusPath.split('/')[0]!
    const target = [...root.current?.querySelectorAll<HTMLElement>(':scope > .file-tree > li > [data-entry], :scope > .file-tree > li > details > [data-entry]') ?? []]
      .find(element => element.dataset.entry === top)
    target?.focus()
  }, [focusPath, state.status])
  if (state.status === 'loading') return <p className="muted pane-status" role="status">Reading files…</p>
  if (state.status === 'failed') return <PaneError message={state.error} retry={retry} />
  return <div className="file-tree-root" ref={root}>
    <p className="file-tree-commit">{'worktree' in source || state.value.commit === null
      ? <>The working tree of <code>{branch}</code> as it is on disk now, including changes not yet committed.</>
      : <>At <code>{state.value.commit.slice(0, 10)}</code> on <code>{source.ref}</code>: committed files only;
        edits since the latest turn commit are in Changes.</>}</p>
    {state.value.entries.length === 0 ? <p className="muted pane-status">{'worktree' in source ? 'The working tree is empty.' : 'This branch has no files yet.'}</p>
      : <FileTreeEntries directory="" listing={state.value} open={open} projectId={projectId} source={source} />}
  </div>
}

function FileTreeEntries({ listing, directory, projectId, source, open }: {
  listing: FileListing; directory: string; projectId: string; source: FileSource; open: (path: string) => void
}) {
  return <ul className="file-tree">
    {orderEntries(listing.entries).map(entry => <li key={entry.name}>
      {entry.type === 'directory'
        ? <FileTreeDirectory entry={entry} open={open} path={joinPath(directory, entry.name)} projectId={projectId} source={source} />
        : <button className="file-tree-file" data-entry={entry.name} disabled={entry.type === 'submodule'} onClick={() => open(joinPath(directory, entry.name))} type="button">
          <Icon name="file" /><span>{entry.name}</span>
          <small>{entry.type === 'submodule' ? 'submodule' : entry.type === 'symlink' ? 'link' : entry.size === null ? '' : compactByteCount(entry.size)}</small>
        </button>}
    </li>)}
    {listing.truncated && <li className="muted file-tree-note">Only the first 1,000 entries are listed.</li>}
  </ul>
}

function FileTreeDirectory({ entry, path, projectId, source, open }: {
  entry: FileEntry; path: string; projectId: string; source: FileSource; open: (path: string) => void
}) {
  const [expanded, setExpanded] = useState(false)
  const { state, retry } = useListing(projectId, source, path, expanded)
  return <details className="file-tree-directory" onToggle={event => setExpanded(event.currentTarget.open)} open={expanded}>
    <summary data-entry={entry.name}><Icon name="folder" /><span>{entry.name}</span></summary>
    {expanded && (state.status === 'loading' ? <p className="muted file-tree-note" role="status">Reading…</p>
      : state.status === 'failed' ? <PaneError message={state.error} retry={retry} />
        : <FileTreeEntries directory={path} listing={state.value} open={open} projectId={projectId} source={source} />)}
  </details>
}

function FileViewer({ projectId, source, path, back }: { projectId: string; source: FileSource; path: string; back: () => void }) {
  const [state, setState] = useState<Loadable<FileContent>>({ status: 'loading' })
  const [attempt, setAttempt] = useState(0)
  const backButton = useRef<HTMLButtonElement>(null)
  const readFailure = useReadFailure()
  useEffect(() => { backButton.current?.focus() }, [])
  useEffect(() => {
    const controller = new AbortController()
    setState({ status: 'loading' })
    api<unknown>(codingPaths.file(projectId, path, source), { signal: controller.signal })
      .then(value => setState({ status: 'loaded', value: decodeFileContent(value, path, source) }))
      .catch(failure => { if (!controller.signal.aborted) setState({ status: 'failed', error: readFailure(failure, 'The file could not be read.') }) })
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt, path, projectId, sourceKey(source)])
  const lines = useMemo(() => {
    if (state.status !== 'loaded' || state.value.content === null) return null
    const rows = state.value.content.split('\n')
    if (rows.at(-1) === '') rows.pop()
    return rows
  }, [state])
  const { directory, name } = splitPath(path)
  return <div className="file-viewer">
    <div className="file-viewer-header">
      <button className="ghost-button" onClick={back} ref={backButton} type="button"><Icon name="back" /><span>All files</span></button>
      <p className="file-viewer-path" title={path}><span className="diff-file-directory">{directory}</span><strong>{name}</strong></p>
      {state.status === 'loaded' && <small>{compactByteCount(state.value.size)}{lines ? ` · ${lines.length} lines` : ''}</small>}
    </div>
    {state.status === 'loading' && <p className="muted pane-status" role="status">Reading the file…</p>}
    {state.status === 'failed' && <PaneError message={state.error} retry={() => setAttempt(value => value + 1)} />}
    {state.status === 'loaded' && (lines === null
      ? <p className="muted pane-status">This is a binary file; it is not shown.</p>
      : <>
        <KeyboardScrollable as="pre" className="file-viewer-content" contentKey={lines.length} label={`Contents of ${name}`}>
          <code>{lines.map((line, index) => <span className="file-line" key={index}>{line}{'\n'}</span>)}</code>
        </KeyboardScrollable>
        {state.value.truncated && <p className="muted pane-status">Only the first 256 KiB of this file are shown.</p>}
      </>)}
  </div>
}
