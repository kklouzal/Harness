import { memo, useEffect, useId, useState, type ReactNode } from 'react'
import { ApiError, api } from './appApi.ts'
import {
  codingPaths, decodeFileContent, type CodingDiagnostic, type CodingMode, type CodingProject, type CodingSnapshot, type CodingState,
  type FileContent, type InvariantViolation, type PullRequest, type UpstreamView,
} from './codingApi.ts'
import { aheadBehindLabel, checksPresentation, pullRequestPresentation, type ModeSwitch } from './codingModel.ts'
import { failureText, type Loadable } from './codingHooks.ts'
import { Dialog, SegmentedControl } from './AppPrimitives.tsx'
import { MessageBody } from './messageBody.ts'
import { Icon } from './icons.tsx'

export type ProjectSettingsTab = 'general' | 'github' | 'storage' | 'project'

type CodingBarProps = {
  snapshot: CodingSnapshot
  mode: { mode: CodingMode; revision: number }
  modeSwitch: ModeSwitch
  setMode: (target: CodingMode, cancelRunning?: boolean) => void
  dismissModeSwitch: () => void
  state: CodingState | null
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
}

/**
 * Coding conversation controls under the chat header: the branch (with ahead/behind against the
 * base), the Plan/Build toggle, the plan file, open issues and the pull-request control. There
 * is deliberately no merge action: merging happens on GitHub (GAP-REPORT §4.3).
 */
export const CodingBar = memo(function CodingBar({
  snapshot, mode, modeSwitch, setMode, dismissModeSwitch, state, project, upstream, pullRequest, pullRequestError, pullRequestAction,
  openPullRequest, dismissPullRequestError, runActive, openSettings,
}: CodingBarProps) {
  const [issuesOpen, setIssuesOpen] = useState(false)
  const [planOpen, setPlanOpen] = useState(false)
  const issuesId = useId()
  const git = state?.git ?? null
  const violations = git?.invariantViolations ?? []
  const issueCount = violations.length + snapshot.diagnostics.length + (state?.gitError ? 1 : 0)
  const pending = modeSwitch.status === 'pending'
  const modeLabel = mode.mode === 'plan' ? 'Plan' : 'Build'
  return (
    <section aria-label="Coding controls" className="coding-bar" data-mode={mode.mode}>
      <div className="coding-bar-main">
        <span className="branch-chip" title={`Branch ${snapshot.branch}, based on ${snapshot.base}`}>
          <Icon name="branch" />
          <code>{snapshot.branch}</code>
          {git && <span className="ahead-behind" title={aheadBehindLabel(git.ahead, git.behind, snapshot.base)}>
            <span aria-hidden="true">↑{git.ahead} ↓{git.behind}</span>
            <span className="visually-hidden">{aheadBehindLabel(git.ahead, git.behind, snapshot.base)}</span>
          </span>}
        </span>
        <SegmentedControl
          className="mode-toggle"
          disabled={pending || runActive}
          label={`Mode: ${modeLabel}`}
          onChange={target => setMode(target)}
          options={[
            { value: 'plan', label: <><Icon name="book" />Plan</>, title: 'Read-only: the agent plans and may write only its plan file' },
            { value: 'build', label: <><Icon name="code" />Build</>, title: 'The agent can change files and run commands with write access' },
          ]}
          value={mode.mode}
        />
        <button className="ghost-button" onClick={() => setPlanOpen(true)} type="button" aria-haspopup="dialog">
          <Icon name="file" /><span>Plan file</span>
        </button>
        <div className="coding-bar-actions">
          {issueCount > 0 && <button aria-controls={issuesId} aria-expanded={issuesOpen} className="issue-chip"
            onClick={() => setIssuesOpen(open => !open)} type="button">
            <Icon name="warning" />{issueCount} {issueCount === 1 ? 'issue' : 'issues'}
          </button>}
          <PullRequestControl action={pullRequestAction} dismissError={dismissPullRequestError} error={pullRequestError}
            openPullRequest={openPullRequest} openSettings={() => openSettings('github')} pullRequest={pullRequest}
            snapshot={snapshot} upstream={upstream} />
          {project && <button aria-haspopup="dialog" aria-label={`Settings for ${project.name}`} className="icon-button"
            onClick={() => openSettings('general')} title="Project settings" type="button"><Icon name="sliders" /></button>}
        </div>
      </div>
      {runActive && <p className="coding-bar-hint">Plan and Build switch after the current turn finishes.</p>}
      {issuesOpen && issueCount > 0 && <div className="coding-issues" id={issuesId}>
        <CodingIssues diagnostics={snapshot.diagnostics} gitError={state?.gitError ?? null} violations={violations} />
      </div>}
      {modeSwitch.status === 'jobs' && <div className="coding-notice attention" role="alert">
        <p>
          {modeSwitch.jobs.length} background {modeSwitch.jobs.length === 1 ? 'command is' : 'commands are'} still running with write
          access. Plan mode makes the worktree read-only, so {modeSwitch.jobs.length === 1 ? 'it has' : 'they have'} to stop first.
        </p>
        <div className="coding-notice-actions">
          <button className="danger-button" onClick={() => setMode('plan', true)} type="button">
            Cancel {modeSwitch.jobs.length} {modeSwitch.jobs.length === 1 ? 'job' : 'jobs'} and switch
          </button>
          <button className="secondary-button" onClick={dismissModeSwitch} type="button">Stay in Build</button>
        </div>
      </div>}
      {modeSwitch.status === 'failed' && <div className="coding-notice danger" role="alert">
        <p>{modeSwitch.target === 'plan' ? 'Plan' : 'Build'} mode was not set: {modeSwitch.message}</p>
        <div className="coding-notice-actions"><button className="secondary-button" onClick={dismissModeSwitch} type="button">Dismiss</button></div>
      </div>}
      {pending && <p className="visually-hidden" role="status">Switching to {modeSwitch.target === 'plan' ? 'Plan' : 'Build'} mode…</p>}
      {planOpen && project && <PlanDialog branch={snapshot.branch} close={() => setPlanOpen(false)} planPath={state?.planPath ?? null}
        project={project} />}
    </section>
  )
})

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
export function CodingIssues({ violations, diagnostics, gitError }: {
  violations: readonly InvariantViolation[]
  diagnostics: readonly CodingDiagnostic[]
  gitError: string | null
}) {
  return <ul className="coding-issue-list">
    {gitError && <li className="danger"><strong>Branch state unavailable</strong><p>{gitError}</p></li>}
    {violations.map(violation => <li className="danger" key={violation.code}>
      <strong>Branch rule broken · {violation.code.replaceAll('_', ' ')}</strong><p>{violation.message}</p>
    </li>)}
    {diagnostics.map(diagnostic => <li className={diagnostic.kind === 'large_files_omitted' || diagnostic.kind === 'storage_warning' ? 'warning' : 'danger'}
      key={diagnostic.id}>
      <strong>{diagnosticLabels[diagnostic.kind]}{diagnostic.occurrences > 1 ? ` · ${diagnostic.occurrences}×` : ''}</strong>
      <p>{diagnostic.message}</p>
      <small>Last seen <time dateTime={diagnostic.lastSeenAt}>{new Date(diagnostic.lastSeenAt).toLocaleString()}</time></small>
    </li>)}
  </ul>
}

function PullRequestControl({ snapshot, upstream, pullRequest, error, action, openPullRequest, dismissError, openSettings }: {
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
  if (!upstream || upstream.status === 'loading') return null
  if (upstream.status === 'failed') return <button className="ghost-button" onClick={openSettings} title={upstream.error} type="button">
    <Icon name="warning" /><span>GitHub unavailable</span>
  </button>
  const view = upstream.value
  if (!view.configured) return <button aria-haspopup="dialog" className="ghost-button" onClick={openSettings}
    title="This project is local-only. Add a GitHub upstream to open pull requests." type="button">
    <Icon name="pullRequest" /><span>Local only</span>
  </button>
  const repository = `${view.repositoryOwner}/${view.repositoryName}`
  const known = pullRequest?.state ? pullRequest : null
  const confirm = <PullRequestDialog action={action} base={view.defaultBranch ?? snapshot.base} branch={snapshot.branch}
    close={() => { setDialog(false); dismissError() }} open={openPullRequest}
    kind={known?.state === 'open' ? 'update' : known?.state === 'closed' ? 'reopen' : 'open'}
    prefix={view.branchPrefix ?? view.defaultBranchPrefix} repository={repository} />
  if (!known) return <>
    <button aria-haspopup="dialog" className="primary-button pr-open-button" onClick={() => setDialog(true)} type="button">
      <Icon name="pullRequest" /><span>Open pull request</span>
    </button>
    {pullRequest?.pushError && <span className="pr-error" title={pullRequest.pushError.message ?? pullRequest.pushError.code}>
      <Icon name="warning" /><span className="visually-hidden">Last push failed: {pullRequest.pushError.message ?? pullRequest.pushError.code}</span>
    </span>}
    {dialog && confirm}
  </>
  const presentation = pullRequestPresentation(known)
  // CI of the head commit, for an open pull request (a merged or closed one's checks no longer matter here).
  const checks = known.state === 'open' && known.checks ? checksPresentation(known.checks) : null
  return <div className="pr-control">
    <button aria-controls={detailsId} aria-expanded={detailsOpen} className={`pr-chip tone-${presentation.tone}`}
      onClick={() => setDetailsOpen(open => !open)} type="button">
      <Icon name="pullRequest" /><span>PR {presentation.label}</span>
      {(known.pushError || known.pollError) && <Icon className="pr-chip-warning" name="warning" />}
    </button>
    {checks && <span className={`tone-badge tone-${checks.tone} pr-checks`} title={checks.detail}>
      {checks.label}<span className="visually-hidden">. {checks.detail}</span>
    </span>}
    {detailsOpen && <div className="pr-popover" id={detailsId} onKeyDown={event => { if (event.key === 'Escape') setDetailsOpen(false) }}>
      <p className="pr-popover-title"><strong>Pull request #{known.number}</strong> · {repository}</p>
      <p>{presentation.detail}</p>
      <dl className="pr-facts">
        <div><dt>Branch on GitHub</dt><dd><code>{known.remoteBranch}</code></dd></div>
        {checks && <div><dt>Checks</dt><dd>{checks.detail}</dd></div>}
        {known.pushedAt && <div><dt>Last push</dt><dd><time dateTime={known.pushedAt}>{new Date(known.pushedAt).toLocaleString()}</time>
          {known.pushedCommit && <> · <code>{known.pushedCommit.slice(0, 10)}</code></>}</dd></div>}
      </dl>
      {known.state === 'open' && <p className="pr-note">{view.autoUpdatePullRequests
        ? 'Updated after each turn: every new turn commit is pushed and the summary refreshed.'
        : 'Automatic updates are off for this project; push new turns from here.'}</p>}
      {known.forcedAt && <p className="pr-note warning"><Icon name="warning" /> Force-updated <time dateTime={known.forcedAt}>
        {new Date(known.forcedAt).toLocaleString()}</time>: this branch was rewritten (a rewind or sync), so Harness replaced it on GitHub
        with a lease. Reviewers see the new history.</p>}
      {known.pendingCommit && <p className="pr-note">A push of <code>{known.pendingCommit.slice(0, 10)}</code> is queued.</p>}
      {known.pushError && <p className="pr-note danger">Push failed: {known.pushError.message ?? known.pushError.code}</p>}
      {known.pollError && <p className="pr-note danger">Status check failed: {known.pollError.message ?? known.pollError.code}</p>}
      {error && <p className="pr-note danger">{error}</p>}
      <div className="pr-popover-actions">
        {known.url && <a className="button-link" href={known.url} rel="noopener noreferrer" target="_blank">
          <Icon name="external" />View on GitHub</a>}
        {known.state === 'open' && <button className="secondary-button" disabled={action?.busy} onClick={() => setDialog(true)} type="button">
          Push latest turn</button>}
        {known.state === 'closed' && <button className="secondary-button" onClick={() => setDialog(true)} type="button">Open a new pull request</button>}
      </div>
    </div>}
    {dialog && confirm}
  </div>
}

function PullRequestDialog({ repository, base, branch, prefix, kind, action, open, close }: {
  repository: string
  base: string
  branch: string
  prefix: string
  /** Open a first pull request, open a new one after a close, or push new turns to the open one. */
  kind: 'open' | 'reopen' | 'update'
  action: { busy: boolean; error: string | null } | null
  open: () => Promise<boolean>
  close: () => void
}) {
  const remote = prefix + branch.slice('harness/'.length)
  const busy = action?.busy === true
  return <Dialog busy={busy} onClose={close} size="small"
    title={kind === 'update' ? 'Push the latest turn' : kind === 'reopen' ? 'Open a new pull request' : 'Open pull request'}
    description={`On ${repository}, against ${base}.`}
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" data-autofocus disabled={busy} onClick={() => void open().then(done => { if (done) close() })} type="button">
        {busy ? 'Pushing…' : kind === 'update' ? 'Push to the pull request' : 'Push and open pull request'}
      </button>
    </>}>
    <p>{kind === 'update'
      ? <>Harness pushes this branch’s latest turn commit to <code>{remote}</code>, which updates the open pull request.</>
      : <>Harness pushes this branch’s latest turn commit to <code>{remote}</code> and opens a pull request against <code>{base}</code>.</>}
      {' '}Changes not yet committed by a finished turn are not included. Harness never merges: review and merge on GitHub.</p>
    <div className="disclosure-note" role="note">
      <Icon name="warning" />
      <p><strong>This publishes conversation text to GitHub.</strong> The pull request title is this conversation’s title and its body
        lists the turn summaries (the first line of each of your requests). Anyone who can read the repository can read them.</p>
    </div>
    {action?.error && <p className="error" role="alert">{action.error}</p>}
  </Dialog>
}

/** The conversation's plan file (.harness/plans/<conversation>.md) at the branch tip. */
function PlanDialog({ project, branch, planPath, close }: { project: CodingProject; branch: string; planPath: string | null; close: () => void }) {
  const [plan, setPlan] = useState<Loadable<FileContent | null>>({ status: 'loading' })
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    if (!planPath) return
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
  }, [attempt, branch, planPath, project.id])
  let body: ReactNode
  if (!planPath || plan.status === 'loading') body = <p className="muted" role="status">Loading the plan…</p>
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
