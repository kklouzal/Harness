import type {
  BranchStatus, CheckpointDiffBase, CodingCheckpoint, CodingMode, CodingSnapshot, FileEntry, PendingRewindView, PullRequest,
  ModeResult, PullRequestChecks, RemoteStorageSettings, StorageKind, StorageLocation, StorageReport, StorageState,
} from './codingApi.ts'

// Pure presentation and state rules of the Coding UI, kept out of the components so they are
// unit-tested (codingModel.test.ts).

/** One block of the Checkpoints timeline: a turn with its tool-group steps, or a lone checkpoint. */
export type CheckpointGroup = {
  key: string
  runId: string | null
  /** The turn commit that closed this run, when it has one. */
  turn: CodingCheckpoint | null
  /** Newest first, the turn commit included. */
  items: CodingCheckpoint[]
}

/**
 * Groups checkpoints (newest first, as the API pages them) by the run that recorded them.
 * Checkpoints without a run (the branch start, user milestones) stand alone, and so does the point a conversation was branched at. A run split
 * across a page boundary stays one group because later pages append to its end.
 */
export function groupCheckpoints(checkpoints: readonly CodingCheckpoint[]): CheckpointGroup[] {
  const groups: CheckpointGroup[] = []
  const byRun = new Map<string, CheckpointGroup>()
  for (const checkpoint of checkpoints) {
    if (checkpoint.runId === null || checkpoint.branchStart) {
      groups.push({ key: checkpoint.id, runId: null, turn: checkpoint.kind === 'turn' ? checkpoint : null, items: [checkpoint] })
      continue
    }
    let group = byRun.get(checkpoint.runId)
    if (!group) {
      group = { key: `run:${checkpoint.runId}`, runId: checkpoint.runId, turn: null, items: [] }
      byRun.set(checkpoint.runId, group)
      groups.push(group)
    }
    group.items.push(checkpoint)
    if (checkpoint.kind === 'turn' && group.turn === null) group.turn = checkpoint
  }
  return groups
}

/** The heading of a timeline group. Turn commit subjects are `<agent>: <first line of the request>`. */
export function checkpointGroupTitle(group: CheckpointGroup, activeRunId: string | null): string {
  if (group.turn?.label) return group.turn.label
  const only = group.items.length === 1 ? group.items[0]! : null
  if (only && only.kind !== 'snapshot' && only.kind !== 'turn') return checkpointLabel(only, group)
  if (group.runId !== null && group.runId === activeRunId) return 'Current turn (in progress)'
  return group.turn ? 'Turn commit' : 'Turn without a commit'
}

/** The label of one checkpoint inside its group (steps count up from the oldest). */
export function checkpointLabel(checkpoint: CodingCheckpoint, group: CheckpointGroup): string {
  switch (checkpoint.kind) {
    case 'base': return 'Branch start'
    case 'turn': return checkpoint.branchStart && checkpoint.label ? checkpoint.label : 'Turn commit'
    case 'milestone': return checkpoint.label ? `Milestone: ${checkpoint.label}` : 'Milestone'
    // The server's label names the branch ("Synced with main") or the subagent a squash merged.
    case 'sync': return checkpoint.label ?? 'Synced with the base branch'
    case 'snapshot': {
      const steps = group.items.filter(item => item.kind === 'snapshot')
      return `Step ${steps.length - steps.indexOf(checkpoint)}`
    }
  }
}

/**
 * Why a checkpoint cannot rewind the conversation, or null when it can: the transcript rewinds to a turn, and the
 * branch start, the user's own sync and a milestone the user saved belong to none (the server refuses the same).
 */
export function conversationRewindUnavailable(checkpoint: Pick<CodingCheckpoint, 'kind' | 'runId'>): string | null {
  if (checkpoint.kind === 'base') return 'The branch start belongs to no turn, so only its files can be restored.'
  if (checkpoint.runId !== null) return null
  return checkpoint.kind === 'sync' ? 'This sync was made outside any turn, so only its files can be restored.'
    : 'This milestone was saved outside any turn, so only its files can be restored.'
}

/** Why a milestone cannot be saved now (the server would refuse it), shown as text under the control; null when it can. */
export function milestoneDisabledReason(state: { runActive: boolean; plan: boolean; offline: boolean }): string | null {
  if (state.offline) return 'Milestones can be saved again when the share answers.'
  if (state.runActive) return 'A milestone can be saved once the current turn finishes.'
  if (state.plan) return 'Plan mode changes no files: switch to Build to save a milestone.'
  return null
}

/** The user's milestone save as the Checkpoints pane shows it: busy, then what happened until the next save. */
export type MilestoneAction = { busy: boolean; error: string | null; note: string | null }

export const changeSummary = (item: { filesChanged: number; insertions: number; deletions: number }) =>
  item.filesChanged === 0 ? 'No file changes'
    : `${item.filesChanged} ${item.filesChanged === 1 ? 'file' : 'files'} · +${item.insertions} −${item.deletions}`

export type Tone = 'neutral' | 'positive' | 'info' | 'warning' | 'danger' | 'merged'

/** The rail badge for a branch: its status, refined by its pull request when one is known. */
export function branchStatusPresentation(status: BranchStatus, pullRequest: Pick<PullRequest, 'state' | 'number'> | null): { label: string; tone: Tone } {
  if (status === 'merged' || pullRequest?.state === 'merged') return { label: 'Merged', tone: 'merged' }
  if (status === 'abandoned') return { label: 'Abandoned', tone: 'neutral' }
  if (status === 'parked') return { label: 'Parked', tone: 'neutral' }
  if (pullRequest?.state === 'open') return { label: `PR #${pullRequest.number} open`, tone: 'positive' }
  if (pullRequest?.state === 'closed') return { label: `PR #${pullRequest.number} closed`, tone: 'warning' }
  return { label: 'Active', tone: 'info' }
}

/** A conversation whose work is over: merged, or abandoned. The rail's "Show finished" filter hides these. */
export const isFinishedConversation = (status: BranchStatus, pullRequest: Pick<PullRequest, 'state' | 'number'> | null): boolean =>
  ['Merged', 'Abandoned'].includes(branchStatusPresentation(status, pullRequest).label)

/** The rail's "Show finished" choice, remembered per account in this browser (a view filter, not a server setting). */
export const SHOW_FINISHED_KEY = 'coding-rail.show-finished.v1'
/** Shown unless the user turned it off; unreadable storage shows everything. */
export function readShowFinished(storage: Pick<Storage, 'getItem'>): boolean {
  try { return storage.getItem(SHOW_FINISHED_KEY) !== 'false' } catch { return true }
}
export function writeShowFinished(storage: Pick<Storage, 'setItem'>, shown: boolean): void {
  try { storage.setItem(SHOW_FINISHED_KEY, String(shown)) } catch { /* The choice then lasts for this page only. */ }
}

/** GET /api/account/execution `environment`: the caller's execution environment as the server's coordinator holds it. */
export type ExecutionEnvironment = { state: string; reason: string | null; operatorActionRequired: boolean }

export function decodeExecutionEnvironment(value: unknown): ExecutionEnvironment | null {
  const environment = typeof value === 'object' && value !== null ? (value as { environment?: unknown }).environment : null
  if (typeof environment !== 'object' || environment === null) return null
  const { state, reason, operator_action_required: required } = environment as Record<string, unknown>
  return typeof state === 'string' && (reason === null || typeof reason === 'string') && typeof required === 'boolean'
    ? { state, reason, operatorActionRequired: required } : null
}

/** Stopped alone is the normal idle state of an on-demand owner. */
export function executionUnsupported(environment: ExecutionEnvironment | null): boolean {
  return environment?.state === 'stopped' && environment.reason === 'execution_unsupported'
}

export const codingUnavailable = 'Project creation is unavailable here'
const noExecution = 'This server runs with Docker Compose, which has no execution environments. The one-machine installer (k3s) and Kubernetes clusters support coding.'
export const codingAlternative = `${noExecution} You can still discuss code in Chat.`
/** The same, over projects that exist already. */
export const codingReadOnly = `${noExecution} Open a project below to read its conversations.`

/**
 * What a quarantined environment means and who ends it (docs/execution.md "Owner Pods"): Harness admits nothing for
 * this account until its previous Pod is proved gone, which it keeps checking; when that cannot happen by itself
 * (a node that is down, a Pod stuck terminating) an Administrator has to end the Pod. Null when not quarantined.
 */
export function quarantineNotice(environment: ExecutionEnvironment | null): string | null {
  if (environment?.state !== 'quarantined') return null
  const cause = environment.reason === 'unclaimed_pod' ? 'a Pod that an earlier server start left behind has not been confirmed stopped'
    : 'its previous Pod has not been confirmed stopped'
  return `Your execution environment is quarantined: ${cause}. Commands, terminals and git wait until it is. `
    + 'An Administrator must make sure that Pod has really ended (bring its node back, or remove the stuck Pod from the execution namespace); '
    + 'Harness checks again by itself and starts a fresh environment on the next use.'
}

/** The header chip of a known pull request. */
export function pullRequestPresentation(pullRequest: PullRequest): { label: string; tone: Tone; detail: string } {
  switch (pullRequest.state) {
    case 'open': return { label: `#${pullRequest.number} Open`, tone: 'positive', detail: 'Open on GitHub; review and merge happen there.' }
    case 'merged': return { label: `#${pullRequest.number} Merged`, tone: 'merged',
      detail: pullRequest.mergeSettled ? 'Merged on GitHub; main was updated and this branch archived.' : 'Merged on GitHub; Harness is updating main.' }
    case 'closed': return { label: `#${pullRequest.number} Closed`, tone: 'warning',
      detail: 'Closed without merging. Opening it again creates a new pull request for this branch.' }
    case null: return { label: 'Not opened', tone: 'warning', detail: 'The branch was not pushed yet.' }
  }
}

/** The checks chip of an open pull request: CI of its head commit (commit statuses and check runs). */
export function checksPresentation(checks: PullRequestChecks): { label: string; tone: Tone; detail: string } {
  const partial = checks.partial
    ? ' Some results are not shown: the token may not read check runs (fine-grained tokens cannot) or commit statuses.' : ''
  const count = `${checks.total} ${checks.total === 1 ? 'check' : 'checks'}`
  switch (checks.state) {
    case 'success': return { label: 'Checks passed', tone: 'positive', detail: `All ${count} passed.${partial}` }
    case 'failure': return { label: `${checks.failed} failing`, tone: 'danger', detail: `${checks.failed} of ${count} failed.${partial}` }
    case 'pending': return { label: 'Checks running', tone: 'info', detail: `${count}; some have not finished yet.${partial}` }
    case 'neutral': return { label: 'Checks neutral', tone: 'neutral', detail: `${count}, none passed or failed (skipped or neutral).${partial}` }
    case 'none': return { label: 'No checks', tone: 'neutral', detail: `GitHub reports no checks for the latest commit.${partial}` }
    case 'unavailable': return { label: 'Checks unavailable', tone: 'warning',
      detail: 'The token may read neither check runs nor commit statuses. A fine-grained token needs Commit statuses: Read; check runs need a classic token.' }
  }
}

/** The caption above a checkpoint's diff, by what it compares against (CheckpointDiffBase). */
export function checkpointDiffCaption(base: CheckpointDiffBase, kind: CodingCheckpoint['kind']): string {
  switch (base) {
    case 'parent': return kind === 'turn' ? 'Changes in this turn' : 'Changes in this milestone'
    case 'previous': return 'Changes since the previous checkpoint'
    case 'checkpoint': return 'Changes since the chosen checkpoint'
    case 'none': return 'Changes in this checkpoint'
  }
}

/** The request the coding bar's sync notice writes into the message box when a sync met conflicts, for the agent to resolve. */
export const syncRequestText = (base: string) =>
  `Bring the latest ${base} into this branch with git_sync and resolve any conflicts, then tell me what changed.`

/** The user's own "Sync with <base>" (POST .../coding/sync) as the coding bar shows it until it is dismissed. */
export type SyncOutcome =
  | { status: 'busy' }
  | { status: 'synced' | 'up_to_date' }
  /** The rebase was undone by the server: `conflicts` are the paths it stopped on (at most 200). */
  | { status: 'conflicts'; conflicts: string[] }
  /** Any other refusal, in the server's words. */
  | { status: 'failed'; message: string }

/** Why the bar's sync cannot run now (the server would refuse it), as the button's title; null when it can. */
export function syncDisabledReason(state: { runActive: boolean; plan: boolean; offline: boolean }, base: string): string | null {
  if (state.offline) return `Syncing needs the repository, which is on the offline share.`
  if (state.runActive) return `Sync with ${base} once the current turn finishes.`
  if (state.plan) return `Plan mode changes no files: switch to Build to bring in ${base}.`
  return null
}

/** How many conflicted paths the bar lists before it counts the rest. */
export const SYNC_CONFLICTS_SHOWN = 8

/** The sentence of a finished sync's notice. */
export function syncOutcomeText(outcome: Exclude<SyncOutcome, { status: 'busy' }>, base: string): string {
  switch (outcome.status) {
    case 'synced': return `Synced: this branch now contains the latest ${base}.`
    case 'up_to_date': return `Already up to date with ${base}.`
    case 'conflicts': {
      const count = outcome.conflicts.length
      return `Sync with ${base} stopped: ${count === 0 ? 'some files conflict' : count === 1 ? '1 file conflicts' : `${count} files conflict`} with the latest ${base}. Nothing was changed.`
    }
    case 'failed': return outcome.message
  }
}

/** A prepared request joins the draft: after any text already written, on a line of its own; never written twice. */
export const withPreparedMessage = (draft: string, text: string) =>
  draft.includes(text) ? draft : draft.trim() === '' ? text : `${draft.replace(/\s+$/, '')}\n\n${text}`

export const aheadBehindLabel = (ahead: number, behind: number, base: string) =>
  `${ahead} ${ahead === 1 ? 'commit' : 'commits'} ahead of ${base}, ${behind} behind`

// Plan / Build switching ---------------------------------------------------------------------

/** The mode shown: a confirmed local switch wins until the snapshot reaches its revision. */
export function effectiveMode(snapshot: Pick<CodingSnapshot, 'mode' | 'modeRevision'>,
  confirmed: ModeResult | null): ModeResult {
  return confirmed && confirmed.revision > snapshot.modeRevision ? confirmed : { mode: snapshot.mode, revision: snapshot.modeRevision }
}

/** A switch increments the revision once. An idempotent choice does not.
 * A newer live observation takes precedence over a delayed HTTP response. */
export function confirmsModeChange(previous: ModeResult, target: CodingMode, result: ModeResult, observed: ModeResult | null): boolean {
  return result.mode === target && result.revision - previous.revision === (previous.mode === target ? 0 : 1)
    && observed !== null && (observed.revision < result.revision || (observed.revision === result.revision && observed.mode === target))
}

export type ModeSwitch =
  | { status: 'idle' }
  | { status: 'pending'; target: CodingMode; cancelRunning: boolean }
  | { status: 'jobs'; target: CodingMode; revision: number; jobs: string[]; terminals: string[] }
  | { status: 'failed'; target: CodingMode; message: string }

export type ModeSwitchEvent =
  | { type: 'request'; target: CodingMode; cancelRunning?: boolean }
  | { type: 'succeeded' }
  | { type: 'running_jobs'; revision: number; jobs: string[]; terminals: string[] }
  | { type: 'conversation_changed' }
  | { type: 'failed'; message: string }
  | { type: 'dismiss' }

/**
 * Plan/Build toggle flow (PHASE2-DESIGN D1.5): a switch to Plan with running background commands
 * or open Build-mode terminals is refused until the user explicitly asks to stop them; any other
 * refusal is reported.
 */
export function modeSwitchReducer(state: ModeSwitch, event: ModeSwitchEvent): ModeSwitch {
  switch (event.type) {
    case 'conversation_changed': return { status: 'idle' }
    case 'request':
      if (state.status === 'pending') return state
      return { status: 'pending', target: event.target, cancelRunning: event.cancelRunning === true }
    case 'succeeded': return state.status === 'pending' ? { status: 'idle' } : state
    case 'running_jobs':
      // Cancelling was already requested: a second refusal is a failure, not a new prompt.
      if (state.status !== 'pending') return state
      return state.cancelRunning
        ? { status: 'failed', target: state.target, message: event.jobs.length > 0
          ? 'Background commands are still running; switching was refused again.'
          : 'A terminal was opened meanwhile; switching was refused again.' }
        : { status: 'jobs', target: state.target, revision: event.revision, jobs: event.jobs, terminals: event.terminals }
    case 'failed': return state.status === 'pending' ? { status: 'failed', target: state.target, message: event.message } : state
    case 'dismiss': return state.status === 'pending' ? state : { status: 'idle' }
  }
}

const plural = (count: number, one: string, many: string) => `${count} ${count === 1 ? one : many}`

/** The refusal notice of a switch to Plan: what still has write access and the action that stops it. */
export function modeSwitchBusyText(jobs: number, terminals: number): { description: string; action: string } {
  if (terminals === 0) return {
    description: `${plural(jobs, 'background command is', 'background commands are')} still running with write access.`,
    action: `Cancel ${plural(jobs, 'job', 'jobs')} and switch`,
  }
  if (jobs === 0) return {
    description: `${plural(terminals, 'terminal is', 'terminals are')} open with write access.`,
    action: `Close ${plural(terminals, 'terminal', 'terminals')} and switch`,
  }
  return {
    description: `${plural(jobs, 'background command', 'background commands')} and ${plural(terminals, 'terminal', 'terminals')} still have write access.`,
    action: 'Stop them and switch',
  }
}

// Rewind --------------------------------------------------------------------------------------

/** The pending-rewind banner, from the server's record of the rewind (so it survives reloads). */
export function rewindSummary(rewind: PendingRewindView): string {
  const files = `${rewind.restoredFileCount} ${rewind.restoredFileCount === 1 ? 'file' : 'files'} restored`
  if (!rewind.redoable)
    return `Files and conversation rewound to checkpoint #${rewind.sequence} (${files}). The later messages are hidden when you send your next message. Redo is no longer possible: the branch moved on with your sync or milestone.`
  return rewind.scope === 'files_and_conversation'
    ? `Files and conversation rewound to checkpoint #${rewind.sequence} (${files}). The later messages are hidden when you send your next message; until then you can redo.`
    : `Files rewound to checkpoint #${rewind.sequence} (${files}). The transcript is kept, and the agent is told the files changed.`
}

// Storage -------------------------------------------------------------------------------------

export const storageKindLabel: Record<StorageKind, string> = { local: 'Workspace disk', nfs: 'NFS share', smb: 'SMB share' }

/** The mount source a share's settings name, as mount.nfs / mount.cifs receive it (IPv6 literals bracketed). */
export function storageSourceLabel(settings: RemoteStorageSettings): string {
  const subdirectory = settings.subdirectory === null ? '' : `/${settings.subdirectory}`
  if (settings.kind === 'smb') return `//${settings.server}/${settings.share}${subdirectory}`
  const host = settings.server.includes(':') && !settings.server.startsWith('[') ? `[${settings.server}]` : settings.server
  const path = settings.export === '/' && subdirectory !== '' ? subdirectory : `${settings.export}${subdirectory}`
  return `${host}:${path}`
}

export const storageStateLabel: Record<StorageState, { label: string; tone: Tone }> = {
  online: { label: 'Online', tone: 'positive' },
  offline: { label: 'Offline', tone: 'danger' },
  unknown: { label: 'Not checked yet', tone: 'neutral' },
}

/** The probed git settings of a share in words (GitCompatibilityProbe). */
export function gitConfigFacts(config: Record<string, 'true' | 'false'>): string[] {
  const facts: string[] = []
  if (config['core.symlinks']) facts.push(config['core.symlinks'] === 'true' ? 'Symbolic links are stored as links.'
    : 'Symbolic links are checked out as small files holding the link target.')
  if (config['core.filemode']) facts.push(config['core.filemode'] === 'true' ? 'Executable bits are kept.'
    : 'Executable bits are not stored; git ignores mode changes.')
  if (config['core.ignorecase']) facts.push(config['core.ignorecase'] === 'true' ? 'File names are case-insensitive.'
    : 'File names are case-sensitive.')
  return facts
}

/**
 * What the web knows about a remote project's share: the latest storage read (GET .../storage
 * `location`) or a `503 project_storage_offline` refusal. `recoveries` counts returns from offline
 * (or not yet checked) to online, so views that failed while the share was away read again.
 */
export type ProjectStorageView = {
  state: StorageState
  reason: string | null
  checkedAt: string | null
  /** The user's Check now (a re-probe) is in flight; the background poll is not shown. */
  checking: boolean
  /** The storage endpoint itself could not be read; the share's state is the last known one. */
  error: string | null
  recoveries: number
  /** A location, a refusal or a failed storage read was observed: until then the share's state is not known at all. */
  settled: boolean
}

export type StorageObservation =
  | { type: 'checking' }
  | { type: 'location'; location: Pick<StorageLocation, 'state' | 'reason' | 'checkedAt'> }
  | { type: 'refused'; message: string }
  | { type: 'read_failed'; message: string }

export function observeStorage(current: ProjectStorageView | undefined, event: StorageObservation): ProjectStorageView {
  const base: ProjectStorageView = current
    ?? { state: 'unknown', reason: null, checkedAt: null, checking: false, error: null, recoveries: 0, settled: false }
  switch (event.type) {
    case 'checking': return { ...base, checking: true }
    case 'location': {
      const { state, reason, checkedAt } = event.location
      const recovered = current !== undefined && current.state !== 'online' && state === 'online'
      return { state, reason, checkedAt, checking: false, error: null, recoveries: base.recoveries + (recovered ? 1 : 0), settled: true }
    }
    // A route refused because the share is offline: offline at once, with the refusal as the reason until a read says more.
    case 'refused': return base.state === 'offline' ? base : { ...base, state: 'offline', reason: event.message, settled: true }
    // The endpoint failed: the tree's own routes decide (a 503 marks the share offline).
    case 'read_failed': return { ...base, checking: false, error: event.message, settled: true }
  }
}

/** A merged or abandoned conversation's worktree after maintenance removed it (`worktreeState` `removed`): its
 * branch moved to the project's archive ref, so the live tree, the branch and its plan file cannot be read. */
export const ARCHIVED_WORKTREE_TITLE = 'This conversation’s worktree was archived'
export const archivedWorktreeDetail = (view: 'changes' | 'files' | 'plan') =>
  `${view === 'changes' ? 'Its changes' : view === 'files' ? 'Its working tree and branch' : 'Its plan file'} can no longer be read `
  + 'here. The checkpoint history stays listed under Checkpoints.'

/**
 * Why the project's tree (worktree diffs, files, checkpoint diffs, the branch state) must not be read
 * yet, or null when it may be. A project not yet listed may be on a share; a share is read first
 * (`settled`), so the first tree read never races the storage read; an offline share is never read.
 * `remote` is null while the projects list is loading; a failed list leaves it to the server's gate.
 */
export function treeWait(remote: boolean | null, storage: ProjectStorageView | null): 'project' | 'share' | 'offline' | null {
  if (remote === null) return 'project'
  if (!remote) return null
  if (storage?.state === 'offline') return 'offline'
  return storage?.settled ? null : 'share'
}

/** A new branch can be read, and written to, while git makes its files; the panes that read them wait. */
export const preparesFiles = (snapshot: Pick<CodingSnapshot, 'worktreeState' | 'worktreeError'>): boolean =>
  snapshot.worktreeState === 'pending' && snapshot.worktreeError === null

export function storageUsage(report: StorageReport): { usedBytes: number | null; ratio: number | null; overQuota: boolean } {
  const measurement = report.measurement
  if (!measurement) return { usedBytes: null, ratio: null, overQuota: false }
  // The server's own quota total (CodingMaintenance.WarnAsync): dependency directories live inside worktrees.
  const usedBytes = measurement.historyBytes + measurement.worktreeBytes + measurement.cacheBytes
  return { usedBytes, ratio: usedBytes / report.softQuotaBytes, overQuota: usedBytes > report.softQuotaBytes }
}

// Files ---------------------------------------------------------------------------------------

/** Directories first, then files, each in the server's (git) order. */
export function orderEntries(entries: readonly FileEntry[]): FileEntry[] {
  return [...entries.filter(entry => entry.type === 'directory'), ...entries.filter(entry => entry.type !== 'directory')]
}

export const joinPath = (directory: string, name: string) => directory === '' ? name : `${directory}/${name}`

/** Up to five stat blocks (GitHub style) proportional to added and removed lines. */
export function diffBlocks(added: number, removed: number): ('add' | 'remove' | 'none')[] {
  const total = added + removed
  if (total === 0) return ['none', 'none', 'none', 'none', 'none']
  const scale = Math.min(5, total)
  let adds = Math.round(added / total * scale)
  if (added > 0 && adds === 0) adds = 1
  if (removed > 0 && adds === scale) adds = scale - 1
  const removes = scale - adds
  return [...Array<'add'>(adds).fill('add'), ...Array<'remove'>(removes).fill('remove'), ...Array<'none'>(5 - scale).fill('none')]
}

/** True when the saved GitHub token's known expiry has passed (GitHub reports it on each use; null: no expiry known). */
export const tokenExpired = (expiresAt: string | null, now: number) => expiresAt !== null && Date.parse(expiresAt) <= now

/** Upstream fetch-interval choices; null is manual sync only. */
export const fetchIntervals: readonly { seconds: number | null; label: string }[] = [
  { seconds: null, label: 'Manual only' }, { seconds: 300, label: 'Every 5 minutes' }, { seconds: 900, label: 'Every 15 minutes' },
  { seconds: 3600, label: 'Every hour' }, { seconds: 21_600, label: 'Every 6 hours' }, { seconds: 86_400, label: 'Daily' },
]
