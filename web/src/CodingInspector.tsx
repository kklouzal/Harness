import { createContext, memo, useContext, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import { ApiError, api, failureText } from './appApi.ts'
import {
  codingPaths, decodeCheckpointDiff, decodeCheckpointPage, decodeCodingDiff, decodeFileContent, decodeFileListing, decodeParkedDiff,
  decodeParkedMerge, decodeProblemsAnalyze, decodeProjectProblems, MAX_CHECKPOINT_LABEL_LENGTH, MAX_DIFF_BYTES, type ParkedBranch,
  type CodingCheckpoint, type CodingDiagnostic, type CodingDiff, type CodingMode, type CodingTerminalEntry,
  type FileEntry, type FileListing, type FileSource, type InvariantViolation, type PendingRewindView, type ProblemCheck, type ProblemFile,
  type ProblemsActivity, type ProblemsFilter, type ProjectProblems, type RewindScope,
} from './codingApi.ts'
import {
  ARCHIVED_WORKTREE_TITLE, archivedWorktreeDetail, changeSummary, checkpointDiffCaption, checkpointGroupTitle, checkpointLabel, conversationRewindUnavailable, diffBlocks, groupCheckpoints, joinPath,
  milestoneDisabledReason, orderEntries, type MilestoneAction,
  rewindSummary, type CheckpointGroup, type ProjectStorageView,
} from './codingModel.ts'
import {
  appendProblemPage, problemCheckName, problemCheckNotes, problemCheckStatusLabel, problemPosition, problemSeverityLabel, problemsFreshness,
  problemTotal, problemTotalsText, relativeAge,
} from './problemsModel.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import type { CodingExecution, Loadable } from './codingHooks.ts'
import { parseGitPatch, splitPath, type ParsedPatch, type PatchFile } from './gitPatch.ts'
import { Dialog, SegmentedControl } from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { CodingIssues, PaneError, StorageOfflineNotice } from './CodingBar.tsx'
import { FileDiffView } from './ToolCallDetails.tsx'
import { KeyboardScrollable } from './messageBody.ts'
import { Icon, type IconName } from './icons.tsx'
import { ExecutionQuarantineNotice, TerminalPane } from './CodingTerminals.tsx'
import { formatDateTime, formatTime } from './dateTime.ts'
import { catchDroppedFocus, keepingFocus, useFocusAfter } from './focusRestore.ts'

export type CodingInspectorTab = 'changes' | 'checkpoints' | 'files' | 'problems' | 'terminal' | 'runtime'

const tabs: readonly { id: CodingInspectorTab; label: string; icon: IconName }[] = [
  { id: 'changes', label: 'Changes', icon: 'diff' },
  { id: 'checkpoints', label: 'Checkpoints', icon: 'checkpoint' },
  { id: 'files', label: 'Files', icon: 'folder' },
  { id: 'problems', label: 'Problems', icon: 'problems' },
  { id: 'terminal', label: 'Terminal', icon: 'console' },
  { id: 'runtime', label: 'Runtime', icon: 'terminal' },
]

type CodingInspectorProps = {
  execution: CodingExecution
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
  /** Branches the conversation at a checkpoint, with its messages, and opens the branch; why it did not, or null. */
  branchAt: BranchAt | null
  pullRequestOpen: boolean
  /** Commits what no turn has committed yet as a named checkpoint (POST .../checkpoints); true when one was recorded. */
  saveMilestone: (label: string) => Promise<boolean>
  milestoneAction: MilestoneAction | null
  /** The conversation's mode: new terminals in Plan mode are read-only, and Plan mode saves no milestone. */
  mode: CodingMode
  /** The snapshot's open project terminals. */
  terminals: readonly CodingTerminalEntry[]
  /** The snapshot's recorded project-diagnostics analysis (null: none yet); Problems reads again when it changes. */
  problemsRevision: number | null
  /** The project's share (null on the workspace disk). While it is offline, panes that read the tree wait for it. */
  storage: ProjectStorageView | null
  /** Why the tree may not be read yet (codingModel `treeWait`), or null: tree panes and checkpoint diffs wait for it. */
  treeWait: 'project' | 'share' | 'offline' | 'files' | null
  checkStorage: () => void
  /** Marks the project offline when a read was refused for its storage (`503 project_storage_offline`). */
  reportStorageFailure: (failure: unknown) => boolean
  /** The worktree was archived (snapshot `worktreeState` `removed`): Changes and the branch views are not read. */
  archived: boolean
  /** Isolated subagents' branches parked here (GET .../coding), shown above Changes for inspect, merge or delete. */
  parkedBranches: readonly ParkedBranch[]
  /** Reads the coding state again (after a parked branch was merged or deleted). */
  refreshState: () => void
}

type BranchAt = (checkpoint: CodingCheckpoint) => Promise<string | null>

/** Every pane's read reports a storage refusal here, so the inspector shows the offline state instead of the error. */
const StorageReport = createContext<(failure: unknown) => boolean>(() => false)

/** A file of the working tree to show in Files, asked for from another pane (a problem's position, a changed file). */
type FileRequest = { path: string; line: number | null }

/** Shows a working-tree file in the Files pane; null where there is no working tree to show (an archived conversation). */
const OpenFile = createContext<((path: string, line?: number | null) => void) | null>(null)

/** A pane read's failure: reported to the project's storage state, then shown as the pane's error. */
function useReadFailure() {
  const report = useContext(StorageReport)
  return (failure: unknown, fallback: string) => { report(failure); return failureText(failure, fallback) }
}

/**
 * One pane read of `path` (null: not yet): it shows loading again whenever the path changes or
 * `retry` is used, and a superseded or closed read is aborted and never adopted.
 */
function usePaneRead<T>(path: string | null, decode: (value: unknown) => T, fallback: string) {
  const [state, setState] = useState<Loadable<T>>({ status: 'loading' })
  // Never display the previous branch's diff under a newly inspected branch.
  const [shownPath, setShownPath] = useState(path)
  if (path !== shownPath) {
    setShownPath(path)
    setState({ status: 'loading' })
  }
  const [attempt, setAttempt] = useState(0)
  const readFailure = useReadFailure()
  useEffect(() => {
    if (path === null) return
    const controller = new AbortController()
    api<unknown>(path, { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setState({ status: 'loaded', value: decode(value) }) })
      .catch(failure => { if (!controller.signal.aborted) setState({ status: 'failed', error: readFailure(failure, fallback) }) })
    return () => controller.abort()
    // The path names everything `decode` checks the response against; the callbacks change on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt, path])
  return { state, retry: () => { setState({ status: 'loading' }); setAttempt(value => value + 1) } }
}

/**
 * The chat inspector of a coding conversation: Changes (diff against the base or the last turn
 * commit), Checkpoints (turns and tool-group snapshots, both rewinds, redo), Files (read-only
 * browser of the live working tree, the branch or the base), Problems (the cached project-wide
 * diagnostics), Terminal (the user's shells in the worktree) and the existing Runtime panel. Panes read over REST on
 * demand and abort their reads when they close or the conversation changes. On narrow layouts
 * an open inspector takes the content pane's place (styles.css).
 */
export const CodingInspector = memo(function CodingInspector(props: CodingInspectorProps) {
  const { open, toggle, tab, setTab, checkpointCount, runtimeCount, conversationId } = props
  const tabRefs = useRef(new Map<CodingInspectorTab, HTMLButtonElement>())
  const toggleButton = useRef<HTMLButtonElement>(null)
  // The conversation owns the inspector. Its panes unmount on a tab switch or collapse.
  const [milestoneName, setMilestoneName] = useState('')
  const wasOpen = useRef(open)
  useEffect(() => {
    if (open === wasOpen.current) return
    wasOpen.current = open
    if (open) tabRefs.current.get(tab)?.focus()
    else if (document.activeElement === document.body) toggleButton.current?.focus()
  }, [open, tab])
  const baseId = useId()
  // A file asked for from Problems or Changes opens in Files; choosing a tab by hand shows that pane as usual.
  const [fileRequest, setFileRequest] = useState<{ conversationId: string; request: FileRequest } | null>(null)
  const selectTab = (next: CodingInspectorTab) => { setFileRequest(null); setTab(next) }
  const openFile = useMemo(() => props.archived ? null : (path: string, line: number | null = null) => {
    setFileRequest({ conversationId, request: { path, line } })
    setTab('files')
  }, [conversationId, props.archived, setTab])
  const requestedFile = fileRequest?.conversationId === conversationId ? fileRequest.request : null
  const counts: Partial<Record<CodingInspectorTab, number>> = { checkpoints: checkpointCount, terminal: props.terminals.length,
    runtime: runtimeCount }
  const issues = props.violations.length + historyDiagnostics(props.diagnostics).length
  const offline = props.storage?.state === 'offline' ? props.storage : null
  /** Panes that read the share (the worktree, or the project's language settings in it) wait for it. */
  const treePane = tab === 'changes' || tab === 'files' || tab === 'problems'
  const onTabKey = (event: KeyboardEvent<HTMLButtonElement>) => {
    const index = tabs.findIndex(item => item.id === tab)
    const next = event.key === 'ArrowRight' ? (index + 1) % tabs.length : event.key === 'ArrowLeft' ? (index + tabs.length - 1) % tabs.length
      : event.key === 'Home' ? 0 : event.key === 'End' ? tabs.length - 1 : null
    if (next === null) return
    event.preventDefault()
    selectTab(tabs[next]!.id)
    tabRefs.current.get(tabs[next]!.id)?.focus()
  }
  // The strip scrolls when the inspector is too narrow for it: the shown tab is never left outside it.
  useEffect(() => { if (open) tabRefs.current.get(tab)?.scrollIntoView({ block: 'nearest', inline: 'nearest' }) }, [open, tab])
  return (
    <aside aria-label="Coding inspector" className={`jobs-inspector coding-inspector${open ? ' open' : ' collapsed'}`}>
      <header className="jobs-inspector-header coding-inspector-header">
        {open && <button aria-label="Back to the conversation" className="coding-inspector-back" onClick={toggle} type="button">
          <Icon name="back" /><span>Conversation</span></button>}
        {open && <div aria-label="Inspector panes" className="coding-inspector-tabs" role="tablist">
          {tabs.map(item => <button
            aria-controls={tab === item.id ? `${baseId}-${item.id}` : undefined}
            aria-selected={tab === item.id}
            id={`${baseId}-tab-${item.id}`}
            key={item.id}
            onClick={() => selectTab(item.id)}
            onKeyDown={onTabKey}
            ref={element => { if (element) tabRefs.current.set(item.id, element); else tabRefs.current.delete(item.id) }}
            role="tab"
            tabIndex={tab === item.id ? 0 : -1}
            title={item.label}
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
          ref={toggleButton}
          onClick={toggle}
          type="button"
        >{open ? '›' : <span>Inspector <b>{checkpointCount}</b></span>}</button>
      </header>
      {open && <div aria-labelledby={`${baseId}-tab-${tab}`} className="jobs-inspector-body coding-pane" id={`${baseId}-${tab}`}
        key={`${conversationId}:${tab}`} onClick={catchDroppedFocus} role="tabpanel" tabIndex={0}>
        <StorageReport.Provider value={props.reportStorageFailure}><OpenFile.Provider value={openFile}>
          {offline && tab !== 'runtime' && <div className="coding-pane-content storage-offline-pane">
            <StorageOfflineNotice check={props.checkStorage} compact storage={offline} />
            {treePane && <p className="muted pane-status">
              {tab === 'changes' ? 'Changes are read from the worktree on the share.' : tab === 'files' ? 'Files are read from the share.'
                : 'Problems are read with the project’s language settings on the share.'} This pane loads again when the share answers.</p>}
          </div>}
          {treePane && !offline && props.treeWait !== null && !(tab === 'changes' && props.archived) && <div className="coding-pane-content"><p className="muted pane-status" role="status">
            {props.treeWait === 'project' ? 'Loading the project…' : props.treeWait === 'files' ? 'Preparing the files…' : 'Checking the project’s share…'}</p></div>}
          {tab === 'changes' && !offline && !props.archived && props.parkedBranches.length > 0 && <ParkedBranches {...props} />}
          {tab === 'changes' && props.archived && <ArchivedWorktree view="changes" />}
          {tab === 'changes' && !props.archived && props.treeWait === null && <ChangesPane {...props} />}
          {tab === 'checkpoints' && <CheckpointsPane {...props} milestoneName={milestoneName} setMilestoneName={setMilestoneName} />}
          {tab === 'files' && props.treeWait === null && <FilesPane {...props} key={props.archived ? 'archive' : 'active'} request={requestedFile} />}
          {tab === 'problems' && props.treeWait === null && <ProblemsPane {...props} />}
          {tab === 'terminal' && <TerminalPane execution={props.execution} conversationId={conversationId} mode={props.mode} offline={offline !== null}
            reportStorageFailure={props.reportStorageFailure} terminals={props.terminals} />}
          {tab === 'runtime' && <ExecutionQuarantineNotice execution={props.execution} />}
          {tab === 'runtime' && props.runtime}
        </OpenFile.Provider></StorageReport.Provider>
      </div>}
    </aside>
  )
})

// Parked branches ---------------------------------------------------------------------------

/**
 * Isolated subagents that retired with unmerged work keep their branch here (docs/coding.md#isolated-subagent-branches):
 * Inspect reads its work since its last merge, Merge applies it to this conversation's branch as one commit (refused,
 * with nothing changed, on conflicts: the agent resolves those with git_sync), Delete removes the branch.
 */
function ParkedBranches({ conversationId, parkedBranches, refreshState, mode }: CodingInspectorProps) {
  const planId = useId()
  const plan = mode === 'plan'
  const headingId = useId()
  const [inspected, setInspected] = useState<string | null>(null)
  const [confirm, setConfirm] = useState<{ kind: 'merge' | 'delete'; branch: ParkedBranch } | null>(null)
  const [busy, setBusy] = useState(false)
  const [outcome, setOutcome] = useState<{ error: boolean; text: string; conflicts: string[] } | null>(null)
  const diff = usePaneRead(inspected === null ? null : codingPaths.parkedDiff(conversationId, inspected), value => {
    const decoded = decodeParkedDiff(value)
    return { diff: decoded, patch: parseGitPatch(decoded.patch, decoded.truncated) }
  }, 'The parked branch could not be read.')
  const act = async () => {
    if (!confirm) return
    const { kind, branch } = confirm
    setBusy(true)
    try {
      if (kind === 'merge') {
        const merged = decodeParkedMerge(await api<unknown>(codingPaths.parkedMerge(conversationId, branch.conversationId), { method: 'POST' }))
        setOutcome({ error: false, conflicts: [], text: merged.status === 'merged'
          ? `Merged ${branch.handle}: ${merged.filesChanged} ${merged.filesChanged === 1 ? 'file' : 'files'} +${merged.insertions} −${merged.deletions}, one commit on this branch.`
          : `${branch.handle} had nothing left to merge.` })
      } else {
        await api<unknown>(codingPaths.parkedBranch(conversationId, branch.conversationId), { method: 'DELETE' })
        setOutcome({ error: false, conflicts: [], text: `Deleted ${branch.handle}'s branch.` })
      }
      if (inspected === branch.conversationId) setInspected(null)
      setConfirm(null)
      refreshState()
    } catch (failure) {
      const details = failure instanceof ApiError && failure.code === 'merge_conflicts' && typeof failure.details === 'object' && failure.details !== null
        ? (failure.details as { conflicts?: unknown }).conflicts : null
      setOutcome({ error: true, text: failureText(failure, kind === 'merge' ? 'The branch could not be merged.' : 'The branch could not be deleted.'),
        conflicts: Array.isArray(details) ? details.filter((item): item is string => typeof item === 'string') : [] })
      setConfirm(null)
    } finally {
      setBusy(false)
    }
  }
  return <section aria-labelledby={headingId} className="coding-pane-content parked-branches">
    <h3 id={headingId}>Parked subagent branches</h3>
    <p className="muted">These isolated subagents retired before their work was merged into this conversation. Their branches are kept
      until you merge or delete them.</p>
    {plan && <p className="muted" id={planId}>Plan mode changes no files: switch to Build to merge one.</p>}
    {outcome && <p className={outcome.error ? 'error' : 'coding-notice compact'} role={outcome.error ? 'alert' : 'status'}>{outcome.text}
      {outcome.conflicts.length > 0 && <> Conflicting files: {outcome.conflicts.join(', ')}.</>}</p>}
    <ul className="parked-branch-list">
      {parkedBranches.map(branch => <li className="parked-branch" key={branch.conversationId}>
        <div className="parked-branch-summary">
          <span className="subagent-handle">{branch.handle}</span>{branch.title && <span>{branch.title}</span>}
          <code title="Branch">{branch.branch}</code>
          <small>{branch.unmerged ? `${branch.unmerged.commits} ${branch.unmerged.commits === 1 ? 'commit' : 'commits'}, `
            + `${branch.unmerged.files} ${branch.unmerged.files === 1 ? 'file' : 'files'} +${branch.unmerged.insertions} −${branch.unmerged.deletions}`
            : 'Unmerged work'} · parked {formatDateTime(branch.parkedAt)}</small>
        </div>
        <div aria-label={`Actions for ${branch.handle}`} className="parked-branch-actions" role="group">
          <button aria-expanded={inspected === branch.conversationId} className="secondary-button" type="button"
            onClick={() => setInspected(current => current === branch.conversationId ? null : branch.conversationId)}>
            {inspected === branch.conversationId ? 'Hide changes' : 'Inspect'}</button>
          <button aria-describedby={plan ? planId : undefined} aria-haspopup="dialog" className="secondary-button" disabled={busy || plan}
            onClick={() => setConfirm({ kind: 'merge', branch })} type="button">Merge…</button>
          <button aria-haspopup="dialog" className="secondary-button danger" disabled={busy} onClick={() => setConfirm({ kind: 'delete', branch })} type="button">Delete…</button>
        </div>
        {inspected === branch.conversationId && <div className="parked-branch-diff">
          {diff.state.status === 'loading' && <p className="muted pane-status" role="status">Reading the branch…</p>}
          {diff.state.status === 'failed' && <PaneError message={diff.state.error} retry={diff.retry} />}
          {diff.state.status === 'loaded' && <>
            <p className="diff-summary" role="status"><strong>{diff.state.value.diff.filesChanged} {diff.state.value.diff.filesChanged === 1 ? 'file' : 'files'} changed</strong>
              <span className="file-diff-added">+{diff.state.value.diff.insertions}</span><span className="file-diff-removed">−{diff.state.value.diff.deletions}</span></p>
            <PatchFileList patch={diff.state.value.patch} truncated={diff.state.value.diff.truncated} />
          </>}
        </div>}
      </li>)}
    </ul>
    {confirm && <Dialog busy={busy} onClose={() => setConfirm(null)} size="small"
      title={confirm.kind === 'merge' ? `Merge ${confirm.branch.handle} into this conversation` : `Delete ${confirm.branch.handle}'s branch`}
      footer={<>
        <button className="secondary-button" data-autofocus disabled={busy} onClick={() => setConfirm(null)} type="button">Cancel</button>
        <button className={confirm.kind === 'merge' ? 'primary-button' : 'danger-button'} disabled={busy} onClick={() => void act()} type="button">
          {busy ? (confirm.kind === 'merge' ? 'Merging…' : 'Deleting…') : confirm.kind === 'merge' ? 'Merge' : 'Delete branch'}</button>
      </>}>
      <p>{confirm.kind === 'merge'
        ? `Its work since its last merge becomes one commit on this conversation's branch (${confirm.branch.branch} is then deleted). `
          + 'The conversation must be idle with no uncommitted changes. If the merge conflicts, nothing is changed; ask the agent to merge it '
          + `with git_sync (source: ${confirm.branch.handle}) and resolve the conflicts.`
        : `${confirm.branch.branch} and its unmerged work are deleted (kept 30 days in the project's archive refs, then removed).`}</p>
    </Dialog>}
  </section>
}

/** In place of a pane (or a source) that reads the archived worktree or branch. */
function ArchivedWorktree({ view }: { view: 'changes' | 'files' | 'plan' }) {
  return <div className="coding-pane-content workspace-empty" role="status">
    <h3>{ARCHIVED_WORKTREE_TITLE}</h3>
    <p className="muted">{archivedWorktreeDetail(view)}</p>
  </div>
}

// Changes ------------------------------------------------------------------------------------

type LoadedDiff = { diff: CodingDiff; patch: ParsedPatch; generation: number }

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
          if (controller.signal.aborted) return
          const diff = decodeCodingDiff(value)
          const patch = parseGitPatch(diff.diff, diff.truncated)
          setData(previous => ({ status: 'loaded', value: {
            diff, patch, generation: previous.status === 'loaded' ? previous.value.generation + 1 : 0,
          } }))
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
    {data.status === 'failed' && <PaneError message={data.error} retry={() => { setData({ status: 'loading' }); setAttempt(value => value + 1) }} />}
    {loaded && <>
      <p className="diff-summary" role="status">
        {loaded.diff.filesChanged === 0 ? (against === 'base' ? `No changes against ${base}.` : 'Nothing changed since the latest turn commit.')
          : <><strong>{loaded.diff.filesChanged} {loaded.diff.filesChanged === 1 ? 'file' : 'files'} changed</strong>
            <span className="file-diff-added">+{loaded.diff.insertions}</span><span className="file-diff-removed">−{loaded.diff.deletions}</span></>}
      </p>
      {loaded.diff.omittedFiles.length > 0 && <p className="coding-notice warning compact">
        {loaded.diff.omittedFiles.length} large untracked {loaded.diff.omittedFiles.length === 1 ? 'file is' : 'files are'} left out of
        checkpoints and this diff: {loaded.diff.omittedFiles.join(', ')}</p>}
      <PatchFileList conversationId={conversationId} against={against} patch={loaded.patch} truncated={loaded.diff.truncated}
        generation={loaded.generation} />
    </>}
  </div>
}

function PatchFileList({ patch, truncated, conversationId, against, generation }: {
  patch: ParsedPatch
  truncated: boolean
  /** With a conversation, files the bounded patch lost can be read one at a time. */
  conversationId?: string
  against?: 'base' | 'head'
  /** A fresh worktree read invalidates separately fetched files even if the visible prefix did not change. */
  generation?: number
}) {
  const shown = new Set(patch.files.map(file => file.path))
  const missing = truncated ? patch.statPaths.filter(entry => entry.path === null || !shown.has(entry.path)) : []
  return <>
    {patch.files.length > 0 && <ul className="diff-file-list">
      {patch.files.map(file => <li key={file.path}><PatchFileRow file={file} openable={conversationId !== undefined} /></li>)}
    </ul>}
    {truncated && <p className="coding-notice warning compact">The patch is larger than {MAX_DIFF_BYTES / 1024} KiB; it was cut
      {missing.length > 0 ? `, and ${missing.length} more ${missing.length === 1 ? 'file is' : 'files are'} listed without their diff.` : '.'}</p>}
    {missing.length > 0 && <ul className="diff-file-list" key={generation}>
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

function PatchFileRow({ file, openable = false }: { file: PatchFile; /** The patch is of the working tree: its files can be shown in Files. */ openable?: boolean }) {
  const [open, setOpen] = useState(false)
  const openFile = useContext(OpenFile)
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
    {open && openable && openFile && file.status !== 'deleted' && <p className="diff-file-open">
      <button className="link-button" onClick={() => openFile(file.path)} type="button">Open {name} in Files</button></p>}
    {open && (file.binary ? <p className="muted diff-file-note">Binary file changed; no text diff.</p>
      : file.diff.lines.length === 0 ? <p className="muted diff-file-note">{file.status === 'renamed' ? 'Renamed without content changes.' : 'No content changes.'}</p>
        : <FileDiffView diff={file.diff} />)}
  </details>
}

function LazyPatchFile({ conversationId, against, path }: { conversationId: string; against: 'base' | 'head'; path: string }) {
  const [state, setState] = useState<Loadable<PatchFile | null> | null>(null)
  const readFailure = useReadFailure()
  const focusAfterRead = useFocusAfter(state?.status === 'loading')
  useEffect(() => {
    if (state?.status !== 'loading') return
    const controller = new AbortController()
    api<unknown>(codingPaths.diff(conversationId, against, { path }), { signal: controller.signal })
      .then(value => { const diff = decodeCodingDiff(value); setState({ status: 'loaded', value: parseGitPatch(diff.diff, diff.truncated).files[0] ?? null }) })
      .catch(failure => { if (!controller.signal.aborted) setState({ status: 'failed', error: readFailure(failure, 'The diff could not be read.') }) })
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [against, conversationId, path, state?.status])
  if (state?.status === 'loaded' && state.value) return <PatchFileRow file={state.value} openable />
  return <div className="diff-file-static">
    <code>{path}</code>
    {(state === null || state.status === 'failed') && <button className="secondary-button" onClick={event => {
      const item = event.currentTarget.closest('li')
      focusAfterRead(() => item?.querySelector<HTMLElement>('summary, button'))
      setState({ status: 'loading' })
    }} type="button">{state === null ? 'Load diff' : 'Retry diff'}</button>}
    {state?.status === 'loading' && <small role="status">Loading…</small>}
    {state?.status === 'failed' && <small className="field-error" role="alert">{state.error}</small>}
    {state?.status === 'loaded' && <small>No changes.</small>}
  </div>
}

// Checkpoints --------------------------------------------------------------------------------

function CheckpointsPane({ conversationId, refreshKey, activeRunId, violations, diagnostics, pendingRewind, rewindAction, rewind, redo,
  branchAt, fork, pullRequestOpen, storage, treeWait, saveMilestone, milestoneAction, mode, archived, terminals, milestoneName, setMilestoneName
}: CodingInspectorProps & { milestoneName: string; setMilestoneName: (name: string) => void }) {
  // Checkpoint rows are database records and stay listed; restoring, forking and diffs need the share
  // (and wait while its state is not yet known).
  const offline = storage?.state === 'offline'
  const blocked = treeWait !== null
  const [loaded, setLoaded] = useState<{ items: CodingCheckpoint[]; more: boolean } | null>(null)
  const items = loaded?.items ?? null
  const more = loaded?.more ?? false
  const [status, setStatus] = useState<{ loading: boolean; error: string | null }>({ loading: true, error: null })
  const [attempt, setAttempt] = useState(0)
  const [olderRead, setOlderRead] = useState<number | null>(null)
  const [olderError, setOlderError] = useState<string | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  const [confirm, setConfirm] = useState<{ checkpoint: CodingCheckpoint; scope: RewindScope } | null>(null)

  useEffect(() => {
    const controller = new AbortController()
    setStatus(current => ({ ...current, loading: true }))
    api<unknown>(codingPaths.checkpoints(conversationId), { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return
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
    setOlderError(null)
    const controller = new AbortController()
    api<unknown>(codingPaths.checkpoints(conversationId, olderRead), { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return
        const page = decodeCheckpointPage(value)
        setLoaded(current => ({ items: [...(current?.items ?? []).filter(item => item.sequence >= olderRead), ...page.checkpoints], more: page.more }))
        setOlderRead(null)
      })
      .catch(failure => {
        if (controller.signal.aborted) return
        setOlderError(failureText(failure, 'Earlier checkpoints could not be read.'))
        setOlderRead(null)
      })
    return () => controller.abort()
  }, [conversationId, olderRead])

  const groups = useMemo(() => groupCheckpoints(items ?? []), [items])
  const runActive = activeRunId !== null
  const history = historyDiagnostics(diagnostics)
  const terminalHint = terminals.length > 0 ? 'Close open terminals in Inspector → Terminal to rewind, redo or save a milestone.' : null
  const rewindBlocked = runActive || blocked || terminalHint !== null
  const focusAfterOlder = useFocusAfter(olderRead !== null)
  const loadOlder = () => { focusAfterOlder(); setOlderRead(items?.at(-1)?.sequence ?? null) }
  return <div className="coding-pane-content">
    {pendingRewind && <div className="coding-notice info" role="status">
      <p>{rewindSummary(pendingRewind)}</p>
      {pendingRewind.redoable && <div className="coding-notice-actions">
        <button className="secondary-button" disabled={rewindAction?.busy || rewindBlocked} onClick={redo} type="button"><Icon name="redo" />Redo</button>
      </div>}
    </div>}
    {rewindAction?.error && rewindAction.kind === 'redo' && <p className="coding-notice danger compact" role="alert">{rewindAction.error}</p>}
    {(violations.length > 0 || history.length > 0) && <CodingIssues diagnostics={history} gitError={null} violations={violations} />}
    {!archived && <MilestoneForm action={milestoneAction} label={milestoneName} setLabel={setMilestoneName} save={saveMilestone}
      reason={terminalHint ?? milestoneDisabledReason({ runActive, plan: mode === 'plan', offline })} />}
    {archived && terminalHint && <p className="muted pane-status">{terminalHint}</p>}
    {runActive && <p className="muted pane-status">Rewinds are available once the current turn finishes.</p>}
    {offline && <p className="muted pane-status">Rewinds, branches and checkpoint diffs are available again when the share answers.</p>}
    {status.error && <PaneError message={status.error} retry={() => { setStatus({ loading: true, error: null }); setAttempt(value => value + 1) }} />}
    {items === null && status.loading && <p className="muted pane-status" role="status">Loading checkpoints…</p>}
    {items?.length === 0 && <p className="muted pane-status">No checkpoints yet. Harness records one after every tool step that changes files,
      and commits each finished turn.</p>}
    <ol className="checkpoint-timeline">
      {groups.map(group => <CheckpointGroupView group={group} key={group.key} activeRunId={activeRunId} conversationId={conversationId}
        blocked={blocked} rewindBlocked={rewindBlocked} selected={selected} select={id => setSelected(current => current === id ? null : id)}
        request={(checkpoint, scope) => setConfirm({ checkpoint, scope })} branchAt={branchAt} fork={fork} />)}
    </ol>
    {more && (olderError ? <PaneError message={olderError} retry={loadOlder} />
      : <button className="secondary-button load-earlier" disabled={olderRead !== null} onClick={loadOlder} type="button">
        {olderRead !== null ? 'Loading…' : 'Load earlier checkpoints'}</button>)}
    {confirm && <RewindDialog action={rewindAction} checkpoint={confirm.checkpoint} close={() => setConfirm(null)}
      blocked={rewindBlocked ? terminalHint ?? (runActive ? 'Wait for the current turn to finish.' : 'Wait for project storage to be available.') : null}
      pullRequestOpen={pullRequestOpen} rewind={rewind} scope={confirm.scope} />}
  </div>
}

/**
 * The user's milestone: a name and Save (Enter submits). While it cannot be saved the control is disabled and the reason
 * replaces the hint, as text, so it is read without hovering.
 */
function MilestoneForm({ reason, action, label, setLabel, save }: {
  label: string
  setLabel: (name: string) => void
  reason: string | null
  action: MilestoneAction | null
  save: (label: string) => Promise<boolean>
}) {
  const inputId = useId()
  const hintId = useId()
  const busy = action?.busy === true
  const name = label.trim()
  return <form className="milestone-form" onSubmit={event => {
    event.preventDefault()
    if (name === '' || busy || reason !== null) return
    void keepingFocus(save)(name).then(saved => { if (saved) setLabel('') })
  }}>
    <label htmlFor={inputId}>Milestone name</label>
    <div className="milestone-form-row">
      <input aria-describedby={hintId} autoComplete="off" disabled={reason !== null || busy} id={inputId} maxLength={MAX_CHECKPOINT_LABEL_LENGTH}
        onChange={event => setLabel(event.target.value)} placeholder="For example: parser passes its tests" type="text" value={label} />
      <button className="secondary-button" disabled={reason !== null || busy || name === ''} type="submit">{busy ? 'Saving…' : 'Save milestone'}</button>
    </div>
    <p className="muted milestone-form-hint" id={hintId}>{reason
      ?? 'Commits the changes no turn has committed yet to this branch under that name, as a checkpoint you can return to.'}</p>
    {action?.note && <p className="coding-notice compact" role="status">{action.note}</p>}
    {action?.error && <p className="coding-notice danger compact" role="alert">{action.error}</p>}
  </form>
}

/** Diagnostics about this branch's history; storage and maintenance ones belong to the project (coding bar, settings). */
const historyDiagnostics = (diagnostics: readonly CodingDiagnostic[]) =>
  diagnostics.filter(item => item.kind !== 'storage_warning' && item.kind !== 'maintenance_failed')

const kindTone: Record<CodingCheckpoint['kind'], string> = { base: 'info', snapshot: 'step', turn: 'turn', milestone: 'milestone', sync: 'sync' }

function CheckpointGroupView({ group, activeRunId, conversationId, rewindBlocked, blocked, selected, select, request, branchAt, fork }: {
  group: CheckpointGroup
  activeRunId: string | null
  conversationId: string
  rewindBlocked: boolean
  blocked: boolean
  selected: string | null
  select: (id: string) => void
  request: (checkpoint: CodingCheckpoint, scope: RewindScope) => void
  branchAt: BranchAt | null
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
      <CheckpointItem checkpoint={lone} conversationId={conversationId} branchAt={branchAt} fork={fork} group={group} key={lone.id} blocked={blocked}
        open={selected === lone.id} request={request} rewindBlocked={rewindBlocked} title={title} toggle={() => select(lone.id)} />
    </ol>
  </li>
  return <li className="checkpoint-group" data-kind={group.turn ? 'turn' : group.items[0]!.kind}>
    <div className="checkpoint-group-header">
      <span aria-hidden="true" className={`checkpoint-dot ${kindTone[group.turn?.kind ?? group.items[0]!.kind]}`} />
      <div>
        <strong>{title}</strong>
        <small><time dateTime={time}>{formatDateTime(time)}</time>
          {summary ? <> · {changeSummary(summary)}</> : <> · {group.items.length} {group.items.length === 1 ? 'step' : 'steps'}</>}</small>
      </div>
    </div>
    <ol className="checkpoint-items">
      {group.items.map(checkpoint => <CheckpointItem checkpoint={checkpoint} conversationId={conversationId} group={group}
        branchAt={group.runId !== null && group.runId === activeRunId ? null : branchAt} fork={fork}
        key={checkpoint.id} blocked={blocked} open={selected === checkpoint.id} request={request} rewindBlocked={rewindBlocked}
        toggle={() => select(checkpoint.id)} />)}
    </ol>
  </li>
}

function CheckpointItem({ checkpoint, group, conversationId, open, toggle, rewindBlocked, blocked, request, branchAt, fork, title }: {
  checkpoint: CodingCheckpoint
  blocked: boolean
  group: CheckpointGroup
  /** A lone entry's heading replaces the in-group label. */
  title?: string
  conversationId: string
  open: boolean
  toggle: () => void
  rewindBlocked: boolean
  request: (checkpoint: CodingCheckpoint, scope: RewindScope) => void
  /** Null for a subagent's checkpoints and those of the turn that still runs. */
  branchAt: BranchAt | null
  fork: (checkpoint: CodingCheckpoint) => void
}) {
  const [branching, setBranching] = useState(false)
  const [branchError, setBranchError] = useState<string | null>(null)
  const branch = async () => {
    if (branching || !branchAt) return
    setBranching(true)
    setBranchError(null)
    try { setBranchError(await branchAt(checkpoint)) } finally { setBranching(false) }
  }
  const detailsId = useId()
  const label = title ?? checkpointLabel(checkpoint, group)
  const filesOnly = conversationRewindUnavailable(checkpoint)
  return <li className="checkpoint-item" data-open={open || undefined}>
    <button aria-controls={open ? detailsId : undefined} aria-expanded={open} className={`checkpoint-row${title ? ' lone' : ''}`} onClick={toggle} type="button">
      <span aria-hidden="true" className={`checkpoint-dot small ${kindTone[checkpoint.kind]}`} />
      <span className="checkpoint-row-copy">
        <strong>{label} <span className="checkpoint-sequence">#{checkpoint.sequence}</span></strong>
        {/* A lone entry (the branch start, the user's milestone or sync) has no group header to carry its date. */}
        <small><time dateTime={checkpoint.createdAt}>{title ? formatDateTime(checkpoint.createdAt) : formatTime(checkpoint.createdAt)}</time> · {changeSummary(checkpoint)}
          {!checkpoint.available && ' · pruned'}</small>
      </span>
      <Icon className="checkpoint-chevron" name="chevronDown" />
    </button>
    {open && <div className="checkpoint-details" id={detailsId}>
      {checkpoint.omittedFiles.length > 0 && <p className="coding-notice warning compact">Left out (large untracked files): {checkpoint.omittedFiles.join(', ')}</p>}
      <div className="checkpoint-actions">
        {filesOnly === null && <button aria-haspopup="dialog" className="primary-button" disabled={rewindBlocked || !checkpoint.available}
          onClick={() => request(checkpoint, 'files_and_conversation')} type="button"><Icon name="rewind" />Rewind files &amp; conversation</button>}
        <button aria-haspopup="dialog" className="secondary-button" disabled={rewindBlocked || !checkpoint.available} onClick={() => request(checkpoint, 'files')}
          type="button">Rewind files only</button>
        {branchAt && checkpoint.kind !== 'base' && <button aria-disabled={branching || undefined} className="secondary-button" disabled={blocked || !checkpoint.available}
          onClick={() => void branch()} title="Go on from here in a new conversation, with the messages up to this point and these files. This one stays as it is." type="button">
          <Icon name="branch" />{branching ? 'Branching…' : 'Branch'}</button>}
        <button aria-haspopup="dialog" className="ghost-button" disabled={blocked || !checkpoint.available} onClick={() => fork(checkpoint)} type="button"
          title="Start an empty conversation from these files, without the messages">New conversation with these files</button>
      </div>
      {branchError && <p className="coding-notice danger compact" role="alert">{branchError}</p>}
      {!checkpoint.available && <p className="muted">This snapshot was pruned by retention; it can no longer be restored.</p>}
      {filesOnly !== null && <p className="muted">{filesOnly}</p>}
      {checkpoint.kind !== 'base' && checkpoint.available && !blocked && <CheckpointDiff checkpoint={checkpoint} conversationId={conversationId} />}
    </div>}
  </li>
}

function CheckpointDiff({ conversationId, checkpoint }: { conversationId: string; checkpoint: CodingCheckpoint }) {
  const { state: data, retry } = usePaneRead(codingPaths.checkpointDiff(conversationId, checkpoint.id), value => {
    const diff = decodeCheckpointDiff(value, checkpoint.id)
    return { patch: parseGitPatch(diff.diff, diff.truncated), truncated: diff.truncated, base: diff.base }
  }, 'The checkpoint diff could not be read.')
  if (data.status === 'loading') return <p className="muted pane-status" role="status">Loading the diff…</p>
  if (data.status === 'failed') return <PaneError message={data.error} retry={retry} />
  // A turn commit (or milestone) is compared with the branch tip before it, so its diff is the whole
  // turn and matches its stats; a step is compared with the checkpoint before it.
  return <div className="checkpoint-diff">
    <p className="checkpoint-diff-caption">{checkpointDiffCaption(data.value.base, checkpoint.kind)}</p>
    {data.value.patch.files.length === 0 && !data.value.truncated
      ? <p className="muted">No file changes.</p>
      : <PatchFileList patch={data.value.patch} truncated={data.value.truncated} />}
  </div>
}

function RewindDialog({ checkpoint, scope: initialScope, pullRequestOpen, action, rewind, close, blocked }: {
  checkpoint: CodingCheckpoint
  blocked: string | null
  scope: RewindScope
  pullRequestOpen: boolean
  action: { kind: string; busy: boolean; error: string | null } | null
  rewind: (checkpoint: CodingCheckpoint, scope: RewindScope) => Promise<boolean>
  close: () => void
}) {
  const [scope, setScope] = useState(initialScope)
  const busy = action?.kind === 'rewind' && action.busy
  const filesOnly = conversationRewindUnavailable(checkpoint)
  const choice = (value: RewindScope, title: string, text: string) => <label className="choice-card">
    <input checked={scope === value} data-autofocus={scope === value ? true : undefined} disabled={busy} name="rewind-scope"
      onChange={() => setScope(value)} type="radio" />
    <span><strong>{title}</strong><small>{text}</small></span>
  </label>
  return <Dialog busy={busy} description={`${checkpointKindName(checkpoint)} #${checkpoint.sequence} · ${formatDateTime(checkpoint.createdAt)}`}
    onClose={close} size="small" title="Rewind to this checkpoint"
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" disabled={busy || blocked !== null} onClick={() => void rewind(checkpoint, scope).then(done => { if (done) close() })} type="button">
        {busy ? 'Rewinding…' : scope === 'files' ? 'Rewind files' : 'Rewind files & conversation'}</button>
    </>}>
    <fieldset className="choice-group" disabled={busy}>
      <legend>What to rewind</legend>
      {filesOnly === null && choice('files_and_conversation', 'Files and conversation',
        'Restores the files this conversation changed after this point. The later messages stay visible until you send your next message; then they are hidden from the transcript and from the model.')}
      {choice('files', 'Files only',
        'Restores the files and keeps the whole transcript. A note in the transcript tells the agent that the files changed underneath it.')}
    </fieldset>
    {filesOnly !== null && <p className="muted dialog-note">{filesOnly}</p>}
    {blocked && !busy && <p className="error" role="alert">{blocked}</p>}
    <p className="muted dialog-note">Harness saves a safety point. Redo is available until the next turn starts or a sync or milestone moves the branch.
      Only files this conversation changed are restored. Rewinding across a turn commit resets the branch to that commit
      and keeps the previous tip for Redo.
      {pullRequestOpen && ' The open pull request is force-updated (with a lease) the next time the branch is pushed.'}</p>
    {action?.kind === 'rewind' && action.error && <p className="error" role="alert">{action.error}</p>}
  </Dialog>
}

const checkpointKindName = (checkpoint: CodingCheckpoint) => ({ base: 'Branch start', snapshot: 'Tool step', turn: 'Turn commit',
  milestone: 'Milestone', sync: 'Sync' })[checkpoint.kind]

// Files --------------------------------------------------------------------------------------

type FilesAt = 'worktree' | 'branch' | 'base'

const sourceKey = (source: FileSource) => 'worktree' in source ? `worktree:${source.worktree}` : `ref:${source.ref}`

function FilesPane({ projectId, conversationId, branch, base, archived, request }: CodingInspectorProps & { request: FileRequest | null }) {
  // An archived conversation has neither a working tree nor its branch; the base stays browsable.
  const [at, setAt] = useState<FilesAt>(archived ? 'base' : 'worktree')
  // A file asked for from another pane is shown at once (the pane mounts with the request), at its line.
  const asked = archived ? null : request
  const source: FileSource = at === 'worktree' ? { worktree: conversationId } : { ref: at === 'branch' ? branch : base }
  const key = sourceKey(source)
  const [generation, setGeneration] = useState(0)
  const [selected, setSelected] = useState<string | null>(asked?.path ?? null)
  /** The file last viewed: All files puts focus back on it (or on its top folder) in the re-read tree. */
  const [returnTo, setReturnTo] = useState<string | null>(null)
  return <div className="coding-pane-content files-pane">
    <div className="coding-pane-toolbar">
      <SegmentedControl label="Files at" onChange={value => { setAt(value); setSelected(null); setReturnTo(null) }} options={[
        { value: 'worktree', label: 'Working tree', disabled: archived,
          title: archived ? ARCHIVED_WORKTREE_TITLE : 'The files on disk now, including changes not yet committed' },
        { value: 'branch', label: 'This branch', disabled: archived,
          title: archived ? ARCHIVED_WORKTREE_TITLE : `${branch} at its latest turn commit` },
        { value: 'base', label: base, title: `The project's ${base} branch` },
      ]} value={at} />
      <button aria-label="Refresh files" className="icon-button" onClick={() => setGeneration(value => value + 1)} title="Refresh" type="button">
        <Icon name="refresh" /></button>
    </div>
    {archived && <p className="muted pane-status">{ARCHIVED_WORKTREE_TITLE}. {archivedWorktreeDetail('files')}</p>}
    {selected === null
      ? <FileTree branch={branch} focusPath={returnTo} key={`${key}:${generation}`} open={setSelected} projectId={projectId} source={source} />
      : <FileViewer back={() => { setReturnTo(selected); setSelected(null) }} key={`${key}:${generation}:${selected}`}
        line={at === 'worktree' && asked?.path === selected ? asked.line : null} path={selected} projectId={projectId} source={source} />}
  </div>
}

const useListing = (projectId: string, source: FileSource, path: string, enabled: boolean) =>
  usePaneRead(enabled ? codingPaths.files(projectId, path, source) : null, value => decodeFileListing(value, path, source),
    'The folder could not be read.')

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
    {listing.omitted > 0 && <li className="muted file-tree-note">{listing.omitted === 1 ? '1 entry is' : `${listing.omitted.toLocaleString()} entries are`} not
      shown: {listing.omitted === 1 ? 'its name is' : 'their names are'} not valid UTF-8.</li>}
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

function FileViewer({ projectId, source, path, line, back }: {
  projectId: string; source: FileSource; path: string
  /** A 1-based line to bring into view and mark (a problem's position), or null. */
  line: number | null
  back: () => void
}) {
  const { state, retry } = usePaneRead(codingPaths.file(projectId, path, source), value => decodeFileContent(value, path, source),
    'The file could not be read.')
  const backButton = useRef<HTMLButtonElement>(null)
  useEffect(() => { backButton.current?.focus() }, [])
  const lines = useMemo(() => {
    if (state.status !== 'loaded' || state.value.content === null) return null
    const rows = state.value.content.split('\n')
    if (rows.at(-1) === '') rows.pop()
    return rows
  }, [state])
  const target = useRef<HTMLSpanElement>(null)
  const shownLines = lines?.length ?? 0
  useEffect(() => { if (shownLines > 0) target.current?.scrollIntoView({ block: 'center', inline: 'nearest' }) }, [shownLines])
  const { directory, name } = splitPath(path)
  return <div className="file-viewer">
    <div className="file-viewer-header">
      <button className="ghost-button" onClick={back} ref={backButton} type="button"><Icon name="back" /><span>All files</span></button>
      <p className="file-viewer-path" title={path}><span className="diff-file-directory">{directory}</span><strong>{name}</strong></p>
      {state.status === 'loaded' && <small>{compactByteCount(state.value.size)}{lines ? ` · ${lines.length} lines` : ''}
        {lines && line !== null && line >= 1 ? line <= lines.length ? ` · at line ${line}` : ` · line ${line} is not in what is shown` : ''}</small>}
    </div>
    {state.status === 'loading' && <p className="muted pane-status" role="status">Reading the file…</p>}
    {state.status === 'failed' && <PaneError message={state.error} retry={retry} />}
    {state.status === 'loaded' && (lines === null
      ? <p className="muted pane-status">This is a binary file; it is not shown.</p>
      : <>
        <KeyboardScrollable as="pre" className="file-viewer-content" contentKey={lines.length} label={`Contents of ${name}`}>
          <code>{lines.map((text, index) => index + 1 === line
            ? <span aria-current="location" className="file-line target" key={index} ref={target}>{text}{'\n'}</span>
            : <span className="file-line" key={index}>{text}{'\n'}</span>)}</code>
        </KeyboardScrollable>
        {state.value.truncated && <p className="muted pane-status">Only the first 256 KiB of this file are shown.</p>}
      </>)}
  </div>
}

// Problems -----------------------------------------------------------------------------------

/** Problems per page (the server's default page size); Load more reads the next one. */
const PROBLEMS_PAGE = 200
/** While an analysis is queued or running, the shown pane reads again at most this often (and not while the page is hidden). */
const PROBLEMS_POLL_MS = 3_000

const problemFilters: readonly { value: ProblemsFilter; label: string; title: string }[] = [
  { value: 'all', label: 'All', title: 'Errors, warnings, information and hints' },
  { value: 'warning', label: 'Errors & warnings', title: 'Errors and warnings only' },
  { value: 'error', label: 'Errors', title: 'Errors only' },
]

/** A re-read of the analysis already shown keeps the further pages loaded for it; another analysis replaces them. */
const sameAnalysis = (shown: ProjectProblems, read: ProjectProblems) =>
  shown.analysis !== null && read.analysis !== null && shown.analysis.revision === read.analysis.revision

const activityText: Record<Exclude<ProblemsActivity, 'idle'>, string> = { queued: 'Analysis queued…', running: 'Analysis running…' }

/**
 * The cached project-wide diagnostics of the conversation's worktree (docs/language-packs.md#project-wide-diagnostics):
 * freshness, totals, every check's state and the problems grouped by file. It reads when shown, when the
 * snapshot records another analysis, and every {@link PROBLEMS_POLL_MS} only while the server reports one queued or
 * running. Re-run only queues an analysis; the results arrive through those reads.
 */
function ProblemsPane({ conversationId, problemsRevision }: CodingInspectorProps) {
  const [severity, setSeverity] = useState<ProblemsFilter>('all')
  const [attempt, setAttempt] = useState(0)
  const [data, setData] = useState<Loadable<ProjectProblems>>({ status: 'loading' })
  /** The further page being read (by the cursor it continues), or its failure. */
  const [more, setMore] = useState<{ cursor: string; error: string | null } | null>(null)
  /** Set when a further page was refused because the results changed: the list restarted from its first page. */
  const [restarted, setRestarted] = useState(false)
  const [rerun, setRerun] = useState<{ busy: boolean; error: string | null; notQueued: boolean }>({ busy: false, error: null, notQueued: false })
  const readFailure = useReadFailure()
  const loaded = data.status === 'loaded' ? data.value : null
  const active = loaded?.activity === 'queued' || loaded?.activity === 'running'
  const shownRevision = loaded?.analysis?.revision ?? null
  const restart = () => { setData({ status: 'loading' }); setAttempt(value => value + 1) }
  const focusAfterMore = useFocusAfter(more !== null && more.error === null)
  const readMore = (cursor: string) => { focusAfterMore(); setRestarted(false); setMore({ cursor, error: null }) }

  const readFirstPage = (signal: AbortSignal) =>
    api<unknown>(codingPaths.projectDiagnostics(conversationId, { severity, limit: PROBLEMS_PAGE }), { signal })
      .then(value => {
        const page = decodeProjectProblems(value, PROBLEMS_PAGE)
        if (signal.aborted) return
        setData(current => current.status === 'loaded' && sameAnalysis(current.value, page)
          ? { status: 'loaded', value: { ...page, files: current.value.files, nextCursor: current.value.nextCursor } }
          : { status: 'loaded', value: page })
      })
      .catch(failure => { if (!signal.aborted) setData({ status: 'failed', error: readFailure(failure, 'Problems could not be read.') }) })

  useEffect(() => {
    const controller = new AbortController()
    void readFirstPage(controller.signal)
    return () => controller.abort()
    // The filter, explicit refreshes and each newly recorded analysis read the first page again.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt, conversationId, problemsRevision, severity])

  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    let first = true
    // The read that reported the activity has just settled, so the first poll waits one interval.
    pollWhileVisible(async () => { if (first) { first = false; return } await readFirstPage(controller.signal) },
      () => PROBLEMS_POLL_MS, controller.signal)
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, conversationId, severity])

  // Another analysis (or filter) replaces the list: a further page of the previous one is abandoned.
  useEffect(() => { setMore(null) }, [shownRevision, severity])

  useEffect(() => {
    if (more === null || more.error !== null) return
    const controller = new AbortController()
    const { cursor } = more
    api<unknown>(codingPaths.projectDiagnostics(conversationId, { severity, limit: PROBLEMS_PAGE, cursor }), { signal: controller.signal })
      .then(value => {
        const page = decodeProjectProblems(value, PROBLEMS_PAGE)
        setData(current => current.status === 'loaded' && current.value.nextCursor === cursor && sameAnalysis(current.value, page)
          ? { status: 'loaded', value: { ...current.value, files: appendProblemPage(current.value.files, page.files), nextCursor: page.nextCursor } }
          : current)
        setMore(null)
      })
      .catch(failure => {
        if (controller.signal.aborted) return
        // The cursor belongs to an analysis that was replaced since: start again from the first page.
        if (failure instanceof ApiError && failure.status === 400) { setMore(null); setRestarted(true); restart(); return }
        setMore({ cursor, error: readFailure(failure, 'More problems could not be read.') })
      })
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [conversationId, more, severity])

  const analyze = () => {
    setRerun({ busy: true, error: null, notQueued: false })
    api<unknown>(codingPaths.projectDiagnosticsAnalyze(conversationId), { method: 'POST' })
      .then(value => {
        const activity = decodeProblemsAnalyze(value)
        setRerun({ busy: false, error: null, notQueued: activity === 'idle' })
        setData(current => current.status === 'loaded' ? { status: 'loaded', value: { ...current.value, activity } } : current)
      })
      .catch(failure => {
        setRerun({ busy: false, error: readFailure(failure, 'The analysis could not be requested.'), notQueued: false })
        // The project's packs changed since the pane read them: show what applies now.
        if (failure instanceof ApiError && failure.code === 'no_language_pack') setAttempt(value => value + 1)
      })
  }

  const analysis = loaded?.analysis ?? null
  return <div className="coding-pane-content problems-pane">
    <div className="coding-pane-toolbar">
      {analysis && <SegmentedControl label="Show" onChange={value => { setSeverity(value); setRestarted(false); setData({ status: 'loading' }) }}
        options={problemFilters} value={severity} />}
      {loaded?.applies && <button className="secondary-button problems-rerun" disabled={rerun.busy || active} onClick={analyze}
        title="Analyse the whole project now" type="button"><Icon name="refresh" />{rerun.busy ? 'Requesting…' : 'Re-run'}</button>}
      <span className="problems-activity" role="status">{loaded && active ? activityText[loaded.activity as Exclude<ProblemsActivity, 'idle'>] : ''}</span>
      <button aria-label="Refresh problems" className="icon-button" onClick={() => setAttempt(value => value + 1)} title="Refresh" type="button">
        <Icon name="refresh" /></button>
    </div>
    {rerun.notQueued && <p className="coding-notice warning compact" role="status">The analysis could not be queued: the server’s analysis
      queue is full. Try again in a moment.</p>}
    {rerun.error && <p className="coding-notice danger compact" role="alert">{rerun.error}</p>}
    {data.status === 'loading' && <p className="muted pane-status" role="status">Reading problems…</p>}
    {data.status === 'failed' && <PaneError message={data.error} retry={restart} />}
    {loaded && !loaded.applies && <p className="muted pane-status">No installed language pack applies to this project, so it is not analysed.
      An Administrator installs them in Settings → Language packs; also check the language packs chosen in this project’s settings (General).</p>}
    {loaded?.applies && analysis === null && <p className="muted pane-status">Not analysed yet — analysis runs after a turn changes files;
      Re-run starts one now.</p>}
    {loaded && analysis && <>
      <ProblemsSummary analysis={analysis} checks={loaded.checks} />
      {loaded.checks.length > 0 && <ProblemChecks checks={loaded.checks} />}
      {restarted && <p className="coding-notice info compact">The results changed while more were loading; the list starts again from the first page.</p>}
      {loaded.files.length === 0
        ? <p className="muted pane-status">{problemTotal(analysis.totals) === 0 ? 'No problems found.' : 'No problems at this severity.'}</p>
        : <ProblemFiles files={loaded.files} />}
      {loaded.nextCursor !== null && <>
        {more?.error && <PaneError message={more.error} retry={() => readMore(more.cursor)} />}
        {!more?.error && <button className="secondary-button load-earlier" disabled={more !== null}
          onClick={() => readMore(loaded.nextCursor!)} type="button">{more ? 'Loading…' : 'Load more problems'}</button>}
      </>}
    </>}
  </div>
}

function ProblemsSummary({ analysis, checks }: { analysis: NonNullable<ProjectProblems['analysis']>; checks: readonly ProblemCheck[] }) {
  const freshness = problemsFreshness(analysis, checks)
  const totals = problemTotalsText(analysis.totals)
  return <div className="problems-summary">
    <p className="problems-freshness">
      <span>Analysed <code title={analysis.commit}>{analysis.commit.slice(0, 10)}</code>
        {analysis.uncommittedChanges && ' with uncommitted changes'}{' '}
        <time dateTime={analysis.analyzedAt} title={formatDateTime(analysis.analyzedAt)}>{relativeAge(analysis.analyzedAt, Date.now())}</time>
        <small> ({formatDateTime(analysis.analyzedAt)})</small></span>
      <span className={`tone-badge tone-${freshness.tone}`}>{freshness.text}</span>
    </p>
    <p className="diff-summary">{totals === '' ? <strong>No problems</strong>
      : <><strong>{totals}</strong><span>in {analysis.files.toLocaleString('en-US')} {analysis.files === 1 ? 'file' : 'files'}</span></>}</p>
  </div>
}

function ProblemChecks({ checks }: { checks: readonly ProblemCheck[] }) {
  const attention = checks.filter(check => check.status !== 'ok' || !check.current).length
  // Opened at first when some check needs a look; the user's choice stands after that.
  const [open, setOpen] = useState(attention > 0)
  return <details className="problems-checks" onToggle={event => setOpen(event.currentTarget.open)} open={open}>
    <summary>{checks.length} {checks.length === 1 ? 'check' : 'checks'}{attention > 0 ? ` · ${attention} need${attention === 1 ? 's' : ''} attention` : ' · all OK'}</summary>
    <ul aria-label="Checks">
      {checks.map(check => {
        const status = problemCheckStatusLabel[check.status]
        const notes = problemCheckNotes(check)
        return <li className="problem-check" key={`${check.pack}/${check.check}`}>
          <span className="problem-check-name">{problemCheckName(check)}</span>
          <span className={`tone-badge tone-${status.tone}`}>{status.label}</span>
          {notes.length > 0 && <small className="problem-check-notes">{notes.join(' · ')}</small>}
          {check.status !== 'ok' && check.message && <p className="problem-check-message">{check.message}</p>}
        </li>
      })}
    </ul>
  </details>
}

function ProblemFiles({ files }: { files: readonly ProblemFile[] }) {
  const openFile = useContext(OpenFile)
  return <ul aria-label="Problems by file" className="problem-files">
    {files.map(file => {
      const { directory, name } = splitPath(file.path)
      return <li key={file.path}>
        <p className="problem-file-path" title={file.path}>
          <Icon name="file" />{openFile
            ? <button aria-label={`Open ${file.path} in Files`} className="diff-file-path problem-open" onClick={() => openFile(file.path)} type="button">
              {directory && <span className="diff-file-directory">{directory}</span>}<span className="diff-file-name">{name}</span></button>
            : <span className="diff-file-path">{directory && <span className="diff-file-directory">{directory}</span>}
              <span className="diff-file-name">{name}</span></span>}
          <span className="coding-tab-count">{file.problems.length}</span>
        </p>
        <ul aria-label={`Problems in ${file.path}`} className="problem-list">
          {file.problems.map(problem => {
            const position = problemPosition(problem.line, problem.column)
            const severity = problemSeverityLabel[problem.severity]
            const label = [problem.source, problem.code].filter(Boolean).join(' ')
            return <li className="problem-row" data-severity={problem.severity} key={problem.id}>
              <span className={`tone-badge tone-${severity.tone} problem-severity`}>{severity.badge}</span>
              <span className="problem-position">{position === null ? <><span aria-hidden="true">—</span><span className="visually-hidden">No position</span></>
                : openFile ? <button aria-label={`${position}, open ${file.path} at line ${problem.line}`} className="problem-open"
                  onClick={() => openFile(file.path, problem.line)} title="Open in Files at this line" type="button">{position}</button> : position}</span>
              <span className="problem-message">{problem.message}</span>
              <small className="problem-meta">{label && <>{label} · </>}{problemCheckName(problem)}</small>
            </li>
          })}
        </ul>
      </li>
    })}
  </ul>
}
