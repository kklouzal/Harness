import type {
  BranchStatus, CodingCheckpoint, CodingMode, CodingSnapshot, FileEntry, PullRequest, RewindOutcome, StorageKind, StorageReport,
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
 * Checkpoints without a run (the branch start, user milestones) stand alone. A run split
 * across a page boundary stays one group because later pages append to its end.
 */
export function groupCheckpoints(checkpoints: readonly CodingCheckpoint[]): CheckpointGroup[] {
  const groups: CheckpointGroup[] = []
  const byRun = new Map<string, CheckpointGroup>()
  for (const checkpoint of checkpoints) {
    if (checkpoint.runId === null) {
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
  if (only?.kind === 'base') return 'Branch start'
  if (only?.kind === 'milestone') return only.label ?? 'Milestone'
  if (only?.kind === 'sync') return `Synced with the base branch`
  if (group.runId !== null && group.runId === activeRunId) return 'Current turn (in progress)'
  return group.turn ? 'Turn commit' : 'Turn without a commit'
}

/** The label of one checkpoint inside its group (steps count up from the oldest). */
export function checkpointLabel(checkpoint: CodingCheckpoint, group: CheckpointGroup): string {
  switch (checkpoint.kind) {
    case 'base': return 'Branch start'
    case 'turn': return 'Turn commit'
    case 'milestone': return checkpoint.label ? `Milestone: ${checkpoint.label}` : 'Milestone'
    case 'sync': return 'Synced with the base branch'
    case 'snapshot': {
      const steps = group.items.filter(item => item.kind === 'snapshot')
      return `Step ${steps.length - steps.indexOf(checkpoint)}`
    }
  }
}

export const changeSummary = (item: { filesChanged: number; insertions: number; deletions: number }) =>
  item.filesChanged === 0 ? 'No file changes'
    : `${item.filesChanged} ${item.filesChanged === 1 ? 'file' : 'files'} · +${item.insertions} −${item.deletions}`

export type Tone = 'neutral' | 'positive' | 'info' | 'warning' | 'danger' | 'merged'

/** The rail badge for a branch: its status, refined by its pull request when one is known. */
export function branchStatusPresentation(status: BranchStatus, pullRequest: PullRequest | null): { label: string; tone: Tone } {
  if (status === 'merged' || pullRequest?.state === 'merged') return { label: 'Merged', tone: 'merged' }
  if (status === 'abandoned') return { label: 'Abandoned', tone: 'neutral' }
  if (pullRequest?.state === 'open') return { label: `PR #${pullRequest.number} open`, tone: 'positive' }
  if (pullRequest?.state === 'closed') return { label: `PR #${pullRequest.number} closed`, tone: 'warning' }
  return { label: 'Active', tone: 'info' }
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

export const aheadBehindLabel = (ahead: number, behind: number, base: string) =>
  `${ahead} ${ahead === 1 ? 'commit' : 'commits'} ahead of ${base}, ${behind} behind`

// Plan / Build switching ---------------------------------------------------------------------

/** The mode shown: a confirmed local switch wins until the snapshot reaches its revision. */
export function effectiveMode(snapshot: Pick<CodingSnapshot, 'mode' | 'modeRevision'>,
  confirmed: { mode: CodingMode; revision: number } | null): { mode: CodingMode; revision: number } {
  return confirmed && confirmed.revision > snapshot.modeRevision ? confirmed : { mode: snapshot.mode, revision: snapshot.modeRevision }
}

export type ModeSwitch =
  | { status: 'idle' }
  | { status: 'pending'; target: CodingMode; cancelRunning: boolean }
  | { status: 'jobs'; target: CodingMode; jobs: string[]; terminals: string[] }
  | { status: 'failed'; target: CodingMode; message: string }

export type ModeSwitchEvent =
  | { type: 'request'; target: CodingMode; cancelRunning?: boolean }
  | { type: 'succeeded' }
  | { type: 'running_jobs'; jobs: string[]; terminals: string[] }
  | { type: 'failed'; message: string }
  | { type: 'dismiss' }

/**
 * Plan/Build toggle flow (PHASE2-DESIGN D1.5): a switch to Plan with running background commands
 * or open Build-mode terminals is refused until the user explicitly asks to stop them; any other
 * refusal is reported.
 */
export function modeSwitchReducer(state: ModeSwitch, event: ModeSwitchEvent): ModeSwitch {
  switch (event.type) {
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
        : { status: 'jobs', target: state.target, jobs: event.jobs, terminals: event.terminals }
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

/** A rewind made in this tab, shown until a turn is admitted (the snapshot's redo flag clears) or redone. */
export type PendingRewind = { conversationId: string; outcome: RewindOutcome | null }

/** Keeps the in-tab rewind details while the server still reports a redoable rewind. */
export function reconcilePendingRewind(local: PendingRewind | null, conversationId: string, redoAvailable: boolean): PendingRewind | null {
  if (!redoAvailable) return null
  if (local?.conversationId === conversationId) return local
  return { conversationId, outcome: null }
}

export function rewindSummary(pending: PendingRewind): string {
  const outcome = pending.outcome
  if (!outcome) return 'This conversation’s files were rewound. Redo restores them as they were before the rewind.'
  const files = `${outcome.restoredFiles.length} ${outcome.restoredFiles.length === 1 ? 'file' : 'files'} restored`
  return outcome.conversationHiddenAtNextMessage
    ? `Files rewound to checkpoint #${outcome.checkpoint.sequence} (${files}). The later messages are hidden when you send your next message; until then you can redo.`
    : `Files rewound to checkpoint #${outcome.checkpoint.sequence} (${files}). The transcript is kept, and the agent is told the files changed.`
}

// Storage -------------------------------------------------------------------------------------

export const storageKindLabel: Record<StorageKind, string> = { local: 'Workspace disk' }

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

/** Upstream fetch-interval choices; null is manual sync only. */
export const fetchIntervals: readonly { seconds: number | null; label: string }[] = [
  { seconds: null, label: 'Manual only' }, { seconds: 300, label: 'Every 5 minutes' }, { seconds: 900, label: 'Every 15 minutes' },
  { seconds: 3600, label: 'Every hour' }, { seconds: 21_600, label: 'Every 6 hours' }, { seconds: 86_400, label: 'Daily' },
]
