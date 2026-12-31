import { memo, useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { ApiError, api, failureText } from './appApi.ts'
import {
  codingPaths, decodeFileContent, type CodingDiagnostic, type CodingMode, type CodingProject, type CodingSnapshot, type CodingState,
  type FileContent, type InvariantViolation, type PullRequest, type UpstreamView,
} from './codingApi.ts'
import {
  ARCHIVED_WORKTREE_TITLE, aheadBehindLabel, syncRequestText, archivedWorktreeDetail, checksPresentation, modeSwitchBusyText, preparesFiles, pullRequestPresentation,
  SYNC_CONFLICTS_SHOWN, syncDisabledReason, syncOutcomeText, type ModeSwitch, type ProjectStorageView, type SyncOutcome,
} from './codingModel.ts'
import { STORAGE_RECOVERY_POLL_MS, type Loadable } from './codingHooks.ts'
import { Dialog, SegmentedControl } from './AppPrimitives.tsx'
import { AheadBehind } from './ProjectSection.tsx'
import { KeyboardScrollable, MessageBody } from './messageBody.ts'
import { Icon } from './icons.tsx'
import { formatDateTime, formatTime } from './dateTime.ts'
import { catchDroppedFocus, useFocusAfter } from './focusRestore.ts'

export type ProjectSettingsTab = 'general' | 'github' | 'storage' | 'project'

type CodingBarProps = {
  snapshot: CodingSnapshot
  mode: { mode: CodingMode; revision: number }
  modeSwitch: ModeSwitch
  setMode: (target: CodingMode, cancelRunning?: boolean) => void
  dismissModeSwitch: () => void
  state: CodingState | null
  /** The git view (GET .../coding) could not be read; `state` is then the last one read, if any. */
  stateError: string | null
  retryState: () => void
  project: CodingProject | null
  upstream: Loadable<UpstreamView> | undefined
  pullRequest: PullRequest | null
  pullRequestError: string | null
  pullRequestAction: { busy: boolean; error: string | null } | null
  openPullRequest: () => Promise<boolean>
  dismissPullRequestError: () => void
  /** A turn is queued or running: the server refuses mode changes then. */
  runActive: boolean
  openSettings: (tab: ProjectSettingsTab) => void
  /** The project's share (null on the workspace disk); offline disables what would be refused. */
  storage: ProjectStorageView | null
  /** Check now: re-probes the share. */
  checkStorage: () => void
  /** Puts a request to the agent into the message box (kept after any text already there) and focuses it. */
  prepareMessage: (text: string) => void
  /** Rebases the branch onto its base on the server (POST .../coding/sync); its outcome arrives as `syncOutcome`. */
  sync: () => Promise<void>
  syncOutcome: SyncOutcome | null
  dismissSync: () => void
}

const MODE_BUSY = 'Plan and Build switch after the current turn finishes.'

/**
 * Coding conversation controls under the chat header: the branch (with ahead/behind against the
 * base), the Plan/Build toggle, the plan file, open issues and the pull-request control. There
 * is deliberately no merge action: merging happens on GitHub (GAP-REPORT §4.3).
 */
export const CodingBar = memo(function CodingBar({
  snapshot, mode, modeSwitch, setMode, dismissModeSwitch, state, stateError, retryState, project, upstream, pullRequest, pullRequestError, pullRequestAction,
  openPullRequest, dismissPullRequestError, runActive, openSettings, storage, checkStorage, prepareMessage, sync, syncOutcome, dismissSync,
}: CodingBarProps) {
  const offline = storage?.state === 'offline'
  const [syncOpen, setSyncOpen] = useState(false)
  const syncBusy = syncOutcome?.status === 'busy'
  const syncBlocked = syncDisabledReason({ runActive, plan: mode.mode === 'plan', offline }, snapshot.base)
    ?? (snapshot.terminals.length ? 'Close the open terminals in Inspector → Terminal before syncing.' : null)
  const [issuesOpen, setIssuesOpen] = useState(false)
  const [planOpen, setPlanOpen] = useState(false)
  const issuesId = useId()
  const syncHintId = useId()
  const git = state?.git ?? null
  const violations = git?.invariantViolations ?? []
  // While the share is offline the git view's error is that refusal, which the offline notice explains.
  const gitError = offline ? null : state?.gitError ?? null
  const readError = offline ? null : stateError
  const issueCount = violations.length + snapshot.diagnostics.length + (gitError ? 1 : 0) + (readError ? 1 : 0)
  // A disabled button's title reaches neither a touch screen nor the keyboard: in Plan mode, which lasts (a running turn
  // ends by itself and has its own line below; an offline share its notice), the reason is also a line of the bar.
  const syncShown = Boolean(git && git.behind > 0 && snapshot.worktreeState !== 'removed')
  const syncHint = syncShown && !offline && !runActive ? syncBlocked : null
  const pending = modeSwitch.status === 'pending'
  const modeLabel = mode.mode === 'plan' ? 'Plan' : 'Build'
  const focusAfterSwitch = useFocusAfter(pending)
  return (
    <section aria-label="Coding controls" className="coding-bar" data-mode={mode.mode} onClick={catchDroppedFocus}>
      <div className="coding-bar-main">
        <span className="branch-chip" title={`Branch ${snapshot.branch}, based on ${snapshot.base}`}>
          <Icon name="branch" />
          <code>{snapshot.branch}</code>
          {snapshot.worktreeState === 'removed' && <span className="tone-badge tone-neutral" title={ARCHIVED_WORKTREE_TITLE}>Archived</span>}
          {git && <AheadBehind ahead={git.ahead} base={snapshot.base} behind={git.behind} />}
        </span>
        <SegmentedControl
          className="mode-toggle"
          disabled={pending || runActive}
          label={`Mode: ${modeLabel}`}
          onChange={target => { focusAfterSwitch(); setMode(target) }}
          options={[
            { value: 'plan', label: <><Icon name="book" />Plan</>, title: runActive ? MODE_BUSY : 'Read-only: the agent plans and may write only its plan file' },
            { value: 'build', label: <><Icon name="code" />Build</>, title: runActive ? MODE_BUSY : 'The agent can change files and run commands with write access' },
          ]}
          value={mode.mode}
        />
        {runActive && <p className="coding-bar-hint coding-bar-busy">{MODE_BUSY}</p>}
        {/* The server rebases an idle, clean branch itself; conflicts change nothing and are handed to the agent (git_sync resolves them in a turn). */}
        {git && syncShown && <button aria-haspopup="dialog" className="ghost-button sync-request"
          aria-describedby={syncHint ? syncHintId : undefined}
          disabled={syncBlocked !== null || syncBusy} onClick={() => setSyncOpen(true)} type="button"
          title={syncBlocked ?? `Sync with ${snapshot.base}: rebases this conversation's commits onto its latest state.`}>
          <Icon name="refresh" /><span className="coding-bar-label">{syncBusy ? 'Syncing…' : `Sync with ${snapshot.base}`}</span>
        </button>}
        <button className="ghost-button" disabled={offline} onClick={() => setPlanOpen(true)} type="button" aria-haspopup="dialog"
          title={offline ? 'The plan file is on the share, which is offline.' : 'Plan file'}>
          <Icon name="file" /><span className="coding-bar-label">Plan file</span>
        </button>
        <div className="coding-bar-actions">
          {issueCount > 0 && <button aria-controls={issuesOpen ? issuesId : undefined} aria-expanded={issuesOpen} className="issue-chip"
            onClick={() => setIssuesOpen(open => !open)} type="button">
            <Icon name="warning" /><span>{issueCount}<span className="issue-word"> {issueCount === 1 ? 'issue' : 'issues'}</span></span>
          </button>}
          <PullRequestControl action={pullRequestAction} dismissError={dismissPullRequestError} error={pullRequestError}
            offline={offline} openPullRequest={openPullRequest} openSettings={() => openSettings('github')} pullRequest={pullRequest}
            snapshot={snapshot} upstream={upstream} />
          {project && <button aria-haspopup="dialog" aria-label={`Settings for ${project.name}`} className="icon-button"
            onClick={() => openSettings('general')} title="Project settings" type="button"><Icon name="sliders" /></button>}
        </div>
      </div>
      {syncHint && <p className="coding-bar-hint" id={syncHintId}>{syncHint}</p>}
      {preparesFiles(snapshot) && <p className="coding-bar-hint" role="status">Preparing the files… You can write your message already.</p>}
      {snapshot.worktreeState === 'pending' && snapshot.worktreeError !== null && !offline && <p className="coding-notice warning compact" role="status">
        The files are not ready: {snapshot.worktreeError} Harness tries again before the next turn.</p>}
      {offline && <StorageOfflineNotice check={checkStorage} storage={storage} />}
      <StorageAnnouncement storage={storage} />
      {issuesOpen && issueCount > 0 && <div className="coding-issues" id={issuesId}>
        <CodingIssues diagnostics={snapshot.diagnostics} gitError={gitError} readError={readError} retryRead={retryState}
          violations={violations} />
      </div>}
      {syncOutcome && syncOutcome.status !== 'busy' && <SyncNotice base={snapshot.base} dismiss={dismissSync} outcome={syncOutcome}
        askAgent={() => { prepareMessage(syncRequestText(snapshot.base)); dismissSync() }} />}
      {syncBusy && <p className="visually-hidden" role="status">Syncing with {snapshot.base}…</p>}
      {syncOpen && <Dialog busy={syncBusy} onClose={() => setSyncOpen(false)} size="small" title={`Sync with ${snapshot.base}`}
        description={<>Branch <code>{snapshot.branch}</code>, {git ? aheadBehindLabel(git.ahead, git.behind, snapshot.base) : `based on ${snapshot.base}`}.</>}
        footer={<>
          <button className="secondary-button" disabled={syncBusy} onClick={() => setSyncOpen(false)} type="button">Cancel</button>
          <button className="primary-button" data-autofocus disabled={syncBusy || syncBlocked !== null} onClick={() => void sync().then(() => setSyncOpen(false))} type="button">
            {syncBusy ? 'Syncing…' : 'Sync'}</button>
        </>}>
        {syncBlocked && !syncBusy && <p className="error" role="alert">{syncBlocked}</p>}
        <p>This rebases this conversation’s commits onto the latest <code>{snapshot.base}</code>, so the branch contains everything
          that was added there since it started. A checkpoint records the result.</p>
        <p>If a change here conflicts with <code>{snapshot.base}</code>, nothing is changed: you can then ask the agent to sync and
          resolve the conflicts in a turn.{pullRequest?.state === 'open'
          && ' The open pull request is force-updated (with a lease) the next time the branch is pushed.'}</p>
      </Dialog>}
      {modeSwitch.status === 'jobs' && <div className="coding-notice attention" role="alert">
        <p>
          {modeSwitchBusyText(modeSwitch.jobs.length, modeSwitch.terminals.length).description} Plan mode makes the worktree
          read-only, so {modeSwitch.jobs.length + modeSwitch.terminals.length === 1 ? 'it has' : 'they have'} to stop first.
        </p>
        <div className="coding-notice-actions">
          <button className="danger-button" onClick={() => setMode('plan', true)} type="button">
            {modeSwitchBusyText(modeSwitch.jobs.length, modeSwitch.terminals.length).action}
          </button>
          <button className="secondary-button" onClick={dismissModeSwitch} type="button">Stay in Build</button>
        </div>
      </div>}
      {modeSwitch.status === 'failed' && <div className="coding-notice danger" role="alert">
        <p><strong>Switch to {modeSwitch.target === 'plan' ? 'Plan' : 'Build'}</strong> · {modeSwitch.message}</p>
        <div className="coding-notice-actions"><button className="secondary-button" onClick={dismissModeSwitch} type="button">Dismiss</button></div>
      </div>}
      {pending && <p className="visually-hidden" role="status">Switching to {modeSwitch.target === 'plan' ? 'Plan' : 'Build'} mode…</p>}
      {planOpen && project && <PlanDialog archived={snapshot.worktreeState === 'removed'} branch={snapshot.branch} close={() => setPlanOpen(false)}
        planPath={state?.earlierPlanPath ?? state?.planPath ?? null}
        project={project} readError={readError} retryRead={retryState} />}
    </section>
  )
})

/** Preserve the outcome and actions on small screens. Only the supporting details start collapsed. */
function NoticeDetails({ label, children }: { label: string; children: ReactNode }) {
  const [compact] = useState(() => typeof globalThis.matchMedia === 'function'
    && globalThis.matchMedia('(max-width: 720px), (max-height: 480px)').matches)
  return compact ? <details className="coding-notice-details">
    <summary>{label}</summary>
    <KeyboardScrollable as="div" label={label}>{children}</KeyboardScrollable>
  </details> : children
}

/** A finished sync: what happened, the conflicted files when it stopped on them, and the hand-over to the agent. */
function SyncNotice({ outcome, base, dismiss, askAgent }: {
  outcome: Exclude<SyncOutcome, { status: 'busy' }>
  base: string
  dismiss: () => void
  askAgent: () => void
}) {
  const failed = outcome.status === 'conflicts' || outcome.status === 'failed'
  const conflicts = outcome.status === 'conflicts' ? outcome.conflicts : []
  return <div className={`coding-notice sync-notice ${outcome.status === 'conflicts' ? 'attention' : outcome.status === 'failed' ? 'danger' : 'success'}`}
    data-sync={outcome.status} role={failed ? 'alert' : 'status'}>
    <p>{syncOutcomeText(outcome, base)}</p>
    <div className="coding-notice-actions">
      {outcome.status === 'conflicts' && <button className="primary-button" onClick={askAgent} type="button"
        title="Writes a request in the message box: the agent syncs and resolves the conflicts. Nothing is sent until you send it.">Ask the agent to sync</button>}
      <button className="secondary-button" onClick={dismiss} type="button">Dismiss</button>
    </div>
    {conflicts.length > 0 && <NoticeDetails label="Conflicting files">
      <ul aria-label="Conflicting files">
        {conflicts.slice(0, SYNC_CONFLICTS_SHOWN).map(path => <li key={path}><code>{path}</code></li>)}
        {conflicts.length > SYNC_CONFLICTS_SHOWN && <li>and {conflicts.length - SYNC_CONFLICTS_SHOWN} more</li>}
      </ul>
    </NoticeDetails>}
  </div>
}

/** A pane's or settings tab's failed read, with its retry. */
export function PaneError({ message, retry }: { message: string; retry: () => void }) {
  return <div className="pane-error" role="alert"><p>{message}</p><button className="secondary-button" onClick={retry} type="button">Retry</button></div>
}

/**
 * The offline state of a project's share: why, when it was last checked and what waits for it.
 * Shown in the coding bar and the inspector; nothing here is destructive, and the hook's bounded
 * polling brings the views back when the share answers.
 */
export function StorageOfflineNotice({ storage, check, compact = false }: { storage: ProjectStorageView; check: () => void; compact?: boolean }) {
  return <div className={`coding-notice danger storage-offline${compact ? ' compact' : ''}`}>
    <Icon name="warning" />
    <div className="storage-offline-copy">
      <p><strong>Project storage is offline.</strong> {storage.reason ?? 'The share does not answer.'}</p>
      {/* The inspector's copy is short: the coding bar above it says what waits and when it is checked. */}
      {!compact && <NoticeDetails label="Storage check details">
        <p className="storage-offline-detail">Runs, rewinds, file views, diffs and pull requests wait until the share answers again.
          Harness never falls back to local storage. It checks every {STORAGE_RECOVERY_POLL_MS / 1000} seconds{storage.checkedAt
          ? <>, last at <time dateTime={storage.checkedAt}>{formatTime(storage.checkedAt)}</time></> : null}.</p>
      </NoticeDetails>}
      {storage.error && <p className="storage-offline-detail">The last check failed: {storage.error}</p>}
    </div>
    <div className="coding-notice-actions">
      <button aria-busy={storage.checking || undefined} disabled={storage.checking} className="secondary-button" onClick={check} type="button">
        <Icon name="refresh" />{storage.checking ? 'Checking…' : 'Check now'}</button>
    </div>
  </div>
}

/** One polite live region for the share's state, present before it changes so the change is announced once. */
function StorageAnnouncement({ storage }: { storage: ProjectStorageView | null }) {
  // The state only: the reason is in the visible notice, and it is refined by the read after a refusal.
  const text = storage?.state === 'offline' ? 'Project storage is offline; runs and file views wait until the share answers.'
    : storage?.state === 'online' && storage.recoveries > 0 ? 'Project storage is online again.' : ''
  return <p className="visually-hidden" role="status">{text}</p>
}

const diagnosticLabels: Record<CodingDiagnostic['kind'], string> = {
  snapshot_failed: 'Checkpoint failed',
  turn_commit_failed: 'Turn commit failed',
  invariant_violation: 'Branch rule broken',
  worktree_unavailable: 'Worktree unavailable',
  large_files_omitted: 'Large files left out',
  maintenance_failed: 'Maintenance failed',
  storage_warning: 'Storage',
}

/** Live invariant violations and the open coding diagnostics, newest first. */
export function CodingIssues({ violations, diagnostics, gitError, readError = null, retryRead }: {
  violations: readonly InvariantViolation[]
  diagnostics: readonly CodingDiagnostic[]
  gitError: string | null
  /** The git view itself could not be read: its violations and counts above may be missing or stale. */
  readError?: string | null
  retryRead?: () => void
}) {
  return <ul className="coding-issue-list">
    {readError && <li className="danger"><strong>Branch state could not be read</strong>
      <p>{readError} Branch rule checks and ahead/behind counts are not current.</p>
      {retryRead && <button className="secondary-button" onClick={retryRead} type="button">Retry</button>}</li>}
    {gitError && <li className="danger"><strong>Branch state unavailable</strong><p>{gitError}</p></li>}
    {violations.map(violation => <li className="danger" key={violation.code}>
      <strong>Branch rule broken · {violation.code.replaceAll('_', ' ')}</strong><p>{violation.message}</p>
    </li>)}
    {diagnostics.map(diagnostic => <li className={diagnostic.kind === 'large_files_omitted' || diagnostic.kind === 'storage_warning' ? 'warning' : 'danger'}
      key={diagnostic.id}>
      <strong>{diagnosticLabels[diagnostic.kind]}{diagnostic.occurrences > 1 ? ` · ${diagnostic.occurrences}×` : ''}</strong>
      <p>{diagnostic.message}</p>
      <small>Last seen <time dateTime={diagnostic.lastSeenAt}>{formatDateTime(diagnostic.lastSeenAt)}</time></small>
    </li>)}
  </ul>
}

function PullRequestControl({ snapshot, upstream, pullRequest, error, action, offline, openPullRequest, dismissError, openSettings }: {
  offline: boolean
  snapshot: CodingSnapshot
  upstream: Loadable<UpstreamView> | undefined
  pullRequest: PullRequest | null
  error: string | null
  action: { busy: boolean; error: string | null } | null
  openPullRequest: () => Promise<boolean>
  dismissError: () => void
  openSettings: () => void
}) {
  const [dialog, setDialog] = useState(false)
  const [detailsOpen, setDetailsOpen] = useState(false)
  const detailsId = useId()
  const chip = useRef<HTMLButtonElement>(null)
  if (!upstream || upstream.status === 'loading') return null
  if (upstream.status === 'failed') return <button aria-haspopup="dialog" className="ghost-button" onClick={openSettings} title={upstream.error} type="button">
    <Icon name="warning" /><span>GitHub unavailable</span>
  </button>
  const view = upstream.value
  if (!view.configured) return <button aria-haspopup="dialog" className="ghost-button" onClick={openSettings}
    title="This project is local-only. Add a GitHub upstream to open pull requests." type="button">
    <Icon name="pullRequest" /><span>Local only</span>
  </button>
  const repository = `${view.repositoryOwner}/${view.repositoryName}`
  const known = pullRequest?.state ? pullRequest : null
  // GitHub keeps the branch of the first push even if the project's prefix changes.
  const remote = pullRequest?.remoteBranch ?? (view.branchPrefix ?? view.defaultBranchPrefix) + snapshot.branch.slice('harness/'.length)
  const confirm = <PullRequestDialog action={action} base={view.defaultBranch ?? snapshot.base} remote={remote} offline={offline}
    close={() => { setDialog(false); dismissError() }} open={openPullRequest}
    kind={known?.state === 'open' ? 'update' : known?.state === 'closed' ? 'reopen' : 'open'}
    repository={repository} />
  if (!known) return <>
    <button aria-haspopup="dialog" className="primary-button pr-open-button" disabled={offline} onClick={() => setDialog(true)}
      title={offline ? 'Pushing needs the repository, which is on the offline share.' : undefined} type="button">
      <Icon name="pullRequest" /><span>Open <span className="pr-long-name">pull request</span><span aria-hidden="true" className="pr-short-name">PR</span></span>
    </button>
    {pullRequest?.pushError && <span className="pr-error" title={pullRequest.pushError.message ?? pullRequest.pushError.code}>
      <Icon name="warning" /><span className="visually-hidden">Last push failed: {pullRequest.pushError.message ?? pullRequest.pushError.code}</span>
    </span>}
    {dialog && confirm}
  </>
  const presentation = pullRequestPresentation(known)
  // CI of the head commit, for an open pull request (a merged or closed one's checks no longer matter here).
  const checks = known.state === 'open' && known.checks ? checksPresentation(known.checks) : null
  const closeDetails = () => { setDetailsOpen(false); chip.current?.focus() }
  return <div className="pr-control" onKeyDown={event => {
    if (event.key === 'Escape' && detailsOpen && !dialog) { event.stopPropagation(); closeDetails() }
  }}>
    <button aria-controls={detailsOpen ? detailsId : undefined} aria-expanded={detailsOpen} className={`pr-chip tone-${presentation.tone}`}
      onClick={() => setDetailsOpen(open => !open)} ref={chip} type="button">
      <Icon name="pullRequest" /><span>PR {presentation.label}</span>
      {(known.pushError || known.pollError) && <Icon className="pr-chip-warning" name="warning" />}
    </button>
    {checks && <span className={`tone-badge tone-${checks.tone} pr-checks`} title={checks.detail}>
      {checks.label}<span className="visually-hidden">. {checks.detail}</span>
    </span>}
    {detailsOpen && <div className="pr-popover" id={detailsId}>
      <p className="pr-popover-title"><strong>Pull request #{known.number}</strong> · {repository}</p>
      <p>{presentation.detail}</p>
      <dl className="pr-facts">
        <div><dt>Branch on GitHub</dt><dd><code>{known.remoteBranch}</code></dd></div>
        {checks && <div><dt>Checks</dt><dd>{checks.detail}</dd></div>}
        {known.pushedAt && <div><dt>Last push</dt><dd><time dateTime={known.pushedAt}>{formatDateTime(known.pushedAt)}</time>
          {known.pushedCommit && <> · <code>{known.pushedCommit.slice(0, 10)}</code></>}</dd></div>}
      </dl>
      {known.state === 'open' && <p className="pr-note">{view.autoUpdatePullRequests
        ? 'Updated after each turn: every new turn commit is pushed and the summary refreshed.'
        : 'Automatic updates are off for this project; push new turns from here.'}</p>}
      {known.forcedAt && <p className="pr-note warning"><Icon name="warning" /> Force-updated <time dateTime={known.forcedAt}>
        {formatDateTime(known.forcedAt)}</time>: this branch was rewritten (a rewind or sync), so Harness replaced it on GitHub
        with a lease. Reviewers see the new history.</p>}
      {known.pendingCommit && <p className="pr-note">A push of <code>{known.pendingCommit.slice(0, 10)}</code> is queued.</p>}
      {known.pushError && <p className="pr-note danger">Push failed: {known.pushError.message ?? known.pushError.code}</p>}
      {known.pollError && <p className="pr-note danger">Status check failed: {known.pollError.message ?? known.pollError.code}</p>}
      {error && <p className="pr-note danger">{error}</p>}
      <div className="pr-popover-actions">
        {known.url && <a className="button-link" href={known.url} rel="noopener noreferrer" target="_blank">
          <Icon name="external" />View on GitHub</a>}
        {known.state === 'open' && <button aria-haspopup="dialog" className="secondary-button" disabled={action?.busy || offline} onClick={() => setDialog(true)} type="button">
          Push latest turn</button>}
        {known.state === 'closed' && <button aria-haspopup="dialog" className="secondary-button" disabled={offline} onClick={() => setDialog(true)} type="button">
          Open a new pull request</button>}
        <button className="ghost-button" onClick={closeDetails} type="button">Close details</button>
      </div>
    </div>}
    {dialog && confirm}
  </div>
}

function PullRequestDialog({ repository, base, remote, offline, kind, action, open, close }: {
  repository: string
  base: string
  remote: string
  offline: boolean
  /** Open a first pull request, open a new one after a close, or push new turns to the open one. */
  kind: 'open' | 'reopen' | 'update'
  action: { busy: boolean; error: string | null } | null
  open: () => Promise<boolean>
  close: () => void
}) {
  const busy = action?.busy === true
  return <Dialog busy={busy} onClose={close} size="small"
    title={kind === 'update' ? 'Push the latest turn' : kind === 'reopen' ? 'Open a new pull request' : 'Open pull request'}
    description={`On ${repository}, against ${base}.`}
    footer={<>
      <button className="secondary-button" data-autofocus disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" disabled={busy || offline} onClick={() => void open().then(done => { if (done) close() })} type="button">
        {busy ? 'Pushing…' : kind === 'update' ? 'Push to the pull request' : 'Push and open pull request'}
      </button>
    </>}>
    <p>{kind === 'update'
      ? <>Harness pushes this branch’s latest turn commit to <code>{remote}</code>, which updates the open pull request.</>
      : <>Harness pushes this branch’s latest turn commit to <code>{remote}</code> and opens a pull request against <code>{base}</code>.</>}
      {' '}Changes not yet committed by a finished turn are not included. Harness never merges: review and merge on GitHub.</p>
    <div className="disclosure-note" role="note">
      <Icon name="warning" />
      <p><strong>This publishes conversation text to GitHub.</strong> Anyone who can read the repository can see the conversation title,
        a link to the conversation and up to 30 recent turn summaries, including the first line of each request.</p>
    </div>
    {offline && <p className="error" role="alert">Pushing needs the project’s offline share. Wait for it to reconnect.</p>}
    {action?.error && <p className="error" role="alert">{action.error}</p>}
  </Dialog>
}

/** The conversation's plan file (.harness/plans/<conversation>.md) at the branch tip. */
function PlanDialog({ project, archived, branch, planPath, readError, retryRead, close }: {
  project: CodingProject
  /** The worktree was archived and the branch with it: there is no plan to read (the read would be refused, not "no plan"). */
  archived: boolean
  branch: string
  /** From the git view; null until it is read. */
  planPath: string | null
  readError: string | null
  retryRead: () => void
  close: () => void
}) {
  const [plan, setPlan] = useState<Loadable<FileContent | null>>({ status: 'loading' })
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    if (!planPath || archived) return
    const controller = new AbortController()
    setPlan({ status: 'loading' })
    api<unknown>(codingPaths.file(project.id, planPath, { ref: branch }), { signal: controller.signal })
      .then(value => setPlan({ status: 'loaded', value: decodeFileContent(value, planPath, { ref: branch }) }))
      .catch(failure => {
        if (controller.signal.aborted) return
        setPlan(failure instanceof ApiError && failure.status === 404 ? { status: 'loaded', value: null }
          : { status: 'failed', error: failureText(failure, 'The plan could not be read.') })
      })
    return () => controller.abort()
  }, [archived, attempt, branch, planPath, project.id])
  let body: ReactNode
  if (archived) body = <div className="workspace-empty plan-empty" role="status">
    <h3>{ARCHIVED_WORKTREE_TITLE}</h3>
    <p className="muted">{archivedWorktreeDetail('plan')}</p>
  </div>
  else if (!planPath && readError) body = <div className="error" role="alert">{readError}
    <button onClick={retryRead} type="button">Retry</button></div>
  else if (!planPath || plan.status === 'loading') body = <p className="muted" role="status">Loading the plan…</p>
  else if (plan.status === 'failed') body = <div className="error" role="alert">{plan.error}
    <button onClick={() => setAttempt(value => value + 1)} type="button">Retry</button></div>
  else if (plan.value === null) body = <div className="workspace-empty plan-empty">
    <h3>No plan yet</h3>
    <p className="muted">In Plan mode the agent writes its plan to <code>{planPath}</code>. It appears here once a turn that wrote it has finished.</p>
  </div>
  else if (plan.value.content === null) body = <p className="muted">The plan file is not text.</p>
  else body = <>
    <MessageBody content={plan.value.content} kind="assistant" />
    {plan.value.truncated && <p className="muted">Only the first 256 KiB are shown.</p>}
  </>
  return <Dialog description={<><code>{planPath ?? '.harness/plans'}</code> on <code>{branch}</code>, as of the latest turn commit.</>}
    onClose={close} size="large" title="Plan" className="plan-dialog">
    {body}
  </Dialog>
}
