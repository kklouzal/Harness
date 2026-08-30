import { createElement, type ReactNode } from 'react'
import type { SnapshotInteractiveSession } from './appState.ts'
import { InteractiveTerminalPanel } from './InteractiveTerminalPanel.ts'

export const execJobStatuses = [
  'queued',
  'running',
  'succeeded',
  'failed',
  'timed_out',
  'cancelled',
  'execution_failed',
  'interrupted',
] as const

export type ExecJobStatus = typeof execJobStatuses[number]

export type ExecJob = {
  id: string
  command: string
  status: ExecJobStatus
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  exitCode: number | null
  error: string | null
  stdoutBytes: number
  stderrBytes: number
  stdoutPath: string | null
  stderrPath: string | null
}

export type ExecJobDetail = ExecJob & {
  stdoutTail: string
  stderrTail: string
  stdoutTruncated: boolean
  stderrTruncated: boolean
}

export type ExecJobDetailRequest = {
  conversationId: string
  jobId: string
  revision: string
}

export type InteractiveSession = SnapshotInteractiveSession

export function canCancelExecJob(status: ExecJobStatus): boolean {
  return status === 'queued' || status === 'running'
}

export function reconcileExecJobs(current: ExecJob[], updates: ExecJob[]): ExecJob[] {
  const reconciled = new Map(current.map((job) => [job.id, job]))
  for (const job of updates) reconciled.set(job.id, job)
  return [...reconciled.values()].sort(
    (left, right) => right.createdAt.localeCompare(left.createdAt) || right.id.localeCompare(left.id),
  )
}

export function execJobDetailRequestMatches(
  request: ExecJobDetailRequest,
  current: ExecJobDetailRequest | null,
): boolean {
  return current !== null && request.conversationId === current.conversationId &&
    request.jobId === current.jobId && request.revision === current.revision
}

export function execJobDetailRevision(job: ExecJob | null): string {
  return job
    ? `${job.id}:${job.status}:${job.startedAt ?? ''}:${job.completedAt ?? ''}:${job.stdoutBytes}:${job.stderrBytes}`
    : ''
}

export function execJobDetailPath(conversationId: string, jobId: string): string {
  return `/api/conversations/${conversationId}/exec-jobs/${jobId}`
}

export function execJobsPath(conversationId: string): string {
  return `/api/conversations/${conversationId}/exec-jobs`
}

export function execJobCancelPath(conversationId: string, jobId: string): string {
  return `${execJobDetailPath(conversationId, jobId)}/cancel`
}

export function requestExecJobCancellation<T>(
  request: (path: string, init: RequestInit) => Promise<T>,
  conversationId: string,
  jobId: string,
): Promise<T> {
  return request(execJobCancelPath(conversationId, jobId), { method: 'POST' })
}

export function formatExecJobBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes.toLocaleString()} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`
  return `${(bytes / (1024 * 1024)).toFixed(1)} MiB`
}

export function safeExecJobRelativePath(path: string | null): string | null {
  if (!path || path.startsWith('/') || path.includes('\\') || path.includes('\0')) return null
  const segments = path.split('/')
  if (segments.some((segment) => segment === '' || segment === '.' || segment === '..')) return null
  if (/^[A-Za-z]:$/.test(segments[0] ?? '')) return null
  return path
}

function formatDuration(job: ExecJob): string | null {
  if (!job.startedAt || !job.completedAt) return null
  const elapsed = Date.parse(job.completedAt) - Date.parse(job.startedAt)
  if (!Number.isFinite(elapsed) || elapsed < 0) return null
  return elapsed < 1000 ? `${elapsed} ms` : `${(elapsed / 1000).toFixed(elapsed < 10_000 ? 1 : 0)} s`
}

function value(label: string, content: ReactNode) {
  return createElement('div', { key: label }, createElement('dt', null, label), createElement('dd', null, content))
}

function output(label: string, text: string, bytes: number, truncated: boolean) {
  return createElement('section', { className: 'job-output', key: label },
    createElement('div', { className: 'job-output-heading' },
      createElement('strong', null, label),
      createElement('span', null, `${formatExecJobBytes(bytes)} recorded · ${truncated ? 'showing bounded tail' : 'no truncation reported'}`),
    ),
    createElement('pre', null, text || `No ${label.toLowerCase()} output.`),
  )
}

export type RuntimeInspectorProps = {
  open: boolean
  conversationId: string | null
  jobs: ExecJob[]
  interactiveSessions: InteractiveSession[]
  selectedJobId: string | null
  detail: ExecJobDetail | null
  detailLoading: boolean
  error: string | null
  cancellingJobId: string | null
  onToggle: () => void
  onSelect: (jobId: string) => void
  onCancel: (job: ExecJob) => void
}

export function RuntimeInspector({
  open,
  conversationId,
  jobs,
  interactiveSessions,
  selectedJobId,
  detail,
  detailLoading,
  error,
  cancellingJobId,
  onToggle,
  onSelect,
  onCancel,
}: RuntimeInspectorProps) {
  const selectedJob = jobs.find((job) => job.id === selectedJobId) ?? null
  const duration = selectedJob ? formatDuration(selectedJob) : null
  const stdoutPath = safeExecJobRelativePath(selectedJob?.stdoutPath ?? null)
  const stderrPath = safeExecJobRelativePath(selectedJob?.stderrPath ?? null)
  const activityCount = jobs.length + interactiveSessions.length
  const activeInteractiveSessions = interactiveSessions.filter((session) => session.status === 'running').length
  return createElement('aside', {
    'aria-label': 'Runtime activity',
    className: `jobs-inspector${open ? ' open' : ' collapsed'}`,
  },
  createElement('header', { className: 'jobs-inspector-header' },
    open && createElement('div', null,
      createElement('span', { className: 'eyebrow' }, 'Conversation'),
      createElement('h2', null, 'Runtime'),
    ),
    createElement('button', {
      'aria-expanded': open,
      'aria-label': open ? 'Collapse Runtime inspector' : `Open Runtime inspector (${activityCount} items)`,
      className: 'jobs-inspector-toggle',
      onClick: onToggle,
      type: 'button',
    }, open ? '›' : createElement('span', null, 'Runtime', createElement('b', null, activityCount))),
  ),
  open && createElement('div', { className: 'jobs-inspector-body' },
    error && createElement('p', { className: 'job-inspector-error', role: 'alert' }, error),
    createElement('section', { 'aria-labelledby': 'interactive-sessions-heading', className: 'runtime-section' },
      createElement('h3', { id: 'interactive-sessions-heading' },
        `Interactive terminals · ${activeInteractiveSessions} active`),
      interactiveSessions.length === 0
        ? createElement('p', { className: 'muted runtime-empty' }, 'No interactive terminals are available for this run.')
        : interactiveSessions.map((session, index) => createElement('article', {
          'aria-label': `Interactive terminal ${index + 1}`,
          className: 'interactive-session-card',
          key: session.sessionId,
        },
        createElement('div', { className: 'interactive-session-heading' },
          createElement('span', { className: `job-status ${session.status}` }, session.status.replaceAll('_', ' ')),
          createElement('span', null, `${session.rows}×${session.columns} · model controlled`),
        ),
        createElement('code', { title: session.command }, session.command),
        createElement('dl', { className: 'job-metadata' },
          value('Terminal', `${index + 1} of ${interactiveSessions.length}`),
          value('Session ID', createElement('code', null, session.sessionId)),
          value('Run ID', createElement('code', null, session.runId)),
          value('Started', createElement('time', { dateTime: session.startedAt }, new Date(session.startedAt).toLocaleString())),
          value('Terminal output', `${formatExecJobBytes(session.outputBytes)} / 1.0 MiB retained`),
          session.completedAt
            ? value('Completed', createElement('time', { dateTime: session.completedAt }, new Date(session.completedAt).toLocaleString()))
            : null,
          session.exitCode !== null ? value('Exit code', session.exitCode) : null,
        ),
        session.error && createElement('p', { className: 'job-error', role: 'alert' }, session.error),
        conversationId && createElement(InteractiveTerminalPanel, {
          conversationId,
          key: session.sessionId,
          session,
        }),
        )),
    ),
    createElement('section', { 'aria-labelledby': 'background-jobs-heading', className: 'runtime-section' },
      createElement('h3', { id: 'background-jobs-heading' }, 'Background jobs'),
    jobs.length === 0
      ? createElement('p', { className: 'muted jobs-empty' }, 'No background exec jobs for this conversation.')
      : createElement('div', { 'aria-label': 'Background jobs', className: 'job-list', role: 'list' },
        jobs.map((job) => createElement('button', {
          'aria-current': job.id === selectedJobId ? 'true' : undefined,
          className: 'job-list-row',
          key: job.id,
          onClick: () => onSelect(job.id),
          role: 'listitem',
          type: 'button',
        },
        createElement('span', { className: `job-status ${job.status}` }, job.status),
        createElement('code', null, job.command),
        createElement('small', null,
          `Created ${new Date(job.createdAt).toLocaleString()} · ${formatExecJobBytes(job.stdoutBytes)} out · ${formatExecJobBytes(job.stderrBytes)} err`,
        ),
        job.completedAt && createElement('small', { className: 'job-list-terminal' },
          `Completed ${new Date(job.completedAt).toLocaleString()}${job.exitCode === null ? '' : ` · exit ${job.exitCode}`}`,
        ),
        )),
      ),
    selectedJob && createElement('article', { 'aria-live': 'polite', className: 'job-detail' },
      createElement('div', { className: 'job-detail-heading' },
        createElement('div', null,
          createElement('span', { className: `job-status ${selectedJob.status}` }, selectedJob.status),
          createElement('code', { title: selectedJob.command }, selectedJob.command),
        ),
        canCancelExecJob(selectedJob.status) && createElement('button', {
          className: 'danger-button',
          disabled: cancellingJobId === selectedJob.id,
          onClick: () => onCancel(selectedJob),
          type: 'button',
        }, cancellingJobId === selectedJob.id ? 'Cancelling…' : 'Cancel'),
      ),
      createElement('dl', { className: 'job-metadata' },
        value('Job ID', createElement('code', null, selectedJob.id)),
        value('Created', createElement('time', { dateTime: selectedJob.createdAt }, new Date(selectedJob.createdAt).toLocaleString())),
        value('Started', selectedJob.startedAt
          ? createElement('time', { dateTime: selectedJob.startedAt }, new Date(selectedJob.startedAt).toLocaleString())
          : 'Not started'),
        value('Completed', selectedJob.completedAt
          ? createElement('time', { dateTime: selectedJob.completedAt }, new Date(selectedJob.completedAt).toLocaleString())
          : 'Not completed'),
        duration ? value('Duration', duration) : null,
        selectedJob.exitCode !== null ? value('Exit code', selectedJob.exitCode) : null,
        value('Output', `${formatExecJobBytes(selectedJob.stdoutBytes)} stdout · ${formatExecJobBytes(selectedJob.stderrBytes)} stderr`),
        stdoutPath ? value('stdout relative path', createElement('code', null, stdoutPath)) : null,
        stderrPath ? value('stderr relative path', createElement('code', null, stderrPath)) : null,
      ),
      selectedJob.error && createElement('p', { className: 'job-error', role: 'alert' }, selectedJob.error),
      detailLoading && createElement('p', { className: 'muted job-detail-loading', role: 'status' }, 'Loading output tails…'),
      !detailLoading && detail?.id === selectedJob.id && [
        output('stdout', detail.stdoutTail, selectedJob.stdoutBytes, detail.stdoutTruncated),
        output('stderr', detail.stderrTail, selectedJob.stderrBytes, detail.stderrTruncated),
      ],
    ),
    ),
  ))
}
